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
// itself with the lines of file moves, the late copies (PortableCommitLate.cs: catalog, backup and CSV), clearing the
// marker, giving Full Access back or releasing it, and making a backup that was still waiting. Those times are kept in
// memory and told at the end of the next COMMIT line of the same system, when that has room for them; they are lost when
// R.A.P.T.O.R. closes first.
internal sealed partial class PortableStorage
{
    // The Commit this thread is timing. Work of other threads (the marker's heartbeat, the background start-up checks) is
    // in no step but the one that waits for it, and its files are not counted. Only the threads that write files of the
    // Commit itself (PortableCommitBeside.cs) have a recorder of their own, whose files are added when they have ended.
    [ThreadStatic]
    private static CommitTimes commitTimes;

    // An audit entry keeps this many characters (AppendAuditBatch).
    private const int AuditActionLimit = 500;

    // By system: the times after the last COMMIT line that a background Commit of this launcher run wrote.
    private readonly Dictionary<string, CommitEnding> commitEndings = new Dictionary<string, CommitEnding>(
        StringComparer.Ordinal
    );

    // By job: the texts made for its COMMIT line, until the job is completed. When writing the line fails, the next run
    // only writes the line again, and its own times would say nothing of the Commit. Guarded by commitEndings.
    private readonly Dictionary<string, string[]> commitTexts = new Dictionary<string, string[]>(
        StringComparer.Ordinal
    );

    private sealed class CommitEnding
    {
        internal string JobId;

        // audit, marker, lock, backup and catalog, then how many small files and the time for them.
        internal long[] Ticks;
    }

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
        //   saving the job, handing Full Access to it and waiting for its turn; for a foreground one the check that the
        //   page holds Full Access, which reads the record in the system folder.
        //   Waiting in the launcher for another operation before that is in no step.
        // preparation: work in the local copy before anything is copied, with compressing Documents.
        // startChecks: waiting for the start-up checks of the system folder, or making them.
        // lock: every later check that this Commit still holds Full Access, and taking the lock again after a restart. A
        //   foreground Commit makes one only after waiting for or making start-up checks, or a second records check.
        // recordsCheck: reading and checking the records in the system folder before the first write.
        // marker: writing the Commit pending marker (background only).
        // moves: file moves: planning, copying to the new name, and removing the old copy.
        // documents: Documents, SAAR copies, reports and unarchived PDFs, with looking at their places.
        // receipts: the published-evidence receipts and their list. When they are written beside other steps, only reading
        //   the earlier ones and the wait for the last file at the end.
        // sections: the records sections, and removing the ones no longer used. When they are written beside other steps,
        //   only making them, the wait for the last one at the end, and the removing.
        // records: the records file with its checksum and transaction record, and reading the records it replaces.
        // catalog: the catalog copies and their list. For a background Commit only the copy of the earlier catalog.
        // backup: the backup with its checksum, and the daily CSV. A background Commit writes them after its line.
        // audit: audit lines written before the COMMIT line.
        // finish: the local copy after the records are written, with a look at each committed document in the system
        //   folder (RecordCommittedCopyReceipt).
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
        // newFiles are those among them under a name that was not there yet; their placing is timed apart ("new").
        private int files;
        private int newFiles;
        private bool newName;
        private long fileTicks;
        private int toldFiles;
        private long toldTicks;
        private long fileStart;
        private long fileStageSince;
        private string fileStage;
        private readonly Dictionary<string, long> fileStages = new Dictionary<string, long>(StringComparer.Ordinal);

        // What other threads wrote while the steps went on: the name and the whole time of each. It is no part of the
        // steps, which are the time of the Commit's own thread and so still add up to the total. The time for the files is
        // that of every thread; when it is longer than the Commit, the text says that it is added up.
        private readonly List<KeyValuePair<string, long>> beside = new List<KeyValuePair<string, long>>();

        internal bool LaterRun;

        internal CommitTimes(string sharedRoot, bool background, long requestStart)
        {
            sharedPrefix = sharedRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            this.background = background;
            since = requestStart > 0 ? requestStart : Stopwatch.GetTimestamp();
        }

        // For a thread that writes files of this Commit.
        internal CommitTimes ForHelper()
        {
            return new CommitTimes(sharedPrefix, background, 0);
        }

