using System.Text;
using CouchCoop.Mod.Server;

// AtomicFile: write-temp-then-move. The contract its callers rely on: the content arrives whole, an existing file
// is replaced (or, with overwrite: false, refused and left as it was), the parent directory is created, and no
// staging file survives either a success or a failure.
internal static class AtomicFileTests
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "couchcoop-atomic-file-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Text round-trip into a directory that does not exist yet; UTF-8 without a BOM.
            var text = Path.Combine(root, "nested", "dir", "state.json");
            AtomicFile.WriteAllText(text, "{\"name\":\"ñandú\"}");
            Expect(File.ReadAllText(text) == "{\"name\":\"ñandú\"}", "text round-trips and the parent directory is created");
            Expect(File.ReadAllBytes(text).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes("{\"name\":\"ñandú\"}")),
                "text is UTF-8 with no BOM");
            ExpectNoTemp(root, "after a text write");

            // Overwrite of an existing file.
            AtomicFile.WriteAllText(text, "second");
            Expect(File.ReadAllText(text) == "second", "an existing file is replaced");
            ExpectNoTemp(root, "after an overwrite");

            // overwrite: false publishes only when absent.
            var once = Path.Combine(root, "once.json");
            AtomicFile.WriteAllText(once, "first", overwrite: false);
            Expect(File.ReadAllText(once) == "first", "overwrite: false writes a missing file");
            var refused = false;
            try { AtomicFile.WriteAllText(once, "late", overwrite: false); }
            catch (IOException) { refused = true; }
            Expect(refused, "overwrite: false throws IOException on an existing file");
            Expect(File.ReadAllText(once) == "first", "a refused write leaves the existing file untouched");
            ExpectNoTemp(root, "after a refused write");

            // Bytes round-trip and overwrite.
            var bin = Path.Combine(root, "blob.bin");
            AtomicFile.WriteAllBytes(bin, [1, 2, 3]);
            AtomicFile.WriteAllBytes(bin, [4, 5, 6, 7]);
            Expect(File.ReadAllBytes(bin).SequenceEqual(new byte[] { 4, 5, 6, 7 }), "bytes round-trip and replace");
            ExpectNoTemp(root, "after a bytes write");

            // A failed move (the target is a directory) propagates and leaves no staging file behind.
            var blocked = Path.Combine(root, "blocked");
            Directory.CreateDirectory(blocked);
            var threw = false;
            try { AtomicFile.WriteAllBytes(blocked, [9]); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { threw = true; }
            Expect(threw, "a failed move throws");
            ExpectNoTemp(root, "after a failed move");

            // Async variants.
            var asyncBin = Path.Combine(root, "async", "page.bin");
            await AtomicFile.WriteAllBytesAsync(asyncBin, [8, 9]);
            await AtomicFile.WriteAllBytesAsync(asyncBin, [10]);
            Expect(File.ReadAllBytes(asyncBin).SequenceEqual(new byte[] { 10 }), "async bytes round-trip and replace");
            var asyncText = Path.Combine(root, "async", "page.meta");
            await AtomicFile.WriteAllTextAsync(asyncText, "image/png");
            Expect(File.ReadAllText(asyncText) == "image/png", "async text round-trips");
            ExpectNoTemp(root, "after async writes");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var canceled = false;
            try { await AtomicFile.WriteAllBytesAsync(Path.Combine(root, "async", "never.bin"), [1], cancelled.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Expect(canceled, "a cancelled async write throws OperationCanceledException");
            Expect(!File.Exists(Path.Combine(root, "async", "never.bin")), "a cancelled async write publishes nothing");
            ExpectNoTemp(root, "after a cancelled async write");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
        Console.WriteLine("atomic-file: ok");
    }

    private static void ExpectNoTemp(string root, string when)
        => Expect(!Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(), "no staging file is left " + when);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("AtomicFileTests: " + message);
    }
}
