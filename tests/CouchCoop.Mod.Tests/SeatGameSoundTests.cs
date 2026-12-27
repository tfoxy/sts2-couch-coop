using System.Reflection;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Patches;
using Godot;
using MegaCrit.Sts2.Core.Saves;

internal static class SeatGameSoundTests
{
    private static int _checks;

    internal static async Task RunAsync()
    {
        var game = SeatGameSound.Current;
        try
        {
            ReadsAndSetsTheGamesVolumes();
            SettersSayWhichVolumeTheGameApplied();
            await PagesHearWhatTheyHeardBeforeAsync();
        }
        finally
        {
            SeatGameSound.Current = game;
            SeatAudioReportPatch.PageSfxDb = null;
        }
        Console.WriteLine($"seat game sound: {_checks} checks passed");
    }

    private static void ReadsAndSetsTheGamesVolumes()
    {
        SettingsSave? save = null;
        var calls = new List<(string Setter, float Value)>();
        Action<float> Record(string setter, Func<SettingsSave, float> saved) => value =>
        {
            Check(saved(save!) == value, $"the settings hold the level before {setter} is told");
            calls.Add((setter, value));
        };
        SeatGameSound.Current = new(() => save,
            Record("master", s => s.VolumeMaster), Record("music", s => s.VolumeBgm),
            Record("effects", s => s.VolumeSfx), Record("ambience", s => s.VolumeAmbience),
            Record("sample-master", s => s.VolumeMaster), Record("sample-effects", s => s.VolumeSfx));

        Check(SeatGameSound.Read() is null && !SeatGameSound.Set(GameVolume.Master, 10) && calls.Count == 0,
            "nothing to read or set before the game has settings");
        save = new SettingsSave { VolumeMaster = .2f, VolumeBgm = .254f, VolumeSfx = .756f, VolumeAmbience = 1 };
        Check(SeatGameSound.Read() == new GameVolumeLevels(20, 25, 76, 100), "levels are read as rounded percentages");

        void Sets(GameVolume volume, int percent, params (string, float)[] expected)
        {
            calls.Clear();
            Check(SeatGameSound.Set(volume, percent) && calls.SequenceEqual(expected), $"{volume} sets {percent}%");
        }
        // Exactly 0 at the samples' master: the game then writes their bus at silence, not merely quiet.
        Sets(GameVolume.Master, 0, ("master", 0f), ("sample-master", 0f));
        Sets(GameVolume.Music, 50, ("music", .5f));
        Sets(GameVolume.Effects, 80, ("effects", .8f), ("sample-effects", .8f));
        Sets(GameVolume.Ambience, 20, ("ambience", .2f));
        Check(SeatGameSound.Read() == new GameVolumeLevels(0, 50, 80, 20), "what was set reads back");
    }

