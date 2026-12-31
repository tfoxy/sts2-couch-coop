using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    // What the viewers of the shared capture have it freeze and announce. Runs under _observerGate, on every
    // transition that can change who views it.
    private void RefreshStreamEffectsLocked(IEnumerable<CouchCoopWebSocketConnection> connections)
    {
        var desired = !_generationStopped && rendererSwapHost?.RendererStatus.State == "armed"
            && connections.Any(connection => connection.IsRenderStreamPage);
        _streamEffectsDesired = desired;
        CouchCoopStreamTweenAnnouncer.SetDesired(desired);
        CouchCoopStreamDecorFreeze.SetDesired(desired, desired);
    }

    private volatile bool _streamEffectsDesired;
    internal bool StreamEffectsDesiredForTest => _streamEffectsDesired;
}
