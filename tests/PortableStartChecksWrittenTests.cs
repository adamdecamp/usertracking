using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// A background Commit job that may already have written its records to the system folder, continued in a new launcher
// run that finds the system folder damaged (CommitRecordsCheckEndsJob in PortableStartChecksGate.cs). The job must not
// lock this computer out of Verify and the repair tools, and the work it left must reach the system folder once.
// Also a first save of records while the start-checks record is held open. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string WrittenJobReport = "Compliance-Snapshot_WRITTEN.pdf";

    private static void RunStartChecksWrittenJobCases(string parent)
    {
        foreach (string damage in new[] { "audit", "backup", "records" })
            RunWrittenJobDamage(parent, damage, true);
        RunWrittenJobDamage(parent, "records", false);
        RunWrittenJobRememberedFailure(parent);
        RunWrittenJobWithMove(parent);
        RunWrittenJobOtherComputer(parent);
        RunWrittenJobShareOutage(parent);
        RunWrittenJobBackupsUnreadable(parent);
        RunWrittenJobSecondCheck(parent);
        RunFirstRecordsWhileRecordHeld(parent);
    }

    // A job stopped by an interruption: just after its records were written, or before it copied anything and with no
    // saved read of the records left on this computer, so that it cannot be told whether they were written. A report
    // waits in the local copy; a Commit copies it after the records.
    private static CommitJobFixture InterruptedJob(string parent, string systemId, bool written)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, systemId, out storage);
        using (storage)
        {
            storage.AppendAudit(systemId, "FULL ACCESS SESSION START: synthetic session");
            storage.StoreReport(systemId, WrittenJobReport, PdfBytes());
            StartCommitJob(storage, fixture);
            PortableStorage.CommitJobRunResult run;
            PortableStorage.FailAfterStageForTests = written
                ? "publication-manifest-committed"
                : "publication-prepared";
            try
            {
                run = storage.RunCommitJobOnce(systemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && !run.Job.ManifestCommitted
                    && ReadOnlySeesCommit(fixture) == written
                    && CommitJobSharedZips(fixture).Length == (written ? 2 : 0)
                    && !File.Exists(SharedReport(fixture)),
                "The interrupted job is paused with its records "
                    + (written ? "written. " : "not written. ")
                    + run.Message
            );
        }
        if (!written)
        {
            string[] reads = Directory.GetFiles(
                Path.GetDirectoryName(fixture.Cache),
                "verified-manifest.cache",
                SearchOption.AllDirectories
            );
            Assert(reads.Length == 1, "This computer had one saved read of the records.");
            File.Delete(reads[0]);
        }
        return fixture;
    }

    private static string SharedReport(CommitJobFixture fixture)
    {
        return Path.Combine(fixture.Shared, "System", "Reports", WrittenJobReport);
    }

    // The records, their sections, the Documents and the reports in the system folder, with their SHA-256.
    private static string PublishedFiles(CommitJobFixture fixture)
    {
        string reports = Path.GetDirectoryName(SharedReport(fixture));
        return String.Join(
            "\n",
            new[] { GateCatalog(fixture.Shared), GateCatalog(fixture.Shared) + ".sha256" }
                .Concat(GateSections(fixture.Shared))
                .Concat(CommitJobSharedZips(fixture))
                .Concat(Directory.Exists(reports) ? Directory.GetFiles(reports) : new string[0])
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => path + " " + Sha256(File.ReadAllBytes(path)))
        );
    }

    // Damages one part of the system folder and returns what puts it back. A backup folder full of damaged backups that
    // are named later than any new one leaves no usable backup, also after a new one is made.
    private static Action DamageSystemFolder(CommitJobFixture fixture, string damage)
    {
        if (damage == "audit")
        {
            string log = NewestAuditLog(fixture.Shared);
            byte[] good = ChangeAuditEntry(log);
            return () => File.WriteAllBytes(log, good);
        }
        if (damage == "backup")
        {
            string backups = Path.Combine(fixture.Shared, "System", "backup");
            string[] planted = Enumerable
                .Range(10, 30)
                .Select(index => Path.Combine(backups, "user-tracker-2099-01-01T00-00-" + index + "-0000000Z.json.gz"))
                .ToArray();
            foreach (string path in planted)
                File.WriteAllText(path, "damaged");
            return () =>
            {
                foreach (string path in planted)
                    File.Delete(path);
            };
        }
        Dictionary<string, byte[]> sections = GateSections(fixture.Shared)
            .ToDictionary(path => path, File.ReadAllBytes);
        foreach (string path in sections.Keys)
            File.WriteAllBytes(path, sections[path].Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
        return () =>
        {
            foreach (string path in sections.Keys)
                File.WriteAllBytes(path, sections[path]);
        };
    }

    // R.A.P.T.O.R. starts again and continues the job until the job ends.
    private static CommitJobRunner ResumeUntilEnded(
        PortableStorage storage,
        CommitJobFixture fixture,
        string name,
        double hours = 1,
        Action<string, bool> notify = null
    )
    {
        var runner = new CommitJobRunner(storage)
        {
            Options = () => CommitJobOptions(CommitJobClock.AddHours(hours)),
            Startup = TestStartupEntry(name),
            Notify = notify,
        };
        Assert(runner.ResumeAtStartup(), "The new launcher run continues the job.");
        WaitUntil(
            () => !runner.Active || Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "paused",
            60,
            "the job ends or pauses"
        );
        return runner;
    }

    // The records file the local copy starts from, by its SHA-256.
    private static string LocalStartingPoint(PortableStorage storage, string systemId)
    {
        object state = InvokePrivate(
            storage,
            "ReadLocalWorkspaceState",
            (string)InvokePrivate(storage, "LocalWorkspaceRoot", systemId)
        );
        return (string)state.GetType().GetField("BaseSharedSha256").GetValue(state);
    }

    private static readonly string[] RepairActions =
    {
        "lease-acquire",
        "verify",
        "restore",
        "restore-drill",
        "catalog-restore-previous",
    };

    // The job ended as failed and nothing on this computer refuses Verify and the repair tools any more.
    private static void AssertJobLeftNoLock(
        PortableStorage storage,
        CommitJobRunner runner,
        CommitJobFixture fixture,
        string label
    )
    {
        PortableStorage.CommitJob job = storage.LoadCommitJob(fixture.SystemId).Job;
        Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId);
        Assert(
            !runner.Active
                && Convert.ToString(status["outcome"]) == "failed"
                && job.Phase == "failed"
                && !File.Exists(PendingPublicationFile(fixture)),
            label + ": the job ends as failed, is kept, and its marker is gone. " + Json.Serialize(status)
        );
        Assert(
            job.LastError.EndsWith(
                " An earlier run of this Commit may already have written its records there. Your changes are kept in the"
                    + " local copy on this computer. Reconnect in Full Access or select Verify Storage to run the complete"
                    + " check. After it passes, Commit again to finish.",
                StringComparison.Ordinal
            ),
            label + ": the message says what may have been written and what to do. " + job.LastError
        );
        foreach (string action in RepairActions)
            Assert(
                LauncherPolicy.CommitJobRefusal(true, runner.ActiveSystemId, fixture.SystemId, action, "POST") == null
                    && !LauncherPolicy.StartChecksGated(action, "POST"),
                label + ": " + action + " is not refused on this computer."
            );
    }

    // The next Commit, sent from the records the local copy holds, as the page sends it.
    private static PortableStorage.CommitJobRunResult CommitAgain(PortableStorage storage, CommitJobFixture fixture)
    {
        fixture.Request = Encoding.UTF8.GetBytes(
            Json.Serialize(
                new Dictionary<string, object>
                {
                    { "database", Decode(storage.ReadWorkingManifest(fixture.SystemId)) },
                    { "csv", PublicationCsvText(fixture.Filenames.Select(name => PublicationCsvRow("GOV", name))) },
                }
            )
        );
        StartCommitJob(storage, fixture);
        return storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(2)));
    }

    // What the page asks before Commit: the local copy holds the committed records and nothing waits.
    private static bool NothingLeftToCommit(PortableStorage storage, CommitJobFixture fixture)
    {
        string stateHash = (string)Decode(File.ReadAllText(GateCatalog(fixture.Shared)))["stateHash"];
        return (bool)
            Decode(
                storage.WorkspaceStatus(
                    fixture.SystemId,
                    Encoding.UTF8.GetBytes("{\"stateHash\":\"" + stateHash + "\"}")
                )
            )["noChanges"];
    }

    // Everything the interrupted Commit held is in the system folder, each thing once.
    private static void AssertCommitFinished(
        PortableStorage storage,
        CommitJobFixture fixture,
        PortableStorage.CommitJobRunResult run,
        string label
    )
    {
        string[] zips = CommitJobSharedZips(fixture).Select(Path.GetFileName).ToArray(),
            reports = Directory.GetFiles(Path.GetDirectoryName(SharedReport(fixture)), "*.pdf");
        Dictionary<string, object> records = Decode(storage.ReadManifest(fixture.SystemId));
        object[] artifacts = (object[])((Dictionary<string, object>)((object[])records["users"]).Single())["artifacts"];
        Assert(
            run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                && zips.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(fixture.Filenames)
                && artifacts.Length == fixture.Filenames.Length
                && ReadOnlySeesCommit(fixture),
            label
                + ": the next Commit finishes; each Document is in the system folder and in the records once. "
                + run.Outcome
                + " "
                + run.Message
                + " "
                + String.Join(", ", zips)
        );
        Assert(
            reports.Length == 1
                && File.ReadAllBytes(reports[0]).SequenceEqual(PdfBytes())
                && NothingLeftToCommit(storage, fixture),
            label + ": the waiting report is in the system folder once and nothing is left to commit."
        );
        Assert(
            CommitJobAuditLines(storage, fixture.SystemId, run.Job.JobId).Length == 1,
            label + ": the audit log has the finishing Commit's line once."
        );
    }

    // The damage is found by the start-up checks of the launcher run that continues the job. The job ends, wrote
    // nothing, and the complete check and a repair tool run on this computer. A Commit is refused until the damage is
    // repaired and the complete check has passed; the next Commit then finishes the work.
    private static void RunWrittenJobDamage(string parent, string damage, bool written)
    {
        string label = damage + (written ? " after the records write" : " with nothing known of the records");
        CommitJobFixture fixture = InterruptedJob(parent, "sw-" + damage + (written ? "" : "-unknown"), written);
        string catalog = CommitJobManifestHash(fixture),
            backup = Directory
                .GetFiles(Path.Combine(fixture.Shared, "System", "backup"), "user-tracker-*.json.gz")
                .Select(Path.GetFileName)
                .First();
        Action repair = DamageSystemFolder(fixture, damage);
        string published = PublishedFiles(fixture);
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            CommitJobRunner runner = ResumeUntilEnded(storage, fixture, fixture.SystemId);
            AssertJobLeftNoLock(storage, runner, fixture, label);
            string ended = storage.LoadCommitJob(fixture.SystemId).Job.JobId;
            Assert(
                PublishedFiles(fixture) == published
                    && storage.StartChecksSummary(fixture.SystemId).Contains(";failure=" + damage + ";")
                    && fixture.Filenames.All(name => storage.ReadWorkingManifest(fixture.SystemId).Contains(name)),
                label + ": the refused run wrote no records, Documents or reports, and its work is in the local copy."
            );
            Assert(
                !written || (LocalStartingPoint(storage, fixture.SystemId) == catalog) == (damage != "records"),
                label + ": the local copy starts from the written records only when their check passed."
            );

            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                label + ": the operator takes Full Access; the job released its lease."
            );
            string verify = RefusalMessage(() => storage.VerifyLatest(fixture.SystemId, "system-1")),
                refused = RefusalMessage(() => storage.PublishWorkspace(fixture.SystemId, fixture.Request));
            Assert(
                verify != null
                    && verify.StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                    && Decode(storage.RestoreDrill(fixture.SystemId, "system-1", backup))["healthy"].Equals(true),
                label + ": Verify runs and reports the damage, and a repair tool answers. " + verify
            );
            Assert(
                refused != null
                    && refused.Contains("This Commit run stopped before it copied any records or documents")
                    && PublishedFiles(fixture) == published,
                label + ": until the damage is repaired a Commit is refused and writes nothing. " + refused
            );

            repair();
            storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                storage.StartChecksPassed(fixture.SystemId)
                    && CommitJobManifestHash(fixture) == catalog
                    && fixture.Filenames.All(name => storage.ReadWorkingManifest(fixture.SystemId).Contains(name)),
                label + ": after the repair the complete check passes and the work is still in the local copy."
            );
            PortableStorage.CommitJobRunResult done = CommitAgain(storage, fixture);
            AssertCommitFinished(storage, fixture, done, label);
            Assert(
                (CommitJobManifestHash(fixture) == catalog) == written,
                label + ": records that were already in the system folder are not written a second time."
            );
            Assert(
                damage == "records" || LateLines(storage, fixture, ended).Length == (written ? 1 : 0),
                label + ": the next Commit writes the line that the job's backup was missing."
            );
        }
    }

    // A failure remembered from an earlier launcher run also ends the job, with nothing read from the system folder. The
    // damage is gone by then: the complete check passes and the next Commit finishes the work.
    private static void RunWrittenJobRememberedFailure(string parent)
    {
        CommitJobFixture fixture = InterruptedJob(parent, "sw-remembered", true);
        string catalog = CommitJobManifestHash(fixture);
        using (var earlier = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            earlier.Map(fixture.SystemId, fixture.Shared);
            InvokePrivate(earlier, "RecordStartCheckFailure", fixture.Shared, 1, "Synthetic audit failure.", null);
        }
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            CommitJobRunner runner = ResumeUntilEnded(storage, fixture, fixture.SystemId);
            AssertJobLeftNoLock(storage, runner, fixture, "remembered");
            string told = storage.LoadCommitJob(fixture.SystemId).Job.LastError;
            Assert(
                told.StartsWith(
                    "This run of the background Commit stopped at a problem that an earlier check found in the system"
                        + " folder and copied no records or documents: A check of the system folder found a problem on ",
                    StringComparison.Ordinal
                ) && told.Contains(" UTC: Synthetic audit failure. An earlier run of this Commit "),
                "The job is told the remembered failure. " + told
            );
            storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession);
            storage.VerifyLatest(fixture.SystemId, "system-1");
            AssertCommitFinished(storage, fixture, CommitAgain(storage, fixture), "remembered");
            Assert(CommitJobManifestHash(fixture) == catalog, "The records are not written a second time.");
        }
    }

    // The job also moved a Document and stopped before it removed the old copy. After the job ended and the complete
    // check passed, a Commit with a further edit is accepted, the old copy is gone and the Document is there once.
    private static void RunWrittenJobWithMove(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sw-move");
        try
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "WrittenMove");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            QueueArchive(fixture, artifact);
            PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.SystemId, MoveRequest(fixture));
            Assert(
                fixture.Storage.HandOffLeaseToCommitJob(fixture.SystemId, fixture.SystemId + "-session", job),
                "The page's lease is handed to the job."
            );
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, archived)),
                "The job stopped with the Document at both names. " + run.Message
            );
            fixture.Storage.Dispose();
            fixture.Storage = new PortableStorage(
                "DOMAIN\\" + fixture.SystemId,
                Path.Combine(parent, fixture.SystemId, "mappings.json")
            );
            fixture.Storage.Map(fixture.SystemId, fixture.Shared);
            string log = NewestAuditLog(fixture.Shared);
            byte[] good = ChangeAuditEntry(log);
            run = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                    && File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, archived)),
                "The job ends at the damaged audit log and touches neither copy. " + run.Outcome + " " + run.Message
            );
            Assert(
                LocalStartingPoint(fixture.Storage, fixture.SystemId)
                    != Sha256(File.ReadAllBytes(GateCatalog(fixture.Shared))),
                "The old starting point is kept while a file move waits."
            );
            File.WriteAllBytes(log, good);
            Assert(
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "The job released its lease."
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Publish(fixture);
            Assert(
                !File.Exists(SharePath(fixture, source))
                    && ArchiveFiles(fixture).Length == 1
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { archived }),
                "The Document is in the system folder once, at its new name: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // After the job ended and the audit log was put back, another computer opens Full Access first and commits an edit
    // to the user this Commit changed. This computer's complete check takes both, and its next Commit finishes.
    private static void RunWrittenJobOtherComputer(string parent)
    {
        CommitJobFixture fixture = InterruptedJob(parent, "sw-other", true);
        Action repair = DamageSystemFolder(fixture, "audit");
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            AssertJobLeftNoLock(
                storage,
                ResumeUntilEnded(storage, fixture, fixture.SystemId),
                fixture,
                "other computer"
            );
            repair();
            using (
                var other = new PortableStorage(
                    "DOMAIN\\sw-other-second",
                    Path.Combine(parent, "sw-other-second", "mappings.json")
                )
            )
            {
                Assert(
                    other.MapForFullSession(fixture.SystemId, fixture.Shared, "sw-other-second-session"),
                    "The other computer takes Full Access; the job released its lease."
                );
                other.VerifyLatest(fixture.SystemId, "system-1");
                Dictionary<string, object> edited = Decode(other.ReadWorkingManifest(fixture.SystemId));
                ((Dictionary<string, object>)((object[])edited["users"]).Single())["middle"] = "Quill";
                other.PublishWorkspace(
                    fixture.SystemId,
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", edited },
                                {
                                    "csv",
                                    PublicationCsvText(fixture.Filenames.Select(name => PublicationCsvRow("GOV", name)))
                                },
                            }
                        )
                    )
                );
                other.ReleaseLease(fixture.SystemId, "sw-other-second-session");
            }
            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "This computer takes Full Access after the other one."
            );
            storage.VerifyLatest(fixture.SystemId, "system-1");
            string working = storage.ReadWorkingManifest(fixture.SystemId);
            Assert(
                working.Contains("Quill") && fixture.Filenames.All(name => working.Contains(name)),
                "The complete check takes the other computer's edit and keeps this Commit's Documents."
            );
            AssertCommitFinished(storage, fixture, CommitAgain(storage, fixture), "other computer");
            Assert(
                storage.ReadManifest(fixture.SystemId).Contains("Quill"),
                "The other computer's edit is still in the system folder."
            );
        }
    }

    // The backup folder takes new files but refuses to have them read. A backup is read back when it is written
    // (AtomicWrite), so that is a file error: the job pauses, no failure is remembered, and it finishes later.
    private static void RunWrittenJobBackupsUnreadable(string parent)
    {
        CommitJobFixture fixture = InterruptedJob(parent, "sw-outage-backup", true);
        var backups = new DirectoryInfo(Path.Combine(fixture.Shared, "System", "backup"));
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User,
            System.Security.AccessControl.FileSystemRights.ReadData,
            System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.InheritOnly,
            System.Security.AccessControl.AccessControlType.Deny
        );
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.Map(fixture.SystemId, fixture.Shared);
            System.Security.AccessControl.DirectorySecurity security = backups.GetAccessControl();
            security.AddAccessRule(rule);
            backups.SetAccessControl(security);
            PortableStorage.CommitJobRunResult paused;
            int before = backups.GetFiles("*.json.gz").Length,
                after;
            try
            {
                string refused = RefusalMessage(() => File.ReadAllBytes(backups.GetFiles("*.json.gz")[0].FullName));
                Assert(
                    refused != null && refused.StartsWith("UnauthorizedAccessException", StringComparison.Ordinal),
                    "The backups cannot be read. " + refused
                );
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
                after = backups.GetFiles("*.json.gz").Length;
            }
            finally
            {
                security = backups.GetAccessControl();
                security.RemoveAccessRule(rule);
                backups.SetAccessControl(security);
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && after > before
                    && storage.StartChecksSummary(fixture.SystemId).Contains(";failure=none;"),
                "Backups that cannot be read pause the job and are not remembered as damage. "
                    + paused.Outcome
                    + " "
                    + paused.Message
            );
            PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddHours(2))
            );
            AssertCommitFinished(storage, fixture, done, "backup outage");
        }
    }

    // The system folder cannot be read during the start-up checks: the job pauses, whatever it wrote before, and
    // finishes by itself when the folder answers.
    private static void RunWrittenJobShareOutage(string parent)
    {
        foreach (string part in new[] { "records", "audit" })
        {
            CommitJobFixture fixture = InterruptedJob(parent, "sw-outage-" + part, true);
            string catalog = CommitJobManifestHash(fixture),
                published = PublishedFiles(fixture),
                held = part == "records" ? GateCatalog(fixture.Shared) : NewestAuditLog(fixture.Shared);
            // An audit file with a new time is read again; one as this computer last read it is not opened.
            if (part == "audit")
                File.SetLastWriteTimeUtc(held, DateTime.UtcNow.AddMinutes(1));
            using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                storage.Map(fixture.SystemId, fixture.Shared);
                PortableStorage.CommitJobRunResult paused = null;
                WhileUnreadable(
                    held,
                    () =>
                        paused = storage.RunCommitJobOnce(
                            fixture.SystemId,
                            CommitJobOptions(CommitJobClock.AddHours(1))
                        )
                );
                Assert(
                    paused != null
                        && paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && paused.Job.Phase == "paused"
                        && storage.StartChecksSummary(fixture.SystemId).Contains(";failure=none;")
                        && PublishedFiles(fixture) == published,
                    part
                        + ": a system folder that cannot be read pauses the job and is not remembered as damage. "
                        + (paused == null ? "" : paused.Outcome + " " + paused.Message)
                );
                PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddHours(2))
                );
                AssertCommitFinished(storage, fixture, done, part + " outage");
                Assert(CommitJobManifestHash(fixture) == catalog, "The records are not written a second time.");
            }
        }
    }

    // The records are damaged while the launcher run that wrote them goes on. Its start-up checks had passed, so the
    // second part of the gate finds the damage and the job pauses, with the way out in its message. When R.A.P.T.O.R.
    // is opened again the job ends, and Verify Storage and the repair tools can be used.
    private static void RunWrittenJobSecondCheck(string parent)
    {
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sw-second", out first);
        Action repair;
        using (first)
        {
            first.StoreReport(fixture.SystemId, WrittenJobReport, PdfBytes());
            StartCommitJob(first, fixture);
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            try
            {
                first.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            AgeRecordsCheck(Path.GetDirectoryName(fixture.Cache), 11);
            repair = DamageSystemFolder(fixture, "records");
            first.OfflineFiles = new FakeOfflineFiles();
            var notices = new List<string>();
            CommitJobRunner running = ResumeUntilEnded(
                first,
                fixture,
                fixture.SystemId + "-first",
                0.5,
                (message, warning) =>
                {
                    lock (notices)
                        notices.Add(message ?? "");
                }
            );
            WaitUntil(
                () =>
                {
                    lock (notices)
                        return notices.Any(item => item.StartsWith("Commit paused: ", StringComparison.Ordinal));
                },
                30,
                "the paused balloon"
            );
            PortableStorage.CommitJob paused = first.LoadCommitJob(fixture.SystemId).Job;
            string balloon;
            lock (notices)
                balloon = notices.Single(item => item.StartsWith("Commit paused: ", StringComparison.Ordinal));
            Assert(
                balloon.StartsWith(
                    "Commit paused: a check of the system folder found a problem, retrying in ",
                    StringComparison.Ordinal
                ) && balloon.EndsWith(". Open R.A.P.T.O.R. for the details.", StringComparison.Ordinal),
                "The balloon names the check that stopped the Commit, not the network. " + balloon
            );
            Assert(running.StopAtCheckpoint(TimeSpan.FromSeconds(30)), "The first launcher run closes.");
            Assert(
                paused.Phase == "paused"
                    && paused.LastError.EndsWith(
                        " If this does not clear, exit R.A.P.T.O.R. and open it again. If the check still fails then,"
                            + " this Commit ends, and Verify Storage and the repair tools can be used.",
                        StringComparison.Ordinal
                    ),
                "Damage found after the start-up checks passed pauses a job that wrote its records. " + paused.LastError
            );
        }
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            CommitJobRunner runner = ResumeUntilEnded(storage, fixture, fixture.SystemId);
            AssertJobLeftNoLock(storage, runner, fixture, "opened again");
            repair();
            storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession);
            storage.VerifyLatest(fixture.SystemId, "system-1");
            AssertCommitFinished(storage, fixture, CommitAgain(storage, fixture), "opened again");
        }
    }

    // The first records of a new system folder are saved while another program holds the start-checks record of that
    // folder open. The stages count as passed once the record can be read. A failure the record holds still refuses.
    private static void RunFirstRecordsWhileRecordHeld(string parent)
    {
        foreach (bool failed in new[] { false, true })
        {
            string systemId = "sw-held-" + (failed ? "failed" : "clear"),
                shared = Path.Combine(parent, systemId + "-share");
            Directory.CreateDirectory(shared);
            using (
                var storage = new PortableStorage(
                    "DOMAIN\\" + systemId,
                    Path.Combine(parent, systemId, "mappings.json")
                )
            )
            {
                storage.Map(systemId, shared);
                string path = StartChecksRecordFile(storage, shared);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(
                    path,
                    ProtectStartChecksRecord(
                        "{\"version\":1,\"failure\":"
                            + (
                                failed
                                    ? "{\"stage\":\"audit\",\"message\":\"Synthetic failure.\",\"atUtc\":\"\","
                                        + "\"catalogSha256\":\"\",\"shown\":false}"
                                    : "null"
                            )
                            + ",\"unfinishedStarts\":2}"
                    )
                );
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    storage.SaveManifest(systemId, Database("held@example.test"));
                    Assert(
                        !storage.StartChecksPassed(systemId) && !storage.StartChecksAllowWrites(systemId),
                        "While the record cannot be read nothing counts as checked."
                    );
                }
                Assert(
                    storage.StartChecksSummary(systemId)
                        == StartChecksState("passed", "passed", "passed", failed ? "audit" : "none")
                            + ";unfinished=2;needed=false"
                        && storage.StartChecksPassed(systemId) == !failed
                        && storage.StartChecksAllowWrites(systemId) == !failed,
                    "The first records mark the stages as passed although the record was held open, and a failure in the record still refuses. "
                        + storage.StartChecksSummary(systemId)
                );
            }
        }
    }
}
