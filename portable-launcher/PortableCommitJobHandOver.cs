using System;
using System.Collections.Generic;
using System.IO;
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
//   Commit and hand-back is refused (leftCommitJobs), so there are no newer changes it could replace;
// - a job continues in a new launcher run only when the fence names the job itself (it took Full Access again, or an
//   earlier release handed it over), or when the file says handedOver and the fence has exactly that name and
//   generation. Whoever takes Full Access in between, this computer's page too, writes a new generation;
// - a job that has not started its publish also stops when the local copy is not as it was when the job was made.
//
// An earlier release knows only a fence that names the job. It stops a job of this release that it finds, and the
// changes stay in the local copy.
internal sealed partial class PortableStorage
{
    // By system id: the job whose hand-over failed and whose file could not be deleted. Guarded by commitJobGate.
    private readonly Dictionary<string, string> leftCommitJobs = new Dictionary<string, string>(StringComparer.Ordinal);

    internal const string LeftCommitJobMessage =
        "Nothing was saved: a background Commit could not start, and Windows does not let R.A.P.T.O.R. delete its file on this computer. Another program may have the file open. Try again in a minute; R.A.P.T.O.R. tries to delete the file each time, and saving works again once it is gone.";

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
                RemoveFailedCommitJob(systemId, job.JobId, 3);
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
                RemoveFailedCommitJob(systemId, job.JobId, 3);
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
                || LeftCommitJobRefusal(systemId) != null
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

    // The state hash of the records in the local copy, "" when there are none or they cannot be read.
    private string LocalRecordsHash(string systemId)
    {
        try
        {
            return StateHash(ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(systemId)));
        }
        catch
        {
            return "";
        }
    }

    // The second guard, for a job of this release whose publish has not started: the local copy must still be as it was
    // when the job was made, or hold the records the job asks for (the records are not compared when they could not be
    // read then). Owned when it is, Lost when it is not, Unknown when it cannot be read now. A publish that has started
    // may have changed the local copy itself, so it is not asked then.
    private CommitJobLeaseState CommitJobLocalCopyState(CommitJob job, out string reason)
    {
        reason = "";
        if (job.PublishStarted || !job.HandedOver)
            return CommitJobLeaseState.Owned;
        string workspaceRoot = LocalWorkspaceRoot(job.SystemId);
        LocalWorkspaceState state = ReadLocalWorkspaceState(workspaceRoot);
        string records = LocalRecordsHash(job.SystemId);
        if (
            state == null && File.Exists(LocalWorkspaceStatePath(workspaceRoot))
            || records == "" && File.Exists(LocalWorkspaceManifestPath(workspaceRoot))
        )
        {
            reason = "The local copy on this computer could not be read.";
            return CommitJobLeaseState.Unknown;
        }
        if (
            String.Equals(
                state == null ? "" : state.BaseSharedSha256,
                job.BaseSharedSha256,
                StringComparison.OrdinalIgnoreCase
            )
            && (
                String.IsNullOrEmpty(job.LocalStateHash)
                || String.Equals(records, job.LocalStateHash, StringComparison.OrdinalIgnoreCase)
                || String.Equals(records, job.RequestedStateHash, StringComparison.OrdinalIgnoreCase)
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

    // A job whose first save failed was never handed over, so it can publish nothing. Its file goes when it is in place;
    // an earlier job's file, which has another id, stays.
    private void DeleteUnstartedCommitJob(string systemId, string jobId)
    {
        try
        {
            CommitJobLoadResult load = LoadCommitJob(systemId);
            if (load.Status == CommitJobLoadStatus.Loaded && load.Job.JobId == jobId)
                DeleteCommitJob(systemId);
        }
        catch { }
    }

    // Deletes the file of a job whose hand-over failed. True when it is certainly gone, or is another job's. Otherwise
    // the job is remembered, and every change is refused until a later try finds the file gone.
    private bool RemoveFailedCommitJob(string systemId, string jobId, int tries)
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
                        Program.WriteLocalError("Background Commit hand-over: the job file was not deleted", error);
                }
        }
        lock (commitJobGate)
            if (gone)
                leftCommitJobs.Remove(systemId);
            else
                leftCommitJobs[systemId] = jobId;
        return gone;
    }

    // Null when no job file is left over from a failed hand-over, after one more try to delete it; else the refusal.
    internal string LeftCommitJobRefusal(string systemId)
    {
        string jobId;
        lock (commitJobGate)
            if (!leftCommitJobs.TryGetValue(systemId ?? "", out jobId))
                return null;
        return RemoveFailedCommitJob(systemId, jobId, 1) ? null : LeftCommitJobMessage;
    }

    internal void RequireNoLeftCommit(string systemId)
    {
        string refusal = LeftCommitJobRefusal(systemId);
        if (refusal != null)
            throw new IOException(refusal);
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
        string refusal = storage.LeftCommitJobRefusal(systemId);
        if (refusal == null)
            return false;
        await Respond(stream, 409, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal), false, "no-store");
        return true;
    }
}
