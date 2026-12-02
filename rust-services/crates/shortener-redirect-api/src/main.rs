mod messaging;

use std::net::SocketAddr;

use axum::{
    extract::{Path, State},
    http::{header, HeaderMap, StatusCode},
    response::{IntoResponse, Response},
    routing::get,
    Router,
};
use chrono::Utc;
use redis::{aio::ConnectionManager, AsyncCommands};
use shortener_contracts::{LinkClicked, ProblemDetails};
use tokio::sync::mpsc;
use tower_http::trace::TraceLayer;
use tracing::{info, warn};
use uuid::Uuid;

use crate::messaging::{readmodel_key, run_click_forwarder, run_link_event_consumer};

#[derive(Clone)]
struct AppState {
    redis: ConnectionManager,
    click_tx: mpsc::Sender<LinkClicked>,
}

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| "shortener_redirect_api=info,tower_http=info".into()),
        )
        .init();

    let redis_url =
        std::env::var("REDIS_URL").unwrap_or_else(|_| "redis://127.0.0.1:6379".to_string());
    let amqp_url = std::env::var("RABBITMQ_URL")
        .unwrap_or_else(|_| "amqp://guest:guest@localhost:5672/%2f".to_string());
    let port: u16 = std::env::var("PORT")
        .ok()
        .and_then(|p| p.parse().ok())
        .unwrap_or(5102);

    let client = redis::Client::open(redis_url).expect("Invalid Redis URL");
    let redis = ConnectionManager::new(client)
        .await
        .expect("Failed to connect to Redis");

    let (click_tx, click_rx) = mpsc::channel::<LinkClicked>(4096);
    tokio::spawn(run_click_forwarder(click_rx, amqp_url.clone()));
    tokio::spawn(run_link_event_consumer(redis.clone(), amqp_url));

    let state = AppState { redis, click_tx };
    let app = Router::new()
        .route("/health", get(|| async { StatusCode::OK }))
        .route("/{code}", get(redirect_handler))
        .layer(TraceLayer::new_for_http())
        .with_state(state);

    let addr = SocketAddr::from(([0, 0, 0, 0], port));
    info!("shortener-redirect-api listening on {addr}");
    let listener = tokio::net::TcpListener::bind(addr).await.unwrap();
    axum::serve(listener, app).await.unwrap();
}

async fn redirect_handler(
    State(mut state): State<AppState>,
    Path(code): Path<String>,
    headers: HeaderMap,
) -> Result<Response, ProblemDetails> {
    let lookup_result: Result<Option<String>, String> = state
        .redis
        .get(readmodel_key(&code))
        .await
        .map_err(|err| err.to_string());

    handle_resolved_redirect(code, &headers, &state.click_tx, lookup_result)
}

fn handle_resolved_redirect(
    code: String,
    headers: &HeaderMap,
    click_tx: &mpsc::Sender<LinkClicked>,
    lookup_result: Result<Option<String>, String>,
) -> Result<Response, ProblemDetails> {
    let dest = lookup_result.map_err(|err| {
        warn!("Redis lookup failed for {code}: {err}");
        ProblemDetails::new(
            StatusCode::SERVICE_UNAVAILABLE,
            "Links is temporarily unavailable",
            None,
        )
    })?;

    let Some(destination) = dest else {
        return Err(ProblemDetails::new(
            StatusCode::NOT_FOUND,
            "Link not found",
            None,
        ));
    };

    let referrer = headers
        .get(header::REFERER)
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);

    let event = LinkClicked {
        event_id: Uuid::new_v4(),
        code,
        occurred_at: Utc::now(),
        referrer,
    };

    if let Err(err) = click_tx.try_send(event) {
        warn!("Click channel full or closed; dropping click event: {err}");
    }

    build_redirect_response(&destination)
}

/// Builds a `302 Found` redirect response with a validated `Location` header.
///
/// Uses `302 Found` rather than `301` or `307` so browsers do not permanently
/// cache the redirect and non-GET requests are not replayed to the destination URL.
fn build_redirect_response(destination: &str) -> Result<Response, ProblemDetails> {
    let location = header::HeaderValue::from_str(destination).map_err(|err| {
        warn!("Invalid redirect destination header value: {err}");
        ProblemDetails::new(
            StatusCode::INTERNAL_SERVER_ERROR,
            "Invalid redirect destination",
            None,
        )
    })?;

    Ok((StatusCode::FOUND, [(header::LOCATION, location)]).into_response())
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};

    #[test]
    fn build_redirect_response_valid_destination_returns_302_found() {
        let response = build_redirect_response("https://example.com/path?q=1")
            .expect("valid URL should produce redirect response");

        assert_eq!(response.status(), StatusCode::FOUND);
        assert_eq!(
            response
                .headers()
                .get(header::LOCATION)
                .and_then(|v| v.to_str().ok()),
            Some("https://example.com/path?q=1")
        );
    }

    #[test]
    fn build_redirect_response_invalid_header_value_returns_500() {
        let err = build_redirect_response("https://example.com/\r\ninjected")
            .expect_err("control characters in Location should fail");

        assert_eq!(err.status, StatusCode::INTERNAL_SERVER_ERROR.as_u16());
    }

    #[test]
    fn handle_resolved_redirect_missing_link_returns_404() {
        let (click_tx, _click_rx) = mpsc::channel::<LinkClicked>(8);
        let err = handle_resolved_redirect("abc1234".to_string(), &HeaderMap::new(), &click_tx, Ok(None))
            .expect_err("missing link should return 404");

        assert_eq!(err.status, StatusCode::NOT_FOUND.as_u16());
    }

    #[test]
    fn handle_resolved_redirect_lookup_error_returns_503() {
        let (click_tx, _click_rx) = mpsc::channel::<LinkClicked>(8);
        let err = handle_resolved_redirect(
            "abc1234".to_string(),
            &HeaderMap::new(),
            &click_tx,
            Err("redis unavailable".to_string()),
        )
        .expect_err("redis failure should return 503");

        assert_eq!(err.status, StatusCode::SERVICE_UNAVAILABLE.as_u16());
    }

    #[tokio::test]
    async fn router_get_code_returns_302_found_with_location_header() {
        let (click_tx, mut click_rx) = mpsc::channel::<LinkClicked>(8);
        let app = Router::new().route(
            "/{code}",
            get(move |Path(code): Path<String>, headers: HeaderMap| {
                let click_tx = click_tx.clone();
                async move {
                    handle_resolved_redirect(
                        code,
                        &headers,
                        &click_tx,
                        Ok(Some("https://example.com/target".to_string())),
                    )
                }
            }),
        );

        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        tokio::spawn(async move {
            axum::serve(listener, app).await.unwrap();
        });

        let mut stream = tokio::net::TcpStream::connect(addr).await.unwrap();
        stream
            .write_all(
                b"GET /abc1234 HTTP/1.1\r\nHost: localhost\r\nReferer: https://ref.example/\r\nConnection: close\r\n\r\n",
            )
            .await
            .unwrap();

        let mut raw = String::new();
        stream.read_to_string(&mut raw).await.unwrap();

        assert!(
            raw.starts_with("HTTP/1.1 302 Found\r\n"),
            "expected 302 Found status line, got: {raw}"
        );
        assert!(
            raw.to_ascii_lowercase()
                .contains("location: https://example.com/target\r\n"),
            "expected Location header, got: {raw}"
        );

        let event = click_rx.try_recv().expect("click event should be emitted");
        assert_eq!(event.code, "abc1234");
        assert_eq!(event.referrer.as_deref(), Some("https://ref.example/"));
    }
}
