using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using Mode = CouchCoop.Mod.Session.SessionWebTransportMode;

internal static class SessionWebTransportStoreTests
{
    private static readonly (Mode Mode, string Name)[] Modes = [(Mode.Shared, "shared"), (Mode.Seat, "seat"), (Mode.Off, "off")];

    public static void Run()
    {
        NothingStoredMeansShared();
        EachStoredModeSurvivesReload();
        UnreadableOrUnknownContentMeansShared();
        TheVariableWinsOverTheStoredChoice();
        SharedDialogSuspendsSavedChoice();
        ChangesPublishAfterPersistenceOnlyOnce();
        FailedSaveKeepsCurrentWithoutPublishing();
        Console.WriteLine("SessionWebTransportStoreTests: ok");
    }

    private static void NothingStoredMeansShared()
    {
        using var store = new TestStore();
        Assert(SessionWebTransportStore.Current == Mode.Shared && SessionWebTransportStore.Override is null,
            "a missing file means shared");
        Assert(!File.Exists(store.Path), "reading the default does not write a file");
    }

    private static void EachStoredModeSurvivesReload()
    {
        using var store = new TestStore();
        foreach (var (mode, name) in Modes)
        {
            store.Seed($$"""{"mode":"{{name}}"}""");
            Assert(SessionWebTransportStore.Current == mode, $"a stored {name} is read");
            File.Delete(store.Path);
            SessionWebTransportStore.ResetForTests();
            Assert(SessionWebTransportStore.TrySet(mode), $"{name} saves");
            using var document = JsonDocument.Parse(File.ReadAllText(store.Path));
            Assert(document.RootElement.GetProperty("mode").GetString() == name, $"{name} is stored by name");
            SessionWebTransportStore.ResetForTests();
            Assert(SessionWebTransportStore.Current == mode, $"{name} survives a fresh load");
        }

        Assert(!SessionWebTransportStore.TrySet((Mode)99), "undefined enum values cannot be saved");
        Assert(SessionWebTransportStore.Current == Mode.Off, "an invalid choice changes nothing");
    }

    private static void UnreadableOrUnknownContentMeansShared()
    {
        using var store = new TestStore();
        foreach (var content in new[] { "{ corrupt", "", "[]", "{}", "null", """{"mode":"tunnel"}""",
                     """{"mode":"Off"}""", """{"mode":0}""", """{"mode":null}""" })
        {
            store.Seed(content);
            Assert(SessionWebTransportStore.Current == Mode.Shared, $"means shared: {content}");
        }

        // Strings that parse and then do not decode: a lone surrogate, and a byte that is not UTF-8.
        foreach (var bytes in new[] { """{"mode":"\uD800"}"""u8.ToArray(), [.. "{\"mode\":\""u8, 0xFF, .. "\"}"u8] })
        {
            File.WriteAllBytes(store.Path, bytes);
            SessionWebTransportStore.ResetForTests();
            Assert(SessionWebTransportStore.Current == Mode.Shared, "a mode that does not decode means shared");
            SessionWebTransportStore.ResetForTests();
            Assert(SessionWebTransportStore.TrySet(Mode.Off), "and the choice can still be saved over it");
            SessionWebTransportStore.ResetForTests();
            Assert(SessionWebTransportStore.Current == Mode.Off, "where it stays");
        }

        File.Delete(store.Path);
        Directory.CreateDirectory(store.Path);
        SessionWebTransportStore.ResetForTests();
        Assert(SessionWebTransportStore.Current == Mode.Shared, "a path that cannot be read means shared");
    }

