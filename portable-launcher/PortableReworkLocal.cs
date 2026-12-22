using System;
using System.Collections.Generic;
using System.IO;

// Rework of a committed Document (local-first PR 8f). Outside a Full Rescan run, Rework of a ZIP that only the system
// folder holds and that is committed (this computer's evidence map has it, or the working or last committed records
// name it; while the records cannot be read it counts as committed) changes nothing on the system folder: the PDF is
// extracted with the REWORK marker into the organization folder of the local copy, from the verified local copy of
// the ZIP, or, when that copy is missing or no longer matches, from one read of the ZIP on the system folder (never a
// write). The PDF is a local intake file, which the next daily Sync lists like any other; Commit publishes it only
// once a record names it. The ZIP stays where it is on the system folder and in the evidence map, and no move is
// queued: the page drops the artifact from the records, as before. PDFs on the system folder (no record names one) and
// ZIPs no record names are still reworked there at once until PR 9b, and everything in a Full Rescan run is until the
// run's own moves are queued (PR 9e). Files outside Organizations/ (older layouts) are reworked at once and stay that way.
internal sealed partial class PortableStorage
{
    private const string ReworkManagedRefusal = "Only active correction evidence can be marked REWORK.";

    // Null when the local copy holds the file or the route's own branch reworks it (see the header).
    private string ReworkCommittedLocally(string systemId, string relative)
    {
        string source = (relative ?? "").Replace('\\', '/'),
            root;
        try
        {
            if (ResolveLocalEvidencePath(systemId, source, out root) != null)
                return null;
        }
        catch (FileNotFoundException)
        {
            // A pending local file that is gone: the route's own branch reports it as before.
            return null;
        }
        if (
            !source.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase)
            || !source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        )
            return null;
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = CommittedMapEntry(records, source);
        // An old name (alias) of a committed entry is trusted only while the system folder has no file at that name:
        // another computer may have put a file there, and then that file is the one to rework (a read only).
        if (entry != null && !records.ContainsKey(source) && File.Exists(SafeRelativePath(Root(systemId), source)))
            entry = null;
        if (entry != null)
            source = MapField(entry, "destination");
        if (ContainsManagedStorageDirectory(source))
            throw new InvalidDataException(ReworkManagedRefusal);
        // A move left for review is answered in the Recovery Center first: Rework drops the file from the records.
        Dictionary<string, object> keyed;
        RefuseMoveLeftForReview(records.TryGetValue(source, out keyed) ? keyed : null);
        string workspace = LocalWorkspaceRoot(systemId);
        bool named,
            workingUnreadable,
            baseNamed;
        ArchiveExpectedSha256(workspace, entry, source, null, out named, out workingUnreadable);
        if (
            entry == null
            && !named
            && !workingUnreadable
            && !LastCommittedRecordsMayName(workspace, source, out baseNamed)
        )
            return null;
        string localRoot = LocalEvidenceRoot(systemId);
        RecoverTransactions(localRoot);
        string readRoot = Root(systemId),
            readPath = entry == null
                ? SafeRelativePath(readRoot, source)
                : CommittedEntryReadPath(systemId, entry, records, out readRoot);
        string directory = LocalOrganizationFolder(localRoot, source);
        Directory.CreateDirectory(directory);
        string extracted = ExtractReworkCopy(localRoot, readPath, Path.GetFileName(source), directory);
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "reworked", Relative(localRoot, extracted).Replace(Path.DirectorySeparatorChar, '/') },
                { "extracted", true },
                { "sourceRemoved", false },
                { "sourcePreserved", true },
            }
        );
    }

    // The ZIP (the verified local copy, or one read of the system folder, never a write) is copied into the local
    // copy's System folder under filename, the Document's current name (the entry's destination, else the path asked
    // for), and the PDF is extracted from that copy, so the REWORK PDF is named as the system folder names the
    // Document, even when the local copy kept an older name. The copy is removed once the extraction finished; after a failure it
    // stays, so the extraction's storage transaction can still be completed, and the next Rework of a committed file
    // (every one comes through here) removes it after recovering transactions.
    private string ExtractReworkCopy(string localRoot, string zip, string filename, string directory)
    {
        string scratch = SupportDirectoryPath(localRoot, "Rework Sources");
        if (Directory.Exists(scratch))
            try
            {
                Directory.Delete(scratch, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        string folder = Path.Combine(scratch, Guid.NewGuid().ToString("N")),
            copy = Path.Combine(folder, filename);
        RequireExtractedPdfFits(localRoot, copy, 0);
        Directory.CreateDirectory(folder);
        byte[] bytes;
        try
        {
            bytes = ReadAllBytesWithRetry(zip, EvidenceLimit);
        }
        catch (FileNotFoundException)
        {
            throw new FileNotFoundException("The selected correction evidence no longer exists.");
        }
        File.WriteAllBytes(copy, bytes);
        string extracted = ExtractEvidenceZip(localRoot, copy, directory, "rework-extract", "Rework", ReworkMarker);
        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return extracted;
    }
}

internal sealed partial class TrackerContext
{
    // POST rework: fullRescan=1 says a Full Rescan run is open, which still reworks a system-folder file at once.
    private string ReworkEvidenceRoute(string systemId, string target)
    {
        return storage.MoveEvidenceToRework(
            systemId,
            QueryValue(target, "path"),
            String.Equals(OptionalQueryValue(target, "fullRescan"), "1", StringComparison.Ordinal)
        );
    }
}
