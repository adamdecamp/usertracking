using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What the operator and the shared audit log are told about the audit lines that wait on this computer
// (PortableWaitingAudit.cs): the Audit Log window, the shutdown line, and the entry of a reset. All of them count the
// lines the next Commit would write (LinesForCommit).
internal sealed partial class PortableStorage
{
    private const int WaitingAuditShown = 200;
    private const string ShutdownAuditPrefix = "FULL ACCESS APPLICATION SHUTDOWN: ";

    // How the page starts every part but the first of an entry it had to split (app/application/audit-entry.ts).
    private const string AuditContinuationPrefix = "(continued) ";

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

    // stored as Commit would write it, oldest first: one line for all applied moves, and none for a review whose retry
    // has a line of its own.
    private static List<ShareMoveAuditLine> LinesForCommit(IEnumerable<ShareMoveAuditLine> stored)
    {
        List<ShareMoveAuditLine> lines = stored.ToList();
        DropAnsweredReviewLines(lines);
        CombineAppliedShareMoves(lines);
        return lines.OrderBy(line => line.AtUtc, StringComparer.Ordinal).ToList();
    }

    private List<ShareMoveAuditLine> WaitingAuditLines(string systemId)
    {
        lock (RootLock(systemId))
            return WaitingAuditFileExists(systemId)
                ? LinesForCommit(ReadShareMoveAudit(LocalWorkspaceRoot(systemId)))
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

    private static bool IsShutdownEntry(string action)
    {
        return action.StartsWith(ShutdownAuditPrefix, StringComparison.Ordinal);
    }

    // actions with the number of lines that wait at the end of the shutdown line, the only sign of them in the system
    // folder. The page sends a long line in parts, so the number goes to the last part, or into an entry of its own when
    // there is no room: no text is cut for it.
    private string[] WithWaitingAuditCount(string systemId, string[] actions)
    {
        if (!actions.Any(IsShutdownEntry))
            return actions;
        int count;
        try
        {
            count = WaitingAuditLines(systemId).Count;
        }
        catch (Exception)
        {
            return actions;
        }
        if (count == 0)
            return actions;
        string note =
            (count == 1 ? "1 audit line waits" : AuditCount(count) + " audit lines wait")
            + " for Commit on this computer";
        var noted = new List<string>();
        bool shutdown = false;
        for (int index = 0; index < actions.Length; index++)
        {
            string action = actions[index];
            shutdown |= IsShutdownEntry(action);
            if (
                !shutdown
                || index + 1 < actions.Length
                    && actions[index + 1].StartsWith(AuditContinuationPrefix, StringComparison.Ordinal)
            )
            {
                noted.Add(action);
                continue;
            }
            string last = CleanLine(action, Int32.MaxValue);
            if (last.Length + 2 + note.Length <= 500)
                noted.Add(last + "; " + note);
            else
            {
                noted.Add(action);
                noted.Add(ShutdownAuditPrefix + note);
            }
            shutdown = false;
        }
        return noted.ToArray();
    }
}
