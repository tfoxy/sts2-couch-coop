using CouchCoop.Mod.Audio.Seat;

namespace CouchCoop.Mod.Protocol;

/// <summary>
/// The game's four volumes as settings of the profile with the minor, in whole percent of the seat's own settings.
/// Only a view with a track of its own hears them, so only its records carry values and only its requests set one.
/// </summary>
internal static class SessionSound
{
    /// <summary>In the profile's order, which is also <see cref="GameVolume"/>'s.</summary>
    internal static readonly IReadOnlyList<(string Key, GameVolume Volume, string Label, string Help)> Volumes =
    [
        ("game_master_volume", GameVolume.Master, "Game volume", "Volume of all game sound for this seat."),
        ("game_music_volume", GameVolume.Music, "Music", "Volume of the music for this seat."),
        ("game_effects_volume", GameVolume.Effects, "Sound effects", "Volume of the sound effects for this seat."),
        ("game_ambience_volume", GameVolume.Ambience, "Ambience", "Volume of the background sounds for this seat."),
    ];

    internal static readonly IReadOnlyList<string> Keys = [.. Volumes.Select(setting => setting.Key)];

    internal static IEnumerable<object> Definitions => Volumes.Select(setting => (object)new
    {
        key = setting.Key, type = "range", label = setting.Label, @default = 50, min = 0, max = 100, step = 1,
        scope = "seat", applies = "live", group = "sound", platforms = new[] { "native" }, help = setting.Help,
    });

    internal static int Percent(GameVolumeLevels levels, GameVolume volume) => volume switch
    {
        GameVolume.Master => levels.Master,
        GameVolume.Music => levels.Music,
        GameVolume.Effects => levels.Effects,
        _ => levels.Ambience,
    };
}
