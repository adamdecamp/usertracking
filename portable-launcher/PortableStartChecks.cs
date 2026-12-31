using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

// What this launcher run knows about the start-up checks of each mapped system folder, and the small record of them
// that is kept on this computer.
//
// The checks are three stages: the records (the records catalog against its checksum file and every records section
// against the catalog), the audit log (as a Full Access start checks it) and the backup (a usable snapshot, or a new
// one made from the checked records). Each stage is pending until it has passed in this launcher run. The complete
// check (VerifyLatest) passes all three. A fast start (PortableStartQuick.cs) makes all three pending again and leaves
// them to a background run. Commit waits for that run, and runs the stages that are still pending, before its first
// copy (PortableStartChecksCommit.cs).
//
// Nothing is copied to a system folder whose stages have not all passed: Commit stops, every other request that
// changes records or files there is answered 409 (LauncherPolicy.StartChecksGated, or the handler itself,
// PortableStartChecksGuard.cs), and the writers inside the launcher (the due-backup flush, settling committed file
// moves) skip their work. Work that stays in the local copy goes on. The one exception is a system folder with
// no records file yet: there is nothing to check until the first Commit writes the first records, which marks the
// stages as passed (MarkStartChecksForNewRecords).
//
// The state is kept by folder, not by system id, so a system mapped to another folder starts as pending. The folder is
// the one that names the system's local copy (LocalWorkspaceKeyRoot): a background Commit that reaches the system
// folder through a UNC path while its mapped drive does not answer keeps the state and the record of the mapped folder.
//
// The record (Start Checks/start-checks.bin, protected for this Windows user) holds a failure a stage ran into, so
// that it is still known after R.A.P.T.O.R. is closed, a count of starts whose checks did not finish, and whether the
// next start has to make the complete check because damage was found outside the stages (RequireCompleteCheckNext). No
// file means nothing is remembered. A file that cannot be decoded is replaced by one that asks for the complete check.
// A remembered failure and that request are removed only by a complete check that passes. Each background run that is started (ScheduleStartChecks in PortableStartChecksRun.cs)
// adds 1 to the count; it is 0 again once every stage has passed.
internal sealed partial class PortableStorage
{
    private const int StartChecksRecordVersion = 1;
    private const int StartCheckRecords = 0;
    private const int StartCheckAudit = 1;
    private const int StartCheckBackup = 2;
    private static readonly string[] StartCheckStageNames = { "records", "audit", "backup" };

    private enum StartCheckState
    {
        Pending,
        Passed,
        Failed,

        // The background run could not read the system folder. Commit runs the stage, as it does a pending one.
        Unread,
    }

    private sealed class StartCheckFailure
    {
        public string Stage;
        public string Message;
        public string AtUtc;
        public string CatalogSha256;
        public bool Shown;

        // When this launcher run found it (a Stopwatch tick); 0 for one read from the record. Not saved.
        public long FoundTick;
    }

    private sealed class StartChecksRecord
    {
        public StartCheckFailure Failure;
        public int UnfinishedStarts;

        // The next start makes the complete check, until one passes: damage was found outside the stages, or the saved
        // file could not be decoded. It refuses nothing by itself.
        public bool CompleteCheckNeeded;
    }

    private sealed class StartChecksRun
    {
        public readonly StartCheckState[] Stages = new StartCheckState[StartCheckStageNames.Length];

        // The catalog the records stage passed for, and the end of the audit chain the audit stage passed for.
        public string RecordsCatalogSha256;
        public long AuditEntries;
        public string AuditHeadHash;
        public StartCheckBackupResult Backup;

        // The run in progress, or null (PortableStartChecksRun.cs).
        public ActiveStartChecks Active;
        public bool RecordRead;
        public StartChecksRecord Record;

        public bool Passed
        {
            get { return Stages.All(stage => stage == StartCheckState.Passed); }
        }

        public StartCheckFailure Failure
        {
            get { return Record == null ? null : Record.Failure; }
        }
    }

    private readonly object startChecksGate = new object();
    private readonly Dictionary<string, StartChecksRun> startChecksRuns = new Dictionary<string, StartChecksRun>(
        StringComparer.OrdinalIgnoreCase
    );

