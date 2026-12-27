using System.Reflection;
using CouchCoop.Mod.Audio.Seat;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Nodes;

namespace CouchCoop.Mod.Patches;

/// <summary>Reports Godot TmpSfx after the game has drawn its pitch.</summary>
internal static class SeatAudioReportPatch
{
    private static bool _applied;
    [ThreadStatic] private static int _backgroundMuteDepth;
    [ThreadStatic] private static bool _restoringSfxBus;
    /// <summary>
    /// The SFX level pages are told in a seat whose capture hears it, where the bus itself holds the effects level.
    /// Null where the bus says it; game thread only.
    /// </summary>
    internal static float? PageSfxDb { get; set; }
    internal static bool InBackgroundMute => _backgroundMuteDepth != 0;
    internal static string PlayerNodeName(string streamName) => ("StreamPlayer-" + streamName).Replace('.', '_');
    internal static IReadOnlyList<(Type Type, string Name, Type[] Args)> Targets { get; } =
    [
        (typeof(NDebugAudioManager), "Play", [typeof(string), typeof(float), typeof(PitchVariance)]),
        (typeof(NDebugAudioManager), "SetMasterAudioVolume", [typeof(float)]),
        (typeof(NDebugAudioManager), "SetSfxAudioVolume", [typeof(float)]),
    ];

    internal static void Apply()
    {
        if (_applied) return;
        _applied = true;
        var backgroundTarget = AccessTools.DeclaredMethod(typeof(NMuteInBackgroundHandler),
            nameof(NMuteInBackgroundHandler.MethodName.SetMasterVolume), [typeof(float)]);
        if (backgroundTarget is null)
            throw new InvalidOperationException("Seat audio background-mute bracket target unresolved");
        var harmony = new Harmony("com.couchcoop.seat-audio-report");
        var failures = new List<string>();
        foreach (var (type, name, args) in Targets)
        {
            var target = AccessTools.DeclaredMethod(type, name, args);
            if (target is null) { failures.Add($"{type.Name}.{name} unresolved"); continue; }
            var methodName = name switch
            {
                "Play" => nameof(ReportPlay),
                "SetMasterAudioVolume" => nameof(ReportMasterBus),
                _ => nameof(ReportSfxBus),
            };
            try
            {
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(SeatAudioReportPatch)
                    .GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)));
            }
            catch (Exception ex) { failures.Add($"{type.Name}.{name}: {ex.GetType().Name}"); }
        }
        try
        {
            harmony.Patch(backgroundTarget,
                prefix: new HarmonyMethod(typeof(SeatAudioReportPatch).GetMethod(nameof(EnterBackgroundMute),
                    BindingFlags.NonPublic | BindingFlags.Static)),
                finalizer: new HarmonyMethod(typeof(SeatAudioReportPatch).GetMethod(nameof(LeaveBackgroundMute),
                    BindingFlags.NonPublic | BindingFlags.Static)));
        }
        catch (Exception ex) { failures.Add($"background mute bracket: {ex.GetType().Name}"); }
        if (failures.Count != 0) throw new InvalidOperationException("Seat audio targets: " + string.Join("; ", failures));
    }

    private static void EnterBackgroundMute() => _backgroundMuteDepth++;
    private static Exception? LeaveBackgroundMute(Exception? __exception)
    {
        _backgroundMuteDepth--;
        return __exception;
    }

    private static void ReportPlay(NDebugAudioManager __instance, string streamName, float volume, int __result)
    {
        if (!SeatAudioFeed.HasSubscribers) return;
        try
        {
            // Play has completed; the player's pitch is now the actual randomised value.
            AudioStreamPlayer? newest = null;
            float youngest = float.MaxValue;
            // Godot normalizes punctuation in Node.Name (for example, .mp3 becomes _mp3).
            var wanted = PlayerNodeName(streamName);
            foreach (var child in __instance.GetChildren())
            {
                // Headless seats may have no active output, so Playing is not a reliable report gate.
                if (child is not AudioStreamPlayer player || player.Name != wanted) continue;
                var age = player.GetPlaybackPosition();
                if (age > youngest) continue;
                youngest = age;
                newest = player;
            }
            if (newest is not null)
                SeatAudioFeed.TmpSfx("res://debug_audio/" + streamName, newest.PitchScale, volume);
        }
        catch { /* Audio reporting never changes a game's sound path. */ }
    }

    private static void ReportMasterBus(float linearVolume)
    {
        if (!SeatAudioFeed.HasSubscribers || InBackgroundMute) return;
        ReadBusDb("Master", SeatAudioFeed.SetGodotMasterDb);
    }

    private static void ReportSfxBus(NDebugAudioManager __instance, float linearVolume)
    {
        if (!SeatAudioFeed.HasSubscribers && !GrcAudioCue.Enabled) return;
        AfterSfxBusWrite(linearVolume, static () => BusDb("SFX"), __instance.SetSfxAudioVolume);
    }

    // A seat's capture hears samples at this bus's level, and the game's ambience volume writes the bus too. So after
    // any write the capture's seat puts the saved effects level back. Pages are told what the game wrote.
    internal static void AfterSfxBusWrite(float written, Func<float?> busDb, Action<float> write)
    {
        if (_restoringSfxBus) return;
        try
        {
            var db = busDb();
            if (db is { } level) SeatAudioFeed.SetGodotSfxDb(level);
            if (!GrcAudioCue.Enabled) return;
            PageSfxDb = db;
            if (SeatGameSound.SavedEffects is not { } effects || effects == written) return;
            _restoringSfxBus = true;
            try { write(effects); }
            finally { _restoringSfxBus = false; }
        }
        catch { /* Audio reporting never changes a game's sound path. */ }
    }

    private static void ReadBusDb(string busName, Action<float> report)
    {
        try
        {
            if (BusDb(busName) is { } db) report(db);
        }
        catch { }
    }

    private static float? BusDb(string busName)
    {
        var audio = AudioServer.Singleton;
        var index = audio.GetBusIndex(busName);
        return index >= 0 ? audio.GetBusVolumeDb(index) : null;
    }
}
