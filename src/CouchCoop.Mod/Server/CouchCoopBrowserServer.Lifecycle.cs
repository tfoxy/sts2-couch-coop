using System.Net;
using System.Net.Sockets;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    // NO host-connectivity-log emission on this class's Start/Stop, deliberately. This is the STANDALONE
    // twin — the unit suite, the harnesses, `HostedServerHarness` — while a real game host runs
    // HotReloadableBrowserServerHost via CouchCoopHostUiServices, which is where B1/B3/B6 are emitted. A
    // line here would put "Phone connection ready" on a host's television once per test server.
    public async Task<Uri> StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_observerGate) _generationStopped = false;
        // Warm it here too so a standalone-server host pays the build before its first request rather than on it.
        // Not load-bearing any more — MirrorSeats() builds on demand — but harmless and keeps the cost off the
        // connection path.
        MirrorSeats();

        if (_listener is not null && BaseUri is not null)
        {
            return BaseUri;
        }

        for (var port = preferredPort; port <= ushort.MaxValue; port++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listener = new TcpListener(_bindAddress, port);
            try
            {
                listener.Start();
                _listener = listener;
                _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                BaseUri = new Uri($"http://{_bindAddress}:{((IPEndPoint)listener.LocalEndpoint).Port}/");
                // …and say which port we actually WALKED TO. `preferredPort` is a preference — the loop above is
                // the whole reason — so a launcher that only knows the instance name has no other way to find us.
                BrowserPortFile.Publish(BaseUri.Port);
                _acceptLoop = AcceptLoopAsync(_stop.Token);
                return BaseUri;
            }
            catch (SocketException)
            {
                listener.Stop();
            }
        }

        throw new InvalidOperationException($"No local port was available at or above {preferredPort}.");
    }

    /// <inheritdoc cref="StartAsync"/>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_ownsHeadlessManager) _headlessManager?.Dispose();
        await StopGenerationAsync("server-stop", cancellationToken).ConfigureAwait(false);
        lock (_audioGate) { _audioService?.Dispose(); _audioService = null; }

        SecureOriginEndpoint.Publish(0);
        SecureOriginEndpoint.PublishDirectIp(0);
        _secureListener.Disable();

        _stop?.Cancel();
        _listener?.Stop();
        // Before the accept loop is awaited: from here nothing is served on that port, and a reader that trusted a
        // stale file would hang on a socket that will never answer.
        BrowserPortFile.Clear();

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
        }

        _listener = null;
        _acceptLoop = null;
        _stop?.Dispose();
        _stop = null;
        BaseUri = null;
    }

    public async Task AcceptLoopAsync(CancellationToken cancellationToken = default)
    {
        var listener = _listener ?? throw new InvalidOperationException("Server has not started.");
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            // Before admission, deliberately: even a connection our own limiter turns away proves that inbound
            // packets reach this listener, which is the single thing HostReachabilityWatch is asking about.
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            CouchCoop.Mod.Connections.HostReachabilityWatch.Shared.NoteInboundConnection(remote);

            var lease = _admission.TryAcquireHttp(remote);
            if (lease is null)
            {
                client.Dispose();
                continue;
            }
            _admission.AttachHttp(client, lease);
            try
            {
                _ = Task.Run(() => _secureListener.ClassifyAndServeAsync(
                    client, _admission, HandleClientAsync,
                    (accepted, stream, token) => ServeAsync(stream, isSecure: true,
                        (accepted.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None, token),
                    cancellationToken), CancellationToken.None);
            }
            catch
            {
                _admission.TakeAttachedHttp(client)?.Dispose();
                client.Dispose();
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    public async Task StopGenerationAsync(
        string reason = "server-reload",
        CancellationToken cancellationToken = default)
    {
        long browserDemandGeneration;
        long sceneStreamingDemandGeneration;
        lock (_observerGate)
        {
            _generationStopped = true;
            _streamParticleFreezeDesired = false;
            CouchCoopStreamStaticParticles.SetDesired(false);
            _streamDecorFreezeDesired = false;
            _streamIntentsFreezeDesired = false;
            _streamClientTweensDesired = false;
            CouchCoopStreamTweenAnnouncer.SetDesired(false);
            CouchCoopStreamDecorFreeze.SetDesired(false, false, false);
            _rendererSubscription?.Dispose();
            _rendererSubscription = null;
            if (_decorSubscribed) CouchCoopStreamDecorFreeze.Changed -= OnStreamDecorChanged;
            _browserSettingsSubscription?.Dispose();
            _browserSettingsSubscription = null;
            _decorSubscribed = false;
            if (_headlessManager is not null) _headlessManager.SeatStatusChanged -= ResendSessions;
            _mirrorConnectionCount = 0;
            _streamingMirrorConnectionCount = 0;
            _gatedStaticBgViewerCount = 0;
            sceneStreamingDemandGeneration = ++_sceneStreamingDemandGeneration;
            StopSceneObserverLocked();
            StopRosterObserverLocked();
            StopMirrorHintCollectorLocked();
            // Hot reload must not leak the game-event handler into the next generation.
            StopScreenProbeLocked();
            browserDemandGeneration = ++_browserDemandGeneration;
        }
        StopPicker();
        lock (_accessDemandGate)
        {
            _requestedHostWatchCount = 0;
            if (_hostBrowserAccess.IsValueCreated) _hostBrowserAccess.Value.Stop();
        }
        PublishSceneStreamingDemand(0, sceneStreamingDemandGeneration);
        PublishBrowserDemand(0, browserDemandGeneration);

        var connections = _connections.Values.ToArray();
        await Task.WhenAll(connections.Select(connection =>
            connection.CloseForServerReloadAsync(reason, cancellationToken))).ConfigureAwait(false);

        _connections.Clear();

        // Again, now that the set is empty: a connection's teardown can run RefreshBgSkipLocked while the closes
        // above are in flight, see a still-registered static-bg viewer, and re-arm the subscription. With the set
        // empty, nothing can re-arm it after this.
        lock (_observerGate)
        {
            _gatedStaticBgViewerCount = 0;
            _streamStaticBgViewerCount = 0;
            _streamStaticBgPageCount = 0;
            _staticBgTracker?.SetDesiredStreamHide(null);
            StopScreenProbeLocked();
        }
    }
}
