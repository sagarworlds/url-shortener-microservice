using Shortener.Links.Api.Domain;

namespace Shortener.Links.UnitTests.Domain;

public class LinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IsExpired_NoExpiry_ReturnsFalse()
    {
        var link = CreateLink(expiresAt: null);

        Assert.False(link.IsExpired(Now));
    }

    [Fact]
    public void IsExpired_ExpiryInFuture_ReturnsFalse()
    {
        var link = CreateLink(expiresAt: Now.AddMinutes(1));

        Assert.False(link.IsExpired(Now));
    }

    [Fact]
    public void IsExpired_ExpiryInPast_ReturnsTrue()
    {
        var link = CreateLink(expiresAt: Now.AddMinutes(-1));

        Assert.True(link.IsExpired(Now));
    }

    [Fact]
    public void IsExpired_ExpiryEqualsAsOf_ReturnsTrue()
    {
        var link = CreateLink(expiresAt: Now);

        Assert.True(link.IsExpired(Now));
    }

    [Theory]
    [InlineData("2026-06-15T12:00:00+05:30")]
    [InlineData("2026-06-15T12:00:00-04:00")]
    public void Constructor_NonUtcTimestamps_NormalizesToUtcPreservingInstant(string timestampText)
    {
        var nonUtc = DateTimeOffset.Parse(timestampText);

        var link = new Link(
            Guid.NewGuid(),
            ShortCode.Create("aB3xY9z").Value!,
            DestinationUrl.Create("https://example.com").Value!,
            nonUtc,
            nonUtc);

        Assert.Equal(TimeSpan.Zero, link.CreatedAt.Offset);
        Assert.Equal(nonUtc.ToUniversalTime(), link.CreatedAt);
        Assert.NotNull(link.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, link.ExpiresAt.Value.Offset);
        Assert.Equal(nonUtc.ToUniversalTime(), link.ExpiresAt.Value);
    }

    [Fact]
    public void IsExpired_NonUtcAsOfAndExpiresAt_ComparesInstantsCorrectly()
    {
        var expiresAtIst = new DateTimeOffset(2026, 5, 2, 5, 30, 0, TimeSpan.FromMinutes(330)); // 2026-05-02T00:00:00Z
        var asOfUtc = new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero);
        var link = CreateLink(expiresAt: expiresAtIst);

        Assert.True(link.IsExpired(asOfUtc));
        Assert.False(link.IsExpired(asOfUtc.AddSeconds(-1)));
    }

    private static Link CreateLink(DateTimeOffset? expiresAt) => new(
        Guid.NewGuid(),
        ShortCode.Create("aB3xY9z").Value!,
        DestinationUrl.Create("https://example.com").Value!,
        Now,
        expiresAt);
}
