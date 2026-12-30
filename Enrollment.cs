using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace BarkCard;

internal sealed class Enrollment(CardStore store, string origin, TimeProvider clock)
{
    private readonly long started = clock.GetTimestamp();
    private int used;
    internal string PathToken { get; } = RandomNumberGenerator.GetHexString(64, lowercase: true);

    public WebApplication Create(int port = 18090)
    {
        var app = Issuer.LocalServer(port, 512);
        app.MapPost("/enroll/{token}", Provision);
        return app;
    }

    public async Task RunAsync()
    {
        await using var app = Create();
        await app.StartAsync();
        var image = Path.Combine(store.DirectoryPath, "program.png");
        var png = RenderQr();
        using (var file = PrivateFile(image)) file.Write(png);
        try
        {
            Console.WriteLine("Private QR: .state/program.png (single use, two minutes). Ctrl+C to stop.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await app.WaitForShutdownAsync(timeout.Token);
        }
        finally
        {
            File.Delete(image);
        }
    }

    internal byte[] RenderQr()
    {
        var url = Uri.EscapeDataString($"{origin}/enroll/{PathToken}");
        return PngByteQRCodeHelper.GetQRCode("boltcard://program?url=" + url, QRCodeGenerator.ECCLevel.M, 8);
    }

    private static FileStream PrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private IResult Provision(string token, JsonElement body)
    {
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(PathToken)))
            return Results.NotFound();
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(property => property.Name != "UID"))
            return Results.BadRequest();
        byte[]? uid = null;
        if (body.TryGetProperty("UID", out var field))
        {
            if (field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: 14 } hex ||
                !hex.All(Uri.IsHexDigit)) return Results.BadRequest();
            uid = Convert.FromHexString(hex);
        }
        if (clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(2) || Interlocked.Exchange(ref used, 1) != 0)
            return Results.StatusCode(StatusCodes.Status410Gone);

        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var keys = Enumerable.Range(0, 5).ToDictionary(index => $"k{index}",
            _ => RandomNumberGenerator.GetHexString(32, lowercase: true));
        var directory = Path.Combine(store.DirectoryPath, "recovery");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var backup = PrivateFile(Path.Combine(directory, id + ".json")))
        {
            var recovery = keys.ToDictionary(pair => pair.Key, pair => (object)pair.Value);
            recovery["version"] = 1;
            recovery["action"] = "wipe";
            JsonSerializer.Serialize(backup, recovery);
            backup.Flush(flushToDisk: true);
        }
        store.Enroll(id, uid, Convert.FromHexString(keys["k1"]), Convert.FromHexString(keys["k2"]));
        return Results.Json(new
        {
            protocol_name = "new_bolt_card_response", protocol_version = 1,
            card_name = "Bark Card regtest", uid_privacy = "N",
            lnurlw_base = $"lnurlw://{new Uri(origin).Authority}/card/{id}",
            k0 = keys["k0"], k1 = keys["k1"], k2 = keys["k2"], k3 = keys["k3"], k4 = keys["k4"]
        });
    }
}