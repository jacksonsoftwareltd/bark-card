using System.Net;
using BTCPayServer.Lightning;
using NBitcoin;

namespace BarkCard;

internal static class Issuer
{
    public const string LocalOrigin = "http://127.0.0.1:18089";
    private const long MinMsat = 1_000_000;
    private const long MaxMsat = 5_000_000;

    public static string Origin(string? value, bool required = false)
    {
        if (!required && string.IsNullOrEmpty(value)) return LocalOrigin;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo != "" || uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != "" ||
            value.Length > 120 || !value.All(char.IsAscii))
            throw new ArgumentException("Set BARK_CARD_ORIGIN to a trusted HTTPS origin without a path");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    public static WebApplication LocalServer(int port, int bodyLimit)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = bodyLimit;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
        });
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });
        return app;
    }

    public static WebApplication Create(CardStore store, string origin, Func<string, string, Task> pay,
        int port = 18089, TimeProvider? clock = null)
    {
        var app = LocalServer(port, 0);
        app.MapGet("/card/{id}", (string id, HttpRequest request) =>
        {
            var challenge = store.Authorize(id, request.Query["p"].ToString(), request.Query["c"].ToString());
            if (challenge is null) return Error("Invalid or previously used tap");
            return Results.Json(new
            {
                tag = "withdrawRequest", callback = origin + "/callback", k1 = challenge,
                defaultDescription = "Bark Card regtest", minWithdrawable = MinMsat, maxWithdrawable = MaxMsat
            });
        });
        app.MapGet("/callback", async (HttpRequest request) =>
        {
            var invoice = request.Query["pr"].ToString();
            var challenge = request.Query["k1"].ToString();
            if (invoice.Length > 4096 || !invoice.StartsWith("lnbcrt", StringComparison.OrdinalIgnoreCase))
                return Error("Regtest BOLT11 invoice required");
            if (!BOLT11PaymentRequest.TryParse(invoice, out var decoded, Network.RegTest) ||
                decoded is null || decoded.Prefix != "lnbcrt" || decoded.PaymentHash is null || !decoded.VerifySignature())
                return Error("Invalid invoice");
            if (decoded.ExpiryDate <= (clock ?? TimeProvider.System).GetUtcNow())
                return Error("Expected an unexpired regtest invoice");
            var amount = decoded.MinimumAmount.MilliSatoshi;
            if (!AllowedAmount(amount)) return Error("Expected 1000 to 5000 whole sats");
            var hash = decoded.PaymentHash.ToString();
            var rejection = store.Reserve(challenge, hash, amount / 1000);
            if (rejection != null) return Error(rejection);

            try
            {
                await pay(invoice, hash);
            }
            catch (Exception)
            {
                return Error("Payment unconfirmed. Check settlement before retrying.");
            }
            store.MarkSubmitted(hash);
            return Results.Json(new { status = "OK" });
        });
        return app;
    }

    internal static bool AllowedAmount(long msat) => msat is >= MinMsat and <= MaxMsat && msat % 1000 == 0;
    private static IResult Error(string reason) => Results.Json(new { status = "ERROR", reason });
}