using CouchCoop.Mod.Session;

internal static class SessionShapeTests
{
    public static void Run()
    {
        Action[] tests =
        [
            FirstViewerSetsWidthImmediately,
            AspectBoundsAndCap,
            InvalidShapeChangesNothing,
            OneViewerNarrowsAndWidens,
            SquarestOfTwoWins,
            OldPageAndMirrorWatcherConstrainTheSameScreen,
            TargetChangesCoalesce,
            ReturningToCurrentWidthCancels,
            UnchangedTargetKeepsDeadline,
            DroppedViewerCountsForTwoMoreSeconds,
            ShortDropAndReturnKeepsWidth,
            ShortDropAndReturnKeepsPendingDeadline,
            NewAttemptKeepsPendingDeadline,
            NegotiationSwitchesTimingInBothDirections,
            ReturnAfterGraceCancelsWidening,
            DropDeadlinesAreIndependent,
            IdleScreenKeepsWidthUntilFirstViewer,
            FirstViewerRespectsUnexpiredDrop,
            HoldReleaseAndCancellation,
            EarlyReleaseStillWaitsForQuiet,
            HoldWaitIsBounded,
            HoldsOnDifferentViewers,
            ChangingTargetDoesNotRestartHoldLimit,
            DroppingHeldViewerReleasesHold,
            SixtyFourViewers,
        ];
        var failures = new List<Exception>();
        foreach (var test in tests)
        {
            try { test(); }
            catch (Exception exception) { Console.WriteLine($"FAIL {test.Method.Name}: {exception.Message}"); failures.Add(exception); }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
        Console.WriteLine($"SessionShapeTests: {tests.Length} passed.");
    }

    private static void FirstViewerSetsWidthImmediately()
    {
        var f = new Fixture();
        f.Expect(1920, 1920, null);
        f.Join("phone", 2340d / 1080);
        f.Expect(2340, 2340, null);
        f.Advance(10_000);
        f.Expect(2340, 2340, null);
    }

    private static void AspectBoundsAndCap()
    {
        foreach (var (aspect, cap, width) in new (double?, int, int)[]
        {
            (null, 2520, 1920), (0.25, 2520, 1920), (0.5, 2520, 1920),
            (4d / 3, 2520, 1920), (16d / 9, 2520, 1920), (5, 2520, 2520),
            (5, 5400, 5400), (3, 2600, 2600), (3, 1920, 1920),
            (2341d / 1080, 2520, 2340), (1940d / 1080, 2520, 1938),
        })
        {
            var f = new Fixture(cap);
            f.Join("phone", aspect);
            f.Expect(width, width, null);
        }
    }

    private static void InvalidShapeChangesNothing()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Join("phone", 2);
        f.Advance(100);
        foreach (var aspect in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -1, 0, 0.2499999, 5.0000001 })
        {
            Assert(!f.Shape.UpdateViewer("phone", aspect), "invalid update must be refused");
            Assert(!f.Shape.UpdateViewer("unknown", aspect), "invalid first shape must be refused");
            f.Expect(2520, 2160, 300);
        }
        f.Advance(300);
        f.Expect(2160, 2160, null);
    }

    private static void OneViewerNarrowsAndWidens()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Join("phone", 1.5);
        f.Expect(2520, 1920, 400);
        f.Advance(399);
        f.Expect(2520, 1920, 1);
        f.Advance(1);
        f.Expect(1920, 1920, null);
        f.Join("phone", 3);
        f.Expect(1920, 2520, 2000);
        f.Advance(1999);
        f.Expect(1920, 2520, 1);
        f.Advance(1);
        f.Expect(2520, 2520, null);
    }

    private static void SquarestOfTwoWins()
    {
        foreach (var wideFirst in new[] { true, false })
        {
            var f = new Fixture();
            f.Join("first", wideFirst ? 3 : 2);
            f.Join("second", wideFirst ? 2 : 3);
            f.Advance(400);
            f.Expect(2160, 2160, null);
            f.Join(wideFirst ? "first" : "second", 2.2);
            f.Expect(2160, 2160, null);
        }
    }

    private static void OldPageAndMirrorWatcherConstrainTheSameScreen()
    {
        var f = new Fixture();
        f.Join("session", 3);
        f.Join("old-stream", 2);
        f.Advance(400);
        f.Expect(2160, 2160, null);
        f.Join("old-renderer", null);
        f.Advance(400);
        f.Expect(1920, 1920, null);
        f.Join("unnegotiated-session", null);
        f.Shape.RemoveViewer("old-renderer");
        f.Expect(1920, 1920, null);
        f.Shape.RemoveViewer("unnegotiated-session");
        f.Expect(1920, 2160, 2000);
        f.Advance(2000);
        f.Expect(2160, 2160, null);
    }

    private static void TargetChangesCoalesce()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Join("phone", 2.2);
        f.Advance(300);
        f.Join("phone", 2);
        f.Expect(2520, 2160, 400);
        f.Advance(399);
        f.Expect(2520, 2160, 1);
        f.Advance(1);
        f.Expect(2160, 2160, null);
        f.Join("phone", 3);
        f.Advance(1500);
        f.Join("phone", 2.2);
        f.Expect(2160, 2376, 2000);
        f.Advance(2000);
        f.Expect(2376, 2376, null);
    }

    private static void ReturningToCurrentWidthCancels()
    {
        var f = new Fixture();
        f.Join("phone", 2);
        foreach (var aspect in new[] { 1.5, 3d })
        {
            f.Join("phone", aspect);
            f.Advance(300);
            f.Join("phone", 2);
            f.Expect(2160, 2160, null);
            f.Advance(3000);
            f.Expect(2160, 2160, null);
        }
    }

    private static void UnchangedTargetKeepsDeadline()
    {
        var f = new Fixture();
        f.Join("first", 3);
        f.Join("second", 2);
        f.Advance(200);
        f.Join("first", 2.2);
        f.Join("second", 2160.1 / 1080);
        f.Expect(2520, 2160, 200);
        f.Advance(200);
        f.Expect(2160, 2160, null);
    }

    private static void DroppedViewerCountsForTwoMoreSeconds()
    {
        var f = TwoViewers();
        f.Shape.DropViewer("square");
        f.Expect(1920, 1920, 2000);
        f.Advance(1999);
        f.Shape.DropViewer("square"); // a duplicate drop cannot renew grace
        f.Expect(1920, 1920, 1);
        f.Advance(1);
        f.Expect(1920, 2520, 2000);
        f.Advance(1999);
        f.Expect(1920, 2520, 1);
        f.Advance(1);
        f.Expect(2520, 2520, null);
    }

    private static void ShortDropAndReturnKeepsWidth()
    {
        var f = TwoViewers();
        f.Shape.DropViewer("square");
        f.Advance(1999);
        f.Join("square", 1.5);
        f.Expect(1920, 1920, null);
        f.Advance(5000);
        f.Expect(1920, 1920, null);
    }

    private static void ShortDropAndReturnKeepsPendingDeadline()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Join("phone", 2);
        f.Advance(100);
        f.Shape.DropViewer("phone");
        f.Advance(100);
        f.Join("phone", 2);
        f.Expect(2520, 2160, 200);
        f.Advance(200);
        f.Expect(2160, 2160, null);
    }

    private static void ReturnAfterGraceCancelsWidening()
    {
        var f = TwoViewers();
        f.Shape.DropViewer("square");
        f.Advance(3000);
        f.Expect(1920, 2520, 1000);
        f.Join("square", 1.5);
        f.Expect(1920, 1920, null);
        f.Advance(2000);
        f.Expect(1920, 1920, null);
    }

    private static void NewAttemptKeepsPendingDeadline()
    {
        var f = new Fixture();
        f.Join("first", 3);
        f.Join("first", 2);
        f.Advance(100);
        f.Shape.DropViewer("first");
        f.Advance(100);
        f.Join("replacement", 2);
        f.Expect(2520, 2160, 200);
        f.Advance(200);
        f.Expect(2160, 2160, null);
    }

    private static void NegotiationSwitchesTimingInBothDirections()
    {
        var f = new Fixture();
        f.Shape.UpdateViewer("page", 2, session: false);
        f.Shape.UpdateViewer("page", 3, session: false);
        f.Expect(2520, 2520, null);
        f.Join("session", 2);
        f.Expect(2520, 2160, 400);
        f.Advance(400);
        f.Shape.DropViewer("session");
        f.Advance(1999);
        f.Expect(2160, 2160, 1);
        f.Advance(1);
        f.Expect(2520, 2520, null);
        f.Shape.UpdateViewer("page", 2, session: false);
        f.Expect(2160, 2160, null);
        f.Join("plain", null);
        f.Expect(1920, 1920, null);
        f.Shape.DropViewer("plain");
        f.Expect(2160, 2160, null);
    }

    private static void DropDeadlinesAreIndependent()
    {
        var f = TwoViewers();
        f.Join("middle", 2);
        f.Shape.DropViewer("square");
        f.Advance(500);
        f.Shape.DropViewer("middle");
        f.Expect(1920, 1920, 1500);
        f.Advance(1500);
        f.Expect(1920, 2160, 500);
        f.Advance(500);
        f.Expect(1920, 2520, 2000);
        f.Advance(2000);
        f.Expect(2520, 2520, null);
    }

    private static void IdleScreenKeepsWidthUntilFirstViewer()
    {
        var f = new Fixture();
        f.Join("first", 3);
        f.Shape.DropViewer("first");
        f.Advance(10_000);
        f.Expect(2520, 1920, null);
        f.Join("next", 2);
        f.Expect(2160, 2160, null);
        f.Shape.RemoveViewer("next");
        f.Join("third", 3);
        f.Expect(2520, 2520, null);
    }

    private static void FirstViewerRespectsUnexpiredDrop()
    {
        var f = new Fixture();
        f.Join("square", 1.5);
        f.Shape.DropViewer("square");
        f.Advance(1000);
        f.Join("wide", 3);
        f.Expect(1920, 1920, 1000);
        f.Advance(3000); // one late callback covers both expiry and the subsequent quiet period
        f.Expect(2520, 2520, null);
    }

    private static void HoldReleaseAndCancellation()
    {
        var f = TwoViewers();
        f.Shape.SetHeld("wide", true);
        f.Expect(1920, 1920, null);
        f.Join("square", 3);
        f.Advance(2000);
        f.Expect(1920, 2520, 3000);
        f.Shape.SetHeld("wide", false);
        f.Expect(2520, 2520, null);
        f.Shape.SetHeld("wide", true);
        f.Join("square", 1.5);
        f.Advance(400);
        f.Expect(2520, 1920, 3000);
        f.Join("square", 3);
        f.Expect(2520, 2520, null);
        f.Advance(3000);
        f.Expect(2520, 2520, null);
    }

    private static void HoldWaitIsBounded()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Shape.SetHeld("phone", true);
        f.Join("phone", 2);
        f.Advance(400);
        f.Expect(2520, 2160, 3000);
        f.Advance(2999);
        f.Expect(2520, 2160, 1);
        f.Advance(1);
        f.Expect(2160, 2160, null);
        f.Join("phone", 3);
        f.Advance(2000);
        f.Expect(2160, 2520, 3000);
        f.Advance(3000);
        f.Expect(2520, 2520, null);
    }

    private static void EarlyReleaseStillWaitsForQuiet()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Shape.SetHeld("phone", true);
        f.Join("phone", 2);
        f.Advance(200);
        f.Shape.SetHeld("phone", false);
        f.Expect(2520, 2160, 200);
        f.Advance(200);
        f.Expect(2160, 2160, null);
    }

    private static void HoldsOnDifferentViewers()
    {
        var f = TwoViewers();
        f.Shape.SetHeld("wide", true);
        f.Shape.SetHeld("square", true);
        f.Join("square", 3);
        f.Advance(2000);
        f.Shape.SetHeld("wide", false);
        f.Expect(1920, 2520, 3000);
        f.Advance(1000);
        f.Shape.SetHeld("square", false);
        f.Expect(2520, 2520, null);
    }

    private static void ChangingTargetDoesNotRestartHoldLimit()
    {
        var f = new Fixture();
        f.Join("phone", 3);
        f.Shape.SetHeld("phone", true);
        f.Join("phone", 2);
        f.Advance(400);
        f.Advance(2000);
        f.Join("phone", 1.5);
        f.Expect(2520, 1920, 1000);
        f.Advance(1000);
        f.Expect(1920, 1920, null);
    }

    private static void DroppingHeldViewerReleasesHold()
    {
        var f = TwoViewers();
        f.Join("square", 3);
        f.Shape.SetHeld("wide", true);
        f.Advance(2000);
        f.Shape.DropViewer("wide");
        f.Expect(2520, 2520, 2000);
        f.Shape.SetHeld("wide", true); // a late input record from a dropped viewer has no effect
        f.Join("wide", 3);
        f.Join("square", 1.5);
        f.Advance(400);
        f.Expect(1920, 1920, null);
    }

    private static void SixtyFourViewers()
    {
        var f = new Fixture();
        for (var i = 0; i < 63; i++) f.Join($"wide-{i}", 3);
        f.Expect(2520, 2520, null);
        f.Join("square", 1.5);
        f.Advance(400);
        f.Expect(1920, 1920, null);
        f.Shape.SetHeld("wide-62", true);
        f.Shape.DropViewer("square");
        f.Advance(2000);
        f.Advance(2000);
        f.Expect(1920, 2520, 3000);
        f.Shape.SetHeld("wide-62", false);
        f.Expect(2520, 2520, null);
        for (var i = 0; i < 63; i++) f.Shape.DropViewer($"wide-{i}");
        f.Advance(2000);
        f.Expect(2520, 1920, null);
        f.Join("fresh", 1.5);
        f.Expect(1920, 1920, null);
    }

    private static Fixture TwoViewers()
    {
        var f = new Fixture();
        f.Join("square", 1.5);
        f.Join("wide", 3);
        f.Expect(1920, 1920, null);
        return f;
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }

    private sealed class Fixture
    {
        private readonly Clock _clock = new();
        internal SessionShape Shape { get; }

        internal Fixture(int cap = StreamingSeatLaunch.DefaultMaxPresentationWidth)
            => Shape = new(cap, _clock);

        internal void Join(string id, double? aspect) => Assert(Shape.UpdateViewer(id, aspect), "valid viewer shape accepted");

        internal void Advance(int milliseconds)
        {
            _clock.Advance(milliseconds);
            Shape.Refresh();
        }

        internal void Expect(int width, int target, int? delayMs)
        {
            var expectedDelay = delayMs is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
            Assert(Shape.Width == width && Shape.TargetWidth == target && Shape.NextDelay == expectedDelay,
                $"expected width {width}, target {target}, next deadline {expectedDelay}; " +
                $"got width {Shape.Width}, target {Shape.TargetWidth}, next deadline {Shape.NextDelay}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
