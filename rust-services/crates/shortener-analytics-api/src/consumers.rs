use std::time::Duration;

use chrono::Utc;
use futures_util::StreamExt;
use lapin::{
    options::{
        BasicAckOptions, BasicConsumeOptions, BasicNackOptions, BasicQosOptions,
        ExchangeDeclareOptions, QueueBindOptions, QueueDeclareOptions,
    },
    types::{AMQPValue, FieldTable},
    Connection, ConnectionProperties, ExchangeKind,
};
use shortener_contracts::{
    messaging::{
        LINK_CLICKED_ROUTING_KEY, LINK_CLICKS_EXCHANGE, LINK_CREATED_ROUTING_KEY,
        LINK_DELETED_ROUTING_KEY, LINK_EVENTS_EXCHANGE,
    },
    LinkClicked, LinkCreated, LinkDeleted,
};
use sqlx::PgPool;
use tracing::{info, warn};

const CLICKS_QUEUE: &str = "link-clicks.analytics";
const CLICKS_DLX: &str = "link-clicks.dlx";
const CLICKS_DLQ: &str = "link-clicks.analytics.dead-letter";

const OWNERS_QUEUE: &str = "link-events.analytics";
const OWNERS_DLX: &str = "link-events.analytics.dlx";
const OWNERS_DLQ: &str = "link-events.analytics.dead-letter";

