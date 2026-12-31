using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

// How long each step of a Commit took, for the end of the audit line the Commit writes anyway, as the session-start line
// has its STARTUP CHECK TIMES. It only measures: no operation, check, retry or error of a Commit is added, moved or left
// out for it, and no audit entry is written for it.
//
// A background Commit (PortableCommitJobWorker.cs) puts the times at the end of its COMMIT line (AuditCommitJob). For a
// foreground Commit the page writes the line, so workspace-publish answers the texts and the page takes the longest that
// fits (app/application/commit-times.ts). A Commit that failed writes no COMMIT line and tells no times.
//
// Every moment from the start until the line is made belongs to exactly one step, so the steps add up to the total. A
// lock check inside another step belongs to "lock". What the job does after its line cannot be in it: writing the line
// itself with the lines of file moves, clearing the marker, and giving Full Access back or releasing it. Those times
// are kept in memory and told at the end of the next COMMIT line of the same system, when that has room for them; they
// are lost when R.A.P.T.O.R. closes first.
internal sealed partial class PortableStorage
{
    // The Commit this thread is timing. Work of other threads (the marker's heartbeat, the background start-up checks) is
    // in no step but the one that waits for it, and its files are not counted.
    [ThreadStatic]
    private static CommitTimes commitTimes;

    // An audit entry keeps this many characters (AppendAuditBatch).
    private const int AuditActionLimit = 500;

    // By system: the times after the last COMMIT line that a background Commit of this launcher run wrote.
    private readonly Dictionary<string, long[]> commitEndings = new Dictionary<string, long[]>(StringComparer.Ordinal);

    internal sealed partial class CommitJobWorkerOptions
    {
        // The Stopwatch time at which the launcher began the commit-start request, for the job's first run; 0 for later
        // ones and when it is not known.
        public long RequestStart { get; set; }

        // An earlier run of the job was started, in this launcher run or before it.
        public bool LaterRun { get; set; }
    }

    private sealed class CommitTimes
    {
        // start: from the start of the request in the launcher until the Commit began. For a background Commit that is
        //   saving the job, handing Full Access to it and waiting for its turn; for a foreground one the lock check.
        //   Waiting in the launcher for another operation before that is in no step.
        // preparation: work in the local copy before anything is copied, with compressing Documents.
        // startChecks: waiting for the start-up checks of the system folder, or making them.
        // lock: every check that this Commit still holds Full Access, and taking the lock again after a restart.
        // recordsCheck: reading and checking the records in the system folder before the first write.
        // marker: writing the Commit pending marker (background only).
        // moves: file moves: planning, copying to the new name, and removing the old copy.
        // documents: Documents, SAAR copies, reports and unarchived PDFs, with looking at their places.
        // receipts: the published-evidence receipts and their list.
        // sections: the records sections, and removing the ones no longer used.
        // records: the records file with its checksum and transaction record, and reading the records it replaces.
        // catalog: the catalog copies and their list.
        // backup: the backup with its checksum, and the daily CSV.
        // audit: audit lines written before the COMMIT line.
        // finish: the local copy after the records are written.
        private static readonly string[] Steps =
        {
            "start",
            "preparation",
            "startChecks",
            "lock",
            "recordsCheck",
            "marker",
            "moves",
            "documents",
            "receipts",
            "sections",
            "records",
            "catalog",
            "backup",
            "audit",
            "finish",
        };
        private readonly Dictionary<string, long> ticks = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly string sharedPrefix;
        private readonly bool background;
        private string step = "start";
        private long since;

        // The files AtomicWrite put in the system folder: how many, the time for them, and the parts of it by stage.
        private int files;
        private long fileTicks;
        private long fileStart;
        private long fileStageSince;
        private string fileStage;
        private readonly Dictionary<string, long> fileStages = new Dictionary<string, long>(StringComparer.Ordinal);

        internal bool LaterRun;

        internal CommitTimes(string sharedRoot, bool background, long requestStart)
        {
            sharedPrefix = sharedRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            this.background = background;
            since = requestStart > 0 ? requestStart : Stopwatch.GetTimestamp();
        }

        internal static long Of(Dictionary<string, long> times, string key)
        {
            long value;
            return times.TryGetValue(key, out value) ? value : 0L;
        }

        internal long Ticks(string name)
        {
            return Of(ticks, name);
        }

        internal bool Reached(string name)
        {
            return ticks.ContainsKey(name) || step == name;
        }

        // Ends the running step, starts next and answers the one that ended.
        internal string Enter(string next)
        {
            long now = Stopwatch.GetTimestamp();
            string ended = step;
            ticks[ended] = Of(ticks, ended) + now - since;
            since = now;
            step = next;
            return ended;
        }

        internal void FileBegins(string path)
        {
            if (!path.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase))
                return;
            fileStart = Stopwatch.GetTimestamp();
        }

        internal void FileStage(string next)
        {
            if (fileStart == 0)
                return;
            // A try that failed ends its stage first, so only a write that was read back and matched comes here.
            if (fileStage == "readBack" && next == "tidyUp")
                files++;
            long now = Stopwatch.GetTimestamp();
            if (fileStage != null)
                fileStages[fileStage] = Of(fileStages, fileStage) + now - fileStageSince;
            fileStageSince = now;
            fileStage = next;
        }

        internal void FileEnds()
        {
            if (fileStart == 0)
                return;
            FileStage(null);
            fileTicks += Stopwatch.GetTimestamp() - fileStart;
            fileStart = 0;
        }

        private static string Seconds(long time)
        {
            return ((double)Math.Max(0L, time) / Stopwatch.Frequency).ToString("0.0", CultureInfo.InvariantCulture);
        }

