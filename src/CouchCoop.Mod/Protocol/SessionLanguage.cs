using CouchCoop.Mod.Localization;

namespace CouchCoop.Mod.Protocol;

// The session's language is independent of the game's locale. Only these tags select a catalog.
internal sealed record SessionLanguage(string Tag, string GameCode)
{
    internal static readonly SessionLanguage English = new("en", "eng");
    internal static readonly IReadOnlyList<SessionLanguage> All = Array.AsReadOnly<SessionLanguage>(
    [
        English, new("de", "deu"), new("es-419", "esp"), new("es-ES", "spa"), new("fr", "fra"),
        new("it", "ita"), new("ja", "jpn"), new("ko", "kor"), new("pl", "pol"), new("pt-BR", "ptb"),
        new("ru", "rus"), new("th", "tha"), new("tr", "tur"), new("zh-Hans", "zhs"),
    ]);

    internal static readonly IReadOnlyList<string> Tags = Array.AsReadOnly(All.Select(language => language.Tag).ToArray());

    internal static SessionLanguage Select(string? tag)
        => tag is { Length: > 0 and <= 64 } && tag.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? All.FirstOrDefault(language => string.Equals(language.Tag, tag, StringComparison.OrdinalIgnoreCase)) ?? English
            : English;

    internal string Text(string key) => CouchCoopLocalization.CatalogFor(GameCode)["couchcoop_session_" + key];

    internal string Seat(string number) => CouchCoopText.Create("couchcoop_session_seat", ("number", number))
        .ResolveForLanguage(GameCode);

    internal string? TouchText(string key, string field)
        => CouchCoopLocalization.CatalogFor(GameCode).GetValueOrDefault("couchcoop_session_touch_" + key + "_" + field);
}
