using System.Net.WebSockets;
using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    private Task SendEnvelopeAsync(BrowserEnvelope envelope)
        => SendBytesAsync([], CancellationToken.None, sessionEnvelope: WithRenderStream(envelope));

    // Admitted self-view pages get renderer state; only negotiated, requesting pages get credentials.
    private BrowserEnvelope WithRenderStream(BrowserEnvelope envelope)
    {
        if (!string.Equals(envelope.Type, "session", StringComparison.Ordinal)) return envelope;
        if (!_isHeadlessClient) envelope = WithRenderStreamLan(envelope);
        if (!IsSelfRenderStreamPage) return envelope with { RenderStream = null, RendererState = null };
        if (_rendererPageReason is { } pageReason)
            return envelope with { RenderStream = null,
                RendererState = RendererState("failed", pageReason, _rendererSwapHost?.MirrorRestoreComplete ?? true) };
        if (_rendererSwapHost is not { } swap) return envelope with { RendererState = _fallbackRendererState };
        var status = swap.RendererStatus;
        var relay = swap as IHotRenderStreamRelayHost;
        var descriptor = swap.WantsRenderStream(RendererPageId)
            ? _isHeadlessClient && Environment.GetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable) == "1"
                ? StreamingSeatDescriptor.Build(status.Snapshot, _requestOrigin,
                    Environment.GetEnvironmentVariable, StreamingSeatDescriptor.CertificateCovers)
                : relay is { SupportsRenderStreamRelay: true } && _rendererProtocol2
                    ? StreamingSeatDescriptor.BuildRelayed(status.Snapshot, relay.RenderStreamSeatRoute)
                    : null
            : null;
        if (_isHeadlessClient && descriptor is not null
            && Audio.Seat.GrcAudioCue.CredentialFor(status.Snapshot?.Token) is { } audioToken)
            descriptor = descriptor with { Audio = new(audioToken) };
        return envelope with
        {
            RenderStream = descriptor,
            RendererState = RendererState(status.State, status.Reason, swap.MirrorRestoreComplete),
        };
    }

    private BrowserRendererStateDto RendererState(string state, string? reason, bool restored)
    {
        var p = Presentation;
        return new(state, reason, restored, p.Epoch, p.Ready, p.Width, p.Height);
    }

    // On the HOST, every session carries the LAN streaming offer while a capture is configured. Before a join
    // it decides whether the page can choose the new renderer and whether its join asks for the stream.
    private BrowserEnvelope WithRenderStreamLan(BrowserEnvelope envelope)
    {
        if (_headlessManager is not { } manager) return envelope;
        var offer = manager.RenderStreamLanOffer(_requestOrigin);
        return envelope with
        {
            RenderStreamLan = offer is { } lan ? new BrowserRenderStreamLanDto(lan.WebTransport, lan.Tls, lan.Ws,
                (_rendererSwapHost as IHotRenderStreamRelayHost)?.SupportsRenderStreamRelay == true ? true : null) : null,
            RenderStreamUnavailableReason = manager.RenderStreamUnavailableReason,
        };
    }

    private Task SendResultAsync(BrowserActionResultEnvelope envelope)
        => SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(envelope)));

    private Task SendBytesAsync(byte[] bytes)
        => SendBytesAsync(bytes, CancellationToken.None);

    private async Task SendBytesAsync(byte[] bytes, CancellationToken cancellationToken,
        long? sceneGeneration = null, long? sceneWatchEpoch = null, BrowserEnvelope? sessionEnvelope = null, bool accessUpdate = false, bool sceneFull = false,
        long? scenePresentationEpoch = null)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (sceneGeneration is { } generation
                && (!WantsSceneStream || generation != _streamAccessGeneration || sceneWatchEpoch != _streamWatchEpoch
                    || !AllowsSceneWork(generation, sceneWatchEpoch ?? -1)
                    || HasSelfRenderStream && scenePresentationEpoch is { } epoch && epoch != Presentation.Epoch)) return;
            if (sessionEnvelope is not null || accessUpdate)
            {
                var state = AccessState;
                var access = new BrowserHostAccess(state.Allowed, state.Reason, state.Generation, state.SceneResetGeneration);
                bytes = sessionEnvelope is not null
                    ? Encoding.UTF8.GetBytes(BrowserJson.Serialize(WithRenderStream(sessionEnvelope) with { HostAccess = access }))
                    : Encoding.UTF8.GetBytes(BrowserJson.Serialize(new BrowserHostAccessEnvelope("host-access", access)));
            }
            if (socket.State == WebSocketState.Open)
            {
                const int fragmentBytes = 64 * 1024;
                if (bytes.Length == 0)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    for (var offset = 0; offset < bytes.Length; offset += fragmentBytes)
                    {
                        var count = Math.Min(fragmentBytes, bytes.Length - offset);
                        var flags = offset + count == bytes.Length
                            ? WebSocketMessageFlags.EndOfMessage
                            : WebSocketMessageFlags.None;
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
                        await socket.SendAsync(bytes.AsMemory(offset, count), WebSocketMessageType.Text, flags, deadline.Token).ConfigureAwait(false);
                    }
                }
            }
            if (sceneFull && sceneGeneration is { } fullGeneration && AllowsSceneWork(fullGeneration, sceneWatchEpoch ?? -1)
                && (scenePresentationEpoch is null || scenePresentationEpoch == Presentation.Epoch))
                Interlocked.Exchange(ref _fullPresentationEpoch, scenePresentationEpoch ?? ScenePresentationEpoch(fullGeneration));
        }
        finally
        {
            _sendGate.Release();
        }
    }
}
