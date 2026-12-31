using CouchCoop.Mod.Session;
using Godot;
using static TestAssert.InvalidOperation;

internal static class SessionHandCaptureTests
{
    private const string Arm = "capture";
    private static readonly string FirstStream = new('a', 32);
    private static readonly string SecondStream = new('b', 32);
    private static readonly string ThirdStream = new('c', 32);

    public static void Run()
    {
        Action[] tests =
        [
            PosesUsePictureCoordinates,
            EachViewerGetsItsOwnPicture,
            AViewerCanRebindWhileAnotherContinues,
            AStreamHasOneNamedOwner,
            AFirstGrantMustBeFresh,
            ASelectedPictureSurvivesHistoryWrap,
            PauseDropsPendingPictures,
            LegacyViewerResumesItsOwnConnection,
            LegacyViewerWaitsForSoleOwnership,
            LegacyViewerWaitsForSoleConnection,
            () => LegacyViewerCannotInheritAnotherStream(ownerLeavesFirst: false),
            () => LegacyViewerCannotInheritAnotherStream(ownerLeavesFirst: true),
            LegacyViewerKeepsAnExpiredFirstSelectionBound,
            LegacyViewerCannotGuessAnAssociation,
            LegacyViewerCannotClaimAnEarlierConnection,
            LegacyViewerCannotClaimNamedConnection,
            NoSamplingWithoutViewers,
        ];
        foreach (var test in tests)
        {
            SessionHandCapture.Arm(Arm);
            try { test(); }
            finally { SessionHandCapture.Arm(null); }
        }
        Console.WriteLine($"SessionHandCaptureTests: {tests.Length} passed.");
    }

    private static void PosesUsePictureCoordinates()
    {
        static bool Near(Vector2 a, Vector2 b) => a.DistanceTo(b) < 0.01f;
        static bool SamePose(Transform2D a, Transform2D b) =>
            Near(a.Origin, b.Origin) && Near(a.X, b.X) && Near(a.Y, b.Y);

        var failures = new List<string>();
        var cases = 0;
        foreach (var (pictureWidth, x) in new[] { (1920, 426), (2340, 519), (2520, 559) })
        foreach (var (windowWidth, windowHeight) in new[] { (1920, 1080), (1280, 720), (2560, 1440), (pictureWidth, 1080) }.Distinct())
        {
            // Keep the aspect in the window, including the rounded content height and margin.
            var contentHeight = windowWidth * 1080 / pictureWidth;
            var window = new Transform2D(new(windowWidth / (float)pictureWidth, 0),
                new(0, contentHeight / 1080f), new(0, (windowHeight - contentHeight) / 2));
            foreach (var canvas in new[]
            {
                Transform2D.Identity,
                new Transform2D(new(2, 0), new(0, 0.5f), new(19, 98)),
            })
            {
                var viewport = window * canvas;
                var center = new Vector2(x, 1098);
                var drawn = new Transform2D(new(0.75f, 0.1f), new(-0.1f, 0.75f), center);
                var global = canvas.AffineInverse() * drawn;
                var pose = SessionHandCapture.PicturePose(canvas, global);
                var hitGlobal = global * new Transform2D(0, new(-15, -20));
                var hitPose = SessionHandCapture.PicturePose(canvas, hitGlobal);
                var bounds = (pose.AffineInverse() * hitPose) * new Rect2(Vector2.Zero, new(30, 40));
                var reticle = new Transform2D(0, new Vector2(123, 456));
                var evidence = SessionHandCapture.PicturePose(canvas, reticle);

                var label = $"{pictureWidth}x1080 in {windowWidth}x{windowHeight}, canvas={canvas.Origin}";
                if (!SamePose(pose, drawn) || !Near(pose * bounds.GetCenter(), center)
                    || !Near(bounds.Position, new(-15, -20)) || !Near(bounds.Size, new(30, 40))
                    || !SamePose(evidence, canvas * reticle))
                    failures.Add($"{label}: sent {pose.Origin}, drawn {center}");

                // Pin the old window-space centres from the real host. The receiver
                // compares against the drawn centre even when the window is stretched.
                var old = (viewport * global).Origin;
                if (windowWidth == 1920 && windowHeight == 1080 && pictureWidth == 2340)
                    Expect(Math.Round(old.X) == 426 && Math.Round(old.Y) == 998, "2340 window-space regression vector");
                if (windowWidth == 1920 && windowHeight == 1080 && pictureWidth == 2520)
                    Expect(Math.Round(old.X) == 426 && Math.Round(old.Y) == 965, "2520 window-space regression vector");
                cases++;
            }
        }
        Expect(failures.Count == 0, string.Join("\n", failures));
        Console.WriteLine($"Hand picture poses: {cases} window and canvas cases passed.");
    }

