using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// A Commit beside the background run of the start-up checks: it waits for the run and reads nothing twice, it is
// refused for a problem the run finds with the work kept, and it runs what the run left. The helpers are in
// PortableStartChecksRunTests.cs.
internal static partial class PortableStorageTests
{
    private static void RunBackgroundChecksCommitCases(string parent)
    {
        RunCommitJoinsBackgroundChecks(parent);
        RunCommitRefusedByBackgroundChecks(parent);
        RunCommitAfterStoppedChecks(parent);
        RunCommitStopsWaiting(parent);
        RunChecksAskedForDuringCommit(parent);
        RunCommitJobJoinsBackgroundChecks(parent);
    }

    // A Commit on its own thread, with what it answered.
    private sealed class CommitBeside
    {
        public Exception Refusal;
        public Dictionary<string, object> Result;
        private readonly Thread thread;

        public CommitBeside(MoveFixture fixture)
        {
            thread = new Thread(() =>
            {
                try
                {
                    Result = Publish(fixture);
                }
                catch (Exception error)
                {
                    Refusal = error;
                }
            })
            {
                IsBackground = true,
            };
            thread.Start();
        }

        public bool Ended(int milliseconds)
        {
            return thread.Join(milliseconds);
        }
    }

    // The run waits 10 minutes before it begins, and is then held at the records section. A Commit makes it begin at
    // once, waits for it, copies nothing meanwhile and publishes when it has passed. Commit's own check of the records
    // under its lock is the only further read of the section.
    private static void RunCommitJoinsBackgroundChecks(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sr-commit");
        try
        {
            AddWaitingDocument(fixture, "Joined");
            RestartForBackground(fixture, parent);
            AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11);
            fixture.Storage.StartChecksDelay = TimeSpan.FromMinutes(10);
            string section = GateSections(fixture.Shared).Single(),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]);
            using (var held = new ManualResetEvent(false))
            using (var go = new ManualResetEvent(false))
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file != section)
                        return;
                    held.Set();
                    go.WaitOne(60000);
                };
                ShareTouchProbe.Start();
                string[] touches;
                CommitBeside commit;
                try
                {
                    ScheduleChecks(fixture);
                    commit = new CommitBeside(fixture);
                    Assert(held.WaitOne(30000), "A Commit makes the waiting run begin at once.");
                    Assert(
                        !commit.Ended(500) && !File.Exists(document) && ChecksState(fixture) == "running",
                        "The Commit waits for the run and has copied nothing."
                    );
                    go.Set();
                    Assert(commit.Ended(60000), "The Commit goes on when the run has ended.");
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                Assert(
                    commit.Refusal == null
                        && Convert.ToInt32(commit.Result["publishedFiles"], CultureInfo.InvariantCulture) == 1
                        && File.Exists(document)
                        && fixture.Storage.StartChecksPassed(fixture.SystemId),
                    "The Commit publishes after the run passed. " + commit.Refusal
                );
                int firstWrite = Array.FindIndex(
                        touches,
                        touch => touch.StartsWith("write ", StringComparison.Ordinal)
                    ),
                    before = touches
                        .Take(firstWrite)
                        .Count(touch => String.Equals(touch, "read " + section, StringComparison.OrdinalIgnoreCase));
                Assert(
                    before == 2 && reads.Count("free", section) == 1 && reads.Count("locked", section) == 0,
                    "The section is read once by the run and once by Commit's own check before its first write. "
                        + String.Join("; ", touches)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The run finds a problem while a Commit waits for it: the Commit is refused, copies nothing, and the work is in the
    // local copy.
    private static void RunCommitRefusedByBackgroundChecks(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sr-commit-bad");
        try
        {
            AddWaitingDocument(fixture, "Refused");
            RestartForBackground(fixture, parent);
            string section = GateSections(fixture.Shared).Single(),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]);
            byte[] good = File.ReadAllBytes(section);
            File.WriteAllBytes(section, good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            using (var held = new ManualResetEvent(false))
            using (var go = new ManualResetEvent(false))
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file != section || locked)
                        return;
                    held.Set();
                    go.WaitOne(60000);
                };
                ScheduleChecks(fixture);
                Assert(held.WaitOne(30000), "The run reads the records section.");
                var commit = new CommitBeside(fixture);
                Assert(!commit.Ended(500), "The Commit waits for the run.");
                go.Set();
                Assert(commit.Ended(60000), "The Commit goes on when the run has ended.");
                Assert(
                    commit.Refusal is InvalidDataException
                        && commit.Refusal.Message.Contains("A check of the system folder found a problem on ")
                        && commit.Refusal.Message.Contains("A records section failed its SHA-256 integrity check.")
                        && !File.Exists(document)
                        && fixture
                            .Storage.ReadWorkingManifest(fixture.SystemId)
                            .Contains((string)fixture.Artifacts[0]["filename"])
                        && reads.Count("free", section) == 1
                        && reads.Count("locked", section) == 1,
                    "The Commit is refused for what the run found, and the work is kept. " + commit.Refusal
                );
            }
            File.WriteAllBytes(section, good);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Publish(fixture);
            Assert(File.Exists(document), "After a complete check that passes the kept work commits.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The run stops part-way because Full Access was released. A Commit under a new hold runs what is missing itself.
    private static void RunCommitAfterStoppedChecks(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sr-commit-rest");
        try
        {
            AddWaitingDocument(fixture, "Rest");
            RestartForBackground(fixture, parent);
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase))
                        fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
            }
            Assert(
                fixture
                    .Storage.StartChecksSummary(fixture.SystemId)
                    .StartsWith(StartChecksState("passed", "pending", "pending", "none"), StringComparison.Ordinal),
                "The run stopped after the records. " + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            Assert(
                fixture.Storage.AcquireLease(fixture.SystemId, fixture.SystemId + "-session"),
                "Full Access is taken again."
            );
            Publish(fixture);
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == StartChecksState("passed", "passed", "passed", "none") + ";unfinished=0;unreadable=false"
                    && File.Exists(SharePath(fixture, (string)fixture.Artifacts[0]["path"])),
                "The Commit runs the missing stages itself and publishes. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A background Commit that is stopped, or that lost Full Access, does not go on waiting for the run. A caller that
    // holds the system's lock never waits, and leaves the active run as it is.
    private static void RunCommitStopsWaiting(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-wait");
        try
        {
            string section = GateSections(fixture.Shared).Single();
            using (var held = new ManualResetEvent(false))
            using (var go = new ManualResetEvent(false))
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file != section)
                        return;
                    held.Set();
                    go.WaitOne(60000);
                };
                ScheduleChecks(fixture);
                Assert(held.WaitOne(30000), "The run reads the records section.");
                string stopped = null;
                DoneInTime(
                    "A Commit that is stopped",
                    () =>
                        stopped = RefusalMessage(() =>
                            InvokePrivate(
                                fixture.Storage,
                                "EnsureStartChecks",
                                fixture.SystemId,
                                (Action)(
                                    () =>
                                    {
                                        throw new OperationCanceledException("Synthetic stop.");
                                    }
                                )
                            )
                        )
                );
                Assert(
                    stopped == "OperationCanceledException: Synthetic stop."
                        && StartChecksField(fixture, "Active") != null,
                    "A Commit that is stopped no longer waits, and the run goes on. " + stopped
                );
                object active = StartChecksField(fixture, "Active");
                DoneInTime(
                    "A Commit that holds the system's lock",
                    () =>
                    {
                        lock (InvokePrivate(fixture.Storage, "RootLock", fixture.SystemId))
                            InvokePrivate(fixture.Storage, "EnsureStartChecks", fixture.SystemId, (Action)(() => { }));
                    }
                );
                Assert(
                    fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && Object.ReferenceEquals(StartChecksField(fixture, "Active"), active),
                    "It makes the checks itself, and the run is still the active one."
                );
                go.Set();
                WaitForChecks(fixture);
                Assert(
                    fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && !fixture.Storage.StartChecksSummary(fixture.SystemId).Contains("failure=records"),
                    "The run ends without undoing what passed. " + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A run is asked for while a Commit makes the checks itself: it joins the Commit's. When the Commit then stops on a
    // file error the run is started, so the checks are still made.
    private static void RunChecksAskedForDuringCommit(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-asked");
        try
        {
            bool joined = false,
                running = false;
            PortableStorage.AuditShareProbeForTests = probe =>
            {
                if (joined)
                    return;
                joined = ScheduleChecks(fixture);
                running = ChecksState(fixture) == "running";
            };
            string snapshot = Snapshots(fixture).First(),
                refusal = RefusalMessage(() =>
                    InvokePrivate(
                        fixture.Storage,
                        "EnsureStartChecks",
                        fixture.SystemId,
                        (Action)(
                            () =>
                            {
                                if (joined)
                                    throw new IOException("The synthetic share did not answer.");
                            }
                        )
                    )
                );
            Assert(
                joined && running && refusal == null && fixture.Storage.StartChecksPassed(fixture.SystemId),
                "A run asked for while a Commit makes the checks joins them. " + refusal
            );
            RestartForBackground(fixture, parent);
            joined = false;
            foreach (string file in Snapshots(fixture))
                File.Delete(file);
            refusal = RefusalMessage(() =>
                InvokePrivate(
                    fixture.Storage,
                    "EnsureStartChecks",
                    fixture.SystemId,
                    (Action)(
                        () =>
                        {
                            if (joined)
                                throw new IOException("The synthetic share did not answer.");
                        }
                    )
                )
            );
            WaitForChecks(fixture);
            Assert(
                joined
                    && refusal == "IOException: The synthetic share did not answer."
                    && fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && Snapshots(fixture).Length == 1
                    && snapshot != Snapshots(fixture).Single(),
                "When the Commit stopped on a file error the run that was asked for is made. "
                    + refusal
                    + " "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
            fixture.Storage.Dispose();
        }
    }

    // The background Commit job takes the lease over from the page while a run is active: the run goes on, the job
    // waits for it and completes.
    private static void RunCommitJobJoinsBackgroundChecks(string parent)
    {
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sr-job", out first);
        first.Dispose();
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        using (var held = new ManualResetEvent(false))
        using (var go = new ManualResetEvent(false))
        {
            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "The page session takes Full Access in the new launcher run."
            );
            storage.StartChecksDelay = TimeSpan.Zero;
            string section = GateSections(fixture.Shared).Single();
            int read = 0;
            PortableStorage.StartChecksFileForTests = (moment, path) =>
            {
                if (moment != "opening" || path != section)
                    return;
                read++;
                held.Set();
                go.WaitOne(60000);
            };
            try
            {
                Assert(storage.ScheduleStartChecks(fixture.SystemId, "system-1"), "The run is started.");
                Assert(held.WaitOne(30000), "The run reads the records section.");
                StartCommitJob(storage, fixture);
                PortableStorage.CommitJobRunResult run = null;
                var job = new Thread(() =>
                    run = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock))
                )
                {
                    IsBackground = true,
                };
                job.Start();
                Assert(
                    !job.Join(500) && CommitJobSharedZips(fixture).Length == 0,
                    "The job waits for the run and has copied no Document."
                );
                go.Set();
                Assert(
                    job.Join(60000)
                        && run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && read == 1
                        && storage.StartChecksPassed(fixture.SystemId)
                        && CommitJobSharedZips(fixture).Length == 2,
                    "The run went on under the job's hold, passed, and the job completed. "
                        + (run == null ? "no result" : run.Outcome + " " + run.Message)
                );
            }
            finally
            {
                PortableStorage.StartChecksFileForTests = null;
                go.Set();
            }
        }
    }
}
