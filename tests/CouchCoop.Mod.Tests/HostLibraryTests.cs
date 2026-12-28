using CouchCoop.Mod.HostUi;

// The switch between the shared host library and the mod's own code: where the library is looked for, when the
// mod's own code runs instead, and that the handle is given back. The library is the real one, which this
// project's build puts beside the test assembly.
internal static class HostLibraryTests
{
    // The library this project's build put beside the tests. Every suite that runs on it asks here first.
    public static string RequireBuiltLibrary()
    {
        var built = HostLibrary.LibraryPath(AppContext.BaseDirectory);
        Expect(!OperatingSystem.IsWindows(),
            "this project builds no host library on Windows, so these tests need Linux or macOS");
        Expect(File.Exists(built), $"this project's build put the library at {built}");
        return built;
    }

    public static void Run()
    {
        var built = RequireBuiltLibrary();

        var temp = Directory.CreateTempSubdirectory("couch-host-tests-").FullName;
        try
        {
            BothLayouts(built, temp);
            TheOwnCodeRunsInstead(built, temp);
            GivenBackAtShutdown();
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Windows keeps a loaded library file; the OS clears the temporary folder.
            }
        }

        Console.WriteLine("HostLibraryTests: ok");
    }

    private static void BothLayouts(string built, string temp)
    {
        var root = Path.Combine(temp, "payload");
        Install(built, root);

        foreach (var assemblyDirectory in new[] { root, Path.Combine(root, "lanes", "v0.111.1") })
        {
            var logs = new List<string>();
            var library = new HostLibrary(assemblyDirectory, null, logs.Add);
            Expect(HostLibrary.LibraryPath(assemblyDirectory) == HostLibrary.LibraryPath(root),
                $"a release lane looks below the payload root: {assemblyDirectory}");
            Expect(library.Available, $"loads from {assemblyDirectory}: {string.Join(" | ", logs)}");
            Expect(library.TryCall("""{"addresses":{}}""", out var response), "and answers");
            Expect(response.StartsWith("""{"addresses":""", StringComparison.Ordinal), $"with addresses: {response}");
            Expect(logs.Count == 1 && logs[0].StartsWith("host-library loaded abi=1 ", StringComparison.Ordinal),
                $"logs the load once: {string.Join(" | ", logs)}");
            library.Release();
        }
    }

    private static void TheOwnCodeRunsInstead(string built, string temp)
    {
        var empty = Path.Combine(temp, "empty");
        Directory.CreateDirectory(empty);
        ExpectOwnCode(new HostSetup(empty, null, 1), "reason=missing");

        var junk = Path.Combine(temp, "junk");
        var junkPath = HostLibrary.LibraryPath(junk);
        Directory.CreateDirectory(Path.GetDirectoryName(junkPath)!);
        File.WriteAllText(junkPath, "this is not a library\n");
        ExpectOwnCode(new HostSetup(junk, null, 1), "reason=load-failed");

        var good = Path.Combine(temp, "abi");
        Install(built, good);
        ExpectOwnCode(new HostSetup(good, null, 2), "reason=abi-version library=1 mod=2");
        ExpectOwnCode(new HostSetup(good, "off", 1), "reason=COUCHCOOP_HOST_LIBRARY=off");
        ExpectOwnCode(new HostSetup(good, " OFF ", 1), "reason=COUCHCOOP_HOST_LIBRARY=off");
    }

    private sealed record HostSetup(string Directory, string? Setting, uint Abi);

    private static void ExpectOwnCode(HostSetup setup, string reason)
    {
        var logs = new List<string>();
        var library = new HostLibrary(setup.Directory, setup.Setting, logs.Add, setup.Abi);
        Expect(!library.Available, $"{reason}: the mod's own code runs");
        Expect(!library.TryCall("""{"addresses":{}}""", out var response) && response.Length == 0,
            $"{reason}: no call reaches a library");
        library.Release();
        Expect(!library.Available && !library.Holding, $"{reason}: the decision stands");
        Expect(logs.Count == 1 && logs[0].Contains(reason, StringComparison.Ordinal),
            $"{reason}: logged once, got: {string.Join(" | ", logs)}");
    }

    private static void GivenBackAtShutdown()
    {
        var library = new HostLibrary(AppContext.BaseDirectory, null, _ => { });
        Expect(library.Available && library.Holding, "holds a handle from the first use");
        library.Release();
        Expect(!library.Holding, "release gives it back");
        Expect(library.TryCall("""{"addresses":{}}""", out var response) && response.Length > 0,
            "a later use takes a new handle from the same library");
        library.Release();

        // Shutdown() itself calls into the engine, so it cannot run here: that it releases is read from the source.
        var shutdown = File.ReadAllText(Path.Combine(RepoRoot(), "src", "CouchCoop.Mod", "CouchCoopMod.cs"));
        shutdown = shutdown[shutdown.IndexOf("public static void Shutdown()", StringComparison.Ordinal)..];
        shutdown = shutdown[..shutdown.IndexOf("\n    }", StringComparison.Ordinal)];
        Expect(shutdown.Contains("HostLibrary.Current.Release();", StringComparison.Ordinal),
            "the mod's shutdown gives the handle back");
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CouchCoop.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("HostLibraryTests: no repository root");
    }

    private static void Install(string built, string payloadRoot)
    {
        var path = HostLibrary.LibraryPath(payloadRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(built, path, overwrite: true);
    }

    private static void Expect(bool condition, string because)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"HostLibraryTests failed: {because}");
        }
    }
}