    private static byte[] StartChecksEntropy()
    {
        return Encoding.UTF8.GetBytes("RAPTOR start checks record v1");
    }

    // root, in the functions of this file that take one, is the folder that names the state and the record
    // (LocalWorkspaceKeyRoot): the mapped folder, or the stored folder of a job that maps a UNC stand-in.
    private string StartChecksRecordPath(string root)
    {
        return Path.Combine(PerformanceCachePath(root), "Start Checks", "start-checks.bin");
    }

    private static string StartChecksKey(string root)
    {
        return Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
    }

    // The state of one system folder in this launcher run. The saved record is read the first time, from this
    // computer only. A record that cannot be read just now throws, and is read again the next time.
    private StartChecksRun StartChecksRunFor(string root)
    {
        string key = StartChecksKey(root);
        lock (startChecksGate)
        {
            StartChecksRun run = StartChecksRunInMemory(key);
            if (!run.RecordRead)
            {
                run.Record = ReadStartChecksRecord(root);
                run.RecordRead = true;
            }
            return run;
        }
    }

    // Call under startChecksGate. The state as memory holds it, all pending when there is none yet; the saved record is
    // not read.
    private StartChecksRun StartChecksRunInMemory(string key)
    {
        StartChecksRun run;
        if (!startChecksRuns.TryGetValue(key, out run))
            startChecksRuns[key] = run = new StartChecksRun();
        return run;
    }

    // Null when no record is saved. A record that cannot be decrypted or decoded is replaced by one that asks for the
    // complete check: what it held is not known. When it cannot be replaced it stays, and is found again at the next
    // start.
    private StartChecksRecord ReadStartChecksRecord(string root)
    {
        string path = StartChecksRecordPath(root);
        if (!File.Exists(path))
            return null;
        byte[] saved = File.ReadAllBytes(path);
        try
        {
            Dictionary<string, object> envelope = ObjectDictionary(
                json.DeserializeObject(
                    new UTF8Encoding(false, true).GetString(
                        ProtectedData.Unprotect(saved, StartChecksEntropy(), DataProtectionScope.CurrentUser)
                    )
                )
            );
            if (Convert.ToInt32(envelope["version"], CultureInfo.InvariantCulture) != StartChecksRecordVersion)
                throw new InvalidDataException("The start-checks record version is unsupported.");
            var record = new StartChecksRecord
            {
                UnfinishedStarts = Convert.ToInt32(envelope["unfinishedStarts"], CultureInfo.InvariantCulture),
                // A record saved before this value existed has none.
                CompleteCheckNeeded =
                    envelope.ContainsKey("completeCheckNeeded")
                    && Convert.ToBoolean(envelope["completeCheckNeeded"], CultureInfo.InvariantCulture),
            };
            if (record.UnfinishedStarts < 0)
                throw new InvalidDataException("The start-checks record is invalid.");
            if (envelope["failure"] != null)
            {
                Dictionary<string, object> failure = ObjectDictionary(envelope["failure"]);
                record.Failure = new StartCheckFailure
                {
                    Stage = Convert.ToString(failure["stage"], CultureInfo.InvariantCulture),
                    Message = Convert.ToString(failure["message"], CultureInfo.InvariantCulture),
                    AtUtc = Convert.ToString(failure["atUtc"], CultureInfo.InvariantCulture),
                    CatalogSha256 = Convert.ToString(failure["catalogSha256"], CultureInfo.InvariantCulture),
                    Shown = Convert.ToBoolean(failure["shown"], CultureInfo.InvariantCulture),
                };
                if (
                    !StartCheckStageNames.Contains(record.Failure.Stage)
                    || String.IsNullOrWhiteSpace(record.Failure.Message)
                )
                    throw new InvalidDataException("The start-checks record is invalid.");
            }
            return record;
        }
        catch
        {
            var replacement = new StartChecksRecord { CompleteCheckNeeded = true };
            try
            {
                SaveStartChecksRecord(root, replacement);
            }
            catch { }
            return replacement;
        }
    }

