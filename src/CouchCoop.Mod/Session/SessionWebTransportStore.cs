using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;

namespace CouchCoop.Mod.Session;

/// <summary>How a session client may reach its seat over WebTransport.</summary>
public enum SessionWebTransportMode
{
    Off,
    /// <summary>Through the host's UDP socket, on the browser port's number.</summary>
    Shared,
    /// <summary>On the seat's own UDP port, which then listens on every interface.</summary>
    Seat,
}

/// <summary>
/// The host's choice of <see cref="SessionWebTransportMode"/>. <c>COUCHCOOP_SESSION_WEBTRANSPORT</c> fixes it when it
/// names a mode; otherwise the saved choice holds, and it is <see cref="SessionWebTransportMode.Shared"/> when nothing
/// readable is saved.
/// </summary>
/// <remarks>
/// The main host's process owns the choice; a seat's process never reads it. The hot-reload assembly does not compile
/// this file, so a replaced browser server reads the same value and sees its changes.
/// </remarks>
public static class SessionWebTransportStore
{
    private const CouchCoopStorage.Key Key = CouchCoopStorage.Key.SessionWebTransport;
    private static readonly object Gate = new();
    private static SessionWebTransportMode? _saved;

    private static volatile bool _sharedDialog;

    // At startup the listener has not yet applied a choice. A later fallback must reconfigure it.
    internal static void UseSharedDialog(bool enabled)
    {
        if (_sharedDialog == enabled) return;
        _sharedDialog = enabled;
        if (!enabled) Changed?.Invoke(Current);
    }

    /// <summary>The mode in force.</summary>
    public static SessionWebTransportMode Current => Override ?? (_sharedDialog ? SessionWebTransportMode.Shared : Saved);

    /// <summary>What the environment variable fixes the mode to; null leaves the saved choice in force.</summary>
    public static SessionWebTransportMode? Override
        => Parse(Environment.GetEnvironmentVariable(SessionWebTransport.EnvironmentVariable)?.Trim().ToLowerInvariant());

    /// <summary>Raised with the mode in force after a saved choice has changed it.</summary>
    public static event Action<SessionWebTransportMode>? Changed;

    private static SessionWebTransportMode Saved
    {
        get { lock (Gate) return _saved ??= Read(); }
    }

    /// <summary>Publish a new choice only after it has been saved successfully.</summary>
    public static bool TrySet(SessionWebTransportMode mode)
    {
        if (_sharedDialog || Name(mode) is not { } name) return false;
        bool changed;
        lock (Gate)
        {
            var previous = _saved ??= Read();
            if (!TryWrite(name)) return false;
            _saved = mode;
            changed = previous != mode;
        }
        if (changed && Override is null) Changed?.Invoke(mode);
        return true;
    }

    // The names are the ones the environment variable takes and the file holds.
    private static SessionWebTransportMode? Parse(string? name) => name switch
    {
        "off" => SessionWebTransportMode.Off,
        "shared" => SessionWebTransportMode.Shared,
        "seat" => SessionWebTransportMode.Seat,
        _ => null,
    };

    private static string? Name(SessionWebTransportMode mode) => mode switch
    {
        SessionWebTransportMode.Off => "off",
        SessionWebTransportMode.Shared => "shared",
        SessionWebTransportMode.Seat => "seat",
        _ => null,
    };

    private static SessionWebTransportMode Read()
    {
        try
        {
            using var document = CouchCoopStorage.ForKey(Key).ReadJson(Key);
            return document?.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("mode", out var value) && value.ValueKind == JsonValueKind.String
                    ? Parse(value.GetString()) ?? SessionWebTransportMode.Shared
                    : SessionWebTransportMode.Shared;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException
            // A string that parses but does not decode: a lone surrogate, or bytes that are not UTF-8.
            or InvalidOperationException)
        {
            return SessionWebTransportMode.Shared;
        }
    }

    private static bool TryWrite(string name)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            writer.WriteString("mode", name);
            writer.WriteEndObject();
            writer.Flush();
            return CouchCoopStorage.ForKey(Key).WriteText(Key, Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate) _saved = null;
        _sharedDialog = false;
    }
}
