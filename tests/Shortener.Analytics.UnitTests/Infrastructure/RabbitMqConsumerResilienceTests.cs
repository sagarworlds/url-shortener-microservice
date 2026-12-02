using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Shortener.Analytics.Api.Infrastructure;

namespace Shortener.Analytics.UnitTests.Infrastructure;

/// <summary>Unit tests covering RabbitMQ startup retry and channel recovery in Analytics consumers.</summary>
public class RabbitMqConsumerResilienceTests
{
    /// <summary>Verifies <see cref="ClickEventConsumer"/> retries with backoff when RabbitMQ is unavailable at startup.</summary>
    [Fact]
    public async Task ClickEventConsumer_RabbitMqUnavailableAtStartup_RetriesAndStartsConsumingOnceAvailable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = FakeChannelProxy.Create();
        channel.OnBasicConsume = () => consuming.TrySetResult();

        var attempts = 0;
        var connection = FakeConnectionProxy.Create(() => channel.Proxy);
        var timeProvider = new ImmediateTimeProvider();
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var consumer = new ClickEventConsumer(
            () =>
            {
                attempts++;
                if (attempts <= 2)
                {
                    throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
                }

                return connection;
            },
            scopeFactory,
            timeProvider,
            NullLogger<ClickEventConsumer>.Instance);

        await consumer.StartAsync(cts.Token);
        await consuming.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await consumer.StopAsync(CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Equal(1, channel.BasicConsumeCount);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], timeProvider.RecordedDelays);
    }

    /// <summary>Verifies <see cref="ClickEventConsumer"/> recreates its channel if the active channel shuts down unexpectedly.</summary>
    [Fact]
    public async Task ClickEventConsumer_ChannelShutsDownUnexpectedly_RecreatesChannelAndResumesConsuming()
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
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var consumer = new ClickEventConsumer(
            () => connection,
            scopeFactory,
            new ImmediateTimeProvider(),
            NullLogger<ClickEventConsumer>.Instance);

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

    /// <summary>Verifies <see cref="LinkOwnerEventConsumer"/> retries with backoff when RabbitMQ is unavailable at startup.</summary>
    [Fact]
    public async Task LinkOwnerEventConsumer_RabbitMqUnavailableAtStartup_RetriesAndStartsConsumingOnceAvailable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = FakeChannelProxy.Create();
        channel.OnBasicConsume = () => consuming.TrySetResult();

        var attempts = 0;
        var connection = FakeConnectionProxy.Create(() => channel.Proxy);
        var timeProvider = new ImmediateTimeProvider();
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var consumer = new LinkOwnerEventConsumer(
            () =>
            {
                attempts++;
                if (attempts <= 2)
                {
                    throw new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
                }

                return connection;
            },
            scopeFactory,
            timeProvider,
            NullLogger<LinkOwnerEventConsumer>.Instance);

        await consumer.StartAsync(cts.Token);
        await consuming.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await consumer.StopAsync(CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Equal(1, channel.BasicConsumeCount);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], timeProvider.RecordedDelays);
    }

    /// <summary>Verifies <see cref="LinkOwnerEventConsumer"/> recreates its channel if the active channel shuts down unexpectedly.</summary>
    [Fact]
    public async Task LinkOwnerEventConsumer_ChannelShutsDownUnexpectedly_RecreatesChannelAndResumesConsuming()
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
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var consumer = new LinkOwnerEventConsumer(
            () => connection,
            scopeFactory,
            new ImmediateTimeProvider(),
            NullLogger<LinkOwnerEventConsumer>.Instance);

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
        public Action? OnBasicConsume { get; set; }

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
