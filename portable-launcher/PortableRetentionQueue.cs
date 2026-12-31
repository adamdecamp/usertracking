using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What Archive Preflight (ProcessReworkRetention) does with a file it finds, in a Full Rescan (local-first PR 9g). The
// walk only reads the system folder. For a file in an organization's folder nothing there changes before Commit:
// - an archive move (a disabled SAAR, a SAAR in the wrong Archive folder, a dated file in the Superseded folder) is
//   queued in the ledger with the name and the bucket that Archive Preflight chose. The page drops the file from the
//   run's records, or points a disabled user's record at the new name, so the move needs no record: Apply saves
//   that, and the next Commit does the move. While a record names the file, the move is held with the run's
//   review (RunHold). When the review is dropped, the records still name the old place and the move is cancelled, at
//   Commit or by the next Full Rescan, which then finds the file again. The page may record the new name for a new
//   disabled user, so a name that another file has on the system folder is not given (IsRetentionNameTaken);
// - a file that is neither a PDF nor a ZIP is queued as a rework move to its REWORK name (QueueRework). Commit checks,
//   copies and records such a file like any other. The lock file that Office keeps beside an open document (~$name) is
//   left alone: it is gone by the next Commit;
// - the PDF of a REWORK ZIP is extracted into the local copy, as Rework does for a ZIP (PortableReworkLocal.cs). The ZIP
//   stays, so every later Full Rescan meets it again: it is left alone when the PDF is there already. The
//   PDF is a new local file, which the next daily Sync lists, and no other check of this run is made for it. A REWORK
//   ZIP inside an Archive folder is not extracted: that would bring archived evidence back.
// A move left for review is answered in the Recovery Center first, and a file whose name the local copy has for a new
// file waits until that one is committed; both are listed with the reason.
//
// A file that the ledger cannot hold (MovesAtOnceInRun) is still moved or extracted at once, as is one in the local copy
// (daily Sync, Legacy Import). Such a move on the system folder gets no name that the ledger holds.
internal sealed partial class PortableStorage
{
    private const string RetentionNewLocalFileRefusal =
        "The local copy has a new file with this name, so this one was left where it is. Sync and commit the new file, then run a Full Rescan again.";

    private static bool IsOfficeLockFile(string filename)
    {
        return filename.StartsWith("~$", StringComparison.Ordinal);
    }

    private static bool RetentionWaits(bool localWorkspace, string root, string source)
    {
        return !localWorkspace && !MovesAtOnceInRun(true, RetentionName(root, source));
    }

