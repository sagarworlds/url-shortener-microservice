use std::time::Duration;

use chrono::Utc;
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

pub fn readmodel_key(code: &str) -> String {
    format!("readmodel:link:{code}")
}

/// Drains the bounded click channel and publishes `LinkClicked` events to RabbitMQ.
pub async fn run_click_forwarder(mut rx: mpsc::Receiver<LinkClicked>, amqp_url: String) {
    loop {
        match Connection::connect(&amqp_url, ConnectionProperties::default()).await {
            Ok(conn) => {
                info!("ClickEventForwarder connected to RabbitMQ");
                if let Err(err) = forward_loop(&mut rx, &conn).await {
                    warn!("ClickEventForwarder loop ended: {err}");
                }
            }
            Err(err) => {
                warn!("ClickEventForwarder waiting for RabbitMQ: {err}");
                tokio::time::sleep(Duration::from_secs(3)).await;
            }
        }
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

    while let Some(event) = rx.recv().await {
        let payload = serde_json::to_vec(&event)?;
        if let Err(err) = channel
            .basic_publish(
                LINK_CLICKS_EXCHANGE,
                LINK_CLICKED_ROUTING_KEY,
                BasicPublishOptions::default(),
                &payload,
                BasicProperties::default().with_delivery_mode(2),
            )
            .await
        {
            warn!("Failed to publish click event for {}: {err}", event.code);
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
                        let remaining = (expires_at - Utc::now()).num_seconds();
                        if remaining <= 0 {
                            let _: () = redis.del(&key).await?;
                        } else {
                            let _: () = redis.set_ex(&key, &event.url, remaining as u64).await?;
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
