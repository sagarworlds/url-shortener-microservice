using Microsoft.EntityFrameworkCore;
using Shortener.Analytics.Api.Application;
using Shortener.Analytics.Api.Domain;

namespace Shortener.Analytics.Api.Infrastructure;

/// <summary>EF Core / Postgres implementation of <see cref="ILinkOwnerStore"/> and <see cref="ILinkOwnerQuery"/>.</summary>
public sealed class EfLinkOwnerStore : ILinkOwnerStore, ILinkOwnerQuery
{
    private readonly ILinkOwnerStorage _storage;

    /// <summary>Initializes a new <see cref="EfLinkOwnerStore"/> backed by <paramref name="dbContext"/>.</summary>
    /// <param name="dbContext">The analytics EF Core context.</param>
    public EfLinkOwnerStore(AnalyticsDbContext dbContext)
        : this(new EfLinkOwnerStorage(dbContext))
    {
    }

    private EfLinkOwnerStore(ILinkOwnerStorage storage)
    {
        _storage = storage;
    }

    internal static EfLinkOwnerStore Create(ILinkOwnerStorage storage) => new(storage);

    /// <inheritdoc />
    public Task SetOwnerAsync(string code, string? ownerId, CancellationToken cancellationToken) =>
        _storage.ExecuteInTransactionAsync(async ct =>
        {
            var existing = await _storage.FindOwnerAsync(code, ct);

            // Clear any leftover click aggregates if the alias was previously deleted
            // or reassigned, so a subsequent owner never inherits prior stats.
            if (existing is not null && (existing.IsDeleted || existing.OwnerId != ownerId))
            {
                await _storage.DeleteDailyClickCountsAsync(code, ct);
            }

            if (ownerId is null)
            {
                if (existing is not null)
                {
                    await _storage.RemoveOwnerAsync(code, ct);
                }

                return;
            }

            await _storage.UpsertOwnerAsync(new LinkOwner(code, ownerId, IsDeleted: false), ct);
        }, cancellationToken);

    /// <inheritdoc />
    public Task MarkDeletedAsync(string code, CancellationToken cancellationToken) =>
        _storage.ExecuteInTransactionAsync(async ct =>
        {
            // Purge click aggregates and tombstone the ownership record together so
            // deleted links remain inaccessible and re-created aliases start at zero.
            await _storage.DeleteDailyClickCountsAsync(code, ct);

            var existing = await _storage.FindOwnerAsync(code, ct);
            var tombstone = new LinkOwner(code, existing?.OwnerId, IsDeleted: true);
            await _storage.UpsertOwnerAsync(tombstone, ct);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<LinkOwner?> GetOwnerAsync(string code, CancellationToken cancellationToken) =>
        _storage.FindOwnerAsync(code, cancellationToken);

    private sealed class EfLinkOwnerStorage(AnalyticsDbContext dbContext) : ILinkOwnerStorage
    {
        public Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            // Wrap the user-initiated transaction in the configured execution
            // strategy because Aspire's Npgsql provider enables retries by default.
            var strategy = dbContext.Database.CreateExecutionStrategy();
            return strategy.ExecuteAsync(async ct =>
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
                await operation(ct);
                await transaction.CommitAsync(ct);
            }, cancellationToken);
        }

        public Task<LinkOwner?> FindOwnerAsync(string code, CancellationToken cancellationToken) =>
            dbContext.LinkOwners
                .AsNoTracking()
                .SingleOrDefaultAsync(owner => owner.Code == code, cancellationToken);

        public Task UpsertOwnerAsync(LinkOwner owner, CancellationToken cancellationToken) =>
            dbContext.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO link_owners ("Code", "OwnerId", "IsDeleted")
                VALUES ({owner.Code}, {owner.OwnerId}, {owner.IsDeleted})
                ON CONFLICT ("Code") DO UPDATE
                SET "OwnerId" = EXCLUDED."OwnerId",
                    "IsDeleted" = EXCLUDED."IsDeleted"
                """,
                cancellationToken);

        public Task RemoveOwnerAsync(string code, CancellationToken cancellationToken) =>
            dbContext.LinkOwners
                .Where(owner => owner.Code == code)
                .ExecuteDeleteAsync(cancellationToken);

        public Task DeleteDailyClickCountsAsync(string code, CancellationToken cancellationToken) =>
            dbContext.DailyClickCounts
                .Where(count => count.Code == code)
                .ExecuteDeleteAsync(cancellationToken);
    }
}

internal interface ILinkOwnerStorage
{
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken);

    Task<LinkOwner?> FindOwnerAsync(string code, CancellationToken cancellationToken);

    Task UpsertOwnerAsync(LinkOwner owner, CancellationToken cancellationToken);

    Task RemoveOwnerAsync(string code, CancellationToken cancellationToken);

    Task DeleteDailyClickCountsAsync(string code, CancellationToken cancellationToken);
}