    // Saves the record, or deletes the file when there is nothing to remember.
    private void SaveStartChecksRecord(string root, StartChecksRecord record)
    {
        string path = StartChecksRecordPath(root);
        if (record == null || (record.Failure == null && record.UnfinishedStarts == 0 && !record.CompleteCheckNeeded))
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        StartCheckFailure failure = record.Failure;
        var envelope = new Dictionary<string, object>
        {
            { "version", StartChecksRecordVersion },
            {
                "failure",
                failure == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        { "stage", failure.Stage },
                        { "message", failure.Message },
                        { "atUtc", failure.AtUtc },
                        { "catalogSha256", failure.CatalogSha256 ?? "" },
                        { "shown", failure.Shown },
                    }
            },
            { "unfinishedStarts", record.UnfinishedStarts },
            { "completeCheckNeeded", record.CompleteCheckNeeded },
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        AtomicWrite(
            path,
            ProtectedData.Protect(
                Encoding.UTF8.GetBytes(json.Serialize(envelope)),
                StartChecksEntropy(),
                DataProtectionScope.CurrentUser
            )
        );
    }

    // True only when all three stages passed in this launcher run and no failure is remembered. It reads this computer
    // only, and memory only after the first call for a folder.
    internal bool StartChecksPassed(string systemId)
    {
        try
        {
            StartChecksRun run = StartChecksRunFor(LocalWorkspaceKeyRoot(systemId));
            lock (startChecksGate)
                return run.Failure == null && run.Passed;
        }
        catch
        {
            return false;
        }
    }

    // The test every writer of the system folder asks: whether StartChecksRefusalText has nothing to refuse.
    internal bool StartChecksAllowWrites(string systemId)
    {
        try
        {
            return StartChecksRefusalText(systemId) == null;
        }
        catch
        {
            return false;
        }
    }

