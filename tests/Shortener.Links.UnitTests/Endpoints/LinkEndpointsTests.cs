using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Shortener.Contracts;
using Shortener.Links.Api.Application;
using Shortener.Links.Api.Domain;
using Shortener.Links.Api.Endpoints;

namespace Shortener.Links.UnitTests.Endpoints;

/// <summary>Endpoint tests for <see cref="LinkEndpoints"/>.</summary>
public class LinkEndpointsTests
{
    /// <summary>Verifies gateway-proxied requests to POST /links/backfill are rejected with 403.</summary>
    [Theory]
    [InlineData("X-User-Id", "alice-123")]
    [InlineData("X-Forwarded-For", "203.0.113.10")]
    [InlineData("X-Forwarded-Host", "shortener.example.com")]
    [InlineData("X-Forwarded-Proto", "https")]
    public async Task BackfillAsync_GatewayOrProxyHeaderPresent_Returns403AndDoesNotBackfill(
        string headerName,
        string headerValue)
    {
        var repository = new CountingLinkRepository();
        var outboxStore = new StubOutboxStore();
        await using var app = await StartLinksAppAsync(repository, outboxStore);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/links/backfill");
        request.Headers.Add(headerName, headerValue);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, repository.GetAllCallCount);
        Assert.Equal(0, outboxStore.SaveChangesCallCount);
    }

    /// <summary>Verifies direct internal calls to POST /links/backfill succeed with 200.</summary>
    [Fact]
    public async Task BackfillAsync_DirectInternalCall_Returns200WithBackfilledCount()
    {
        var links = new[]
        {
            new Link(
                Guid.NewGuid(),
                ShortCode.Create("aaaaaaa").Value!,
                DestinationUrl.Create("https://example.com/a").Value!,
                DateTimeOffset.UtcNow,
                null),
        };
        var repository = new CountingLinkRepository(links);
        var outboxStore = new StubOutboxStore();
        await using var app = await StartLinksAppAsync(repository, outboxStore);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await client.PostAsync("/links/backfill", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<BackfillResponse>();
        Assert.NotNull(body);
        Assert.Equal(1, body!.Backfilled);
        Assert.Equal(1, repository.GetAllCallCount);
        Assert.Equal(1, outboxStore.SaveChangesCallCount);
    }

    private static async Task<WebApplication> StartLinksAppAsync(
        ILinkRepository repository,
        IOutboxStore outboxStore)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddSingleton(repository);
        builder.Services.AddSingleton(outboxStore);
        builder.Services.AddSingleton<IShortCodeGenerator, StubShortCodeGenerator>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<CreateLinkHandler>();
        builder.Services.AddScoped<GetLinkHandler>();
        builder.Services.AddScoped<DeleteLinkHandler>();
        builder.Services.AddScoped<BackfillOutboxHandler>();

        var app = builder.Build();
        app.MapLinkEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class CountingLinkRepository(IReadOnlyList<Link>? links = null) : ILinkRepository
    {
        public int GetAllCallCount { get; private set; }

        public Task<bool> TryAddAsync(Link link, LinkCreated createdEvent, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Link?> GetByCodeAsync(ShortCode code, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Link>> GetAllAsync(CancellationToken cancellationToken)
        {
            GetAllCallCount++;
            return Task.FromResult(links ?? []);
        }

        public Task<bool> DeleteByCodeAsync(ShortCode code, LinkDeleted deletedEvent, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubOutboxStore : IOutboxStore
    {
        public int SaveChangesCallCount { get; private set; }

        public void Enqueue(LinkCreated createdEvent)
        {
        }

        public void Enqueue(LinkDeleted deletedEvent) => throw new NotSupportedException();

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            SaveChangesCallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class StubShortCodeGenerator : IShortCodeGenerator
    {
        public ShortCode Generate() => ShortCode.Create("stub123").Value!;
    }
}
