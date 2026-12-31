using System.Text.Json.Serialization;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    private readonly SeatNamesPublisher _seatNames = new();
    private List<MultiplayerNameEntry>? _lastSeatNames;

    /// <summary>
    /// Include players outside the couch slots in the durable and relayed rosters.
    /// Rewrites the file only when the published names change.
    /// </summary>
    public void PublishRosterNames(IReadOnlyList<(ulong NetId, string Name)> roster)
    {
        if (roster.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var changed = false;
            foreach (var (netId, rawName) in roster)
            {
                var name = NormalizeName(rawName);
                if (name is null)
                {
                    continue;
                }

                if (!_publishedNames.TryGetValue(netId, out var known) || !string.Equals(known, name, StringComparison.Ordinal))
                {
                    _publishedNames[netId] = name;
                    changed = true;
                }
            }

            if (changed)
            {
                WriteMultiplayerNamesFileLocked(newSlot: 0, newName: null);
            }
        }
    }

    /// <summary>Build the merged roster once for the durable file and the ready seats. Caller holds <c>_lock</c>.</summary>
    private void WriteMultiplayerNamesFileLocked(int newSlot, string? newName)
    {
        if (_gameExe is null && !_supportsSharedRelay) return;

        List<MultiplayerNameEntry>? entries = null;
        try
        {
            // Injected launchers exercise delivery without touching the durable store.
            var path = _gameExe is null ? null : MultiplayerNameStore.ResolveWritePath();
            if (path is null && !_supportsSharedRelay) return;
            entries = BuildMultiplayerNameEntries(
                joiningNetId: newSlot >= MinSlot ? SlotToNetId(newSlot) : null,
                joiningName: newName,
                claimedSlotNames: _nameToSlot.Select(kv => (SlotToNetId(kv.Value), kv.Key))
                    .Concat(_unclaimedSeatNames.Select(kv => (SlotToNetId(kv.Key), kv.Value))).ToList(),
                publishedNames: _publishedNames,
                existingEntries: path is null ? new Dictionary<ulong, string>() : ReadMultiplayerNames());

            if (path is not null) MultiplayerNameStore.Write(path, entries);
        }
        catch (Exception ex)
        {
            CouchCoopLog.Warn($"failed writing {MultiplayerNamesFile}: {ex.GetType().Name}: {ex.Message}");
        }

        if (_supportsSharedRelay && entries is not null
            && (_lastSeatNames is null || !_lastSeatNames.Select(entry => (entry.net_id, entry.name))
                .SequenceEqual(entries.Select(entry => (entry.net_id, entry.name)))))
        {
            _seatNames.Publish(SeatNamesRoster.Create(entries));
            _lastSeatNames = entries;
        }
    }

    /// <summary>
    /// The content of <see cref="MultiplayerNamesFile"/>, in descending order of authority. Pure so the merge order
    /// is testable without a game install.
    /// <list type="number">
    /// <item>the seat being bound right now (<paramref name="joiningNetId"/>), which is not in the claim map yet;</item>
    /// <item>every live name→slot CLAIM — the browser-chosen names this host allocated;</item>
    /// <item>the host's published roster (itself + remote players; see <see cref="PublishRosterNames"/>) — BELOW
    /// the claims, because a claim is the name that player typed for this seat, while the roster is the host's
    /// resolution of the same seat and may lag it by a state tick;</item>
    /// <item>whatever the file already said, so entries this session knows nothing about SURVIVE. The file is the
    /// only persistent netId→name memory (the save stores NetIds only), so a rewrite that dropped them would erase
    /// the labels a reloaded saved run is relabelled from — see <see cref="MultiplayerNamesFile"/> on why staleness
    /// here is the intended fallback rather than a hazard.</item>
    /// </list>
    /// </summary>
    internal static List<MultiplayerNameEntry> BuildMultiplayerNameEntries(
        ulong? joiningNetId,
        string? joiningName,
        IReadOnlyList<(ulong NetId, string Name)> claimedSlotNames,
        IReadOnlyDictionary<ulong, string> publishedNames,
        IReadOnlyDictionary<ulong, string> existingEntries)
    {
        var entries = new List<MultiplayerNameEntry>();
        var seen = new HashSet<ulong>();

        void Add(ulong netId, string? rawName)
        {
            var name = NormalizeName(rawName);
            if (name is null || !seen.Add(netId))
            {
                return;
            }

            entries.Add(new MultiplayerNameEntry { net_id = netId, name = name });
        }

        if (joiningNetId is ulong joining)
        {
            Add(joining, joiningName);
        }

        foreach (var (netId, name) in claimedSlotNames)
        {
            Add(netId, name);
        }

        foreach (var (netId, name) in publishedNames)
        {
            Add(netId, name);
        }

        foreach (var (netId, name) in existingEntries)
        {
            Add(netId, name);
        }

        return entries;
    }

    // Shared shape of the durable file and the pipe roster.
    internal sealed class MultiplayerNameEntry
    {
        [JsonPropertyName("net_id")] public ulong net_id { get; set; }
        [JsonPropertyName("name")] public string name { get; set; } = "";
    }

    /// <summary>Names for browser roster fallback, from the durable store on the host and the pipe on a seat.</summary>
    public static IReadOnlyDictionary<ulong, string> ReadMultiplayerNames()
        => CouchCoopMod.IsHeadlessClient ? HeadlessClientNameSync.LatestNames : MultiplayerNameStore.Read();

    /// <summary>
    /// The display name currently CLAIMING <paramref name="slot"/>, or null when it is unclaimed. Caller
    /// holds <c>_lock</c>.
    /// </summary>
    /// <remarks>
    /// Extracted from <see cref="RemoveNameForSlotLocked"/> (which now calls it) because the host
    /// connectivity log needs the same scan without the removal — and because several of its call sites sit
    /// immediately BEFORE a claim-clearing line, where reading the name afterwards silently degrades every
    /// message to "A player".
    /// </remarks>
    private string? ClaimedNameForSlotLocked(int slot)
    {
        foreach (var kv in _nameToSlot)
        {
            if (kv.Value == slot)
            {
                return kv.Key;
            }
        }

        return null;
    }

    private string? SeatNameForSlotLocked(int slot)
        => ClaimedNameForSlotLocked(slot) ?? _unclaimedSeatNames.GetValueOrDefault(slot);

    // A name can be replaced and then reclaimed between two roster deliveries.
    private readonly Dictionary<int, long> _ownerChanges = [];

    private void RemoveNameForSlotLocked(int slot)
    {
        var name = ClaimedNameForSlotLocked(slot);
        if (name is not null) _nameToSlot.Remove(name);
        if (_unclaimedSeatNames.Remove(slot) || name is not null)
            _ownerChanges[slot] = _ownerChanges.GetValueOrDefault(slot) + 1;

        if (name is null) return;
        // A device can have moved to another seat under the same name while this claim stood.
        // Keep the surviving seat's identity when it inherits the claim, including a presentation return.
        var survivor = _unclaimedSeatNames
            .Where(pair => string.Equals(pair.Value, name, StringComparison.OrdinalIgnoreCase)
                && HasConnectedDeviceLocked(pair.Key))
            .OrderBy(pair => pair.Key)
            .FirstOrDefault();
        if (survivor.Key < MinSlot) return;
        _unclaimedSeatNames.Remove(survivor.Key);
        _nameToSlot[survivor.Value] = survivor.Key;
    }
}
