using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// More cases of the start-up checks (PortableStartChecks.cs, PortableStartChecksGate.cs): a background Commit that
// reaches the system folder through a UNC path, a gate that takes minutes, what a paused job is told, and the smaller
// rules of the choke point. The fixtures are in PortableStartChecksTests.cs, PortableStartChecksGateTests.cs and
// PortableStorageTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunStartChecksJobCases(string parent)
    {
        RunStartChecksUncStandIn(parent);
        RunStartChecksLongGate(parent);
        RunStartChecksJobSubjects(parent);
        RunStartChecksRecordHeldOpen(parent);
        RunStartChecksCatalogOnlyMissing(parent);
        RunStartChecksLegacyRecovery(parent);
    }

    private static string NewestAuditLog(string shared)
    {
        return Directory
            .GetFiles(Path.Combine(shared, "System", "Audit Logs"), "audit-*.jsonl")
            .OrderBy(file => file, StringComparer.Ordinal)
            .Last();
    }

    // Changes one entry of the audit log in place and returns the file's bytes as they were.
    private static byte[] ChangeAuditEntry(string log)
    {
        byte[] good = File.ReadAllBytes(log);
        string changed = Encoding.UTF8.GetString(good).Replace("synthetic session", "synthetic sessioN");
        Assert(changed != Encoding.UTF8.GetString(good), "The fixture's audit log holds the entry to change.");
        File.WriteAllBytes(log, Encoding.UTF8.GetBytes(changed));
        return good;
    }

    private static string MappedRoot(PortableStorage storage, string systemId)
    {
        return ((string)InvokePrivate(storage, "Root", systemId)).TrimEnd('\\');
    }

    // A job started on a mapped drive (a junction stands in for Z:) continues while the drive does not answer, through
    // the UNC path behind it, and its audit stage fails. The failure is saved under the mapped folder's name, not the
    // UNC path's. So when the drive answers again and the complete check passes there, the failure is removed, and a
    // later job that again goes through the UNC path is not refused for it.
    private static void RunStartChecksUncStandIn(string parent)
    {
        string target = Path.Combine(parent, "sc-unc-target"),
            link = Path.Combine(parent, "sc-unc-drive"),
            unc = Path.Combine(target, "share");
        Directory.CreateDirectory(target);
        MakeShareJunction(link, target);
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sc-unc", out first, Path.Combine(link, "share"));
        using (first)
        {
            first.MappedDriveUnc = path => unc;
            first.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            StartCommitJob(first, fixture);
        }
        Directory.Delete(link, false);
        string log = NewestAuditLog(unc),
            mapped = Path.GetFullPath(fixture.Shared).TrimEnd('\\'),
            keyed,
            standIn;
        byte[] good = ChangeAuditEntry(log);
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            restarted.OfflineFiles = new FakeOfflineFiles();
            restarted.MappedDriveUnc = path => unc;
            restarted.MapForCommitJob(fixture.SystemId, fixture.Shared, unc);
            keyed = StartChecksRecordFile(restarted, fixture.Shared);
            standIn = StartChecksRecordFile(restarted, unc);
            Assert(
                String.Equals(MappedRoot(restarted, fixture.SystemId), unc, StringComparison.OrdinalIgnoreCase)
                    && !String.Equals(keyed, standIn, StringComparison.OrdinalIgnoreCase),
                "The job reaches the system folder through the UNC path. " + MappedRoot(restarted, fixture.SystemId)
            );
            PortableStorage.CommitJobRunResult run = restarted.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                    && restarted.StartChecksSummary(fixture.SystemId).Contains(";failure=audit;")
                    && File.Exists(keyed)
                    && !File.Exists(standIn),
                "The failure found through the UNC path is saved under the mapped folder's name. "
                    + run.Outcome
                    + " "
                    + run.Message
                    + " "
                    + restarted.StartChecksSummary(fixture.SystemId)
            );

            // The drive answers again: the saved folder replaces the UNC path, and the failure is still known there.
            File.WriteAllBytes(log, good);
            MakeShareJunction(link, target);
            restarted.CachedMappings(false, false);
            Assert(
                String.Equals(MappedRoot(restarted, fixture.SystemId), mapped, StringComparison.OrdinalIgnoreCase)
                    && restarted.StartChecksSummary(fixture.SystemId).Contains(";failure=audit;")
                    && !restarted.StartChecksAllowWrites(fixture.SystemId),
                "With the mapped drive back the same failure refuses a write to the system folder. "
                    + MappedRoot(restarted, fixture.SystemId)
                    + " "
                    + restarted.StartChecksSummary(fixture.SystemId)
            );
            Assert(
                restarted.MapForFullSession(fixture.SystemId, fixture.Shared, "sc-unc-session"),
                "The operator takes Full Access on the mapped drive."
            );
            restarted.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                restarted.StartChecksPassed(fixture.SystemId) && !File.Exists(keyed) && !File.Exists(standIn),
                "The complete check on the mapped drive passes and removes the failure. "
                    + restarted.StartChecksSummary(fixture.SystemId)
            );
            restarted.DeleteCommitJob(fixture.SystemId);
        }

        // A later launcher run goes through the UNC path again: nothing is remembered against it.
        Directory.Delete(link, false);
        using (var later = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            later.MappedDriveUnc = path => unc;
            later.MapForCommitJob(fixture.SystemId, fixture.Shared, unc);
            Assert(
                String.Equals(MappedRoot(later, fixture.SystemId), unc, StringComparison.OrdinalIgnoreCase)
                    && later.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("pending", "pending", "pending", "none") + ";unfinished=0;needed=false"
                    && later.StartChecksRefusalText(fixture.SystemId) == StartChecksPendingText,
                "A later run through the UNC path finds no failure remembered. "
                    + later.StartChecksSummary(fixture.SystemId)
            );
        }
    }

    // Makes the lease this launcher holds for the system look as if it was last renewed that long ago.
    private static void AgeHeldLease(PortableStorage storage, string systemId, TimeSpan age)
    {
        var leases = (IDictionary)
            typeof(PortableStorage)
                .GetField("heldLeases", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(storage);
        object held = leases[systemId];
        held.GetType().GetField("LastRenewedUtc").SetValue(held, DateTime.UtcNow - age);
    }

    // What holds while a job's gate is part-way (its records stage passed, its audit stage running) and four minutes
    // have gone by with no renewal of the lease and no heartbeat of the marker. Returns "" when all of it holds,
    // otherwise what did not.
    private static string LongGateState(PortableStorage storage, CommitJobFixture fixture, string before)
    {
        var problems = new List<string>();
        Action<bool, string> expect = (holds, what) =>
        {
            if (!holds)
                problems.Add(what);
        };
        string jobId = storage.LoadCommitJob(fixture.SystemId).Job.JobId;
        DateTime old = DateTime.UtcNow.AddMinutes(-4);
        expect(
            CommitJobSharedZips(fixture).Length == 0 && CommitJobManifestHash(fixture) == before,
            "nothing was copied before the gate finished"
        );
        Dictionary<string, object> marker = PendingPublicationOnShare(fixture);
        expect(
            Convert.ToString(marker["jobId"]) == jobId && Convert.ToString(marker["phase"]) == "publishing",
            "the marker names the job: " + Json.Serialize(marker)
        );
        AgeHeldLease(storage, fixture.SystemId, TimeSpan.FromMinutes(4));
        SetPendingPublicationTimes(fixture, old, old);
        // The launcher expires a lease that was not renewed for 3 minutes, but never while a job is active.
        expect(TrackerContext.LifecycleBusy(0, false, true), "leases are not expired while a job is active");
        // The marker's heartbeat runs on its own timer thread. It must not wait for the gate.
        expect(
            Task.Run(() => storage.HeartbeatPendingPublications()).Wait(10000),
            "the marker's heartbeat does not wait for the gate"
        );
        marker = PendingPublicationOnShare(fixture);
        Dictionary<string, object> fence = CommitJobFence(fixture);
        expect(
            DateTime.Parse(
                Convert.ToString(marker["heartbeatUtc"]),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
            ) > old.AddMinutes(3)
                && Convert.ToString(marker["phase"]) == "publishing"
                && Convert.ToString(marker["jobId"]) == jobId,
            "the heartbeat wrote the marker during the gate: " + Json.Serialize(marker)
        );
        expect(
            Convert.ToString(fence["sessionId"]) == jobId
                && Convert.ToInt64(fence["generation"], CultureInfo.InvariantCulture)
                    == Convert.ToInt64(marker["fenceGeneration"], CultureInfo.InvariantCulture),
            "the fence names the job with the marker's generation: " + Json.Serialize(fence)
        );
        expect(
            storage.HoldsLease(fixture.SystemId, jobId) && storage.OwnsLease(fixture.SystemId, jobId),
            "the job holds its lease, also by the fence in the system folder"
        );
        expect(
            CommitJobSharedZips(fixture).Length == 0 && CommitJobManifestHash(fixture) == before,
            "nothing was copied while the gate waited"
        );
        return String.Join("; ", problems);
    }

    // A job that continues in a new launcher run, whose gate takes minutes before the first copy. Part-way through the
    // gate the lease is made four minutes old and the marker's heartbeat four minutes old. The job keeps its lease, the
    // fence still names it, the marker is kept fresh by its own timer, nothing has been copied, and the job then
    // completes.
    private static void RunStartChecksLongGate(string parent)
    {
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sc-job-long", out first);
        string before;
        using (first)
        {
            first.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            StartCommitJob(first, fixture);
            before = CommitJobManifestHash(fixture);
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            restarted.Map(fixture.SystemId, fixture.Shared);
            int reached = 0;
            string state = null;
            PortableStorage.AuditShareProbeForTests = probe =>
            {
                if (
                    !probe.StartsWith("list:", StringComparison.Ordinal)
                    || !restarted
                        .StartChecksSummary(fixture.SystemId)
                        .StartsWith("records=passed;audit=pending;backup=pending;", StringComparison.Ordinal)
                    || Interlocked.Increment(ref reached) != 1
                )
                    return;
                try
                {
                    state = LongGateState(restarted, fixture, before);
                }
                catch (Exception error)
                {
                    state = error.ToString();
                }
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = restarted.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            Assert(
                reached >= 1 && state == "",
                "Four minutes into a job's gate, before its first copy, the lease, the fence and the marker are the job's. "
                    + state
            );
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobSharedZips(fixture).Length == 2
                    && ReadOnlySeesCommit(fixture)
                    && restarted.StartChecksPassed(fixture.SystemId),
                "The job whose gate took minutes then publishes and completes. " + run.Outcome + " " + run.Message
            );
        }
    }

    // What a stopped Commit names as the check that stopped it. A job whose earlier run wrote its records, continued in
    // a new launcher run that finds a changed audit entry, ends and is told that the audit log's check stopped it. A
    // backup stage that fails names the backups, and is remembered as the backup stage's failure.
    private static void RunStartChecksJobSubjects(string parent)
    {
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sc-job-subject", out first);
        using (first)
        {
            first.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            StartCommitJob(first, fixture);
            PortableStorage.CommitJobRunResult wrote,
                prepared;
            try
            {
                PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
                wrote = first.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                PortableStorage.FailAfterStageForTests = "publication-prepared";
                prepared = first.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                wrote.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && prepared.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && ReadOnlySeesCommit(fixture),
                "The job wrote its records, then paused twice. " + wrote.Message + " / " + prepared.Message
            );
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            restarted.Map(fixture.SystemId, fixture.Shared);
            ChangeAuditEntry(NewestAuditLog(fixture.Shared));
            string before = SystemFolderDocuments(fixture);
            PortableStorage.CommitJobRunResult run = restarted.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddHours(2))
            );
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                    && run.Message.StartsWith(
                        "This run of the background Commit stopped at its check of the audit log in the system folder"
                            + " and copied no records or documents: ",
                        StringComparison.Ordinal
                    )
                    && run.Message.EndsWith(
                        " An earlier run of this Commit may already have written its records there. Your changes are"
                            + " kept in the local copy on this computer. Reconnect in Full Access or select Verify Storage to"
                            + " run the complete check. After it passes, Commit again to finish.",
                        StringComparison.Ordinal
                    )
                    && restarted
                        .StartChecksSummary(fixture.SystemId)
                        .Contains("audit=failed;backup=pending;failure=audit")
                    && run.Job.LateCopies.Problem == "stopped"
                    && run.Job.LateCopies.Told
                    && !File.ReadAllText(NewestAuditLog(fixture.Shared)).Contains("COMMIT COPIES")
                    && SystemFolderDocuments(fixture) == before,
                "A job that wrote its records earlier is told that the audit log's check stopped this run, and the run copied no Document. "
                    + run.Outcome
                    + " "
                    + run.Message
            );
            restarted.DeleteCommitJob(fixture.SystemId);
        }

        MoveFixture stage = NewMoveFixture(parent, "sc-subject-backup");
        try
        {
            RestartLauncher(stage, parent);
            InvalidDataException refusal = null;
            try
            {
                InvokePrivate(
                    stage.Storage,
                    "RunStartCheck",
                    stage.Shared,
                    GateCatalog(stage.Shared),
                    (Action)(() => { }),
                    InvokePrivate(stage.Storage, "StartChecksRunFor", stage.Shared),
                    2,
                    (Action)(
                        () =>
                        {
                            throw new InvalidDataException("Synthetic backup failure.");
                        }
                    )
                );
            }
            catch (InvalidDataException error)
            {
                refusal = error;
            }
            Assert(
                refusal != null
                    && Convert.ToString(refusal.Data["raptor-commit-check-subject"])
                        == "its check of the backups in the system folder"
                    && refusal.Message
                        == "This Commit run stopped before it copied any records or documents to the system folder:"
                            + " Synthetic backup failure. Your changes are kept in the local copy on this computer."
                    && stage.Storage.StartChecksSummary(stage.SystemId).Contains("backup=failed;failure=backup;"),
                "A backup stage that fails twice names the backups and is remembered as the backup stage's failure. "
                    + (refusal == null ? "no refusal" : refusal.Message)
                    + " "
                    + stage.Storage.StartChecksSummary(stage.SystemId)
            );
        }
        finally
        {
            stage.Storage.Dispose();
        }
    }

    // The names of the Documents in the system folder.
    private static string SystemFolderDocuments(CommitJobFixture fixture)
    {
        return String.Join("\n", CommitJobSharedZips(fixture).OrderBy(path => path, StringComparer.Ordinal));
    }

    // The record on this computer is held open by another program when a request asks: the request is refused in plain
    // words, nothing is remembered from that, and the next request reads the record.
    private static void RunStartChecksRecordHeldOpen(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-held");
        try
        {
            string path = StartChecksRecordFile(fixture.Storage, fixture.Shared);
            InvokePrivate(
                fixture.Storage,
                "RecordStartCheckFailure",
                fixture.Shared,
                0,
                "Synthetic records failure.",
                null
            );
            fixture.Storage.Dispose();
            fixture.Storage = new PortableStorage(
                "DOMAIN\\" + fixture.SystemId,
                Path.Combine(parent, fixture.SystemId, "mappings.json")
            );
            string held = null,
                touched;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                fixture.Storage.Map(fixture.SystemId, fixture.Shared);
                string[] touches = ShareTouchesOf(
                    fixture,
                    () => held = fixture.Storage.StartChecksRefusalText(fixture.SystemId),
                    out touched
                );
                Assert(
                    touched == null
                        && touches.Length == 0
                        && held
                            == "The record of the start-up checks kept on this computer could not be read just now, so"
                                + " this change to the system folder was not made. Try again."
                        && !fixture.Storage.StartChecksAllowWrites(fixture.SystemId)
                        && !fixture.Storage.StartChecksPassed(fixture.SystemId),
                    "While the record is held open a request is refused in plain words and the system folder is not looked at. "
                        + held
                        + " "
                        + touched
                );
            }
            string told = fixture.Storage.StartChecksRefusalText(fixture.SystemId);
            Assert(
                told.StartsWith("A check of the system folder found a problem on ", StringComparison.Ordinal)
                    && told.Contains("Synthetic records failure.")
                    && File.Exists(path),
                "Once the record can be read the next request is told the failure it holds. " + told
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // An established system folder that lost only its records catalog (the checksum file and the records sections are
    // still there), in a launcher run that made no check: the choke point's one look finds no records file, so it has
    // nothing to check and lets a request through, as the launcher did before the start-up checks existed. The look
    // itself creates nothing in the system folder. With the catalog back, the request is refused again.
    private static void RunStartChecksCatalogOnlyMissing(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-no-catalog");
        try
        {
            RestartLauncher(fixture, parent);
            string catalog = GateCatalog(fixture.Shared);
            Assert(
                fixture.Storage.StartChecksRefusalText(fixture.SystemId) == StartChecksPendingText,
                "With its records file the system folder's pending checks refuse a request."
            );
            File.Move(catalog, catalog + ".away");
            string before,
                refusal,
                answer = "not asked";
            string[] touches;
            try
            {
                Assert(
                    File.Exists(catalog + ".sha256") && GateSections(fixture.Shared).Length > 0,
                    "Only the records catalog is gone."
                );
                before = SystemFolderSnapshot(fixture.Shared);
                touches = ShareTouchesOf(
                    fixture,
                    () => answer = fixture.Storage.StartChecksRefusalText(fixture.SystemId),
                    out refusal
                );
                Assert(
                    refusal == null
                        && answer == null
                        && GateShareWrites(touches).Length == 0
                        && SystemFolderSnapshot(fixture.Shared) == before
                        && !fixture.Storage.StartChecksPassed(fixture.SystemId),
                    "A system folder that lists no records file has nothing to check: the request is let through, the stages stay pending, and the look wrote nothing. "
                        + answer
                        + " "
                        + String.Join("; ", touches)
                );
            }
            finally
            {
                File.Move(catalog + ".away", catalog);
            }
            Assert(
                fixture.Storage.StartChecksRefusalText(fixture.SystemId) == StartChecksPendingText,
                "With the records file back the pending checks refuse the request again."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The complete check passed its three checks and then stopped, because the local copy on this computer is too old
    // to be merged with records changed in the system folder. The stages count as passed all the same, so the two
    // requests that deal with that local copy (export it, back it up and reset it) are not refused by the choke point.
    private static void RunStartChecksLegacyRecovery(string parent)
    {
        string root = Path.Combine(parent, "sc-legacy"),
            cache = Path.Combine(parent, "sc-legacy-cache", "mappings.json");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        using (var first = new PortableStorage("DOMAIN\\sc-legacy", cache))
        {
            first.Map("sc-legacy", root);
            first.SaveManifest("sc-legacy", Database("shared-base@example.test"));
            first.FinalizeMappedBackups();
            first.VerifyLatest("sc-legacy", "system-1");
            first.SaveSystemState(
                "sc-legacy",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "database", Json.DeserializeObject(Database("unsent-local@example.test")) },
                            { "csv", "local" },
                        }
                    )
                )
            );
            string system = Path.Combine(first.LocalWorkspacePath("sc-legacy"), "System");
            File.Delete(Path.Combine(system, "information-system-user-tracker.base.json"));
            File.Delete(Path.Combine(system, "information-system-user-tracker.base.json.sha256"));
            first.SaveManifest("sc-legacy", Database("newer-shared@example.test"));
            first.FinalizeMappedBackups();
        }
        using (var restarted = new PortableStorage("DOMAIN\\sc-legacy", cache))
        {
            restarted.Map("sc-legacy", root);
            Assert(
                restarted.StartChecksRefusalText("sc-legacy") == StartChecksPendingText,
                "In the new launcher run the checks are pending and a request is refused."
            );
            string stopped = RefusalMessage(() => restarted.VerifyLatest("sc-legacy", "system-1"));
            Assert(
                stopped != null
                    && stopped.Contains("predates safe cross-computer reconciliation")
                    && restarted.StartChecksPassed("sc-legacy")
                    && restarted.StartChecksRefusalText("sc-legacy") == null,
                "A complete check that passed its three checks and then stopped for an old local copy leaves the stages passed. "
                    + stopped
                    + " "
                    + restarted.StartChecksSummary("sc-legacy")
            );
            Assert(
                LauncherPolicy.StartChecksGated("workspace-recovery-reset", "POST")
                    && !LauncherPolicy.StartChecksGated("workspace-recovery-export", "POST"),
                "The reset is one of the requests the choke point asks about. The export changes no record or file there."
            );
            var review = Decode(
                restarted.ExportLegacyWorkspaceRecovery(
                    "sc-legacy",
                    Encoding.UTF8.GetBytes("{\"logicalSystemId\":\"system-1\"}")
                )
            );
            var recovered = Decode(
                restarted.ResetLegacyWorkspaceRecovery(
                    "sc-legacy",
                    Encoding.UTF8.GetBytes("{\"logicalSystemId\":\"system-1\",\"confirmation\":\"BACK UP AND RESET\"}")
                )
            );
            Assert(
                File.Exists(Convert.ToString(review["path"], CultureInfo.InvariantCulture))
                    && Convert.ToBoolean(recovered["recoveryCompleted"], CultureInfo.InvariantCulture),
                "The old local copy can then be exported, backed up and reset."
            );
        }
    }
}
