using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// Background Commit, BG-5: the shared "Commit pending" marker (D4 of the plan), System\tracker-pending-publication.json
// in the system folder. It is runtime data on the share, never part of the repository. While a background Commit has
// not finished, the marker tells every other computer who is publishing and when the job last showed activity, so a
// second Full Access operator is refused even after the job's launcher closed and released the lock file.
//
// - Written by the worker at S1 (PortableCommitJobWorker.cs), under the job's held lease, after the hand-off or the
//   resume acquire, as a temp file renamed over the old one (AtomicWrite).
// - Kept fresh every 5 minutes by its own timer, which takes the lease lock but never RootLock: the publish holds
//   RootLock for as long as it runs, which can be hours.
// - Cleared at S5 (phase marker-clear-pending, retried until it succeeds) and when the job ends stopped,
//   needs-reconciliation or failed (retried on the same timer and at the next launcher start until it succeeds); only
//   a marker that names the job is ever cleared. The clear and the heartbeat both run under the lease lock, so a
//   heartbeat never writes back a marker the clear just deleted.
// - Readers open it sharing read, write and delete, so a reader never blocks the owner's rewrite or delete. A missing
//   marker is none only when the system folder answers; a marker that cannot be read, or a folder that does not
//   answer, is unknown: the lease check refuses and asks to try again, and the Read-Only banner keeps what it showed.
//
// The clear is in PortableCommitJobMarkerClear.cs. The lease check, the stale rule, the audited take-over and the
// self-clear are in PortableCommitJobMarkerLease.cs; their audit lines, the take-over notice and the page's answers
// (lease-acquire, pending-publication) in PortableCommitJobMarkerNotice.cs. The version gate (D9) is at the end here.
internal sealed partial class PortableStorage
{
    internal const string PendingPublicationFilename = "tracker-pending-publication.json";
    private const int PendingPublicationVersion = 1;
    private const long PendingPublicationLimit = 16L * 1024;
    internal static readonly TimeSpan PendingPublicationStaleAfter = TimeSpan.FromDays(7);
    internal static readonly TimeSpan PendingPublicationHeartbeat = TimeSpan.FromMinutes(5);

    // D9: the first release that reads the marker. Background Commit is offered only for a system whose records file
    // already requires this version or newer, so every copy of R.A.P.T.O.R. that can open the system honours the
    // marker; otherwise Commit runs in the foreground. Every Commit records the committing release as the minimum
    // (system-commit-service.ts), so the first foreground Commit from this release opens the gate. This is a fixed
    // release, not the current one: it must name the first build that ships the marker check in AcquireLease. If a
    // 1.9.8 is built from a branch without that check, raise it to the first build that has it; never lower it.
    internal const string MarkerAwareApplicationVersion = "1.9.8";

    internal sealed class PendingPublicationMarker
    {
        // False when the file exists but could not be read or parsed, or the system folder did not answer; the other
        // fields are then empty.
        public bool Readable;
        public string Actor = "";
        public string Computer = "";
        public string JobId = "";
        public long FenceGeneration;
        public string StartedUtc = "";
        public string HeartbeatUtc = "";
        public string Phase = "";

        // When the job last showed activity, from the heartbeat and the file's last write time; now when not known
        // (PendingPublicationActivity in PortableCommitJobMarkerLease.cs). The stale rule and every age use it.
        public DateTime ActivityAtUtc;

        public bool Stale(DateTime utcNow)
        {
            return utcNow - ActivityAtUtc >= PendingPublicationStaleAfter;
        }

        public PendingPublicationMarker Copy()
        {
            return (PendingPublicationMarker)MemberwiseClone();
        }
    }

    // The markers this launcher keeps fresh, by system id.
    private readonly Dictionary<string, PendingPublicationMarker> pendingPublicationHeartbeats = new Dictionary<
        string,
        PendingPublicationMarker
    >(StringComparer.Ordinal);

    // Ended jobs whose marker clear failed, by system id: the job id and the system folder path.
    private readonly Dictionary<string, Tuple<string, string>> pendingPublicationClears = new Dictionary<
        string,
        Tuple<string, string>
    >(StringComparer.Ordinal);
    private readonly object pendingPublicationGate = new object();
    private Timer pendingPublicationTimer;

