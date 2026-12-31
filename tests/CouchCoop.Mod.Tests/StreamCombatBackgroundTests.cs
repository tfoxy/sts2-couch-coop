using System.Reflection;
using CouchCoop.Mod.Session;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using static TestAssert.InvalidOperation;

internal static class StreamCombatBackgroundTests
{
    private static readonly int[] WideWidths = [2340, 2400, 2520];

    internal static void Run()
    {
        Action[] tests =
        [
            TargetsResolve,
            CoversBothEdgesWithTheSmallestScale,
            StandardWidthsKeepTheGamesValue,
            InactiveHooksNeverReadGameState,
            WideThenStandardGivesTheGamesValueBack,
            RepeatedSizingDoesNotAddUp,
            TheGamesNewValueReplacesTheRememberedOne,
            FreedBackgroundsAreIgnored,
        ];
        foreach (var test in tests) test();
        Console.WriteLine($"StreamCombatBackgroundTests: {tests.Length} passed.");
    }

    internal static void TargetsResolve()
    {
        var change = StreamCombatBackgroundPatch.ResolveWindowChange();
        Assert(change is { IsStatic: false } && change.DeclaringType == typeof(NCombatSceneContainer)
            && change.ReturnType == typeof(void) && change.GetParameters().Length == 0,
            "the resize hook targets the scene container's window change");
        var ready = StreamCombatBackgroundPatch.ResolveReady();
        Assert(ready is { IsStatic: false, IsPublic: true } && ready.DeclaringType == typeof(NCombatRoom)
            && ready.GetParameters().Length == 0, "the entry hook targets the typed combat room ready override");
    }

    private static void CoversBothEdgesWithTheSmallestScale()
    {
        var leftDecided = 0;
        var rightDecided = 0;
        foreach (var width in WideWidths)
        foreach (var camera in new[] { 0.8f, 0.87f, 1f })
        foreach (var offset in new[] { new Vector2(0, 0), new Vector2(100, -40), new Vector2(-100, 40) })
        {
            var node = new Backdrop(width, camera, offset);
            var scale = StreamCombatBackgroundPatch.Cover(0.9f, node.Parent, node.Position, node.Pivot, width);
            var (left, right) = node.Edges(scale);
            var label = $"width {width}, camera {camera}, offset {offset.X}, scale {scale}";
            Assert(left <= 0.01f && right >= width - 0.01f, $"{label} covers {left}..{right}");
            Assert(scale >= 0.9f, $"{label} is never below the game's value");
            if (scale == 0.9f) continue;
            if (Math.Abs(left) < 0.01f) leftDecided++;
            else if (Math.Abs(right - width) < 0.01f) rightDecided++;
            else Assert(false, $"{label} is not the smallest: {left}..{right}");
        }
        Assert(leftDecided > 0 && rightDecided > 0, "either edge can decide");
        var covered = new Backdrop(2340, 1, default);
        Assert(StreamCombatBackgroundPatch.Cover(1, covered.Parent, covered.Position, covered.Pivot, 2340) == 1,
            "a picture already covered keeps the game's value");
        var pivoted = new Backdrop(2520, 0.87f, default) { Pivot = new Vector2(200, 0) };
        var grown = StreamCombatBackgroundPatch.Cover(0.9f, pivoted.Parent, pivoted.Position, pivoted.Pivot, 2520);
        var edges = pivoted.Edges(grown);
        Assert(edges.Left <= 0.01f && edges.Right >= 2519.99f
            && Math.Min(Math.Abs(edges.Left), Math.Abs(edges.Right - 2520)) < 0.01f,
            $"the node's own pivot is part of the sizing: {edges.Left}..{edges.Right}");
    }

    private static void StandardWidthsKeepTheGamesValue()
    {
        var node = new Backdrop(1920, 0.8f, new Vector2(400, 0));
        foreach (var width in new[] { 0, 1080, 1920 })
            Assert(StreamCombatBackgroundPatch.Cover(0.9f, node.Parent, node.Position, node.Pivot, width) == 0.9f,
                "16:9 and narrower are the game's own");
        var f = new Fixture();
        foreach (var width in new[] { 0, 1080, 1920 })
        {
            f.Presentation.SetStreamWidth(width);
            f.Placement.Register(f.Node);
        }
        Assert(f.Node.Reads == 0 && f.Node.Writes == 0, "a standard stream never touches the background");
    }

