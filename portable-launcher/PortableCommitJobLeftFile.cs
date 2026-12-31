using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// The file of a background Commit that could not start, while Windows does not let it be deleted: every change is
// refused until it is gone, and the fence gets a new generation so that the file cannot publish at the next start (the
// hand-over and its rules are in PortableCommitJobHandOver.cs).
internal sealed partial class PortableStorage
{
    // A job whose first save or hand-over failed and whose file could not be deleted. Held is the page's lease when the
    // file may say handedOver, else null. MayPublish: the fence may still have the name and generation in that file;
    // false when the job was never handed over, was withdrawn, or a later lease wrote a new generation.
    private sealed class LeftCommitJob
    {
        public string JobId;
        public string JobPath;
        public string FencePath;
        public HeldLease Held;
        public bool MayPublish;
    }

    // By system id. Guarded by commitJobGate.
    private readonly Dictionary<string, LeftCommitJob> leftCommitJobs = new Dictionary<string, LeftCommitJob>(
        StringComparer.Ordinal
    );

    // The answers while such a file is there: to a save or another change, and to a Commit. With the note and an
    // operation id they stay under the 500 characters the page shows of an error. The page knows the first by its start
    // (LeftCommitJobError in portable-request-utils.ts).
    internal const string LeftCommitJobMessage =
        "Nothing was saved: a background Commit could not start, and Windows does not let R.A.P.T.O.R. delete its file on this computer. Another program may have the file open. Try again in a minute; saving works again once the file is gone.";
    internal const string LeftCommitStartMessage =
        "The Commit did not start. The changes saved before it are kept in the local copy. Windows does not let R.A.P.T.O.R. delete the file of a background Commit on this computer; another program may have the file open. Try again in a minute; saving and Commit work again once the file is gone.";

    // Added while the file could still publish (LeftCommitJob.MayPublish): its withdrawal failed so far.
    internal const string LeftCommitJobStopNote =
        " If R.A.P.T.O.R. closes or stops before then, that Commit may still be made the next time it opens.";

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
                    MayPublish = held != null,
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
        WithdrawLeftCommitAgain(systemId, left);
        return (commit ? LeftCommitStartMessage : LeftCommitJobMessage)
            + (left.MayPublish ? LeftCommitJobStopNote : "");
    }

    internal void RequireNoLeftCommit(string systemId)
    {
        string refusal = LeftCommitJobRefusal(systemId, false);
        if (refusal != null)
            throw new IOException(refusal);
    }

    // The name the fence gets when a job file is left over.
    private static string WithdrawnCommitJobName(string jobId)
    {
        return "withdrawn-" + jobId;
    }

    // Call under the lease lock while the lock file is open. The operator is told that the Commit did not start, so a
    // file that cannot be deleted must not publish at the next start: the fence gets a new generation, and the lease goes
    // on under it. Done as soon as the delete failed, before commit-start answers, so nothing is left to do when
    // R.A.P.T.O.R. closes or stops. After a failure it is tried again at each refused request and by DisposeLease. Only a
    // fence that still stands for this lease is written, and only while the lock file is proved to be held. The paths
    // are the remembered ones, because the system may be mapped to another folder by the time of DisposeLease.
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
            if (!left.MayPublish)
                return;
        }
        try
        {
            string owner,
                name = WithdrawnCommitJobName(left.JobId);
            long generation,
                next = held.Generation + 1;
            RequireLeaseLockHeld(held);
            if (!TryReadLeaseFenceOwnerAt(left.FencePath, out owner, out generation))
                throw new IOException("The Full Access record could not be read.");
            if (generation == held.Generation && String.Equals(owner, held.RecordSessionId, StringComparison.Ordinal))
                try
                {
                    beforeFencePlaced = () => RequireLeaseLockHeld(held);
                    WriteLeaseRecord(left.FencePath, next, name);
                    owner = name;
                    generation = next;
                }
                catch
                {
                    // The record may be in place although the answer was lost.
                    if (!TryReadLeaseFenceOwnerAt(left.FencePath, out owner, out generation) || owner != name)
                        throw;
                }
                finally
                {
                    beforeFencePlaced = null;
                }
            if (generation == next && owner == name)
            {
                lock (mapGate)
                {
                    held.Generation = next;
                    held.RecordSessionId = name;
                }
                // A two-minute check that read the record meanwhile started before this one, so it does not count.
                RecordFullAccessWatch(held, LeaseFenceState.Current, null, Stopwatch.GetTimestamp());
            }
            // Any other name or generation is someone else's, and the file does not match that either.
            lock (commitJobGate)
                left.MayPublish = false;
        }
        catch (Exception error)
        {
            Program.WriteLocalError("Background Commit: a job that failed was not withdrawn", error);
        }
    }

    // Not waited for when the lease lock is in use: the request may have other locks, and the note says what is open.
    private void WithdrawLeftCommitAgain(string systemId, LeftCommitJob left)
    {
        HeldLease held;
        lock (mapGate)
            heldLeases.TryGetValue(systemId, out held);
        if (!left.MayPublish || held == null || !Object.ReferenceEquals(held, left.Held))
            return;
        object gate = LeaseLock(systemId);
        if (!Monitor.TryEnter(gate))
            return;
        try
        {
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (Object.ReferenceEquals(held, left.Held))
                WithdrawLeftCommit(held);
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    // The open stream does not show that the file server closed the lock file (a network break, a sleep), and someone
    // else may have Full Access then. A write to the lock file fails in that case. The error is no IOException, so that
    // WriteAndVerify, which asks this before it puts the record in place, does not try again.
    private void RequireLeaseLockHeld(HeldLease held)
    {
        try
        {
            WriteLeaseMetadata(held, false);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("The Full Access lock is not held any more.", error);
        }
    }

    // A new lease wrote a new generation, so a file left from an earlier one can no longer publish.
    private void ForgetLeftCommitLease(string systemId)
    {
        LeftCommitJob left;
        lock (commitJobGate)
            if (leftCommitJobs.TryGetValue(systemId, out left))
                left.MayPublish = false;
    }
}

internal sealed partial class TrackerContext
{
    // After queueing, so a request that waited behind the failed commit-start is refused too. Every request that needs
    // Full Access to change something, commit-start included; reads and giving Full Access up go on. So do the check for
    // uncommitted changes, which only reads and comes before every Commit, and opening the local copy's folder: a
    // Commit is then answered by commit-start or workspace-publish, with the text for a Commit.
    private async Task<bool> RefuseForLeftCommitJob(NetworkStream stream, string systemId, string action, string method)
    {
        if (method != "POST" && method != "DELETE" || !StorageActionRequiresLease(action, method))
            return false;
        if (action == "workspace-status" || action == "workspace-open")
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
