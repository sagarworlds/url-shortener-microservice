mod consumers;

use std::net::SocketAddr;
use std::time::Duration;

use axum::{
    extract::{Path, State},
    http::{HeaderMap, StatusCode},
    routing::get,
    Json, Router,
};
use chrono::NaiveDate;
use serde::Serialize;
use shortener_contracts::ProblemDetails;
use sqlx::{postgres::PgPoolOptions, FromRow, PgPool};
use tower_http::trace::TraceLayer;
use tracing::{error, info, warn};

const DB_CONNECT_MAX_ATTEMPTS: usize = 10;
const DB_CONNECT_RETRY_DELAY: Duration = Duration::from_secs(2);

#[derive(Clone)]
struct AppState {
    pool: PgPool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct DailyClicksResponse {
    date: NaiveDate,
    count: i32,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct AnalyticsResponse {
    code: String,
    total_clicks: i64,
    daily_clicks: Vec<DailyClicksResponse>,
}

#[derive(Debug, FromRow)]
struct DailyRow {
    date: NaiveDate,
    count: i32,
}

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| "shortener_analytics_api=info,tower_http=info".into()),
        )
        .init();

    let database_url = std::env::var("DATABASE_URL")
        .unwrap_or_else(|_| "postgres://postgres:postgres@localhost:5432/analyticsdb".to_string());
    let amqp_url = std::env::var("RABBITMQ_URL")
        .unwrap_or_else(|_| "amqp://guest:guest@localhost:5672/%2f".to_string());
    let port: u16 = std::env::var("PORT")
        .ok()
        .and_then(|p| p.parse().ok())
        .unwrap_or(5103);

    let db_url = database_url.as_str();
    let pool = connect_with_retry(
        "analyticsdb",
        DB_CONNECT_MAX_ATTEMPTS,
        DB_CONNECT_RETRY_DELAY,
        || async move {
            PgPoolOptions::new()
                .max_connections(10)
                .connect(db_url)
                .await
        },
    )
    .await
    .expect("Failed to connect to analyticsdb");

    sqlx::migrate!("./migrations")
        .run(&pool)
        .await
        .expect("Failed to run analyticsdb migrations");

    tokio::spawn(consumers::run_click_event_consumer(
        pool.clone(),
        amqp_url.clone(),
    ));
    tokio::spawn(consumers::run_link_owner_consumer(pool.clone(), amqp_url));

    let state = AppState { pool };
    let app = Router::new()
        .route("/health", get(|| async { StatusCode::OK }))
        .route("/analytics/{code}", get(get_analytics))
        .layer(TraceLayer::new_for_http())
        .with_state(state);

    let addr = SocketAddr::from(([0, 0, 0, 0], port));
    info!("shortener-analytics-api listening on {addr}");
    let listener = tokio::net::TcpListener::bind(addr).await.unwrap();
    axum::serve(listener, app).await.unwrap();
}

async fn get_analytics(
    State(state): State<AppState>,
    Path(code): Path<String>,
    headers: HeaderMap,
) -> Result<Json<AnalyticsResponse>, ProblemDetails> {
    let caller_id = headers
        .get("x-user-id")
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| !s.is_empty());

    if let Some(caller) = caller_id {
        let owner: Option<String> =
            sqlx::query_scalar("SELECT owner_id FROM link_owners WHERE code = $1")
                .bind(&code)
                .fetch_optional(&state.pool)
                .await
                .map_err(|e| {
                    ProblemDetails::new(
                        StatusCode::INTERNAL_SERVER_ERROR,
                        "Database error",
                        Some(e.to_string()),
                    )
                })?;

        if let Some(owner_id) = owner {
            if owner_id != caller {
                return Err(ProblemDetails::new(
                    StatusCode::NOT_FOUND,
                    "Link not found",
                    None,
                ));
            }
        }
    }

    let rows = sqlx::query_as::<_, DailyRow>(
        "SELECT date, count FROM daily_click_counts WHERE code = $1 ORDER BY date ASC",
    )
    .bind(&code)
    .fetch_all(&state.pool)
    .await
    .map_err(|e| {
        ProblemDetails::new(
            StatusCode::INTERNAL_SERVER_ERROR,
            "Database error",
            Some(e.to_string()),
        )
    })?;

    let total_clicks: i64 = rows.iter().map(|r| i64::from(r.count)).sum();
    let daily_clicks = rows
        .into_iter()
        .map(|r| DailyClicksResponse {
            date: r.date,
            count: r.count,
        })
        .collect();

    Ok(Json(AnalyticsResponse {
        code,
        total_clicks,
        daily_clicks,
    }))
}

async fn connect_with_retry<T, E, F, Fut>(
    db_name: &str,
    max_attempts: usize,
    retry_delay: Duration,
    mut connect_fn: F,
) -> Result<T, E>
where
    E: std::fmt::Display,
    F: FnMut() -> Fut,
    Fut: std::future::Future<Output = Result<T, E>>,
{
    let attempts = max_attempts.max(1);
    for attempt in 1..=attempts {
        match connect_fn().await {
            Ok(pool) => return Ok(pool),
            Err(err) => {
                if attempt == attempts {
                    error!("Failed to connect to {db_name} after {attempts} attempts: {err}");
                    return Err(err);
                }
                warn!(
                    "Database connection attempt {attempt}/{attempts} for {db_name} failed: {err}; retrying in {retry_delay:?}"
                );
                tokio::time::sleep(retry_delay).await;
            }
        }
    }
    unreachable!("attempts is always >= 1")
}

#[cfg(test)]
mod tests {
    use std::sync::atomic::{AtomicUsize, Ordering};

    use super::*;

    #[tokio::test]
    async fn connect_with_retry_succeeds_after_transient_failures() {
        let attempts = AtomicUsize::new(0);

        let result = connect_with_retry("analyticsdb", 3, Duration::from_millis(1), || {
            let current = attempts.fetch_add(1, Ordering::SeqCst);
            async move {
                if current < 2 {
                    Err("connection refused")
                } else {
                    Ok("connected")
                }
            }
        })
        .await;

        assert_eq!(result, Ok("connected"));
        assert_eq!(attempts.load(Ordering::SeqCst), 3);
    }

    #[tokio::test]
    async fn connect_with_retry_returns_error_after_exhausting_attempts() {
        let attempts = AtomicUsize::new(0);

        let result: Result<(), &str> =
            connect_with_retry("analyticsdb", 3, Duration::from_millis(1), || {
                attempts.fetch_add(1, Ordering::SeqCst);
                async { Err("database does not exist") }
            })
            .await;

        assert_eq!(result, Err("database does not exist"));
        assert_eq!(attempts.load(Ordering::SeqCst), 3);
    }

    #[tokio::test]
    async fn connect_with_retry_clamps_zero_max_attempts_to_one() {
        let attempts = AtomicUsize::new(0);

        let result: Result<(), &str> =
            connect_with_retry("analyticsdb", 0, Duration::from_millis(1), || {
                attempts.fetch_add(1, Ordering::SeqCst);
                async { Err("connection refused") }
            })
            .await;

        assert_eq!(result, Err("connection refused"));
        assert_eq!(attempts.load(Ordering::SeqCst), 1);
    }
}