    private static string RetentionName(string root, string path)
    {
        return Relative(root, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    // queued: the system folder did not change. The page reads it to say when the file moves, and when to write the line.
    private static Dictionary<string, object> RetentionRow(
        string source,
        string archived,
        string bucket,
        string evidenceDate,
        bool queued
    )
    {
        var row = new Dictionary<string, object>
        {
            { "source", source },
            { "archived", archived },
            { "bucket", bucket },
            { "evidenceDate", evidenceDate },
        };
        if (queued)
            row["queued"] = true;
        return row;
    }

    // The entry of a file that is at source on the system folder now, or null when the map has none.
    private Dictionary<string, object> RetentionEntry(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string source
    )
    {
        Dictionary<string, object> entry;
        if (!records.TryGetValue(source, out entry))
            entry = null;
        RefuseMoveLeftForReview(entry);
        if (HasNewLocalFile(systemId, records, source))
            throw new InvalidDataException(RetentionNewLocalFileRefusal);
        return entry;
    }

    private Dictionary<string, object> ReworkUnacceptedFile(
        string systemId,
        string root,
        string file,
        bool waits,
        Func<string, bool> held
    )
    {
        const string bucket = "Unaccepted File Format",
            evidenceDate = "Not Applicable";
        string source = RetentionName(root, file);
        if (!waits)
        {
            string destination = UniqueDestination(
                OrganizationStorageLocation(root, file).Item1,
                WithReworkMarker(Path.GetFileName(file)),
                held
            );
            MoveRetentionAtOnce(root, "rework", file, destination, "unaccepted-file REWORK rename");
            return RetentionRow(source, RetentionName(root, destination), bucket, evidenceDate, false);
        }
        using (HeldEvidenceMap.Open(this))
        {
            var records = ReadLocalEvidenceMap(systemId);
            Dictionary<string, object> entry = RetentionEntry(systemId, records, source),
                answer = ObjectDictionary(json.DeserializeObject(QueueRework(systemId, records, entry, source, true)));
            return RetentionRow(source, MapField(answer, "reworked"), bucket, evidenceDate, true);
        }
    }

    private Dictionary<string, object> ArchiveRetentionFile(
        string systemId,
        string root,
        string file,
        bool permanentSaar,
        string bucket,
        string evidenceDate,
        bool waits,
        Func<string, bool> held
    )
    {
        string source = RetentionName(root, file),
            filename = Path.GetFileName(file),
            workspace = LocalWorkspaceRoot(systemId);
        Tuple<string, string> organization = OrganizationStorageLocation(root, file);
        string directory = permanentSaar
            ? Path.Combine(organization.Item1, SafePart(organization.Item2, 60) + " SAAR Archive")
            : Path.Combine(organization.Item1, SafePart(organization.Item2, 60) + " Archive", bucket);
        if (!waits)
        {
            Directory.CreateDirectory(directory);
            string destination = UniqueArchivePath(
                root,
                workspace,
                directory,
                Relative(root, directory),
                filename,
                held
            );
            MoveRetentionAtOnce(root, "retention-preflight", file, destination, "Archive preflight evidence");
            return RetentionRow(source, RetentionName(root, destination), bucket, evidenceDate, false);
        }
        using (HeldEvidenceMap.Open(this))
        {
            var records = ReadLocalEvidenceMap(systemId);
            Dictionary<string, object> entry = RetentionEntry(systemId, records, source);
            string archived = LocallyFreeArchivePath(
                systemId,
                records,
                root,
                directory,
                filename,
                ArchiveExtension(filename)
            );
            bool named,
                unreadable;
            ShareMoveStamp stamp = null;
            string expected = ArchiveExpectedSha256(workspace, entry, source, null, out named, out unreadable);
            bool legacy = !IsSha256(expected);
            if (legacy)
                expected = QueuedSourceSha256(systemId, source, archived, false, named, out stamp, true);
            archived = LocallyFreeArchivePath(
                systemId,
                records,
                root,
                directory,
                filename,
                ArchiveExtension(filename),
                name => IsRetentionNameTaken(systemId, name, expected, QueuedLength(stamp, expected))
            );
            archived = QueueHashedShareMove(
                systemId,
                source,
                archived,
                "archive",
                bucket,
                expected,
                false,
                stamp,
                null,
                RunHold(systemId, true, named || unreadable)
            );
            if (legacy && !(stamp != null && stamp.Staged))
                KeepLegacyHashLine(workspace, source, "archive");
            return RetentionRow(source, archived, bucket, evidenceDate, true);
        }
    }

    // Whether another file has the archive name on the system folder. A Commit with the review open would give the move
    // another name, and the review would keep this one. As at Commit (ClassifyShareMove), a file with the expected hash,
    // or with a PDF that has it, is this file: the copy of a stopped Commit, which Commit uses, or a duplicate.
    private bool IsRetentionNameTaken(string systemId, string name, string expected, long length)
    {
        if (!IsTakenOnSystemFolder(systemId, name, expected, length))
            return false;
        try
        {
            return !MatchesExpected(SafeRelativePath(Root(systemId), name), null, expected);
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    // Null when the PDF of the REWORK ZIP is there already: in the organization's folder of the local copy, under
    // any name, as the file of an entry in the evidence map (also after a Commit moved it) that is still at its place,
    // or beside the ZIP on the system folder.
    private Dictionary<string, object> ExtractRetentionZip(string systemId, string root, string file)
    {
        string source = RetentionName(root, file),
            localRoot = LocalEvidenceRoot(systemId),
            directory = LocalOrganizationFolder(localRoot, source);
        RecoverTransactions(localRoot);
        Directory.CreateDirectory(directory);
        string extracted = ExtractReworkCopy(
            localRoot,
            file,
            Path.GetFileName(file),
            directory,
            LocalNamesHeld(systemId, localRoot, null),
            (filename, pdfSha256) =>
            {
                string beside = Path.Combine(Path.GetDirectoryName(file), filename),
                    error;
                return Directory.EnumerateFiles(directory, "*.pdf").Any(path => SamePath(TryFileHash(path), pdfSha256))
                    || ReadLocalEvidenceMap(systemId)
                        .Values.Any(item =>
                            (
                                SamePath(MapField(item, "pdfSha256"), pdfSha256)
                                || SamePath(MapField(item, "sha256"), pdfSha256)
                            ) && HasFileOfEntry(systemId, item, source)
                        )
                    || (
                        File.Exists(beside)
                        && TryValidateEvidenceFile(beside, out error)
                        && SamePath(EvidencePdfSha256(beside), pdfSha256)
                    );
            }
        );
        return extracted == null
            ? null
            : RetentionRow(source, RetentionName(localRoot, extracted), "Rework Extraction", "Not Applicable", true);
    }

    // Whether the file of an evidence map entry is where the entry says: in the local copy while it waits for Commit,
    // else on the system folder, at its old name while a move waits. zip, the ZIP that is looked at, is not that file. A
    // committed file that is gone from the system folder is not there, whatever the local copy keeps of it.
    private bool HasFileOfEntry(string systemId, Dictionary<string, object> entry, string zip)
    {
        if (MapFlag(entry, "pending"))
        {
            string local = RecordedPathUnder(LocalWorkspaceRoot(systemId), MapField(entry, "localPath"));
            return local != null && File.Exists(local);
        }
        string place = MapField(entry, "shareSource") ?? MapField(entry, "destination");
        return !SamePath(place, zip) && HasFileAt(Root(systemId), place);
    }

    // moved: what the refusal calls the file.
    private void MoveRetentionAtOnce(string root, string operation, string source, string destination, string moved)
    {
        string sourceHash = Sha256Bytes(File.ReadAllBytes(source)),
            transaction = BeginTransaction(root, operation, source, destination, sourceHash, "");
        File.Move(source, destination);
        FailAfter("rework-retention-move");
        if (
            !MoveKeepsContents(root, source, destination)
            && !String.Equals(
                sourceHash,
                Sha256Bytes(File.ReadAllBytes(destination)),
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException("The " + moved + " failed its SHA-256 integrity check.");
        CompleteTransaction(transaction);
    }
}
