using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

// The hand-over of Full Access to a background Commit and back, which writes nothing to the system folder
// (PortableCommitJobHandOver.cs): what a failed one leaves behind, who may continue a job, and what the checks of the
// Full Access record see meanwhile. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunCommitJobHandOver(string parent)
    {
        RunCommitJobHandOverFailed(parent);
        RunCommitJobHandOverStaleFile(parent);
        RunCommitJobHandOverResumes(parent);
        RunCommitJobHandOverStops(parent);
        RunCommitJobHandOverOlderRelease(parent);
        RunCommitJobHandOverWrites(parent);
        RunCommitJobHandOverAfterSleep(parent);
        RunCommitJobHandOverSleepInPublish(parent);
        RunCommitJobHandOverDamagedCopy(parent);
        RunCommitJobHandOverBusyCopy(parent);
        RunCommitJobHandOverWithdrawn(parent);
        RunCommitJobHandOverChangedWhileHeld(parent);
    }

    private static string HandOverRecord(CommitJobFixture fixture)
    {
        return File.ReadAllText(Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json"));
    }

    private static byte[] HandOverEdit(string email)
    {
        return Encoding.UTF8.GetBytes(CommitJobBody(email));
    }

    private static string HandOverLocalRecords(PortableStorage storage, CommitJobFixture fixture)
    {
        return Json.Serialize(
            InvokePrivate(storage, "ReadLocalWorkspaceDatabase", storage.LocalWorkspacePath(fixture.SystemId))
        );
    }

    private static PortableStorage HandOverRestart(CommitJobFixture fixture, bool map = true)
    {
        var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache)
        {
            OfflineFiles = new FakeOfflineFiles(),
        };
        if (map)
            storage.Map(fixture.SystemId, fixture.Shared);
        return storage;
    }

    private static bool HandOverRefused(Action change, bool mayPublish = false)
    {
        try
        {
            change();
            return false;
        }
        catch (IOException error)
        {
            return error.Message
                == PortableStorage.LeftCommitJobMessage + (mayPublish ? PortableStorage.LeftCommitJobStopNote : "");
        }
    }

    // Three hand-overs that fail: the job cannot be saved, it is in place but cannot be read back, and it can then not
    // be deleted either. Each is followed by a newer change and a restart, and the newer change stays.
    private static void RunCommitJobHandOverFailed(string parent)
    {
        foreach (string failure in new[] { "save", "read-back", "delete" })
        {
            string id = "hand-over-" + failure;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string before = CommitJobManifestHash(fixture),
                record = HandOverRecord(fixture);
            using (storage)
            {
                PortableStorage.CommitJob job = storage.CreateCommitJob(id, fixture.Request);
                string path = storage.CommitJobPath(id),
                    folder = Path.GetDirectoryName(path);
                var deny = new FileSystemAccessRule(
                    WindowsIdentity.GetCurrent().User,
                    FileSystemRights.CreateFiles,
                    AccessControlType.Deny
                );
                DirectorySecurity security = Directory.GetAccessControl(folder);
                FileStream holder = null;
                bool placed = false,
                    handed;
                if (failure == "save")
                {
                    security.AddAccessRule(deny);
                    Directory.SetAccessControl(folder, security);
                }
                PortableStorage.CommitJobFilePlacedForTests = file =>
                {
                    placed = true;
                    if (failure == "read-back")
                        throw new IOException("Synthetic read error.");
                    holder = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                };
                try
                {
                    handed = storage.HandOffLeaseToCommitJob(id, CommitJobPageSession, job);
                }
                finally
                {
                    PortableStorage.CommitJobFilePlacedForTests = null;
                    if (failure == "save")
                    {
                        security.RemoveAccessRule(deny);
                        Directory.SetAccessControl(folder, security);
                    }
                }
                Assert(!handed && placed == (failure != "save"), id + ": the hand-over fails.");
                if (failure == "delete")
                {
                    Dictionary<string, object> fence = CommitJobFence(fixture);
                    Assert(
                        Convert.ToInt64(fence["generation"]) == HandOverGeneration(record) + 1
                            && Convert.ToString(fence["sessionId"]) == "withdrawn-" + job.JobId,
                        id + ": the record has a new generation, which the job file does not have."
                    );
                    record = HandOverRecord(fixture);
                }
                Assert(
                    storage.OwnsLease(id, CommitJobPageSession)
                        && !storage.HoldsLease(id, job.JobId)
                        && HandOverRecord(fixture) == record,
                    id + ": the page keeps Full Access, and otherwise its record is the same."
                );
                if (failure == "delete")
                {
                    using (holder)
                        Assert(
                            File.Exists(path)
                                && HandOverRefused(() =>
                                    storage.SaveSystemState(id, HandOverEdit("newer@example.test"))
                                )
                                && HandOverRefused(() =>
                                    storage.PublishWorkspace(id, HandOverEdit("newer@example.test"))
                                )
                                && !storage.HandCommitJobLeaseBack(id, CommitJobPageSession, "another-page-session")
                                && storage.HoldsLease(id, CommitJobPageSession)
                                && !HandOverLocalRecords(storage, fixture).Contains("newer@example.test"),
                            id + ": while the job file cannot be deleted, no change, Commit or hand-back is taken."
                        );
                    Assert(
                        storage.HandCommitJobLeaseBack(id, CommitJobPageSession, "another-page-session")
                            && storage.HandCommitJobLeaseBack(id, "another-page-session", CommitJobPageSession)
                            && !File.Exists(path),
                        id + ": the next request deletes the file and goes on."
                    );
                }
                Assert(!File.Exists(path), id + ": the job file is gone.");
                storage.SaveSystemState(id, HandOverEdit("newer@example.test"));
            }
            using (PortableStorage restarted = HandOverRestart(fixture))
            {
                Assert(
                    HandOverRecord(fixture) == record,
                    id + ": after the restart the record still has the page's name and generation."
                );
                PortableStorage.CommitJobRunResult run = restarted.RunCommitJobOnce(
                    id,
                    CommitJobOptions(CommitJobClock)
                );
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.NoJob
                        && CommitJobManifestHash(fixture) == before
                        && HandOverLocalRecords(restarted, fixture).Contains("newer@example.test"),
                    id + ": nothing old is published and the newer change stays. " + run.Outcome + " " + run.Message
                );
                Assert(
                    restarted.AcquireLease(id, "page-after-restart"),
                    id + ": Full Access can be taken after the restart."
                );
                restarted.PublishWorkspace(id, HandOverEdit("newer@example.test"));
                Assert(
                    restarted.ReadManifest(id).Contains("newer@example.test"),
                    id + ": the newer change is committed."
                );
            }
        }
        RunCommitJobHandOverFirstSave(parent);
    }

    // The first save of a job fails after its file is in place: the file goes, and an ended job's file stays when the
    // new one never got there.
    private static void RunCommitJobHandOverFirstSave(string parent)
    {
        const string id = "hand-over-first";
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
        using (storage)
        {
            Func<bool> create = () =>
            {
                try
                {
                    storage.CreateCommitJob(id, fixture.Request);
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            };
            PortableStorage.CommitJobFilePlacedForTests = file =>
            {
                throw new IOException("Synthetic read error.");
            };
            try
            {
                Assert(
                    !create() && !File.Exists(storage.CommitJobPath(id)),
                    "A job that could not be read back when it was made leaves no file."
                );
            }
            finally
            {
                PortableStorage.CommitJobFilePlacedForTests = null;
            }
            PortableStorage.CommitJob ended = storage.CreateCommitJob(id, fixture.Request);
            ended.Phase = "stopped";
            storage.SaveCommitJob(ended);
            using (new FileStream(storage.CommitJobPath(id), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert(!create(), "A job file that is held cannot be replaced.");
            Assert(
                storage.LoadCommitJob(id).Job.JobId == ended.JobId,
                "The file of an ended job stays when the new job was not put in place."
            );
            // The new file is in place and held: nothing is saved while it is there, and it goes at the next request.
            FileStream holder = null;
            PortableStorage.CommitJobFilePlacedForTests = file =>
                holder = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            bool created;
            try
            {
                created = create();
            }
            finally
            {
                PortableStorage.CommitJobFilePlacedForTests = null;
            }
            using (holder)
                Assert(
                    !created
                        && storage.LeftCommitJobRefusal(id, false) == PortableStorage.LeftCommitJobMessage
                        && storage.LeftCommitJobRefusal(id, true) == PortableStorage.LeftCommitStartMessage,
                    "A new job file that is held is remembered. It was never handed over, so it cannot publish."
                );
            Assert(
                File.Exists(storage.CommitJobPath(id))
                    && storage.LeftCommitJobRefusal(id, true) == null
                    && !File.Exists(storage.CommitJobPath(id)),
                "The next request deletes it."
            );
            StartCommitJob(storage, fixture);
            Assert(
                storage.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock)).Outcome
                    == PortableStorage.CommitJobRunOutcome.Completed,
                "The next Commit starts and completes."
            );
        }
    }

    // The second guard. The job file of a failed hand-over is back after a newer change, with everything else as it was
    // (as if its delete had been undone): the record still has its name and generation, and the job still stops. A local
    // copy that is as it was, or that holds the records the job asks for, does not stop it; one that cannot be read now
    // only pauses it.
    private static void RunCommitJobHandOverStaleFile(string parent)
    {
        foreach (string change in new[] { "newer", "base", "requested", "unreadable" })
        {
            string id = "hand-over-stale-" + change;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string before = CommitJobManifestHash(fixture);
            byte[] file = null;
            using (storage)
            {
                PortableStorage.CommitJob job = storage.CreateCommitJob(id, fixture.Request);
                PortableStorage.CommitJobFilePlacedForTests = path =>
                {
                    file = File.ReadAllBytes(path);
                    throw new IOException("Synthetic read error.");
                };
                try
                {
                    Assert(!storage.HandOffLeaseToCommitJob(id, CommitJobPageSession, job), id + ": it fails.");
                }
                finally
                {
                    PortableStorage.CommitJobFilePlacedForTests = null;
                }
                if (change == "newer")
                    storage.SaveSystemState(id, HandOverEdit("newer@example.test"));
                if (change == "requested")
                    storage.SaveSystemState(id, fixture.Request);
                File.WriteAllBytes(storage.CommitJobPath(id), file);
                if (change == "base")
                {
                    // The local copy was brought up to other records in the system folder.
                    string workspace = storage.LocalWorkspacePath(id);
                    object state = InvokePrivate(storage, "ReadLocalWorkspaceState", workspace);
                    state.GetType().GetField("BaseSharedSha256").SetValue(state, new string('d', 64));
                    InvokePrivate(storage, "WriteLocalWorkspaceState", workspace, state);
                }
            }
            using (PortableStorage restarted = HandOverRestart(fixture))
            {
                string manifest = Path.Combine(
                    restarted.LocalWorkspacePath(id),
                    "System",
                    "information-system-user-tracker.local.json"
                );
                PortableStorage.CommitJobRunResult run;
                if (change == "unreadable")
                {
                    using (new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
                        run = restarted.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock));
                    Assert(
                        run.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                            && run.Message.Contains("could not be read")
                            && CommitJobManifestHash(fixture) == before,
                        id + ": a local copy that cannot be read now pauses the job. " + run.Outcome + " " + run.Message
                    );
                }
                run = restarted.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock.AddHours(1)));
                if (change == "requested" || change == "unreadable")
                    Assert(
                        run.Outcome == PortableStorage.CommitJobRunOutcome.Completed && ReadOnlySeesCommit(fixture),
                        id + ": the job goes on. " + run.Outcome + " " + run.Message
                    );
                else
                    Assert(
                        run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                            && run.Message.StartsWith("The records in the local copy changed", StringComparison.Ordinal)
                            && CommitJobManifestHash(fixture) == before
                            && (
                                change != "newer"
                                || HandOverLocalRecords(restarted, fixture).Contains("newer@example.test")
                            ),
                        id + ": the job stops and the newer change stays. " + run.Outcome + " " + run.Message
                    );
            }
        }
    }

    // A launcher that stopped after the hand-over: before the first run, and with the marker written. The next one goes
    // on with the job, which then has the record in its own name.
    private static void RunCommitJobHandOverResumes(string parent)
    {
        foreach (bool ran in new[] { false, true })
        {
            string id = "hand-over-resume-" + (ran ? "run" : "new");
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            PortableStorage.CommitJob job;
            using (storage)
            {
                long generation = Convert.ToInt64(CommitJobFence(fixture)["generation"]);
                job = StartCommitJob(storage, fixture);
                PortableStorage.CommitJob saved = storage.LoadCommitJob(id).Job;
                Assert(
                    saved.HandedOver
                        && saved.FenceSessionId == CommitJobPageSession
                        && saved.FenceGeneration == generation
                        && saved.Phase == "lease",
                    id + ": the job file says whose Full Access it was handed."
                );
                if (ran)
                {
                    storage.OfflineFiles = new FakeOfflineFiles();
                    HandOverPause(storage, fixture);
                }
            }
            string during = null;
            using (PortableStorage restarted = HandOverRestart(fixture, false))
            {
                CommitJobStartupEntry entry = TestStartupEntry(id);
                PortableStorage.BeforeCommitJobPublishForTests = system => during = HandOverRecord(fixture);
                try
                {
                    var runner = new CommitJobRunner(restarted)
                    {
                        Options = () => CommitJobOptions(CommitJobClock.AddHours(1)),
                        Startup = entry,
                    };
                    Assert(runner.ResumeAtStartup(), id + ": the next start finds the job.");
                    WaitUntil(() => !runner.Active, 90, id + ": the job ends");
                    Dictionary<string, object> status = RunnerStatus(runner, id);
                    Assert(
                        Convert.ToString(status["outcome"]) == "completed" && ReadOnlySeesCommit(fixture),
                        id + ": it completes. " + Json.Serialize(status)
                    );
                }
                finally
                {
                    PortableStorage.BeforeCommitJobPublishForTests = null;
                    entry.Delete();
                }
                Dictionary<string, object> fence = Decode(during);
                Assert(
                    Convert.ToString(fence["sessionId"]) == job.JobId
                        && Convert.ToInt64(fence["generation"]) == job.FenceGeneration + 1,
                    id + ": it took Full Access in its own name. " + during
                );
                Assert(restarted.AcquireLease(id, "after-resume"), id + ": it gave Full Access up.");
            }
        }
    }

    private static void HandOverPause(PortableStorage storage, CommitJobFixture fixture)
    {
        PortableStorage.BeforeCommitJobPublishForTests = system =>
        {
            throw new IOException("Synthetic network error.");
        };
        try
        {
            Assert(
                storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock)).Outcome
                    == PortableStorage.CommitJobRunOutcome.Paused,
                fixture.SystemId + ": a network error pauses the job."
            );
        }
        finally
        {
            PortableStorage.BeforeCommitJobPublishForTests = null;
        }
    }

    // Someone takes Full Access after the launcher stopped and before the job goes on: this computer's page, under the
    // very name it had, or another computer. The generation is new, so the job stops. A job that was saved but never
    // handed over is not started either.
    private static void RunCommitJobHandOverStops(string parent)
    {
        foreach (string between in new[] { "page", "other", "not-handed" })
        {
            string id = "hand-over-stop-" + between;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string before = CommitJobManifestHash(fixture);
            using (storage)
                if (between == "not-handed")
                    storage.CreateCommitJob(id, fixture.Request);
                else
                    StartCommitJob(storage, fixture);
            if (between == "other")
                using (
                    var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, "hand-over-other", "m.json"))
                )
                {
                    other.Map(id, fixture.Shared);
                    Assert(other.AcquireLease(id, "other-workstation-session"), id + ": another computer gets it.");
                    other.ReleaseLease(id, "other-workstation-session");
                }
            using (PortableStorage restarted = HandOverRestart(fixture))
            {
                if (between == "page")
                {
                    Assert(restarted.AcquireLease(id, CommitJobPageSession), id + ": the page gets it.");
                    restarted.SaveSystemState(id, HandOverEdit("newer@example.test"));
                    restarted.ReleaseLease(id, CommitJobPageSession);
                }
                string record = HandOverRecord(fixture);
                PortableStorage.CommitJobRunResult run = restarted.RunCommitJobOnce(
                    id,
                    CommitJobOptions(CommitJobClock)
                );
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                        && run.Message.StartsWith(
                            between == "not-handed"
                                ? "R.A.P.T.O.R. stopped before this Commit had Full Access, so it was not started."
                                : "Another Full Access session took the system folder after this Commit paused.",
                            StringComparison.Ordinal
                        )
                        && CommitJobManifestHash(fixture) == before
                        && CommitJobSharedZips(fixture).Length == 0
                        && HandOverRecord(fixture) == record
                        && (
                            between != "page" || HandOverLocalRecords(restarted, fixture).Contains("newer@example.test")
                        ),
                    id + ": the job stops and writes nothing. " + run.Outcome + " " + run.Message
                );
            }
        }
    }

    // The job file as a release before this one writes it: without the new fields.
    private static void HandOverAsOlderRelease(PortableStorage storage, string systemId)
    {
        string path = storage.CommitJobPath(systemId);
        byte[] entropy = Encoding.UTF8.GetBytes("RAPTOR background commit job v1"),
            clear = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
        int line = Array.IndexOf(clear, (byte)'\n');
        Dictionary<string, object> header = Decode(Encoding.UTF8.GetString(clear, 0, line));
        foreach (string added in new[] { "handedOver", "fenceSessionId", "localStateHash" })
            Assert(header.Remove(added), "The job file has " + added + ".");
        File.WriteAllBytes(
            path,
            ProtectedData.Protect(
                Encoding.UTF8.GetBytes(Json.Serialize(header)).Concat(clear.Skip(line)).ToArray(),
                entropy,
                DataProtectionScope.CurrentUser
            )
        );
    }

    // A job of an earlier release: it continues when the record names it, as that release left it, and never on the
    // page's name alone.
    private static void RunCommitJobHandOverOlderRelease(string parent)
    {
        foreach (bool named in new[] { true, false })
        {
            string id = "hand-over-older-" + (named ? "named" : "page");
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string before = CommitJobManifestHash(fixture);
            using (storage)
            {
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                HandOverAsOlderRelease(storage, id);
                if (named)
                {
                    Dictionary<string, object> fence = CommitJobFence(fixture);
                    fence["sessionId"] = job.JobId;
                    fence["generation"] = job.FenceGeneration + 1;
                    File.WriteAllText(
                        Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json"),
                        Json.Serialize(fence)
                    );
                }
            }
            using (PortableStorage restarted = HandOverRestart(fixture))
            {
                PortableStorage.CommitJobRunResult run = restarted.RunCommitJobOnce(
                    id,
                    CommitJobOptions(CommitJobClock)
                );
                Assert(
                    named
                        ? run.Outcome == PortableStorage.CommitJobRunOutcome.Completed && ReadOnlySeesCommit(fixture)
                        : run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                            && CommitJobManifestHash(fixture) == before,
                    id + ": " + run.Outcome + " " + run.Message
                );
            }
        }
    }

    // Commit Session twice, then Log Off, with the whole list of writes: the Full Access record is not among them.
    // Meanwhile a reloaded page gets no Full Access, the marker's heartbeat and the two-minute check find the page's name
    // in the record, and a record that someone else wrote is still seen as lost.
    private static void RunCommitJobHandOverWrites(string parent)
    {
        const string id = "hand-over-writes";
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
        CommitJobStartupEntry entry = TestStartupEntry(id);
        using (storage)
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, "hand-over-reader", "m.json")))
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            other.Map(id, fixture.Shared);
            string record = HandOverRecord(fixture);
            try
            {
                foreach (string kind in new[] { "Commit Session", "Commit Session again", "Log Off" })
                {
                    bool keep = kind != "Log Off";
                    if (kind != "Commit Session")
                        fixture.Request = HandOverEdit((keep ? "second" : "third") + "@example.test");
                    PortableStorage.CommitJob job = null;
                    var runner = new CommitJobRunner(storage)
                    {
                        Options = () => CommitJobOptions(CommitJobClock),
                        Startup = entry,
                    };
                    string checks = null;
                    PortableStorage.BeforeCommitJobPublishForTests = system =>
                        checks = HandOverChecks(storage, other, fixture, job.JobId, record);
                    string[] touches;
                    ShareTouchProbe.Start();
                    try
                    {
                        job = StartCommitJob(storage, fixture);
                        Assert(
                            runner.Start(id, job.JobId, job.MappedPath, false, keep ? CommitJobPageSession : null),
                            kind + ": the runner takes the job."
                        );
                        WaitUntil(() => !runner.Active, 90, kind + ": the job ends");
                    }
                    finally
                    {
                        touches = ShareTouchProbe.Stop(fixture.Shared);
                        PortableStorage.BeforeCommitJobPublishForTests = null;
                    }
                    Assert(
                        Convert.ToString(RunnerStatus(runner, id)["outcome"]) == "completed" && checks == "",
                        kind + ": " + checks + " " + Json.Serialize(RunnerStatus(runner, id))
                    );
                    string[] writes = touches
                        .Where(item => item.StartsWith("write ", StringComparison.Ordinal))
                        .Select(item => Path.GetFileName(item.Substring(6)))
                        .ToArray();
                    // One marker is the job's own and one the heartbeat's that the checks made.
                    Assert(
                        !writes.Contains("exclusive-editor-fence.json")
                            && writes.Count(name => name == "tracker-pending-publication.json") == 2
                            && writes.Contains("information-system-user-tracker.json")
                            && HandOverRecord(fixture) == record,
                        kind + ": the Full Access record is not written. " + String.Join(", ", writes)
                    );
                    Assert(
                        storage.OwnsLease(id, CommitJobPageSession) == keep
                            && !storage.HoldsLease(id, job.JobId)
                            && other.AcquireLease(id, "after-session") == !keep,
                        kind + ": Full Access is the page's again, or free after Log Off."
                    );
                }
            }
            finally
            {
                entry.Delete();
            }
        }
    }

    // What the checks say while a job holds the page's Full Access. "" when all is as it must be.
    private static string HandOverChecks(
        PortableStorage storage,
        PortableStorage other,
        CommitJobFixture fixture,
        string jobId,
        string record
    )
    {
        string id = fixture.SystemId,
            path = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
        var wrong = new List<string>();
        Action<bool, string> expect = (right, what) =>
        {
            if (!right)
                wrong.Add(what);
        };
        try
        {
            expect(HandOverRecord(fixture) == record, "The record changed.");
            expect(
                !storage.RenewLease(id, CommitJobPageSession)
                    && !storage.OwnsLease(id, CommitJobPageSession)
                    && !storage.AcquireLease(id, CommitJobPageSession)
                    && !storage.AcquireLease(id, "reloaded-page-session"),
                "The page, reloaded or not, still has Full Access."
            );
            expect(!other.AcquireLease(id, "another-computer"), "Another computer got Full Access.");
            storage.HeartbeatPendingPublications();
            storage.CheckFullAccessNow();
            expect(
                storage.OwnsLease(id, jobId)
                    && storage.RenewLeaseJson(id, jobId).Contains("\"state\":\"current\"")
                    && Convert.ToString(PendingPublicationOnShare(fixture)["jobId"]) == jobId,
                "The two-minute check or the heartbeat does not find the job's Full Access."
            );
            MoveCommitJobFence(fixture);
            string marker = File.ReadAllText(
                Path.Combine(fixture.Shared, "System", "tracker-pending-publication.json")
            );
            storage.HeartbeatPendingPublications();
            storage.CheckFullAccessNow();
            expect(
                !storage.OwnsLease(id, jobId)
                    && storage.RenewLeaseJson(id, jobId).Contains("\"state\":\"lost\"")
                    && File.ReadAllText(Path.Combine(fixture.Shared, "System", "tracker-pending-publication.json"))
                        == marker,
                "A record that someone else wrote is not seen as lost."
            );
        }
        catch (Exception error)
        {
            wrong.Add(error.ToString());
        }
        finally
        {
            File.WriteAllText(path, record);
        }
        return String.Join(" ", wrong);
    }

    // The lock file closes during a sleep while a Commit Session job waits: the job takes Full Access again in its own
    // name and gives it to the page, whose record then has the job's name. The page's next Commit is handed over under
    // that name, and continues after a restart.
    private static void RunCommitJobHandOverAfterSleep(string parent)
    {
        const string id = "hand-over-sleep";
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
        CommitJobStartupEntry entry = TestStartupEntry(id);
        using (storage)
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            try
            {
                bool fail = true;
                PortableStorage.BeforeCommitJobPublishForTests = system =>
                {
                    if (fail)
                        throw new IOException("Synthetic network error.");
                };
                var runner = new CommitJobRunner(storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                Assert(runner.Start(id, job.JobId, job.MappedPath, false, CommitJobPageSession), "The runner starts.");
                WaitUntil(
                    () => Convert.ToString(RunnerStatus(runner, id)["outcome"]) == "paused",
                    30,
                    "the job waits for its retry time"
                );
                Assert(runner.RecheckAfterResume(), "A sleep the lock file survived changes nothing.");
                HandOverCloseLock(storage, id);
                fail = false;
                Assert(!runner.RecheckAfterResume(), "A closed lock file is noticed.");
                WaitUntil(() => !runner.Active, 90, "the job ends after the sleep");
                Assert(
                    Convert.ToString(RunnerStatus(runner, id)["outcome"]) == "completed"
                        && ReadOnlySeesCommit(fixture)
                        && storage.OwnsLease(id, CommitJobPageSession)
                        && Convert.ToString(CommitJobFence(fixture)["sessionId"]) == job.JobId,
                    "The job completes, and the page has the Full Access that the job took again."
                );
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
                entry.Delete();
            }
            fixture.Request = HandOverEdit("next@example.test");
            PortableStorage.CommitJob next = StartCommitJob(storage, fixture);
            Assert(next.FenceSessionId == job.JobId, "The next job is handed the Full Access under that name.");
        }
        using (PortableStorage restarted = HandOverRestart(fixture))
        {
            PortableStorage.CommitJobRunResult run = restarted.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock));
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && restarted.ReadManifest(id).Contains("next@example.test"),
                "The next job continues after a restart. " + run.Outcome + " " + run.Message
            );
        }
    }

    // The lock file closes during the publish of a job whose record still has the page's name: the job goes on.
    private static void RunCommitJobHandOverSleepInPublish(string parent)
    {
        const string id = "hand-over-sleep-publish";
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
        CommitJobStartupEntry entry = TestStartupEntry(id);
        using (var reached = new ManualResetEvent(false))
        using (var go = new ManualResetEvent(false))
        using (storage)
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BeforeCommitJobPublishForTests = system =>
            {
                if (reached.WaitOne(0))
                    return;
                reached.Set();
                go.WaitOne(30000);
            };
            try
            {
                var runner = new CommitJobRunner(storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                Assert(runner.Start(id, job.JobId, job.MappedPath, false, CommitJobPageSession), "The runner starts.");
                Assert(reached.WaitOne(30000), "The publish starts.");
                HandOverCloseLock(storage, id);
                Assert(!runner.RecheckAfterResume(), "A lock file closed during the publish is noticed.");
                go.Set();
                WaitUntil(() => !runner.Active, 90, "the job ends after a sleep during its publish");
                Assert(
                    Convert.ToString(RunnerStatus(runner, id)["outcome"]) == "completed"
                        && ReadOnlySeesCommit(fixture)
                        && storage.OwnsLease(id, CommitJobPageSession),
                    "The job completes; nobody took Full Access. " + Json.Serialize(RunnerStatus(runner, id))
                );
            }
            finally
            {
                go.Set();
                PortableStorage.BeforeCommitJobPublishForTests = null;
                entry.Delete();
            }
        }
    }

    private static void HandOverCloseLock(PortableStorage storage, string systemId)
    {
        HandOverLockStream(storage, systemId).Dispose();
    }

    private static FileStream HandOverLockStream(PortableStorage storage, string systemId)
    {
        var leases = (IDictionary)
            typeof(PortableStorage)
                .GetField("heldLeases", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(storage);
        return (FileStream)leases[systemId].GetType().GetField("Stream").GetValue(leases[systemId]);
    }

    private static string HandOverLocalFile(PortableStorage storage, string systemId, string part)
    {
        string workspace = storage.LocalWorkspacePath(systemId);
        return part == "state"
            ? (string)InvokePrivate(storage, "LocalWorkspaceStatePath", workspace)
            : Path.Combine(workspace, "System", "information-system-user-tracker.local.json")
                + (part == "checksum" ? ".sha256" : "");
    }

    // A damaged local copy never pauses the job. Damaged records hold no change that can be read, so the job publishes
    // what it was given; a damaged state ends it, as before. Full Access can be taken again either way.
    private static void RunCommitJobHandOverDamagedCopy(string parent)
    {
        foreach (string when in new[] { "before", "after", "restart" })
        foreach (string part in new[] { "records", "checksum", "state" })
        {
            string id = "hand-over-damaged-" + when + "-" + part;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            Action damage = () =>
            {
                string path = HandOverLocalFile(storage, id, part);
                if (part == "checksum")
                    File.Delete(path);
                else
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    bytes[bytes.Length / 2] ^= 0xFF;
                    File.WriteAllBytes(path, bytes);
                }
            };
            if (when == "before")
                damage();
            StartCommitJob(storage, fixture);
            if (when != "before")
                damage();
            if (when == "restart")
            {
                storage.Dispose();
                storage = HandOverRestart(fixture);
            }
            using (storage)
            {
                PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock));
                Assert(
                    part == "state"
                        ? run.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                            && run.Message.Contains("Reopen the mapped system before saving changes.")
                        : run.Outcome == PortableStorage.CommitJobRunOutcome.Completed && ReadOnlySeesCommit(fixture),
                    id + ": the first run ends the job. " + run.Outcome + " " + run.Message
                );
                Assert(storage.AcquireLease(id, "after-damage"), id + ": Full Access can be taken again.");
            }
        }
    }

    // A local copy that another program holds: a job is not made then, with the marked refusal and no job file. A job
    // that is there already pauses, and after six such runs it stops and gives Full Access up.
    private static void RunCommitJobHandOverBusyCopy(string parent)
    {
        const string id = "hand-over-busy";
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            foreach (string part in new[] { "state", "records" })
            {
                string refusal = "";
                using (
                    new FileStream(HandOverLocalFile(storage, id, part), FileMode.Open, FileAccess.Read, FileShare.None)
                )
                    try
                    {
                        storage.CreateCommitJob(id, fixture.Request);
                    }
                    catch (CommitStartConflictException error)
                    {
                        refusal = error.Message;
                    }
                Assert(
                    refusal
                        == LauncherPolicy.CommitStartRefusedPrefix
                            + "the local copy on this computer could not be read. R.A.P.T.O.R. commits in the foreground instead."
                        && !File.Exists(storage.CommitJobPath(id)),
                    part + ": no job is made from a local copy that is in use. " + refusal
                );
            }
            StartCommitJob(storage, fixture);
            using (
                new FileStream(
                    HandOverLocalFile(storage, id, "records"),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None
                )
            )
                for (int run = 1; run <= 6; run++)
                {
                    PortableStorage.CommitJobRunResult result = storage.RunCommitJobOnce(
                        id,
                        CommitJobOptions(CommitJobClock.AddHours(run))
                    );
                    Assert(
                        result.Outcome
                            == (
                                run < 6
                                    ? PortableStorage.CommitJobRunOutcome.Paused
                                    : PortableStorage.CommitJobRunOutcome.Stopped
                            )
                            && result.Message.StartsWith(
                                PortableStorage.LocalCopyBusySentence,
                                StringComparison.Ordinal
                            ),
                        "Run " + run + " with the local copy in use: " + result.Outcome + " " + result.Message
                    );
                }
            Assert(
                CommitJobManifestHash(fixture) == before && storage.AcquireLease(id, "after-busy"),
                "Nothing was published, and Full Access can be taken again."
            );
            var runner = new CommitJobRunner(storage);
            typeof(CommitJobRunner)
                .GetField("error", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(runner, PortableStorage.LocalCopyBusySentence);
            Assert(
                (string)
                    typeof(CommitJobRunner)
                        .GetMethod("PausedMessage", BindingFlags.NonPublic | BindingFlags.Instance)
                        .Invoke(runner, new object[] { id, TimeSpan.FromSeconds(30) })
                    == "Commit paused: the local copy on this computer could not be read, retrying in 30 sec",
                "The pause message names the local copy, not the network."
            );
        }
    }

    // A hand-over that fails and leaves its job file, which another program holds.
    private static FileStream HandOverLeavesFile(PortableStorage storage, CommitJobFixture fixture)
    {
        string id = fixture.SystemId;
        PortableStorage.CommitJob job = storage.CreateCommitJob(id, fixture.Request);
        FileStream holder = null;
        PortableStorage.CommitJobFilePlacedForTests = file =>
            holder = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            Assert(!storage.HandOffLeaseToCommitJob(id, CommitJobPageSession, job), id + ": the hand-over fails.");
        }
        finally
        {
            PortableStorage.CommitJobFilePlacedForTests = null;
        }
        return holder;
    }

    private static FileStream HandOverHoldRecord(CommitJobFixture fixture)
    {
        return new FileStream(
            Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );
    }

    private static long HandOverGeneration(string record)
    {
        return Convert.ToInt64(Decode(record)["generation"]);
    }

    // The job file of a failed hand-over cannot be deleted. The record has a new generation before the hand-over
    // answers, and the page goes on under it, so the next start does not publish the file: after the page gave Full
    // Access up, after closing, after the file was freed, and when R.A.P.T.O.R. ended without giving Full Access up.
    private static void RunCommitJobHandOverWithdrawn(string parent)
    {
        foreach (string how in new[] { "release", "close", "freed", "ended" })
        {
            string id = "hand-over-withdrawn-" + how;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string before = CommitJobManifestHash(fixture),
                record = HandOverRecord(fixture),
                path = storage.CommitJobPath(id),
                withdrawn;
            using (storage)
            {
                FileStream holder = HandOverLeavesFile(storage, fixture);
                withdrawn = HandOverRecord(fixture);
                storage.CheckFullAccessNow();
                Assert(
                    HandOverGeneration(withdrawn) == HandOverGeneration(record) + 1
                        && storage.OwnsLease(id, CommitJobPageSession)
                        && storage.RenewLeaseJson(id, CommitJobPageSession).Contains("\"state\":\"current\""),
                    id + ": the record has a new generation, and the page keeps Full Access. " + withdrawn
                );
                Assert(
                    HandOverRefused(() => storage.SaveSystemState(id, HandOverEdit("newer@example.test")))
                        && HandOverRecord(fixture) == withdrawn,
                    id + ": the correction is refused, and the record is written once."
                );
                if (how == "freed")
                    holder.Dispose();
                if (how == "ended")
                    // As when the process ends: the lock file closes and nothing else happens.
                    HandOverCloseLock(storage, id);
                else if (how != "close")
                    storage.ReleaseLease(id, CommitJobPageSession);
                if (how == "release")
                {
                    Assert(
                        storage.LeftCommitJobRefusal(id, false) == PortableStorage.LeftCommitJobMessage,
                        id + ": the refusal stays while the file is there."
                    );
                    Assert(
                        storage.AcquireLease(id, "second-page-session"),
                        id + ": Full Access can be taken again in the same run."
                    );
                    storage.ReleaseLease(id, "second-page-session");
                }
                if (how == "close")
                    storage.Dispose();
                holder.Dispose();
                Assert(
                    File.Exists(path) == (how != "freed")
                        && HandOverGeneration(HandOverRecord(fixture))
                            == HandOverGeneration(withdrawn) + (how == "release" ? 1 : 0),
                    id + ": giving Full Access up needs no other write. " + HandOverRecord(fixture)
                );
                HandOverNextStart(
                    fixture,
                    how == "freed" ? null
                        : how == "release"
                            ? "Another Full Access session took the system folder after this Commit paused."
                        : "This Commit could not start, so it was not published."
                );
            }
            Assert(CommitJobManifestHash(fixture) == before, id + ": nothing was published.");
        }
        RunCommitJobHandOverNotWithdrawn(parent);
        RunCommitJobHandOverLockLost(parent);
    }

    // The next start of R.A.P.T.O.R.: the job stops with this reason, "" when it completes, null when there is none.
    private static void HandOverNextStart(CommitJobFixture fixture, string stopped)
    {
        string id = fixture.SystemId;
        using (PortableStorage restarted = HandOverRestart(fixture, false))
        {
            CommitJobStartupEntry entry = TestStartupEntry(id);
            try
            {
                var runner = new CommitJobRunner(restarted)
                {
                    Options = () => CommitJobOptions(CommitJobClock.AddHours(1)),
                    Startup = entry,
                };
                Assert(runner.ResumeAtStartup() == (stopped != null), id + ": the next start looks for the job.");
                WaitUntil(() => !runner.Active, 90, id + ": the job ends");
                if (stopped == "")
                    Assert(
                        Convert.ToString(RunnerStatus(runner, id)["outcome"]) == "completed",
                        id + ": it completes. " + Json.Serialize(RunnerStatus(runner, id))
                    );
                else if (stopped != null)
                {
                    PortableStorage.CommitJob ended = restarted.LoadCommitJob(id).Job;
                    Assert(
                        ended.Phase == "stopped" && ended.LastError.StartsWith(stopped, StringComparison.Ordinal),
                        id + ": it stops. " + ended.Phase + " " + ended.LastError
                    );
                }
            }
            finally
            {
                entry.Delete();
            }
        }
    }

    // The record cannot be written when the hand-over fails: the answers say that the Commit may still be made. The
    // write is tried again at the next refused request and when Full Access is given up, and a new lease makes it
    // needless. When R.A.P.T.O.R. ends before any of these, the Commit is made at the next start, as the answer said.
    private static void RunCommitJobHandOverNotWithdrawn(string parent)
    {
        foreach (string then in new[] { "request", "release", "new-lease", "ended" })
        {
            string id = "hand-over-not-withdrawn-" + then;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string record = HandOverRecord(fixture);
            using (storage)
            {
                FileStream holder;
                using (HandOverHoldRecord(fixture))
                {
                    holder = HandOverLeavesFile(storage, fixture);
                    Assert(
                        HandOverRecord(fixture) == record
                            && storage.OwnsLease(id, CommitJobPageSession)
                            && HandOverRefused(
                                () => storage.SaveSystemState(id, HandOverEdit("newer@example.test")),
                                true
                            )
                            && storage.LeftCommitJobRefusal(id, true)
                                == PortableStorage.LeftCommitStartMessage + PortableStorage.LeftCommitJobStopNote,
                        id + ": the record is as it was, and the answers say that the Commit may still be made."
                    );
                    if (then == "new-lease")
                        storage.ReleaseLease(id, CommitJobPageSession);
                }
                if (then == "new-lease")
                    Assert(
                        storage.LeftCommitJobRefusal(id, false).EndsWith(PortableStorage.LeftCommitJobStopNote)
                            && storage.AcquireLease(id, CommitJobPageSession),
                        id + ": the page takes Full Access again."
                    );
                if (then == "request" || then == "new-lease")
                    Assert(
                        storage.LeftCommitJobRefusal(id, false) == PortableStorage.LeftCommitJobMessage
                            && storage.OwnsLease(id, CommitJobPageSession),
                        id + ": the file cannot publish any more, and the answer no longer says that it may."
                    );
                if (then == "ended")
                    HandOverCloseLock(storage, id);
                else
                    storage.ReleaseLease(id, CommitJobPageSession);
                holder.Dispose();
                Assert(
                    HandOverGeneration(HandOverRecord(fixture))
                        == HandOverGeneration(record) + (then == "ended" ? 0 : 1),
                    id + ": the record is written once more, except when R.A.P.T.O.R. ended. " + HandOverRecord(fixture)
                );
                HandOverNextStart(
                    fixture,
                    then == "ended" ? ""
                        : then == "new-lease"
                            ? "Another Full Access session took the system folder after this Commit paused."
                        : "This Commit could not start, so it was not published."
                );
                Assert(ReadOnlySeesCommit(fixture) == (then == "ended"), id + ": what the next start published.");
            }
        }
    }

    // The file server closed the lock file, which the open stream does not show: the record is not written. It happens
    // before the record is read, and between that and a second try, when another computer has taken Full Access.
    private static void RunCommitJobHandOverLockLost(string parent)
    {
        foreach (bool during in new[] { false, true })
        {
            string id = "hand-over-lock-lost-" + (during ? "during" : "before");
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
            string record = HandOverRecord(fixture);
            using (storage)
            using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id + "-other", "m.json")))
            {
                other.Map(id, fixture.Shared);
                FileStream stream = HandOverLockStream(storage, id),
                    holder;
                if (during)
                    PortableStorage.FenceRenameForTests = (temporary, path) =>
                    {
                        PortableStorage.FenceRenameForTests = null;
                        stream.SafeFileHandle.Close();
                        bool taken = false;
                        var thread = new Thread(() => taken = other.AcquireLease(id, "other-session"));
                        thread.Start();
                        thread.Join();
                        Assert(taken, id + ": the other computer gets Full Access.");
                        throw new IOException("Synthetic network error.");
                    };
                try
                {
                    if (!during)
                        stream.SafeFileHandle.Close();
                    Assert(stream.CanWrite, id + ": the stream does not show it.");
                    holder = HandOverLeavesFile(storage, fixture);
                }
                finally
                {
                    PortableStorage.FenceRenameForTests = null;
                }
                using (holder)
                {
                    Assert(
                        during
                            ? other.OwnsLease(id, "other-session")
                            : HandOverRecord(fixture) == record && other.AcquireLease(id, "other-session"),
                        id + ": the record of the other computer stays. " + HandOverRecord(fixture)
                    );
                    storage.ReleaseLease(id, CommitJobPageSession);
                    Assert(
                        other.OwnsLease(id, "other-session"),
                        id + ": it stays when Full Access is given up here. " + HandOverRecord(fixture)
                    );
                }
            }
        }
    }

    // The second guard while the job still holds Full Access in the launcher that made it.
    private static void RunCommitJobHandOverChangedWhileHeld(string parent)
    {
        const string id = "hand-over-changed-held";
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            storage.SaveSystemState(id, HandOverEdit("newer@example.test"));
            Assert(storage.HoldsLease(id, job.JobId), "The job holds Full Access.");
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock));
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && run.Message.StartsWith("The records in the local copy changed", StringComparison.Ordinal)
                    && CommitJobManifestHash(fixture) == before
                    && HandOverLocalRecords(storage, fixture).Contains("newer@example.test"),
                "A job that holds Full Access stops when the local records changed. " + run.Outcome + " " + run.Message
            );
        }
    }
}
