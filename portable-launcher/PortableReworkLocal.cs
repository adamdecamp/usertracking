using System;
using System.Collections.Generic;
using System.IO;

// Rework of a ZIP on the system folder in the local copy only (local-first PR 8f; ZIPs no record names since PR 9b).
// Outside a Full Rescan run it changes nothing on the system folder: the PDF is extracted with the REWORK marker into
// the organization folder of the local copy, from the verified local copy of the ZIP, or, when there is none or it no
// longer matches, from one read of the ZIP on the system folder (never a write). The PDF is a local intake file, which
// the next daily Sync lists like any other; Commit publishes it only once a record names it. The ZIP stays where it is
// on the system folder and in the evidence map, or goes where its waiting move takes it, and no new move is queued: the
// page drops the artifact from the records, as before. Which files come here is in PortableShareMovesRework.cs.
internal sealed partial class PortableStorage
{
    private const string ReworkManagedRefusal = "Only active correction evidence can be marked REWORK.";

    // source: the Document's current name; entry: its entry in the evidence map, or null when the map has none.
    private string ReworkZipLocally(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string source
    )
    {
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
    // stays, so the extraction's storage transaction can still be completed, and the next Rework of a ZIP on the
    // system folder (every one outside a Full Rescan run comes through here) removes it after recovering transactions.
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
