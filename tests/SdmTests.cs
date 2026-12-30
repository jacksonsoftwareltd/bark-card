using System.Security.Cryptography;
using Xunit;

namespace BarkCard.Tests;

public class SdmTests
{
    [Fact]
    public void NxpAn12196Example()
    {
        const string encrypted = "EF963FF7828658A599F3041510671E88";
        var tap = Sdm.Verify(new byte[16], new byte[16], encrypted, "94EED9EE65337086");
        Assert.NotNull(tap);
        Assert.Equal(7, tap.Uid.Length);
        Assert.Equal(61, tap.Counter);
        Assert.Null(Sdm.Verify(new byte[16], new byte[16], encrypted, "04EED9EE65337086"));
    }

    [Fact]
    public void SimulatedTapUsesAllThreeCounterBytes()
    {
        var meta = RandomNumberGenerator.GetBytes(16);
        var read = RandomNumberGenerator.GetBytes(16);
        var uid = RandomNumberGenerator.GetBytes(7);
        var (encrypted, signature) = Sdm.Simulate(meta, read, uid, 0x010203);
        var tap = Sdm.Verify(meta, read, encrypted, signature);
        Assert.NotNull(tap);
        Assert.Equal(uid, tap.Uid);
        Assert.Equal(0x010203, tap.Counter);
        Assert.Null(Sdm.Verify(meta, new byte[16], encrypted, signature));
    }
}