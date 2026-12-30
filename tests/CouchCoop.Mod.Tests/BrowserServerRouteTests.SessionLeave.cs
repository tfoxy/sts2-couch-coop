using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // A viewer that leaves while the seat's answer is still being sent is closed in order, and one that is refused
    // still reads why.
    internal static async Task RunSessionLeaveAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var failures = new List<string>();
        var previousOrigin = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        try
        {
            using (var ownershipDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                await QueuedSessionInputLeaveAsync(ownershipDeadline.Token);
            await SessionLeaveAsync(token, failures);
            var priorSharing = SessionRenderer.SharingEnabled;
            var priorProfile = Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_B");
            try
            {
                SessionRenderer.SharingEnabled = true;
                Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", null);
                using var sharedDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SessionSeatsAsync(sharedDeadline.Token, profile: true, sharedReturns: true);
                Console.WriteLine("session leave: shared seat returns passed");
            }
            finally
            {
                SessionRenderer.SharingEnabled = priorSharing;
                Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", priorProfile);
            }
        }
        finally { Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, previousOrigin); }
        Expect(failures.Count == 0, string.Join("; ", failures));
    }

    private static Task SessionLeaveAsync(CancellationToken token, List<string> failures)
        => WithSessionServerAsync(new SessionHost(), async (_, _, _) =>
        {
            foreach (var (last, expected) in new[]
            {
                ("""{"type":"leave","viewGeneration":1}""", "closed"),
                ("""{"type":"nonsense","viewGeneration":1}""", "denied"),
            })
            {
                using var root = new TempStaticRoot();
                var renderer = new SessionHost();
                await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                    isHeadlessClient: true, rendererSwapHost: renderer);
                await seat.StartAsync();
                var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
                var credential = new string('b', 64);
                await using var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);
                using var link = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token);
                Task Send(string text) => link.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(),
                    WebSocketMessageType.Text, true, token).AsTask();
                async Task NextSettings()
                {
                    while ((await SessionWire.ReadAsync(link, token))!.Value.GetProperty("type").GetString() != "settings") { }
                }
                await Send(SessionJoinText);
                await NextSettings();
                // Unread answers fill the pipe until the seat's send of the next one has to wait.
                for (var asked = 1; asked < 20000; asked++)
                {
                    await Send("""{"type":"settings","viewGeneration":1,"values":{"refreshRate":30}}""");
                    var waited = Stopwatch.StartNew();
                    while (renderer.Applied.Count < asked && waited.ElapsedMilliseconds < 1000) await Task.Delay(1, token);
                    if (renderer.Applied.Count < asked) break;
                }
                await Send(last);
                await Task.Delay(300, token);
                var seen = new List<string>();
                try
                {
                    while (await SessionWire.ReadAsync(link, token) is { } record)
                    {
                        if (record.GetProperty("type").GetString() == "settings") continue;
                        seen.Add(record.GetProperty("type").GetString()!);
                        if (seen[^1] == "denied")
                        {
                            Expect(record.GetProperty("text").GetString() is { Length: > 0 }, "a denial says why");
                            await link.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                        }
                    }
                    if (!seen.Contains("denied")) seen.Add("closed");
                }
                // A denial may end without a close: the seat does not wait for the viewer's.
                catch (WebSocketException) when (seen.Contains("denied")) { }
                catch (WebSocketException error) { seen.Add($"broken ({error.Message})"); }
                var got = string.Join(", ", seen);
                Console.WriteLine($"session leave: after {last} the viewer saw: {got}");
                if (got != expected) failures.Add($"after {last}: {got}, expected {expected}");
            }
        });
}
