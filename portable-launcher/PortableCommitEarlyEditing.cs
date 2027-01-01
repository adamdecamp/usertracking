using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

// Editing while a background Commit writes its late copies (PortableCommitLate.cs). The page that started the Commit with
// Commit Session gets Full Access back in memory once the records, their checksum and the COMMIT line are in the system
// folder. Nothing is written for it, on the share or here, and the fence stays as it is. What the page saves from then on
// goes to the local copy only, survives a restart and goes with the next Commit; the running job takes its copies from the
// request in its own file.
//
// Who holds the lease (HeldLease.SessionId / LateJobId), and what the page may do:
//
//  1  Commit Session selected                       page / -    edit
//  2  Handed to the job (commit-start)              job  / -    view only
//  3  Evidence, moves, records file, checksum       job  / -    view only
//  4  COMMIT line                                   job  / -    view only
//  5  The late copies begin                         job  / -    view only
//  6  Released, when the fence is read and current  page / job  edit; nothing else that writes the system folder
//  7  Catalog heads, backup, CSV                    page / job  the same
//  7a The copies pause and are tried again          page / job  the same
//  7b The window was closed or reloaded             page / job  nobody is there to edit; released at the end
//     The page gave Full Access up itself           job  / -    the same
//  7c The lock file closed (a sleep)                -    / -    view only; the next run takes the lease and releases again
//  8  Marker cleared, backup queue, job file gone   page / job  the same
//  9  End                                           page / -    edit, Commit; renewed now, as at any hand-back
//  9a The loop ends any other way                   -    / -    the page has to take Full Access again, with a new
//                                                               generation, so the job file can never match it
//  9b Exit, or Windows signs out                    job  / -    the lock goes with the launcher; resumed at the next start
//
// Not released: Log Off, a foreground Commit, a job resumed at the start, a job with no copy left to write, a session that
// left Full Access, a fence that cannot be read or names someone else, and with the switch off. The page then waits for
// the end, as in the releases before.
//
// Taken over by another computer during the copies: the job writes no more of them, the page keeps the lease in memory and
// its Full Access warning, and everything that writes the system folder reads the fence first and is refused.
internal sealed partial class PortableStorage
{
    // Turns editing during the late copies off in one place. Everything then works as in 1.9.29.
    private static readonly bool EditDuringCopiesReleased = true;

    internal static bool EditDuringCopies
    {
        get { return EditDuringCopiesForTests ?? EditDuringCopiesReleased; }
    }

    // Tests set it to run with the switch on or off, whatever it says.
    internal static bool? EditDuringCopiesForTests { get; set; }

    // Whether the background Commit may use the lease: it holds it, or the page edits while the job goes on.
    private static bool HoldsForJob(HeldLease held, string jobId)
    {
        return held != null
            && !String.IsNullOrEmpty(jobId)
            && (
                String.Equals(held.SessionId, jobId, StringComparison.Ordinal)
                || String.Equals(held.LateJobId, jobId, StringComparison.Ordinal)
            );
    }