        // Called by the Commit's own thread once that thread has ended.
        internal void AddHelper(string name, CommitTimes helper, long time)
        {
            beside.Add(new KeyValuePair<string, long>(name, time));
            files += helper.files;
            newFiles += helper.newFiles;
            fileTicks += helper.fileTicks;
            foreach (KeyValuePair<string, long> stage in helper.fileStages)
                fileStages[stage.Key] = Of(fileStages, stage.Key) + stage.Value;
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

        // The texts are made: the files from here on are told with the ending.
        internal void FilesTold()
        {
            toldFiles = files;
            toldTicks = fileTicks;
        }

        internal long[] Ending()
        {
            return new[] { "endAudit", "endMarker", "endLock", "endBackup", "endCatalog" }
                .Select(Ticks)
                .Concat(new[] { files - toldFiles, fileTicks - toldTicks })
                .ToArray();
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
            {
                files++;
                if (newName)
                    newFiles++;
            }
            // The file was moved to a name that was not there yet: the whole running stage was that of a new file.
            if (next == "new")
            {
                newName = true;
                fileStage = next;
                return;
            }
            if (next == "write")
                newName = false;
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
            long whole = Steps.Sum(name => Ticks(name));
            string total =
                "; COMMIT TIMES" + (LaterRun ? " (resumed, last run only)" : "") + ": total " + Seconds(whole) + " s";
            string together =
                beside.Count == 0
                    ? ""
                    : "; side by side: "
                        + String.Join(", ", beside.Select(item => Word(item.Key) + " " + Seconds(item.Value)));
            string count =
                    "; "
                    + files.ToString(CultureInfo.InvariantCulture)
                    + " small files "
                    + Seconds(fileTicks)
                    + (fileTicks > whole ? " added up" : ""),
                parts =
                    " (write "
                    + Seconds(Of(fileStages, "write"))
                    + ", "
                    + newFiles.ToString(CultureInfo.InvariantCulture)
                    + " new "
                    + Seconds(Of(fileStages, "new"))
                    + ", "
                    + (files - newFiles).ToString(CultureInfo.InvariantCulture)
                    + " replaced "
                    + Seconds(Of(fileStages, "replace"))
                    + ", read back "
                    + Seconds(Of(fileStages, "readBack"))
                    + ", rest "
                    + Seconds(
                        fileTicks
                            - Of(fileStages, "write")
                            - Of(fileStages, "new")
                            - Of(fileStages, "replace")
                            - Of(fileStages, "readBack")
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
                    texts.Add(total + named(added) + together + end);
            };
            if (ending != null)
            {
                string after =
                    "; after the last COMMIT line: audit "
                    + Seconds(ending[0])
                    + ", marker "
                    + Seconds(ending[1])
                    + ", lock "
                    + Seconds(ending[2])
                    + (Seconds(ending[4]) == "0.0" ? "" : ", catalog " + Seconds(ending[4]))
                    + (Seconds(ending[3]) == "0.0" ? "" : ", backup " + Seconds(ending[3]))
                    + (ending[5] == 0 ? "" : ", " + ending[5] + " small files " + Seconds(ending[6]));
                // The words for the other threads take the room of two steps.
                add(beside.Count == 0 ? 8 : 6, count + parts + after);
                // The late copies are told nowhere else, so they come before the parts of the small files.
                if (ending[5] > 0)
                    add(3, count + after);
            }
            add(4, count + parts);
            add(3, count);
            add(1, "");
            if (beside.Count > 0)
                texts.Add(total + together);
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
            string response = PublishWorkspace(systemId, bytes, null, sessionId, null);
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
    // does from here on is told by the next COMMIT line. line is null when the job writes none. A run that only writes
    // the line again, because writing it failed, uses the texts of the run before.
    private string WithCommitTimes(string line, CommitJob job)
    {
        if (commitTimes == null || line == null)
            return line;
        string[] texts;
        lock (commitEndings)
            commitTexts.TryGetValue(job.JobId, out texts);
        if (texts == null)
        {
            // A run that did not publish, or that published after an earlier run had begun to, is not the whole Commit.
            commitTimes.LaterRun |= job.S3Result.Resumed || !commitTimes.Reached("preparation");
            texts = commitTimes.Texts(TakeCommitEnding(job.SystemId));
            lock (commitEndings)
                commitTexts[job.JobId] = texts;
        }
        CommitStep("endAudit");
        commitTimes.FilesTold();
        return line + texts.FirstOrDefault(item => line.Length + item.Length <= AuditActionLimit);
    }

    // A completed job: its texts are not needed any more, and when this run wrote or found its line, what came after it
    // is kept for the next line. A job that wrote no line leaves the times of the one before as they are.
    private void KeepCommitEnding(CommitJob job, CommitTimes times)
    {
        lock (commitEndings)
        {
            commitTexts.Remove(job.JobId);
            if (times.Reached("endAudit"))
                commitEndings[job.SystemId] = new CommitEnding { JobId = job.JobId, Ticks = times.Ending() };
        }
    }

    private long[] TakeCommitEnding(string systemId)
    {
        lock (commitEndings)
        {
            CommitEnding ending;
            if (!commitEndings.TryGetValue(systemId, out ending))
                return null;
            commitEndings.Remove(systemId);
            return ending.Ticks;
        }
    }

    // Commit Session: the job's lock went back to the page's session after the job ended (CommitJobRunner), since from.
    // Only the job whose line the kept times follow adds to them: a job that wrote no line has nothing to tell.
    internal void AddCommitLockEnding(string systemId, CommitJob job, long from)
    {
        lock (commitEndings)
        {
            CommitEnding ending;
            if (job != null && commitEndings.TryGetValue(systemId, out ending) && ending.JobId == job.JobId)
                ending.Ticks[2] += Stopwatch.GetTimestamp() - from;
        }
    }
}
