using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

// Background Commit, BG-5: taking Full Access when the system folder holds a "Commit pending" marker
// (PortableCommitJobMarker.cs). The check is part of every lease acquire, whether background Commit is switched on or
// not: with no marker it changes nothing, and it keeps this release from taking Full Access over a job that another
// computer, or a newer release, has not finished.
//
// The marker is read only after the lock file is open with FileShare.None. Reading it first would be a check-then-act
// race: the job's launcher could write the marker and release the lock between the read and the open. With the lock
// file held, no other launcher can take the lease, so nothing that honours the marker can write a new one meanwhile.
//
// A marker of another job:
// - fresh (activity within 7 days): refused, and the page is told who is publishing, from which computer, and how
//   long ago the job last showed activity. The operator may take over with a typed reason and a second confirmation
//   (D5, option a); the take-over is audited and leaves a notice that the job's computer turns into a Recovery Center
//   entry when the job next runs and stops on the moved fence.
// - stale (no activity for 7 days): does not block (D5: the stale rule frees the system). It is cleared, audited and
//   noticed the same way, and the page is told whose pending Commit the operator took over (LeaseAcquireJson).
//   Activity is not the job computer's clock alone (PendingPublicationActivity).
// - the same operator on the same computer, with no pending local job for it: an orphan this operator left (its
//   clear failed, or the job file is gone). It is cleared and audited.
// A marker that cannot be read refuses as "try again"; a take-over (job "unreadable") clears it, and after 7 days by
// its file time it counts as stale.
internal sealed partial class PortableStorage
{
    internal const string UnreadablePendingPublicationJob = "unreadable";
    internal const string FullAccessInUseMessage =
        "Another operator has this system open in Full Access. To view it now, log off and sign in again with Read-Only Access; to make changes, wait until they log off.";

    internal enum LeaseAcquireOutcome
    {
        Acquired,
        Refused,
        RefusedPendingPublication,
    }

    internal sealed class PendingPublicationTakeover
    {
        public string JobId = "";
        public string Reason = "";
    }

    private enum PendingPublicationAction
    {
        None,
        Refuse,
        Override,
        ClearStale,
        SelfClear,
    }

    // A marker to clear before the lease is registered, holding the open lock file meanwhile.
    private sealed class PendingPublicationClearance
    {
        public FileStream Stream;
        public PendingPublicationMarker Marker;
        public PendingPublicationAction Action;
        public string Reason = "";
    }

    // The last marker that refused a lease here, for the folder-mapping refusal text.
    private readonly Dictionary<string, Tuple<DateTime, PendingPublicationMarker>> pendingPublicationRefusals =
        new Dictionary<string, Tuple<DateTime, PendingPublicationMarker>>(StringComparer.Ordinal);

    // The stale marker a session's acquire cleared without asking, by system id: the session, when, and the marker.
    // The next lease-acquire answer for that session reports it once (LeaseAcquireJson).
    private readonly Dictionary<string, Tuple<string, DateTime, PendingPublicationMarker>> pendingPublicationTakeovers =
        new Dictionary<string, Tuple<string, DateTime, PendingPublicationMarker>>(StringComparer.Ordinal);

