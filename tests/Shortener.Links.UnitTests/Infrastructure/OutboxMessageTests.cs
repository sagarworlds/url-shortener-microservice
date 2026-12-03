using System.Text.Json;
using Shortener.Contracts;
using Shortener.Links.Api.Infrastructure;

namespace Shortener.Links.UnitTests.Infrastructure;

public class OutboxMessageTests
{
    [Fact]
    public void For_LinkCreated_WrapsEventCorrectly()
    {
        var createdEvent = new LinkCreated(Guid.NewGuid(), "aB3xY9z", "https://example.com", null, DateTimeOffset.UtcNow);

        var message = OutboxMessage.For(createdEvent);

        Assert.Equal(createdEvent.EventId, message.Id);
        Assert.Equal(0, message.SequenceNumber);
        Assert.Equal(nameof(LinkCreated), message.Type);
        Assert.Equal(createdEvent.OccurredAt, message.OccurredAt);
        Assert.Null(message.DispatchedAt);
        Assert.Equal(createdEvent, JsonSerializer.Deserialize<LinkCreated>(message.Payload));
    }

    [Fact]
    public void For_LinkDeleted_WrapsEventCorrectly()
    {
        var deletedEvent = new LinkDeleted(Guid.NewGuid(), "aB3xY9z", DateTimeOffset.UtcNow);

        var message = OutboxMessage.For(deletedEvent);

        Assert.Equal(deletedEvent.EventId, message.Id);
        Assert.Equal(nameof(LinkDeleted), message.Type);
        Assert.Equal(deletedEvent.OccurredAt, message.OccurredAt);
        Assert.Null(message.DispatchedAt);
        Assert.Equal(deletedEvent, JsonSerializer.Deserialize<LinkDeleted>(message.Payload));
    }

    [Fact]
    public void MarkDispatched_SetsDispatchedAt()
    {
        var message = OutboxMessage.For(new LinkDeleted(Guid.NewGuid(), "aB3xY9z", DateTimeOffset.UtcNow));
        var dispatchedAt = DateTimeOffset.UtcNow;

        message.MarkDispatched(dispatchedAt);

        Assert.Equal(dispatchedAt, message.DispatchedAt);
    }

    [Fact]
    public void ForAndMarkDispatched_NonUtcTimestamps_NormalizesToUtcPreservingInstant()
    {
        var occurredAt = DateTimeOffset.Parse("2026-06-15T12:00:00+05:30");
        var dispatchedAt = DateTimeOffset.Parse("2026-06-15T12:05:00-04:00");
        var createdEvent = new LinkCreated(Guid.NewGuid(), "aB3xY9z", "https://example.com", null, occurredAt);

        var message = OutboxMessage.For(createdEvent);
        message.MarkDispatched(dispatchedAt);

        Assert.Equal(TimeSpan.Zero, message.OccurredAt.Offset);
        Assert.Equal(occurredAt.ToUniversalTime(), message.OccurredAt);
        Assert.NotNull(message.DispatchedAt);
        Assert.Equal(TimeSpan.Zero, message.DispatchedAt.Value.Offset);
        Assert.Equal(dispatchedAt.ToUniversalTime(), message.DispatchedAt.Value);
    }
}
