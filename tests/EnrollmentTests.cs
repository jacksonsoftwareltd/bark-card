using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace BarkCard.Tests;

public class EnrollmentTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private const string Origin = "https://issuer.example";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneTimeEnrollmentBacksUpKeysAndBindsUid(bool sendUid)
    {
        var store = new CardStore(directory.FullName);
        var enrollment = new Enrollment(store, Origin, TimeProvider.System);
        Assert.True(enrollment.RenderQr().AsSpan(1, 3).SequenceEqual("PNG"u8));
        await using var app = enrollment.Create(0);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var route = "/enroll/" + enrollment.PathToken;
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/enroll/bad", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(route, new { uid = "bad" })).StatusCode);
        var uid = RandomNumberGenerator.GetBytes(7);
        var body = new Dictionary<string, string>();
        if (sendUid) body.Add("UID", Convert.ToHexString(uid));
        var response = await http.PostAsJsonAsync(route, body);
        response.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Gone, (await http.PostAsJsonAsync(route, body)).StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("N", json.GetProperty("uid_privacy").GetString());
        var link = new Uri(json.GetProperty("lnurlw_base").GetString()!);
        Assert.Equal("lnurlw", link.Scheme);
        Assert.Equal("issuer.example", link.Host);
        var id = link.Segments.Last();
        var backup = Path.Combine(directory.FullName, "recovery", id + ".json");
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup));
        var recovery = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(backup));
        Assert.Equal("wipe", recovery.GetProperty("action").GetString());
        for (var index = 0; index < 5; index++)
            Assert.True(recovery.GetProperty($"k{index}").GetString() == json.GetProperty($"k{index}").GetString());

        string? Tap(byte[] identity, int counter)
        {
            var (encrypted, signature) = Sdm.Simulate(Convert.FromHexString(json.GetProperty("k1").GetString()!),
                Convert.FromHexString(json.GetProperty("k2").GetString()!), identity, counter);
            return store.Authorize(id, encrypted, signature)?.Challenge;
        }
        if (sendUid) Assert.Null(Tap(new byte[7], 1));
        Assert.NotNull(Tap(uid, 1));
        Assert.Null(Tap(new byte[7], 2));

        var wipePath = Enrollment.WriteWipeQr(store, id);
        Assert.True(File.ReadAllBytes(wipePath).AsSpan(1, 3).SequenceEqual("PNG"u8));
    }

    private sealed class Clock : TimeProvider
    {
        public long Timestamp;
        public override long GetTimestamp() => Timestamp;
    }

    [Fact]
    public async Task ExpiredTokenIsRejected()
    {
        var clock = new Clock();
        var enrollment = new Enrollment(new CardStore(directory.FullName), Origin, clock);
        await using var app = enrollment.Create(0);
        await app.StartAsync();
        clock.Timestamp += clock.TimestampFrequency * 120;
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var response = await http.PostAsJsonAsync("/enroll/" + enrollment.PathToken, new { });
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    public void Dispose() => directory.Delete(true);
}