using System.Reflection;
using CouchCoop.Mod.Extensions;

namespace CouchCoop.Mod.Connections;

/// <summary>Process-owned status, independent of the dialog and hot-reloaded server generations.</summary>
public sealed class ConnectionRegistry
{
    public static ConnectionRegistry Shared { get; } = new(null, null, null, HostEvents.Shared);
    public static string? HostLogPath { get; set; }
    public static string? HostGameVersion { get; set; }
    public const int MaximumRetainedFailures = 128;
    public const int MaximumReportBytes = 64 * 1024;
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    // The pre-WebSocket half of the same story: HTTP requests that reached this host before (or instead of) a
    // socket. Folded into every report so "which step failed?" has an answer even when no row was ever opened.
    private readonly ConnectionArrivalLog _arrivals;
    private readonly Dictionary<Guid, Entry> _clients = [];
    private readonly Dictionary<Guid, Entry> _issues = [];
    private readonly Queue<Guid> _issueOrder = [];
    // The host library's trouble rows, by address. Never archived: each goes when the library drops it.
    private readonly Dictionary<string, Entry> _trouble = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissedTrouble = new(StringComparer.Ordinal);
    private HostFirewallReading? _firewall;
    private readonly HostEvents? _events;
    private long _revision;
    private int _overflow;

    public ConnectionRegistry(TimeProvider? time = null) : this(time, null) { }
    internal ConnectionRegistry(TimeProvider? time, Func<TimeSpan, CancellationToken, Task>? delay,
        ConnectionArrivalLog? arrivals = null, HostEvents? events = null)
    {
        _events = events;
        _time = time ?? TimeProvider.System;
        _delay = delay ?? ((duration, cancellationToken) => Task.Delay(duration, _time, cancellationToken));
        _arrivals = arrivals ?? ConnectionArrivalLog.Shared;
    }

