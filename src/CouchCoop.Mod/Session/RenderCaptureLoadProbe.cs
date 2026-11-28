using System.Runtime.InteropServices;

namespace CouchCoop.Mod.Session;

/// <summary>Maps native images once at first use, without running their initialization code.</summary>
internal sealed class RenderCaptureLoadProbe(
    bool windows, Func<string, int?> mapImage, Func<string, string> readFile, string arch = "x86_64")
{
    internal static RenderCaptureLoadProbe Shared { get; } = new(
        OperatingSystem.IsWindows(), MapWindowsImage, File.ReadAllText);

    private readonly object _gate = new();
    private readonly Dictionary<string, int?> _results = new(StringComparer.OrdinalIgnoreCase);
    private string? _blockedReason;

    internal string? BlockedReason => Volatile.Read(ref _blockedReason);

    internal void BlockStreaming(string reason)
    {
        if (Interlocked.CompareExchange(ref _blockedReason, reason, null) is null)
            CouchCoopLog.Warn($"render-capture native load blocked: {reason}; using the classic renderer");
    }

    internal string? CaptureRefusal(string extension)
    {
        if (BlockedReason is { } blocked) return blocked;
        if (!windows) return null;
        string? refusal;
        try
        {
            var library = RenderCaptureAvailability.LibraryPath(extension, "windows", arch, readFile, out var invalid);
            refusal = invalid || library is null ? "the capture descriptor has no valid Windows library" : LibraryRefusal(library);
        }
        catch (Exception exception)
        {
            refusal = $"the capture library could not be probed: {exception.GetType().Name}";
        }
        if (refusal is not null) BlockStreaming(refusal);
        return BlockedReason;
    }

    internal string? LibraryRefusal(string path)
    {
        if (!windows) return null;
        path = Path.GetFullPath(path);
        lock (_gate)
        {
            if (!_results.TryGetValue(path, out var error))
            {
                error = mapImage(path);
                _results.Add(path, error);
            }
            return error is { } code ? $"{path}: {WindowsError(code)}" : null;
        }
    }

    internal static string WindowsError(int error) => error switch
    {
        4551 => "Windows error 4551: an Application Control policy (such as Smart App Control) blocked the library",
        1260 => "Windows error 1260: group policy or a software restriction blocked the library",
        577 => "Windows error 577: the library's digital signature could not be verified",
        225 => "Windows error 225: Windows detected a virus or potentially unwanted application",
        _ => $"Windows error {error}",
    };

    private static int? MapWindowsImage(string path)
    {
        var handle = LoadLibraryExW(path, IntPtr.Zero, 0x1 /* DONT_RESOLVE_DLL_REFERENCES */);
        if (handle == IntPtr.Zero) return Marshal.GetLastPInvokeError();
        FreeLibrary(handle);
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
}
