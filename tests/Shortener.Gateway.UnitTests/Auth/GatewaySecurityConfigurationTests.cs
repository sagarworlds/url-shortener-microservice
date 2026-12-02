using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shortener.Gateway.Auth;
using Yarp.ReverseProxy.Transforms;

namespace Shortener.Gateway.UnitTests.Auth;

/// <summary>Unit tests for <see cref="GatewaySecurityConfiguration"/>.</summary>
public class GatewaySecurityConfigurationTests
{
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-signing-key-that-is-at-least-32-bytes!"));

    [Fact]
    public void ConfigureJwtBearer_ValidOptions_DisablesMapInboundClaimsAndSetsAuthority()
    {
        var options = new JwtBearerOptions();

        GatewaySecurityConfiguration.ConfigureJwtBearer(options, "http://localhost:8080/realms/shortener");

        Assert.False(options.MapInboundClaims);
        Assert.False(options.RequireHttpsMetadata);
        Assert.False(options.TokenValidationParameters.ValidateAudience);
        Assert.Equal("http://localhost:8080/realms/shortener", options.Authority);
    }

    [Fact]
    public async Task ConfigureJwtBearer_SignedJwtWithSub_PreservesRawSubClaim()
    {
        var options = new JwtBearerOptions();
        GatewaySecurityConfiguration.ConfigureJwtBearer(options, authority: null);
        options.TokenValidationParameters.ValidateIssuer = false;
        options.TokenValidationParameters.IssuerSigningKey = SigningKey;

        var handler = new JsonWebTokenHandler
        {
            MapInboundClaims = options.MapInboundClaims,
        };
        var token = CreateSignedJwt("alice-123");

        var validationResult = await handler.ValidateTokenAsync(token, options.TokenValidationParameters);

        Assert.True(validationResult.IsValid);
        var principal = new ClaimsPrincipal(validationResult.ClaimsIdentity);
        Assert.Equal("alice-123", principal.FindFirst("sub")?.Value);
        Assert.Equal("alice-123", UserClaimResolver.ResolveUserId(principal));
    }

    [Fact]
    public async Task ConfigureAuthorization_UnauthenticatedUser_Fails()
    {
        var (authService, defaultPolicy) = BuildAuthorization();
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity());

        var result = await authService.AuthorizeAsync(unauthenticated, resource: null, defaultPolicy);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task ConfigureAuthorization_AuthenticatedUserWithoutSub_FailsClosed()
    {
        var (authService, defaultPolicy) = BuildAuthorization();
        var identity = new ClaimsIdentity([new Claim("email", "alice@example.com")], authenticationType: "Bearer");
        var principalWithoutSub = new ClaimsPrincipal(identity);

        var result = await authService.AuthorizeAsync(principalWithoutSub, resource: null, defaultPolicy);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task ConfigureAuthorization_AuthenticatedUserWithSub_Succeeds()
    {
        var (authService, defaultPolicy) = BuildAuthorization();
        var identity = new ClaimsIdentity([new Claim("sub", "alice-123")], authenticationType: "Bearer");
        var principalWithSub = new ClaimsPrincipal(identity);

        var result = await authService.AuthorizeAsync(principalWithSub, resource: null, defaultPolicy);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task CreateLinkRateLimitPartition_UserAExhaustsLimit_DoesNotRateLimitUserB()
    {
        var options = new RateLimiterOptions();
        GatewaySecurityConfiguration.ConfigureRateLimiter(options);

        Assert.Equal(StatusCodes.Status429TooManyRequests, options.RejectionStatusCode);

        var aliceContext = CreateAuthenticatedHttpContext("alice-123");
        var bobContext = CreateAuthenticatedHttpContext("bob-456");

        using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(
            GatewaySecurityConfiguration.CreateLinkRateLimitPartition);

        for (var i = 0; i < GatewaySecurityConfiguration.CreateLinkPermitLimit; i++)
        {
            using var permit = await limiter.AcquireAsync(aliceContext, permitCount: 1);
            Assert.True(permit.IsAcquired);
        }

        using var aliceRejected = await limiter.AcquireAsync(aliceContext, permitCount: 1);
        Assert.False(aliceRejected.IsAcquired);

        using var bobAllowed = await limiter.AcquireAsync(bobContext, permitCount: 1);
        Assert.True(bobAllowed.IsAcquired);
    }

    [Fact]
    public async Task ApplyUserIdHeaderAsync_AuthenticatedUserWithSub_StripsSpoofedHeaderAndSetsSub()
    {
        var httpContext = CreateAuthenticatedHttpContext("alice-123");
        var proxyRequest = new HttpRequestMessage(HttpMethod.Post, "http://links/links");
        proxyRequest.Headers.Add(UserClaimResolver.UserIdHeaderName, "spoofed-admin");

        var transformContext = new RequestTransformContext
        {
            HttpContext = httpContext,
            ProxyRequest = proxyRequest,
        };

        await GatewaySecurityConfiguration.ApplyUserIdHeaderAsync(transformContext);

        Assert.True(proxyRequest.Headers.TryGetValues(UserClaimResolver.UserIdHeaderName, out var values));
        Assert.Equal(["alice-123"], values);
    }

    [Fact]
    public async Task ApplyUserIdHeaderAsync_UnauthenticatedUser_StripsSpoofedHeaderAndDoesNotAddHeader()
    {
        var httpContext = new DefaultHttpContext();
        var proxyRequest = new HttpRequestMessage(HttpMethod.Get, "http://redirect/abc");
        proxyRequest.Headers.Add(UserClaimResolver.UserIdHeaderName, "spoofed-alice");

        var transformContext = new RequestTransformContext
        {
            HttpContext = httpContext,
            ProxyRequest = proxyRequest,
        };

        await GatewaySecurityConfiguration.ApplyUserIdHeaderAsync(transformContext);

        Assert.False(proxyRequest.Headers.Contains(UserClaimResolver.UserIdHeaderName));
    }

    [Fact]
    public async Task ApplyUserIdHeaderAsync_AuthenticatedUserWithoutSub_StripsSpoofedHeaderAndDoesNotAddHeader()
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", "alice@example.com")], "Bearer")),
        };
        var proxyRequest = new HttpRequestMessage(HttpMethod.Get, "http://links/links/abc");
        proxyRequest.Headers.Add(UserClaimResolver.UserIdHeaderName, "spoofed-alice");

        var transformContext = new RequestTransformContext
        {
            HttpContext = httpContext,
            ProxyRequest = proxyRequest,
        };

        await GatewaySecurityConfiguration.ApplyUserIdHeaderAsync(transformContext);

        Assert.False(proxyRequest.Headers.Contains(UserClaimResolver.UserIdHeaderName));
    }

    private static (IAuthorizationService AuthService, AuthorizationPolicy DefaultPolicy) BuildAuthorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(GatewaySecurityConfiguration.ConfigureAuthorization);

        var provider = services.BuildServiceProvider();
        var authService = provider.GetRequiredService<IAuthorizationService>();
        var options = provider.GetRequiredService<IOptions<AuthorizationOptions>>().Value;

        return (authService, options.DefaultPolicy);
    }

    private static HttpContext CreateAuthenticatedHttpContext(string sub) => new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", sub)], authenticationType: "Bearer")),
    };

    private static string CreateSignedJwt(string sub)
    {
        var handler = new JsonWebTokenHandler();
        var descriptor = new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["sub"] = sub },
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        };
        return handler.CreateToken(descriptor);
    }
}
