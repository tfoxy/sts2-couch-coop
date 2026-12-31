using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Protocol;

// The host screen belongs to the host for this server's lifetime. A seat can change hands
// even between roster deliveries, so both the picker and joining sockets use its ownership counter.
internal sealed class SessionPlayerIds
{
    internal sealed record Owner(ulong NetId, string Name, long Changes, string Id);
    private readonly Dictionary<ulong, Owner> _owners = [];
    internal object Gate { get; } = new();
    internal string Host { get; } = Guid.NewGuid().ToString("N");

    internal Owner? Find(string id)
    {
        lock (Gate) return _owners.Values.FirstOrDefault(owner => owner.Id == id);
    }

    internal string ForSeat(ulong netId, string name, long changes)
    {
        lock (Gate)
        {
            if (!_owners.TryGetValue(netId, out var owner) || owner.Changes != changes
                || !string.Equals(owner.Name, name, StringComparison.OrdinalIgnoreCase))
                _owners[netId] = owner = new(netId, name, changes, Guid.NewGuid().ToString("N"));
            return owner.Id;
        }
    }

    internal void RetireMissing(HashSet<ulong> present)
    {
        lock (Gate)
            foreach (var key in _owners.Keys)
                if (!present.Contains(key)) _owners.Remove(key);
    }
}

