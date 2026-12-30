using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

// The Commit gate. Before Commit's first write to the system folder (PublishWorkspace, inside the system's lock), the
// records in the system folder are read and checked: the bytes of the records catalog against its checksum file, and
// every organization's records section against the catalog. A damaged or missing part refuses the Commit there. The
// request was already saved in the local copy, so the work is kept.
//
// The sections are read by ReadManifestOptimized, which skips them only when this computer read and checked the same
// catalog in the last 10 minutes. SaveManifest then finds that check fresh, so the check reads the sections once in
// one Commit. The records write reads each section it keeps once more for its SHA-256 (BuildShardedManifest), as it
// did before the gate.
//
// The hash the gate returns is read after an interrupted storage transaction was completed, and PublishWorkspace
// compares it with the local copy's base. So when a Commit in this session wrote the records catalog and failed before
// it wrote the checksum file, the next Commit finds the system folder holding the first attempt's records: the same
// records are accepted as already committed, and different records are refused as changed in the system folder.
// Before the gate, different records were written over the first attempt's in that one case.
//
// That check is the second part of the gate and runs at every Commit. The first part (EnsureStartChecks) runs before
// it, once the request is saved in the local copy: Commit copies nothing unless the start-up checks of the system
// folder (PortableStartChecks.cs) have all passed in this launcher run. A background run of them that is active is
// waited for (JoinStartChecks). The stages that are still pending or unread are then run there, on the Commit's own
// thread. A Commit in a session that opened Full Access finds them passed and reads
// nothing for this part. A background Commit that continues after R.A.P.T.O.R. was started again finds them
// pending and runs them.
internal sealed partial class PortableStorage
{
    private const string CommitRecordsCheckKey = "raptor-commit-records-check";

    // What the check that stopped a Commit was looking at, for the background Commit's message.
    private const string CommitCheckSubjectKey = "raptor-commit-check-subject";

    // Marks a refusal by the first part of the gate: a start-up check failed now, or an earlier failure is remembered.
    private const string StartCheckRefusalKey = "raptor-start-check-refusal";

    // Starts the message of a background Commit that the gate stopped and that may have written its records before.
    // The paused balloon (CommitJobRunner.PausedMessage) knows the refusal by it.
    internal const string CommitCheckStoppedSentence = "This run of the background Commit stopped at ";
    private const string SelectVerifySentence = " Select Verify to run the complete check again.";
    private static readonly string[] StartCheckSubjects =
    {
        "its check of the records in the system folder",
        "its check of the audit log in the system folder",
        "its check of the backups in the system folder",
    };

    // Ends the message of a records catalog that failed its checksum when it is read to open Full Access. At Commit
    // Full Access is open and still saves to the local copy, so the gate's refusal leaves the sentence out.
    private const string FullAccessBlockedSentence =
        " Full Access is blocked until an operator restores a verified backup.";

    // Returns the SHA-256 of the records catalog as the system folder holds it now, checked, or the absent-file value
    // when the system folder has no records yet. A file or network error is thrown as it is, so the background Commit
    // job pauses and tries again.
    //
    // A system folder that stops answering can look like damage: File.Exists answers false for a checksum file or a
    // records section it cannot reach. So a failed check is not believed at once. The system folder must list its
    // records file (a folder that does not answer throws here), the check runs a second time, and after a second
    // failure the folder must list the file again. Only then is the Commit refused for the records.
    private string CheckSharedRecordsBeforeCommit(string sharedRoot, string sharedManifest, Action requireLease)
    {
        requireLease();
        if (!File.Exists(sharedManifest))
            return AbsentSharedManifestHash;
        try
        {
            try
            {
                return ReadCheckedSharedRecords(sharedRoot, sharedManifest);
            }
            catch (InvalidDataException)
            {
                RequireSystemFolderAnswers(sharedManifest);
            }
            return ReadCheckedSharedRecords(sharedRoot, sharedManifest);
        }
        catch (InvalidDataException error)
        {
            RequireSystemFolderAnswers(sharedManifest);
            throw CommitCheckRefusal(
                error.Message.Replace(FullAccessBlockedSentence, ""),
                StartCheckSubjects[StartCheckRecords],
                false,
                error
            );
        }
    }

