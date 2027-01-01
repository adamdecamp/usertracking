using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// The copies a background Commit writes after its COMMIT line (PortableCommitLate.cs): the order, a stop after each step,
// a lost lease, a copy that fails, closing, and what other requests see meanwhile. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static readonly string[] LateFilesInOrder =
    {
        "catalog-heads.json",
        "catalog-heads.json.sha256",
        ".json.gz",
        ".json.gz.sha256",
        ".csv",
    };

    private static void RunCommitLate(string parent)
    {
        RunCommitLateOrder(parent);
        foreach (string stop in new[] { "after-records-noted", "after-records-heads", "after-records-backup" })
        foreach (bool restart in new[] { true, false })
            RunCommitLateStop(parent, stop, restart);
        RunCommitLateHeadsHalfDone(parent);
        RunCommitLateNewerEdits(parent);
        foreach (string copy in new[] { "heads", "backup", "csv" })
            RunCommitLateLeaseLost(parent, copy);
        RunCommitLateOtherLauncher(parent);
        RunCommitLateBackupFails(parent);
        RunCommitLateDiskFull(parent);
        RunCommitLateHeadsFail(parent);
        RunCommitLateClosing(parent);
        RunCommitLateReaders(parent);
        RunCommitLateForeground(parent);
        RunCommitLateCases(parent);
    }

    private static string LateBackupFolder(CommitJobFixture fixture)
    {
        return Path.Combine(fixture.Shared, "System", "backup");
    }

    private static string[] LateBackups(CommitJobFixture fixture)
    {
        return Directory.Exists(LateBackupFolder(fixture))
            ? Directory.GetFiles(LateBackupFolder(fixture), "user-tracker-*.json.gz")
            : new string[0];
    }

    private static string LateCsvText(CommitJobFixture fixture)
    {
        return File.ReadAllText(Directory.GetFiles(LateBackupFolder(fixture), "user-tracker-*.csv").Single());
    }

    private static string LateHeadsPath(CommitJobFixture fixture)
    {
        return Path.Combine(fixture.Shared, "System", "Database Catalogs", "catalog-heads.json");
    }

    // The hash that the heads name as current or previous, or "".
    private static string LateHead(CommitJobFixture fixture, string which)
    {
        var heads = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(LateHeadsPath(fixture)));
        var head = heads[which] as Dictionary<string, object>;
        return head == null ? "" : (string)head["sha256"];
    }

    private static string[] LateLines(PortableStorage storage, CommitJobFixture fixture, string jobId)
    {
        var log = (Dictionary<string, object>)Json.DeserializeObject(storage.ReadAuditLogs(fixture.SystemId));
        return ((object[])log["recent"])
            .Select(entry => (string)((Dictionary<string, object>)entry)["action"])
            .Where(action => action.StartsWith("COMMIT COPIES: ") && action.Contains("; job " + jobId))
            .ToArray();
    }

    private static bool LateMarker(CommitJobFixture fixture)
    {
        return File.Exists(Path.Combine(fixture.Shared, "System", PortableStorage.PendingPublicationFilename));
    }

    private static Dictionary<string, object> LateBackupDatabase(PortableStorage storage, string path)
    {
        var envelope =
            (Dictionary<string, object>)
                typeof(PortableStorage)
                    .GetMethod("VerifySnapshot", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(storage, new object[] { path });
        return (Dictionary<string, object>)envelope["database"];
    }

    private static int LateQueued(PortableStorage storage)
    {
        return (
            (System.Collections.IDictionary)
                typeof(PortableStorage)
                    .GetField("pendingBackups", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(storage)
        ).Count;
    }

    private static string LateCsvRequested(CommitJobFixture fixture)
    {
        return (string)
            ((Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(fixture.Request)))["csv"];
    }

    private static void AssertLateDone(
        PortableStorage storage,
        CommitJobFixture fixture,
        string jobId,
        string before,
        int backups,
        string what
    )
    {
        string catalog = CommitJobManifestHash(fixture),
            heads = Sha256(File.ReadAllBytes(LateHeadsPath(fixture)));
        Assert(
            LateHead(fixture, "current") == catalog
                && LateHead(fixture, "previous") == before
                && File.ReadAllText(LateHeadsPath(fixture) + ".sha256").StartsWith(heads + "  ")
                && RecordsJournals(fixture.Shared) == 0,
            what + ": the heads name the new records and the ones before, and the journal is gone."
        );
        string[] made = LateBackups(fixture);
        Assert(
            made.Length == backups
                && fixture.Filenames.All(name =>
                    Json.Serialize(LateBackupDatabase(storage, made.OrderBy(path => path).Last())).Contains(name)
                )
                && LateCsvText(fixture) == LateCsvRequested(fixture),
            what + ": one new backup and the CSV of this Commit are there. " + made.Length
        );
        Assert(
            CommitJobAuditLines(storage, fixture.SystemId, jobId).Length == 1
                && LateLines(storage, fixture, jobId).Length == 0
                && !LateMarker(fixture)
                && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None,
            what + ": one COMMIT line, no line about the copies, no marker and no job."
        );
        AssertCommitAuditChain(storage, fixture.SystemId, what);
    }

    // The same files as before this order, each once; only their place changed.
    private static void RunCommitLateOrder(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-order", out storage);
        using (storage)
        {
            string before = CommitJobManifestHash(fixture),
                catalogName = "information-system-user-tracker.json";
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            int atLine = -1;
            var steps = new List<string>();
            ShareTouchProbe.TouchForTests = touch =>
            {
                if (touch.StartsWith("write ") && touch.Contains("late-order-share"))
                    steps.Add(Path.GetFileName(touch.Substring(6)));
            };
            PortableStorage.AfterCommitJobAuditForTests = id =>
            {
                atLine = steps.Count;
                Assert(RecordsJournals(fixture.Shared) == 1, "The journal is still there at the COMMIT line.");
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                ShareTouchProbe.TouchForTests = null;
                PortableStorage.AfterCommitJobAuditForTests = null;
            }
            Assert(run.Outcome == PortableStorage.CommitJobRunOutcome.Completed, "The job completes. " + run.Message);
            string all = String.Join(", ", steps);
            int records = steps.IndexOf(catalogName);
            Assert(
                records > 0 && steps[records + 1] == catalogName + ".sha256" && atLine == records + 2,
                "The records and their checksum are the last small files before the COMMIT line. " + all
            );
            string[] late = steps.Skip(atLine).ToArray();
            Assert(
                late.Length == 6
                    && late[0] == "catalog-" + CommitJobManifestHash(fixture) + ".json"
                    && LateFilesInOrder.Select((end, index) => late[index + 1].EndsWith(end)).All(fits => fits),
                "After it come the catalog copy, the heads, the backup and the CSV. " + all
            );
            Assert(
                steps.Distinct().Count() == steps.Count && steps.Count == 14,
                "Every small file is written once, as many as before: " + steps.Count + ". " + all
            );
            var answer = (Dictionary<string, object>)Json.DeserializeObject(run.PublishResponse);
            Assert(
                run.Job.LateCopies.BackupUtc != "" && Equals(answer["unchanged"], false),
                "The job has the time of the backup."
            );
            AssertLateDone(storage, fixture, job.JobId, before, 2, "An undisturbed job");
        }
    }

    private static void RunCommitLateStop(string parent, string stop, bool restart)
    {
        string what = stop + (restart ? ", restart" : ", same launcher");
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(
            parent,
            "late-" + stop.Substring(14) + (restart ? "-r" : ""),
            out storage
        );
        string before = CommitJobManifestHash(fixture),
            written;
        PortableStorage.CommitJob job;
        PortableStorage next = null;
        try
        {
            job = StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = stop;
            PortableStorage.CommitJobRunResult paused = RunCommitJobWith(storage, fixture.SystemId, 0);
            Assert(
                PortableStorage.FailAfterStageForTests == null
                    && paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused,
                what + ": the job pauses. " + paused.Message
            );
            written = CommitJobManifestHash(fixture);
            PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
            Assert(
                saved.LateCopies.Heads == (stop == "after-records-noted")
                    && saved.LateCopies.Backup == (stop != "after-records-backup")
                    && saved.LateCopies.Csv
                    && saved.AuditRecorded == (stop != "after-records-noted")
                    && RecordsJournals(fixture.Shared) == (stop == "after-records-noted" ? 1 : 0)
                    && LateBackups(fixture).Length == (stop == "after-records-backup" ? 2 : 1)
                    && LateMarker(fixture)
                    && ReadOnlySeesCommit(fixture),
                what + ": the job file says what is left, and the records are there."
            );
            if (restart)
            {
                storage.Dispose();
                storage = null;
                next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache);
                next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            }
            ShareTouchProbe.Start();
            PortableStorage.CommitJobRunResult done;
            string[] writes;
            try
            {
                done = RunCommitJobWith(next ?? storage, fixture.SystemId, 5);
            }
            finally
            {
                writes = ShareTouchProbe.Stop(fixture.Shared).Where(item => item.StartsWith("write ")).ToArray();
            }
            Assert(done.Outcome == PortableStorage.CommitJobRunOutcome.Completed, what + ": " + done.Message);
            Assert(
                CommitJobManifestHash(fixture) == written
                    && !writes.Any(item => item.EndsWith("information-system-user-tracker.json")),
                what + ": the records are not written again."
            );
            Assert(
                writes.Count(item => item.EndsWith("exclusive-editor-fence.json")) == (restart ? 1 : 0),
                what + ": only a restart takes the lease again. " + String.Join("\n", writes)
            );
            AssertLateDone(next ?? storage, fixture, job.JobId, before, 2, what);
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            if (storage != null)
                storage.Dispose();
            if (next != null)
                next.Dispose();
        }
    }

    // A stop after the heads, before their checksum: the next run writes both, and keeps the earlier records.
    private static void RunCommitLateHeadsHalfDone(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-half", out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            byte[] checksum = File.ReadAllBytes(LateHeadsPath(fixture) + ".sha256");
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "after-records-heads";
            RunCommitJobWith(storage, fixture.SystemId, 0);
            File.WriteAllBytes(LateHeadsPath(fixture) + ".sha256", checksum);
            PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
            saved.LateCopies.Heads = true;
            storage.SaveCommitJob(saved);
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                "The job completes."
            );
            AssertLateDone(storage, fixture, job.JobId, before, 2, "Heads without their checksum");
            saved.LateCopies.Journal = "..\\transaction-x.json";
            Assert(
                RefusalMessage(() => storage.SaveCommitJob(saved)).Contains("journal the job names"),
                "A journal outside the folder is refused."
            );
        }
    }

    // Newer records in the local copy when the job resumes: neither published nor put in the backup, and kept.
    private static void RunCommitLateNewerEdits(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-newer", out storage);
        string before = CommitJobManifestHash(fixture);
        PortableStorage.CommitJob job;
        using (storage)
        {
            job = StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "after-records-heads";
            RunCommitJobWith(storage, fixture.SystemId, 0);
            storage.SaveSystemState(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Newer-Edit"))
            );
        }
        string written = CommitJobManifestHash(fixture);
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            Assert(
                RunCommitJobWith(next, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                "The job completes."
            );
            AssertLateDone(next, fixture, job.JobId, before, 2, "Newer local edits");
            Assert(
                CommitJobManifestHash(fixture) == written
                    && !next.ReadManifest(fixture.SystemId).Contains("Newer-Edit")
                    && !LateBackups(fixture)
                        .Any(path => Json.Serialize(LateBackupDatabase(next, path)).Contains("Newer-Edit"))
                    && next.LocalWorkspaceInfo(fixture.SystemId).Contains("\"dirty\":true"),
                "The newer edits are only in the local copy, which still waits for Commit."
            );
        }
    }

    // Another session takes the lease before a copy: no more copies, one line, one warning, and the next opener
    // finishes the heads from the journal.
    private static void RunCommitLateLeaseLost(string parent, string copy)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-lost-" + copy, out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BeforeLateCopyForTests = reached =>
            {
                if (reached == copy)
                    MoveCommitJobFence(fixture);
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed && ReadOnlySeesCommit(fixture),
                copy + ": the Commit is complete. " + run.Message
            );
            Assert(
                RecordsJournals(fixture.Shared) == (copy == "heads" ? 1 : 0)
                    && LateHead(fixture, "current") == (copy == "heads" ? before : CommitJobManifestHash(fixture))
                    && LateBackups(fixture).Length == (copy == "csv" ? 2 : 1)
                    && LateCsvText(fixture) == "initial"
                    && LateQueued(storage) == 0,
                copy + ": nothing more is written, and nothing waits to be."
            );
            string line = LateLines(storage, fixture, job.JobId).Single();
            Assert(
                line.Contains("another session took Full Access")
                    && !PortableStorage.IsCommitJobAuditLineFor(line, job.JobId)
                    && CommitJobAuditLines(storage, fixture.SystemId, job.JobId)
                        .Single()
                        .Contains("; 0 publication warnings; job ")
                    && run.Job.S3Result.WarningCount == 1
                    && run.Job.S3Result.Warnings[0].Contains("another session took Full Access"),
                copy + ": the operator and the audit log are told. " + line
            );
            AssertCommitAuditChain(storage, fixture.SystemId, "after the lost lease");
        }
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, "late-lost-o-" + copy, "m.json")))
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "late-other-session"),
                "Another computer opens the system in Full Access."
            );
            Assert(
                LateHead(fixture, "current") == CommitJobManifestHash(fixture)
                    && LateHead(fixture, "previous") == before
                    && RecordsJournals(fixture.Shared) == 0,
                copy + ": it finishes the heads."
            );
            other.ReadCatalogRecoveryStatus(fixture.SystemId);
        }
    }

    // An older release knows nothing of the note: it clears the marker, removes the job and finishes the heads. This
    // is what it does, step by step; the note itself does not stop it from reading the job.
    private static void RunCommitLateOtherLauncher(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-older", out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                throw new IOException("Synthetic stop.");
            };
            try
            {
                RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
            }
            PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
            Assert(
                saved.ManifestCommitted && saved.AuditRecorded && RecordsJournals(fixture.Shared) == 1,
                "The job stopped before its first late copy."
            );
            // An older release saves the job without the field.
            saved.LateCopies = null;
            storage.SaveCommitJob(saved);
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && !LateMarker(fixture)
                    && LateBackups(fixture).Length == 1
                    && RecordsJournals(fixture.Shared) == 1,
                "Without the note the job ends, and leaves the journal."
            );
            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession)
                    && LateHead(fixture, "current") == CommitJobManifestHash(fixture)
                    && LateHead(fixture, "previous") == before
                    && RecordsJournals(fixture.Shared) == 0,
                "The next opener finishes the heads."
            );
        }
    }

    // The backup folder cannot be used: the job ends with one line and one warning; the queue makes the backup later. When
    // the log cannot be written either, the line waits for the next Commit, whose backup is not held back.
    private static void RunCommitLateBackupFails(string parent)
    {
        foreach (bool noLog in new[] { false, true })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, "late-failed" + (noLog ? "-log" : ""), out storage);
            using (storage)
            {
                string folder = LateBackupFolder(fixture),
                    aside = folder + "-aside",
                    log = Path.Combine(fixture.Shared, "System", "Audit Logs"),
                    logAside = Path.Combine(parent, "late-failed-log-aside");
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                PortableStorage.BeforeLateCopyForTests = copy =>
                {
                    if (copy != "backup")
                        return;
                    Directory.Move(folder, aside);
                    File.WriteAllText(folder, "not a folder");
                    if (noLog)
                    {
                        Directory.Move(log, logAside);
                        File.WriteAllText(log, "not a folder");
                    }
                };
                PortableStorage.CommitJobRunResult run;
                try
                {
                    run = RunCommitJobWith(storage, fixture.SystemId, 0);
                }
                finally
                {
                    PortableStorage.BeforeLateCopyForTests = null;
                }
                File.Delete(folder);
                Directory.Move(aside, folder);
                if (noLog)
                {
                    File.Delete(log);
                    Directory.Move(logAside, log);
                }
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None
                        && !LateMarker(fixture)
                        && LateBackups(fixture).Length == 1
                        && LateQueued(storage) == 1
                        && RecordsJournals(fixture.Shared) == 0,
                    "A backup that fails ends the job and waits in the queue. " + run.Message
                );
                Assert(
                    run.Job.S3Result.WarningCount == 1
                        && run.Job.S3Result.Warnings[0].Contains("could not be written to System/backup")
                        && CommitJobAuditLines(storage, fixture.SystemId, job.JobId)
                            .Single()
                            .Contains("; 0 publication warnings; job ")
                        && LateLines(storage, fixture, job.JobId).Length == (noLog ? 0 : 1),
                    "The job has the warning, and the audit log its own line."
                );
                if (!noLog)
                {
                    storage.FinalizePendingBackups();
                    Assert(
                        LateQueued(storage) == 0
                            && LateBackups(fixture).Length == 2
                            && LateCsvText(fixture) == LateCsvRequested(fixture),
                        "The queue makes the backup and the CSV of this Commit."
                    );
                    continue;
                }
                Assert(
                    storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                    "The page has Full Access again."
                );
                fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Second"));
                StartCommitJob(storage, fixture);
                Assert(
                    RunCommitJobWith(storage, fixture.SystemId, 1).Outcome
                        == PortableStorage.CommitJobRunOutcome.Completed
                        && LateLines(storage, fixture, job.JobId).Length == 1
                        && LateQueued(storage) == 0
                        && LateBackups(fixture).Length == 2,
                    "The next Commit writes the line once, and its backup takes the place of the one that waited."
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the line that waited");
            }
        }
    }

    // A full disk at the backup does not hold the next Commit back.
    private static void RunCommitLateDiskFull(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-full", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "commit-backup";
            PortableStorage.FailAfterErrorForTests = stage => new IOException("Disk full.", unchecked((int)0x80070070));
            PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
            options.KeepLease = true;
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = storage.RunCommitJobOnce(fixture.SystemId, options);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.FailAfterErrorForTests = null;
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && run.Job.S3Result.Warnings[0].Contains("Disk full.")
                    && storage.HandCommitJobLeaseBack(fixture.SystemId, run.Job.JobId, CommitJobPageSession),
                "The job ends, and the page has Full Access again. " + run.Message
            );
            fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Second"));
            StartCommitJob(storage, fixture);
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 1).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && LateQueued(storage) == 0,
                "The next Commit completes."
            );
        }
    }

    // The heads cannot be written: the backup and the CSV are, the journal stays, and the next Commit does the heads.
    private static void RunCommitLateHeadsFail(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-heads-held", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            FileStream held = null;
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                if (copy == "heads")
                    held = new FileStream(LateHeadsPath(fixture), FileMode.Open, FileAccess.Read, FileShare.None);
                else if (held != null)
                    held.Dispose();
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
                held.Dispose();
            }
            string first = CommitJobManifestHash(fixture);
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && RecordsJournals(fixture.Shared) == 1
                    && LateBackups(fixture).Length == 2
                    && LateCsvText(fixture) == LateCsvRequested(fixture)
                    && LateLines(storage, fixture, job.JobId).Length == 0,
                "The journal stays, and the backup is made. " + run.Message
            );
            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession)
                    && LateHead(fixture, "current") == first
                    && RecordsJournals(fixture.Shared) == 0,
                "The next opener finishes the heads."
            );
        }
    }

    // Exit during the copies: the job stops before the next copy, gives the lease back and goes on at the next start.
    // The status says meanwhile that the records are there.
    private static void RunCommitLateClosing(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-closing", out storage);
        CommitJobStartupEntry entry = TestStartupEntry("late-closing");
        string before = CommitJobManifestHash(fixture);
        Func<PortableStorage, CommitJobRunner> driven = owner => new CommitJobRunner(owner)
        {
            Options = () => CommitJobOptions(CommitJobClock),
            Startup = entry,
        };
        var reached = new ManualResetEvent(false);
        var go = new ManualResetEvent(false);
        PortableStorage.CommitJob job;
        try
        {
            using (storage)
            {
                job = StartCommitJob(storage, fixture);
                CommitJobRunner runner = driven(storage);
                bool early = false;
                PortableStorage.BeforeCommitJobAuditForTests = id => early = runner.RecordsPublished;
                PortableStorage.BeforeLateCopyForTests = copy =>
                {
                    if (copy != "backup")
                        return;
                    reached.Set();
                    go.WaitOne(30000);
                };
                // Log Off: no page session takes the lease back.
                Assert(runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false), "The runner starts.");
                Assert(reached.WaitOne(60000) && !early, "The job reaches the backup.");
                PortableStorage.BeforeCommitJobAuditForTests = null;
                string shown = runner.StatusText();
                Assert(runner.RecordsPublished, "The Exit question is the one for records that are in place.");
                Assert(
                    Equals(RunnerStatus(runner, fixture.SystemId)["phase"], "marker-clear-pending")
                        && shown.Contains("are in the system folder. R.A.P.T.O.R. is finishing the Commit."),
                    "The status says that the records are there. " + shown
                );
                var closing = new Thread(() =>
                {
                    Thread.Sleep(300);
                    go.Set();
                });
                closing.Start();
                Assert(runner.StopAtCheckpoint(TimeSpan.FromSeconds(60)), "The job stops for Exit.");
                PortableStorage.BeforeLateCopyForTests = null;
                PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    saved.Phase == "paused"
                        && saved.AuditRecorded
                        && !saved.LateCopies.Heads
                        && saved.LateCopies.Backup
                        && saved.LateCopies.Csv
                        && LateBackups(fixture).Length == 1
                        && LateMarker(fixture)
                        && entry.Read() != null,
                    "The copies wait in the job file, and the marker and the startup entry stay."
                );
            }
            using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                CommitJobRunner runner = driven(next);
                // The system folder is not back yet when Windows starts R.A.P.T.O.R.
                Directory.Move(fixture.Shared, fixture.Shared + "-away");
                try
                {
                    Assert(runner.ResumeAtStartup(), "The next start resumes it.");
                    string shown = runner.StatusText();
                    Assert(
                        runner.RecordsPublished && !shown.Contains("is publishing"),
                        "Before its first run the job is known to have its records in place. " + shown
                    );
                    WaitUntil(
                        () => Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "paused"),
                        60,
                        "the resumed job waits for the folder"
                    );
                    Assert(runner.RecordsPublished, "Exit still asks the question for records that are in place.");
                }
                finally
                {
                    Directory.Move(fixture.Shared + "-away", fixture.Shared);
                }
                runner.RetryNow();
                WaitUntil(() => !runner.Active, 60, "the resumed job completes");
                AssertLateDone(next, fixture, job.JobId, before, 2, "After Exit");
            }
        }
        finally
        {
            PortableStorage.BeforeLateCopyForTests = null;
            PortableStorage.BeforeCommitJobAuditForTests = null;
            go.Set();
            entry.Delete();
        }
    }

    // While the copies are written, reads are not held up and leave the journal alone; the reader of the heads waits; the
    // backup queue passes the system by; the heartbeat goes on.
    private static void RunCommitLateReaders(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-readers", out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            Thread status = null;
            string heads = null,
                failed = null;
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                if (copy != "heads")
                    return;
                var reads = new Thread(() =>
                {
                    try
                    {
                        storage.ScanWithJournal(fixture.SystemId, "rules", true);
                        storage.ListEvidenceLocations(fixture.SystemId, null, true);
                        storage.VerifyLatest(fixture.SystemId, "system-1");
                        storage.FinalizePendingBackups();
                        storage.HeartbeatPendingPublications();
                    }
                    catch (Exception error)
                    {
                        failed = error.ToString();
                    }
                });
                reads.Start();
                if (!reads.Join(30000))
                    failed = "A read waited for the copies.";
                if (RecordsJournals(fixture.Shared) != 1)
                    failed = "A read finished the journal of the running job. " + failed;
                status = new Thread(() => heads = storage.ReadCatalogRecoveryStatus(fixture.SystemId));
                status.Start();
                if (status.Join(500))
                    failed = "The reader of the heads did not wait.";
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
            }
            status.Join();
            Assert(
                failed == null && run.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                "Reads and copies do not disturb each other. " + failed + run.Message
            );
            Assert(
                heads.Contains(CommitJobManifestHash(fixture)) && heads.Contains(before),
                "The reader of the heads gets the finished ones. " + heads
            );
            AssertLateDone(storage, fixture, job.JobId, before, 2, "With readers");
        }
    }

    // The foreground Commit keeps its order: no journal and a backup when it answers, and no stop point of the job.
    private static void RunCommitLateForeground(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-foreground", out storage);
        using (storage)
        {
            var stages = new List<string>();
            PortableStorage.StageReachedForTests = stages.Add;
            try
            {
                storage.PublishWorkspace(fixture.SystemId, fixture.Request);
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
            }
            Assert(
                !stages.Any(stage => stage.StartsWith("after-records-"))
                    && RecordsJournals(fixture.Shared) == 0
                    && LateHead(fixture, "current") == CommitJobManifestHash(fixture)
                    && LateBackups(fixture).Length == 2,
                "A foreground Commit writes everything before it answers."
            );
        }
    }
}
