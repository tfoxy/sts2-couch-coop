using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.Mod.Runtime;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Applies the initial roster pushed at relay readiness and subsequent updates for the life of the seat.
/// </summary>
internal sealed class HeadlessClientNameSync
{
    private static readonly object StartGate = new();
    private static HeadlessClientNameSync? _running;

    private readonly object _gate = new();
    private readonly Func<ulong, string, bool> _apply;
    private readonly Action<string> _log;
    private readonly Dictionary<ulong, string> _applied = [];
    private IReadOnlyDictionary<ulong, string> _latestNames = ReadOnlyDictionary<ulong, string>.Empty;
    private (IReadOnlyDictionary<ulong, string> Names, string Hash)? _pending;
    private Task? _worker;
    private string? _appliedHash;

    internal HeadlessClientNameSync(bool canApply, Func<ulong, string, bool> apply, Action<string>? log = null)
    {
        _apply = apply;
        _log = log ?? CouchCoopLog.Stderr;
        NamesUnavailable = !canApply;
        if (NamesUnavailable)
            _log("seat names unavailable: this runtime cannot apply player names; showing player IDs.");
    }

    internal static HeadlessClientNameSync? Running => Volatile.Read(ref _running);
    internal static IReadOnlyDictionary<ulong, string> LatestNames => Running is { } sync
        ? Volatile.Read(ref sync._latestNames)
        : ReadOnlyDictionary<ulong, string>.Empty;

    internal bool NamesUnavailable { get; }
    internal string? AppliedHash => Volatile.Read(ref _appliedHash);

    internal static void Start(CouchCoopRuntimeHost runtimeHost)
    {
        lock (StartGate)
        {
            if (_running is not null) return;

            var lobby = new CouchCoopLobbyParticipation(runtimeHost);
            Volatile.Write(ref _running, new HeadlessClientNameSync(
                runtimeHost.HasCapability(CouchCoopRuntimeHost.SemanticActionsCapability),
                (netId, name) => lobby.SetClientName(netId, name)));
        }
    }

    // Acknowledgment only means the roster was queued. Applying a name can wait for the game thread.
    internal Task? Accept(ReadOnlyMemory<byte> body)
    {
        if (NamesUnavailable) return null;

        var names = new Dictionary<ulong, string>();
        try
        {
            var entries = JsonSerializer.Deserialize<RosterEntry?[]>(body.Span);
            if (entries is null) return null;
            foreach (var entry in entries)
            {
                if (entry?.NetId is not ulong netId || string.IsNullOrWhiteSpace(entry.Name)
                    || !names.TryAdd(netId, entry.Name))
                    return null;
            }
        }
        catch (JsonException) { return null; }

        lock (_gate)
        {
            var roster = new ReadOnlyDictionary<ulong, string>(names);
            _pending = (roster, SeatNamesRoster.HashBody(body.Span));
            Volatile.Write(ref _latestNames, roster);
            return _worker ??= Task.Run(ApplyPending);
        }
    }

    private void ApplyPending()
    {
        while (true)
        {
            (IReadOnlyDictionary<ulong, string> Names, string Hash) roster;
            lock (_gate)
            {
                if (_pending is not { } next)
                {
                    _worker = null;
                    return;
                }
                roster = next;
                _pending = null;
            }

            try
            {
                var failed = false;
                foreach (var (netId, name) in roster.Names)
                {
                    if (_applied.TryGetValue(netId, out var applied) && applied == name) continue;

                    if (_apply(netId, name))
                    {
                        _applied[netId] = name;
                        // An overwritten name can invalidate the last complete roster even if another action fails.
                        if (applied is not null) Volatile.Write(ref _appliedHash, null);
                    }
                    else failed = true;
                }

                if (!failed) Volatile.Write(ref _appliedHash, roster.Hash);
            }
            catch (Exception exception)
            {
                _log($"seat name sync failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    private sealed record RosterEntry([property: JsonPropertyName("net_id")] ulong? NetId,
        [property: JsonPropertyName("name")] string? Name);
}
