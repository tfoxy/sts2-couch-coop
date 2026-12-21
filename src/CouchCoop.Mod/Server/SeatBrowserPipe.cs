using System.Buffers.Binary;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

/// <summary>A private, full-duplex browser stream for a headless seat. No TCP port is bound.</summary>
internal sealed class SeatBrowserPipe : IAsyncDisposable
{
    internal const string RouteEnvironmentVariable = "COUCHCOOP_SEAT_BROWSER_ROUTE";
    internal const string NameEnvironmentVariable = "COUCHCOOP_SEAT_BROWSER_PIPE";
    internal const string TokenEnvironmentVariable = "COUCHCOOP_SEAT_BROWSER_PIPE_TOKEN";

    // The file name .NET gives a named pipe's Unix socket. A rooted name is used verbatim by both pipe streams.
    private const string UnixPipeFilePrefix = "CoreFxPipe_";
    private const int MaxWindowsPipeNameLength = 120;
    // sockaddr_un.sun_path, as HeadlessUserDirSeeder.MaxUnixSocketPathBytes; this file is also compiled into
    // the hot-reload assembly, which cannot see the session types.
    private const int MaxUnixSocketPathBytes = 103;
    private const int MaxPreludeBytes = 1024;
    internal const int MaxNamesBytes = 64 * 1024;
    private const string NamesKind = "names";
    private const int MaxUpgradeStatusBytes = 1024;
    private static readonly TimeSpan UpgradeResponseTimeout = TimeSpan.FromSeconds(30);
    private readonly string _name;
    private readonly string _token;
    private readonly Func<Stream, bool, IPAddress, CancellationToken, Task> _serve;
    private readonly Func<ReadOnlyMemory<byte>, bool>? _acceptNames;
    private readonly object _namesGate = new();
    private long _lastNamesSequence;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, Task> _sessions = new();
    private Task? _acceptLoop;
    private long _nextSession;

    private SeatBrowserPipe(string name, string token,
        Func<Stream, bool, IPAddress, CancellationToken, Task> serve,
        Func<ReadOnlyMemory<byte>, bool>? acceptNames)
    {
        _name = name;
        _token = token;
        _serve = serve;
        _acceptNames = acceptNames;
    }