    /// <summary>
    /// Gives the page Full Access back while the job goes on using it. One read of the fence, and no write. False when
    /// the job does not hold a lease that is current; nothing has changed then.
    /// </summary>
    internal bool LetPageEditDuringCopies(string systemId, string jobId, string session)
    {
        if (!EditDuringCopies)
            return false;
        ValidateSessionId(session);
        CommitStep("endLock");
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (!HoldsForJob(held, jobId) || LeftCommitJobRefusal(systemId, false) != null)
                return false;
            // A run after a pause: the page has it since the run before.
            if (held.LateJobId != null)
                return String.Equals(held.SessionId, session, StringComparison.Ordinal);
            if (!LeaseFenceCurrent(systemId, held))
                return false;
            lock (mapGate)
            {
                held.LateJobId = jobId;
                held.SessionId = session;
                held.LastRenewedUtc = DateTime.UtcNow;
            }
            return true;
        }
    }

    // Call under LeaseLock. The end of a Commit: true when the page had the lease together with the job. It counts as
    // renewed now: a page that logs off does not renew it while it waits, and its last Commit comes after this.
    private bool EndEditDuringCopies(HeldLease held, string jobId, string session)
    {
        lock (mapGate)
        {
            if (
                held == null
                || !String.Equals(held.LateJobId, jobId, StringComparison.Ordinal)
                || !String.Equals(held.SessionId, session, StringComparison.Ordinal)
            )
                return false;
            held.LateJobId = null;
            held.LastRenewedUtc = DateTime.UtcNow;
            return true;
        }
    }

    // Call under mapGate. The page gives Full Access up during the copies: the job keeps it, and the lock file stays open.
    // False when no job uses the lease.
    private static bool LeaveLeaseToLateJob(HeldLease held)
    {
        if (held.LateJobId == null)
            return false;
        held.SessionId = held.LateJobId;
        held.LateJobId = null;
        return true;
    }

    // The same when the launcher is closing. Nothing is written: Windows may be ending the session.
    internal void LeaveLeaseToCommitJob(string systemId, string jobId)
    {
        lock (LeaseLock(systemId))
            lock (mapGate)
            {
                HeldLease held;
                if (heldLeases.TryGetValue(systemId, out held) && HoldsForJob(held, jobId))
                    LeaveLeaseToLateJob(held);
            }
    }

    // Releases the lease the job uses as a whole, also when the page edits with it.
    internal void CloseCommitJobLease(string systemId, string jobId)
    {
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
            {
                if (!heldLeases.TryGetValue(systemId, out held) || !HoldsForJob(held, jobId))
                    return;
                heldLeases.Remove(systemId);
            }
            DisposeLease(held, true);
        }
    }

    // The saved mappings are asked for without creating folders in the system folder meanwhile.
    private bool PageEditsDuringCopies(string systemId)
    {
        HeldLease held;
        lock (mapGate)
            return heldLeases.TryGetValue(systemId, out held) && held.LateJobId != null;
    }

    // What the status says while the page edits: without the warnings about the copies, which are told when the Commit has
    // ended. Otherwise the page could take one for a warning of the records, which it has shown already.
    internal static string[] WarningsBeforeCopies(string[] warnings)
    {
        return warnings.Where(item => !item.StartsWith(LateWarningStart, StringComparison.Ordinal)).ToArray();
    }

    // Whether the records file is still the one this Commit wrote. Asked by a run that did not write it: a backup made
    // from the job's request must never follow newer records. A file error pauses the job.
    private bool LateRecordsInPlace(CommitJob job, string root)
    {
        CommitStep("endBackup");
        return String.Equals(
            Sha256Bytes(ReadAllBytesWithRetry(SystemFile(root, ManifestFilename), ManifestLimit)),
            job.S3Result.FinalManifestSha256,
            StringComparison.OrdinalIgnoreCase
        );
    }
}

internal sealed partial class CommitJobRunner
{
    /// <summary>The page was let edit during the copies of the pending Commit.</summary>
    internal bool EditingReleased
    {
        get
        {
            lock (gate)
                return active && released;
        }
    }

    /// <summary>Whether this page session edits now while the Commit of this system writes its copies.</summary>
    internal bool EditingAllowed(string requestedSystemId, string session)
    {
        lock (gate)
            if (!active || !released || !String.Equals(requestedSystemId, systemId, StringComparison.Ordinal))
                return false;
        return storage.HoldsLease(requestedSystemId, session);
    }

    // On the job's thread, before the first late copy. The counts of the Commit are shown with the release, so they are
    // filled in first. The fence is read outside the gate, which the tray and every request take. Whatever goes wrong here
    // leaves the page waiting for the end of the job.
    private void LetPageEdit(string system, PortableStorage.CommitJob job)
    {
        try
        {
            Dictionary<string, object> published = PublishSummary(job.PublishResponse);
            string session;
            lock (gate)
            {
                session = handBackSession;
                if (session == null)
                    return;
                s3 = job.S3Result;
                if (published != null)
                    summary = published;
            }
            if (!SessionWantsLease() || !storage.LetPageEditDuringCopies(system, job.JobId, session))
                return;
            bool left;
            lock (gate)
            {
                left = handBackSession == null;
                released = true;
            }
            if (left)
                storage.LeaveLeaseToCommitJob(system, job.JobId);
            Raise(null, false);
        }
        catch (Exception failure)
        {
            Program.WriteLocalError("Commit: editing stays off until the copies are written", failure);
        }
    }

    // The window of the page that started the Commit closes or is reloaded, before or during the copies. The browser may
    // end the page right after it said so, and its lease-release never comes. Nobody takes the lease back at the end, so
    // a page opened meanwhile can have Full Access then. What the closing page still sends is answered as before.
    internal void NotePageClosed(string session)
    {
        lock (gate)
            if (
                active
                && PortableStorage.EditDuringCopies
                && handBackSession != null
                && String.Equals(session, handBackSession, StringComparison.Ordinal)
            )
                handBackSession = null;
    }

