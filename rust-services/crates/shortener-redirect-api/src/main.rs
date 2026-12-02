mod messaging;

use std::net::SocketAddr;

use axum::{
    extract::{Path, State},
    http::{header, HeaderMap, StatusCode},
    response::{IntoResponse, Redirect},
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
) -> Result<impl IntoResponse, ProblemDetails> {
    let dest: Option<String> = state.redis.get(readmodel_key(&code)).await.map_err(|err| {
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

    if let Err(err) = state.click_tx.try_send(event) {
        warn!("Click channel full or closed; dropping click event: {err}");
    }

    Ok(Redirect::temporary(&destination))
}