    internal static SeatBrowserPipe? StartFromEnvironment(
        Func<Stream, bool, IPAddress, CancellationToken, Task> serve,
        Func<ReadOnlyMemory<byte>, bool>? acceptNames = null)
    {
        var name = Environment.GetEnvironmentVariable(NameEnvironmentVariable);
        var token = Environment.GetEnvironmentVariable(TokenEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(token)) return null;
        if (!IsValidEndpoint(name, OperatingSystem.IsWindows())
            || token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new InvalidOperationException("The seat browser pipe configuration is invalid.");
        return Start(name, token, serve, acceptNames);
    }

    /// <summary>
    /// The endpoint the host hands a seat for the pipe <paramref name="name"/>, and later relays to: the bare
    /// name on Windows, where a pipe is a kernel object; elsewhere the absolute path of the pipe's socket in the
    /// HOST's temp dir. Left bare on Unix, .NET would resolve it against each process's OWN temp dir, so a seat
    /// with a private TMPDIR would listen where the host never looks.
    /// </summary>
    internal static string EndpointFor(string name)
        => EndpointFor(name, OperatingSystem.IsWindows(), Path.GetTempPath());

    internal static string EndpointFor(string name, bool isWindows, string hostTempPath)
        => isWindows ? name : Path.Combine(hostTempPath, UnixPipeFilePrefix + name);

    /// <summary>
    /// What a seat accepts from its environment: an ASCII alphanumeric pipe name on Windows; elsewhere only the
    /// rooted form <see cref="EndpointFor(string, bool, string)"/> produces, short enough to bind.
    /// </summary>
    internal static bool IsValidEndpoint(string endpoint, bool isWindows)
    {
        if (isWindows)
            return endpoint.Length is > 0 and <= MaxWindowsPipeNameLength && endpoint.All(char.IsAsciiLetterOrDigit);
        if (!Path.IsPathRooted(endpoint)
            || Encoding.UTF8.GetByteCount(endpoint) > MaxUnixSocketPathBytes) return false;
        var fileName = Path.GetFileName(endpoint);
        return fileName.Length > UnixPipeFilePrefix.Length
            && fileName.StartsWith(UnixPipeFilePrefix, StringComparison.Ordinal)
            && fileName.AsSpan(UnixPipeFilePrefix.Length).IndexOfAnyExcept(AsciiAlphanumerics) < 0;
    }

    private static readonly SearchValues<char> AsciiAlphanumerics =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    internal static SeatBrowserPipe Start(string name, string token,
        Func<Stream, bool, IPAddress, CancellationToken, Task> serve,
        Func<ReadOnlyMemory<byte>, bool>? acceptNames = null)
    {
        // Construct the first listener before announcing readiness to the host. A faulted accept task
        // must never make a seat look ready while no pipe exists.
        var listener = CreateListener(name);
        var pipe = new SeatBrowserPipe(name, token, serve, acceptNames);
        pipe._acceptLoop = pipe.AcceptLoopAsync(listener);
        try
        {
            // A successful local connect proves the accept loop has bound the platform pipe before the
            // seat reports RelayReady. The probe closes without a prelude and never reaches the game server.
            using var readinessProbe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            readinessProbe.Connect(500);
        }
        catch
        {
            pipe.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
        return pipe;
    }

    private static NamedPipeServerStream CreateListener(string name)
        => new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptLoopAsync(NamedPipeServerStream listener)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await listener.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                var connected = listener;
                listener = CreateListener(_name);
                var id = Interlocked.Increment(ref _nextSession);
                var session = ServeOneAsync(connected);
                _sessions[id] = session;
                _ = session.ContinueWith(completed => _sessions.TryRemove(id, out _),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            HeadlessConnectionReporter.PublishRelayStopped();
            CouchCoopLog.Stderr($"seat browser pipe stopped: {error.GetType().Name}: {error.Message}");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await HeadlessConnectionReporter.ReportTerminalFailureAsync("seat-browser-relay-failed",
                    $"The private browser pipe stopped: {error.GetType().Name}.", deadline.Token).ConfigureAwait(false);
            }
            catch { }
            throw;
        }
        finally { listener.Dispose(); }
    }

