using System;
using System.IO;
using System.Threading;

// Background Commit, BG-5: clearing the shared "Commit pending" marker (PortableCommitJobMarker.cs). At S5 the clear
// must succeed before the job file is deleted (the job pauses in marker-clear-pending until it does). When the job ends
// stopped, needs-reconciliation or failed, the clear is tried three times, then again at every heartbeat tick, and at
// the next launcher start (CommitJobRunner.ResumeAtStartup), until it succeeds. Only a marker that names the job is
// ever deleted: after a take-over the marker on the share may be another operator's.
internal sealed partial class PortableStorage
{
    // Clears the job's marker, under the lease lock so no heartbeat runs in between: a readable marker that names the
    // job is deleted, and a marker of another job is left alone. A marker that cannot be read is deleted only while
    // this launcher holds the job's lease and the fence still names it (MarkerCanOnlyBeJobs); otherwise it may be
    // another job's, so this throws and S5 pauses and runs again, as it does when the delete fails or the system
    // folder does not answer; the heartbeat keeps the marker fresh meanwhile. Once the marker is gone, or names another
    // job, the heartbeat stops. True when it deleted a marker.
    internal bool ClearPendingPublicationMarker(string systemId, string jobId)
    {
        lock (LeaseLock(systemId))
        {
            PendingPublicationMarker marker = ReadPendingPublicationMarker(systemId);
            bool ours =
                marker != null
                && (
                    marker.Readable
                        ? String.Equals(marker.JobId, jobId, StringComparison.Ordinal)
                        : MarkerCanOnlyBeJobs(systemId, jobId)
                );
            if (marker != null && !marker.Readable && !ours)
                throw new IOException(
                    "The Commit pending marker in the system folder could not be read; clearing it is retried."
                );
            if (ours)
            {
                string path = PendingPublicationPath(systemId);
                ShareTouchProbe.Record("marker-delete", path);
                File.Delete(path);
            }
            StopPendingPublicationHeartbeat(systemId, jobId);
            return ours;
        }
    }

    // Call under the lease lock. True while this launcher holds the job's lease (the lock file is open with
    // FileShare.None) and the fence in the system folder still names it. No launcher that honours the marker can then
    // have written one since the job took its lease, and the job's acquire found no marker of another job, so any
    // marker on the share, even one that cannot be read (a write cut off by a network drop), is the job's own.
    private bool MarkerCanOnlyBeJobs(string systemId, string jobId)
    {
        HeldLease held;
        lock (mapGate)
            heldLeases.TryGetValue(systemId, out held);
        return held != null
            && String.Equals(held.SessionId, jobId, StringComparison.Ordinal)
            && LeaseFenceCurrent(systemId, held);
    }

    // S5: the job's marker is cleared (throws while that fails), and any take-over notice left for it is removed.
    private void FinishPendingPublication(CommitJob job)
    {
        CommitStep("endMarker");
        ClearPendingPublicationMarker(job.SystemId, job.JobId);
        TryDelete(PendingPublicationNoticePath(job.SystemId, job.JobId));
        CommitStep("endLock");
    }

    // An ended job (stopped, needs-reconciliation or failed) clears its marker: three tries half a second apart, and if
    // all fail, again at every timer tick until one succeeds. The launcher start calls it too for an ended job it
    // finds, so a clear that never succeeded before the launcher closed is tried again.
    internal void ClearEndedCommitJobMarker(string systemId, string jobId, string mappedPath)
    {
        if (TryClearEndedCommitJobMarker(systemId, jobId, mappedPath, 3))
            return;
        lock (pendingPublicationGate)
        {
            pendingPublicationClears[systemId] = Tuple.Create(jobId, mappedPath);
            EnsurePendingPublicationTimer();
        }
    }

    private bool TryClearEndedCommitJobMarker(string systemId, string jobId, string mappedPath, int tries)
    {
        for (int attempt = 0; attempt < tries; attempt++)
        {
            try
            {
                // Registers the folder without writing to it when the launcher has not mapped it (at start).
                MapForCommitJob(systemId, mappedPath);
                ClearPendingPublicationMarker(systemId, jobId);
                return true;
            }
            catch
            {
                if (attempt + 1 < tries)
                    Thread.Sleep(500);
            }
        }
        return false;
    }
}
