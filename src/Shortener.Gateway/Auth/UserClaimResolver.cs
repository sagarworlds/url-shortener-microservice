using System.Security.Claims;

namespace Shortener.Gateway.Auth;

/// <summary>
/// Resolves the gateway user identifier from an authenticated request's claims.
/// </summary>
public static class UserClaimResolver
{
    /// <summary>The standard JWT subject claim type.</summary>
    public const string SubjectClaimType = "sub";

    /// <summary>The HTTP header used to forward the authenticated user identifier downstream.</summary>
    public const string UserIdHeaderName = "X-User-Id";

    /// <summary>The fallback rate-limit partition key when no authenticated subject is available.</summary>
    public const string AnonymousPartitionKey = "anonymous";

    /// <summary>
    /// Extracts the authenticated user's subject identifier from <paramref name="principal"/>.
    /// </summary>
    /// <param name="principal">The HTTP request's user principal, or <see langword="null"/>.</param>
    /// <returns>
    /// The trimmed value of the <c>sub</c> claim (or <see cref="ClaimTypes.NameIdentifier"/> if
    /// <c>sub</c> is absent or blank), or <see langword="null"/> if unauthenticated or missing.
    /// </returns>
    public static string? ResolveUserId(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        // Prefer the raw JWT "sub" claim (preserved when MapInboundClaims = false)
        // and fall back to ClaimTypes.NameIdentifier if an identity used inbound mapping.
        var raw = principal.FindFirst(SubjectClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }

        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    /// <summary>
    /// Resolves the rate-limiter partition key for <paramref name="principal"/>.
    /// </summary>
    /// <param name="principal">The HTTP request's user principal, or <see langword="null"/>.</param>
    /// <returns>
    /// The authenticated user's subject identifier, or <see cref="AnonymousPartitionKey"/>
    /// when unauthenticated or lacking a subject claim.
    /// </returns>
    public static string ResolveRateLimitPartitionKey(ClaimsPrincipal? principal) =>
        ResolveUserId(principal) ?? AnonymousPartitionKey;
}