    // False when refused. A stale or orphaned marker whose audit line, notice or delete failed counts as refused.
    public bool AcquireLease(string systemId, string sessionId)
    {
        ValidateSessionId(sessionId);
        PendingPublicationMarker marker;
        try
        {
            return TryAcquireLease(systemId, sessionId, null, out marker) == LeaseAcquireOutcome.Acquired;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    // marker is the marker that refused, or that was cleared to take the lease; null when none was involved. A caller
    // already inside the lease lock (the worker's resume) never clears a marker: the audit line it would need takes
    // RootLock, which must not be taken under the lease lock.
    internal LeaseAcquireOutcome TryAcquireLease(
        string systemId,
        string sessionId,
        PendingPublicationTakeover takeover,
        out PendingPublicationMarker marker
    )
    {
        ValidateSessionId(sessionId);
        bool mayClear = !Monitor.IsEntered(LeaseLock(systemId));
        PendingPublicationClearance clearance;
        LeaseAcquireOutcome outcome = OpenLease(systemId, sessionId, takeover, mayClear, out marker, out clearance);
        if (outcome == LeaseAcquireOutcome.RefusedPendingPublication)
            lock (pendingPublicationRefusals)
                pendingPublicationRefusals[systemId] = Tuple.Create(DateTime.UtcNow, marker);
        if (clearance == null)
            return outcome;
        // The lock file stays open, so no other session can take the lease while the audit line and the notice are
        // written. Neither is written under the lease lock (the audit takes RootLock). If either fails, the marker
        // is left as it was. A notice is removed again whenever the take-over does not move the fence, so it never
        // blames this operator for a stop they did not cause.
        bool notice = clearance.Action != PendingPublicationAction.SelfClear && clearance.Marker.Readable;
        string noticePath = notice ? PendingPublicationNoticePath(systemId, clearance.Marker.JobId) : null;
        try
        {
            AppendAuditBatch(systemId, new[] { PendingPublicationAuditLine(clearance) });
            if (notice)
                WritePendingPublicationNotice(systemId, clearance);
        }
        catch
        {
            clearance.Stream.Dispose();
            if (notice)
                TryDelete(noticePath);
            throw;
        }
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (held != null)
            {
                clearance.Stream.Dispose();
                if (notice)
                    TryDelete(noticePath);
                return LeaseAcquireOutcome.Refused;
            }
            try
            {
                string path = PendingPublicationPath(systemId);
                ShareTouchProbe.Record("marker-delete", path);
                File.Delete(path);
            }
            catch
            {
                clearance.Stream.Dispose();
                if (notice)
                    TryDelete(noticePath);
                throw;
            }
            if (!RegisterLease(systemId, sessionId, clearance.Stream))
            {
                // The fence write may have gone through before the lock file's metadata failed; the notice stays then.
                string owner;
                long generation;
                if (notice && !(TryReadLeaseFenceOwner(systemId, out owner, out generation) && owner == sessionId))
                    TryDelete(noticePath);
                return LeaseAcquireOutcome.Refused;
            }
            if (clearance.Action == PendingPublicationAction.ClearStale)
                lock (pendingPublicationTakeovers)
                    pendingPublicationTakeovers[systemId] = Tuple.Create(sessionId, DateTime.UtcNow, clearance.Marker);
            return LeaseAcquireOutcome.Acquired;
        }
    }

    // Opens the lock file and checks the marker, under the lease lock. Returns Acquired with a clearance when a marker
    // must be cleared first; the lease is then registered by the caller.
    private LeaseAcquireOutcome OpenLease(
        string systemId,
        string sessionId,
        PendingPublicationTakeover takeover,
        bool mayClear,
        out PendingPublicationMarker marker,
        out PendingPublicationClearance clearance
    )
    {
        marker = null;
        clearance = null;
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (held != null)
            {
                if (!String.Equals(held.SessionId, sessionId, StringComparison.Ordinal))
                    return LeaseAcquireOutcome.Refused;
                bool refreshed = RefreshLease(systemId, held, false);
                if (refreshed)
                    RememberLastSystem(systemId);
                return refreshed ? LeaseAcquireOutcome.Acquired : LeaseAcquireOutcome.Refused;
            }
            string path = Path.Combine(Root(systemId), "tracker-exclusive-session.lock");
            FileStream stream;
            LeaseStage("open");
            try
            {
                stream = OpenCompatibleFileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    4096
                );
            }
            catch (IOException)
            {
                return LeaseAcquireOutcome.Refused;
            }
            catch (UnauthorizedAccessException)
            {
                return LeaseAcquireOutcome.Refused;
            }
            // Only now, with the lock file held, is the marker read (see the top of this file).
            PendingPublicationAction action;
            LeaseStage("marker");
            try
            {
                if (AfterLeaseLockOpenedForTests != null)
                    AfterLeaseLockOpenedForTests(systemId);
                action = DecidePendingPublication(systemId, sessionId, takeover, mayClear, out marker);
                LeaseStage(null);
            }
            catch
            {
                // Released without marking the lock file released: this session never held the lease.
                stream.Dispose();
                return LeaseAcquireOutcome.Refused;
            }
            if (action == PendingPublicationAction.Refuse)
            {
                stream.Dispose();
                return LeaseAcquireOutcome.RefusedPendingPublication;
            }
            if (action != PendingPublicationAction.None)
            {
                clearance = new PendingPublicationClearance
                {
                    Stream = stream,
                    Marker = marker,
                    Action = action,
                    Reason = takeover == null ? "" : takeover.Reason,
                };
                return LeaseAcquireOutcome.Acquired;
            }
            return RegisterLease(systemId, sessionId, stream)
                ? LeaseAcquireOutcome.Acquired
                : LeaseAcquireOutcome.Refused;
        }
    }

    // Call under the lease lock with the lock file open: writes the fence (the next generation) and the lock file's
    // metadata, then records the lease. False, with the lock file closed, when either write fails.
    private bool RegisterLease(string systemId, string sessionId, FileStream stream)
    {
        var held = new HeldLease { SessionId = sessionId, Stream = stream };
        try
        {
            InitializeLeaseFence(systemId, held);
            ForgetLeftCommitLease(systemId);
            LeaseStage("lockDetails");
            WriteLeaseMetadata(held, false);
            LeaseStagesComplete();
            lock (mapGate)
                heldLeases[systemId] = held;
            StartFullAccessWatch();
            RememberLastSystem(systemId);
            return true;
        }
        catch
        {
            DisposeLease(held, false);
            return false;
        }
    }

    private PendingPublicationAction DecidePendingPublication(
        string systemId,
        string sessionId,
        PendingPublicationTakeover takeover,
        bool mayClear,
        out PendingPublicationMarker marker
    )
    {
        marker = ReadPendingPublicationMarker(systemId);
        if (marker == null || marker.Readable && String.Equals(marker.JobId, sessionId, StringComparison.Ordinal))
            return PendingPublicationAction.None;
        if (!mayClear)
            return PendingPublicationAction.Refuse;
        if (
            takeover != null
            && String.Equals(
                takeover.JobId,
                marker.Readable ? marker.JobId : UnreadablePendingPublicationJob,
                StringComparison.Ordinal
            )
        )
            return PendingPublicationAction.Override;
        if (marker.Stale(DateTime.UtcNow))
            return PendingPublicationAction.ClearStale;
        if (
            marker.Readable
            && String.Equals(marker.Actor, actor, StringComparison.OrdinalIgnoreCase)
            && String.Equals(marker.Computer, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            && !LocalCommitJobPending(systemId, marker.JobId)
        )
            return PendingPublicationAction.SelfClear;
        return PendingPublicationAction.Refuse;
    }

    // A time this far ahead of this computer's clock is not used: a job computer or file server whose clock runs
    // ahead, or a damaged time, must not keep a marker fresh.
    internal static readonly TimeSpan PendingPublicationClockTolerance = TimeSpan.FromMinutes(10);

    // When a marker's job last showed activity (D5's stale rule): the later of the heartbeat the job wrote (null for a
    // marker that cannot be read) and the marker file's last write time, which the system folder's file server stamps
    // on each rewrite. A job computer whose clock runs days behind therefore cannot make a fresh marker look stale, and
    // a marker counts as stale only when both are 7 days old. A time ahead of this computer's clock is not used, so
    // neither can keep a marker fresh for good. A file time that is not known (the file is gone now, 1601, or the read
    // failed) makes the marker fresh: unknown never counts as stale.
    private static DateTime PendingPublicationActivity(DateTime? heartbeatUtc, string path, DateTime utcNow)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return utcNow;
        }
        if (written.Year <= 1601)
            return utcNow;
        DateTime latest = utcNow + PendingPublicationClockTolerance;
        DateTime? activity = written <= latest ? written : (DateTime?)null;
        if (
            heartbeatUtc.HasValue
            && heartbeatUtc.Value <= latest
            && (!activity.HasValue || heartbeatUtc.Value > activity.Value)
        )
            activity = heartbeatUtc.Value;
        return activity ?? utcNow;
    }

    // True when this computer's job file names the job and the job has not ended, or when the job file cannot be read
    // (it may name the job). A job that ended stopped, needs-reconciliation or failed should have cleared its marker.
    private bool LocalCommitJobPending(string systemId, string jobId)
    {
        CommitJobLoadResult load = LoadCommitJob(systemId);
        if (load.Status == CommitJobLoadStatus.Unreadable)
            return true;
        return load.Status == CommitJobLoadStatus.Loaded
            && String.Equals(load.Job.JobId, jobId, StringComparison.Ordinal)
            && !CommitJobRunner.IsTerminal(load.Job.Phase);
    }
}
