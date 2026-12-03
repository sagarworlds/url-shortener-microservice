mod domain;
mod outbox;

use std::net::SocketAddr;
use std::time::Duration;

use axum::{
    extract::{Path, State},
    http::{HeaderMap, StatusCode},
    response::IntoResponse,
    routing::{get, post},
    Json, Router,
};
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use shortener_contracts::{LinkCreated, LinkDeleted, ProblemDetails};
use sqlx::{postgres::PgPoolOptions, FromRow, PgPool};
use tower_http::trace::TraceLayer;
use tracing::{error, info, warn};
use uuid::Uuid;

use crate::domain::{generate_short_code, validate_destination_url, validate_short_code};

const MAX_GENERATION_ATTEMPTS: usize = 3;
const DB_CONNECT_MAX_ATTEMPTS: usize = 10;
const DB_CONNECT_RETRY_DELAY: Duration = Duration::from_secs(2);

#[derive(Clone)]
struct AppState {
    pool: PgPool,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CreateLinkBody {
    url: String,
    alias: Option<String>,
    expires_at: Option<DateTime<Utc>>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct LinkResponse {
    code: String,
    short_url: String,
    url: String,
    expires_at: Option<DateTime<Utc>>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct BackfillResponse {
    backfilled: usize,
}

#[derive(Debug, FromRow)]
struct LinkRow {
    code: String,
    destination_url: String,
    expires_at: Option<DateTime<Utc>>,
    owner_id: Option<String>,
}

#[derive(Debug, FromRow)]
struct BackfillLinkRow {
    code: String,
    destination_url: String,
    created_at: DateTime<Utc>,
    expires_at: Option<DateTime<Utc>>,
    owner_id: Option<String>,
}

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| "shortener_links_api=info,tower_http=info".into()),
        )
        .init();

    let database_url = std::env::var("DATABASE_URL")
        .unwrap_or_else(|_| "postgres://postgres:postgres@localhost:5432/linksdb".to_string());
    let amqp_url = std::env::var("RABBITMQ_URL")
        .unwrap_or_else(|_| "amqp://guest:guest@localhost:5672/%2f".to_string());
    let port: u16 = std::env::var("PORT")
        .ok()
        .and_then(|p| p.parse().ok())
        .unwrap_or(5101);

