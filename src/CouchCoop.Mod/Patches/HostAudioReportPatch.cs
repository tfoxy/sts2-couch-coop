using System.Reflection;
using CouchCoop.Mod.Audio.Seat;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Audio;

namespace CouchCoop.Mod.Patches;

internal static class HostAudioReportPatch
{
    private static bool _applied;

    // The three-argument overload covers both one-shot entry points.
    // Host loops already reach browsers on the render lane via HostAudioHooks.
    internal static IReadOnlyList<(Type Type, string Name, Type[] Args, string Postfix)> Targets { get; } =
        [.. HeadlessAudioMutePatch.Targets
            .Where(target => target.Type == typeof(NAudioManager))
            .Select(target => (target.Type, target.Name, target.Args, Postfix: (target.Name, target.Args.Length) switch
            {
                ("PlayOneShot", 3) => nameof(ReportOneShot),
                ("SetMasterVol", _) => nameof(ReportMasterVolume),
                ("SetSfxVol", _) => nameof(ReportSfxVolume),
                ("SetBgmVol", _) => nameof(ReportBgmVolume),
                ("SetAmbienceVol", _) => nameof(ReportAmbienceVolume),
                _ => "",
            }))
            .Where(target => target.Postfix.Length != 0)];

    internal static void Apply()
    {
        if (_applied) return;
        _applied = true;
        var harmony = new Harmony("com.couchcoop.host-audio-report");
        foreach (var (target, postfix) in ResolveTargets())
            harmony.Patch(target, postfix: new HarmonyMethod(postfix));
    }

    internal static IEnumerable<(MethodInfo Target, MethodInfo Postfix)> ResolveTargets()
    {
        foreach (var (type, name, args, postfix) in Targets)
        {
            var target = AccessTools.DeclaredMethod(type, name, args)
                ?? throw new MissingMethodException(type.FullName, name);
            yield return (target, typeof(HostAudioReportPatch)
                .GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static)!);
        }
    }

    private static void ReportOneShot(string path, Dictionary<string, float> parameters, float volume)
    {
        if (SeatAudioReporter.HasDemand) SeatAudioReporter.Sfx(path, parameters, volume);
    }

    private static void ReportMasterVolume(float volume)
    {
        if (SeatAudioReporter.ReportsVolumes && !SeatAudioReportPatch.InBackgroundMute)
            SeatAudioReporter.Volume(volume, 0);
    }

    private static void ReportSfxVolume(float volume)
    {
        if (SeatAudioReporter.ReportsVolumes) SeatAudioReporter.Volume(volume, 2);
    }

    private static void ReportBgmVolume(float volume)
    {
        if (SeatAudioReporter.ReportsVolumes) SeatAudioReporter.Volume(volume, 1);
    }

    private static void ReportAmbienceVolume(float volume)
    {
        if (SeatAudioReporter.ReportsVolumes) SeatAudioReporter.Volume(volume, 3);
    }
}
