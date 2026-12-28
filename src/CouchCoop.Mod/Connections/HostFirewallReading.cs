namespace CouchCoop.Mod.Connections;

/// <summary>The host library's verdict for this game and port. Only two verdicts identify a local block.</summary>
internal sealed record HostFirewallReading(string Verdict, bool Busy = false, string? Result = null)
{
    public bool Blocks => Verdict is "blocked" or "not_allowed";
    public bool CanFix => Blocks && !Busy;

    public ConnectionIssue Apply(ConnectionIssue issue)
    {
        if (issue.DeviceAddress is null && issue.Code != HostReachabilityWatch.IssueCode) return issue;

        var detail = $"Windows Firewall: {Verdict}.";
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
