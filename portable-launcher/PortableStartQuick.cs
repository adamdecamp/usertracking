using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The fast start (audit=quick of the verify request). Full Access opens after the records catalog was checked against
// its checksum file and the audit entries added since this computer's last check were checked. The records sections,
// the backup and the audit history are left to the background run (PortableStartChecksRun.cs). Until they have passed
// nothing changes the records or documents in the system folder, except a restore: Commit waits, a Full Rescan and
// other direct changes are refused, and the rest goes on in the local copy (PortableStartChecks.cs,
// LauncherPolicy.StartChecksGated, PortableStartChecksGuard.cs).
//
// It is taken only on positive proof on this computer. QuickOpen answers null for anything that is missing, that
// differs or that cannot be read, and the complete check then runs as for audit=startup. So every refusal (a catalog
// that fails its checksum, records from a newer release, a broken audit entry) is the complete check's own.
//
// The complete check is made when
// - the catalog has no checksum file yet;
// - the start-checks record cannot be read, holds a failure or counts three starts whose checks did not finish, or
//   damage was found since the last complete check that passed (CompleteCheckNeeded);
// - a backup that an earlier Commit could not write still waits: with the checks pending again the write at log off would
//   be skipped, and the backup lost;
// - a file move or the review of one waits in the local copy: settling it can retire files in the system folder;
// - the last complete check of the audit history on this computer is 30 days old or older;
// - the records this computer last read in full, the base of its local copy or the local copy itself is missing or is
//   not based on the catalog the system folder holds now (for example after another computer's Commit);
// - the complete check would have changed the local copy in another way: a stop of the file move names to clear, or a
//   local SAAR copy to set aside.
//
// A fast start changes no file of the local copy and none of this computer's saved reads. The saved read keeps its
// time, so Commit does not take it for a check made at this start. Only the start-checks record is written: the start
// is counted there as unfinished until its checks have passed.
internal sealed partial class PortableStorage
{
    private const int StartChecksUnfinishedLimit = 3;

    /// <summary>
    /// The verify request. audit is its raw value: "quick" for a fast start when it can be taken, "startup" for the
    /// complete check that may reuse this computer's audit checkpoint, anything else for the complete check.
    /// </summary>
    public string VerifyLatest(string systemId, string logicalSystemId, string audit)
    {
        ValidateSystemId(logicalSystemId);
        bool quick = String.Equals(audit, "quick", StringComparison.Ordinal);
        if (quick)
            try
            {
                string opened = QuickOpen(systemId, logicalSystemId);
                if (opened != null)
                    return opened;
            }
            catch (Exception)
            {
                // The complete check below reads the same files again and says what is wrong with them.
            }
        try
        {
            return VerifyLatest(
                systemId,
                logicalSystemId,
                quick || String.Equals(audit, "startup", StringComparison.Ordinal)
            );
        }
        finally
        {
            // A fast start leaves this to its background run. After a check that failed it writes nothing.
            if (quick || String.Equals(audit, "startup", StringComparison.Ordinal))
                ScheduleLeftWorkAudit(systemId);
        }
    }

    // What this computer holds of the records: the working records, their base and the last complete read.
    private sealed class QuickLocalCopy
    {
        public string SharedSha256;
        public Dictionary<string, object> Records;
        public bool Resumed;
    }

