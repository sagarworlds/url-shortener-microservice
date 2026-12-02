using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shortener.Analytics.Api.Application;
using Shortener.Analytics.Api.Domain;
using Shortener.Contracts;

namespace Shortener.Analytics.Api.Infrastructure;

/// <summary>EF Core / Postgres implementation of <see cref="IClickRecorder"/> and <see cref="IClickStatsQuery"/>.</summary>
public sealed class EfClickStore : IClickRecorder, IClickStatsQuery
{
    internal const string ProcessedEventsPrimaryKey = "PK_processed_events";

    private readonly IClickStorage _storage;

    /// <summary>Initializes a new <see cref="EfClickStore"/> backed by <paramref name="dbContext"/>.</summary>
    /// <param name="dbContext">The analytics EF Core context.</param>
    public EfClickStore(AnalyticsDbContext dbContext)
        : this(new EfClickStorage(dbContext))
    {
    }

    private EfClickStore(IClickStorage storage)
    {
        _storage = storage;
    }

    internal static EfClickStore Create(IClickStorage storage) => new(storage);

    /// <inheritdoc />
    public async Task<bool> TryRecordAsync(LinkClicked clickEvent, CancellationToken cancellationToken)
    {
        var date = DateOnly.FromDateTime(clickEvent.OccurredAt.UtcDateTime);
        var processedEvent = new ProcessedEvent(clickEvent.EventId, clickEvent.OccurredAt.ToUniversalTime());

        try
        {
            // Insert the idempotency marker and atomically upsert daily_click_counts
            // inside one database transaction so concurrent clicks on the same
            // (Code, Date) never race on first-click inserts or lose increments.
            await _storage.ExecuteInTransactionAsync(async ct =>
            {
                await _storage.InsertProcessedEventAsync(processedEvent, ct);
                await _storage.UpsertDailyClickCountAsync(clickEvent.Code, date, ct);
            }, cancellationToken);

            return true;
        }
        catch (PostgresException ex) when (IsProcessedEventUniqueViolation(ex))
        {
            // EventId already processed: the transaction rolled back, so the
            // daily_click_counts upsert never ran or never committed either.
            // Redelivery is a clean no-op.
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<ClickStats> GetStatsAsync(string code, CancellationToken cancellationToken)
    {
        var rows = await _storage.GetDailyClickCountsAsync(code, cancellationToken);

        var daily = rows.Select(row => new DailyClicks(row.Date, row.Count)).ToList();
        var total = rows.Sum(row => row.Count);

        return new ClickStats(code, total, daily);
    }

    private static bool IsProcessedEventUniqueViolation(PostgresException exception) =>
        exception is
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: ProcessedEventsPrimaryKey
        };

    private sealed class EfClickStorage(AnalyticsDbContext dbContext) : IClickStorage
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

        public async Task InsertProcessedEventAsync(ProcessedEvent processedEvent, CancellationToken cancellationToken)
        {
            dbContext.Add(processedEvent);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pgException)
            {
                // Surface the underlying PostgresException directly so callers can
                // inspect SqlState and ConstraintName uniformly across EF and SQL calls.
                ExceptionDispatchInfo.Capture(pgException).Throw();
            }
            finally
            {
                // Detach after the attempt so retries or subsequent calls on the
                // same scoped DbContext don't collide in EF's change tracker.
                dbContext.Entry(processedEvent).State = EntityState.Detached;
            }
        }

        public Task UpsertDailyClickCountAsync(string code, DateOnly date, CancellationToken cancellationToken) =>
            dbContext.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO daily_click_counts ("Code", "Date", "Count")
                VALUES ({code}, {date}, 1)
                ON CONFLICT ("Code", "Date") DO UPDATE
                SET "Count" = daily_click_counts."Count" + 1
                """,
                cancellationToken);

        public Task<List<DailyClickCount>> GetDailyClickCountsAsync(string code, CancellationToken cancellationToken) =>
            dbContext.DailyClickCounts
                .Where(count => count.Code == code)
                .OrderBy(count => count.Date)
                .ToListAsync(cancellationToken);
    }
}

internal interface IClickStorage
{
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken);

    Task InsertProcessedEventAsync(ProcessedEvent processedEvent, CancellationToken cancellationToken);

    Task UpsertDailyClickCountAsync(string code, DateOnly date, CancellationToken cancellationToken);

    Task<List<DailyClickCount>> GetDailyClickCountsAsync(string code, CancellationToken cancellationToken);
}
