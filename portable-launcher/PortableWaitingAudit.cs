using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

// Audit lines that wait on this computer for Commit. The page sends the lines of the operator's own work (an edited
// user, a changed organization) to be kept here instead of written to the slow system folder at once (KeepAuditLines).
// They are "work:" lines of the protected file that also holds the lines of file moves (PortableShareMovesAudit.cs).
//
// 1. A line is kept with the time of the work in its text, the operator of that moment and an identifier. One that
//    cannot be kept is written to the shared audit log at once, with the same endings.
// 2. Commit writes the "work:" lines just before the records file (TryAppendWaitingWorkAudit), so the records in the
//    system folder do not change before the log says what was done. When the log cannot be written then, Commit goes on,
//    and its end tries again (AppendWaitingShareMoveAudit), which also writes the lines of file moves.
// 3. Lines are forgotten only after the append, and an identifier the log already has is not written again. So a stop
//    at any point leaves each line in the log once: written, or still waiting here.
// 4. Lines left by a Commit that could not write them go out after the start-up checks of a later start have passed, on
//    a thread of their own, when nothing else waits for Commit (AppendLeftWorkAudit). No start waits for them.
// 5. A restore or reset that replaces the uncommitted work writes them first, under a heading.
//
// Appending takes no lease, as for any other audit line.
internal sealed partial class PortableStorage
{
    private const string WaitingWorkKey = "work:";

    // What the page may send for one line. " (done <time>)" takes the other 28 of ShareMoveAuditTextLimit.
    private const int WaitingWorkTextLimit = 432;
    private const int WaitingAuditLineLimit = 20000;
    private const int WaitingAuditShown = 200;
    private const string ShutdownAuditPrefix = "FULL ACCESS APPLICATION SHUTDOWN: ";

    private static bool IsWorkLine(ShareMoveAuditLine line)
    {
        return line.Key.StartsWith(WaitingWorkKey, StringComparison.Ordinal);
    }

    private static string LoggedText(ShareMoveAuditLine line)
    {
        return line.Line + ShareMoveAuditMarker + line.Id;
    }

    // {"atCommit": ["..."], "atUtc": "..."}: atUtc is when the work was done, before the page queued the request. The
    // whole request is refused, and nothing kept, when a line is empty or too long: a line is never cut.
    private void KeepAuditLines(string systemId, Dictionary<string, object> batch)
    {
        object value;
        object[] texts = batch.TryGetValue("atCommit", out value) ? value as object[] : null;
        if (texts == null || texts.Length == 0 || texts.Length > 10000)
            throw new InvalidDataException("The audit lines for Commit must be a list of 1 to 10,000 lines.");
        string[] clean = texts.Select(text => CleanLine(text as string, Int32.MaxValue)).ToArray();
        if (clean.Any(text => text.Length == 0 || text.Length > WaitingWorkTextLimit))
            throw new InvalidDataException("Every audit line for Commit must be text of 1 to 432 characters.");
        lock (RootLock(systemId))
        {
            DateTime now = DateTime.UtcNow;
            string done =
                    " (done "
                    + TimeOfWork(batch.TryGetValue("atUtc", out value) ? value as string : null, now)
                        .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                    + ")",
                person = actor;
            List<ShareMoveAuditLine> lines = clean
                .Select(text =>
                {
                    ShareMoveAuditLine line = NewShareMoveAuditLine(WaitingWorkKey, text + done);
                    line.Key += line.Id;
                    // Its own identifier, never null: a cancelled move drops the lines that have the move's.
                    line.Move = line.Id;
                    line.AtUtc = now.ToString("o", CultureInfo.InvariantCulture);
                    line.Actor = person;
                    return line;
                })
                .ToList();
            // Without Full Access there is no Commit to wait for. A local write that failed may still have kept the
            // lines; the next Commit then finds their identifiers in the log.
            if (!HoldsFullAccess(systemId) || !TryKeepWorkLines(systemId, lines, now))
                AppendLoggedLines(systemId, SupportDirectory(Root(systemId), "Audit Logs"), lines, null, null);
        }
    }

