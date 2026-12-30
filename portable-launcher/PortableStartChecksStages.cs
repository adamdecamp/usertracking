using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// The stages of the background run (PortableStartChecksRun.cs), in the order it makes them: the records, a read of the
// backups, the audit history, and a new backup when none was usable. Each is read without the system's lock first. A
// part that fails is not believed: files are replaced and appended to while it is read. It is read once more under the
// lock, and only when it fails again is the failure remembered, written to the audit log and told to the page.
//
// The reads that hold no lock never complete an interrupted storage transaction (RecoverTransactions writes the system
// folder). The records repeat under the lock does, after it read the fence.
internal sealed partial class PortableStorage
{
    // What one background run works on. KeyRoot names the state and the record (LocalWorkspaceKeyRoot).
    private sealed class DeferredStartChecks
    {
        public string SystemId;
        public string LogicalSystemId;
        public string Root;
        public string KeyRoot;
        public string Manifest;
        public StartChecksRun Run;
        public readonly DateTime AskedUtc = DateTime.UtcNow;

        // The stage a failure belongs to when it is not the one being run: the records, read to make a new backup.
        public int? FailingStage;
    }

    // What the backup stage found, for the health line.
    private sealed class StartCheckBackupResult
    {
        public string Created = "";
        public string Filename = "";
        public string Warning = "";
    }

    private static StartCheckBackupResult StartCheckBackupOf(
        string path,
        Dictionary<string, object> envelope,
        int skipped,
        bool rebuilt
    )
    {
        return new StartCheckBackupResult
        {
            Created = Convert.ToString(envelope["created"], CultureInfo.InvariantCulture),
            Filename = Path.GetFileName(path),
            Warning =
                rebuilt ? BackupRebuiltSentence
                : skipped == 0 ? ""
                : skipped.ToString(CultureInfo.InvariantCulture)
                    + " newer or invalid backup snapshot(s) were skipped; the newest valid verified backup was used.",
        };
    }

    // True when the system folder lists no records file: nothing to check.
    private bool RunDeferredStages(DeferredStartChecks checks)
    {
        RequireStartChecksRunning(checks);
        if (FileIsAbsent(checks.Manifest))
            return true;
        if (
            !RunDeferredStage(
                checks,
                StartCheckRecords,
                () => ReadDeferredRecords(checks),
                () => RepeatDeferredRecords(checks)
            ) && StartCheckFailed(checks)
        )
            return false;
        // No usable backup is no failure yet: a new one is made below. A backup is never judged by a repeat here.
        RunDeferredStage(checks, StartCheckBackup, () => ReadDeferredBackup(checks), () => ReadDeferredBackup(checks));
        if (
            !RunDeferredStage(
                checks,
                StartCheckAudit,
                () => ReadDeferredAudit(checks),
                () => RepeatDeferredAudit(checks)
            ) && StartCheckFailed(checks)
        )
            return false;
        bool rebuild,
            checkedRecords;
        lock (startChecksGate)
        {
            StartCheckState[] stages = checks.Run.Stages;
            rebuild = stages[StartCheckBackup] == StartCheckState.Pending;
            checkedRecords =
                stages[StartCheckRecords] == StartCheckState.Passed
                && stages[StartCheckAudit] == StartCheckState.Passed;
            // A new backup is made only from records and an audit history that have passed.
            if (rebuild && !checkedRecords)
                stages[StartCheckBackup] = StartCheckState.Unread;
        }
        if (rebuild && checkedRecords)
            RunDeferredStage(
                checks,
                StartCheckBackup,
                () => RebuildDeferredBackup(checks),
                () => RebuildDeferredBackup(checks)
            );
        return false;
    }

    private bool StartCheckFailed(DeferredStartChecks checks)
    {
        lock (startChecksGate)
            return checks.Run.Failure != null;
    }

    // Runs one stage unless it has passed. read answers whether the stage has passed; false leaves it as it is, to be
    // finished later in the run. repeat is the same check made under the system's lock, after read found damage.
    private bool RunDeferredStage(DeferredStartChecks checks, int stage, Func<bool> read, Func<bool> repeat)
    {
        lock (startChecksGate)
        {
            if (checks.Run.Stages[stage] == StartCheckState.Passed)
                return true;
            if (checks.Run.Active != null)
                checks.Run.Active.Stage = stage;
        }
        for (int attempt = 1; ; attempt++)
        {
            RequireStartChecksRunning(checks);
            checks.FailingStage = null;
            try
            {
                bool passed;
                try
                {
                    passed = read();
                }
                catch (Exception error)
                {
                    if (!IsStartCheckDamage(error))
                        throw;
                    // A folder that does not answer can look like damage; this throws a file error for it.
                    RequireSystemFolderAnswers(checks.Manifest);
                    passed = repeat();
                }
                lock (startChecksGate)
                {
                    if (passed)
                        checks.Run.Stages[stage] = StartCheckState.Passed;
                    else if (checks.Run.Stages[stage] == StartCheckState.Unread)
                        checks.Run.Stages[stage] = StartCheckState.Pending;
                }
                return passed;
            }
            catch (StartChecksStoppedException)
            {
                throw;
            }
            catch (Exception error)
            {
                // Damage reaches this place only from the repeat under the lock.
                if (IsStartCheckDamage(error) && StartCheckFolderAnswers(checks.Manifest))
                {
                    ReportStartCheckFailure(checks, checks.FailingStage ?? stage, error);
                    return false;
                }
                if (attempt >= StartCheckAttempts)
                {
                    lock (startChecksGate)
                        if (checks.Run.Stages[stage] != StartCheckState.Passed)
                            checks.Run.Stages[stage] = StartCheckState.Unread;
                    WriteStartChecksError("Start-up check of the " + StartCheckStageNames[stage], error);
                    return false;
                }
            }
            Thread.Sleep(TimeSpan.FromTicks(StartChecksRetryDelay.Ticks * attempt));
        }
    }