// A single writer on the game's thread publishes the document and its icon allowlist together.
// Neither a GET nor a change to this list owns an assignment.
internal sealed class SessionPlayers(ICouchCoopAssetHttpAdapter assets)
{
    internal const string Path = "/client/session/players.json";
    internal const string IconPrefix = "/client/session/icon/";
    internal sealed record Snapshot(IReadOnlyDictionary<SessionLanguage, byte[]> Documents, IReadOnlyDictionary<string, Task<byte[]?>> Icons)
    {
        internal byte[] ForLanguage(SessionLanguage language) => Documents[language];
    }
    private sealed record Row(string Id, string Name, bool? Host, string? Icon, int Devices, bool Joinable, string? Reason,
        [property: JsonIgnore] string? ReasonKey);
    private static readonly JsonSerializerOptions Json = new(BrowserJson.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private Row[] _players = [];
    private bool _nameEntry;
    private uint _revision;
    private volatile Snapshot _current = new(EncodeAll(0, false, [], out _), new Dictionary<string, Task<byte[]?>>());

    internal Snapshot Current => _current;

    internal void Publish(SessionFacts facts, BrowserSessionRegistry registry, IReadOnlyList<MirrorSeatDescription> seats,
        bool hostAllowed, int hostDevices)
    {
        var roster = facts.Roster;
        var mode = BrowserAssignmentClassifier.MirrorModeFor(roster);
        var rows = new List<Row>();
        var present = new HashSet<ulong>();
        var nameEntry = false;
        if (roster is not null && roster.RootScene != RosterRootScenes.MainMenu
            && mode is "mp-character-select" or "mp-load-game" or "mp-run")
        {
            var players = BrowserAssignmentClassifier.PickerRoster(roster, registry);
            var statuses = registry.PreviewSeats(roster, seats);
            var byId = seats.ToDictionary(seat => seat.NetId);
            foreach (var player in players)
            {
                MirrorSeatNetIds.TryParsePlayerId(player.PlayerId, out var netId);
                if (!player.IsHost && !MirrorSeatNetIds.IsMirrorSeat(netId)) continue;
                var seat = byId.GetValueOrDefault(netId);
                var status = player.IsHost
                    ? hostAllowed ? MirrorSeatStatus.Ready : new MirrorSeatStatus("blocked", "The host is not sharing this screen.")
                    : statuses.GetValueOrDefault(netId, MirrorSeatStatus.Ready);
                if (!present.Add(netId)) continue;
                var name = player.IsHost ? player.Name : SeatName(seat, player.Name);
                var id = player.IsHost ? registry.PlayerIds.Host : registry.PlayerIds.ForSeat(netId, name, seat.OwnerChangesFor(name));
                rows.Add(new Row(id, DisplayName(name), player.IsHost ? true : null, IconPath(player.CharacterId),
                    Math.Clamp(player.IsHost ? hostDevices : seat.Devices, 0, 64), status.IsReady, status.Reason, ReasonKey(status.Status)));
            }

            if (mode == "mp-character-select" && seats.Count > 0 && roster.Lobby is { NetType: NetTypeNames.Host } lobby)
            {
                // Count genuine remote players and slots still joining. A retained process without
                // its last device can be given to a new name even before the lobby removes its peer.
                var occupied = lobby.Seats.Select(seat => seat.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var seat in seats)
                {
                    var id = MirrorSeatNetIds.ToPlayerId(seat.NetId);
                    if (seat.Devices > 0) occupied.Add(id);
                    else if (seat.ReconnectPending) occupied.Remove(id);
                }
                nameEntry = occupied.Count < (facts.LobbyCap is > 1 and < 64 ? facts.LobbyCap.Value : 64);
            }
        }

        // An unreadable roster says nothing about ownership. Even a readable screen can
        // hide a connected player, a reconnect claim or the second row with the same name.
        if (roster is not null)
        {
            foreach (var seat in seats)
                if (seat.Devices > 0 || seat.ReconnectPending || seat.ClaimedName is not null)
                    present.Add(seat.NetId);
            registry.PlayerIds.RetireMissing(present);
        }
        var playersNow = rows.OrderBy(row => row.Name, StringComparer.Ordinal).Take(64).ToArray();
        if (nameEntry == _nameEntry && playersNow.SequenceEqual(_players)) return;
        var documents = EncodeAll(checked(_revision + 1), nameEntry, playersNow, out var keepsIcons);
        var icons = new Dictionary<string, Task<byte[]?>>(StringComparer.Ordinal);
        if (keepsIcons)
        {
            foreach (var row in playersNow)
            {
                if (row.Icon is not { } path || icons.ContainsKey(path)) continue;
                icons[path] = _current.Icons.TryGetValue(path, out var pending) ? pending : LoadIconAsync(path);
            }
        }
        _nameEntry = nameEntry;
        _players = playersNow;
        _revision++;
        _current = new Snapshot(documents, icons);
    }

    // A live binding can lead the game's display name. A dormant reconnect claim
    // can outlive its process and must not override the next roster.
    internal static string SeatName(MirrorSeatDescription seat, string rosterName)
        => (seat.Devices > 0 || seat.ProcessLive) && seat.ClaimedName is { } claimed ? claimed : rosterName;

    private static string? ReasonKey(string status) => status switch
    {
        "blocked" => "player_blocked",
        MirrorSeatStatuses.Stuck => "player_stuck",
        MirrorSeatStatuses.Offline => "player_offline",
        MirrorSeatStatuses.Finished => "player_finished",
        _ => null,
    };

    private static IReadOnlyDictionary<SessionLanguage, byte[]> EncodeAll(uint revision, bool nameEntry, Row[] rows,
        out bool keepsIcons)
    {
        keepsIcons = false;
        var documents = new Dictionary<SessionLanguage, byte[]>();
        foreach (var language in SessionLanguage.All)
        {
            var players = language == SessionLanguage.English ? rows : rows.Select(row => row.ReasonKey is { } key
                ? row with { Reason = language.Text(key) } : row).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { revision, nameEntry, players }, Json);
            if (bytes.Length > 65536)
            {
                // A 256-byte name can expand to 768 bytes of surrogate escapes. Omit optional
                // icons only from the documents that exceed the limit.
                players = players.Select(row => row with { Icon = null }).ToArray();
                bytes = JsonSerializer.SerializeToUtf8Bytes(new { revision, nameEntry, players }, Json);
            }
            else keepsIcons = true;
            documents.Add(language, bytes);
        }
        return documents;
    }

    private static string DisplayName(string name)
    {
        if (Encoding.UTF8.GetByteCount(name) <= 256 && !name.Any(char.IsControl) && !string.IsNullOrWhiteSpace(name)) return name;
        var clean = new StringBuilder();
        var remaining = 256;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if ((remaining -= rune.Utf8SequenceLength) < 0) break;
            clean.Append(rune);
        }
        return BrowserAssignmentClassifier.NullIfBlank(clean.ToString()) ?? "Player";
    }

    private static string? IconPath(string? character)
    {
        var id = character?.Trim();
        return id is { Length: > 0 and <= 128 } && !id.Contains("..", StringComparison.Ordinal)
            && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? IconPrefix + id + ".png" : null;
    }

    private async Task<byte[]?> LoadIconAsync(string path)
    {
        try
        {
            var character = path[IconPrefix.Length..^4];
            var image = await assets.TryGetAssetAsync($"model://characters/{character}/icon").ConfigureAwait(false);
            return image is { Error: null, ContentType: "image/png", Bytes.Length: > 0 and <= 262144 } ? image.Bytes : null;
        }
        catch (Exception) { return null; } // A missing icon leaves the row usable.
    }
}
