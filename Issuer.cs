using System.Net;
using System.Threading.RateLimiting;
using BTCPayServer.Lightning;

namespace BarkCard;

internal static class Issuer
{
    public const string LocalOrigin = "http://127.0.0.1:18089";

    public static string Origin(string? value, bool required = false)
    {
        if (!required && string.IsNullOrEmpty(value)) return LocalOrigin;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo != "" || uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != "" ||
            value.Length > 120 || !value.All(char.IsAscii))
            throw new ArgumentException("Set BARK_CARD_ORIGIN to a trusted HTTPS origin without a path");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    public static WebApplication LocalServer(int port, int bodyLimit, int rateLimitPerMinute = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = bodyLimit;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
        });
        if (rateLimitPerMinute > 0)
        {
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddPolicy("card", context =>
                {
                    var key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rateLimitPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    });
                });
            });
        }
        var app = builder.Build();
        if (rateLimitPerMinute > 0) app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });
        return app;
    }

    public static WebApplication Create(CardStore store, string origin, Func<string, string, Task> pay,
        BarkNetwork? network = null, int port = 18089, long minSat = 1_000, long maxTxSat = 5_000,
        long maxDaySat = 25_000, int rateLimitPerMinute = 30, TimeProvider? clock = null)
    {
        var net = network ?? BarkNetwork.Parse("regtest");
        var app = LocalServer(port, 0, rateLimitPerMinute);
        app.MapGet("/health", () => Results.Json(new { status = "ok", network = net.Name }));

        var cardRoute = app.MapGet("/card/{id}", (string id, HttpRequest request) =>
        {
            var auth = store.Authorize(id, request.Query["p"].ToString(), request.Query["c"].ToString(),
                maxTxSat, maxDaySat);
            if (auth is null) return Error("Invalid, frozen, or previously used tap");
            if (auth.MaxWithdrawableSat < minSat)
                return Error($"Daily card limit reached (remaining {auth.MaxWithdrawableSat:N0} sats)");
            return Results.Json(new
            {
                tag = "withdrawRequest",
                callback = origin + "/callback",
                k1 = auth.Challenge,
                defaultDescription = $"Bark Card ({net.Name})",
                minWithdrawable = minSat * 1_000,
                maxWithdrawable = auth.MaxWithdrawableSat * 1_000
            });
        });

        var callbackRoute = app.MapGet("/callback", async (HttpRequest request) =>
        {
            var invoice = request.Query["pr"].ToString();
            var challenge = request.Query["k1"].ToString();
            if (invoice.Length > 4096 || !invoice.StartsWith(net.Bolt11Prefix, StringComparison.OrdinalIgnoreCase))
                return Error($"{net.Name} BOLT11 invoice ({net.Bolt11Prefix}...) required");
            if (!BOLT11PaymentRequest.TryParse(invoice, out var decoded, net.NBitcoinNetwork) ||
                decoded is null || decoded.Prefix != net.Bolt11Prefix || decoded.PaymentHash is null ||
                !decoded.VerifySignature())
                return Error("Invalid invoice");
            if (decoded.ExpiryDate <= (clock ?? TimeProvider.System).GetUtcNow())
                return Error($"Expected an unexpired {net.Name} invoice");
            var amountMsat = decoded.MinimumAmount.MilliSatoshi;
            if (!AllowedAmount(amountMsat, minSat, maxTxSat))
                return Error($"Expected {minSat:N0} to {maxTxSat:N0} whole sats");
            var hash = decoded.PaymentHash.ToString();
            var rejection = store.Reserve(challenge, hash, amountMsat / 1_000, minSat, maxTxSat, maxDaySat);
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

        if (rateLimitPerMinute > 0)
        {
            cardRoute.RequireRateLimiting("card");
            callbackRoute.RequireRateLimiting("card");
        }
        return app;
    }

    internal static bool AllowedAmount(long msat, long minSat = 1_000, long maxSat = 5_000) =>
        msat >= minSat * 1_000 && msat <= maxSat * 1_000 && msat % 1_000 == 0;

    private static IResult Error(string reason) => Results.Json(new { status = "ERROR", reason });
}