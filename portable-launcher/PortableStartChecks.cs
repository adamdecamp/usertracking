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
// check that opens Full Access (VerifyLatest) passes all three. Commit runs the stages that are still pending before
// its first copy (EnsureStartChecks in PortableStartChecksGate.cs).
//
// Nothing is copied to a system folder whose stages have not all passed: Commit stops, every other request that
// writes the system folder is answered 409 (LauncherPolicy.StartChecksGated), and the writers inside the launcher
// (the due-backup flush, settling committed file moves) skip their work. The one exception is a system folder with
// no records file yet: there is nothing to check until the first Commit writes the first records, which marks the
// stages as passed (MarkStartChecksForNewRecords).
//
// The state is kept by folder, not by system id, so a system mapped to another folder starts as pending. The folder is
// the one that names the system's local copy (LocalWorkspaceKeyRoot): a background Commit that reaches the system
// folder through a UNC path while its mapped drive does not answer keeps the state and the record of the mapped folder.
//
// The record (Start Checks/start-checks.bin, protected for this Windows user) holds a failure a stage ran into, so
// that it is still known after R.A.P.T.O.R. is closed, and a count of starts whose checks did not finish. No file
// means nothing is remembered. A file that cannot be decoded is deleted. A remembered failure is removed only by a
// complete check that passes. Nothing in this version adds to the count; a complete check that passes sets it to 0.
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
    }

    private sealed class StartCheckFailure
    {
        public string Stage;
        public string Message;
        public string AtUtc;
        public string CatalogSha256;
        public bool Shown;
    }

    private sealed class StartChecksRecord
    {
        public StartCheckFailure Failure;
        public int UnfinishedStarts;

        // The saved file could not be decoded and was deleted.
        public bool Unreadable;
    }

    private sealed class StartChecksRun
    {
        public readonly StartCheckState[] Stages = new StartCheckState[StartCheckStageNames.Length];

        // The catalog the records stage passed for, and the end of the audit chain the audit stage passed for.
        public string RecordsCatalogSha256;
        public long AuditEntries;
        public string AuditHeadHash;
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

    // Null when no record is saved. A record that cannot be decrypted or decoded is deleted and answered as
    // unreadable, with nothing remembered.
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
            TryDelete(path);
            return new StartChecksRecord { Unreadable = true };
        }
    }

    // Saves the record, or deletes the file when there is nothing to remember.
    private void SaveStartChecksRecord(string root, StartChecksRecord record)
    {
        string path = StartChecksRecordPath(root);
        if (record == null || (record.Failure == null && record.UnfinishedStarts == 0))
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
                    + " This change to the system folder was not made. Select Verify to run the complete check again.";
            if (run.Passed)
                return null;
        }
        return FileIsAbsent(SystemFilePath(Root(systemId), ManifestFilename))
            ? null
            : "The start-up checks of the system folder have not finished, so this change to the system folder"
                + " was not made. Select Verify to run the complete check, then try again.";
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
    // with any failure it holds, is removed. When the file cannot be deleted the next launcher run still finds it.
    private void MarkStartChecksPassed(string systemId, string catalogSha256, AuditState audit)
    {
        string root = LocalWorkspaceKeyRoot(systemId),
            key = StartChecksKey(root);
        lock (startChecksGate)
        {
            StartChecksRun run = StartChecksRunInMemory(key);
            for (int stage = 0; stage < run.Stages.Length; stage++)
                run.Stages[stage] = StartCheckState.Passed;
            run.RecordsCatalogSha256 = catalogSha256;
            run.AuditEntries = audit.Entries;
            run.AuditHeadHash = audit.HeadHash;
            run.Record = null;
            run.RecordRead = true;
        }
        try
        {
            SaveStartChecksRecord(root, null);
        }
        catch { }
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
                if (run.Stages[stage] == StartCheckState.Pending)
                    run.Stages[stage] = StartCheckState.Passed;
        }
    }

    // A stage failed and the failure was confirmed. It is remembered for this launcher run and saved for the next;
    // only a complete check that passes removes it. When it cannot be saved it still holds for this run.
    private void RecordStartCheckFailure(string root, int stage, string message, string catalogSha256)
    {
        StartChecksRun run = StartChecksRunFor(root);
        StartChecksRecord record;
        lock (startChecksGate)
        {
            run.Stages[stage] = StartCheckState.Failed;
            record = run.Record ?? new StartChecksRecord();
            record.Unreadable = false;
            record.Failure = new StartCheckFailure
            {
                Stage = StartCheckStageNames[stage],
                Message = CleanLine(message, 600),
                AtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                CatalogSha256 = catalogSha256 ?? "",
            };
            run.Record = record;
        }
        try
        {
            SaveStartChecksRecord(root, record);
        }
        catch { }
    }

    // Whether SettleCommittedMoves (PortableShareMovesSettle.cs) has anything to do and may do it. Settling can retire
    // files in the system folder, so like every other writer it waits for the start-up checks. The checks are asked
    // last: with no move waiting nothing is looked up.
    private bool MovesMaySettle(string systemId, LocalWorkspaceState state)
    {
        return state != null
            && (state.PendingMoveCount != 0 || state.MoveReviewCount != 0)
            && StartChecksAllowWrites(systemId);
    }

    // For tests and for the answer a later version gives the page: each stage's state, the remembered failure's
    // stage, the count of unfinished starts and whether the saved record had to be deleted as unreadable.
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
                + ";unreadable="
                + (run.Record != null && run.Record.Unreadable ? "true" : "false");
    }
}
