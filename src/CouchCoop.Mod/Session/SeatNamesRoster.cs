using System.Security.Cryptography;
using System.Text.Json;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Session;

internal sealed record SeatNamesRoster(byte[] Body, bool Truncated)
{
    internal string Hash { get; } = HashBody(Body);

    internal static string HashBody(ReadOnlySpan<byte> body)
        => Convert.ToHexString(SHA256.HashData(body).AsSpan(0, 8));

    internal static SeatNamesRoster Create(IReadOnlyList<HeadlessClientManager.MultiplayerNameEntry> entries)
    {
        using var body = new MemoryStream();
        body.WriteByte((byte)'[');
        var count = 0;
        foreach (var entry in entries)
        {
            var row = JsonSerializer.SerializeToUtf8Bytes(entry);
            var separator = count > 0 ? 1 : 0;
            if (body.Length + separator + row.Length + 1 > SeatBrowserPipe.MaxNamesBytes) break;

            if (separator != 0) body.WriteByte((byte)',');
            body.Write(row);
            count++;
        }

        body.WriteByte((byte)']');
        return new(body.ToArray(), Truncated: count != entries.Count);
    }
}