    private static void InactiveHooksNeverReadGameState()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var change = typeof(StreamCombatBackgroundPatch).GetMethod("AfterWindowChange", flags)!
            .CreateDelegate<Action<NCombatSceneContainer>>();
        var ready = typeof(StreamCombatBackgroundPatch).GetMethod("AfterReady", flags)!
            .CreateDelegate<Action<NCombatRoom>>();
        foreach (var width in new[] { 0, 1080, 1920 })
        {
            StreamCombatBackgroundPatch.SetWidth(width);
            change(null!); // Any game or engine access fails in this game-free runner.
            ready(null!);
        }
    }

    private static void WideThenStandardGivesTheGamesValueBack()
    {
        foreach (var game in new[] { 0.9f, 1f })
        {
            var f = new Fixture();
            f.Node.Scale = Vector2.One * game;
            f.Presentation.SetStreamWidth(2520);
            Assert(f.Node.Scale.X > game && f.Node.Scale.X == f.Node.Scale.Y, "the background grows evenly");
            f.Presentation.SetStreamWidth(1920);
            Assert(f.Node.Scale == Vector2.One * game, "going back gives the game's own value");
        }
    }

    private static void RepeatedSizingDoesNotAddUp()
    {
        var f = new Fixture();
        f.Presentation.SetStreamWidth(2520);
        var widest = f.Node.Scale;
        f.Presentation.SetStreamWidth(2520);
        f.Placement.Register(f.Node);
        Assert(f.Node.Scale == widest && f.Node.Reads == 1, "a second pass starts from the game's value");
        f.Presentation.SetStreamWidth(2340);
        var narrower = f.Node.Scale;
        var fresh = new Fixture();
        fresh.Presentation.SetStreamWidth(2340);
        Assert(narrower == fresh.Node.Scale && narrower.X < widest.X && f.Node.Reads == 1,
            "a smaller width shrinks back without compounding");
        f.Presentation.SetStreamWidth(1920);
        Assert(f.Node.Scale == Vector2.One * 0.9f, "the first value survives every change");
    }

    private static void TheGamesNewValueReplacesTheRememberedOne()
    {
        var f = new Fixture();
        f.Node.Scale = Vector2.One; // A fight entered without a change of size.
        f.Presentation.SetStreamWidth(2340);
        // The game writes its own value at the next change of size.
        f.Node.Scale = Vector2.One * 0.9f;
        f.Placement.Forget(f.Node);
        f.Placement.Register(f.Node);
        Assert(f.Node.Scale.X > 0.9f, "the wide sizing is applied over the game's new value");
        f.Presentation.SetStreamWidth(1920);
        Assert(f.Node.Scale == Vector2.One * 0.9f, "the newest value of the game is restored, never ours");
    }

    private static void FreedBackgroundsAreIgnored()
    {
        var f = new Fixture();
        f.Presentation.SetStreamWidth(2340);
        f.Node.Valid = false;
        var writes = f.Node.Writes;
        f.Placement.Register(f.Node);
        var next = new Backdrop(2340, 0.87f, default);
        f.Placement.Register(next);
        f.Presentation.SetStreamWidth(1920);
        Assert(f.Node.Writes == writes && next.Writes == 2, "a freed room is neither sized nor restored");
    }

    // The combat scene's layout: the scene container scales by the camera about a fixed pivot and moves by the
    // camera offset; the background's origin sits 23 units right of its middle.
    private sealed class Backdrop
    {
        private static readonly Vector2 ScenePivot = new(960, 540);
        internal readonly Transform2D Parent;
        internal readonly Vector2 Position;
        internal Vector2 Pivot;
        internal Vector2 Scale = Vector2.One * 0.9f;
        internal bool Valid = true;
        internal int Reads;
        internal int Writes;

        internal Backdrop(int width, float camera, Vector2 offset)
        {
            Parent = new Transform2D(new Vector2(camera, 0), new Vector2(0, camera),
                offset + ScenePivot * (1 - camera));
            Position = new Vector2(width / 2f + 23, 540);
        }

        internal (float Left, float Right) Edges(float scale)
        {
            float At(float x) => (Parent * (Position + Pivot + (new Vector2(x, 0) - Pivot) * scale)).X;
            return (At(-StreamCombatBackgroundPatch.ArtWidth / 2), At(StreamCombatBackgroundPatch.ArtWidth / 2));
        }
    }

    private sealed class Fixture
    {
        internal readonly Backdrop Node = new(2340, 0.87f, default);
        internal readonly StreamCombatBackgroundPatch.Placement<Backdrop> Placement;
        internal readonly HeadlessViewportConfigurator.Presentation Presentation;

        internal Fixture()
        {
            Placement = new(node => node.Valid, node =>
            {
                Assert(node.Valid, "never read a freed node");
                node.Reads++;
                return node.Scale;
            }, (node, scale) =>
            {
                Assert(node.Valid, "never write a freed node");
                node.Writes++;
                node.Scale = scale;
            }, (node, game, width) =>
                StreamCombatBackgroundPatch.Cover(game, node.Parent, node.Position, node.Pivot, width));
            HeadlessViewportConfigurator.Presentation? presentation = null;
            presentation = new((_, _) => true, wide =>
            {
                Placement.SetWidth(wide ? presentation!.StreamWidth : 1920);
                if (wide) Placement.Register(Node);
            });
            Presentation = presentation;
        }
    }
}
