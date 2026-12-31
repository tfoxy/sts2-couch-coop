using CouchCoop.Mod.Session;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using Dictionary = Godot.Collections.Dictionary;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>Use the game's button input, sound and brightness in the script's variable-size slots.</summary>
internal sealed partial class HostDialogButton : CouchCoopTextureButton
{
    private readonly string _role;
    private readonly StyleBoxFlat _background;
    private readonly Callable _onPressed;
    private readonly Callable _setState;
    private Callable _activate;

    private HostDialogButton(string role) : base("Action", null, TextureRect.ExpandModeEnum.IgnoreSize,
        useFallbackPanel: false)
    {
        _role = role;
        _background = new StyleBoxFlat
        {
            BgColor = Color.FromHtml(role == "main" ? HostDialogLook.Accent : HostDialogLook.Raised),
            BorderColor = Color.FromHtml(HostDialogLook.Focus),
        };
        _background.SetCornerRadiusAll(8);
        var panel = new Panel { MouseFilter = MouseFilterEnum.Ignore };
        panel.SetAnchorsPreset(LayoutPreset.FullRect);
        panel.AddThemeStyleboxOverride("panel", _background);
        Visuals.AddChild(panel);
        Visuals.MoveChild(panel, 0);
        ButtonLabel.ClipText = true;
        ButtonLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        ButtonLabel.AddThemeColorOverride("font_color", Color.FromHtml(
            role == "main" ? HostDialogLook.OnAccent : HostDialogLook.Text));
        _onPressed = Callable.From<Callable>(handler => _activate = handler);
        _setState = Callable.From<Dictionary>(SetState);
        Activated = () => _activate.Call();
        Ready += Install;
        Resized += FitText;
    }

    internal static Dictionary Make(string role, string caption)
    {
        var button = new HostDialogButton(role) { Text = caption };
        return new Dictionary
        {
            ["control"] = button, ["on_pressed"] = button._onPressed, ["set_state"] = button._setState,
        };
    }

    /// <summary>The sounds that the game's own buttons make, for the parts the dialog draws itself.</summary>
    internal static void PlaySound(string kind)
    {
        try
        {
            SfxCmd.Play(kind == "press" ? "event:/sfx/ui/clicks/ui_click" : "event:/sfx/ui/clicks/ui_hover");
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"host-dialog sound skipped detail={exception.GetType().Name}: {exception.Message}");
        }
    }

    private void SetState(Dictionary state)
    {
        Text = _role switch { "close" => "×", "icon" => "‹", _ => state["text"].AsString() };
        FitText();
        var enabled = !state["disabled"].AsBool() && !state["busy"].AsBool();
        if (enabled == IsEnabled) return;
        if (enabled) Enable();
        else Disable();
    }

    private void FitText()
    {
        if (Size.X <= 0 || Size.Y <= 0) return;
        var font = _role == "main" ? CouchCoopGameUiTheme.ResolveBoldFont(CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne)
            : null;
        font ??= CouchCoopGameUiTheme.ResolveBodyFont();
        var size = Math.Max(1, Mathf.RoundToInt(Size.Y * (_role is "close" or "icon" ? 0.75f : 0.48f)));
        var width = font.GetStringSize(Text, fontSize: size).X;
        if (width > Size.X) size = Math.Max(1, (int)(size * Size.X / width));
        ButtonLabel.AddThemeFontOverride("font", font);
        ButtonLabel.AddThemeFontSizeOverride("font_size", size);
    }

    protected override void ApplyFocusVisual()
    {
        _background.SetBorderWidthAll(2);
        Visuals.Modulate = new Color(1.1f, 1.1f, 1.1f);
    }

    protected override void ApplyPressedVisual() => Visuals.Modulate = CouchCoopGameUiTheme.PressedModulate;

    protected override void ApplyRestingVisual(bool animate = false)
    {
        _background.SetBorderWidthAll(0);
        Visuals.Modulate = Colors.White;
    }
}
