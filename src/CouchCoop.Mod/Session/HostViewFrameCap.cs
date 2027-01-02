using CouchCoop.Mod.Runtime;
using MegaCrit.Sts2.Core.Saves;

namespace CouchCoop.Mod.Session;

/// <summary>The host's temporary frame limit, shared across browser generations.</summary>
public sealed class HostViewFrameCap(Func<int> read, Action<int> write, Func<int?> readGameSetting)
{
    public static HostViewFrameCap Process { get; } = new(
        CouchCoopHeadlessVisualSuspender.ReadBaselineMaxFps,
        CouchCoopHeadlessVisualSuspender.ApplyHostMaxFps,
        () => SaveManager.Instance?.SettingsSave.FpsLimit);

    private readonly object _gate = new();
    private int _viewers;
    private int? _original;
    private int _expectedRate;
    private int? _gameSetting;
    private bool _restorePending;
    private (int Foreground, int Background)? _background;

    // The server reports balanced watch demand, including the retirement of an entire generation.
    public void ChangeViewers(int delta)
    {
        lock (_gate)
        {
            _viewers += delta;
            if (_viewers != 0 || _original is null) return;
            _restorePending = true;
        }
        _ = GameMainThread.InvokeAsync(() =>
        {
            Restore();
            return Task.FromResult(true);
        });
    }

    // The focus hook supplies only engine cap snapshots. Settings and writes stay on the game thread.
    internal bool FocusChanged(bool focused, int before, int after)
    {
        lock (_gate)
        {
            if (focused == (_background is null)) return false;
            _background = focused ? null : (before, after);
            if (_original is null) return false;
            if (before != _expectedRate) _original = before;
            _expectedRate = after;
            return focused && _restorePending;
        }
    }

    internal void Restore()
    {
        lock (_gate)
        {
            if (!_restorePending || _original is null) return;
            var current = read();
            var setting = readGameSetting();
            var pcEdited = current != _expectedRate || setting != _gameSetting;
            RememberPcEdit(current, setting);
            var target = !pcEdited && _background is { } background && background.Foreground != background.Background
                ? background.Background : _original.Value;
            if (current != target) write(target);
            _expectedRate = target;
            if (_background is not null) return;
            _original = null;
            _restorePending = false;
        }
    }

    private void RememberPcEdit(int current, int? setting)
    {
        // The player's chosen setting can change even if the live cap has that value already.
        if (setting != _gameSetting && setting is int chosen) _original = chosen;
        else if (current != _expectedRate) _original = current;
        _gameSetting = setting;
    }

    // Called on the game thread, after the request's view and access checks.
    public void Set(int fps)
    {
        lock (_gate)
        {
            if (_viewers == 0) return;
            _restorePending = false;
            var current = read();
            var gameSetting = readGameSetting();
            if (_original is null)
            {
                _original = _background is { } background && current == background.Background ? background.Foreground : current;
                _gameSetting = gameSetting;
            }
            else RememberPcEdit(current, gameSetting);
            write(fps);
            _expectedRate = fps;
        }
    }
}
