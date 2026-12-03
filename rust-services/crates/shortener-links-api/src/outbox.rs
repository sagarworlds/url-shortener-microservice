use std::fmt;
use std::time::Duration;

use chrono::Utc;
use lapin::{
    options::{BasicPublishOptions, ConfirmSelectOptions, ExchangeDeclareOptions},
    publisher_confirm::Confirmation,
    types::FieldTable,
    BasicProperties, Channel, Connection, ConnectionProperties, ConnectionState, ExchangeKind,
};
use shortener_contracts::messaging::{
    LINK_CREATED_ROUTING_KEY, LINK_DELETED_ROUTING_KEY, LINK_EVENTS_EXCHANGE,
};
use sqlx::{FromRow, PgPool};
use tracing::{error, info, warn};
use uuid::Uuid;

const POLL_INTERVAL: Duration = Duration::from_secs(2);
const INITIAL_RECONNECT_DELAY: Duration = Duration::from_secs(3);
const MAX_RECONNECT_DELAY: Duration = Duration::from_secs(30);
const BACKOFF_RESET_AFTER: Duration = Duration::from_secs(10);
// `id ASC` provides a deterministic tie-breaker when multiple events share the
// same `occurred_at` timestamp (matching the .NET OutboxDispatcher ordering).
const PENDING_OUTBOX_QUERY: &str = r#"
        SELECT id, type, payload
        FROM outbox_messages
        WHERE dispatched_at IS NULL
        ORDER BY occurred_at ASC, id ASC
        LIMIT 50
        "#;

#[derive(Debug, FromRow)]
struct OutboxRow {
    id: Uuid,
    #[sqlx(rename = "type")]
    event_type: String,
    payload: String,
}

#[derive(Debug)]
enum DispatchError {
    Database(sqlx::Error),
    Amqp(lapin::Error),
    Disconnected(&'static str),
}

impl DispatchError {
    fn should_reconnect(&self) -> bool {
        matches!(self, Self::Amqp(_) | Self::Disconnected(_))
    }
}

impl fmt::Display for DispatchError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Database(err) => write!(f, "database error: {err}"),
            Self::Amqp(err) => write!(f, "AMQP error: {err}"),
            Self::Disconnected(reason) => write!(f, "{reason}"),
        }
    }
}

impl std::error::Error for DispatchError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            Self::Database(err) => Some(err),
            Self::Amqp(err) => Some(err),
            Self::Disconnected(_) => None,
        }
    }
}

impl From<sqlx::Error> for DispatchError {
    fn from(err: sqlx::Error) -> Self {
        Self::Database(err)
    }
}