    // The refusal of a Commit that one of the gate's checks stopped. Nothing was copied to the system folder.
    private static InvalidDataException CommitCheckRefusal(
        string found,
        string subject,
        bool startCheck,
        Exception error
    )
    {
        var refusal = new InvalidDataException(
            "This Commit run stopped before it copied any records or documents to the system folder: "
                + found
                + " Your changes are kept in the local copy on this computer.",
            error
        );
        refusal.Data[CommitRecordsCheckKey] = found;
        refusal.Data[CommitCheckSubjectKey] = subject;
        if (startCheck)
            refusal.Data[StartCheckRefusalKey] = true;
        return refusal;
    }

    // The first part of the gate. Called by PublishWorkspace after the request was saved in the local copy and before
    // anything is copied to the system folder, for the foreground Commit and the background Commit job alike.
    //
    // A failure remembered from an earlier check (in this launcher run or a previous one) refuses the Commit at once,
    // with nothing read from the system folder. With every stage passed nothing is read either. Otherwise the pending
    // stages run here in order: records, audit log, backup. A stage that fails is run a second time after the system
    // folder has listed its records file, and is a failure only when it fails again and the folder still answers. The
    // failure is then remembered (RecordStartCheckFailure) and the Commit refused. A file or network error is thrown
    // as it is and leaves the stage pending, so the background Commit job pauses and tries again.
    //
    // A system folder that lists no records file has no records and no backup of them to check, so nothing is run for
    // it; the Commit then creates the records (MarkStartChecksForNewRecords).
    private void EnsureStartChecks(string systemId, Action requireLease)
    {
        string root = Root(systemId),
            keyRoot = LocalWorkspaceKeyRoot(systemId);
        StartChecksRun run = StartChecksRunFor(keyRoot);
        ActiveStartChecks own;
        do
        {
            StartCheckFailure remembered;
            bool passed;
            lock (startChecksGate)
            {
                remembered = run.Failure;
                passed = run.Passed;
            }
            if (remembered != null)
                throw CommitCheckRefusal(
                    RememberedStartCheckFailure(remembered) + SelectVerifySentence,
                    "a problem that an earlier check found in the system folder",
                    true,
                    null
                );
            if (passed)
                return;
            own = JoinStartChecks(systemId, run, requireLease);
        } while (own == null);
        try
        {
            RunMissingStartChecks(systemId, root, keyRoot, run, requireLease);
        }
        finally
        {
            EndStartChecks(systemId, keyRoot, run, own, false);
        }
    }

    private void RunMissingStartChecks(
        string systemId,
        string root,
        string keyRoot,
        StartChecksRun run,
        Action requireLease
    )
    {
        requireLease();
        string manifest = SystemFilePath(root, ManifestFilename);
        if (FileIsAbsent(manifest))
            return;
        Dictionary<string, object> records = null;
        string catalogSha256 = null;
        AuditState audit = null;
        RunStartCheck(
            keyRoot,
            manifest,
            run,
            StartCheckRecords,
            () => records = StartCheckOfRecords(systemId, root, manifest, out catalogSha256)
        );
        RunStartCheck(
            keyRoot,
            manifest,
            run,
            StartCheckAudit,
            () => audit = VerifyAuditChainForStartup(SupportDirectoryPath(root, "Audit Logs"))
        );
        RunStartCheck(
            keyRoot,
            manifest,
            run,
            StartCheckBackup,
            () =>
            {
                StartCheckBackupResult backup = StartCheckOfBackup(systemId, root, manifest, records, requireLease);
                lock (startChecksGate)
                    run.Backup = backup;
            }
        );
        lock (startChecksGate)
        {
            run.RecordsCatalogSha256 = catalogSha256 ?? run.RecordsCatalogSha256;
            if (audit != null)
            {
                run.AuditEntries = audit.Entries;
                run.AuditHeadHash = audit.HeadHash;
            }
        }
    }

    // Runs one stage unless it already passed in this launcher run. keyRoot names the record a failure is saved in.
    private void RunStartCheck(string keyRoot, string manifest, StartChecksRun run, int stage, Action check)
    {
        lock (startChecksGate)
        {
            if (run.Stages[stage] == StartCheckState.Passed)
                return;
            if (run.Active != null)
                run.Active.Stage = stage;
        }
        try
        {
            try
            {
                check();
            }
            catch (InvalidDataException)
            {
                RequireSystemFolderAnswers(manifest);
                check();
            }
        }
        catch (InvalidDataException error)
        {
            RequireSystemFolderAnswers(manifest);
            string found = error.Message.Replace(FullAccessBlockedSentence, "");
            RecordStartCheckFailure(keyRoot, stage, found, null);
            throw CommitCheckRefusal(found, StartCheckSubjects[stage], true, error);
        }
        lock (startChecksGate)
            run.Stages[stage] = StartCheckState.Passed;
    }

