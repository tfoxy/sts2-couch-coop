using System.Text;

namespace CouchCoop.Mod.Server;

/// <summary>
/// Write-temp-then-move: a reader of <c>path</c> sees either the previous file or the complete new one, never a
/// prefix.
/// </summary>
/// <remarks>
/// The parent directory is created if missing. The staging file sits next to the target, named
/// <c>&lt;path&gt;.&lt;32 hex&gt;.tmp</c>, so concurrent writers never share one and the move stays on one volume.
/// If the write or the move fails, the staging file is deleted (best effort) and the original exception
/// propagates. Text is UTF-8 without a BOM, the same as <see cref="File.WriteAllText(string, string?)"/>. There is
/// no flush to disk: a write that has to survive power loss needs its own code.
/// </remarks>
internal static class AtomicFile
{
    /// <param name="overwrite">False publishes only if <paramref name="path"/> does not exist yet; an existing
    /// file makes the move throw <see cref="IOException"/> and is left untouched.</param>
    public static void WriteAllText(string path, string text, bool overwrite = true)
        => Write(path, overwrite, temporary => File.WriteAllText(temporary, text));

    public static void WriteAllBytes(string path, byte[] bytes)
        => Write(path, overwrite: true, temporary => File.WriteAllBytes(temporary, bytes));

    public static Task WriteAllTextAsync(string path, string text, CancellationToken cancellationToken = default)
        => WriteAsync(path, temporary => File.WriteAllTextAsync(temporary, text, cancellationToken));

    public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
        => WriteAsync(path, temporary => File.WriteAllBytesAsync(temporary, bytes, cancellationToken));

    private static void Write(string path, bool overwrite, Action<string> writeTemporary)
    {
        var temporary = Stage(path);
        try
        {
            writeTemporary(temporary);
            File.Move(temporary, path, overwrite);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static async Task WriteAsync(string path, Func<string, Task> writeTemporary)
    {
        var temporary = Stage(path);
        try
        {
            await writeTemporary(temporary).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static string Stage(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    }

    /// <summary>Best-effort delete: a missing file, an IO failure or a refused permission is not an error.</summary>
    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
