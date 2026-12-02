using Shortener.Contracts;
using Shortener.Links.Api.Application;
using Shortener.Links.Api.Domain;

namespace Shortener.Links.UnitTests.Application;

public class CreateLinkHandlerTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("2026-12-31T23:59:59+05:30")]
    [InlineData("2026-12-31T23:59:59-04:00")]
    [InlineData("2026-12-31T23:59:59+00:00")]
    public async Task HandleAsync_NonUtcExpiresAtOffset_NormalizesToUtcPreservingInstant(string expiresAtText)
    {
        var expiresAt = DateTimeOffset.Parse(expiresAtText);
        var repository = new FakeLinkRepository();
        var handler = new CreateLinkHandler(repository, new FixedShortCodeGenerator("aB3xY9z"), new FixedTimeProvider(FixedUtcNow));

        var result = await handler.HandleAsync(
            new CreateLinkRequest("https://example.com", Alias: null, expiresAt, "user-1"),
            CancellationToken.None);

        Assert.Equal(CreateLinkStatus.Created, result.Status);
        Assert.NotNull(result.Link);
        Assert.NotNull(result.Link.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, result.Link.ExpiresAt.Value.Offset);
        Assert.Equal(expiresAt.ToUniversalTime(), result.Link.ExpiresAt.Value);

        Assert.NotNull(repository.AddedLink);
        Assert.Equal(TimeSpan.Zero, repository.AddedLink.ExpiresAt!.Value.Offset);
        Assert.Equal(expiresAt.ToUniversalTime(), repository.AddedLink.ExpiresAt.Value);

        Assert.NotNull(repository.AddedCreatedEvent);
        Assert.NotNull(repository.AddedCreatedEvent.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, repository.AddedCreatedEvent.ExpiresAt.Value.Offset);
        Assert.Equal(expiresAt.ToUniversalTime(), repository.AddedCreatedEvent.ExpiresAt.Value);
    }

    [Theory]
    [InlineData("2026-12-31T23:59:59+05:30")]
    [InlineData("2026-12-31T23:59:59-04:00")]
    public async Task HandleAsync_CustomAliasWithNonUtcExpiresAt_NormalizesToUtcPreservingInstant(string expiresAtText)
    {
        var expiresAt = DateTimeOffset.Parse(expiresAtText);
        var repository = new FakeLinkRepository();
        var handler = new CreateLinkHandler(repository, new FixedShortCodeGenerator("unused1"), new FixedTimeProvider(FixedUtcNow));

        var result = await handler.HandleAsync(
            new CreateLinkRequest("https://example.com", Alias: "customAlias1", expiresAt, "user-1"),
            CancellationToken.None);

        Assert.Equal(CreateLinkStatus.Created, result.Status);
        Assert.NotNull(result.Link?.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, result.Link.ExpiresAt.Value.Offset);
        Assert.Equal(expiresAt.ToUniversalTime(), result.Link.ExpiresAt.Value);

        Assert.NotNull(repository.AddedCreatedEvent?.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, repository.AddedCreatedEvent.ExpiresAt.Value.Offset);
        Assert.Equal(expiresAt.ToUniversalTime(), repository.AddedCreatedEvent.ExpiresAt.Value);
    }

    [Fact]
    public async Task HandleAsync_NullExpiresAt_LeavesExpiresAtNull()
    {
        var repository = new FakeLinkRepository();
        var handler = new CreateLinkHandler(repository, new FixedShortCodeGenerator("aB3xY9z"), new FixedTimeProvider(FixedUtcNow));

        var result = await handler.HandleAsync(
            new CreateLinkRequest("https://example.com", Alias: null, ExpiresAt: null, "user-1"),
            CancellationToken.None);

        Assert.Equal(CreateLinkStatus.Created, result.Status);
        Assert.Null(result.Link?.ExpiresAt);
        Assert.Null(repository.AddedCreatedEvent?.ExpiresAt);
    }

    private sealed class FakeLinkRepository : ILinkRepository
    {
        public Link? AddedLink { get; private set; }

        public LinkCreated? AddedCreatedEvent { get; private set; }

        public Task<bool> TryAddAsync(Link link, LinkCreated createdEvent, CancellationToken cancellationToken)
        {
            AddedLink = link;
            AddedCreatedEvent = createdEvent;
            return Task.FromResult(true);
        }

        public Task<Link?> GetByCodeAsync(ShortCode code, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Link>> GetAllAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> DeleteByCodeAsync(ShortCode code, LinkDeleted deletedEvent, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FixedShortCodeGenerator(string code) : IShortCodeGenerator
    {
        public ShortCode Generate() => ShortCode.Create(code).Value!;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
