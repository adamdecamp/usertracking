using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Rework of a ZIP on the system folder in the local copy only (local-first PR 8f; ZIPs no record names since PR 9b, in a
// Full Rescan run too since PR 9e). It changes nothing on the system folder: the PDF is extracted with the REWORK
// marker into the organization folder of the local copy, from the verified local copy of the ZIP, or, when there is
// none or it no longer matches, from one read of the ZIP on the system folder (never a write). The PDF is a local
// intake file, which the next daily Sync lists like any other; Commit publishes it only once a record names it. The ZIP
// stays where it is on the system folder and in the evidence map, or goes where its waiting move takes it, and no new
// move is queued: the page drops the artifact from the records, as before. Which files come here is in
// PortableShareMovesRework.cs.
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
        // The page drops the record next, and the next Commit needs it to finish a local ZIP that still waits.
        RefuseMoveOfWaitingLocalZip(
            systemId,
            records,
            source,
            entry == null ? null : MapField(entry, "publishedSha256")
        );
        string localRoot = LocalEvidenceRoot(systemId);
        RecoverTransactions(localRoot);
        string readRoot = Root(systemId),
            readPath = entry == null
                ? SafeRelativePath(readRoot, source)
                : CommittedEntryReadPath(systemId, entry, records, out readRoot);
        string directory = LocalOrganizationFolder(localRoot, source);
        Directory.CreateDirectory(directory);
        string extracted = ExtractReworkCopy(
            localRoot,
            readPath,
            Path.GetFileName(source),
            directory,
            LocalNamesHeld(systemId, localRoot, null)
        );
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
    // system folder removes it after recovering transactions. already: asked with the name the PDF would get and its hash;
    // when it is true nothing is extracted, and the answer is null.
    private string ExtractReworkCopy(
        string localRoot,
        string zip,
        string filename,
        string directory,
        Func<string, bool> held,
        Func<string, string, bool> already = null
    )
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
        string invalid;
        string extracted =
            already != null
            && TryValidateEvidenceFile(copy, out invalid)
            && already(ExtractedPdfName(copy, ReworkMarker), EvidencePdfSha256(copy))
                ? null
                : ExtractEvidenceZip(localRoot, copy, directory, "rework-extract", "Rework", ReworkMarker, 0, held);
        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return extracted;
    }

    // The names that Rework gives no file of the local copy, beside those a local file has: the names the ledger holds
    // (the new, the old and every earlier name of a waiting move; both names of a move left for review, which Try Again
    // queues again; an old copy), and those of the evidence map and the working records where the local copy has no
    // file. A PDF's REWORK name has no file anywhere until Commit, and a local file with such a name would hide the
    // other Document from every route (HasNewLocalFile). source: the file that is renamed, whose own name is
    // free for it, or null. The answer takes full paths. On the system folder, where a file the ledger cannot
    // hold is still reworked at once, only the ledger's names are asked for (LedgerNamesHeld).
    private Func<string, bool> LocalNamesHeld(string systemId, string root, string source)
    {
        if (!IsLocalWorkspaceRoot(systemId, root))
            return LedgerNamesHeld(systemId, root);
        var records = ReadLocalEvidenceMap(systemId);
        HashSet<string> occupied = LocallyOccupiedPaths(systemId, records);
        string own = source == null ? null : LocalPublicEvidencePath(systemId, source);
        return path =>
        {
            string name = Relative(root, path).Replace(Path.DirectorySeparatorChar, '/');
            return !SamePath(name, own)
                && (
                    IsLedgerOccupied(records, name)
                    || records.Values.Any(item =>
                        (HasPendingShareMove(item) && HasAlias(item, name))
                        || (
                            item.ContainsKey("shareMoveReview")
                            && SamePath(MapField(ObjectDictionary(item["shareMoveReview"]), "intended"), name)
                        )
                    )
                    || (!File.Exists(path) && occupied.Contains(name))
                );
        };
    }

    // For a record of a local PDF at lookup that is not there: the ZIP beside it, which a Commit made before it stopped,
    // when no record or entry had it yet. The record's hash decides; one without a hash gets no ZIP here
    // (LocalFileOfRecordWithoutHash). Not when the record can name a loose PDF on the system folder: for a name that the
    // ledger does not hold and that has no REWORK marker, mayTake says.
    private static string ZipOfRecordedPdf(
        Dictionary<string, Dictionary<string, object>> records,
        string root,
        string lookup,
        string expected,
        Func<bool> mayTake = null
    )
    {
        string zip = !IsSha256(expected)
            ? null
            : RecordedPlaces(lookup)
                .Where(place => !IsPdfPath(place))
                .Select(place => RecordedPathUnder(root, place))
                .FirstOrDefault(path =>
                    path != null && File.Exists(path) && LocalPublicationCandidateMatches(path, expected)
                );
        return
            zip != null
            && (
                IsLedgerOccupied(records, lookup)
                || IsOrganizationReworkEvidencePath(lookup)
                || (mayTake != null && mayTake())
            )
            ? zip
            : null;
    }

    // A request that is sent again after its Commit published a local PDF recorded under its REWORK name: that Commit
    // put its ZIP in a document-type folder of the organization. That ZIP, by the record's hash, else null.
    private static List<PublicationEvidence> PublishedRework(
        Dictionary<string, List<PublicationEvidence>> byPath,
        Dictionary<string, object> artifact,
        string path
    )
    {
        string expected = MapField(artifact, "sha256");
        if (!IsSha256(expected) || !IsLocalReworkPdf(path))
            return null;
        List<PublicationEvidence> found = byPath
            .Where(pair => IsReworkZipOf(pair.Key, path))
            .SelectMany(pair => pair.Value)
            .Where(item => SamePath(item.PdfSha256, expected))
            .ToList();
        return found.Count > 0 ? found : null;
    }

    private static bool IsLocalReworkPdf(string path)
    {
        return path.Split('/').Length == 3
            && path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            && IsOrganizationReworkEvidencePath(path);
    }

    // zip: a path in a document-type folder of the organization, with the name that Commit gives the ZIP of path.
    private static bool IsReworkZipOf(string zip, string path)
    {
        string[] parts = path.Split('/'),
            stored = zip.Split('/');
        return stored.Length == 4
            && SamePath(stored[0] + "/" + stored[1], parts[0] + "/" + parts[1])
            && SamePath(stored[3], parts[2] + ".zip")
            && !ContainsManagedStorageDirectory(zip);
    }

    // Where ExtractEvidenceZip puts the PDF: filename, or filename with _1, _2 and so on. A file there with the same
    // PDF is used again (extracted). Without held only filename itself is used again. With held (LocalNamesHeld) every
    // name it holds is passed over, and a numbered file with the same PDF is used again before a free name is taken,
    // so Rework of one ZIP asked twice makes one PDF, also when a Commit has given a lower name free in between.
    private static string ExtractedPdfPath(
        string directory,
        string filename,
        string pdfSha256,
        Func<string, bool> held,
        out bool extracted
    )
    {
        string stem = Path.GetFileNameWithoutExtension(filename),
            extension = Path.GetExtension(filename),
            error;
        Func<int, string> named = index =>
            Path.Combine(
                directory,
                index == 0 ? filename : stem + "_" + index.ToString(CultureInfo.InvariantCulture) + extension
            );
        Func<string, bool> taken = path => held != null && held(path);
        foreach (int index in held == null ? new[] { 0 } : UsedNumbers(directory, stem, extension))
        {
            string path = named(index);
            if (
                File.Exists(path)
                && !taken(path)
                && TryValidateEvidenceFile(path, out error)
                && SamePath(pdfSha256, EvidencePdfSha256(path))
            )
            {
                extracted = true;
                return path;
            }
        }
        extracted = false;
        int free = 0;
        while (File.Exists(named(free)) || taken(named(free)))
            free++;
        return named(free);
    }

    // The numbers of the files in directory that are named stem (0), stem_1, stem_2 and so on, lowest first.
    private static int[] UsedNumbers(string directory, string stem, string extension)
    {
        var numbered = new Regex(
            "^" + Regex.Escape(stem) + "(?:_([1-9][0-9]{0,8}))?" + Regex.Escape(extension) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
        );
        return Directory
            .EnumerateFiles(directory)
            .Select(file => numbered.Match(Path.GetFileName(file)))
            .Where(match => match.Success)
            .Select(match =>
                match.Groups[1].Success ? Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0
            )
            .OrderBy(number => number)
            .ToArray();
    }
}

internal sealed partial class TrackerContext
{
    // POST rework: fullRescan=1 says a Full Rescan run asks (PortableShareMovesRun.cs).
    private string ReworkEvidenceRoute(string systemId, string target)
    {
        return storage.MoveEvidenceToRework(
            systemId,
            QueryValue(target, "path"),
            String.Equals(OptionalQueryValue(target, "fullRescan"), "1", StringComparison.Ordinal)
        );
    }
}
