using System.Globalization;
using System.Text.Json;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Protocol;

internal static partial class SessionProfile
{
    // Keep the capability off until both installed receivers support the same movement contract.
    internal static bool Enabled => Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_B") == "1";

    internal static readonly IReadOnlyDictionary<string, ulong> Seats = Enumerable.Range(2, 32)
        .ToDictionary(slot => "seat-" + slot.ToString(CultureInfo.InvariantCulture), HeadlessClientManager.SlotToNetId);

    internal static readonly IReadOnlyDictionary<string, string> Actions = new Dictionary<string, string>
    {
        ["confirm"] = "faceSouth",
        ["back"] = "faceEast",
    };

    internal static readonly byte[] Bytes = JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = 1,
        settings = new object[]
        {
            new { key = "refresh_rate", type = "range", label = "Refresh rate", @default = 24, min = 4, max = 60,
                step = 1, scope = "host", applies = "live", group = "performance", impact = new[] { "fps", "delay", "battery" },
                help = "Limit the number of game updates per second for every player." },
            new { key = "stream_freeze_spines", type = "bool", label = "Freeze character animations", @default = false,
                scope = "host", applies = "live", group = "performance", impact = new[] { "fps", "battery" },
                help = "Reduce work on the host by pausing character animations." },
        },
        presets = new[]
        {
            new { id = "balanced", label = "Balanced", values = new { refresh_rate = 24, stream_freeze_spines = false } },
            new { id = "smooth", label = "Smooth", values = new { refresh_rate = 60, stream_freeze_spines = false } },
        },
        actions = new[]
        {
            new { id = "confirm", label = "Confirm", kind = "confirm" },
            new { id = "back", label = "Back", kind = "trigger" },
        },
        seats = Seats.Keys.Select(id => new { id, label = "Seat " + id[5..] }),
        gestures = new { peek = true, drag = true, scroll = true },
    });

    internal static object[] Layers()
    {
        object stream = new { layer = "C", features = new[] { new { id = "stream", label = "Live view" } },
            fallback = "Live view required", requires = new[] { "stream" } };
        if (!Enabled) return [stream];
        return [stream, new { layer = "B", schema = 1, bytes = Bytes.Length, sha256 = Digest(Bytes),
            features = new[] { new { id = "controls", label = "Seat and game controls" },
                new { id = "movement", label = "Immediate card movement" } },
            fallback = "Use live view without local card movement or added controls",
            requires = new[] { "profile", "movement" } }];
    }
}

internal sealed record SessionSelection(string Kind, string Id, uint Revision);

// Each view owns a single short-lived availability grant. Refresh, revocation, and authorization
// all serialize on the grant itself. Neither the renderer nor the input thread waits on the network.
internal sealed class SessionChoices
{
    private uint _revision;
    private long _issued;
    private string[] _seats = [];
    private bool _active;

    internal object Publish(uint view, string[] seats, long now, uint? relayRevision = null)
    {
        lock (this)
        {
            var revision = relayRevision ?? checked(_revision + 1);
            SessionWire.Require(revision > _revision);
            _revision = revision;
            _issued = now;
            _seats = seats;
            _active = true;
            return new { type = "choices", viewGeneration = view, revision, actions = SessionProfile.Actions.Keys, seats };
        }
    }

    internal void Clear() { lock (this) _active = false; }

    internal bool Allows(SessionSelection selection, long now, bool seatPipe = false)
    {
        lock (this)
        {
            if (!_active || now < _issued || now - _issued >= 500 || selection.Revision != _revision) return false;
            return selection.Kind switch
            {
                "action" => SessionProfile.Actions.ContainsKey(selection.Id),
                // Only the allocating host has a roster. The authenticated seat checks grant lifetime
                // and identity, while the host checks the actual candidate before and after the round trip.
                "seat" => SessionProfile.Seats.ContainsKey(selection.Id) && (seatPipe || _seats.Contains(selection.Id)),
                _ => false,
            };
        }
    }
}
