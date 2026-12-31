using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    private const int LeaseFenceVersion = 1;
    private const long LeaseFenceLimit = 16L * 1024;

    // Reading the fence never creates the System folder; writing it creates the folder through AtomicWrite.
    private string LeaseFencePath(string systemId)
    {
        return SystemFilePath(Root(systemId), "exclusive-editor-fence.json");
    }

    private void InitializeLeaseFence(string systemId, HeldLease held)
    {
        string path = LeaseFencePath(systemId);
        long generation = 0;
        LeaseStage("readRecord");
        if (File.Exists(path))
        {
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
                || generation < 1
                || generation == Int64.MaxValue
            )
                throw new InvalidDataException(
                    "The Full Access fencing record is invalid. Use Recovery Center before starting another Full Access session."
                );
        }
        LeaseStage(null);
        held.Generation = generation + 1;
        held.RecordSessionId = held.SessionId;
        WriteLeaseRecord(path, held.Generation, held.RecordSessionId);
    }

    private void WriteLeaseRecord(string path, long generation, string sessionId)
    {
        var next = new Dictionary<string, object>
        {
            { "version", LeaseFenceVersion },
            { "generation", generation },
            { "sessionId", sessionId },
            { "actor", actor },
            { "computer", Environment.MachineName },
            { "createdAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
        };
        WriteLeaseFence(path, System.Text.Encoding.UTF8.GetBytes(json.Serialize(next)));
    }

    // Call under LeaseLock(systemId). True only when the fence on the system folder names this lease; any failure,
    // transient or not, is false. Records the result for the Full Access warning.
    private bool LeaseFenceCurrent(string systemId, HeldLease held)
    {
        string reason;
        long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
        LeaseFenceState state = ReadLeaseFence(systemId, held, true, out reason);
        RecordFullAccessWatch(held, state, reason, readStart);
        return state == LeaseFenceState.Current;
    }

    // Compared with the name the fence was written with (RecordSessionId), which stays the page session's while a
    // background Commit holds the lease.
    // Lost means certain: the lock handle is closed, or the fence names another session or generation. A read that
    // fails (share unreachable, file busy, partial record) is Unknown, never Lost. A missing fence is Unknown too:
    // File.Exists is also false after a transient share or permission error, and the fence is only ever replaced,
    // never deleted, so a missing one is not a takeover. Every shared write still refuses it through this read.
    private LeaseFenceState ReadLeaseFence(string systemId, HeldLease held, bool counted, out string reason)
    {
        if (held.Stream == null || !held.Stream.CanWrite)
        {
            reason = "lock-lost";
            return LeaseFenceState.Lost;
        }
        string text;
        try
        {
            string path = LeaseFencePath(systemId);
            if (counted)
                ShareTouchProbe.Record("fence-read", path);
            if (!File.Exists(path))
            {
                // File.Exists is also false when the share cannot be reached.
                reason = Directory.Exists(Path.GetDirectoryName(path)) ? "fence-missing" : "unreachable";
                return LeaseFenceState.Unknown;
            }
            text = ReadText(path, LeaseFenceLimit);
        }
        catch
        {
            reason = "unreadable";
            return LeaseFenceState.Unknown;
        }
        long generation;
        string sessionId;
        try
        {
            Dictionary<string, object> current = ObjectDictionary(json.DeserializeObject(text));
            if (
                Convert.ToInt32(current["version"], CultureInfo.InvariantCulture) != LeaseFenceVersion
                || !Int64.TryParse(
                    Convert.ToString(current["generation"], CultureInfo.InvariantCulture),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out generation
                )
            )
                throw new InvalidDataException("The Full Access fencing record is invalid.");
            sessionId = Convert.ToString(current["sessionId"], CultureInfo.InvariantCulture);
        }
        catch
        {
            reason = "unreadable";
            return LeaseFenceState.Unknown;
        }
        if (generation != held.Generation || !String.Equals(sessionId, held.RecordSessionId, StringComparison.Ordinal))
        {
            reason = "taken-over";
            return LeaseFenceState.Lost;
        }
        reason = null;
        return LeaseFenceState.Current;
    }

    // Background Full Access check. While this launcher holds a lease it reads the fence every two minutes, off the
    // request path: it takes no request-queue slot, RootLock or LeaseLock, and a save never waits for it. Requests
    // that write only the local copy make no fence check of their own; this is how a loss is noticed.
    internal static readonly TimeSpan DefaultFullAccessWatchInterval = TimeSpan.FromMinutes(2);
    private readonly object fullAccessWatchGate = new object();
    private System.Threading.Timer fullAccessWatchTimer;
    private TimeSpan fullAccessWatchInterval = DefaultFullAccessWatchInterval;
    private bool fullAccessWatchStopped;
    private int fullAccessWatchRunning;

    // Tests shorten the interval; it applies at once if the check is already running.
    internal TimeSpan FullAccessWatchInterval
    {
        get
        {
            lock (fullAccessWatchGate)
                return fullAccessWatchInterval;
        }
        set
        {
            lock (fullAccessWatchGate)
            {
                fullAccessWatchInterval = value;
                if (fullAccessWatchTimer != null)
                    fullAccessWatchTimer.Change(value, value);
            }
        }
    }

    private void StartFullAccessWatch()
    {
        lock (fullAccessWatchGate)
            if (fullAccessWatchTimer == null && !fullAccessWatchStopped)
                fullAccessWatchTimer = new System.Threading.Timer(
                    _ => CheckFullAccessNow(),
                    null,
                    fullAccessWatchInterval,
                    fullAccessWatchInterval
                );
    }

    private void StopFullAccessWatch()
    {
        lock (fullAccessWatchGate)
        {
            fullAccessWatchStopped = true;
            if (fullAccessWatchTimer != null)
                fullAccessWatchTimer.Dispose();
            fullAccessWatchTimer = null;
        }
    }

    // One pass over the leases held now. A pass still running when the next is due is not overlapped.
    internal void CheckFullAccessNow()
    {
        if (System.Threading.Interlocked.Exchange(ref fullAccessWatchRunning, 1) == 1)
            return;
        try
        {
            KeyValuePair<string, HeldLease>[] leases;
            lock (mapGate)
                leases = heldLeases.ToArray();
            foreach (KeyValuePair<string, HeldLease> lease in leases)
            {
                string reason;
                LeaseFenceState state;
                long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    state = ReadLeaseFence(lease.Key, lease.Value, false, out reason);
                }
                catch
                {
                    state = LeaseFenceState.Unknown;
                    reason = "unreadable";
                }
                RecordFullAccessWatch(lease.Value, state, reason, readStart);
            }
        }
        catch { }
        finally
        {
            System.Threading.Interlocked.Exchange(ref fullAccessWatchRunning, 0);
        }
    }

    // A loss stays reported until a later check finds the fence naming this lease again; an Unknown result does
    // not clear it. Results are ordered by when their read started (a monotonic Stopwatch tick): a result whose read
    // started before the one already recorded is dropped, so a slow background read cannot wipe a newer loss, and on
    // a tie a Current result never replaces a Lost one.
    private void RecordFullAccessWatch(HeldLease held, LeaseFenceState state, string reason, long readStart)
    {
        DateTime now = DateTime.UtcNow;
        lock (mapGate)
        {
            FullAccessWatch watch = held.Watch;
            if (
                readStart < watch.CheckedTick
                || (readStart == watch.CheckedTick && state == LeaseFenceState.Current && watch.State == "lost")
            )
                return;
            watch.CheckedTick = readStart;
            watch.CheckedUtc = now;
            if (state == LeaseFenceState.Current)
            {
                watch.State = "current";
                watch.Reason = null;
                watch.LostUtc = null;
            }
            else if (state == LeaseFenceState.Lost)
            {
                if (watch.LostUtc == null)
                    watch.LostUtc = now;
                watch.State = "lost";
                watch.Reason = reason;
            }
            else if (watch.State != "lost")
            {
                watch.State = "unknown";
                watch.Reason = reason;
            }
        }
    }

    // The lease heartbeat's answer, with the latest Full Access check for the session's lease (null when this
    // launcher does not hold it). It reads nothing from the system folder.
    public string RenewLeaseJson(string systemId, string sessionId)
    {
        bool renewed = RenewLease(systemId, sessionId);
        // startChecks is the state of the start-up checks as memory holds it (StartChecksHeartbeat).
        var answer = new Dictionary<string, object>
        {
            { "renewed", renewed },
            { "fullAccess", null },
            { "startChecks", renewed ? StartChecksHeartbeat(systemId) : null },
        };
        HeldLease held;
        lock (mapGate)
            if (
                renewed
                && heldLeases.TryGetValue(systemId, out held)
                && String.Equals(held.SessionId, sessionId, StringComparison.Ordinal)
            )
                answer["fullAccess"] = new Dictionary<string, object>
                {
                    { "state", held.Watch.State },
                    { "checkedAtUtc", held.Watch.CheckedUtc.ToString("o", CultureInfo.InvariantCulture) },
                    {
                        "lostAtUtc",
                        held.Watch.LostUtc.HasValue
                            ? held.Watch.LostUtc.Value.ToString("o", CultureInfo.InvariantCulture)
                            : null
                    },
                    { "reason", held.Watch.Reason },
                };
        return json.Serialize(answer);
    }
}

internal enum LeaseFenceState
{
    Current,
    Lost,
    Unknown,
}

// The latest Full Access check for one held lease. A lease starts current: acquiring it wrote the fence.
internal sealed class FullAccessWatch
{
    public string State = "current";
    public DateTime CheckedUtc = DateTime.UtcNow;
    public long CheckedTick = System.Diagnostics.Stopwatch.GetTimestamp();
    public DateTime? LostUtc;
    public string Reason;
}
