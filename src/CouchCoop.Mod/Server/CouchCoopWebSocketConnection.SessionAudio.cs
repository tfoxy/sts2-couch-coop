using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Audio.Host;
using static CouchCoop.Mod.Protocol.SessionWire;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    // Whether a session client listens to its seat, and with it the host's demand on the seat's audio link. It runs
    // on a task of its own, so that a slow link delays no other record; it takes the client's requests in order and
    // answers each once it is so. Disposing ends the listening.
    private sealed class SessionListening : IAsyncDisposable
    {
        private readonly CouchCoopWebSocketConnection _connection;
        // Null when this view has no track.
        private readonly Func<CancellationToken, Task<GrcStreamAudio.Subscription>?> _subscribe;
        private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(64);
        private readonly CancellationTokenSource _ending;
        private readonly Task _running;

        internal SessionListening(CouchCoopWebSocketConnection connection,
            Func<CancellationToken, Task<GrcStreamAudio.Subscription>?> subscribe, CancellationToken token)
        {
            _connection = connection;
            _subscribe = subscribe;
            _ending = CancellationTokenSource.CreateLinkedTokenSource(token);
            _running = Task.Run(RunAsync);
        }

        internal void Ask(bool on) => Require(_requests.Writer.TryWrite(on));

        public async ValueTask DisposeAsync()
        {
            _ending.Cancel();
            await _running.ConfigureAwait(false);
            _ending.Dispose();
        }

        private async Task RunAsync()
        {
            GrcStreamAudio.Subscription? listening = null;
            try
            {
                var request = _requests.Reader.ReadAsync(_ending.Token).AsTask();
                while (true)
                {
                    if (listening is not null
                        && await Task.WhenAny(listening.Ended, request).ConfigureAwait(false) == listening.Ended)
                    {
                        await StopAsync().ConfigureAwait(false);
                        await TellAsync("unavailable").ConfigureAwait(false);
                        continue;
                    }
                    var on = await request.ConfigureAwait(false);
                    if (!on) await StopAsync().ConfigureAwait(false);
                    else listening ??= await StartAsync().ConfigureAwait(false);
                    // A link that ended while it was being opened was never on.
                    if (listening is { Ended.IsCompleted: true }) await StopAsync().ConfigureAwait(false);
                    await TellAsync(!on ? "off" : listening is null ? "unavailable" : "on").ConfigureAwait(false);
                    request = _requests.Reader.ReadAsync(_ending.Token).AsTask();
                }
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or WebSocketException
                or ObjectDisposedException) { }
            finally { await StopAsync().ConfigureAwait(false); }

            async Task StopAsync()
            {
                if (listening is { } held)
                {
                    listening = null;
                    await held.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task<GrcStreamAudio.Subscription?> StartAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try { return _subscribe(deadline.Token) is { } subscribing ? await subscribing.ConfigureAwait(false) : null; }
            // The optional module and the link can fail in many ways, and each of them means no sound.
            catch (Exception) { return null; }
        }

        // With the connection's token: a send that is cancelled takes the socket with it.
        private Task TellAsync(string state) => _connection.SendSessionBytesAsync(
            JsonSerializer.SerializeToUtf8Bytes(new { type = "audio", viewGeneration = _connection._generation, state },
                BrowserJson.Options), Limit, _connection._sessionToken, () => !_ending.IsCancellationRequested);
    }
}
