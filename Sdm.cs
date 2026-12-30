using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace BarkCard;

internal static class Sdm
{
    internal record Tap(byte[] Uid, int Counter);

    public static Tap? Verify(byte[] meta, byte[] readKey, string encrypted, string signature)
    {
        if (encrypted.Length != 32 || signature.Length != 16 ||
            !encrypted.All(Uri.IsHexDigit) || !signature.All(Uri.IsHexDigit))
            return null;

        using var aes = Aes.Create();
        aes.Key = meta;
        var plain = aes.DecryptCbc(Convert.FromHexString(encrypted), new byte[16], PaddingMode.None);
        if (!CryptographicOperations.FixedTimeEquals(Mac(readKey, plain[1..11]), Convert.FromHexString(signature))
            || plain[0] != 0xc7)
            return null;

        return new Tap(plain[1..8], BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(8)) & 0xffffff);
    }

    public static (string Encrypted, string Signature) Simulate(byte[] meta, byte[] readKey, byte[] uid, int counter)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)counter, 0xffffffu);
        var plain = new byte[16];
        plain[0] = 0xc7;
        uid.CopyTo(plain, 1);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(8), counter);
        RandomNumberGenerator.Fill(plain.AsSpan(11));
        using var aes = Aes.Create();
        aes.Key = meta;
        var ciphertext = aes.EncryptCbc(plain, new byte[16], PaddingMode.None);
        return (Convert.ToHexStringLower(ciphertext), Convert.ToHexStringLower(Mac(readKey, plain[1..11])));
    }

    private static byte[] Mac(byte[] readKey, byte[] identity)
    {
        byte[] vector = [0x3c, 0xc3, 0, 1, 0, 0x80, .. identity];
        var session = Cmac(readKey, vector);
        return Cmac(session, []).Where((_, index) => index % 2 == 1).ToArray();
    }

    private static byte[] Cmac(byte[] key, byte[] message)
    {
        var mac = new CMac(new AesEngine());
        mac.Init(new KeyParameter(key));
        mac.BlockUpdate(message, 0, message.Length);
        var result = new byte[mac.GetMacSize()];
        mac.DoFinal(result, 0);
        return result;
    }
}