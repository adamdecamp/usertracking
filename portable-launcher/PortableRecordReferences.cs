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
// (FollowWrittenRecords).
//
// A record with a hash whose name is that of a new local ZIP with other content stops the Commit, unless another record
// claims the ZIP by its hash, or the record's own file is still on the system folder. The ZIP then stays in the local
// copy, and the record keeps its version with the warning for a changed file.
//
// A local file that Commit prepared for a record has given it the file's hash before this step
// (PrepareLocalPublicationEvidence). For a record with no hash that still goes by the name.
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
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, object> database,
        Dictionary<string, Dictionary<string, object>> localEvidence,
        List<PublicationEvidence> staged,
        ShareMovePlan plan,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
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
                    && !(item.Source == null && IsGoneZip(sharedRoot, record.Path, item.Relative))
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
            named.Where(record => !IsSha256(record.Expected)).ToArray(),
            plan.Published ?? LastCommittedRecords(workspaceRoot),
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

    // Every Document record with its path, or the one in its document-type folder when it has none.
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
                    path = (MapField(artifact, "path") ?? "").Replace('\\', '/');
                if (String.IsNullOrWhiteSpace(path))
                    path = Path.Combine(
                            "Organizations",
                            ValidOrganizationName(organization),
                            OrganizationArtifactStorageFolder(ArtifactStorageFolder(kind), organization),
                            filename
                        )
                        .Replace(Path.DirectorySeparatorChar, '/');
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

    // True when the ZIP of the PDF at path, which this computer has a receipt for, is not on the system folder any more
    // and the PDF is: a record of the PDF is right as it is. Also asked by FollowStoredFiles.
    private static bool IsGoneZip(string sharedRoot, string path, string zip)
    {
        if (!IsPdfPath(path) || !SamePath(zip, path + ".zip"))
            return false;
        string stored = RecordedPathUnder(sharedRoot, zip);
        return stored != null
            && !ShareFileExists(sharedRoot, stored)
            && ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, path));
    }

    private Lazy<Dictionary<string, object>> LastCommittedRecords(string workspaceRoot)
    {
        return new Lazy<Dictionary<string, object>>(() =>
        {
            string committedHash;
            Dictionary<string, object> committed;
            return TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out committed, out committedHash)
                ? committed
                : null;
        });
    }

    // records: those with no hash that a file was found for. written: the records in the system folder when they changed
    // since the local copy's starting point, else the last committed ones. When each such record as it is there makes the
    // whole request equal to them, a Commit wrote this request already: it stopped, or its answer was lost. The records
    // then stay as that Commit wrote them, also when a file has moved, or got another time, since. Else nothing changes.
    private void FollowWrittenRecords(
        RecordReference[] records,
        Lazy<Dictionary<string, object>> written,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        if (records.Length == 0 || written.Value == null)
            return;
        Dictionary<string, Dictionary<string, object>> users = UsersById(written.Value);
        var before = new Dictionary<RecordReference, Dictionary<string, object>>();
        foreach (RecordReference record in records)
        {
            Dictionary<string, object> other = WrittenRecord(record, users);
            if (
                other == null
                || new[] { "path", "filename", "sha256" }.All(field =>
                    MapField(other, field) == MapField(record.Artifact, field)
                )
            )
                continue;
            before.Add(record, new Dictionary<string, object>(record.Artifact));
            foreach (string field in new[] { "filename", "path", "sha256" })
                if (MapField(other, field) == null)
                    record.Artifact.Remove(field);
                else
                    record.Artifact[field] = other[field];
        }
        if (before.Count == 0)
            return;
        bool same = StateHash(database) == StateHash(written.Value);
        foreach (KeyValuePair<RecordReference, Dictionary<string, object>> pair in before)
        {
            Dictionary<string, object> artifact = pair.Key.Artifact;
            string filename = MapField(artifact, "filename");
            if (!same)
            {
                artifact.Clear();
                foreach (KeyValuePair<string, object> field in pair.Value)
                    artifact.Add(field.Key, field.Value);
            }
            else if (!String.Equals(pair.Key.Filename, filename, StringComparison.Ordinal))
                renamed[pair.Key.Filename] = filename;
        }
    }

    // The record of the same user and kind, at the same place among them, in the written records, else null.
    private static Dictionary<string, object> WrittenRecord(
        RecordReference record,
        Dictionary<string, Dictionary<string, object>> users
    )
    {
        Dictionary<string, object> user;
        return !users.TryGetValue(record.UserId, out user)
            ? null
            : ObjectArray(user["artifacts"])
                .Select(ObjectDictionary)
                .Where(artifact => MapField(artifact, "kind") == MapField(record.Artifact, "kind"))
                .ElementAtOrDefault(record.Position);
    }

    private static Dictionary<string, Dictionary<string, object>> UsersById(Dictionary<string, object> database)
    {
        return ObjectArray(database["users"]).Select(ObjectDictionary).ToDictionary(user => MapField(user, "id"));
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
