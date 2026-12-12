using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Key = CouchCoop.Mod.Session.CouchCoopStorage.Key;

internal static class CouchCoopModStorageTests
{
    private const string CouchPlayFile = "couch-play.json";
    private const string QrFile = "qr-prefs.json";
    private const string SeatModsFile = "seat-mods.json";
    private const string LegacyMode = """{"mode":"SoloScreens"}""";
    private const string SavedMode = """{"mode":"EveryScreen"}""";
    private const string LegacyQr = """{"selection":{"method":"mdns"}}""";
    private const string LegacySeatMods = """{"explicitlyDisabled":["BaseLib"]}""";

    internal static void Run()
    {
        SetupFailureKeepsLegacy(() => null, "TypeLoadException");
        SetupFailureKeepsLegacy(() => typeof(MissingMemberStorage), "MissingMethodException");
        ExportSinkInvokesGameStorage();
        MissingExportMemberKeepsTextStorage(typeof(MissingWriteBytesStorage));
        MissingExportMemberKeepsTextStorage(typeof(MissingShowFolderStorage));
        CopiesLegacyPreferenceThenReadsStorage();
        UndecodableLegacyTextUsesStreamParser();
        ExistingDataWins();
        WriteFailureIsReported(throwOnWrite: false);
        WriteFailureIsReported(throwOnWrite: true);
        MigrationFailureStillReturnsLegacy(throwOnWrite: false);
        MigrationFailureStillReturnsLegacy(throwOnWrite: true);
        OverridesUseLegacyFiles();
        DefaultSeatServiceUsesModStorage();
        Console.WriteLine("CouchCoopModStorageTests: 14 cases passed");
    }

    private static void ExportSinkInvokesGameStorage()
    {
        using var fixture = new Fixture();
        Assert(fixture.Adapter.HasExportBindings && FakeStorage.OpenCalls == 0,
            "both optional signatures resolve without opening storage");
        var sink = fixture.Adapter.Open().ExportSink!;
        byte[] bytes = [1, 2, 3];

        Assert(sink.WriteBytes("test.cer", bytes)
            && fixture.Storage.WrittenBytes is ("test.cer", var written) && written.SequenceEqual(bytes),
            "the export sink forwards the name and bytes");
        Assert(fixture.Storage.ShowFolderCalls == 0, "writing leaves folder opening to the caller");
        sink.ShowFolder();
        Assert(fixture.Storage.ShowFolderCalls == 1 && FakeStorage.OpenCalls == 1,
            "the sink shows the same storage folder");
    }

    private static void MissingExportMemberKeepsTextStorage(Type storageType)
    {
        using var fixture = new Fixture(storageType);
        var adapter = fixture.Adapter;
        Assert(adapter.IsAvailable && !adapter.HasExportBindings, "text signatures resolve without both export members");
        var backend = adapter.Open();
        Assert(backend.ExportSink is null, "either missing optional member disables the export sink");
        Assert(backend.WriteText(Key.CouchPlay, SavedMode) && backend.ReadText(Key.CouchPlay) == SavedMode,
            "the text backend remains usable");
    }

    private static void SetupFailureKeepsLegacy(Func<Type?> type, string reason)
    {
        var compatibilityLogs = new List<string>();
        var compatibility = new CouchCoopFeatureCompatibility(compatibilityLogs.Add);
        var resolutions = 0;
        var adapter = new CouchCoopModStorage(() => { resolutions++; return type(); },
            CouchCoopStorage.Legacy, UnexpectedWarning);
        var backend = CouchCoopStorage.Backend;
        try
        {
            CouchCoopStorage.Backend = CouchCoopStorage.Legacy;
            void Setup() => CouchCoopStorage.Backend = adapter.Open();
            Assert(!compatibility.TryFeature("mod-storage", Setup), "unavailable setup throws to TryFeature");
            Assert(!compatibility.TryFeature("mod-storage", Setup), "a second attempt also fails");
            Assert(ReferenceEquals(CouchCoopStorage.ForKey(Key.CouchPlay), CouchCoopStorage.Legacy),
                "failed setup leaves the legacy backend in place");
            Assert(compatibilityLogs.Count == 1
                && compatibilityLogs[0].StartsWith($"feature-disabled name=mod-storage reason={reason}:", StringComparison.Ordinal),
                "setup failure logs once");
            Assert(resolutions == 1, "type resolution runs once");
        }
        finally { CouchCoopStorage.Backend = backend; }
    }

