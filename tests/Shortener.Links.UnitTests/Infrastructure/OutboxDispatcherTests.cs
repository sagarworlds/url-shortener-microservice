using System.Net.Sockets;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Shortener.Contracts;
using Shortener.Links.Api.Infrastructure;

namespace Shortener.Links.UnitTests.Infrastructure;

/// <summary>Unit tests for <see cref="OutboxDispatcher"/>.</summary>
public class OutboxDispatcherTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Verifies that a publish failure on the first message stops the batch so later messages are not dispatched out of order.</summary>
    [Fact]
    public async Task DispatchPendingAsync_FirstMessagePublishFails_StopsBatchWithoutPublishingSecondMessage()
    {
        var created = OutboxMessage.For(new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, BaseTime));
        var deleted = OutboxMessage.For(new LinkDeleted(Guid.NewGuid(), "myalias", BaseTime.AddSeconds(1)));

        var session = new FakeOutboxSession([created, deleted]);
        var channel = FakeChannelProxy.Create();
        channel.PublishHandler = (routingKey, _) =>
        {
            if (routingKey == "link.created")
            {
                throw new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "Channel closed"));
            }
        };

        var dispatcher = new OutboxDispatcher(
            () => session,
            () => FakeConnectionProxy.Create(channel.Proxy),
            TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);

        var channelHealthy = await dispatcher.DispatchPendingAsync(channel.Proxy, CancellationToken.None);

        Assert.False(channelHealthy);
        Assert.Equal(["link.created"], channel.AttemptedRoutingKeys);
        Assert.Empty(channel.PublishedRoutingKeys);
        Assert.Null(created.DispatchedAt);
        Assert.Null(deleted.DispatchedAt);
        Assert.Equal(0, session.SaveChangesCount);
    }

    /// <summary>Verifies that after a transient first-message failure, the subsequent poll dispatches both messages in OccurredAt order.</summary>
    [Fact]
    public async Task DispatchPendingAsync_FirstMessageFailsThenRecovers_NextPollPublishesInOrder()
    {
        var created = OutboxMessage.For(new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, BaseTime));
        var deleted = OutboxMessage.For(new LinkDeleted(Guid.NewGuid(), "myalias", BaseTime.AddSeconds(1)));
        var session = new FakeOutboxSession([created, deleted]);

        var failFirstAttempt = true;
        var channel = FakeChannelProxy.Create();
        channel.PublishHandler = (_, _) =>
        {
            if (failFirstAttempt)
            {
                failFirstAttempt = false;
                throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
            }
        };

        var dispatcher = new OutboxDispatcher(
            () => session,
            () => FakeConnectionProxy.Create(channel.Proxy),
            TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);

        var firstHealthy = await dispatcher.DispatchPendingAsync(channel.Proxy, CancellationToken.None);
        var secondHealthy = await dispatcher.DispatchPendingAsync(channel.Proxy, CancellationToken.None);

        Assert.False(firstHealthy);
        Assert.True(secondHealthy);
        Assert.Equal(["link.created", "link.deleted"], channel.PublishedRoutingKeys);
        Assert.NotNull(created.DispatchedAt);
        Assert.NotNull(deleted.DispatchedAt);
        Assert.Equal(2, session.SaveChangesCount);
    }

    /// <summary>Verifies that a persistence failure marking the first message as dispatched stops the batch before publishing the second message.</summary>
    [Fact]
    public async Task DispatchPendingAsync_SaveChangesFailsOnFirstMessage_StopsBatchWithoutPublishingSecondMessage()
    {
        var created = OutboxMessage.For(new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, BaseTime));
        var deleted = OutboxMessage.For(new LinkDeleted(Guid.NewGuid(), "myalias", BaseTime.AddSeconds(1)));
        var session = new FakeOutboxSession([created, deleted])
        {
            ThrowOnSave = new DbUpdateException("transient db error"),
        };

        var channel = FakeChannelProxy.Create();
        var dispatcher = new OutboxDispatcher(
            () => session,
            () => FakeConnectionProxy.Create(channel.Proxy),
            TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);

        var channelHealthy = await dispatcher.DispatchPendingAsync(channel.Proxy, CancellationToken.None);

        Assert.True(channelHealthy);
        Assert.Equal(["link.created"], channel.PublishedRoutingKeys);
        Assert.Equal(0, session.SaveChangesCount);
    }

    /// <summary>Verifies that startup retries with exponential backoff when RabbitMQ is unreachable and dispatches once available.</summary>
    [Fact]
    public async Task ExecuteAsync_RabbitMqUnavailableAtStartup_RetriesWithBackoffAndDispatchesOnceAvailable()
    {
        var created = OutboxMessage.For(new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, BaseTime));
        var deleted = OutboxMessage.For(new LinkDeleted(Guid.NewGuid(), "myalias", BaseTime.AddSeconds(1)));
        var session = new FakeOutboxSession([created, deleted]);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = FakeChannelProxy.Create();
        channel.PublishHandler = (routingKey, _) =>
        {
            if (routingKey == "link.deleted")
            {
                dispatched.TrySetResult();
            }
        };

        var connectionAttempts = 0;
        var channelCreateAttempts = 0;
        var connection = FakeConnectionProxy.Create(() =>
        {
            channelCreateAttempts++;
            if (channelCreateAttempts == 1)
            {
                throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
            }

            return channel.Proxy;
        });

        var timeProvider = new ImmediateTimeProvider();
        var dispatcher = new OutboxDispatcher(
            () => session,
            () =>
            {
                connectionAttempts++;
                if (connectionAttempts <= 2)
                {
                    throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
                }

                return connection;
            },
            timeProvider,
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(cts.Token);
        await dispatched.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(4, connectionAttempts);
        Assert.Equal(2, channelCreateAttempts);
        Assert.Equal(1, channel.ExchangeDeclareCount);
        Assert.Equal(["link.created", "link.deleted"], channel.PublishedRoutingKeys);
        Assert.True(timeProvider.RecordedDelays.Count >= 3);
        Assert.Equal(TimeSpan.FromSeconds(1), timeProvider.RecordedDelays[0]);
        Assert.Equal(TimeSpan.FromSeconds(2), timeProvider.RecordedDelays[1]);
        Assert.Equal(TimeSpan.FromSeconds(4), timeProvider.RecordedDelays[2]);
    }

    /// <summary>Verifies that a closed channel mid-run is disposed and recreated on the next poll without losing message ordering.</summary>
    [Fact]
    public async Task ExecuteAsync_ChannelClosesDuringPublish_RecreatesChannelAndDispatchesInOrder()
    {
        var created = OutboxMessage.For(new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, BaseTime));
        var deleted = OutboxMessage.For(new LinkDeleted(Guid.NewGuid(), "myalias", BaseTime.AddSeconds(1)));
        var session = new FakeOutboxSession([created, deleted]);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstChannel = FakeChannelProxy.Create();
        firstChannel.PublishHandler = (_, _) =>
        {
            firstChannel.IsOpen = false;
            throw new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "Closed"));
        };

        var secondChannel = FakeChannelProxy.Create();
        secondChannel.PublishHandler = (routingKey, _) =>
        {
            if (routingKey == "link.deleted")
            {
                dispatched.TrySetResult();
            }
        };

        var channelCount = 0;
        var connection = FakeConnectionProxy.Create(() =>
        {
            channelCount++;
            return channelCount == 1 ? firstChannel.Proxy : secondChannel.Proxy;
        });

        var dispatcher = new OutboxDispatcher(
            () => session,
            () => connection,
            new ImmediateTimeProvider(),
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(cts.Token);
        await dispatched.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(2, channelCount);
        Assert.True(firstChannel.Disposed);
        Assert.Empty(firstChannel.PublishedRoutingKeys);
        Assert.Equal(1, secondChannel.ExchangeDeclareCount);
        Assert.Equal(["link.created", "link.deleted"], secondChannel.PublishedRoutingKeys);
    }

    /// <summary>
    /// Verifies that events created in the same clock tick (identical <c>OccurredAt</c>)
    /// are dispatched in <see cref="OutboxMessage.SequenceNumber"/> order even when the
    /// later event has a lexicographically smaller <see cref="OutboxMessage.Id"/>.
    /// </summary>
    [Fact]
    public async Task DispatchPendingAsync_SameOccurredAtAndReverseGuidOrder_DispatchesInSequenceOrder()
    {
        var createdId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var deletedId = new Guid("00000000-0000-0000-0000-000000000001");
        Assert.True(deletedId.CompareTo(createdId) < 0);

        var created = OutboxMessage
            .For(new LinkCreated(createdId, "myalias", "https://example.com", null, BaseTime))
            .WithSequenceNumber(1);
        var deleted = OutboxMessage
            .For(new LinkDeleted(deletedId, "myalias", BaseTime))
            .WithSequenceNumber(2);

        // Pass in reverse order to prove QueryPending sorts by SequenceNumber rather than list order, OccurredAt, or Id.
        var session = new FakeOutboxSession([deleted, created]);
        var channel = FakeChannelProxy.Create();
        var dispatcher = new OutboxDispatcher(
            () => session,
            () => FakeConnectionProxy.Create(channel.Proxy),
            TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);

        var channelHealthy = await dispatcher.DispatchPendingAsync(channel.Proxy, CancellationToken.None);

        Assert.True(channelHealthy);
        Assert.Equal(["link.created", "link.deleted"], channel.PublishedRoutingKeys);
        Assert.NotNull(created.DispatchedAt);
        Assert.NotNull(deleted.DispatchedAt);
    }

    /// <summary>
    /// Verifies that causal <see cref="OutboxMessage.SequenceNumber"/> order wins even if
    /// clock skew causes a later event to carry an earlier <c>OccurredAt</c> timestamp.
    /// </summary>
    [Fact]
    public async Task DispatchPendingAsync_DeletedHasEarlierOccurredAtThanCreated_DispatchesInSequenceOrder()
    {
        var created = OutboxMessage
            .For(new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, BaseTime.AddMilliseconds(5)))
            .WithSequenceNumber(1);
        var deleted = OutboxMessage
            .For(new LinkDeleted(Guid.NewGuid(), "myalias", BaseTime))
            .WithSequenceNumber(2);

        var session = new FakeOutboxSession([deleted, created]);
        var channel = FakeChannelProxy.Create();
        var dispatcher = new OutboxDispatcher(
            () => session,
            () => FakeConnectionProxy.Create(channel.Proxy),
            TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);

        var channelHealthy = await dispatcher.DispatchPendingAsync(channel.Proxy, CancellationToken.None);

        Assert.True(channelHealthy);
        Assert.Equal(["link.created", "link.deleted"], channel.PublishedRoutingKeys);
    }

    private sealed class FakeOutboxSession : OutboxDispatcher.IOutboxSession
    {
        private readonly IReadOnlyList<OutboxMessage> _store;

        public FakeOutboxSession(IReadOnlyList<OutboxMessage> store)
        {
            var nextSequence = store.Select(m => m.SequenceNumber).DefaultIfEmpty(0).Max();
            foreach (var message in store)
            {
                if (message.SequenceNumber == 0)
                {
                    message.WithSequenceNumber(++nextSequence);
                }
            }

            _store = store;
        }

        public Exception? ThrowOnSave { get; set; }
        public int SaveChangesCount { get; private set; }

        public Task<IReadOnlyList<OutboxMessage>> LoadPendingAsync(int batchSize, CancellationToken cancellationToken)
        {
            IReadOnlyList<OutboxMessage> pending = OutboxDispatcher.EfOutboxSession
                .QueryPending(_store.AsQueryable(), batchSize)
                .ToList();
            return Task.FromResult(pending);
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            if (ThrowOnSave is not null)
            {
                throw ThrowOnSave;
            }

            SaveChangesCount++;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private sealed class ImmediateTimeProvider : TimeProvider
    {
        public List<TimeSpan> RecordedDelays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ImmediateTimer(callback, state, dueTime, period == Timeout.InfiniteTimeSpan ? RecordedDelays : null);

        private sealed class ImmediateTimer : ITimer
        {
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private readonly List<TimeSpan>? _recordedDelays;
            private int _disposed;

            public ImmediateTimer(TimerCallback callback, object? state, TimeSpan dueTime, List<TimeSpan>? recordedDelays)
            {
                _callback = callback;
                _state = state;
                _recordedDelays = recordedDelays;
                Schedule(dueTime);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Schedule(dueTime);
                return true;
            }

            private void Schedule(TimeSpan dueTime)
            {
                if (Volatile.Read(ref _disposed) == 1 || dueTime == Timeout.InfiniteTimeSpan)
                {
                    return;
                }

                if (_recordedDelays is not null)
                {
                    lock (_recordedDelays)
                    {
                        _recordedDelays.Add(dueTime);
                    }
                }

                _ = Task.Run(() =>
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        _callback(_state);
                    }
                });
            }

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private class FakeConnectionProxy : DispatchProxy
    {
        private Func<IChannel> _createChannel = null!;

        public static IConnection Create(IChannel channel) => Create(() => channel);

        public static IConnection Create(Func<IChannel> createChannel)
        {
            var proxy = Create<IConnection, FakeConnectionProxy>();
            ((FakeConnectionProxy)(object)proxy)._createChannel = createChannel;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IConnection.CreateChannelAsync) => Task.FromResult(_createChannel()),
            $"get_{nameof(IConnection.IsOpen)}" => true,
            nameof(IDisposable.Dispose) => null,
            nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
            _ => throw new NotSupportedException($"Unexpected IConnection call: {targetMethod?.Name}"),
        };
    }

    private class FakeChannelProxy : DispatchProxy
    {
        public IChannel Proxy => (IChannel)(object)this;
        public bool IsOpen { get; set; } = true;
        public bool Disposed { get; private set; }
        public int ExchangeDeclareCount { get; private set; }
        public List<string> AttemptedRoutingKeys { get; } = [];
        public List<string> PublishedRoutingKeys { get; } = [];
        public Action<string, ReadOnlyMemory<byte>>? PublishHandler { get; set; }

        public static FakeChannelProxy Create() => (FakeChannelProxy)(object)Create<IChannel, FakeChannelProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case $"get_{nameof(IChannel.IsOpen)}":
                    return IsOpen;

                case nameof(IChannel.ExchangeDeclareAsync):
                    ExchangeDeclareCount++;
                    return Task.CompletedTask;

                case nameof(IChannel.BasicPublishAsync):
                {
                    var routingKey = (string)args![1]!;
                    var body = (ReadOnlyMemory<byte>)args[4]!;
                    AttemptedRoutingKeys.Add(routingKey);
                    PublishHandler?.Invoke(routingKey, body);
                    PublishedRoutingKeys.Add(routingKey);
                    return ValueTask.CompletedTask;
                }

                case nameof(IDisposable.Dispose):
                    Disposed = true;
                    return null;

                case nameof(IAsyncDisposable.DisposeAsync):
                    Disposed = true;
                    return ValueTask.CompletedTask;

                default:
                    throw new NotSupportedException($"Unexpected IChannel call: {targetMethod?.Name}");
            }
        }
    }
}
