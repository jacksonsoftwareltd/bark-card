using Xunit;

namespace BarkCard.Tests;

public class StoreTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly CardStore store;
    private readonly TestClock clock = new();

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public StoreTests()
    {
        store = new CardStore(directory.FullName, clock);
        store.Enroll("test", new byte[7], new byte[16], new byte[16]);
    }

    private static string? Tap(CardStore store, int counter)
    {
        var (encrypted, signature) = Sdm.Simulate(new byte[16], new byte[16], new byte[7], counter);
        return store.Authorize("test", encrypted, signature);
    }

    [Fact]
    public void ReplaysRejectedAcrossRestart()
    {
        var challenge = Tap(store, 1)!;
        Assert.Null(store.Reserve(challenge, "invoice1", 1500));
        var restarted = new CardStore(directory.FullName);
        Assert.Null(Tap(restarted, 1));
        Assert.Null(Tap(restarted, 0));
        Assert.NotNull(restarted.Reserve(challenge, "invoice2", 1500));
        Assert.NotNull(restarted.Reserve(Tap(restarted, 2)!, "invoice1", 1500));
    }

    [Fact]
    public void ReplacedAndExpiredChallengesAreInvalid()
    {
        var first = Tap(store, 1)!;
        var second = Tap(store, 2)!;
        Assert.NotNull(store.Reserve(first, "invoice", 1500));
        clock.Now = clock.Now.AddSeconds(60);
        Assert.NotNull(store.Reserve(second, "invoice", 1500));
    }

    [Fact]
    public async Task ConcurrentClaimsMakeOneReservation()
    {
        var challenge = Tap(store, 1)!;
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(index =>
            Task.Run(() => store.Reserve(challenge, $"invoice{index}", 1500))));
        Assert.Single(results, result => result is null);
        var totals = await store.ReconcileAsync(_ => Task.FromResult(false));
        Assert.Equal(new CardStore.Total("pending", 1, 1500), Assert.Single(totals));
    }

    public void Dispose() => directory.Delete(true);
}