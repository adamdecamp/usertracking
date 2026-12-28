using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// The name of a local file's ZIP when the move ledger holds the one it would have. Commit stores a PDF as its ZIP, so a
// new PDF can be filed beside a ZIP of that name whose move waits, such as the corrected copy of a ZIP that was marked
// REWORK: the PDF's own name is free, and only its ZIP's is not. A record can also give a new local ZIP the name itself.
// The ZIP then waits for Commit under the name with _CONFLICT_ and the hash of its PDF, as a name taken on the system
// folder gives (PreparePublicationDestination), and its record follows it. Nothing is kept about it but the entry in the
// evidence map, which has the name asked for as an alias. So a Commit sent again finds the ZIP by that entry, and once
// the entry is a committed one, by the name that the hash gives (FollowStoredFiles).
internal sealed partial class PortableStorage
{
    private static readonly int[] ZipNameHashLengths = { 8, 16, 32, 64 };

    // A record's own path, or the one in its document-type folder when it has none that Commit can use.
    private static string CommitEvidencePath(Dictionary<string, object> artifact, string organization)
    {
        string path = (MapField(artifact, "path") ?? "").Replace('\\', '/');
        if (
            !String.IsNullOrWhiteSpace(path)
            && !IsOrganizationIncomingEvidencePath(path)
            && !IsOrganizationReworkEvidencePath(path)
            && !path.Split('/').Any(IsCompleteStorageDirectory)
            && !path.Split('/').Any(IsNewSaarsDirectory)
            && path.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase)
        )
            return path;
        return Path.Combine(
                "Organizations",
                organization,
                OrganizationArtifactStorageFolder(
                    ArtifactStorageFolder(Convert.ToString(artifact["kind"], CultureInfo.InvariantCulture)),
                    organization
                ),
                Convert.ToString(artifact["filename"], CultureInfo.InvariantCulture)
            )
            .Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string ZipPathOf(string path)
    {
        return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? path : path + ".zip";
    }

    // True when file is the local file at relative, or the ZIP that Commit made of it.
    private static bool IsFileOf(string root, string relative, string file)
    {
        return SamePath(RecordedPathUnder(root, relative), file)
            || SamePath(RecordedPathUnder(root, relative + ".zip"), file);
    }

    // Where Commit puts zip, the ZIP of a record's file (CommitEvidencePath): the folder of the record's kind, unless it
    // is archived (CanonicalPublicationRelative). A record of an unknown kind has no such folder.
    private static string CommitZipPlace(Dictionary<string, object> artifact, string organization, string zip)
    {
        string[] parts = zip.Split('/');
        if (IsArchiveEvidencePath(zip) || parts.Length < 3 || !SamePath(parts[1], organization))
            return zip;
        try
        {
            string folder = OrganizationArtifactStorageFolder(
                ArtifactStorageFolder(MapField(artifact, "kind")),
                organization
            );
            return "Organizations/" + organization + "/" + folder + "/" + parts[parts.Length - 1];
        }
        catch (InvalidDataException)
        {
            return zip;
        }
    }

    // Where Commit puts source, a ZIP that waits as relative. One in the organization folder itself is found by the
    // name its record gives (CanonicalPublicationRelative). When another file has that name on the system folder,
    // Commit gives the ZIP a _CONFLICT_ name (PreparePublicationDestination), and the records have it before the ZIP
    // leaves the local copy. If that Commit stops, the ZIP still waits under its first name, which no record of it
    // gives any more once the system was opened: it then goes to the _CONFLICT_ name of its own record. Other Documents
    // of the organization can hold the same PDF under such a name (NamesConflictOf), so a record with the _CONFLICT_
    // name made of this ZIP's name comes first, then one with the ZIP's hash, then one whose file is not on the system
    // folder yet. Records that are still alike all have their file there, with this PDF, or the ZIP has no place. A
    // record with neither that name nor that hash, whose file is not there yet, is another waiting ZIP's: it is not used.
    private static string CommitPlaceOfWaitingZip(
        Dictionary<string, object> database,
        string relative,
        string source,
        string sharedRoot,
        PublicationHashCache hashCache
    )
    {
        string[] parts = relative.Split('/');
        bool free = HasFreeZipName(relative);
        string name = Path.GetFileName(free ? relative : source);
        if (parts.Length == 3 && !free && !ArtifactsAt(database, relative).Any())
        {
            Func<Dictionary<string, object>, string> place = artifact =>
                MapField(artifact, "path").Replace('\\', '/');
            IGrouping<int, string> best = ObjectArray(database["users"])
                .Select(ObjectDictionary)
                .Where(user => SamePath(MapField(user, "organization"), parts[1]))
                .SelectMany(user => ObjectArray(user["artifacts"]).Select(ObjectDictionary))
                .Where(artifact => NamesConflictOf(artifact, parts[1], source, hashCache))
                .GroupBy(
                    artifact =>
                        (IsConflictNameOf(Path.GetFileName(place(artifact)), name) ? 0 : 4)
                        + (SamePath(MapField(artifact, "sha256"), hashCache.Container(source)) ? 0 : 2)
                        + (File.Exists(RecordedPathUnder(sharedRoot, place(artifact))) ? 1 : 0),
                    place
                )
                .Where(group => group.Key != 6)
                .OrderBy(group => group.Key)
                .FirstOrDefault();
            if (best != null && (best.Key % 2 == 1 || best.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1))
                return best.First();
        }
        return CanonicalPublicationRelative(database, relative, name);
    }

