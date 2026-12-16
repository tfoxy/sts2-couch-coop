using System.Text;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using MegaCrit.Sts2.Core.Entities.Cards;
using static TestAssert.InvalidOperation;

namespace CouchCoop.Mod.Tests;

internal static class HandTargetReporterTests
{
    internal static void Run()
    {
        Action[] tests = [TargetKinds, SeedsExistingHandOnEligibility, OnlyReadsOnTheScheduledFrame,
            EntryDuringScheduledFrameWaitsForNextFrame, ReseedWaitsForSameFrameReentry,
            SameFrameReparentKeepsHolder, FreeOrPermanentExitRemovesHolder, PooledHolderReadsNewCard,
            DormantWithoutViewers, ANewViewerGetsTheWholeSet, RevokedViewerGetsNoFurtherSnapshots,
            ReplacementReseedsBeforeRevokedViewerDisconnects, ReattachmentReseeds];
        foreach (var test in tests) test();
        Console.WriteLine($"HandTargetReporterTests: {tests.Length} passed.");
    }

    private static void TargetKinds()
    {
        foreach (var kind in Enum.GetValues<TargetType>())
            Assert(HandTargetReporter.IsSingleTarget(kind) == (kind is TargetType.AnyEnemy or TargetType.AnyAlly),
                $"single target classification for {kind}");
        Assert(!HandTargetReporter.IsSingleTarget(null) && !HandTargetReporter.IsSingleTarget((TargetType)int.MaxValue),
            "missing and unknown target kinds are false");
    }

    private static void SeedsExistingHandOnEligibility()
    {
        var game = new Game();
        game.Hand.Add(new Holder("42", true));
        var picker = new Viewer { Allowed = false };
        using (game.Connect(picker)) game.Frame();
        Assert(game.Seeds == 0 && game.Reads == 0 && picker.Snapshots.Count == 0, "a picker gets no hand facts");

        picker.Allowed = true;
        using var joined = game.Connect(picker);
        Assert(game.Reads == 0 && picker.Snapshots.Count == 0, "admission defers the seed");
        game.Frame();
        Assert(game.Seeds == 1 && game.Reads == 1 && picker.Snapshots is [[{ InstanceId: "42", Single: true }]],
            "the established session receives a snapshot from the existing hand");
    }

    private static void OnlyReadsOnTheScheduledFrame()
    {
        var game = new Game();
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();
        Assert(viewer.Snapshots is [[]], "an empty hand still gets an initial snapshot");
        game.Reporter.Record(new Holder("1", false));
        Assert(game.PendingFrames == 1 && game.Reads == 0 && viewer.Snapshots.Count == 1,
            "the holder event only records work");
        game.Frame();
        Assert(game.Reads == 1 && viewer.Snapshots is [[], [{ InstanceId: "1", Single: false }]],
            "the next frame reads and sends the new full set");
    }

    private static void EntryDuringScheduledFrameWaitsForNextFrame()
    {
        var game = new Game();
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();

        var exited = new Holder("1", false) { InTree = false };
        game.Reporter.Record(exited);
        var entered = new Holder("2", false);
        game.Frame(() => game.Reporter.Record(entered));
        Assert(game.Reads == 1 && viewer.Snapshots is [[]] && game.PendingFrames == 1,
            "an earlier process-frame listener records the entry without reading or sending it in that frame");

        entered.Single = true;
        game.Frame();
        Assert(game.Reads == 2 && viewer.Snapshots is [[], [{ InstanceId: "2", Single: true }]],
            "the next process frame reads the assigned card and sends the new set");
    }

    private static void ReseedWaitsForSameFrameReentry()
    {
        var game = new Game();
        var holder = new Holder("1", true);
        game.Hand.Add(holder);
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();

        holder.InTree = false;
        game.Reporter.Record(holder);
        game.Reporter.Reseed();
        game.Frame(() =>
        {
            holder.InTree = true;
            game.Reporter.Record(holder);
        });
        Assert(game.Reads == 1 && viewer.Snapshots.Count == 1 && game.PendingFrames == 1,
            "the newer entry supersedes both the earlier exit and the reseed");

        holder.Single = false;
        game.Frame();
        Assert(game.Reads == 2 && viewer.Snapshots is [[{ Single: true }], [{ Single: false }]],
            "the deferred read publishes the holder's new card");
    }

    private static void SameFrameReparentKeepsHolder()
    {
        var game = new Game();
        var holder = new Holder("1", true);
        game.Hand.Add(holder);
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();

        holder.InTree = false;
        game.Reporter.Record(holder);
        holder.InTree = true;
        game.Reporter.Record(holder);
        game.Frame();
        Assert(game.Reads == 2 && viewer.Snapshots is [[{ InstanceId: "1", Single: true }]],
            "the exit and re-entry share a read and leave the published set unchanged");
    }

    private static void FreeOrPermanentExitRemovesHolder()
    {
        var game = new Game();
        var freed = new Holder("1", true);
        var exited = new Holder("2", false);
        game.Hand.AddRange([freed, exited]);
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();

        freed.Valid = false;
        exited.InTree = false;
        game.Reporter.Record(freed);
        game.Reporter.Record(exited);
        game.Frame();
        Assert(viewer.Snapshots is [[_, _], []], "both a free and a permanent exit remove their rows");
    }

