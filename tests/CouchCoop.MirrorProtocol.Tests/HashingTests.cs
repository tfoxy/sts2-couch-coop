using System.Security.Cryptography;
using System.Text;

namespace CouchCoop.MirrorProtocol.Tests;

// Hashing.Sha256Hex: the on-disk cache key spelling (64 lowercase hex chars, UTF-8 for strings).
internal static class HashingTests
{
    public static void Run()
    {
        // Known vectors (FIPS 180-2): the empty input and "abc".
        Check.Equal(Hashing.Sha256Hex(""), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "empty string");
        Check.Equal(Hashing.Sha256Hex("abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "abc string");
        Check.Equal(Hashing.Sha256Hex(Encoding.ASCII.GetBytes("abc")), Hashing.Sha256Hex("abc"), "bytes overload = string overload");

        // A non-ASCII string hashes its UTF-8 bytes, matching the spelling the call sites used before.
        const string text = "/res/imágenes/ñ.png";
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        Check.Equal(Hashing.Sha256Hex(text), expected, "string overload hashes UTF-8");

        var bytes = new byte[] { 0, 1, 2, 250, 251, 252, 253, 254, 255 };
        Check.Equal(Hashing.Sha256Hex(bytes), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), "bytes overload");
        var hex = Hashing.Sha256Hex(bytes);
        Check.Equal(hex.Length, 64, "64 hex chars");
        Check.That(hex.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')), "lowercase hex only");
    }
}
