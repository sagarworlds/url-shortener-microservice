use std::{future::Future, pin::Pin, time::Duration};

use chrono::{DateTime, Utc};
use futures_util::StreamExt;
use lapin::{
    options::{
        BasicAckOptions, BasicConsumeOptions, BasicNackOptions, BasicPublishOptions,
        BasicQosOptions, ExchangeDeclareOptions, QueueBindOptions, QueueDeclareOptions,
    },
    types::{AMQPValue, FieldTable},
    BasicProperties, Connection, ConnectionProperties, ExchangeKind,
};
use redis::{aio::ConnectionManager, AsyncCommands};
use shortener_contracts::{
    messaging::{
        LINK_CLICKED_ROUTING_KEY, LINK_CLICKS_EXCHANGE, LINK_CREATED_ROUTING_KEY,
        LINK_DELETED_ROUTING_KEY, LINK_EVENTS_EXCHANGE,
    },
    LinkClicked, LinkCreated, LinkDeleted,
};
use tokio::sync::mpsc;
use tracing::{info, warn};

const REDIRECT_QUEUE: &str = "link-events.redirect";
const DLX_EXCHANGE: &str = "link-events.dlx";
const DLQ_QUEUE: &str = "link-events.redirect.dead-letter";
const RECONNECT_DELAY: Duration = Duration::from_secs(3);

pub fn readmodel_key(code: &str) -> String {
    format!("readmodel:link:{code}")
}

/// Computes the Redis `SET EX` TTL in whole seconds for an expiring link at `now`.
///
/// Returns `None` when `expires_at <= now` (already expired, so any stale entry
/// must be deleted). Positive sub-second remaining lifetimes are rounded up to
/// at least `1` second because `SET EX` only accepts positive integer seconds
/// and truncating toward zero would prematurely delete valid links.
fn compute_readmodel_ttl_seconds(expires_at: DateTime<Utc>, now: DateTime<Utc>) -> Option<u64> {
    if expires_at <= now {
        return None;
    }

    // `expires_at > now` guarantees a positive delta; clamp on `u64` overflow
    // and round fractional seconds up so positive sub-second TTLs stay >= 1s.
    match (expires_at - now).to_std() {
        Ok(remaining) => {
            let secs = remaining.as_secs();
            let rounded = if remaining.subsec_nanos() > 0 {
                secs.saturating_add(1)
            } else {
                secs
            };
            Some(rounded.max(1))
        }
        Err(_) => Some(u64::MAX),
    }
}

trait ForwardSession: Send {
    fn forward<'a>(
        &'a mut self,
        rx: &'a mut mpsc::Receiver<LinkClicked>,
    ) -> Pin<
        Box<dyn Future<Output = Result<(), Box<dyn std::error::Error + Send + Sync>>> + Send + 'a>,
    >;
}

struct LapinForwardSession {
    conn: Connection,
}

impl ForwardSession for LapinForwardSession {
    fn forward<'a>(
        &'a mut self,
        rx: &'a mut mpsc::Receiver<LinkClicked>,
    ) -> Pin<
        Box<dyn Future<Output = Result<(), Box<dyn std::error::Error + Send + Sync>>> + Send + 'a>,
    > {
        Box::pin(forward_loop(rx, &self.conn))
    }
}

/// Drains the bounded click channel and publishes `LinkClicked` events to RabbitMQ.
pub async fn run_click_forwarder(rx: mpsc::Receiver<LinkClicked>, amqp_url: String) {
    run_click_forwarder_with(rx, RECONNECT_DELAY, || {
        let amqp_url = amqp_url.clone();
        async move {
            Connection::connect(&amqp_url, ConnectionProperties::default())
                .await
                .map(|conn| LapinForwardSession { conn })
        }
    })
    .await;
}