    // The records stage, as the complete check makes it: the catalog against its checksum file and every records
    // section against the catalog, all read from the system folder. An interrupted storage transaction is completed
    // first, as in the second part of the gate. The read is saved as this computer's last complete read, so the
    // second part of the gate and the records write accept it and do not read the sections again.
    private Dictionary<string, object> StartCheckOfRecords(
        string systemId,
        string root,
        string manifest,
        out string catalogSha256
    )
    {
        lock (RootLock(systemId))
        {
            RecoverTransactions(root);
            string storedMinimum;
            Dictionary<string, object> records = ReadManifestFullyVerified(
                root,
                manifest,
                false,
                out catalogSha256,
                out storedMinimum
            );
            SaveLocalManifestCache(root, json.Serialize(records), catalogSha256, storedMinimum);
            return records;
        }
    }

    // The backup stage, as the complete check makes it: the newest usable snapshot is enough. With none, a new one is
    // made from the checked records in the system folder (never from the local copy) and must then pass its check.
    // records is null when the records stage passed earlier in this launcher run; they are then read as the second
    // part of the gate reads them.
    private StartCheckBackupResult StartCheckOfBackup(
        string systemId,
        string root,
        string manifest,
        Dictionary<string, object> records,
        Action requireLease
    )
    {
        lock (RootLock(systemId))
        {
            if (records == null)
            {
                bool cacheHit;
                records = ValidateDatabase(ReadManifestOptimized(root, manifest, out cacheHit));
            }
            object[] systems = ObjectArray(records["systems"]);
            string logical = systems.Length == 1
                    ? Convert.ToString(ObjectDictionary(systems[0])["id"], CultureInfo.InvariantCulture)
                    : "",
                directory = SupportDirectoryPath(root, "backup"),
                latest;
            Dictionary<string, object> envelope;
            var rejected = new List<string>();
            if (TryLatestVerifiedSnapshot(directory, logical, out latest, out envelope, rejected))
                return StartCheckBackupOf(latest, envelope, rejected.Count, false);
            requireLease();
            CreateSnapshot(directory, records, true);
            if (!TryLatestVerifiedSnapshot(directory, logical, out latest, out envelope, null))
                throw new InvalidDataException(
                    "A replacement backup could not be verified after the records file and audit chain passed integrity checks."
                );
            return StartCheckBackupOf(latest, envelope, 0, true);
        }
    }

