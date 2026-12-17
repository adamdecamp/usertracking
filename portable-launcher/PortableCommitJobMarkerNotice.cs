using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// Background Commit, BG-5: what the "Commit pending" marker check (PortableCommitJobMarkerLease.cs) tells people. The
// audit lines for a take-over, a stale marker and a self-clear; the notice a take-over leaves in the system folder for
// the job's computer, which that computer turns into a Recovery Center entry when the job stops; the lease-acquire
// answer the page reads; and the folder-mapping refusal text.
internal sealed partial class PortableStorage
{
    private string PendingPublicationAuditLine(PendingPublicationClearance clearance)
    {
        PendingPublicationMarker marker = clearance.Marker;
        string who = marker.Readable ? marker.Actor + "/" + marker.Computer : "unknown operator/unknown computer",
            job = marker.Readable ? marker.JobId : "unknown (the marker could not be read)",
            age = PendingPublicationAge(DateTime.UtcNow - marker.HeartbeatAtUtc);
        if (clearance.Action == PendingPublicationAction.Override)
            return "PENDING PUBLICATION OVERRIDDEN: "
                + who
                + ", job "
                + job
                + "; last activity "
                + age
                + " ago; reason: "
                + CleanLine(clearance.Reason, 300);
        if (clearance.Action == PendingPublicationAction.ClearStale)
            return "PENDING PUBLICATION STALE MARKER CLEARED: "
                + who
                + ", job "
                + job
                + "; no activity for "
                + age
                + ", so Full Access was taken";
        return "PENDING PUBLICATION CLEARED BY ITS OPERATOR: "
            + who
            + ", job "
            + job
            + "; no unfinished background Commit for it on this computer";
    }

    internal static string PendingPublicationAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;
        if (age.TotalDays >= 1)
            return Plural((int)age.TotalDays, "day");
        if (age.TotalHours >= 1)
            return Plural((int)age.TotalHours, "hour");
        return Plural(Math.Max(1, (int)age.TotalMinutes), "minute");
    }

    private static string Plural(int count, string unit)
    {
        return count.ToString(CultureInfo.InvariantCulture) + " " + unit + (count == 1 ? "" : "s");
    }

    private string PendingPublicationNoticePath(string systemId, string jobId)
    {
        return SystemFilePath(Root(systemId), "tracker-pending-publication-notice-" + jobId + ".json");
    }

    // Left in the system folder for the job's computer: who took over, when and why.
    private void WritePendingPublicationNotice(string systemId, PendingPublicationClearance clearance)
    {
        var value = new Dictionary<string, object>
        {
            { "version", 1 },
            { "jobId", clearance.Marker.JobId },
            { "kind", clearance.Action == PendingPublicationAction.Override ? "overridden" : "stale" },
            { "byActor", actor },
            { "byComputer", Environment.MachineName },
            { "atUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            { "reason", CleanLine(clearance.Reason, 300) },
        };
        AtomicWrite(
            PendingPublicationNoticePath(systemId, clearance.Marker.JobId),
            Encoding.UTF8.GetBytes(json.Serialize(value))
        );
    }

    // When a job ends: clears its own marker (best effort; a marker of another job is never touched), and for a
    // stopped job adds a Recovery Center entry, worded from the take-over notice when there is one. Returns the
    // message the job keeps.
    private string EndCommitJobMarker(CommitJob job, string phase, string message)
    {
        try
        {
            ClearPendingPublicationMarker(job.SystemId, job.JobId);
        }
        catch { }
        if (phase != "stopped")
            return message;
        string notice = "";
        try
        {
            string path = PendingPublicationNoticePath(job.SystemId, job.JobId);
            if (File.Exists(path))
            {
                Dictionary<string, object> value = ObjectDictionary(json.DeserializeObject(ReadText(path, 16 * 1024)));
                string reason = CleanLine(Convert.ToString(value["reason"], CultureInfo.InvariantCulture), 300);
                notice =
                    " "
                    + CleanLine(Convert.ToString(value["byActor"], CultureInfo.InvariantCulture), 200)
                    + " on "
                    + CleanLine(Convert.ToString(value["byComputer"], CultureInfo.InvariantCulture), 100)
                    + (
                        Convert.ToString(value["kind"], CultureInfo.InvariantCulture) == "stale"
                            ? " took Full Access after this Commit showed no activity for 7 days."
                            : " overrode this pending Commit and took Full Access. Reason: " + reason
                    );
                TryDelete(path);
            }
        }
        catch { }
        string text = CleanLine(
            message
                + notice
                + " Your changes are kept in the local copy on this computer; open Full Access to reconcile them, then Commit again.",
            1000
        );
        try
        {
            QueueRecoveryRetry(job.SystemId, job.JobId, "background-commit-stopped", null, "", text);
        }
        catch { }
        return text;
    }

    // POST lease-acquire: {acquired, holder, pendingPublication}. override names the job the operator confirmed
    // taking over, and the body holds {"reason": "..."}.
    internal string LeaseAcquireJson(string systemId, string sessionId, string overrideJobId, byte[] body)
    {
        PendingPublicationTakeover takeover = null;
        if (!String.IsNullOrEmpty(overrideJobId))
        {
            string reason = "";
            try
            {
                Dictionary<string, object> request = ObjectDictionary(
                    json.DeserializeObject(new UTF8Encoding(false, true).GetString(body ?? new byte[0]))
                );
                reason = CleanLine(Convert.ToString(request["reason"], CultureInfo.InvariantCulture), 300);
            }
            catch { }
            if (reason.Length < 5)
                throw new InvalidDataException("Taking over a pending Commit needs a reason of at least 5 characters.");
            takeover = new PendingPublicationTakeover { JobId = overrideJobId, Reason = reason };
        }
        PendingPublicationMarker marker;
        LeaseAcquireOutcome outcome = TryAcquireLease(systemId, sessionId, takeover, out marker);
        bool acquired = outcome == LeaseAcquireOutcome.Acquired;
        return "{\"acquired\":"
            + (acquired ? "true" : "false")
            + ",\"holder\":"
            + (acquired ? "null" : LeaseHolder(systemId))
            + ",\"pendingPublication\":"
            + (
                outcome == LeaseAcquireOutcome.RefusedPendingPublication
                    ? json.Serialize(PendingPublicationView(marker, DateTime.UtcNow))
                    : "null"
            )
            + "}";
    }

    // The folder-mapping refusal: names the pending Commit when a marker refused this system's lease in the last
    // minute, otherwise the usual message.
    internal string FullAccessRefusalText(string systemId)
    {
        Tuple<DateTime, PendingPublicationMarker> refusal;
        lock (pendingPublicationRefusals)
            if (
                !pendingPublicationRefusals.TryGetValue(systemId ?? "", out refusal)
                || DateTime.UtcNow - refusal.Item1 > TimeSpan.FromMinutes(1)
            )
                return FullAccessInUseMessage;
        PendingPublicationMarker marker = refusal.Item2;
        if (!marker.Readable)
            return "Full Access is unavailable: the system folder's Commit pending record could not be read. Try again in a moment.";
        return "Full Access is unavailable: "
            + marker.Actor
            + " on "
            + marker.Computer
            + " has a Commit in progress (last activity "
            + PendingPublicationAge(DateTime.UtcNow - marker.HeartbeatAtUtc)
            + " ago). To view it now, log off and sign in again with Read-Only Access, or try again later.";
    }
}
