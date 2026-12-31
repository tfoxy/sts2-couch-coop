using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal static class MacOsReleaseArchiveTests
{
    private static readonly string[] SharedAssemblies =
    [
        "couchcoop.dll", "CouchCoop.Mod.Contracts.dll", "CouchCoop.MirrorProtocol.dll"
    ];

    // The touch mod's copy is one build for every lane; the other two are compiled for their lane.
    private const string TouchAssembly = "CouchCoop.BetterTouch.dll";
    private static readonly string[] LaneAssemblies = ["CouchCoop.Mod.dll", "CouchCoop.Spirectl.dll", TouchAssembly];
    private static readonly HashSet<string> ReviewedSdkClosure = new(StringComparer.Ordinal)
    {
        "0Harmony", "GodotSharp", "sts2", "Steamworks.NET", "MonoMod.Backports", "MonoMod.ILHelpers",
        "Sentry", "SmartFormat", "SmartFormat.ZString", "CouchCoop.Sts2.ReferenceSdk"
    };

    internal static void RunGraphTests()
    {
        foreach (var os in new[] { "linux", "windows", "macos" })
        {
            Assert(IsCaptureRecordOrTable($"render-capture/{os}/calibration.megadot-4.5.1-m12-1234abcd"), "engine capture record");
            Assert(IsCaptureRecordOrTable($"render-capture/{os}/abi-table.godot-4.5.1-rendering-server"), "capture ABI table");
            Assert(IsCaptureRecordOrTable($"render-capture/{os}/abi-table.godot-4.7.2-custom_build-e8990dcbf06a-rendering-server"), "a fork's ABI table");
            Assert(!IsCaptureRecordOrTable($"render-capture/{os}/calibration.stable"), "retired record alias refused");
            Assert(!IsCaptureRecordOrTable($"render-capture/{os}/calibration.megadot-4.5.1-m12-1234abcd.json"), "JSON manifest refused");
        }
        var packHash = new string('a', 64);
        Assert(IsClientPackFile("client-pack/manifest"), "client pack manifest");
        Assert(IsClientPackFile($"client-pack/{packHash}.pck"), "content-addressed client pack");
        Assert(!IsClientPackFile("client-pack/manifest.json"), "client pack JSON manifest refused");
        Assert(!IsClientPackFile($"client-pack/{packHash.ToUpperInvariant()}.pck"), "upper-case pack hash refused");
        Assert(!IsClientPackFile("client-pack/seat.pck"), "unaddressed pack refused");
        Assert(!IsClientPackFile($"client-pack/nested/{packHash}.pck"), "nested pack refused");
        DependencyClosure.AssertOwnedReferencesResolve(
            [new("CouchCoop.Mod", ["CouchCoop.Spirectl", "GodotSharp"])],
            new HashSet<string>(["CouchCoop.Mod", "CouchCoop.Spirectl"], StringComparer.Ordinal),
            ReviewedSdkClosure);
        ExpectFailure("missing owned dependency", () => DependencyClosure.AssertOwnedReferencesResolve(
            [new("CouchCoop.Mod", ["CouchCoop.MirrorProtocol"])], new HashSet<string>(), ReviewedSdkClosure));
        ExpectFailure("unexpected dependency", () => DependencyClosure.AssertOwnedReferencesResolve(
            [new("CouchCoop.Mod", ["Unreviewed.Game.Payload"])], new HashSet<string>(), ReviewedSdkClosure));
        VerifyOptionalFmodModule();
    }

    internal static void VerifyArchive(string archive)
    {
        if (!File.Exists(archive)) throw new FileNotFoundException("release archive was not found", archive);
        using var extract = new TempDirectory("couchcoop archive with spaces");
        ZipFile.ExtractToDirectory(archive, extract.Path);
        var roots = Directory.GetDirectories(extract.Path)
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert(roots.SequenceEqual(["couchcoop"]), "archive has exactly one correctly cased couchcoop root");
        var payload = Path.Combine(extract.Path, "couchcoop");
        Assert(Directory.Exists(payload), "archive has couchcoop root");
        Assert(File.Exists(Path.Combine(payload, "couchcoop.json")), "payload has root couchcoop.json");
        Assert(File.Exists(Path.Combine(payload, "couchcoop.dll")), "payload has root loader couchcoop.dll");

        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "LICENSE", "NOTICE", "THIRD_PARTY_NOTICES.md", "couchcoop.json", "build-info.txt",
            "couchcoop.dll", "CouchCoop.Mod.Contracts.dll", "CouchCoop.MirrorProtocol.dll", "QRCoder.dll",
            "DeviceDetector.NET.dll", "LiteDB.dll", "Microsoft.Extensions.DependencyInjection.Abstractions.dll",
            "Microsoft.Extensions.Logging.Abstractions.dll", "System.Diagnostics.DiagnosticSource.dll", "YamlDotNet.dll",
            // The streaming seat's render capture, per OS (scripts/verify-release-archive.sh holds the full rules).
            "render-capture/linux/librender_stream_capture.so", "render-capture/linux/render_stream_capture.gdextension",
            "render-capture/linux/librender_stream_net.so",
            "render-capture/linux/libgrc_fmod.so",
            "render-capture/windows/render_stream_capture.dll", "render-capture/windows/render_stream_capture.gdextension",
            "render-capture/windows/render_stream_net.dll",
            "render-capture/windows/grc_fmod.dll",
            "render-capture/macos/librender_stream_capture.dylib", "render-capture/macos/render_stream_capture.gdextension",
            "render-capture/macos/librender_stream_net.dylib", "render-capture/macos/libgrc_fmod.dylib",
            // The shared host library, loaded by the host's process, and the host dialog's pack beside it.
            "couch-host/linux/libcouch_host.so", "couch-host/windows/couch_host.dll", "couch-host/macos/libcouch_host.dylib",
            "couch-host/couch_host_ui.pck"
        };
        foreach (var assembly in SharedAssemblies) Assert(File.Exists(Path.Combine(payload, assembly)), $"shared file {assembly}");

        var laneRoot = Path.Combine(payload, "lanes");
        Assert(Directory.Exists(laneRoot), "payload has lanes directory");
        var laneDirectories = Directory.GetDirectories(laneRoot).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        Assert(laneDirectories.Select(Path.GetFileName).SequenceEqual(["0.111.0", "0.113.0"]), "archive has exact reviewed game-build lane directories");
        foreach (var lane in laneDirectories)
        {
            var names = Directory.GetFiles(lane).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert(names.SequenceEqual(LaneAssemblies.OrderBy(x => x, StringComparer.Ordinal)), $"lane {lane} has exactly its assemblies");
        }

        foreach (var file in Directory.GetFiles(payload, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(payload, file).Replace(Path.DirectorySeparatorChar, '/');
            var isLane = LaneAssemblies.Any(name => relative == $"lanes/0.111.0/{name}" || relative == $"lanes/0.113.0/{name}");
            var isKnownShared = allowed.Contains(relative) || IsCaptureRecordOrTable(relative) || IsClientPackFile(relative);
            var isAllowedFrontend = relative.StartsWith("frontend/", StringComparison.Ordinal)
                || relative.StartsWith("frontend-legacy/", StringComparison.Ordinal);
            var isAllowedLicense = relative.StartsWith("licenses/", StringComparison.Ordinal);
            Assert(isLane || isKnownShared || isAllowedFrontend || isAllowedLicense, $"unexpected release file {relative}");
            Assert(!relative.EndsWith("CouchCoop.Mod.dll", StringComparison.Ordinal) || isLane, "no flat implementation dll");
            Assert(!relative.EndsWith("CouchCoop.Spirectl.dll", StringComparison.Ordinal) || isLane, "no flat spirectl dll");
            Assert(!relative.EndsWith(TouchAssembly, StringComparison.Ordinal) || isLane, "no flat touch mod dll");
        }
        var touchCopies = laneDirectories.Select(lane => File.ReadAllBytes(Path.Combine(lane, TouchAssembly))).ToArray();
        Assert(touchCopies.All(copy => copy.SequenceEqual(touchCopies[0])), "every lane holds the same touch mod build");
        Assert(File.Exists(Path.Combine(payload, "licenses", "sts2-better-touch-LICENSE")), "payload has the touch mod licence");

        var sharedPaths = Directory.GetFiles(payload, "*.dll", SearchOption.TopDirectoryOnly);
        foreach (var lane in laneDirectories)
        {
            // A lane may resolve from its own two assemblies plus the shared payload, never from the
            // other lane. Keeping this graph per lane catches a beta-only dependency accidentally hidden
            // by the stable directory being present in the same archive.
            var closurePaths = sharedPaths.Concat(Directory.GetFiles(lane, "*.dll", SearchOption.TopDirectoryOnly)).ToArray();
            var payloadNames = closurePaths.Select(path => Path.GetFileNameWithoutExtension(path)!).ToHashSet(StringComparer.Ordinal);
            var ownedNodes = closurePaths.Select(ReadMetadataOnly)
                .Where(node => node.Name == "couchcoop" || node.Name.StartsWith("CouchCoop", StringComparison.Ordinal))
                .ToArray();
            DependencyClosure.AssertOwnedReferencesResolve(ownedNodes, payloadNames, ReviewedSdkClosure);
        }
    }

    private static bool IsCaptureRecordOrTable(string path) => Regex.IsMatch(path,
        @"\Arender-capture/(linux|windows|macos)/(calibration\.megadot-[0-9]+\.[0-9]+\.[0-9]+-m[0-9]+-[0-9a-f]{8}|abi-table\.godot-[0-9]+\.[0-9]+\.[0-9]+(-custom_build-[0-9a-f]{12})?-(rendering-server|audio-driver))\z");

    // The native client pack beside frontend/ (scripts/verify-client-pack.py checks its signature and hash).
    private static bool IsClientPackFile(string path) =>
        path == "client-pack/manifest" || Regex.IsMatch(path, @"\Aclient-pack/[0-9a-f]{64}\.pck\z");

    private static void VerifyOptionalFmodModule()
    {
        using var fixture = new TempDirectory("optional host module archive");
        var source = Path.Combine(fixture.Path, "source");
        var payload = Path.Combine(source, "couchcoop");
        Directory.CreateDirectory(payload);
        File.WriteAllText(Path.Combine(payload, "couchcoop.json"), "{}");
        foreach (var page in new[] { "frontend", "frontend-legacy" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(payload, page));
            File.WriteAllText(Path.Combine(directory.FullName, "index.html"), "page fixture");
        }
        // Real managed metadata keeps the dependency-closure gate active in this synthetic archive.
        var assembly = typeof(MacOsReleaseArchiveTests).Assembly.Location;
        foreach (var name in SharedAssemblies) File.Copy(assembly, Path.Combine(payload, name));
        foreach (var lane in new[] { "0.111.0", "0.113.0" })
        {
            var directory = Path.Combine(payload, "lanes", lane);
            Directory.CreateDirectory(directory);
            foreach (var name in LaneAssemblies) File.Copy(assembly, Path.Combine(directory, name));
        }
        foreach (var (os, name) in new[] { ("linux", "libgrc_fmod.so"), ("windows", "grc_fmod.dll"), ("macos", "libgrc_fmod.dylib") })
        {
            var directory = Path.Combine(payload, "render-capture", os);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, name), "host module fixture");
        }
        var licenses = Path.Combine(payload, "licenses");
        Directory.CreateDirectory(licenses);
        File.WriteAllText(Path.Combine(licenses, "sts2-better-touch-LICENSE"), "licence fixture");
        var clientPack = Path.Combine(payload, "client-pack");
        Directory.CreateDirectory(clientPack);
        File.WriteAllText(Path.Combine(clientPack, "manifest"), "{}");
        File.WriteAllText(Path.Combine(clientPack, new string('0', 64) + ".pck"), "pack fixture");
        var archive = Path.Combine(fixture.Path, "release.zip");
        void Verify()
        {
            File.Delete(archive);
            ZipFile.CreateFromDirectory(source, archive);
            VerifyArchive(archive);
        }
        Verify();
        File.Delete(Path.Combine(payload, "render-capture", "macos", "libgrc_fmod.dylib"));
        Verify();
        File.WriteAllText(Path.Combine(clientPack, "manifest.json"), "{}");
        ExpectFailure("client pack JSON manifest", Verify);
        File.Delete(Path.Combine(clientPack, "manifest.json"));
        File.WriteAllText(Path.Combine(payload, "render-capture", "linux", "libgrc_fmod2.so"), "unexpected module");
        ExpectFailure("unreviewed host module filename", Verify);
        File.Delete(Path.Combine(payload, "render-capture", "linux", "libgrc_fmod2.so"));
        Verify();
        var touchCopy = Path.Combine(payload, "lanes", "0.111.0", TouchAssembly);
        File.Delete(touchCopy);
        ExpectFailure("lane without the touch mod", Verify);
        File.Copy(typeof(DependencyClosure).Assembly.Location, touchCopy);
        File.AppendAllText(touchCopy, "another build");
        ExpectFailure("lanes with different touch mod builds", Verify);
    }

    private static DependencyClosure.Node ReadMetadataOnly(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        var references = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
        return new DependencyClosure.Node(name, references);
    }

    private static void ExpectFailure(string label, Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException($"expected {label} to fail");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TempDirectory : IDisposable
    {
        internal TempDirectory(string name)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name + " " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }
        internal string Path { get; }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

internal static class DependencyClosure
{
    internal sealed record Node(string Name, IReadOnlyList<string> References);

    internal static void AssertOwnedReferencesResolve(
        IEnumerable<Node> nodes,
        IReadOnlySet<string> payloadAssemblies,
        IReadOnlySet<string> reviewedSdkAssemblies)
    {
        foreach (var node in nodes)
        foreach (var reference in node.References)
        {
            if (payloadAssemblies.Contains(reference))
                continue;
            if (reference.StartsWith("CouchCoop", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{node.Name} references missing CouchCoop payload assembly {reference}");
            }

            if (reference is "System" or "System.Runtime" or "netstandard" or "Microsoft.CSharp" or "Microsoft.Win32.Primitives"
                || reference.StartsWith("System.", StringComparison.Ordinal))
                continue;
            if (!reviewedSdkAssemblies.Contains(reference))
                throw new InvalidOperationException($"{node.Name} references unexpected assembly {reference}");
        }
    }
}
