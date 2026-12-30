using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

// When the audit lines left by an earlier run must keep waiting, one condition at a time, and what a reset says when the
// file of the waiting lines is damaged (PortableWaitingAudit.cs). All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunWaitingAuditCases(string parent)
    {
        RunWaitingAuditLeftConditions(parent);
        RunWaitingAuditLeftFileMove(parent);
        RunWaitingAuditLeftWhileLocked(parent);
        RunWaitingAuditLeftRemapped(parent);
        RunWaitingAuditResetDamaged(parent);
    }

    // A committed system with one line left by an earlier run, whose start-up checks have passed in this one.
    private static MoveFixture NewLeftFixture(string parent, string name)
    {
        MoveFixture fixture = NewWaitingFixture(parent, name);
        LeaveLine(fixture, parent);
        return fixture;
    }

    private static void LeaveLine(MoveFixture fixture, string parent)
    {
        Keep(fixture, "EDIT SYSTEM: left");
        RestartLauncher(fixture, parent);
        fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
        Assert(fixture.Storage.StartChecksPassed(fixture.SystemId), "The start-up checks have passed.");
    }

    private static void AppendLeft(MoveFixture fixture, string root)
    {
        InvokePrivate(fixture.Storage, "AppendLeftWorkAudit", fixture.SystemId, root, DateTime.UtcNow);
    }

    // Each condition alone holds the line back; with none of them the same call writes it.
    private static void RunWaitingAuditLeftConditions(string parent)
    {
        MoveFixture fixture = NewLeftFixture(parent, "wait-left-alone");
        using (fixture.Storage)
        {
            string root = MappedRoot(fixture.Storage, fixture.SystemId),
                workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId);
            Action<string, Action, Action> holds = (what, begin, end) =>
            {
                begin();
                AppendLeft(fixture, root);
                int written = Logged(fixture, "EDIT SYSTEM: left");
                end();
                Assert(written == 0, "The line waits while " + what + ".");
            };
            Action<string, string> file = (what, path) =>
                holds(
                    what,
                    () =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllText(path, "synthetic");
                    },
                    () => File.Delete(path)
                );
            Action<string, string, object, object> state = (what, field, value, before) =>
                holds(
                    what,
                    () => ChangeLocalState(fixture, field, value),
                    () => ChangeLocalState(fixture, field, before)
                );
            file(
                "a stopped Commit has its journal",
                (string)InvokePrivate(fixture.Storage, "LocalWorkspacePublicationPath", workspace)
            );
            file("a background Commit has its job file", fixture.Storage.CommitJobPath(fixture.SystemId));
            file(
                "a report waits for Commit",
                Path.Combine((string)InvokePrivate(fixture.Storage, "LocalReportsDirectory", workspace), "Sample.pdf")
            );
            state("the records are not committed", "Dirty", true, false);
            state("a file move waits", "PendingMoveCount", 1, 0);
            state("the number of file moves is not known", "PendingMoveCount", -1, 0);
            state("a Document waits", "PendingEvidenceCount", 1, 0);
            state("the number of Documents is not known", "PendingEvidenceCount", -1, 0);
            ChangeLocalState(fixture, "MoveReviewCount", 1);
            AppendLeft(fixture, root);
            Assert(
                Logged(fixture, "EDIT SYSTEM: left") == 1 && !File.Exists(MoveAuditFile(fixture)),
                "When nothing waits for Commit the line is written, also with a move left for review."
            );
        }
    }

    // A queued file move with committed records: the line about it goes with its Commit.
    private static void RunWaitingAuditLeftFileMove(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-left-move");
        try
        {
            Dictionary<string, object> document = CommitDocument(fixture, "One");
            fixture.Storage.ArchiveEvidence(fixture.SystemId, (string)document["path"]);
            LeaveLine(fixture, parent);
            object state = InvokePrivate(
                fixture.Storage,
                "ReadLocalWorkspaceState",
                fixture.Storage.LocalWorkspacePath(fixture.SystemId)
            );
            AppendLeft(fixture, MappedRoot(fixture.Storage, fixture.SystemId));
            Assert(
                Equals(state.GetType().GetField("Dirty").GetValue(state), false)
                    && Equals(state.GetType().GetField("PendingMoveCount").GetValue(state), 1)
                    && Logged(fixture, "EDIT SYSTEM: left") == 0
                    && WaitingCount(fixture) == 1,
                "With a queued file move and nothing else the line waits."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Full Access is released, or another folder mapped, while the write waits for its turn: nothing is written.
    private static void RunWaitingAuditLeftWhileLocked(string parent)
    {
        MoveFixture other = NewWaitingFixture(parent, "wait-left-turn-other");
        other.Storage.Dispose();
        foreach (bool remap in new[] { false, true })
        {
            MoveFixture fixture = NewLeftFixture(parent, "wait-left-turn-" + (remap ? "mapped" : "released"));
            using (fixture.Storage)
            {
                string root = MappedRoot(fixture.Storage, fixture.SystemId),
                    kept = MoveAuditFile(fixture);
                var write = new Thread(() => AppendLeft(fixture, root)) { IsBackground = true };
                lock (InvokePrivate(fixture.Storage, "RootLock", fixture.SystemId))
                {
                    write.Start();
                    WaitFor(
                        () => (write.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        "the write to wait for its turn"
                    );
                    if (remap)
                        fixture.Storage.MapReadOnly(fixture.SystemId, other.Shared);
                    else
                        fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                }
                Assert(write.Join(60000), "The write ends.");
                Assert(
                    LoggedEntries(fixture.Shared, "EDIT SYSTEM: left").Length == 0
                        && LoggedEntries(other.Shared, "EDIT SYSTEM: left").Length == 0
                        && File.Exists(kept),
                    "Nothing is written after " + (remap ? "another folder was mapped." : "Full Access was released.")
                );
            }
        }
    }

    // Another folder is mapped after the last check and before the append: the line goes to neither log and stays with
    // the local copy it belongs to.
    private static void RunWaitingAuditLeftRemapped(string parent)
    {
        MoveFixture other = NewWaitingFixture(parent, "wait-left-map-other");
        other.Storage.Dispose();
        MoveFixture fixture = NewLeftFixture(parent, "wait-left-map");
        using (fixture.Storage)
        {
            string root = MappedRoot(fixture.Storage, fixture.SystemId),
                kept = MoveAuditFile(fixture);
            bool mapped = false;
            PortableStorage.BeforeShareMoveAuditAppendForTests = id =>
            {
                var map = new Thread(() => fixture.Storage.MapReadOnly(fixture.SystemId, other.Shared));
                map.Start();
                mapped = map.Join(60000);
            };
            try
            {
                AppendLeft(fixture, root);
            }
            finally
            {
                PortableStorage.BeforeShareMoveAuditAppendForTests = null;
            }
            Assert(
                mapped
                    && LoggedEntries(fixture.Shared, "EDIT SYSTEM: left").Length == 0
                    && LoggedEntries(other.Shared, "EDIT SYSTEM: left").Length == 0
                    && File.Exists(kept),
                "The lines of one folder never go to the log of another, and they keep waiting."
            );
        }
    }

    // The reset takes the damaged file away, so the log names it first, and no file move line is claimed.
    private static void RunWaitingAuditResetDamaged(string parent)
    {
        MoveFixture fixture = WaitingResetFixture(parent, "wait-reset-damaged");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: one", "EDIT SYSTEM: two");
            File.WriteAllText(MoveAuditFile(fixture), "damaged");
            ResetLocalCopy(fixture);
            string[] actions = AuditActions(fixture);
            int notice = Array.FindIndex(actions, action => action.StartsWith("WAITING AUDIT LINES: ")),
                started = Array.FindIndex(actions, action => action.StartsWith("LEGACY WORKSPACE RECOVERY STARTED: "));
            Assert(
                notice >= 0
                    && notice == started - 1
                    && actions[notice]
                        .Contains("could not be read; the file was set aside as workspace-move-audit.corrupt-")
                    && actions[started].EndsWith("shared evidence unchanged", StringComparison.Ordinal)
                    && actions.Count(action => action.StartsWith("WAITING AUDIT LINES: ")) == 1
                    && WaitingCount(fixture) == 0,
                "The log says that waiting lines were lost before the reset starts: " + String.Join("|", actions)
            );
            AssertCommitAuditChain(fixture.Storage, fixture.SystemId, "after a reset with a damaged file");
        }
    }
}
