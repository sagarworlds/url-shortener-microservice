mod domain;
mod outbox;

use std::net::SocketAddr;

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
use tracing::info;
use uuid::Uuid;

use crate::domain::{generate_short_code, validate_destination_url, validate_short_code};

const MAX_GENERATION_ATTEMPTS: usize = 3;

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

    let pool = PgPoolOptions::new()
        .max_connections(10)
        .connect(&database_url)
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

async fn backfill(State(state): State<AppState>) -> Result<Json<BackfillResponse>, ProblemDetails> {
    let links = sqlx::query_as::<_, BackfillLinkRow>(
        "SELECT code, destination_url, created_at, expires_at, owner_id FROM links",
    )
    .fetch_all(&state.pool)
    .await
    .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;

    let mut count = 0;
    for link in links {
        let now = Utc::now();
        let event = LinkCreated {
            event_id: Uuid::new_v4(),
            code: link.code,
            url: link.destination_url,
            expires_at: link.expires_at,
            occurred_at: link.created_at,
            owner_id: link.owner_id,
        };
        let payload = serde_json::to_string(&event).unwrap();
        sqlx::query(
            "INSERT INTO outbox_messages (id, type, payload, occurred_at) VALUES ($1, $2, $3, $4)",
        )
        .bind(Uuid::new_v4())
        .bind("LinkCreated")
        .bind(payload)
        .bind(now)
        .execute(&state.pool)
        .await
        .map_err(|e| ProblemDetails::new(StatusCode::INTERNAL_SERVER_ERROR, "Database error", Some(e.to_string())))?;
        count += 1;
    }

    Ok(Json(BackfillResponse { backfilled: count }))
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
