using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// Editing during the late copies of a background Commit (PortableCommitEarlyEditing.cs): restarts, pauses, lost leases,
// damaged job files, and the writes to the system folder. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunEarlyEditingCases(string parent)
    {
        RunEarlyEditingWrites(parent);
        foreach (string stop in new[] { "after-records-noted", "after-records-heads", "after-records-backup" })
            RunEarlyEditingRestart(parent, stop);
        RunEarlyEditingTakenOver(parent);
        RunEarlyEditingLockClosed(parent);
        RunEarlyEditingFenceUnread(parent);
        RunEarlyEditingPageGoneWhilePaused(parent);
        RunEarlyEditingUnreadableJob(parent);
        RunEarlyEditingResumed(parent);
        RunEarlyEditingAuditLines(parent);
    }

    private static CommitJobRunner EarlyRunner(PortableStorage storage)
    {
        return new CommitJobRunner(storage) { Startup = TestStartupEntry("early-editing") };
    }

    private static string EarlySave(PortableStorage storage, CommitJobFixture fixture, string last)
    {
        return storage.SaveSystemState(fixture.SystemId, Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, last)));
    }

    private static bool InBackups(PortableStorage storage, CommitJobFixture fixture, string text)
    {
        return LateBackups(fixture).Any(path => Json.Serialize(LateBackupDatabase(storage, path)).Contains(text));
    }

    private static object EarlyLease(PortableStorage storage, CommitJobFixture fixture)
    {
        return (
            (System.Collections.IDictionary)
                typeof(PortableStorage)
                    .GetField("heldLeases", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(storage)
        )[fixture.SystemId];
    }

    // The same Commit with editing off and on: the same writes in the same order, and one more read of the fence.
    private static void RunEarlyEditingWrites(string parent)
    {
        var writes = new List<string>();
        var reads = new List<int>();
        foreach (bool on in new[] { false, true })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, "early-w-" + (on ? "on" : "no"), out storage);
            using (storage)
            {
                PortableStorage.EditDuringCopiesForTests = on;
                // One write after the other, so that the order can be compared.
                PortableStorage.CommitSideBySideForTests = false;
                bool editing = false;
                PortableStorage.BeforeLateCopyForTests = copy =>
                    editing |= storage.HoldsLease(fixture.SystemId, CommitJobPageSession);
                string[] touched;
                try
                {
                    PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                    CommitJobRunner runner = EarlyRunner(storage);
                    ShareTouchProbe.Start();
                    runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                    WaitUntil(() => !runner.Active, 60, "the Commit ends");
                }
                finally
                {
                    touched = ShareTouchProbe.Stop(fixture.Shared);
                    PortableStorage.BeforeLateCopyForTests = null;
                    PortableStorage.EditDuringCopiesForTests = null;
                    PortableStorage.CommitSideBySideForTests = null;
                }
                Assert(
                    editing == on && storage.HoldsLease(fixture.SystemId, CommitJobPageSession),
                    "The page edits during the copies only with the switch on, and after the Commit both ways."
                );
                // Names with a hash, a time or a random part differ from run to run.
                string[] changes = touched
                    .Where(item => !item.StartsWith("fence-read ") && !item.Contains("-read "))
                    .Select(item => item.Split(' ')[0] + " " + Path.GetExtension(item))
                    .ToArray();
                writes.Add(changes.Length + ": " + String.Join(", ", changes));
                reads.Add(touched.Count(item => item.StartsWith("fence-read ")));
            }
        }
        Assert(writes[0] == writes[1], "Editing adds no write. " + String.Join("\n", writes));
        // One more at the release, and one fewer at the end, where the page has the lease already.
        Assert(reads[0] == reads[1], "Nor a read of the fence: " + String.Join(", ", reads));
        Console.WriteLine("Commit with editing off and on: " + writes[0].Split(':')[0] + " operations, " + reads[0]);
    }

    // R.A.P.T.O.R. stops just before or just after the release, or after a copy, with an edit saved meanwhile. The next
    // start makes the copies of the Commit, and the edit waits for the one after.
    private static void RunEarlyEditingRestart(string parent, string stop)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-" + stop.Substring(14), out storage);
        string before = CommitJobManifestHash(fixture);
        bool released = stop != "after-records-noted";
        PortableStorage.CommitJob job;
        using (storage)
        {
            job = StartCommitJob(storage, fixture);
            CommitJobRunner runner = EarlyRunner(storage);
            PortableStorage.FailAfterStageForTests = stop;
            try
            {
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                WaitUntil(
                    () => Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "paused"),
                    60,
                    stop + ": the job stops"
                );
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                runner.EditingAllowed(fixture.SystemId, CommitJobPageSession) == released
                    && storage.HoldsLease(fixture.SystemId, CommitJobPageSession) == released,
                stop + ": the page edits only after the release, also while the copies are tried again."
            );
            if (released)
                EarlySave(storage, fixture, "Early-Edit");
            runner.StopAtCheckpoint(TimeSpan.FromSeconds(30));
            Assert(EarlyLease(storage, fixture) == null, stop + ": the lock file is closed.");
        }
        string written = CommitJobManifestHash(fixture);
        using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            CommitJobRunner runner = EarlyRunner(next);
            Assert(runner.ResumeAtStartup(), stop + ": the next start resumes the Commit.");
            bool editing = false;
            WaitUntil(
                () =>
                {
                    editing |= runner.EditingReleased;
                    return !runner.Active;
                },
                60,
                stop + ": the Commit ends"
            );
            Assert(!editing, "A resumed Commit lets nobody edit before its end.");
            AssertLateDone(next, fixture, job.JobId, before, 2, stop);
            if (!released)
            {
                Assert(CommitJobManifestHash(fixture) == written, stop + ": the records are not written again.");
                return;
            }
            Assert(
                !InBackups(next, fixture, "Early-Edit")
                    && !next.ReadManifest(fixture.SystemId).Contains("Early-Edit")
                    && next.LocalWorkspaceInfo(fixture.SystemId).Contains("\"dirty\":true"),
                stop + ": the edit is in no copy, and waits."
            );
            Assert(
                next.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession)
                    && next.ReadWorkingManifest(fixture.SystemId).Contains("Early-Edit"),
                stop + ": the page finds its edit."
            );
            fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Early-Edit"));
            StartCommitJob(next, fixture);
            Assert(
                RunCommitJobWith(next, fixture.SystemId, 5).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && next.ReadManifest(fixture.SystemId).Contains("Early-Edit")
                    && InBackups(next, fixture, "Early-Edit"),
                stop + ": the next Commit takes it."
            );
        }
    }

    // Another computer takes Full Access over during the copies, with an edit waiting here.
    private static void RunEarlyEditingTakenOver(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-taken", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CommitJobRunner runner = EarlyRunner(storage);
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                if (copy != "backup")
                    return;
                EarlySave(storage, fixture, "Early-Edit");
                MoveCommitJobFence(fixture);
            };
            try
            {
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                WaitUntil(() => !runner.Active, 60, "the Commit ends");
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
            }
            Dictionary<string, object> shown = RunnerStatus(runner, fixture.SystemId);
            Assert(
                Equals(shown["outcome"], "completed")
                    && Json.Serialize(shown["warnings"]).Contains("another session took Full Access")
                    && LateBackups(fixture).Length == 1,
                "No more copies are written, and the operator is told. " + Json.Serialize(shown)
            );
            Assert(
                storage.HoldsLease(fixture.SystemId, CommitJobPageSession)
                    && !storage.OwnsLease(fixture.SystemId, CommitJobPageSession)
                    && storage.RenewLeaseJson(fixture.SystemId, CommitJobPageSession).Contains("\"lost\""),
                "The page is warned, and everything that writes the system folder is refused."
            );
            EarlySave(storage, fixture, "Early-Edit-2");
            Assert(
                storage.ReadWorkingManifest(fixture.SystemId).Contains("Early-Edit-2")
                    && !storage.ReadManifest(fixture.SystemId).Contains("Early-Edit"),
                "The edits stay on this computer."
            );
        }
    }

    // The lock file closes during a sleep while the copies are paused: nobody edits until the next run has the lease.
    private static void RunEarlyEditingLockClosed(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-lock", out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CommitJobRunner runner = EarlyRunner(storage);
            var editing = new List<bool>();
            bool paused = false;
            PortableStorage.BeforeLateCopyForTests = copy =>
            {
                lock (editing)
                    editing.Add(runner.EditingAllowed(fixture.SystemId, CommitJobPageSession));
                if (copy != "backup" || paused)
                    return;
                paused = true;
                throw new IOException("Synthetic network error.");
            };
            try
            {
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                WaitUntil(
                    () => Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "paused"),
                    60,
                    "the copies pause"
                );
                EarlySave(storage, fixture, "Early-Edit");
                object lease = EarlyLease(storage, fixture);
                ((FileStream)lease.GetType().GetField("Stream").GetValue(lease)).Dispose();
                Assert(!runner.RecheckAfterResume(), "The check after the sleep finds the lock file closed.");
                WaitUntil(() => !runner.Active, 60, "the Commit ends");
            }
            finally
            {
                PortableStorage.BeforeLateCopyForTests = null;
            }
            Assert(
                editing.SequenceEqual(new[] { true, true, true, true }),
                "The next run takes the lease again and lets the page edit again. " + Json.Serialize(editing)
            );
            AssertLateDone(storage, fixture, job.JobId, before, 2, "A lock file closed during the copies");
            Assert(
                storage.OwnsLease(fixture.SystemId, CommitJobPageSession) && !InBackups(storage, fixture, "Early-Edit"),
                "The page has Full Access at the end, and its edit waits."
            );

            // Whoever holds the lease, a closed lock file closes it whole.
            job = StartCommitJob(storage, fixture);
            Assert(
                storage.LetPageEditDuringCopies(fixture.SystemId, job.JobId, CommitJobPageSession)
                    && !storage.LetPageEditDuringCopies(fixture.SystemId, job.JobId, "another-session"),
                "Only the page that started the Commit is let edit."
            );
            storage.CloseCommitJobLease(fixture.SystemId, "another-job");
            Assert(EarlyLease(storage, fixture) != null, "Another job closes nothing.");
            storage.CloseCommitJobLease(fixture.SystemId, job.JobId);
            Assert(EarlyLease(storage, fixture) == null, "The job closes the lease, and the page has none.");
        }
    }

    // The record of Full Access cannot be read at the release: view-only goes on, the copies pause, and the next run
    // releases.
    private static void RunEarlyEditingFenceUnread(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-unread", out storage);
        string before = CommitJobManifestHash(fixture),
            fence = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CommitJobRunner runner = EarlyRunner(storage);
            PortableStorage.AfterCommitJobAuditForTests = id => File.Move(fence, fence + ".away");
            var editing = new List<bool>();
            PortableStorage.BeforeLateCopyForTests = copy =>
                editing.Add(storage.HoldsLease(fixture.SystemId, CommitJobPageSession));
            try
            {
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                WaitUntil(
                    () => Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "paused"),
                    60,
                    "the copies pause"
                );
                Assert(
                    !storage.HoldsLease(fixture.SystemId, CommitJobPageSession) && !runner.EditingReleased,
                    "The page may not edit."
                );
                File.Move(fence + ".away", fence);
                runner.RetryNow();
                WaitUntil(() => !runner.Active, 60, "the Commit ends");
            }
            finally
            {
                PortableStorage.AfterCommitJobAuditForTests = null;
                PortableStorage.BeforeLateCopyForTests = null;
            }
            Assert(
                editing.SequenceEqual(new[] { false, true, true, true }),
                "The next run releases before its first copy. " + Json.Serialize(editing)
            );
            AssertLateDone(storage, fixture, job.JobId, before, 2, "A fence that could not be read");
        }
    }

    // The window closes while the copies are paused. Later runs give Full Access to nobody.
    private static void RunEarlyEditingPageGoneWhilePaused(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-gone", out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CommitJobRunner runner = EarlyRunner(storage);
            PortableStorage.FailAfterStageForTests = "after-records-heads";
            bool editing = false;
            try
            {
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                WaitUntil(
                    () => Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "paused"),
                    60,
                    "the copies pause"
                );
                PortableStorage.BeforeLateCopyForTests = copy =>
                    editing |= storage.HoldsLease(fixture.SystemId, CommitJobPageSession);
                runner.NotePageLeft(fixture.SystemId, "another-session");
                runner.NotePageLeft(fixture.SystemId, CommitJobPageSession);
                storage.ReleaseLease(fixture.SystemId, CommitJobPageSession);
                Assert(
                    storage.HoldsLease(fixture.SystemId, job.JobId)
                        && !runner.EditingAllowed(fixture.SystemId, CommitJobPageSession),
                    "The Commit has the lease alone."
                );
                runner.RetryNow();
                WaitUntil(() => !runner.Active, 60, "the Commit ends");
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.BeforeLateCopyForTests = null;
            }
            Assert(!editing && EarlyLease(storage, fixture) == null, "Nobody is given Full Access.");
            AssertLateDone(storage, fixture, job.JobId, before, 2, "The window closed while paused");
        }
    }

    // The job file cannot be read at the next try. The page loses the lease, so that the file never fits a later one of
    // this computer: read again after a newer Commit, it makes no backup of its older records.
    private static void RunEarlyEditingUnreadableJob(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-damaged", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CommitJobRunner runner = EarlyRunner(storage);
            string path = storage.CommitJobPath(fixture.SystemId);
            PortableStorage.FailAfterStageForTests = "after-records-heads";
            byte[] file;
            try
            {
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession);
                WaitUntil(
                    () => Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "paused"),
                    60,
                    "the copies pause"
                );
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            file = File.ReadAllBytes(path);
            EarlySave(storage, fixture, "Newer");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
            runner.RetryNow();
            WaitUntil(() => !runner.Active, 60, "the loop ends");
            Assert(
                Equals(RunnerStatus(runner, fixture.SystemId)["outcome"], "unreadable")
                    && EarlyLease(storage, fixture) == null
                    && storage.ReadWorkingManifest(fixture.SystemId).Contains("Newer"),
                "The page has no Full Access any more, and its edit is kept."
            );
            // The marker of the Commit is still there, so the operator confirms, as for any Commit that stopped.
            PortableStorage.PendingPublicationMarker marker;
            Assert(
                storage.TryAcquireLease(
                    fixture.SystemId,
                    CommitJobPageSession,
                    new PortableStorage.PendingPublicationTakeover { JobId = job.JobId, Reason = "Synthetic." },
                    out marker
                ) == PortableStorage.LeaseAcquireOutcome.Acquired,
                "It takes Full Access again."
            );
            storage.PublishWorkspace(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Newer"))
            );
            File.WriteAllBytes(path, file);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        // Another name for the same page session and generation would do; the records are then the last guard.
        foreach (bool fits in new[] { false, true })
            using (var next = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                next.MapForCommitJob(fixture.SystemId, fixture.Shared);
                PortableStorage.CommitJob left = next.LoadCommitJob(fixture.SystemId).Job;
                if (fits)
                {
                    left = EarlyLeftJob(next, fixture, left);
                    next.SaveCommitJob(left);
                }
                byte[] saved = File.ReadAllBytes(next.CommitJobPath(fixture.SystemId));
                int backups = LateBackups(fixture).Length;
                PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
                options.IgnoreRetryTime = true;
                PortableStorage.CommitJobRunResult run = next.RunCommitJobOnce(fixture.SystemId, options);
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && LateBackups(fixture).Length == backups
                        && Json.Serialize(LateBackupDatabase(next, LateBackups(fixture).OrderBy(item => item).Last()))
                            .Contains("Newer")
                        && next.ReadManifest(fixture.SystemId).Contains("Newer"),
                    "The left job makes no backup of older records, fits " + fits + ". " + run.Message
                );
                if (!fits)
                    File.WriteAllBytes(next.CommitJobPath(fixture.SystemId), saved);
            }
    }

    // As if the page had kept its name and generation through its newer Commit.
    private static PortableStorage.CommitJob EarlyLeftJob(
        PortableStorage storage,
        CommitJobFixture fixture,
        PortableStorage.CommitJob job
    )
    {
        Dictionary<string, object> fence = CommitJobFence(fixture);
        job.FenceSessionId = (string)fence["sessionId"];
        job.FenceGeneration = Convert.ToInt64(fence["generation"]);
        job.HandedOver = true;
        return job;
    }

    // Nobody waits for a job resumed at the start, and a job with no copy left lets nobody edit before its end.
    private static void RunEarlyEditingResumed(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-nothing", out storage);
        using (storage)
        {
            int asked = 0;
            fixture.Request = Encoding.UTF8.GetBytes(storage.ReadManifest(fixture.SystemId));
            fixture.Request = Encoding.UTF8.GetBytes(
                "{\"database\":" + Encoding.UTF8.GetString(fixture.Request) + ",\"csv\":\"initial\"}"
            );
            StartCommitJob(storage, fixture);
            PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
            options.EditingMayBegin = job => asked++;
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(fixture.SystemId, options);
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && asked == (run.Job.LateCopies == null ? 0 : 1),
                "The worker asks once, and only with a copy to write. " + asked
            );
        }
    }

    // The line about a missing backup and the lines of the page go to one file at the same time: none is lost.
    private static void RunEarlyEditingAuditLines(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "early-lines", out storage);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            storage.HandCommitJobLeaseBack(fixture.SystemId, job.JobId, CommitJobPageSession);
            MethodInfo tell = typeof(PortableStorage).GetMethod("TellLateProblem", flags);
            Exception failed = null;
            // Lines can wait once this computer knows the audit log.
            storage.AppendAuditBatchJson(fixture.SystemId, "{\"atCommit\":[\"EARLY START\"],\"atUtc\":\"\"}");
            var page = new Thread(() =>
            {
                try
                {
                    for (int line = 0; line < 20; line++)
                        storage.AppendAuditBatchJson(
                            fixture.SystemId,
                            "{\"atCommit\":[\"EARLY LINE " + line + ".\"],\"atUtc\":\"\"}"
                        );
                }
                catch (Exception error)
                {
                    failed = error;
                }
            });
            page.Start();
            for (int line = 0; line < 20; line++)
            {
                job.JobId = Guid.NewGuid().ToString("N");
                job.LateCopies = new PortableStorage.CommitLateCopies { Problem = "stopped" };
                tell.Invoke(storage, new object[] { job, true });
            }
            page.Join();
            string waiting = storage.ReadAuditLogs(fixture.SystemId);
            Assert(
                failed == null
                    && waiting.Split(new[] { "EARLY LINE " }, StringSplitOptions.None).Length == 21
                    && waiting.Split(new[] { "COMMIT COPIES: " }, StringSplitOptions.None).Length == 21,
                "All lines wait for the next Commit. "
                    + waiting.Split(new[] { "EARLY LINE " }, StringSplitOptions.None).Length
                    + "/"
                    + waiting.Split(new[] { "COMMIT COPIES: " }, StringSplitOptions.None).Length
                    + " "
                    + String.Join(
                        " ",
                        Enumerable
                            .Range(0, 20)
                            .Where(line => !waiting.Contains("EARLY LINE " + line + "."))
                            .Select(line => line.ToString())
                    )
                    + failed
            );
        }
    }
}
