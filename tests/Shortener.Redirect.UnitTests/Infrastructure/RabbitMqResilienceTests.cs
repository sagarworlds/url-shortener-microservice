using System.Net.Sockets;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Shortener.Contracts;
using Shortener.Redirect.Api.Application;
using Shortener.Redirect.Api.Infrastructure;

namespace Shortener.Redirect.UnitTests.Infrastructure;

/// <summary>Unit tests covering RabbitMQ startup retry and channel recovery in Redirect background services.</summary>
public class RabbitMqResilienceTests
{
    /// <summary>Verifies <see cref="LinkEventConsumer"/> retries with backoff when RabbitMQ is unavailable at startup.</summary>
    [Fact]
    public async Task LinkEventConsumer_RabbitMqUnavailableAtStartup_RetriesAndStartsConsumingOnceAvailable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = FakeChannelProxy.Create();
        channel.OnBasicConsume = () => consuming.TrySetResult();

        var attempts = 0;
        var connection = FakeConnectionProxy.Create(() => channel.Proxy);
        var timeProvider = new ImmediateTimeProvider();

        var consumer = new LinkEventConsumer(
            () =>
            {
                attempts++;
                if (attempts <= 2)
                {
                    throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
                }

                return connection;
            },
            new StubReadModelStore(),
            timeProvider,
            NullLogger<LinkEventConsumer>.Instance);

