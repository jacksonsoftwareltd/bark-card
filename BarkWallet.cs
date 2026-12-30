using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BarkCard;

internal enum SendState { Pending, Paid, Failed }

internal sealed class BarkWallet(HttpClient api, BarkNetwork network) : IDisposable
{
    public static async Task<BarkWallet> ConnectAsync(BarkConfig config)
    {
        var token = config.BarkdToken ?? await ReadTokenFromDockerAsync();
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = config.BarkdUrl,
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var wallet = new BarkWallet(client, config.Network);
        await wallet.CheckNetworkAsync();
        return wallet;
    }

    private static async Task<string> ReadTokenFromDockerAsync()
    {
        using var docker = Process.Start(new ProcessStartInfo("docker")
        {
            ArgumentList = { "compose", "exec", "-T", "barkd", "barkd", "secret", "show" },
            RedirectStandardOutput = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Docker is required when BARK_CARD_BARKD_TOKEN is not set");
        var token = (await docker.StandardOutput.ReadToEndAsync()).Trim();
        await docker.WaitForExitAsync();
        if (docker.ExitCode != 0 || token.Length == 0)
            throw new InvalidOperationException("Check that docker compose up -d has started barkd (or set BARK_CARD_BARKD_TOKEN)");
        return token;
    }

    private async Task CheckNetworkAsync()
    {
        var info = await api.GetFromJsonAsync<JsonElement>("wallet/ark-info");
        var reported = info.GetProperty("network").GetString();
        if (!network.MatchesBark(reported))
            throw new InvalidOperationException($"Refusing to use Ark network '{reported}' (configured for '{network.Name}')");
    }

    public async Task<long> BalanceAsync()
    {
        var balance = await api.GetFromJsonAsync<JsonElement>("wallet/balance");
        return balance.GetProperty("spendable_sat").GetInt64();
    }

    public async Task<SendState> GetSendStateAsync(string hash)
    {
        using var response = await api.GetAsync($"lightning/sends/{hash}");
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            var data = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            if (data.GetProperty("payment_hash").GetString() == hash &&
                data.GetProperty("state").GetString() == "paid")
                return SendState.Paid;
        }

        using var movesResponse = await api.GetAsync("wallet/movements");
        if (!movesResponse.IsSuccessStatusCode) return SendState.Pending;
        var moves = await movesResponse.Content.ReadFromJsonAsync<JsonElement>();
        if (moves.ValueKind != JsonValueKind.Array) return SendState.Pending;
        foreach (var move in moves.EnumerateArray())
        {
            if (!move.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object) continue;
            if (!meta.TryGetProperty("payment_hash", out var ph) || ph.GetString() != hash) continue;
            var status = move.TryGetProperty("status", out var st) ? st.GetString() : null;
            if (status == "successful") return SendState.Paid;
            if (status is "failed" or "canceled") return SendState.Failed;
        }
        return SendState.Pending;
    }

    public async Task PayAsync(string invoice, string hash)
    {
        await CheckNetworkAsync();
        using var response = await api.PostAsJsonAsync("lightning/pay", new { destination = invoice, retry_for_secs = 10 });
        var data = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        if (data.GetProperty("payment_hash").GetString() != hash)
            throw new InvalidOperationException("Unconfirmed payment submission");
    }

    public async Task<string> NextAddressAsync()
    {
        using var response = await api.PostAsync("wallet/addresses/next", null);
        var data = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var address = data.GetProperty("address").GetString();
        return address?.StartsWith(network.ArkAddressPrefix, StringComparison.Ordinal) == true
            ? address : throw new InvalidOperationException($"Unexpected Ark address for {network.Name}");
    }

    public async Task SyncAsync()
    {
        using var response = await api.PostAsync("wallet/sync", null);
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => api.Dispose();
}