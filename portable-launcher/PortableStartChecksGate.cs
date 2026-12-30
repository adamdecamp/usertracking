using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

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
internal sealed partial class PortableStorage
{
    private const string CommitRecordsCheckKey = "raptor-commit-records-check";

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
            string found = error.Message.Replace(FullAccessBlockedSentence, "");
            var refusal = new InvalidDataException(
                "This Commit run stopped before it copied any records or documents to the system folder: "
                    + found
                    + " Your changes are kept in the local copy on this computer.",
                error
            );
            refusal.Data[CommitRecordsCheckKey] = found;
            throw refusal;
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

    // For the background Commit job (CommitJobFailure). True when the refusal above ends the job as failed: running it
    // again cannot repair the records in the system folder, and a failed job is kept and releases its lease for the
    // operator. That holds only for a job known not to have written its records (CommitJobRecordsNotWritten). For any
    // other job the answer is false, the message says that an earlier run may have written the records, and
    // CommitJobFailure decides as it does for any other error (CommitJobRecordsMayBeCommitted).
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
        message = CleanLine(
            "This run of the background Commit stopped at its check of the records in the system folder and copied no"
                + " records or documents: "
                + Convert.ToString(error.Data[CommitRecordsCheckKey], CultureInfo.InvariantCulture)
                + " An earlier run of this Commit may already have written its records there. Your changes are kept in"
                + " the local copy on this computer.",
            1000
        );
        return false;
    }

    // Asks this computer only, never the system folder. True when the local copy has no publication journal (no run of
    // this Commit came as far as its first copy), or when the journal is at a phase before the records write and the
    // records this computer last read from or wrote to the system folder (its saved read, which every records write
    // replaces) are not this job's. A later run writes the journal again from "prepared", so the phase alone does not
    // show that an earlier run wrote the records. False when the journal reached evidence-verified, the phase just
    // before the records write, or a later phase, and when there is no saved read to ask.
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
