using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Yarp.ReverseProxy.Transforms;

namespace Shortener.Gateway.Auth;

/// <summary>
/// Centralizes gateway JWT bearer, authorization, rate-limiting, and
/// user-identity forwarding transform configuration.
/// </summary>
public static class GatewaySecurityConfiguration
{
    /// <summary>The rate-limiter policy name applied to link creation routes.</summary>
    public const string CreateLinkRateLimitPolicy = "create-link";

    /// <summary>Maximum number of link creations allowed per window per user.</summary>
    public const int CreateLinkPermitLimit = 10;

    /// <summary>Fixed window duration for <see cref="CreateLinkRateLimitPolicy"/>.</summary>
    public static readonly TimeSpan CreateLinkWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Configures JWT bearer validation for the gateway, disabling inbound
    /// claim remapping so the JWT <c>sub</c> claim is preserved verbatim.
    /// </summary>
    /// <param name="options">The JWT bearer options to configure.</param>
    /// <param name="authority">The OpenID Connect authority URL, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    public static void ConfigureJwtBearer(JwtBearerOptions options, string? authority)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Authority = authority;
        options.RequireHttpsMetadata = false;
        // Without MapInboundClaims = false, JsonWebTokenHandler remaps "sub" to
        // ClaimTypes.NameIdentifier, causing FindFirst("sub") to return null.
        options.MapInboundClaims = false;
        options.TokenValidationParameters.ValidateAudience = false;
    }

    /// <summary>
    /// Configures gateway authorization so protected routes fail closed unless
    /// the authenticated principal carries a valid subject identifier.
    /// </summary>
    /// <param name="options">The authorization options to configure.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    public static void ConfigureAuthorization(AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Fail closed on protected routes: never forward an authenticated request
        // without a resolvable subject claim, because downstream services treat a
        // missing X-User-Id header as an unauthenticated direct call.
        options.DefaultPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireAssertion(context => UserClaimResolver.ResolveUserId(context.User) is not null)
            .Build();
    }

    /// <summary>
    /// Configures per-user fixed-window rate limiting on link creation.
    /// </summary>
    /// <param name="options">The rate-limiter options to configure.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    public static void ConfigureRateLimiter(RateLimiterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy(CreateLinkRateLimitPolicy, CreateLinkRateLimitPartition);
    }

    /// <summary>
    /// Builds the fixed-window rate-limit partition for a link creation request,
    /// partitioned by the resolved user identifier.
    /// </summary>
    /// <param name="context">The current HTTP request context.</param>
    /// <returns>The rate-limit partition for the caller.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="context"/> is <see langword="null"/>.</exception>
    public static RateLimitPartition<string> CreateLinkRateLimitPartition(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var userId = UserClaimResolver.ResolveRateLimitPartitionKey(context.User);
        return RateLimitPartition.GetFixedWindowLimiter(userId, _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = CreateLinkPermitLimit,
                Window = CreateLinkWindow,
            });
    }

    /// <summary>
    /// Strips any client-supplied <c>X-User-Id</c> header and injects the
    /// authenticated user's resolved subject identifier when present.
    /// </summary>
    /// <param name="transformContext">The YARP request transform context.</param>
    /// <returns>A completed <see cref="ValueTask"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="transformContext"/> is <see langword="null"/>.</exception>
    public static ValueTask ApplyUserIdHeaderAsync(RequestTransformContext transformContext)
    {
        ArgumentNullException.ThrowIfNull(transformContext);

        // Always strip inbound X-User-Id first to prevent header spoofing.
        transformContext.ProxyRequest.Headers.Remove(UserClaimResolver.UserIdHeaderName);

        var userId = UserClaimResolver.ResolveUserId(transformContext.HttpContext.User);
        if (userId is not null)
        {
            transformContext.ProxyRequest.Headers.Add(UserClaimResolver.UserIdHeaderName, userId);
        }

        return ValueTask.CompletedTask;
    }
}
