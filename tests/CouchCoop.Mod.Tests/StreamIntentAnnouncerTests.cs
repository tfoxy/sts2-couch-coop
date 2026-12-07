using CouchCoop.Mod.Session;
using Godot;

internal static class StreamIntentAnnouncerTests
{
    internal static void Run()
    {
        var checks = 0;
        void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"StreamIntentAnnouncerTests: {message}");
            checks++;
        }

        var offset = new Vector2(3, -4);
        Assert(CouchCoopStreamDecorFreeze.IntentFrameRect(new(48, 51), Vector2.Zero, centered: true)
            == new Rect2(-24, -25.5f, 48, 51), "centered glyph uses half its frame size");
        Assert(CouchCoopStreamDecorFreeze.IntentFrameRect(new(48, 51), offset, centered: true)
            == new Rect2(-21, -29.5f, 48, 51), "centered glyph adds its offset");
        Assert(CouchCoopStreamDecorFreeze.IntentFrameRect(new(46, 52), offset, centered: true)
            == new Rect2(-20, -30, 46, 52), "changing frame size also shifts a centered glyph's origin");
        Assert(CouchCoopStreamDecorFreeze.IntentFrameRect(new(48, 51), offset, centered: false)
            == new Rect2(3, -4, 48, 51), "uncentered glyph draws from its offset");
        Assert(CouchCoopStreamDecorFreeze.IntentFrameRect(new(46, 52), offset, centered: false)
            == new Rect2(3, -4, 46, 52), "changing frame size preserves an uncentered glyph's origin");
        Assert(CouchCoopStreamDecorFreeze.SupportsIntentGlyph(typeof(Sprite2D)), "Sprite2D glyphs can replay");

        var capture = new Capture();
        var pending = new Queue<Action>();
        Action? refresh = null;
        var subscriptions = 0;
        var disposals = 0;
        var announcer = new CouchCoopStreamIntentAnnouncer<string>(callback =>
        {
            subscriptions++;
            refresh = callback;
            return () => { disposals++; refresh = null; };
        }, pending.Enqueue, capture.Begin, capture.Cancel);

        var reads = 0;
        var firstRect = new Rect2(-24, -25.5f, 48, 51);
        var secondRect = new Rect2(-23, -26, 46, 52);
        StreamIntentFrames<string> attack = new(99, "attack", [new("a0", firstRect), new("a1", secondRect)], capture.Pin);
        StreamIntentFrames<string>? frames = CouchCoopStreamDecorFreeze.SupportsIntentGlyph(typeof(TextureRect))
            ? attack : null;
        StreamIntentFrames<string>? Read()
        {
            reads++;
            return frames;
        }

        announcer.Track(1, Read, capture.Freeze, capture.Thaw);
        announcer.Remove(1);
        Assert(subscriptions == 0 && reads == 0 && capture.Calls.Count == 0, "dormant tracker does no work");

        announcer.Activate();
        announcer.Activate();
        Assert(subscriptions == 1 && refresh is not null, "one hook subscription while active");
        announcer.Track(1, Read, capture.Freeze, capture.Thaw);
        Assert(reads == 1 && capture.Calls.Count == 0, "an unsupported TextureRect remains live without pinning or playback");

        frames = attack;
        refresh!();
        pending.Dequeue()();
        var first = capture.Begins.Single();
        Assert(first.ObjectId == 99 && first.Id > 0 && first.Fps == 15 && first.Loop, "begin targets the glyph at 15 fps with looping");
        Assert(first.Frames.SequenceEqual([new("a0", firstRect), new("a1", secondRect)]),
            "begin sends each frame with its own draw rectangle in order");
        Assert(capture.Calls.SequenceEqual(["freeze", "pin a0", $"begin {first.Id}"]),
            "an eligible glyph freezes and pins frame zero before begin");

        frames = attack with { Frames = [new("a0", firstRect), new("a1", secondRect)] };
        refresh!();
        refresh!();
        Assert(reads == 2 && pending.Count == 1, "several change signals schedule one read on the next frame");
        pending.Dequeue()();
        Assert(reads == 3 && capture.Begins.Count == 1 && capture.Cancels.Count == 0, "equal contents leave the running flip-book alone");

        frames = frames.Value with { Animation = "alternate-attack" };
        refresh!();
        pending.Dequeue()();
        var alternate = capture.Begins.Last();
        Assert(capture.Begins.Count == 2 && alternate.Id != first.Id && alternate.Frames.SequenceEqual(first.Frames),
            "animation name alone can restart the cycle");
        Assert(capture.Calls.TakeLast(3).SequenceEqual([$"cancel {first.Id}", "pin a0", $"begin {alternate.Id}"]),
            "cancel, pin and begin stay in the same refresh");

        frames = frames.Value with { Frames = [new("b0", firstRect), new("b1", secondRect)] };
        refresh!();
        pending.Dequeue()();
        var replacement = capture.Begins.Last();
        Assert(capture.Begins.Count == 3 && replacement.Frames.SequenceEqual([new("b0", firstRect), new("b1", secondRect)]),
            "new textures under the same name restart the cycle");
        Assert(capture.Calls.TakeLast(3).SequenceEqual([$"cancel {alternate.Id}", "pin b0", $"begin {replacement.Id}"]),
            "replacing frames pins the new frame zero before begin");

        frames = frames.Value with { Frames = [new("b0", firstRect), new("b1", new(-22, -26, 46, 52))] };
        refresh!();
        pending.Dequeue()();
        var moved = capture.Begins.Last();
        Assert(capture.Begins.Count == 4 && moved.Frames[1].Rect == new Rect2(-22, -26, 46, 52),
            "a draw rectangle can change independently of its texture");

        frames = null;
        refresh!();
        pending.Dequeue()();
        Assert(capture.Cancels.SequenceEqual([first.Id, alternate.Id, replacement.Id, moved.Id]) && capture.Begins.Count == 4
            && capture.Calls.TakeLast(2).SequenceEqual([$"cancel {moved.Id}", "thaw"]),
            "an ineligible glyph cancels playback and resumes native processing");
        frames = new(100, "defend", [new("d0", firstRect)], capture.Pin);
        refresh!();
        pending.Dequeue()();
        var restored = capture.Begins.Last();
        Assert(capture.Begins.Count == 5 && restored.ObjectId == 100, "animation can return on a different glyph");

        refresh!();
        announcer.Remove(1);
        announcer.Remove(1);
        Assert(capture.Cancels.Count == 5 && capture.Calls.TakeLast(2).SequenceEqual([$"cancel {restored.Id}", "thaw"]),
            "node exit cancels and thaws once");
        var readsAtExit = reads;
        pending.Dequeue()();
        Assert(reads == readsAtExit, "a deferred refresh ignores an exited node");

        announcer.Track(2, Read, capture.Freeze, capture.Thaw);
        var thawed = capture.Begins.Last();
        refresh!();
        announcer.Deactivate();
        announcer.Deactivate();
        Assert(refresh is null && disposals == 1 && capture.Cancels.Count == 6
            && capture.Calls.TakeLast(2).SequenceEqual([$"cancel {thawed.Id}", "thaw"]),
            "thaw unsubscribes and cancels once");
        announcer.Track(3, Read, capture.Freeze, capture.Thaw);
        Assert(capture.Begins.Count == 6, "dormant tracking after thaw sends nothing");
        announcer.Activate();
        announcer.Track(3, Read, capture.Freeze, capture.Thaw);
        var readsAfterRearm = reads;
        pending.Dequeue()();
        Assert(subscriptions == 2 && reads == readsAfterRearm && capture.Begins.Count == 7,
            "a refresh from a prior activation cannot read rearmed nodes");
        announcer.Deactivate();
        TestVisibilityRefresh(Assert);
        Console.WriteLine($"stream intent announcer: {checks} checks passed");
    }

    private static void TestVisibilityRefresh(Action<bool, string> assert)
    {
        var capture = new Capture();
        var pending = new Queue<Action>();
        var announcer = new CouchCoopStreamIntentAnnouncer<string>(_ => () => { },
            pending.Enqueue, capture.Begin, capture.Cancel);
        StreamIntentFrames<string> frames = new(99, "attack", [new("a0", new(-24, -25.5f, 48, 51))], capture.Pin);
        var visible = false;

        void SetVisible(bool value)
        {
            visible = value;
            var calls = capture.Calls.Count;
            announcer.ScheduleRefresh();
            assert(pending.Count == 1 && capture.Calls.Count == calls, "visibility changes defer capture work by one frame");
            pending.Dequeue()();
        }

        announcer.Activate();
        announcer.Track(1, () => visible ? frames : null, capture.Freeze, capture.Thaw);
        assert(capture.Calls.Count == 0, "tracking a hidden glyph leaves it live without pinning or playback");
        SetVisible(true);
        var first = capture.Begins.Single();
        assert(capture.Calls.SequenceEqual(["freeze", "pin a0", $"begin {first.Id}"]), "showing the glyph starts playback");
        SetVisible(false);
        assert(capture.Calls.TakeLast(2).SequenceEqual([$"cancel {first.Id}", "thaw"]), "hiding the glyph cancels and thaws");
        SetVisible(true);
        var restarted = capture.Begins.Last();
        assert(capture.Begins.Count == 2 && restarted.Id != first.Id && restarted.Frames.SequenceEqual(first.Frames)
            && capture.Calls.TakeLast(3).SequenceEqual(["freeze", "pin a0", $"begin {restarted.Id}"]),
            "showing the same glyph again restarts the same frames under a new id");
        announcer.Deactivate();
    }

    private sealed class Capture
    {
        internal readonly List<RenderStreamFlipbook<string>> Begins = [];
        internal readonly List<long> Cancels = [];
        internal readonly List<string> Calls = [];

        internal void Freeze() => Calls.Add("freeze");
        internal void Thaw() => Calls.Add("thaw");
        internal void Pin(string frame) => Calls.Add($"pin {frame}");

        internal void Begin(RenderStreamFlipbook<string> flipbook)
        {
            Begins.Add(flipbook);
            Calls.Add($"begin {flipbook.Id}");
        }

        internal void Cancel(long id)
        {
            Cancels.Add(id);
            Calls.Add($"cancel {id}");
        }
    }
}
