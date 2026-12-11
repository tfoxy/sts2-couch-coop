using Spirectl.Sts2.Core.Logging;

namespace CouchCoop.Mod.Connections;

/// <summary>Captures relevant log content for a connection attempt.</summary>
public sealed class ConnectionAttemptLogs
{
    private readonly LogStart _host;
    private readonly LogStart _client;

    private ConnectionAttemptLogs(LogStart host, LogStart client)
    {
        _host = host;
        _client = client;
    }

    public static ConnectionAttemptLogs CaptureStart(string? hostPath, string? clientPath)
        => new(Capture(hostPath), Capture(clientPath));

    public static ConnectionAttemptLogs CaptureSeatSpawn(string? hostPath, string? clientPath)
    {
        var client = Capture(clientPath);
        // A new seat can write the same startup prefix. Use the old EOF only to identify an untouched file.
        return new(Capture(hostPath), new(client.Path, null, PreSpawnStamp: client.Checkpoint));
    }

    public static ConnectionAttemptLogs CaptureAvailable(string? hostPath, string? clientPath)
        => new(new(hostPath, null), new(clientPath, null));

    public Task<IReadOnlyList<ConnectionLogExcerpt>> ReadErrorsAsync()
        => Task.Run<IReadOnlyList<ConnectionLogExcerpt>>(() => [Read("host", _host, seat: false), Read("client", _client, seat: true)]);

    private static LogStart Capture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(null, null);
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.FullName, GodotLogCheckpoint.From(info, info.Length)) : new(info.FullName, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(path, null);
        }
    }

    private static ConnectionLogExcerpt Read(string source, LogStart start, bool seat)
    {
        if (start.Path is null) return new(source, "unavailable", "No log path was configured.");
        if (start.PreSpawnStamp is { } stamp && stamp == Capture(start.Path).Checkpoint)
            return new(source, "unavailable", "The client game exited before opening its log file.");
        var result = new GodotLogReader().Read(new GodotLogReadRequest(start.Path, MaxBytes: GodotLogReader.HardMaximumBytes, Checkpoint: start.Checkpoint, ReadTail: true));
        if (result.Unavailable) return new(source, "unavailable", "The log could not be read.");
        var kept = result.Entries
            .Where(entry => entry.IsError || IsHandshakeLine(entry.Text) || (seat && IsSeatStartupLine(entry.Text)))
            .ToArray();
        var errors = kept.Count(entry => entry.IsError);
        var handshake = kept.Any(entry => !entry.IsError && IsHandshakeLine(entry.Text));
        var startup = kept.Any(entry => !entry.IsError && !IsHandshakeLine(entry.Text));
        var status = string.Join(", ", new[]
        {
            result.Rotated ? "rotated" : null,
            result.Truncated ? "truncated" : null,
            errors == 0 ? "no-errors" : "errors",
            handshake ? "handshake" : null,
            startup ? "startup" : null,
        }.Where(value => value is not null));
        var text = kept.Length == 0
            ? result.Rotated || result.Truncated ? "No complete post-attempt error context was available." : "No post-attempt errors found."
            : string.Join(Environment.NewLine, kept.Select(entry => entry.Text));
        return new(source, status, text);
    }

    /// <summary>
    /// Whether a line comes from the game's own join handshake. Those lines are not errors — the game logs them
    /// as warnings or information — but when the host's game refuses a player's game at the handshake they are
    /// the only record of what the two sides compared, so a report without them can name the refusal and not
    /// what caused it. Matched on the one logger name and nothing else, to keep the excerpt narrow.
    /// </summary>
    internal static bool IsHandshakeLine(string line)
        => line.Contains(HandshakeLogToken, StringComparison.Ordinal);

    private const string HandshakeLogToken = "HandshakeManager";

    /// <summary>
    /// Whether a seat's log line marks its progress through startup, mod loading, or the multiplayer join.
    /// Keep these milestones so a failed attempt shows how far the seat got, even when it logged no error.
    /// </summary>
    internal static bool IsSeatStartupLine(string line)
    {
        foreach (var token in SeatStartupLogTokens)
            if (line.Contains(token, StringComparison.Ordinal)) return true;
        return false;
    }

    private static readonly string[] SeatStartupLogTokens =
    [
        "Steamworks initialization",
        "Skipping loading mod",
        "Loading assembly DLL",
        "RUNNING MODDED",
        "[Startup] Time to main menu",
        "[JoinFlow]",
        "[ENetClient]",
        CouchCoop.Mod.Session.CouchCoopLog.Line("loader-"),
        CouchCoop.Mod.Session.CouchCoopLog.Line("mod-init"),
        CouchCoop.Mod.Session.CouchCoopLog.Line("harmony-probe-complete"),
    ];

    private sealed record LogStart(string? Path, GodotLogCheckpoint? Checkpoint, GodotLogCheckpoint? PreSpawnStamp = null);
}
