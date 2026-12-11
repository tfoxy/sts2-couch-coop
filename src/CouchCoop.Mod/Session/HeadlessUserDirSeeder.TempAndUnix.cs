using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CouchCoop.Mod.Session;

internal static partial class HeadlessUserDirSeeder
{
    /// <summary>
    /// <c>&lt;host temp dir&gt;/cc&lt;6 hex&gt;&lt;slot&gt;</c>: scoped by <see cref="HostInstanceId"/> so two hosts on one
    /// machine never share a seat's temp dir, and kept short for the diagnostics socket. Null with no rooted
    /// host temp dir.
    /// </summary>
    internal static string? SeatTempDir(string? hostTempPath, string hostUserDir, int slot)
    {
        if (string.IsNullOrWhiteSpace(hostTempPath) || !Path.IsPathRooted(hostTempPath)
            || HostInstanceId(hostUserDir) is not { } instance)
        {
            return null;
        }

        return Path.Combine(
            hostTempPath,
            SeatTempDirPrefix + instance[..SeatTempDirInstanceHexDigits] + slot.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The first 12 hex digits of SHA-256 over the host user dir, normalised (<c>./</c> segments and trailing
    /// separators removed), or null when there is none. Names this host's per-seat endpoints: see
    /// <c>HeadlessClientManager.SeatBridgeInstanceId</c> and <see cref="SeatTempDir"/>.
    /// </summary>
    internal static string? HostInstanceId(string? hostUserDir)
    {
        if (string.IsNullOrWhiteSpace(hostUserDir)) return null;
        var normalized = Path.IsPathRooted(hostUserDir) ? Path.GetFullPath(hostUserDir) : hostUserDir;
        normalized = Path.TrimEndingDirectorySeparator(normalized);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(digest, 0, 6).ToLowerInvariant();
    }

    // Create, or re-accept, a seat's temp dir. It lives in a world-writable parent (/tmp on Linux), so anything
    // already at that name is trusted only if it is a real directory this user owns; it is then narrowed to
    // owner-only. Anything else — a symlink, a file, another user's directory, an error — refuses the override.
    private static bool TryPrepareSeatTempDir(
        int slot,
        string path,
        HeadlessUserDirPlatform platform,
        Func<string, UnixPathStatus> inspect)
    {
        string? refusal;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return false;
            }

            var status = inspect(path);
            if (!status.Exists)
            {
                Directory.CreateDirectory(path, OwnerOnlyDirectoryMode);
                status = inspect(path);
            }

            refusal = status switch
            {
                { Exists: false } => "it could not be created",
                { IsSymbolicLink: true } => "it is a symbolic link",
                { IsDirectory: false } => "it is not a directory",
                { OwnedByCurrentUser: false } => "it is owned by another user",
                _ => null,
            };
            if (refusal is null && (status.Mode & UnixPermissionMask) != (int)OwnerOnlyDirectoryMode)
            {
                File.SetUnixFileMode(path, OwnerOnlyDirectoryMode);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            refusal = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (refusal is not null)
        {
            Log($"headless seat temp dir refused slot={slot} path={path} — {refusal}; this seat keeps the "
                + "host's temp directory.");
            return false;
        }

        var diagnosticsSocketBytes = Encoding.UTF8.GetByteCount(path) + 1 + DiagnosticsSocketNameBytes(platform);
        if (diagnosticsSocketBytes > MaxUnixSocketPathBytes)
        {
            CouchCoopLog.Stderr($"headless seat temp dir slot={slot} path={path} leaves no room for the .NET "
                + $"diagnostics socket ({diagnosticsSocketBytes} > {MaxUnixSocketPathBytes} bytes); diagnostic "
                + "tools cannot attach to this seat.");
        }

        return true;
    }

    /// <summary>
    /// <c>lstat</c> of <paramref name="path"/>: never follows a final symlink. Through the runtime's own
    /// System.Native shim, whose status record has begun Flags, Mode, Uid since .NET Core 1.0, because the BCL
    /// exposes no file owner and the libc <c>stat</c> layout differs per OS and architecture.
    /// </summary>
    internal static UnixPathStatus InspectUnixPath(string path)
    {
        if (NativeLStat(path, out var status) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == 2) // ENOENT, the same value on Linux and macOS
            {
                return new UnixPathStatus(false, false, false, false, 0);
            }

            throw new IOException($"lstat failed for {path}: errno {errno}.");
        }

        var type = status.Mode & UnixFileTypeMask;
        return new UnixPathStatus(
            Exists: true,
            IsSymbolicLink: type == UnixSymbolicLinkType,
            IsDirectory: type == UnixDirectoryType,
            OwnedByCurrentUser: status.Uid == NativeGetEUid(),
            Mode: status.Mode);
    }

    // Only the leading fields are read; the record is far smaller than Size on every runtime.
    [StructLayout(LayoutKind.Explicit, Size = 512)]
    private struct NativeFileStatus
    {
        [FieldOffset(4)] public int Mode;
        [FieldOffset(8)] public uint Uid;
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)]
    private static extern int NativeLStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out NativeFileStatus status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetEUid")]
    private static extern uint NativeGetEUid();
}
