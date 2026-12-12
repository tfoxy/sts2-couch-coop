using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CouchCoop.Mod.Session;

internal static class MultiplayerNameStoreTests
{
    internal const string ReadChildVerb = "player-names-read-child";

    public static void Run()
    {
        NamesSurviveAReadOnlyWorkingDirectoryAndProcessRestart();
        LaunchDirectoryNamesAreIgnored();
        EmptyCanonicalRosterReadsEmpty();
        CorruptCanonicalRosterReadsEmpty();
        RelativeEnvironmentPathIsRejected();
        RootDirectoryOverrideReadsNothing();
        SeatLaunchDoesNotInheritHostRoster(wrapper: null);
        SeatLaunchDoesNotInheritHostRoster(wrapper: "headless-wrapper --");
        Console.WriteLine("MultiplayerNameStoreTests: ok (8 cases)");
    }

    public static void RunReadChild()
    {
        var names = HeadlessClientManager.ReadMultiplayerNames();
        Assert(names.GetValueOrDefault(1002UL) == "Dad", "the fresh process reads Dad's persisted seat");
        Assert(names.GetValueOrDefault(1003UL) == "Mamsha", "the fresh process reads Mamsha's persisted seat");
        Console.WriteLine("multiplayer name store read: ok");
    }

    private static void NamesSurviveAReadOnlyWorkingDirectoryAndProcessRestart()
    {
        using var fixture = new Fixture();
        fixture.MakeWorkingDirectoryReadOnly();
        Assert(MultiplayerNameStore.ResolveWritePath() == fixture.CanonicalPath,
            "the canonical file is independent of the process working directory");

        MultiplayerNameStore.Write(fixture.CanonicalPath, FamilyNames());

        Assert(File.Exists(fixture.CanonicalPath), "names were persisted beneath the configured user directory");
        Assert(!File.Exists(fixture.LegacyPath), "writing names never creates a legacy file in the working directory");
        Assert(MultiplayerNameStore.ResolveReadPath() == fixture.CanonicalPath,
            "the host reader resolves the persisted file");
        Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(fixture.CanonicalPath)!, "*.tmp").Any(),
            "a successful atomic write leaves no temporary roster behind");

        // This is a new process, not a second read against potentially cached process state.
        RunFreshReader(NewReadProcess(fixture.WorkingDirectory));
    }

    private static void LaunchDirectoryNamesAreIgnored()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.LegacyPath, JsonSerializer.Serialize(FamilyNames()));

        Assert(MultiplayerNameStore.ResolveReadPath() is null, "a names file in the launch directory is not a read path");
        Assert(MultiplayerNameStore.Read().Count == 0, "a launch-directory roster supplies no names");
        Assert(!File.Exists(fixture.CanonicalPath), "reading never copies a launch-directory roster into user data");
    }

    private static void EmptyCanonicalRosterReadsEmpty()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.LegacyPath, JsonSerializer.Serialize(FamilyNames()));
        MultiplayerNameStore.Write(fixture.CanonicalPath, []);

        Assert(MultiplayerNameStore.Read().Count == 0, "an intentional empty canonical roster reads empty");
        Assert(MultiplayerNameStore.ResolveReadPath() == fixture.CanonicalPath,
            "an empty canonical roster still owns the read path");
        Assert(File.ReadAllText(fixture.CanonicalPath).Trim() == "[]", "a read leaves the empty roster intact");
    }

    private static void CorruptCanonicalRosterReadsEmpty()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.LegacyPath, JsonSerializer.Serialize(FamilyNames()));
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.CanonicalPath)!);
        File.WriteAllText(fixture.CanonicalPath, "{");

        Assert(MultiplayerNameStore.Read().Count == 0, "a bad canonical read is empty and selects no other file");
        Assert(File.ReadAllText(fixture.CanonicalPath) == "{", "a read does not replace a corrupt canonical file");
    }

    private static void RelativeEnvironmentPathIsRejected()
    {
        using var fixture = new Fixture();
        Environment.SetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable,
            Path.Combine("relative-user-data", MultiplayerNameStore.FileName));

        // These tests have no Godot engine. Rejecting this override must not call native Godot interop or turn
        // the working directory into a writable data directory by resolving the relative value against it.
        Assert(MultiplayerNameStore.ResolveWritePath() is null, "a relative override is not a canonical write target");
        Assert(MultiplayerNameStore.ResolveReadPath() is null, "a rejected override has no read path");
        Assert(MultiplayerNameStore.Read().Count == 0, "the engine-free fallback stays safe and empty");
        Assert(!Directory.Exists(Path.Combine(fixture.WorkingDirectory, "relative-user-data")),
            "rejecting the override creates nothing relative to the working directory");
    }

    private static void RootDirectoryOverrideReadsNothing()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.LegacyPath, JsonSerializer.Serialize(FamilyNames()));
        Environment.SetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable, Path.GetPathRoot(fixture.Root));

        Assert(MultiplayerNameStore.ResolveWritePath() is null, "a filesystem root is not a names-file path");
        Assert(MultiplayerNameStore.ResolveReadPath() is null, "an invalid override does not fall back to the launch directory");
        Assert(MultiplayerNameStore.Read().Count == 0, "an invalid override reads no names");
        Assert(!File.Exists(fixture.CanonicalPath), "an invalid target creates no canonical file");
    }

    private static void SeatLaunchDoesNotInheritHostRoster(string? wrapper)
    {
        using var fixture = new Fixture();
        MultiplayerNameStore.Write(fixture.CanonicalPath, FamilyNames());
        Assert(Environment.GetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable) == fixture.CanonicalPath,
            "the host's override is set before building child process information");

        var child = HeadlessClientManager.HeadlessGameStartInfo("sts2", "--headless", wrapper);
        Assert(!child.Environment.ContainsKey(MultiplayerNameStore.PathEnvironmentVariable),
            "the child cannot inherit the host's absolute roster path");
        Assert(string.IsNullOrEmpty(child.WorkingDirectory)
            && Directory.GetCurrentDirectory() != Path.GetDirectoryName(fixture.CanonicalPath),
            "the child inherits the normal working directory");
        Assert(MultiplayerNameStore.Read().GetValueOrDefault(1002UL) == "Dad",
            "the host retains its override and still reads the persisted roster");
    }

    private static HeadlessClientManager.MultiplayerNameEntry[] FamilyNames()
        => [new() { net_id = 1002, name = "Dad" }, new() { net_id = 1003, name = "Mamsha" }];

    private static ProcessStartInfo NewReadProcess(string workingDirectory)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test process executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        }
        start.ArgumentList.Add(ReadChildVerb);
        return start;
    }

    private static void RunFreshReader(ProcessStartInfo start)
    {
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start names reader.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(15_000))
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
            throw new InvalidOperationException("MultiplayerNameStoreTests: fresh reader timed out.");
        }
        Assert(child.ExitCode == 0, "fresh reader failed: " + error.GetAwaiter().GetResult());
        Assert(output.GetAwaiter().GetResult().Contains("multiplayer name store read: ok", StringComparison.Ordinal),
            "the new process completed the persisted-name assertions");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _previousWorkingDirectory = Directory.GetCurrentDirectory();
        private readonly string? _previousNamesPath = Environment.GetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable);
        private UnixFileMode? _previousMode;

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "couchcoop-name-store-" + Guid.NewGuid().ToString("N"));
        public string WorkingDirectory { get; }
        public string CanonicalPath => Path.Combine(Root, "host-user", "couch-coop", MultiplayerNameStore.FileName);
        public string LegacyPath => Path.Combine(WorkingDirectory, MultiplayerNameStore.FileName);

        public Fixture()
        {
            var launchDirectory = Path.Combine(Root, "launch-directory");
            Directory.CreateDirectory(launchDirectory);
            Environment.SetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable, CanonicalPath);
            Directory.SetCurrentDirectory(launchDirectory);
            // macOS may spell the temporary root through /var while getcwd resolves its /private/var alias.
            WorkingDirectory = Directory.GetCurrentDirectory();
        }

        public void MakeWorkingDirectoryReadOnly()
        {
            if (OperatingSystem.IsWindows()) return;
            _previousMode = File.GetUnixFileMode(WorkingDirectory);
            File.SetUnixFileMode(WorkingDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var probe = Path.Combine(WorkingDirectory, "write-probe");
            var denied = false;
            try { File.WriteAllText(probe, "probe"); }
            catch (UnauthorizedAccessException) { denied = true; }
            finally { if (File.Exists(probe)) File.Delete(probe); }
            Assert(denied, "the Unix test working directory actually rejects writes");
        }

        public void Dispose()
        {
            Directory.SetCurrentDirectory(_previousWorkingDirectory);
            Environment.SetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable, _previousNamesPath);
            if (!OperatingSystem.IsWindows() && _previousMode is { } mode)
                File.SetUnixFileMode(WorkingDirectory, mode);
            Directory.Delete(Root, recursive: true);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("MultiplayerNameStoreTests: " + message);
    }
}
