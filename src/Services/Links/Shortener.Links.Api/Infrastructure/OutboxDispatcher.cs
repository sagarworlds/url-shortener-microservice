using System.Data.Common;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shortener.Contracts;

namespace Shortener.Links.Api.Infrastructure;

/// <summary>
/// Polls for undispatched <see cref="OutboxMessage"/> rows and publishes
/// them to the <c>link-events</c> exchange, marking each dispatched
/// immediately after a successful publish. A crash mid-batch only loses the
/// mark for rows not yet published, which the next poll simply retries —
/// losing a link event isn't acceptable, so a failed publish stops the batch
/// immediately rather than skipping ahead and dispatching later events out of
/// order.
/// </summary>
public sealed class OutboxDispatcher : BackgroundService
{
    private const string ExchangeName = "link-events";
    private const int BatchSize = 50;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly Func<IOutboxSession> _sessionFactory;
    private readonly Func<IConnection> _connectionFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxDispatcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxDispatcher"/> class.
    /// </summary>
    /// <param name="scopeFactory">Creates DI scopes for querying and updating <see cref="LinksDbContext"/>.</param>
    /// <param name="serviceProvider">
    /// Resolves <see cref="IConnection"/> lazily inside <see cref="ExecuteAsync"/>
    /// so an unavailable RabbitMQ broker at startup does not block or crash the host.
    /// </param>
    /// <param name="timeProvider">Provides timestamps for dispatch marks and retry delays.</param>
    /// <param name="logger">Records dispatch and broker recovery diagnostics.</param>
    public OutboxDispatcher(
        IServiceScopeFactory scopeFactory,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILogger<OutboxDispatcher> logger)
        : this(
            () => new EfOutboxSession(scopeFactory),
            serviceProvider.GetRequiredService<IConnection>,
            timeProvider,
            logger)
    {
    }

