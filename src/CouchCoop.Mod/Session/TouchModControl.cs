using System.Text.Json;
using CouchCoop.Mod.Runtime;

namespace CouchCoop.Mod.Session;

/// <summary>Whether the game's mod list has the player's own touch mod, and loaded it.</summary>
internal enum InstalledTouchMod { Absent, Loaded, NotLoaded }

/// <summary>
/// Which copy of the touch mod this process runs, and whether that copy is switched off. One per process.
/// </summary>
/// <remarks>
/// <para>
/// A seat keeps the mod off except while a view with a mod session is active. The host's own game keeps it on
/// except while viewers without a session minor watch or control the host's view and no mod session is active.
/// </para>
/// <para>
/// A seat's game is always watched through a stream; the host's is while a view with a mod session is active.
/// </para>
/// <para>
/// The mod is for the game thread only. <see cref="Decide"/> runs there. Claims may come from any thread and
/// are applied on the game thread, queued ahead of that viewer's input.
/// </para>
/// </remarks>
internal sealed class TouchModControl
{
    /// <summary>The id under which the included copy keeps its saved values.</summary>
    internal const string StorageModId = "couchcoop";

    private readonly bool _seat;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _decided = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _deciding;
    private volatile ITouchMod? _mod;
    private volatile JsonElement[] _settings = [];
    private volatile string[] _keys = [];
    private volatile string[] _unavailable = [];
    private volatile string? _defaults;
    private int _plainViewers; // Protected by _gate, also before the mod decision.
    // Game thread only.
    private int _modSessions;
    private IDisposable? _sessionValues;
    private IDisposable? _suppression;
    private bool _streamed;
    private int _failureLogged;

    internal TouchModControl(bool seat, Action<string> log)
    {
        _seat = seat;
        _log = log;
    }

    /// <summary>Completes once, when it is settled which copy runs, if any.</summary>
    internal Task Decided => _decided.Task;

    /// <summary>How long a viewer with a session minor waits for <see cref="Decided"/>.</summary>
    internal TimeSpan DecisionWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The setting definitions of the copy that runs, as it described them at the decision. Empty before the
    /// decision and when nothing runs.
    /// </summary>
    internal IReadOnlyList<JsonElement> Settings => _settings;

    /// <summary>The keys of <see cref="Settings"/>.</summary>
    internal IReadOnlyList<string> SettingKeys => _keys;

    /// <summary>The keys of <see cref="Settings"/> that the copy said do nothing in this game.</summary>
    internal IReadOnlyList<string> Unavailable => _unavailable;

    /// <summary>
    /// The values a session begins with, as the JSON text the mod takes. Null if the mod did not describe itself:
    /// no session begins then, because the mod's saved values would act in it.
    /// </summary>
    internal string? Defaults => _defaults;

    /// <summary>A copy of the mod runs here. False until <see cref="Decided"/> completes.</summary>
    internal bool Runs => _mod is not null;

    /// <summary>
    /// Settles, once, which copy runs: the player's own if the game loaded it, none if the game knows it and did
    /// not load it, else the included one if it starts.
    /// </summary>
    internal void Decide(InstalledTouchMod installed, Func<ITouchMod?> installedCopy, Func<ITouchMod?> includedCopy)
    {
        if (!BeginDeciding()) return;
        ITouchMod? mod = null;
        string outcome;
        try { (mod, outcome) = Choose(installed, installedCopy, includedCopy); }
        catch (Exception exception) { outcome = $"off: {Summary(exception)}"; }
        Settle(mod, outcome);
    }

    /// <summary>Settles that no copy runs, for a process that cannot ask the game.</summary>
    internal void DecideNothing(string why)
    {
        if (BeginDeciding()) Settle(null, $"off: {why}");
    }

    /// <summary>A viewer without a session minor on this screen. Dispose when it stops watching.</summary>
    internal IDisposable HostViewer() => Claim(by => _plainViewers += by);

    /// <summary>
    /// A viewer of the shared mod session. The first begins it on the game thread and the last ends it.
    /// <paramref name="listen"/> runs before joining, so whoever listens misses nothing the player chooses.
    /// </summary>
    internal TouchSession ModSession(Action<TouchSession>? listen = null)
    {
        var session = new TouchSession(this);
        listen?.Invoke(session);
        Count(() => session.Begin());
        return session;
    }

    internal void End(TouchSession session) => Count(() => session.Release());

    // Includes viewers without a working touch mod: the screen's other settings are still shared.
    internal bool OnlyViewer
    {
        get { lock (_gate) return _modSessions + _plainViewers == 1; }
    }
    internal bool HasSessionViewers
    {
        get { lock (_gate) return _modSessions > 0; }
    }
    internal bool HasSessionValues => _sessionValues is not null;

    internal bool Join()
    {
        bool inUse, first;
        lock (_gate)
        {
            inUse = _modSessions + _plainViewers > 0;
            first = _modSessions++ == 0;
        }
        if (first && Defaults is { } defaults)
            _sessionValues = Use<IDisposable?>(mod => mod.BeginSession(defaults), null);
        if (first) BrowserSettingsChanged?.Invoke();
        return inUse;
    }

