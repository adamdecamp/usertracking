using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// What becomes of a backup or CSV that a background Commit could not write after its COMMIT line
// (PortableCommitLate.cs, PortableCommitLateNote.cs): the queue, a restore, another session's Commit, Log Off, and a
// Commit that stopped before its line. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunCommitLateCases(string parent)
    {
        RunCommitLateQueueAfterTakeover(parent);
        foreach (bool earlierRecords in new[] { false, true })
            RunCommitLateRestore(parent, earlierRecords);
        RunCommitLateQueueOlderThanRecords(parent);
        foreach (string stop in new[] { "manifest-write", "after-records-noted", "publication-manifest-committed" })
            RunCommitLateStoppedTold(parent, stop);
        RunCommitLateStoppedBeforeRecords(parent);
        RunCommitLateRestartBackupFails(parent);
        RunCommitLateFailedThenLost(parent);
        RunCommitLateLineOnce(parent);
        RunCommitLateOlderQueued(parent);
        RunCommitLateResumeMarkerAndSections(parent);
        RunCommitLateEndingAfterPause(parent);
        foreach (string part in new[] { "line", "before", "restart", "unsaved" })
            RunCommitLateBackupTime(parent, part);
        RunCommitLateLogOff(parent);
        foreach (string part in new[] { "plain", "reopened", "after" })
            RunCommitLateFailedSaveCloses(parent, part);
        RunCommitLateTryFromBefore(parent);
    }

    // The backup folder cannot be used from the copy on until the returned action is called.
    private static Action BreakBackupsAt(CommitJobFixture fixture, string copy)
    {
        string folder = LateBackupFolder(fixture);
        PortableStorage.BeforeLateCopyForTests = reached =>
        {
            if (reached != copy || !Directory.Exists(folder))
                return;
            Directory.Move(folder, folder + "-aside");
            File.WriteAllText(folder, "not a folder");
        };
        return () =>
        {
            PortableStorage.BeforeLateCopyForTests = null;
            if (!Directory.Exists(folder + "-aside"))
                return;
            File.Delete(folder);
            Directory.Move(folder + "-aside", folder);
        };
    }

    // A job whose backup failed and whose copies wait in the queue. stopBeforeFinish: the run stops before its finish step.
    private static PortableStorage.CommitJob LateFailedJob(
        PortableStorage storage,
        CommitJobFixture fixture,
        bool stopBeforeFinish
    )
    {
        PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
        Action repair = BreakBackupsAt(fixture, "backup");
        if (stopBeforeFinish)
            PortableStorage.BeforeCommitJobFinishForTests = id =>
            {
                throw new IOException("Synthetic stop.");
            };
        try
        {
            PortableStorage.CommitJobRunResult run = RunCommitJobWith(storage, fixture.SystemId, 0);
            Assert(
                run.Outcome
                    == (
                        stopBeforeFinish
                            ? PortableStorage.CommitJobRunOutcome.Paused
                            : PortableStorage.CommitJobRunOutcome.Completed
                    )
                    && run.Job.LateCopies.Problem == "failed"
                    && LateQueued(storage) == 1,
                "The backup failed and waits. " + run.Message
            );
        }
        finally
        {
            PortableStorage.BeforeCommitJobFinishForTests = null;
            repair();
        }
        return job;
    }

    // Another computer takes over, with the marker's job when there is one, and commits newer records.
    private static void LateOtherCommits(string parent, CommitJobFixture fixture, string jobId)
    {
        using (
            var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, fixture.SystemId + "-o", "m.json"))
        )
        {
            PortableStorage.PendingPublicationMarker marker;
            other.MapReadOnly(fixture.SystemId, fixture.Shared);
            Assert(
                other.TryAcquireLease(
                    fixture.SystemId,
                    CommitJobPageSession,
                    jobId == null
                        ? null
                        : new PortableStorage.PendingPublicationTakeover { JobId = jobId, Reason = "synthetic" },
                    out marker
                ) == PortableStorage.LeaseAcquireOutcome.Acquired
                    && other.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "Another computer takes Full Access."
            );
            other.VerifyLatest(fixture.SystemId, "system-1");
            var request =
                (Dictionary<string, object>)Json.DeserializeObject(CommitTimesUserRequest(fixture, "Newer-Other"));
            request["csv"] = "newer csv";
            other.PublishWorkspace(fixture.SystemId, Encoding.UTF8.GetBytes(Json.Serialize(request)));
            other.ReleaseLease(fixture.SystemId, CommitJobPageSession);
        }
    }

    private static bool LateNewestBackupHas(PortableStorage storage, CommitJobFixture fixture, string text)
    {
        return Json.Serialize(LateBackupDatabase(storage, LateBackups(fixture).OrderBy(path => path).Last()))
            .Contains(text);
    }

    // The backup failed, the job stopped before its end, and another computer committed since: after the restart the
    // older copies are not queued again.
    private static void RunCommitLateQueueAfterTakeover(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-requeue", out storage);
        PortableStorage.CommitJob job;
        using (storage)
            job = LateFailedJob(storage, fixture, true);
        LateOtherCommits(parent, fixture, job.JobId);
        int backups = LateBackups(fixture).Length;
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJobRunResult run = RunCommitJobWith(next, fixture.SystemId, 5);
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && LateQueued(next) == 0
                    && run.Job.S3Result.WarningCount == 1
                    && run.Job.S3Result.Warnings.Single().Contains("another session took Full Access"),
                "The job ends, queues nothing, and its warning promises no other try. " + run.Message
            );
            next.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession);
            next.VerifyLatest(fixture.SystemId, "system-1");
            next.FinalizePendingBackups();
            Assert(
                LateBackups(fixture).Length == backups
                    && LateNewestBackupHas(next, fixture, "Newer-Other")
                    && LateCsvText(fixture) == "newer csv",
                "The newest backup and the CSV stay those of the other computer."
            );
            string[] lines = LateLines(next, fixture, job.JobId);
            Assert(
                lines.Length == 2
                    && lines.Count(line =>
                        line.Contains("tries again on this computer while it is open and these records are in place")
                    ) == 1
                    && lines.Count(line => line.Contains("because another session took Full Access")) == 1,
                "The audit log promised another try, and a second line takes that back. " + String.Join(" | ", lines)
            );
        }

        // Nobody came in between: the same restart queues them, and they are written.
        fixture = NewCommitJobFixture(parent, "late-requeue-own", out storage);
        using (storage)
            LateFailedJob(storage, fixture, true);
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            Assert(
                RunCommitJobWith(next, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && LateQueued(next) == 1,
                "Without a take-over the copies wait again."
            );
            next.FinalizePendingBackups();
            Assert(
                LateQueued(next) == 0
                    && LateNewestBackupHas(next, fixture, fixture.Filenames[0])
                    && LateCsvText(fixture) == LateCsvRequested(fixture),
                "They are written."
            );
        }
    }

    // A restore while a failed backup waits: the replaced records do not become the newest backup.
    private static void RunCommitLateRestore(string parent, bool earlierRecords)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(
            parent,
            "late-restore" + (earlierRecords ? "-earlier" : ""),
            out storage
        );
        using (storage)
        {
            string first = Path.GetFileName(LateBackups(fixture).Single()),
                before = CommitJobManifestHash(fixture);
            LateFailedJob(storage, fixture, false);
            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "The page has Full Access again."
            );
            if (earlierRecords)
                storage.RestorePreviousCatalog(fixture.SystemId, before);
            else
                storage.Restore(fixture.SystemId, "system-1", first);
            Assert(LateQueued(storage) == 0, "The restore takes the waiting backup out of the queue.");
            int backups = LateBackups(fixture).Length;
            storage.FinalizePendingBackups();
            Assert(
                LateBackups(fixture).Length == backups
                    && !storage.ReadManifest(fixture.SystemId).Contains(fixture.Filenames[0])
                    && LateCsvText(fixture) == "initial",
                "The replaced records are written neither to a new backup nor to the CSV."
            );
            Assert(
                earlierRecords || !LateNewestBackupHas(storage, fixture, fixture.Filenames[0]),
                "The newest backup has the restored records."
            );
        }
    }

    // The job ended and gave the lease up; another computer commits before the queue tries again.
    private static void RunCommitLateQueueOlderThanRecords(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-superseded", out storage);
        using (storage)
        {
            LateFailedJob(storage, fixture, false);
            LateOtherCommits(parent, fixture, null);
            int backups = LateBackups(fixture).Length;
            storage.FinalizePendingBackups();
            Assert(
                LateQueued(storage) == 0
                    && LateBackups(fixture).Length == backups
                    && LateNewestBackupHas(storage, fixture, "Newer-Other")
                    && LateCsvText(fixture) == "newer csv",
                "The queue drops a backup whose records are no longer in place."
            );
        }
    }

    // The records are written, then R.A.P.T.O.R. stops before the COMMIT line and another session takes over: the job
    // ends as stopped, and its message and the audit log say that the backup is missing.
    private static void RunCommitLateStoppedTold(string parent, string stop)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-told-" + stop.Length, out storage);
        PortableStorage.CommitJob job;
        using (storage)
        {
            job = StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = stop;
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 0).Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && PortableStorage.FailAfterStageForTests == null,
                stop + ": the job pauses."
            );
        }
        MoveCommitJobFence(fixture);
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJobRunResult run = RunCommitJobWith(next, fixture.SystemId, 5);
            string line = LateLines(next, fixture, job.JobId).SingleOrDefault();
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && ReadOnlySeesCommit(fixture)
                    && LateBackups(fixture).Length == 1
                    && LateQueued(next) == 0
                    && run.Message.Contains(
                        " The records were committed, but not all of the backup and the daily CSV were written. Your changes are kept"
                    )
                    && line != null
                    && line.Contains("because the Commit stopped before that"),
                stop + ": the operator and the audit log are told. " + run.Message + " | " + line
            );
            // A stop between the line and the save of the job: the next run writes no second line.
            PortableStorage.CommitJob saved = next.LoadCommitJob(fixture.SystemId).Job;
            Assert(
                saved.LateCopies.Problem == "stopped" && saved.LateCopies.Told,
                stop + ": the job file says so too."
            );
            saved.Phase = "paused";
            saved.LateCopies.Backup = true;
            saved.LateCopies.Problem = "";
            saved.LateCopies.Told = false;
            next.SaveCommitJob(saved);
            Assert(
                RunCommitJobWith(next, fixture.SystemId, 10).Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && LateLines(next, fixture, job.JobId).Length == 1,
                stop + ": one line."
            );
            AssertCommitAuditChain(next, fixture.SystemId, stop);
        }
    }

    // A job that stopped before it wrote its records, or had none to write, says nothing of a backup.
    private static void RunCommitLateStoppedBeforeRecords(string parent)
    {
        foreach (bool unchanged in new[] { false, true })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(
                parent,
                "late-untold" + (unchanged ? "-same" : ""),
                out storage
            );
            using (storage)
            {
                if (unchanged)
                {
                    StartCommitJob(storage, fixture);
                    RunCommitJobWith(storage, fixture.SystemId, 0);
                    storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession);
                    fixture.Request = Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", Json.DeserializeObject(storage.ReadManifest(fixture.SystemId)) },
                                { "csv", LateCsvRequested(fixture) },
                            }
                        )
                    );
                }
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                PortableStorage.BeforeCommitJobPublishForTests = id =>
                {
                    throw new IOException("Synthetic stop.");
                };
                try
                {
                    RunCommitJobWith(storage, fixture.SystemId, 0);
                }
                finally
                {
                    PortableStorage.BeforeCommitJobPublishForTests = null;
                }
                MoveCommitJobFence(fixture);
                PortableStorage.CommitJobRunResult run = RunCommitJobWith(storage, fixture.SystemId, 5);
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                        && !run.Message.Contains("were committed")
                        && LateLines(storage, fixture, job.JobId).Length == 0,
                    "Nothing is said of a backup. " + run.Message
                );
            }
        }
    }

    // After a restart nobody has opened the system, so its start-up checks have not run. The backup that failed is
    // tried again all the same, as the warning and the audit line say.
    private static void RunCommitLateRestartBackupFails(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-restart-failed", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "after-records-heads";
            RunCommitJobWith(storage, fixture.SystemId, 0);
        }
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            Action repair = BreakBackupsAt(fixture, "backup");
            PortableStorage.CommitJobRunResult run;
            bool refused = false;
            try
            {
                run = RunCommitJobWith(next, fixture.SystemId, 5);
                try
                {
                    next.FinalizePendingBackups();
                }
                catch (Exception)
                {
                    refused = true;
                }
            }
            finally
            {
                repair();
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && LateQueued(next) == 1
                    && refused
                    && !next.StartChecksAllowWrites(fixture.SystemId),
                "The backup waits, and closing is told that it could not be written. " + run.Message
            );
            next.FinalizePendingBackups();
            Assert(
                LateQueued(next) == 0
                    && LateBackups(fixture).Length == 2
                    && LateCsvText(fixture) == LateCsvRequested(fixture),
                "The queue makes it although nobody opened the system."
            );
        }
    }

    // The backup fails and the lease is lost before the CSV: only the warning that is true stays.
    private static void RunCommitLateFailedThenLost(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-both", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            Action repair = BreakBackupsAt(fixture, "backup"),
                move = () => MoveCommitJobFence(fixture);
            Action<string> broken = PortableStorage.BeforeLateCopyForTests;
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                broken(copy);
                if (copy == "csv")
                    move();
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                repair();
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && LateQueued(storage) == 0
                    && run.Job.S3Result.WarningCount == 1
                    && run.Job.S3Result.Warnings.Single().Contains("another session took Full Access")
                    && LateLines(storage, fixture, job.JobId).Single().Contains("another session took Full Access"),
                "One warning and one line, and no other try is promised. "
                    + String.Join(" | ", run.Job.S3Result.Warnings)
            );
        }
    }

    // A stop between the line about the copies and the save of the job file: the line is there once.
    private static void RunCommitLateLineOnce(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-line-once", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = LateFailedJob(storage, fixture, true),
                saved = storage.LoadCommitJob(fixture.SystemId).Job;
            Assert(saved.LateCopies.Told, "The line is written.");
            saved.LateCopies.Told = false;
            storage.SaveCommitJob(saved);
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && LateLines(storage, fixture, job.JobId).Length == 1,
                "The next run writes no second line."
            );
        }
    }

    // A backup that waited from before: the queue leaves it alone during the copies; a lost lease drops it; when its
    // retry at the end of a job fails, the job completes.
    private static void RunCommitLateOlderQueued(string parent)
    {
        foreach (string part in new[] { "readers", "lost", "fails" })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, "late-older-" + part, out storage);
            using (storage)
            {
                var older =
                    (Dictionary<string, object>)
                        ((Dictionary<string, object>)Json.DeserializeObject(CommitTimesUserRequest(fixture, "Older")))[
                            "database"
                        ];
                Action queue = () =>
                    InvokePrivate(storage, "QueueBackup", fixture.SystemId, older, Encoding.UTF8.GetBytes("older csv"));
                StartCommitJob(storage, fixture);
                queue();
                string seen = "";
                Action repair = null;
                PortableStorage.BeforeLateCopyForTests = copy =>
                {
                    if (copy != "backup")
                        return;
                    if (part == "readers")
                    {
                        // The timer and the exit run on other threads.
                        var flush = new Thread(storage.FinalizePendingBackups);
                        flush.Start();
                        flush.Join();
                        seen = LateQueued(storage) + " " + LateBackups(fixture).Length + " " + LateCsvText(fixture);
                    }
                    if (part == "lost")
                        MoveCommitJobFence(fixture);
                };
                if (part == "fails")
                    PortableStorage.BeforeCommitJobFinishForTests = id =>
                    {
                        queue();
                        repair = BreakBackupsAt(fixture, "now");
                        PortableStorage.BeforeLateCopyForTests("now");
                    };
                PortableStorage.CommitJobRunResult run;
                try
                {
                    run = RunCommitJobWith(storage, fixture.SystemId, 0);
                }
                finally
                {
                    PortableStorage.BeforeLateCopyForTests = null;
                    PortableStorage.BeforeCommitJobFinishForTests = null;
                    if (repair != null)
                        repair();
                }
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && (part != "readers" || seen == "1 1 initial")
                        && LateQueued(storage) == (part == "fails" ? 1 : 0)
                        && LateBackups(fixture).Length == (part == "lost" ? 1 : 2)
                        && LateCsvText(fixture) == (part == "lost" ? "initial" : LateCsvRequested(fixture)),
                    part + ": the older backup is not written and holds nothing up. " + seen + " " + run.Message
                );
            }
        }
    }

    // After a restart the marker is kept fresh during the copies. And once the heads are done, a section that the Commit
    // replaced is gone.
    private static void RunCommitLateResumeMarkerAndSections(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-marker", out storage);
        string shards = Path.Combine(fixture.Shared, "System", "Database Shards"),
            markerPath = Path.Combine(fixture.Shared, "System", PortableStorage.PendingPublicationFilename);
        Func<string[]> sections = () => Directory.GetFiles(shards, "org-*.json").Select(Path.GetFileName).ToArray();
        string[] before = sections(),
            noted = null;
        using (storage)
        {
            // The heads name the last two records, so the sections of the first ones go with the third.
            fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Zero"));
            storage.PublishWorkspace(fixture.SystemId, fixture.Request);
            fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "One"));
            StartCommitJob(storage, fixture);
            PortableStorage.BeforeLateCopyForTests = copy => noted = noted ?? sections();
            PortableStorage.FailAfterStageForTests = "after-records-heads";
            RunCommitJobWith(storage, fixture.SystemId, 0);
            PortableStorage.BeforeLateCopyForTests = null;
        }
        string[] replaced = before.Except(sections()).ToArray();
        Assert(
            before.Length > 0 && replaced.Length > 0 && replaced.All(name => noted.Contains(name)),
            "The replaced sections stay until the heads are done, and are then removed. " + String.Join(", ", before)
        );
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            next.MapForCommitJob(fixture.SystemId, fixture.Shared);
            string first = null,
                second = null;
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                if (copy != "backup")
                    return;
                first = File.ReadAllText(markerPath);
                Thread.Sleep(50);
                next.HeartbeatPendingPublications();
                second = File.ReadAllText(markerPath);
            };
            try
            {
                Assert(
                    RunCommitJobWith(next, fixture.SystemId, 5).Outcome
                        == PortableStorage.CommitJobRunOutcome.Completed,
                    "The job completes."
                );
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
            }
            Func<string, object> beat = text =>
                ((Dictionary<string, object>)Json.DeserializeObject(text))["heartbeatUtc"];
            Assert(!Equals(beat(first), beat(second)), "The resumed job keeps its marker fresh. " + second);
        }
    }

    // The job pauses among its copies and goes on in the same launcher: the next COMMIT line tells the times of both runs.
    private static void RunCommitLateEndingAfterPause(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-ending", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "commit-backup")
                    Thread.Sleep(1200);
            };
            PortableStorage.FailAfterStageForTests = "after-records-backup";
            try
            {
                Assert(
                    RunCommitJobWith(storage, fixture.SystemId, 0).Outcome
                        == PortableStorage.CommitJobRunOutcome.Paused,
                    "The job pauses after the backup."
                );
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "The job completes."
            );
            fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Second"));
            PortableStorage.CommitJob second = StartCommitJob(storage, fixture);
            RunCommitJobWith(storage, fixture.SystemId, 6);
            string plain,
                line = CommitJobAuditLines(storage, fixture.SystemId, second.JobId).Single();
            var times = CommitTimesOf(line, out plain);
            Assert(
                times.Groups["backup"].Success
                    && CommitSeconds(times.Groups["backup"].Value) >= 1.2
                    && times.Groups["late"].Value == "6",
                "The backup of the first run and the CSV of the second are told together. " + line
            );
        }
    }

    // The status has the time of the backup when the Commit paused in between: at its COMMIT line, before the backup, in
    // another launcher after it, and when that one finds the backup made but not noted.
    private static void RunCommitLateBackupTime(string parent, string part)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "late-time-" + part, out storage);
        CommitJobStartupEntry entry = TestStartupEntry("late-time-" + part);
        bool restart = part == "restart" || part == "unsaved";
        Func<PortableStorage, CommitJobRunner> driven = owner => new CommitJobRunner(owner)
        {
            Options = () =>
                new PortableStorage.CommitJobWorkerOptions
                {
                    SlotWait = TimeSpan.FromSeconds(5),
                    RetryDelay = attempt => TimeSpan.FromSeconds(1),
                },
            Startup = entry,
        };
        PortableStorage next = null;
        try
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            int stops = 0;
            Action<string> once = reached =>
            {
                if (stops++ == 0)
                    throw new IOException("Synthetic stop.");
            };
            if (part == "line")
                PortableStorage.BeforeCommitJobAuditForTests = once;
            if (part == "before")
                PortableStorage.BeforeLateCopyForTests = copy =>
                {
                    if (copy == "backup")
                        once(copy);
                };
            CommitJobRunner runner;
            if (restart)
            {
                PortableStorage.FailAfterStageForTests = "after-records-backup";
                RunCommitJobWith(storage, fixture.SystemId, 0);
                if (part == "unsaved")
                {
                    PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
                    Assert(saved.LateCopies.BackupUtc != "", "The job file has the time.");
                    saved.LateCopies.Backup = true;
                    saved.LateCopies.BackupUtc = "";
                    storage.SaveCommitJob(saved);
                }
                storage.Dispose();
                next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache);
                runner = driven(next);
                Assert(runner.ResumeAtStartup(), "The next start resumes the job.");
            }
            else
            {
                runner = driven(storage);
                Assert(runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false), "The runner starts.");
            }
            WaitUntil(() => !runner.Active, 60, "the job ends");
            Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId);
            var summary = (Dictionary<string, object>)status["summary"];
            object shown;
            summary.TryGetValue("backup", out shown);
            string made = LateBackups(fixture).OrderBy(path => path).Last();
            Assert(
                Equals(status["outcome"], "completed")
                    && (restart || stops > 1)
                    && LateBackups(fixture).Length == 2
                    && Equals(shown, LateBackupCreated(next ?? storage, made)),
                part + ": the status has the time of the backup. " + Json.Serialize(status)
            );
        }
        finally
        {
            PortableStorage.BeforeCommitJobAuditForTests = null;
            PortableStorage.BeforeLateCopyForTests = null;
            PortableStorage.FailAfterStageForTests = null;
            if (next != null)
                next.Dispose();
            storage.Dispose();
            entry.Delete();
        }
    }

    private static string LateBackupCreated(PortableStorage storage, string path)
    {
        var envelope =
            (Dictionary<string, object>)
                typeof(PortableStorage)
                    .GetMethod("VerifySnapshot", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(storage, new object[] { path });
        return (string)envelope["created"];
    }

    // The browser is closed, the launcher tries the backups with nothing waiting, and the page comes back.
    private static void CloseAndReopenBrowser(TrackerContext context)
    {
        RawLauncherRequest(context, "POST", "/api/browser-closing", new byte[0], true, true);
        FinishLateTry(context, "with nothing waiting");
        RawLauncherRequest(context, "POST", "/api/activity", new byte[0], true, true);
        Assert(TrackerMember(context, "shutdownRequestedUtc") == null, "The page cancels the closing.");
    }

    // Under the lock of the launcher, which writes that a try has ended and how it ended one after the other.
    private static bool LateTryRuns(TrackerContext context)
    {
        lock (TrackerMember(context, "lifecycleGate"))
            return (bool)TrackerMember(context, "shutdownFinalizationActive");
    }

    // One tick of the launcher, and the try that it started, if any.
    private static void FinishLateTry(TrackerContext context, string what)
    {
        TrackerMember(context, "EvaluateLifecycle");
        WaitUntil(() => !LateTryRuns(context), 60, "the try " + what);
    }

    private static bool LateCloses(TrackerContext context, string reason)
    {
        return TrackerContext.ShutdownShouldExit(
            reason,
            TimeSpan.FromHours(1),
            false,
            (bool)TrackerMember(context, "backupClean"),
            (bool)TrackerMember(context, "shutdownFinalizationComplete"),
            true
        );
    }

    // The page tells that its last save failed, with no backup waiting: R.A.P.T.O.R. closes all the same, also when the
    // browser was closed and opened again before, and when the launcher had finished its tries already.
    private static void RunCommitLateFailedSaveCloses(string parent, string part)
    {
        string root = Path.Combine(parent, "late-save-" + part);
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            SetTrackerField(context, "exitStarted", 1);
            string reason = part == "after" ? "browser-closed" : "operator-logoff";
            if (part == "reopened")
                CloseAndReopenBrowser(context);
            if (part == "after")
            {
                RawLauncherRequest(context, "POST", "/api/browser-closing", new byte[0], true, true);
                FinishLateTry(context, "before the save failed");
            }
            else
                RawLauncherRequest(context, "POST", "/api/logoff", new byte[0], true, true);
            RawLauncherRequest(context, "POST", "/api/backup-failed", new byte[0], true, true);
            RawLauncherRequest(context, "POST", "/api/shutdown-ready", new byte[0], true, true);
            Assert(!LateCloses(context, reason), part + ": one more try comes first.");
            FinishLateTry(context, "after the save failed");
            Assert(LateCloses(context, reason), part + ": R.A.P.T.O.R. closes.");
        }
        finally
        {
            context.StopE2E();
        }
    }

    // A try that still runs when the page comes back says nothing about the next closing.
    private static void RunCommitLateTryFromBefore(string parent)
    {
        string root = Path.Combine(parent, "late-try-before");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)TrackerMember(context, "storage");
            storage.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));
            SetTrackerField(context, "exitStarted", 1);
            BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(PortableStorage)
                .GetMethod("QueueBackup", hidden)
                .Invoke(storage, new object[] { "e2e-system", null, Encoding.UTF8.GetBytes("csv") });
            lock (typeof(PortableStorage).GetMethod("RootLock", hidden).Invoke(storage, new object[] { "e2e-system" }))
            {
                RawLauncherRequest(context, "POST", "/api/browser-closing", new byte[0], true, true);
                TrackerMember(context, "EvaluateLifecycle");
                RawLauncherRequest(context, "POST", "/api/activity", new byte[0], true, true);
                Assert(
                    (bool)TrackerMember(context, "shutdownFinalizationActive"),
                    "The try waits while the page comes back."
                );
            }
            WaitUntil(() => !LateTryRuns(context), 60, "the earlier try");
            Assert(
                !(bool)TrackerMember(context, "shutdownFinalizationComplete"),
                "It does not count for the next closing."
            );
        }
        finally
        {
            context.StopE2E();
        }
    }

    // Log Off with a background Commit whose backup fails: R.A.P.T.O.R. tries again and closes once it is written, and
    // closes without it when the folder stays unusable. So it does after the browser was closed and opened again. A sleep
    // between two tries does not use up the time.
    private static void RunCommitLateLogOff(string parent)
    {
        Assert(
            LauncherPolicy.FinalizationDue(1, TimeSpan.Zero)
                && !LauncherPolicy.FinalizationDue(2, TimeSpan.FromSeconds(29))
                && LauncherPolicy.FinalizationDue(200, TimeSpan.FromSeconds(30)),
            "Two tries at once, then one every 30 seconds."
        );
        foreach (bool repaired in new[] { true, false })
        foreach (bool reopened in new[] { false, true })
        {
            string root = Path.Combine(
                parent,
                "late-logoff" + (repaired ? "" : "-never") + (reopened ? "-reopened" : "")
            );
            Directory.CreateDirectory(root);
            var context = new TrackerContext(root);
            var fixture = new CommitJobFixture { SystemId = "e2e-system", Shared = Path.Combine(root, "mapped") };
            Action repair = null;
            try
            {
                var storage = (PortableStorage)TrackerMember(context, "storage");
                storage.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));
                SetTrackerField(context, "exitStarted", 1);
                if (reopened)
                    CloseAndReopenBrowser(context);
                repair = BreakBackupsAt(fixture, "backup");
                string started = RawLauncherRequest(
                    context,
                    "POST",
                    "/api/storage/e2e-system/commit-start",
                    Encoding.UTF8.GetBytes(CommitJobBody("second@example.test")),
                    true,
                    true
                );
                Assert(started.StartsWith("HTTP/1.1 202", StringComparison.Ordinal), "The Commit starts. " + started);
                RawLauncherRequest(context, "POST", "/api/logoff", new byte[0], true, true);
                RawLauncherRequest(context, "POST", "/api/shutdown-ready", new byte[0], true, true);
                var runner = (CommitJobRunner)TrackerMember(context, "CommitJobs");
                WaitUntil(() => !runner.Active, 90, "the job ends");
                Func<int> tries = () => (int)TrackerMember(context, "shutdownFinalizationAttempts");
                Func<bool> closes = () =>
                    TrackerContext.ShutdownShouldExit(
                        "operator-logoff",
                        TimeSpan.FromMinutes(1),
                        runner.Active,
                        (bool)TrackerMember(context, "backupClean"),
                        (bool)TrackerMember(context, "shutdownFinalizationComplete"),
                        true
                    );
                Action<int> tick = least =>
                    WaitUntil(
                        () =>
                        {
                            TrackerMember(context, "EvaluateLifecycle");
                            return tries() >= least && !LateTryRuns(context);
                        },
                        60,
                        "try " + least + " at the backup"
                    );
                tick(2);
                Assert(LateQueued(storage) == 1 && !closes(), "Two tries failed, and R.A.P.T.O.R. stays open.");
                TrackerMember(context, "EvaluateLifecycle");
                Assert(tries() == 2, "The next try waits for 30 seconds.");
                Action<int, int> tickAfter = (seconds, least) =>
                {
                    SetTrackerField(context, "finalizationTriedUtc", DateTime.UtcNow.AddSeconds(-seconds));
                    tick(least);
                };
                if (repaired)
                {
                    repair();
                    tickAfter(31, 3);
                }
                else
                {
                    SetTrackerField(context, "shutdownRequestedUtc", (DateTime?)DateTime.UtcNow.AddHours(-4));
                    tickAfter(3 * 3600, 3);
                    Assert(!closes(), "The computer slept for hours: R.A.P.T.O.R. goes on trying.");
                    tickAfter(31, 4);
                    Assert(!closes(), "The tries have not failed for 2 minutes yet.");
                    tickAfter(31, 5);
                }
                Assert(
                    closes()
                        && LateQueued(storage) == (repaired ? 0 : 1)
                        && (!repaired || LateBackups(fixture).Length == 2),
                    repaired ? "The backup is written and R.A.P.T.O.R. closes." : "R.A.P.T.O.R. closes without it."
                );
            }
            finally
            {
                if (repair != null)
                    repair();
                PortableStorage.BeforeLateCopyForTests = null;
                context.StopE2E();
            }
        }
    }
}