    private static void CopiesLegacyPreferenceThenReadsStorage()
    {
        using var fixture = new Fixture();
        var path = fixture.PutLegacy(Key.QrSelection, LegacyQr, Encoding.UTF8);
        var bytes = File.ReadAllBytes(path);
        Assert(fixture.Adapter.IsAvailable && FakeStorage.OpenCalls == 0, "the resolver only checks metadata");

        fixture.Install();
        fixture.Install();
        Assert(FakeStorage.OpenCalls == 1 && FakeStorage.ModId == "couchcoop", "storage is opened once for the manifest id");
        Assert(CouchCoopQrSelectionPreference.Read() == new QrSelectionMemory("mdns", null),
            "the first read returns the legacy preference");
        Assert(fixture.Storage.Files[QrFile] == LegacyQr && fixture.Storage.WriteCalls == 1,
            "migration copies the text to the plain file name");
        Assert(File.ReadAllBytes(path).SequenceEqual(bytes), "migration leaves the legacy bytes intact");

        Assert(CouchCoopQrSelectionPreference.Read() == new QrSelectionMemory("mdns", null)
            && fixture.Storage.ReadCalls == 1 && fixture.Storage.WriteCalls == 1,
            "the second read comes from storage without another copy");
        Assert(fixture.Warnings.Count == 0, "successful migration does not warn");
    }

    private static void ExistingDataWins()
    {
        using var fixture = new Fixture();
        var path = fixture.PutLegacy(Key.CouchPlay, LegacyMode);
        fixture.Storage.Files[CouchPlayFile] = SavedMode;
        fixture.Install();

        Assert(CouchPlayModeStore.Current == CouchPlayMode.EveryScreen, "existing storage wins over different legacy data");
        Assert(fixture.Storage.WriteCalls == 0 && File.ReadAllText(path) == LegacyMode,
            "an existing choice needs no copy and leaves the legacy file intact");
    }

    private static void UndecodableLegacyTextUsesStreamParser()
    {
        using var fixture = new Fixture();
        var path = fixture.PutLegacy(Key.CouchPlay, LegacyMode);
        byte[] bytes = [.. "{\"mode\":\"SoloScreens\",\"unused\":\""u8, 0xff, .. "\"}"u8];
        File.WriteAllBytes(path, bytes);
        fixture.Install();

        Assert(CouchPlayModeStore.Current == CouchPlayMode.SoloScreens,
            "the legacy stream parser accepts invalid UTF-8 in an unused property");
        Assert(File.ReadAllBytes(path).SequenceEqual(bytes) && fixture.Storage.WriteCalls == 0,
            "undecodable text stays in the original file and is never copied");
        Assert(fixture.Warnings.Count == 1 && fixture.Warnings[0].Contains(CouchPlayFile, StringComparison.Ordinal),
            "skipping the copy logs one warning for the affected preference");
    }

    private static void WriteFailureIsReported(bool throwOnWrite)
    {
        using var fixture = new Fixture();
        var path = fixture.PutLegacy(Key.CouchPlay, LegacyMode);
        fixture.Storage.Files[CouchPlayFile] = SavedMode;
        fixture.Storage.FailWrites = true;
        fixture.Storage.ThrowOnWrite = throwOnWrite;
        fixture.Install();

        var notifications = 0;
        void Changed(CouchPlayMode _) => notifications++;
        CouchPlayModeStore.Changed += Changed;
        try
        {
            Assert(!CouchPlayModeStore.TrySet(CouchPlayMode.Off), "the mode store reports the failed write");
            Assert(CouchPlayModeStore.Current == CouchPlayMode.EveryScreen && notifications == 0,
                "the mode store keeps the saved preference and emits no change");
            Assert(File.ReadAllText(path) == LegacyMode && fixture.Storage.Files[CouchPlayFile] == SavedMode,
                "a failed write leaves both copies intact");
            AssertWriteWarning(fixture, CouchPlayFile, throwOnWrite);
        }
        finally { CouchPlayModeStore.Changed -= Changed; }
    }

