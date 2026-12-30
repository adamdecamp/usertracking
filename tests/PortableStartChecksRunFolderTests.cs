using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// The background run of the start-up checks when things change under it: another system folder is mapped, Full Access is
// released or taken over while a part is read again under the system's lock, the checkpoint of the audit log is a line
// short, or the newest audit file changes between the two reads. Also a Commit that cannot read a file which the run
// would call unread. The helpers are in PortableStartChecksRunTests.cs.
internal static partial class PortableStorageTests
{
    private static void RunBackgroundChecksChanges(string parent)
    {
        RunBackgroundOtherFolderRebuild(parent);
        RunBackgroundOtherFolderRepeat(parent);
        RunBackgroundOtherFolderAudit(parent);
        RunBackgroundReleasedDuringRepeat(parent);
        RunBackgroundShortAuditCheckpoint(parent);
        RunBackgroundAuditFileChanged(parent);
        RunCommitUnreadableJournal(parent);
        RunCommitJobUnreadableJournal(parent);
        RunCommitInvalidAuditText(parent);
    }

    // A second system folder, with records, a backup and an audit log. Nobody holds Full Access to it.
    private static string OtherSystemFolder(string parent, string name)
    {
        MoveFixture other = NewMoveFixture(parent, name);
        other.Storage.AppendAudit(other.SystemId, "FULL ACCESS SESSION START: synthetic other session");
        other.Storage.Dispose();
        return other.Shared;
    }

    private static string MappedFolder(MoveFixture fixture)
    {
        return (string)InvokePrivate(fixture.Storage, "Root", fixture.SystemId);
    }

    // Releases Full Access and maps the other folder with Full Access. The mapping's last part waits for the system's
    // lock when the run holds it, so this returns once the folder is mapped and its Full Access is held.
    private static Thread MapOtherFolder(MoveFixture fixture, string other)
    {
        string session = fixture.SystemId + "-session";
        var mapping = new Thread(() =>
        {
            fixture.Storage.ReleaseLease(fixture.SystemId, session);
            fixture.Storage.MapForFullSession(fixture.SystemId, other, session);
        })
        {
            IsBackground = true,
        };
        mapping.Start();
        WaitFor(
            () =>
                String.Equals(MappedFolder(fixture), other, StringComparison.OrdinalIgnoreCase)
                && fixture.Storage.HoldsLease(fixture.SystemId, session),
            "the other folder to be mapped"
        );
        return mapping;
    }

    private static int AuditLinesIn(string shared, string text)
    {
        return AuditHistoryFiles(Path.Combine(shared, "System", "Audit Logs"))
            .SelectMany(file => File.ReadAllLines(file))
            .Count(line => line.Contains(text));
    }