async fn run_click_forwarder_with<C, Fut, S, E>(
    mut rx: mpsc::Receiver<LinkClicked>,
    reconnect_delay: Duration,
    mut connect: C,
) where
    C: FnMut() -> Fut,
    Fut: Future<Output = Result<S, E>>,
    S: ForwardSession,
    E: std::fmt::Display,
{
    loop {
        if rx.is_closed() && rx.is_empty() {
            info!("ClickEventForwarder channel closed; shutting down");
            break;
        }

        match connect().await {
            Ok(mut session) => {
                info!("ClickEventForwarder connected to RabbitMQ");
                match session.forward(&mut rx).await {
                    Ok(()) => {
                        info!("ClickEventForwarder channel closed; shutting down");
                        break;
                    }
                    Err(err) => {
                        warn!("ClickEventForwarder loop ended: {err}");
                    }
                }
            }
            Err(err) => {
                warn!("ClickEventForwarder waiting for RabbitMQ: {err}");
            }
        }

        if rx.is_closed() && rx.is_empty() {
            info!("ClickEventForwarder channel closed; shutting down");
            break;
        }

        tokio::time::sleep(reconnect_delay).await;
    }
}

async fn forward_loop(
    rx: &mut mpsc::Receiver<LinkClicked>,
    conn: &Connection,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let channel = conn.create_channel().await?;
    channel
        .exchange_declare(
            LINK_CLICKS_EXCHANGE,
            ExchangeKind::Direct,
            ExchangeDeclareOptions {
                durable: true,
                auto_delete: false,
                ..Default::default()
            },
            FieldTable::default(),
        )
        .await?;

    let channel_for_check = channel.clone();
    forward_events(
        rx,
        move || channel_for_check.status().connected(),
        move |payload| {
            let channel = channel.clone();
            async move {
                channel
                    .basic_publish(
                        LINK_CLICKS_EXCHANGE,
                        LINK_CLICKED_ROUTING_KEY,
                        BasicPublishOptions::default(),
                        &payload,
                        BasicProperties::default().with_delivery_mode(2),
                    )
                    .await?;
                Ok(())
            }
        },
    )
    .await
}

