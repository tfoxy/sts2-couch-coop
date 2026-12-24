using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using Godot;
using System.Text.Json;
using DecorFreeze = CouchCoop.Mod.Session.CouchCoopHeadlessVisualSuspender.DecorFreeze;

internal static class StreamDecorFreezeTests
{
    public static void Run()
    {
        var checks = 0;
        void Assert(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }
        foreach (var armed in new[] { false, true })
        foreach (var desired in new[] { false, true })
            Assert(CouchCoopStreamDecorFreeze.ShouldFreeze(armed, desired) == (armed && desired), "armed × desired");
        (bool Decor, bool Flipbooks)[] pageVotes = [(false, false), (false, true), (true, false), (true, true)];
        foreach (var armed in new[] { false, true })
        foreach (var isHeadedInstance in new[] { false, true })
        {
            Assert(CouchCoopBrowserServer.ComputeStreamClientDesired(armed, isHeadedInstance, []) == (false, false),
                "empty demand keeps native motion");
            foreach (var page in pageVotes)
            {
                var decor = armed && page.Decor;
                Assert(CouchCoopBrowserServer.ComputeStreamClientDesired(armed, isHeadedInstance, [page])
                    == (decor, decor && !isHeadedInstance && page.Flipbooks),
                    "one page can opt into decor on either instance and intent freeze on a headless instance");
                foreach (var other in pageVotes)
                {
                    var sharedDecor = decor && other.Decor;
                    Assert(CouchCoopBrowserServer.ComputeStreamClientDesired(armed, isHeadedInstance, [page, other])
                        == (sharedDecor, sharedDecor && !isHeadedInstance && page.Flipbooks && other.Flipbooks),
                        "every page must allow each freeze and a headed instance keeps native intent motion");
                }
            }
        }
        foreach (var intents in new[] { false, true })
        {
            Assert(CouchCoopStreamDecorFreeze.PolicyFor("NEnergyCounter", intents) == DecorFreeze.ProcessOnly, "orb slides stay live");
            Assert(CouchCoopStreamDecorFreeze.PolicyFor("NRestSiteFireVfx", intents) == DecorFreeze.WholeNode, "candle bound tweens stop");
            Assert(CouchCoopStreamDecorFreeze.PolicyFor("NStarCounter", intents) is null, "star count stays live");
            Assert(CouchCoopStreamDecorFreeze.PolicyFor("NIntent", intents) == (intents ? DecorFreeze.ProcessOnly : null),
                "only unanimous intent demand stops native glyph animation");
            Assert(CouchCoopStreamDecorFreeze.PolicyFor("Node2D", intents) is null, "unrelated nodes stay live");
            foreach (var type in new[] { "NEnergyCounter", "NRestSiteFireVfx", "NStarCounter", "NIntent", "Node2D" })
                Assert(CouchCoopStreamDecorFreeze.MayFreeze(type) || CouchCoopStreamDecorFreeze.PolicyFor(type, intents) is null,
                    "an added node that can freeze is never skipped");
            Assert(!CouchCoopStreamDecorFreeze.MayFreeze("Node2D"), "other added nodes are skipped at once");
        }
        foreach (var prior in new[] { false, true })
        {
            var saved = new FrozenNodeStates<bool>();
            saved.Remember(1, prior);
            saved.Remember(1, false);
            saved.Restore((id, process) => Assert(id == 1 && process == prior, "first process state survives until thaw"));
            Assert(saved.Count == 0, "thaw releases saved ids");
        }
        foreach (var prior in Enum.GetValues<Node.ProcessModeEnum>())
        {
            var saved = new FrozenNodeStates<Node.ProcessModeEnum>();
            saved.Remember(1, prior);
            saved.Remember(1, Node.ProcessModeEnum.Disabled);
            saved.Restore((id, mode) => Assert(mode == prior, "restore exact prior process mode"));
            Assert(saved.Count == 0, "saved modes clear on disarm");
        }
        Assert(!CouchCoopStreamDecorFreeze.Active, "no native activation means no replay permission");
        Assert(!CouchCoopStreamDecorFreeze.IntentsActive, "no native activation means no intent replay permission");
        foreach (var value in new bool?[] { null, false, true })
        {
            var envelope = new BrowserEnvelope("session", "test", StreamDecorFrozen: true, StreamIntentsFrozen: value);
            var json = BrowserJson.Serialize(envelope);
            Assert(BrowserJson.Deserialize<BrowserEnvelope>(json) == envelope,
                "effective intent state round-trips independently of the decor state");
            using var doc = JsonDocument.Parse(json);
            Assert(doc.RootElement.TryGetProperty("streamIntentsFrozen", out _) == value.HasValue, "effective intent state omission");
        }
        Console.WriteLine($"stream decor freeze: {checks} checks passed");
    }

    internal static void TargetsResolve()
    {
        if (CouchCoopStreamDecorFreeze.ResolveDirectIntentRefresh().ReturnType != typeof(Task))
            throw new InvalidOperationException("The typed direct intent refresh target must resolve.");
    }
}