    private static readonly HandVisual Card = new(123, new object(), 21, 0, 0, true, 2,
        [0, 0, 30, 40], [1, 0, 0, 1, 0, 0], Hand: 20, InFan: true);
    private static readonly HandVisual Marker = Card with { Id = 124, Card = new object(), Evidence = true, Bits = 32 };

    private static void Sample(uint frame, long at = 0)
        => SessionHandCapture.Sample(frame, (prediction, continuity) =>
        {
            var card = Card with { Pose = [1, 0, 0, 1, frame, 0], Hand = continuity ? Card.Hand : 0 };
            return prediction ? [card, Marker] : [card];
        }, at);

    private static void Select(long connection, string stream, long sequence, uint frame, long at = 0)
        => SessionHandCapture.Selected(connection, stream, sequence, frame, at);

    private static void EachViewerGetsItsOwnPicture()
    {
        var aWakes = 0;
        var bWakes = 0;
        using var a = SessionHandCapture.Subscribe(Arm, () => aWakes++, new() { DragContinuity = true }, out var readA,
            prediction: () => true, streamIdentity: true);
        using var b = SessionHandCapture.Subscribe(Arm, () => bWakes++, new(), out var readB, streamIdentity: true);
        SessionHandCapture.Connected(11);
        SessionHandCapture.Connected(22);
        Sample(10);
        Sample(11);
        Select(11, FirstStream, 1, 10);
        Expect(readA() is null && readB() is null && aWakes == 0 && bWakes == 0, "unbound viewers get no selection");
        // A still game may never send another picture after the first receipt.
        Expect(a.Bind(FirstStream, 1), "first receipt binds the cached selection");
        Expect(readA() is { Frame: 10, Objects: [var card, var marker] } && card.Pose[4] == 10
            && card.Drag is { Held: false } && marker.Group is null && readB() is null,
            "the first viewer gets its own sampled flags and pose without a second picture");
        Expect(b.Bind(SecondStream, 1), "receipt before selection also binds");
        var aPicture = readA();
        var aSignals = aWakes;
        Select(22, SecondStream, 1, 11);
        Expect(readB() is { Frame: 11, Objects: [var other] } && other.Pose[4] == 11 && other.Drag is null
            && readA() == aPicture && aWakes == aSignals, "a selection wakes and publishes only its bound viewer");
        var bPicture = readB();
        var bSignals = bWakes;
        Select(11, FirstStream, 2, 11);
        Expect(readA()?.Frame == 11 && readB() == bPicture && bWakes == bSignals,
            "independent selections continue while both connections remain live");
        var current = readA();
        Expect(a.Bind(FirstStream, 1000) && readA() == current, "a repeated receipt keeps the existing grant");
        Select(11, FirstStream, 1, 10);
        Expect(readA() is null && readB() == bPicture && bWakes == bSignals,
            "a stale selection retires only the affected grant");
    }

