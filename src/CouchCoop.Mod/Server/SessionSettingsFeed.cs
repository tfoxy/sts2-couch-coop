using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using static CouchCoop.Mod.Protocol.SessionWire;

namespace CouchCoop.Mod.Server;

/// <summary>
/// The <c>settings</c> records of one view, and what it has been told by them.
/// </summary>
/// <remarks>
/// A record is composed on the game thread. Hold <see cref="Order"/> from before composing one until it is sent,
/// so that records leave in the order their values were read, and a change that a request caused is part of the
/// answer and not a second record.
/// </remarks>
internal sealed class SessionSettingsFeed : IDisposable
{
    private readonly TouchSession? _touch;
    private readonly IDisposable? _screenSettings;
    private readonly bool _sharedScreen;
    private readonly bool _minor1;
    private readonly Func<BrowserSettingsRequestEnvelope> _held;
    private readonly Func<bool> _lastInput;
    private readonly Channel<bool> _due = Channel.CreateBounded<bool>(1);
    // Game thread only.
    private readonly Dictionary<string, bool> _told = [];
    // The level each volume holds as of the game's latest setter call, or as the last full record read it.
    private readonly Dictionary<string, int> _heldVolumes = [];
    private readonly Dictionary<string, int> _toldVolumes = [];
    // Updated when a record leaves, so a record lost at fallback cannot hide a change from C.
    private BrowserSettingsRequestEnvelope _sentHeld = new("settings");
    private volatile bool _initialSent;
    private string? _toldGestures;
    private volatile bool _open = true;
    private volatile bool _marks;
    private int _everything;
    // The keys the player chose, with the mod's button or as a volume set in the game, that no record sent has named,
    // each with the number of its latest choice. Noted on the game thread; a record takes its own away as it leaves,
    // from another thread.
    private readonly ConcurrentDictionary<string, long> _chosen = new();
    // Game thread only.
    private long _choices;
    // What the record being sent names. One record at a time is between composing and leaving.
    private KeyValuePair<string, long>[] _naming = [];

    internal SessionSettingsFeed(TouchSession? touch, bool sharedScreen, Func<BrowserSettingsRequestEnvelope> held,
        Func<bool>? lastInput = null, Func<Action, IDisposable>? observeSettings = null, bool minor1 = true)
    {
        _touch = touch;
        _sharedScreen = sharedScreen;
        _minor1 = minor1;
        _held = held;
        _lastInput = lastInput ?? (() => false);
        if (touch is null)
        {
            _screenSettings = (observeSettings ?? SessionTouch.ObserveSettings)(SettingsChanged);
            return;
        }
        touch.SettingsChanged += SettingsChanged;
        touch.Replaced += Replaced;
        // Raised inside the mod's own call, so only noted here.
        touch.Changed += _ => _due.Writer.TryWrite(true);
        // Said before the change, in the same call: no record can be composed with the value and without this.
        touch.Chosen += key =>
        {
            if (Chooses) _chosen[key] = ++_choices;
            else Replaced(key);
            _due.Writer.TryWrite(true);
        };
    }

    private bool Chooses => _touch?.OnlyViewer == true || _lastInput();

    internal void SettingsChanged() => _due.Writer.TryWrite(true);

    internal SemaphoreSlim Order { get; } = new(1, 1);

    /// <summary>The view has a track of its own, so the game's volumes are its to hear and to set.</summary>
    internal bool HasTrack { get; private set; }

    /// <summary>The view was given a track of its own. Say so before the first record, and dispose with the view.</summary>
    internal void GiveTrack()
    {
        HasTrack = true;
        SeatGameSound.Applied += VolumeApplied;
    }

    public void Dispose()
    {
        _screenSettings?.Dispose();
        if (_touch is { } touch)
        {
            touch.SettingsChanged -= SettingsChanged;
            touch.Replaced -= Replaced;
        }
        if (HasTrack) SeatGameSound.Applied -= VolumeApplied;
    }