    private static void MigrationFailureStillReturnsLegacy(bool throwOnWrite)
    {
        using var fixture = new Fixture();
        var path = fixture.PutLegacy(Key.QrSelection, LegacyQr);
        fixture.Storage.FailWrites = true;
        fixture.Storage.ThrowOnWrite = throwOnWrite;
        fixture.Install();

        Assert(CouchCoopQrSelectionPreference.Read() == new QrSelectionMemory("mdns", null),
            "a failed copy still returns the legacy preference");
        Assert(File.ReadAllText(path) == LegacyQr && !fixture.Storage.Files.ContainsKey(QrFile),
            "a failed copy leaves the legacy file intact");
        AssertWriteWarning(fixture, QrFile, throwOnWrite);
    }

    private static void OverridesUseLegacyFiles()
    {
        using var fixture = new Fixture();
        var modePath = fixture.PutLegacy(Key.CouchPlay, LegacyMode, Encoding.UTF8);
        var qrPath = fixture.PutLegacy(Key.QrSelection, LegacyQr);
        var seatPath = fixture.PutLegacy(Key.SeatMods, LegacySeatMods);
        Environment.SetEnvironmentVariable(CouchPlayModeStore.PathEnvironmentVariable, $"  {modePath}  ");
        Environment.SetEnvironmentVariable(CouchCoopQrSelectionPreference.PathEnvironmentVariable, qrPath);
        Environment.SetEnvironmentVariable(SeatModSelectionStore.PathEnvironmentVariable, seatPath);
        fixture.Install();

        Assert(CouchPlayModeStore.Current == CouchPlayMode.SoloScreens && CouchPlayModeStore.TrySet(CouchPlayMode.EveryScreen),
            "the mode override reads and writes the legacy file");
        Assert(CouchCoopQrSelectionPreference.Read() == new QrSelectionMemory("mdns", null),
            "the QR override reads the legacy file");
        CouchCoopQrSelectionPreference.Write(new QrSelectionMemory("override", null));
        Assert(SeatModSelectionStore.Read().SetEquals(["BaseLib"]), "the seat override reads the legacy file");
        SeatModSelectionStore.Write(["MintySpire2"]);

        Assert(File.ReadAllBytes(modePath).SequenceEqual(Encoding.UTF8.GetBytes(SavedMode))
            && File.ReadAllText(qrPath) == """{"selection":{"method":"override"}}"""
            && File.ReadAllText(seatPath) == """{"explicitlyDisabled":["MintySpire2"]}""",
            "all overrides write the legacy format to the configured path");
        Assert(fixture.Storage.ExistsCalls == 0 && fixture.Storage.ReadCalls == 0 && fixture.Storage.WriteCalls == 0,
            "the override paths bypass storage entirely");
    }

    private static void DefaultSeatServiceUsesModStorage()
    {
        using var fixture = new Fixture();
        var service = new SeatModSelectionService();
        var path = fixture.PutLegacy(Key.SeatMods, """{"explicitlyDisabled":[]}""");
        fixture.Storage.Files[SeatModsFile] = LegacySeatMods;
        fixture.Install();

        Assert(service.ReadExplicitlyDisabled().SetEquals(["BaseLib"]), "the default seat service reads storage");
        service.WriteExplicitlyDisabled(["MintySpire2"]);
        Assert(fixture.Storage.Files[SeatModsFile] == """{"explicitlyDisabled":["MintySpire2"]}"""
            && File.ReadAllText(path) == """{"explicitlyDisabled":[]}""",
            "the default seat service writes seat-mods.json through storage");
    }

    private static void AssertWriteWarning(Fixture fixture, string file, bool throwOnWrite)
    {
        var reason = throwOnWrite ? "IOException: simulated write failure" : "WriteText returned false";
        Assert(fixture.Storage.WriteCalls == 1 && fixture.Warnings.SequenceEqual([$"mod-storage write failed for {file}: {reason}"]),
            "the failed write logs one warning");
    }

