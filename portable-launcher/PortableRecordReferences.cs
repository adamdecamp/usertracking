using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Commit's reference step: which stored file each Document record means, before the records are written. The files are
// those this Commit stores (staged) and those the local evidence map has a receipt for. A record's name finds them; its
// hash decides. P.pdf and P.pdf.zip count as one name, because Commit stores a PDF as its ZIP.
//
// A record that gives no hash cannot be told apart, so it follows a file only where no other record or file can be meant:
// - a file of this Commit that kept its name, when no other record has that name or claims the file by its hash;
// - a receipt whose file is at the record's own name now. The name the file had first is not enough: it may have got a
//   _CONFLICT_ name because another file is there, or have been moved since. The record gets the receipt's hash only
//   while the file has the size and time of the receipt;
// - never the ZIP while the system folder has a loose PDF at the record's own path.
// Else the record stays as it is. In a Commit that is sent again, such a record becomes what the first one wrote
// (FollowWrittenRecords, PortableWrittenRecords.cs).
//
// A record with a hash follows a receipt also by the name the file had first, unless
// - the file is gone from the place in the receipt and the system folder has one at the record's own path (IsGoneFrom):
//   another operator, or a Full Rescan run of an older release, gave the file its name back;
// - the system folder has the recorded file at the record's own path and it is not the old copy of a move
//   (HasRecordedFile): another operator put it there again, and recorded it, after this computer had moved the file.
//
// A record with a hash whose name is that of a new local ZIP with other content stops the Commit, unless another record
// claims the ZIP by its hash, or the record's own file is still on the system folder. The ZIP then stays in the local
// copy, and the record keeps its version with the warning for a changed file.
//
// A local file that Commit prepared for a record has given it the file's hash before this step
// (PrepareLocalPublicationEvidence). For a record with no hash that is only the record's own new file
// (PortableRecordLocalFiles.cs).
internal sealed partial class PortableStorage
{
    private sealed class RecordReference
    {
        public Dictionary<string, object> Artifact;
        public string UserId;
        public string Organization;
        public string Filename;
        public string Path;
        public string Expected;

        // The number of records of the same kind that the user has before this one (WrittenRecord).
        public int Position;

        // The files under the record's name, receipts first; null when there is none.
        public List<PublicationEvidence> Found;

        // The file the record is pointed at, and the hash it gets (null: it keeps none).
        public PublicationEvidence Match;
        public string Sha256;
    }

    private void ReconcilePublicationReferences(
        string systemId,
        string sharedRoot,
        Dictionary<string, object> database,
        Dictionary<string, Dictionary<string, object>> localEvidence,
        List<PublicationEvidence> staged,
        ShareMovePlan plan,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
        localEvidence = WithoutLeftMoves(plan, localEvidence, false);
        List<RecordReference> records = RecordReferences(
            database,
            EvidenceByPath(CommittedReceipts(localEvidence).Concat(staged))
        );
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repeated = new HashSet<string>(
            records.Select(record => WithoutZip(record.Path)).Where(name => !names.Add(name)),
            StringComparer.OrdinalIgnoreCase
        );
        // Every decision is made before a record changes, so the order of the records does not matter.
        RecordReference[] named = records.Where(record => record.Found != null).ToArray();
        var claimed = new HashSet<PublicationEvidence>(
            named.SelectMany(record => record.Found.Where(item => GivesHashOf(record, item)))
        );
        foreach (RecordReference record in named)
            if (IsSha256(record.Expected))
            {
                record.Match = record.Found.LastOrDefault(item =>
                    GivesHashOf(record, item)
                    && !(
                        item.Source == null
                        && (
                            IsGoneFrom(sharedRoot, item.Relative, record.Path)
                            || HasRecordedFile(sharedRoot, record, item, localEvidence, hashCache)
                        )
                    )
                );
                record.Sha256 = record.Match == null ? null : record.Match.Sha256;
            }
            else
            {
                record.Match = FileOfRecordWithoutHash(sharedRoot, record, claimed, names, repeated);
                if (
                    record.Match != null
                    && (record.Match.Receipt == null || HasReceiptSizeAndTime(sharedRoot, record.Match))
                )
                    record.Sha256 = record.Match.Sha256;
            }
        foreach (RecordReference record in named.Where(item => item.Match == null && IsSha256(item.Expected)))
        {
            ForgetClaimedFile(record, claimed, skips);
            PublicationEvidence[] changed = record
                .Found.Where(item => item.Source != null && !claimed.Contains(item))
                .ToArray();
            if (changed.Length == 0)
                continue;
            if (!KeepsOwnFile(sharedRoot, record, changed, plan.Published, hashCache))
                throw new InvalidDataException("A recorded local ZIP changed before Commit: " + record.Filename);
            foreach (PublicationEvidence item in changed)
            {
                staged.Remove(item);
                SkipChangedRecordedEvidence(
                    ValidOrganizationName(record.Organization),
                    record.Filename,
                    new LocalPublicationSource(),
                    item.Source,
                    skips
                );
            }
        }
        foreach (RecordReference record in named.Where(item => item.Match != null))
        {
            string resolvedName = Path.GetFileName(record.Match.Relative);
            record.Artifact["filename"] = resolvedName;
            record.Artifact["path"] = record.Match.Relative;
            if (record.Sha256 != null)
                record.Artifact["sha256"] = record.Sha256;
            if (!String.Equals(record.Filename, resolvedName, StringComparison.Ordinal))
                renamed[record.Filename] = resolvedName;
        }
        FollowWrittenRecords(
            systemId,
            records.Where(record => !IsSha256(record.Expected)),
            CommittedFreeNamedZips(localEvidence),
            plan,
            plan.Published ?? LastCommittedRecords(LocalWorkspaceRoot(systemId)),
            database,
            renamed
        );
    }

