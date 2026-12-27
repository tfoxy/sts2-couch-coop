using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Saves;

namespace CouchCoop.Mod.Audio.Seat;

/// <summary>The four volumes of the game's own sound settings.</summary>
public enum GameVolume { Master, Music, Effects, Ambience }

/// <summary>This instance's game volumes, in whole percent.</summary>
public readonly record struct GameVolumeLevels(int Master, int Music, int Effects, int Ambience);

/// <summary>
/// Reads and sets the game's own sound volumes of this instance, on the game thread. Public, with no game type in its
/// surface: the server sources are also built into the hot-reload assembly, which has no reference to the game.
/// </summary>
public static class SeatGameSound
{
    /// <summary>
    /// What the game offers for this, replaceable so it can be checked without a running game. The first four
    /// setters are the mix's; the samples have their own levels for the master and the effects.
    /// </summary>
    internal sealed record Game(Func<SettingsSave?> Save, Action<float> Master, Action<float> Music,
        Action<float> Effects, Action<float> Ambience, Action<float> SampleMaster, Action<float> SampleEffects);

    internal static Game Current { get; set; } = new(
        static () => SaveManager.Instance?.SettingsSave,
        static value => NAudioManager.Instance?.SetMasterVol(value),
        static value => NAudioManager.Instance?.SetBgmVol(value),
        static value => NAudioManager.Instance?.SetSfxVol(value),
        static value => NAudioManager.Instance?.SetAmbienceVol(value),
        static value => NDebugAudioManager.Instance?.SetMasterAudioVolume(value),
        static value => NDebugAudioManager.Instance?.SetSfxAudioVolume(value));

    /// <summary>
    /// The game called one of its volume setters, whoever asked for it, with this level in whole percent; raised inside
    /// that call, on the game thread. The game's mute in the background is left out. The level may be the one that
    /// already held.
    /// </summary>
    public static event Action<GameVolume, int>? Applied;

    internal static void RaiseApplied(GameVolume volume, float level)
    {
        try { Applied?.Invoke(volume, Percent(level)); }
        catch { /* A listener never changes a game's sound path. */ }
    }

    internal static float? SavedEffects => Current.Save()?.VolumeSfx;

    /// <summary>Null before the game has its settings.</summary>
    public static GameVolumeLevels? Read()
        => Current.Save() is { } save
            ? new(Percent(save.VolumeMaster), Percent(save.VolumeBgm), Percent(save.VolumeSfx), Percent(save.VolumeAmbience))
            : null;

    /// <summary>
    /// Holds the level in the game's settings and applies it as the game's settings screen does; saving the file
    /// stays the game's business. Ambience leaves the samples' effects level alone. False before the game has its
    /// settings.
    /// </summary>
    public static bool Set(GameVolume volume, int percent)
    {
        var game = Current;
        if (game.Save() is not { } save) return false;
        var level = Math.Clamp(percent, 0, 100) / 100f;
        switch (volume)
        {
            case GameVolume.Master:
                save.VolumeMaster = level;
                game.Master(level);
                game.SampleMaster(level);
                break;
            case GameVolume.Music:
                save.VolumeBgm = level;
                game.Music(level);
                break;
            case GameVolume.Effects:
                save.VolumeSfx = level;
                game.Effects(level);
                game.SampleEffects(level);
                break;
            case GameVolume.Ambience:
                save.VolumeAmbience = level;
                game.Ambience(level);
                break;
            default:
                return false;
        }
        return true;
    }

    private static int Percent(float level)
        => (int)MathF.Round(Math.Clamp(float.IsFinite(level) ? level : 1, 0, 1) * 100, MidpointRounding.AwayFromZero);
}
