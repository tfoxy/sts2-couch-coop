using System.Reflection;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal static class RenderStreamItemTaggerTests
{
    // The prediction trace's generator (client-guest/trace) writes scenes by group name, outside this program.
    // It must use the names the tagger publishes, every one of them.
    private static void PredictionTraceNamesTheSameGroups()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "client-guest", "trace", "groups.ts")))
            root = root.Parent;
        Expect(root is not null, "the prediction trace's group names are in the repository");
        var traced = System.Text.RegularExpressions.Regex
            .Matches(File.ReadAllText(Path.Combine(root!.FullName, "client-guest", "trace", "groups.ts")),
                "const RS_GROUP_\\w+ = \"(\\w+)\"")
            .Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal).ToArray();
        var published = typeof(RenderStreamItemTagger)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.Name.EndsWith("Group", StringComparison.Ordinal))
            .Select(field => (string)field.GetRawConstantValue()!).Order(StringComparer.Ordinal).ToArray();
        Expect(published.Length > 0 && traced.SequenceEqual(published),
            "the prediction trace and the item tagger name the same groups");
    }

    public static void Run()
    {
        PredictionTraceNamesTheSameGroups();
        Action[] tests =
        [
            StrictCardGlowRegistration,
            CardGlowFollowsTreeAndArm,
            CardGlowRetriesOnSlotRelease,
            PooledCardGroupsFollowItsParentContext,
            CreatureGroupsAreRemovedOutsideTheirContext,
            CombatBackgroundNeedsItsMount,
            EventBackgroundUsesOnlyTheOuterScene,
            MerchantBackgroundExcludesTheInventory,
            MapAndMenuHaveNoRoomBackground,
            BackgroundWithInputStaysLive,
            ReplacementClearsOnlyOwnedGroups,
            RepeatedEntryKeepsUnchangedGroups,
            WindowedHostNeverStreamingInstallsNoObservers,
            WindowedHostKeepsTipOwnerHookBetweenStreams,
            AttachmentOwnsObserversExactlyOnce,
            HeadlessCaptureKeepsStartupObservers,
            FailedObserverInstallRollsBackAndCanRetry,
            DetachedRewardTrackingIsDisabled
        ];
        foreach (var test in tests) test();
        Console.WriteLine($"RenderStreamItemTaggerTests: {tests.Length} passed.");
    }

    private static void StrictCardGlowRegistration()
    {
        var queries = 0;
        bool Supported() { queries++; return true; }
        Assert(!RenderStreamCardGlow.Enabled(null, Supported)
            && !RenderStreamCardGlow.Enabled("legacy", Supported) && queries == 0,
            "legacy capture never probes the static texture API");
        Assert(!RenderStreamCardGlow.Enabled("parametersOnly", () => false)
            && RenderStreamCardGlow.Enabled("parametersOnly", Supported),
            "only a strict capture with host support gets the still");

        const string path = "res://shaders/card_ripple.gdshader";
        const string type = "NCardHighlight";
        Assert(RenderStreamCardGlow.Registration("TextureRect", path, 1, 2, 3) is null
            && RenderStreamCardGlow.Registration(type, null, 1, 2, 3) is null
            && RenderStreamCardGlow.Registration(type, "res://other/card_ripple.gdshader", 1, 2, 3) is null,
            "both the highlight node type and the authored shader must match");
        foreach (var shader in new[] { path, "uid://bikvsfwlbp43n" })
        {
            var row = RenderStreamCardGlow.Registration(type, shader, 1, ulong.MaxValue, 3)!;
            Assert((ulong)row["object_id"] == 1 && (ulong)row["material_id"] == ulong.MaxValue
                && (ulong)row["texture_id"] == 3, "instance IDs stay integral");
            Assert((int)row["x"] == 0 && (int)row["y"] == 0
                && (int)row["width"] == 759 && (int)row["height"] == 951,
                "the still covers the node-local box");
            Assert((string)row["opacity_param"] == "width" && (double)row["opacity_min"] == 0.005f
                && (double)row["opacity_full"] == 0.075f && row.Count == 10,
                "mirror width controls opacity and no tint overrides cyan, gold or red");
        }
        var omit = RenderStreamCardGlow.Registration(type, path, 1, 2, null)!;
        Assert((ulong)omit["texture_id"] == 0, "a missing still suppresses the raw distance field");

        using var stream = typeof(RenderStreamCardGlow).Assembly.GetManifestResourceStream(RenderStreamCardGlow.Resource);
        Assert(stream is not null, "the mod embeds the existing still");
        Span<byte> header = stackalloc byte[26];
        stream!.ReadExactly(header);
        Assert(header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[16..]) == 759
            && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[20..]) == 951
            && header[24] == 8 && header[25] == 6, "the embedded still is a 759x951 RGBA PNG");
    }

    private static void CardGlowRetriesOnSlotRelease()
    {
        var work = new Queue<Action>();
        var bindings = new CardGlowBindings(work.Enqueue);
        var attempts = new List<ulong>();
        var occupied = false;
        bindings.Start(id =>
        {
            attempts.Add(id);
            if (id == 2) return GlowRegistration.Rejected;
            if (occupied) return GlowRegistration.Full;
            occupied = true;
            return GlowRegistration.Accepted;
        }, _ => occupied = false);
        bindings.Enter(1);
        work.Dequeue()();
        bindings.Enter(2);
        bindings.Enter(3);
        bindings.Enter(4);
        work.Dequeue()();
        Assert(work.Count == 0, "a full registry does not poll");
        attempts.Clear();
        bindings.Exit(3);
        bindings.Exit(1);
        work.Dequeue()();
        Assert(attempts.SequenceEqual(new ulong[] { 4 }), "retry only still-present capacity failures");
        bindings.Enter(5);
        work.Dequeue()();
        bindings.Exit(4);
        bindings.Stop();
        attempts.Clear();
        work.Dequeue()();
        Assert(attempts.Count == 0, "disarm cancels a scheduled capacity retry");
    }

    private static void CardGlowFollowsTreeAndArm()
    {
        var work = new Queue<Action>();
        var bound = new List<ulong>();
        var removed = new List<ulong>();
        var bindings = new CardGlowBindings(work.Enqueue);
        void Start() => bindings.Start(id => { bound.Add(id); return id == 9 ? GlowRegistration.Rejected : GlowRegistration.Accepted; }, removed.Add);
        bindings.Enter(1);
        Assert(work.Count == 0, "no material work before strict arm");
        Start();
        bindings.Enter(2);
        bindings.Exit(2);
        bindings.Enter(9);
        Assert(work.Count == 1, "initial scan and additions share one deferred batch");
        work.Dequeue()();
        Assert(bound.Count == 2 && bound.Contains(1) && bound.Contains(9), "removed candidates are skipped");
        bindings.Exit(9);
        bindings.Exit(1);
        bindings.Enter(1);
        work.Dequeue()();
        Assert(removed.SequenceEqual(new ulong[] { 1 }) && bound.Last() == 1,
            "only accepted registrations are removed, pooled nodes resolve again");
        bindings.Enter(3);
        bindings.Stop(captureCleared: true);
        Assert(removed.Count == 1, "disarmed never re-enters capture");
        Start();
        bound.Clear();
        work.Dequeue()();
        Assert(bound.Count == 0, "an earlier arm's deferred work cannot bind a reused ID");
        work.Dequeue()();
        Assert(bound.Count == 2 && bound.Contains(1) && bound.Contains(3),
            "a headless rearm uses all live candidates");
        bindings.Stop();
        bindings.Clear();
        Start();
        Assert(work.Count == 0, "detachment forgets the previous tree");
    }

    private static void WindowedHostNeverStreamingInstallsNoObservers()
    {
        var installs = 0;
        var removes = 0;
        var helpers = new RenderStreamCaptureHelpers(true, () => installs++, () => removes++, () => { });
        helpers.Start();
        helpers.Start();
        helpers.SetAttached(false);
        Assert(!helpers.Installed && installs == 0 && removes == 0,
            "a windowed host with no stream request never installs node or frame observers");
    }

    private static void WindowedHostKeepsTipOwnerHookBetweenStreams()
    {
        var tipOwnerInstalls = 0;
        var tipOwnerInstalled = false;
        var observers = false;
        var helpers = new RenderStreamCaptureHelpers(true, () => observers = true, () => observers = false,
            () => { tipOwnerInstalls++; tipOwnerInstalled = true; });
        helpers.Start();
        helpers.Start();
        Assert(tipOwnerInstalled && tipOwnerInstalls == 1 && !helpers.Installed && !observers,
            "windowed startup installs the tip-owner creation hook once without node or frame observers");
        helpers.SetAttached(false);
        Assert(tipOwnerInstalled && tipOwnerInstalls == 1 && !helpers.Installed,
            "a never-attached host keeps the tip-owner hook");
        helpers.SetAttached(true);
        helpers.SetAttached(false);
        helpers.Start();
        Assert(tipOwnerInstalled && tipOwnerInstalls == 1 && !helpers.Installed && !observers,
            "detaching removes observers but keeps the tip-owner hook installed once for later streams");
    }

    private static void AttachmentOwnsObserversExactlyOnce()
    {
        var installs = 0;
        var removes = 0;
        var helpers = new RenderStreamCaptureHelpers(true, () => installs++, () => removes++, () => { });
        helpers.Start();
        helpers.SetAttached(true);
        helpers.SetAttached(true);
        Assert(helpers.Installed && installs == 1 && removes == 0, "attach installs observers once");
        helpers.SetAttached(false);
        helpers.SetAttached(false);
        Assert(!helpers.Installed && removes == 1, "detach removes observers once");
        helpers.SetAttached(true);
        Assert(helpers.Installed && installs == 2, "reattach reinstalls observers and adopts current nodes");
    }

    private static void HeadlessCaptureKeepsStartupObservers()
    {
        var installs = 0;
        var helpers = new RenderStreamCaptureHelpers(false, () => installs++,
            () => throw new Exception("headless observers must stay installed"), () => { });
        helpers.Start();
        helpers.Start();
        helpers.SetAttached(false);
        helpers.SetAttached(true);
        Assert(helpers.Installed && installs == 1, "headless host and seat keep their startup observers");
    }

    private static void FailedObserverInstallRollsBackAndCanRetry()
    {
        var attempts = 0;
        var removes = 0;
        var helpers = new RenderStreamCaptureHelpers(true, () =>
        {
            if (++attempts == 1) throw new InvalidOperationException("install failure");
        }, () => removes++, () => { });
        try { helpers.SetAttached(true); throw new Exception("install failure must propagate"); }
        catch (InvalidOperationException) { }
        Assert(!helpers.Installed && removes == 1, "failed installation removes partial observers");
        helpers.SetAttached(true);
        Assert(helpers.Installed && attempts == 2, "a later request can retry the installation");
    }

    private static void DetachedRewardTrackingIsDisabled()
    {
        Assert(!StreamCardRewardPlacementPatch.CanTrack(true, false),
            "detached windowed capture does no reward-node or tween bookkeeping");
        Assert(StreamCardRewardPlacementPatch.CanTrack(true, true), "attached host tracks rewards");
        Assert(StreamCardRewardPlacementPatch.CanTrack(false, false)
            && StreamCardRewardPlacementPatch.CanTrack(false, true), "headless reward tracking is unchanged");
    }

    // The runner has no native engine. Replay the facts from the same pooled card's tree entries,
    // keeping its group storage across each move rather than testing isolated GroupsFor calls.
    private static void PooledCardGroupsFollowItsParentContext()
    {
        var groups = new HashSet<string> { "game_card" };
        void Enter(bool rewardAncestor) => Replace(new("Card", "NCard", null, null, rewardAncestor), groups);

        Enter(rewardAncestor: true);
        Assert(groups.SetEquals(["game_card", RenderStreamItemTagger.CardRewardCardGroup]),
            "a card entering the reward screen gains its role");
        Enter(rewardAncestor: false);
        Assert(groups.SetEquals(["game_card"]), "the same card entering a hand holder loses its reward role");
        Enter(rewardAncestor: true);
        Assert(groups.SetEquals(["game_card", RenderStreamItemTagger.CardRewardCardGroup]),
            "the pooled card regains its role when returned to rewards");
    }

    private static void CreatureGroupsAreRemovedOutsideTheirContext()
    {
        var groups = new HashSet<string>();
        Replace(new("HealthBar", "Control", "Creature", "res://scenes/combat/creature.tscn", false), groups);
        Assert(groups.Contains(RenderStreamItemTagger.CreatureHudGroup), "a creature HUD is tagged");
        Replace(new("HealthBar", "Control", "Other", null, false), groups);
        Assert(groups.Count == 0, "parent-derived groups disappear outside their context");
    }

    // Exercise the mounting and input checks without a native scene tree. Pin the opt-in group
    // independently of the hosted page's group table.
    private const string BackgroundGroup = "scenewire_background_root";
    private static readonly RenderStreamBackground.InputFacts TextureRect = new(Filter: Godot.Control.MouseFilterEnum.Pass);

    private sealed class Item(string name, string? scene = null, RenderStreamBackground.InputFacts? input = null)
    {
        private readonly string _name = name;
        private readonly string? _scene = scene;
        private readonly RenderStreamBackground.InputFacts _input = input ?? new(Filter: Godot.Control.MouseFilterEnum.Stop);
        public HashSet<string> Groups { get; } = [];
        private readonly List<Item> _children = [];
        private Item? _parent;

        public Item Add(Item child)
        {
            _children.Add(child);
            child._parent = this;
            RenderStreamBackground.OnAdded(child, n => RenderStreamBackground.TakesInput(n._input),
                n => n._parent, n => n.Groups.Remove(BackgroundGroup));
            return child;
        }

        public bool Tagged()
        {
            var root = RenderStreamBackground.IsRoot(this, _name, n => n._scene, n => n._name,
                n => n._parent, n => n._children, n => RenderStreamBackground.TakesInput(n._input));
            Replace(new(_name, "Control", null, null, false, root), Groups);
            return Groups.Contains(BackgroundGroup);
        }
    }

    private static void CombatBackgroundNeedsItsMount()
    {
        const string scene = "res://scenes/backgrounds/underdocks/underdocks_background.tscn";
        var combat = new Item("CombatSceneContainer");
        var mount = combat.Add(new("BgContainer"));
        var root = mount.Add(new("Art", scene));
        var layer = root.Add(new("Layer", "res://scenes/backgrounds/underdocks/layers/underdocks_bg_01.tscn", TextureRect));
        combat.Add(new("Enemy", input: new(Button: true)));
        Assert(root.Tagged() && !mount.Tagged() && !combat.Tagged() && !layer.Tagged(),
            "combat tags the mounted scene alone, leaving targets live");
        Assert(!combat.Add(new("Other")).Add(new("Art", scene)).Tagged()
            && !new Item("Other").Add(new("BgContainer")).Add(new("Art", scene)).Tagged(),
            "both combat containers are required");
    }

    private static void EventBackgroundUsesOnlyTheOuterScene()
    {
        var room = new Item("Event");
        var root = room.Add(new("Backdrop", "res://scenes/events/background_scenes/neow.tscn"));
        var water = root.Add(new("Water", input: TextureRect));
        var nested = water.Add(new("Art", "res://scenes/events/background_scenes/tezcatara.tscn"));
        var choice = room.Add(new("Option", input: new(Button: true)));
        Assert(root.Tagged() && !nested.Tagged() && !choice.Tagged() && !room.Tagged(),
            "event options stay outside the one backdrop");
        Assert(!new Item("Props", "res://scenes/events/background_scenes/neow/props.tscn").Tagged(),
            "a nested path is not a backdrop scene");
    }

    private static void MerchantBackgroundExcludesTheInventory()
    {
        foreach (var scene in new[] { "merchant_room", "standard_merchant_room" })
        {
            var shop = new Item("Shop", $"res://scenes/rooms/{scene}.tscn");
            var container = shop.Add(new("SceneContainer"));
            var bg = container.Add(new("BgContainer"));
            var fire = bg.Add(new("Fire", input: TextureRect));
            var item = container.Add(new("Inventory", input: new(Button: true)));
            Assert(bg.Tagged() && !shop.Tagged() && !container.Tagged() && !fire.Tagged() && !item.Tagged(),
                "only the inline merchant background is tagged");
            Assert(!shop.Add(new("Other")).Add(new("BgContainer")).Tagged(), "shop mount must match the table");
        }
    }

    private static void MapAndMenuHaveNoRoomBackground()
    {
        var map = new Item("Map", "res://scenes/screens/map_screen.tscn");
        var mount = map.Add(new("SceneContainer")).Add(new("BgContainer"));
        Assert(!map.Tagged() && !mount.Tagged() && !mount.Add(new("MapPoint", input: new(Button: true))).Tagged(),
            "map art and destinations stay live even with matching container names");
        Assert(!new Item("MainMenu", "res://scenes/screens/main_menu.tscn").Tagged()
            && !new Item("Empty").Tagged(), "screens without a room backdrop have no role");
    }

    private static void BackgroundWithInputStaysLive()
    {
        RenderStreamBackground.InputFacts[] targets =
        [
            new(Button: true), new(Clickable: true), new(Focusable: true),
            new(Pickable: true), new(ProcessesInput: true)
        ];
        foreach (var target in targets)
        {
            var root = new Item("Backdrop", "res://scenes/events/background_scenes/neow.tscn");
            root.Groups.Add("foreign");
            Assert(root.Tagged(), "a decorative backdrop is eligible");
            var layer = root.Add(new("Layer", input: TextureRect));
            Assert(root.Groups.Contains(BackgroundGroup), "adding art keeps the backdrop tagged");
            layer.Add(new("Target", input: target));
            Assert(root.Groups.SetEquals(["foreign"]), $"inserting {target} clears only the ancestor's backdrop tag");
            Assert(!root.Tagged() && root.Groups.SetEquals(["foreign"]), $"a backdrop containing {target} stays live");
        }
    }

    private static void ReplacementClearsOnlyOwnedGroups()
    {
        var groups = typeof(RenderStreamItemTagger).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string) && field.Name.EndsWith("Group"))
            .Select(field => (string)field.GetRawConstantValue()!).ToHashSet();
        groups.UnionWith(["game_card", "other_mod", "couchcoop_rs_other_owner"]);
        Replace(new("Card", "NCard", null, null, false), groups);
        Assert(groups.SetEquals(["game_card", "other_mod", "couchcoop_rs_other_owner"]),
            "replacement clears every tagger-owned group and preserves all foreign groups");
    }

    private static void RepeatedEntryKeepsUnchangedGroups()
    {
        var groups = new HashSet<string> { RenderStreamItemTagger.HandHolderGroup };
        RenderStreamItemTagger.ReplaceGroups(new("Holder", "NHandCardHolder", null, null, false), groups.ToArray(),
            _ => throw new Exception("unchanged groups must not be re-added"),
            _ => throw new Exception("unchanged groups must not be removed"));
    }

    private static void Replace(RenderStreamItemTagger.ItemTagFacts facts, HashSet<string> groups) =>
        RenderStreamItemTagger.ReplaceGroups(facts, groups.ToArray(), group => groups.Add(group), group => groups.Remove(group));
}
