using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shortener.Gateway.Auth;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace Shortener.Gateway.UnitTests.Auth;

/// <summary>
/// In-process pipeline tests exercising JWT bearer validation, fail-closed
/// authorization, per-user rate limiting, and YARP <c>X-User-Id</c> forwarding.
/// </summary>
public class GatewayPipelineTests : IAsyncLifetime
{
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("gateway-pipeline-test-signing-key-32-bytes!"));

    private WebApplication _downstreamApp = null!;
    private WebApplication _gatewayApp = null!;
    private HttpClient _gatewayClient = null!;
    private readonly ConcurrentQueue<CapturedRequest> _capturedRequests = new();

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _downstreamApp = await StartDownstreamStubAsync();
        var downstreamBaseAddress = _downstreamApp.Urls.Single();

        _gatewayApp = await StartGatewayAsync(downstreamBaseAddress);
        _gatewayClient = new HttpClient { BaseAddress = new Uri(_gatewayApp.Urls.Single()) };
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        _gatewayClient.Dispose();
        await _gatewayApp.DisposeAsync();
        await _downstreamApp.DisposeAsync();
    }

    [Fact]
    public async Task GatewayPipeline_JwtWithSub_ForwardsXUserIdHeaderAndStripsSpoofedValue()
    {
        var token = CreateSignedJwt(new Dictionary<string, object> { ["sub"] = "alice-123" });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/links/abc1234");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add(UserClaimResolver.UserIdHeaderName, "spoofed-mallory");

        using var response = await _gatewayClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var captured = Assert.Single(_capturedRequests);
        Assert.Equal("/links/abc1234", captured.Path);
        Assert.Equal("alice-123", captured.UserIdHeader);
    }

    [Fact]
    public async Task GatewayPipeline_UserAExceedsRateLimit_DoesNotRateLimitUserB()
    {
        var aliceToken = CreateSignedJwt(new Dictionary<string, object> { ["sub"] = "alice-rate" });
        var bobToken = CreateSignedJwt(new Dictionary<string, object> { ["sub"] = "bob-rate" });

        for (var i = 0; i < GatewaySecurityConfiguration.CreateLinkPermitLimit; i++)
        {
            using var aliceOk = new HttpRequestMessage(HttpMethod.Post, "/api/links");
            aliceOk.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
            using var response = await _gatewayClient.SendAsync(aliceOk);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var aliceBlocked = new HttpRequestMessage(HttpMethod.Post, "/api/links");
        aliceBlocked.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
        using var aliceBlockedResponse = await _gatewayClient.SendAsync(aliceBlocked);
        Assert.Equal(HttpStatusCode.TooManyRequests, aliceBlockedResponse.StatusCode);

        using var bobAllowed = new HttpRequestMessage(HttpMethod.Post, "/api/links");
        bobAllowed.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bobToken);
        using var bobResponse = await _gatewayClient.SendAsync(bobAllowed);
        Assert.Equal(HttpStatusCode.OK, bobResponse.StatusCode);
    }

    [Fact]
    public async Task GatewayPipeline_JwtWithoutSub_FailsClosedWith403AndDoesNotForward()
    {
        var tokenWithoutSub = CreateSignedJwt(new Dictionary<string, object> { ["email"] = "nosub@example.com" });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/links/abc1234");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenWithoutSub);

        using var response = await _gatewayClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_capturedRequests);
    }

    [Fact]
    public async Task GatewayPipeline_MissingTokenOnProtectedRoute_Returns401AndDoesNotForward()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/links");

        using var response = await _gatewayClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_capturedRequests);
    }

    [Fact]
    public async Task GatewayPipeline_AnonymousRedirectRoute_AllowsRequestAndStripsSpoofedXUserId()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/abc1234");
        request.Headers.Add(UserClaimResolver.UserIdHeaderName, "spoofed-alice");

        using var response = await _gatewayClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var captured = Assert.Single(_capturedRequests);
        Assert.Equal("/abc1234", captured.Path);
        Assert.Null(captured.UserIdHeader);
    }

    private async Task<WebApplication> StartDownstreamStubAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        app.Map("{**catchAll}", (HttpContext ctx) =>
        {
            var headerValue = ctx.Request.Headers[UserClaimResolver.UserIdHeaderName].FirstOrDefault();
            _capturedRequests.Enqueue(new CapturedRequest(ctx.Request.Path.Value ?? string.Empty, headerValue));
            return Results.Ok();
        });

        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartGatewayAsync(string downstreamBaseAddress)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                GatewaySecurityConfiguration.ConfigureJwtBearer(options, authority: null);
                options.TokenValidationParameters.ValidateIssuer = false;
                options.TokenValidationParameters.IssuerSigningKey = SigningKey;
            });

        builder.Services.AddAuthorization(GatewaySecurityConfiguration.ConfigureAuthorization);
        builder.Services.AddRateLimiter(GatewaySecurityConfiguration.ConfigureRateLimiter);

        RouteConfig[] routes =
        [
            new RouteConfig
            {
                RouteId = "links-write",
                ClusterId = "downstream",
                Order = 1,
                AuthorizationPolicy = "Default",
                RateLimiterPolicy = GatewaySecurityConfiguration.CreateLinkRateLimitPolicy,
                Match = new RouteMatch
                {
                    Path = "/api/links/{**remainder}",
                    Methods = ["POST"],
                },
                Transforms = [new Dictionary<string, string> { ["PathRemovePrefix"] = "/api" }],
            },
            new RouteConfig
            {
                RouteId = "links-read",
                ClusterId = "downstream",
                Order = 1,
                AuthorizationPolicy = "Default",
                Match = new RouteMatch
                {
                    Path = "/api/links/{**remainder}",
                    Methods = ["GET", "DELETE"],
                },
                Transforms = [new Dictionary<string, string> { ["PathRemovePrefix"] = "/api" }],
            },
            new RouteConfig
            {
                RouteId = "redirect",
                ClusterId = "downstream",
                Order = 100,
                AuthorizationPolicy = "Anonymous",
                Match = new RouteMatch
                {
                    Path = "/{**catch-all}",
                },
            },
        ];

        ClusterConfig[] clusters =
        [
            new ClusterConfig
            {
                ClusterId = "downstream",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["default"] = new DestinationConfig { Address = downstreamBaseAddress },
                },
            },
        ];

        builder.Services.AddReverseProxy()
            .LoadFromMemory(routes, clusters)
            .AddTransforms(context =>
                context.AddRequestTransform(GatewaySecurityConfiguration.ApplyUserIdHeaderAsync));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapReverseProxy();

        await app.StartAsync();
        return app;
    }

    private static string CreateSignedJwt(IDictionary<string, object> claims)
    {
        var handler = new JsonWebTokenHandler();
        var descriptor = new SecurityTokenDescriptor
        {
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        };
        return handler.CreateToken(descriptor);
    }

    private sealed record CapturedRequest(string Path, string? UserIdHeader);
}