    // Commit found the waiting file of another record when it prepared this one's, and warned that it differs. The file is
    // stored for the record that claims it, so nothing was left out.
    private static void ForgetClaimedFile(
        RecordReference record,
        HashSet<PublicationEvidence> claimed,
        ChangedEvidenceSkips skips
    )
    {
        string warning = ChangedRecordedEvidenceWarning(ValidOrganizationName(record.Organization), record.Filename);
        int index = skips.Warnings.IndexOf(warning);
        if (index < 0)
            return;
        var stored = new HashSet<string>(
            claimed.Where(item => item.Source != null).Select(item => Path.GetFullPath(item.Source)),
            StringComparer.OrdinalIgnoreCase
        );
        if (!skips.Files[warning].IsSubsetOf(stored))
            return;
        skips.Warnings.RemoveAt(index);
        skips.AuditLines.RemoveAt(index);
        skips.Files.Remove(warning);
    }

    private static IEnumerable<PublicationEvidence> CommittedReceipts(
        Dictionary<string, Dictionary<string, object>> localEvidence
    )
    {
        return localEvidence
            .Values.Where(item =>
                !MapFlag(item, "pending") && item.ContainsKey("publishedSha256") && !IsMoveOnlyEntry(item)
            )
            .Select(item => new PublicationEvidence
            {
                OriginalRelative = MapField(item, "publicationSourceDestination") ?? MapField(item, "destination"),
                Relative = MapField(item, "destination"),
                SourceSha256 = MapField(item, "sha256"),
                Sha256 = MapField(item, "publishedSha256"),
                PdfSha256 = MapField(item, "pdfSha256"),
                Receipt = item,
            });
    }

    // Each file under the name it had first and the one it has now.
    private static Dictionary<string, List<PublicationEvidence>> EvidenceByPath(
        IEnumerable<PublicationEvidence> evidence
    )
    {
        var byPath = new Dictionary<string, List<PublicationEvidence>>(StringComparer.OrdinalIgnoreCase);
        foreach (PublicationEvidence item in evidence)
        foreach (
            string key in new[] { item.OriginalRelative, item.Relative }.Distinct(StringComparer.OrdinalIgnoreCase)
        )
        {
            List<PublicationEvidence> items;
            if (!byPath.TryGetValue(key, out items))
                byPath[key] = items = new List<PublicationEvidence>();
            items.Add(item);
        }
        return byPath;
    }

    // The record's path, or the one in its document-type folder when it has none.
    private static string ReferencePath(Dictionary<string, object> artifact, string organization)
    {
        string path = (MapField(artifact, "path") ?? "").Replace('\\', '/');
        if (!String.IsNullOrWhiteSpace(path))
            return path;
        return Path.Combine(
                "Organizations",
                ValidOrganizationName(organization),
                OrganizationArtifactStorageFolder(ArtifactStorageFolder(MapField(artifact, "kind")), organization),
                MapField(artifact, "filename")
            )
            .Replace(Path.DirectorySeparatorChar, '/');
    }

