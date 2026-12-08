// Scratch directories for suites that write files: a fresh name under the system temp directory per call, and
// best-effort removal afterwards. Callers pass their own prefix so a leftover directory says which suite wrote it.
internal static class TestTempDirs
{
    internal static string NewRoot(string prefix)
        => Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));

    internal static void TryDelete(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup (DirectoryNotFoundException derives from IOException too).
        }
    }
}