    // What the content of the files can fail with. Anything else (a file or network error, no access, no memory) says
    // nothing about the content; neither does a transaction journal that could not be read (RecoverTransactions).
    private static bool IsStartCheckDamage(Exception error)
    {
        return (error is InvalidDataException || error is DecoderFallbackException)
            && !(error.InnerException is IOException || error.InnerException is UnauthorizedAccessException);
    }

    private static string StartCheckDamageText(Exception damage)
    {
        return damage is DecoderFallbackException
            ? "The audit log contains text that is not valid UTF-8."
            : damage.Message.Replace(FullAccessBlockedSentence, "");
    }

    // For Commit, which makes its checks under the system's lock: runs a check, and a second time when it found damage
    // and the system folder still lists its records file. Returns the damage the second one found while the folder
    // still answers, or null when a check passed. Anything else is thrown as it is, but a transaction journal that
    // could not be read is thrown as the file error it is, so the background Commit job pauses and tries again.
    //
    // The checks can write the system folder (RecoverTransactions). beforeWrite asks for Full Access before the second
    // one and before its damage is believed: without Full Access another computer may be writing the records. null for a
    // restore, whose own check writes nothing there.
    private static Exception ConfirmedStartCheckDamage(string manifest, Action beforeWrite, Action check)
    {
        for (int attempt = 1; ; attempt++)
            try
            {
                check();
                return null;
            }
            catch (Exception error)
            {
                if (!IsStartCheckDamage(error))
                {
                    if (error is InvalidDataException)
                        throw new IOException(error.Message, error);
                    throw;
                }
                RequireSystemFolderAnswers(manifest);
                if (beforeWrite != null)
                    beforeWrite();
                if (attempt == 2)
                    return error;
            }
    }