    // While the run reads the records to make a missing backup, the operator releases Full Access and maps another
    // folder. Full Access to that one is no permission to write the first.
    private static void RunBackgroundOtherFolderRebuild(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-other-backup");
        string other = OtherSystemFolder(parent, "sr-other-backup-two");
        try
        {
            foreach (string snapshot in Snapshots(fixture))
                File.Delete(snapshot);
            string section = GateSections(fixture.Shared).Single(),
                backups = Path.Combine(fixture.Shared, "System", "backup"),
                before = String.Join("|", Directory.GetFiles(backups));
            Thread mapping = null;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file == section && locked && mapping == null)
                        mapping = MapOtherFolder(fixture, other);
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
            }
            Assert(
                mapping != null && mapping.Join(30000),
                "The other folder is mapped during the read for the backup."
            );
            Assert(
                Snapshots(fixture).Length == 0
                    && String.Join("|", Directory.GetFiles(backups)) == before
                    && AuditActions(fixture).All(action => !action.StartsWith("ERROR:", StringComparison.Ordinal))
                    && AuditLinesIn(other, "START-UP CHECK FAILED") == 0
                    && StartChecksField(fixture, "Backup") == null,
                "No backup is made in a folder that is no longer mapped. "
                    + String.Join("|", Directory.GetFiles(backups))
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The first read of the records fails, and another folder is mapped before the second one. The second read completes
    // interrupted transactions, a write, so it is not made.
    private static void RunBackgroundOtherFolderRepeat(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-other-read");
        string other = OtherSystemFolder(parent, "sr-other-read-two");
        try
        {
            string section = GateSections(fixture.Shared).Single();
            byte[] good = File.ReadAllBytes(section);
            File.WriteAllBytes(section, good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            Thread mapping = null;
            string[] touches;
            using (var reads = new BackgroundReads(fixture))
            {
                PortableStorage.StageReachedForTests = reached =>
                {
                    if (reached == "commit-records-check-failed" && mapping == null)
                    {
                        mapping = MapOtherFolder(fixture, other);
                        mapping.Join(30000);
                    }
                };
                ShareTouchProbe.Start();
                try
                {
                    ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                }
                finally
                {
                    PortableStorage.StageReachedForTests = null;
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                Assert(
                    mapping != null
                        && !touches.Any(touch => touch.StartsWith("recover-transactions ", StringComparison.Ordinal))
                        && reads.Count("locked", section) == 0
                        && AuditLinesIn(other, "START-UP CHECK FAILED") == 0
                        && !StartChecksSummaryOf(fixture).Contains("Failed"),
                    "The second read is not made in a folder that is no longer mapped. "
                        + String.Join("; ", touches)
                        + " "
                        + String.Join("; ", reads.All)
                );
            }
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
            fixture.Storage.Dispose();
        }
    }

    // The stages of the fixture's own folder, also when another folder is mapped.
    private static string StartChecksSummaryOf(MoveFixture fixture)
    {
        return String.Join(";", ((Array)StartChecksField(fixture, "Stages")).Cast<object>().Select(Convert.ToString));
    }

    // While a damaged audit file is read again under the locks, the operator goes to Read-Only and opens another folder.
    // The problem is remembered for the folder it was found in, whole, and is not written to the other folder's log.
    private static void RunBackgroundOtherFolderAudit(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-other-audit");
        string other = OtherSystemFolder(parent, "sr-other-audit-two");
        try
        {
            string[] files = UseAuditDays(fixture, parent, 3, 8);
            ChangeLetter(files[0], "\"actor\":\"", "\"actoR\":\"");
            string record = StartChecksRecordFile(fixture.Storage, fixture.Shared),
                before = SystemFolderSnapshot(other);
            bool mapped = false;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Open = (file, locked) =>
                {
                    if (file != files[0] || !locked || mapped)
                        return;
                    mapped = true;
                    fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                    DoneInTime(
                        "Opening another folder in Read-Only",
                        () => fixture.Storage.MapReadOnly(fixture.SystemId, other)
                    );
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
            }
            string[] left = Directory
                .GetFiles(Path.GetDirectoryName(record))
                .Where(file => !String.Equals(file, record, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert(
                mapped
                    && StartChecksSummaryOf(fixture) == "Passed;Failed;Passed"
                    && AuditLinesIn(other, "START-UP CHECK FAILED") == 0
                    && SystemFolderSnapshot(other) == before,
                "A problem of one folder is not written to the audit log of another. " + StartChecksSummaryOf(fixture)
            );
            fixture.Storage.MapReadOnly(fixture.SystemId, fixture.Shared);
            fixture.Storage.Dispose();
            fixture.Storage = new PortableStorage(
                "DOMAIN\\" + fixture.SystemId,
                Path.Combine(parent, fixture.SystemId, "mappings.json")
            );
            fixture.Storage.MapReadOnly(fixture.SystemId, fixture.Shared);
            Assert(
                left.Length == 0 && fixture.Storage.StartChecksSummary(fixture.SystemId).Contains(";failure=audit;"),
                "The problem is saved whole although Full Access was released. "
                    + String.Join("; ", left)
                    + " "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Full Access is released, or another computer takes it over, while the records are read again under the lock.
    // Another computer may then have changed them during the read, so what the read found is no problem.
    private static void RunBackgroundReleasedDuringRepeat(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-repeat");
        try
        {
            string section = GateSections(fixture.Shared).Single(),
                fence = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
            byte[] good = File.ReadAllBytes(section);
            foreach (string reason in new[] { "released", "taken over" })
            {
                RestartForBackground(fixture, parent);
                File.WriteAllBytes(section, good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
                int lines = AuditActions(fixture).Length;
                using (var reads = new BackgroundReads(fixture))
                {
                    reads.Opening = (file, count, locked) =>
                    {
                        if (file != section || !locked)
                            return;
                        if (reason == "released")
                            fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                        else
                            File.WriteAllText(
                                fence,
                                "{\"version\":1,\"generation\":999,\"sessionId\":\"another-session\"}"
                            );
                    };
                    ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                    string summary = fixture.Storage.StartChecksSummary(fixture.SystemId);
                    Assert(
                        reads.Count("locked", section) == 1
                            && summary.StartsWith(
                                reason == "released" ? "records=pending;" : "records=unread;",
                                StringComparison.Ordinal
                            )
                            && summary.Contains(";failure=none;")
                            && AuditActions(fixture).Length == lines,
                        "Full Access " + reason + " during the second read: no problem is reported. " + summary
                    );
                }
                File.WriteAllBytes(section, good);
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A checkpoint saved by a read that held no audit lock can hold a length that is an entry short of its last entry:
    // the entry was added between the two. The log is in order. A log that does not hold the remembered entry is not.
    private static void RunBackgroundShortAuditCheckpoint(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-short");
        try
        {
            string directory = AuditDirectory(fixture);
            foreach (string change in new[] { "none", "entries added since", "written again" })
            {
                string[] files = UseAuditDays(fixture, parent, 3, 8);
                string last = File.ReadAllLines(files[2]).Last() + "\n";
                ChangeAuditCheckpoint(
                    fixture.Storage,
                    directory,
                    saved =>
                    {
                        var newest = (Dictionary<string, object>)((object[])saved["files"]).Last();
                        newest["length"] = Convert.ToInt64(newest["length"]) - Encoding.UTF8.GetByteCount(last);
                    }
                );
                if (change == "entries added since")
                    for (int index = 0; index < 1200; index++)
                        WriteAuditElsewhere(directory, "AN ENTRY FROM ANOTHER COMPUTER");
                if (change == "written again")
                {
                    List<AuditLine> lines = WriteTailHistory(directory, 3, 3);
                    AuditLine final = lines[8];
                    lines[8] = NextAuditLine(lines[7], final.Instant, final.Actor, "X" + final.Action.Substring(1));
                    WriteAuditLines(directory, lines);
                }
                using (var reads = new BackgroundReads(fixture))
                {
                    ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                    string summary = fixture.Storage.StartChecksSummary(fixture.SystemId);
                    if (change == "written again")
                    {
                        Assert(
                            summary.StartsWith(StartChecksState("passed", "failed", "passed", "audit")),
                            "A log without the remembered entry is a problem also when the length is short. " + summary
                        );
                        continue;
                    }
                    Dictionary<string, object> saved = SavedAuditCheckpoint(fixture.Storage, directory);
                    Assert(
                        fixture.Storage.StartChecksPassed(fixture.SystemId)
                            && files.All(file => reads.Count("locked", file) == 0)
                            && Convert.ToInt64(saved["entries"]) == (change == "none" ? 9 : 1209)
                            && (string)saved["historyDueSinceUtc"] == ""
                            && Convert.ToInt64(
                                ((Dictionary<string, object>)((object[])saved["files"]).Last())["length"]
                            ) == new FileInfo(files[2]).Length,
                        "A remembered length that is one entry short is no problem ("
                            + change
                            + "), and the checkpoint is put right. "
                            + summary
                            + " "
                            + Json.Serialize(saved)
                            + " "
                            + String.Join("; ", reads.All)
                    );
                }
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // An entry of the newest audit file is changed, and the file keeps its length, after the run read it and before the
    // run has the locks. Nothing was added that explains the new time, so the history stays due and the next run reads
    // it again.
    private static void RunBackgroundAuditFileChanged(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-newer");
        try
        {
            string directory = AuditDirectory(fixture);
            string[] files = UseAuditDays(fixture, parent, 3, 8);
            int listed = 0;
            PortableStorage.AuditShareProbeForTests = probe =>
            {
                if (!probe.StartsWith("list:", StringComparison.Ordinal) || ++listed != 2)
                    return;
                DateTime time = File.GetLastWriteTimeUtc(files[2]);
                ChangeLetter(files[2], "\"action\":\"", "\"actioN\":\"");
                File.SetLastWriteTimeUtc(files[2], time.AddSeconds(5));
            };
            ScheduleChecks(fixture);
            WaitForChecks(fixture);
            PortableStorage.AuditShareProbeForTests = null;
            string first = fixture.Storage.StartChecksSummary(fixture.SystemId);
            Assert(
                listed == 2
                    && fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && SavedHistoryDue(fixture.Storage, directory) != "",
                "A new time of the newest file with nothing added leaves the history due. " + first
            );
            RestartForBackground(fixture, parent);
            ScheduleChecks(fixture);
            WaitForChecks(fixture);
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId).Contains(";failure=audit;"),
                "The next run finds the changed entry. " + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
            fixture.Storage.Dispose();
        }
    }

    private static FileStream HoldJournal(string shared, out string journal)
    {
        journal = Path.Combine(shared, "System", "Storage Transactions", "transaction-synthetic.json");
        Directory.CreateDirectory(Path.GetDirectoryName(journal));
        return new FileStream(journal, FileMode.Create, FileAccess.Write, FileShare.None);
    }

    // Another program holds a transaction journal open. Commit cannot tell anything about the records then: it stops with
    // a file error and remembers no problem, in its start-up checks and in its own check of the records.
    private static void RunCommitUnreadableJournal(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-journal");
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = attempt => 0;
        try
        {
            foreach (string part in new[] { "start-up checks", "check of the records" })
            {
                string journal,
                    refusal;
                using (HoldJournal(fixture.Shared, out journal))
                    refusal = RefusalMessage(() => Publish(fixture));
                File.Delete(journal);
                Assert(
                    refusal != null
                        && refusal.StartsWith(
                            "IOException: A storage transaction journal is unreadable: transaction-synthetic.json.",
                            StringComparison.Ordinal
                        )
                        && fixture.Storage.StartChecksSummary(fixture.SystemId).Contains(";failure=none;")
                        && !File.Exists(StartChecksRecordFile(fixture.Storage, fixture.Shared)),
                    "A journal that cannot be read in the "
                        + part
                        + " is a file error and no problem of the records. "
                        + refusal
                        + " "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
                Publish(fixture);
                Assert(
                    fixture.Storage.StartChecksPassed(fixture.SystemId),
                    "The next Commit goes through once the journal is gone."
                );
            }
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
            fixture.Storage.Dispose();
        }
    }

    // The same for a background Commit that goes on in a new launcher run: it pauses, and completes later.
    private static void RunCommitJobUnreadableJournal(string parent)
    {
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sr-journal-job", out first);
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = attempt => 0;
        try
        {
            using (first)
                StartCommitJob(first, fixture);
            using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                storage.Map(fixture.SystemId, fixture.Shared);
                string journal;
                PortableStorage.CommitJobRunResult paused;
                using (HoldJournal(fixture.Shared, out journal))
                    paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                File.Delete(journal);
                Assert(
                    paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && storage.StartChecksSummary(fixture.SystemId).Contains(";failure=none;")
                        && CommitJobSharedZips(fixture).Length == 0,
                    "A journal that cannot be read pauses the background Commit. "
                        + paused.Outcome
                        + " "
                        + paused.Message
                );
                PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddMinutes(15))
                );
                Assert(
                    done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && CommitJobSharedZips(fixture).Length == 2,
                    "It completes once the journal is gone. " + done.Message
                );
            }
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    // Text in the audit log that is not UTF-8 is the same problem for a Commit as for the background run.
    private static void RunCommitInvalidAuditText(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-text");
        try
        {
            string[] files = UseAuditDays(fixture, parent, 3, 8);
            byte[] bytes = File.ReadAllBytes(files[1]);
            bytes[bytes.Length / 2] = 0xFF;
            File.WriteAllBytes(files[1], bytes);
            string refusal = RefusalMessage(() => Publish(fixture));
            Assert(
                refusal != null
                    && refusal.StartsWith(
                        "InvalidDataException: This Commit run stopped before it copied any records or documents to the system folder: The audit log contains text that is not valid UTF-8. ",
                        StringComparison.Ordinal
                    )
                    && fixture.Storage.StartChecksSummary(fixture.SystemId).Contains(";failure=audit;"),
                "A Commit remembers and names an audit log that is not valid text. "
                    + refusal
                    + " "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }
}
