using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Patches;
using CouchCoop.Mod.Server;
using Godot;
using Environment = System.Environment;

namespace CouchCoop.Mod.Session;

/// <summary>Bootstrap for the isolated texture preparation process.</summary>
internal sealed class PhoneTexturePrepareInstance(SceneTree tree, GodotObject capture)
{
    private static readonly Regex TextResourceHeader = new(
        @"^\s*(?:;[^\r\n]*[\r\n]+\s*)*\[(?:gd_resource\s+(?:[^\]]*?\s)?type\s*=\s*""(?<type>[A-Za-z_]\w*)""|(?<scene>gd_scene))(?:\s|\])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool _started;

    private PhoneTexturePrepareSweep? _sweep;
    private bool _armed;
    private bool _stopping;

    internal static void Start(Action enablePatches)
    {
        if (_started) return;
        _started = true;
        try
        {
            if (!CouchCoopMod.IsHeadlessDisplay())
                throw new InvalidOperationException("Phone texture preparation requires a headless process.");

            if (HeadlessSeatBuildGuard.Mismatch(
                    Environment.GetEnvironmentVariable(CouchCoopModBuildIdentity.HostBuildEnvironmentVariable),
                    CouchCoopModBuildIdentity.Current, CouchCoopModBuildIdentity.AssemblyPath) is { } mismatch)
                throw new InvalidOperationException(mismatch);

            // Keep Workshop discovery, with the same cloud-save protection as an ordinary seat.
            enablePatches();
            var refused = SeatCloudSaveIsolationPatch.Install();
            if (HeadlessSeatCloudIsolationGuard.Failure(refused, SeatCloudSaveIsolationPatch.Targets.Count) is { } cloudFailure)
                throw new InvalidOperationException(cloudFailure);

            HeadlessJoypadInputMapIsolation.RemoveJoypadBindings();
            SeatSteamControllerIsolationPatch.Apply();
            HeadlessAudioMutePatch.Apply();

            // The host keeps this pipe open for the lifetime of the job. EOF also reaps the child if the host crashes.
            _ = Task.Run(async () =>
            {
                try { _ = await Console.OpenStandardInput().ReadAsync(new byte[1]).ConfigureAwait(false); }
                finally { HeadlessForceExit.Now(); }
            });

            var request = RenderCaptureExtensionLoader.Resolve(
                Environment.GetEnvironmentVariable(RenderCaptureExtensionLoader.EnvironmentVariable), File.Exists);
            if (request.Path is null)
                throw new InvalidOperationException(request.Refusal ?? "No render capture was configured.");
            var loaded = RenderCaptureExtensionLoader.Load(request.Path);
            if (!loaded.Loaded)
                throw new InvalidOperationException($"Render capture could not load ({loaded.Status}).");

            Callable.From(ConnectAfterStartup).CallDeferred();
        }
        catch (Exception exception)
        {
            CouchCoopPhoneTexturePrepareJob.ReportChildError(exception);
            HeadlessForceExit.Now();
        }
    }

    private static void ConnectAfterStartup()
    {
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree || !Engine.HasSingleton("RenderStreamCapture")
                || Engine.GetSingleton("RenderStreamCapture") is not { } capture
                || !capture.HasMethod("prepare_texture"))
                throw new InvalidOperationException("Render capture does not provide phone texture preparation.");

            new PhoneTexturePrepareInstance(tree, capture).Connect();
        }
        catch (Exception exception)
        {
            CouchCoopPhoneTexturePrepareJob.ReportChildError(exception);
            HeadlessForceExit.Now();
        }
    }

    private void Connect()
    {
        Connect("armed", Callable.From<Variant>(_ => Armed()));
        Connect("arm_failed", Callable.From<string>(reason => Fail(reason)));
        Connect("stream_ended", Callable.From<string>(reason => Fail(reason)));
        Connect("texture_prepare_done", Callable.From<Variant>(info =>
        {
            if (_stopping || _sweep is null) return;
            using var values = info.AsGodotDictionary();
            _sweep.OnCompletion(values["rid"].AsInt64(), values["status"].AsString());
        }));
        Connect("disarmed", Callable.From<Variant>(_ => Defer(Finish)));

        // The environment arm can finish before the load call returns. Read its state once after subscribing.
        using var state = capture.Call("state").AsGodotDictionary();
        switch (state["state"].AsString())
        {
            case "armed":
                Armed();
                break;
            case "ended":
            case "refused":
                Fail("Render capture could not start the prepare stream.");
                break;
        }
    }

    private void Connect(string signal, Callable callback)
    {
        var result = capture.Connect(signal, callback);
        if (result != Error.Ok) throw new InvalidOperationException($"Could not connect {signal} ({result}).");
    }

    private void Armed()
    {
        if (_armed || _stopping) return;
        _armed = true;
        CouchCoopPhoneTexturePrepareJob.ReportChildStarted();
        RunSafely(() =>
        {
            var result = tree.Connect(SceneTree.SignalName.ProcessFrame,
                Callable.From(() => RunSafely(StartSweep)), (uint)GodotObject.ConnectFlags.OneShot);
            if (result != Error.Ok) throw new InvalidOperationException($"Could not schedule phone texture loading ({result}).");
        });
    }

    private void Defer(Action action) => Callable.From(() => RunSafely(action)).CallDeferred();

    private void StartSweep()
    {
        CouchCoopAtlasManifest.Warm();
        var paths = PhoneTexturePrepareSweep.OrderPaths(
            CouchCoopAtlasManifest.Pages ?? [],
            CouchCoopStreamPreload.BuildHintPaths(CouchCoopAtlasManifest.Pages)
                .Split(',', StringSplitOptions.RemoveEmptyEntries),
            DiscoverResourcePaths(), IsTexture);
        var workers = int.Parse(Environment.GetEnvironmentVariable("GRC_TEXTURE_ENCODE_WORKERS")!,
            System.Globalization.CultureInfo.InvariantCulture);
        _sweep = new(paths, workers, LoadTexture, Prepare, Disarm,
            CouchCoopPhoneTexturePrepareJob.ReportChildProgress, Defer);
        _sweep.Start();
    }

    private static IEnumerable<string> DiscoverResourcePaths()
    {
        var directories = new Queue<string>();
        directories.Enqueue("res://");
        while (directories.TryDequeue(out var directory))
        {
            foreach (var entry in ResourceLoader.ListDirectory(directory))
            {
                var path = directory + entry;
                if (entry.EndsWith('/'))
                {
                    // The imported bytes are already addressed by their source paths.
                    if (path != "res://.godot/") directories.Enqueue(path);
                }
                else yield return path;
            }
        }
    }

    private static bool IsTexture(string path)
    {
        // Exported games can load imports even though their source extensions are absent from the loader's list.
        var type = ReadRemapValue(path + ".import", "type")
            ?? ReadResourceType(ReadRemapValue(path + ".remap", "path") ?? path);
        return IsTextureResource(type, candidate => ClassDB.IsParentClass(candidate, "Texture2D"), () => LoadToCheckTexture(path));
    }

    private static string? ReadRemapValue(string metadataPath, string key)
    {
        if (!Godot.FileAccess.FileExists(metadataPath)) return null;
        using var metadata = new ConfigFile();
        if (metadata.Load(metadataPath) != Error.Ok) return null;
        var value = metadata.GetValue("remap", key, "").AsString();
        return value.Length > 0 ? value : null;
    }

    private static string? ReadResourceType(string path)
    {
        if (!Godot.FileAccess.FileExists(path)) return null;
        using var file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
        return file is null ? null : ReadResourceTypeHeader(file.GetBuffer(1024));
    }

    internal static string? ReadResourceTypeHeader(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("RSRC"u8))
        {
            // Magic, byte order, real size, engine major/minor and format version precede the type length.
            const int typeLengthOffset = 24;
            const int typeOffset = typeLengthOffset + sizeof(uint);
            if (header.Length < typeOffset) return null;
            var typeLength = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == 0
                ? BinaryPrimitives.ReadUInt32LittleEndian(header[typeLengthOffset..])
                : BinaryPrimitives.ReadUInt32BigEndian(header[typeLengthOffset..]);
            return typeLength > 1 && typeLength <= header.Length - typeOffset && header[typeOffset + (int)typeLength - 1] == 0
                ? Encoding.UTF8.GetString(header.Slice(typeOffset, (int)typeLength - 1)) : null;
        }

        var match = TextResourceHeader.Match(Encoding.UTF8.GetString(header).TrimStart('\uFEFF'));
        if (match.Groups["scene"].Success) return "PackedScene";
        return match.Groups["type"].Success ? match.Groups["type"].Value : null;
    }

    internal static bool IsTextureResource(string? type, Func<string, bool> isTextureType, Func<bool> loadToCheck)
        // An atlas region refers to a page which the sweep visits on its own.
        => type is null ? loadToCheck() : type != "AtlasTexture" && isTextureType(type);

    private static bool LoadToCheckTexture(string path)
    {
        if (!ResourceLoader.Exists(path, "Texture2D")) return false;
        if (ResourceLoader.GetCachedRef(path) is { } cached) return cached is Texture2D and not AtlasTexture;
        // Fall back for formats whose type is absent from the readable header, including compressed binary resources.
        using var resource = ResourceLoader.Load(path, cacheMode: ResourceLoader.CacheMode.IgnoreDeep);
        return resource is Texture2D and not AtlasTexture;
    }

    private static PhoneTexturePrepareSweep.Texture LoadTexture(string path)
    {
        // Ignore the resource cache, including dependencies, so disposing a load does not dispose a menu's texture.
        var resource = ResourceLoader.Load(path, cacheMode: ResourceLoader.CacheMode.IgnoreDeep)
            ?? throw new IOException($"Could not load {path}.");
        if (resource is Texture2D texture && texture is not AtlasTexture)
        {
            try { return new(unchecked((long)texture.GetRid().Id), texture); }
            catch { texture.Dispose(); throw; }
        }
        resource.Dispose();
        throw new IOException($"Expected a texture at {path}.");
    }

    private int Prepare(long rid)
    {
        using var values = new Godot.Collections.Dictionary { ["rid"] = rid };
        return capture.Call("prepare_texture", values).AsInt32();
    }

    private int Disarm()
    {
        using var values = new Godot.Collections.Dictionary { ["linger_ms"] = 0 };
        return capture.Call("disarm", values).AsInt32();
    }

    private void Finish()
    {
        if (_sweep?.Drained() is not { } snapshot) return;
        snapshot.Write(Environment.GetEnvironmentVariable(CouchCoopPhoneTexturePrepareJob.ManifestEnvironmentVariable)!);
        CouchCoopPhoneTexturePrepareJob.ReportChildCompletion(snapshot);
        _stopping = true;
        HeadlessProcessExit.Now("phone texture preparation finished");
    }

    private void RunSafely(Action action)
    {
        if (_stopping) return;
        try { action(); }
        catch (Exception exception) { Fail(exception.Message); }
    }

    private void Fail(string reason)
    {
        if (_stopping) return;
        _stopping = true;
        CouchCoopPhoneTexturePrepareJob.ReportChildError(new InvalidOperationException(reason));
        HeadlessProcessExit.Now("phone texture preparation failed");
    }
}
