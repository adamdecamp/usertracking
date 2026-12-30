using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// The audit lines of Commit's file moves (design section 4): one line for the number of moves applied since the last
// append, and one for each move cancelled, left for review or already done, and for each old copy left on the system
// folder.
//
// The launcher owns these lines from start to end, so no caller of PublishWorkspace (Commit Session, Log Off, the idle
// disconnect, shutdown, an access switch, a folder change, the background job) has to carry them:
// 1. a line is kept in a protected file in the local copy before the local evidence map write that makes its outcome
//    final, so a Commit that stops after that write, or a review made at rebase, still has it;
// 2. at the end of a Commit the waiting lines are appended to the shared audit log (AppendWaitingShareMoveAudit; the
//    background job does it in S4, next to its COMMIT line). One that finds nothing to publish appends them as well;
// 3. the file is deleted only after the append. Each line ends with an identifier of its own, and lines whose identifier
//    the log already has are not appended again, so a stop between 2 and 3 never writes a line twice.
// Until it is appended, a line is replaced when the same move or old copy has a newer outcome, and one of an outcome that
// a stopped Commit did not make final goes when its move is cancelled (DropLinesOfCancelledMove). A failed append only
// warns; the lines wait for the next Commit.
internal sealed partial class PortableStorage
{
    private const string ShareMoveAuditFilename = "workspace-move-audit.json";
    private const string ShareMoveAuditMarker = "; line ";
    private const string ShareMoveAppliedKey = "applied:";
    private const string ShareMoveRetriedKey = "retried:";
    private const string ShareMoveDoneLine = "COMMIT FILE MOVE ALREADY DONE: ";
    private const string ShareMoveAppliedLine = "COMMIT FILE MOVE APPLIED";
    private const string ShareMoveRestoredLine = "COMMIT FILE MOVE APPLIED: restored from the local copy";
    private const string ShareMoveUnnamedReason = "records no longer name this file";

    // A move of a file no record was known to name when it was queued (recordsNamedSource false), and none names now.
    private const string ShareMoveNeverNamedReason = "no record names this file";

    // An audit line holds 500 characters; the marker and the 32-character identifier always fit after the text.
    private const int ShareMoveAuditTextLimit = 460;
    private const int ShareMoveAuditBatch = 5000;

    // A line has no room for what helps against a path that is too long; the review itself has the whole text.
    private static readonly Regex PathLengthAdvice = new Regex(
        @"^(could not be (?:read|copied) on the system folder: The file's [^.]* too long[^.]*)\..*$",
        RegexOptions.CultureInvariant
    );

    // Called with the system id just before the waiting lines are appended, and just after, before they are forgotten;
    // the last one with the path of a damaged file, just before the notice takes its place.
    internal static Action<string> BeforeShareMoveAuditAppendForTests { get; set; }
    internal static Action<string> AfterShareMoveAuditAppendForTests { get; set; }
    internal static Action<string> BeforeShareMoveAuditNoticeForTests { get; set; }

    private sealed class ShareMoveAuditLine
    {
        // What the line describes: a move ("move:" + its old name), an old copy ("old-copy:" + its path), a move that
        // was applied ("applied:" + its move id), which is never appended itself, their number ("moves-applied:" + an
        // identifier of its own; CountAppliedShareMoves), or a review that Try Again answered ("retried:" + the old
        // name; PassReviewLineToRetry).
        public string Key;
        public string Id;
        public string AtUtc;
        public string Line;

        // The id of the move that an outcome ("move:") is about: the same file can be moved again before its line is
        // appended. For "retried:" the id of the move that Try Again queued. Null for any other line, and for one that
        // an earlier release kept.
        public string Move;
    }

