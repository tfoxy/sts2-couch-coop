using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Localization;

namespace CouchCoop.Mod.HostUi;

/// <summary>The selected row keeps its answer even when the new reading removes the button.</summary>
internal sealed record FirewallAction(string Explanation, string? Button, bool Enabled)
{
    public static FirewallAction? For(HostFirewallReading? reading)
    {
        if (reading is null || (!reading.Blocks && reading.Result is null)) return null;

        var explanation = reading.Result is { } result ? Text(result) : "";
        if (reading is { Result: "not_fixed", Verdict: "blocked" }) explanation += "\n" + Text("rule");
        if (!reading.Blocks) return new(explanation, null, false);
        if (explanation.Length > 0) explanation += "\n\n";
        explanation += Text("ready");
        if (reading.Verdict == "blocked") explanation += "\n" + Text("unblock");
        return new(explanation, Text(reading.Busy ? "working" : "allow"), reading.CanFix);
    }

    private static string Text(string key) => CouchCoopLocalization.Resolve($"couchcoop_connection_firewall_{key}");
}
