using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CouchCoop.Mod.Server;

/// <summary>One bounded HTTP response, or a validated WebSocket upgrade, without decoding resource bytes.</summary>
internal static class RenderStreamRelay
{
    internal static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The relay's socket to the capture hub. Viewer acks are a few hundred bytes each; with Nagle on, the kernel
    /// holds each one until the hub's next frame carries back a TCP ACK, which adds a whole host frame to every
    /// credit round trip. So the upstream socket always sends at once.
    /// </summary>
    internal static async Task<TcpClient> ConnectUpstreamAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<bool> ForwardAsync(Stream upstream, Stream browser, CouchCoopHttpRequest request,
        ReadOnlyMemory<byte> header, CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<bool>>? stillCurrent = null, TimeSpan? responseTimeout = null,
        Func<int, CancellationToken, Task>? writeError = null, Func<bool>? keepAlive = null,
        bool requireUpstreamReuse = false)
    {
        var committed = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Read the viewer during the handshake so a closed page cancels a cold upstream immediately.
        Task? viewer = null;
        Task<byte[]>? responseTask = null;
        using var response = new ResponseReader(upstream);
        try
        {
            await WriteAsync(upstream, header, stop.Token).ConfigureAwait(false);
            viewer = keepAlive is not null && browser is PrefixPreservingStream prefix
                ? prefix.ObserveDisconnectAsync(stop.Token)
                : ObserveViewerAsync(browser, request.IsWebSocketUpgrade ? upstream : null, stop.Token);
            responseTask = ReadHeaderAsync(response, stop.Token, responseTimeout ?? ResponseTimeout);
            if (await Task.WhenAny(viewer, responseTask).ConfigureAwait(false) == viewer)
            {
                await viewer.ConfigureAwait(false);
                return false;
            }
            var responseHeader = await responseTask.ConfigureAwait(false);
            var (status, headers) = ParseResponse(responseHeader);
            if (stillCurrent is not null && !await stillCurrent(stop.Token).ConfigureAwait(false))
                throw new IOException("The render arm changed.");
            if (status == 101) ValidateUpgrade(request, headers);
            // A seat may close its pipe for its own admission limit. The capture hub always serves one file.
            var (output, reuse) = ResponseHeader(responseHeader, status, headers, request.Header("Origin"),
                allowReuse: keepAlive?.Invoke() == true
                    && (!requireUpstreamReuse || headers.GetValueOrDefault("Connection") == "keep-alive"));
            // Only a direct answer has a seat error writer. The pipe path's host reads this header again, under the
            // same limit, and answers an oversized one itself.
            if (writeError is not null && output.Length > CouchCoopHttpRequest.MaxHeaderBytes)
            {
                committed = true;
                await ErrorAsync(browser, 502, request.Header("Origin"), stop.Token).ConfigureAwait(false);
                return false;
            }
            await WriteAsync(browser, output, stop.Token).ConfigureAwait(false);
            committed = true;
            if (status == 101)
            {
                var downstream = PumpAsync(response, browser, stop.Token, idleDeadline: false);
                await Task.WhenAny(viewer, downstream).ConfigureAwait(false);
                stop.Cancel();
                try { await Task.WhenAll(viewer, downstream).ConfigureAwait(false); }
                catch (Exception error) when (IsConnectionEnd(error)) { }
            }
            else if (status is not (204 or 304))
            {
                await CopyBodyAsync(response, browser, headers, stop.Token).ConfigureAwait(false);
            }
            // A short body or an incomplete chunk sequence must end the connection even after promising reuse.
            return reuse;
        }
        catch (Exception error) when (IsConnectionEnd(error) || error is TimeoutException)
        {
            if (!committed && !cancellationToken.IsCancellationRequested && viewer?.IsCompleted != true)
            {
                var status = error is TimeoutException ? 504 : 502;
                try
                {
                    // A response deadline is the host's own answer on the pipe path too, where it starts before the
                    // seat's. Any other failure is one the seat would have found.
                    await (status == 502 && writeError is not null ? writeError(status, cancellationToken)
                        : ErrorAsync(browser, status, request.Header("Origin"), cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception failure) when (IsConnectionEnd(failure)) { }
            }
            return false;
        }
        finally
        {
            stop.Cancel();
            try { if (viewer is not null) await viewer.ConfigureAwait(false); }
            catch (Exception error) when (IsConnectionEnd(error)) { }
            finally
            {
                // Also when the viewer failed in another way: this read still owns the pooled buffer.
                try { if (responseTask is not null) await responseTask.ConfigureAwait(false); }
                catch (Exception error) when (IsConnectionEnd(error) || error is TimeoutException) { }
            }
        }
    }

    internal static Task ErrorAsync(Stream stream, int status, string? origin, CancellationToken token)
    {
        var headers = Cors(origin);
        headers["Cache-Control"] = "no-store";
        return HttpResponseWriter.WriteBytesAsync(stream, status, status switch
        {
            403 => "Forbidden", 405 => "Method Not Allowed", 410 => "Gone", 504 => "Gateway Timeout", _ => "Bad Gateway"
        }, [], "text/plain", headers, token);
    }

    /// <summary>A seat's whole error response, rewritten as the host rewrites what arrives on the seat's pipe.</summary>
    internal static async Task SeatResponseAsync(Stream browser, ReadOnlyMemory<byte> response, string? origin,
        CancellationToken token)
    {
        var body = response.Span.IndexOf("\r\n\r\n"u8) + 4;
        var header = response[..body].ToArray();
        var (status, headers) = ParseResponse(header);
        await WriteAsync(browser, ResponseHeader(header, status, headers, origin).Bytes, token).ConfigureAwait(false);
        if (body < response.Length) await WriteAsync(browser, response[body..], token).ConfigureAwait(false);
    }

    /// <summary>The same for an error the host finds itself where the seat would have found it.</summary>
    internal static async Task SeatErrorAsync(Stream browser, int status, string? origin, CancellationToken token)
    {
        using var response = new MemoryStream();
        await ErrorAsync(response, status, origin, token).ConfigureAwait(false);
        await SeatResponseAsync(browser, response.ToArray(), origin, token).ConfigureAwait(false);
    }

    internal static Dictionary<string, string> Cors(string? origin)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Access-Control-Allow-Methods"] = "GET, OPTIONS",
            ["Access-Control-Allow-Headers"] = "authorization, accept, content-type, range, if-none-match, if-modified-since",
            ["Access-Control-Expose-Headers"] = "ETag, Content-Encoding, Content-Length, Cache-Control, Last-Modified, Content-Range",
            ["Vary"] = "Origin, Accept-Encoding",
        };
        if (!string.IsNullOrEmpty(origin)) headers["Access-Control-Allow-Origin"] = origin;
        return headers;
    }