    // Called with the system id just after the lease lock file is opened, before the marker is read.
    internal static Action<string> AfterLeaseLockOpenedForTests { get; set; }

    // Called with the system id after a heartbeat read the marker and before it writes it again.
    internal static Action<string> BeforePendingPublicationHeartbeatWriteForTests { get; set; }

    private string PendingPublicationPath(string systemId)
    {
        return SystemFilePath(Root(systemId), PendingPublicationFilename);
    }

    // Null only when there is certainly no marker: the file was not found and the system folder answered. A marker
    // that cannot be read or parsed after three quick tries (a damaged file, a file held open, a share that answered
    // with part of it, or a system folder that did not answer) comes back with Readable false. The tries are 100 ms
    // apart, not the long network retries, because the lease check reads it.
    internal PendingPublicationMarker ReadPendingPublicationMarker(string systemId)
    {
        string path = PendingPublicationPath(systemId);
        ShareTouchProbe.Record("marker-read", path);
        bool unreachable = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                PendingPublicationMarker marker = ParsePendingPublicationMarker(ReadPendingPublicationText(path));
                marker.ActivityAtUtc = PendingPublicationActivity(
                    CommitJobAuditTime(marker.HeartbeatUtc),
                    path,
                    DateTime.UtcNow
                );
                return marker;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                // The System folder is missing (no marker), or the system folder itself did not answer.
                if (Directory.Exists(Root(systemId)))
                    return null;
                unreachable = true;
            }
            catch
            {
                unreachable = false;
            }
            if (attempt < 2)
                Thread.Sleep(100);
        }
        // An unreadable marker's activity is its file time alone; a folder that did not answer is unknown and fresh.
        DateTime utcNow = DateTime.UtcNow;
        return new PendingPublicationMarker
        {
            Readable = false,
            ActivityAtUtc = unreachable ? utcNow : PendingPublicationActivity(null, path, utcNow),
        };
    }

    private static string ReadPendingPublicationText(string path)
    {
        using (
            FileStream stream = OpenCompatibleFileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096
            )
        )
        {
            if (stream.Length > PendingPublicationLimit)
                throw new InvalidDataException("The pending-publication marker is too large.");
            var bytes = new byte[(int)stream.Length];
            for (int read = 0, count; read < bytes.Length; read += count)
                if ((count = stream.Read(bytes, read, bytes.Length - read)) <= 0)
                    throw new EndOfStreamException("The pending-publication marker ended early.");
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart((char)0xFEFF);
        }
    }

    private PendingPublicationMarker ParsePendingPublicationMarker(string text)
    {
        Dictionary<string, object> value = ObjectDictionary(json.DeserializeObject(text));
        if (Convert.ToInt32(value["version"], CultureInfo.InvariantCulture) != PendingPublicationVersion)
            throw new InvalidDataException("The pending-publication marker version is not supported.");
        var marker = new PendingPublicationMarker
        {
            Readable = true,
            Actor = CommitJobText(value, "actor"),
            Computer = CommitJobText(value, "computer"),
            JobId = CommitJobText(value, "jobId"),
            FenceGeneration = CommitJobLong(value, "fenceGeneration"),
            StartedUtc = CommitJobText(value, "startedUtc"),
            HeartbeatUtc = CommitJobText(value, "heartbeatUtc"),
            Phase = CommitJobText(value, "phase"),
        };
        if (
            String.IsNullOrWhiteSpace(marker.Actor)
            || marker.Actor.Length > 500
            || String.IsNullOrWhiteSpace(marker.Computer)
            || marker.Computer.Length > 255
            || marker.JobId.Length == 0
            || marker.JobId.Length > 64
            || !marker.JobId.All(IsCommitJobIdCharacter)
            || marker.Phase.Length > 40
        )
            throw new InvalidDataException("The pending-publication marker is invalid.");
        RequireCommitJobTime(marker.StartedUtc, "marker start time", true);
        RequireCommitJobTime(marker.HeartbeatUtc, "marker heartbeat", true);
        return marker;
    }

    private void WritePendingPublicationFile(string systemId, PendingPublicationMarker marker)
    {
        var value = new Dictionary<string, object>
        {
            { "version", PendingPublicationVersion },
            { "actor", marker.Actor },
            { "computer", marker.Computer },
            { "jobId", marker.JobId },
            { "fenceGeneration", marker.FenceGeneration },
            { "startedUtc", marker.StartedUtc },
            { "heartbeatUtc", marker.HeartbeatUtc },
            { "phase", marker.Phase },
        };
        AtomicWrite(PendingPublicationPath(systemId), Encoding.UTF8.GetBytes(json.Serialize(value)));
    }

    // S1: writes or refreshes the job's marker, under the lease lock and only while this launcher holds the job's
    // lease, then keeps it fresh on the heartbeat timer. Throws when the lease is not the job's or the write fails;
    // the worker then pauses, as for any other file or network error. A take-over notice left for the job is removed:
    // the job holds its lease again, so no take-over moved its fence (a take-over that did stops the job at S1).
    private void WritePendingPublicationMarker(CommitJob job)
    {
        CommitStep("marker");
        var marker = new PendingPublicationMarker
        {
            Readable = true,
            Actor = job.Actor,
            Computer = job.Computer,
            JobId = job.JobId,
            FenceGeneration = job.FenceGeneration,
            StartedUtc = String.IsNullOrEmpty(job.StartedUtc) ? job.CreatedUtc : job.StartedUtc,
            Phase = "publishing",
        };
        lock (LeaseLock(job.SystemId))
        {
            if (!HoldsLease(job.SystemId, job.JobId))
                throw new IOException(
                    "The background Commit does not hold Full Access, so its marker was not written."
                );
            marker.HeartbeatUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            WritePendingPublicationFile(job.SystemId, marker);
            lock (pendingPublicationGate)
            {
                pendingPublicationHeartbeats[job.SystemId] = marker;
                EnsurePendingPublicationTimer();
            }
        }
        TryDelete(PendingPublicationNoticePath(job.SystemId, job.JobId));
        CommitStep("start");
    }

    // Call under pendingPublicationGate.
    private void EnsurePendingPublicationTimer()
    {
        if (pendingPublicationTimer == null)
            pendingPublicationTimer = new Timer(
                delegate
                {
                    HeartbeatPendingPublications();
                },
                null,
                PendingPublicationHeartbeat,
                PendingPublicationHeartbeat
            );
    }

    // The phase the next heartbeat writes ("publishing" or "paused").
    private void SetPendingPublicationPhase(string systemId, string phase)
    {
        lock (pendingPublicationGate)
        {
            PendingPublicationMarker marker;
            if (pendingPublicationHeartbeats.TryGetValue(systemId, out marker))
                marker.Phase = phase;
        }
    }

    // Tray Exit (D7): the job stopped at a safe point and its lease is released next, so no heartbeat writes again.
    // The marker says "paused" now, while the lease is still held. Best effort.
    private void PausePendingPublicationMarker(CommitJob job)
    {
        SetPendingPublicationPhase(job.SystemId, "paused");
        try
        {
            HeartbeatPendingPublication(job.SystemId, job.JobId);
        }
        catch { }
    }

    // The timer: refreshes each marker this launcher keeps, then tries again each ended job's marker clear that failed.
    // A heartbeat write that fails (share unavailable) is tried again at the next tick.
    internal void HeartbeatPendingPublications()
    {
        KeyValuePair<string, PendingPublicationMarker>[] markers;
        KeyValuePair<string, Tuple<string, string>>[] clears;
        lock (pendingPublicationGate)
        {
            markers = pendingPublicationHeartbeats.ToArray();
            clears = pendingPublicationClears.ToArray();
        }
        foreach (KeyValuePair<string, PendingPublicationMarker> item in markers)
        {
            bool keep;
            try
            {
                keep = HeartbeatPendingPublication(item.Key, item.Value.JobId);
            }
            catch (IOException)
            {
                keep = true;
            }
            catch (UnauthorizedAccessException)
            {
                keep = true;
            }
            catch
            {
                keep = false;
            }
            if (!keep)
                StopPendingPublicationHeartbeat(item.Key, item.Value.JobId);
        }
        foreach (KeyValuePair<string, Tuple<string, string>> item in clears)
            if (TryClearEndedCommitJobMarker(item.Key, item.Value.Item1, item.Value.Item2, 1))
                lock (pendingPublicationGate)
                {
                    Tuple<string, string> current;
                    if (
                        pendingPublicationClears.TryGetValue(item.Key, out current)
                        && current.Item1 == item.Value.Item1
                    )
                        pendingPublicationClears.Remove(item.Key);
                    StopPendingPublicationTimerWhenIdle();
                }
    }

    // One heartbeat, under the lease lock (never RootLock). It writes only while the marker is still registered for the
    // job (a clear that ran first unregistered it), this launcher holds the job's lease, the fence in the system folder
    // still names it, and the marker on the share still names the job. A marker that cannot be read is written again:
    // with the lease and the fence checked it can only be the job's own (MarkerCanOnlyBeJobs). False when the marker is
    // no longer this launcher's to keep: the lease was released (tray Exit), or the marker is gone or names another job.
    private bool HeartbeatPendingPublication(string systemId, string jobId)
    {
        lock (LeaseLock(systemId))
        {
            PendingPublicationMarker registered;
            lock (pendingPublicationGate)
                if (!pendingPublicationHeartbeats.TryGetValue(systemId, out registered) || registered.JobId != jobId)
                    return true;
            HeldLease held;
            lock (mapGate)
                heldLeases.TryGetValue(systemId, out held);
            if (held == null || !String.Equals(held.SessionId, jobId, StringComparison.Ordinal))
                return false;
            if (!LeaseFenceCurrent(systemId, held))
                return true;
            PendingPublicationMarker current = ReadPendingPublicationMarker(systemId);
            if (current == null || current.Readable && current.JobId != jobId)
                return false;
            if (BeforePendingPublicationHeartbeatWriteForTests != null)
                BeforePendingPublicationHeartbeatWriteForTests(systemId);
            PendingPublicationMarker next;
            lock (pendingPublicationGate)
            {
                registered.HeartbeatUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                next = registered.Copy();
            }
            WritePendingPublicationFile(systemId, next);
            return true;
        }
    }

    private void StopPendingPublicationHeartbeat(string systemId, string jobId)
    {
        lock (pendingPublicationGate)
        {
            PendingPublicationMarker marker;
            if (
                pendingPublicationHeartbeats.TryGetValue(systemId, out marker)
                && String.Equals(marker.JobId, jobId, StringComparison.Ordinal)
            )
                pendingPublicationHeartbeats.Remove(systemId);
            StopPendingPublicationTimerWhenIdle();
        }
    }

    // Dispose: the timer stops; what it would still have done is left to the next launcher start.
    private void StopPendingPublicationTimer()
    {
        lock (pendingPublicationGate)
            if (pendingPublicationTimer != null)
            {
                pendingPublicationTimer.Dispose();
                pendingPublicationTimer = null;
            }
    }

    // Call under pendingPublicationGate.
    private void StopPendingPublicationTimerWhenIdle()
    {
        if (
            pendingPublicationHeartbeats.Count == 0
            && pendingPublicationClears.Count == 0
            && pendingPublicationTimer != null
        )
        {
            pendingPublicationTimer.Dispose();
            pendingPublicationTimer = null;
        }
    }

    internal static bool MinimumVersionAllowsBackgroundCommit(string minimumApplicationVersion)
    {
        return ValidApplicationVersion(minimumApplicationVersion)
            && CompareApplicationVersions(minimumApplicationVersion, MarkerAwareApplicationVersion) >= 0;
    }

    // Whether this launcher offers background Commit for the system (workspace-status and commit-start): the switch,
    // and the version gate (D9) on the records file's minimumApplicationVersion as the system folder stores it, before
    // migration fills one in (a records file version 4 or older has none). That is recorded with the protected local
    // copy of the last records file this launcher read from or wrote to the system folder (SaveLocalManifestCache), so
    // the check makes no system-folder operation and does not parse the records again. Anything that cannot be read,
    // and a copy saved without it, answers false: Commit then runs in the foreground.
    internal bool BackgroundCommitOffered(string systemId)
    {
        if (!BackgroundCommitEnabled)
            return false;
        try
        {
            ManifestCacheRecord cached = ReadLocalManifestCacheRecord(Root(systemId));
            return cached != null && MinimumVersionAllowsBackgroundCommit(cached.MinimumApplicationVersion);
        }
        catch
        {
            return false;
        }
    }
}