    // Inside the game's setter, on the game thread, also for a request of any viewer. A choice is a level other
    // than the one that held just before the call, whatever the view was last told: several changes before a record keep the order they were made in. Before a full record has read the
    // levels there is nothing to change.
    private void VolumeApplied(GameVolume volume, int percent)
    {
        var key = SessionSound.Keys[(int)volume];
        if (!_heldVolumes.TryGetValue(key, out var held) || held == percent) return;
        _heldVolumes[key] = percent;
        if (_touch?.SettingVolume != true && Chooses) _chosen[key] = ++_choices;
        else Replaced(key);
        _due.Writer.TryWrite(true);
    }

    /// <summary>Signaled when there may be something to tell without a request.</summary>
    internal ChannelReader<bool> Due => _due.Reader;

    /// <summary>The view has access and was told so. Nothing is sent to it otherwise.</summary>
    internal bool Open => _open;

    internal void Close() => _open = false;

    /// <summary>The view was sent <c>gestures</c>, so its inputs may carry pointer marks. Readable from any thread.</summary>
    internal bool Marks => _marks;

    /// <summary>
    /// Call when a record of this feed is certain to be written, and before it is: an input that the client sends
    /// after receiving it must already be accepted.
    /// </summary>
    internal void Leaving(object record)
    {
        if (record is not Dictionary<string, object> fields) return;
        _initialSent = true;
        if (fields.ContainsKey("gestures")) _marks = true;
        if (fields["values"] is Dictionary<string, object> values)
        {
            var held = _sentHeld;
            if (values.TryGetValue("refresh_rate", out var rate) || values.TryGetValue("refreshRate", out rate))
                held = held with { RefreshRate = (int)rate };
            if (values.TryGetValue("stream_freeze_spines", out var freeze) || values.TryGetValue("streamFreezeSpines", out freeze))
                held = held with { StreamFreezeSpines = (bool)freeze };
            if (values.TryGetValue("still_particles", out var particles))
                held = held with { StreamStaticParticles = (bool)particles };
            _sentHeld = held;
        }
        // A key chosen again since this record was composed stays for the next one.
        if (fields.ContainsKey("chosen"))
            foreach (var choice in _naming) _chosen.TryRemove(choice);
    }

    /// <summary>Access came back, so the next record without a request says everything.</summary>
    internal void Reopen()
    {
        Interlocked.Exchange(ref _everything, 1);
        _open = true;
        _due.Writer.TryWrite(true);
    }

    /// <summary>
    /// A record was composed and then not sent, so the next one without a request says everything.
    /// </summary>
    internal void Retell()
    {
        Interlocked.Exchange(ref _everything, 1);
        _due.Writer.TryWrite(true);
    }

    /// <summary>Every setting of the profile, as it holds now.</summary>
    internal Dictionary<string, object> Full(uint view)
    {
        if (_touch is null) return Plain(view, _held(), profile: true);
        var values = Held(rate: true, freeze: true, particles: true);
        var now = _touch.Values;
        foreach (var (key, value) in now) values[key] = _told[key] = value;
        var levels = Levels();
        foreach (var (key, level) in levels) values[key] = _toldVolumes[key] = _heldVolumes[key] = level;
        var record = Record(view, values);
        NameChosen(record, values, now, levels);
        record["unavailable"] = levels.Count == 0 ? [.. SessionSound.Keys, .. _touch.Unavailable] : _touch.Unavailable;
        record["sharedScreen"] = _sharedScreen;
        if (!_initialSent && _touch.InUse) record["inUse"] = true;
        if (_touch.HandGestures is { } gestures)
        {
            _toldGestures = gestures.GetRawText();
            record["gestures"] = gestures;
        }
        return record;
    }

    /// <summary>
    /// A viewer's change was made, on the game thread: it takes the place of a choice before it. One that the
    /// mod refused leaves the choice as it is.
    /// </summary>
    internal void Replaced(string key) => _chosen.TryRemove(key, out _);