    // Null when a request may write the system folder; otherwise what the refused request is told. A remembered
    // failure always refuses. With the stages pending, a system folder that lists no records file has nothing for them
    // to check (the complete check cannot run there, and Commit's stages skip it the same way), so the request is let
    // through; a folder that cannot be listed is not taken as having none. That one look at the system folder is made
    // only while the stages are pending, and it creates nothing there. A record on this computer that cannot be read
    // just now (the file is held open) refuses too, and is read again at the next request.
    internal string StartChecksRefusalText(string systemId)
    {
        StartChecksRun run;
        try
        {
            run = StartChecksRunFor(LocalWorkspaceKeyRoot(systemId));
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException))
                throw;
            return "The record of the start-up checks kept on this computer could not be read just now, so this"
                + " change to the system folder was not made. Try again.";
        }
        lock (startChecksGate)
        {
            if (run.Failure != null)
                return RememberedStartCheckFailure(run.Failure)
                    + " This change to the system folder was not made. Select Verify Storage to run the complete check again.";
            if (run.Passed)
                return null;
            if (run.Active != null)
                return "The start-up checks are still running. Try again when the health line shows they are finished.";
        }
        return FileIsAbsent(SystemFilePath(Root(systemId), ManifestFilename))
            ? null
            : "The start-up checks of the system folder have not finished, so this change to the system folder"
                + " was not made. Select Verify Storage to run the complete check, then try again.";
    }

    private static string RememberedStartCheckFailure(StartCheckFailure failure)
    {
        DateTimeOffset at;
        string when = DateTimeOffset.TryParse(
            failure.AtUtc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out at
        )
            ? " on " + at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"
            : "";
        return "A check of the system folder found a problem" + when + ": " + failure.Message;
    }

    // The complete check passed (VerifyLatest): every stage has passed for this launcher run, and the saved record,
    // with any failure it holds, is removed. When the file cannot be deleted the next launcher run still finds it. A
    // failure the background run found after the check began (startedTick) stays: the check may have read that part
    // before it was damaged.
    private void MarkStartChecksPassed(
        string systemId,
        string catalogSha256,
        AuditState audit,
        StartCheckBackupResult backup,
        long startedTick
    )
    {
        string root = LocalWorkspaceKeyRoot(systemId),
            key = StartChecksKey(root);
        StartChecksRun run;
        lock (startChecksGate)
        {
            run = StartChecksRunInMemory(key);
            StartCheckFailure later = run.Failure != null && run.Failure.FoundTick >= startedTick ? run.Failure : null;
            for (int stage = 0; stage < run.Stages.Length; stage++)
                if (later == null || later.Stage != StartCheckStageNames[stage])
                    run.Stages[stage] = StartCheckState.Passed;
            run.RecordsCatalogSha256 = catalogSha256;
            run.AuditEntries = audit.Entries;
            run.AuditHeadHash = audit.HeadHash;
            run.Backup = backup;
            run.Record = later == null ? null : new StartChecksRecord { Failure = later };
            run.RecordRead = true;
        }
        SaveRememberedStartChecks(root, run);
    }

    // SaveManifest is about to write the first records of a system folder that lists no records file. Such a folder
    // holds no records and no backup of them to check, so its pending stages count as passed for this launcher run,
    // also when that save stops part-way: whatever records it left were written by this run. A remembered failure
    // stays.
    //
    // The stages are marked in memory without reading the saved record, so they are marked also while another program
    // holds that file open. That hides no remembered failure: every test reads the record before it looks at the
    // stages, answers no while it cannot be read, and refuses for a failure it holds whatever the stages say.
    private void MarkStartChecksForNewRecords(string systemId)
    {
        string key = StartChecksKey(LocalWorkspaceKeyRoot(systemId));
        lock (startChecksGate)
        {
            StartChecksRun run = StartChecksRunInMemory(key);
            for (int stage = 0; stage < run.Stages.Length; stage++)
                if (run.Stages[stage] == StartCheckState.Pending || run.Stages[stage] == StartCheckState.Unread)
                    run.Stages[stage] = StartCheckState.Passed;
        }
    }

    // A stage failed and the failure was confirmed. It is remembered for this launcher run and saved for the next;
    // only a complete check that passes removes it. When it cannot be saved it still holds for this run.
    private void RecordStartCheckFailure(string root, int stage, string message, string catalogSha256)
    {
        StartChecksRun run = StartChecksRunFor(root);
        lock (startChecksGate)
        {
            run.Stages[stage] = StartCheckState.Failed;
            StartChecksRecord record = run.Record ?? new StartChecksRecord();
            record.Failure = new StartCheckFailure
            {
                Stage = StartCheckStageNames[stage],
                Message = CleanLine(message, 600),
                AtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                CatalogSha256 = catalogSha256 ?? "",
                FoundTick = System.Diagnostics.Stopwatch.GetTimestamp(),
            };
            run.Record = record;
        }
        SaveRememberedStartChecks(root, run);
    }

    // Whether SettleCommittedMoves (PortableShareMovesSettle.cs) has anything to do and may do it. Settling can retire
    // files in the system folder, so like every other writer it waits for the start-up checks. The checks are asked
    // last: with no move waiting nothing is looked up. An old copy that waits to be removed counts while the journal of
    // a stopped Commit is there: newer records can take its move back (TakeBackMovesOfNewerRecords).
    private bool MovesMaySettle(string systemId, LocalWorkspaceState state)
    {
        return state != null
            && (
                state.PendingMoveCount != 0
                || state.MoveReviewCount != 0
                || (
                    state.RetirePendingCount != 0
                    && File.Exists(LocalWorkspacePublicationPath(LocalWorkspaceRoot(systemId)))
                )
            )
            && StartChecksAllowWrites(systemId);
    }

    // For tests: each stage's state, the remembered failure's stage, the count of unfinished starts and whether the
    // next start has to make the complete check.
    internal string StartChecksSummary(string systemId)
    {
        StartChecksRun run = StartChecksRunFor(LocalWorkspaceKeyRoot(systemId));
        lock (startChecksGate)
            return String.Join(
                    ";",
                    StartCheckStageNames.Select(
                        (name, stage) => name + "=" + run.Stages[stage].ToString().ToLowerInvariant()
                    )
                )
                + ";failure="
                + (run.Failure == null ? "none" : run.Failure.Stage)
                + ";unfinished="
                + (run.Record == null ? 0 : run.Record.UnfinishedStarts).ToString(CultureInfo.InvariantCulture)
                + ";needed="
                + (run.Record != null && run.Record.CompleteCheckNeeded ? "true" : "false");
    }
}