    private static void AViewerCanRebindWhileAnotherContinues()
    {
        using var a = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readA, streamIdentity: true);
        using var b = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readB, streamIdentity: true);
        SessionHandCapture.Connected(11);
        SessionHandCapture.Connected(22);
        a.Bind(FirstStream, 0);
        b.Bind(SecondStream, 0);
        Sample(1);
        Select(11, FirstStream, 1, 1);
        Select(22, SecondStream, 1, 1);
        SessionHandCapture.Left(11);
        Expect(readA() is null && readB()?.Frame == 1, "only the departing stream loses its grant");
        SessionHandCapture.Connected(33);
        Sample(2);
        Select(22, SecondStream, 2, 2);
        Select(33, ThirdStream, 1, 2);
        Expect(readA() is null && readB()?.Frame == 2, "the new stream waits for its own receipt");
        Expect(a.Bind(ThirdStream, 1) && readA()?.Frame == 2, "a new ID starts a new sequence on the same subscription");
        Sample(3);
        Select(11, FirstStream, 2, 3);
        Select(33, ThirdStream, 2, 3);
        Expect(readA()?.Frame == 3 && readB()?.Frame == 2, "a retired connection cannot select for a new stream");
        a.Dispose();
        Expect(readA() is null && readB()?.Frame == 2, "disposing one viewer leaves the other subscribed");
        SessionHandCapture.Left(33);
        using var returned = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readReturned, streamIdentity: true);
        var returnedStream = new string('d', 32);
        SessionHandCapture.Connected(44);
        Sample(4);
        Select(44, returnedStream, 1, 4);
        Select(22, SecondStream, 3, 4);
        Expect(returned.Bind(returnedStream, 2) && readReturned()?.Frame == 4,
            "a returning subscription gets its first selected picture on a new connection");
        a.Dispose();
        Expect(readReturned()?.Frame == 4 && readB()?.Frame == 4, "a stale disposal cannot detach the returning viewer");
    }

    private static void AStreamHasOneNamedOwner()
    {
        using var a = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readA, streamIdentity: true);
        using var b = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readB, streamIdentity: true);
        SessionHandCapture.Connected(11);
        SessionHandCapture.Connected(22);
        Expect(a.Bind(FirstStream, 0) && b.Bind(SecondStream, 0), "two named streams bind");
        Sample(1);
        Select(11, FirstStream, 1, 1);
        Select(22, SecondStream, 1, 1);
        Expect(!b.Bind(FirstStream, 1) && readB() is null && readA()?.Frame == 1,
            "the original owner keeps the stream and the competing viewer loses its old grant");
        Sample(2);
        Select(11, FirstStream, 2, 2);
        Select(22, SecondStream, 2, 2);
        Expect(readA()?.Frame == 2 && readB() is null, "neither stream publishes to the rejected binding");
    }

    private static void AFirstGrantMustBeFresh()
    {
        using var a = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readA, streamIdentity: true);
        using var b = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readB, streamIdentity: true);
        SessionHandCapture.Connected(11);
        SessionHandCapture.Connected(22);
        Sample(1);
        Sample(2);
        Select(11, FirstStream, 1, 1);
        Select(11, FirstStream, 2, 2);
        Select(11, FirstStream, 1, 1);
        Select(22, SecondStream, 1, 1, 100);
        Expect(a.Bind(FirstStream, 499) && readA()?.Frame == 2, "binding consumes the newest selection at age 499 ms");
        Expect(b.Bind(SecondStream, 500) && readB() is null, "a receipt at age 500 ms cannot start refreshing old rows");
        Sample(3, 500);
        Select(22, SecondStream, 2, 3, 500);
        Expect(readB()?.Frame == 3, "a fresh selection can grant after an expired receipt");
        SessionHandCapture.Left(11);
        SessionHandCapture.Left(22);
        using var later = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readLater, streamIdentity: true);
        Sample(4, 500);
        SessionHandCapture.Connected(33);
        Select(33, ThirdStream, 1, 4, 500);
        SessionHandCapture.Left(33);
        Expect(later.Bind(ThirdStream, 501) && readLater() is null, "leaving drops even a fresh cached selection");
    }

    private static void ASelectedPictureSurvivesHistoryWrap()
    {
        using var a = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readA, streamIdentity: true);
        using var b = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readB, streamIdentity: true);
        SessionHandCapture.Connected(11);
        SessionHandCapture.Connected(22);
        Sample(5);
        Select(11, FirstStream, 1, 5);
        Select(22, SecondStream, 1, 5);
        Sample(69, 450);
        Expect(a.Bind(FirstStream, 499) && readA() is { Frame: 5, Objects: [var card] } && card.Pose[4] == 5,
            "a timely receipt still grants the selected picture after its history slot is overwritten");
        Expect(b.Bind(SecondStream, 500) && readB() is null,
            "a later sample cannot extend the selected picture's lifetime");
    }

    private static void PauseDropsPendingPictures()
    {
        using var viewer = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read, streamIdentity: true);
        SessionHandCapture.Connected(11);
        Sample(5);
        Select(11, FirstStream, 1, 5);
        viewer.Pause();
        Expect(viewer.Resume() && viewer.Bind(FirstStream, 1) && read() is null,
            "a receipt after access resumes cannot grant a picture selected before the pause");
        Sample(6, 2);
        Select(11, FirstStream, 2, 6, 2);
        Expect(read()?.Frame == 6, "the next selection grants a fresh picture after access resumes");
    }

    private static SessionRenderer OwnedRenderer()
    {
        var renderer = new SessionRenderer();
        Expect(renderer.Claim("legacy", false), "the viewer owns the renderer");
        return renderer;
    }

    private static void LegacyViewerResumesItsOwnConnection()
    {
        var renderer = OwnedRenderer();
        using var legacy = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readLegacy,
            ownership: (renderer, "legacy"));
        SessionHandCapture.Connected(11);
        Sample(1);
        Select(11, FirstStream, 1, 1);
        Expect(readLegacy()?.Frame == 1, "legacy receives the sole stream as before");
        Expect(renderer.Claim("named", false) && readLegacy()?.Frame == 1,
            "a new owner alone cannot suspend an established association");
        using var named = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readNamed, streamIdentity: true);
        SessionHandCapture.Connected(22);
        Expect(readLegacy() is null && named.Bind(SecondStream, 1), "sharing suspends the legacy viewer only");
        Sample(2);
        Select(11, FirstStream, 2, 2);
        Select(22, SecondStream, 1, 2);
        Expect(readLegacy() is null && readNamed()?.Frame == 2, "legacy cannot receive rows while sharing");
        SessionHandCapture.Left(22);
        Expect(readLegacy()?.Frame == 2 && readNamed() is null, "legacy resumes its latest picture on the same connection");
        renderer.Release("named");
        Sample(3);
        Select(11, FirstStream, 3, 3);
        Expect(readLegacy()?.Frame == 3, "legacy selections proceed after sharing ends");
        SessionHandCapture.Connected(33);
        SessionHandCapture.Left(11);
        Sample(4);
        Select(33, ThirdStream, 1, 4);
        Expect(readLegacy() is null, "legacy cannot switch to the remaining foreign connection");
    }

    private static void LegacyViewerWaitsForSoleOwnership()
    {
        foreach (var age in new[] { 499, 500 })
        {
            SessionHandCapture.Arm(Arm);
            var renderer = OwnedRenderer();
            using var viewer = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read,
                ownership: (renderer, "legacy"));
            Expect(renderer.Claim("other", parametersOnly: false), "an old page can join before the first selection");
            SessionHandCapture.Connected(11);
            Sample(1);
            Select(11, FirstStream, 1, 1);
            Sample(2);
            Select(11, FirstStream, 2, 2);
            Sample(66, 450);
            Expect(read() is null, "a second owner blocks adoption without a second subscription or connection");
            renderer.Release("other", age);
            Expect(age == 499 ? read()?.Frame == 2 : read() is null,
                "owner release grants only the newest fresh picture even after the history wraps");
            Sample(67, 501);
            Select(11, FirstStream, 3, 67, 501);
            Expect(read()?.Frame == 67, "a later selection can establish a grant after the cached one expires");
        }
    }

    private static void LegacyViewerWaitsForSoleConnection()
    {
        var renderer = OwnedRenderer();
        SessionHandCapture.Connected(11);
        SessionHandCapture.Connected(22);
        using var viewer = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read,
            ownership: (renderer, "legacy"));
        Sample(1);
        Select(22, SecondStream, 1, 1);
        SessionHandCapture.Left(11, 1);
        Expect(read() is null, "neither preexisting connection is eligible when only one remains");
        SessionHandCapture.Connected(33);
        Sample(2);
        Select(33, ThirdStream, 1, 2);
        Expect(read() is null, "a returning viewer waits while its previous connection closes");
        SessionHandCapture.Left(22, 499);
        Expect(read()?.Frame == 2, "closing the previous connection grants the new one without another picture");
    }

    private static void LegacyViewerCannotInheritAnotherStream(bool ownerLeavesFirst)
    {
        var renderer = new SessionRenderer();
        Expect(renderer.Claim("plain", false) && renderer.Claim("legacy", false), "C and B share the renderer");
        using var viewer = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read,
            ownership: (renderer, "legacy"));
        SessionHandCapture.Connected(11);
        Sample(17);
        Select(11, FirstStream, 1, 17);
        Expect(read() is null, "B cannot adopt C's delayed connection while C owns the view");
        SessionHandCapture.Connected(22);
        Sample(18);
        Select(22, SecondStream, 1, 18);
        if (ownerLeavesFirst) renderer.Release("plain", 1);
        SessionHandCapture.Left(22, 2);
        if (!ownerLeavesFirst) renderer.Release("plain", 3);
        var cached = read();
        Sample(19, 4);
        Select(11, FirstStream, 2, 19, 4);
        Expect(cached is null && read() is null,
            $"B cannot inherit C's cached or later picture after two candidates (owner leaves first: {ownerLeavesFirst})");
    }

    private static void LegacyViewerKeepsAnExpiredFirstSelectionBound()
    {
        using var viewer = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read,
            ownership: (OwnedRenderer(), "legacy"));
        SessionHandCapture.Connected(11);
        Sample(1);
        Select(11, FirstStream, 1, 1, 500);
        Expect(read() is null, "a first selection at 500 ms cannot publish expired rows");
        SessionHandCapture.Left(11, 501);
        SessionHandCapture.Connected(22);
        Sample(2, 502);
        Select(22, SecondStream, 1, 2, 503);
        Expect(read() is null, "an expired first selection still prevents adoption of a replacement connection");
    }

    private static void LegacyViewerCannotGuessAnAssociation()
    {
        var renderer = OwnedRenderer();
        using var early = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readEarly,
            ownership: (renderer, "legacy"));
        SessionHandCapture.Connected(11);
        Expect(renderer.Claim("shared", false), "a second viewer joins");
        SessionHandCapture.Connected(22);
        using var shared = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readShared,
            ownership: (renderer, "shared"));
        Sample(1);
        Select(11, FirstStream, 1, 1);
        SessionHandCapture.Left(22, 1);
        Sample(2);
        Select(11, FirstStream, 2, 2);
        Expect(readEarly() is null && readShared() is null, "the two owners still share the renderer");
        Expect(renderer.Claim("fresh", false), "a fresh viewer joins");
        using var fresh = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readFresh,
            ownership: (renderer, "fresh"));
        renderer.Release("legacy", 1);
        renderer.Release("shared", 1);
        Sample(3);
        Select(11, FirstStream, 3, 3);
        Expect(readFresh() is null, "a fresh subscription cannot adopt an already live stream");
        SessionHandCapture.Left(11);
        SessionHandCapture.Connected(33);
        Sample(4);
        Select(33, ThirdStream, 1, 4);
        Expect(readFresh()?.Frame == 4 && readEarly() is null && readShared() is null,
            "only the sole remaining owner can associate the new stream");
    }

    private static void LegacyViewerCannotClaimAnEarlierConnection()
    {
        // A layer C device has a picture connection but no subscription.
        foreach (var earlierLeavesFirst in new[] { false, true })
        {
            SessionHandCapture.Arm(Arm);
            var renderer = OwnedRenderer();
            Expect(renderer.Claim("plain", false), "layer C still owns the renderer");
            SessionHandCapture.Connected(11);
            using var legacy = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read,
                ownership: (renderer, "legacy"));
            Sample(1);
            Select(11, FirstStream, 1, 1);
            Expect(read() is null, "a legacy viewer cannot claim a layer C connection that predates its subscription");
            SessionHandCapture.Connected(22);
            Sample(2);
            Select(22, SecondStream, 1, 2);
            Expect(read() is null, "overlapping connections cannot establish ownership");
            SessionHandCapture.Left(earlierLeavesFirst ? 11 : 22);
            Sample(3);
            Select(earlierLeavesFirst ? 22 : 11, earlierLeavesFirst ? SecondStream : FirstStream, 2, 3);
            Expect(read() is null, "neither departure order grants the remaining stream");
        }

        SessionHandCapture.Arm(Arm);
        SessionHandCapture.Connected(11);
        using var returned = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readReturned,
            ownership: (OwnedRenderer(), "legacy"));
        SessionHandCapture.Left(11);
        SessionHandCapture.Connected(22);
        Sample(1);
        Select(22, SecondStream, 1, 1);
        Expect(readReturned()?.Frame == 1, "a rejoining viewer can bind once the old connection has closed");
    }

    internal static void LegacyViewerCannotClaimNamedConnection()
    {
        foreach (var namedLeavesFirst in new[] { false, true })
        {
            SessionHandCapture.Arm(Arm);
            var renderer = new SessionRenderer();
            Expect(renderer.Claim("named", false), "the named viewer owns the renderer");
            using var named = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readNamed, streamIdentity: true);
            SessionHandCapture.Connected(11);
            named.Bind(FirstStream, 0);
            Sample(1);
            Select(11, FirstStream, 1, 1);
            Expect(renderer.Claim("legacy", false), "the legacy viewer joins the named viewer");
            using var legacy = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var readLegacy,
                ownership: (renderer, "legacy"));
            // The legacy descriptor has yet to reach its receiver. Only the named stream is live.
            Sample(2);
            Select(11, FirstStream, 2, 2);
            Expect(readNamed()?.Frame == 2 && readLegacy() is null,
                "a new legacy subscription cannot claim the named viewer's sole connection");
            SessionHandCapture.Connected(22);
            Sample(3);
            Select(22, SecondStream, 1, 3);
            Expect(readLegacy() is null, "legacy gets no rows while both connections exist");
            SessionHandCapture.Left(namedLeavesFirst ? 11 : 22);
            Sample(4);
            Select(namedLeavesFirst ? 22 : 11, namedLeavesFirst ? SecondStream : FirstStream, namedLeavesFirst ? 2 : 3, 4);
            Expect(readLegacy() is null && (namedLeavesFirst ? readNamed() is null : readNamed()?.Frame == 4),
                "either departure order leaves an ambiguous legacy association unbound");
        }
    }

    private static void NoSamplingWithoutViewers()
    {
        var calls = 0;
        void Capture() => SessionHandCapture.Sample(1, (_, _) => { calls++; return [Card]; }, 0);
        SessionHandCapture.Connected(11);
        Capture();
        Select(11, FirstStream, 1, 1);
        Expect(calls == 0, "capture is dormant before the first viewer");
        using var viewer = SessionHandCapture.Subscribe(Arm, () => { }, new(), out var read, streamIdentity: true);
        Capture();
        Expect(viewer.Bind(FirstStream, 1) && read() is null && calls == 1,
            "an unwatched selection was never saved for a later viewer");
        viewer.Dispose();
        Capture();
        Expect(calls == 1, "capture is dormant after the last viewer leaves");
    }
}
