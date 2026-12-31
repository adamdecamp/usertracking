using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Background Commit: Full Access goes from the page session to the job and back without a write to the system folder.
//
// The lock file stays open throughout, so nobody else can take Full Access, and the Full Access record (the fence) keeps
// the page session's name and generation. Only the lease in memory changes hands (HeldLease.SessionId); every check of
// the fence compares it with the name it was written with (HeldLease.RecordSessionId).
//
// The page has the same name and generation again after a hand-over that failed, so they alone do not prove that a job
// file left on this computer may publish: it could put its old records over newer changes. Therefore:
// - the job file says handedOver, with that name and generation, before the lease moves in memory; nothing after that
//   save can fail;
// - when that save fails, the hand-over fails and the job file is deleted. While it cannot be deleted, every save,
//   Commit and hand-back is refused (leftCommitJobs), so there are no newer changes it could replace. When Full Access
//   is given up first, the fence is written once more with a new generation (WithdrawLeftCommit), so the file that
//   is left no longer matches it;
// - a job continues in a new launcher run only when the fence names the job itself (it took Full Access again, or an
//   earlier release handed it over), or when the file says handedOver and the fence has exactly that name and
//   generation. Whoever takes Full Access in between, this computer's page too, writes a new generation;
// - a job that has not started its publish also stops when the local copy is not as it was when the job was made. A
//   local copy that is in use pauses it, for a limited number of runs; a damaged one does not hold it up.
//
// An earlier release knows only a fence that names the job. It stops a job of this release that it finds, and the
// changes stay in the local copy.
internal sealed partial class PortableStorage
{
    // A job whose first save or hand-over failed and whose file could not be deleted. Held is the page's lease when the
    // file may say handedOver with its name and generation; null when the file cannot publish: it was never handed
    // over, or it was withdrawn.
    private sealed class LeftCommitJob
    {
        public string JobId;
        public string JobPath;
        public string FencePath;
        public HeldLease Held;
    }

    // What a job can learn from the local copy. State is null and Records "" when they are missing or damaged. Busy: a
    // file is there and cannot be opened or read now, so nothing is known about it.
    private sealed class CommitJobLocalCopy
    {
        public LocalWorkspaceState State;
        public string Records = "";
        public bool Busy;
    }

    // By system id. Guarded by commitJobGate.
    private readonly Dictionary<string, LeftCommitJob> leftCommitJobs = new Dictionary<string, LeftCommitJob>(
        StringComparer.Ordinal
    );

    // The job whose runs found the local copy busy one after the other, and how many. Only the worker's run uses it.
    private string busyLocalCopyJob;
    private int busyLocalCopyRuns;

    internal const string LocalCopyBusySentence = "The local copy on this computer could not be read.";

    // The answers while such a file is there: to a save or another change, and to a Commit.
    internal const string LeftCommitJobMessage =
        "Nothing was saved: a background Commit could not start, and Windows does not let R.A.P.T.O.R. delete its file on this computer. Another program may have the file open. Try again in a minute; R.A.P.T.O.R. tries to delete the file each time, and saving works again once it is gone.";
    internal const string LeftCommitStartMessage =
        "The Commit did not start. The changes saved before it are kept in the local copy. Windows does not let R.A.P.T.O.R. delete the file of a background Commit on this computer; another program may have the file open. Try again in a minute; R.A.P.T.O.R. tries to delete the file each time, and saving and Commit work again once it is gone.";

    // Added while the file could still publish (LeftCommitJob.Held).
    internal const string LeftCommitJobStopNote =
        " If you sign out of Windows before then, or the computer, the network or R.A.P.T.O.R. stops unexpectedly, that Commit may still be made the next time R.A.P.T.O.R. opens.";