    // The page released Full Access of this system during the copies. Nobody takes the lease back at the end, whoever
    // holds it now.
    internal void NotePageLeft(string requestedSystemId, string session)
    {
        lock (gate)
            if (
                active
                && released
                && String.Equals(requestedSystemId, systemId, StringComparison.Ordinal)
                && String.Equals(session, handBackSession, StringComparison.Ordinal)
            )
                handBackSession = null;
    }

    // S5 for Commit Session: a completed job's lease goes back to the page session, so nobody can take Full Access in
    // between and the page keeps its session. A run that did not complete keeps the lease as usual. When the launcher
    // session left Full Access meanwhile, the page is gone, or the hand-back fails, the lease is released as the worker
    // would have.
    private void HandLeaseBack(string system, PortableStorage.CommitJobRunResult result)
    {
        string id = result.Job == null ? null : result.Job.JobId,
            session;
        if (String.IsNullOrEmpty(id) || result.Outcome != PortableStorage.CommitJobRunOutcome.Completed)
            return;
        lock (gate)
            session = handBackSession;
        try
        {
            if (session != null && SessionWantsLease() && storage.HandCommitJobLeaseBack(system, id, session))
            {
                lock (gate)
                    if (handBackSession != null)
                        return;
                // The page left just now; its own release may have come before the hand-back.
                storage.ReleaseLease(system, session);
                return;
            }
        }
        catch { }
        try
        {
            storage.CloseCommitJobLease(system, id);
        }
        catch { }
    }

    // Before the job counts as ended. A loop that ends without completing the job may leave its file, and while the page
    // kept the same name and generation that file could still match the lease after newer Commits of the page. So the page
    // loses the lease first. When the launcher is closing the job keeps it, and nothing is written here (PauseForSignOut).
    private void EndEditingWithLoop(string system, PortableStorage.CommitJobRunResult result, bool stopping)
    {
        string id;
        lock (gate)
        {
            if (!released)
                return;
            id = jobId;
        }
        bool retries =
            result.Outcome == PortableStorage.CommitJobRunOutcome.Paused
            || result.Outcome == PortableStorage.CommitJobRunOutcome.Waiting
            || result.Outcome == PortableStorage.CommitJobRunOutcome.NotMapped;
        if (result.Outcome == PortableStorage.CommitJobRunOutcome.Completed || retries && !stopping)
            return;
        try
        {
            if (retries)
                storage.LeaveLeaseToCommitJob(system, id);
            else
                storage.CloseCommitJobLease(system, id);
        }
        catch { }
    }
}

internal sealed partial class TrackerContext
{
    private const string CommitJobNewEditsExitText =
        "\n\nChanges saved since the Commit stay on this computer and go with the next Commit.";

    private void RequestBrowserClosed(string leaseSession)
    {
        CommitJobs.NotePageClosed(leaseSession);
        RequestShutdown("browser-closed");
    }

    // The refusal of a request while a Commit is pending, or null. Until the page may edit again, and for every other
    // session, it is the one of LauncherPolicy.CommitJobRefusal alone.
    private string CommitJobRefusalNow(
        string systemId,
        string action,
        string method,
        string leaseSession,
        string target
    )
    {
        if (action == "lease-release" && method == "POST")
            CommitJobs.NotePageLeft(systemId, leaseSession);
        // Read before the Commit itself: when it ends in between, nothing is refused because of it.
        bool released = CommitJobs.EditingReleased,
            allowed = released && CommitJobs.EditingAllowed(systemId, leaseSession);
        string active = CommitJobs.ActiveSystemId,
            refusal = LauncherPolicy.CommitJobRefusal(
                PortableStorage.BackgroundCommitEnabled,
                active,
                systemId,
                action,
                method
            );
        if (!released || active == null)
            return refusal;
        // Leaving Full Access and choosing a folder are refused for every system.
        if (systemId == null || refusal != null && systemId != active)
            return LauncherPolicy.CommitCopiesInProgressMessage;
        return allowed
            ? LauncherPolicy.CommitCopiesRefusal(action, method, OptionalQueryValue(target, "direct") == "1")
            : refusal;
    }

    // Asked again once a request has its turn: it may have been sent before the Commit, and the page holds Full Access
    // again. True when it answered.
    private async Task<bool> RefuseWhileEditing(
        NetworkStream stream,
        string systemId,
        string action,
        string method,
        string leaseSession,
        string target
    )
    {
        return CommitJobs.EditingAllowed(systemId, leaseSession)
            && await RefuseForCommitJob(stream, systemId, action, method, leaseSession, target);
    }
}