    /// <summary>The answer to a request: what it asked for, and whatever else it changed.</summary>
    internal Dictionary<string, object> Answer(uint view, BrowserSettingsRequestEnvelope asked,
        IReadOnlyCollection<string> touched, IReadOnlyCollection<GameVolume> volumes)
    {
        var values = Held(asked.RefreshRate is not null, asked.StreamFreezeSpines is not null,
            asked.StreamStaticParticles is not null);
        var now = _touch!.Values;
        foreach (var key in touched)
            if (now.TryGetValue(key, out var value)) values[key] = value;
        var levels = Levels();
        foreach (var volume in volumes)
        {
            var key = SessionSound.Keys[(int)volume];
            if (levels.TryGetValue(key, out var level)) values[key] = level;
        }
        return WithNews(view, values, now, levels,
            [.. touched, .. volumes.Select(volume => SessionSound.Keys[(int)volume])]);
    }

    /// <summary>What changed since the view was last told, or null if nothing did.</summary>
    internal Dictionary<string, object>? News(uint view, bool profile)
    {
        var everything = Interlocked.Exchange(ref _everything, 0) == 1;
        if (_touch is not null)
        {
            if (profile && (everything || !_initialSent)) return Full(view);
            if (!profile && !_initialSent) return Plain(view, _held());
        }
        var values = new Dictionary<string, object>();
        if (!profile || _touch is null)
        {
            AddHeldChanges(values, profile);
            if (values.Count == 0) return null;
            var plain = Record(view, values);
            if (_touch is not null) plain["sharedScreen"] = _sharedScreen;
            return plain;
        }
        var record = WithNews(view, values, _touch.Values, Levels());
        return values.Count > 0 || record.ContainsKey("gestures") ? record : null;
    }

    /// <summary>A record with the screen settings in the view's own names.</summary>
    internal Dictionary<string, object> Plain(uint view, BrowserSettingsRequestEnvelope settings, bool profile = false)
    {
        var values = new Dictionary<string, object>();
        if (settings.RefreshRate is { } cap and >= 4 and <= 60) values[profile ? "refresh_rate" : "refreshRate"] = cap;
        if (settings.StreamFreezeSpines is { } freeze) values[profile ? "stream_freeze_spines" : "streamFreezeSpines"] = freeze;
        if (profile && _minor1 && settings.StreamStaticParticles is { } particles) values["still_particles"] = particles;
        var record = Record(view, values);
        if (_touch is null) return record;
        record["sharedScreen"] = _sharedScreen;
        if (!_initialSent && _touch.InUse) record["inUse"] = true;
        if (_touch.HandGestures is { } gestures) record["gestures"] = gestures;
        return record;
    }

    private Dictionary<string, object> WithNews(uint view, Dictionary<string, object> values,
        IReadOnlyDictionary<string, bool> now, IReadOnlyDictionary<string, int> levels,
        IReadOnlyCollection<string>? asked = null)
    {
        AddHeldChanges(values, profile: true);
        foreach (var (key, level) in levels)
            if (!_toldVolumes.TryGetValue(key, out var told) || told != level) values[key] = _toldVolumes[key] = level;
        foreach (var (key, value) in now)
            if (!_told.TryGetValue(key, out var told) || told != value) values[key] = _told[key] = value;
        var record = Record(view, values);
        NameChosen(record, values, now, levels, asked);
        if (_touch?.HandGestures is { } gestures && gestures.GetRawText() != _toldGestures)
        {
            _toldGestures = gestures.GetRawText();
            record["gestures"] = gestures;
        }
        return record;
    }

    // Adds the choices not sent yet to a record of the profile, each with the value that holds now. A client takes a
    // key that is not named as the answer to its own change of it, so a choice of an asked key goes in the next record.
    private void NameChosen(Dictionary<string, object> record, Dictionary<string, object> values,
        IReadOnlyDictionary<string, bool> now, IReadOnlyDictionary<string, int> levels,
        IReadOnlyCollection<string>? asked = null)
    {
        var choices = _chosen.ToArray();
        if (asked is not null && choices.Any(choice => asked.Contains(choice.Key))) _due.Writer.TryWrite(true);
        _naming = [.. choices.Where(choice => (now.ContainsKey(choice.Key) || levels.ContainsKey(choice.Key))
                && asked?.Contains(choice.Key) != true)
            .OrderBy(choice => choice.Value)];
        if (_naming.Length == 0) return;
        foreach (var (key, _) in _naming)
            if (levels.TryGetValue(key, out var level)) values[key] = _toldVolumes[key] = level;
            else values[key] = _told[key] = now[key];
        record["chosen"] = _naming.Select(choice => choice.Key).ToArray();
    }

