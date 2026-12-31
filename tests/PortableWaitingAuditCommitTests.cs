using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// What becomes of the audit lines that wait on this computer (PortableWaitingAudit.cs): Commit in the foreground and as
// a background job writes them before the records and once, also after a stop; a later start writes those that a Commit
// left; a restore or reset writes them before it replaces anything. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunWaitingAuditCommit(string parent)
    {
        RunWaitingAuditBeforeRecords(parent, false);
        RunWaitingAuditBeforeRecords(parent, true);
        foreach (bool job in new[] { false, true })
        foreach (
            string stage in new[]
            {
                "publication-evidence-verified",
                "manifest-write-before-checksum",
                "manifest-write",
                "publication-manifest-committed",
            }
        )
            RunWaitingAuditStopped(parent, stage, job);
        RunWaitingAuditNotForgotten(parent);
        RunWaitingAuditBusyLog(parent);
        RunWaitingAuditBusyLogJob(parent);
        RunWaitingAuditLeftQuick(parent);
        RunWaitingAuditLeftComplete(parent);
        RunWaitingAuditLeftDirty(parent);
        RunWaitingAuditRestore(parent);
        RunWaitingAuditRestoreStops(parent);
        RunWaitingAuditReset(parent);
    }

    private static PortableStorage.CommitJobRunResult RunJob(MoveFixture fixture, int hours)
    {
        return fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(hours)));
    }

    // A line about a file move, which no Commit replaces or drops.
    private static void AddMoveLine(MoveFixture fixture, string text, string key = null)
    {
        List<Dictionary<string, object>> stored = File.Exists(MoveAuditFile(fixture))
            ? ((object[])Decode(WaitingFileText(fixture))["lines"]).Cast<Dictionary<string, object>>().ToList()
            : new List<Dictionary<string, object>>();
        stored.Add(
            WaitingLine(
                key ?? "old-copy:" + text,
                DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                text,
                null
            )
        );
        WriteWaitingFile(fixture, WaitingFile(stored));
    }

    // When the records file is written the lines of work are in the log and those of file moves are not. The end of the
    // Commit writes the rest, and the job its COMMIT line.
    private static void RunWaitingAuditBeforeRecords(string parent, bool job)
    {
        MoveFixture fixture = NewWaitingFixture(parent, job ? "wait-first-job" : "wait-first");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: one", "EDIT SYSTEM: two");
            AddMoveLine(fixture, "COMMIT FILE MOVE OLD COPY: one");
            string atCopy = null,
                atRecords = null;
            Func<string> logged = () =>
                Logged(fixture, "EDIT SYSTEM: ") + "," + Logged(fixture, "COMMIT FILE MOVE OLD COPY: one");
            Dictionary<string, object> result = null;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "publication-evidence-verified")
                    atCopy = logged();
                if (stage == "manifest-write-before-checksum")
                    atRecords = logged();
            };
            try
            {
                if (job)
                {
                    HandToJob(fixture);
                    PortableStorage.CommitJobRunResult run = RunJob(fixture, 0);
                    Assert(run.Outcome == PortableStorage.CommitJobRunOutcome.Completed, "The job completes.");
                }
                else
                    result = Publish(fixture);
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
            }
            Assert(
                atCopy == "0,0" && atRecords == "2,0" && logged() == "2,1" && !File.Exists(MoveAuditFile(fixture)),
                (job ? "Job: " : "Foreground: ")
                    + "the lines of work come just before the records. "
                    + atCopy
                    + " "
                    + atRecords
                    + " "
                    + logged()
            );
            if (job)
            {
                string[] actions = AuditActions(fixture);
                Assert(
                    Array.FindIndex(actions, action => action.StartsWith("COMMIT LOCAL WORKSPACE: "))
                        > Array.FindLastIndex(actions, action => action.StartsWith("EDIT SYSTEM: ")),
                    "The job's COMMIT line follows the work it committed."
                );
                return;
            }
            Assert((string)result["waitingAudit"] == "written", "Commit says that the lines were written.");
            Assert(!Publish(fixture).ContainsKey("waitingAudit"), "A Commit with no line to write says nothing.");
        }
    }

    // A Commit that stops at a stage, then the launcher starts again and the Commit runs again: each line once.
    private static void RunWaitingAuditStopped(string parent, string stage, bool job)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-stop-" + (job ? "job-" : "") + stage);
        try
        {
            Keep(fixture, "EDIT SYSTEM: one", "EDIT SYSTEM: two");
            AddMoveLine(fixture, "COMMIT FILE MOVE OLD COPY: one");
            if (job)
                HandToJob(fixture);
            PortableStorage.FailAfterStageForTests = stage;
            bool stopped;
            try
            {
                stopped = job
                    ? RunJob(fixture, 0).Outcome != PortableStorage.CommitJobRunOutcome.Completed
                    : CommitFailure(fixture) != null;
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            int before = Logged(fixture, "EDIT SYSTEM: ");
            Assert(
                stopped && before == (stage == "publication-evidence-verified" ? 0 : 2),
                stage + ": the Commit stopped with " + before + " lines written."
            );
            if (job)
            {
                PortableStorage.CommitJobRunResult run = RunJob(fixture, 1);
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                    stage + ": the resumed job completes: " + run.Outcome + " " + run.Message
                );
            }
            else
            {
                RestartLauncher(fixture, parent);
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                Publish(fixture);
            }
            Assert(
                Logged(fixture, "EDIT SYSTEM: one") == 1
                    && Logged(fixture, "EDIT SYSTEM: two") == 1
                    && Logged(fixture, "COMMIT FILE MOVE OLD COPY: one") == 1
                    && !File.Exists(MoveAuditFile(fixture)),
                (job ? "Job, " : "Foreground, ") + stage + ": each line is written once."
            );
            AssertCommitAuditChain(fixture.Storage, fixture.SystemId, "after a stop at " + stage);
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The launcher stopped after the lines were in the log and before the file forgot them.
    private static void RunWaitingAuditNotForgotten(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-not-forgotten");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: one", "EDIT SYSTEM: two");
            byte[] kept = File.ReadAllBytes(MoveAuditFile(fixture));
            Publish(fixture);
            File.WriteAllBytes(MoveAuditFile(fixture), kept);
            Keep(fixture, "EDIT SYSTEM: three");
            fixture.Revision--;
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                Equals(result["noChanges"], true)
                    && (string)result["waitingAudit"] == "written"
                    && Logged(fixture, "EDIT SYSTEM: ") == 3
                    && Logged(fixture, "EDIT SYSTEM: three") == 1
                    && !File.Exists(MoveAuditFile(fixture)),
                "Lines the log has are not written again, also when nothing else changed: "
                    + Logged(fixture, "EDIT SYSTEM: ")
            );
        }
    }

    // A log that cannot be written never fails the Commit: not before the records, and not at the end.
    private static void RunWaitingAuditBusyLog(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-busy");
        using (fixture.Storage)
        {
            Func<int, Dictionary<string, object>> publish = failures =>
            {
                PortableStorage.BeforeShareMoveAuditAppendForTests = id =>
                {
                    if (failures-- > 0)
                        throw new IOException("The audit log is busy.");
                };
                try
                {
                    return Publish(fixture);
                }
                finally
                {
                    PortableStorage.BeforeShareMoveAuditAppendForTests = null;
                }
            };
            Keep(fixture, "EDIT SYSTEM: one");
            Dictionary<string, object> once = publish(1);
            Assert(
                (string)once["waitingAudit"] == "written"
                    && Logged(fixture, "EDIT SYSTEM: one") == 1
                    && Strings(once["completionErrors"]).Length == 0,
                "A log that was busy before the records gets the lines at the end."
            );
            Keep(fixture, "EDIT SYSTEM: two");
            Dictionary<string, object> twice = publish(2);
            Assert(
                (string)twice["waitingAudit"] == "waiting"
                    && Equals(twice["sharedPublished"], true)
                    && Logged(fixture, "EDIT SYSTEM: two") == 0
                    && WaitingCount(fixture) == 1
                    && Strings(twice["completionErrors"])
                        .Any(error =>
                            error.Contains("Some audit lines were not confirmed")
                            && error.Contains("The audit log is busy.")
                        ),
                "A log that stays busy leaves the lines waiting, and the Commit succeeds and says so."
            );
            fixture.Revision--;
            Assert(
                (string)Publish(fixture)["waitingAudit"] == "written" && Logged(fixture, "EDIT SYSTEM: two") == 1,
                "The next Commit writes them, also when nothing else changed."
            );
        }
    }

    // The background job does not end while a line is not in the log: it stops and writes it when it goes on.
    private static void RunWaitingAuditBusyLogJob(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-busy-job");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: one");
            HandToJob(fixture);
            PortableStorage.CommitJobRunResult first;
            PortableStorage.BeforeShareMoveAuditAppendForTests = id =>
            {
                throw new IOException("The audit log is busy.");
            };
            try
            {
                first = RunJob(fixture, 0);
            }
            finally
            {
                PortableStorage.BeforeShareMoveAuditAppendForTests = null;
            }
            int before = Logged(fixture, "EDIT SYSTEM: one");
            PortableStorage.CommitJobRunResult second = RunJob(fixture, 1);
            Assert(
                first.Outcome != PortableStorage.CommitJobRunOutcome.Completed
                    && before == 0
                    && second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && Logged(fixture, "EDIT SYSTEM: one") == 1
                    && !File.Exists(MoveAuditFile(fixture)),
                "The job goes on until the line is in the log, once: " + first.Outcome + " " + second.Outcome
            );
        }
    }

    // Lines left by an earlier run do not make a fast start slow and nothing is written before its checks have passed.
    // Then they are written, and a line kept since the start is not.
    private static void RunWaitingAuditLeftQuick(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "wait-left-quick");
        try
        {
            Keep(fixture, "EDIT SYSTEM: left");
            RestartForQuick(fixture, parent);
            string system = SystemFolderSnapshot(fixture.Shared);
            Assert(Deferred(QuickStart(fixture)), "The start is still a fast one.");
            Assert(SystemFolderSnapshot(fixture.Shared) == system, "The fast start writes nothing for the lines.");
            Keep(fixture, "EDIT SYSTEM: since the start");
            bool? ended = null;
            PortableStorage.BeforeShareMoveAuditAppendForTests = id =>
                ended = StartChecksField(fixture, "Active") == null;
            try
            {
                BeginChecks(fixture);
                WaitForChecks(fixture);
                WaitFor(() => LoggedSoFar(fixture, "EDIT SYSTEM: left") == 1, "the line that was left");
            }
            finally
            {
                PortableStorage.BeforeShareMoveAuditAppendForTests = null;
            }
            Assert(ended == true, "The check run has ended before the lines are written, so no Commit waits for them.");
            Assert(
                fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && Logged(fixture, "EDIT SYSTEM: since") == 0
                    && WaitingCount(fixture) == 1,
                "The left line is written after the checks have passed; the new one waits for Commit."
            );
            Publish(fixture);
            Assert(
                Logged(fixture, "EDIT SYSTEM: left") == 1 && Logged(fixture, "EDIT SYSTEM: since") == 1,
                "Commit writes the new line and does not repeat the left one."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A start that makes the complete check at once has no background run; the lines go out all the same.
    private static void RunWaitingAuditLeftComplete(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-left-complete");
        try
        {
            Keep(fixture, "EDIT SYSTEM: left");
            RestartForBackground(fixture, parent);
            InvokePrivate(
                fixture.Storage,
                "AppendLeftWorkAudit",
                fixture.SystemId,
                MappedRoot(fixture.Storage, fixture.SystemId),
                DateTime.UtcNow
            );
            Assert(Logged(fixture, "EDIT SYSTEM: left") == 0, "Nothing is written while the checks have not passed.");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            WaitFor(() => LoggedSoFar(fixture, "EDIT SYSTEM: left") == 1, "the line that was left");
            WaitFor(() => !File.Exists(MoveAuditFile(fixture)), "the waiting line to be forgotten");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // With uncommitted records the lines are about work that is not in the system folder yet, so they wait.
    private static void RunWaitingAuditLeftDirty(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-left-dirty");
        try
        {
            Action append = () =>
                InvokePrivate(
                    fixture.Storage,
                    "AppendLeftWorkAudit",
                    fixture.SystemId,
                    MappedRoot(fixture.Storage, fixture.SystemId),
                    DateTime.UtcNow
                );
            Keep(fixture, "EDIT SYSTEM: left");
            fixture.Revision++;
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            RestartLauncher(fixture, parent);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            append();
            Assert(
                fixture.Storage.StartChecksPassed(fixture.SystemId) && Logged(fixture, "EDIT SYSTEM: left") == 0,
                "Lines of uncommitted work wait for its Commit."
            );
            PortableStorage.FailAfterStageForTests = "publication-evidence-verified";
            try
            {
                CommitFailure(fixture);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            append();
            Assert(Logged(fixture, "EDIT SYSTEM: left") == 0, "Lines of a stopped Commit wait for the next one.");
            Publish(fixture);
            Assert(Logged(fixture, "EDIT SYSTEM: left") == 1, "Commit writes them.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A mapped system with a backup, Full Access and one uncommitted change, as a fixture of the waiting lines.
    private static MoveFixture WaitingRepairFixture(string parent, string id)
    {
        var fixture = new MoveFixture { SystemId = id };
        fixture.Storage = RepairStorage(parent, id, out fixture.Shared);
        Assert(fixture.Storage.MapForFullSession(id, fixture.Shared, id + "-session"), "Full Access is taken.");
        fixture.Storage.VerifyLatest(id, "system-1");
        RepairLocalChange(fixture.Storage, id, RepairSecond, "local-change@example.mil");
        return fixture;
    }

    // The entries from the heading to the entry that something started, without the identifiers.
    private static string StartedBatch(MoveFixture fixture, string started)
    {
        string[] actions = AuditActions(fixture);
        int end = Array.FindLastIndex(actions, action => action.StartsWith(started, StringComparison.Ordinal)),
            start = Array.FindLastIndex(actions, action => action.StartsWith("AUDIT LINES WAITING FOR COMMIT: "));
        return start < 0 || start > end
            ? "no heading"
            : String.Join(
                "|",
                actions.Skip(start).Take(end - start).Select(action => action.Split(new[] { " (done " }, 2, 0)[0])
            );
    }

    // A restore that replaces the uncommitted work writes its lines first. When the log cannot be written it replaces
    // nothing, and the lines wait.
    private static void RunWaitingAuditRestore(string parent)
    {
        MoveFixture fixture = WaitingRepairFixture(parent, "wait-restore");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: one", "EDIT SYSTEM: two");
            AddMoveLine(fixture, "COMMIT FILE MOVE OLD COPY: one");
            string backup = RepairBackups(fixture.Storage, fixture.SystemId).Last(),
                catalog = File.ReadAllText(GateCatalog(fixture.Shared)),
                refusal;
            string newest = AuditHistoryFiles(AuditDirectory(fixture)).Last();
            using (new FileStream(newest, FileMode.Open, FileAccess.Read, FileShare.None))
                refusal = RefusalMessage(() => fixture.Storage.Restore(fixture.SystemId, "system-1", backup));
            Assert(
                refusal != null
                    && File.ReadAllText(GateCatalog(fixture.Shared)) == catalog
                    && fixture.Storage.ReadWorkingManifest(fixture.SystemId).Contains("local-change@example.mil")
                    && WaitingCount(fixture) == 3
                    && Logged(fixture, "EDIT SYSTEM: ") == 0,
                "With a log that cannot be written nothing is replaced and the lines wait: " + refusal
            );
            fixture.Storage.Restore(fixture.SystemId, "system-1", backup);
            Assert(
                StartedBatch(fixture, "RESTORE STARTED: ")
                    == "AUDIT LINES WAITING FOR COMMIT: the next 2 lines waited on this computer and were not confirmed as committed when a restore started|EDIT SYSTEM: one|EDIT SYSTEM: two"
                    && Logged(fixture, "COMMIT FILE MOVE OLD COPY: one") == 0
                    && (!File.Exists(MoveAuditFile(fixture)) || !WaitingFileText(fixture).Contains("EDIT SYSTEM")),
                "A restore writes the waiting work under its heading, then says that it started: "
                    + StartedBatch(fixture, "RESTORE STARTED: ")
            );
            AssertCommitAuditChain(fixture.Storage, fixture.SystemId, "after a restore with waiting lines");
        }
    }

    // A restore that stops after it wrote the lines: the next Commit does not write them again. Without a waiting line
    // the restore writes no heading.
    private static void RunWaitingAuditRestoreStops(string parent)
    {
        foreach (bool waiting in new[] { true, false })
        {
            MoveFixture fixture = WaitingRepairFixture(parent, "wait-restore-stop-" + (waiting ? "one" : "none"));
            using (fixture.Storage)
            {
                byte[] kept = null;
                if (waiting)
                {
                    Keep(fixture, "EDIT SYSTEM: one");
                    kept = File.ReadAllBytes(MoveAuditFile(fixture));
                }
                PortableStorage.FailAfterStageForTests = "restore-before-write";
                try
                {
                    RefusalMessage(() =>
                        fixture.Storage.Restore(
                            fixture.SystemId,
                            "system-1",
                            RepairBackups(fixture.Storage, fixture.SystemId).Last()
                        )
                    );
                }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                }
                Assert(
                    Logged(fixture, "RESTORE STARTED: ") == 1
                        && Logged(fixture, "AUDIT LINES WAITING FOR COMMIT: the next line waited ")
                            == (waiting ? 1 : 0),
                    "The restore stopped after it said that it started, with a heading only when a line waited."
                );
                if (waiting)
                    File.WriteAllBytes(MoveAuditFile(fixture), kept);
                RepairCommit(fixture.Storage, fixture.SystemId);
                Assert(
                    Logged(fixture, "EDIT SYSTEM: one") == (waiting ? 1 : 0) && !File.Exists(MoveAuditFile(fixture)),
                    "The next Commit does not repeat the line."
                );
            }
        }
    }

    // A reset archives the local copy with its file: the lines of work go to the log first, and the entry gives the
    // number of the lines about file moves that go with the archive.
    private static void RunWaitingAuditReset(string parent)
    {
        MoveFixture fixture = WaitingResetFixture(parent, "wait-reset");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: one");
            AddMoveLine(fixture, "COMMIT FILE MOVE OLD COPY: one");
            AddMoveLine(fixture, "COMMIT FILE MOVE APPLIED", "applied:one");
            AddMoveLine(fixture, "COMMIT FILE MOVE APPLIED", "applied:two");
            Assert(WaitingCount(fixture) == 3, "The window counts the applied moves as one line.");
            ResetLocalCopy(fixture);
            Assert(
                StartedBatch(fixture, "LEGACY WORKSPACE RECOVERY STARTED: ")
                    == "AUDIT LINES WAITING FOR COMMIT: the next line waited on this computer and was not confirmed as committed when a reset of the local copy started|EDIT SYSTEM: one"
                    && AuditActions(fixture)
                        .Single(action => action.StartsWith("LEGACY WORKSPACE RECOVERY STARTED: "))
                        .EndsWith(
                            "; audit lines about file moves that are not confirmed in the audit log and will stay in the archived copy: 2",
                            StringComparison.Ordinal
                        )
                    && !File.Exists(MoveAuditFile(fixture)),
                "A reset writes the waiting work first and gives the number of lines Commit would write for the others: "
                    + StartedBatch(fixture, "LEGACY WORKSPACE RECOVERY STARTED: ")
            );
        }
    }

    // A local copy with uncommitted records whose start is lost, and newer records in the system folder: only a reset
    // helps.
    private static MoveFixture WaitingResetFixture(string parent, string id)
    {
        string shared = Path.Combine(parent, id + "-share");
        Directory.CreateDirectory(shared);
        var fixture = new MoveFixture
        {
            SystemId = id,
            Shared = shared,
            Storage = new PortableStorage("DOMAIN\\" + id, Path.Combine(parent, id, "mappings.json")),
        };
        Assert(fixture.Storage.MapForFullSession(id, shared, id + "-session"), "Full Access is taken.");
        fixture.Storage.AppendAudit(id, "FULL ACCESS SESSION START: synthetic session");
        fixture.Storage.SaveManifest(id, Database("shared-base@example.mil"));
        fixture.Storage.FinalizeMappedBackups();
        fixture.Storage.VerifyLatest(id, "system-1");
        fixture.Storage.SaveSystemState(
            id,
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", Json.DeserializeObject(Database("unsent-local@example.mil")) },
                        { "csv", "local" },
                    }
                )
            )
        );
        string system = Path.Combine(fixture.Storage.LocalWorkspacePath(id), "System");
        File.Delete(Path.Combine(system, "information-system-user-tracker.base.json"));
        File.Delete(Path.Combine(system, "information-system-user-tracker.base.json.sha256"));
        fixture.Storage.SaveManifest(id, Database("newer-shared@example.mil"));
        fixture.Storage.FinalizeMappedBackups();
        return fixture;
    }

    private static void ResetLocalCopy(MoveFixture fixture)
    {
        fixture.Storage.ResetLegacyWorkspaceRecovery(
            fixture.SystemId,
            Encoding.UTF8.GetBytes("{\"logicalSystemId\":\"system-1\",\"confirmation\":\"BACK UP AND RESET\"}")
        );
    }
}