    private static List<RecordReference> RecordReferences(
        Dictionary<string, object> database,
        Dictionary<string, List<PublicationEvidence>> byPath
    )
    {
        var records = new List<RecordReference>();
        foreach (Dictionary<string, object> user in ObjectArray(database["users"]).Select(ObjectDictionary))
        {
            var kinds = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Dictionary<string, object> artifact in ObjectArray(user["artifacts"]).Select(ObjectDictionary))
            {
                string organization = Convert.ToString(user["organization"], CultureInfo.InvariantCulture),
                    kind = Convert.ToString(artifact["kind"], CultureInfo.InvariantCulture),
                    filename = Convert.ToString(artifact["filename"], CultureInfo.InvariantCulture),
                    path = ReferencePath(artifact, organization);
                int position;
                kinds.TryGetValue(kind, out position);
                kinds[kind] = position + 1;
                List<PublicationEvidence> found;
                if (
                    !byPath.TryGetValue(path, out found)
                    && !(
                        filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                        && byPath.TryGetValue(path + ".zip", out found)
                    )
                )
                    found = PublishedRework(byPath, artifact, path);
                records.Add(
                    new RecordReference
                    {
                        Artifact = artifact,
                        UserId = MapField(user, "id"),
                        Organization = organization,
                        Filename = filename,
                        Path = path,
                        Expected = MapField(artifact, "sha256") ?? "",
                        Position = position,
                        Found = found,
                    }
                );
            }
        }
        return records;
    }

    // The hash of the file itself, or, for a record that names a PDF, that of the PDF inside.
    private static bool GivesHashOf(RecordReference record, PublicationEvidence item)
    {
        return IsSha256(record.Expected)
            && (
                SamePath(record.Expected, item.SourceSha256)
                || SamePath(record.Expected, item.Sha256)
                || (
                    record.Filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                    && SamePath(record.Expected, item.PdfSha256)
                )
            );
    }

    private static string WithoutZip(string path)
    {
        return path.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase)
            ? path.Substring(0, path.Length - ".zip".Length)
            : path;
    }

    // The file that a record with no hash can only mean (see the header), else null. names: those the records have;
    // repeated: those that more than one has.
    private static PublicationEvidence FileOfRecordWithoutHash(
        string sharedRoot,
        RecordReference record,
        HashSet<PublicationEvidence> claimed,
        HashSet<string> names,
        HashSet<string> repeated
    )
    {
        string own = WithoutZip(record.Path);
        if (repeated.Contains(own))
            return null;
        Func<string, bool> othersName = path => !SamePath(WithoutZip(path), own) && names.Contains(WithoutZip(path));
        return record.Found.LastOrDefault(item =>
            (
                item.Source == null
                    ? SamePath(WithoutZip(item.Relative), own)
                    : !item.HasConflictName
                        && !claimed.Contains(item)
                        && !othersName(item.OriginalRelative)
                        && !othersName(item.Relative)
            ) && (SamePath(item.Relative, record.Path) || !MayHaveLoosePdf(sharedRoot, record.Path))
        );
    }

    // True when the system folder has the PDF that path names. A path too long to look up may have one.
    private static bool MayHaveLoosePdf(string sharedRoot, string path)
    {
        string loose = IsPdfPath(path) ? RecordedPathUnder(sharedRoot, path) : null;
        return IsPdfPath(path) && (loose == null || ShareFileExists(sharedRoot, loose));
    }

    private static bool IsPdfPath(string path)
    {
        return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReceiptSizeAndTime(string sharedRoot, PublicationEvidence item)
    {
        string path = RecordedPathUnder(sharedRoot, item.Relative);
        if (path == null)
            return false;
        var info = new FileInfo(path);
        return info.Exists && SameAsReceipt(item.Receipt, info);
    }

    // True when the system folder has no file any more at stored, where this computer has a receipt for one, and has one
    // at path, the record's own: the file was moved back, or only the PDF of a ZIP is left. The record is then right as
    // it is. False when a path is too long to look up, or the record gives none. Also asked by IsEarlierName and
    // FollowStoredFiles.
    private static bool IsGoneFrom(string sharedRoot, string stored, string path)
    {
        if (String.IsNullOrWhiteSpace(path) || SamePath(stored, path))
            return false;
        string storedFile = RecordedPathUnder(sharedRoot, stored);
        if (storedFile == null || ShareFileExists(sharedRoot, storedFile))
            return false;
        string file = RecordedPathUnder(sharedRoot, path);
        return file != null && ShareFileExists(sharedRoot, file);
    }

    // For a record that would follow the receipt item to another name: true when the system folder has a file with the
    // recorded hash at the record's own path, and the local evidence map does not track it as the old copy of a move. The
    // file is read only when the names differ. P.pdf and P.pdf.zip are one name here as well.
    private static bool HasRecordedFile(
        string sharedRoot,
        RecordReference record,
        PublicationEvidence item,
        Dictionary<string, Dictionary<string, object>> localEvidence,
        PublicationHashCache hashCache
    )
    {
        if (SamePath(WithoutZip(item.Relative), WithoutZip(record.Path)) || TracksOldCopy(localEvidence, record.Path))
            return false;
        string path = RecordedPathUnder(sharedRoot, record.Path);
        return path != null
            && ShareFileExists(sharedRoot, path)
            && MatchesExpected(path, hashCache.Container(path), record.Expected);
    }

    // True when the system folder has the record's own file at the recorded path, and the changed local files hold another
    // Document. published: the records in the system folder when they changed since the starting point. A Commit that wrote
    // this record as it is left the files out already, and does so again.
    private static bool KeepsOwnFile(
        string sharedRoot,
        RecordReference record,
        PublicationEvidence[] changed,
        Lazy<Dictionary<string, object>> published,
        PublicationHashCache hashCache
    )
    {
        if (changed.Any(item => SamePath(item.PdfSha256, record.Expected)))
            return false;
        Dictionary<string, object> written =
            published == null || published.Value == null ? null : WrittenRecord(record, UsersById(published.Value));
        if (
            written != null
            && SamePath((MapField(written, "path") ?? "").Replace('\\', '/'), record.Path)
            && SamePath(MapField(written, "sha256"), record.Expected)
        )
            return true;
        // A staged file that got a conflict name has had this file hashed already, so it is rarely read here.
        string path = RecordedPathUnder(sharedRoot, record.Path);
        return path != null
            && ShareFileExists(sharedRoot, path)
            && MatchesExpected(path, hashCache.Container(path), record.Expected);
    }
}
