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

        // The mod's own caches: a REAL `couch-coop` dir in the slot holding one symlink per shared leaf (see
        // SharedCouchCoopCacheDirs for why the whole dir must not be linked). Host leaves are created if
        // absent so the link always resolves — they're inside the mod's own folder, which is the one place
        // the mod is allowed to create things.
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

    // Godot's only proven macOS user-dir lever is HOME. A slot's HOME is nested under the real user dir, so
    // copying it would be both slow and unsafe: link all unrelated top-level entries instead, retaining three
    // real levels that lead to this slot's own SlayTheSpire2 directory. This is deliberately non-recursive;
    // following a source directory link would let a user's home point the farm back at itself.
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

    // Kept independently testable because the macOS runner uses a case-insensitive APFS volume: an end-to-end
    // `lIbRaRy` fixture aliases `Library` there, so it cannot prove the comparison mode by being absent.
    internal static bool IsMacOsFakeHomeExclusion(string entryName, string excludedName)
        => string.Equals(entryName, excludedName, StringComparison.OrdinalIgnoreCase);

    // Unlike EnsureSymlink (the cache's best-effort, directory-only behavior), the fake-home farm must link
    // both files and directories and must repair stale links. Real entries are slot-owned and therefore sacred.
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

    // Recursively copy the host's seed tree over the slot's, OVERWRITING so a newly spawned instance picks up the
    // host's current settings. Walks explicitly (rather than SearchOption.AllDirectories) so directory symlinks are
    // never descended into: recursive enumeration follows reparse points with no cycle detection, and the slot dirs
    // now live inside `couch-coop`, so a stray link back to a shared cache would otherwise be walked (and copied)
    // forever. Backup + quarantine cruft is skipped, and run history is copy-if-missing (see RunHistoryDirSegment).
    // Per-file failures are logged and skipped: a partial re-seed still beats launching with no isolation at all.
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

            // A seat skips every quarantine, which HostProfileBackup deliberately does NOT — see
            // IsSpirectlBackupFile. Inheriting a quarantined save is how a slot grew one in the first place.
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
    /// Whether <paramref name="fileName"/> is one of spirectl's own backup copies (<see cref="BackupMarker"/>) —
    /// dead weight in a profile, and worth nothing to anybody: not to a seat, and not to
    /// <c>HostProfileBackup</c>, which is the reason this one rule of the three is named rather than inlined.
    /// </summary>
    /// <remarks>
    /// The QUARANTINE rule (<see cref="CorruptMarker"/>) is deliberately not paired with it here, because the
    /// two callers genuinely disagree about it: a seat must never inherit a quarantined save (that is how they
    /// appear in a slot at all), while the backup keeps one, because a quarantined file is still the player's
    /// save and <c>docs/save-recovery.md</c> tells them renaming it back is worth trying.
    /// </remarks>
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

    // Delete every run-save file under the slot's seed tree, returning how many went. Walks explicitly and skips
    // links for the same reason CopySeedTree does: recursive enumeration follows reparse points with no cycle
    // detection, and the slot dirs live inside `couch-coop` alongside the shared-cache links. Per-file failures
    // are logged and skipped — one file that could not be deleted is not a reason to abandon a launch.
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
