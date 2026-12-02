using System.Security.Claims;
using Shortener.Gateway.Auth;

namespace Shortener.Gateway.UnitTests.Auth;

/// <summary>Unit tests for <see cref="UserClaimResolver"/>.</summary>
public class UserClaimResolverTests
{
    [Fact]
    public void ResolveUserId_SubClaimPresent_ReturnsSubValue()
    {
        var principal = CreatePrincipal(authenticated: true, new Claim("sub", "alice-123"));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Equal("alice-123", userId);
    }

    [Fact]
    public void ResolveUserId_NameIdentifierFallback_ReturnsNameIdentifierValue()
    {
        var principal = CreatePrincipal(
            authenticated: true,
            new Claim(ClaimTypes.NameIdentifier, "alice-mapped"));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Equal("alice-mapped", userId);
    }

    [Fact]
    public void ResolveUserId_BothSubAndNameIdentifierPresent_PrefersSubClaim()
    {
        var principal = CreatePrincipal(
            authenticated: true,
            new Claim(ClaimTypes.NameIdentifier, "mapped-id"),
            new Claim("sub", "raw-sub-id"));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Equal("raw-sub-id", userId);
    }

    [Fact]
    public void ResolveUserId_SubClaimHasSurroundingWhitespace_ReturnsTrimmedValue()
    {
        var principal = CreatePrincipal(authenticated: true, new Claim("sub", "  alice-123  "));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Equal("alice-123", userId);
    }

    [Fact]
    public void ResolveUserId_BlankSubWithValidNameIdentifier_FallsBackToNameIdentifier()
    {
        var principal = CreatePrincipal(
            authenticated: true,
            new Claim("sub", "   "),
            new Claim(ClaimTypes.NameIdentifier, "alice-fallback"));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Equal("alice-fallback", userId);
    }

    [Fact]
    public void ResolveUserId_MissingSubjectClaims_ReturnsNull()
    {
        var principal = CreatePrincipal(authenticated: true, new Claim("email", "alice@example.com"));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Null(userId);
    }

    [Fact]
    public void ResolveUserId_WhitespaceSubjectClaim_ReturnsNull()
    {
        var principal = CreatePrincipal(authenticated: true, new Claim("sub", "   "));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Null(userId);
    }

    [Fact]
    public void ResolveUserId_UnauthenticatedPrincipalWithSubClaim_ReturnsNull()
    {
        var principal = CreatePrincipal(authenticated: false, new Claim("sub", "alice-123"));

        var userId = UserClaimResolver.ResolveUserId(principal);

        Assert.Null(userId);
    }

    [Fact]
    public void ResolveUserId_NullPrincipal_ReturnsNull()
    {
        var userId = UserClaimResolver.ResolveUserId(null);

        Assert.Null(userId);
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_AuthenticatedUserWithSub_ReturnsUserId()
    {
        var principal = CreatePrincipal(authenticated: true, new Claim("sub", "alice-123"));

        var partitionKey = UserClaimResolver.ResolveRateLimitPartitionKey(principal);

        Assert.Equal("alice-123", partitionKey);
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_UnauthenticatedUser_ReturnsAnonymous()
    {
        var principal = CreatePrincipal(authenticated: false);

        var partitionKey = UserClaimResolver.ResolveRateLimitPartitionKey(principal);

        Assert.Equal(UserClaimResolver.AnonymousPartitionKey, partitionKey);
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_AuthenticatedUserWithoutSub_ReturnsAnonymous()
    {
        var principal = CreatePrincipal(authenticated: true, new Claim("email", "alice@example.com"));

        var partitionKey = UserClaimResolver.ResolveRateLimitPartitionKey(principal);

        Assert.Equal(UserClaimResolver.AnonymousPartitionKey, partitionKey);
    }

    private static ClaimsPrincipal CreatePrincipal(bool authenticated, params Claim[] claims)
    {
        var identity = authenticated
            ? new ClaimsIdentity(claims, authenticationType: "Bearer")
            : new ClaimsIdentity(claims);

        return new ClaimsPrincipal(identity);
    }
}
