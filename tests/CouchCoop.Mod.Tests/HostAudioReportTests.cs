using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Patches;
using MegaCrit.Sts2.Core.Nodes.Audio;

internal static class HostAudioReportTests
{
    internal static void TargetsResolve()
    {
        var targets = HostAudioReportPatch.Targets;
        Require(targets.Count == 5, "only one-shot SFX and the four volumes are hooked");
        Require(targets.Any(target => target.Name == "PlayOneShot" &&
            target.Args.SequenceEqual(new[] { typeof(string), typeof(Dictionary<string, float>), typeof(float) })),
            "the dictionary overload is hooked");
        Require(!targets.Any(target => target.Name == "PlayOneShot" && target.Args.Length == 2),
            "the two-argument overload is not hooked");
        foreach (var (target, postfix) in HostAudioReportPatch.ResolveTargets())
            Require(postfix.ReturnType == typeof(void), $"{target.Name} resolves with a non-skipping postfix");
    }

    internal static async Task RunAsync()
    {
        TargetsResolve();
        var postfixes = HostAudioReportPatch.ResolveTargets().ToDictionary(pair => pair.Target.Name, pair => pair.Postfix);
        var play = postfixes[nameof(NAudioManager.PlayOneShot)]
            .CreateDelegate<Action<string, Dictionary<string, float>, float>>();
        var master = postfixes[nameof(NAudioManager.SetMasterVol)].CreateDelegate<Action<float>>();
        var parameters = new Dictionary<string, float>();
        const string path = "event:/sfx/test";
        Require(!SeatAudioReporter.HasDemand && !SeatAudioReporter.ReportsVolumes, "host reports have no demand");
        play(path, parameters, 1);
        master(0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            play(path, parameters, 1);
            master(0);
        }
        Require(GC.GetAllocatedBytesForCurrentThread() == before, "dormant host reports allocate zero bytes");

        using var subscription = SeatAudioFeed.Subscribe(new SeatAudioVolumes(1, 1, 1, 1, 0, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        play(path, parameters, 1);
        Require(await subscription.ReadAsync(timeout.Token) is SeatAudioSfx { Key: path }, "host SFX reaches the feed");
        master(0.5f);
        Require(await subscription.ReadAsync(timeout.Token) is SeatAudioVolumes { Master: 0.5f, Snapshot: false },
            "host volume changes reach the feed");
        Console.WriteLine("host audio reports: ok");
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new Exception("[HostAudioReportTests] " + label);
    }
}
