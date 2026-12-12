using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Runtime;

namespace CouchCoop.Mod.Session;

/// <summary>Capture availability for this process's own view, with deferred loading on a windowed host.</summary>
internal static class RenderStreamSelf
{
    private static DeferredCapture? _deferredCapture;
    private static RenderStreamCaptureHelpers? _helpers;

    // Availability is advertised before a windowed host loads the capture.
    public static bool Enabled { get; private set; }

    internal static void MarkLoaded() => Enabled = true;

    internal static bool HelpersInstalled => _helpers?.Installed == true;

    internal static void StartHelpers(bool windowedHost)
    {
        if (!Enabled || _helpers is not null) return;
        _helpers = new(windowedHost, () =>
        {
            if (!windowedHost) { RenderStreamItemTagger.Install(); return; }
            RenderStreamItemTagger.Attach();
            StreamCardRewardPlacementPatch.Attach();
        }, () =>
        {
            StreamCardRewardPlacementPatch.Remove();
            RenderStreamItemTagger.Remove();
        }, RenderStreamHoverTipOwner.Install);
        _helpers.Start();
    }

    internal static void SetCaptureAttached(bool attached) => _helpers?.SetAttached(attached);

    internal enum HostCaptureOutcomeKind { Off, Prepared, Loaded, Unavailable }
    internal readonly record struct HostCaptureOutcome(HostCaptureOutcomeKind Kind, string? Message,
        DeferredCapture? Deferred = null);

    internal sealed class DeferredCapture(string extension, Func<string, RenderCaptureExtensionLoader.LoadResult> load,
        RenderCaptureLoadProbe? captureLoadProbe = null)
    {
        private readonly object _gate = new();
        private readonly RenderCaptureLoadProbe _loadProbe = captureLoadProbe ?? RenderCaptureLoadProbe.Shared;
        private bool _loaded;
        private bool _pending;
        private long _pendingPost;
        private bool _stopped;

        internal void CouchUsed(Action<Action, Action> defer)
        {
            long post;
            lock (_gate)
            {
                if (_loaded || _pending || _stopped) return;
                _pending = true;
                post = ++_pendingPost;
            }
            void Dropped()
            {
                lock (_gate)
                {
                    if (_pendingPost == post) _pending = false;
                }
            }

            try
            {
                RenderStreamWarmup.Start();
                defer(() =>
                {
                    lock (_gate)
                    {
                        if (!_pending || _pendingPost != post) return;
                        _pending = false;
                        if (_stopped) return;
                        try
                        {
                            if (EnsureLoaded() is { } failure && _loadProbe.BlockedReason is null)
                                CouchCoopLog.Info($"host render-capture {failure}; keeping the old renderer");
                        }
                        catch (Exception exception) { Report(exception); }
                    }
                }, Dropped);
            }
            catch (Exception exception)
            {
                Dropped();
                Report(exception);
            }
        }

        internal void Stop() { lock (_gate) _stopped = true; }

        private static void Report(Exception exception)
            => CouchCoopLog.Info($"host render-capture first use failed: {exception.GetType().Name}: {exception.Message}");

        internal string? EnsureLoaded()
        {
            lock (_gate)
            {
                if (_stopped) return "capture-stopped";
                if (_loaded) return null;
                if (_loadProbe.CaptureRefusal(extension) is { } blocked) return blocked;
                var result = load(extension);
                CouchCoopLog.Info($"host render-capture load status={result.Status}");
                _loaded = result.Loaded;
                return result.Loaded ? null : $"load-failed:{result.Status}";
            }
        }
    }

    internal static void CouchUsed() => _deferredCapture?.CouchUsed(GameNextFrame.Schedule);

    internal static void StopDeferredCapture() => _deferredCapture?.Stop();

    internal static string? EnsureLoaded() => _deferredCapture?.EnsureLoaded();

    internal static bool IsAttached
    {
        get
        {
            var capture = new GodotRenderStreamCapture();
            return capture.HasSingleton && capture.AttachmentState != "detached";
        }
    }