    // The answer of a fast start, or null when the complete check has to be made. Nothing is written to the system
    // folder, except that the audit log's lock file is made again when it is missing.
    private string QuickOpen(string systemId, string logicalSystemId)
    {
        string root = Root(systemId),
            keyRoot = LocalWorkspaceKeyRoot(systemId),
            manifest = SystemFilePath(root, ManifestFilename);
        // Without Full Access the checks left for later could not run.
        if (!StartChecksMayRun(systemId, root) || !QuickStartRemembersNoProblem(keyRoot) || BackupWaits(systemId))
            return null;
        var clock = new StageClock();
        QuickLocalCopy local = ReadQuickLocalCopy(systemId, logicalSystemId, root);
        clock.End("localCopy");
        if (local == null)
            return null;
        string expected = ReadManifestChecksumHash(manifest, true);
        if (!String.Equals(expected, local.SharedSha256, StringComparison.OrdinalIgnoreCase))
            return null;
        byte[] catalog = ReadAllBytesWithRetry(manifest, ManifestLimit);
        if (
            !String.Equals(Sha256Bytes(catalog), expected, StringComparison.OrdinalIgnoreCase)
            || !QuickCatalogSupported(catalog)
        )
            return null;
        string saved = File.GetLastWriteTimeUtc(manifest).ToString("o");
        clock.End("records");
        AuditState audit = ReadQuickAudit(SupportDirectoryPath(root, "Audit Logs"));
        clock.End("audit");
        if (audit == null)
            return null;
        string answer = json.Serialize(
            new Dictionary<string, object>
            {
                { "healthy", true },
                { "saved", saved },
                { "backup", "" },
                { "filename", "" },
                { "auditHealthy", true },
                { "auditEntries", audit.Entries },
                { "auditHeadHash", audit.HeadHash },
                { "auditVerification", audit.AddedEntriesRead ? "new-lines" : "verified-checkpoint" },
                { "stageMilliseconds", clock.Stages },
                { "lastLogon", LastLogonResult(audit) },
                { "manifestSha256", expected },
                { "checksumInitialized", false },
                { "manifest", local.Records },
                { "localWorkspace", true },
                { "workspacePath", LocalWorkspaceRoot(systemId) },
                { "workspaceResumed", local.Resumed },
                { "workspaceRebased", false },
                { "backupRecoveryWarning", "" },
                { "skippedBackupCount", 0 },
                { "backupRebuilt", false },
                { "deferred", true },
                { "recordsRead", false },
            }
        );
        // Last, so that a start that fails before is not counted. When no run can be started the checks are made now.
        return ResetStartChecksForQuickStart(keyRoot) && ScheduleStartChecks(systemId, logicalSystemId) ? answer : null;
    }

    private bool QuickStartRemembersNoProblem(string keyRoot)
    {
        StartChecksRun run = StartChecksRunFor(keyRoot);
        lock (startChecksGate)
            return run.Failure == null
                && (
                    run.Record == null
                    || (!run.Record.CompleteCheckNeeded && run.Record.UnfinishedStarts < StartChecksUnfinishedLimit)
                );
    }

    private bool BackupWaits(string systemId)
    {
        lock (backupGate)
            return pendingBackups.ContainsKey(systemId);
    }

    // Every start runs the checks again, also a second one in the same launcher run. A run that is active is joined and
    // keeps what it has passed. False when that run has found a problem meanwhile.
    private bool ResetStartChecksForQuickStart(string keyRoot)
    {
        StartChecksRun run = StartChecksRunFor(keyRoot);
        lock (startChecksGate)
        {
            if (run.Failure != null)
                return false;
            if (run.Active != null)
                return true;
            for (int stage = 0; stage < run.Stages.Length; stage++)
                run.Stages[stage] = StartCheckState.Pending;
            run.RecordsCatalogSha256 = null;
            run.AuditEntries = 0;
            run.AuditHeadHash = null;
            run.Backup = null;
            return true;
        }
    }