    private async Task ServeOneAsync(NamedPipeServerStream pipe)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                var sizeBytes = new byte[4];
                using var authDeadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                authDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                await pipe.ReadExactlyAsync(sizeBytes, authDeadline.Token).ConfigureAwait(false);
                var size = BinaryPrimitives.ReadInt32BigEndian(sizeBytes);
                if (size is < 1 or > MaxPreludeBytes) return;
                var bytes = new byte[size];
                await pipe.ReadExactlyAsync(bytes, authDeadline.Token).ConfigureAwait(false);
                var prelude = JsonSerializer.Deserialize<Prelude>(bytes);
                if (prelude is null) return;
                var authorized = prelude.Token?.Length == _token.Length
                    && CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(prelude.Token), Encoding.ASCII.GetBytes(_token));
                if (prelude.Kind == NamesKind)
                {
                    var accepted = authorized && prelude.NamesSequence is > 0
                        && await ReceiveNamesAsync(pipe, sizeBytes, prelude.NamesSequence.Value, authDeadline.Token)
                            .ConfigureAwait(false);
                    await pipe.WriteAsync(new byte[] { accepted ? (byte)0 : (byte)1 }, authDeadline.Token)
                        .ConfigureAwait(false);
                }
                else if (prelude.Kind is null && authorized
                    && IPAddress.TryParse(prelude.RemoteAddress, out var remoteAddress))
                {
                    await _serve(pipe, prelude.IsSecure, remoteAddress, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or EndOfStreamException or OperationCanceledException
                or JsonException or ObjectDisposedException)
            {
                // The browser or host went away. The owned pipe closes this one connection only.
            }
            catch (Exception error)
            {
                CouchCoopLog.Stderr($"seat browser pipe connection failed: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    private async Task<bool> ReceiveNamesAsync(Stream pipe, byte[] sizeBytes, long sequence,
        CancellationToken cancellationToken)
    {
        if (_acceptNames is null) return false;
        await pipe.ReadExactlyAsync(sizeBytes, cancellationToken).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32BigEndian(sizeBytes);
        if (size is < 1 or > MaxNamesBytes) return false;
        var body = new byte[size];
        await pipe.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        lock (_namesGate)
        {
            // A timed-out connection can finish reading after the host has opened a new one.
            if (sequence <= _lastNamesSequence || !_acceptNames(body)) return false;
            _lastNamesSequence = sequence;
            return true;
        }
    }

    internal static async Task<bool> PushNamesAsync(string name, string token, long sequence, ReadOnlyMemory<byte> body)
    {
        if (body.Length is < 1 or > MaxNamesBytes) return false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(2000, deadline.Token).ConfigureAwait(false);
            var prelude = JsonSerializer.SerializeToUtf8Bytes(
                new Prelude(token, IPAddress.Loopback.ToString(), false, NamesKind, sequence));
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, prelude.Length);
            await pipe.WriteAsync(size, deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync(prelude, deadline.Token).ConfigureAwait(false);
            BinaryPrimitives.WriteInt32BigEndian(size, body.Length);
            await pipe.WriteAsync(size, deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync(body, deadline.Token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(size.AsMemory(0, 1), deadline.Token).ConfigureAwait(false);
            return size[0] == 0;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static Task<WebSocket> ConnectAudioLinkAsync(string name, string token, CancellationToken cancellationToken)
        => ConnectLinkAsync(name, token, false, false, cancellationToken);

    internal static Task<WebSocket> ConnectSessionAsync(string name, string token, bool isSecure, CancellationToken cancellationToken)
        => ConnectLinkAsync(name, token, true, isSecure, cancellationToken);

    private static async Task<WebSocket> ConnectLinkAsync(string name, string token, bool session, bool isSecure, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(2000, cancellationToken).ConfigureAwait(false);
            var prelude = JsonSerializer.SerializeToUtf8Bytes(new Prelude(token, IPAddress.Loopback.ToString(), isSecure));
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, prelude.Length);
            await pipe.WriteAsync(size, cancellationToken).ConfigureAwait(false);
            await pipe.WriteAsync(prelude, cancellationToken).ConfigureAwait(false);
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var path = session ? Protocol.SessionWire.Control : "/internal/audio-link";
            var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\n"
                + "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\n"
                + $"Sec-WebSocket-Key: {key}\r\nX-CouchCoop-Pipe-Token: {token}\r\n\r\n");
            await pipe.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            using var header = new MemoryStream();
            var next = new byte[1];
            while (header.Length < 4096)
            {
                await pipe.ReadExactlyAsync(next, cancellationToken).ConfigureAwait(false);
                header.WriteByte(next[0]);
                if (header.Length >= 4 && header.GetBuffer().AsSpan((int)header.Length - 4, 4).SequenceEqual("\r\n\r\n"u8)) break;
            }
            var response = Encoding.ASCII.GetString(header.ToArray());
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            if (!response.StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal)
                || !response.Split("\r\n").Any(line => line.Equals("Sec-WebSocket-Accept: " + accept, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Seat refused link upgrade");
            return WebSocket.CreateFromStream(pipe, false, null, TimeSpan.FromSeconds(30));
        }
        catch { pipe.Dispose(); throw; }
    }

    internal static async Task RelayRenderAsync(string name, string token, Stream browser,
        CouchCoopHttpRequest request, ReadOnlyMemory<byte> requestHeader, IPAddress remoteAddress, bool isSecure,
        CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(2000, cancellationToken).ConfigureAwait(false);
        var prelude = JsonSerializer.SerializeToUtf8Bytes(new Prelude(token, remoteAddress.ToString(), isSecure));
        var sizeBytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(sizeBytes, prelude.Length);
        await pipe.WriteAsync(sizeBytes, cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(prelude, cancellationToken).ConfigureAwait(false);
        await RenderStreamRelay.ForwardAsync(pipe, browser, request, requestHeader, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RelayAsync(string name, string token, Stream browser,
        ReadOnlyMemory<byte> requestHeader, IPAddress remoteAddress, bool isSecure,
        CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(2000, cancellationToken).ConfigureAwait(false);
        var prelude = JsonSerializer.SerializeToUtf8Bytes(new Prelude(token, remoteAddress.ToString(), isSecure));
        if (prelude.Length > MaxPreludeBytes) throw new InvalidOperationException("Seat relay prelude is too large.");
        var sizeBytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(sizeBytes, prelude.Length);
        await pipe.WriteAsync(sizeBytes, cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(prelude, cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(requestHeader, cancellationToken).ConfigureAwait(false);
        // Observe the viewer immediately. A tab can close while the game's first upgrade is still loading;
        // its EOF must not turn a response deadline into a failure of the entire seat process.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var upstream = PumpViewerAsync(browser, pipe, stop.Token);
        var response = ReadUpgradeResponsePrefixAsync(pipe, stop.Token);
        try
        {
            if (await Task.WhenAny(upstream, response).ConfigureAwait(false) == upstream)
            {
                await upstream.ConfigureAwait(false);
                return;
            }
            var prefix = await response.ConfigureAwait(false);
            try { await browser.WriteAsync(prefix, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // The viewer closed during the upgrade; the seat's pipe answered correctly.
                return;
            }
            var downstream = pipe.CopyToAsync(browser, stop.Token);
            await Task.WhenAny(upstream, downstream).ConfigureAwait(false);
            stop.Cancel();
            try { await Task.WhenAll(upstream, downstream).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException
                or TimeoutException) { }
        }
        finally
        {
            stop.Cancel();
            try { await upstream.ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            try { await response.ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException
                or TimeoutException) { }
        }
    }

    private static async Task PumpViewerAsync(Stream browser, Stream pipe, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int read;
                try { read = await browser.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { return; }
                if (read == 0) return;
                await pipe.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<byte[]> ReadUpgradeResponsePrefixAsync(Stream pipe, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(UpgradeResponseTimeout);
        var prefix = new byte[MaxUpgradeStatusBytes];
        var count = 0;
        try
        {
            while (count < prefix.Length)
            {
                var read = await pipe.ReadAsync(prefix.AsMemory(count), deadline.Token).ConfigureAwait(false);
                if (read == 0) throw new IOException("The seat relay closed before the WebSocket upgrade response.");
                count += read;
                for (var index = 1; index < count; index++)
                {
                    if (prefix[index - 1] != '\r' || prefix[index] != '\n') continue;
                    var status = Encoding.ASCII.GetString(prefix, 0, index - 1);
                    if (!status.StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal)
                        && status != "HTTP/1.1 101")
                        throw new SeatRelayUpgradeRejectedException(status);
                    return prefix[..count];
                }
            }
            throw new SeatRelayUpgradeRejectedException("The seat sent an oversized upgrade status line.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SeatRelayResponseTimeoutException();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (Exception) { /* A fatal accept-loop fault was reported to the host when it happened. */ }
        }
        await Task.WhenAll(_sessions.Values).ConfigureAwait(false);
        _stop.Dispose();
    }

    private sealed record Prelude(string Token, string RemoteAddress, bool IsSecure,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NamesSequence = null);
}

internal sealed class SeatRelayResponseTimeoutException()
    : TimeoutException("The seat did not answer the WebSocket upgrade within 30 seconds.");

internal sealed class SeatRelayUpgradeRejectedException(string status)
    : IOException($"The seat refused the WebSocket upgrade: {status}");
