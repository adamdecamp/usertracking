using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

// Background Commit, BG-3: what CommitJobRunner (PortableCommitJobRunner.cs) reports: the commit-status answer the page
// polls, the tray tooltip and the tray's "Commit status" text.
internal sealed partial class CommitJobRunner
{
    // GET commit-status: the job's phase, progress and outcome for the system, with the stored publication result
    // once the records file was committed.
    internal string StatusJson(string requestedSystemId, string leaseSession = null)
    {
        var answer = new Dictionary<string, object>();
        // Only then, so that the answer is otherwise the one of earlier releases.
        if (EditingAllowed(requestedSystemId, leaseSession))
            answer["editing"] = true;
        bool running;
        lock (gate)
        {
            bool mine =
                !String.IsNullOrEmpty(jobId) && String.Equals(requestedSystemId, systemId, StringComparison.Ordinal);
            running = mine && active;
            answer["enabled"] = PortableStorage.BackgroundCommitEnabled;
            answer["active"] = running;
            answer["jobId"] = mine ? jobId : "";
            answer["handedOff"] = mine;
            answer["phase"] = mine ? phase : "";
            answer["outcome"] = mine ? outcome : "none";
            answer["error"] = mine ? error : "";
            answer["nextRetryUtc"] = mine ? nextRetryUtc : "";
            answer["finishedUtc"] = mine ? finishedUtc : "";
            answer["publishedFiles"] = mine && s3 != null ? s3.PublishedFiles : 0;
            answer["completedFiles"] = mine && s3 != null ? s3.CompletedFiles : 0;
            answer["warnings"] =
                !mine || s3 == null ? new string[0]
                : running && released ? PortableStorage.WarningsBeforeCopies(s3.Warnings)
                : s3.Warnings;
            answer["finalManifestSha256"] = mine && s3 != null ? s3.FinalManifestSha256 ?? "" : "";
            answer["summary"] = mine ? new Dictionary<string, object>(summary) : new Dictionary<string, object>();
        }
        Dictionary<string, object> progress = running ? Progress(requestedSystemId) : null;
        answer["progressPhase"] =
            progress == null ? "" : Convert.ToString(progress["phase"], CultureInfo.InvariantCulture);
        answer["processed"] =
            progress == null ? 0 : Convert.ToInt32(progress["processed"], CultureInfo.InvariantCulture);
        answer["total"] = progress == null ? 0 : Convert.ToInt32(progress["total"], CultureInfo.InvariantCulture);
        return new JavaScriptSerializer().Serialize(answer);
    }

    // The live publication progress the foreground Commit shows too; null when there is none or it cannot be read.
    private Dictionary<string, object> Progress(string system)
    {
        try
        {
            var value =
                new JavaScriptSerializer().DeserializeObject(storage.ReadWorkspacePublicationProgress(system))
                as Dictionary<string, object>;
            return value != null && value.ContainsKey("active") && Equals(value["active"], true) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    // The tray tooltip: "RAPTOR: publishing <System> (12/40 files)" while a job runs, at most 63 characters.
    internal string TrayText()
    {
        string system;
        bool paused;
        lock (gate)
        {
            if (!active)
                return "R.A.P.T.O.R.";
            system = systemId;
            paused = outcome == "paused";
        }
        Dictionary<string, object> progress = paused ? null : Progress(system);
        int total = progress == null ? 0 : Convert.ToInt32(progress["total"], CultureInfo.InvariantCulture);
        string head = paused ? "RAPTOR: Commit paused for " : "RAPTOR: publishing ",
            tail = total > 0
                ? " ("
                    + Convert
                        .ToInt32(progress["processed"], CultureInfo.InvariantCulture)
                        .ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + total.ToString(CultureInfo.InvariantCulture)
                    + " files)"
                : "",
            name = SystemName(system) ?? "";
        int room = 63 - head.Length - tail.Length;
        if (name.Length > room)
            name = name.Substring(0, Math.Max(0, room - 3)) + "...";
        return head + name + tail;
    }

    // The tray's "Commit status" text.
    internal string StatusText()
    {
        lock (gate)
        {
            if (String.IsNullOrEmpty(jobId))
                return "There is no background Commit on this computer.";
            string name = SystemName(systemId);
            if (outcome == "completed")
                return "The Commit for " + name + " is complete.";
            if (outcome == "running" && phase == "marker-clear-pending")
                return "The records of the Commit for "
                    + name
                    + " are in the system folder. R.A.P.T.O.R. is "
                    + (released ? "writing the backup and other copies." : "finishing the Commit.");
            if (outcome == "running")
                return "R.A.P.T.O.R. is publishing the Commit for " + name + ".";
            if (outcome == "paused")
                return "The Commit for "
                    + name
                    + " is paused. "
                    + error
                    + (active ? " It retries on its own; choose Retry now to try at once." : "");
            return "The Commit for " + name + " needs attention: " + error + " Open R.A.P.T.O.R. for the next step.";
        }
    }

    // The counts the page's Commit summary uses, from PublishWorkspace's answer. Null when there is none.
    private static Dictionary<string, object> PublishSummary(string response)
    {
        if (String.IsNullOrEmpty(response))
            return null;
        try
        {
            var value =
                new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue }.DeserializeObject(response)
                as Dictionary<string, object>;
            if (value == null)
                return null;
            var picked = new Dictionary<string, object>();
            foreach (
                string key in new[]
                {
                    "saved",
                    "backup",
                    "noChanges",
                    "unchanged",
                    "evidenceFastPath",
                    "publishedReports",
                    "publishedErrorReports",
                }
            )
                if (value.ContainsKey(key) && (value[key] is string || value[key] is bool || value[key] is int))
                    picked[key] = value[key];
            // How many file moves wait for the open Sync review (ShareMoveResult), under the name the page uses.
            var moves = value.ContainsKey("moves") ? value["moves"] as Dictionary<string, object> : null;
            if (moves != null && moves.ContainsKey("held") && moves["held"] is int)
                picked["heldMoves"] = moves["held"];
            return picked;
        }
        catch
        {
            return null;
        }
    }
}
