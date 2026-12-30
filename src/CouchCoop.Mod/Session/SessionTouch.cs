using System.IO;
using System.Runtime.Loader;
using System.Text.Json;
using CouchCoop.Mod.Runtime;
using MegaCrit.Sts2.Core.Modding;

namespace CouchCoop.Mod.Session;

/// <summary>
/// This process's touch mod. It is not link-compiled into hot-reloaded servers, so every server generation
/// shares the one decision and the one switch.
/// </summary>
public static class SessionTouch
{
    /// <summary>The standalone mod's id, which is also its assembly's name.</summary>
    internal const string InstalledModId = "bettertouch";

    /// <summary>The included copy, carried beside this assembly.</summary>
    internal const string IncludedAssembly = "CouchCoop.BetterTouch";

    private static int _decisionScheduled;

    private static readonly TouchModControl OwnProcess = new(CouchCoopMod.IsHeadlessClient, CouchCoopLog.Info);

    internal static TouchModControl Process { get; set; } = OwnProcess;

    /// <summary>A viewer without a session minor on this screen. Dispose when it stops watching.</summary>
    public static IDisposable HostViewer() => Process.HostViewer();

    /// <summary>
    /// A claim on the shared mod session by a view that joined with a session minor. Dispose when the view ends.
    /// </summary>
    public static TouchSession ModSession(Action<TouchSession>? listen = null) => Process.ModSession(listen);

    /// <summary>A request may have changed the frame limit or animation setting of this screen.</summary>
    public static void NotifySettingsChanged() => Process.NotifySettingsChanged();

    /// <summary>Listen for screen-wide frame limit or animation changes, also without a mod session.</summary>
    public static IDisposable ObserveSettings(Action listener) => Process.ObserveSettings(listener);

    /// <summary>Whether a viewer with a session minor is using this screen.</summary>
    public static bool HasSessionViewers => Process.HasSessionViewers;

    /// <summary>Listen for changes to the browser's shared settings and sharing state.</summary>
    public static IDisposable ObserveBrowserSettings(Action listener) => Process.ObserveBrowserSettings(listener);

    /// <summary>
    /// The setting definitions of the copy that runs. Read them after <see cref="WaitForDecisionAsync"/> succeeds.
    /// </summary>
    public static IReadOnlyList<JsonElement> Settings => Process.Settings;

    /// <summary>The keys of <see cref="Settings"/>.</summary>
    public static IReadOnlyList<string> SettingKeys => Process.SettingKeys;

    /// <summary>
    /// Waits until it is settled which copy runs, as everything a viewer with a session minor is told depends on
    /// it. False if the wait ran out first.
    /// </summary>
    public static async Task<bool> WaitForDecisionAsync(CancellationToken token)
    {
        var process = Process;
        // Only a game schedules the decision. A process without an engine has no mod list to ask.
        if (process == OwnProcess && !CouchCoopMod.EngineAvailable) process.DecideNothing("no engine");
        try
        {
            await process.Decided.WaitAsync(process.DecisionWait, token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    /// <summary>Decides which copy runs, once the game has loaded all mods.</summary>
    internal static void ScheduleDecision()
    {
        if (Interlocked.Exchange(ref _decisionScheduled, 1) != 0) return;

        try
        {
            if (!GameDeferred.Post(DecideInGame)) Process.DecideNothing("the game is closing");
        }
        catch (Exception exception)
        {
            Process.DecideNothing($"{exception.GetType().Name}: {exception.Message}");
        }
    }

    internal static InstalledTouchMod Installed(IEnumerable<(string? Id, string LoadState)> mods)
    {
        // A mod added while the game runs was neither switched off nor failed: this run does not know it.
        var states = mods.Where(mod => string.Equals(mod.Id?.Trim(), InstalledModId, StringComparison.OrdinalIgnoreCase)
                && mod.LoadState != nameof(ModLoadState.AddedAtRuntime))
            .Select(mod => mod.LoadState)
            .ToArray();
        if (states.Contains(nameof(ModLoadState.Loaded))) return InstalledTouchMod.Loaded;
        return states.Length > 0 ? InstalledTouchMod.NotLoaded : InstalledTouchMod.Absent;
    }

    private static void DecideInGame()
    {
        InstalledTouchMod installed;
        try
        {
            installed = Installed(ModManager.Mods.Select(mod => (mod.manifest?.id, mod.state.ToString())));
        }
        catch (Exception exception)
        {
            Process.DecideNothing($"the mod list is unreadable: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        Process.Decide(installed, () => ReflectedTouchMod.Find(InstalledModId), Included);
    }

    private static ITouchMod? Included()
    {
        if (ReflectedTouchMod.Find(IncludedAssembly) is { } loaded) return loaded;
        var couch = typeof(SessionTouch).Assembly;
        var path = Path.Combine(Path.GetDirectoryName(couch.Location)!, IncludedAssembly + ".dll");
        if (!File.Exists(path)) return null;
        var context = AssemblyLoadContext.GetLoadContext(couch) ?? AssemblyLoadContext.Default;
        return ReflectedTouchMod.From(context.LoadFromAssemblyPath(path));
    }
}
