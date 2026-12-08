using System.IO;

namespace JustScan.Services;

/// <summary>
/// Owns the temporary scan sessions. Sessions live in a clearly named
/// JustScan-data folder next to the executable (or under %TEMP% when that is
/// read-only). Cleanup only ever touches GUID-named session folders inside
/// those roots, so an unrelated folder that happens to be called "session" or
/// lives next to the app is never deleted.
/// </summary>
public static class SessionStore
{
    public const string PortableFolderName = "JustScan-data";
    public const string SessionFolderName = "session";
    public const string OwnerMarkerName = ".justscan";

    private const string LockName = ".lock";
    private const string WriteTestName = ".write-test";

    public static string TempRoot => Path.Combine(Path.GetTempPath(), "JustScan");
    public static string TempSessionRoot => Path.Combine(TempRoot, SessionFolderName);
    public static string TempWorkRoot => Path.Combine(TempRoot, "work");
    public static string TempJobsRoot => Path.Combine(TempRoot, "jobs");
    public static string TempPreviewRoot => Path.Combine(TempRoot, "preview");

    public static string PortableRoot => Path.Combine(AppContext.BaseDirectory, PortableFolderName);
    public static string PortableSessionRoot => Path.Combine(PortableRoot, SessionFolderName);
    public static string PortableOwnerMarker => Path.Combine(PortableRoot, OwnerMarkerName);

    /// <summary>
    /// Creates a new GUID-named session folder and holds a delete-on-close lock
    /// file in it. The marker (when supplied) proves the parent root belongs to
    /// Just Scan before later cleanup is allowed to remove it.
    /// </summary>
    public static bool TryCreate(
        string sessionRoot,
        string? ownerMarker,
        out string sessionDir,
        out FileStream? lockStream)
    {
        sessionDir = string.Empty;
        lockStream = null;

        try
        {
            Directory.CreateDirectory(sessionRoot);

            if (ownerMarker is not null)
            {
                var ownerRoot = Path.GetDirectoryName(ownerMarker);
                if (string.IsNullOrEmpty(ownerRoot)) return false;

                Directory.CreateDirectory(ownerRoot);
                if (!File.Exists(ownerMarker))
                    File.WriteAllText(ownerMarker, "Just Scan session data");
            }

            var candidate = Path.Combine(sessionRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(candidate);
            sessionDir = candidate;

            // Creating a folder is not proof that files can be written there,
            // so test that before the scan starts.
            var probe = Path.Combine(candidate, WriteTestName);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            // The OS removes this file when the app exits, even after a crash.
            // Startup cleanup uses it to tell a live session from a leftover.
            lockStream = new FileStream(
                Path.Combine(candidate, LockName),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose);

            return true;
        }
        catch
        {
            try { lockStream?.Dispose(); } catch { }
            lockStream = null;

            TryDeleteDirectory(sessionDir);
            sessionDir = string.Empty;
            return false;
        }
    }

    public static void DeleteSession(string sessionDir, FileStream? lockStream)
    {
        try { lockStream?.Dispose(); } catch { }
        DeleteDirectoryWithRetry(sessionDir);
        RemoveEmptyParents(sessionDir);
    }

    /// <summary>Removes the session folder and, when it is the app's own, the
    /// empty JustScan-data folder too. Leaves anything the app did not create.</summary>
    public static void RemoveEmptyParents(string sessionDir)
    {
        var sessionRoot = Path.GetDirectoryName(sessionDir);
        if (string.IsNullOrEmpty(sessionRoot)) return;

        if (!TryRemoveEmptyDirectory(sessionRoot)) return;

        var ownerRoot = Path.GetDirectoryName(sessionRoot);
        if (string.IsNullOrEmpty(ownerRoot) || !PathEquals(ownerRoot, PortableRoot)) return;

        try
        {
            if (File.Exists(PortableOwnerMarker) &&
                Directory.GetFileSystemEntries(ownerRoot).All(e => PathEquals(e, PortableOwnerMarker)))
            {
                File.Delete(PortableOwnerMarker);
                TryRemoveEmptyDirectory(ownerRoot);
            }
        }
        catch { }
    }

    /// <summary>
    /// Deletes orphaned sessions, but only when the root is known to belong to
    /// Just Scan (ownerMarker present) or is the app-specific %TEMP% root. Only
    /// 32-character GUID names are touched.
    /// </summary>
    public static void CleanOrphanedSessions(string sessionRoot, string? ownerMarker = null)
    {
        try
        {
            if (ownerMarker is not null && !File.Exists(ownerMarker)) return;

            if (Directory.Exists(sessionRoot))
            {
                foreach (var dir in Directory.GetDirectories(sessionRoot))
                {
                    if (!IsSessionName(Path.GetFileName(dir))) continue;
                    if (IsSessionInUse(dir)) continue;

                    try { Directory.Delete(dir, true); } catch { }
                }

                TryRemoveEmptyDirectory(sessionRoot);
            }

            if (ownerMarker is null) return;
            if (!PathEquals(Path.GetDirectoryName(sessionRoot) ?? string.Empty, PortableRoot)) return;

            try
            {
                if (File.Exists(ownerMarker) &&
                    Directory.GetFileSystemEntries(PortableRoot).All(e => PathEquals(e, ownerMarker)))
                {
                    File.Delete(ownerMarker);
                    TryRemoveEmptyDirectory(PortableRoot);
                }
            }
            catch { }
        }
        catch { }
    }

    public static bool IsSessionName(string name)
    {
        if (name.Length != 32) return false;
        foreach (var c in name)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    public static bool IsSessionInUse(string dir)
    {
        var lockPath = Path.Combine(dir, LockName);
        if (!File.Exists(lockPath)) return false;

        try
        {
            // A live session holds this file without sharing. If the open
            // succeeds, the owning process is gone.
            using var probe = new FileStream(
                lockPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static bool TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
                return true;
            }
        }
        catch { }

        return false;
    }

    public static void DeleteDirectoryWithRetry(string path)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Directory.Exists(path)) return;

                Directory.Delete(path, true);
                return;
            }
            catch
            {
                if (attempt == 3) return;

                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(120);
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch { }
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