    // The volumes by their keys; empty when this view cannot have them: it has no track, or the game has no settings.
    private Dictionary<string, int> Levels()
        => HasTrack && SeatGameSound.Read() is { } held
            ? SessionSound.Volumes.ToDictionary(setting => setting.Key,
                setting => SessionSound.Percent(held, setting.Volume))
            : [];

    private void AddHeldChanges(Dictionary<string, object> values, bool profile)
    {
        var held = _held();
        var sent = _sentHeld;
        if (held.RefreshRate is { } cap and >= 4 and <= 60 && cap != sent.RefreshRate)
            values[profile ? "refresh_rate" : "refreshRate"] = cap;
        if (held.StreamFreezeSpines is { } freeze && freeze != sent.StreamFreezeSpines)
            values[profile ? "stream_freeze_spines" : "streamFreezeSpines"] = freeze;
        if (profile && _minor1 && held.StreamStaticParticles is { } particles && particles != sent.StreamStaticParticles)
            values["still_particles"] = particles;
    }

    private Dictionary<string, object> Held(bool rate, bool freeze, bool particles)
    {
        var held = _held();
        var values = new Dictionary<string, object>();
        // A cap outside the profile's range, such as none at all, is not a value the client can show.
        if (rate && held.RefreshRate is { } cap and >= 4 and <= 60) values["refresh_rate"] = cap;
        if (freeze && held.StreamFreezeSpines is { } frozen) values["stream_freeze_spines"] = frozen;
        if (particles && _minor1 && held.StreamStaticParticles is { } still) values["still_particles"] = still;
        return values;
    }

    private static Dictionary<string, object> Record(uint view, object values)
        => new() { ["type"] = "settings", ["viewGeneration"] = view, ["values"] = values };
}

/// <summary>
/// What the host does to the settings records it relays for one seat. The host's process declares the touch mod's
/// settings, and the seat's may lack some or all of them: the seat tells which by the values its first full record
/// leaves out. One it lacks would end the view, so a request with any of them waits for that record.
/// </summary>
internal sealed class SeatSettingsRelay
{
    private const int MostWaiting = 64;
    private readonly Queue<JsonElement> _waiting = new();
    // Null until the seat has told.
    private string[]? _lacking;
    // The viewer has been sent a settings record.
    private bool _told;
    private int? _rate;
    private bool? _freeze;
    private bool? _sharedScreen;

    /// <summary>
    /// A seat's record as the viewer can read it now, or null if it is not for the viewer any more. Ask
    /// <see cref="Waiting"/> after sending it.
    /// </summary>
    /// <remarks>
    /// A seat may write a record for the profile before it reads of a fallback to C. With the minor, C's own
    /// records say <c>sharedScreen</c> and never <c>unavailable</c>: the profile's full records say both and its
    /// others neither. Without the minor the names of the values distinguish layers. Tell the first record in
    /// C's names, and keep later changes to the frame limit or animation setting that C has yet to hear.
    /// </remarks>
    internal object? Told(JsonElement record, bool profile, bool minor = true)
    {
        var full = record.TryGetProperty("unavailable", out _);
        var held = record.GetProperty("values");
        object told;
        if (profile) told = full ? Complete(record) : record;
        else if (!full && (minor ? record.TryGetProperty("sharedScreen", out _)
            : !held.TryGetProperty("refresh_rate", out _) && !held.TryGetProperty("stream_freeze_spines", out _)))
            told = record;
        else if (!_told && (full || !minor)) told = Plain(record);
        else
        {
            var plain = Plain(record);
            var values = plain["values"]!.AsObject();
            if (values.TryGetPropertyValue("refreshRate", out var rate) && rate!.GetValue<int>() == _rate)
                values.Remove("refreshRate");
            if (values.TryGetPropertyValue("streamFreezeSpines", out var freeze) && freeze!.GetValue<bool>() == _freeze)
                values.Remove("streamFreezeSpines");
            if (values.Count == 0) return null;
            plain.Remove("inUse");
            plain.Remove("gestures");
            if (_sharedScreen is { } shared) plain["sharedScreen"] = shared;
            told = plain;
        }
        if (held.TryGetProperty("refresh_rate", out var cap) || held.TryGetProperty("refreshRate", out cap))
            _rate = cap.GetInt32();
        if (held.TryGetProperty("stream_freeze_spines", out var frozen) || held.TryGetProperty("streamFreezeSpines", out frozen))
            _freeze = frozen.GetBoolean();
        if (record.TryGetProperty("sharedScreen", out var screen)) _sharedScreen = screen.GetBoolean();
        _told = true;
        return told;
    }

