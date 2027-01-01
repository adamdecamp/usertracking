using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Background Commit, BG-2: creating a job and step S1, the Full Access lease (PortableCommitJobWorker.cs runs the
// steps). CommitJobRunner (PortableCommitJobRunner.cs) and commit-start (PortableCommitJobTray.cs) call it.
//
// The hand-over of the page's lease to the job and back is in PortableCommitJobHandOver.cs. Resume: when this launcher
// no longer holds the lease (it restarted, or the lease was released), the job takes it again under its own session id
// only if the fence in the system folder still names the lease the job was given (CommitJobHasFence); anything else
// means that someone had Full Access since, and the job stops.
internal sealed partial class PortableStorage
{
    internal enum CommitJobLeaseState
    {
        // The fence in the system folder still stands for the job's lease.
        Owned,

        // Certain: another session holds or held Full Access since the job took it.
        Lost,

        // The fence or the lock could not be read or opened right now; try again later.
        Unknown,
    }

    // S0's record: a new job for the {database, csv} request, saved in phase "accepted". The caller hands the lease
    // over next (HandOffLeaseToCommitJob).
    internal CommitJob CreateCommitJob(string systemId, byte[] envelope)
    {
        ValidateCommitJobEnvelope(envelope);
        Dictionary<string, object> database = ObjectDictionary(
            ObjectDictionary(json.DeserializeObject(new UTF8Encoding(false, true).GetString(envelope)))["database"]
        );
        // Without them the job could not be told later from one whose local copy changed.
        CommitJobLocalCopy local = ReadCommitJobLocalCopy(systemId);
        if (local.Busy)
            throw new CommitStartConflictException(
                LauncherPolicy.CommitStartRefusedPrefix
                    + "the local copy on this computer could not be read. R.A.P.T.O.R. commits in the foreground instead."
            );
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        var job = new CommitJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            SystemId = systemId,
            Actor = actor,
            Computer = Environment.MachineName,
            CreatedUtc = now,
            StartedUtc = now,
            RequestedStateHash = StateHash(database),
            LocalStateHash = local.Records,
            BaseSharedSha256 =
                local.State != null && IsSha256(local.State.BaseSharedSha256) ? local.State.BaseSharedSha256 : "",
            Envelope = envelope,
        };
        // The stored folder and, for a mapped drive, the UNC path behind it (BG-6, PortableCommitJobShare.cs).
        SetCommitJobPaths(job, systemId);
        try
        {
            SaveCommitJob(job);
        }
        catch (Exception error)
        {
            // Before that, the file there is an earlier, ended job's, and it stays.
            if (error.Data.Contains(CommitJobPlacedKey))
                RemoveFailedCommitJob(systemId, job.JobId, 3, null);
            throw;
        }
        return job;
    }

    // The Read-Only downgrade: releases every held lease except the one a pending background Commit holds
    // (keepSessionId, or null for none), so a downgrade that won the queue race against commit-start cannot take the
    // lease from the job it just started.
    internal void ReleaseAllLeasesExcept(string keepSessionId)
    {
        var released = new List<HeldLease>();
        lock (mapGate)
            foreach (KeyValuePair<string, HeldLease> item in heldLeases.ToArray())
                if (
                    !(HoldsForJob(item.Value, keepSessionId) && LeaveLeaseToLateJob(item.Value))
                    && !String.Equals(item.Value.SessionId, keepSessionId, StringComparison.Ordinal)
                )
                {
                    heldLeases.Remove(item.Key);
                    released.Add(item.Value);
                }
        foreach (HeldLease held in released)
            DisposeLease(held, true);
    }

    // For the background Commit runner: registers the job's system folder without writing to it, as MapReadOnly
    // does. Unlike Map it creates no folders and replays no storage transactions, because the job may not hold Full
    // Access yet (at startup another operator may). S1 takes the lease before anything is written, and the publish
    // recovers the transaction journals itself, under the lease. A system already mapped is left as it is. When the
    // stored folder does not answer (a mapped drive not reconnected yet), a UNC path behind it is mapped instead, and
    // the local copy keeps the stored folder's name (BG-6, PortableCommitJobShare.cs).
    internal void MapForCommitJob(string systemId, string path, string storedUncPath = null)
    {
        ValidateSystemId(systemId);
        lock (mapGate)
            if (roots.ContainsKey(systemId))
                return;
        string full = NormalizeRootPath(path),
            share = Directory.Exists(full) ? full : CommitJobShareRoot(full, storedUncPath);
        if (share == null)
            throw new DirectoryNotFoundException("The system folder is not available.");
        lock (mapGate)
        {
            if (roots.ContainsKey(systemId))
                return;
            roots[systemId] = share;
            if (!String.Equals(share, full, StringComparison.OrdinalIgnoreCase))
                commitJobShareRoots[systemId] = Tuple.Create(share, full);
            if (!rootLocks.ContainsKey(systemId))
                rootLocks[systemId] = new object();
            if (!leaseLocks.ContainsKey(systemId))
                leaseLocks[systemId] = new object();
        }
    }

    // S1 for a run of the worker. A lease this launcher holds for the job is checked with a real fence read. When it
    // holds none, the fence must still name the lease the job was given; the job then acquires the lease again (its own
    // name and a fresh generation) and checks that nobody acquired in between. The job is told the name and generation
    // in force. A job that has not started its publish also checks the local copy (CommitJobLocalCopyState).
    private CommitJobLeaseState EnsureCommitJobLease(CommitJob job, out string reason)
    {
        CommitStep("lock");
        string systemId = job.SystemId;
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (held != null)
            {
                CommitJobLeaseState state = HeldCommitJobLeaseState(job, held, out reason);
                if (state != CommitJobLeaseState.Owned)
                    return state;
                NoteCommitJobFence(job, held);
                return CommitJobLocalCopyState(job, out reason);
            }
            string owner;
            long generation;
            if (!TryReadLeaseFenceOwner(systemId, out owner, out generation))
            {
                reason = "The Full Access record in the system folder could not be read.";
                return CommitJobLeaseState.Unknown;
            }
            if (!CommitJobHasFence(job, owner, generation))
            {
                reason =
                    CommitJobNeverHadLease(job)
                        ? "R.A.P.T.O.R. stopped before this Commit had Full Access, so it was not started."
                    : owner == WithdrawnCommitJobName(job.JobId)
                        ? "This Commit could not start, so it was not published."
                    : "Another Full Access session took the system folder after this Commit paused.";
                return CommitJobLeaseState.Lost;
            }
            CommitJobLeaseState local = CommitJobLocalCopyState(job, out reason);
            if (local != CommitJobLeaseState.Owned)
                return local;
            // AcquireLease takes the same lease lock again; the lock is re-entrant on this thread.
            if (!AcquireLease(systemId, job.JobId))
            {
                reason = "The Full Access lock in the system folder could not be opened.";
                return CommitJobLeaseState.Unknown;
            }
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (held == null || held.Generation != generation + 1)
            {
                // The fence moved between the read above and the acquire.
                ReleaseLease(systemId, job.JobId);
                reason = "Another Full Access session took the system folder while this Commit resumed.";
                return CommitJobLeaseState.Lost;
            }
            NoteCommitJobFence(job, held);
            reason = "";
            return CommitJobLeaseState.Owned;
        }
    }

    // After the publish step stopped on a failed lease check: Lost only when the fence certainly names someone else;
    // a fence that cannot be read is Unknown. Never acquires.
    private CommitJobLeaseState CommitJobLeaseAfterStop(CommitJob job, out string reason)
    {
        string systemId = job.SystemId;
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (held != null)
                return HeldCommitJobLeaseState(job, held, out reason);
            string owner;
            long generation;
            if (TryReadLeaseFenceOwner(systemId, out owner, out generation))
            {
                if (!CommitJobHasFence(job, owner, generation))
                {
                    reason = "Another Full Access session took the system folder during this Commit.";
                    return CommitJobLeaseState.Lost;
                }
                reason = "This launcher no longer holds the Full Access lock; the next run takes it again.";
                return CommitJobLeaseState.Unknown;
            }
            reason = "The Full Access record in the system folder could not be read.";
            return CommitJobLeaseState.Unknown;
        }
    }

    // Call under LeaseLock. The same fence read OwnsLease makes, keeping Lost apart from Unknown.
    private CommitJobLeaseState HeldCommitJobLeaseState(CommitJob job, HeldLease held, out string reason)
    {
        if (!HoldsForJob(held, job.JobId))
        {
            reason = "Another session in this launcher holds Full Access for the system folder.";
            return CommitJobLeaseState.Lost;
        }
        string fenceReason;
        long readStart = Stopwatch.GetTimestamp();
        LeaseFenceState state = ReadLeaseFence(job.SystemId, held, true, out fenceReason);
        RecordFullAccessWatch(held, state, fenceReason, readStart);
        reason =
            state == LeaseFenceState.Current ? ""
            : state == LeaseFenceState.Lost ? "The Full Access lease was lost (" + fenceReason + ")."
            : "The Full Access record in the system folder could not be checked (" + fenceReason + ").";
        return state == LeaseFenceState.Current ? CommitJobLeaseState.Owned
            : state == LeaseFenceState.Lost ? CommitJobLeaseState.Lost
            : CommitJobLeaseState.Unknown;
    }

    // After a sleep (CommitJobRunner.RecheckAfterResume): the same fence read as OwnsLease, keeping Lost apart from
    // Unknown. reason is "lock-lost" when the lock handle itself is closed, and "not-held" (Unknown) when this launcher
    // holds no lease for the job. A fence that cannot be read (the network not back yet) is Unknown.
    internal LeaseFenceState CommitJobLeaseFence(string systemId, string jobId, out string reason)
    {
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (!HoldsForJob(held, jobId))
            {
                reason = "not-held";
                return LeaseFenceState.Unknown;
            }
            long readStart = Stopwatch.GetTimestamp();
            LeaseFenceState state = ReadLeaseFence(systemId, held, true, out reason);
            RecordFullAccessWatch(held, state, reason, readStart);
            if (state == LeaseFenceState.Current)
                lock (mapGate)
                    held.LastRenewedUtc = DateTime.UtcNow;
            return state;
        }
    }

    private const string PublicationBaseMovedKey = "raptor-publication-base-moved";
    private const string RecordsChangedInSession =
        "The records file in the system folder changed during this session. No local records were committed. Reopen the system and reconcile the newer records in the system folder before retrying.";

    // The error PublishWorkspace throws when the records file in the system folder changed since the local copy was
    // taken: still an InvalidDataException for the HTTP route, marked so the worker can tell it apart.
    private static InvalidDataException PublicationBaseMoved(string message)
    {
        var error = new InvalidDataException(message);
        error.Data[PublicationBaseMovedKey] = true;
        return error;
    }

    private static bool IsPublicationBaseMoved(Exception error)
    {
        return error is InvalidDataException && error.Data.Contains(PublicationBaseMovedKey);
    }

    private const string PublicationUnverifiedKey = "raptor-publication-unverified";

    // The IOException TransferPublicationEvidence throws when the copy in the system folder does not match its SHA-256,
    // marked so the evidence failure built from it can be told apart from a file or network error.
    private static IOException PublicationVerificationFailed(string message)
    {
        var error = new IOException(message);
        error.Data[PublicationUnverifiedKey] = true;
        return error;
    }

    // The IOException PublishWorkspace throws after the evidence loop when some files failed. Its inner exception is
    // the first per-file error that was a full disk, or else the first per-file error, so IsDiskFull sees a full disk.
    // It is marked unverified when any file failed validation (InvalidDataException) or SHA-256 verification.
    private static IOException PublicationEvidenceFailed(string message, List<Exception> errors)
    {
        Exception inner = errors.FirstOrDefault(IsDiskFull) ?? errors.FirstOrDefault();
        var error = new IOException(message, inner);
        if (
            errors.Any(item =>
                (item is InvalidDataException && !IsPublicationBaseMoved(item))
                || item.Data.Contains(PublicationUnverifiedKey)
            )
        )
            error.Data[PublicationUnverifiedKey] = true;
        return error;
    }

    private static bool IsPublicationEvidenceUnverified(Exception error)
    {
        return error.Data.Contains(PublicationUnverifiedKey);
    }

    // Reads who the fence names without holding the lease. False when the fence is missing or cannot be read or parsed.
    private bool TryReadLeaseFenceOwner(string systemId, out string sessionId, out long generation)
    {
        return TryReadLeaseFenceOwnerAt(LeaseFencePath(systemId), out sessionId, out generation);
    }

    private bool TryReadLeaseFenceOwnerAt(string path, out string sessionId, out long generation)
    {
        sessionId = null;
        generation = 0;
        try
        {
            ShareTouchProbe.Record("fence-read", path);
            if (!File.Exists(path))
                return false;
            Dictionary<string, object> current = ObjectDictionary(
                json.DeserializeObject(ReadText(path, LeaseFenceLimit))
            );
            if (
                Convert.ToInt32(current["version"], CultureInfo.InvariantCulture) != LeaseFenceVersion
                || !Int64.TryParse(
                    Convert.ToString(current["generation"], CultureInfo.InvariantCulture),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out generation
                )
            )
                return false;
            sessionId = Convert.ToString(current["sessionId"], CultureInfo.InvariantCulture);
            return !String.IsNullOrEmpty(sessionId);
        }
        catch
        {
            return false;
        }
    }
}

// Thrown by PublishWorkspace when its leaseHeld check answers false. Nothing more is written to the system folder, but for
// the receipts, which another thread then finishes (PortableCommitBeside.cs).
internal sealed class PublicationLeaseLostException : InvalidOperationException
{
    public PublicationLeaseLostException()
        : base("The Full Access lease could not be confirmed, so Commit stopped. The local copy was kept.") { }
}
