use axum::{
    http::StatusCode,
    response::{IntoResponse, Response},
    Json,
};
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

/// RabbitMQ exchange/queue/routing-key constants matching the .NET services.
pub mod messaging {
    pub const LINK_EVENTS_EXCHANGE: &str = "link-events";
    pub const LINK_CREATED_ROUTING_KEY: &str = "link.created";
    pub const LINK_DELETED_ROUTING_KEY: &str = "link.deleted";

    pub const LINK_CLICKS_EXCHANGE: &str = "link-clicks";
    pub const LINK_CLICKED_ROUTING_KEY: &str = "link.clicked";
}

/// Raised by Links when a link is created, via its transactional outbox.
/// Uses PascalCase JSON to stay wire-compatible with .NET `System.Text.Json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct LinkCreated {
    pub event_id: Uuid,
    pub code: String,
    pub url: String,
    pub expires_at: Option<DateTime<Utc>>,
    pub occurred_at: DateTime<Utc>,
    pub owner_id: Option<String>,
}

/// Raised by Links when a link is deleted, via its transactional outbox.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct LinkDeleted {
    pub event_id: Uuid,
    pub code: String,
    pub occurred_at: DateTime<Utc>,
}

/// Raised by Redirect when a short code resolves to a live destination.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct LinkClicked {
    pub event_id: Uuid,
    pub code: String,
    pub occurred_at: DateTime<Utc>,
    pub referrer: Option<String>,
}

/// RFC 7807 ProblemDetails response matching ASP.NET Core `Results.Problem(...)`.
#[derive(Debug, Serialize)]
pub struct ProblemDetails {
    pub title: String,
    pub status: u16,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

impl ProblemDetails {
    pub fn new(status: StatusCode, title: impl Into<String>, detail: Option<String>) -> Self {
        Self {
            title: title.into(),
            status: status.as_u16(),
            detail,
        }
    }
}

impl IntoResponse for ProblemDetails {
    fn into_response(self) -> Response {
        let status = StatusCode::from_u16(self.status).unwrap_or(StatusCode::INTERNAL_SERVER_ERROR);
        (status, Json(self)).into_response()
    }
}