    // A host failure leaves the old renderer available; only a streaming seat refuses to start.
    internal static HostCaptureOutcome StartHostCapture(
        bool isHeadlessClient, bool isHeadlessDisplay,
        Func<StreamingSeatLaunch.ConfigResult> resolve,
        Action<StreamingSeatLaunch.Config> prepare,
        Func<string, RenderCaptureExtensionLoader.LoadResult> load,
        RenderCaptureLoadProbe? captureLoadProbe = null)
    {
        if (isHeadlessClient) return new(HostCaptureOutcomeKind.Off, null);
        try
        {
            var resolved = resolve();
            if (resolved.Config is not { } config)
                return resolved.Refusal is { } refusal
                    ? new(HostCaptureOutcomeKind.Unavailable, $"host render-capture unavailable: {refusal}")
                    : new(HostCaptureOutcomeKind.Off, null);
            prepare(config);
            if (!isHeadlessDisplay)
                return new(HostCaptureOutcomeKind.Prepared, "host render-capture available at first couch use",
                    new DeferredCapture(config.Extension, load, captureLoadProbe));
            var result = load(config.Extension);
            return new(result.Loaded ? HostCaptureOutcomeKind.Loaded : HostCaptureOutcomeKind.Unavailable,
                $"host render-capture load status={result.Status}; "
                + (result.Loaded ? "capture in standby" : "keeping the old renderer"));
        }
        catch (Exception exception)
        {
            return new(HostCaptureOutcomeKind.Unavailable,
                $"host render-capture unavailable: {exception.GetType().Name}: {exception.Message}");
        }
    }

    public static void StartCaptureOrExit(bool isHeadlessClient, bool isHeadlessDisplay)
    {
        if (isHeadlessClient)
        {
            StreamingSeatRole.StartCaptureOrExit();
            return;
        }
        var outcome = StartHostCapture(false, isHeadlessDisplay,
            StreamingSeatLaunch.ResolveConfigFromEnvironment,
            config =>
            {
                var hostUserDir = HeadlessUserDirSeeder.ResolveHostUserDir()
                    ?? throw new InvalidOperationException("the host user dir is unresolved");
                var evidence = StreamingSeatLaunch.EvidenceDirectory(hostUserDir, 0);
                Directory.CreateDirectory(evidence);
                ApplyHostEnvironment(StreamingSeatLaunch.HostEnvironment(config, evidence,
                    StreamingSeatLaunch.AllowedOrigins(HeadlessClientManager.HostPort,
                        Environment.GetEnvironmentVariable(StreamingSeatLaunch.ExtraOriginsEnvironmentVariable)),
                    windowedHost: !isHeadlessDisplay));
            }, RenderCaptureExtensionLoader.Load);
        _deferredCapture = outcome.Deferred;
        if (outcome.Kind is HostCaptureOutcomeKind.Loaded or HostCaptureOutcomeKind.Prepared) Enabled = true;
        if (outcome.Message is { } message) CouchCoopLog.Info(message);
    }

    private static void ApplyHostEnvironment(IReadOnlyDictionary<string, string> environment)
        => ApplyHostEnvironment(environment, Environment.GetEnvironmentVariables().Keys.Cast<string>(),
            (key, value) =>
            {
                if (value is null) Godot.OS.UnsetEnvironment(key);
                else Godot.OS.SetEnvironment(key, value);
            }, Environment.SetEnvironmentVariable);

    // Native capture and managed relay read different environment copies on Linux. Keep both in sync.
    internal static void ApplyHostEnvironment(IReadOnlyDictionary<string, string> environment,
        IEnumerable<string> inheritedKeys, Action<string, string?> setNative, Action<string, string?> setManaged)
    {
        foreach (var key in inheritedKeys.Where(key => key.StartsWith("GRC_", StringComparison.Ordinal)).ToArray())
        {
            setNative(key, null);
            setManaged(key, null);
        }
        foreach (var (key, value) in environment)
        {
            setNative(key, value);
            setManaged(key, value);
        }
    }
}
