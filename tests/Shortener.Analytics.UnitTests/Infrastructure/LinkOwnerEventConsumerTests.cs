using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shortener.Analytics.Api.Application;
using Shortener.Analytics.Api.Domain;
using Shortener.Analytics.Api.Infrastructure;
using Shortener.Contracts;

namespace Shortener.Analytics.UnitTests.Infrastructure;

public class LinkOwnerEventConsumerTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HandleDeliveryAsync_LinkDeletedAfterClicks_BlocksOtherUsersAndFormerOwnerAndAcksDelivery()
    {
        var storage = new InMemoryOwnerAndClickStore();
        var consumer = CreateConsumer(storage);
        var handler = new GetClickStatsHandler(storage, storage);
        var channel = FakeAckChannelProxy.Create();

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 1,
            routingKey: "link.created",
            new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com", null, Now, OwnerId: "alice"));

        storage.RecordClicks("myalias", new DateOnly(2026, 6, 1), 5);

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 2,
            routingKey: "link.deleted",
            new LinkDeleted(Guid.NewGuid(), "myalias", Now.AddMinutes(5)));

        var bobResult = await handler.HandleAsync("myalias", "bob", CancellationToken.None);
        var aliceResult = await handler.HandleAsync("myalias", "alice", CancellationToken.None);
        var anonymousResult = await handler.HandleAsync("myalias", null, CancellationToken.None);

        Assert.False(bobResult.IsFound);
        Assert.False(aliceResult.IsFound);
        Assert.False(anonymousResult.IsFound);
        Assert.Equal([1UL, 2UL], channel.AckedDeliveryTags);
        Assert.Empty(channel.NackedDeliveryTags);
    }

    [Fact]
    public async Task HandleDeliveryAsync_LinkDeletedThenReCreatedByAnotherUser_NewOwnerStartsWithZeroClicks()
    {
        var storage = new InMemoryOwnerAndClickStore();
        var consumer = CreateConsumer(storage);
        var handler = new GetClickStatsHandler(storage, storage);
        var channel = FakeAckChannelProxy.Create();

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 1,
            routingKey: "link.created",
            new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com/a", null, Now, OwnerId: "alice"));

        storage.RecordClicks("myalias", new DateOnly(2026, 6, 1), 8);

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 2,
            routingKey: "link.deleted",
            new LinkDeleted(Guid.NewGuid(), "myalias", Now.AddMinutes(5)));

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 3,
            routingKey: "link.created",
            new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com/b", null, Now.AddMinutes(10), OwnerId: "bob"));

        var bobResult = await handler.HandleAsync("myalias", "bob", CancellationToken.None);
        var aliceResult = await handler.HandleAsync("myalias", "alice", CancellationToken.None);

        Assert.True(bobResult.IsFound);
        Assert.NotNull(bobResult.Stats);
        Assert.Equal(0, bobResult.Stats!.TotalClicks);
        Assert.Empty(bobResult.Stats.DailyClicks);
        Assert.False(aliceResult.IsFound);
    }

    [Fact]
    public async Task HandleDeliveryAsync_DeletedLinkReCreatedWithoutOwner_AllowsAccessWithZeroClicks()
    {
        var storage = new InMemoryOwnerAndClickStore();
        var consumer = CreateConsumer(storage);
        var handler = new GetClickStatsHandler(storage, storage);
        var channel = FakeAckChannelProxy.Create();

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 1,
            routingKey: "link.created",
            new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com/a", null, Now, OwnerId: "alice"));

        storage.RecordClicks("myalias", new DateOnly(2026, 6, 1), 3);

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 2,
            routingKey: "link.deleted",
            new LinkDeleted(Guid.NewGuid(), "myalias", Now.AddMinutes(5)));

        await DeliverAsync(
            consumer,
            channel.Proxy,
            deliveryTag: 3,
            routingKey: "link.created",
            new LinkCreated(Guid.NewGuid(), "myalias", "https://example.com/b", null, Now.AddMinutes(10), OwnerId: null));

        var result = await handler.HandleAsync("myalias", "bob", CancellationToken.None);

        Assert.True(result.IsFound);
        Assert.NotNull(result.Stats);
        Assert.Equal(0, result.Stats!.TotalClicks);
    }

    private static LinkOwnerEventConsumer CreateConsumer(InMemoryOwnerAndClickStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILinkOwnerStore>(store);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new LinkOwnerEventConsumer(
            () => throw new InvalidOperationException("Not used in direct delivery tests."),
            scopeFactory,
            TimeProvider.System,
            NullLogger<LinkOwnerEventConsumer>.Instance);
    }

    private static Task DeliverAsync<T>(
        LinkOwnerEventConsumer consumer,
        IChannel channel,
        ulong deliveryTag,
        string routingKey,
        T payload)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        var delivery = new BasicDeliverEventArgs(
            consumerTag: "tag",
            deliveryTag: deliveryTag,
            redelivered: false,
            exchange: "link-events",
            routingKey: routingKey,
            properties: new BasicProperties(),
            body: body,
            cancellationToken: CancellationToken.None);

        return consumer.HandleDeliveryAsync(channel, delivery, CancellationToken.None);
    }

    private sealed class InMemoryOwnerAndClickStore : ILinkOwnerStore, ILinkOwnerQuery, IClickStatsQuery
    {
        private readonly Dictionary<string, LinkOwner> _owners = [];
        private readonly Dictionary<string, Dictionary<DateOnly, int>> _clicks = [];

        public void RecordClicks(string code, DateOnly date, int count)
        {
            if (!_clicks.TryGetValue(code, out var perDay))
            {
                perDay = [];
                _clicks[code] = perDay;
            }

            perDay[date] = perDay.GetValueOrDefault(date, 0) + count;
        }

        public Task SetOwnerAsync(string code, string? ownerId, CancellationToken cancellationToken)
        {
            if (_owners.TryGetValue(code, out var existing) && (existing.IsDeleted || existing.OwnerId != ownerId))
            {
                _clicks.Remove(code);
            }

            if (ownerId is null)
            {
                _owners.Remove(code);
            }
            else
            {
                _owners[code] = new LinkOwner(code, ownerId, IsDeleted: false);
            }

            return Task.CompletedTask;
        }

        public Task MarkDeletedAsync(string code, CancellationToken cancellationToken)
        {
            _clicks.Remove(code);
            _owners.TryGetValue(code, out var existing);
            _owners[code] = new LinkOwner(code, existing?.OwnerId, IsDeleted: true);
            return Task.CompletedTask;
        }

        public Task<LinkOwner?> GetOwnerAsync(string code, CancellationToken cancellationToken) =>
            Task.FromResult(_owners.GetValueOrDefault(code));

        public Task<ClickStats> GetStatsAsync(string code, CancellationToken cancellationToken)
        {
            if (!_clicks.TryGetValue(code, out var perDay))
            {
                return Task.FromResult(new ClickStats(code, 0, []));
            }

            var daily = perDay
                .OrderBy(entry => entry.Key)
                .Select(entry => new DailyClicks(entry.Key, entry.Value))
                .ToList();
            return Task.FromResult(new ClickStats(code, daily.Sum(d => d.Count), daily));
        }
    }

    private class FakeAckChannelProxy : DispatchProxy
    {
        public IChannel Proxy => (IChannel)(object)this;
        public List<ulong> AckedDeliveryTags { get; } = [];
        public List<ulong> NackedDeliveryTags { get; } = [];

        public static FakeAckChannelProxy Create() => (FakeAckChannelProxy)(object)Create<IChannel, FakeAckChannelProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case $"get_{nameof(IChannel.IsOpen)}":
                    return true;

                case nameof(IChannel.BasicAckAsync):
                    AckedDeliveryTags.Add((ulong)args![0]!);
                    return ValueTask.CompletedTask;

                case nameof(IChannel.BasicNackAsync):
                    NackedDeliveryTags.Add((ulong)args![0]!);
                    return ValueTask.CompletedTask;

                default:
                    throw new NotSupportedException($"Unexpected IChannel call: {targetMethod?.Name}");
            }
        }
    }
}
