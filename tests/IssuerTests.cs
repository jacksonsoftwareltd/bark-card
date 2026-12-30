using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace BarkCard.Tests;

public class IssuerTests
{
    private const string Invoice = "lnbcrt15u1p4ngnnepp50yj3y8ydnn9sa56pp94hnn4dm2h9vd37r5k5eh5r4e9yetad8rrqsp5dpk0u" +
        "lqe2wzj7sxtsegvp55evluc20z9kz94gh6qjzrjy63rrzasdqcwfjkwar9wd6zqenf0p682un9a0s7ww" +
        "c9zmvyhglelag3v5vwq0vj4yscrc6nycj28g2jcjlw7qu3adj0apgzgd3nqhwngvk2yhnxl0frh2hmx0" +
        "qlnge2zjyfaegmdcgpm8er8r";
    private const string Hash = "7925121c8d9ccb0ed341096b79ceaddaae56363e1d2d4cde83ae4a4cafad38c6";

    private sealed class InvoiceClock : TimeProvider
    {
        public long Timestamp = 1798590073;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Timestamp);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(999000, false)]
    [InlineData(1000000, true)]
    [InlineData(1111111, false)]
    [InlineData(5000000, true)]
    [InlineData(5001000, false)]
    public void EnforcesWholeSatLimits(long msat, bool accepted) => Assert.Equal(accepted, Issuer.AllowedAmount(msat));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimulatedSaleAndLateSettlement(bool timeout)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new InvoiceClock();
            var store = new CardStore(directory.FullName);
            var attempts = new List<(string, string)>();
            await using var server = Issuer.Create(store, "https://issuer.example", (invoice, hash) =>
            {
                attempts.Add((invoice, hash));
                return timeout ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            }, BarkNetwork.Parse("regtest"), port: 0, rateLimitPerMinute: 0, clock: clock);
            await server.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            var health = await http.GetFromJsonAsync<JsonElement>("/health");
            Assert.Equal("ok", health.GetProperty("status").GetString());
            Assert.Equal("regtest", health.GetProperty("network").GetString());
            var link = store.DemoUrl(http.BaseAddress.ToString().TrimEnd('/'));
            var response = await http.GetAsync(link);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var tap = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("withdrawRequest", tap.GetProperty("tag").GetString());
            Assert.Equal("https://issuer.example/callback", tap.GetProperty("callback").GetString());
            Assert.Equal("ERROR", (await http.GetFromJsonAsync<JsonElement>(link)).GetProperty("status").GetString());
            var callback = "/callback?k1=" + tap.GetProperty("k1").GetString() + "&pr=";
            async Task<string?> Submit(string invoice) =>
                (await http.GetFromJsonAsync<JsonElement>(callback + invoice)).GetProperty("status").GetString();

            Assert.Equal("ERROR", await Submit("lnbc-invalid"));
            Assert.Equal("ERROR", await Submit("lnbcrt-invalid"));
            clock.Timestamp += 3601;
            Assert.Equal("ERROR", await Submit(Invoice));
            Assert.Empty(attempts);
            clock.Timestamp -= 3601;
            Assert.Equal(timeout ? "ERROR" : "OK", await Submit(Invoice));
            Assert.Equal("ERROR", await Submit(Invoice));
            Assert.Equal((Invoice, Hash), Assert.Single(attempts));
            var before = await store.ReconcileAsync(_ => Task.FromResult(SendState.Pending));
            Assert.Equal(new CardStore.Total(timeout ? "pending" : "submitted", 1, 1500), Assert.Single(before));
            var after = await store.ReconcileAsync(hash => Task.FromResult(hash == Hash ? SendState.Paid : SendState.Pending));
            Assert.Equal(new CardStore.Total("paid", 1, 1500), Assert.Single(after));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RateLimitReturns429WhenExceeded()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new CardStore(directory.FullName);
            await using var server = Issuer.Create(store, "https://issuer.example", (_, _) => Task.CompletedTask,
                port: 0, rateLimitPerMinute: 2);
            await server.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            Assert.Equal(System.Net.HttpStatusCode.OK, (await http.GetAsync("/card/missing")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await http.GetAsync("/card/missing")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, (await http.GetAsync("/card/missing")).StatusCode);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}