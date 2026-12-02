use std::time::Duration;

use chrono::Utc;
use lapin::{
    options::{BasicPublishOptions, ConfirmSelectOptions, ExchangeDeclareOptions},
    publisher_confirm::Confirmation,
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
    // Enable publisher confirms so `confirm.await` waits for broker Ack/Nack
    // instead of resolving immediately to `Confirmation::NotRequested`.
    channel
        .confirm_select(ConfirmSelectOptions::default())
        .await?;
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
        if !channel.status().connected() {
            return Err("OutboxDispatcher channel is no longer connected".into());
        }
        match dispatch_pending(pool, &channel).await {
            Ok(ChannelHealth::Healthy) => {}
            Ok(ChannelHealth::NeedsReconnect) => {
                return Err("OutboxDispatcher channel requires reconnect".into());
            }
            Err(err) => {
                error!("OutboxDispatcher poll failed: {err}");
                if !channel.status().connected() {
                    return Err(err);
                }
            }
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ChannelHealth {
    Healthy,
    NeedsReconnect,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ConfirmationDisposition {
    Dispatched,
    Retry,
    Reconnect,
}

fn evaluate_confirmation<E: std::fmt::Display>(
    message_id: Uuid,
    confirmation: Result<&Confirmation, E>,
    channel_connected: bool,
) -> ConfirmationDisposition {
    match confirmation {
        Ok(Confirmation::Ack(_)) => ConfirmationDisposition::Dispatched,
        Ok(Confirmation::Nack(returned)) => {
            warn!(
                "Broker nacked outbox message {message_id} (returned={})",
                returned.is_some()
            );
            if channel_connected {
                ConfirmationDisposition::Retry
            } else {
                ConfirmationDisposition::Reconnect
            }
        }
        Ok(Confirmation::NotRequested) => {
            warn!(
                "Publisher confirms were not active for outbox message {message_id}; reconnecting channel"
            );
            ConfirmationDisposition::Reconnect
        }
        Err(err) => {
            warn!("Failed publisher confirm for outbox {message_id}: {err}");
            if channel_connected {
                ConfirmationDisposition::Retry
            } else {
                ConfirmationDisposition::Reconnect
            }
        }
    }
}

async fn dispatch_pending(
    pool: &PgPool,
    channel: &lapin::Channel,
) -> Result<ChannelHealth, Box<dyn std::error::Error + Send + Sync>> {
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

        let confirm = match publish {
            Ok(confirm) => confirm,
            Err(err) => {
                warn!("Failed to publish outbox message {}: {err}", row.id);
                if !channel.status().connected() {
                    return Ok(ChannelHealth::NeedsReconnect);
                }
                continue;
            }
        };

        let confirmation = confirm.await;
        match evaluate_confirmation(row.id, confirmation.as_ref(), channel.status().connected()) {
            ConfirmationDisposition::Dispatched => {
                sqlx::query("UPDATE outbox_messages SET dispatched_at = $1 WHERE id = $2")
                    .bind(Utc::now())
                    .bind(row.id)
                    .execute(pool)
                    .await?;
            }
            ConfirmationDisposition::Retry => continue,
            ConfirmationDisposition::Reconnect => return Ok(ChannelHealth::NeedsReconnect),
        }
    }

    Ok(ChannelHealth::Healthy)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn eval(confirmation: Result<Confirmation, &str>, connected: bool) -> ConfirmationDisposition {
        evaluate_confirmation(Uuid::new_v4(), confirmation.as_ref(), connected)
    }

    #[test]
    fn evaluate_confirmation_ack_marks_dispatched() {
        assert_eq!(
            eval(Ok(Confirmation::Ack(None)), true),
            ConfirmationDisposition::Dispatched
        );
    }

    #[test]
    fn evaluate_confirmation_nack_never_marks_dispatched() {
        assert_eq!(
            eval(Ok(Confirmation::Nack(None)), true),
            ConfirmationDisposition::Retry
        );
        assert_eq!(
            eval(Ok(Confirmation::Nack(None)), false),
            ConfirmationDisposition::Reconnect
        );
    }

    #[test]
    fn evaluate_confirmation_not_requested_triggers_reconnect() {
        assert_eq!(
            eval(Ok(Confirmation::NotRequested), true),
            ConfirmationDisposition::Reconnect
        );
    }

    #[test]
    fn evaluate_confirmation_error_respects_channel_state() {
        assert_eq!(
            eval(Err("channel error"), true),
            ConfirmationDisposition::Retry
        );
        assert_eq!(
            eval(Err("channel closed"), false),
            ConfirmationDisposition::Reconnect
        );
    }
}