    internal static byte[] RequestHeader(CouchCoopHttpRequest request, string target, string host, string origin)
    {
        var headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase);
        // Only the fixed target is forwarded; neither an absolute URI nor a browser-supplied Host chooses upstream.
        headers["Host"] = host;
        headers["Origin"] = origin;
        headers["Connection"] = request.IsWebSocketUpgrade ? "Upgrade" : "close";
        foreach (var name in new[] { "Content-Length", "Transfer-Encoding", "Proxy-Connection", "Keep-Alive", "Expect", "Trailer" })
            headers.Remove(name);
        var builder = new StringBuilder($"{request.Method} {target} HTTP/1.1\r\n");
        foreach (var (name, value) in headers) builder.Append(name).Append(": ").Append(value).Append("\r\n");
        return Encoding.ASCII.GetBytes(builder.Append("\r\n").ToString());
    }

    private static (byte[] Bytes, bool Reuse) ResponseHeader(byte[] response, int status,
        Dictionary<string, string> headers, string? origin, bool allowReuse = false)
    {
        var firstLine = Encoding.ASCII.GetString(response).Split("\r\n", 2)[0];
        var output = new StringBuilder(firstLine + "\r\n");
        var cors = Cors(origin);
        if (headers.TryGetValue("Vary", out var vary))
            cors["Vary"] = string.Join(", ", vary.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Concat(new[] { "Origin", "Accept-Encoding" }).Distinct(StringComparer.OrdinalIgnoreCase));
        var connectionHeaders = headers.GetValueOrDefault("Connection", "").Split(',', StringSplitOptions.TrimEntries);
        var framed = false;
        foreach (var (name, value) in headers)
        {
            if (name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase) || name.Equals("Vary", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || (status != 101 && connectionHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
                || (status >= 400 && name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase))) continue;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) framed = true;
            output.Append(name).Append(": ").Append(value).Append("\r\n");
        }
        foreach (var (name, value) in cors) output.Append(name).Append(": ").Append(value).Append("\r\n");
        if (status >= 400) output.Append("Cache-Control: no-store\r\n");
        var reuse = allowReuse && framed && status is >= 200 and < 400
            && (status is not (204 or 304) || headers.GetValueOrDefault("Content-Length") == "0");
        output.Append(status == 101 ? "Connection: Upgrade\r\n\r\n"
            : reuse ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");
        return (Encoding.ASCII.GetBytes(output.ToString()), reuse);
    }

    internal static (int Status, Dictionary<string, string> Headers) ParseResponse(byte[] response)
    {
        var lines = Encoding.ASCII.GetString(response).Split("\r\n");
        var statusLine = lines[0].Split(' ', 3);
        if (statusLine.Length < 3 || statusLine[0] is not ("HTTP/1.1" or "HTTP/1.0")
            || statusLine[1].Length != 3 || !int.TryParse(statusLine[1], out var status) || status is < 101 or > 599
            || status is > 101 and < 200) throw new IOException("Invalid render response status.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line[..colon].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
                || line.Any(c => char.IsControl(c) && c != '\t')) throw new IOException("Invalid render response header.");
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim();
            if (headers.ContainsKey(name))
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) throw new IOException("Ambiguous render response framing.");
                headers[name] += ", " + value;
            }
            else headers.Add(name, value);
        }
        if (headers.ContainsKey("Transfer-Encoding") && headers.ContainsKey("Content-Length"))
            throw new IOException("Ambiguous render response framing.");
        if (headers.TryGetValue("Transfer-Encoding", out var coding) && !coding.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unsupported render response framing.");
        if (headers.TryGetValue("Content-Length", out var length) && (!long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0))
            throw new IOException("Invalid render response length.");
        return (status, headers);
    }

    private static void ValidateUpgrade(CouchCoopHttpRequest request, Dictionary<string, string> headers)
    {
        var key = request.Header("Sec-WebSocket-Key");
        var accept = key is null ? null : Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        if (!request.IsWebSocketUpgrade || accept is null || headers.GetValueOrDefault("Sec-WebSocket-Accept") != accept
            || !string.Equals(headers.GetValueOrDefault("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.GetValueOrDefault("Connection", "").Split(',', StringSplitOptions.TrimEntries).Contains("Upgrade", StringComparer.OrdinalIgnoreCase))
            throw new IOException("Invalid render WebSocket upgrade.");
        if (headers.TryGetValue("Sec-WebSocket-Protocol", out var protocol)
            && !(request.Header("Sec-WebSocket-Protocol") ?? "").Split(',', StringSplitOptions.TrimEntries).Contains(protocol, StringComparer.Ordinal))
            throw new IOException("Invalid render WebSocket protocol.");
    }

    /// <summary>
    /// The upstream's bytes in the order they arrive. The header and chunk lines are taken byte by byte from a
    /// buffer, not from the socket, and a read never waits for more than what has already arrived.
    /// </summary>
    private sealed class ResponseReader(Stream stream) : IDisposable
    {
        // Holds a usual stream message, so it leaves in one write.
        private readonly byte[] _bytes = ArrayPool<byte>.Shared.Rent(64 * 1024);
        private int _start;
        private int _end;

        /// <summary>The next bytes, at most <paramref name="limit"/>, valid until the next read. Empty at the end.</summary>
        internal async ValueTask<ReadOnlyMemory<byte>> NextAsync(long limit, CancellationToken token)
        {
            // A deadline or a gone viewer counts even while buffered bytes remain.
            token.ThrowIfCancellationRequested();
            if (_start == _end)
            {
                _start = _end = 0;
                _end = await stream.ReadAsync(_bytes, token).ConfigureAwait(false);
            }
            var length = (int)Math.Min(limit, _end - _start);
            _start += length;
            return _bytes.AsMemory(_start - length, length);
        }

        internal bool HasBytes => _start < _end;

        // Every read has completed by now: ForwardAsync awaits its tasks on every path.
        public void Dispose() => ArrayPool<byte>.Shared.Return(_bytes);
    }

    private static async Task<byte[]> ReadHeaderAsync(ResponseReader upstream, CancellationToken token, TimeSpan timeout)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        using var header = new MemoryStream();
        try
        {
            while (header.Length < CouchCoopHttpRequest.MaxHeaderBytes)
            {
                var next = await upstream.NextAsync(1, deadline.Token).ConfigureAwait(false);
                if (next.IsEmpty) throw new IOException("Render upstream closed during response.");
                header.WriteByte(next.Span[0]);
                var bytes = header.GetBuffer();
                var n = (int)header.Length;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n') return header.ToArray();
            }
            throw new IOException("Render response header is too large.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Render response timed out."); }
    }

    private static async Task CopyBodyAsync(ResponseReader upstream, Stream browser, Dictionary<string, string> headers, CancellationToken token)
    {
        if (headers.ContainsKey("Transfer-Encoding"))
        {
            var trailerBytes = 0;
            while (true)
            {
                var line = await ReadLineAsync(upstream, token).ConfigureAwait(false);
                if (!long.TryParse(line.Split(';')[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length) || length < 0)
                    throw new IOException("Invalid render chunk.");
                await WriteAsync(browser, Encoding.ASCII.GetBytes(line + "\r\n"), token).ConfigureAwait(false);
                if (length == 0)
                {
                    do
                    {
                        line = await ReadLineAsync(upstream, token).ConfigureAwait(false);
                        trailerBytes += line.Length + 2;
                        if (trailerBytes > CouchCoopHttpRequest.MaxHeaderBytes) throw new IOException("Render trailers too large.");
                        // Trailers cannot replace response policy or cache headers.
                    } while (line.Length != 0);
                    await WriteAsync(browser, "\r\n"u8.ToArray(), token).ConfigureAwait(false);
                    return;
                }
                await CopyLengthAsync(upstream, browser, length, token).ConfigureAwait(false);
                if (await ReadLineAsync(upstream, token).ConfigureAwait(false) != "") throw new IOException("Invalid render chunk terminator.");
                await WriteAsync(browser, "\r\n"u8.ToArray(), token).ConfigureAwait(false);
            }
        }
        else if (headers.TryGetValue("Content-Length", out var length))
            await CopyLengthAsync(upstream, browser, long.Parse(length, CultureInfo.InvariantCulture), token).ConfigureAwait(false);
        else await PumpAsync(upstream, browser, token).ConfigureAwait(false);
    }

    private static async Task<string> ReadLineAsync(ResponseReader upstream, CancellationToken token)
    {
        var bytes = new List<byte>();
        while (bytes.Count < 8192)
        {
            var next = await ReadAsync(upstream, 1, token).ConfigureAwait(false);
            if (next.IsEmpty) throw new IOException("Truncated render chunk.");
            bytes.Add(next.Span[0]);
            if (bytes.Count >= 2 && bytes[^2] == '\r' && bytes[^1] == '\n') return Encoding.ASCII.GetString(bytes.ToArray(), 0, bytes.Count - 2);
        }
        throw new IOException("Render chunk line too large.");
    }

    private static async Task CopyLengthAsync(ResponseReader source, Stream target, long length, CancellationToken token)
    {
        while (length > 0)
        {
            var bytes = await ReadAsync(source, length, token).ConfigureAwait(false);
            if (bytes.IsEmpty) throw new IOException("Truncated render body.");
            await WriteAsync(target, bytes, token).ConfigureAwait(false);
            length -= bytes.Length;
        }
    }

    private static async Task ObserveViewerAsync(Stream browser, Stream? upstream, CancellationToken token)
    {
        var bytes = new byte[16 * 1024];
        while (true)
        {
            var read = await browser.ReadAsync(bytes, token).ConfigureAwait(false);
            if (read == 0) return;
            if (upstream is not null) await WriteAsync(upstream, bytes.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(ResponseReader source, Stream target, CancellationToken token, bool idleDeadline = true)
    {
        ReadOnlyMemory<byte> bytes;
        while (!(bytes = idleDeadline ? await ReadAsync(source, long.MaxValue, token).ConfigureAwait(false)
                   : await source.NextAsync(long.MaxValue, token).ConfigureAwait(false)).IsEmpty)
            await WriteAsync(target, bytes, token).ConfigureAwait(false);
    }

    private static async ValueTask<ReadOnlyMemory<byte>> ReadAsync(ResponseReader upstream, long limit, CancellationToken token)
    {
        if (upstream.HasBytes) return await upstream.NextAsync(limit, token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ResponseTimeout);
        return await upstream.NextAsync(limit, deadline.Token).ConfigureAwait(false);
    }

    private static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
        await stream.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
    }

    private static bool IsConnectionEnd(Exception error)
        => error is IOException or OperationCanceledException or ObjectDisposedException;
}