    // Reads this computer only. Null unless the last complete read of the records, the base of the local copy and the
    // local copy are all there, all belong to the same records catalog, and the complete check would leave them as
    // they are.
    private QuickLocalCopy ReadQuickLocalCopy(string systemId, string logicalSystemId, string root)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId),
            baseSha256;
        LocalWorkspaceState state = ReadLocalWorkspaceState(workspaceRoot);
        if (
            state == null
            || !IsSha256(state.DatabaseStateHash)
            || File.Exists(LocalWorkspaceSystemPath(workspaceRoot, ShareMoveNamesStopFilename))
            || QuickMovesWaiting(systemId, state)
        )
            return null;
        ManifestCacheRecord cached = ReadLocalManifestCacheRecord(root);
        Dictionary<string, object> baseRecords;
        if (
            cached == null
            || !String.Equals(cached.SharedSha256, state.BaseSharedSha256, StringComparison.OrdinalIgnoreCase)
            || !TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out baseRecords, out baseSha256)
            || !String.Equals(baseSha256, state.BaseSharedSha256, StringComparison.OrdinalIgnoreCase)
        )
            return null;
        Dictionary<string, object> shared = ValidateDatabase(cached.Manifest),
            working = ReadLocalWorkspaceDatabase(workspaceRoot);
        string sharedState = StateHash(shared),
            workingState = StateHash(working);
        object[] systems = ObjectArray(shared["systems"]);
        if (
            systems.Length != 1
            || !String.Equals(
                Convert.ToString(ObjectDictionary(systems[0])["id"], CultureInfo.InvariantCulture),
                logicalSystemId,
                StringComparison.Ordinal
            )
            || !String.Equals(StateHash(baseRecords), sharedState, StringComparison.OrdinalIgnoreCase)
            || !String.Equals(workingState, state.DatabaseStateHash, StringComparison.OrdinalIgnoreCase)
            || (!state.Dirty && !String.Equals(workingState, sharedState, StringComparison.OrdinalIgnoreCase))
        )
            return null;
        if (MismatchedSaarCopies(systemId, workspaceRoot, working).Any())
            return null;
        return new QuickLocalCopy
        {
            SharedSha256 = state.BaseSharedSha256,
            Records = working,
            Resumed = state.Dirty,
        };
    }

    // A local copy that has never moved a file does not know its counts; they are then counted from its list of files.
    private bool QuickMovesWaiting(string systemId, LocalWorkspaceState state)
    {
        int pending = state.PendingMoveCount,
            review = state.MoveReviewCount,
            retire;
        if (pending < 0 || review < 0)
            CountShareMoves(ReadLocalEvidenceMap(systemId).Values, out pending, out review, out retire);
        return pending != 0 || review != 0;
    }

    // The catalog's own header, without its sections: its format, its version, and the oldest release that may open it.
    private bool QuickCatalogSupported(byte[] catalog)
    {
        Dictionary<string, object> header = ObjectDictionary(
            json.DeserializeObject(new UTF8Encoding(false, true).GetString(catalog).TrimStart('\uFEFF'))
        );
        if (
            !header.ContainsKey("storageFormat")
            || !header.ContainsKey("version")
            || !String.Equals(
                Convert.ToString(header["storageFormat"], CultureInfo.InvariantCulture),
                ManifestStorageFormat,
                StringComparison.Ordinal
            )
        )
            return false;
        int version = Convert.ToInt32(header["version"], CultureInfo.InvariantCulture);
        if (version < 2 || version > 7)
            return false;
        // Catalog version 2 names no release. Later ones must.
        return version == 2
            || CompareApplicationVersions(RecordsMinimumApplicationVersion(header), CurrentApplicationVersion) <= 0;
    }

    // This computer's audit checkpoint, continued over the entries added since, or null when it cannot be: then the
    // whole history is read. Only the newest file the checkpoint remembers is looked at, and only what was added is
    // read. An entry another computer was writing meanwhile can look broken, so the read is made once more with the
    // audit log's lock held.
    //
    // The checkpoint is not saved. The background run finds the added entries itself, reads the history and saves it.
    private AuditState ReadQuickAudit(string directory)
    {
        AuditState audit = ReadAuditCheckpoint(directory, false, true);
        if (audit == null && LoadAuditCheckpoint(directory) != null)
            using (AcquireAuditFileLock(directory))
                audit = ReadAuditCheckpoint(directory, false, true);
        return
            audit != null && AuditFullVerificationRecent(audit, DateTimeOffset.UtcNow, AppendAuditFullVerificationDays)
            ? audit
            : null;
    }
}
