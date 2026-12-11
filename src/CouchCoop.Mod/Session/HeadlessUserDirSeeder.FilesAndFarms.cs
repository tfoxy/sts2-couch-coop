using System.IO;

namespace CouchCoop.Mod.Session;

internal static partial class HeadlessUserDirSeeder
{
    private static void LinkSeatCaches(int slot, string hostUserDir, string slotUserDir)
    {
        // Symlink shared caches best-effort (skip if the host dir is absent; replace a stale/broken link).
        // Windows often denies symlink creation without developer mode/admin; isolation still works without
        // the warm shared cache, just slower on a cold slot.
        foreach (var name in SharedCacheDirs)
        {
            var target = Path.Combine(hostUserDir, name);
            if (Directory.Exists(target))
            {
                TryLinkSharedCache(slot, Path.Combine(slotUserDir, name), target);
            }
        }

        // Create missing host cache leaves so every slot link has a target under the mod's folder.
        var slotCouchCoop = Path.Combine(slotUserDir, CouchCoopDirName);
        Directory.CreateDirectory(slotCouchCoop);
        foreach (var leaf in SharedCouchCoopCacheDirs)
        {
            var target = Path.Combine(hostUserDir, CouchCoopDirName, leaf);
            try
            {
                Directory.CreateDirectory(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"headless user-dir host cache dir skipped slot={slot} name={CouchCoopDirName}/{leaf}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            TryLinkSharedCache(slot, Path.Combine(slotCouchCoop, leaf), target);
        }
    }

    // Preserve the real directories leading to the seat profile and link the other entries.
    // Mirror one level at a time to avoid following links back into the farm.
    private static void PrepareMacOsFakeHomeFarm(HeadlessUserDirPolicy policy)
    {
        var hostHome = policy.HostHome
            ?? throw new InvalidOperationException("macOS user-dir policy did not resolve HOME.");
        var slotHome = policy.SlotBase;
        var hostLibrary = Path.Combine(hostHome, "Library");
        var slotLibrary = Path.Combine(slotHome, "Library");
        var hostApplicationSupport = Path.Combine(hostLibrary, "Application Support");
        var slotApplicationSupport = Path.Combine(slotLibrary, "Application Support");

        MirrorFarmLayer(hostHome, slotHome, "Library");
        MirrorFarmLayer(hostLibrary, slotLibrary, "Application Support");
        MirrorFarmLayer(hostApplicationSupport, slotApplicationSupport, UserDataDirName);
        Directory.CreateDirectory(policy.SlotUserDir);
    }

    private static void MirrorFarmLayer(string sourceDirectory, string slotDirectory, string excludedName)
    {
        Directory.CreateDirectory(slotDirectory);
        if (!Directory.Exists(sourceDirectory))
        {
            return;
        }

        // Enumerate one level only. In particular, do not descend into a source directory symlink.
        foreach (var entry in new DirectoryInfo(sourceDirectory).EnumerateFileSystemInfos())
        {
            if (IsMacOsFakeHomeExclusion(entry.Name, excludedName))
            {
                continue;
            }

            EnsureFarmSymlink(
                Path.Combine(slotDirectory, entry.Name),
                entry.FullName,
                entry is DirectoryInfo);
        }
    }

    // Test this comparison directly because case-insensitive filesystems cannot hold both spellings.
    internal static bool IsMacOsFakeHomeExclusion(string entryName, string excludedName)
        => string.Equals(entryName, excludedName, StringComparison.OrdinalIgnoreCase);

    // Repair stale links for files and directories while preserving real, slot-owned entries.
    private static void EnsureFarmSymlink(string link, string target, bool targetIsDirectory)
    {
        var existingTarget = new FileInfo(link).LinkTarget ?? new DirectoryInfo(link).LinkTarget;
        if (existingTarget is not null)
        {
            if (string.Equals(existingTarget, target, StringComparison.Ordinal))
            {
                return;
            }

            // File.Delete unlinks both kinds on the platforms we support; the Directory.Delete fallback covers
            // a filesystem that insists on treating a directory link as a directory operation.
            try
            {
                File.Delete(link);
            }
            catch (IOException)
            {
                Directory.Delete(link);
            }
        }
        else if (Directory.Exists(link) || File.Exists(link))
        {
            return;
        }

        if (targetIsDirectory)
        {
            Directory.CreateSymbolicLink(link, target);
        }
        else
        {
            File.CreateSymbolicLink(link, target);
        }
    }

    private static void TryLinkSharedCache(int slot, string link, string target)
    {
        try
        {
            EnsureSymlink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CouchCoopLog.Stderr($"headless user-dir cache link skipped slot={slot} link={link}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void EnsureSymlink(string link, string target)
    {
        // LinkTarget is non-null exactly when `link` is itself a symlink (including a broken one, where
        // Exists is false), so check it before Exists.
        var info = new DirectoryInfo(link);
        if (info.LinkTarget is not null)
        {
            if (string.Equals(info.LinkTarget, target, StringComparison.Ordinal))
            {
                return; // already the correct link
            }
            Directory.Delete(link); // stale link → recreate below (unlinks; never recurses into the target)
        }
        else if (info.Exists)
        {
            return; // a real dir already seeded there — leave it untouched
        }
        else if (File.Exists(link))
        {
            File.Delete(link);
        }

        Directory.CreateSymbolicLink(link, target);
    }

    // Refresh the slot's settings from the host. Skip symlinks to avoid directory cycles and
    // log per-file failures so a partial seed can still provide isolation.
    private static void CopySeedTree(string src, string dst, int slot, string relativePath = "")
    {
        var inRunHistory = relativePath.Length > 0
            && (Path.DirectorySeparatorChar + relativePath + Path.DirectorySeparatorChar)
                .Contains(RunHistoryDirSegment, StringComparison.Ordinal);
        Directory.CreateDirectory(dst);
        foreach (var entry in new DirectoryInfo(src).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                continue; // never follow (or reproduce) a link inside the seed tree
            }

            var destination = Path.Combine(dst, entry.Name);
            if (entry is DirectoryInfo childDir)
            {
                CopySeedTree(childDir.FullName, destination, slot, Path.Combine(relativePath, entry.Name));
                continue;
            }

            // Keep quarantined saves out of seat profiles. HostProfileBackup retains them for recovery.
            if (IsSpirectlBackupFile(entry.Name)
                || entry.Name.EndsWith(CorruptMarker, StringComparison.Ordinal)
                || IsRunSaveFile(entry.Name))
            {
                continue;
            }

            if (inRunHistory && File.Exists(destination))
            {
                continue; // bulky, append-only, settings-free: seed once, never re-copy
            }

            try
            {
                File.Copy(entry.FullName, destination, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"headless user-dir seed file skipped slot={slot} file={entry.FullName}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Identifies spirectl backup copies so both seat seeding and host profile backups can skip them.
    /// </summary>
    internal static bool IsSpirectlBackupFile(string fileName)
        => fileName.Contains(BackupMarker, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="fileName"/> is part of an in-progress run save — the <c>.save</c>, its
    /// <c>.backup</c> sibling, or a quarantined derivative of either. See <see cref="RunSaveNamePrefixes"/>.
    /// </summary>
    internal static bool IsRunSaveFile(string fileName)
    {
        foreach (var prefix in RunSaveNamePrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Remove run saves from the slot without following links into shared directories.
    // Log per-file failures and keep pruning so a failed deletion does not prevent launch.
    private static int PruneRunSaves(string dir, int slot)
    {
        var pruned = 0;
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                continue;
            }

            if (entry is DirectoryInfo childDir)
            {
                pruned += PruneRunSaves(childDir.FullName, slot);
                continue;
            }

            if (!IsRunSaveFile(entry.Name))
            {
                continue;
            }

            try
            {
                File.Delete(entry.FullName);
                pruned++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"headless user-dir run save not pruned slot={slot} file={entry.FullName}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return pruned;
    }
}