    // S1 hand-off. Under the lease lock, and only while the page's lease is current (a real fence read). False when the
    // page holds no current lease or the job could not be saved as handed over: the page then keeps its lease, and the
    // job file is gone or every change is refused until it is (RequireNoLeftCommit).
    internal bool HandOffLeaseToCommitJob(string systemId, string fromSessionId, CommitJob job)
    {
        ValidateSessionId(fromSessionId);
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            // Handed over before: the job file is in use.
            if (held != null && String.Equals(held.SessionId, job.JobId, StringComparison.Ordinal))
                return false;
            if (
                held == null
                || !String.Equals(held.SessionId, fromSessionId, StringComparison.Ordinal)
                || !LeaseFenceCurrent(systemId, held)
            )
            {
                RemoveFailedCommitJob(systemId, job.JobId, 3, null);
                return false;
            }
            NoteCommitJobFence(job, held);
            job.HandedOver = true;
            job.Phase = "lease";
            try
            {
                SaveCommitJob(job);
            }
            catch (Exception error)
            {
                Program.WriteLocalError("Background Commit hand-over: the job file was not saved", error);
                RemoveFailedCommitJob(systemId, job.JobId, 3, held);
                return false;
            }
            lock (mapGate)
                held.SessionId = job.JobId;
            return true;
        }
    }

    // S5 for Commit Session, the reverse: the completed job's lease is the page session's again, and it counts as
    // renewed now. The job file was deleted before (FinishCommitJob). False when the job does not hold a current lease;
    // the caller then releases what the job still holds.
    internal bool HandCommitJobLeaseBack(string systemId, string jobId, string toSessionId)
    {
        ValidateSessionId(toSessionId);
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (
                held == null
                || !String.Equals(held.SessionId, jobId, StringComparison.Ordinal)
                || LeftCommitJobRefusal(systemId, false) != null
                || !LeaseFenceCurrent(systemId, held)
            )
                return false;
            lock (mapGate)
            {
                held.SessionId = toSessionId;
                held.LastRenewedUtc = DateTime.UtcNow;
            }
            return true;
        }
    }

    // The name and generation the fence has for the lease the job holds, or is about to be given.
    private static void NoteCommitJobFence(CommitJob job, HeldLease held)
    {
        job.FenceSessionId = held.RecordSessionId;
        job.FenceGeneration = held.Generation;
    }

    // Whether the fence, read while this launcher holds no lease for the job, still stands for the job's lease.
    private static bool CommitJobHasFence(CommitJob job, string owner, long generation)
    {
        return String.Equals(owner, job.JobId, StringComparison.Ordinal)
            || job.HandedOver
                && generation == job.FenceGeneration
                && String.Equals(owner, job.FenceSessionId, StringComparison.Ordinal);
    }

    // The job was saved, and R.A.P.T.O.R. stopped before the hand-over.
    private static bool CommitJobNeverHadLease(CommitJob job)
    {
        return !job.HandedOver && job.FenceGeneration == 0;
    }

    // Reads the state and the records of the local copy for a job. A file that another program holds for a moment is
    // tried again.
    private CommitJobLocalCopy ReadCommitJobLocalCopy(string systemId)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId),
            statePath = LocalWorkspaceStatePath(workspaceRoot);
        var local = new CommitJobLocalCopy { State = ReadLocalWorkspaceState(workspaceRoot) };
        if (local.State == null && File.Exists(statePath))
            try
            {
                using (new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
                local.State = ReadLocalWorkspaceState(workspaceRoot);
            }
            catch (Exception error)
            {
                local.Busy = IsFileBusy(error);
            }
        if (local.Busy)
            return local;
        Stopwatch clock = Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
            try
            {
                local.Records = StateHash(ReadLocalWorkspaceDatabase(workspaceRoot));
                return local;
            }
            catch (Exception error)
            {
                if (!IsFileBusy(error))
                    return local;
                if (attempt == 4 || clock.ElapsedMilliseconds > 2000)
                {
                    local.Busy = true;
                    return local;
                }
                Thread.Sleep(150 * attempt);
            }
    }

    // The file is there, and Windows does not let it be opened or read now. A missing or damaged file is not busy.
    private static bool IsFileBusy(Exception error)
    {
        return error is UnauthorizedAccessException
            || error is IOException && !(error is FileNotFoundException || error is DirectoryNotFoundException);
    }

    // The second guard, for a job of this release whose publish has not started: the local copy must still be as it was
    // when the job was made, or hold the records the job asks for. Owned when it is, Lost when it is not. Unknown when
    // it cannot be read now, and Lost after as many such runs as the retry table has steps, so that Full Access is not
    // held without end. A damaged or missing part holds no newer change that can be read, so it is passed by: the
    // publish saves the job's records over damaged ones and refuses a damaged state, as the foreground Commit does. A
    // publish that has started may have changed the local copy itself, so it is not asked then.
    private CommitJobLeaseState CommitJobLocalCopyState(CommitJob job, out string reason)
    {
        reason = "";
        if (job.PublishStarted || !job.HandedOver)
            return CommitJobLeaseState.Owned;
        CommitJobLocalCopy local = ReadCommitJobLocalCopy(job.SystemId);
        busyLocalCopyRuns =
            !local.Busy ? 0
            : busyLocalCopyJob == job.JobId ? busyLocalCopyRuns + 1
            : 1;
        busyLocalCopyJob = job.JobId;
        if (local.Busy)
        {
            bool last = busyLocalCopyRuns >= CommitJobRetryDelays.Length;
            reason = LocalCopyBusySentence + (last ? " R.A.P.T.O.R. tried several times; nothing was published." : "");
            return last ? CommitJobLeaseState.Lost : CommitJobLeaseState.Unknown;
        }
        if (
            (
                local.State == null
                || String.Equals(local.State.BaseSharedSha256, job.BaseSharedSha256, StringComparison.OrdinalIgnoreCase)
            )
            && (
                local.Records == ""
                || String.IsNullOrEmpty(job.LocalStateHash)
                || String.Equals(local.Records, job.LocalStateHash, StringComparison.OrdinalIgnoreCase)
                || String.Equals(local.Records, job.RequestedStateHash, StringComparison.OrdinalIgnoreCase)
                || LocalRecordsAreRequested(job)
            )
        )
            return CommitJobLeaseState.Owned;
        reason = "The records in the local copy changed after this Commit was made, so it was not published.";
        return CommitJobLeaseState.Lost;
    }

    // The records in the local copy are the job's own, saved in the present format of the records.
    private bool LocalRecordsAreRequested(CommitJob job)
    {
        try
        {
            object requested = ObjectDictionary(
                json.DeserializeObject(new UTF8Encoding(false, true).GetString(job.Envelope))
            )["database"];
            return SameDatabaseContent(
                MigrateDatabaseObject(ObjectDictionary(requested)),
                ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(job.SystemId))
            );
        }
        catch
        {
            return false;
        }
    }

    // Deletes the file of a job whose first save or hand-over failed after the file was in place. True when it is
    // certainly gone, or is another job's. Otherwise the job is remembered, with the page's lease (held) when the file
    // may say handedOver, and every change is refused until a later try finds the file gone.
    private bool RemoveFailedCommitJob(string systemId, string jobId, int tries, HeldLease held)
    {
        string path = CommitJobPath(systemId);
        bool gone = false;
        for (int attempt = 0; attempt < tries && !gone; attempt++)
        {
            if (attempt > 0)
                Thread.Sleep(100 * attempt);
            CommitJobLoadResult load = LoadCommitJob(systemId);
            if (load.Status == CommitJobLoadStatus.Loaded && load.Job.JobId != jobId)
                gone = true;
            else
                try
                {
                    DeleteCommitJob(systemId);
                    gone = CommitJobFileIsAbsent(path);
                }
                catch (Exception error)
                {
                    if (attempt + 1 == tries && tries > 1)
                        Program.WriteLocalError(
                            "Background Commit: the file of a job that failed was not deleted",
                            error
                        );
                }
        }
        lock (commitJobGate)
            if (gone)
                leftCommitJobs.Remove(systemId);
            else if (!leftCommitJobs.ContainsKey(systemId))
                leftCommitJobs[systemId] = new LeftCommitJob
                {
                    JobId = jobId,
                    JobPath = path,
                    FencePath = LeaseFencePath(systemId),
                    Held = held,
                };
        return gone;
    }

    // Null when no job file is left over from a job that failed, after one more try to delete it; else the refusal.
    internal string LeftCommitJobRefusal(string systemId, bool commit)
    {
        LeftCommitJob left;
        lock (commitJobGate)
            if (!leftCommitJobs.TryGetValue(systemId ?? "", out left))
                return null;
        if (RemoveFailedCommitJob(systemId, left.JobId, 1, null))
            return null;
        return (commit ? LeftCommitStartMessage : LeftCommitJobMessage)
            + (left.Held == null ? "" : LeftCommitJobStopNote);
    }

    internal void RequireNoLeftCommit(string systemId)
    {
        string refusal = LeftCommitJobRefusal(systemId, false);
        if (refusal != null)
            throw new IOException(refusal);
    }

    // The name the fence gets when Full Access is given up while a job file is left over.
    private static string WithdrawnCommitJobName(string jobId)
    {
        return "withdrawn-" + jobId;
    }

    // Called by DisposeLease while the lock file is still open. The operator was told that the Commit did not start, so
    // a file that still cannot be deleted must not publish at the next start: the fence gets a new generation. Only a
    // fence that still stands for this lease is written. The paths are the remembered ones, because the system may be
    // mapped to another folder by now.
    private void WithdrawLeftCommit(HeldLease held)
    {
        LeftCommitJob left;
        lock (commitJobGate)
        {
            KeyValuePair<string, LeftCommitJob> item = leftCommitJobs.FirstOrDefault(entry =>
                Object.ReferenceEquals(entry.Value.Held, held)
            );
            left = item.Value;
            if (left == null)
                return;
            try
            {
                File.Delete(left.JobPath);
            }
            catch { }
            if (CommitJobFileIsAbsent(left.JobPath))
            {
                leftCommitJobs.Remove(item.Key);
                return;
            }
        }
        try
        {
            string owner;
            long generation;
            if (!held.Stream.CanWrite || !TryReadLeaseFenceOwnerAt(left.FencePath, out owner, out generation))
                throw new IOException("The Full Access record could not be read.");
            if (generation == held.Generation && String.Equals(owner, held.RecordSessionId, StringComparison.Ordinal))
                WriteLeaseRecord(left.FencePath, generation + 1, WithdrawnCommitJobName(left.JobId));
            lock (commitJobGate)
                left.Held = null;
        }
        catch (Exception error)
        {
            Program.WriteLocalError("Background Commit: a job that failed was not withdrawn", error);
        }
    }
}

internal sealed partial class TrackerContext
{
    // After queueing, so a request that waited behind the failed commit-start is refused too. Every request that needs
    // Full Access to change something, commit-start included; reads and giving Full Access up go on.
    private async Task<bool> RefuseForLeftCommitJob(NetworkStream stream, string systemId, string action, string method)
    {
        if (method != "POST" && method != "DELETE" || !StorageActionRequiresLease(action, method))
            return false;
        string refusal = storage.LeftCommitJobRefusal(
            systemId,
            action == "commit-start" || action == "workspace-publish"
        );
        if (refusal == null)
            return false;
        await Respond(stream, 409, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal), false, "no-store");
        return true;
    }

    // For StartCommitJob: 409 with the text as it is, and without the refusal mark, because the page must not commit in
    // the foreground beside the file.
    private void RequireNoLeftCommitJobAtStart(string systemId)
    {
        string refusal = storage.LeftCommitJobRefusal(systemId, true);
        if (refusal != null)
            throw new CommitStartConflictException(refusal);
    }
}