    let db_url = database_url.as_str();
    let pool = connect_with_retry(
        "linksdb",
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
    .expect("Failed to connect to linksdb");

    sqlx::migrate!("./migrations")
        .run(&pool)
        .await
        .expect("Failed to run linksdb migrations");

    tokio::spawn(outbox::run_outbox_dispatcher(pool.clone(), amqp_url));

    let state = AppState { pool };
    let app = Router::new()
        .route("/health", get(|| async { StatusCode::OK }))
        .route("/links", post(create_link))
        .route("/links/backfill", post(backfill))
        .route("/links/{code}", get(get_link).delete(delete_link))
        .layer(TraceLayer::new_for_http())
        .with_state(state);

    let addr = SocketAddr::from(([0, 0, 0, 0], port));
    info!("shortener-links-api listening on {addr}");
    let listener = tokio::net::TcpListener::bind(addr).await.unwrap();
    axum::serve(listener, app).await.unwrap();
}

async fn create_link(
    State(state): State<AppState>,
    headers: HeaderMap,
    Json(body): Json<CreateLinkBody>,
) -> Result<impl IntoResponse, ProblemDetails> {
    let dest_url = validate_destination_url(&body.url)
        .map_err(|msg| ProblemDetails::new(StatusCode::BAD_REQUEST, "Invalid link request", Some(msg.to_string())))?;

    let owner_id = extract_header(&headers, "x-user-id");
    let host = extract_header(&headers, "host").unwrap_or_else(|| "localhost:5101".to_string());

    if let Some(alias) = body.alias.as_deref().filter(|s| !s.trim().is_empty()) {
        let code = validate_short_code(alias)
            .map_err(|msg| ProblemDetails::new(StatusCode::BAD_REQUEST, "Invalid link request", Some(msg.to_string())))?;

        let inserted = try_insert_link(&state.pool, &code, &dest_url, body.expires_at, owner_id.as_deref())
            .await
            .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

        if !inserted {
            return Err(ProblemDetails::new(StatusCode::CONFLICT, "Alias already in use", None));
        }

        let resp = LinkResponse {
            short_url: format!("http://{host}/{code}"),
            code: code.clone(),
            url: dest_url,
            expires_at: body.expires_at,
        };
        return Ok((StatusCode::CREATED, [("location", format!("/links/{code}"))], Json(resp)));
    }

    for _ in 0..MAX_GENERATION_ATTEMPTS {
        let code = generate_short_code();
        let inserted = try_insert_link(&state.pool, &code, &dest_url, body.expires_at, owner_id.as_deref())
            .await
            .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

        if inserted {
            let resp = LinkResponse {
                short_url: format!("http://{host}/{code}"),
                code: code.clone(),
                url: dest_url,
                expires_at: body.expires_at,
            };
            return Ok((StatusCode::CREATED, [("location", format!("/links/{code}"))], Json(resp)));
        }
    }

    Err(ProblemDetails::new(
        StatusCode::SERVICE_UNAVAILABLE,
        "Could not generate a unique short code",
        None,
    ))
}

async fn get_link(
    State(state): State<AppState>,
    Path(code): Path<String>,
    headers: HeaderMap,
) -> Result<Json<LinkResponse>, ProblemDetails> {
    if validate_short_code(&code).is_err() {
        return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
    }

    let caller_id = extract_header(&headers, "x-user-id");
    let row = sqlx::query_as::<_, LinkRow>(
        "SELECT code, destination_url, expires_at, owner_id FROM links WHERE code = $1",
    )
    .bind(&code)
    .fetch_optional(&state.pool)
    .await
    .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    let Some(link) = row else {
        return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
    };

    if let (Some(caller), Some(owner)) = (caller_id.as_deref(), link.owner_id.as_deref()) {
        if caller != owner {
            return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
        }
    }

    let host = extract_header(&headers, "host").unwrap_or_else(|| "localhost:5101".to_string());
    Ok(Json(LinkResponse {
        short_url: format!("http://{host}/{}", link.code),
        code: link.code,
        url: link.destination_url,
        expires_at: link.expires_at,
    }))
}

async fn delete_link(
    State(state): State<AppState>,
    Path(code): Path<String>,
    headers: HeaderMap,
) -> Result<StatusCode, ProblemDetails> {
    if validate_short_code(&code).is_err() {
        return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
    }

    let caller_id = extract_header(&headers, "x-user-id");
    let mut tx = state
        .pool
        .begin()
        .await
        .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    let row = sqlx::query_as::<_, LinkRow>(
        "SELECT code, destination_url, expires_at, owner_id FROM links WHERE code = $1",
    )
    .bind(&code)
    .fetch_optional(&mut *tx)
    .await
    .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    let Some(link) = row else {
        return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
    };

    if let (Some(caller), Some(owner)) = (caller_id.as_deref(), link.owner_id.as_deref()) {
        if caller != owner {
            return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
        }
    }

    let deleted = sqlx::query("DELETE FROM links WHERE code = $1")
        .bind(&code)
        .execute(&mut *tx)
        .await
        .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    if deleted.rows_affected() == 0 {
        return Err(ProblemDetails::new(StatusCode::NOT_FOUND, "Link not found", None));
    }

    let now = Utc::now();
    let event = LinkDeleted {
        event_id: Uuid::new_v4(),
        code,
        occurred_at: now,
    };
    let payload = serde_json::to_string(&event).unwrap();

    sqlx::query(
        "INSERT INTO outbox_messages (id, type, payload, occurred_at) VALUES ($1, $2, $3, $4)",
    )
    .bind(Uuid::new_v4())
    .bind("LinkDeleted")
    .bind(payload)
    .bind(now)
    .execute(&mut *tx)
    .await
    .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    tx.commit()
        .await
        .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    Ok(StatusCode::NO_CONTENT)
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct BackfillOutboxEntry {
    id: Uuid,
    payload: String,
    occurred_at: DateTime<Utc>,
}

fn db_error(err: sqlx::Error) -> ProblemDetails {
    ProblemDetails::new(
        StatusCode::INTERNAL_SERVER_ERROR,
        "Database error",
        Some(err.to_string()),
    )
}

fn build_backfill_outbox_entries(
    links: Vec<BackfillLinkRow>,
) -> Result<Vec<BackfillOutboxEntry>, serde_json::Error> {
    links
        .into_iter()
        .map(|link| {
            let event_id = Uuid::new_v4();
            let occurred_at = link.created_at;
            let event = LinkCreated {
                event_id,
                code: link.code,
                url: link.destination_url,
                expires_at: link.expires_at,
                occurred_at,
                owner_id: link.owner_id,
            };
            let payload = serde_json::to_string(&event)?;
            Ok(BackfillOutboxEntry {
                id: event_id,
                payload,
                occurred_at,
            })
        })
        .collect()
}

async fn backfill(State(state): State<AppState>) -> Result<Json<BackfillResponse>, ProblemDetails> {
    let mut tx = state.pool.begin().await.map_err(db_error)?;

    // Hold FOR SHARE locks across the read+insert transaction and stamp outbox
    // rows with link.created_at so a concurrent DELETE either commits before the
    // read (excluding the deleted link) or waits until LinkCreated is committed
    // with an earlier occurred_at than LinkDeleted.
    let links = sqlx::query_as::<_, BackfillLinkRow>(
        "SELECT code, destination_url, created_at, expires_at, owner_id FROM links ORDER BY code FOR SHARE",
    )
    .fetch_all(&mut *tx)
    .await
    .map_err(db_error)?;

    let entries = build_backfill_outbox_entries(links).map_err(|e| {
        ProblemDetails::new(
            StatusCode::INTERNAL_SERVER_ERROR,
            "Serialization error",
            Some(e.to_string()),
        )
    })?;
    let backfilled = entries.len();

    if !entries.is_empty() {
        let mut ids = Vec::with_capacity(backfilled);
        let mut payloads = Vec::with_capacity(backfilled);
        let mut occurred_ats = Vec::with_capacity(backfilled);

        for entry in entries {
            ids.push(entry.id);
            payloads.push(entry.payload);
            occurred_ats.push(entry.occurred_at);
        }

        sqlx::query(
            r#"
            INSERT INTO outbox_messages (id, type, payload, occurred_at)
            SELECT id, 'LinkCreated', payload, occurred_at
            FROM UNNEST($1::uuid[], $2::text[], $3::timestamptz[]) AS t(id, payload, occurred_at)
            "#,
        )
        .bind(ids)
        .bind(payloads)
        .bind(occurred_ats)
        .execute(&mut *tx)
        .await
        .map_err(db_error)?;
    }

    tx.commit().await.map_err(db_error)?;

    Ok(Json(BackfillResponse { backfilled }))
}

async fn try_insert_link(
    pool: &PgPool,
    code: &str,
    dest_url: &str,
    expires_at: Option<DateTime<Utc>>,
    owner_id: Option<&str>,
) -> Result<bool, sqlx::Error> {
    let mut tx = pool.begin().await?;
    let now = Utc::now();

    let insert = sqlx::query(
        r#"
        INSERT INTO links (id, code, destination_url, created_at, expires_at, owner_id)
        VALUES ($1, $2, $3, $4, $5, $6)
        ON CONFLICT (code) DO NOTHING
        "#,
    )
    .bind(Uuid::new_v4())
    .bind(code)
    .bind(dest_url)
    .bind(now)
    .bind(expires_at)
    .bind(owner_id)
    .execute(&mut *tx)
    .await?;

    if insert.rows_affected() == 0 {
        return Ok(false);
    }

    let event = LinkCreated {
        event_id: Uuid::new_v4(),
        code: code.to_string(),
        url: dest_url.to_string(),
        expires_at,
        occurred_at: now,
        owner_id: owner_id.map(str::to_string),
    };
    let payload = serde_json::to_string(&event).unwrap();

    sqlx::query(
        "INSERT INTO outbox_messages (id, type, payload, occurred_at) VALUES ($1, $2, $3, $4)",
    )
    .bind(Uuid::new_v4())
    .bind("LinkCreated")
    .bind(payload)
    .bind(now)
    .execute(&mut *tx)
    .await?;

    tx.commit().await?;
    Ok(true)
}

fn extract_header(headers: &HeaderMap, name: &str) -> Option<String> {
    headers
        .get(name)
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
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

    #[test]
    fn build_backfill_outbox_entries_uses_link_created_at_for_occurred_at() {
        let created_at = DateTime::parse_from_rfc3339("2025-01-15T10:30:00Z")
            .unwrap()
            .with_timezone(&Utc);
        let expires_at = Some(
            DateTime::parse_from_rfc3339("2026-01-15T10:30:00Z")
                .unwrap()
                .with_timezone(&Utc),
        );

        let entries = build_backfill_outbox_entries(vec![BackfillLinkRow {
            code: "abc1234".to_string(),
            destination_url: "https://example.com/target".to_string(),
            created_at,
            expires_at,
            owner_id: Some("user-42".to_string()),
        }])
        .expect("backfill serialization should succeed");

        assert_eq!(entries.len(), 1);
        let entry = &entries[0];
        assert_eq!(entry.occurred_at, created_at);

        let decoded: LinkCreated =
            serde_json::from_str(&entry.payload).expect("payload should deserialize");
        assert_eq!(decoded.event_id, entry.id);
        assert_eq!(decoded.code, "abc1234");
        assert_eq!(decoded.url, "https://example.com/target");
        assert_eq!(decoded.expires_at, expires_at);
        assert_eq!(decoded.occurred_at, created_at);
        assert_eq!(decoded.owner_id.as_deref(), Some("user-42"));
    }

    #[test]
    fn build_backfill_outbox_entries_handles_empty_and_multiple_rows() {
        assert!(build_backfill_outbox_entries(Vec::new())
            .expect("empty input should succeed")
            .is_empty());

        let t1 = DateTime::parse_from_rfc3339("2025-02-01T08:00:00Z")
            .unwrap()
            .with_timezone(&Utc);
        let t2 = DateTime::parse_from_rfc3339("2025-02-02T09:15:30Z")
            .unwrap()
            .with_timezone(&Utc);

        let entries = build_backfill_outbox_entries(vec![
            BackfillLinkRow {
                code: "first01".to_string(),
                destination_url: "https://example.com/1".to_string(),
                created_at: t1,
                expires_at: None,
                owner_id: None,
            },
            BackfillLinkRow {
                code: "second2".to_string(),
                destination_url: "https://example.com/2".to_string(),
                created_at: t2,
                expires_at: None,
                owner_id: Some("owner-2".to_string()),
            },
        ])
        .expect("multiple rows should serialize");

        assert_eq!(entries.len(), 2);
        assert_ne!(entries[0].id, entries[1].id);
        assert_eq!(entries[0].occurred_at, t1);
        assert_eq!(entries[1].occurred_at, t2);
    }

    #[tokio::test]
    async fn connect_with_retry_succeeds_after_transient_failures() {
        let attempts = AtomicUsize::new(0);

        let result = connect_with_retry("linksdb", 3, Duration::from_millis(1), || {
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
            connect_with_retry("linksdb", 3, Duration::from_millis(1), || {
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
            connect_with_retry("linksdb", 0, Duration::from_millis(1), || {
                attempts.fetch_add(1, Ordering::SeqCst);
                async { Err("connection refused") }
            })
            .await;

        assert_eq!(result, Err("connection refused"));
        assert_eq!(attempts.load(Ordering::SeqCst), 1);
    }
}
