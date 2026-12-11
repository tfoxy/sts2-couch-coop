using System.Buffers;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

/// <summary>A remembered method and network, stored independently even when the pair is unsupported.</summary>
/// <remarks>
/// The host is the ADAPTER's IPv4, not the row's display host — a web row's display host is the public
/// origin, which every adapter's web row shares. Null for the methods that have no adapter (mdns,
/// override).
/// </remarks>
public sealed record QrSelectionMemory(string Method, string? Host, string? Network = null)
{
    /// <summary>
    /// The exact <see cref="QrHostOption.SelectionKey"/> this memory names.
    /// </summary>
    public string? NetworkKey => Network ?? (Method is "mdns" or "override" ? Method
        : Host is { Length: > 0 } ? $"ipv4|{Host}" : null);

    public string PreferredSelectionKey => Host is { Length: > 0 } ? $"{Method}|{Host}" : Method;
}

/// <summary>
/// Where the QR dialog's selected option is remembered between sessions.
/// </summary>
/// <remarks>
/// <para>
/// ABSENT BY DEFAULT, and absent is what an unreadable, malformed or unknown store returns — a player
/// who has never picked anything, or whose config file is corrupt, gets the dialog's own default (the
/// first available option, which is the plain address that works with no internet). That polarity is
/// the whole safety property, inherited from the checkbox-era store this replaces.
/// </para>
/// <para>
/// The tiny JSON file is written directly rather than through the reflection serializer (the mod loads into a
/// trimmed game process), and remains readable from the Godot-less unit suite.
/// </para>
/// </remarks>
public static class CouchCoopQrSelectionPreference
{
    /// <summary>Overrides the settings file location; also what the unit suite points at a temp path.</summary>
    public const string PathEnvironmentVariable = CouchCoopStorage.QrSelectionPathEnvironmentVariable;
    private const CouchCoopStorage.Key Key = CouchCoopStorage.Key.QrSelection;

    private static readonly string[] KnownMethods = ["ipv4", "direct-https", "web", "secure", "mdns", "override"];

    /// <summary>Read the remembered pick. Any failure or unknown content answers <see langword="null"/>.</summary>
    public static QrSelectionMemory? Read() => Read(CouchCoopStorage.Backend);

    /// <summary>Persist the pick. Best-effort: a store we cannot write costs the player one re-pick.</summary>
    public static void Write(QrHostOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        Write(new QrSelectionMemory(option.MethodToken, option.Adapter?.Address.ToString()));
    }

    public static void Write(QrSelectionMemory memory) => Write(CouchCoopStorage.Backend, memory);

    internal static QrSelectionMemory? TryRead(string? path)
        => Read(CouchCoopStorage.FileBackend.ForPath(path));

    internal static void TryWrite(string? path, QrSelectionMemory memory)
        => Write(CouchCoopStorage.FileBackend.ForPath(path), memory);

    private static QrSelectionMemory? Read(CouchCoopStorage.IBackend backend)
    {
        try
        {
            if (!backend.Exists(Key)) return null;
            using var document = CouchCoopStorage.ReadJson(backend, Key);
            if (document is null) return null;
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // The current shape.
            if (document.RootElement.TryGetProperty("selection", out var selection)
                && selection.ValueKind == JsonValueKind.Object
                && selection.TryGetProperty("method", out var method)
                && method.ValueKind == JsonValueKind.String)
            {
                var methodValue = method.GetString();
                if (methodValue is null || !KnownMethods.Contains(methodValue, StringComparer.Ordinal))
                {
                    // A method a NEWER build wrote that this one does not know: fall back to the
                    // dialog's default rather than guess.
                    return null;
                }

                var host = selection.TryGetProperty("host", out var hostProperty)
                    && hostProperty.ValueKind == JsonValueKind.String
                        ? hostProperty.GetString()
                        : null;
                var network = selection.TryGetProperty("network", out var networkProperty)
                    && networkProperty.ValueKind == JsonValueKind.String
                        ? networkProperty.GetString() : null;
                return new QrSelectionMemory(methodValue, string.IsNullOrWhiteSpace(host) ? null : host, network);
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void Write(CouchCoopStorage.IBackend backend, QrSelectionMemory memory)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            writer.WriteStartObject("selection");
            writer.WriteString("method", memory.Method);
            if (memory.Network is { Length: > 0 }) writer.WriteString("network", memory.Network);
            if (memory.Host is { Length: > 0 })
            {
                writer.WriteString("host", memory.Host);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
            backend.WriteText(Key, Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }
}
