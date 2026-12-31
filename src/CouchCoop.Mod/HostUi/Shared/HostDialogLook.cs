using Godot;
using Dictionary = Godot.Collections.Dictionary;

namespace CouchCoop.Mod.HostUi.Shared;

internal static class HostDialogLook
{
    internal const string Raised = "#2A3040";
    internal const string Text = "#FFF3DC";
    internal const string Accent = "#24717F";
    internal const string OnAccent = "#FFFFFF";
    internal const string Focus = "#FFF3DC";

    internal static Dictionary Create(Font body, Font? bold)
    {
        var theme = new Theme { DefaultFont = body };
        if (bold is not null) theme.SetFont("bold_font", "RichTextLabel", bold);
        return new Dictionary
        {
            ["theme"] = theme, ["ground"] = "#0A0C11", ["surface"] = "#1D212C", ["raised"] = Raised,
            ["text"] = Text, ["muted"] = "#B3AC9F", ["accent"] = Accent, ["on-accent"] = OnAccent,
            ["mark"] = "#EFC851", ["link"] = "#8FCBD6", ["warn"] = "#F0AA4E", ["warn-back"] = "#4A3416",
            ["good"] = "#8DCB83", ["focus"] = Focus, ["danger"] = "#FF9A8B", ["dim"] = "#000000D9",
        };
    }
}
