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

    private static bool HandOverRefused(Action change)
    {
        try
        {
            change();
            return false;
        }
        catch (IOException error)
        {
            return error.Message == PortableStorage.LeftCommitJobMessage;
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
                Assert(
                    storage.OwnsLease(id, CommitJobPageSession)
                        && !storage.HoldsLease(id, job.JobId)
                        && HandOverRecord(fixture) == record,
                    id + ": the page keeps Full Access, and its record is the same."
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
                var leases = (IDictionary)
                    typeof(PortableStorage)
                        .GetField("heldLeases", BindingFlags.NonPublic | BindingFlags.Instance)
                        .GetValue(storage);
                ((FileStream)leases[id].GetType().GetField("Stream").GetValue(leases[id])).Dispose();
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
}
