namespace CouchCoop.Mod.Session;

/// <summary>
/// Chooses the presentation width for one screen. Call on viewer and input events, and once at
/// each returned deadline. The caller owns scheduling, presentation changes and attempt identity.
/// </summary>
public sealed class SessionShape
{
    public static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NarrowDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan WideDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DropGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(3);

    private sealed record Viewer(int Width, bool Session, bool Negotiated, bool Held, TimeSpan? ExpiresAt = null);
    private readonly Dictionary<string, Viewer> _viewers = new(StringComparer.Ordinal);
    private readonly int _maxWidth;
    private readonly TimeProvider _time;
    private readonly long _origin;
    private TimeSpan? _settleAt;
    private TimeSpan? _holdUntil;
    private TimeSpan? _nextDeadline;

    internal SessionShape(int maxWidth = StreamingSeatLaunch.DefaultMaxPresentationWidth, TimeProvider? time = null)
    {
        _maxWidth = maxWidth;
        _time = time ?? TimeProvider.System;
        _origin = _time.GetTimestamp();
    }

    private TimeSpan Now => _time.GetElapsedTime(_origin);

    // Width is the latest approved width, even while the caller is applying it. TargetWidth is
    // the squarest viewer's wish, which may still be settling.
    internal int Width { get; private set; } = StreamingSeatLaunch.PresentationBaseWidth;
    internal int TargetWidth { get; private set; } = StreamingSeatLaunch.PresentationBaseWidth;
    internal TimeSpan? NextDelay => _nextDeadline is { } deadline
        ? TimeSpan.FromTicks(Math.Max(0, (deadline - Now).Ticks)) : null;

    // Also used by the control protocol in the hot-reloaded server assembly.
    public static bool IsValidAspect(double aspect)
        => double.IsFinite(aspect) && aspect >= StreamingSeatLaunch.MinAspect && aspect <= StreamingSeatLaunch.MaxAspect;

    // Null represents a viewer without a shape, including an old-renderer watcher. The caller
    // supplies the complete current wish, retaining it across unrelated updates to that viewer.
    internal bool UpdateViewer(string id, double? aspect, bool session = true)
    {
        if (aspect is { } ratio && !IsValidAspect(ratio)) return false;
        var now = Now;
        Expire(now);
        _viewers.TryGetValue(id, out var prior);
        var width = StreamingSeatLaunch.PresentationWidth(aspect, _maxWidth);
        var negotiated = session && aspect.HasValue;
        // A session gets a new page id on every attempt. Within one screen, dropped
        // wishes with the same width and negotiation are interchangeable.
        if (session && prior is null)
        {
            var returning = _viewers.FirstOrDefault(p => p.Value is { Session: true, ExpiresAt: not null }
                && p.Value.Width == width && p.Value.Negotiated == negotiated);
            if (returning.Key is not null) _viewers.Remove(returning.Key, out prior);
        }
        var first = prior is null && !_viewers.Values.Any(v => v.ExpiresAt is null);
        _viewers[id] = new(width, session, negotiated, prior?.Held ?? false);
        Recompute(now, immediate: first);
        return true;
    }

    internal void DropViewer(string id)
    {
        var now = Now;
        Expire(now);
        if (_viewers.TryGetValue(id, out var viewer) && viewer.ExpiresAt is null)
            _viewers[id] = viewer with { Held = false, ExpiresAt = now + DropGrace };
        Recompute(now);
    }

    // An explicit withdrawal of watch intent does not need disconnect grace.
    internal void RemoveViewer(string id)
    {
        var now = Now;
        Expire(now);
        _viewers.Remove(id);
        Recompute(now);
    }

    // The caller reports whether this viewer still has any pointer or button held.
    internal void SetHeld(string id, bool held) => UpdateHolds([id], _ => held);

    // A control can pass directly between owners. Observe the whole change before
    // deciding whether the final hold has ended.
    internal void UpdateHolds(IEnumerable<string> pages, Func<string, bool> held)
    {
        foreach (var id in pages)
            if (_viewers.TryGetValue(id, out var viewer) && viewer.ExpiresAt is null)
                _viewers[id] = viewer with { Held = held(id) };
        Refresh();
    }

    internal void Refresh()
    {
        var now = Now;
        Expire(now);
        Recompute(now);
    }

    private TimeSpan? NextExpiry => _viewers.Values.Min(v => v.ExpiresAt);

    private void Expire(TimeSpan now)
    {
        // Keep the target's stability time at the actual expiry, even if a scheduled callback
        // runs late. Each iteration removes the viewers at one elapsed deadline.
        while (NextExpiry is { } expiry && expiry <= now)
        {
            foreach (var id in _viewers.Where(p => p.Value.ExpiresAt == expiry).Select(p => p.Key).ToArray())
                _viewers.Remove(id);
            UpdateTarget(expiry);
        }
    }

    private void UpdateTarget(TimeSpan now)
    {
        var target = _viewers.Values.Select(v => v.Width).DefaultIfEmpty(StreamingSeatLaunch.PresentationBaseWidth).Min();
        if (target == TargetWidth) return;
        TargetWidth = target;
        _settleAt = target == Width ? null : now + (target < Width ? NarrowDelay : WideDelay);
        if (_settleAt is null) _holdUntil = null;
    }

    private void Recompute(TimeSpan now, bool immediate = false)
    {
        // On a screen without a negotiated session, preserve the old page's synchronous
        // resize and release. Even a later drop of another page cannot extend this mode.
        if (!_viewers.Values.Any(v => v.Negotiated))
        {
            foreach (var id in _viewers.Where(p => p.Value.ExpiresAt.HasValue).Select(p => p.Key).ToArray())
                _viewers.Remove(id);
            immediate = true;
        }
        UpdateTarget(now);
        _nextDeadline = NextExpiry;
        var held = _viewers.Values.Any(v => v.Held);
        if (!held) _holdUntil = null;
        // Keep the last picture while idle. A new viewer can set its initial width
        // immediately, with any unexpired dropped viewer still counted in the target.
        if (!_viewers.Values.Any(v => v.ExpiresAt is null) || _settleAt is not { } due) return;

        if (!immediate)
        {
            // The hold can add at most three seconds to a ready change, even if the target
            // changes again or another viewer takes over the hold while a change is pending.
            if (held && now >= due) _holdUntil ??= due + HoldLimit;
            if (_holdUntil is { } until && until > due) due = until;
            if (now < due)
            {
                if (_nextDeadline is null || due < _nextDeadline) _nextDeadline = due;
                return;
            }
        }

        ApproveTarget();
    }

    // A return to the picture still in capture needs no delay. Keep drop grace running.
    internal bool CancelResizeIfCurrent(int armedWidth)
    {
        if (TargetWidth != armedWidth || Width == armedWidth) return false;
        ApproveTarget();
        _nextDeadline = NextExpiry;
        return true;
    }

    private void ApproveTarget()
    {
        Width = TargetWidth;
        _settleAt = null;
        _holdUntil = null;
    }
}