        await consumer.StartAsync(cts.Token);
        await consuming.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await consumer.StopAsync(CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Equal(1, channel.BasicConsumeCount);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], timeProvider.RecordedDelays);
    }

    /// <summary>Verifies <see cref="LinkEventConsumer"/> recreates its channel if the active channel shuts down unexpectedly.</summary>
    [Fact]
    public async Task LinkEventConsumer_ChannelShutsDownUnexpectedly_RecreatesChannelAndResumesConsuming()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var firstConsuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConsuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstChannel = FakeChannelProxy.Create();
        firstChannel.OnBasicConsume = () => firstConsuming.TrySetResult();

        var secondChannel = FakeChannelProxy.Create();
        secondChannel.OnBasicConsume = () => secondConsuming.TrySetResult();

        var channelCount = 0;
        var connection = FakeConnectionProxy.Create(() =>
        {
            channelCount++;
            return channelCount == 1 ? firstChannel.Proxy : secondChannel.Proxy;
        });

        var consumer = new LinkEventConsumer(
            () => connection,
            new StubReadModelStore(),
            new ImmediateTimeProvider(),
            NullLogger<LinkEventConsumer>.Instance);

        await consumer.StartAsync(cts.Token);
        await firstConsuming.Task.WaitAsync(cts.Token);

        await firstChannel.TriggerShutdownAsync();
        await secondConsuming.Task.WaitAsync(cts.Token);

        cts.Cancel();
        await consumer.StopAsync(CancellationToken.None);

        Assert.Equal(2, channelCount);
        Assert.True(firstChannel.Disposed);
        Assert.Equal(1, secondChannel.BasicConsumeCount);
    }

    /// <summary>Verifies <see cref="ClickEventForwarder"/> retries startup connection failures and forwards buffered clicks once connected.</summary>
    [Fact]
    public async Task ClickEventForwarder_RabbitMqUnavailableAtStartup_RetriesAndPublishesBufferedClicks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var clickChannel = Channel.CreateBounded<LinkClicked>(10);
        await clickChannel.Writer.WriteAsync(new LinkClicked(Guid.NewGuid(), "aB3xY9z", DateTimeOffset.UtcNow, null), cts.Token);

        var rabbitChannel = FakeChannelProxy.Create();
        rabbitChannel.PublishHandler = () => published.TrySetResult();

        var attempts = 0;
        var connection = FakeConnectionProxy.Create(() => rabbitChannel.Proxy);
        var timeProvider = new ImmediateTimeProvider();

        var forwarder = new ClickEventForwarder(
            clickChannel.Reader,
            () =>
            {
                attempts++;
                if (attempts <= 2)
                {
                    throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
                }

                return connection;
            },
            timeProvider,
            NullLogger<ClickEventForwarder>.Instance);

        await forwarder.StartAsync(cts.Token);
        await published.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await forwarder.StopAsync(CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Equal(1, rabbitChannel.PublishedCount);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], timeProvider.RecordedDelays);
    }

    /// <summary>Verifies <see cref="ClickEventForwarder"/> recreates a closed channel on subsequent click events instead of failing permanently.</summary>
    [Fact]
    public async Task ClickEventForwarder_ChannelClosedDuringPublish_RecreatesChannelForSubsequentClick()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var secondPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var clickChannel = Channel.CreateBounded<LinkClicked>(10);
        await clickChannel.Writer.WriteAsync(new LinkClicked(Guid.NewGuid(), "first", DateTimeOffset.UtcNow, null), cts.Token);
        await clickChannel.Writer.WriteAsync(new LinkClicked(Guid.NewGuid(), "second", DateTimeOffset.UtcNow, null), cts.Token);

        var firstChannel = FakeChannelProxy.Create();
        firstChannel.PublishHandler = () =>
        {
            firstChannel.IsOpen = false;
            throw new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "Channel closed"));
        };

        var secondChannel = FakeChannelProxy.Create();
        secondChannel.PublishHandler = () => secondPublished.TrySetResult();

        var channelCount = 0;
        var connection = FakeConnectionProxy.Create(() =>
        {
            channelCount++;
            return channelCount == 1 ? firstChannel.Proxy : secondChannel.Proxy;
        });

        var forwarder = new ClickEventForwarder(
            clickChannel.Reader,
            () => connection,
            new ImmediateTimeProvider(),
            NullLogger<ClickEventForwarder>.Instance);

        await forwarder.StartAsync(cts.Token);
        await secondPublished.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await forwarder.StopAsync(CancellationToken.None);

        Assert.Equal(2, channelCount);
        Assert.True(firstChannel.Disposed);
        Assert.Equal(0, firstChannel.PublishedCount);
        Assert.Equal(1, secondChannel.PublishedCount);
    }

    private sealed class StubReadModelStore : IReadModelStore
    {
        public Task<string?> GetAsync(string code, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task SetAsync(string code, string destinationUrl, TimeSpan? ttl, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(string code, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ImmediateTimeProvider : TimeProvider
    {
        public List<TimeSpan> RecordedDelays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ImmediateTimer(callback, state, dueTime, RecordedDelays);

        private sealed class ImmediateTimer : ITimer
        {
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private readonly List<TimeSpan> _recordedDelays;
            private int _disposed;

            public ImmediateTimer(TimerCallback callback, object? state, TimeSpan dueTime, List<TimeSpan> recordedDelays)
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

                lock (_recordedDelays)
                {
                    _recordedDelays.Add(dueTime);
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
        private event AsyncEventHandler<ShutdownEventArgs>? ChannelShutdownAsync;

        public IChannel Proxy => (IChannel)(object)this;
        public bool IsOpen { get; set; } = true;
        public bool Disposed { get; private set; }
        public int BasicConsumeCount { get; private set; }
        public int PublishedCount { get; private set; }
        public Action? OnBasicConsume { get; set; }
        public Action? PublishHandler { get; set; }

        public static FakeChannelProxy Create() => (FakeChannelProxy)(object)Create<IChannel, FakeChannelProxy>();

        public Task TriggerShutdownAsync()
        {
            IsOpen = false;
            return ChannelShutdownAsync?.Invoke(Proxy, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "Shutdown"))
                ?? Task.CompletedTask;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case $"get_{nameof(IChannel.IsOpen)}":
                    return IsOpen;

                case $"add_{nameof(IChannel.ChannelShutdownAsync)}":
                    ChannelShutdownAsync += (AsyncEventHandler<ShutdownEventArgs>)args![0]!;
                    return null;

                case $"remove_{nameof(IChannel.ChannelShutdownAsync)}":
                    ChannelShutdownAsync -= (AsyncEventHandler<ShutdownEventArgs>)args![0]!;
                    return null;

                case nameof(IChannel.ExchangeDeclareAsync):
                case nameof(IChannel.QueueBindAsync):
                case nameof(IChannel.BasicQosAsync):
                    return Task.CompletedTask;

                case nameof(IChannel.QueueDeclareAsync):
                    return Task.FromResult(new QueueDeclareOk((string)args![0]!, 0, 0));

                case nameof(IChannel.BasicConsumeAsync):
                    BasicConsumeCount++;
                    OnBasicConsume?.Invoke();
                    return Task.FromResult("consumer-tag");

                case nameof(IChannel.BasicPublishAsync):
                    PublishHandler?.Invoke();
                    PublishedCount++;
                    return ValueTask.CompletedTask;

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
