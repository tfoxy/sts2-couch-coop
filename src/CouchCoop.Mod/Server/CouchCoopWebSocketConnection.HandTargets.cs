using System.Net.WebSockets;
using System.Threading.Channels;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    private readonly object _handTargetsGate = new();
    private volatile HandTargetDelivery? _handTargets;

    private bool AllowsHandTargets(long? hostAccessGeneration)
        => _rendererProtocol2 && !RendererUpdateRequired && _socket is { State: WebSocketState.Open }
            && IsRenderStreamPage && (_isHeadlessClient || hostAccessGeneration is { } generation && AllowsAccess(generation));

    private void SyncHandTargets(long? advertisedAccessGeneration = null)
    {
        lock (_handTargetsGate)
        {
            if (_handTargets is { } current && !current.IsAllowed())
            {
                _handTargets = null;
                current.Stop();
            }

            if (advertisedAccessGeneration is null || _handTargets is not null || !CouchCoopMod.EngineAvailable) return;
            var generation = _isHeadlessClient ? null : advertisedAccessGeneration;
            if (!AllowsHandTargets(generation)) return;
            var delivery = new HandTargetDelivery(this, generation);
            _handTargets = delivery;
            delivery.Start();
        }
    }

    private sealed class HandTargetDelivery(CouchCoopWebSocketConnection connection, long? hostAccessGeneration)
    {
        // A slow socket only needs the latest complete set.
        private readonly Channel<byte[]> _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        private IDisposable? _subscription;

        internal bool IsAllowed() => ReferenceEquals(connection._handTargets, this)
            && connection.AllowsHandTargets(hostAccessGeneration);

        internal void Start()
        {
            _subscription = HandTargetReporter.Subscribe(bytes => _outbound.Writer.TryWrite(bytes), IsAllowed);
            _ = DrainAsync();
        }

        internal void Stop()
        {
            _outbound.Writer.TryComplete();
            _subscription?.Dispose();
        }

        private async Task DrainAsync()
        {
            try
            {
                await foreach (var bytes in _outbound.Reader.ReadAllAsync().ConfigureAwait(false))
                    await connection.SendBytesAsync(bytes, CancellationToken.None, handTargets: this).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                MessageDiagnostics.Write("hand-targets-send", $"hand target snapshot send failed: {exception.GetType().Name}");
                connection._socket?.Abort();
            }
        }
    }
}