    /// <summary>The seat's hook on one of the game's volume setters, as the game's call reaches it.</summary>
    internal static void Hook(string name, float volume) => typeof(HeadlessAudioMutePatch)
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [volume]);

    /// <summary>Calls made as the game's mute in the background makes them. Its depth belongs to this thread.</summary>
    internal static void InBackgroundMute(Action calls)
    {
        static void Run(string name, params object?[] arguments) => typeof(SeatAudioReportPatch)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, arguments);
        Run("EnterBackgroundMute");
        try { calls(); }
        finally { Run("LeaveBackgroundMute", [null]); }
    }

    private static void SettersSayWhichVolumeTheGameApplied()
    {
        var applied = new List<(GameVolume Volume, int Percent)>();
        void Note(GameVolume volume, int percent) => applied.Add((volume, percent));
        var prior = GrcAudioCue.SwapForTest(GrcAudioHostTests.Capture());
        SeatGameSound.Applied += Note;
        try
        {
            foreach (var name in new[] { "SkipMasterVolume", "SkipBgmVolume", "SkipSfxVolume", "SkipAmbienceVolume" })
                Hook(name, .756f);
            Check(applied.SequenceEqual(Enum.GetValues<GameVolume>().Select(volume => (volume, 76))),
                "each setter says which volume it applied, at its rounded level");
            applied.Clear();
            InBackgroundMute(() => Hook("SkipMasterVolume", 0));
            Check(applied.Count == 0, "the mute in the background applies no volume of the player's");
        }
        finally
        {
            SeatGameSound.Applied -= Note;
            GrcAudioCue.SwapForTest(prior);
        }
    }

    // A page mixes by itself, so it must be told the same with or without a capture, while the capture's sample bus
    // stays at the effects level through the game's ambience changes.
    private static async Task PagesHearWhatTheyHeardBeforeAsync()
    {
        static float Db(float level) => Mathf.LinearToDb(level * level);
        var without = await InGameChangesAsync(bound: false);
        Check(without.Bus.SequenceEqual([Db(.8f), Db(.2f), Db(0), Db(.6f)]) && SeatAudioReportPatch.PageSfxDb is null,
            "without a capture the sample bus is the game's");
        var with = await InGameChangesAsync(bound: true);
        Check(with.Bus.SequenceEqual([Db(.8f), Db(.8f), Db(0), Db(0)]),
            "with a capture an in-game ambience change leaves the sample bus at the effects level");
        Check(with.Page.SequenceEqual(without.Page), "a page is told the same gains and decibels either way");
        Check(with.Page.SequenceEqual(new SeatAudioVolumes[]
        {
            new(Master: 0), new(Master: .2f), new(Sfx: .8f), new(GodotSfxDb: Db(.8f)), new(Ambience: .2f),
            new(GodotSfxDb: Db(.2f)), new(Sfx: 0), new(GodotSfxDb: Db(0)), new(Ambience: .6f), new(GodotSfxDb: Db(.6f)),
        }), "and what it is told is the game's own levels");
        Check(SeatAudioReportPatch.PageSfxDb == Db(.6f), "a page that joins later is told the same level too");
    }

    private static async Task<(List<float> Bus, List<SeatAudioVolumes> Page)> InGameChangesAsync(bool bound)
    {
        var save = new SettingsSave { VolumeSfx = .8f };
        SeatGameSound.Current = SeatGameSound.Current with { Save = () => save };
        SeatAudioReportPatch.PageSfxDb = null;
        var prior = GrcAudioCue.SwapForTest(bound ? GrcAudioHostTests.Capture() : null);
        try
        {
            using var subscription = SeatAudioFeed.Subscribe(new SeatAudioVolumes(1, 1, 1, 1, 0, 0));
            var bus = 0f;
            // The game's sample bus setter, followed by the seat's hook on it.
            void WriteBus(float level)
            {
                bus = Mathf.LinearToDb(level * level);
                SeatAudioReportPatch.AfterSfxBusWrite(level, () => bus, WriteBus);
            }
            var levels = new List<float>();
            Hook("SkipMasterVolume", 0);
            Hook("SkipMasterVolume", .2f);
            // The game's settings screen: each slider stores its level, then tells the setters.
            Hook("SkipSfxVolume", .8f); WriteBus(.8f); levels.Add(bus);
            save.VolumeAmbience = .2f; Hook("SkipAmbienceVolume", .2f); WriteBus(.2f); levels.Add(bus);
            save.VolumeSfx = 0; Hook("SkipSfxVolume", 0); WriteBus(0); levels.Add(bus);
            save.VolumeAmbience = .6f; Hook("SkipAmbienceVolume", .6f); WriteBus(.6f); levels.Add(bus);

            var page = new List<SeatAudioVolumes>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            try
            {
                while (await subscription.ReadAsync(timeout.Token) is SeatAudioVolumes volumes) page.Add(volumes);
            }
            catch (OperationCanceledException) { }
            return (levels, page);
        }
        finally { GrcAudioCue.SwapForTest(prior); }
    }

    private static void Check(bool value, string label)
    {
        _checks++;
        if (!value) throw new Exception("[SeatGameSoundTests] " + label);
    }
}
