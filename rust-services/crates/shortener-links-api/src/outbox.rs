use std::time::Duration;

use chrono::Utc;
use lapin::{
    options::{BasicPublishOptions, ExchangeDeclareOptions},
    types::FieldTable,
    BasicProperties, Connection, ConnectionProperties, ExchangeKind,
};
use shortener_contracts::messaging::{
    LINK_CREATED_ROUTING_KEY, LINK_DELETED_ROUTING_KEY, LINK_EVENTS_EXCHANGE,
};
use sqlx::{FromRow, PgPool};
use tracing::{error, info, warn};
use uuid::Uuid;

#[derive(Debug, FromRow)]
struct OutboxRow {
    id: Uuid,
    #[sqlx(rename = "type")]
    event_type: String,
    payload: String,
}

/// Polls `outbox_messages` every 2 seconds and publishes undispatched events
/// to the `link-events` RabbitMQ exchange.
pub async fn run_outbox_dispatcher(pool: PgPool, amqp_url: String) {
    loop {
        match Connection::connect(&amqp_url, ConnectionProperties::default()).await {
            Ok(conn) => {
                info!("OutboxDispatcher connected to RabbitMQ");
                if let Err(err) = dispatch_loop(&pool, &conn).await {
                    warn!("OutboxDispatcher channel loop ended: {err}");
                }
            }
            Err(err) => {
                warn!("OutboxDispatcher waiting for RabbitMQ: {err}");
            }
        }
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
}

async fn dispatch_loop(
    pool: &PgPool,
    conn: &Connection,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let channel = conn.create_channel().await?;
    channel
        .exchange_declare(
            LINK_EVENTS_EXCHANGE,
            ExchangeKind::Direct,
            ExchangeDeclareOptions {
                durable: true,
                auto_delete: false,
                ..Default::default()
            },
            FieldTable::default(),
        )
        .await?;

    let mut interval = tokio::time::interval(Duration::from_secs(2));
    loop {
        interval.tick().await;
        if let Err(err) = dispatch_pending(pool, &channel).await {
            error!("OutboxDispatcher poll failed: {err}");
        }
    }
}

async fn dispatch_pending(
    pool: &PgPool,
    channel: &lapin::Channel,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let pending = sqlx::query_as::<_, OutboxRow>(
        r#"
        SELECT id, type, payload
        FROM outbox_messages
        WHERE dispatched_at IS NULL
        ORDER BY occurred_at ASC
        LIMIT 50
        "#,
    )
    .fetch_all(pool)
    .await?;

    for row in pending {
        let routing_key = match row.event_type.as_str() {
            "LinkCreated" => LINK_CREATED_ROUTING_KEY,
            "LinkDeleted" => LINK_DELETED_ROUTING_KEY,
            other => {
                warn!("Unknown outbox message type: {other}");
                continue;
            }
        };

        let publish = channel
            .basic_publish(
                LINK_EVENTS_EXCHANGE,
                routing_key,
                BasicPublishOptions::default(),
                row.payload.as_bytes(),
                BasicProperties::default().with_delivery_mode(2),
            )
            .await;

        match publish {
            Ok(confirm) => {
                if let Err(err) = confirm.await {
                    warn!("Failed publisher confirm for outbox {}: {err}", row.id);
                    continue;
                }
                sqlx::query("UPDATE outbox_messages SET dispatched_at = $1 WHERE id = $2")
                    .bind(Utc::now())
                    .bind(row.id)
                    .execute(pool)
                    .await?;
            }
            Err(err) => {
                warn!("Failed to publish outbox message {}: {err}", row.id);
            }
        }
    }

    Ok(())
}
