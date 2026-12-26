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
/// except while a viewer without a session minor watches or controls the host's view: such a viewer confirms
/// and enlarges on its own device.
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
    private int _plainViewers;
    private int _modSessions;
    // Game thread only.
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

    /// <summary>A viewer without a session minor on the host's own view. Dispose when it stops watching.</summary>
    internal IDisposable HostViewer() => Claim(by => _plainViewers += by);

    /// <summary>
    /// A view with a mod session, which begins on the game thread. Dispose when the view ends. Only a session the
    /// mod really began lifts a seat's suppression: without one, its saved values would act.
    /// <paramref name="listen"/> runs before that, so whoever listens from there misses nothing the player chooses.
    /// </summary>
    internal TouchSession ModSession(Action<TouchSession>? listen = null)
    {
        var session = new TouchSession(this);
        listen?.Invoke(session);
        Count(_ => { }, 0, () => CountSession(session.Begin(), 1));
        return session;
    }

    internal void End(TouchSession session) => Count(_ => { }, 0, () => CountSession(session.Release(), -1));

    private void CountSession(bool begun, int by)
    {
        if (!begun) return;
        lock (_gate) _modSessions += by;
    }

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
        Count(count, 1);
        return new Release(() => Count(count, -1));
    }

    // The mod's part runs on the game thread: `first`, then the switches.
    private void Count(Action<int> count, int by, Action? first = null)
    {
        bool running;
        lock (_gate)
        {
            count(by);
            running = _mod is not null;
        }
        // With nothing to switch, a viewer costs the game thread nothing.
        if (running)
            _ = GameMainThread.InvokeAsync(() =>
            {
                first?.Invoke();
                Apply();
                return Task.FromResult(true);
            });
    }

    // Game thread only.
    private void Apply()
    {
        bool off, streamed;
        lock (_gate)
        {
            off = _seat ? _modSessions == 0 : _plainViewers > 0;
            streamed = _seat || _modSessions > 0;
        }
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
