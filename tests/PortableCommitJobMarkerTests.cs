using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Background Commit, BG-5: the shared "Commit pending" marker (PortableCommitJobMarker.cs) and the lease check that
// reads it (PortableCommitJobMarkerLease.cs). The lease check runs with the background Commit switch off, as it does in
// this release; the worker steps run without the tray. All names and addresses are synthetic.
internal static partial class PortableStorageTests
{
    private static string PendingPublicationFile(CommitJobFixture fixture)
    {
        return Path.Combine(fixture.Shared, "System", PortableStorage.PendingPublicationFilename);
    }

    private static Dictionary<string, object> PendingPublicationOnShare(CommitJobFixture fixture)
    {
        return (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(PendingPublicationFile(fixture)));
    }

    private static string[] AuditActions(PortableStorage storage, string systemId, string prefix)
    {
        var log = (Dictionary<string, object>)Json.DeserializeObject(storage.ReadAuditLogs(systemId));
        return ((object[])log["recent"])
            .Select(entry => (string)((Dictionary<string, object>)entry)["action"])
            .Where(action => action.StartsWith(prefix, StringComparison.Ordinal))
            .ToArray();
    }

    // Operator A's job ran S1, which wrote its marker, then R.A.P.T.O.R. closed at the first safe point (tray Exit,
    // D7): the job is paused, its marker says so, its lease is released and its marker left in the system folder.
    private static PortableStorage.CommitJob PausedCommitJobWithMarker(
        PortableStorage storage,
        CommitJobFixture fixture
    )
    {
        PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
        var cancel = new CancellationTokenSource();
        PortableStorage.BeforeCommitJobPublishForTests = system => cancel.Cancel();
        try
        {
            PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
            options.Cancellation = cancel.Token;
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(fixture.SystemId, options);
            Assert(run.Outcome == PortableStorage.CommitJobRunOutcome.Paused, "The job pauses at the safe point.");
        }
        finally
        {
            PortableStorage.BeforeCommitJobPublishForTests = null;
        }
        storage.ReleaseLease(fixture.SystemId, job.JobId);
        Dictionary<string, object> marker = PendingPublicationOnShare(fixture);
        Assert(
            Convert.ToString(marker["jobId"]) == job.JobId
                && Convert.ToString(marker["actor"]) == job.Actor
                && Convert.ToString(marker["computer"]) == Environment.MachineName
                && Convert.ToInt64(marker["fenceGeneration"]) == job.FenceGeneration
                && Convert.ToString(marker["startedUtc"]) == job.StartedUtc
                && !String.IsNullOrEmpty(Convert.ToString(marker["heartbeatUtc"]))
                && Convert.ToString(marker["phase"]) == "paused",
            "S1 writes the marker with the job's actor, computer, id, fence generation, start and heartbeat, and the stop"
                + " at the safe point marks it paused. "
                + Json.Serialize(marker)
        );
        return job;
    }

    private static PortableStorage OtherOperator(string parent, CommitJobFixture fixture, string name)
    {
        var other = new PortableStorage(
            "DOMAIN\\" + name,
            Path.Combine(parent, fixture.SystemId + "-" + name, "m.json")
        );
        other.MapReadOnly(fixture.SystemId, fixture.Shared);
        return other;
    }