    // One complete check. An interrupted storage transaction in the system folder is completed first
    // (RecoverTransactions), as SaveManifest did later in the same Commit before this check existed.
    private string ReadCheckedSharedRecords(string sharedRoot, string sharedManifest)
    {
        RecoverTransactions(sharedRoot);
        string expected = ReadManifestChecksumHash(sharedManifest, false);
        bool cacheHit;
        ReadManifestOptimized(sharedRoot, sharedManifest, out cacheHit);
        // The recent check was accepted on the checksum file's text and the catalog's length and time. The
        // catalog's bytes are hashed here, so a catalog changed without those moving is still refused.
        if (
            cacheHit
            && !String.Equals(
                Sha256Bytes(ReadAllBytesWithRetry(sharedManifest, ManifestLimit)),
                expected,
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException("The records file failed its SHA-256 integrity check.");
        return expected;
    }

    // Throws a file error unless the system folder lists its records file now. The file was there when the check began.
    private static void RequireSystemFolderAnswers(string sharedManifest)
    {
        if (StageReachedForTests != null)
            StageReachedForTests("commit-records-check-failed");
        string directory = Path.GetDirectoryName(sharedManifest);
        ShareTouchProbe.Record("list", directory);
        if (!Directory.EnumerateFiles(directory, Path.GetFileName(sharedManifest), SearchOption.TopDirectoryOnly).Any())
            throw new IOException(
                "The system folder no longer lists its records file, so Commit could not finish its check of the records."
            );
    }

    // True for the refusal above.
    private static bool IsCommitRecordsCheckFailed(Exception error)
    {
        return error is InvalidDataException && error.Data.Contains(CommitRecordsCheckKey);
    }

    // For the background Commit job (CommitJobFailure). True when a refusal of the gate ends the job as failed. The job
    // is then kept and releases its lease, and Verify and the repair tools can be used on this computer: while a job is
    // active every request that changes something on its system is refused (LauncherPolicy.CommitJobRefusal).
    //
    // A failed start-up check always ends the job, also when an earlier run may have written the job's records. Only a
    // complete check that passes clears the failure, and that check is refused while the job is active, so a paused job
    // could never go on. Nothing is lost: PublishWorkspace writes the records only after every Document they name is in
    // the system folder, and the records, the Documents and the journal stay in the local copy. The next complete check
    // finds the records as this Commit wrote them, or as they were before it, and the next Commit does what is left.
    // That complete check also comes before any further edit, because Full Access opens only through it. The one
    // exception is a restore, which makes the system folder and the local copy hold the same records first.
    //
    // The second part of the gate fails only in a launcher run whose start-up checks passed. An open session could then
    // edit a record this job already wrote before the next complete check, which would report it as changed on both
    // sides. So there a job ends only when it is known not to have written its records (CommitJobRecordsNotWritten),
    // and otherwise CommitJobFailure decides as for any other error (CommitJobRecordsMayBeCommitted). When R.A.P.T.O.R.
    // is closed and opened again the start-up checks are pending, so a job that still finds the damage ends then.
    private bool CommitRecordsCheckEndsJob(CommitJob job, Exception error, ref string message)
    {
        if (!IsCommitRecordsCheckFailed(error))
            return false;
        try
        {
            if (CommitJobRecordsNotWritten(job))
                return true;
        }
        catch { }
        bool ends = error.Data.Contains(StartCheckRefusalKey);
        if (ends)
            StartLocalCopyAtWrittenRecords(job.SystemId);
        string found = Convert.ToString(error.Data[CommitRecordsCheckKey], CultureInfo.InvariantCulture);
        message = CleanLine(
            CommitCheckStoppedSentence
                + Convert.ToString(error.Data[CommitCheckSubjectKey], CultureInfo.InvariantCulture)
                + " and copied no records or documents: "
                + CleanLine(found.Replace(SelectVerifySentence, ""), 500)
                + " An earlier run of this Commit may already have written its records there. Your changes are kept in"
                + " the local copy on this computer."
                + (
                    ends
                        ? " Reconnect in Full Access or select Verify to run the complete check. After it passes,"
                            + " Commit again to finish."
                        : " If this does not clear, exit R.A.P.T.O.R. and open it again. If the check still fails then,"
                            + " this Commit ends, and Verify and the repair tools can be used."
                ),
            1000
        );
        return ends;
    }

    // Asks this computer only, never the system folder. True when the local copy has no publication journal (no run of
    // this Commit came as far as its first copy), or when the journal is at a phase before the records write and the
    // records this computer last read from or wrote to the system folder (its saved read, which every records write
    // replaces) are not this job's. A later run writes the journal again from "prepared", so the phase alone does not
    // show that an earlier run wrote the records. False when the journal is at any other phase and when there is no
    // saved read to ask. (The phases evidence-copy and evidence-verified go to the progress file, not to the journal,
    // so between "prepared" and "manifest-committed" the saved read alone answers.)
    private bool CommitJobRecordsNotWritten(CommitJob job)
    {
        string path = LocalWorkspacePublicationPath(LocalWorkspaceRoot(job.SystemId));
        if (!File.Exists(path))
            return true;
        Dictionary<string, object> journal = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-publication", JournalLimit))
        );
        string phase = Convert.ToString(journal["phase"], CultureInfo.InvariantCulture),
            target = Convert.ToString(journal["targetStateHash"], CultureInfo.InvariantCulture);
        if (phase != "moves-staging" && phase != "prepared" && phase != "evidence-copy")
            return false;
        ManifestCacheRecord last = ReadLocalManifestCacheRecord(Root(job.SystemId));
        if (last == null)
            return false;
        string lastHash = StateHash(ValidateDatabase(last.Manifest));
        return !String.Equals(lastHash, job.RequestedStateHash, StringComparison.OrdinalIgnoreCase)
            && !String.Equals(lastHash, target, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed partial class TrackerContext
{
    // The start-checks choke point (LauncherPolicy.StartChecksGated), asked once a request holds the system's queue
    // slot and its Full Access was checked. True when it answered 409: the request then did nothing.
    private async Task<bool> RefuseForStartChecks(NetworkStream stream, string systemId, string action, string method)
    {
        string refusal = LauncherPolicy.StartChecksGated(action, method)
            ? storage.StartChecksRefusalText(systemId)
            : null;
        if (refusal == null)
            return false;
        await Respond(stream, 409, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal), false, "no-store");
        return true;
    }
}
