using System.Security.Cryptography;

namespace CouchCoop.Mod.Protocol;

internal static partial class SessionProfile
{
    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
