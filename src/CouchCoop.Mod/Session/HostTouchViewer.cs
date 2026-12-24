namespace CouchCoop.Mod.Session;

/// <summary>
/// One viewer without a session minor, which switches the touch mod off on the host while it is shown the host's own
/// view: while it watches and has access.
/// </summary>
/// <param name="shown">Whether it is shown the view now. Read again at each <see cref="Sync"/>.</param>
public sealed class HostTouchViewer(Func<bool> shown) : IDisposable
{
    private readonly object _gate = new();
    private IDisposable? _held;
    private bool _ended;

    /// <summary>Call after anything <c>shown</c> depends on has changed, from any thread.</summary>
    public void Sync()
    {
        lock (_gate)
        {
            if (!_ended && shown())
            {
                _held ??= SessionTouch.HostViewer();
                return;
            }
            _held?.Dispose();
            _held = null;
        }
    }

    public void Dispose()
    {
        lock (_gate) _ended = true;
        Sync();
    }
}
