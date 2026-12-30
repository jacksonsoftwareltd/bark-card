using NBitcoin;

namespace BarkCard;

internal sealed record BarkNetwork(
    string Name,
    string[] BarkNames,
    string Bolt11Prefix,
    string ArkAddressPrefix,
    Network NBitcoinNetwork)
{
    public static BarkNetwork Parse(string? value) => (value?.Trim().ToLowerInvariant() ?? "regtest") switch
    {
        "regtest" => new("regtest", ["regtest"], "lnbcrt", "tark1", Network.RegTest),
        "signet" => new("signet", ["signet"], "lntbs", "tark1", Bitcoin.Instance.Signet),
        "mainnet" or "bitcoin" => new("mainnet", ["bitcoin", "mainnet"], "lnbc", "ark1", Network.Main),
        var other => throw new ArgumentException($"Unsupported BARK_CARD_NETWORK '{other}' (use regtest, signet, or mainnet)")
    };

    public bool MatchesBark(string? barkNetwork) =>
        barkNetwork is not null && BarkNames.Contains(barkNetwork, StringComparer.OrdinalIgnoreCase);
}

internal sealed record BarkConfig(
    BarkNetwork Network,
    string? ConfiguredOrigin,
    int Port,
    int EnrollPort,
    Uri BarkdUrl,
    string? BarkdToken,
    long MinSat,
    long MaxTxSat,
    long MaxDaySat,
    string StateDir)
{
    public static BarkConfig FromEnvironment()
    {
        var network = BarkNetwork.Parse(Environment.GetEnvironmentVariable("BARK_CARD_NETWORK"));
        var origin = Environment.GetEnvironmentVariable("BARK_CARD_ORIGIN");
        var port = ReadInt("BARK_CARD_PORT", 18089, 1, 65535);
        var enrollPort = ReadInt("BARK_CARD_ENROLL_PORT", 18090, 1, 65535);
        var barkdRaw = Environment.GetEnvironmentVariable("BARK_CARD_BARKD_URL") ?? "http://127.0.0.1:3089/api/v1/";
        if (!barkdRaw.EndsWith('/')) barkdRaw += "/";
        if (!Uri.TryCreate(barkdRaw, UriKind.Absolute, out var barkdUrl) ||
            barkdUrl.Scheme is not ("http" or "https"))
            throw new ArgumentException("BARK_CARD_BARKD_URL must be a valid http(s) URL");
        var token = Environment.GetEnvironmentVariable("BARK_CARD_BARKD_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) token = null;
        var minSat = ReadLong("BARK_CARD_MIN_SAT", 1_000, 1, 100_000_000);
        var maxTxSat = ReadLong("BARK_CARD_MAX_SAT", 5_000, minSat, 100_000_000);
        var maxDaySat = ReadLong("BARK_CARD_DAILY_MAX_SAT", 25_000, maxTxSat, 1_000_000_000);
        var stateDir = Path.GetFullPath(Environment.GetEnvironmentVariable("BARK_CARD_STATE_DIR") ?? ".state");
        return new(network, origin, port, enrollPort, barkdUrl, token, minSat, maxTxSat, maxDaySat, stateDir);
    }

    public string ResolveOrigin(bool requireHttps = false)
    {
        var mustUseHttps = requireHttps || Network.Name != "regtest";
        if (!mustUseHttps && string.IsNullOrEmpty(ConfiguredOrigin))
            return $"http://127.0.0.1:{Port}";
        return Issuer.Origin(ConfiguredOrigin, required: true);
    }

    private static int ReadInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!int.TryParse(raw, out var value) || value < min || value > max)
            throw new ArgumentException($"{name} must be an integer between {min} and {max}");
        return value;
    }

    private static long ReadLong(string name, long fallback, long min, long max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!long.TryParse(raw, out var value) || value < min || value > max)
            throw new ArgumentException($"{name} must be an integer between {min} and {max}");
        return value;
    }
}
