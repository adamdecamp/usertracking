using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

// The audit lines of Commit's file moves (design section 4): one line for each move cancelled or left for review and
// for each old copy left on the system folder. A line is kept in a protected file in the local copy before the local
// evidence map write that makes its outcome final, and stays there until a Commit result carries it. A Commit that
// stops after that map write, or a review made at rebase, therefore still reaches the audit log with the next Commit.
// Each line has a key (the move, or the old copy it describes), so a re-run that reaches the same outcome replaces its
// line instead of adding a second one. The foreground Commit clears the lines it returns; the background job clears
// them once its saved S3 result holds them (PortableCommitJobWorker.cs).
internal sealed partial class PortableStorage
{
    private const string ShareMoveAuditFilename = "workspace-move-audit.json";
    private const int ShareMoveAuditLimit = 5000;
    private static readonly string[] ShareMoveAuditKinds = { "cancel", "review", "old-copy", "retire-pending" };

    private sealed class ShareMoveAuditLine
    {
        public string Key;
        public string Kind;
        public string Line;
    }

    private static string ShareMoveAuditPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, ShareMoveAuditFilename);
    }

    private static bool ShareMoveAuditWaiting(string workspaceRoot)
    {
        return File.Exists(ShareMoveAuditPath(workspaceRoot));
    }

    private List<ShareMoveAuditLine> ReadShareMoveAudit(string workspaceRoot)
    {
        var lines = new List<ShareMoveAuditLine>();
        string path = ShareMoveAuditPath(workspaceRoot);
        if (!File.Exists(path))
            return lines;
        Dictionary<string, object> stored = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-move-audit", 8L * 1024 * 1024))
        );
        foreach (object value in ObjectArray(stored["lines"]))
        {
            Dictionary<string, object> item = ObjectDictionary(value);
            var line = new ShareMoveAuditLine
            {
                Key = MapField(item, "key"),
                Kind = MapField(item, "kind"),
                Line = MapField(item, "line"),
            };
            if (
                String.IsNullOrEmpty(line.Key)
                || line.Key.Length > 2000
                || !ShareMoveAuditKinds.Contains(line.Kind, StringComparer.Ordinal)
                || String.IsNullOrEmpty(line.Line)
                || line.Line.Length > 500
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
                                        { "kind", line.Kind },
                                        { "line", line.Line },
                                    }
                            )
                            .ToArray()
                    },
                }
            )
        );
    }

    // Keeps this run's lines before the map write that makes their outcome final. A line with the same key is
    // replaced, and a line for a move this run applies or an old copy it removed is dropped (an earlier run's outcome
    // that did not last).
    private void RecordShareMoveAudit(string workspaceRoot, ShareMovePlan plan)
    {
        var settled = new HashSet<string>(plan.Moves.Select(item => "move:" + item.MoveId), StringComparer.Ordinal);
        settled.UnionWith(plan.Settled);
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
        if (plan.AuditLines.Count == 0 && !stored.Any(line => settled.Contains(line.Key)))
            return;
        var added = new HashSet<string>(plan.AuditLines.Select(line => line.Key), StringComparer.Ordinal);
        stored.RemoveAll(line => added.Contains(line.Key) || settled.Contains(line.Key));
        stored.AddRange(plan.AuditLines);
        WriteShareMoveAudit(workspaceRoot, stored.Skip(Math.Max(0, stored.Count - ShareMoveAuditLimit)).ToList());
    }

    // Best effort: a line that stays is written again with the next Commit.
    internal void ClearShareMoveAudit(string systemId, IEnumerable<string> keys)
    {
        var done = new HashSet<string>(keys ?? new string[0], StringComparer.Ordinal);
        if (done.Count == 0)
            return;
        lock (RootLock(systemId))
        {
            string workspaceRoot = LocalWorkspaceRoot(systemId);
            try
            {
                List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
                if (stored.RemoveAll(line => done.Contains(line.Key)) > 0)
                    WriteShareMoveAudit(workspaceRoot, stored);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
        }
    }

    // The keys of the lines a Commit result carries, for the background job to clear after it saved them.
    private static string[] ShareMoveAuditKeys(Dictionary<string, object> result)
    {
        if (!result.ContainsKey("moves") || result["moves"] == null)
            return new string[0];
        Dictionary<string, object> moves = ObjectDictionary(result["moves"]);
        return moves.ContainsKey("auditKeys")
            ? ObjectArray(moves["auditKeys"])
                .Select(key => Convert.ToString(key, CultureInfo.InvariantCulture))
                .ToArray()
            : new string[0];
    }

    private static string ShareMoveReviewLine(string source, string destination, string action, string reason)
    {
        return "COMMIT FILE MOVE REVIEW: "
            + source
            + " → "
            + destination
            + " ("
            + action
            + ") not moved: "
            + reason
            + "; records keep "
            + source;
    }

    private static bool ShareMoveResultNeeded(ShareMovePlan plan, string workspaceRoot)
    {
        return plan != null
            && (plan.Active || plan.Retired > 0 || plan.AuditLines.Count > 0 || ShareMoveAuditWaiting(workspaceRoot));
    }

    // The result's moves summary. The lines are every waiting line, this Commit's and any an earlier Commit could not
    // return, so the counts for review and old copies follow them. At most CommitJobWarningLimit lines are returned
    // (the last one then says how many were left out), the same bound the background job keeps, so both Commits write
    // the same lines. clear: the foreground Commit, whose result is returned now.
    private Dictionary<string, object> ShareMoveResult(ShareMovePlan plan, string systemId, bool clear)
    {
        List<ShareMoveAuditLine> waiting = ReadShareMoveAudit(LocalWorkspaceRoot(systemId));
        List<string> lines = waiting.Select(line => line.Line).ToList();
        if (lines.Count > CommitJobWarningLimit)
        {
            int omitted = lines.Count - (CommitJobWarningLimit - 1);
            lines = lines.Take(CommitJobWarningLimit - 1).ToList();
            lines.Add("COMMIT FILE MOVE LINES: " + AuditCount(omitted) + " more file move lines not shown");
        }
        string[] keys = waiting.Select(line => line.Key).ToArray();
        int retirePending = waiting.Count(line => line.Kind == "retire-pending");
        var result = new Dictionary<string, object>
        {
            { "applied", plan.Moves.Count },
            { "healed", plan.Moves.Count(item => item.Mode == "upload-local") },
            { "reviewed", waiting.Count(line => line.Kind == "review") },
            { "retired", plan.Retired },
            { "retirePending", retirePending },
            { "oldCopies", waiting.Count(line => line.Kind == "old-copy") + retirePending },
            { "auditLines", lines.ToArray() },
            { "auditKeys", keys },
        };
        if (clear)
            ClearShareMoveAudit(systemId, keys);
        return result;
    }

    // The COMMIT line's moves part, the same text the page adds (app/application/move-review.ts).
    internal static string ShareMoveAuditSuffix(int applied, int healed, int reviewed, int oldCopies)
    {
        if (applied == 0 && healed == 0 && reviewed == 0 && oldCopies == 0)
            return "";
        return "; file moves: "
            + AuditCount(applied)
            + " applied, "
            + AuditCount(healed)
            + " restored from the local copy, "
            + AuditCount(reviewed)
            + " left for review, "
            + AuditCount(oldCopies)
            + " old copies left in place";
    }
}
