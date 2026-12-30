using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace BarkCard.Tests;

public class WalletTests
{
    private sealed class FakeBark(string network) : HttpMessageHandler
    {
        public int Payments { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post) Payments++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath == "/wallet/ark-info"
                    ? JsonContent.Create(new { network })
                    : JsonContent.Create(new { payment_hash = "different", state = "paid" })
            };
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData("bitcoin", 0)]
    [InlineData("signet", 0)]
    [InlineData("regtest", 1)]
    public async Task RejectsWrongNetworkOrMismatchedPaymentHash(string network, int payments)
    {
        var handler = new FakeBark(network);
        using var wallet = new BarkWallet(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") });
        await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.PayAsync("fixture", "expected"));
        Assert.Equal(payments, handler.Payments);
        Assert.False(await wallet.IsPaidAsync("expected"));
    }
}