    internal void Leave()
    {
        lock (_gate)
            if (--_modSessions != 0) return;
        if (_sessionValues is { } values)
        {
            _sessionValues = null;
            Use(_ =>
            {
                values.Dispose();
                return true;
            }, false);
        }
        BrowserSettingsChanged?.Invoke();
    }

    internal event Action<string>? Replaced;
    internal void Replace(string key) => Replaced?.Invoke(key);

    internal event Action? SettingsChanged;

    internal IDisposable ObserveSettings(Action listener)
    {
        SettingsChanged += listener;
        return new Release(() => SettingsChanged -= listener);
    }

    // The browser only gets unsolicited settings while a session device shares the screen,
    // plus the transitions into and out of that mode.
    private event Action? BrowserSettingsChanged;

    internal IDisposable ObserveBrowserSettings(Action listener)
    {
        BrowserSettingsChanged += listener;
        return new Release(() => BrowserSettingsChanged -= listener);
    }

    internal void NotifySettingsChanged()
    {
        SettingsChanged?.Invoke();
        if (HasSessionViewers) BrowserSettingsChanged?.Invoke();
    }

    internal bool SettingVolume { get; set; }

    /// <summary>
    /// Calls the copy that runs, on the game thread. With none, or when the mod throws, the answer is
    /// <paramref name="otherwise"/>; the first failure is logged.
    /// </summary>
    internal T Use<T>(Func<ITouchMod, T> call, T otherwise)
    {
        if (_mod is not { } mod) return otherwise;
        try { return call(mod); }
        catch (Exception exception)
        {
            if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
                _log($"touch options: the mod failed: {Summary(exception)}");
            return otherwise;
        }
    }

    private bool BeginDeciding()
    {
        lock (_gate)
        {
            if (_deciding) return false;
            _deciding = true;
            return true;
        }
    }

    private static (ITouchMod? Mod, string Outcome) Choose(InstalledTouchMod installed,
        Func<ITouchMod?> installedCopy, Func<ITouchMod?> includedCopy)
    {
        if (installed == InstalledTouchMod.NotLoaded) return (null, "off: the installed mod is not loaded");
        var own = installed == InstalledTouchMod.Loaded;
        var which = own ? "installed mod" : "included copy";
        if ((own ? installedCopy() : includedCopy()) is not { } copy)
            return (null, own ? "off: the installed mod has no interface" : "off: there is no included copy");
        if (copy.ApiVersion != ReflectedTouchMod.Version)
            return (null, $"off: the {which} has interface version {copy.ApiVersion}");
        // The player's own mod starts itself.
        if (!own && !copy.Start(StorageModId)) return (null, "off: the included copy did not start");
        return (copy, $"the {which}");
    }

    private void Settle(ITouchMod? mod, string outcome)
    {
        _log($"touch options: {outcome}");
        lock (_gate) _mod = mod;
        Apply();
        Use(Describe, false);
        _decided.TrySetResult();
    }

    private bool Describe(ITouchMod mod)
    {
        using var description = JsonDocument.Parse(mod.Describe());
        var root = description.RootElement;
        JsonElement[] settings = [.. root.GetProperty("settings").EnumerateArray().Select(setting => setting.Clone())];
        var values = settings.ToDictionary(setting => setting.GetProperty("key").GetString()!,
            setting => setting.GetProperty("default"));
        // Not an offered setting, and never for a session: its touches are marked one by one.
        values["every_click_is_touch"] = JsonSerializer.SerializeToElement(false);
        _unavailable = [.. root.GetProperty("unavailable").EnumerateArray().Select(key => key.GetString()!)];
        _defaults = JsonSerializer.Serialize(values);
        _settings = settings;
        _keys = [.. settings.Select(setting => setting.GetProperty("key").GetString()!)];
        return true;
    }

    private IDisposable Claim(Action<int> count)
    {
        Change(1);
        return new Release(() => Change(-1));

        void Change(int by)
        {
            bool running;
            lock (_gate)
            {
                count(by);
                running = _mod is not null;
            }
            // A plain viewer changes demand even before the mod decision. With nothing running, no game hop.
            if (running) Count(() => { });
        }
    }

    // Joining a mod session and applying switches belong to the game thread, including with no copy of the mod.
    private void Count(Action change)
    {
        if (!CouchCoopMod.EngineAvailable && GameMainThread.Source == SpirectlGameMainThread.Instance)
        {
            lock (_gate) change();
            return;
        }
        _ = GameMainThread.InvokeAsync(() =>
        {
            change();
            Apply();
            return Task.FromResult(true);
        });
    }

    // Game thread only.
    private void Apply()
    {
        if (_mod is null) return;
        bool off;
        lock (_gate) off = !HasSessionValues && (_seat || _plainViewers > 0);
        var streamed = _seat || HasSessionValues;
        if (streamed != _streamed)
        {
            _streamed = streamed;
            Use(mod =>
            {
                mod.SetStreamed(streamed);
                return true;
            }, false);
        }
        if (off)
        {
            _suppression ??= Use<IDisposable?>(mod => mod.Suppress(), null);
        }
        else if (_suppression is { } held)
        {
            _suppression = null;
            Use(_ =>
            {
                held.Dispose();
                return true;
            }, false);
        }
    }

    private static string Summary(Exception exception)
    {
        var cause = exception.GetBaseException();
        return $"{cause.GetType().Name}: {cause.Message}";
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