    /// <summary>A seat's full record, naming also every setting the seat lacks.</summary>
    internal JsonObject Complete(JsonElement record)
    {
        var values = record.GetProperty("values");
        _lacking = [.. SessionTouch.SettingKeys.Where(key => !values.TryGetProperty(key, out _))];
        var unavailable = record.GetProperty("unavailable").EnumerateArray().Select(key => key.GetString()!);
        var completed = JsonObject.Create(record)!;
        completed["unavailable"] = new JsonArray(
            [.. unavailable.Union(_lacking).Select(key => (JsonNode)JsonValue.Create(key)!)]);
        return completed;
    }

    private static JsonObject Plain(JsonElement record)
    {
        var values = record.GetProperty("values");
        var named = new JsonObject();
        foreach (var (key, name) in new[] { ("refresh_rate", "refreshRate"), ("stream_freeze_spines", "streamFreezeSpines") })
            if (values.TryGetProperty(key, out var value)) named[name] = JsonNode.Parse(value.GetRawText());
        var plain = JsonObject.Create(record)!;
        plain.Remove("unavailable");
        // A view in C is not told of choices.
        plain.Remove("chosen");
        plain["values"] = named;
        return plain;
    }

    /// <summary>
    /// A viewer's request as this seat can take it now, or null if nothing of it is left or it has to wait. A
    /// request behind a waiting one waits too, so that the last value asked for is the one that holds.
    /// </summary>
    internal byte[]? Request(JsonElement record)
    {
        if (_lacking is null)
        {
            if (_waiting.Count == 0 && !Values(record).Any(item => SessionTouch.SettingKeys.Contains(item.Name)))
                return Encoding.UTF8.GetBytes(record.GetRawText());
            Require(_waiting.Count < MostWaiting);
            _waiting.Enqueue(record);
            return null;
        }
        if (_lacking.Length > 0)
        {
            var values = Values(record);
            var dropped = values.Where(item => _lacking.Contains(item.Name)).ToArray();
            if (dropped.Length > 0)
            {
                Require(dropped.All(item => item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False));
                if (dropped.Length == values.Length) return null;
                var rest = JsonObject.Create(record)!;
                foreach (var item in dropped) rest["values"]!.AsObject().Remove(item.Name);
                return Encoding.UTF8.GetBytes(rest.ToJsonString());
            }
        }
        return Encoding.UTF8.GetBytes(record.GetRawText());
    }

    /// <summary>The requests that waited for the seat's first full record, in order, as this seat can take them.</summary>
    internal IEnumerable<byte[]> Waiting()
    {
        while (_lacking is not null && _waiting.TryDequeue(out var record))
            if (Request(record) is { } request) yield return request;
    }

    /// <summary>The view lost its access or its controls, and with them what it had asked for.</summary>
    internal void Forget() => _waiting.Clear();

    private static JsonProperty[] Values(JsonElement record)
    {
        Exact(record, "type", "viewGeneration", "values");
        return [.. record.GetProperty("values").EnumerateObject()];
    }
}
