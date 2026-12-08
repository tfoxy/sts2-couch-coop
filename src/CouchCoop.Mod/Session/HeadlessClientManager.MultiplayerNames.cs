using System.Text.Json.Serialization;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Hand this manager the host's view of who is in the session (netId → resolved display name), so the roster
    /// it publishes to the seats names EVERYONE the host can name — not just the couch slots it allocated.
    /// <para>
    /// A seat resolves names through <c>NullPlatformUtilStrategy</c>, which knows only
    /// <see cref="MultiplayerNamesFile"/>. So the host itself (netId = its SteamID64 on a Steam-hosted session)
    /// and any genuine remote Steam friend are un-nameable on a seat unless they are in that file — which is why
    /// a seat used to render the host as a 17-digit number. See
    /// <see cref="CouchCoopLobbyParticipation.RosterNames"/> for where the names come from.
    /// </para>
    /// <para>
    /// Rewrites the file only when the roster actually changes something, so this is cheap enough to call on every
    /// browser join message and on every host-side roster change.
    /// </para>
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

    /// <summary>
    /// Write the active co-op name roster to <see cref="MultiplayerNamesFile"/> in the host's user directory, in the
    /// game's <c>mp_names.json</c> format (<c>[{"net_id":1002,"name":"tess"}]</c>). Real-launcher only (skipped
    /// under the test launcher, which leaves <c>_gameExe</c> null, so unit tests never touch the filesystem;
    /// <see cref="BuildMultiplayerNameEntries"/> is where the content itself is tested). Caller holds
    /// <c>_lock</c>. Best-effort: a write failure only means a headless falls back to showing raw netIds.
    /// Anonymous joins (no name) are omitted and render as their netId.
    /// <para>
    /// This is also the write side of the mod's DURABLE netId→name roster, and it must stay accurate: the file
    /// outlives the host process and is the only place a player's chosen name is persisted (the game's save has
    /// NetIds but no names), so it is what lets a RELOADED saved multiplayer run label its seats instead of showing
    /// "Player 1003". Republishing the whole roster before every spawn — not just the joiner — is what keeps that
    /// map complete. Never blank the file to "clean up" stale entries; see <see cref="MultiplayerNamesFile"/>.
    /// </para>
    /// </summary>
    private void WriteMultiplayerNamesFileLocked(int newSlot, string? newName)
    {
        if (_gameExe is null)
        {
            return;
        }

        try
        {
            var path = MultiplayerNameStore.ResolveWritePath();
            if (path is null) return;
            var entries = BuildMultiplayerNameEntries(
                joiningNetId: newSlot >= MinSlot ? SlotToNetId(newSlot) : null,
                joiningName: newName,
                claimedSlotNames: _nameToSlot.Select(kv => (SlotToNetId(kv.Value), kv.Key)).ToList(),
                publishedNames: _publishedNames,
                existingEntries: ReadMultiplayerNames());

            MultiplayerNameStore.Write(path, entries);
        }
        catch (Exception ex)
        {
            CouchCoopLog.Warn($"failed writing {MultiplayerNamesFile}: {ex.GetType().Name}: {ex.Message}");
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

    // Matches the game's NullMultiplayerName record shape (snake_case net_id) so NullPlatformUtilStrategy parses it.
    internal sealed class MultiplayerNameEntry
    {
        [JsonPropertyName("net_id")] public ulong net_id { get; set; }
        [JsonPropertyName("name")] public string name { get; set; } = "";
    }

    /// <summary>
    /// Read the shared <c>mp_names.json</c> roster (host-written before spawning each headless) into a
    /// netId→display-name map. Empty on a missing/unreadable/malformed file. A running
    /// headless instance (which has no <see cref="HeadlessClientManager"/> of its own) calls this to re-apply a
    /// LATER joiner's name as a local <c>SetClientName</c> override — the game itself only reads the file once at
    /// startup, so an already-running headless would otherwise render a newcomer as their raw netId.
    /// </summary>
    public static IReadOnlyDictionary<ulong, string> ReadMultiplayerNames() => MultiplayerNameStore.Read();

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

    private void RemoveNameForSlotLocked(int slot)
    {
        var name = ClaimedNameForSlotLocked(slot);
        if (name is not null) _nameToSlot.Remove(name);
    }
}