    private static void UnexpectedWarning(string message) => throw new InvalidOperationException(message);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("couchcoop-mod-storage-");
        private readonly CouchCoopStorage.IBackend _previousBackend = CouchCoopStorage.Backend;
        private readonly (string Name, string? Value)[] _environment =
        [
            Capture(CouchPlayModeStore.PathEnvironmentVariable),
            Capture(CouchCoopQrSelectionPreference.PathEnvironmentVariable),
            Capture(SeatModSelectionStore.PathEnvironmentVariable),
        ];
        private readonly CouchCoopStorage.FileBackend _legacy;

        internal FakeStorage Storage { get; } = new();
        internal List<string> Warnings { get; } = [];
        internal CouchCoopModStorage Adapter { get; }

        internal Fixture(Type? storageType = null)
        {
            foreach (var (name, _) in _environment) Environment.SetEnvironmentVariable(name, null);
            CouchPlayModeStore.ResetForTests();
            FakeStorage.Instance = Storage;
            FakeStorage.OpenCalls = 0;
            FakeStorage.ModId = null;
            _legacy = new(() => _root.FullName);
            Adapter = new(() => storageType ?? typeof(FakeStorage), _legacy, Warnings.Add);
        }

        private static (string, string?) Capture(string name) => (name, Environment.GetEnvironmentVariable(name));

        internal void Install() => CouchCoopStorage.Backend = Adapter.Open();

        internal string PutLegacy(Key key, string text, Encoding? encoding = null)
        {
            var path = _legacy.ResolvePath(key)!;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
            return path;
        }

        public void Dispose()
        {
            CouchCoopStorage.Backend = _previousBackend;
            CouchPlayModeStore.ResetForTests();
            foreach (var (name, value) in _environment) Environment.SetEnvironmentVariable(name, value);
            FakeStorage.Instance = null;
            _root.Delete(recursive: true);
        }
    }

    private sealed class FakeStorage
    {
        internal static FakeStorage? Instance { get; set; }
        internal static int OpenCalls { get; set; }
        internal static string? ModId { get; set; }
        internal Dictionary<string, string> Files { get; } = [];
        internal int ReadCalls { get; private set; }
        internal int WriteCalls { get; private set; }
        internal int ExistsCalls { get; private set; }
        internal bool FailWrites { get; set; }
        internal bool ThrowOnWrite { get; set; }
        internal (string Name, byte[] Bytes)? WrittenBytes { get; private set; }
        internal int ShowFolderCalls { get; private set; }

        public static FakeStorage For(string modId)
        {
            OpenCalls++;
            ModId = modId;
            return Instance!;
        }

        public string? ReadText(string name)
        {
            ReadCalls++;
            return Files.GetValueOrDefault(name);
        }

        public bool WriteText(string name, string text)
        {
            WriteCalls++;
            if (ThrowOnWrite) throw new IOException("simulated write failure");
            if (FailWrites) return false;
            Files[name] = text;
            return true;
        }

        public bool Exists(string name)
        {
            ExistsCalls++;
            return Files.ContainsKey(name);
        }

        public bool WriteBytes(string name, byte[] data)
        {
            WrittenBytes = (name, data);
            return true;
        }

        public void ShowFolder() => ShowFolderCalls++;
    }

    private abstract class TextStorage
    {
        private readonly Dictionary<string, string> _files = [];
        public string? ReadText(string name) => _files.GetValueOrDefault(name);
        public bool WriteText(string name, string text)
        {
            _files[name] = text;
            return true;
        }
        public bool Exists(string name) => _files.ContainsKey(name);
    }

    private sealed class MissingWriteBytesStorage : TextStorage
    {
        public static MissingWriteBytesStorage For(string modId) => new();
        public void ShowFolder() { }
    }

    private sealed class MissingShowFolderStorage : TextStorage
    {
        public static MissingShowFolderStorage For(string modId) => new();
        public bool WriteBytes(string name, byte[] data) => true;
    }

    private sealed class MissingMemberStorage
    {
        public static MissingMemberStorage For(string modId) => throw new InvalidOperationException("opened before validation");
        public string? ReadText(string name) => null;
        public bool WriteText(string name, string text) => true;
        public bool Exists(object name) => false;
    }
}