        private string Word(string name)
        {
            return name == "start" ? (background ? "hand-off" : "start")
                : name == "startChecks" ? "start-up checks"
                : name == "recordsCheck" ? "records check"
                : name;
        }

        // The times as the end of an audit line, from the fullest text to the shortest. The step that runs now is ended
        // first. The shortest steps are added up as "rest" before the small files lose their parts, so the steps that
        // took the time are always named. ending: the times after the COMMIT line before, or null.
        internal string[] Texts(long[] ending)
        {
            Enter(step);
            string total =
                "; COMMIT TIMES"
                + (LaterRun ? " (resumed, last run only)" : "")
                + ": total "
                + Seconds(Steps.Sum(name => Ticks(name)))
                + " s";
            string count = "; " + files.ToString(CultureInfo.InvariantCulture) + " small files " + Seconds(fileTicks),
                parts =
                    " (write "
                    + Seconds(Of(fileStages, "write"))
                    + ", replace "
                    + Seconds(Of(fileStages, "replace"))
                    + ", read back "
                    + Seconds(Of(fileStages, "readBack"))
                    + ", rest "
                    + Seconds(
                        fileTicks - Of(fileStages, "write") - Of(fileStages, "replace") - Of(fileStages, "readBack")
                    )
                    + ")";
            string[] shortestFirst = Steps.OrderBy(name => Ticks(name)).ToArray();
            Func<int, string> named = added =>
            {
                var rest = new HashSet<string>(shortestFirst.Take(added));
                IEnumerable<string> words = Steps
                    .Where(name => !rest.Contains(name))
                    .Select(name => Word(name) + " " + Seconds(Ticks(name)));
                if (added > 0)
                    words = words.Concat(new[] { "rest " + Seconds(rest.Sum(name => Ticks(name))) });
                return " (" + String.Join(", ", words) + ")";
            };
            var texts = new List<string>();
            Action<int, string> add = (least, end) =>
            {
                for (int added = 0; added <= Steps.Length - least; added++)
                    texts.Add(total + named(added) + end);
            };
            if (ending != null)
                add(
                    8,
                    count
                        + parts
                        + "; after the last COMMIT line: audit "
                        + Seconds(ending[0])
                        + ", marker "
                        + Seconds(ending[1])
                        + ", lock "
                        + Seconds(ending[2])
                );
            add(4, count + parts);
            add(3, count);
            add(1, "");
            texts.Add(total);
            return texts.Where(text => text.Length <= AuditActionLimit).ToArray();
        }
    }

    // The step a Commit on this thread is in from here on; answers the one that ended. Nothing happens, and null is
    // answered, when no Commit is timed.
    private static string CommitStep(string step)
    {
        return commitTimes == null || step == null ? null : commitTimes.Enter(step);
    }

    // Called by AtomicWrite around each write, and by its stages (FenceWriteStage).
    private static void CommitFileBegins(string path)
    {
        if (commitTimes != null)
            commitTimes.FileBegins(path);
    }

    private static void CommitFileStage(string stage)
    {
        if (commitTimes != null)
            commitTimes.FileStage(stage);
    }

    private static void CommitFileEnds()
    {
        if (commitTimes != null)
            commitTimes.FileEnds();
    }

    /// <summary>
    /// The foreground Commit of the page that holds Full Access as sessionId. The route asked for the lease before the
    /// Commit began. When the Commit then waited for the start-up checks, or made them, it is asked for again.
    /// requestStart is the Stopwatch time at which the launcher began the request, 0 when it is not known. A Commit that
    /// ran to its end answers commitTimes, the texts for the page's audit line from the fullest to the shortest.
    /// </summary>
    internal string PublishForSession(string systemId, byte[] bytes, string sessionId, long requestStart = 0)
    {
        var times = new CommitTimes(Root(systemId), false, requestStart);
        commitTimes = times;
        try
        {
            string response = PublishWorkspace(systemId, bytes, null, sessionId);
            return times.Reached("finish")
                ? response.Substring(0, response.Length - 1)
                    + ",\"commitTimes\":"
                    + json.Serialize(times.Texts(TakeCommitEnding(systemId)))
                    + "}"
                : response;
        }
        finally
        {
            commitTimes = null;
        }
    }

    // The job's COMMIT line with the times at its end, as many as fit without cutting anything of the line. What the job
    // does from here on is told by the next COMMIT line. line is null when the job writes none.
    private static string WithCommitTimes(string line, CommitJob job, Func<string, long[]> ending)
    {
        if (commitTimes == null || line == null)
            return line;
        // A run that did not publish, or that published after an earlier run had begun to, is not the whole Commit.
        commitTimes.LaterRun |= job.S3Result.Resumed || !commitTimes.Reached("preparation");
        string text = commitTimes
            .Texts(ending(job.SystemId))
            .FirstOrDefault(item => line.Length + item.Length <= AuditActionLimit);
        CommitStep("endAudit");
        return line + text;
    }

    private long[] TakeCommitEnding(string systemId)
    {
        lock (commitEndings)
        {
            long[] ending;
            if (commitEndings.TryGetValue(systemId, out ending))
                commitEndings.Remove(systemId);
            return ending;
        }
    }

    // Commit Session: the job's lock went back to the page's session after the job ended (CommitJobRunner), since from.
    internal void AddCommitLockEnding(string systemId, long from)
    {
        lock (commitEndings)
        {
            long[] ending;
            if (commitEndings.TryGetValue(systemId, out ending))
                ending[2] += Stopwatch.GetTimestamp() - from;
        }
    }
}