async fn forward_events<C, P, Fut>(
    rx: &mut mpsc::Receiver<LinkClicked>,
    mut is_connected: C,
    mut publish: P,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>>
where
    C: FnMut() -> bool,
    P: FnMut(Vec<u8>) -> Fut,
    Fut: Future<Output = Result<(), Box<dyn std::error::Error + Send + Sync>>>,
{
    while let Some(event) = rx.recv().await {
        if !is_connected() {
            warn!(
                "ClickEventForwarder channel is disconnected before publishing {}",
                event.code
            );
            return Err("RabbitMQ channel is not connected".into());
        }

        let payload = serde_json::to_vec(&event)?;
        if let Err(err) = publish(payload).await {
            warn!("Failed to publish click event for {}: {err}", event.code);
            return Err(err);
        }

        if !is_connected() {
            warn!(
                "ClickEventForwarder channel disconnected after publishing {}",
                event.code
            );
            return Err("RabbitMQ channel disconnected after publish".into());
        }
    }

    Ok(())
}

/// Consumes `LinkCreated` and `LinkDeleted` events and updates the Redis read model.
pub async fn run_link_event_consumer(redis: ConnectionManager, amqp_url: String) {
    loop {
        match Connection::connect(&amqp_url, ConnectionProperties::default()).await {
            Ok(conn) => {
                info!("LinkEventConsumer (Redirect) connected to RabbitMQ");
                if let Err(err) = consume_loop(redis.clone(), &conn).await {
                    warn!("LinkEventConsumer (Redirect) ended: {err}");
                }
            }
            Err(err) => {
                warn!("LinkEventConsumer (Redirect) waiting for RabbitMQ: {err}");
            }
        }
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
}

async fn consume_loop(
    mut redis: ConnectionManager,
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

    channel
        .exchange_declare(
            DLX_EXCHANGE,
            ExchangeKind::Fanout,
            ExchangeDeclareOptions {
                durable: true,
                auto_delete: false,
                ..Default::default()
            },
            FieldTable::default(),
        )
        .await?;

    channel
        .queue_declare(
            DLQ_QUEUE,
            QueueDeclareOptions {
                durable: true,
                ..Default::default()
            },
            FieldTable::default(),
        )
        .await?;

    channel
        .queue_bind(
            DLQ_QUEUE,
            DLX_EXCHANGE,
            "",
            QueueBindOptions::default(),
            FieldTable::default(),
        )
        .await?;

    let mut args = FieldTable::default();
    args.insert(
        "x-dead-letter-exchange".into(),
        AMQPValue::LongString(DLX_EXCHANGE.into()),
    );

    channel
        .queue_declare(
            REDIRECT_QUEUE,
            QueueDeclareOptions {
                durable: true,
                ..Default::default()
            },
            args,
        )
        .await?;

    channel
        .queue_bind(
            REDIRECT_QUEUE,
            LINK_EVENTS_EXCHANGE,
            LINK_CREATED_ROUTING_KEY,
            QueueBindOptions::default(),
            FieldTable::default(),
        )
        .await?;

    channel
        .queue_bind(
            REDIRECT_QUEUE,
            LINK_EVENTS_EXCHANGE,
            LINK_DELETED_ROUTING_KEY,
            QueueBindOptions::default(),
            FieldTable::default(),
        )
        .await?;

    channel
        .basic_qos(10, BasicQosOptions { global: false })
        .await?;

    let mut consumer = channel
        .basic_consume(
            REDIRECT_QUEUE,
            "redirect-consumer",
            BasicConsumeOptions::default(),
            FieldTable::default(),
        )
        .await?;

    while let Some(delivery_result) = consumer.next().await {
        let delivery = delivery_result?;
        let routing_key = delivery.routing_key.as_str();

        let handled: Result<(), Box<dyn std::error::Error + Send + Sync>> = async {
            match routing_key {
                LINK_CREATED_ROUTING_KEY => {
                    let event: LinkCreated = serde_json::from_slice(&delivery.data)?;
                    let key = readmodel_key(&event.code);
                    if let Some(expires_at) = event.expires_at {
                        match compute_readmodel_ttl_seconds(expires_at, Utc::now()) {
                            Some(ttl_seconds) => {
                                let _: () = redis.set_ex(&key, &event.url, ttl_seconds).await?;
                            }
                            None => {
                                let _: () = redis.del(&key).await?;
                            }
                        }
                    } else {
                        let _: () = redis.set(&key, &event.url).await?;
                    }
                }
                LINK_DELETED_ROUTING_KEY => {
                    let event: LinkDeleted = serde_json::from_slice(&delivery.data)?;
                    let _: () = redis.del(readmodel_key(&event.code)).await?;
                }
                other => {
                    return Err(format!("Unexpected routing key: {other}").into());
                }
            }
            Ok(())
        }
        .await;

        match handled {
            Ok(()) => {
                delivery.ack(BasicAckOptions::default()).await?;
            }
            Err(err) => {
                warn!("Dead-lettering delivery {}: {err}", delivery.delivery_tag);
                delivery
                    .nack(BasicNackOptions {
                        multiple: false,
                        requeue: false,
                    })
                    .await?;
            }
        }
    }

    Ok(())
}

#[cfg(test)]
mod tests {
    use std::sync::{
        atomic::{AtomicUsize, Ordering},
        Arc,
    };

    use uuid::Uuid;

    use super::*;

    struct MockSession {
        should_fail_first_publish: bool,
        is_connected: bool,
        published: Arc<tokio::sync::Mutex<Vec<String>>>,
        on_publish: Option<mpsc::UnboundedSender<String>>,
    }

    impl ForwardSession for MockSession {
        fn forward<'a>(
            &'a mut self,
            rx: &'a mut mpsc::Receiver<LinkClicked>,
        ) -> Pin<
            Box<
                dyn Future<Output = Result<(), Box<dyn std::error::Error + Send + Sync>>>
                    + Send
                    + 'a,
            >,
        > {
            Box::pin(async move {
                let mut fail_next = self.should_fail_first_publish;
                let is_connected = self.is_connected;
                let published = self.published.clone();
                let on_publish = self.on_publish.clone();

                forward_events(
                    rx,
                    move || is_connected,
                    move |payload| {
                        let published = published.clone();
                        let on_publish = on_publish.clone();
                        let fail_this = fail_next;
                        fail_next = false;
                        async move {
                            if fail_this {
                                return Err("simulated publish failure".into());
                            }
                            let event: LinkClicked = serde_json::from_slice(&payload)?;
                            published.lock().await.push(event.code.clone());
                            if let Some(tx) = on_publish {
                                let _ = tx.send(event.code);
                            }
                            Ok(())
                        }
                    },
                )
                .await
            })
        }
    }

    fn sample_click(code: &str) -> LinkClicked {
        LinkClicked {
            event_id: Uuid::new_v4(),
            code: code.to_string(),
            occurred_at: Utc::now(),
            referrer: None,
        }
    }

    #[tokio::test]
    async fn forward_events_publish_failure_returns_error_for_reconnect() {
        let (tx, mut rx) = mpsc::channel(8);
        tx.send(sample_click("first")).await.unwrap();
        tx.send(sample_click("second")).await.unwrap();

        let result = forward_events(
            &mut rx,
            || true,
            |_payload| async { Err("publish failed".into()) },
        )
        .await;

        assert!(result.is_err());
        let remaining = rx.try_recv().unwrap();
        assert_eq!(remaining.code, "second");
    }

    #[tokio::test]
    async fn forward_events_disconnected_channel_returns_error_before_publish() {
        let (tx, mut rx) = mpsc::channel(8);
        tx.send(sample_click("first")).await.unwrap();
        let publish_calls = Arc::new(AtomicUsize::new(0));
        let publish_calls_clone = publish_calls.clone();

        let result = forward_events(
            &mut rx,
            || false,
            move |_payload| {
                publish_calls_clone.fetch_add(1, Ordering::SeqCst);
                async { Ok(()) }
            },
        )
        .await;

        assert!(result.is_err());
        assert_eq!(publish_calls.load(Ordering::SeqCst), 0);
    }

    #[tokio::test]
    async fn forward_events_channel_closed_returns_ok_after_draining() {
        let (tx, mut rx) = mpsc::channel(8);
        tx.send(sample_click("one")).await.unwrap();
        tx.send(sample_click("two")).await.unwrap();
        drop(tx);

        let published = Arc::new(tokio::sync::Mutex::new(Vec::new()));
        let published_clone = published.clone();

        let result = forward_events(
            &mut rx,
            || true,
            move |payload| {
                let published = published_clone.clone();
                async move {
                    let event: LinkClicked = serde_json::from_slice(&payload)?;
                    published.lock().await.push(event.code);
                    Ok(())
                }
            },
        )
        .await;

        assert!(result.is_ok());
        assert_eq!(published.lock().await.as_slice(), ["one", "two"]);
    }

    #[tokio::test]
    async fn run_click_forwarder_with_reconnects_after_publish_failure_and_applies_backoff() {
        let (tx, rx) = mpsc::channel(8);
        tx.send(sample_click("first")).await.unwrap();
        tx.send(sample_click("second")).await.unwrap();

        let attempts = Arc::new(AtomicUsize::new(0));
        let published = Arc::new(tokio::sync::Mutex::new(Vec::new()));
        let (pub_tx, mut pub_rx) = mpsc::unbounded_channel();

        let start = std::time::Instant::now();
        let attempts_clone = attempts.clone();
        let published_clone = published.clone();
        let handle = tokio::spawn(async move {
            run_click_forwarder_with(rx, Duration::from_millis(25), move || {
                let attempt = attempts_clone.fetch_add(1, Ordering::SeqCst) + 1;
                let published = published_clone.clone();
                let pub_tx = pub_tx.clone();
                async move {
                    match attempt {
                        1 => Ok(MockSession {
                            should_fail_first_publish: true,
                            is_connected: true,
                            published,
                            on_publish: Some(pub_tx),
                        }),
                        2 => Err("broker restarting"),
                        _ => Ok(MockSession {
                            should_fail_first_publish: false,
                            is_connected: true,
                            published,
                            on_publish: Some(pub_tx),
                        }),
                    }
                }
            })
            .await;
        });

        let forwarded_code = pub_rx.recv().await.unwrap();
        assert_eq!(forwarded_code, "second");
        drop(tx);
        handle.await.unwrap();

        assert_eq!(attempts.load(Ordering::SeqCst), 3);
        assert_eq!(published.lock().await.as_slice(), ["second"]);
        assert!(start.elapsed() >= Duration::from_millis(45));
    }

    #[tokio::test]
    async fn run_click_forwarder_with_exits_cleanly_without_sleeping_when_rx_closed() {
        let (tx, rx) = mpsc::channel(8);
        drop(tx);

        let connect_calls = Arc::new(AtomicUsize::new(0));
        let connect_calls_clone = connect_calls.clone();
        let start = std::time::Instant::now();

        run_click_forwarder_with(rx, Duration::from_secs(10), move || {
            connect_calls_clone.fetch_add(1, Ordering::SeqCst);
            async { Err::<MockSession, _>("should not connect") }
        })
        .await;

        assert_eq!(connect_calls.load(Ordering::SeqCst), 0);
        assert!(start.elapsed() < Duration::from_secs(1));
    }

    #[tokio::test]
    async fn run_click_forwarder_with_exits_without_sleeping_when_rx_closes_after_connect_error() {
        let (tx, rx) = mpsc::channel(8);
        let mut tx_opt = Some(tx);

        let connect_calls = Arc::new(AtomicUsize::new(0));
        let connect_calls_clone = connect_calls.clone();
        let start = std::time::Instant::now();

        run_click_forwarder_with(rx, Duration::from_secs(10), move || {
            connect_calls_clone.fetch_add(1, Ordering::SeqCst);
            tx_opt.take();
            async { Err::<MockSession, _>("connection refused") }
        })
        .await;

        assert_eq!(connect_calls.load(Ordering::SeqCst), 1);
        assert!(start.elapsed() < Duration::from_secs(1));
    }

    #[test]
    fn compute_readmodel_ttl_seconds_expired_returns_none() {
        let now = Utc::now();

        assert_eq!(
            compute_readmodel_ttl_seconds(now - chrono::Duration::seconds(5), now),
            None
        );
        assert_eq!(
            compute_readmodel_ttl_seconds(now - chrono::Duration::milliseconds(1), now),
            None
        );
        assert_eq!(compute_readmodel_ttl_seconds(now, now), None);
    }

    #[test]
    fn compute_readmodel_ttl_seconds_sub_second_positive_rounds_up_to_one_second() {
        let now = Utc::now();

        for ms in [1_i64, 500, 999] {
            let expires_at = now + chrono::Duration::milliseconds(ms);
            assert_eq!(compute_readmodel_ttl_seconds(expires_at, now), Some(1));
        }

        let sub_ms = now + chrono::Duration::microseconds(500);
        assert_eq!(compute_readmodel_ttl_seconds(sub_ms, now), Some(1));
    }

    #[test]
    fn compute_readmodel_ttl_seconds_exact_and_fractional_seconds_round_up() {
        let now = Utc::now();

        assert_eq!(
            compute_readmodel_ttl_seconds(now + chrono::Duration::seconds(1), now),
            Some(1)
        );
        assert_eq!(
            compute_readmodel_ttl_seconds(now + chrono::Duration::milliseconds(1001), now),
            Some(2)
        );
        assert_eq!(
            compute_readmodel_ttl_seconds(now + chrono::Duration::seconds(60), now),
            Some(60)
        );
    }

    #[test]
    fn compute_readmodel_ttl_seconds_over_24_hours_preserves_full_remaining_ttl() {
        let now = Utc::now();
        // Unlike M1's CacheAsideLinkResolver, the M3 read model is the sole source
        // of truth for Redirect and must not artificially cap TTLs at 24 hours.
        let expires_at = now + chrono::Duration::hours(48);

        assert_eq!(
            compute_readmodel_ttl_seconds(expires_at, now),
            Some(48 * 3600)
        );
    }
}
