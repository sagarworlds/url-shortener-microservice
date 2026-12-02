mod consumers;

use std::net::SocketAddr;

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
use tracing::info;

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

    let pool = PgPoolOptions::new()
        .max_connections(10)
        .connect(&database_url)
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