    // B is refused while A's marker is fresh, with A's name, computer and heartbeat age, and never marks the lock file
    // released. The marker is read only after the lock file is open: a marker that appears between B's open and B's
    // read still refuses B. All with the background Commit switch off.
    private static void RunPendingPublicationRefusal(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-refusal", out storage);
        PortableStorage.BackgroundCommitDisabledForTests = true;
        try
        {
            using (storage)
            {
                PortableStorage.CommitJob job = PausedCommitJobWithMarker(storage, fixture);
                Assert(!PortableStorage.BackgroundCommitEnabled, "The lease check runs with the switch off.");
                string lockPath = Path.Combine(fixture.Shared, "tracker-exclusive-session.lock");
                byte[] lockBefore = File.ReadAllBytes(lockPath);
                long generation = Convert.ToInt64(CommitJobFence(fixture)["generation"]);
                using (
                    var mapping = new PortableStorage("DOMAIN\\mapper", Path.Combine(parent, "marker-mapper", "m.json"))
                )
                {
                    Assert(
                        !mapping.MapForFullSession(fixture.SystemId, fixture.Shared, "mapper-session")
                            && mapping.FullAccessRefusalText(fixture.SystemId).Contains(job.Actor + " on ")
                            && mapping.FullAccessRefusalText(fixture.SystemId).Contains("has a Commit in progress"),
                        "Choosing the folder for Full Access is refused with the pending Commit named."
                    );
                }
                using (PortableStorage other = OtherOperator(parent, fixture, "operator-b"))
                {
                    PortableStorage.PendingPublicationMarker marker;
                    Assert(
                        other.TryAcquireLease(fixture.SystemId, "operator-b-session", null, out marker)
                            == PortableStorage.LeaseAcquireOutcome.RefusedPendingPublication
                            && marker.Readable
                            && marker.JobId == job.JobId
                            && marker.Actor == job.Actor,
                        "B is refused while A's marker is fresh."
                    );
                    var answer =
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                other.LeaseAcquireJson(fixture.SystemId, "operator-b-session", null, null)
                            );
                    var pending = (Dictionary<string, object>)answer["pendingPublication"];
                    Assert(
                        Equals(answer["acquired"], false)
                            && Convert.ToString(pending["actor"]) == job.Actor
                            && Convert.ToString(pending["computer"]) == Environment.MachineName
                            && Convert.ToInt64(pending["heartbeatAgeSeconds"]) >= 0
                            && Equals(pending["stale"], false),
                        "lease-acquire tells the page who is publishing, from where and how long ago. "
                            + Json.Serialize(answer)
                    );
                    Assert(
                        File.ReadAllBytes(lockPath).SequenceEqual(lockBefore)
                            && Convert.ToInt64(CommitJobFence(fixture)["generation"]) == generation
                            && !other.HoldsLease(fixture.SystemId, "operator-b-session"),
                        "A refused acquire writes neither the lock file nor the fence."
                    );
                    var status =
                        (Dictionary<string, object>)
                            Json.DeserializeObject(other.PendingPublicationJson(fixture.SystemId));
                    Assert(
                        Convert.ToString(status["state"]) == "present"
                            && Convert.ToString(((Dictionary<string, object>)status["pendingPublication"])["jobId"])
                                == job.JobId,
                        "The Read-Only banner reads the marker."
                    );

                    // The race the ordering closes: no marker when B starts, one written before B's read.
                    File.Delete(PendingPublicationFile(fixture));
                    byte[] foreign = File.ReadAllBytes(lockPath);
                    PortableStorage.AfterLeaseLockOpenedForTests = system =>
                        File.WriteAllText(
                            PendingPublicationFile(fixture),
                            Json.Serialize(
                                new Dictionary<string, object>
                                {
                                    { "version", 1 },
                                    { "actor", "DOMAIN\\operator-c" },
                                    { "computer", "WORKSTATION-03" },
                                    { "jobId", "cccccccccccccccccccccccccccccccc" },
                                    { "fenceGeneration", 99 },
                                    { "startedUtc", DateTime.UtcNow.ToString("o") },
                                    { "heartbeatUtc", DateTime.UtcNow.ToString("o") },
                                    { "phase", "publishing" },
                                }
                            )
                        );
                    try
                    {
                        Assert(
                            other.TryAcquireLease(fixture.SystemId, "operator-b-session", null, out marker)
                                == PortableStorage.LeaseAcquireOutcome.RefusedPendingPublication
                                && marker.Actor == "DOMAIN\\operator-c"
                                && File.ReadAllBytes(lockPath).SequenceEqual(foreign),
                            "A marker written after B opened the lock file, before B read it, refuses B."
                        );
                    }
                    finally
                    {
                        PortableStorage.AfterLeaseLockOpenedForTests = null;
                    }
                    File.Delete(PendingPublicationFile(fixture));
                    Assert(
                        other.AcquireLease(fixture.SystemId, "operator-b-session")
                            && Convert.ToInt64(CommitJobFence(fixture)["generation"]) == generation + 1,
                        "With no marker the acquire is the usual one."
                    );
                    other.ReleaseLease(fixture.SystemId, "operator-b-session");
                }
            }
        }
        finally
        {
            PortableStorage.BackgroundCommitDisabledForTests = false;
        }
    }

    // B overrides A's fresh marker with a reason: audited, A gets a notice, and A's later resume stops on the moved
    // fence and adds a Recovery Center entry. A stale marker (no heartbeat for 7 days) does not block: it is cleared,
    // audited and noticed, and A's resume stops the same way.
    private static void RunPendingPublicationOverrideAndStale(string parent)
    {
        foreach (bool stale in new[] { false, true })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(
                parent,
                stale ? "commit-job-marker-stale" : "commit-job-marker-override",
                out storage
            );
            using (storage)
            {
                PortableStorage.CommitJob job = PausedCommitJobWithMarker(storage, fixture);
                using (PortableStorage other = OtherOperator(parent, fixture, "operator-b"))
                {
                    PortableStorage.PendingPublicationMarker marker;
                    if (stale)
                    {
                        MakePendingPublicationStale(fixture);
                        var answer =
                            (Dictionary<string, object>)
                                Json.DeserializeObject(
                                    other.LeaseAcquireJson(fixture.SystemId, "operator-b-session", null, null)
                                );
                        var takenOver = answer["takenOver"] as Dictionary<string, object>;
                        Assert(
                            Equals(answer["acquired"], true)
                                && answer["pendingPublication"] == null
                                && takenOver != null
                                && Convert.ToString(takenOver["actor"]) == job.Actor
                                && Convert.ToString(takenOver["computer"]) == Environment.MachineName
                                && Equals(takenOver["stale"], true)
                                && Convert.ToInt64(takenOver["heartbeatAgeSeconds"]) >= 8 * 86400,
                            "A stale marker does not block, and the answer says whose pending Commit was taken over. "
                                + Json.Serialize(answer)
                        );
                        Assert(
                            (
                                (Dictionary<string, object>)
                                    Json.DeserializeObject(
                                        other.LeaseAcquireJson(fixture.SystemId, "operator-b-session", null, null)
                                    )
                            )["takenOver"] == null,
                            "The take-over is reported once."
                        );
                        string[] lines = AuditActions(
                            other,
                            fixture.SystemId,
                            "PENDING PUBLICATION STALE MARKER CLEARED: "
                        );
                        Assert(
                            lines.Length == 1
                                && lines[0].Contains(job.Actor + "/" + Environment.MachineName + ", job " + job.JobId)
                                && lines[0].Contains("no activity for 8 days"),
                            "Clearing a stale marker is audited. " + String.Join(" / ", lines)
                        );
                    }
                    else
                    {
                        bool shortReason = false;
                        try
                        {
                            other.LeaseAcquireJson(
                                fixture.SystemId,
                                "operator-b-session",
                                job.JobId,
                                Encoding.UTF8.GetBytes("{\"reason\":\"no\"}")
                            );
                        }
                        catch (InvalidDataException)
                        {
                            shortReason = true;
                        }
                        Assert(shortReason, "A take-over needs a typed reason.");
                        var wrongJob = new PortableStorage.PendingPublicationTakeover
                        {
                            JobId = "dddddddddddddddddddddddddddddddd",
                            Reason = "Synthetic reason for a different job",
                        };
                        Assert(
                            other.TryAcquireLease(fixture.SystemId, "operator-b-session", wrongJob, out marker)
                                == PortableStorage.LeaseAcquireOutcome.RefusedPendingPublication,
                            "A take-over confirmed for another job is refused."
                        );
                        var answer =
                            (Dictionary<string, object>)
                                Json.DeserializeObject(
                                    other.LeaseAcquireJson(
                                        fixture.SystemId,
                                        "operator-b-session",
                                        job.JobId,
                                        Encoding.UTF8.GetBytes("{\"reason\":\"Workstation-01 was reimaged\"}")
                                    )
                                );
                        string[] lines = AuditActions(other, fixture.SystemId, "PENDING PUBLICATION OVERRIDDEN: ");
                        Assert(
                            Equals(answer["acquired"], true)
                                && lines.Length == 1
                                && lines[0]
                                    .StartsWith(
                                        "PENDING PUBLICATION OVERRIDDEN: "
                                            + job.Actor
                                            + "/"
                                            + Environment.MachineName
                                            + ", job "
                                            + job.JobId,
                                        StringComparison.Ordinal
                                    )
                                && lines[0].EndsWith("reason: Workstation-01 was reimaged", StringComparison.Ordinal),
                            "The take-over is audited with A, A's computer, the job and the reason. "
                                + String.Join(" / ", lines)
                        );
                    }
                    string notice = Path.Combine(
                        fixture.Shared,
                        "System",
                        "tracker-pending-publication-notice-" + job.JobId + ".json"
                    );
                    Assert(
                        !File.Exists(PendingPublicationFile(fixture))
                            && File.Exists(notice)
                            && Convert.ToString(CommitJobFence(fixture)["sessionId"]) == "operator-b-session",
                        "The marker is gone, a notice is left for A, and the fence names B."
                    );
                    other.ReleaseLease(fixture.SystemId, "operator-b-session");
                    // B starts a background Commit of their own before A's launcher comes back: its marker names B's
                    // job, and A's stopped job must leave it exactly as it is.
                    File.WriteAllText(
                        PendingPublicationFile(fixture),
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "version", 1 },
                                { "actor", "DOMAIN\\operator-b" },
                                { "computer", "WORKSTATION-02" },
                                { "jobId", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee" },
                                { "fenceGeneration", 7 },
                                { "startedUtc", DateTime.UtcNow.ToString("o") },
                                { "heartbeatUtc", DateTime.UtcNow.ToString("o") },
                                { "phase", "publishing" },
                            }
                        )
                    );
                    byte[] foreign = File.ReadAllBytes(PendingPublicationFile(fixture));
                    PortableStorage.CommitJobRunResult resumed = storage.RunCommitJobOnce(
                        fixture.SystemId,
                        CommitJobOptions(CommitJobClock.AddHours(1))
                    );
                    string recovery = storage.ReadRecoveryCenter(fixture.SystemId);
                    Assert(
                        File.Exists(PendingPublicationFile(fixture))
                            && File.ReadAllBytes(PendingPublicationFile(fixture)).SequenceEqual(foreign),
                        "A's stopped job leaves B's marker byte for byte."
                    );
                    Assert(
                        resumed.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                            && resumed.Message.Contains("DOMAIN\\operator-b on " + Environment.MachineName)
                            && resumed.Message.Contains(
                                stale ? "no activity for 7 days" : "Workstation-01 was reimaged"
                            )
                            && recovery.Contains("background-commit-stopped")
                            && !File.Exists(notice)
                            && !ReadOnlySeesCommit(fixture),
                        "A's resume stops on the moved fence, says who took over, and adds a Recovery Center entry. "
                            + resumed.Message
                    );
                }
            }
        }
    }

    // The same operator on the same computer clears its own orphaned marker when no unfinished local job names it,
    // and the clear is audited. While the job is still pending here, its own marker refuses a page session.
    private static void RunPendingPublicationSelfClear(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-self", out storage);
        using (storage)
        {
            PausedCommitJobWithMarker(storage, fixture);
            PortableStorage.PendingPublicationMarker marker;
            Assert(
                storage.TryAcquireLease(fixture.SystemId, "page-session-2", null, out marker)
                    == PortableStorage.LeaseAcquireOutcome.RefusedPendingPublication,
                "While this computer's job is pending, its marker refuses a page session."
            );
            storage.DeleteCommitJob(fixture.SystemId);
            Assert(
                storage.AcquireLease(fixture.SystemId, "page-session-2")
                    && !File.Exists(PendingPublicationFile(fixture)),
                "With no local job left, the operator's own orphaned marker is cleared."
            );
            string[] lines = AuditActions(storage, fixture.SystemId, "PENDING PUBLICATION CLEARED BY ITS OPERATOR: ");
            Assert(
                lines.Length == 1 && lines[0].Contains("DOMAIN\\" + fixture.SystemId + "/" + Environment.MachineName),
                "The self-clear is audited. " + String.Join(" / ", lines)
            );
            storage.ReleaseLease(fixture.SystemId, "page-session-2");
        }
    }

    // The heartbeat rewrites the marker while another thread holds RootLock (as a publish does for hours), and stops
    // once the job's lease is released.
    private static void RunPendingPublicationHeartbeat(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-heartbeat", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BeforeCommitJobPublishForTests = system =>
            {
                throw new IOException("Synthetic share drop.");
            };
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && storage.HoldsLease(fixture.SystemId, job.JobId),
                "A network error pauses the job and keeps its lease."
            );
            string before = Convert.ToString(PendingPublicationOnShare(fixture)["heartbeatUtc"]);
            object rootGate = typeof(PortableStorage)
                .GetMethod("RootLock", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(storage, new object[] { fixture.SystemId });
            var held = new ManualResetEvent(false);
            var release = new ManualResetEvent(false);
            var holder = new Thread(() =>
            {
                lock (rootGate)
                {
                    held.Set();
                    release.WaitOne(30000);
                }
            });
            holder.Start();
            held.WaitOne(10000);
            Thread.Sleep(20);
            bool finished;
            try
            {
                finished = Task.Run(() => storage.HeartbeatPendingPublications()).Wait(10000);
            }
            finally
            {
                release.Set();
                holder.Join(10000);
            }
            Dictionary<string, object> after = PendingPublicationOnShare(fixture);
            Assert(
                finished
                    && DateTime.Parse(Convert.ToString(after["heartbeatUtc"])) > DateTime.Parse(before)
                    && Convert.ToString(after["phase"]) == "paused",
                "The heartbeat writes the marker while RootLock is held elsewhere. " + Json.Serialize(after)
            );
            storage.ReleaseLease(fixture.SystemId, job.JobId);
            byte[] released = File.ReadAllBytes(PendingPublicationFile(fixture));
            storage.HeartbeatPendingPublications();
            Assert(
                File.ReadAllBytes(PendingPublicationFile(fixture)).SequenceEqual(released),
                "After the lease is released the heartbeat no longer writes the marker; it stays (D7)."
            );
        }
    }

    // S5 cannot clear the marker because another process holds it open with no sharing (a locked or unreadable
    // marker): the job pauses with its records committed, and the retry clears it, so no orphaned marker is left and
    // the COMMIT line is written once. A reader that has the marker open (as every reader opens it, sharing read,
    // write and delete) does not block the clear. A real share drop at S5 is in RunPendingPublicationShareDrop.
    private static void RunPendingPublicationClearRetry(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-clear", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            FileStream blocked = null;
            PortableStorage.BeforeCommitJobFinishForTests = system =>
            {
                if (blocked == null)
                    blocked = new FileStream(
                        PendingPublicationFile(fixture),
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.None
                    );
            };
            PortableStorage.CommitJobRunResult first;
            try
            {
                first = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobFinishForTests = null;
            }
            Assert(
                first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && first.Job.ManifestCommitted
                    && File.Exists(PendingPublicationFile(fixture))
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.Loaded,
                "A marker that cannot be cleared pauses the finished job; the job file stays. " + first.Message
            );
            blocked.Dispose();
            PortableStorage.CommitJobRunResult second;
            using (
                new FileStream(
                    PendingPublicationFile(fixture),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                )
            )
                second = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            Assert(
                second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && !File.Exists(PendingPublicationFile(fixture))
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None
                    && CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Length == 1,
                "The retry clears the marker and completes, leaving no orphan. " + second.Message
            );
        }
    }

    // A marker that cannot be read refuses as "try again" and the banner reads it as unknown; a missing one is none.
    // A take-over of the unreadable marker is audited, and one 7 days old by its file time is stale.
    private static void RunPendingPublicationUnreadable(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-partial", out storage);
        using (storage)
        using (PortableStorage other = OtherOperator(parent, fixture, "operator-b"))
        {
            storage.ReleaseLease(fixture.SystemId, CommitJobPageSession);
            Assert(
                Convert.ToString(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(other.PendingPublicationJson(fixture.SystemId))
                    )["state"]
                ) == "none",
                "No marker reads as none."
            );
            File.WriteAllText(PendingPublicationFile(fixture), "{\"version\":1,\"actor\":\"DOMAIN\\\\op");
            PortableStorage.PendingPublicationMarker marker;
            Assert(
                other.TryAcquireLease(fixture.SystemId, "operator-b-session", null, out marker)
                    == PortableStorage.LeaseAcquireOutcome.RefusedPendingPublication
                    && !marker.Readable
                    && other
                        .LeaseAcquireJson(fixture.SystemId, "operator-b-session", null, null)
                        .Contains("\"readable\":false")
                    && other.PendingPublicationJson(fixture.SystemId) == "{\"state\":\"unknown\"}",
                "A partial marker refuses as unknown and the banner reads it as unknown."
            );
            var takeover = new PortableStorage.PendingPublicationTakeover
            {
                JobId = PortableStorage.UnreadablePendingPublicationJob,
                Reason = "The record is damaged",
            };
            Assert(
                other.TryAcquireLease(fixture.SystemId, "operator-b-session", takeover, out marker)
                    == PortableStorage.LeaseAcquireOutcome.Acquired
                    && !File.Exists(PendingPublicationFile(fixture))
                    && AuditActions(
                        other,
                        fixture.SystemId,
                        "PENDING PUBLICATION OVERRIDDEN: unknown operator/unknown computer"
                    ).Length == 1,
                "Taking over an unreadable marker clears it and is audited."
            );
            other.ReleaseLease(fixture.SystemId, "operator-b-session");
            File.WriteAllText(PendingPublicationFile(fixture), "not json");
            File.SetLastWriteTimeUtc(PendingPublicationFile(fixture), DateTime.UtcNow.AddDays(-8));
            Assert(
                other.AcquireLease(fixture.SystemId, "operator-b-session")
                    && AuditActions(
                        other,
                        fixture.SystemId,
                        "PENDING PUBLICATION STALE MARKER CLEARED: unknown operator"
                    ).Length == 1,
                "An unreadable marker last written 8 days ago is stale."
            );
            other.ReleaseLease(fixture.SystemId, "operator-b-session");
        }
    }

    // D9: background Commit is offered only when the records file requires the marker-aware release or newer.
    private static void RunBackgroundCommitVersionGate(string parent)
    {
        Assert(
            !PortableStorage.MinimumVersionAllowsBackgroundCommit("1.9.7")
                && PortableStorage.MinimumVersionAllowsBackgroundCommit(PortableStorage.MarkerAwareApplicationVersion)
                && PortableStorage.MinimumVersionAllowsBackgroundCommit("2.0.0")
                && !PortableStorage.MinimumVersionAllowsBackgroundCommit("not a version")
                && PortableStorage.CompareApplicationVersions(
                    PortableStorage.CurrentApplicationVersion,
                    PortableStorage.MarkerAwareApplicationVersion
                ) >= 0,
            "The gate compares the records file's minimum version with the marker-aware release, which this release"
                + " is or follows."
        );
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-gate", out storage);
        byte[] statusRequest = Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}");
        using (storage)
        {
            Assert(
                storage.BackgroundCommitOffered(fixture.SystemId)
                    && storage
                        .WorkspaceStatus(fixture.SystemId, statusRequest)
                        .Contains("\"backgroundCommit\":true"),
                "Records that require this release offer background Commit."
            );
            // A new system whose first records file allows 1.9.7.
            var database =
                (Dictionary<string, object>)Json.DeserializeObject(storage.ReadManifest(fixture.SystemId));
            database["minimumApplicationVersion"] = "1.9.7";
            string olderShare = Path.Combine(parent, "commit-job-marker-gate-older-share");
            Directory.CreateDirectory(olderShare);
            using (
                var older = new PortableStorage(
                    "DOMAIN\\gate-operator",
                    Path.Combine(parent, "commit-job-marker-gate-older", "m.json")
                )
            )
            {
                Assert(older.MapForFullSession("gate-older", olderShare, "gate-session"), "The older system maps.");
                older.PublishWorkspace(
                    "gate-older",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object> { { "database", database }, { "csv", "older" } }
                        )
                    )
                );
                Assert(
                    older.ReadManifest("gate-older").Contains("\"minimumApplicationVersion\":\"1.9.7\"")
                        && !older.BackgroundCommitOffered("gate-older")
                        && older
                            .WorkspaceStatus("gate-older", statusRequest)
                            .Contains("\"backgroundCommit\":false"),
                    "Records an older release may still open do not offer background Commit; Commit runs in the foreground."
                );
            }
            // A records file version 4 in the system folder has no minimum: reading it migrates one in, but the
            // gate goes by the file as the system folder stores it.
            string legacyShare = Path.Combine(parent, "commit-job-marker-gate-legacy-share"),
                legacyPath = Path.Combine(legacyShare, "System", "information-system-user-tracker.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var legacy = (Dictionary<string, object>)Json.DeserializeObject(Database("legacy@example.mil"));
            legacy["version"] = 4;
            File.WriteAllText(legacyPath, Json.Serialize(legacy), new UTF8Encoding(false));
            using (
                var legacyStorage = new PortableStorage(
                    "DOMAIN\\gate-operator",
                    Path.Combine(parent, "commit-job-marker-gate-legacy", "m.json")
                )
            )
            {
                Assert(
                    legacyStorage.MapForFullSession("gate-legacy", legacyShare, "gate-session"),
                    "The legacy system maps."
                );
                Assert(
                    legacyStorage
                        .ReadManifest("gate-legacy")
                        .Contains(
                            "\"minimumApplicationVersion\":\"" + PortableStorage.CurrentApplicationVersion + "\""
                        )
                        && !File.ReadAllText(legacyPath).Contains("minimumApplicationVersion")
                        && !legacyStorage.BackgroundCommitOffered("gate-legacy"),
                    "A records file version 4 on the share does not offer background Commit."
                );
            }
            PortableStorage.BackgroundCommitDisabledForTests = true;
            try
            {
                Assert(!storage.BackgroundCommitOffered(fixture.SystemId), "With the switch off nothing is offered.");
            }
            finally
            {
                PortableStorage.BackgroundCommitDisabledForTests = false;
            }
        }
    }

    // A heartbeat that already read A's marker cannot write it back after S5 cleared it: the heartbeat is held between
    // its read and its write while S5 runs. The heartbeat holds the lease lock from its read to its write, and the run
    // takes that lock (at S1 and again for the clear), so S5 deletes the marker after the heartbeat's write, and no
    // marker is left.
    private static void RunPendingPublicationHeartbeatRace(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-race", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            bool failed = false;
            PortableStorage.BeforeCommitJobFinishForTests = system =>
            {
                if (failed)
                    return;
                failed = true;
                throw new IOException("Synthetic share error at S5.");
            };
            PortableStorage.CommitJobRunResult first;
            try
            {
                first = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobFinishForTests = null;
            }
            Assert(
                first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && first.Job.ManifestCommitted
                    && File.Exists(PendingPublicationFile(fixture)),
                "The job pauses before S5 with its records committed and its marker kept. " + first.Message
            );
            var reached = new ManualResetEvent(false);
            var proceed = new ManualResetEvent(false);
            PortableStorage.BeforePendingPublicationHeartbeatWriteForTests = system =>
            {
                reached.Set();
                proceed.WaitOne(30000);
            };
            Task<PortableStorage.CommitJobRunResult> finish = null;
            Task heartbeat = null;
            try
            {
                heartbeat = Task.Run(() => storage.HeartbeatPendingPublications());
                Assert(reached.WaitOne(10000), "The heartbeat read the marker and waits before its write.");
                finish = Task.Run(() =>
                    storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)))
                );
                // Time for S5 to run to its end if nothing held it back.
                finish.Wait(1000);
            }
            finally
            {
                proceed.Set();
                if (heartbeat != null)
                    heartbeat.Wait(30000);
                PortableStorage.BeforePendingPublicationHeartbeatWriteForTests = null;
            }
            Assert(finish.Wait(30000), "S5 finishes once the heartbeat is done.");
            Assert(
                finish.Result.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && !File.Exists(PendingPublicationFile(fixture))
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None,
                "S5 completes and no marker is written back after its clear. " + finish.Result.Message
            );
            storage.HeartbeatPendingPublications();
            Assert(!File.Exists(PendingPublicationFile(fixture)), "A later heartbeat writes nothing either.");
        }
    }

    // The system folder reached through a directory junction (mklink /J needs no admin). Removing the junction makes
    // the folder stop answering, as a dropped share does, while the job's open lock file handle stays valid; making
    // it again brings the folder back.
    private static void MakeShareJunction(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo(
            "cmd.exe",
            "/c mklink /J \"" + link + "\" \"" + target + "\""
        )
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(start))
        {
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert(
                process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
                "The test junction could not be made: " + link
            );
        }
    }

    // The system folder stops answering: GET pending-publication says unknown (never none), a heartbeat keeps the
    // marker registered and writes it again once the folder is back, and a drop during S5's clear pauses the job with
    // its job file kept; the run after the folder is back clears the marker and completes, leaving no orphan.
    private static void RunPendingPublicationShareDrop(string parent)
    {
        string target = Path.Combine(parent, "commit-job-marker-drop-target"),
            link = Path.Combine(parent, "commit-job-marker-drop-link");
        Directory.CreateDirectory(target);
        MakeShareJunction(link, target);
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(
            parent,
            "commit-job-marker-drop",
            out storage,
            Path.Combine(link, "share")
        );
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BeforeCommitJobPublishForTests = system =>
            {
                throw new IOException("Synthetic network error.");
            };
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && storage.HoldsLease(fixture.SystemId, job.JobId)
                    && File.Exists(PendingPublicationFile(fixture)),
                "A network error pauses the job with its lease and marker."
            );
            string before = Convert.ToString(PendingPublicationOnShare(fixture)["heartbeatUtc"]);

            Directory.Delete(link, false);
            Assert(!Directory.Exists(fixture.Shared), "The system folder no longer answers.");
            Assert(
                storage.PendingPublicationJson(fixture.SystemId) == "{\"state\":\"unknown\"}"
                    && !storage.ReadPendingPublicationMarker(fixture.SystemId).Readable,
                "A folder that does not answer is unknown, never none."
            );
            storage.HeartbeatPendingPublications();
            MakeShareJunction(link, target);
            Thread.Sleep(20);
            storage.HeartbeatPendingPublications();
            Assert(
                DateTime.Parse(Convert.ToString(PendingPublicationOnShare(fixture)["heartbeatUtc"]))
                    > DateTime.Parse(before),
                "The heartbeat survived the tick without the folder and writes again once it is back."
            );

            bool dropped = false;
            PortableStorage.BeforeCommitJobFinishForTests = system =>
            {
                if (dropped)
                    return;
                dropped = true;
                Directory.Delete(link, false);
            };
            PortableStorage.CommitJobRunResult first;
            try
            {
                first = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            }
            finally
            {
                PortableStorage.BeforeCommitJobFinishForTests = null;
                if (!Directory.Exists(link))
                    MakeShareJunction(link, target);
            }
            PortableStorage.CommitJobLoadResult kept = storage.LoadCommitJob(fixture.SystemId);
            Assert(
                dropped
                    && first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && first.Job.ManifestCommitted
                    && kept.Status == PortableStorage.CommitJobLoadStatus.Loaded
                    && File.Exists(PendingPublicationFile(fixture))
                    && Convert.ToString(PendingPublicationOnShare(fixture)["jobId"]) == job.JobId,
                "A share drop during S5's clear pauses the job and keeps the job file; the marker is still there. "
                    + first.Message
            );
            PortableStorage.CommitJobRunResult second = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddHours(2))
            );
            Assert(
                second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && !File.Exists(PendingPublicationFile(fixture))
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None
                    && CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Length == 1,
                "Once the folder is back the retry clears the marker and completes, leaving no orphan. "
                    + second.Message
            );
        }
    }

    // An ended job whose marker clear fails (the marker is held open with no sharing) keeps the marker only until the
    // clear succeeds: the heartbeat timer tries it again, and so does the next launcher start, which finds the ended
    // job. Here the job stops because another workstation took Full Access while its launcher was closed.
    private static void RunPendingPublicationEndedClear(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-ended", out storage);
        byte[] marker;
        using (storage)
        {
            PausedCommitJobWithMarker(storage, fixture);
            MoveCommitJobFence(fixture);
            marker = File.ReadAllBytes(PendingPublicationFile(fixture));
            PortableStorage.CommitJobRunResult stopped;
            using (new FileStream(PendingPublicationFile(fixture), FileMode.Open, FileAccess.Read, FileShare.None))
                stopped = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            Assert(
                stopped.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && File.ReadAllBytes(PendingPublicationFile(fixture)).SequenceEqual(marker),
                "The job stops; its marker could not be cleared yet. " + stopped.Message
            );
            storage.HeartbeatPendingPublications();
            Assert(!File.Exists(PendingPublicationFile(fixture)), "The next timer tick clears the ended job's marker.");
            storage.HeartbeatPendingPublications();
            Assert(!File.Exists(PendingPublicationFile(fixture)), "Nothing is written back.");
        }

        // The clear never succeeded before the launcher closed: the next start clears it.
        File.WriteAllBytes(PendingPublicationFile(fixture), marker);
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            var runner = new CommitJobRunner(restarted);
            Assert(
                !runner.ResumeAtStartup() && !File.Exists(PendingPublicationFile(fixture)),
                "The launcher start reports the stopped job and clears the marker it left."
            );
            Assert(
                restarted.LoadCommitJob(fixture.SystemId).Job.Phase == "stopped",
                "The stopped job is kept for the operator."
            );
        }
    }

    // The marker's heartbeat and its file's last write time (which the system folder's file server stamps).
    private static void SetPendingPublicationTimes(CommitJobFixture fixture, DateTime heartbeatUtc, DateTime writtenUtc)
    {
        Dictionary<string, object> marker = PendingPublicationOnShare(fixture);
        marker["heartbeatUtc"] = heartbeatUtc.ToString("o");
        File.WriteAllText(PendingPublicationFile(fixture), Json.Serialize(marker));
        File.SetLastWriteTimeUtc(PendingPublicationFile(fixture), writtenUtc);
    }

    // No activity for 8 days: both the heartbeat and the marker file's last write time are 8 days old.
    private static void MakePendingPublicationStale(CommitJobFixture fixture)
    {
        DateTime old = DateTime.UtcNow.AddDays(-8);
        SetPendingPublicationTimes(fixture, old, old);
    }

    // D5's stale rule does not trust the job computer's clock alone. A heartbeat 8 days old on a marker file written
    // just now (A's clock runs days behind) is not stale, so B is refused and A's marker stays. A heartbeat ahead of
    // the reader's clock (A's clock runs fast, or a damaged time) is not used, so it cannot keep a marker fresh: the
    // file time counts, and once that is 8 days old the marker is stale.
    private static void RunPendingPublicationClock(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-clock", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = PausedCommitJobWithMarker(storage, fixture);
            using (PortableStorage other = OtherOperator(parent, fixture, "operator-b"))
            {
                DateTime now = DateTime.UtcNow;
                SetPendingPublicationTimes(fixture, now.AddDays(-8), now);
                PortableStorage.PendingPublicationMarker marker;
                Assert(
                    other.TryAcquireLease(fixture.SystemId, "operator-b-session", null, out marker)
                        == PortableStorage.LeaseAcquireOutcome.RefusedPendingPublication
                        && marker.Readable
                        && marker.JobId == job.JobId
                        && !marker.Stale(DateTime.UtcNow)
                        && DateTime.UtcNow - marker.ActivityAtUtc < TimeSpan.FromHours(1)
                        && File.Exists(PendingPublicationFile(fixture)),
                    "A heartbeat 8 days old on a marker file written just now is not stale: B is refused."
                );
                SetPendingPublicationTimes(fixture, now.AddDays(30), now.AddDays(-2));
                marker = other.ReadPendingPublicationMarker(fixture.SystemId);
                Assert(
                    marker.Readable
                        && !marker.Stale(DateTime.UtcNow)
                        && Math.Abs((DateTime.UtcNow - marker.ActivityAtUtc - TimeSpan.FromDays(2)).TotalHours) < 1,
                    "A heartbeat in the future is not used; the file's last write time is the last activity."
                );
                SetPendingPublicationTimes(fixture, now.AddDays(30), now.AddDays(-8));
                Assert(
                    other.TryAcquireLease(fixture.SystemId, "operator-b-session", null, out marker)
                        == PortableStorage.LeaseAcquireOutcome.Acquired
                        && !File.Exists(PendingPublicationFile(fixture))
                        && AuditActions(other, fixture.SystemId, "PENDING PUBLICATION STALE MARKER CLEARED: ").Length
                            == 1,
                    "A marker whose heartbeat is in the future and whose file was last written 8 days ago is stale."
                );
                other.ReleaseLease(fixture.SystemId, "operator-b-session");
            }
        }
    }

    // While the job holds its lease and the fence names it, a marker that cannot be read can only be the job's own (a
    // write cut off by a network drop): the heartbeat writes it again, and S5 deletes it and completes instead of
    // pausing for good with the lease held. Without the job's lease the marker may be another job's, so the clear
    // still refuses to delete it.
    private static void RunPendingPublicationUnreadableWhileHeld(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-held-unreadable", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BeforeCommitJobPublishForTests = system =>
            {
                throw new IOException("Synthetic share drop.");
            };
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && storage.HoldsLease(fixture.SystemId, job.JobId),
                "A network error pauses the job and keeps its lease."
            );
            File.WriteAllText(PendingPublicationFile(fixture), "{\"version\":1,\"actor\":\"DOMAIN\\\\op");
            storage.HeartbeatPendingPublications();
            Dictionary<string, object> rewritten = PendingPublicationOnShare(fixture);
            Assert(
                Convert.ToString(rewritten["jobId"]) == job.JobId && Convert.ToString(rewritten["actor"]) == job.Actor,
                "The heartbeat writes a marker that cannot be read again while the job holds its lease. "
                    + Json.Serialize(rewritten)
            );
            PortableStorage.BeforeCommitJobFinishForTests = system =>
                File.WriteAllText(PendingPublicationFile(fixture), "not json");
            PortableStorage.CommitJobRunResult finished;
            try
            {
                finished = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            }
            finally
            {
                PortableStorage.BeforeCommitJobFinishForTests = null;
            }
            Assert(
                finished.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && !File.Exists(PendingPublicationFile(fixture))
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None
                    && CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Length == 1,
                "A marker that cannot be read after S3 is the job's own; S5 clears it and completes. " + finished.Message
            );
            File.WriteAllText(PendingPublicationFile(fixture), "not json");
            bool refused = false;
            try
            {
                storage.ClearPendingPublicationMarker(fixture.SystemId, job.JobId);
            }
            catch (IOException)
            {
                refused = true;
            }
            Assert(
                refused && File.Exists(PendingPublicationFile(fixture)),
                "Without the job's lease a marker that cannot be read is not deleted; it may be another job's."
            );
        }
    }

    // The lifecycle timer runs ExpireLeases on the UI thread. A lease lock held elsewhere (an ended job's marker clear
    // waiting on a share that hangs) must not stall it: that lease is skipped for the tick, and a later tick expires it.
    private static void RunExpireLeasesSkipsBusyLease(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-expire", out storage);
        using (storage)
        {
            object gate = typeof(PortableStorage)
                .GetMethod("LeaseLock", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(storage, new object[] { fixture.SystemId });
            var held = new ManualResetEvent(false);
            var release = new ManualResetEvent(false);
            var holder = new Thread(() =>
            {
                lock (gate)
                {
                    held.Set();
                    release.WaitOne(30000);
                }
            });
            holder.Start();
            held.WaitOne(10000);
            bool finished;
            try
            {
                finished = Task.Run(() => storage.ExpireLeases(TimeSpan.Zero)).Wait(5000);
            }
            finally
            {
                release.Set();
                holder.Join(10000);
            }
            Assert(
                finished && storage.HoldsLease(fixture.SystemId, CommitJobPageSession),
                "ExpireLeases does not wait for a lease lock held elsewhere; that lease is skipped for this tick."
            );
            storage.ExpireLeases(TimeSpan.Zero);
            Assert(!storage.HoldsLease(fixture.SystemId, CommitJobPageSession), "A later tick expires the lease.");
        }
    }

    // A stale marker cleared when the operator chose the folder (MapForFullSession) is reported with the page's next
    // lease-acquire for that session, once, so the page can say whose pending Commit was taken over.
    private static void RunPendingPublicationStaleAtFolderChoice(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-marker-stale-map", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = PausedCommitJobWithMarker(storage, fixture);
            MakePendingPublicationStale(fixture);
            using (
                var mapping = new PortableStorage("DOMAIN\\mapper", Path.Combine(parent, "marker-stale-mapper", "m.json"))
            )
            {
                Assert(
                    mapping.MapForFullSession(fixture.SystemId, fixture.Shared, "mapper-session")
                        && !File.Exists(PendingPublicationFile(fixture)),
                    "Choosing the folder for Full Access takes over the stale marker."
                );
                var answer =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(mapping.LeaseAcquireJson(fixture.SystemId, "mapper-session", null, null));
                var takenOver = answer["takenOver"] as Dictionary<string, object>;
                Assert(
                    Equals(answer["acquired"], true)
                        && takenOver != null
                        && Convert.ToString(takenOver["actor"]) == job.Actor
                        && Equals(takenOver["stale"], true),
                    "The page's next lease-acquire reports whose pending Commit the folder choice took over. "
                        + Json.Serialize(answer)
                );
                Assert(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                mapping.LeaseAcquireJson(fixture.SystemId, "mapper-session", null, null)
                            )
                    )["takenOver"] == null,
                    "It is reported once."
                );
                mapping.ReleaseLease(fixture.SystemId, "mapper-session");
            }
        }
    }
}
