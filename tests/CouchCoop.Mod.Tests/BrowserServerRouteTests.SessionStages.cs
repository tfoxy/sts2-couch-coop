using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;

internal sealed partial class BrowserServerRouteTests
{
    // The progress records as a viewer receives them: the host's first one, its ticker's, and the one the seat
    // sends that the host passes on. The second viewer joins a seat whose game already runs.
    private static async Task RelayedSessionStagesAsync(CancellationToken token, Action<bool, string> check)
    {
        using var direct = new EnvScope(StreamingSeatDescriptor.DirectEnvironmentVariable, null);
        var variables = WebTransportCaptureVariables.Append(SessionWebTransport.EnvironmentVariable).ToArray();
        var prior = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            await WithWebTransportRigAsync("off", token, async rig =>
            {
                // Every viewer stays until the end, so the seat the first one started is still running.
                var viewers = new List<(ClientWebSocket Socket, Task Done)>();
                async Task<List<string>> Join(string join)
                {
                    var records = new List<string>();
                    var link = await rig.JoinAsync(join, token, readDescriptor: async socket =>
                    {
                        while (await SessionWire.ReadAsync(socket, token) is { } record)
                        {
                            var type = record.GetProperty("type").GetString();
                            if (type == "progress") records.Add(record.GetRawText());
                            else if (type == "stream") return record.GetProperty("descriptor");
                            else if (type == "denied") throw new InvalidOperationException(record.GetRawText());
                        }
                        throw new InvalidOperationException("Seat closed before the stream.");
                    });
                    viewers.Add((link.Socket, link.Done));
                    return records;
                }

                static string Record(SessionLanguage language, string key, string? stage)
                    => "{\"type\":\"progress\",\"viewGeneration\":1,\"text\":"
                        + JsonSerializer.Serialize(language.Text(key), BrowserJson.Options)
                        + (stage is null ? "}" : ",\"stage\":\"" + stage + "\"}");

                var german = SessionLanguage.Select("de");
                var english = SessionLanguage.Select(null);
                string[] order = ["seat", "starting", "joining", "picture"];
                foreach (var seat in new[] { "a starting seat", "a running seat" })
                {
                    var records = await Join(LanguageJoin(ProfileJoinText, "de"));
                    var stages = records.Select(record => Array.IndexOf(order,
                        JsonDocument.Parse(record).RootElement.GetProperty("stage").GetString())).ToArray();
                    check(records[0] == Record(german, "progress_start", "seat")
                        && records.Contains(Record(german, "progress_choosing", "seat")),
                        $"{seat}: the host names the seat step ({string.Join(" ", records)})");
                    check(records[^1] == Record(german, "progress_start", "picture"),
                        $"{seat}: the seat's own record is about the picture ({records[^1]})");
                    check(stages.All(stage => stage >= 0) && stages.SequenceEqual(stages.Order()),
                        $"{seat}: the steps never go back ({string.Join(" ", records)})");
                }

                var plain = await Join(ProfileJoinText);
                var allowed = new[] { "progress_start", "progress_choosing", "progress_initializing", "progress_joining" }
                    .Select(key => Record(english, key, null)).ToHashSet();
                check(plain.All(allowed.Contains) && plain.Count(record => record == Record(english, "progress_start", null)) == 2
                    && plain.Contains(Record(english, "progress_choosing", null)),
                    $"without a minor every record is unchanged ({string.Join(" ", plain)})");
                check(rig.Launches.Count == 1, "the later viewers joined the running seat");
                foreach (var (socket, done) in viewers)
                {
                    using (socket) await rig.LeaveAsync(socket, done, token);
                }
            }, FreePort(), hostPort: 12345);
        }
        finally
        {
            for (var index = 0; index < variables.Length; index++)
                Environment.SetEnvironmentVariable(variables[index], prior[index]);
        }
    }
}
