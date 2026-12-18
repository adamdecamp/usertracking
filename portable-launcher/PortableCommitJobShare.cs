using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Background Commit, BG-6: reaching the system folder for a job that resumes when R.A.P.T.O.R. starts, and recording a
// pause when Windows signs out (CommitJobRunner, PortableCommitJobStartup.cs, drives both).
//
// A job stores the folder as it was mapped (for example Z:\Systems\Alpha) and, when that was on a mapped drive, the UNC
// path behind it when the job was created (ResolvedUncPath). At sign-in a mapped drive can show as "Unavailable" until
// something reconnects it, and the startup entry can start R.A.P.T.O.R. before that. When the stored folder does not
// answer, the job reads and writes the system folder through a UNC path instead: the one WNetGetConnection reports for
// the drive now (it reports a remembered drive that is not connected too), or else the stored one. The local copy stays
// where it is: its folder is named from the stored path (LocalWorkspaceKeyRoot), never from the UNC path, so the job
// keeps its job file, publication journal and evidence. When no path answers, the runner retries on its schedule while
// the drive reconnects.
internal sealed partial class PortableStorage
{
    private const int MappedDriveConnected = 0;
    private const int MappedDriveRemembered = 1201; // ERROR_CONNECTION_UNAVAIL: remembered, not connected now.
    private const int MappedDriveNameTooLong = 234; // ERROR_MORE_DATA

    // By system: the UNC root the job mapped, and the stored root that names its local copy. Used only while the system
    // is still mapped to that UNC root; mapping the system again (Map, MapReadOnly) forgets it.
    private readonly Dictionary<string, Tuple<string, string>> commitJobShareRoots = new Dictionary<
        string,
        Tuple<string, string>
    >(StringComparer.Ordinal);

    // The UNC path behind a path on a mapped drive, or null for a local drive, a UNC path or no answer. Tests replace it.
    internal Func<string, string> MappedDriveUnc = WindowsMappedDriveUnc;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    internal static string WindowsMappedDriveUnc(string path)
    {
        if (
            String.IsNullOrEmpty(path)
            || path.Length < 2
            || path[1] != ':'
            || !Char.IsLetter(path[0])
            || path.Length > 2 && path[2] != '\\' && path[2] != '/'
        )
            return null;
        try
        {
            int length = 512;
            var remote = new StringBuilder(length);
            int result = WNetGetConnection(path.Substring(0, 2), remote, ref length);
            if (result == MappedDriveNameTooLong && length > 0 && length <= 32767)
            {
                remote = new StringBuilder(length);
                result = WNetGetConnection(path.Substring(0, 2), remote, ref length);
            }
            string share = remote.ToString().TrimEnd('\\');
            if (
                result != MappedDriveConnected && result != MappedDriveRemembered
                || !share.StartsWith(@"\\", StringComparison.Ordinal)
            )
                return null;
            string rest = path.Length > 3 ? path.Substring(3).TrimStart('\\', '/') : "";
            return rest.Length == 0 ? share : share + "\\" + rest;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    // The path that names the system's local copy: the mapped root, or the stored root for a job that maps a UNC path
    // while its stored folder does not answer.
    private string LocalWorkspaceKeyRoot(string systemId)
    {
        string root = Root(systemId);
        lock (mapGate)
        {
            Tuple<string, string> share;
            if (
                commitJobShareRoots.TryGetValue(systemId, out share)
                && String.Equals(share.Item1, root, StringComparison.OrdinalIgnoreCase)
            )
                return share.Item2;
        }
        return root;
    }

    // Call under mapGate, wherever the system is mapped again. True when the local copy's name changes with it.
    private bool ForgetUncStandIn(string systemId)
    {
        return commitJobShareRoots.Remove(systemId);
    }

    // Call under mapGate, from CachedMappings, which sets the system's root to its saved folder. True when the system is
    // mapped to a job's UNC stand-in and the saved folder must not replace it: on the local-first list, which does not
    // check that the saved folder answers (Z: may still be "Unavailable"), or when the saved folder is not the one that
    // names the job's local copy (that would re-key it). Otherwise the saved folder, which answers again, replaces the
    // stand-in and names the same local copy, and the stand-in is forgotten.
    private bool KeepsUncStandIn(string systemId, string savedRoot, bool localOnly)
    {
        Tuple<string, string> share;
        string current;
        if (
            !commitJobShareRoots.TryGetValue(systemId, out share)
            || !roots.TryGetValue(systemId, out current)
            || !String.Equals(share.Item1, current, StringComparison.OrdinalIgnoreCase)
        )
            return false;
        if (
            localOnly
            || !String.Equals(share.Item2.TrimEnd('\\'), savedRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
        )
            return true;
        ForgetUncStandIn(systemId);
        return false;
    }

    // For MapForCommitJob when the stored folder does not answer: the UNC root to read and write through, or null.
    private string CommitJobShareRoot(string storedRoot, string storedUncPath)
    {
        string current;
        try
        {
            current = MappedDriveUnc(storedRoot);
        }
        catch
        {
            current = null;
        }
        foreach (string candidate in new[] { current, storedUncPath })
        {
            if (String.IsNullOrWhiteSpace(candidate))
                continue;
            try
            {
                string full = NormalizeRootPath(candidate);
                if (Directory.Exists(full))
                    return full;
            }
            catch { }
        }
        return null;
    }

    // For S0: the job's stored root (the path that names its local copy) and the UNC path behind it, or "" when there
    // is none (a UNC or local folder) or it is too long to store.
    private void SetCommitJobPaths(CommitJob job, string systemId)
    {
        string stored = LocalWorkspaceKeyRoot(systemId),
            root = Root(systemId),
            unc = null;
        if (!String.Equals(stored, root, StringComparison.OrdinalIgnoreCase))
            unc = root;
        else
            try
            {
                unc = MappedDriveUnc(stored);
            }
            catch { }
        job.MappedPath = stored;
        job.ResolvedUncPath = unc != null && unc.Length <= CommitJobTextLimit ? unc : "";
    }

    // For a Windows sign-out (WM_ENDSESSION): records the job as paused in its local job file, only when no run holds
    // the job (a run saves its own pause at its next safe point). Nothing in the system folder is read or written: the
    // job file and the folder mapping are local. False when a run holds the job, no pending job could be read, or the
    // file could not be saved; the job then resumes from its last saved step, the same way.
    internal bool PauseCommitJobForSignOut(string systemId, string message)
    {
        if (!Monitor.TryEnter(commitJobRunGate))
            return false;
        try
        {
            CommitJobLoadResult load = LoadCommitJob(systemId);
            if (
                load.Status != CommitJobLoadStatus.Loaded
                || load.Job.Phase == "stopped"
                || load.Job.Phase == "needs-reconciliation"
                || load.Job.Phase == "failed"
            )
                return false;
            load.Job.Phase = "paused";
            load.Job.NextRetryUtc = "";
            load.Job.LastError = message;
            SaveCommitJob(load.Job);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Monitor.Exit(commitJobRunGate);
        }
    }
}
