using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shortener.Analytics.Api.Application;
using Shortener.Contracts;

namespace Shortener.Analytics.Api.Infrastructure;

/// <summary>
/// Consumes <see cref="LinkClicked"/> events published to the
/// <c>link-clicks</c> exchange. Declares its own queue, dead-letter
/// exchange/queue and binding, since it owns them; the exchange itself is
/// declared idempotently here too, since Redirect (the producer) may not
/// have started first.
/// </summary>
public sealed class ClickEventConsumer : BackgroundService
{
    private const string ExchangeName = "link-clicks";
    private const string RoutingKey = "link.clicked";
    private const string QueueName = "link-clicks.analytics";
    private const string DeadLetterExchangeName = "link-clicks.dlx";
    private const string DeadLetterQueueName = "link-clicks.analytics.dead-letter";
    private const ushort PrefetchCount = 10;

    private readonly Func<IConnection> _connectionFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ClickEventConsumer> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClickEventConsumer"/> class.
    /// </summary>
    /// <param name="serviceProvider">
    /// Resolves <see cref="IConnection"/> lazily inside <see cref="ExecuteAsync"/>
    /// so an unavailable RabbitMQ broker at startup never blocks or crashes the host.
    /// </param>
    /// <param name="scopeFactory">Creates DI scopes for resolving <see cref="RecordClickHandler"/>.</param>
    /// <param name="timeProvider">Provides retry delays when reconnecting to RabbitMQ.</param>
    /// <param name="logger">Records delivery processing and broker recovery diagnostics.</param>
    public ClickEventConsumer(
        IServiceProvider serviceProvider,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<ClickEventConsumer> logger)
        : this(
            serviceProvider.GetRequiredService<IConnection>,
            scopeFactory,
            timeProvider,
            logger)
    {
    }

    internal ClickEventConsumer(
        Func<IConnection> connectionFactory,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<ClickEventConsumer> logger)
    {
        _connectionFactory = connectionFactory;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        RabbitMqChannelResilience.RunConsumerAsync(
            _connectionFactory,
            ConfigureConsumerAsync,
            _timeProvider,
            _logger,
            nameof(ClickEventConsumer),
            stoppingToken);

    private async Task ConfigureConsumerAsync(IChannel channel, CancellationToken stoppingToken)
    {
        await channel.ExchangeDeclareAsync(
            ExchangeName,
            ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: stoppingToken);

        await channel.ExchangeDeclareAsync(
            DeadLetterExchangeName,
            ExchangeType.Fanout,
            durable: true,
            autoDelete: false,
            cancellationToken: stoppingToken);

        await channel.QueueDeclareAsync(
            DeadLetterQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: stoppingToken);
        await channel.QueueBindAsync(
            DeadLetterQueueName,
            DeadLetterExchangeName,
            routingKey: string.Empty,
            cancellationToken: stoppingToken);

        await channel.QueueDeclareAsync(
            QueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-dead-letter-exchange"] = DeadLetterExchangeName },
            cancellationToken: stoppingToken);
        await channel.QueueBindAsync(QueueName, ExchangeName, RoutingKey, cancellationToken: stoppingToken);

        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: PrefetchCount, global: false, cancellationToken: stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleDeliveryAsync(channel, delivery, stoppingToken);

        await channel.BasicConsumeAsync(QueueName, autoAck: false, consumer: consumer, cancellationToken: stoppingToken);
    }

    private async Task HandleDeliveryAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken stoppingToken)
    {
        // This is the consumer's equivalent of the HTTP GlobalExceptionHandler:
        // the one sanctioned catch-all, whose job is to turn any failure
        // (bad payload, a transient DB error, anything) into a defined
        // outcome — dead-lettering the message — rather than losing the
        // delivery's ack/nack decision or crashing the background service.
        try
        {
            var clickEvent = JsonSerializer.Deserialize<LinkClicked>(delivery.Body.Span)
                ?? throw new InvalidOperationException("Message body deserialized to null.");

            using var scope = _scopeFactory.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<RecordClickHandler>();
            await handler.HandleAsync(clickEvent, stoppingToken);

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process click event; dead-lettering delivery {DeliveryTag}", delivery.DeliveryTag);
            try
            {
                if (channel.IsOpen)
                {
                    await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, cancellationToken: stoppingToken);
                }
            }
            catch (Exception nackEx) when (!stoppingToken.IsCancellationRequested && RabbitMqChannelResilience.IsTransientException(nackEx))
            {
                _logger.LogWarning(nackEx, "Failed to dead-letter delivery {DeliveryTag} because RabbitMQ channel is unavailable", delivery.DeliveryTag);
            }
        }
    }
}