    private static bool StartCheckFolderAnswers(string manifest)
    {
        try
        {
            RequireSystemFolderAnswers(manifest);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // A confirmed problem: remembered for this launcher run and the next, then written to the audit log, so it is on
    // record also when the page is closed. The audit entry is tried once; when it cannot be written (the audit log may
    // be what is damaged), or when another system folder was mapped meanwhile, the local error log says so.
    private void ReportStartCheckFailure(DeferredStartChecks checks, int stage, Exception error)
    {
        string found = StartCheckDamageText(error),
            catalogSha256;
        lock (startChecksGate)
            catalogSha256 = checks.Run.RecordsCatalogSha256;
        WithoutStopping(
            checks,
            () =>
            {
                RecordStartCheckFailure(checks.KeyRoot, stage, found, catalogSha256);
                try
                {
                    if (!AuditStartCheckFailure(checks, StartCheckStageNames[stage] + ": " + found))
                        WriteStartChecksError(
                            "Start-up check failure not written to the audit log: another system folder was mapped",
                            error
                        );
                }
                catch (Exception audit)
                {
                    WriteStartChecksError("Start-up check failure could not be written to the audit log", audit);
                }
            }
        );
    }

    // False when another folder is mapped: the entry would be in the other system's audit log for good. Mapping a folder
    // in Read-Only does not wait for RootLock, so the folder the entry goes to is compared once more just before it is
    // written. Full Access is not asked: a problem confirmed just before its release belongs in this folder's log.
    private bool AuditStartCheckFailure(DeferredStartChecks checks, string problem)
    {
        string directory = SupportDirectoryPath(checks.Root, "Audit Logs");
        lock (RootLock(checks.SystemId))
            return StartChecksFolderMapped(checks.SystemId, checks.Root)
                && AppendAuditBatch(
                    checks.SystemId,
                    new[] { "ERROR: START-UP CHECK FAILED: " + problem },
                    target => !String.Equals(target, directory, StringComparison.OrdinalIgnoreCase)
                );
    }

    // Throws a file error unless the fence in the system folder names the Full Access this launcher holds now, and stops
    // the run when that Full Access is to another folder than the run's: the fence is looked up by information system.
    // Read without LeaseLock, as the background Full Access check reads it, because the caller holds RootLock.
    private void RequireStartChecksFence(DeferredStartChecks checks)
    {
        HeldLease held;
        lock (mapGate)
            heldLeases.TryGetValue(checks.SystemId, out held);
        if (held == null)
            throw new StartChecksStoppedException();
        string reason;
        if (ReadLeaseFence(checks.SystemId, held, true, out reason) != LeaseFenceState.Current)
            throw new IOException("Full Access could not be confirmed in the system folder (" + reason + ").");
        RequireStartChecksRunning(checks);
    }

    // Runs a part of the run that reads the records under RootLock, once the fence was read. When it finds damage the
    // fence is read again: without Full Access another computer may have changed the records during the read, and then
    // the damage is not believed.
    private void WithStartChecksFence(DeferredStartChecks checks, Action action)
    {
        RequireStartChecksFence(checks);
        try
        {
            WithoutStopping(checks, action);
        }
        catch (Exception error)
        {
            if (IsStartCheckDamage(error))
                RequireStartChecksFence(checks);
            throw;
        }
    }

    // Records: the catalog against its checksum file, and every records section against the catalog.
    private bool ReadDeferredRecords(DeferredStartChecks checks)
    {
        string catalogSha256,
            storedMinimum;
        ReadManifestFullyVerified(checks.Root, checks.Manifest, false, out catalogSha256, out storedMinimum);
        return DeferredRecordsPassed(checks, catalogSha256);
    }

    // The same check as Commit makes (StartCheckOfRecords): whatever records the folder holds now. So records that this
    // launcher replaced during the first read are checked in full, and pass.
    private bool RepeatDeferredRecords(DeferredStartChecks checks)
    {
        string catalogSha256 = null;
        lock (RootLock(checks.SystemId))
            WithStartChecksFence(
                checks,
                () => StartCheckOfRecords(checks.SystemId, checks.Root, checks.Manifest, out catalogSha256)
            );
        return DeferredRecordsPassed(checks, catalogSha256);
    }

    private bool DeferredRecordsPassed(DeferredStartChecks checks, string catalogSha256)
    {
        lock (startChecksGate)
            checks.Run.RecordsCatalogSha256 = catalogSha256;
        return true;
    }

    // Backup, first part: the newest usable snapshot is enough.
    private bool ReadDeferredBackup(DeferredStartChecks checks)
    {
        StartCheckBackupResult found = NewestUsableBackup(checks, false);
        if (found == null)
            return false;
        lock (startChecksGate)
            checks.Run.Backup = found;
        return true;
    }

    // Backup, second part, once the records and the audit history have passed: when there is still no usable snapshot,
    // one is made from the records in the system folder, never from the local copy, and must then pass its check. The
    // fence is read before the write.
    private bool RebuildDeferredBackup(DeferredStartChecks checks)
    {
        lock (RootLock(checks.SystemId))
        {
            if (ReadDeferredBackup(checks))
                return true;
            RequireSystemFolderAnswers(checks.Manifest);
            WithStartChecksFence(
                checks,
                () =>
                {
                    string catalogSha256;
                    checks.FailingStage = StartCheckRecords;
                    Dictionary<string, object> records = StartCheckOfRecords(
                        checks.SystemId,
                        checks.Root,
                        checks.Manifest,
                        out catalogSha256
                    );
                    checks.FailingStage = null;
                    DeferredRecordsPassed(checks, catalogSha256);
                    RequireStartChecksFence(checks);
                    CreateSnapshot(SupportDirectoryPath(checks.Root, "backup"), records, true);
                    StartCheckBackupResult made = NewestUsableBackup(checks, true);
                    if (made == null)
                        throw new InvalidDataException(
                            "A replacement backup could not be verified after the records file and audit chain passed integrity checks."
                        );
                    lock (startChecksGate)
                        checks.Run.Backup = made;
                }
            );
        }
        return true;
    }

    // Null when no snapshot is usable. A snapshot that could not be read is not one that failed: with none usable the
    // file error is thrown.
    private StartCheckBackupResult NewestUsableBackup(DeferredStartChecks checks, bool rebuilt)
    {
        int skipped = 0;
        Exception unread = null;
        foreach (string candidate in SnapshotPaths(SupportDirectoryPath(checks.Root, "backup")).Take(SnapshotLimit))
        {
            try
            {
                return StartCheckBackupOf(
                    candidate,
                    VerifySystemSnapshot(candidate, checks.LogicalSystemId),
                    skipped,
                    rebuilt
                );
            }
            catch (StartChecksStoppedException)
            {
                throw;
            }
            catch (Exception error)
            {
                skipped++;
                if (error is IOException || error is UnauthorizedAccessException)
                    unread = error;
            }
        }
        if (unread != null)
            throw new IOException("A backup in the system folder could not be read.", unread);
        return null;
    }

    private Dictionary<string, object> VerifySystemSnapshot(string path, string logicalSystemId)
    {
        Dictionary<string, object> envelope = VerifySnapshot(path);
        object[] systems = ObjectArray(ObjectDictionary(envelope["database"])["systems"]);
        if (
            systems.Length != 1
            || !String.Equals(
                Convert.ToString(ObjectDictionary(systems[0])["id"], CultureInfo.InvariantCulture),
                logicalSystemId,
                StringComparison.Ordinal
            )
        )
            throw new InvalidDataException("The backup belongs to a different information system.");
        return envelope;
    }
}
