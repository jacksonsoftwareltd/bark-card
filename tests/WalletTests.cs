using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace BarkCard.Tests;

public class WalletTests
{
    private sealed class FakeBark(string network, string? movementStatus = null) : HttpMessageHandler
    {
        public int Payments { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post) Payments++;
            var path = request.RequestUri!.AbsolutePath;
            HttpContent content = path switch
            {
                "/wallet/ark-info" => JsonContent.Create(new { network }),
                "/wallet/movements" => movementStatus is null
                    ? JsonContent.Create(Array.Empty<object>())
                    : JsonContent.Create(new[]
                    {
                        new { status = movementStatus, metadata = new { payment_hash = "expected" } }
                    }),
                _ => JsonContent.Create(new { payment_hash = "different", state = "unknown" })
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Theory]
    [InlineData("bitcoin", "regtest", 0)]
    [InlineData("signet", "regtest", 0)]
    [InlineData("regtest", "regtest", 1)]
    [InlineData("signet", "signet", 1)]
    [InlineData("bitcoin", "mainnet", 1)]
    public async Task RejectsWrongNetworkOrMismatchedPaymentHash(string barkNetwork, string configured, int payments)
    {
        var handler = new FakeBark(barkNetwork);
        using var wallet = new BarkWallet(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            BarkNetwork.Parse(configured));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.PayAsync("fixture", "expected"));
        Assert.Equal(payments, handler.Payments);
        Assert.Equal(SendState.Pending, await wallet.GetSendStateAsync("expected"));
    }

    [Theory]
    [InlineData("failed", "Failed")]
    [InlineData("canceled", "Failed")]
    [InlineData("successful", "Paid")]
    [InlineData("pending", "Pending")]
    public async Task ReconcilesMovementStatusWhenSendStateUnknown(string status, string expected)
    {
        var handler = new FakeBark("regtest", status);
        using var wallet = new BarkWallet(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            BarkNetwork.Parse("regtest"));
        Assert.Equal(expected, (await wallet.GetSendStateAsync("expected")).ToString());
    }
}