    // The page's time when it is a UTC time in the hour before now, else now.
    private static DateTime TimeOfWork(string atUtc, DateTime now)
    {
        DateTime done;
        return
            atUtc != null
            && atUtc.EndsWith("Z", StringComparison.Ordinal)
            && DateTime.TryParse(
                atUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out done
            )
            && done <= now
            && done >= now.AddHours(-1)
            ? done
            : now;
    }

    // Touches nothing in the system folder. False when the lines have to be written to the log now: the file cannot be
    // read or written, it is full, or the clock is behind (an append to the log then refuses, as for any other line).
    private bool TryKeepWorkLines(string systemId, List<ShareMoveAuditLine> lines, DateTime now)
    {
        try
        {
            string workspaceRoot = LocalWorkspaceRoot(systemId),
                latest = now.AddSeconds(1).ToString("o", CultureInfo.InvariantCulture);
            List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
            if (
                stored.Count + lines.Count > WaitingAuditLineLimit
                || stored.Any(line => String.CompareOrdinal(line.AtUtc, latest) > 0)
            )
                return false;
            // The last entry this computer knows of. Without a checkpoint the clock cannot be compared here.
            AuditState known = LoadAuditCheckpoint(SupportDirectoryPath(Root(systemId), "Audit Logs"));
            if (known == null || known.LastInstant.HasValue && known.LastInstant.Value.UtcDateTime > now.AddSeconds(1))
                return false;
            stored.AddRange(lines);
            WriteShareMoveAudit(workspaceRoot, stored);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Those of lines whose identifier the shared audit log does not have yet, in their order. The caller holds RootLock
    // and only this local copy knows the identifiers, so nothing adds one between this read and the append.
    private List<ShareMoveAuditLine> LinesNotInAuditLog(string directory, List<ShareMoveAuditLine> lines)
    {
        if (lines.Count == 0)
            return lines;
        string first = CommitJobAuditFirstFile(DateTime.UtcNow, lines.Select(line => line.AtUtc).ToArray());
        var ids = new HashSet<string>(lines.Select(line => line.Id), StringComparer.Ordinal);
        using (WithSharedDirectory(directory, () => AcquireAuditFileLock(directory)))
            foreach (
                string action in AuditActionsFrom(
                    directory,
                    first,
                    ShareMoveAuditMarker,
                    action => ids.Contains(ShareMoveAuditId(action))
                )
            )
                ids.Remove(ShareMoveAuditId(action));
        return lines.Where(line => ids.Contains(line.Id)).ToList();
    }

    // The identifier at the end of a waiting line, or "" for any other action.
    private static string ShareMoveAuditId(string action)
    {
        int marker = action.LastIndexOf(ShareMoveAuditMarker, StringComparison.Ordinal);
        return marker < 0 ? "" : action.Substring(marker + ShareMoveAuditMarker.Length);
    }

    // Appends lines, each with its identifier and its operator, in one batch between before and after (null for none).
    // Mapping a folder in Read-Only does not wait for RootLock, so the folder is compared once more at the append.
    private void AppendLoggedLines(
        string systemId,
        string directory,
        List<ShareMoveAuditLine> lines,
        string before,
        string after
    )
    {
        var actions = lines.Select(line => new KeyValuePair<string, string>(LoggedText(line), line.Actor)).ToList();
        if (before != null)
            actions.Insert(0, new KeyValuePair<string, string>(before, null));
        if (after != null)
            actions.Add(new KeyValuePair<string, string>(after, null));
        if (
            !AppendAuditBatch(
                systemId,
                actions.Select(item => item.Key).ToArray(),
                target => !String.Equals(target, directory, StringComparison.OrdinalIgnoreCase),
                actions.Select(item => item.Value).ToArray()
            )
        )
            throw new IOException("Another system folder was mapped before the audit lines were written.");
    }

    // Writes those of lines that the log does not have, then forgets them. stored is what the file holds. Throws when
    // they could not be confirmed in the log; they then keep waiting.
    private void AppendWaitingLines(
        string systemId,
        string workspaceRoot,
        List<ShareMoveAuditLine> stored,
        List<ShareMoveAuditLine> lines
    )
    {
        if (BeforeShareMoveAuditAppendForTests != null)
            BeforeShareMoveAuditAppendForTests(systemId);
        string directory = SupportDirectory(Root(systemId), "Audit Logs");
        List<ShareMoveAuditLine> missing = LinesNotInAuditLog(directory, lines);
        for (int start = 0; start < missing.Count; start += ShareMoveAuditBatch)
            AppendLoggedLines(systemId, directory, missing.Skip(start).Take(ShareMoveAuditBatch).ToList(), null, null);
        ForgetWaitingLines(systemId, workspaceRoot, stored, lines);
    }

    // Lines that cannot be taken out of the file now are found to be in the log, and taken out, by the next Commit.
    private void ForgetWaitingLines(
        string systemId,
        string workspaceRoot,
        List<ShareMoveAuditLine> stored,
        List<ShareMoveAuditLine> lines
    )
    {
        if (AfterShareMoveAuditAppendForTests != null)
            AfterShareMoveAuditAppendForTests(systemId);
        List<ShareMoveAuditLine> rest = stored.Except(lines).ToList();
        if (rest.Count == 0)
            TryDelete(ShareMoveAuditPath(workspaceRoot));
        else
            try
            {
                WriteShareMoveAudit(workspaceRoot, rest);
            }
            catch (Exception) { }
    }

    // In PublishWorkspace, under RootLock, just before the records file is written. The lines of file moves stay: their
    // outcome is not final yet. True when "work:" lines waited, or when the file could not be read; what could not be
    // written waits for the end of this Commit.
    private bool TryAppendWaitingWorkAudit(string systemId, string workspaceRoot)
    {
        if (!File.Exists(ShareMoveAuditPath(workspaceRoot)))
            return false;
        try
        {
            List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot),
                work = stored.Where(IsWorkLine).ToList();
            if (work.Count == 0)
                return false;
            AppendWaitingLines(systemId, workspaceRoot, stored, work);
        }
        catch (Exception) { }
        return true;
    }

    // waitingAudit of a foreground Commit's answer. waited: lines waited, or were made by this Commit. The background
    // job's answer has none: the job ends only once every line is in the log.
    private static Dictionary<string, object> WithWaitingAuditResult(
        Dictionary<string, object> result,
        bool waited,
        string warning
    )
    {
        if (waited)
            result["waitingAudit"] = warning == null ? "written" : "waiting";
        return result;
    }

    // After a start that made the complete check, as the background run does after a fast start.
    private void ScheduleLeftWorkAudit(string systemId)
    {
        try
        {
            string root = Root(systemId);
            DateTime asked = DateTime.UtcNow;
            if (!WaitingAuditFileExists(systemId) || !StartChecksMayRun(systemId, root))
                return;
            new Thread(() =>
            {
                // The first audited actions of the session come first.
                Thread.Sleep(StartChecksDelay);
                AppendLeftWorkAudit(systemId, root, asked);
            })
            {
                IsBackground = true,
                Name = "R.A.P.T.O.R. waiting audit lines",
            }.Start();
        }
        catch (Exception) { }
    }

    // Writes the "work:" lines kept before the start (asked) when their work is committed: this launcher holds Full
    // Access to root, its start-up checks have passed, and no change, stopped Commit or background Commit waits. A
    // line of this session waits for Commit, because the page may send it before it saves the record. A failure is
    // ignored: the lines keep waiting.
    private void AppendLeftWorkAudit(string systemId, string root, DateTime asked)
    {
        try
        {
            if (!WaitingAuditFileExists(systemId) || !StartChecksPassed(systemId))
                return;
            lock (RootLock(systemId))
            {
                string workspaceRoot = LocalWorkspaceRoot(systemId),
                    limit = asked.ToString("o", CultureInfo.InvariantCulture);
                LocalWorkspaceState state = ReadLocalWorkspaceState(workspaceRoot);
                if (
                    !StartChecksMayRun(systemId, root)
                    || !StartChecksPassed(systemId)
                    || state == null
                    || state.Dirty
                    || File.Exists(LocalWorkspacePublicationPath(workspaceRoot))
                    || LoadCommitJob(systemId).Status != CommitJobLoadStatus.None
                )
                    return;
                List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot),
                    left = stored
                        .Where(line => IsWorkLine(line) && String.CompareOrdinal(line.AtUtc, limit) < 0)
                        .ToList();
                if (left.Count > 0)
                    AppendWaitingLines(systemId, workspaceRoot, stored, left);
            }
        }
        catch (Exception) { }
    }

