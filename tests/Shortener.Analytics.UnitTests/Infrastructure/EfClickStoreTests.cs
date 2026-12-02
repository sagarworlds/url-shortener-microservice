using Npgsql;
using Shortener.Analytics.Api.Domain;
using Shortener.Analytics.Api.Infrastructure;
using Shortener.Contracts;

namespace Shortener.Analytics.UnitTests.Infrastructure;

public class EfClickStoreTests
{
    private static readonly DateTimeOffset OccurredAt = new(2026, 5, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TryRecordAsync_NewClick_InsertsProcessedEventAndUpsertsDailyCountAndReturnsTrue()
    {
        var storage = new FakeClickStorage();
        var store = EfClickStore.Create(storage);
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null);

        var recorded = await store.TryRecordAsync(clickEvent, CancellationToken.None);

        Assert.True(recorded);
        Assert.True(storage.ProcessedEvents.Contains(clickEvent.EventId));
        Assert.Equal(1, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 2)));
    }

    [Fact]
    public async Task TryRecordAsync_DuplicateEventId_ReturnsFalseWithoutIncrementingDailyCount()
    {
        var storage = new FakeClickStorage();
        var store = EfClickStore.Create(storage);
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null);

        var firstResult = await store.TryRecordAsync(clickEvent, CancellationToken.None);
        var redeliveryResult = await store.TryRecordAsync(clickEvent, CancellationToken.None);

        Assert.True(firstResult);
        Assert.False(redeliveryResult);
        Assert.Equal(1, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 2)));
        Assert.Equal(1, storage.UpsertCallCount);
    }

    [Fact]
    public async Task TryRecordAsync_ConcurrentDistinctClicksSameCodeAndDate_IncrementsBothWithoutDroppingClicks()
    {
        var firstUpsertReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upsertAttempts = 0;

        var storage = new FakeClickStorage(onBeforeUpsert: async () =>
        {
            if (Interlocked.Increment(ref upsertAttempts) == 1)
            {
                firstUpsertReached.SetResult();
                await releaseFirstUpsert.Task;
            }
        });

        var storeA = EfClickStore.Create(storage);
        var storeB = EfClickStore.Create(storage);
        var clickA = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null);
        var clickB = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt.AddMilliseconds(5), null);

        var taskA = storeA.TryRecordAsync(clickA, CancellationToken.None);
        await firstUpsertReached.Task;

        var taskB = storeB.TryRecordAsync(clickB, CancellationToken.None);
        releaseFirstUpsert.SetResult();

        var results = await Task.WhenAll(taskA, taskB);

        Assert.All(results, Assert.True);
        Assert.True(storage.ProcessedEvents.Contains(clickA.EventId));
        Assert.True(storage.ProcessedEvents.Contains(clickB.EventId));
        Assert.Equal(2, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 2)));
    }

    [Fact]
    public async Task TryRecordAsync_ConcurrentDuplicateEventId_OnlyRecordsOnce()
    {
        var firstUpsertReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upsertAttempts = 0;

        var storage = new FakeClickStorage(onBeforeUpsert: async () =>
        {
            if (Interlocked.Increment(ref upsertAttempts) == 1)
            {
                firstUpsertReached.SetResult();
                await releaseFirstUpsert.Task;
            }
        });

        var storeA = EfClickStore.Create(storage);
        var storeB = EfClickStore.Create(storage);
        var sharedEventId = Guid.NewGuid();
        var click = new LinkClicked(sharedEventId, "aB3xY9z", OccurredAt, null);

        var taskA = storeA.TryRecordAsync(click, CancellationToken.None);
        await firstUpsertReached.Task;

        var taskB = storeB.TryRecordAsync(click, CancellationToken.None);
        releaseFirstUpsert.SetResult();

        var results = await Task.WhenAll(taskA, taskB);

        Assert.Equal(1, results.Count(recorded => recorded));
        Assert.Equal(1, results.Count(recorded => !recorded));
        Assert.Equal(1, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 2)));
    }

    [Fact]
    public async Task TryRecordAsync_DailyClickCountUniqueViolation_DoesNotMisclassifyAsDuplicateAndRethrows()
    {
        var storage = new FakeClickStorage(
            upsertException: CreateUniqueViolationException("PK_daily_click_counts"));
        var store = EfClickStore.Create(storage);
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null);

        var ex = await Assert.ThrowsAsync<PostgresException>(
            () => store.TryRecordAsync(clickEvent, CancellationToken.None));

        Assert.Equal("PK_daily_click_counts", ex.ConstraintName);
        Assert.False(storage.ProcessedEvents.Contains(clickEvent.EventId));
        Assert.Equal(0, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 2)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("IX_other_constraint")]
    public async Task TryRecordAsync_UniqueViolationWithoutProcessedEventsConstraint_DoesNotReturnFalseAndRethrows(
        string? constraintName)
    {
        var storage = new FakeClickStorage(
            insertException: CreateUniqueViolationException(constraintName));
        var store = EfClickStore.Create(storage);
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null);

        await Assert.ThrowsAsync<PostgresException>(
            () => store.TryRecordAsync(clickEvent, CancellationToken.None));

        Assert.False(storage.ProcessedEvents.Contains(clickEvent.EventId));
    }

    [Fact]
    public async Task TryRecordAsync_NonUniqueViolationPostgresException_Rethrows()
    {
        var postgresException = new PostgresException(
            messageText: "could not serialize access due to concurrent update",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.SerializationFailure);
        var storage = new FakeClickStorage(insertException: postgresException);
        var store = EfClickStore.Create(storage);
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null);

        await Assert.ThrowsAsync<PostgresException>(
            () => store.TryRecordAsync(clickEvent, CancellationToken.None));
    }

    [Fact]
    public async Task TryRecordAsync_UsesUtcDateFromOccurredAt()
    {
        var storage = new FakeClickStorage();
        var store = EfClickStore.Create(storage);
        // 2026-05-01T23:30:00-02:00 == 2026-05-02T01:30:00Z
        var offsetOccurredAt = new DateTimeOffset(2026, 5, 1, 23, 30, 0, TimeSpan.FromHours(-2));
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", offsetOccurredAt, null);

        var recorded = await store.TryRecordAsync(clickEvent, CancellationToken.None);

        Assert.True(recorded);
        Assert.Equal(0, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 1)));
        Assert.Equal(1, storage.GetCount("aB3xY9z", new DateOnly(2026, 5, 2)));
    }

    [Theory]
    [InlineData("2026-05-02T05:30:00+05:30")]
    [InlineData("2026-05-01T23:30:00-02:00")]
    public async Task TryRecordAsync_NonUtcOccurredAt_StoresProcessedAtInUtcPreservingInstant(string occurredAtText)
    {
        var storage = new FakeClickStorage();
        var store = EfClickStore.Create(storage);
        var offsetOccurredAt = DateTimeOffset.Parse(occurredAtText);
        var clickEvent = new LinkClicked(Guid.NewGuid(), "aB3xY9z", offsetOccurredAt, null);

        var recorded = await store.TryRecordAsync(clickEvent, CancellationToken.None);
        var processedAt = storage.GetProcessedAt(clickEvent.EventId);

        Assert.True(recorded);
        Assert.NotNull(processedAt);
        Assert.Equal(TimeSpan.Zero, processedAt.Value.Offset);
        Assert.Equal(offsetOccurredAt.ToUniversalTime(), processedAt.Value);
    }

    [Fact]
    public async Task GetStatsAsync_AggregatesDailyCountsAndTotal()
    {
        var storage = new FakeClickStorage();
        var store = EfClickStore.Create(storage);
        await store.TryRecordAsync(new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt, null), CancellationToken.None);
        await store.TryRecordAsync(new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt.AddMinutes(1), null), CancellationToken.None);
        await store.TryRecordAsync(new LinkClicked(Guid.NewGuid(), "aB3xY9z", OccurredAt.AddDays(1), null), CancellationToken.None);

        var stats = await store.GetStatsAsync("aB3xY9z", CancellationToken.None);

        Assert.Equal("aB3xY9z", stats.Code);
        Assert.Equal(3, stats.TotalClicks);
        Assert.Equal(2, stats.DailyClicks.Count);
        Assert.Equal(new DateOnly(2026, 5, 2), stats.DailyClicks[0].Date);
        Assert.Equal(2, stats.DailyClicks[0].Count);
        Assert.Equal(new DateOnly(2026, 5, 3), stats.DailyClicks[1].Date);
        Assert.Equal(1, stats.DailyClicks[1].Count);
    }

    private static PostgresException CreateUniqueViolationException(string? constraintName) =>
        new(
            messageText: "duplicate key value violates unique constraint",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.UniqueViolation,
            constraintName: constraintName);

    private sealed class FakeClickStorage(
        Func<Task>? onBeforeUpsert = null,
        Exception? insertException = null,
        Exception? upsertException = null) : IClickStorage
    {
        private readonly Lock _gate = new();
        private readonly HashSet<Guid> _processedEvents = [];
        private readonly Dictionary<Guid, DateTimeOffset> _processedTimestamps = [];
        private readonly Dictionary<(string Code, DateOnly Date), int> _dailyCounts = [];
        private readonly AsyncLocal<PendingTransaction?> _currentTransaction = new();
        private int _upsertCallCount;

        public IReadOnlySet<Guid> ProcessedEvents
        {
            get
            {
                lock (_gate)
                {
                    return _processedEvents.ToHashSet();
                }
            }
        }

        public DateTimeOffset? GetProcessedAt(Guid eventId)
        {
            lock (_gate)
            {
                return _processedTimestamps.TryGetValue(eventId, out var processedAt) ? processedAt : null;
            }
        }

        public int UpsertCallCount => Volatile.Read(ref _upsertCallCount);

        public int GetCount(string code, DateOnly date)
        {
            lock (_gate)
            {
                return _dailyCounts.GetValueOrDefault((code, date), 0);
            }
        }

        public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            var tx = new PendingTransaction();
            _currentTransaction.Value = tx;
            try
            {
                await operation(cancellationToken);

                lock (_gate)
                {
                    foreach (var processedEvent in tx.StagedEvents)
                    {
                        if (!_processedEvents.Add(processedEvent.EventId))
                        {
                            throw CreateUniqueViolationException(EfClickStore.ProcessedEventsPrimaryKey);
                        }

                        _processedTimestamps[processedEvent.EventId] = processedEvent.ProcessedAt;
                    }

                    foreach (var (key, delta) in tx.StagedIncrements)
                    {
                        _dailyCounts[key] = _dailyCounts.GetValueOrDefault(key, 0) + delta;
                    }
                }
            }
            finally
            {
                _currentTransaction.Value = null;
            }
        }

        public Task InsertProcessedEventAsync(ProcessedEvent processedEvent, CancellationToken cancellationToken)
        {
            if (insertException is not null)
            {
                throw insertException;
            }

            var tx = _currentTransaction.Value ?? throw new InvalidOperationException("Must execute inside a transaction.");

            lock (_gate)
            {
                if (_processedEvents.Contains(processedEvent.EventId) ||
                    tx.StagedEvents.Any(e => e.EventId == processedEvent.EventId))
                {
                    throw CreateUniqueViolationException(EfClickStore.ProcessedEventsPrimaryKey);
                }
            }

            tx.StagedEvents.Add(processedEvent);
            return Task.CompletedTask;
        }

        public async Task UpsertDailyClickCountAsync(string code, DateOnly date, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _upsertCallCount);

            if (onBeforeUpsert is not null)
            {
                await onBeforeUpsert();
            }

            if (upsertException is not null)
            {
                throw upsertException;
            }

            var tx = _currentTransaction.Value ?? throw new InvalidOperationException("Must execute inside a transaction.");
            var key = (code, date);
            tx.StagedIncrements[key] = tx.StagedIncrements.GetValueOrDefault(key, 0) + 1;
        }

        public Task<List<DailyClickCount>> GetDailyClickCountsAsync(string code, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var rows = _dailyCounts
                    .Where(entry => entry.Key.Code == code)
                    .OrderBy(entry => entry.Key.Date)
                    .Select(entry =>
                    {
                        var row = DailyClickCount.FirstClick(entry.Key.Code, entry.Key.Date);
                        for (var i = 1; i < entry.Value; i++)
                        {
                            row.RecordOneClick();
                        }

                        return row;
                    })
                    .ToList();

                return Task.FromResult(rows);
            }
        }

        private sealed class PendingTransaction
        {
            public List<ProcessedEvent> StagedEvents { get; } = [];
            public Dictionary<(string Code, DateOnly Date), int> StagedIncrements { get; } = [];
        }
    }
}