    private static void PooledHolderReadsNewCard()
    {
        var game = new Game();
        var holder = new Holder("1", true);
        game.Hand.Add(holder);
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();

        game.Reporter.Record(holder);
        holder.Single = false;
        game.Frame();
        Assert(viewer.Snapshots is [[{ InstanceId: "1", Single: true }], [{ InstanceId: "1", Single: false }]],
            "the same holder reports its new card");
    }

    private static void DormantWithoutViewers()
    {
        var game = new Game();
        var holder = new Holder("1", true);
        game.Reporter.Record(holder);
        Assert(!game.Reporter.HasViewers && game.PendingFrames == 0, "a dormant event arms no frame work");
        var viewer = new Viewer();
        using (game.Connect(viewer)) game.Reporter.Record(holder);
        game.Frame();
        Assert(game.Seeds == 0 && game.Reads == 0 && viewer.Snapshots.Count == 0,
            "work already queued for the last viewer goes dormant before any read or send");
        Assert(game.PendingFrames == 0, "no callback re-arms at zero viewers");
    }

    private static void ANewViewerGetsTheWholeSet()
    {
        var game = new Game();
        game.Hand.AddRange([new Holder("1", true), new Holder("2", false)]);
        var first = new Viewer();
        using var firstConnection = game.Connect(first);
        game.Frame();
        var second = new Viewer();
        using var secondConnection = game.Connect(second);
        game.Frame();
        Assert(game.Seeds == 1 && game.Reads == 2 && first.Snapshots.Count == 1
            && second.Snapshots.Single().SequenceEqual(first.Snapshots.Single()),
            "a later viewer receives the retained full set without resending it to the first");
    }

    private static void RevokedViewerGetsNoFurtherSnapshots()
    {
        var game = new Game();
        var holder = new Holder("1", true);
        game.Hand.Add(holder);
        var revoked = new Viewer();
        var continuing = new Viewer();
        using var revokedConnection = game.Connect(revoked);
        using var continuingConnection = game.Connect(continuing);
        game.Frame();
        holder.Single = false;
        game.Reporter.Record(holder);
        revoked.Allowed = false;
        game.Frame();
        Assert(revoked.Snapshots.Count == 1 && continuing.Snapshots.Count == 2,
            "revocation fences a queued update before the socket subscription is removed");
    }

    private static void ReplacementReseedsBeforeRevokedViewerDisconnects()
    {
        var game = new Game();
        var oldHolder = new Holder("1", true);
        game.Hand.Add(oldHolder);
        var revoked = new Viewer();
        using var revokedConnection = game.Connect(revoked);
        game.Frame();

        revoked.Allowed = false;
        game.Hand.Clear();
        game.Hand.Add(new Holder("2", false));
        var replacement = new Viewer();
        using var replacementConnection = game.Connect(replacement);
        game.Frame();
        Assert(game.Seeds == 2 && revoked.Snapshots.Count == 1
            && replacement.Snapshots is [[{ InstanceId: "2", Single: false }]],
            "a replacement seeds the current hand while the revoked socket is still open");
    }

    private static void ReattachmentReseeds()
    {
        var game = new Game();
        var retired = new Holder("1", true);
        game.Hand.Add(retired);
        var viewer = new Viewer();
        using var connection = game.Connect(viewer);
        game.Frame();

        retired.InTree = false;
        game.Hand.Clear();
        game.Hand.Add(new Holder("2", false));
        game.Reporter.Reseed();
        game.Frame();
        Assert(viewer.Snapshots is [[{ InstanceId: "1" }], [{ InstanceId: "2", Single: false }]],
            "reattachment reconciles holders changed while the tagger was detached");
    }

    private sealed class Game
    {
        private readonly Queue<Action> _frames = new();
        private ulong _frame;
        internal List<Holder> Hand { get; } = [];
        internal int Reads { get; private set; }
        internal int Seeds { get; private set; }
        internal int PendingFrames => _frames.Count;
        internal HandTargetSnapshots<Holder> Reporter { get; }

        internal Game() => Reporter = new((callback, _) => _frames.Enqueue(callback), () => _frame, () =>
        {
            Seeds++;
            return Hand;
        }, holder =>
        {
            Reads++;
            return holder.Valid && holder.InTree ? new(holder.Id, holder.Single) : null;
        });

        internal IDisposable Connect(Viewer viewer) => Reporter.Subscribe(viewer.Send, () => viewer.Allowed);
        internal void Frame(Action? beforeReporter = null)
        {
            var callback = _frames.Dequeue();
            _frame++;
            beforeReporter?.Invoke();
            callback();
        }
    }

    private sealed class Holder(string id, bool single)
    {
        internal string Id { get; } = id;
        internal bool Single { get; set; } = single;
        internal bool InTree { get; set; } = true;
        internal bool Valid { get; set; } = true;
    }

    private sealed class Viewer
    {
        internal bool Allowed { get; set; } = true;
        internal List<IReadOnlyList<BrowserHandTarget>> Snapshots { get; } = [];
        internal void Send(byte[] bytes)
            => Snapshots.Add(BrowserJson.Deserialize<BrowserHandTargetsEnvelope>(Encoding.UTF8.GetString(bytes))!.Holders);
    }
}
