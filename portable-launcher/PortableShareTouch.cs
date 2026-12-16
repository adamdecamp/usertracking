using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

// Records system-folder operations in test builds so tests can prove that a local action makes none.
// Production builds compile every Record call away.
internal static class ShareTouchProbe
{
#if RAPTOR_E2E
    private static readonly object gate = new object();
    private static List<string> touches;

    internal static void Start()
    {
        lock (gate)
            touches = new List<string>();
    }

    // Stops recording and returns the operations on paths under root, each as "kind path".
    internal static string[] Stop(string root)
    {
        string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
            prefix = full + Path.DirectorySeparatorChar;
        List<string> recorded;
        lock (gate)
        {
            recorded = touches ?? new List<string>();
            touches = null;
        }
        return recorded
            .Where(item =>
            {
                string path = item.Substring(item.IndexOf(' ') + 1).TrimEnd(Path.DirectorySeparatorChar);
                return String.Equals(path, full, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
    }
#endif

    [Conditional("RAPTOR_E2E")]
    internal static void Record(string kind, string path)
    {
#if RAPTOR_E2E
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            full = path ?? "";
        }
        lock (gate)
            if (touches != null)
                touches.Add(kind + " " + full);
#endif
    }
}

internal sealed partial class PortableStorage
{
    // A system-folder directory created this recently is not created again. Folders on the share are never
    // removed by RAPTOR, and the limit means one deleted by hand is recreated within a minute.
    private static readonly TimeSpan EnsuredSharedFolderLifetime = TimeSpan.FromSeconds(60);
    private static readonly object ensuredFolderGate = new object();
    private static readonly HashSet<string> sharedFolderRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> ensuredSharedFolders = new Dictionary<string, long>(
        StringComparer.OrdinalIgnoreCase
    );

    private static long ElapsedTicks(TimeSpan span)
    {
        return (long)(span.TotalSeconds * Stopwatch.Frequency);
    }

    private static void RegisterSharedRoot(string root)
    {
        lock (ensuredFolderGate)
            sharedFolderRoots.Add(root);
    }

    // Creates a directory unless it is on a mapped system folder and was created moments ago. Local folders are
    // always created, because recovery can move the local copy away during a session.
    private static void EnsureDirectory(string directory)
    {
        long now = Stopwatch.GetTimestamp();
        bool shared;
        lock (ensuredFolderGate)
        {
            shared = sharedFolderRoots.Any(root =>
                directory.StartsWith(
                    root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase
                )
            );
            long ensuredAt;
            if (
                shared
                && ensuredSharedFolders.TryGetValue(directory, out ensuredAt)
                && now - ensuredAt < ElapsedTicks(EnsuredSharedFolderLifetime)
            )
                return;
        }
        ShareTouchProbe.Record("create-directory", directory);
        Directory.CreateDirectory(directory);
        if (shared)
            lock (ensuredFolderGate)
                ensuredSharedFolders[directory] = now;
    }

    // Forgets every remembered folder under root, so mapping a system folder (possibly one re-created at the same
    // path) creates its support folders again.
    private static void ForgetEnsuredDirectories(string root)
    {
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        lock (ensuredFolderGate)
            foreach (
                string directory in ensuredSharedFolders
                    .Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            )
                ensuredSharedFolders.Remove(directory);
    }

    // For code that lists, appends to or locks in a remembered system-folder directory. A folder deleted by hand or
    // lost in a share failover inside the 60-second window is created again and the action runs once more, as it
    // would have before the folder was remembered.
    private static T WithSharedDirectory<T>(string directory, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (DirectoryNotFoundException)
        {
            lock (ensuredFolderGate)
                ensuredSharedFolders.Remove(directory);
            EnsureDirectory(directory);
            return action();
        }
    }

    // The path of a support folder, without creating it, for code that only reads.
    private static string SupportDirectoryPath(string root, string name)
    {
        return Path.Combine(root, SystemDirectoryName, name);
    }

    // The path of a file in the System folder, without creating the folder, for code that only reads.
    private static string SystemFilePath(string root, string name)
    {
        return Path.Combine(root, SystemDirectoryName, name);
    }

    // True when this launcher holds the session's lease in memory. Before the request queue this is enough;
    // the fenced check runs after queueing, which is the time of check that matters.
    public bool HoldsLease(string systemId, string sessionId)
    {
        if (String.IsNullOrWhiteSpace(sessionId))
            return false;
        HeldLease held;
        lock (mapGate)
            return heldLeases.TryGetValue(systemId ?? "", out held)
                && String.Equals(held.SessionId, sessionId, StringComparison.Ordinal);
    }

    // Call under LeaseLock(systemId). Reuses a successful fence check younger than reuse; otherwise reads the
    // fence on the system folder. A failed check clears the reusable result.
    private bool LeaseFenceCurrent(string systemId, HeldLease held, TimeSpan reuse)
    {
        long now = Stopwatch.GetTimestamp();
        if (
            reuse > TimeSpan.Zero
            && held.FenceCheckedTimestamp != 0
            && now - held.FenceCheckedTimestamp < ElapsedTicks(reuse)
        )
            return true;
        bool matches = LeaseFenceMatches(systemId, held);
        held.FenceCheckedTimestamp = matches ? now : 0;
        return matches;
    }
}