    // True when candidate is the _CONFLICT_ name that Commit makes of name, or that name shortened (ShortenFilename).
    private static bool IsConflictNameOf(string candidate, string name)
    {
        string extension = ArchiveExtension(name),
            stem = candidate.Substring(0, candidate.Length - ArchiveExtension(candidate).Length),
            whole = name.Substring(0, name.Length - extension.Length) + ConflictSuffix.Match(stem).Value + extension;
        return SamePath(candidate, whole) || SamePath(candidate, ShortenFilename(whole, extension, candidate.Length));
    }

    // True when the record has a _CONFLICT_ name in a document-type folder of the organization, and is that of the ZIP
    // at source: it gives the ZIP's hash, or that of its PDF, or its name ends with the first digits of the PDF's hash.
    // The last is for a file that was on the system folder already: the record has the hash of that ZIP of the same
    // PDF.
    private static bool NamesConflictOf(
        Dictionary<string, object> artifact,
        string organization,
        string source,
        PublicationHashCache hashCache
    )
    {
        string path = (MapField(artifact, "path") ?? "").Replace('\\', '/'),
            expected = MapField(artifact, "sha256");
        string[] parts = path.Split('/');
        if (
            parts.Length != 4
            || !SamePath(parts[0], "Organizations")
            || !SamePath(parts[1], organization)
            || !IsArtifactStorageDirectory(parts[2])
            || !HasFreeZipName(path)
        )
            return false;
        string[] suffix = ConflictSuffix
            .Match(parts[3].Substring(0, parts[3].Length - ArchiveExtension(path).Length))
            .Value.Split('_');
        string pdf = hashCache.Pdf(source);
        return SamePath(expected, hashCache.Container(source))
            || SamePath(expected, pdf)
            || pdf.StartsWith(suffix[2], StringComparison.OrdinalIgnoreCase);
    }