    internal OutboxDispatcher(
        Func<IOutboxSession> sessionFactory,
        Func<IConnection> connectionFactory,
        TimeProvider timeProvider,
        ILogger<OutboxDispatcher> logger)
    {
        _sessionFactory = sessionFactory;
        _connectionFactory = connectionFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IChannel? channel = null;
        using var timer = new PeriodicTimer(PollInterval, _timeProvider);

        try
        {
            do
            {
                if (channel is { IsOpen: false })
                {
                    await DisposeChannelQuietlyAsync(channel);
                    channel = null;
                }

                channel ??= await AcquireChannelAsync(stoppingToken);

                var channelHealthy = await DispatchPendingAsync(channel, stoppingToken);
                if (!channelHealthy || !channel.IsOpen)
                {
                    await DisposeChannelQuietlyAsync(channel);
                    channel = null;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        finally
        {
            await DisposeChannelQuietlyAsync(channel);
        }
    }

    internal async Task<bool> DispatchPendingAsync(IChannel channel, CancellationToken stoppingToken)
    {
        using var session = _sessionFactory();

        IReadOnlyList<OutboxMessage> pending;
        try
        {
            pending = await session.LoadPendingAsync(BatchSize, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is DbException or TimeoutException)
        {
            _logger.LogWarning(ex, "Failed to query pending outbox messages; will retry next poll");
            return channel.IsOpen;
        }

        foreach (var message in pending)
        {
            string routingKey;
            try
            {
                routingKey = RoutingKeyFor(message.Type);
            }
            catch (InvalidOperationException ex)
            {
                // Stop the batch so later events for the same link cannot overtake an unrecognized event.
                _logger.LogError(
                    ex,
                    "Unknown outbox message type {MessageType} for message {MessageId}; stopping batch to preserve order",
                    message.Type,
                    message.Id);
                return channel.IsOpen;
            }

            try
            {
                var body = Encoding.UTF8.GetBytes(message.Payload);
                var properties = new BasicProperties { Persistent = true };

                await channel.BasicPublishAsync(ExchangeName, routingKey, mandatory: false, properties, body, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && IsTransientRabbitMqException(ex))
            {
                // Stop immediately rather than continuing: skipping a failed LinkCreated and
                // publishing a subsequent LinkDeleted in the same batch reverses event order.
                _logger.LogWarning(
                    ex,
                    "Failed to dispatch outbox message {MessageId}; stopping batch to preserve order and resetting channel",
                    message.Id);
                return false;
            }

            try
            {
                message.MarkDispatched(_timeProvider.GetUtcNow());
                await session.SaveChangesAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is DbUpdateException or DbException or TimeoutException)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to mark outbox message {MessageId} as dispatched; stopping batch to preserve order",
                    message.Id);
                return channel.IsOpen;
            }
        }

        return channel.IsOpen;
    }

    private async Task<IChannel> AcquireChannelAsync(CancellationToken stoppingToken)
    {
        var delay = InitialRetryDelay;

        while (true)
        {
            IChannel? candidate = null;
            try
            {
                var connection = _connectionFactory();
                candidate = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await candidate.ExchangeDeclareAsync(
                    ExchangeName,
                    ExchangeType.Direct,
                    durable: true,
                    autoDelete: false,
                    cancellationToken: stoppingToken);
                return candidate;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && IsTransientRabbitMqException(ex))
            {
                await DisposeChannelQuietlyAsync(candidate);
                _logger.LogWarning(ex, "RabbitMQ unavailable while opening outbox channel; retrying in {RetryDelay}", delay);
                await Task.Delay(delay, _timeProvider, stoppingToken);
                delay = NextDelay(delay);
            }
        }
    }

    private async Task DisposeChannelQuietlyAsync(IChannel? channel)
    {
        if (channel is null)
        {
            return;
        }

        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception ex) when (IsTransientRabbitMqException(ex) || ex is OperationCanceledException)
        {
            _logger.LogDebug(ex, "Ignoring error while disposing faulted RabbitMQ outbox channel");
        }
    }

    private static TimeSpan NextDelay(TimeSpan currentDelay)
    {
        var doubled = TimeSpan.FromTicks(currentDelay.Ticks * 2);
        return doubled > MaxRetryDelay ? MaxRetryDelay : doubled;
    }

    private static bool IsTransientRabbitMqException(Exception ex) =>
        ex is RabbitMQClientException
            or IOException
            or SocketException
            or TimeoutException
            or ObjectDisposedException;

    private static string RoutingKeyFor(string type) => type switch
    {
        nameof(LinkCreated) => "link.created",
        nameof(LinkDeleted) => "link.deleted",
        _ => throw new InvalidOperationException($"Unknown outbox message type: {type}"),
    };

    internal interface IOutboxSession : IDisposable
    {
        Task<IReadOnlyList<OutboxMessage>> LoadPendingAsync(int batchSize, CancellationToken cancellationToken);
        Task SaveChangesAsync(CancellationToken cancellationToken);
    }

    internal sealed class EfOutboxSession(IServiceScopeFactory scopeFactory) : IOutboxSession
    {
        private readonly IServiceScope _scope = scopeFactory.CreateScope();
        private LinksDbContext DbContext => _scope.ServiceProvider.GetRequiredService<LinksDbContext>();

        public async Task<IReadOnlyList<OutboxMessage>> LoadPendingAsync(int batchSize, CancellationToken cancellationToken) =>
            await QueryPending(DbContext.OutboxMessages, batchSize)
                .ToListAsync(cancellationToken);

        // Order strictly by database-assigned SequenceNumber rather than OccurredAt + random EventId
        // so events produced within the same clock tick or under clock skew are never reordered.
        internal static IQueryable<OutboxMessage> QueryPending(IQueryable<OutboxMessage> messages, int batchSize) =>
            messages
                .Where(message => message.DispatchedAt == null)
                .OrderBy(message => message.SequenceNumber)
                .Take(batchSize);

        public Task SaveChangesAsync(CancellationToken cancellationToken) =>
            DbContext.SaveChangesAsync(cancellationToken);

        public void Dispose() => _scope.Dispose();
    }
}
