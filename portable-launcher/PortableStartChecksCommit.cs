using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

// The first part of the Commit gate (PortableStartChecksGate.cs): Commit copies nothing to the system folder unless
// the start-up checks of that folder have all passed in this launcher run.
//
// After a fast start (PortableStartQuick.cs) they are made by the background run, so a Commit soon after opening
// waits for that run (JoinStartChecks). What the run left pending or unread is then made on the Commit's own thread.
// A background Commit that continues after R.A.P.T.O.R. was started again finds the stages pending and makes them all.
// After a complete check, or once the run has passed, nothing is waited for and nothing is read here.
internal sealed partial class PortableStorage
{
    // The live progress phase of a Commit that waits for the start-up checks or makes them.
    internal const string StartChecksProgressPhase = "start-checks";

    /// <summary>
    /// The foreground Commit of the page that holds Full Access as sessionId. The route asked for the lease before the
    /// Commit began. When the Commit then waited for the start-up checks, or made them, it is asked for again.
    /// </summary>
    internal string PublishForSession(string systemId, byte[] bytes, string sessionId)
    {
        return PublishWorkspace(systemId, bytes, null, sessionId);
    }

    // sessionId is the page session of a foreground Commit, or null for a background Commit, whose requireLease asks for
    // its lease here and again right after (CheckSharedRecordsBeforeCommit), and for a caller without a session.
    //
    // The checks can take minutes. The foreground Commit therefore looks at the lease this launcher holds while it
    // waits, and reads the fence in the system folder before each part that can write there and once more at the end:
    // when Full Access was released, taken over or cannot be confirmed, Commit stops before its first write.
    private void FinishStartChecksForCommit(string systemId, string sessionId, Action requireLease)
    {
        if (StartChecksPassed(systemId))
        {
            RemoveStartChecksProgress(systemId);
            return;
        }
        ShowStartChecksProgress(LocalWorkspaceRoot(systemId));
        try
        {
            if (sessionId == null)
                EnsureStartChecks(systemId, requireLease);
            else
                EnsureStartChecksPassed(
                    systemId,
                    () =>
                    {
                        if (!HoldsLease(systemId, sessionId))
                            throw new PublicationLeaseLostException();
                    },
                    () => RequireCommitSession(systemId, sessionId)
                );
        }
        finally
        {
            RemoveStartChecksProgress(systemId);
        }
        if (sessionId != null)
            RequireCommitSession(systemId, sessionId);
    }

    // Read as RequireStartChecksFence reads it, without LeaseLock, because one caller holds RootLock.
    private void RequireCommitSession(string systemId, string sessionId)
    {
        HeldLease held;
        lock (mapGate)
            heldLeases.TryGetValue(systemId, out held);
        string reason;
        if (
            held == null
            || !String.Equals(held.SessionId, sessionId, StringComparison.Ordinal)
            || ReadLeaseFence(systemId, held, true, out reason) != LeaseFenceState.Current
        )
            throw new PublicationLeaseLostException();
    }

    // The page and the background Commit's status read this file. A Commit is not stopped when it cannot be written.
    private void ShowStartChecksProgress(string workspaceRoot)
    {
        try
        {
            WriteLiveProgress(workspaceRoot, StartChecksProgressPhase, "", 0, 0, null);
        }
        catch { }
    }

    // The page and the job's status may be reading the file, and a file that is read cannot be deleted, so the delete is
    // tried a few times. One that stays, or that a launcher left when it ended during the wait, is removed when the next
    // Commit begins. The progress of any other phase is left alone.
    private void RemoveStartChecksProgress(string systemId)
    {
        string path = LocalWorkspaceSystemPath(LocalWorkspaceRoot(systemId), LocalWorkspacePublicationLiveFilename);
        for (int attempt = 1; File.Exists(path); attempt++)
            try
            {
                Dictionary<string, object> shown = ObjectDictionary(
                    json.DeserializeObject(ReadWorkspacePublicationProgress(systemId))
                );
                if (!String.Equals(shown["phase"] as string, StartChecksProgressPhase, StringComparison.Ordinal))
                    return;
                File.Delete(path);
            }
            catch (Exception)
            {
                if (attempt == 5)
                    return;
                Thread.Sleep(50 * attempt);
            }
    }

    private void EnsureStartChecks(string systemId, Action requireLease)
    {
        EnsureStartChecksPassed(systemId, requireLease, requireLease);
    }

    // Called by PublishWorkspace after the request was saved in the local copy and before anything is copied to the
    // system folder, for the foreground Commit and the background Commit job alike. whileWaiting is asked every few
    // seconds during a wait, beforeWrite before each part that can write the system folder. Both throw to stop.
    //
    // A failure remembered from an earlier check (in this launcher run or a previous one) refuses the Commit at once,
    // with nothing read from the system folder. With every stage passed nothing is read either. Otherwise the pending
    // stages run here in order: records, audit log, backup. A stage that fails is run a second time after the system
    // folder has listed its records file, and is a failure only when it fails again and the folder still answers. The
    // failure is then remembered (RecordStartCheckFailure) and the Commit refused. A file or network error is thrown
    // as it is and leaves the stage pending, so the background Commit job pauses and tries again.
    //
    // A system folder that lists no records file has no records and no backup of them to check, so nothing is run for
    // it; the Commit then creates the records (MarkStartChecksForNewRecords).
    private void EnsureStartChecksPassed(string systemId, Action whileWaiting, Action beforeWrite)
    {
        string root = Root(systemId),
            keyRoot = LocalWorkspaceKeyRoot(systemId);
        StartChecksRun run = StartChecksRunFor(keyRoot);
        ActiveStartChecks own;
        do
        {
            StartCheckFailure remembered;
            bool passed;
            lock (startChecksGate)
            {
                remembered = run.Failure;
                passed = run.Passed;
            }
            if (remembered != null)
                throw CommitCheckRefusal(
                    RememberedStartCheckFailure(remembered) + SelectVerifySentence,
                    "a problem that an earlier check found in the system folder",
                    true,
                    null
                );
            if (passed)
                return;
            own = JoinStartChecks(systemId, run, whileWaiting);
        } while (own == null);
        try
        {
            RunMissingStartChecks(systemId, root, keyRoot, run, beforeWrite);
        }
        finally
        {
            EndStartChecks(systemId, keyRoot, run, own, false);
        }
    }
}
