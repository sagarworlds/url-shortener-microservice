using Shortener.Analytics.Api.Application;
using Shortener.Analytics.Api.Domain;
using Shortener.Analytics.Api.Infrastructure;

namespace Shortener.Analytics.UnitTests.Infrastructure;

public class EfLinkOwnerStoreTests
{
    [Fact]
    public async Task SetOwnerAsync_NewOwnedLink_RecordsActiveOwner()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);

        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Equal(new LinkOwner("myalias", "alice", IsDeleted: false), owner);
    }

    [Fact]
    public async Task SetOwnerAsync_UnownedLinkWithNoPriorRow_DoesNotInsertRow()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);

        await store.SetOwnerAsync("preauth", null, CancellationToken.None);

        var owner = await store.GetOwnerAsync("preauth", CancellationToken.None);
        Assert.Null(owner);
    }

    [Fact]
    public async Task MarkDeletedAsync_OwnedLinkWithClicks_PreservesOwnerTombstoneAndPurgesDailyClicks()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);
        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);
        storage.SeedDailyClicks("myalias", 12);
        storage.SeedDailyClicks("other99", 7);

        await store.MarkDeletedAsync("myalias", CancellationToken.None);

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Equal(new LinkOwner("myalias", "alice", IsDeleted: true), owner);
        Assert.Equal(0, storage.GetTotalDailyClicks("myalias"));
        Assert.Equal(7, storage.GetTotalDailyClicks("other99"));
    }

    [Fact]
    public async Task MarkDeletedAsync_UnownedLinkWithClicks_CreatesDeletedTombstoneAndPurgesDailyClicks()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);
        storage.SeedDailyClicks("preauth", 4);

        await store.MarkDeletedAsync("preauth", CancellationToken.None);

        var owner = await store.GetOwnerAsync("preauth", CancellationToken.None);
        Assert.Equal(new LinkOwner("preauth", null, IsDeleted: true), owner);
        Assert.Equal(0, storage.GetTotalDailyClicks("preauth"));
    }

    [Fact]
    public async Task MarkDeletedAsync_Redelivery_IsIdempotent()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);
        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);
        storage.SeedDailyClicks("myalias", 3);

        await store.MarkDeletedAsync("myalias", CancellationToken.None);
        await store.MarkDeletedAsync("myalias", CancellationToken.None);

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Equal(new LinkOwner("myalias", "alice", IsDeleted: true), owner);
        Assert.Equal(0, storage.GetTotalDailyClicks("myalias"));
    }

    [Fact]
    public async Task SetOwnerAsync_ReusedAliasAfterDeletion_ReactivatesWithNewOwnerAndClearsAnyInterveningClicks()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);
        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);
        storage.SeedDailyClicks("myalias", 10);
        await store.MarkDeletedAsync("myalias", CancellationToken.None);

        // Simulate an in-flight click arriving after LinkDeleted but before re-creation.
        storage.SeedDailyClicks("myalias", 1);

        await store.SetOwnerAsync("myalias", "bob", CancellationToken.None);

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Equal(new LinkOwner("myalias", "bob", IsDeleted: false), owner);
        Assert.Equal(0, storage.GetTotalDailyClicks("myalias"));
    }

    [Fact]
    public async Task SetOwnerAsync_ReusedAliasAsUnownedAfterDeletion_ClearsTombstoneAndInterveningClicks()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);
        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);
        await store.MarkDeletedAsync("myalias", CancellationToken.None);
        storage.SeedDailyClicks("myalias", 2);

        await store.SetOwnerAsync("myalias", null, CancellationToken.None);

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Null(owner);
        Assert.Equal(0, storage.GetTotalDailyClicks("myalias"));
    }

    [Fact]
    public async Task SetOwnerAsync_RedeliveryForSameActiveOwner_PreservesExistingDailyClicks()
    {
        var storage = new FakeLinkOwnerStorage();
        var store = EfLinkOwnerStore.Create(storage);
        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);
        storage.SeedDailyClicks("myalias", 5);

        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Equal(new LinkOwner("myalias", "alice", IsDeleted: false), owner);
        Assert.Equal(5, storage.GetTotalDailyClicks("myalias"));
    }

    [Fact]
    public async Task MarkDeletedAsync_TransactionFailsMidway_RollsBackBothClickPurgeAndTombstone()
    {
        var storage = new FakeLinkOwnerStorage(throwOnUpsert: new InvalidOperationException("Simulated DB failure"));
        var store = EfLinkOwnerStore.Create(storage);
        await store.SetOwnerAsync("myalias", "alice", CancellationToken.None);
        storage.SeedDailyClicks("myalias", 5);

        storage.ArmFailure();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.MarkDeletedAsync("myalias", CancellationToken.None));

        var owner = await store.GetOwnerAsync("myalias", CancellationToken.None);
        Assert.Equal(new LinkOwner("myalias", "alice", IsDeleted: false), owner);
        Assert.Equal(5, storage.GetTotalDailyClicks("myalias"));
    }

    private sealed class FakeLinkOwnerStorage(Exception? throwOnUpsert = null) : ILinkOwnerStorage
    {
        private readonly Dictionary<string, LinkOwner> _owners = [];
        private readonly Dictionary<string, int> _dailyClicks = [];
        private readonly AsyncLocal<PendingTransaction?> _currentTransaction = new();
        private bool _failureArmed;

        public void ArmFailure() => _failureArmed = true;

        public void SeedDailyClicks(string code, int count) =>
            _dailyClicks[code] = _dailyClicks.GetValueOrDefault(code, 0) + count;

        public int GetTotalDailyClicks(string code) =>
            _dailyClicks.GetValueOrDefault(code, 0);

        public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            var tx = new PendingTransaction(
                new Dictionary<string, LinkOwner>(_owners),
                new Dictionary<string, int>(_dailyClicks));
            _currentTransaction.Value = tx;
            try
            {
                await operation(cancellationToken);

                _owners.Clear();
                foreach (var (k, v) in tx.Owners)
                {
                    _owners[k] = v;
                }

                _dailyClicks.Clear();
                foreach (var (k, v) in tx.DailyClicks)
                {
                    _dailyClicks[k] = v;
                }
            }
            finally
            {
                _currentTransaction.Value = null;
            }
        }

        public Task<LinkOwner?> FindOwnerAsync(string code, CancellationToken cancellationToken)
        {
            var source = _currentTransaction.Value?.Owners ?? _owners;
            return Task.FromResult(source.GetValueOrDefault(code));
        }

        public Task UpsertOwnerAsync(LinkOwner owner, CancellationToken cancellationToken)
        {
            if (_failureArmed && throwOnUpsert is not null)
            {
                throw throwOnUpsert;
            }

            var tx = _currentTransaction.Value ?? throw new InvalidOperationException("Must execute inside a transaction.");
            tx.Owners[owner.Code] = owner;
            return Task.CompletedTask;
        }

        public Task RemoveOwnerAsync(string code, CancellationToken cancellationToken)
        {
            var tx = _currentTransaction.Value ?? throw new InvalidOperationException("Must execute inside a transaction.");
            tx.Owners.Remove(code);
            return Task.CompletedTask;
        }

        public Task DeleteDailyClickCountsAsync(string code, CancellationToken cancellationToken)
        {
            var tx = _currentTransaction.Value ?? throw new InvalidOperationException("Must execute inside a transaction.");
            tx.DailyClicks.Remove(code);
            return Task.CompletedTask;
        }

        private sealed class PendingTransaction(
            Dictionary<string, LinkOwner> owners,
            Dictionary<string, int> dailyClicks)
        {
            public Dictionary<string, LinkOwner> Owners { get; } = owners;
            public Dictionary<string, int> DailyClicks { get; } = dailyClicks;
        }
    }
}
