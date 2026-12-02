using System.Text.Json;
using System.Threading.Channels;
using RabbitMQ.Client;
using Shortener.Contracts;

namespace Shortener.Redirect.Api.Infrastructure;

/// <summary>
/// Drains <see cref="ChannelClickPublisher"/>'s channel and publishes each
/// event to the <c>link-clicks</c> exchange. The redirect hot path never
/// waits on this: it only ever touches the channel.
/// </summary>
public sealed class ClickEventForwarder : BackgroundService
{
    private const string ExchangeName = "link-clicks";
    private const string RoutingKey = "link.clicked";

    private readonly ChannelReader<LinkClicked> _reader;
    private readonly Func<IConnection> _connectionFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ClickEventForwarder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClickEventForwarder"/> class.
    /// </summary>
    /// <param name="reader">Reads buffered <see cref="LinkClicked"/> events from the in-memory channel.</param>
    /// <param name="serviceProvider">
    /// Resolves <see cref="IConnection"/> lazily inside <see cref="ExecuteAsync"/>
    /// so an unavailable RabbitMQ broker at startup never prevents Redirect from starting.
    /// </param>
    /// <param name="timeProvider">Provides time and retry delays when reconnecting to RabbitMQ.</param>
    /// <param name="logger">Records publish and broker recovery diagnostics.</param>
    public ClickEventForwarder(
        ChannelReader<LinkClicked> reader,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILogger<ClickEventForwarder> logger)
        : this(
            reader,
            serviceProvider.GetRequiredService<IConnection>,
            timeProvider,
            logger)
    {
    }

    internal ClickEventForwarder(
        ChannelReader<LinkClicked> reader,
        Func<IConnection> connectionFactory,
        TimeProvider timeProvider,
        ILogger<ClickEventForwarder> logger)
    {
        _reader = reader;
        _connectionFactory = connectionFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IChannel? channel = null;

        try
        {
            channel = await AcquireChannelAsync(stoppingToken);

            await foreach (var clickEvent in _reader.ReadAllAsync(stoppingToken))
            {
                if (channel is not { IsOpen: true })
                {
                    await RabbitMqChannelResilience.DisposeQuietlyAsync(channel, _logger);
                    channel = await AcquireChannelAsync(stoppingToken);
                }

                try
                {
                    var body = JsonSerializer.SerializeToUtf8Bytes(clickEvent);
                    var properties = new BasicProperties { Persistent = true };

                    await channel.BasicPublishAsync(ExchangeName, RoutingKey, mandatory: false, properties, body, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested && RabbitMqChannelResilience.IsTransientException(ex))
                {
                    // Best-effort, matching IClickPublisher: losing an occasional
                    // click is acceptable, so log, reset the broken channel, and keep
                    // draining rather than crash the forwarder loop.
                    _logger.LogWarning(ex, "Failed to publish click event for code {Code}; resetting RabbitMQ channel", clickEvent.Code);
                    await RabbitMqChannelResilience.DisposeQuietlyAsync(channel, _logger);
                    channel = null;
                }
            }
        }
        finally
        {
            await RabbitMqChannelResilience.DisposeQuietlyAsync(channel, _logger);
        }
    }

    private Task<IChannel> AcquireChannelAsync(CancellationToken stoppingToken) =>
        RabbitMqChannelResilience.AcquireChannelAsync(
            _connectionFactory,
            DeclareExchangeAsync,
            _timeProvider,
            _logger,
            nameof(ClickEventForwarder),
            stoppingToken);

    private static Task DeclareExchangeAsync(IChannel channel, CancellationToken stoppingToken) =>
        // Declared idempotently here too: Analytics (the consumer) may not
        // have started first.
        channel.ExchangeDeclareAsync(
            ExchangeName,
            ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: stoppingToken);
}
