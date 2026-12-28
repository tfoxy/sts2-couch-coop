using System.Text.Json;

namespace CouchCoop.Mod.Connections;

/// <summary>The host library's verdict for this game and port. Only two verdicts identify a local block.</summary>
internal sealed record HostFirewallReading(string Verdict, bool Busy = false, string? Result = null)
{
    public bool Blocks => Verdict is "blocked" or "not_allowed";
    public bool CanFix => Blocks && !Busy;

    // Keep only report-safe text. The registry compares readings by value to refresh both kinds of row.
    private string? Explanation { get; init; }

    internal static HostFirewallReading FromState(JsonElement firewall, bool busy, string? account)
    {
        var verdict = firewall.GetProperty("verdict").GetString();
        if (verdict is not ("blocked" or "not_allowed" or "managed" or "allowed")) return new("unknown", busy);
        var explanation = verdict switch
        {
            "blocked" or "managed" when ReadList(firewall, "blocking") is { Count: > 0 } names =>
                BlockingRules(names, account ?? Environment.UserName),
            "not_allowed" when Profiles(firewall, "networks") is { Count: > 0 } networks &&
                               Profiles(firewall, "allowed") is { } allowed =>
                $"This PC is on a {string.Join(", ", networks)} network; the game is allowed on: "
                + (allowed.Count == 0 ? "none" : string.Join(", ", allowed)) + ".",
            "allowed" => "Windows Firewall is not the cause. Look at other security software, a guest Wi-Fi "
                + "or one that keeps devices apart, or a VPN on the phone.",
            _ => null,
        };
        return new(verdict, busy) { Explanation = explanation };
    }

    // Missing or unreadable lists give no evidence. Only an explicit empty allow list means "none".
    private static List<string>? ReadList(JsonElement firewall, string key)
    {
        if (!firewall.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() > 4) return null;
        var values = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            string? value;
            try { value = item.GetString(); }
            catch (InvalidOperationException) { return null; } // Unpaired surrogate in an escaped string.
            if (value is null) return null;
            if (key == "blocking")
            {
                value = new string(value.ReplaceLineEndings(" ").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
                if (value.Length == 0) continue;
            }
            values.Add(value);
        }
        return values;
    }

    private static List<string>? Profiles(JsonElement firewall, string key)
    {
        var profiles = ReadList(firewall, key);
        return profiles is not null && profiles.All(profile => profile is "domain" or "private" or "public") &&
            profiles.Distinct().Count() == profiles.Count ? profiles : null;
    }

    private static string BlockingRules(List<string> names, string account)
    {
        const string hidden = "a rule with a private name";
        string Describe(string name)
        {
            if (name.Contains('\\') || name.Contains('/') ||
                account.Length > 0 && name.Contains(account, StringComparison.OrdinalIgnoreCase)) return hidden;
            // The report sanitizes the whole detail. A match can include the closing quote and punctuation.
            var quoted = $"\"{name}\"";
            var ending = quoted + ".";
            return ConnectionReportFormatter.Sanitize(ending) == ending ? quoted : hidden;
        }

        if (names.Count > 1) return $"Blocked by the rules {string.Join(", ", names.Select(Describe))}.";
        var rule = Describe(names[0]);
        return rule == hidden ? $"Blocked by {hidden}." : $"Blocked by the rule {rule}.";
    }

    public ConnectionIssue Apply(ConnectionIssue issue)
    {
        if (issue.DeviceAddress is null && issue.Code != HostReachabilityWatch.IssueCode) return issue;

        var detail = $"Windows Firewall: {Verdict}.";
        if (Explanation is not null) detail += $" {Explanation}";
        if (Result is not null) detail += $"\nFirewall change: {Result}.";
        var action = Result == "done" && !Blocks
            ? "The firewall now lets Slay the Spire 2 through. Try again on the device."
            : issue.Action;
        if (issue.DeviceAddress is { } address)
        {
            // Keep the device's own code in the report even when the reading changes the advice.
            return issue with
            {
                Firewall = this,
                Summary = Blocks ? DeviceTrouble.FirewallSummary(address, true) : issue.Summary,
                Action = Blocks ? DeviceTrouble.FirewallAction : action,
                Detail = detail,
            };
        }

        return issue with
        {
            Firewall = this,
            Code = Blocks ? HostReachabilityWatch.FirewallIssueCode : issue.Code,
            Summary = Blocks ? "This PC's firewall is blocking players from connecting." : issue.Summary,
            Action = Blocks ? "Allow Slay the Spire 2 through this PC's firewall, then try connecting again." : action,
            Detail = $"{issue.Detail} {detail}",
        };
    }
}
