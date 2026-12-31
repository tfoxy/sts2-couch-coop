using CouchCoop.Mod.Audio.Seat;

namespace CouchCoop.Mod.Protocol;

/// <summary>
/// The game's four volumes as settings of the profile with the minor, in whole percent of the seat's own settings.
/// Only a view with a track of its own hears them, so only its records carry values and only its requests set one.
/// </summary>
internal static class SessionSound
{
    /// <summary>In the profile's order, which is also <see cref="GameVolume"/>'s.</summary>
    internal static readonly IReadOnlyList<(string Key, GameVolume Volume)> Volumes =
    [
        ("game_master_volume", GameVolume.Master),
        ("game_music_volume", GameVolume.Music),
        ("game_effects_volume", GameVolume.Effects),
        ("game_ambience_volume", GameVolume.Ambience),
    ];

    internal static readonly IReadOnlyList<string> Keys = [.. Volumes.Select(setting => setting.Key)];

    internal static IEnumerable<object> Definitions(SessionLanguage language) => Volumes.Select(setting => (object)new
    {
        key = setting.Key, type = "range", label = language.Text(setting.Key + "_label"), @default = 50, min = 0, max = 100, step = 1,
        scope = "seat", applies = "live", group = "sound", platforms = new[] { "native" }, help = language.Text(setting.Key + "_help"),
    });

    internal static int Percent(GameVolumeLevels levels, GameVolume volume) => volume switch
    {
        GameVolume.Master => levels.Master,
        GameVolume.Music => levels.Music,
        GameVolume.Effects => levels.Effects,
        _ => levels.Ambience,
    };
}
