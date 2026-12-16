using System.Text.Json;
using CouchCoop.Mod.Protocol;

namespace CouchCoop.Mod.Tests;

internal static class HandTargetEnvelopeTests
{
    internal static void Run()
    {
        const string maxId = "18446744073709551615";
        var snapshot = new BrowserHandTargetsEnvelope([new(maxId, true), new("42", false)]);
        var json = BrowserJson.Serialize(snapshot);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var holders = root.GetProperty("holders");
        if (root.EnumerateObject().Count() != 2 || root.GetProperty("type").GetString() != "hand-targets"
            || holders.GetArrayLength() != 2 || holders[0].GetProperty("instanceId").GetString() != maxId
            || !holders[0].GetProperty("single").GetBoolean() || holders[1].GetProperty("single").GetBoolean()
            || BrowserJson.Deserialize<BrowserHandTargetsEnvelope>(json) is not { } decoded
            || !snapshot.Holders.SequenceEqual(decoded.Holders))
        {
            throw new InvalidOperationException($"Unexpected hand-targets JSON: {json}");
        }
        Console.WriteLine("hand targets envelope: 1 passed");
    }
}
