using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Session;
using Key = CouchCoop.Mod.Session.CouchCoopStorage.Key;

internal static class CouchCoopStorageTests
{
    public static void Run()
    {
        LegacyPathsMatch(Key.CouchPlay, "COUCHCOOP_COUCH_PLAY", "couch-play.json");
        LegacyPathsMatch(Key.QrSelection, "COUCHCOOP_QR_PREFS", "qr-prefs.json");
        LegacyPathsMatch(Key.SeatMods, "COUCHCOOP_SEAT_MODS", "seat-mods.json");
        LegacyWriteBytesMatch();
        LegacyReadEncodingMatches();
        LegacyReadWithCorruptUtf8Matches();
        DefaultSeatModServiceUsesStorageKey();
        Console.WriteLine("CouchCoopStorageTests: ok");
    }

    private static void LegacyPathsMatch(Key key, string variable, string fileName)
    {
        WithEnvironmentOverride(variable, null, () =>
        {
            var local = Path.Combine(Path.GetTempPath(), "local-app-data");
            var withLocal = new CouchCoopStorage.FileBackend(() => local);
            var withoutLocal = new CouchCoopStorage.FileBackend(() => string.Empty);
            Assert(withLocal.ResolvePath(key) == Path.Combine(local, "SlayTheSpire2", "couch-coop", fileName),
                $"{key}: default uses LocalApplicationData");
            Assert(withoutLocal.ResolvePath(key) == Path.Combine(Path.GetTempPath(), "SlayTheSpire2", "couch-coop", fileName),
                $"{key}: empty LocalApplicationData falls back to the temp directory");

            var configured = Path.Combine(Path.GetTempPath(), "override", fileName);
            Environment.SetEnvironmentVariable(variable, $"  {configured}  ");
            Assert(withLocal.ResolvePath(key) == configured, $"{key}: the trimmed environment override wins");
        });
    }

    private static void LegacyWriteBytesMatch()
    {
        // These are the exact bytes from the legacy stream writers, including their lack of a BOM and newline.
        WithPreferenceFile(CouchPlayModeStore.PathEnvironmentVariable, path =>
        {
            CouchPlayModeStore.ResetForTests();
            try
            {
                Assert(CouchPlayModeStore.TrySet(CouchPlayMode.EveryScreen), "couch play preference saves");
                AssertBytes(path, """{"mode":"EveryScreen"}""");
            }
            finally { CouchPlayModeStore.ResetForTests(); }
        });

        WithPreferenceFile(CouchCoopQrSelectionPreference.PathEnvironmentVariable, path =>
        {
            CouchCoopQrSelectionPreference.Write(new QrSelectionMemory("secure", "192.168.1.5", "réseau"));
            AssertBytes(path, """{"selection":{"method":"secure","network":"r\u00E9seau","host":"192.168.1.5"}}""");
        });

        WithPreferenceFile(SeatModSelectionStore.PathEnvironmentVariable, path =>
        {
            SeatModSelectionStore.Write([" MintySpire2 ", "intentgraph2", "mintyspire2", " ", "BaseLib"]);
            AssertBytes(path, """{"explicitlyDisabled":["BaseLib","intentgraph2","MintySpire2"]}""");
        });
    }

    private static void LegacyReadEncodingMatches()
    {
        WithPreferenceFile(CouchPlayModeStore.PathEnvironmentVariable, path =>
        {
            const string json = """{"mode":"SoloScreens"}""";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            CouchPlayModeStore.ResetForTests();
            try
            {
                File.WriteAllText(path, json, Encoding.UTF8);
                Assert(CouchPlayModeStore.Current == CouchPlayMode.SoloScreens, "legacy UTF-8 BOM is accepted");

                CouchPlayModeStore.ResetForTests();
                File.WriteAllText(path, json, Encoding.Unicode);
                Assert(CouchPlayModeStore.Current == CouchPlayMode.Off, "UTF-16 is rejected even with a BOM");
            }
            finally { CouchPlayModeStore.ResetForTests(); }
        });
    }

    private static void LegacyReadWithCorruptUtf8Matches()
    {
        WithPreferenceFile(CouchPlayModeStore.PathEnvironmentVariable, path =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            CouchPlayModeStore.ResetForTests();
            try
            {
                File.WriteAllBytes(path, [.. "{\"mode\":\"SoloScreens\",\"unused\":\""u8, 0xff, .. "\"}"u8]);
                Assert(CouchPlayModeStore.Current == CouchPlayMode.SoloScreens,
                    "invalid UTF-8 in an unused property does not affect the mode");

                CouchPlayModeStore.ResetForTests();
                File.WriteAllBytes(path, [.. "{\"mode\":\""u8, 0xff, .. "\"}"u8]);
                try { _ = CouchPlayModeStore.Current; }
                catch (InvalidOperationException) { return; }
                throw new InvalidOperationException("invalid UTF-8 in the mode string throws on access");
            }
            finally { CouchPlayModeStore.ResetForTests(); }
        });
    }

    private static void DefaultSeatModServiceUsesStorageKey()
    {
        WithPreferenceFile(SeatModSelectionStore.PathEnvironmentVariable, path =>
        {
            var previous = CouchCoopStorage.Backend;
            var backend = new SeatModsBackend();
            CouchCoopStorage.Backend = backend;
            try
            {
                var service = new SeatModSelectionService();
                Assert(service.ReadExplicitlyDisabled().SetEquals(["BaseLib"]), "default service reads the injected store");
                service.WriteExplicitlyDisabled(["MintySpire2"]);
                Assert(backend.Text == """{"explicitlyDisabled":["MintySpire2"]}""",
                    "default service writes the explicit choice to the injected store");
                Assert(backend.Calls.SequenceEqual([("exists", Key.SeatMods), ("read", Key.SeatMods), ("write", Key.SeatMods)]),
                    "default service checks, reads, and writes using the seat mods key");
                Assert(!File.Exists(path), "the injected backend receives the write even with a filesystem override");
            }
            finally { CouchCoopStorage.Backend = previous; }
        });
    }

    private sealed class SeatModsBackend : CouchCoopStorage.IBackend
    {
        internal string Text { get; private set; } = """{"explicitlyDisabled":["BaseLib"]}""";
        internal List<(string Operation, Key Key)> Calls { get; } = [];

        public bool Exists(Key key)
        {
            Calls.Add(("exists", key));
            return true;
        }

        public string? ReadText(Key key)
        {
            Calls.Add(("read", key));
            return Text;
        }

        public bool WriteText(Key key, string text)
        {
            Calls.Add(("write", key));
            Text = text;
            return true;
        }
    }

    private static void WithPreferenceFile(string variable, Action<string> check)
    {
        var root = Directory.CreateTempSubdirectory("couchcoop-storage-");
        try
        {
            var path = Path.Combine(root.FullName, "prefs", "test.json");
            WithEnvironmentOverride(variable, path, () => check(path));
        }
        finally { root.Delete(recursive: true); }
    }

    private static void WithEnvironmentOverride(string variable, string? value, Action check)
    {
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, value);
        try { check(); }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    private static void AssertBytes(string path, string expected)
        => Assert(File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(expected)),
            $"legacy bytes match {expected}");

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