    private static void TheVariableWinsOverTheStoredChoice()
    {
        using var store = new TestStore();
        foreach (var (stored, storedName) in Modes)
        {
            store.Seed($$"""{"mode":"{{storedName}}"}""");
            foreach (var (fixedMode, name) in Modes)
            foreach (var value in new[] { name, $" {name.ToUpperInvariant()} " })
            {
                Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, value);
                Assert(SessionWebTransportStore.Current == fixedMode && SessionWebTransportStore.Override == fixedMode,
                    $"'{value}' wins over a stored {storedName}");
            }

            foreach (var value in new[] { "", "tunnel", "1", "websocket" })
            {
                Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, value);
                Assert(SessionWebTransportStore.Current == stored && SessionWebTransportStore.Override is null,
                    $"'{value}' leaves a stored {storedName} in force");
            }

            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
        }
    }

    private static void SharedDialogSuspendsSavedChoice()
    {
        using var store = new TestStore();
        var notifications = new List<Mode>();
        SessionWebTransportStore.Changed += notifications.Add;
        try
        {
            foreach (var (mode, name) in Modes)
            {
                notifications.Clear();
                var original = $$"""{"mode":"{{name}}"}""";
                store.Seed(original);
                SessionWebTransportStore.UseSharedDialog(true);
                Assert(SessionWebTransportStore.Current == Mode.Shared && notifications.Count == 0, "startup uses shared");
                Assert(!SessionWebTransportStore.TrySet(Mode.Off) && File.ReadAllText(store.Path) == original,
                    "shared dialog cannot overwrite the stored choice");
                Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, "seat");
                Assert(SessionWebTransportStore.Current == Mode.Seat, "the environment still wins");
                Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
                SessionWebTransportStore.UseSharedDialog(false);
                SessionWebTransportStore.UseSharedDialog(false);
                Assert(notifications.SequenceEqual([mode]) && SessionWebTransportStore.Current == mode,
                    "fallback publishes the saved mode once");
            }
            store.Seed("""{"mode":"off"}""");
            SessionWebTransportStore.UseSharedDialog(true);
            _ = SessionWebTransportStore.Current;
            File.WriteAllText(store.Path, """{"mode":"seat"}""");
            SessionWebTransportStore.UseSharedDialog(false);
            Assert(SessionWebTransportStore.Current == Mode.Seat, "the shared path never cached the saved value");
        }
        finally { SessionWebTransportStore.Changed -= notifications.Add; }
    }

    private static void ChangesPublishAfterPersistenceOnlyOnce()
    {
        using var store = new TestStore();
        var notifications = new List<Mode>();
        void OnChanged(Mode mode)
        {
            Assert(SessionWebTransportStore.Current == mode, "a listener sees the new current value");
            using var document = JsonDocument.Parse(File.ReadAllText(store.Path));
            Assert(Modes.Single(entry => entry.Mode == mode).Name == document.RootElement.GetProperty("mode").GetString(),
                "the file is persisted and closed before notification");
            notifications.Add(mode);
        }

        SessionWebTransportStore.Changed += OnChanged;
        try
        {
            Assert(SessionWebTransportStore.TrySet(Mode.Shared), "saving the default succeeds");
            Assert(notifications.Count == 0, "saving the default is not a change");
            Assert(SessionWebTransportStore.TrySet(Mode.Off) && SessionWebTransportStore.TrySet(Mode.Off)
                && SessionWebTransportStore.TrySet(Mode.Seat), "changed choices save");
            Assert(notifications.SequenceEqual([Mode.Off, Mode.Seat]), "each change is published once");

            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, "off");
            Assert(SessionWebTransportStore.TrySet(Mode.Shared), "a choice saves under the variable");
            Assert(notifications.Count == 2 && SessionWebTransportStore.Current == Mode.Off,
                "the mode in force did not change, so nothing is published");
        }
        finally { SessionWebTransportStore.Changed -= OnChanged; }
    }

    private static void FailedSaveKeepsCurrentWithoutPublishing()
    {
        using var store = new TestStore();
        Assert(SessionWebTransportStore.TrySet(Mode.Seat), "initial choice saves");
        File.Delete(store.Path);
        Directory.CreateDirectory(store.Path);
        var notifications = 0;
        void OnChanged(Mode _) => notifications++;
        SessionWebTransportStore.Changed += OnChanged;
        try
        {
            Assert(!SessionWebTransportStore.TrySet(Mode.Off), "an unwritable destination refuses the choice");
            Assert(SessionWebTransportStore.Current == Mode.Seat, "a failed save preserves the current mode");
            Assert(notifications == 0, "a failed save does not notify listeners");
        }
        finally { SessionWebTransportStore.Changed -= OnChanged; }
    }

    // Points the store at its own file and clears the variable, for any test that reads or writes the choice.
    internal sealed class TestStore : IDisposable
    {
        private readonly string? _previousPath
            = Environment.GetEnvironmentVariable(CouchCoopStorage.SessionWebTransportPathEnvironmentVariable);
        private readonly string? _previousMode = Environment.GetEnvironmentVariable(SessionWebTransport.EnvironmentVariable);
        private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "couchcoop-app-connection-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(_root, "settings", "app-connection.json");

        public TestStore()
        {
            Environment.SetEnvironmentVariable(CouchCoopStorage.SessionWebTransportPathEnvironmentVariable, Path);
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
            SessionWebTransportStore.ResetForTests();
        }

        public void Seed(string content)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, content);
            SessionWebTransportStore.ResetForTests();
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(CouchCoopStorage.SessionWebTransportPathEnvironmentVariable, _previousPath);
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, _previousMode);
            SessionWebTransportStore.ResetForTests();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception($"SessionWebTransportStoreTests failed: {label}.");
    }
}