    // Every name IsLedgerOccupied is true for.
    private static HashSet<string> LedgerNames(Dictionary<string, Dictionary<string, object>> records)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> item in records.Values.Where(HasShareLedgerFields))
        {
            names.Add(MapField(item, "destination"));
            if (HasPendingShareMove(item))
                names.Add(MapField(item, "shareSource"));
            names.UnionWith(OldCopySources(item));
        }
        return names;
    }

    private static bool HasFreeZipName(string relative)
    {
        string extension = ArchiveExtension(relative);
        return extension.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            && ConflictSuffix.IsMatch(relative.Substring(0, relative.Length - extension.Length));
    }

    // The ZIPs that wait for Commit under such a name.
    private static Dictionary<string, object>[] WaitingFreeNamedZips(
        Dictionary<string, Dictionary<string, object>> records
    )
    {
        return records
            .Values.Where(item => MapFlag(item, "pending") && HasFreeZipName(MapField(item, "destination")))
            .ToArray();
    }

    // The name that the ZIP asked for as wanted has already, from a Commit that stopped or an answer the page did not
    // get, else null. asked: the name its file had then. expected: the hash of the file or its PDF; when there is none,
    // the name decides.
    private static string WaitingZipName(
        Dictionary<string, object>[] waiting,
        string root,
        string wanted,
        string asked,
        string expected
    )
    {
        return waiting
            .Where(item =>
                HasAlias(item, asked)
                && SamePath(FolderOf(MapField(item, "destination")), FolderOf(wanted))
                && (
                    !IsSha256(expected)
                    || LocalPublicationCandidateMatches(RecordedPathUnder(root, MapField(item, "localPath")), expected)
                )
            )
            .Select(item => MapField(item, "destination"))
            .FirstOrDefault();
    }

    // A free name beside wanted. Free in the evidence map, the ledger and the working records; when the system folder has
    // another file there, PreparePublicationDestination takes a longer hash.
    private string FreeZipName(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string wanted,
        string pdfSha256
    )
    {
        HashSet<string> occupied = LocallyOccupiedPaths(systemId, records);
        string name = ZipNameHashLengths
            .Select(length => ZipNameWithHash(systemId, wanted, pdfSha256, length))
            .FirstOrDefault(item => !occupied.Contains(item));
        if (name == null)
            throw new InvalidDataException("Another file already has the name of " + Path.GetFileName(wanted) + ".");
        return name;
    }

    // The name for the ZIP of file, a local PDF or ZIP that no record is at hand for: wanted, unless the ledger holds it.
    // A ZIP that has a free name already keeps it.
    private string LocalZipName(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string wanted,
        string asked,
        string file
    )
    {
        Dictionary<string, object>[] waiting = WaitingFreeNamedZips(records);
        if (!File.Exists(file) || (waiting.Length == 0 && !IsLedgerOccupied(records, wanted)))
            return wanted;
        string pdf = EvidencePdfSha256(file);
        return WaitingZipName(waiting, LocalWorkspaceRoot(systemId), wanted, asked, pdf)
            ?? (IsLedgerOccupied(records, wanted) ? FreeZipName(systemId, records, wanted, pdf) : wanted);
    }

    // As PreparePublicationDestination makes it, short enough for both sides.
    private string ZipNameWithHash(string systemId, string wanted, string pdfSha256, int length)
    {
        string folder = FolderOf(wanted),
            extension = ArchiveExtension(wanted),
            filename = wanted.Substring(folder.Length),
            stem = ConflictSuffix.Replace(filename.Substring(0, filename.Length - extension.Length), "");
        return folder
            + ConflictFilename(
                Path.Combine(Root(systemId), folder.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar)),
                LocalWorkspaceRoot(systemId),
                wanted,
                stem + "_CONFLICT_" + pdfSha256.Substring(0, length).ToUpperInvariant() + extension,
                extension,
                new PublicationEvidence { PdfSha256 = pdfSha256 },
                new PublicationHashCache()
            );
    }

    // True when the record at name, which the ledger holds, is that of the Document the entry is about, by its hash or
    // with none. A local file that matches it is another copy of that Document, or cannot be told from it, so the record
    // stays with the Document and the file stays in the local copy.
    private bool IsRecordOfLedgerEntry(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> artifact,
        string name
    )
    {
        string committedHash;
        Dictionary<string, object> committed;
        TryReadLocalWorkspaceBaseDatabase(LocalWorkspaceRoot(systemId), out committed, out committedHash);
        return records
            .Values.Where(item =>
                HasShareLedgerFields(item)
                && (
                    SamePath(MapField(item, "destination"), name)
                    || SamePath(MapField(item, "shareSource"), name)
                    || OldCopySources(item).Any(source => SamePath(source, name))
                )
            )
            .Any(item =>
                OwnArtifact(
                    artifact,
                    ShareMoveIdentity(item, committed, MapField(item, "shareSource") ?? MapField(item, "destination"))
                )
            );
    }

    // Before Commit looks at its file moves, for a request that is sent again after its Commit finished the new files it
    // had: points the records that still give a file's name of then at the ZIP that Commit stored of it. The file may have
    // the bytes of the one whose move has or had that name, such as a PDF marked REWORK that is put back as it was, and the
    // record would be taken for that one's. A ZIP that another record names stays with that record, and one that is not
    // on the system folder any more is not followed while a file is at the recorded path (IsGoneFrom).
    private void FollowStoredFiles(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        Dictionary<string, object>[] freeNamed = CommittedFreeNamedZips(records);
        foreach (Dictionary<string, object> user in ObjectArray(database["users"]).Select(ObjectDictionary))
        foreach (Dictionary<string, object> artifact in ObjectArray(user["artifacts"]).Select(ObjectDictionary))
        {
            string path = (MapField(artifact, "path") ?? "").Replace('\\', '/'),
                expected = MapField(artifact, "sha256");
            if (!IsSha256(expected))
                continue;
            Dictionary<string, object> stored =
                StoredUnderFreeName(systemId, freeNamed, artifact, user)
                ?? StoredZipOf(records, path, new[] { expected });
            if (
                stored == null
                || ArtifactsAt(database, MapField(stored, "destination")).Any()
                || IsGoneFrom(Root(systemId), MapField(stored, "destination"), path)
            )
                continue;
            string filename = Path.GetFileName(MapField(stored, "destination"));
            renamed[MapField(artifact, "filename")] = filename;
            artifact["path"] = MapField(stored, "destination");
            artifact["filename"] = filename;
            artifact["sha256"] = MapField(stored, "publishedSha256");
        }
    }

    // The committed entries of the ZIPs that were given a free name.
    private static Dictionary<string, object>[] CommittedFreeNamedZips(
        Dictionary<string, Dictionary<string, object>> records
    )
    {
        return records
            .Values.Where(item =>
                item.ContainsKey("publishedSha256") && HasFreeZipName(MapField(item, "publicationSourceDestination"))
            )
            .ToArray();
    }

    // True when the ZIP of stored, a committed entry, was given its free name because wanted was held (FreeZipName).
    private bool IsFreeNameOf(string systemId, Dictionary<string, object> stored, string wanted)
    {
        string pdf = MapField(stored, "pdfSha256");
        return IsSha256(pdf)
            && ZipNameHashLengths.Any(length =>
                SamePath(
                    ZipNameWithHash(systemId, wanted, pdf, length),
                    MapField(stored, "publicationSourceDestination")
                )
            );
    }

    // The committed entry of the ZIP that a Commit stored of the local PDF recorded at path: beside it, or, for one with
    // the REWORK marker, in a document-type folder. The ZIP's PDF has one of hashes. Null when there is none.
    private static Dictionary<string, object> StoredZipOf(
        Dictionary<string, Dictionary<string, object>> records,
        string path,
        ICollection<string> hashes
    )
    {
        Dictionary<string, object> beside;
        if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            return null;
        Func<Dictionary<string, object>, bool> holds = item =>
            item.ContainsKey("publishedSha256")
            && hashes.Contains(MapField(item, "pdfSha256"), StringComparer.OrdinalIgnoreCase);
        return records.TryGetValue(path + ".zip", out beside) && holds(beside) ? beside
            : IsLocalReworkPdf(path)
                ? records.Values.FirstOrDefault(item =>
                    IsReworkZipOf(MapField(item, "destination"), path) && holds(item)
                )
            : null;
    }

    // The committed entry of the ZIP that a Commit stored under a free name for the record's file, by the record's hash.
    // Null when there is none, or when the system folder has the recorded file at the record's own path. freeNamed:
    // CommittedFreeNamedZips.
    private Dictionary<string, object> StoredUnderFreeName(
        string systemId,
        Dictionary<string, object>[] freeNamed,
        Dictionary<string, object> artifact,
        Dictionary<string, object> user
    )
    {
        string expected = MapField(artifact, "sha256");
        Dictionary<string, object>[] stored = freeNamed
            .Where(item =>
                new[] { "sha256", "publishedSha256", "pdfSha256" }.Any(field =>
                    SamePath(MapField(item, field), expected)
                )
            )
            .ToArray();
        if (stored.Length == 0)
            return null;
        string organization = ValidOrganizationName(MapField(user, "organization")),
            recorded = CommitEvidencePath(artifact, organization),
            wanted = CommitZipPlace(artifact, organization, ZipPathOf(recorded)),
            root = Root(systemId);
        Dictionary<string, object> found = stored.FirstOrDefault(item => IsFreeNameOf(systemId, item, wanted));
        string path = found == null ? null : RecordedPathUnder(root, recorded);
        return path != null && ShareFileExists(root, path) && MatchesExpected(path, ShareHash(path), expected)
            ? null
            : found;
    }
}