    public ConnectionRegistrySnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            var shown = new HashSet<Guid>(_clients.Values.Where(e => e.IssueId is not null).Select(e => e.IssueId!.Value));
            var rows = _clients.Values.OrderBy(e => e.StartedAtUtc)
                .Concat(_trouble.Values.OrderBy(e => e.StartedAtUtc))
                .Concat(_issues.Where(pair => !shown.Contains(pair.Key)).Select(pair => pair.Value).OrderByDescending(e => e.StartedAtUtc))
                .Select(e => Row(e, now)).ToArray();
            return new(_revision, rows, _overflow);
        }
    }

    /// <summary>
    /// Makes the trouble rows those of the library's state, one per address. A dismissed address stays hidden
    /// until a state no longer lists it.
    /// </summary>
    public void SetDeviceTrouble(IReadOnlyList<DeviceTrouble> devices)
        => SetDeviceTrouble(devices, null);

    // A change affects the reading for every row, but its answer belongs to just the row that asked.
    private Entry? FirewallRow(Guid id) =>
        _issues.TryGetValue(id, out var host) && host.Issue?.Code == HostReachabilityWatch.IssueCode
            ? host : _trouble.Values.FirstOrDefault(row => row.Id == id);

    internal bool TryBeginFirewallFix(Guid id, string verdict)
    {
        using (new Mutation(this))
        {
            if (_firewall is not { CanFix: true } || _firewall.Verdict != verdict || FirewallRow(id) is not { } row)
                return false;
            _firewall = _firewall with { Busy = true };
            row.FirewallResult = null;
            Changed();
            return true;
        }
    }

    internal void FirewallFixFailed(Guid requester)
    {
        using (new Mutation(this))
        {
            if (_firewall is null) return;
            _firewall = _firewall with { Busy = false };
            if (FirewallRow(requester) is { } row) row.FirewallResult = "unknown";
            Changed();
        }
    }

    internal void ClearFirewallResults()
    {
        using (new Mutation(this))
        {
            if (ClearFirewallResultsLocked()) Changed();
        }
    }

    private bool ClearFirewallResultsLocked()
    {
        var changed = false;
        foreach (var row in _issues.Values.Concat(_trouble.Values))
        {
            if (row.FirewallResult is null) continue;
            row.FirewallResult = null;
            changed = true;
        }
        return changed;
    }

    internal void SetDeviceTrouble(IReadOnlyList<DeviceTrouble> devices, HostFirewallReading? firewall,
        Guid? requester = null, string? result = null)
    {
        using (new Mutation(this))
        {
            var listed = devices.Select(device => device.Address).ToHashSet(StringComparer.Ordinal);
            _dismissedTrouble.IntersectWith(listed);
            var changed = _firewall != firewall;
            _firewall = firewall;
            if (requester is not null && firewall is { Blocks: false })
            {
                // A completed change supersedes earlier failures, even if the requesting row has gone.
                ClearFirewallResultsLocked();
                changed = true;
            }
            if (requester is { } requestedId && FirewallRow(requestedId) is { } row)
            {
                row.FirewallResult = result;
                changed = true;
            }
            foreach (var gone in _trouble.Keys.Where(address => !listed.Contains(address)).ToArray())
                changed |= _trouble.Remove(gone);
            foreach (var device in devices)
            {
                if (_dismissedTrouble.Contains(device.Address)) continue;
                if (_trouble.TryGetValue(device.Address, out var entry) && entry.Issue?.Code == device.Code) continue;
                var now = _time.GetUtcNow();
                if (entry is null)
                {
                    var id = Guid.NewGuid();
                    entry = new Entry(id, id, now, _time.GetTimestamp())
                    {
                        DeviceLabel = device.Address, Stage = ConnectionStage.Failed, FailedStage = ConnectionStage.Connecting,
                    };
                    _trouble.Add(device.Address, entry);
                }

                entry.Issue = new ConnectionIssue(device.Code, device.Summary, device.Action, null,
                    Timing: new(ConnectionStage.Connecting, 0, 0, now), DeviceAddress: device.Address);
                changed = true;
            }

            if (changed) Changed();
        }
    }

    /// <summary>
    /// The trouble rows end with the announcing. A dismissal stands: the library keeps its rows for the next.
    /// </summary>
    public void EndDeviceTrouble()
    {
        using (new Mutation(this))
        {
            if (_trouble.Count == 0 && _firewall is null) return;
            _firewall = null;
            foreach (var issue in _issues.Values) issue.FirewallResult = null;
            _trouble.Clear();
            Changed();
        }
    }

    public void Connected(Guid id, string? deviceLabel)
    {
        using (new Mutation(this))
        {
            if (_clients.ContainsKey(id)) return;
            ConnectedLocked(id, deviceLabel, null);
        }
    }

    public void ConnectedFromUserAgent(Guid id, string? userAgent, ConnectionArrivalLog? arrivals = null)
    {
        using (new Mutation(this))
        {
            if (_clients.ContainsKey(id)) return;
            var label = (arrivals ?? _arrivals).DeviceLabels.Resolve(userAgent, LabelReady, out var pending, out var kind);
            ConnectedLocked(id, label, pending, kind);
        }
    }

    private void ConnectedLocked(Guid id, string? label, ConnectionDeviceLabelLookup.PendingLabel? pending,
        ConnectionDeviceKind kind = ConnectionDeviceKind.Unknown)
    {
        var entry = new Entry(id, id, _time.GetUtcNow(), _time.GetTimestamp())
        {
            DeviceLabel = Clean(label, 256), DeviceKind = kind, PendingLabel = pending, IsLive = true,
            LogSource = ConnectionAttemptLogs.CaptureStart(HostLogPath, null)
        };
        _clients.Add(id, entry);
        Trace(entry, "WebSocket connected");
        Changed();
    }

    private void LabelReady(ConnectionDeviceLabelLookup.PendingLabel pending, string? label)
    {
        using (new Mutation(this))
        {
            var changed = false;
            var clean = Clean(label, 256);
            // An attempt may already have been archived or retried. Update every retained copy of the
            // lookup identity, including failed rows, without modifying any of its connection state.
            foreach (var entry in _clients.Values.Concat(_issues.Values))
            {
                if (entry.PendingLabel != pending) continue;
                entry.PendingLabel = null;
                if (entry.DeviceLabel is not null || (clean is null && pending.Kind == ConnectionDeviceKind.Unknown)) continue;
                entry.DeviceKind = pending.Kind;
                entry.DeviceLabel = clean;
                changed = true;
            }
            if (changed) Changed();
        }
    }

    public void SetDisplayName(Guid id, string? name) => Update(id, e => e.DisplayName = Clean(name, 256));

    public string BeginAttempt(Guid id, ConnectionStage stage = ConnectionStage.Choosing)
    {
        using (new Mutation(this))
        {
            if (!_clients.TryGetValue(id, out var entry)) return string.Empty;
            AttemptEnded(entry);
            EndWaitingIssue(entry, ConnectionIssueOutcome.Ended);
            ArchiveCurrent(entry);
            entry.AttemptId = Guid.NewGuid().ToString("N");
            entry.Issue = null;
            entry.IssueId = null;
            entry.ProcessId = null; entry.ProcessGeneration = null; entry.DetailsExpired = false;
            entry.RequiresChild = true;
            entry.Member = entry.ChildBrowser = entry.FramePresented = false;
            entry.StepTotal = 6;
            entry.Stage = stage;
            entry.StageStartedTicks = _time.GetTimestamp();
            entry.StartedAtUtc = _time.GetUtcNow();
            entry.StartedTicks = entry.StageStartedTicks;
            entry.Timeline.Clear();
            entry.Facts.Clear();
            entry.Logs.Clear();
            entry.LogSource = ConnectionAttemptLogs.CaptureStart(HostLogPath, null);
            entry.SlowNotice = false;
            entry.TransportClosing = entry.InferredTransportIssue = false;
            entry.ChildBrowserMissingTicks = null;
            entry.ChildBrowserEverSeen = false;
            entry.SeatConditionCode = null;
            Trace(entry, "Attempt started");
            Changed();
            return entry.AttemptId;
        }
    }

    public void BindProcess(Guid id, int? processId, long generation)
        => Update(id, e => { e.ProcessId = processId; e.ProcessGeneration = generation; });

    public void BindLogs(Guid id, ConnectionAttemptLogs? logs) => Update(id, e => e.LogSource = logs);

    public void ConfigureView(Guid id, bool requiresChild, bool reused = false)
        => Update(id, e => { e.RequiresChild = requiresChild; e.StepTotal = requiresChild && !reused ? 6 : 4; e.Member = !requiresChild; e.ChildBrowser = !requiresChild; });

    public void Advance(Guid id, ConnectionStage stage, string? detail = null)
    {
        using (new Mutation(this))
        {
            if (!_clients.TryGetValue(id, out var entry) || entry.Stage == ConnectionStage.Failed) return;
            if (stage < entry.Stage || stage == ConnectionStage.Failed) return;
            if (entry.StepTotal == 4 && stage is ConnectionStage.Initializing or ConnectionStage.Joining) return;
            if (stage == entry.Stage && string.IsNullOrWhiteSpace(detail)) return;
            SetStage(entry, stage);
            if (!string.IsNullOrWhiteSpace(detail)) Trace(entry, Clean(detail, 2048)!);
            CompleteIfReady(entry);
            Changed();
        }
    }

    public void SetReadiness(Guid id, bool member, bool childBrowser)
    {
        using (new Mutation(this))
        {
            if (!_clients.TryGetValue(id, out var entry)) return;
            if (childBrowser)
            {
                entry.ChildBrowserMissingTicks = null;
                entry.ChildBrowserEverSeen = true;
            }
            if (entry.Stage == ConnectionStage.Complete && entry.RequiresChild && !childBrowser && !entry.TransportClosing
                && entry.ChildBrowserEverSeen)
            {
                // A tab owns two sockets, which can close in either order. Give its original socket time
                // to deliver a clean close before inferring a failure from the child's browser count.
                //
                // AND ONLY FOR A TAB THAT ACTUALLY HAD A VIEW. `ChildBrowser` is current state, so without the
                // ever-seen latch this arm fires identically for a viewer who NEVER arrived at the seat — which
                // is the blocked-path shape, not transport loss. Observed: a phone redirected to a
                // seat it could not reach was reported to the host as "reload the browser and select the same
                // player", advice for a problem it did not have, while the phone itself was correctly told its
                // network path was blocked. A viewer who never attached falls through to ReportSeatCondition,
                // which carries the cause the seat monitor actually observed.
                entry.ChildBrowserMissingTicks ??= _time.GetTimestamp();
                if (Elapsed(entry.ChildBrowserMissingTicks.Value) >= 2_000)
                    FailLocked(entry, new("browser-transport-lost", "The browser disconnected from its game view.",
                        "Reload this browser tab and select the same player to reconnect.", "The child game reported no connected browser."), inferredTransport: true);
            }
            if (entry.Member == member && entry.ChildBrowser == childBrowser) return;
            entry.Member = member;
            entry.ChildBrowser = childBrowser;
            CompleteIfReady(entry);
            Changed();
        }
    }

    public bool Presented(Guid id, string? attemptId)
    {
        using (new Mutation(this))
        {
            if (!TryAttempt(id, attemptId, out var entry) || entry.Stage != ConnectionStage.LoadingView) return false;
            entry.FramePresented = true;
            Trace(entry, "Browser rendered the first game frame");
            CompleteIfReady(entry);
            Changed();
            return true;
        }
    }

    public bool ClientViewError(Guid id, string? attemptId, string? code, string? detail)
    {
        using (new Mutation(this))
        {
            if (!TryAttempt(id, attemptId, out var entry) || entry.Stage is not (ConnectionStage.LoadingView or ConnectionStage.Complete)) return false;
            if (code == "browser-transport-lost")
            {
                // THE SAME DISTINCTION AS THE INFERENCE IN SetReadiness, and this is the arm that actually fires
                // in the blocked-path shape. The browser reports a lost game view the moment its seat socket
                // reaches `disconnected` — which a socket that NEVER OPENED does too, so a viewer that could not
                // reach its seat at all reports itself as a closed tab. Observed: that is where the
                // host panel's "reload the browser and select the same player" came from while the phone in the
                // player's hand was correctly being told its network path was blocked.
                //
                // If the seat never saw a browser attach, there was no view to lose. The report is kept on the
                // timeline as evidence and the row is left to the seat monitor's verdict, which is the surface
                // that can actually name the cause. `RequiresChild` is false for a direct view, whose own socket
                // IS the view — that case keeps today's behaviour exactly.
                if (entry.RequiresChild && !entry.ChildBrowserEverSeen)
                {
                    Trace(entry, "Browser reported a lost game view before any browser reached this player's game: "
                        + (Clean(detail, 512) ?? "no detail was supplied"));
                    Changed();
                    return true;
                }
                FailLocked(entry, new("browser-transport-lost", "The browser disconnected from its game view.",
                    "Reload the browser and select the same player to reconnect.", Clean(detail, 4096)));
                return true;
            }
            FailLocked(entry, new("browser-render-failed", "The browser could not display the game view.",
                "Reload this browser tab. If it fails again, copy this report.", Clean(detail, 4096)));
            return true;
        }
    }

    public void Fail(Guid id, string code, string summary, string action, string? detail = null)
    {
        using (new Mutation(this))
        {
            if (_clients.TryGetValue(id, out var entry))
                FailLocked(entry, new(Clean(code, 96) ?? "connection-failed", Clean(summary, 1024) ?? "Connection failed.",
                    Clean(action, 1024) ?? "Copy this report.", Clean(detail, 8192)));
        }
    }

    /// <summary>
    /// Raise a synthetic "Host service" row — a problem with THIS host rather than with any one client, so it
    /// appears in the panel with no connection attempt behind it. Deduplicated by <paramref name="code"/>: the
    /// first report wins and later ones return its id without adding a second row.
    /// </summary>
    /// <param name="isWarning">
    /// <see langword="true"/> for a degraded-but-working condition. Those must not read as a stopped session:
    /// the row is recorded with the <see cref="ConnectionIssueOutcome.Degraded"/> outcome and the entry is NOT
    /// moved to <see cref="ConnectionStage.Failed"/>, so the panel paints it as a warning rather than a failure.
    /// </param>
    public Guid ReportHostIssue(string code, string summary, string action, string? detail = null, bool isWarning = false)
    {
        using (new Mutation(this))
        {
            // Match on the CLEANED code, which is the one a row ends up carrying — otherwise a caller whose code
            // arrives padded or over-length creates a second row that looks identical to the first.
            var cleanCode = Clean(code, 96) ?? "host-service-failed";
            if (_issues.Values.FirstOrDefault(e => e.DeviceLabel == "Host service" && e.Issue?.Code == cleanCode) is { } existing) return existing.Id;
            var id = Guid.NewGuid();
            var entry = new Entry(id, id, _time.GetUtcNow(), _time.GetTimestamp()) { DeviceLabel = "Host service", LogSource = ConnectionAttemptLogs.CaptureAvailable(HostLogPath, null) };
            var issue = new ConnectionIssue(cleanCode, summary, action, Clean(detail, 8192), IsWarning: isWarning);
            if (!isWarning)
            {
                FailLocked(entry, issue);
                return entry.IssueId!.Value;
            }

            entry.Issue = TimedIssue(entry, issue, ConnectionIssueOutcome.Degraded);
            SaveIssue(entry);
            Changed();
            return entry.IssueId!.Value;
        }
    }

    /// <summary>
    /// Put the seat monitor's readiness verdict on this client's own row, as a WARNING, or take it back off
    /// again when <paramref name="issue"/> is <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TWO SURFACES, ONE DECISION. The four-cause verdict reached the viewer (the seat-notice channel) and the
    /// host's copyable report (a recorded diagnostic), but never the host panel's row, which went on inferring a
    /// cause of its own from the child browser count. So the host and the phone named different causes for the
    /// same seat, and the host's was the wrong one. This is called from the same tick, and from the same
    /// decision, that feeds the viewer's notice — so both surfaces say the same thing at the same moment, and
    /// the network-path settling delay covers them together instead of only the phone.
    /// </para>
    /// <para>
    /// A WARNING, NEVER A FAILURE. The join completed and the seat process is alive and serving; only the last
    /// hop is broken. <see cref="FailLocked"/> would move a running session's row to
    /// <see cref="ConnectionStage.Failed"/> and stop it reading as live, so this takes the same route
    /// <see cref="ReportHostIssue"/> takes for a degraded host condition: <see cref="TimedIssue"/> with
    /// <see cref="ConnectionIssueOutcome.Degraded"/> plus <see cref="SaveIssue"/>, no stage change.
    /// </para>
    /// <para>
    /// DEDUPLICATED BY CODE, because the caller is a 250 ms monitor loop: re-recording the same cause would bump
    /// the revision — and repaint the panel — four times a second for as long as the condition lasts. It also
    /// never overwrites a recorded FAILURE (a failed row has the more specific word already), and a withdrawal
    /// only ever retracts the warning this entry point itself raised.
    /// </para>
    /// </remarks>
    public void ReportSeatCondition(Guid id, ConnectionIssue? issue)
    {
        using (new Mutation(this))
        {
            if (!_clients.TryGetValue(id, out var entry)) return;
            if (issue is null)
            {
                if (entry.SeatConditionCode is not { } raised) return;
                entry.SeatConditionCode = null;
                // The cause stopped holding, so the accusation comes off the screen — but only if it is still
                // the thing on the screen. Anything recorded over it since (a failure, a later warning) is a
                // more recent verdict about this row and is not ours to retract.
                if (entry.Issue?.Code != raised || entry.Issue.Outcome != ConnectionIssueOutcome.Degraded) return;
                if (entry.IssueId is { } withdrawn) _issues.Remove(withdrawn);
                entry.Issue = null;
                entry.IssueId = null;
                Trace(entry, $"Seat condition cleared: {raised}");
                Changed();
                return;
            }

            if (entry.Stage == ConnectionStage.Failed) return;
            var code = Clean(issue.Code, 96) ?? "seat-condition";
            if (entry.SeatConditionCode == code && entry.Issue?.Code == code) return;
            entry.SeatConditionCode = code;
            entry.Issue = TimedIssue(entry, issue with
            {
                Code = code,
                Summary = Clean(issue.Summary, 1024) ?? "This player's game is not serving their browser.",
                Action = Clean(issue.Action, 1024) ?? "Copy this report.",
                Detail = Clean(issue.Detail, 8192),
                IsWarning = true,
            }, ConnectionIssueOutcome.Degraded);
            SaveIssue(entry);
            Trace(entry, $"Seat condition: {code}");
            Changed();
        }
    }

    public void NoticeSlowView(Guid id)
    {
        using (new Mutation(this))
        {
            if (!_clients.TryGetValue(id, out var entry) || entry.Stage != ConnectionStage.LoadingView || entry.SlowNotice) return;
            if (Elapsed(entry.StageStartedTicks) < 30_000) return;
            entry.SlowNotice = true;
            Trace(entry, $"{entry.Stage}: {Elapsed(entry.StageStartedTicks)} ms");
            entry.Issue = TimedIssue(entry, new("browser-view-slow", "Still waiting for the browser to display the game.",
                "Keep the browser tab open. Reload it if loading does not finish.", null, IsWarning: true), ConnectionIssueOutcome.Waiting);
            SaveIssue(entry);
            Changed();
        }
    }

    /// <summary>Records a slow-view warning when this attempt has actually spent 30 seconds loading.</summary>
    public async Task NoticeSlowViewWhenDueAsync(Guid id, string? attemptId, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan remaining;
            using (new Mutation(this))
            {
                if (!TryAttempt(id, attemptId, out var entry) || entry.Stage != ConnectionStage.LoadingView || entry.SlowNotice)
                    return;
                remaining = TimeSpan.FromMilliseconds(Math.Max(0, 30_000 - Elapsed(entry.StageStartedTicks)));
                if (remaining == TimeSpan.Zero)
                {
                    // Keep recording atomic with the attempt check: a retry may reuse this client ID.
                    NoticeSlowView(id);
                    return;
                }
            }
            try
            {
                await _delay(remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public void Disconnected(Guid id)
    {
        using (new Mutation(this))
        {
            if (!_clients.Remove(id, out var entry)) return;
            entry.IsLive = false;
            AttemptEnded(entry);
            EndWaitingIssue(entry, ConnectionIssueOutcome.Ended);
            ArchiveCurrent(entry);
            Changed();
        }
    }

    public void TransportClosing(Guid id)
    {
        using (new Mutation(this))
        {
            if (!_clients.TryGetValue(id, out var entry)) return;
            entry.TransportClosing = true;
            entry.ChildBrowserMissingTicks = null;
            // A confirmed clean close supersedes only this inference. Explicit browser, native and
            // process failures still retain their reports, even when cleanup closes the socket normally.
            if (!entry.InferredTransportIssue) return;
            if (entry.IssueId is { } issueId) _issues.Remove(issueId);
            entry.Issue = null;
            entry.IssueId = null;
            entry.InferredTransportIssue = false;
            SetStage(entry, entry.FailedStage);
            Changed();
        }
    }

    // An authenticated completion explains terminal transport symptoms, including reports archived
    // when the browser closed first. Match the whole attempt identity so older failures survive.
    internal void RunFinished(Guid id, string? attemptId, long generation)
    {
        if (string.IsNullOrEmpty(attemptId)) return;
        using (new Mutation(this))
        {
            bool Matches(Entry entry) => entry.ClientId == id && entry.AttemptId == attemptId
                && entry.ProcessGeneration == generation;
            var removed = false;
            foreach (var (issueId, issue) in _issues.Where(pair => Matches(pair.Value)
                         && IsRunExitSymptom(pair.Value)).ToArray())
                removed |= _issues.Remove(issueId);

            if (_clients.TryGetValue(id, out var entry) && Matches(entry))
            {
                if (IsRunExitSymptom(entry))
                {
                    entry.Issue = null;
                    entry.IssueId = null;
                }
                EndWaitingIssue(entry, ConnectionIssueOutcome.Ended);
                ArchiveCurrent(entry);
                ResetHostingEntry(entry);
                Changed();
            }
            else if (removed) Changed();
        }
    }

    private static bool IsRunExitSymptom(Entry entry)
        => entry.InferredTransportIssue
            || entry.Issue?.Code is "browser-transport-lost" or "native-disconnected" or "process-exited";

    public bool Dismiss(Guid id)
    {
        using (new Mutation(this))
        {
            if (_clients.TryGetValue(id, out var entry))
            {
                if (entry.IssueId is Guid issueId) _issues.Remove(issueId);
                entry.Issue = null;
                entry.IssueId = null;
                entry.InferredTransportIssue = false;
                entry.SeatConditionCode = null;
                if (entry.Stage == ConnectionStage.Failed) SetStage(entry, ConnectionStage.Choosing);
                Changed();
                return true;
            }
            if (_trouble.FirstOrDefault(pair => pair.Value.Id == id) is { Key: { } address })
            {
                _trouble.Remove(address);
                _dismissedTrouble.Add(address);
                Changed();
                return true;
            }
            if (!_issues.Remove(id)) return false;
            Changed();
            return true;
        }
    }

    /// <summary>
    /// Hosting stopped — the host went back to the main menu. Resets every LIVE connection to a fresh
    /// pre-attempt state, because nothing they describe exists any more.
    /// </summary>
    /// <remarks>
    /// <b>The retained failure reports deliberately SURVIVE this.</b> They used to be cleared here with
    /// everything else, and that quietly destroyed the only copy of the evidence at the exact moment a player
    /// goes looking for it: the natural response to "my phone dropped out" is to back out to the menu and try
    /// again, which is precisely what calls this. The report exists to be read AFTER the attempt it describes,
    /// so expiring it when the session ends defeats the feature — a viewer whose browser was killed could not
    /// Copy the evidence that says why.
    /// <para>
    /// Keeping them costs no new bookkeeping: an archived issue is an independent snapshot (see
    /// <c>ArchiveCurrent</c> / <c>CopyForIssue</c>), <c>Snapshot</c> already renders one as a standalone row
    /// once no live client points at it, and the set is already bounded by <c>MaximumRetainedFailures</c> with
    /// its own overflow counter. Clearing the live entries' <c>IssueId</c> below is what converts each one from
    /// "this connection's current problem" into that standalone history row.
    /// </para>
    /// Found the hard way: a reproduced iPhone failure was diagnosed, the host returned to the
    /// menu, and the census naming the cause went with it.
    /// </remarks>
    public void HostingEnded()
    {
        using (new Mutation(this))
        {
            foreach (var entry in _clients.Values)
            {
                ResetHostingEntry(entry);
            }
            Changed();
        }
    }

    private void ResetHostingEntry(Entry entry)
    {
        AttemptEnded(entry);
        entry.Issue = null; entry.IssueId = null; entry.Logs.Clear(); entry.Facts.Clear(); entry.Timeline.Clear();
        entry.AttemptId = null; entry.ProcessId = null; entry.ProcessGeneration = null;
        entry.FramePresented = entry.Member = entry.ChildBrowser = false;
        entry.TransportClosing = entry.InferredTransportIssue = false;
        entry.ChildBrowserMissingTicks = null;
        entry.ChildBrowserEverSeen = false;
        entry.SeatConditionCode = null;
        SetStage(entry, ConnectionStage.Choosing);
    }

    public void Clear()
    {
        using (new Mutation(this))
        {
            foreach (var entry in _clients.Values) AttemptEnded(entry);
            _clients.Clear(); _issues.Clear(); _issueOrder.Clear(); _trouble.Clear(); _dismissedTrouble.Clear();
            _firewall = null;
            _overflow = 0; Changed();
        }
    }

    public void RecordDiagnostic(Guid id, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || key.Contains("token", StringComparison.OrdinalIgnoreCase)) return;
        using (new Mutation(this))
        {
            if (!TryEntry(id, out var entry) || entry.DetailsExpired) return;
            if (entry.Facts.Count >= 32 && !entry.Facts.ContainsKey(key)) return;
            var safeKey = Clean(key, 64)!;
            var safeValue = Clean(value, 8192)!;
            if (entry.Facts.GetValueOrDefault(safeKey) == safeValue) return;
            entry.Facts[safeKey] = safeValue;
            ArchiveCurrent(entry);
            Changed();
        }
    }

    public void AttachLogExcerpt(Guid id, string source, string text, string status)
    {
        using (new Mutation(this))
        {
            if (!TryEntry(id, out var entry) || entry.DetailsExpired) return;
            entry.Logs[source == "host" ? "host" : "client"] = new(source, status, Clean(text, 32 * 1024) ?? "");
            ArchiveCurrent(entry);
            Changed();
        }
    }

    public string? BuildReport(Guid id)
    {
        ConnectionReportContent report;
        lock (_gate)
        {
            if (!TryEntry(id, out var e)) return null;
            var row = Row(e, _time.GetTimestamp());
            var facts = new Dictionary<string, string>(e.Facts)
            {
                // The same string the host hands each seat it spawns, so a report and a seat's mismatch
                // detail are directly comparable rather than two independent renderings of "our version".
                ["modVersion"] = CouchCoopModBuildIdentity.Current,
                ["hostOS"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                // Beside the OS on purpose: whether this build's Harmony hooks are installed is a per-PLATFORM
                // answer, and a host whose patches never applied produces reports that otherwise look like an
                // ordinary network failure — no QR button, no seat can join, nothing saying why.
                ["patchHealth"] = CouchCoopPatchHealth.Describe(),
                // Beside patchHealth for the same reason it is here: this condition is decided at HOST START,
                // long before the attempt, so the log excerpt below — post-attempt errors only — structurally
                // cannot show it. A report from a lobby with no couch transport otherwise looks like an
                // ordinary launch failure.
                ["couchSeats"] = e.Facts.GetValueOrDefault("couchSeats")
                    ?? Session.CouchSeatAvailability.DescribeForReport(),
                ["gameVersion"] = e.Facts.GetValueOrDefault("gameVersion") ?? HostGameVersion ?? "unknown"
            };
            report = new ConnectionReportContent
            {
                ReportId = e.IssueId ?? e.Id, ClientId = e.ClientId, DeviceLabel = e.DeviceLabel,
                Stage = (e.Issue?.Timing?.Stage ?? (e.Stage == ConnectionStage.Failed ? e.FailedStage : e.Stage)).ToString(), Step = row.StepCount, Total = row.StepTotal,
                StartedAtUtc = e.StartedAtUtc, ElapsedMs = row.ElapsedMs, StageElapsedMs = row.StageElapsedMs,
                RecordedAtUtc = e.Issue?.Timing?.RecordedAtUtc ?? default, Outcome = e.Issue?.Outcome, IssueCode = row.Issue?.Code,
                Summary = row.Issue?.Summary, Action = row.Issue?.Action, Detail = row.Issue?.Detail,
                Timeline = e.Timeline.ToArray(), Facts = facts, Logs = e.Logs.Values.ToArray()
            };
            // Such an attempt was the device's own: this PC knows no client, start, duration or progress of it.
            if (e.Issue?.DeviceAddress is not null)
                report = report with { ClientId = Guid.Empty, StartedAtUtc = default, ElapsedMs = -1, StageElapsedMs = -1, Total = 0 };
        }

        // Folded in AFTER this registry's lock is released: the arrival log has a lock of its own, and these
        // two must never be held nested. `visit` is set when this connection's browser sent back the id its
        // page was served with, in which case that device's own arrivals lead the list.
        report = report with { Arrivals = _arrivals.DescribeForReport(report.Facts.GetValueOrDefault("visit")) };
        return ConnectionReportFormatter.Format(report);
    }

    public string? AttemptId(Guid id) { lock (_gate) return _clients.GetValueOrDefault(id)?.AttemptId; }
    public bool ForAttempt(Guid id, string? attemptId, Action<ConnectionRegistry> action)
    {
        using (new Mutation(this))
        {
            if (!TryAttempt(id, attemptId, out _)) return false;
            action(this);
            return true;
        }
    }
    public void UseShortPath(Guid id) => ConfigureView(id, requiresChild: false);

    private bool TryAttempt(Guid id, string? attempt, out Entry entry)
        => _clients.TryGetValue(id, out entry!) && !string.IsNullOrEmpty(attempt) && entry.AttemptId == attempt;
    private bool TryEntry(Guid id, out Entry entry)
    {
        if (_clients.TryGetValue(id, out entry!) || _issues.TryGetValue(id, out entry!)) return true;
        if (_trouble.Values.FirstOrDefault(e => e.Id == id) is { } trouble) { entry = trouble; return true; }
        entry = _issues.Values.LastOrDefault(e => e.ClientId == id)!;
        return entry is not null;
    }
    private void Update(Guid id, Action<Entry> action)
    {
        using (new Mutation(this)) { if (!_clients.TryGetValue(id, out var e)) return; action(e); Changed(); }
    }
    private long Elapsed(long started) => Math.Max(0, (long)_time.GetElapsedTime(started).TotalMilliseconds);
    private void SetStage(Entry e, ConnectionStage stage)
    {
        if (e.Stage == stage) return;
        Trace(e, $"{e.Stage}: {Elapsed(e.StageStartedTicks)} ms");
        e.Stage = stage;
        e.StageStartedTicks = _time.GetTimestamp();
        // An attempt can reach Complete again (a failure taken back); it is announced once.
        if (stage != ConnectionStage.Complete || !e.IsLive || e.Announced) return;
        e.Announced = true;
        _events?.Raise(new PlayerConnected(_time.GetUtcNow(), e.ClientId, e.DisplayName));
    }
    // Rows without a client are never live, and a device with no attempt under way failed no join.
    private void JoinFailed(Entry e, string code)
    {
        if (!e.IsLive || e.AttemptId is null || e.Announced || e.FailureAnnounced) return;
        e.FailureAnnounced = true;
        _events?.Raise(new PlayerJoinFailed(_time.GetUtcNow(), e.ClientId, e.DisplayName, code));
    }
    private void AttemptEnded(Entry e)
    {
        e.FailureAnnounced = false;
        if (!e.Announced) return;
        e.Announced = false;
        _events?.Raise(new PlayerLeft(_time.GetUtcNow(), e.ClientId, e.DisplayName));
    }
    private void CompleteIfReady(Entry e)
    {
        if (e.Stage != ConnectionStage.LoadingView || !e.FramePresented || !e.Member || (e.RequiresChild && !e.ChildBrowser)) return;
        if (e.Issue?.IsWarning == true) { EndWaitingIssue(e, ConnectionIssueOutcome.Recovered); ArchiveCurrent(e); e.Issue = null; e.IssueId = null; e.SeatConditionCode = null; }
        SetStage(e, ConnectionStage.Complete);
    }
    private void FailLocked(Entry e, ConnectionIssue issue, bool inferredTransport = false)
    {
        if (!inferredTransport) e.InferredTransportIssue = false;
        if (e.Stage == ConnectionStage.Failed && e.Issue is not null)
        {
            // A socket can close before the process monitor observes the cause. Replace that symptom only
            // with a confirmed native/process failure; teardown must never replace an existing native cause.
            // `seat-build-mismatch` belongs in that set for the same reason and more strongly: the seat
            // reported it about itself and then exited, so the closed socket is its consequence.
            // `seat-cloud-isolation-unconfirmed` is in it on identical grounds — the seat is killed the moment
            // the host learns it cannot vouch for the player's cloud saves, so a browser socket closing is
            // downstream of the cause, and "reconnect this device" would be advice about the wrong thing.
            // …and the same asymmetry once more, one level down: a seat reports a drop TWICE, generically
            // first (its transport saw the socket go) and specifically a beat later (the game's own handler
            // knows what the host said). The generic report gets here first and would otherwise pin the row to
            // "check that game and mod versions match" — wrong advice for a run the player simply is not in.
            // So a run-in-progress refusal may replace a generic cause; nothing may replace IT. The join
            // handshake's content and mod mismatches are the same kind of answer and are treated the same way.
            if ((e.Issue.Code == "browser-transport-lost"
                    && issue.Code is "process-exited" or "native-join-rejected" or "native-disconnected"
                        or Session.HeadlessClientManager.SeatBuildMismatchCode
                        or Session.HeadlessClientManager.SeatCaptureRefusedCode
                        or Session.HeadlessClientManager.SeatCloudIsolationCode
                        // Same grounds again: the host kills a seat the moment it decides this, so a browser
                        // socket closing is downstream of the cause, and "reconnect this device" would point
                        // at the device when the answer is in the seat's own log.
                        or Session.HeadlessClientManager.SeatSilentAfterJoinCode)
                || (Session.HeadlessDisconnectReason.IsJoinRefusal(issue.Code)
                    && e.Issue.Code is "browser-transport-lost" or "native-join-rejected" or "native-disconnected"))
            {
                Trace(e, $"Earlier browser symptom: {e.Issue.Code}: {e.Issue.Detail ?? e.Issue.Summary}");
                e.Issue = TimedIssue(e, issue, ConnectionIssueOutcome.Failed);
                SaveIssue(e);
                Changed();
            }
            else
            {
                Trace(e, $"Additional diagnostic: {issue.Code}: {issue.Detail ?? issue.Summary}");
                SaveIssue(e);
                Changed();
            }
            return;
        }
        e.FailedStage = e.Stage;
        e.Issue = TimedIssue(e, issue, ConnectionIssueOutcome.Failed);
        SetStage(e, ConnectionStage.Failed);
        e.InferredTransportIssue = inferredTransport;
        JoinFailed(e, e.Issue.Code);
        SaveIssue(e);
        Changed();
    }
    private void SaveIssue(Entry e)
    {
        // A report can be copied after hosting ends or another lobby starts. Keep the transport answer from
        // the moment this issue was first recorded instead of consulting the current lobby at copy time.
        e.Facts.TryAdd("couchSeats", Session.CouchSeatAvailability.DescribeForReport());
        var firstReport = e.IssueId is null;
        if (firstReport) { e.IssueId = Guid.NewGuid(); _issueOrder.Enqueue(e.IssueId.Value); }
        _issues[e.IssueId!.Value] = e.CopyForIssue(_time.GetTimestamp());
        while (_issues.Count > MaximumRetainedFailures && _issueOrder.TryDequeue(out var oldest))
            if (_issues.Remove(oldest))
            {
                _overflow++;
                foreach (var client in _clients.Values.Where(client => client.IssueId == oldest))
                {
                    client.DetailsExpired = true;
                    client.Facts.Clear(); client.Logs.Clear(); client.Timeline.Clear();
                    if (client.Issue is not null) client.Issue = client.Issue with { Detail = "Older diagnostic details expired at the 128-report retention limit." };
                }
            }
        if (firstReport && e.LogSource is not null) CaptureIssueLogs(e.IssueId!.Value, e.LogSource);
        // Dismissed IDs must not leave an ever-growing queue while one old issue remains retained.
        if (_issueOrder.Count > MaximumRetainedFailures * 2)
        {
            var retained = _issueOrder.Where(_issues.ContainsKey).ToArray();
            _issueOrder.Clear();
            foreach (var id in retained) _issueOrder.Enqueue(id);
        }
    }
    private void CaptureIssueLogs(Guid issueId, ConnectionAttemptLogs source)
    {
        _ = Task.Run(async () =>
        {
            var excerpts = await source.ReadErrorsAsync().ConfigureAwait(false);
            using (new Mutation(this))
            {
                if (!_issues.TryGetValue(issueId, out var issue)) return;
                var active = _clients.Values.FirstOrDefault(client => client.IssueId == issueId);
                foreach (var excerpt in excerpts)
                {
                    // Cleanup may already have captured a later slice from the same attempt.
                    issue.Logs.TryAdd(excerpt.Source, excerpt);
                    active?.Logs.TryAdd(excerpt.Source, excerpt);
                }
                Changed();
            }
        });
    }

    private void ArchiveCurrent(Entry e)
    {
        if (e.IssueId is Guid id && _issues.ContainsKey(id)) _issues[id] = e.CopyForIssue(_time.GetTimestamp());
    }
    private ConnectionIssue TimedIssue(Entry e, ConnectionIssue issue, ConnectionIssueOutcome outcome)
    {
        var timing = e.Issue?.Timing ?? issue.Timing ?? new ConnectionIssueTiming(e.Stage,
            Elapsed(e.StageStartedTicks), Elapsed(e.StartedTicks), _time.GetUtcNow());
        return issue with { Timing = timing, Outcome = outcome };
    }
    private static void EndWaitingIssue(Entry e, ConnectionIssueOutcome outcome)
    {
        if (e.Issue?.Outcome == ConnectionIssueOutcome.Waiting)
            e.Issue = e.Issue with { Outcome = outcome };
    }
    private ConnectionStatusRow Row(Entry e, long now)
    {
        var timing = e.Issue?.Timing;
        // The reading can arrive before or after either row. Keep the original issue for later verdicts
        // and apply the current one to both the panel and the copied report under the same lock.
        var reading = _firewall;
        if (reading is not null && e.FirewallResult is { } result) reading = reading with { Result = result };
        var issue = e.Issue is not null && reading is not null ? reading.Apply(e.Issue) : e.Issue;
        return new(e.Id, e.Stage,
        timing?.AttemptElapsedMs ?? Math.Max(0, (long)_time.GetElapsedTime(e.StartedTicks, e.IsLive ? now : e.EndedTicks).TotalMilliseconds), e.DisplayName,
        e.DeviceLabel, ConnectionStageSteps.Current(timing?.Stage ?? (e.Stage == ConnectionStage.Failed ? e.FailedStage : e.Stage), e.StepTotal),
        e.StepTotal, issue, timing?.StageElapsedMs ?? (e.Stage == ConnectionStage.Failed || !e.IsLive ? 0 : Elapsed(e.StageStartedTicks)),
        e.IsLive, false, _overflow, e.Stage == ConnectionStage.Failed ? e.FailedStage : null,
        new(e.ClientId, e.AttemptId, e.StartedAtUtc, e.StageStartedTicks, e.IsLive,
            e.ProcessId, e.ProcessGeneration, e.Facts.GetValueOrDefault("transport"), e.IssueId), e.DeviceKind);
    }
    private void Trace(Entry e, string text)
    {
        e.Timeline.Add($"{_time.GetUtcNow():O} +{Elapsed(e.StartedTicks)} ms: {text}");
        if (e.Timeline.Count > 64) e.Timeline.RemoveAt(0);
    }
    internal event Action? SnapshotChanged;
    private void Changed() => _revision++;

    // ForAttempt and delayed stage transitions can nest mutations. Notify once, outside the outermost lock.
    private readonly struct Mutation : IDisposable
    {
        private readonly ConnectionRegistry _owner;
        private readonly long _before;

        internal Mutation(ConnectionRegistry owner)
        {
            _owner = owner;
            Monitor.Enter(owner._gate);
            _before = owner._revision;
        }

        public void Dispose()
        {
            var changed = _before != _owner._revision;
            Monitor.Exit(_owner._gate);
            if (changed && !Monitor.IsEntered(_owner._gate)) _owner.SnapshotChanged?.Invoke();
        }
    }

    private static string? Clean(string? value, int cap) => string.IsNullOrWhiteSpace(value) ? null : value.Length > cap ? value[..cap] : value.Trim();

    private sealed class Entry(Guid id, Guid clientId, DateTimeOffset startedAtUtc, long startedTicks)
    {
        public Guid Id = id;
        public Guid ClientId = clientId;
        public string? DeviceLabel;
        public ConnectionDeviceKind DeviceKind;
        public ConnectionDeviceLabelLookup.PendingLabel? PendingLabel;
        public string? DisplayName;
        public string? AttemptId;
        public Guid? IssueId;
        public ConnectionIssue? Issue;
        public string? FirewallResult;
        public DateTimeOffset StartedAtUtc = startedAtUtc;
        public long StartedTicks = startedTicks;
        public long StageStartedTicks = startedTicks;
        public long EndedTicks = startedTicks;
        public ConnectionStage Stage = ConnectionStage.Connecting;
        public ConnectionStage FailedStage;
        public int StepTotal = 6;
        public bool IsLive, DetailsExpired;
        public int? ProcessId;
        public long? ProcessGeneration;
        public bool RequiresChild = true;
        public bool Member, ChildBrowser, FramePresented, SlowNotice;
        public bool TransportClosing, InferredTransportIssue;
        /// <summary>What this attempt has raised: that it completed (until it ends), or that it failed.</summary>
        public bool Announced, FailureAnnounced;
        /// <summary>
        /// Whether a browser has EVER been attached to this attempt's seat, as opposed to
        /// <see cref="ChildBrowser"/>, which is only whether one is attached right now. The transport-loss
        /// inference needs the difference: "had a view and lost it" is transport loss, "never arrived" is not.
        /// </summary>
        public bool ChildBrowserEverSeen;
        /// <summary>The issue code of the seat-condition warning currently on this row; see <c>ReportSeatCondition</c>.</summary>
        public string? SeatConditionCode;
        public long? ChildBrowserMissingTicks;
        public ConnectionAttemptLogs? LogSource;
        public List<string> Timeline = [];
        public Dictionary<string, string> Facts = [];
        public Dictionary<string, ConnectionLogExcerpt> Logs = [];
        public Entry CopyForIssue(long now) => new(IssueId!.Value, ClientId, StartedAtUtc, StartedTicks)
        {
            DeviceLabel = DeviceLabel, DeviceKind = DeviceKind, PendingLabel = PendingLabel, DisplayName = DisplayName, AttemptId = AttemptId, IssueId = IssueId,
            ProcessId = ProcessId, ProcessGeneration = ProcessGeneration, StageStartedTicks = StageStartedTicks, DetailsExpired = DetailsExpired,
            Issue = Issue, Stage = Stage, FailedStage = FailedStage, StepTotal = StepTotal, EndedTicks = now,
            InferredTransportIssue = InferredTransportIssue,
            Timeline = new(Timeline), Facts = new(Facts), Logs = new(Logs)
        };
    }
}

public enum ConnectionStage { Connecting, Choosing, Initializing, Joining, LoadingView, Complete, Failed }
public static class ConnectionStageSteps
{
    public const int Total = 6;
    public static int Current(ConnectionStage stage, int total) => stage switch
    {
        ConnectionStage.Connecting => 1, ConnectionStage.Choosing => 2, ConnectionStage.Initializing => 3,
        ConnectionStage.Joining => Math.Min(4, total - 1), ConnectionStage.LoadingView => total - 1,
        ConnectionStage.Complete => total, _ => 0
    };
}
public sealed record ConnectionIssueTiming(ConnectionStage Stage, long StageElapsedMs, long AttemptElapsedMs,
    DateTimeOffset RecordedAtUtc);
/// <summary>
/// What became of a recorded issue. <see cref="Degraded"/> is the one that is not about an attempt at all: a
/// host condition that is still running under a limitation (added last so the existing four keep their values).
/// </summary>
public enum ConnectionIssueOutcome { Waiting, Failed, Recovered, Ended, Degraded }
public sealed record ConnectionIssue(string Code, string Summary, string Action, string? Detail, bool IsWarning = false,
    ConnectionIssueTiming? Timing = null, ConnectionIssueOutcome Outcome = ConnectionIssueOutcome.Failed,
    string? DeviceAddress = null)
{
    internal HostFirewallReading? Firewall { get; init; }
}
public enum ConnectionDeviceKind { Unknown, Phone, Tablet, Pc }

public sealed record ConnectionStatusRow(Guid Id, ConnectionStage Stage, long ElapsedMs, string? DisplayName,
    string? DeviceLabel, int StepCount, int StepTotal, ConnectionIssue? Issue, long StageElapsedMs,
    bool IsLive = true, bool Dismissed = false, int IssueHistoryOverflow = 0, ConnectionStage? FailedStage = null, ConnectionAttemptSnapshot? Attempt = null, ConnectionDeviceKind DeviceKind = ConnectionDeviceKind.Unknown);
public sealed record ConnectionRegistrySnapshot(long Revision, IReadOnlyList<ConnectionStatusRow> Rows, int OverflowCount = 0);

public sealed record ConnectionAttemptSnapshot(Guid ClientId, string? AttemptId, DateTimeOffset StartedAtUtc,
    long StageStartedMonotonicTimestamp, bool WebSocketAlive, int? ProcessId, long? ProcessGeneration,
    string? Transport, Guid? IssueId);
