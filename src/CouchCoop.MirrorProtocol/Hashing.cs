using System.Security.Cryptography;
using System.Text;

namespace CouchCoop.MirrorProtocol;

// Shared digest spellings. Cache file names, directory names and content ids are keyed by these strings on disk
// and across processes, so the exact spelling (64 lowercase hex chars, UTF-8 for strings) is a contract.
public static class Hashing
{
    // Lowercase hex of the SHA-256 of `value`'s UTF-8 bytes (64 chars).
    public static string Sha256Hex(string value) => Sha256Hex(Encoding.UTF8.GetBytes(value));

    // Lowercase hex of the SHA-256 of `bytes` (64 chars).
    public static string Sha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, digest);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