    private static string ShareMoveAuditPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, ShareMoveAuditFilename);
    }

    private static ShareMoveAuditLine NewShareMoveAuditLine(string key, string line, string moveId = null)
    {
        return new ShareMoveAuditLine
        {
            Key = key,
            Id = Guid.NewGuid().ToString("N"),
            AtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            Line = CleanLine(line, ShareMoveAuditTextLimit),
            Move = moveId,
        };
    }

    // The waiting lines. They only inform, so a file that is damaged, or that a later release wrote, never stops a
    // Commit: it is copied aside and a line that says so takes its place. A file that is only locked is an error as usual.
    private List<ShareMoveAuditLine> ReadShareMoveAudit(string workspaceRoot)
    {
        string path = ShareMoveAuditPath(workspaceRoot);
        if (!File.Exists(path))
            return new List<ShareMoveAuditLine>();
        try
        {
            return ParseShareMoveAudit(ReadProtectedLocalJson(path, "workspace-move-audit", 64L * 1024 * 1024));
        }
        catch (IOException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception) { }
        string aside = Path.Combine(
            Path.GetDirectoryName(path),
            "workspace-move-audit.corrupt-"
                + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                + ".json"
        );
        var lines = new List<ShareMoveAuditLine>
        {
            NewShareMoveAuditLine(
                "unreadable:" + Guid.NewGuid().ToString("N"),
                "COMMIT FILE MOVE LINES: earlier file move lines kept on this computer could not be read; the file was set aside"
            ),
        };
        // Copied, not moved: until the notice is in its place, the damaged file is the only sign of the lost lines.
        File.Copy(path, aside);
        try
        {
            if (BeforeShareMoveAuditNoticeForTests != null)
                BeforeShareMoveAuditNoticeForTests(path);
            WriteShareMoveAudit(workspaceRoot, lines);
        }
        catch
        {
            // The next read copies the damaged file again. This copy goes only when that file is still the same.
            if (IsSha256(TryFileHash(path)) && TryFileHash(path) == TryFileHash(aside))
                TryDelete(aside);
            throw;
        }
        return lines;
    }

    private List<ShareMoveAuditLine> ParseShareMoveAudit(string text)
    {
        Dictionary<string, object> stored = ObjectDictionary(json.DeserializeObject(text));
        if (Convert.ToInt32(stored["version"], CultureInfo.InvariantCulture) != 1)
            throw new InvalidDataException("The waiting file move audit lines are from another release.");
        var lines = new List<ShareMoveAuditLine>();
        foreach (Dictionary<string, object> item in ObjectArray(stored["lines"]).Select(ObjectDictionary))
        {
            var line = new ShareMoveAuditLine
            {
                Key = MapField(item, "key"),
                Id = MapField(item, "id"),
                AtUtc = MapField(item, "atUtc"),
                Line = MapField(item, "line"),
                Move = MapField(item, "move"),
            };
            Guid id;
            if (
                String.IsNullOrEmpty(line.Key)
                || !Guid.TryParseExact(line.Id, "N", out id)
                || !IsRoundTripUtc(line.AtUtc)
                || String.IsNullOrEmpty(line.Line)
                || line.Line.Length > ShareMoveAuditTextLimit
            )
                throw new InvalidDataException("The waiting file move audit lines are invalid.");
            lines.Add(line);
        }
        return lines;
    }

    private void WriteShareMoveAudit(string workspaceRoot, List<ShareMoveAuditLine> lines)
    {
        string path = ShareMoveAuditPath(workspaceRoot);
        if (lines.Count == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        WriteProtectedLocalJson(
            path,
            "workspace-move-audit",
            json.Serialize(
                new Dictionary<string, object>
                {
                    { "version", 1 },
                    {
                        "lines",
                        lines
                            .Select(line =>
                                (object)
                                    new Dictionary<string, object>
                                    {
                                        { "key", line.Key },
                                        { "id", line.Id },
                                        { "atUtc", line.AtUtc },
                                        { "line", line.Line },
                                        { "move", line.Move },
                                    }
                            )
                            .ToArray()
                    },
                }
            )
        );
    }

    // Keeps this run's lines before the map write that makes their outcome final. A line of a move that this run applies,
    // leaves waiting or has a new line for is dropped, and so is one for an old copy that it removed or has a new line
    // for: that outcome did not last. The line of an earlier move of the same file stays, because its outcome is final:
    // one that was not went when that move was cancelled (DropLinesOfCancelledMove). One that an earlier release kept
    // does not say which move it is about, so it goes by its key. The line of a review that was tried again stays until
    // the append (DropAnsweredReviewLines): this Commit may stop, and the move then be cancelled.
    private void RecordShareMoveAudit(string workspaceRoot, ShareMovePlan plan)
    {
        var replaced = new HashSet<string>(
            plan.Moves.Select(item => "move:" + item.Source)
                .Concat(plan.Settled)
                .Concat(plan.AuditLines.Select(line => line.Key)),
            StringComparer.OrdinalIgnoreCase
        );
        var moves = new HashSet<string>(
            plan.Moves.Select(item => item.MoveId)
                .Concat(plan.Left.Select(entry => MapField(entry, "shareMoveId")))
                .Concat(plan.AuditLines.Select(line => line.Move))
        );
        if (replaced.Count + moves.Count == 0)
            return;
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
        int dropped = stored.RemoveAll(line =>
            line.Move == null ? replaced.Contains(line.Key) : moves.Contains(line.Move) && !IsRetriedReviewLine(line)
        );
        if (dropped + plan.AuditLines.Count == 0)
            return;
        stored.AddRange(plan.AuditLines);
        WriteShareMoveAudit(workspaceRoot, stored);
        FailAfter("move-lines-kept");
    }

    private static bool IsRetriedReviewLine(ShareMoveAuditLine line)
    {
        return line.Key.StartsWith(ShareMoveRetriedKey, StringComparison.Ordinal);
    }

    // Before the map write that cancels a waiting move. While a move waits, a line that says it was cancelled or left for
    // review comes from a Commit that stopped before its map write: nothing of it happened. A line that the move was done
    // is about the files, and the line of a review that was tried again is final; both stay.
    private void DropLinesOfCancelledMove(string workspaceRoot, string moveId)
    {
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
        int dropped = stored.RemoveAll(line =>
            line.Move == moveId
            && !IsRetriedReviewLine(line)
            && !line.Line.StartsWith(ShareMoveDoneLine, StringComparison.Ordinal)
        );
        if (dropped > 0)
            WriteShareMoveAudit(workspaceRoot, stored);
    }

    // At the append: what became of a move that Try Again queued replaces the line of the review.
    private static void DropAnsweredReviewLines(List<ShareMoveAuditLine> waiting)
    {
        var outcomes = new HashSet<string>(
            waiting.Where(line => !IsRetriedReviewLine(line)).SelectMany(line => new[] { line.Move, line.Key })
        );
        waiting.RemoveAll(line =>
            IsRetriedReviewLine(line)
            && (outcomes.Contains(line.Move) || outcomes.Contains(ShareMoveAppliedKey + line.Move))
        );
    }

    // The waiting line about a move left for review, whose file is at source, or null. The file is not moved again
    // before the review is answered, so it is the last line of that file.
    private static ShareMoveAuditLine KeptReviewLine(List<ShareMoveAuditLine> lines, string source)
    {
        return lines.LastOrDefault(line => SamePath(line.Key, "move:" + source));
    }

    private string KeptReviewMove(string systemId, string source)
    {
        ShareMoveAuditLine line = KeptReviewLine(ReadShareMoveAudit(LocalWorkspaceRoot(systemId)), source);
        return line == null ? null : line.Move;
    }

    // Try Again queued a move left for review again, now to destination and with an id of its own. A waiting line about
    // the review is given that id and a key of its own, so what becomes of the move replaces it at the append. When that
    // fails both lines are written. The line of an earlier review that this one replaced goes.
    private void PassReviewLineToRetry(string systemId, string source, string destination)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        try
        {
            List<ShareMoveAuditLine> lines = ReadShareMoveAudit(workspaceRoot);
            ShareMoveAuditLine review = KeptReviewLine(lines, source);
            if (review == null)
                return;
            lines.RemoveAll(line => IsRetriedReviewLine(line) && line.Move == review.Move);
            review.Key = ShareMoveRetriedKey + source;
            review.Move = MapField(ReadLocalEvidenceMap(systemId)[destination], "shareMoveId");
            WriteShareMoveAudit(workspaceRoot, lines);
        }
        catch (Exception) { }
    }

    // Appends the waiting lines the shared audit log does not have yet, then forgets them. Throws when they could not be
    // confirmed in the log; they then keep waiting. Takes no lease, as for any other audit line.
    private void AppendWaitingShareMoveAudit(string systemId)
    {
        lock (RootLock(systemId))
        {
            string workspaceRoot = LocalWorkspaceRoot(systemId);
            List<ShareMoveAuditLine> waiting = ReadShareMoveAudit(workspaceRoot);
            if (waiting.Count == 0)
                return;
            DropAnsweredReviewLines(waiting);
            CountAppliedShareMoves(workspaceRoot, waiting);
            if (BeforeShareMoveAuditAppendForTests != null)
                BeforeShareMoveAuditAppendForTests(systemId);
            string directory = SupportDirectory(Root(systemId), "Audit Logs"),
                first = CommitJobAuditFirstFile(DateTime.UtcNow, waiting.Select(line => line.AtUtc).ToArray());
            var ids = new HashSet<string>(waiting.Select(line => line.Id), StringComparer.Ordinal);
            // Only this local copy knows these identifiers and RootLock is held, so nothing adds one between this read
            // and the append.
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
            string[] missing = waiting
                .Where(line => ids.Contains(line.Id))
                .Select(line => line.Line + ShareMoveAuditMarker + line.Id)
                .ToArray();
            for (int start = 0; start < missing.Length; start += ShareMoveAuditBatch)
                AppendAuditBatch(systemId, missing.Skip(start).Take(ShareMoveAuditBatch).ToArray());
            if (AfterShareMoveAuditAppendForTests != null)
                AfterShareMoveAuditAppendForTests(systemId);
            // A file that cannot be deleted now is found to be in the log, and deleted, by the next Commit.
            TryDelete(ShareMoveAuditPath(workspaceRoot));
        }
    }

    // The identifier at the end of a file move line, or "" for any other action.
    private static string ShareMoveAuditId(string action)
    {
        int marker = action.LastIndexOf(ShareMoveAuditMarker, StringComparison.Ordinal);
        return marker < 0 ? "" : action.Substring(marker + ShareMoveAuditMarker.Length);
    }

    // For a Commit whose records are already written: lines that cannot be appended never fail it. Returns the warning,
    // or null.
    private string TryAppendWaitingShareMoveAudit(string systemId)
    {
        try
        {
            AppendWaitingShareMoveAudit(systemId);
            return null;
        }
        catch (Exception error)
        {
            return "File move audit lines were not confirmed in the audit log; the next Commit tries again: "
                + CleanLine(error.Message, 240);
        }
    }

    // recorded: a record names source, so the records keep it. When none does they keep neither path, and no compliance
    // status changes.
    private static string ShareMoveReviewLine(
        string source,
        string destination,
        string action,
        string reason,
        bool recorded
    )
    {
        return "COMMIT FILE MOVE REVIEW: "
            + source
            + " → "
            + destination
            + " ("
            + action
            + ") not moved: "
            + PathLengthAdvice.Replace(reason, "$1")
            + (
                !recorded
                    ? ""
                    : "; records keep "
                        + source
                        // Only when a record is put back to the old filename.
                        + (
                            action != "archive" && !SamePath(Path.GetFileName(source), Path.GetFileName(destination))
                                ? " and its filename, so compliance status may change"
                                : ""
                        )
            );
    }

    // Kept for each move until the append: when the system is opened again first, or the next Commit applies only some of
    // them again, each still counts once. A move that a stopped Commit did, whose file is not at its new name any more
    // (ShareMoveItem.Changed), is not counted: it has a line of its own, which says what is there now.
    private static void AuditAppliedShareMoves(ShareMovePlan plan)
    {
        foreach (ShareMoveItem item in plan.Moves.Where(item => item.Changed == null))
            plan.AuditLines.Add(
                NewShareMoveAuditLine(
                    ShareMoveAppliedKey + item.MoveId,
                    item.Uploaded ? ShareMoveRestoredLine : ShareMoveAppliedLine
                )
            );
        foreach (ShareMoveItem item in plan.Moves.Where(item => item.Changed != null))
        {
            // A Commit that stopped between its lines and the map kept a line for it already.
            plan.Settled.Add(ShareMoveAppliedKey + item.MoveId);
            plan.Audit(
                "move:" + item.Source,
                ShareMoveDoneLine
                    + item.Source
                    + " → "
                    + item.Destination
                    + " ("
                    + item.Action
                    + "): a Commit that stopped had moved the file there; "
                    + item.Changed,
                item.MoveId
            );
        }
    }

    // Replaces them by one line with their number. It is kept before it is appended, so its identifier stays the same.
    private void CountAppliedShareMoves(string workspaceRoot, List<ShareMoveAuditLine> waiting)
    {
        int restored = waiting.Count(line => line.Line == ShareMoveRestoredLine),
            applied = waiting.RemoveAll(line => line.Key.StartsWith(ShareMoveAppliedKey, StringComparison.Ordinal));
        if (applied == 0)
            return;
        waiting.Add(
            NewShareMoveAuditLine(
                "moves-applied:" + Guid.NewGuid().ToString("N"),
                "COMMIT FILE MOVES APPLIED: "
                    + AuditCount(applied)
                    + " ("
                    + AuditCount(restored)
                    + " restored from the local copy)"
            )
        );
        WriteShareMoveAudit(workspaceRoot, waiting);
    }
}
