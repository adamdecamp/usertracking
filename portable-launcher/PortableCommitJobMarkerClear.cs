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
    // Clears the job's marker, under the lease lock so no heartbeat runs in between: only a readable marker that names
    // the job is deleted, and a marker of another job is left alone. Throws, so S5 pauses and runs again until the
    // marker is certainly gone, when the delete fails and when the marker cannot be read or the system folder does not
    // answer (it may be the job's); the heartbeat then keeps the marker fresh until a clear succeeds. Once the marker
    // is gone, or names another job, the heartbeat stops. True when it deleted a marker.
    internal bool ClearPendingPublicationMarker(string systemId, string jobId)
    {
        lock (LeaseLock(systemId))
        {
            PendingPublicationMarker marker = ReadPendingPublicationMarker(systemId);
            if (marker != null && !marker.Readable)
                throw new IOException(
                    "The Commit pending marker in the system folder could not be read; clearing it is retried."
                );
            bool ours = marker != null && String.Equals(marker.JobId, jobId, StringComparison.Ordinal);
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

    // S5: the job's marker is cleared (throws while that fails), and any take-over notice left for it is removed.
    private void FinishPendingPublication(CommitJob job)
    {
        ClearPendingPublicationMarker(job.SystemId, job.JobId);
        TryDelete(PendingPublicationNoticePath(job.SystemId, job.JobId));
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