/// Consumes `LinkClicked` events from `link-clicks` and records idempotent daily click counts.
pub async fn run_click_event_consumer(pool: PgPool, amqp_url: String) {
    loop {
        match Connection::connect(&amqp_url, ConnectionProperties::default()).await {
            Ok(conn) => {
                info!("ClickEventConsumer connected to RabbitMQ");
                if let Err(err) = consume_clicks(&pool, &conn).await {
                    warn!("ClickEventConsumer ended: {err}");
                }
            }
            Err(err) => {
                warn!("ClickEventConsumer waiting for RabbitMQ: {err}");
            }
        }
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
}

/// Consumes `LinkCreated` and `LinkDeleted` events to maintain the `link_owners` projection.
pub async fn run_link_owner_consumer(pool: PgPool, amqp_url: String) {
    loop {
        match Connection::connect(&amqp_url, ConnectionProperties::default()).await {
            Ok(conn) => {
                info!("LinkOwnerEventConsumer connected to RabbitMQ");
                if let Err(err) = consume_owners(&pool, &conn).await {
                    warn!("LinkOwnerEventConsumer ended: {err}");
                }
            }
            Err(err) => {
                warn!("LinkOwnerEventConsumer waiting for RabbitMQ: {err}");
            }
        }
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
}

async fn consume_clicks(
    pool: &PgPool,
    conn: &Connection,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let channel = conn.create_channel().await?;
    declare_dlx_and_queue(
        &channel,
        LINK_CLICKS_EXCHANGE,
        CLICKS_DLX,
        CLICKS_DLQ,
        CLICKS_QUEUE,
        &[LINK_CLICKED_ROUTING_KEY],
    )
    .await?;

    let mut consumer = channel
        .basic_consume(
            CLICKS_QUEUE,
            "analytics-clicks-consumer",
            BasicConsumeOptions::default(),
            FieldTable::default(),
        )
        .await?;

    while let Some(delivery_result) = consumer.next().await {
        let delivery = delivery_result?;
        let res: Result<(), Box<dyn std::error::Error + Send + Sync>> = async {
            let event: LinkClicked = serde_json::from_slice(&delivery.data)?;
            let day = event.occurred_at.date_naive();

            let mut tx = pool.begin().await?;
            let inserted = sqlx::query(
                "INSERT INTO processed_events (event_id, processed_at) VALUES ($1, $2) ON CONFLICT (event_id) DO NOTHING",
            )
            .bind(event.event_id)
            .bind(Utc::now())
            .execute(&mut *tx)
            .await?;

            if inserted.rows_affected() > 0 {
                sqlx::query(
                    r#"
                    INSERT INTO daily_click_counts (code, date, count)
                    VALUES ($1, $2, 1)
                    ON CONFLICT (code, date) DO UPDATE SET count = daily_click_counts.count + 1
                    "#,
                )
                .bind(&event.code)
                .bind(day)
                .execute(&mut *tx)
                .await?;
            }

            tx.commit().await?;
            Ok(())
        }
        .await;

        ack_or_nack(&delivery, res).await?;
    }

    Ok(())
}

async fn consume_owners(
    pool: &PgPool,
    conn: &Connection,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let channel = conn.create_channel().await?;
    declare_dlx_and_queue(
        &channel,
        LINK_EVENTS_EXCHANGE,
        OWNERS_DLX,
        OWNERS_DLQ,
        OWNERS_QUEUE,
        &[LINK_CREATED_ROUTING_KEY, LINK_DELETED_ROUTING_KEY],
    )
    .await?;

    let mut consumer = channel
        .basic_consume(
            OWNERS_QUEUE,
            "analytics-owners-consumer",
            BasicConsumeOptions::default(),
            FieldTable::default(),
        )
        .await?;

    while let Some(delivery_result) = consumer.next().await {
        let delivery = delivery_result?;
        let routing_key = delivery.routing_key.as_str();

        let res: Result<(), Box<dyn std::error::Error + Send + Sync>> = async {
            match routing_key {
                LINK_CREATED_ROUTING_KEY => {
                    let event: LinkCreated = serde_json::from_slice(&delivery.data)?;
                    if let Some(owner_id) = event.owner_id {
                        sqlx::query(
                            r#"
                            INSERT INTO link_owners (code, owner_id)
                            VALUES ($1, $2)
                            ON CONFLICT (code) DO UPDATE SET owner_id = EXCLUDED.owner_id
                            "#,
                        )
                        .bind(&event.code)
                        .bind(&owner_id)
                        .execute(pool)
                        .await?;
                    }
                }
                LINK_DELETED_ROUTING_KEY => {
                    let event: LinkDeleted = serde_json::from_slice(&delivery.data)?;
                    sqlx::query("DELETE FROM link_owners WHERE code = $1")
                        .bind(&event.code)
                        .execute(pool)
                        .await?;
                }
                other => return Err(format!("Unexpected routing key: {other}").into()),
            }
            Ok(())
        }
        .await;

        ack_or_nack(&delivery, res).await?;
    }

    Ok(())
}

async fn declare_dlx_and_queue(
    channel: &lapin::Channel,
    exchange: &str,
    dlx: &str,
    dlq: &str,
    queue: &str,
    routing_keys: &[&str],
) -> Result<(), lapin::Error> {
    channel
        .exchange_declare(
            exchange,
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
            dlx,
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
            dlq,
            QueueDeclareOptions {
                durable: true,
                ..Default::default()
            },
            FieldTable::default(),
        )
        .await?;

    channel
        .queue_bind(
            dlq,
            dlx,
            "",
            QueueBindOptions::default(),
            FieldTable::default(),
        )
        .await?;

    let mut args = FieldTable::default();
    args.insert(
        "x-dead-letter-exchange".into(),
        AMQPValue::LongString(dlx.into()),
    );

    channel
        .queue_declare(
            queue,
            QueueDeclareOptions {
                durable: true,
                ..Default::default()
            },
            args,
        )
        .await?;

    for rk in routing_keys {
        channel
            .queue_bind(
                queue,
                exchange,
                rk,
                QueueBindOptions::default(),
                FieldTable::default(),
            )
            .await?;
    }

    channel
        .basic_qos(10, BasicQosOptions { global: false })
        .await?;

    Ok(())
}

async fn ack_or_nack(
    delivery: &lapin::message::Delivery,
    result: Result<(), Box<dyn std::error::Error + Send + Sync>>,
) -> Result<(), lapin::Error> {
    match result {
        Ok(()) => delivery.ack(BasicAckOptions::default()).await,
        Err(err) => {
            warn!("Dead-lettering delivery {}: {err}", delivery.delivery_tag);
            delivery
                .nack(BasicNackOptions {
                    multiple: false,
                    requeue: false,
                })
                .await
        }
    }
}
