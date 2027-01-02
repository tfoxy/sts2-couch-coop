using System.Net;
using System.Text;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal sealed partial class BrowserServerRouteTests
{
    // The profile is unchanged; the offer includes the optional stream identity feature.
    private const string PinnedProfileDigest = "d010b39eb18a9b95f842c68aaf17ef9eef503c9ae19c876128927f95858bee90";
    // HTTP, and HTTPS without the predictor, whose size and digest differ between builds.
    private const string PinnedOfferDigest = "60d3817ebe6e32f0e1487b0ac6508a4575083633145ee8b202844b4e9088b653";

    // One public artifact request from a viewer on the local network.
    private static async Task<byte[]> SessionArtifactAsync(CouchCoopBrowserServer server, string target, bool secure,
        CancellationToken token, string authority = "192.168.1.5:13337", IPAddress? localAddress = null)
    {
        var (status, body) = await SessionResponseAsync(server, target, secure, token, authority, localAddress);
        TestAssert.InvalidOperation.Expect(status == 200, "artifact served: " + target);
        return body;
    }

    private static async Task<(int Status, byte[] Body)> SessionResponseAsync(CouchCoopBrowserServer server, string target,
        bool secure, CancellationToken token, string authority = "192.168.1.5:13337", IPAddress? localAddress = null)
    {
        var request = $"GET {target} HTTP/1.1\r\nHost: {authority}\r\n\r\n";
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(request));
        stream.Position = 0;
        await server.ServeAsync(stream, secure, IPAddress.Parse("10.0.0.2"), token, bodyEndsAtEof: false, localAddress);
        // Latin-1 maps every byte to one character, so the body survives the round trip.
        var response = Encoding.Latin1.GetString(stream.ToArray().AsSpan(request.Length));
        TestAssert.InvalidOperation.Expect(response.StartsWith("HTTP/1.1 ", StringComparison.Ordinal), "HTTP/1.1: " + target);
        return (int.Parse(response.AsSpan("HTTP/1.1 ".Length, 3)),
            Encoding.Latin1.GetBytes(response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]));
    }

    private static async Task SessionPinsAsync(CancellationToken token, Action<bool, string> check)
    {
        const string offer = "/client/session/offer.json";
        const string profile = "/client/session/profile.json";
        string[] variables = ["COUCHCOOP_SESSION_A", "COUCHCOOP_SESSION_B", "COUCHCOOP_SETTINGS_ANCHOR"];
        var prior = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
            await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
            {
                Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", "0");
                var pinned = Array.Empty<byte>();
                foreach (var secure in new[] { false, true })
                {
                    var scheme = secure ? "HTTPS" : "HTTP";
                    var served = SessionProfile.Digest(await SessionArtifactAsync(server, profile, secure, token));
                    check(served == PinnedProfileDigest, $"{scheme} profile bytes are pinned, served {served}");
                    pinned = await SessionArtifactAsync(server, offer, secure, token);
                    served = SessionProfile.Digest(pinned);
                    check(served == PinnedOfferDigest, $"{scheme} offer bytes are pinned, served {served}");
                }

                Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", null);
                using var resource = typeof(SessionHandCapture).Assembly.GetManifestResourceStream("CouchCoop.Predictor");
                using var module = new MemoryStream();
                resource?.CopyTo(module);
                // The predictor adds one last layer to the pinned offer, describing the embedded module.
                var entry = resource is null ? "" : ",{\"layer\":\"A\",\"abi\":1,\"bytes\":" + module.Length
                    + ",\"sha256\":\"" + SessionProfile.Digest(module.ToArray()) + "\","
                    + "\"features\":[{\"id\":\"prediction\",\"label\":\"Local aiming and hand layout\"}],"
                    + "\"fallback\":\"Keep extra controls and immediate card movement\","
                    + "\"requires\":[\"profile\",\"movement\",\"prediction\"]}";
                var expected = Encoding.UTF8.GetString(pinned)[..^2] + entry + "]}";
                check(Encoding.UTF8.GetString(await SessionArtifactAsync(server, offer, true, token)) == expected,
                    "HTTPS offer differs only by the embedded predictor");
            });
        }
        finally
        {
            for (var i = 0; i < variables.Length; i++) Environment.SetEnvironmentVariable(variables[i], prior[i]);
        }
    }
}
