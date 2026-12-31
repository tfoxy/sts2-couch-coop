using Godot;

namespace CouchCoop.Mod.HostUi;

// Keep the production button adapter and its Callables. Only the game's base and fonts are absent.
internal abstract partial class CouchCoopTextureButton : Control
{
    protected readonly Control Visuals = new();
    protected readonly Label ButtonLabel = new();
    public Action? Activated { get; set; }
    public bool IsEnabled { get; private set; } = true;
    public string Text { get => ButtonLabel.Text; set => ButtonLabel.Text = value; }

    protected CouchCoopTextureButton(string name, Texture2D? texture, TextureRect.ExpandModeEnum expandMode,
        bool useFallbackPanel)
    {
        AddChild(Visuals);
        Visuals.AddChild(ButtonLabel);
        Visuals.SetAnchorsPreset(LayoutPreset.FullRect);
        ButtonLabel.SetAnchorsPreset(LayoutPreset.FullRect);
    }

    public void Install()
    {
        FocusEntered += ApplyFocusVisual;
        FocusExited += () => ApplyRestingVisual();
    }

    public void Enable() => IsEnabled = true;
    public void Disable() => IsEnabled = false;
    protected abstract void ApplyFocusVisual();
    protected abstract void ApplyPressedVisual();
    protected abstract void ApplyRestingVisual(bool animate = false);
}

internal static class CouchCoopGameUiTheme
{
    public static Color PressedModulate => Colors.Gray;
    public static Font KreonBoldGlyphSpaceOne => ThemeDB.FallbackFont;
    public static Font ResolveBoldFont(Font font) => font;
    public static Font ResolveBodyFont() => ThemeDB.FallbackFont;
}
