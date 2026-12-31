using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    // Protected by _sendGate. Sample shared values as the session leaves, since a roster
    // or renderer envelope composed before a settings change may acquire the gate later.
    private bool _sentSettingsInUse;

    private bool SettingsInUse => (_rendererSwapHost as ISessionFixture)?.HasSessionViewers ?? SessionTouch.HasSessionViewers;

    private BrowserEnvelope WithSharedSettings(BrowserEnvelope envelope)
    {
        if (!SettingsInUse && !_sentSettingsInUse) return envelope;
        var fixture = _rendererSwapHost as ISessionFixture;
        var settings = fixture?.RunningSettings;
        if (settings is null && CouchCoopMod.EngineAvailable) settings = ReadSharedSettingsInGodot();
        var inUse = SettingsInUse;
        return envelope with
        {
            SettingsInUse = inUse ? true : null,
            RefreshRate = settings is null ? envelope.RefreshRate : settings.RefreshRate is > 0 ? settings.RefreshRate : null,
            StreamFreezeSpines = settings?.StreamFreezeSpines ?? envelope.StreamFreezeSpines,
            FreezeParticles = settings?.FreezeParticles ?? envelope.FreezeParticles,
            FreezeSpines = settings?.FreezeSpines ?? envelope.FreezeSpines,
            FreezeDecor = settings?.FreezeDecor ?? envelope.FreezeDecor,
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BrowserSettingsRequestEnvelope ReadSharedSettingsInGodot()
    {
        var freezes = CouchCoopHeadlessVisualSuspender.EffectiveFreezes();
        return new("settings", RefreshRate: CouchCoopHeadlessVisualSuspender.ReadBaselineMaxFps(),
            FreezeParticles: freezes.Particles, FreezeSpines: freezes.Spines, FreezeDecor: freezes.Decor,
            StreamFreezeSpines: CouchCoopHeadlessVisualSuspender.StreamFreezeSpines);
    }

    private Task SendEnvelopeAsync(BrowserEnvelope envelope)
        => SendBytesAsync([], CancellationToken.None, sessionEnvelope: WithRendererState(envelope));

    // The old page draws with its own renderer, so no session carries an offer or a descriptor of the stream. A seat's
    // page gets the presentation facts, which hold its mirror and input back while a session client has the seat's
    // screen at another width. An older page reads any renderer state on the host's screen as an offer of the stream,
    // so there it gets one only with a refusal.
    private BrowserEnvelope WithRendererState(BrowserEnvelope envelope)
    {
        if (!string.Equals(envelope.Type, "session", StringComparison.Ordinal)) return envelope;
        var refusal = _rendererPageReason ?? (_streamRefused ? StreamRefusedReason : null);
        if (!IsSelfRenderStreamPage || !HoldsPresentation) return envelope with { RendererState = null };
        var state = refusal is null ? "mirror" : "failed";
        if (_rendererSwapHost is not { } swap) return envelope with { RendererState = new(state, refusal) };
        var presentation = Presentation;
        return envelope with
        {
            RendererState = new(state, refusal, swap.MirrorRestoreComplete, presentation.Epoch, presentation.Ready,
                presentation.Width, presentation.Height, presentation.Revision),
        };
    }

    private Task SendResultAsync(BrowserActionResultEnvelope envelope)
        => SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(envelope)));

    private Task SendBytesAsync(byte[] bytes)
        => SendBytesAsync(bytes, CancellationToken.None);

    private async Task SendBytesAsync(byte[] bytes, CancellationToken cancellationToken,
        long? sceneGeneration = null, long? sceneWatchEpoch = null, BrowserEnvelope? sessionEnvelope = null, bool accessUpdate = false, bool sceneFull = false,
        long scenePresentationEpoch = 0, long scenePresentationRevision = 0)
    {
        if (_layered) return;
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var watchEpoch = sceneWatchEpoch ?? -1;
            if (sceneGeneration is { } generation)
            {
                lock (_sceneLock)
                {
                    if (!AllowsSceneFrame(generation, watchEpoch, scenePresentationEpoch, scenePresentationRevision)) return;
                }
            }
            if (sessionEnvelope is not null || accessUpdate)
            {
                var state = AccessState;
                var access = new BrowserHostAccess(state.Allowed, state.Reason, state.Generation, state.SceneResetGeneration);
                var sentSession = sessionEnvelope is not null ? WithRendererState(sessionEnvelope) with { HostAccess = access } : null;
                if (sentSession is not null && (SettingsInUse || _sentSettingsInUse))
                {
                    var sampled = sentSession;
                    sentSession = await GameMainThread.InvokeAsync(() => Task.FromResult(WithSharedSettings(sampled)))
                        .ConfigureAwait(false) ?? sampled;
                    _sentSettingsInUse = sentSession.SettingsInUse == true;
                }
                bytes = sentSession is not null
                    ? Encoding.UTF8.GetBytes(BrowserJson.Serialize(sentSession))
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
                if (sceneFull && sceneGeneration is { } fullGeneration)
                {
                    lock (_sceneLock)
                    {
                        if (AllowsSceneFrame(fullGeneration, watchEpoch, scenePresentationEpoch, scenePresentationRevision))
                        {
                            Interlocked.Exchange(ref _fullPresentationEpoch, scenePresentationEpoch);
                            Interlocked.Exchange(ref _fullPresentationRevision, scenePresentationRevision);
                        }
                    }
                }
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }
}
