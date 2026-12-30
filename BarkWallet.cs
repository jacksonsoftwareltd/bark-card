using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BarkCard;

internal sealed class BarkWallet(HttpClient api) : IDisposable
{
    public static async Task<BarkWallet> ConnectAsync()
    {
        using var docker = Process.Start(new ProcessStartInfo("docker")
        {
            ArgumentList = { "compose", "exec", "-T", "barkd", "barkd", "secret", "show" },
            RedirectStandardOutput = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Docker is required");
        var token = (await docker.StandardOutput.ReadToEndAsync()).Trim();
        await docker.WaitForExitAsync();
        if (docker.ExitCode != 0 || token.Length == 0)
            throw new InvalidOperationException("Check that docker compose up -d has started barkd");

        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri("http://127.0.0.1:3089/api/v1/"),
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var wallet = new BarkWallet(client);
        await wallet.CheckNetworkAsync();
        return wallet;
    }

    private async Task CheckNetworkAsync()
    {
        var info = await api.GetFromJsonAsync<JsonElement>("wallet/ark-info");
        if (info.GetProperty("network").GetString() != "regtest")
            throw new InvalidOperationException("Refusing to use a non-regtest Ark server");
    }

    public async Task<long> BalanceAsync()
    {
        var balance = await api.GetFromJsonAsync<JsonElement>("wallet/balance");
        return balance.GetProperty("spendable_sat").GetInt64();
    }

    public async Task<bool> IsPaidAsync(string hash)
    {
        using var response = await api.GetAsync($"lightning/sends/{hash}");
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        var data = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return data.GetProperty("payment_hash").GetString() == hash && data.GetProperty("state").GetString() == "paid";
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
        return address?.StartsWith("tark1", StringComparison.Ordinal) == true
            ? address : throw new InvalidOperationException("Unexpected Ark address");
    }

    public async Task SyncAsync()
    {
        using var response = await api.PostAsync("wallet/sync", null);
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => api.Dispose();
}