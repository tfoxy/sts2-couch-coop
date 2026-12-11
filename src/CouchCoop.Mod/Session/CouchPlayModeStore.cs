using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Contracts;

namespace CouchCoop.Mod.Session;

/// <summary>Remembers the game machine's couch play choice; unreadable settings default to Off.</summary>
public static class CouchPlayModeStore
{
    internal const string PathEnvironmentVariable = CouchCoopStorage.CouchPlayPathEnvironmentVariable;
    private const CouchCoopStorage.Key Key = CouchCoopStorage.Key.CouchPlay;
    private static readonly object Gate = new();
    private static CouchPlayMode? _current;

    public static CouchPlayMode Current
    {
        get { lock (Gate) return _current ??= Read(); }
    }

    public static event Action<CouchPlayMode>? Changed;

    /// <summary>Publish a new choice only after it has been saved successfully.</summary>
    public static bool TrySet(CouchPlayMode mode)
    {
        if (mode is not (CouchPlayMode.Off or CouchPlayMode.SoloScreens or CouchPlayMode.EveryScreen)) return false;
        bool changed;
        lock (Gate)
        {
            var previous = _current ??= Read();
            if (!TryWrite(mode)) return false;
            _current = mode;
            changed = previous != mode;
        }
        if (changed) Changed?.Invoke(mode);
        return true;
    }

    private static CouchPlayMode Read()
    {
        try
        {
            using var document = CouchCoopStorage.ReadJson(CouchCoopStorage.Backend, Key);
            if (document is null) return CouchPlayMode.Off;
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("mode", out var value)
                || value.ValueKind != JsonValueKind.String) return CouchPlayMode.Off;
            return value.GetString() switch
            {
                nameof(CouchPlayMode.SoloScreens) => CouchPlayMode.SoloScreens,
                nameof(CouchPlayMode.EveryScreen) => CouchPlayMode.EveryScreen,
                _ => CouchPlayMode.Off,
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return CouchPlayMode.Off;
        }
    }

    private static bool TryWrite(CouchPlayMode mode)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            writer.WriteString("mode", mode switch
            {
                CouchPlayMode.SoloScreens => nameof(CouchPlayMode.SoloScreens),
                CouchPlayMode.EveryScreen => nameof(CouchPlayMode.EveryScreen),
                _ => nameof(CouchPlayMode.Off),
            });
            writer.WriteEndObject();
            writer.Flush();
            return CouchCoopStorage.Backend.WriteText(Key, Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static string? ResolvePath() => CouchCoopStorage.Legacy.ResolvePath(Key);

    internal static void ResetForTests()
    {
        lock (Gate) _current = null;
    }
}
