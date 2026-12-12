using CouchCoop.Mod;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;

internal static class CouchCoopModHelperTests
{
    public static void Run()
    {
        ResolvesOnceWithoutInvoking();
        MissingMemberDisablesFeatureOnce(null);
        MissingMemberDisablesFeatureOnce(typeof(MissingVersion));
        MissingMemberDisablesFeatureOnce(typeof(WrongReturnType));
        ThrowingMemberRemainsAvailable();
        DisplayPrefersModHelper();
        DisplayFallsBack(typeof(BlankVersion));
        DisplayFallsBack(typeof(NullVersion));
        DisplayFallsBack(typeof(ThrowingVersion));
        DisplayFallsBack(typeof(MissingVersion));
        SummarySurvivesFallbackFailures();
        Console.WriteLine("CouchCoopModHelperTests: 11 cases passed");
    }

    private static void ResolvesOnceWithoutInvoking()
    {
        var resolutions = 0;
        Version.Calls = 0;
        var adapter = new CouchCoopModHelper(() => { resolutions++; return typeof(Version); });
        adapter.EnsureAvailable();
        Assert(Version.Calls == 0, "setup checks metadata without calling the game");
        Assert(adapter.GetGameVersion() == "v0.115.0", "the public parameterless string overload returns the version");
        Assert(resolutions == 1 && Version.Calls == 1, "the type is resolved once and only reads invoke the member");
    }

    private static void MissingMemberDisablesFeatureOnce(Type? type)
    {
        var adapter = new CouchCoopModHelper(() => type);
        var logs = new List<string>();
        var compatibility = new CouchCoopFeatureCompatibility(logs.Add);
        Assert(!adapter.CanGetGameVersion && adapter.GetGameVersion() is null, "the expected member is unavailable");
        Assert(!compatibility.TryFeature("mod-helper", adapter.EnsureAvailable), "setup is unavailable");
        Assert(!compatibility.TryFeature("mod-helper", adapter.EnsureAvailable), "setup stays unavailable on retry");
        Assert(logs.Single().StartsWith("feature-disabled name=mod-helper reason=", StringComparison.Ordinal),
            "unavailable ModHelper logs once");
        Assert(compatibility.Summary("v0.114.0", "flat", false).EndsWith("disabled=[mod-helper]", StringComparison.Ordinal),
            "the summary accounts for the unavailable feature");
    }

    private static void ThrowingMemberRemainsAvailable()
    {
        var adapter = new CouchCoopModHelper(() => typeof(ThrowingVersion));
        adapter.EnsureAvailable();
        Assert(adapter.GetGameVersion() is null && adapter.CanGetGameVersion,
            "an invocation failure leaves the binding available and returns no version");
    }

    private static void DisplayPrefersModHelper()
    {
        var adapter = new CouchCoopModHelper(() => typeof(Version));
        Assert(CouchCoopMod.DisplayGameVersion(adapter, () => "capabilities", () => "cache") == "v0.115.0",
            "display prefers the ModHelper version");
    }

    private static void DisplayFallsBack(Type type)
    {
        var adapter = new CouchCoopModHelper(() => type);
        Assert(CouchCoopMod.DisplayGameVersion(adapter, () => "capabilities", () => "cache") == "capabilities",
            "display prefers the capability version when ModHelper has no usable result");
        Assert(CouchCoopMod.DisplayGameVersion(adapter, () => " \t", () => "cache") == "cache",
            "display uses the cache version when the capability version is blank");
    }

    private static void SummarySurvivesFallbackFailures()
    {
        var adapter = new CouchCoopModHelper(() => null);
        static string Unreadable() => throw new InvalidOperationException();
        Assert(CouchCoopMod.DisplayGameVersion(adapter, Unreadable, () => "cache", bestEffort: true) == "cache",
            "compatibility reporting falls back to cache when capabilities cannot be read");
        Assert(CouchCoopMod.DisplayGameVersion(adapter, Unreadable, Unreadable, bestEffort: true) is null,
            "compatibility reporting can continue when neither fallback can be read");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static class Version
    {
        internal static int Calls;

        public static string GetGameVersion()
        {
            Calls++;
            return "v0.115.0";
        }

        public static string GetGameVersion<T>() => throw new InvalidOperationException();
        public static string GetGameVersion(string value) => value;
    }

    private static class MissingVersion
    {
        public static string GetGameVersion(string value) => value;
        public static string GetGameVersion<T>() => throw new InvalidOperationException();
    }

    private static class WrongReturnType
    {
        public static object GetGameVersion() => "wrong signature";
    }

    private static class ThrowingVersion
    {
        public static string GetGameVersion() => throw new InvalidOperationException();
    }

    private static class BlankVersion
    {
        public static string GetGameVersion() => " \t";
    }

    private static class NullVersion
    {
        public static string? GetGameVersion() => null;
    }
}
