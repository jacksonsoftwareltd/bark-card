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
        return store.Authorize("test", encrypted, signature)?.Challenge;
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
        var totals = await store.ReconcileAsync(_ => Task.FromResult(SendState.Pending));
        Assert.Equal(new CardStore.Total("pending", 1, 1500), Assert.Single(totals));
    }

    [Fact]
    public void FreezeBlocksTapsAndInFlightChallenges()
    {
        var inFlight = Tap(store, 1)!;
        store.SetEnabled("te", enabled: false);
        Assert.NotNull(store.Reserve(inFlight, "inv1", 1500));
        Assert.Null(Tap(store, 2));
        store.SetEnabled("te", enabled: true);
        Assert.NotNull(Tap(store, 2));
    }

    [Fact]
    public async Task PerCardTxAndDailyLimitsEnforcedAndFailedExcluded()
    {
        // Bind card first so it exists in cards table
        var c1 = Tap(store, 1)!;
        store.SetLimits("te", maxTxSat: 2000, maxDaySat: 3500);
        Assert.NotNull(store.Reserve(c1, "too-big", 2500));
        var c2 = Tap(store, 2)!;
        Assert.Null(store.Reserve(c2, "ok1", 2000));
        var (enc3, sig3) = Sdm.Simulate(new byte[16], new byte[16], new byte[7], 3);
        var auth3 = store.Authorize("test", enc3, sig3)!;
        Assert.Equal(1500, auth3.MaxWithdrawableSat);
        Assert.NotNull(store.Reserve(auth3.Challenge, "over-day", 1600));
        var c4 = Tap(store, 4)!;
        Assert.Null(store.Reserve(c4, "ok2", 1500));

        // Mark ok1 failed -> frees 2000 sats of daily budget
        await store.ReconcileAsync(h => Task.FromResult(h == "ok1" ? SendState.Failed : SendState.Paid));
        var (enc5, sig5) = Sdm.Simulate(new byte[16], new byte[16], new byte[7], 5);
        var auth5 = store.Authorize("test", enc5, sig5)!;
        Assert.Equal(2000, auth5.MaxWithdrawableSat);
    }

    public void Dispose() => directory.Delete(true);
}