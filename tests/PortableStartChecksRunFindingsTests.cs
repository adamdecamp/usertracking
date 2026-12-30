using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// What the background run of the start-up checks finds: a problem is believed only when the same part fails again under
// the system's lock, a share that does not answer is never a problem, and a new backup is made only when the records
// and the audit history have passed and Full Access is still this launcher's. The helpers are in
// PortableStartChecksRunTests.cs.
internal static partial class PortableStorageTests
{
    private static void RunBackgroundChecksFindings(string parent)
    {
        RunBackgroundRecordsFinding(parent);
        RunBackgroundRecordsReplaced(parent);
        RunBackgroundReadErrors(parent);
        RunBackgroundAuditHistory(parent);
        RunBackgroundAuditFindings(parent);
        RunBackgroundRebuild(parent);
        RunBackgroundRebuildRefused(parent);
    }

    // A damaged records section: read without the lock, then once more under it, then remembered, audited and told. The
    // same damage gone at the second read is no problem.
    private static void RunBackgroundRecordsFinding(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-records");
        try
        {
            string section = GateSections(fixture.Shared).Single(),
                path = StartChecksRecordFile(fixture.Storage, fixture.Shared),
                directory = AuditDirectory(fixture);
            byte[] good = File.ReadAllBytes(section),
                damaged = good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray();
            File.WriteAllBytes(section, damaged);
            int lines = AuditActions(fixture).Length;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file == section && locked)
                        File.WriteAllBytes(section, good);
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && reads.Count("free", section) == 1
                        && reads.Count("locked", section) == 1
                        && !File.Exists(path)
                        && AuditActions(fixture).Length == lines,
                    "A bad first read followed by a good read under the lock is no problem. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                        + " "
                        + String.Join("; ", reads.All)
                );
            }

            RestartForBackground(fixture, parent);
            File.WriteAllBytes(section, damaged);
            int counted = Convert.ToInt32(SavedAuditCheckpoint(fixture.Storage, directory)["lastLogonActionCount"]);
            using (var reads = new BackgroundReads(fixture))
            {
                string early = null;
                reads.Opening = (file, count, locked) =>
                {
                    if (file == section && locked)
                        early = fixture.Storage.StartChecksSummary(fixture.SystemId);
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    early.Contains("records=pending")
                        && early.Contains("failure=none")
                        && reads.Count("free", section) == 1
                        && reads.Count("locked", section) == 1,
                    "The problem is reported after the read under the lock, not before. "
                        + early
                        + " "
                        + String.Join("; ", reads.All)
                );
            }
            string[] actions = AuditActions(fixture);
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == StartChecksState("failed", "pending", "pending", "records") + ";unfinished=1;unreadable=false"
                    && File.Exists(path)
                    && actions.Length == lines + 1
                    && actions.Last()
                        == "ERROR: START-UP CHECK FAILED: records: A records section failed its SHA-256 integrity check."
                    && Convert.ToInt32(SavedAuditCheckpoint(fixture.Storage, directory)["lastLogonActionCount"])
                        == counted,
                "The problem is saved on this computer and written to the audit log, where it does not count as an operator's action. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
                    + " "
                    + actions.Last()
            );
            Dictionary<string, object> found = ChecksHeartbeat(fixture);
            RestartForBackground(fixture, parent);
            Assert(
                !ScheduleChecks(fixture)
                    && (string)found["state"] == "failed"
                    && Json.Serialize(ChecksHeartbeat(fixture)["failure"]) == Json.Serialize(found["failure"])
                    && Json.Serialize(found["failure"])
                        .Contains("\"message\":\"A records section failed its SHA-256 integrity check.\""),
                "The next launcher run tells the page the same problem. " + Json.Serialize(ChecksHeartbeat(fixture))
            );
            File.WriteAllBytes(section, good);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(ChecksState(fixture) == "passed", "A complete check that passes clears the problem.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // This launcher writes new records between the run's read of the catalog and of its checksum file, so the two do not
    // match: the read under the lock finds the new records whole. No problem, and the stage has passed for the new
    // catalog.
    private static void RunBackgroundRecordsReplaced(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-replaced");
        try
        {
            string catalog = GateCatalog(fixture.Shared),
                old = Sha256(File.ReadAllBytes(catalog));
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file != catalog + ".sha256" || locked || count > 1)
                        return;
                    DoneInTime(
                        "A records write",
                        () => fixture.Storage.SaveManifest(fixture.SystemId, Database("replaced@example.test"))
                    );
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                string now = Sha256(File.ReadAllBytes(catalog));
                Assert(
                    now != old
                        && reads.Count("free", catalog) == 1
                        && reads.Count("locked", catalog) >= 1
                        && fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && (string)StartChecksField(fixture, "RecordsCatalogSha256") == now
                        && Logged(fixture, "ERROR: START-UP CHECK FAILED") == 0,
                    "Records replaced while they were read are no problem. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A file that cannot be read three times leaves its stage unread: no failure, nothing in the audit log, and Commit
    // runs that stage. A folder that stops answering while a file is missing is the same.
    private static void RunBackgroundReadErrors(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-errors");
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = attempt => 0;
        try
        {
            string catalog = GateCatalog(fixture.Shared),
                section = GateSections(fixture.Shared).Single();
            int lines = AuditActions(fixture).Length;
            foreach (string stage in new[] { "records", "audit", "backup" })
            {
                RestartForBackground(fixture, parent);
                AgeAuditCheckpoint(fixture.Storage, AuditDirectory(fixture), 8);
                string file =
                    stage == "records" ? section
                    : stage == "audit" ? AuditHistoryFiles(AuditDirectory(fixture)).Last()
                    : null;
                using (var reads = new BackgroundReads(fixture))
                {
                    reads.Opening = (opened, count, locked) =>
                    {
                        if (
                            opened == file
                            || file == null && opened.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)
                        )
                            throw new IOException("The synthetic share did not answer.");
                    };
                    ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                    Dictionary<string, object> heartbeat = ChecksHeartbeat(fixture);
                    Assert(
                        fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == StartChecksState(
                                stage == "records" ? "unread" : "passed",
                                stage == "audit" ? "unread" : "passed",
                                stage == "backup" ? "unread" : "passed",
                                "none"
                            ) + ";unfinished=1;unreadable=false"
                            && (string)heartbeat["state"] == "unread"
                            && (string)heartbeat["stage"] == stage
                            && heartbeat["failure"] == null
                            && AuditActions(fixture).Length == lines
                            && reads.All.All(read => read.StartsWith("free ", StringComparison.Ordinal))
                            && fixture.Storage.StartChecksRefusalText(fixture.SystemId) == StartChecksPendingText,
                        "A "
                            + stage
                            + " stage that cannot be read is unread and no problem. "
                            + fixture.Storage.StartChecksSummary(fixture.SystemId)
                            + " "
                            + Json.Serialize(heartbeat)
                    );
                    if (stage != "backup")
                        Assert(
                            reads.Count("free", file) == (stage == "records" ? 18 : 3),
                            "The stage is tried three times. " + reads.Count("free", file)
                        );
                }
                Publish(fixture);
                Assert(
                    fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("passed", "passed", "passed", "none") + ";unfinished=0;unreadable=false"
                        && ChecksState(fixture) == "passed"
                        && (string)ChecksHeartbeat(fixture)["filename"] != "",
                    "Commit runs the stage that was left unread, and the start then counts as finished. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
                lines = AuditActions(fixture).Length;
                section = GateSections(fixture.Shared)
                    .Single(path => File.ReadAllText(catalog).Contains(Path.GetFileName(path)));
            }

            // A damaged section, and at the read under the lock a transaction journal that cannot be opened: nothing is
            // known for certain, so the stage is unread.
            RestartForBackground(fixture, parent);
            byte[] whole = File.ReadAllBytes(section);
            File.WriteAllBytes(section, whole.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            string journal = Path.Combine(
                fixture.Shared,
                "System",
                "Storage Transactions",
                "transaction-synthetic.json"
            );
            Directory.CreateDirectory(Path.GetDirectoryName(journal));
            using (new FileStream(journal, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
            }
            File.Delete(journal);
            File.WriteAllBytes(section, whole);
            Assert(
                fixture
                    .Storage.StartChecksSummary(fixture.SystemId)
                    .StartsWith(StartChecksState("unread", "passed", "passed", "none"), StringComparison.Ordinal)
                    && AuditActions(fixture).Length == lines,
                "A transaction journal that cannot be opened leaves the records unread. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );

            // The section is missing and the folder does not list its records file: an outage. It answers again at the
            // second try.
            RestartForBackground(fixture, parent);
            byte[] good = File.ReadAllBytes(section);
            File.Delete(section);
            int asked = 0;
            PortableStorage.StageReachedForTests = reached =>
            {
                if (reached != "commit-records-check-failed")
                    return;
                if (++asked == 1)
                    File.Move(catalog, catalog + ".away");
            };
            using (var reads = new BackgroundReads(fixture))
            {
                fixture.Storage.StartChecksRetryDelay = TimeSpan.FromSeconds(1);
                ScheduleChecks(fixture);
                WaitFor(() => File.Exists(catalog + ".away"), "the outage");
                WaitFor(() => asked == 1, "the folder to be asked");
                Thread.Sleep(200);
                File.WriteAllBytes(section, good);
                File.Move(catalog + ".away", catalog);
                WaitForChecks(fixture);
                Assert(
                    asked == 1
                        && fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && AuditActions(fixture).Length == lines
                        && reads.All.All(read => read.StartsWith("free ", StringComparison.Ordinal)),
                    "A missing section in a folder that does not answer is an outage, and the stage is tried again. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
            }
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
            PortableStorage.NetworkRetryDelayForTests = delay;
            fixture.Storage.Dispose();
        }
    }

    // The audit history is read whole when it is due, and only then. Entries added while it is read do not fail it, and
    // the checkpoint it saves covers them, has the time of this check and has no history due.
    private static void RunBackgroundAuditHistory(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-history");
        try
        {
            string directory = AuditDirectory(fixture);
            string[] files = UseAuditDays(fixture, parent, 4, 1);
            using (var reads = new BackgroundReads(fixture))
            {
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && files.All(file => reads.Count("free", file) == 0)
                        && Convert.ToInt64(ChecksHeartbeat(fixture)["auditEntries"]) == 12,
                    "With an exact checkpoint, a recent complete check and no history due no audit file is opened. "
                        + String.Join("; ", reads.All)
                );
            }

            // Each reason to read the history, one at a time.
            foreach (string reason in new[] { "older than 7 days", "history due", "an older file's time" })
            {
                files = UseAuditDays(fixture, parent, 4, reason == "older than 7 days" ? 8 : 1);
                if (reason == "history due")
                    ChangeAuditCheckpoint(
                        fixture.Storage,
                        directory,
                        saved => saved["historyDueSinceUtc"] = DateTime.UtcNow.ToString("o")
                    );
                if (reason == "an older file's time")
                    File.SetLastWriteTimeUtc(files[1], File.GetLastWriteTimeUtc(files[1]).AddSeconds(5));
                DateTime began = DateTime.UtcNow.AddSeconds(-1);
                using (var reads = new BackgroundReads(fixture))
                {
                    reads.Opening = (file, count, locked) =>
                    {
                        // This launcher and another computer both add an entry after the newest file's length was read.
                        if (file != files[3] || locked)
                            return;
                        WriteAuditElsewhere(directory, "AN ENTRY FROM ANOTHER COMPUTER");
                        DoneInTime(
                            "An audit entry",
                            () => fixture.Storage.AppendAudit(fixture.SystemId, "AN ACTION DURING THE CHECKS")
                        );
                    };
                    ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                    Dictionary<string, object> saved = SavedAuditCheckpoint(fixture.Storage, directory);
                    Assert(
                        fixture.Storage.StartChecksPassed(fixture.SystemId)
                            && files.All(file => reads.Count("free", file) == 1)
                            && files.Take(3).All(file => reads.Count("locked", file) == 0)
                            && Convert.ToInt64(ChecksHeartbeat(fixture)["auditEntries"]) == 14
                            && Logged(fixture, "ERROR: START-UP CHECK FAILED") == 0,
                        "The history is read once without the lock, and only what was added is read under it ("
                            + reason
                            + "). "
                            + fixture.Storage.StartChecksSummary(fixture.SystemId)
                            + " "
                            + String.Join("; ", reads.All)
                    );
                    Assert(
                        Convert.ToInt64(saved["entries"]) == 14
                            && ((object[])saved["files"]).Length == 5
                            && (string)saved["historyDueSinceUtc"] == ""
                            && DateTime.Parse(
                                (string)saved["fullVerifiedAtUtc"],
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
                            ) >= began,
                        "The checkpoint covers the added entries and is completely checked ("
                            + reason
                            + "). "
                            + Json.Serialize(saved)
                    );
                }
                CheckpointCheck next = StartupAuditCheck(fixture.Storage, directory);
                fixture.Storage.AppendAudit(fixture.SystemId, "AN ACTION AFTER THE CHECKS");
                Assert(
                    next.Refusal == null
                        && next.Incremental
                        && AuditActions(fixture).Length == 15
                        && Convert.ToInt64(Decode(fixture.Storage.VerifyAuditLogs(fixture.SystemId))["entries"]) == 15,
                    "The next start uses the saved checkpoint, the next action follows it, and the whole log passes."
                );
            }

            // Another Windows user's first run: nothing is remembered, so the whole log is read and then remembered.
            files = UseAuditDays(fixture, parent, 2, 1);
            File.Delete(AuditCheckpointPath(fixture.Storage, directory));
            ScheduleChecks(fixture);
            WaitForChecks(fixture);
            Assert(
                fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && Convert.ToInt64(SavedAuditCheckpoint(fixture.Storage, directory)["entries"]) == 6,
                "Without a checkpoint the whole log is read and remembered. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Changes of the audit log that this computer's checkpoint shows, each read a second time under the locks before it
    // is reported.
    private static void RunBackgroundAuditFindings(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-audit");
        try
        {
            string directory = AuditDirectory(fixture);
            foreach (
                string damage in new[]
                {
                    "an older entry",
                    "an earlier entry of the newest file",
                    "invalid text",
                    "a missing older file",
                    "a missing newest file",
                    "a shorter newest file",
                    "every entry written again as a valid chain",
                    "a missing folder",
                    "gone at the second read",
                }
            )
            {
                Directory.CreateDirectory(directory);
                string[] files = UseAuditDays(fixture, parent, 3, 8);
                byte[] first = File.ReadAllBytes(files[0]);
                bool passes = damage == "gone at the second read";
                if (damage == "an older entry" || passes)
                    ChangeLetter(files[0], "\"actor\":\"", "\"actoR\":\"");
                if (damage == "an earlier entry of the newest file")
                    ChangeLetter(files[2], "\"action\":\"", "\"actioN\":\"");
                if (damage == "invalid text")
                {
                    byte[] bytes = File.ReadAllBytes(files[1]);
                    bytes[bytes.Length / 2] = 0xFF;
                    File.WriteAllBytes(files[1], bytes);
                }
                if (damage == "a missing older file")
                    File.Delete(files[1]);
                if (damage == "a missing newest file")
                    File.Delete(files[2]);
                if (damage == "a shorter newest file")
                    File.WriteAllLines(files[2], File.ReadAllLines(files[2]).Take(2));
                if (damage == "every entry written again as a valid chain")
                {
                    // The same files, lengths and number of entries; only the remembered last entry tells.
                    long[] lengths = files.Select(file => new FileInfo(file).Length).ToArray();
                    List<AuditLine> lines = WriteTailHistory(directory, 3, 3),
                        again = new List<AuditLine>();
                    foreach (AuditLine line in lines)
                        again.Add(
                            NextAuditLine(
                                again.LastOrDefault(),
                                line.Instant,
                                line.Actor,
                                (again.Count == 0 ? "X" : line.Action.Substring(0, 1)) + line.Action.Substring(1)
                            )
                        );
                    WriteAuditLines(directory, again);
                    Assert(
                        files.Select(file => new FileInfo(file).Length).SequenceEqual(lengths)
                            && again.Last().EntryHash != lines.Last().EntryHash,
                        "The log written again has the same lengths and another last entry."
                    );
                }
                if (damage == "a missing folder")
                    Directory.Delete(directory, true);
                using (var reads = new BackgroundReads(fixture))
                {
                    int asked = 0;
                    PortableStorage.StageReachedForTests = stage =>
                    {
                        if (stage == "commit-records-check-failed" && asked++ == 0 && passes)
                            File.WriteAllBytes(files[0], first);
                    };
                    ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                    PortableStorage.StageReachedForTests = null;
                    string summary = fixture.Storage.StartChecksSummary(fixture.SystemId);
                    if (passes)
                        Assert(
                            fixture.Storage.StartChecksPassed(fixture.SystemId)
                                && files.All(file => reads.Count("locked", file) == 1)
                                && Logged(fixture, "ERROR: START-UP CHECK FAILED") == 0,
                            "An audit entry that is in order at the read under the locks is no problem. "
                                + summary
                                + " "
                                + String.Join("; ", reads.All)
                        );
                    else
                        Assert(
                            summary
                                == StartChecksState("passed", "failed", "passed", "audit")
                                    + ";unfinished=1;unreadable=false"
                                && asked >= 2,
                            "The audit log with " + damage + " is a problem, found twice. " + summary
                        );
                    if (damage == "an older entry")
                        Assert(
                            reads.Count("free", files[0]) == 1
                                && reads.Count("locked", files[0]) >= 1
                                && Logged(fixture, "ERROR: START-UP CHECK FAILED: audit: " + Path.GetFileName(files[0]))
                                    == 1,
                            "The changed file is read without the lock and under it, and the problem is in the audit log. "
                                + String.Join("; ", reads.All)
                        );
                }
                fixture.Storage.Dispose();
                File.Delete(StartChecksRecordFile(fixture.Storage, fixture.Shared));
                Directory.CreateDirectory(directory);
                fixture.Storage = new PortableStorage(
                    "DOMAIN\\" + fixture.SystemId,
                    Path.Combine(parent, fixture.SystemId, "mappings.json")
                );
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session");
            }
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
            fixture.Storage.Dispose();
        }
    }

    // No usable backup: one is made after the records and the audit history passed, from the records in the system
    // folder and not from the local copy, and it is checked.
    private static void RunBackgroundRebuild(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-rebuild");
        try
        {
            AgeAuditCheckpoint(fixture.Storage, AuditDirectory(fixture), 8);
            foreach (string snapshot in Snapshots(fixture))
                File.Delete(snapshot);
            string log = AuditHistoryFiles(AuditDirectory(fixture)).Last();
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            string working = fixture.Storage.ReadWorkingManifest(fixture.SystemId);
            int duringAudit = -1,
                files = 0;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file == log && !locked)
                        duringAudit = Snapshots(fixture).Length;
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                files = reads.Count("locked", GateSections(fixture.Shared).Single());
            }
            Dictionary<string, object> heartbeat = ChecksHeartbeat(fixture);
            Assert(
                duringAudit == 0
                    && files == 1
                    && Snapshots(fixture).Length == 1
                    && fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && (string)heartbeat["filename"] == Path.GetFileName(Snapshots(fixture).Single())
                    && (string)heartbeat["backupRecoveryWarning"]
                        == "The backup set contained no usable snapshot. A new checked backup was made from the checked records after the audit log passed its check.",
                "With no backup one is made once the audit history has passed. " + Json.Serialize(heartbeat)
            );
            var envelope =
                (Dictionary<string, object>)
                    InvokePrivate(fixture.Storage, "VerifySnapshot", Snapshots(fixture).Single());
            string backed = Json.Serialize(envelope["database"]);
            Assert(
                working.Contains("\"middle\":\"R") && !backed.Contains("\"middle\":\"R"),
                "The backup holds the records of the system folder, not the ones waiting in the local copy. " + backed
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // No usable backup, and a reason not to make one: a problem in the audit log, records or audit files that could not
    // be read, Full Access taken over, or Full Access released. Nothing is written to the backup folder. A backup
    // that is made and then fails its check is a problem.
    private static void RunBackgroundRebuildRefused(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-refused");
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = attempt => 0;
        try
        {
            foreach (string snapshot in Snapshots(fixture))
                File.Delete(snapshot);
            string log = AuditHistoryFiles(AuditDirectory(fixture)).Last(),
                section = GateSections(fixture.Shared).Single(),
                fence = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json"),
                record = StartChecksRecordFile(fixture.Storage, fixture.Shared);
            foreach (
                string reason in new[]
                {
                    "audit problem",
                    "audit unread",
                    "records unread",
                    "taken over",
                    "released",
                    "read only",
                    "bad backup",
                }
            )
            {
                RestartForBackground(fixture, parent);
                AgeAuditCheckpoint(fixture.Storage, AuditDirectory(fixture), 8);
                if (reason == "audit problem")
                    ChangeLetter(log, "\"action\":\"", "\"actioN\":\"");
                bool started;
                using (var reads = new BackgroundReads(fixture))
                {
                    reads.Opening = (file, count, locked) =>
                    {
                        if (reason == "audit unread" && file == log || reason == "records unread" && file == section)
                            throw new IOException("The synthetic share did not answer.");
                        if (reason == "taken over" && file == log && !locked)
                            File.WriteAllText(
                                fence,
                                "{\"version\":1,\"generation\":999,\"sessionId\":\"another-session\"}"
                            );
                        if (reason == "released" && file == log && !locked)
                            fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                        // The write reads the file back first; after that the file is damaged.
                        if (
                            reason == "bad backup"
                            && count > 1
                            && file.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)
                        )
                            File.WriteAllText(file, "damaged");
                    };
                    if (reason == "read only")
                    {
                        fixture.Storage.Dispose();
                        fixture.Storage = new PortableStorage(
                            "DOMAIN\\" + fixture.SystemId,
                            Path.Combine(parent, fixture.SystemId, "mappings.json")
                        );
                        fixture.Storage.MapReadOnly(fixture.SystemId, fixture.Shared);
                    }
                    started = ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                }
                if (reason == "audit problem")
                    ChangeLetter(log, "\"actioN\":\"", "\"action\":\"");
                string expected =
                    reason == "audit problem" ? StartChecksState("passed", "failed", "pending", "audit")
                    : reason == "audit unread" ? StartChecksState("passed", "unread", "unread", "none")
                    : reason == "records unread" ? StartChecksState("unread", "passed", "unread", "none")
                    : reason == "taken over" ? StartChecksState("passed", "passed", "unread", "none")
                    : reason == "released" ? StartChecksState("passed", "pending", "pending", "none")
                    : reason == "read only" ? StartChecksState("pending", "pending", "pending", "none")
                    : StartChecksState("passed", "passed", "failed", "backup");
                string summary = fixture.Storage.StartChecksSummary(fixture.SystemId);
                Assert(
                    summary.StartsWith(expected + ";", StringComparison.Ordinal) && started == (reason != "read only"),
                    "No usable backup, " + reason + ": the stages say so. " + summary
                );
                Assert(
                    reason == "bad backup" ? Snapshots(fixture).Length > 0 : Snapshots(fixture).Length == 0,
                    "No usable backup, " + reason + ": a backup is made only when it may be."
                );
                if (reason == "bad backup")
                    Assert(
                        fixture
                            .Storage.StartChecksRefusalText(fixture.SystemId)
                            .Contains("A replacement backup could not be verified"),
                        "A new backup that fails its check is a problem."
                    );
                fixture.Storage.Dispose();
                if (File.Exists(record))
                    File.Delete(record);
            }
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
            fixture.Storage.Dispose();
        }
    }
}
