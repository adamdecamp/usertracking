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
//   needs-reconciliation or failed; only a marker that names the job is ever cleared.
// - Readers treat a missing marker as none, and a marker they cannot read as unknown: the lease check refuses and
//   asks to try again, and the Read-Only banner keeps what it showed last.
//
// The lease check, the stale rule, the audited take-over and the self-clear are in PortableCommitJobMarkerLease.cs;
// their audit lines and the take-over notice in PortableCommitJobMarkerNotice.cs.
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
    // (system-commit-service.ts), so the first foreground Commit from this release opens the gate.
    internal const string MarkerAwareApplicationVersion = "1.9.8";

    internal sealed class PendingPublicationMarker
    {
        // False when the file exists but could not be read or parsed; the other fields are then empty.
        public bool Readable;
        public string Actor = "";
        public string Computer = "";
        public string JobId = "";
        public long FenceGeneration;
        public string StartedUtc = "";
        public string HeartbeatUtc = "";
        public string Phase = "";

        // The heartbeat time, or for an unreadable marker the file's last write time.
        public DateTime HeartbeatAtUtc;

        public bool Stale(DateTime utcNow)
        {
            return utcNow - HeartbeatAtUtc >= PendingPublicationStaleAfter;
        }
    }

    // The markers this launcher keeps fresh, by system id.
    private readonly Dictionary<string, PendingPublicationMarker> pendingPublicationHeartbeats = new Dictionary<
        string,
        PendingPublicationMarker
    >(StringComparer.Ordinal);
    private readonly object pendingPublicationGate = new object();
    private Timer pendingPublicationTimer;

    // Called with the system id just after the lease lock file is opened, before the marker is read.
    internal static Action<string> AfterLeaseLockOpenedForTests { get; set; }

    private string PendingPublicationPath(string systemId)
    {
        return SystemFilePath(Root(systemId), PendingPublicationFilename);
    }

    // Null when there is no marker. A marker that exists but cannot be read or parsed after three quick tries (a
    // damaged file, a file held open, or a share that answered with part of it) comes back with Readable false. The
    // tries are 100 ms apart, not the long network retries, because the lease check reads it.
    internal PendingPublicationMarker ReadPendingPublicationMarker(string systemId)
    {
        string path = PendingPublicationPath(systemId);
        ShareTouchProbe.Record("marker-read", path);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return null;
                if (info.Length > PendingPublicationLimit)
                    throw new InvalidDataException("The pending-publication marker is too large.");
                return ParsePendingPublicationMarker(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch
            {
                if (attempt < 2)
                    Thread.Sleep(100);
            }
        }
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            written = DateTime.UtcNow;
        }
        return new PendingPublicationMarker { Readable = false, HeartbeatAtUtc = written };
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
        marker.HeartbeatAtUtc = CommitJobAuditTime(marker.HeartbeatUtc);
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
    // the worker then pauses, as for any other file or network error.
    private void WritePendingPublicationMarker(CommitJob job)
    {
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
        }
        lock (pendingPublicationGate)
        {
            pendingPublicationHeartbeats[job.SystemId] = marker;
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

    // The heartbeat timer. For each marker this launcher keeps: under the lease lock (never RootLock), and only while
    // this launcher still holds the job's lease and the marker on the share still names the job, the heartbeat time is
    // rewritten. A marker whose lease was released (tray Exit) or that another operator took over is no longer kept.
    // A write that fails (share unavailable) is tried again at the next tick.
    internal void HeartbeatPendingPublications()
    {
        KeyValuePair<string, PendingPublicationMarker>[] markers;
        lock (pendingPublicationGate)
            markers = pendingPublicationHeartbeats.ToArray();
        foreach (KeyValuePair<string, PendingPublicationMarker> item in markers)
        {
            bool keep = false;
            try
            {
                lock (LeaseLock(item.Key))
                {
                    PendingPublicationMarker current = HoldsLease(item.Key, item.Value.JobId)
                        ? ReadPendingPublicationMarker(item.Key)
                        : null;
                    keep = current != null && (!current.Readable || current.JobId == item.Value.JobId);
                    if (keep && current.Readable)
                    {
                        PendingPublicationMarker next;
                        lock (pendingPublicationGate)
                        {
                            next = item.Value;
                            next.HeartbeatUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                        }
                        WritePendingPublicationFile(item.Key, next);
                    }
                }
            }
            catch (IOException)
            {
                keep = true;
            }
            catch (UnauthorizedAccessException)
            {
                keep = true;
            }
            catch { }
            if (!keep)
                StopPendingPublicationHeartbeat(item.Key, item.Value.JobId);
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
            if (pendingPublicationHeartbeats.Count == 0 && pendingPublicationTimer != null)
            {
                pendingPublicationTimer.Dispose();
                pendingPublicationTimer = null;
            }
        }
    }

    // Clears the job's marker: only a readable marker that names the job is deleted, and a marker of another job is
    // left alone. Throws, so S5 pauses and runs again until the marker is certainly gone, when the delete fails, when
    // the marker cannot be read (it may be the job's), and when no marker is found but the system folder itself does
    // not answer (File.Exists is false on an unreachable share too). True when it deleted a marker.
    internal bool ClearPendingPublicationMarker(string systemId, string jobId)
    {
        StopPendingPublicationHeartbeat(systemId, jobId);
        PendingPublicationMarker marker = ReadPendingPublicationMarker(systemId);
        if (marker == null && !Directory.Exists(Root(systemId)))
            throw new IOException(
                "The system folder is not available, so the Commit pending marker could not be checked."
            );
        if (marker != null && !marker.Readable)
            throw new IOException(
                "The Commit pending marker in the system folder could not be read; clearing it is retried."
            );
        if (marker == null || !String.Equals(marker.JobId, jobId, StringComparison.Ordinal))
            return false;
        string path = PendingPublicationPath(systemId);
        ShareTouchProbe.Record("marker-delete", path);
        File.Delete(path);
        return true;
    }

    internal static bool MinimumVersionAllowsBackgroundCommit(string minimumApplicationVersion)
    {
        return ValidApplicationVersion(minimumApplicationVersion)
            && CompareApplicationVersions(minimumApplicationVersion, MarkerAwareApplicationVersion) >= 0;
    }

    // Whether this launcher offers background Commit for the system (workspace-status and commit-start): the switch,
    // and the version gate (D9) on the records file's minimumApplicationVersion. That is read from the protected local
    // copy of the last records file this launcher read from or wrote to the system folder, so the check makes no
    // system-folder operation. Anything that cannot be read answers false: Commit then runs in the foreground.
    internal bool BackgroundCommitOffered(string systemId)
    {
        if (!BackgroundCommitEnabled)
            return false;
        try
        {
            string cachedAtUtc,
                cached = ReadLocalManifestCache(Root(systemId), out cachedAtUtc);
            if (String.IsNullOrWhiteSpace(cached))
                return false;
            Dictionary<string, object> database = ObjectDictionary(json.DeserializeObject(cached));
            object minimum;
            return database.TryGetValue("minimumApplicationVersion", out minimum)
                && MinimumVersionAllowsBackgroundCommit(Convert.ToString(minimum, CultureInfo.InvariantCulture));
        }
        catch
        {
            return false;
        }
    }

    // GET pending-publication, for the Read-Only banner: state none, present (with the marker) or unknown (the marker
    // could not be read or the system folder did not answer; the page keeps what it showed and asks again later).
    internal string PendingPublicationJson(string systemId)
    {
        PendingPublicationMarker marker;
        try
        {
            marker = ReadPendingPublicationMarker(systemId);
        }
        catch
        {
            return "{\"state\":\"unknown\"}";
        }
        if (marker == null)
            return "{\"state\":\"none\"}";
        if (!marker.Readable)
            return "{\"state\":\"unknown\"}";
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "state", "present" },
                { "pendingPublication", PendingPublicationView(marker, DateTime.UtcNow) },
            }
        );
    }

    // The marker as the page reads it (portable-contracts.ts, decodePendingPublication).
    private static Dictionary<string, object> PendingPublicationView(PendingPublicationMarker marker, DateTime utcNow)
    {
        return new Dictionary<string, object>
        {
            { "readable", marker.Readable },
            { "actor", marker.Actor },
            { "computer", marker.Computer },
            { "jobId", marker.JobId },
            { "startedUtc", marker.StartedUtc },
            { "heartbeatUtc", marker.HeartbeatUtc },
            { "phase", marker.Phase },
            { "heartbeatAgeSeconds", (long)Math.Max(0, (utcNow - marker.HeartbeatAtUtc).TotalSeconds) },
            { "stale", marker.Stale(utcNow) },
        };
    }
}