impl From<lapin::Error> for DispatchError {
    fn from(err: lapin::Error) -> Self {
        Self::Amqp(err)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ConfirmationDisposition {
    Dispatched,
    Retry,
    Reconnect,
}

fn evaluate_confirmation<E: fmt::Display>(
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

fn reconnect_backoff(attempt: u32) -> Duration {
    let shift = attempt.min(10);
    let factor = 1u32 << shift;
    INITIAL_RECONNECT_DELAY
        .saturating_mul(factor)
        .min(MAX_RECONNECT_DELAY)
}

fn routing_key_for(event_type: &str) -> Option<&'static str> {
    match event_type {
        "LinkCreated" => Some(LINK_CREATED_ROUTING_KEY),
        "LinkDeleted" => Some(LINK_DELETED_ROUTING_KEY),
        _ => None,
    }
}

fn is_amqp_connected(conn: &Connection, channel: &Channel) -> bool {
    conn.status().state() == ConnectionState::Connected && channel.status().connected()
}

/// Polls `outbox_messages` every 2 seconds and publishes undispatched events
/// to the `link-events` RabbitMQ exchange, reconnecting with bounded backoff
/// whenever the RabbitMQ connection or channel fails.
pub async fn run_outbox_dispatcher(pool: PgPool, amqp_url: String) {
    let mut attempt: u32 = 0;
    loop {
        match Connection::connect(&amqp_url, ConnectionProperties::default()).await {
            Ok(conn) => {
                info!("OutboxDispatcher connected to RabbitMQ");
                let connected_at = tokio::time::Instant::now();
                if let Err(err) = dispatch_loop(&pool, &conn).await {
                    warn!("OutboxDispatcher channel loop ended: {err}");
                }
                // Reset backoff only after a sustained healthy session so flapping
                // connections do not spin in a tight reconnect loop.
                if connected_at.elapsed() >= BACKOFF_RESET_AFTER {
                    attempt = 0;
                }
            }
            Err(err) => {
                warn!("OutboxDispatcher waiting for RabbitMQ: {err}");
            }
        }

        let delay = reconnect_backoff(attempt);
        attempt = attempt.saturating_add(1);
        tokio::time::sleep(delay).await;
    }
}

async fn dispatch_loop(pool: &PgPool, conn: &Connection) -> Result<(), DispatchError> {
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

    run_dispatch_session(
        || dispatch_pending(pool, &channel),
        || is_amqp_connected(conn, &channel),
        POLL_INTERVAL,
    )
    .await
}

async fn run_dispatch_session<F, Fut, C>(
    mut poll_fn: F,
    is_connected: C,
    poll_interval: Duration,
) -> Result<(), DispatchError>
where
    F: FnMut() -> Fut,
    Fut: std::future::Future<Output = Result<(), DispatchError>>,
    C: Fn() -> bool,
{
    let mut interval = tokio::time::interval(poll_interval);
    interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);

    loop {
        interval.tick().await;
        if !is_connected() {
            return Err(DispatchError::Disconnected(
                "RabbitMQ connection or channel is closed",
            ));
        }

        match poll_fn().await {
            Ok(()) => {}
            Err(err) if err.should_reconnect() => return Err(err),
            Err(err) => {
                error!("OutboxDispatcher poll failed: {err}");
            }
        }

        if !is_connected() {
            return Err(DispatchError::Disconnected(
                "RabbitMQ connection or channel closed during poll",
            ));
        }
    }
}

async fn dispatch_pending(pool: &PgPool, channel: &Channel) -> Result<(), DispatchError> {
    let pending = sqlx::query_as::<_, OutboxRow>(PENDING_OUTBOX_QUERY)
        .fetch_all(pool)
        .await?;

    dispatch_batch(
        pending,
        |id, routing_key, payload| publish_row(channel, id, routing_key, payload),
        |id| mark_dispatched(pool, id),
    )
    .await
}

async fn dispatch_batch<P, PublishFut, M, MarkFut>(
    pending: Vec<OutboxRow>,
    mut publish_fn: P,
    mut mark_dispatched_fn: M,
) -> Result<(), DispatchError>
where
    P: FnMut(Uuid, &'static str, String) -> PublishFut,
    PublishFut: std::future::Future<Output = Result<ConfirmationDisposition, DispatchError>>,
    M: FnMut(Uuid) -> MarkFut,
    MarkFut: std::future::Future<Output = Result<(), DispatchError>>,
{
    for row in pending {
        let Some(routing_key) = routing_key_for(&row.event_type) else {
            // Stop the batch so later events cannot overtake an unrecognized event.
            warn!(
                "Unknown outbox message type '{}' for message {}; stopping batch to preserve order",
                row.event_type, row.id
            );
            return Ok(());
        };

        let id = row.id;
        match publish_fn(id, routing_key, row.payload).await? {
            ConfirmationDisposition::Dispatched => {
                mark_dispatched_fn(id).await?;
            }
            ConfirmationDisposition::Retry => {
                // Stop immediately rather than continuing: skipping an unconfirmed
                // event and publishing a subsequent event reverses FIFO order.
                warn!(
                    "Stopping outbox batch at message {id} for retry on next poll to preserve order"
                );
                return Ok(());
            }
            ConfirmationDisposition::Reconnect => {
                return Err(DispatchError::Disconnected(
                    "RabbitMQ channel/confirm requires reconnect",
                ));
            }
        }
    }

    Ok(())
}

async fn publish_row(
    channel: &Channel,
    id: Uuid,
    routing_key: &'static str,
    payload: String,
) -> Result<ConfirmationDisposition, DispatchError> {
    let confirm = channel
        .basic_publish(
            LINK_EVENTS_EXCHANGE,
            routing_key,
            BasicPublishOptions::default(),
            payload.as_bytes(),
            BasicProperties::default().with_delivery_mode(2),
        )
        .await
        .map_err(|err| {
            warn!("Failed to publish outbox message {id}: {err}");
            DispatchError::Amqp(err)
        })?;

    let confirmation = confirm.await;
    match evaluate_confirmation(id, confirmation.as_ref(), channel.status().connected()) {
        ConfirmationDisposition::Reconnect => match confirmation {
            Err(err) => Err(DispatchError::Amqp(err)),
            Ok(_) => Err(DispatchError::Disconnected(
                "RabbitMQ channel/confirm requires reconnect",
            )),
        },
        disposition => Ok(disposition),
    }
}

async fn mark_dispatched(pool: &PgPool, id: Uuid) -> Result<(), DispatchError> {
    sqlx::query("UPDATE outbox_messages SET dispatched_at = $1 WHERE id = $2")
        .bind(Utc::now())
        .bind(id)
        .execute(pool)
        .await?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
    use std::sync::Mutex;

    use super::*;

    fn eval(confirmation: Result<Confirmation, &str>, connected: bool) -> ConfirmationDisposition {
        evaluate_confirmation(Uuid::new_v4(), confirmation.as_ref(), connected)
    }

    fn outbox_row(id: Uuid, event_type: &str, payload: &str) -> OutboxRow {
        OutboxRow {
            id,
            event_type: event_type.to_string(),
            payload: payload.to_string(),
        }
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

    #[test]
    fn reconnect_backoff_doubles_and_caps_at_max() {
        assert_eq!(reconnect_backoff(0), Duration::from_secs(3));
        assert_eq!(reconnect_backoff(1), Duration::from_secs(6));
        assert_eq!(reconnect_backoff(2), Duration::from_secs(12));
        assert_eq!(reconnect_backoff(3), Duration::from_secs(24));
        assert_eq!(reconnect_backoff(4), MAX_RECONNECT_DELAY);
        assert_eq!(reconnect_backoff(10), MAX_RECONNECT_DELAY);
        assert_eq!(reconnect_backoff(u32::MAX), MAX_RECONNECT_DELAY);
    }

    #[test]
    fn routing_key_for_maps_known_events_and_rejects_unknown() {
        assert_eq!(
            routing_key_for("LinkCreated"),
            Some(LINK_CREATED_ROUTING_KEY)
        );
        assert_eq!(
            routing_key_for("LinkDeleted"),
            Some(LINK_DELETED_ROUTING_KEY)
        );
        assert_eq!(routing_key_for("UnknownEvent"), None);
    }

    #[test]
    fn dispatch_error_distinguishes_db_and_amqp_reconnect() {
        let db_err = DispatchError::Database(sqlx::Error::PoolTimedOut);
        assert!(!db_err.should_reconnect());

        let disconnected = DispatchError::Disconnected("channel closed");
        assert!(disconnected.should_reconnect());
    }

    #[tokio::test]
    async fn run_dispatch_session_exits_when_connection_drops_while_idle() {
        let poll_calls = AtomicUsize::new(0);
        let status_checks = AtomicUsize::new(0);

        let err = run_dispatch_session(
            || {
                poll_calls.fetch_add(1, Ordering::SeqCst);
                async { Ok(()) }
            },
            || status_checks.fetch_add(1, Ordering::SeqCst) < 2,
            Duration::from_millis(1),
        )
        .await
        .expect_err("session should exit when connection closes");

        assert!(err.should_reconnect());
        assert_eq!(poll_calls.load(Ordering::SeqCst), 1);
    }

    #[tokio::test]
    async fn run_dispatch_session_continues_on_database_error_and_exits_on_disconnect() {
        let calls = AtomicUsize::new(0);

        let err = run_dispatch_session(
            || {
                let n = calls.fetch_add(1, Ordering::SeqCst);
                async move {
                    match n {
                        0 => Err(DispatchError::Database(sqlx::Error::PoolTimedOut)),
                        1 => Ok(()),
                        _ => Err(DispatchError::Disconnected("publish failed")),
                    }
                }
            },
            || true,
            Duration::from_millis(1),
        )
        .await
        .expect_err("session should exit on AMQP/disconnect failure");

        assert!(err.should_reconnect());
        assert_eq!(calls.load(Ordering::SeqCst), 3);
    }

    #[tokio::test]
    async fn run_dispatch_session_exits_if_connection_drops_during_database_error() {
        let connected = AtomicBool::new(true);

        let err = run_dispatch_session(
            || {
                connected.store(false, Ordering::SeqCst);
                async { Err(DispatchError::Database(sqlx::Error::PoolTimedOut)) }
            },
            || connected.load(Ordering::SeqCst),
            Duration::from_millis(1),
        )
        .await
        .expect_err("session should exit if connection dropped during DB failure");

        assert!(err.should_reconnect());
    }

    #[test]
    fn pending_outbox_query_orders_by_occurred_at_and_id_tie_breaker() {
        assert!(PENDING_OUTBOX_QUERY.contains("WHERE dispatched_at IS NULL"));
        assert!(PENDING_OUTBOX_QUERY.contains("ORDER BY occurred_at ASC, id ASC"));
    }

    #[tokio::test]
    async fn dispatch_batch_dispatches_all_messages_in_order_when_acked() {
        let id1 = Uuid::new_v4();
        let id2 = Uuid::new_v4();
        let rows = vec![
            outbox_row(id1, "LinkCreated", r#"{"code":"abc"}"#),
            outbox_row(id2, "LinkDeleted", r#"{"code":"abc"}"#),
        ];

        let published = Mutex::new(Vec::<(Uuid, &'static str, String)>::new());
        let dispatched = Mutex::new(Vec::<Uuid>::new());

        let result = dispatch_batch(
            rows,
            |id, routing_key, payload| {
                published.lock().unwrap().push((id, routing_key, payload));
                async { Ok(ConfirmationDisposition::Dispatched) }
            },
            |id| {
                dispatched.lock().unwrap().push(id);
                async { Ok(()) }
            },
        )
        .await;

        assert!(result.is_ok());
        assert_eq!(
            *published.lock().unwrap(),
            vec![
                (id1, LINK_CREATED_ROUTING_KEY, r#"{"code":"abc"}"#.to_string()),
                (id2, LINK_DELETED_ROUTING_KEY, r#"{"code":"abc"}"#.to_string()),
            ]
        );
        assert_eq!(*dispatched.lock().unwrap(), vec![id1, id2]);
    }

    #[tokio::test]
    async fn dispatch_batch_stops_on_retry_without_publishing_or_marking_subsequent_messages() {
        let id1 = Uuid::new_v4();
        let id2 = Uuid::new_v4();
        let id3 = Uuid::new_v4();
        let rows = vec![
            outbox_row(id1, "LinkCreated", r#"{"code":"abc"}"#),
            outbox_row(id2, "LinkDeleted", r#"{"code":"abc"}"#),
            outbox_row(id3, "LinkCreated", r#"{"code":"xyz"}"#),
        ];

        let published = Mutex::new(Vec::<(Uuid, &'static str, String)>::new());
        let dispatched = Mutex::new(Vec::<Uuid>::new());

        let result = dispatch_batch(
            rows,
            |id, routing_key, payload| {
                published.lock().unwrap().push((id, routing_key, payload));
                async move {
                    if id == id1 {
                        Ok(ConfirmationDisposition::Retry)
                    } else {
                        Ok(ConfirmationDisposition::Dispatched)
                    }
                }
            },
            |id| {
                dispatched.lock().unwrap().push(id);
                async { Ok(()) }
            },
        )
        .await;

        assert!(result.is_ok());
        assert_eq!(
            *published.lock().unwrap(),
            vec![(id1, LINK_CREATED_ROUTING_KEY, r#"{"code":"abc"}"#.to_string())]
        );
        assert!(dispatched.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn dispatch_batch_stops_on_retry_mid_batch_preserving_earlier_dispatches_and_order() {
        let id1 = Uuid::new_v4();
        let id2 = Uuid::new_v4();
        let id3 = Uuid::new_v4();
        let rows = vec![
            outbox_row(id1, "LinkCreated", r#"{"code":"first"}"#),
            outbox_row(id2, "LinkCreated", r#"{"code":"second"}"#),
            outbox_row(id3, "LinkDeleted", r#"{"code":"second"}"#),
        ];

        let published = Mutex::new(Vec::<Uuid>::new());
        let dispatched = Mutex::new(Vec::<Uuid>::new());

        let result = dispatch_batch(
            rows,
            |id, _routing_key, _payload| {
                published.lock().unwrap().push(id);
                async move {
                    if id == id2 {
                        Ok(ConfirmationDisposition::Retry)
                    } else {
                        Ok(ConfirmationDisposition::Dispatched)
                    }
                }
            },
            |id| {
                dispatched.lock().unwrap().push(id);
                async { Ok(()) }
            },
        )
        .await;

        assert!(result.is_ok());
        assert_eq!(*published.lock().unwrap(), vec![id1, id2]);
        assert_eq!(*dispatched.lock().unwrap(), vec![id1]);
    }

    #[tokio::test]
    async fn dispatch_batch_stops_on_unknown_event_type_without_skipping_ahead() {
        let id1 = Uuid::new_v4();
        let id2 = Uuid::new_v4();
        let rows = vec![
            outbox_row(id1, "UnknownEvent", r#"{"code":"abc"}"#),
            outbox_row(id2, "LinkCreated", r#"{"code":"abc"}"#),
        ];

        let published = Mutex::new(Vec::<Uuid>::new());
        let dispatched = Mutex::new(Vec::<Uuid>::new());

        let result = dispatch_batch(
            rows,
            |id, _routing_key, _payload| {
                published.lock().unwrap().push(id);
                async { Ok(ConfirmationDisposition::Dispatched) }
            },
            |id| {
                dispatched.lock().unwrap().push(id);
                async { Ok(()) }
            },
        )
        .await;

        assert!(result.is_ok());
        assert!(published.lock().unwrap().is_empty());
        assert!(dispatched.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn dispatch_batch_stops_and_errors_on_reconnect_disposition() {
        let id1 = Uuid::new_v4();
        let id2 = Uuid::new_v4();
        let rows = vec![
            outbox_row(id1, "LinkCreated", r#"{"code":"abc"}"#),
            outbox_row(id2, "LinkDeleted", r#"{"code":"abc"}"#),
        ];

        let published = Mutex::new(Vec::<Uuid>::new());
        let dispatched = Mutex::new(Vec::<Uuid>::new());

        let err = dispatch_batch(
            rows,
            |id, _routing_key, _payload| {
                published.lock().unwrap().push(id);
                async { Ok(ConfirmationDisposition::Reconnect) }
            },
            |id| {
                dispatched.lock().unwrap().push(id);
                async { Ok(()) }
            },
        )
        .await
        .expect_err("reconnect disposition should stop batch with error");

        assert!(err.should_reconnect());
        assert_eq!(*published.lock().unwrap(), vec![id1]);
        assert!(dispatched.lock().unwrap().is_empty());
    }
}