    // The entry a restore or reset writes before it replaces anything, with the "work:" lines the log does not have
    // before it, under a heading that says only that they waited. started is given the number of the other lines, which
    // are about file moves. Throws, and nothing is replaced, when the log cannot be written.
    private void AppendStartedWithWaitingAudit(
        string systemId,
        string workspaceRoot,
        string what,
        Func<int, string> started
    )
    {
        lock (RootLock(systemId))
        {
            string directory = SupportDirectory(Root(systemId), "Audit Logs");
            List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot),
                work = stored.Where(IsWorkLine).ToList(),
                missing = LinesNotInAuditLog(directory, work);
            int start = 0;
            do
            {
                List<ShareMoveAuditLine> batch = missing.Skip(start).Take(ShareMoveAuditBatch).ToList();
                start += batch.Count;
                AppendLoggedLines(
                    systemId,
                    directory,
                    batch,
                    batch.Count == 0
                        ? null
                        : "AUDIT LINES WAITING FOR COMMIT: "
                            + (
                                batch.Count == 1
                                    ? "the next line waited on this computer and was"
                                    : "the next " + AuditCount(batch.Count) + " lines waited on this computer and were"
                            )
                            + " not confirmed as committed when "
                            + what,
                    start < missing.Count ? null : started(stored.Count - work.Count)
                );
            } while (start < missing.Count);
            if (work.Count > 0)
                ForgetWaitingLines(systemId, workspaceRoot, stored, work);
        }
    }

    private static string ArchivedAuditLinesNote(int lines)
    {
        return lines == 0
            ? ""
            : "; audit lines about file moves that are not confirmed in the audit log and will stay in the archived copy: "
                + AuditCount(lines);
    }

    // Reads only this computer and makes no folder: the Audit Log window also opens in Read-Only.
    private bool WaitingAuditFileExists(string systemId)
    {
        return File.Exists(
            Path.Combine(
                LocalWorkspaceFolder(LocalWorkspaceKeyRoot(systemId)),
                SystemDirectoryName,
                ShareMoveAuditFilename
            )
        );
    }

    // The waiting lines as the operator is told about them, oldest first. An "applied:" line is internal: Commit writes
    // the number of them.
    private List<ShareMoveAuditLine> WaitingAuditLines(string systemId)
    {
        lock (RootLock(systemId))
            return WaitingAuditFileExists(systemId)
                ? ReadShareMoveAudit(LocalWorkspaceRoot(systemId))
                    .Where(line => !line.Key.StartsWith(ShareMoveAppliedKey, StringComparison.Ordinal))
                    .ToList()
                : new List<ShareMoveAuditLine>();
    }

    // For the Audit Log window: waitingCount, or -1 when the file cannot be read now, and the newest lines, newest
    // first. The time is when a line was kept; the time of the work is in its text. actor is "" for a line about a file
    // move, which gets the operator who commits.
    private void AddWaitingAudit(string systemId, Dictionary<string, object> view)
    {
        int count = -1;
        object[] newest = new object[0];
        try
        {
            List<ShareMoveAuditLine> lines = WaitingAuditLines(systemId);
            count = lines.Count;
            lines.Reverse();
            newest = lines
                .Take(WaitingAuditShown)
                .Select(line =>
                    (object)
                        new Dictionary<string, object>
                        {
                            { "timestampUtc", line.AtUtc },
                            { "actor", line.Actor ?? "" },
                            { "action", line.Line },
                        }
                )
                .ToArray();
        }
        catch (Exception) { }
        view["waitingCount"] = count;
        view["waiting"] = newest;
    }

    // The shutdown line with the number of lines that wait, the only sign of them in the system folder. The reason at
    // its end is shortened when there is no room, never the number. Any other action as it is.
    private string WithWaitingAuditCount(string systemId, string action)
    {
        if (!action.StartsWith(ShutdownAuditPrefix, StringComparison.Ordinal))
            return action;
        try
        {
            int count = WaitingAuditLines(systemId).Count;
            string note =
                count == 0 ? ""
                : count == 1 ? "; 1 audit line waits for Commit on this computer"
                : "; " + AuditCount(count) + " audit lines wait for Commit on this computer";
            return CleanLine(action, 500 - note.Length) + note;
        }
        catch (Exception)
        {
            return action;
        }
    }
}
