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
// Hand-off: the page's lease becomes the job's lease without closing the FileShare.None lock handle, so no other
// session can take Full Access in between. Resume: when this launcher no longer holds the lease (it restarted, or the
// lease was released), the job takes it again under its own session id only if the fence in the system folder still
// names the job; any other name means someone else had Full Access since, and the job stops.
internal sealed partial class PortableStorage
{
    internal enum CommitJobLeaseState
    {
        // The fence in the system folder names the job's lease.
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
        LocalWorkspaceState state = ReadLocalWorkspaceState(LocalWorkspaceRoot(systemId));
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
            BaseSharedSha256 = state != null && IsSha256(state.BaseSharedSha256) ? state.BaseSharedSha256 : "",
            Envelope = envelope,
        };
        // The stored folder and, for a mapped drive, the UNC path behind it (BG-6, PortableCommitJobShare.cs).
        SetCommitJobPaths(job, systemId);
        SaveCommitJob(job);
        return job;
    }

#if RAPTOR_E2E
    // Test builds only: runs between the fence write and the lock-file write of the hand-off.
    internal static Action HandOffAfterFenceForTest;
#endif

    // S1 hand-off. Under the lease lock, and only while the page's lease is current (a real fence read), the held
    // lease is re-keyed to the job: the fence is rewritten naming the job with the next generation, and the lock
    // handle stays open throughout. The job then records the generation and moves to phase "lease". False only when
    // the page does not hold a current lease, or when the re-key failed and the fence, read back, still names the page
    // session at its old generation; the page then keeps its lease, so the caller's refusal lets it commit in the
    // foreground. When the re-key failed after the fence may have changed (the fence names the job, or cannot be
    // read), the lease stays with the job and this answers true: the fence is the authority, and the worker's fenced
    // check (EnsureCommitJobLease) decides whether the job owns it. It answers true too when saving the job then
    // fails: the worker's run reads the job file again, moves it to "lease" and takes the generation from the held
    // lease. So the caller starts the job rather than reporting a hand-off that did not happen.
    internal bool HandOffLeaseToCommitJob(string systemId, string fromSessionId, CommitJob job)
    {
        ValidateSessionId(fromSessionId);
        lock (LeaseLock(systemId))
        {
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (
                held == null
                || !String.Equals(held.SessionId, fromSessionId, StringComparison.Ordinal)
                || !LeaseFenceCurrent(systemId, held)
            )
                return false;
            long previousGeneration = held.Generation;
            lock (mapGate)
                held.SessionId = job.JobId;
            try
            {
                InitializeLeaseFence(systemId, held);
#if RAPTOR_E2E
                if (HandOffAfterFenceForTest != null)
                    HandOffAfterFenceForTest();
#endif
                WriteLeaseMetadata(held, false);
            }
            catch (Exception error)
            {
                string owner;
                long generation;
                if (
                    TryReadLeaseFenceOwner(systemId, out owner, out generation)
                    && String.Equals(owner, fromSessionId, StringComparison.Ordinal)
                    && generation == previousGeneration
                )
                {
                    lock (mapGate)
                    {
                        held.SessionId = fromSessionId;
                        held.Generation = previousGeneration;
                    }
                    return false;
                }
                lock (mapGate)
                    held.Generation = previousGeneration + 1;
                Program.WriteLocalError(
                    "Background Commit hand-off: a step failed after the Full Access record may have moved to the job",
                    error
                );
            }
            job.FenceGeneration = held.Generation;
            job.Phase = "lease";
            try
            {
                SaveCommitJob(job);
            }
            catch (Exception error)
            {
                Program.WriteLocalError(
                    "Background Commit hand-off: the job file was not saved after the lease moved",
                    error
                );
            }
            return true;
        }
    }

    // S5 for Commit Session, the reverse of the hand-off: the completed job's lease is re-keyed to the page session
    // without closing the lock handle, so no other session can take Full Access in between, and it counts as renewed
    // now. False when the job does not hold a current lease or the fence could not be rewritten; the caller then
    // releases what the job still holds.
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
                || !LeaseFenceCurrent(systemId, held)
            )
                return false;
            long previousGeneration = held.Generation;
            lock (mapGate)
                held.SessionId = toSessionId;
            try
            {
                InitializeLeaseFence(systemId, held);
                WriteLeaseMetadata(held, false);
            }
            catch
            {
                lock (mapGate)
                {
                    held.SessionId = jobId;
                    held.Generation = previousGeneration;
                }
                return false;
            }
            lock (mapGate)
                held.LastRenewedUtc = DateTime.UtcNow;
            return true;
        }
    }

    // The Read-Only downgrade: releases every held lease except the one a pending background Commit holds
    // (keepSessionId, or null for none), so a downgrade that won the queue race against commit-start cannot take the
    // lease from the job it just started.
    internal void ReleaseAllLeasesExcept(string keepSessionId)
    {
        var released = new List<HeldLease>();
        lock (mapGate)
            foreach (KeyValuePair<string, HeldLease> item in heldLeases.ToArray())
                if (!String.Equals(item.Value.SessionId, keepSessionId, StringComparison.Ordinal))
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
    // holds none, the fence must still name the job; the job then acquires the lease again (a fresh generation) and
    // checks that nobody acquired in between. job.FenceGeneration is set to the generation in force.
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
                if (state == CommitJobLeaseState.Owned)
                    job.FenceGeneration = held.Generation;
                return state;
            }
            string owner;
            long generation;
            if (!TryReadLeaseFenceOwner(systemId, out owner, out generation))
            {
                reason = "The Full Access record in the system folder could not be read.";
                return CommitJobLeaseState.Unknown;
            }
            if (!String.Equals(owner, job.JobId, StringComparison.Ordinal))
            {
                reason = "Another Full Access session took the system folder after this Commit paused.";
                return CommitJobLeaseState.Lost;
            }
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
            job.FenceGeneration = held.Generation;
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
                if (!String.Equals(owner, job.JobId, StringComparison.Ordinal))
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
        if (!String.Equals(held.SessionId, job.JobId, StringComparison.Ordinal))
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
            if (held == null || !String.Equals(held.SessionId, jobId, StringComparison.Ordinal))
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
        sessionId = null;
        generation = 0;
        try
        {
            string path = LeaseFencePath(systemId);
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

// Thrown by PublishWorkspace when its leaseHeld check answers false. Nothing more is written to the system folder.
internal sealed class PublicationLeaseLostException : InvalidOperationException
{
    public PublicationLeaseLostException()
        : base(
            "The Full Access lease could not be confirmed, so Commit stopped before writing more to the system folder. The local copy was kept."
        ) { }
}
