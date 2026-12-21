using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Commit's part in Unarchive from the local copy (local-first PR 8g, PortableUnarchiveLocal.cs): after the records file
// is written and before old copies are removed, each PDF waiting in System/Commit Files/Unarchive is copied beside its
// ZIP's final place when that place is in an Archive folder and the ZIP is there, else it is set aside in Unarchive
// Review and listed in the Recovery Center (share-move-review). Each outcome has one audit line, appended with the
// file move lines.
internal sealed partial class PortableStorage
{
    // Where the ZIP is once this Commit's records file is written: the entry that holds it now, found by the ZIP's name
    // (its key, a waiting move's old name, an alias, an archive name given up for _N, or the name of a move left for
    // review), preferring one with the ZIP's or the PDF's SHA-256, else any entry with those hashes, else the same name.
    private static string FinalUnarchiveZip(Dictionary<string, Dictionary<string, object>> records, UnarchivedPdf item)
    {
        Func<Dictionary<string, object>, bool> sameHash = entry =>
            new[] { "sha256", "publishedSha256", "pdfSha256", "shareMoveSha256" }
                .Select(field => MapField(entry, field))
                .Any(hash => hash != null && (SamePath(hash, item.ZipSha256) || SamePath(hash, item.Sha256)));
        Func<Dictionary<string, object>, bool> named = entry =>
        {
            Dictionary<string, object> review = entry.ContainsKey("shareMoveReview")
                ? ObjectDictionary(entry["shareMoveReview"])
                : new Dictionary<string, object>();
            return SamePath(MapField(entry, "destination"), item.Zip)
                || SamePath(MapField(entry, "shareSource"), item.Zip)
                || HasAlias(entry, item.Zip)
                || SamePath(MapField(entry, "shareMoveReservedFrom"), item.Zip)
                || SamePath(MapField(review, "intended"), item.Zip)
                || SamePath(MapField(review, "reservedFrom"), item.Zip);
        };
        Dictionary<string, object> found =
            records.Values.FirstOrDefault(entry => named(entry) && sameHash(entry))
            ?? records.Values.FirstOrDefault(named)
            ?? records.Values.FirstOrDefault(sameHash);
        return found == null ? item.Zip : MapField(found, "destination");
    }

    // Commit, after the records file: copies each waiting PDF beside its ZIP, or lists it for review. A file that
    // cannot be copied now stays for the next Commit with a warning; the records are already committed, so it never
    // fails this one. Returns the number copied.
    private int PublishUnarchivedPdfs(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Action requireLease,
        List<string> warnings
    )
    {
        int copied = 0;
        foreach (KeyValuePair<string, UnarchivedPdf> pair in LocalUnarchivedPdfs(workspaceRoot, false))
        {
            string sidecar = pair.Key,
                pdf = sidecar.Substring(0, sidecar.Length - UnarchiveSidecarSuffix.Length),
                published = null,
                failure = null;
            UnarchivedPdf item = pair.Value;
            if (!File.Exists(pdf))
            {
                TryDelete(sidecar);
                continue;
            }
            string zip = FinalUnarchiveZip(records, item);
            if (!SamePath(zip, item.Zip))
            {
                // The ZIP's final name is kept, so a later Commit finds it after the move fields are gone.
                item.Zip = zip;
                WriteUnarchiveSidecar(sidecar, item);
            }
            try
            {
                if (!IsArchiveEvidencePath(zip))
                    item.Reason = "the ZIP " + zip + " is no longer in an Archive folder";
                else if (!ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, zip)))
                    item.Reason = "the ZIP is not at " + zip + " on the system folder";
                else if (!SamePath(FileHashWithRetry(pdf, EvidenceLimit), item.Sha256))
                    item.Reason = "the local PDF no longer matches the SHA-256 recorded at Unarchive";
                else
                {
                    requireLease();
                    published = CopyUnarchivedPdf(sharedRoot, zip, item, pdf);
                }
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
                failure = CleanLine(error.Message, 240);
            }
            if (failure != null)
            {
                warnings.Add(
                    item.Filename
                        + ": the unarchived PDF was not copied to the system folder and stays in the local copy for the next Commit. "
                        + failure
                );
                continue;
            }
            if (published == null)
            {
                KeepUnarchiveLine(
                    workspaceRoot,
                    item,
                    "COMMIT UNARCHIVE REVIEW: "
                        + FolderOf(zip)
                        + UnarchivedName(zip, item)
                        + " not copied to the system folder: "
                        + item.Reason
                        + "; kept in the local copy and listed in the Recovery Center"
                );
                SetUnarchiveReview(workspaceRoot, sidecar, pdf, item);
                continue;
            }
            FailAfter("unarchive-pdf-copied");
            KeepUnarchiveLine(
                workspaceRoot,
                item,
                "COMMIT UNARCHIVE: " + published + " copied beside " + zip + " from the local copy; SHA-256 verified"
            );
            TryDelete(pdf);
            if (!File.Exists(pdf))
                TryDelete(sidecar);
            copied++;
        }
        return copied;
    }

    // The PDF's name beside the ZIP, or the next free _N. A copy with the same SHA-256 already there (a stopped Commit
    // made it) is used again. Written as a temporary file, checked, then moved into place without overwriting.
    private static string CopyUnarchivedPdf(string sharedRoot, string zip, UnarchivedPdf item, string pdf)
    {
        string folder = FolderOf(zip),
            name = UnarchivedName(zip, item),
            stem = Path.GetFileNameWithoutExtension(name),
            extension = Path.GetExtension(name);
        for (int index = 0; index < 1000; index++)
        {
            string candidate =
                    folder
                    + (index == 0 ? name : stem + "_" + index.ToString(CultureInfo.InvariantCulture) + extension),
                path = SafeRelativePath(sharedRoot, candidate);
            if (ShareFileExists(sharedRoot, path))
            {
                if (SamePath(ShareHash(path), item.Sha256))
                    return candidate;
                continue;
            }
            string temporary = Path.Combine(
                Path.GetDirectoryName(path),
                ".isut-" + Guid.NewGuid().ToString("N") + ".tmp"
            );
            try
            {
                File.Copy(pdf, temporary);
                if (!SamePath(ShareHash(temporary), item.Sha256))
                    throw new IOException("The PDF copied to the system folder failed its SHA-256 check.");
                File.Move(temporary, path);
            }
            finally
            {
                TryDelete(temporary);
            }
            return candidate;
        }
        throw new InvalidDataException("No free name was found beside " + zip + ".");
    }

    // The line is kept before the local file is removed or set aside, and appended with the file move lines
    // (PortableShareMovesAudit.cs). A Commit run again replaces it, so each PDF has one line.
    private void KeepUnarchiveLine(string workspaceRoot, UnarchivedPdf item, string line)
    {
        string key = UnarchiveReviewKeyPrefix + item.Id;
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
        stored.RemoveAll(existing => existing.Key == key);
        stored.Add(NewShareMoveAuditLine(key, line));
        WriteShareMoveAudit(workspaceRoot, stored);
        FailAfter("unarchive-line-kept");
    }

    // Moves the PDF and its sidecar, with the reason, to Unarchive Review, where nothing counts or copies them.
    private void SetUnarchiveReview(string workspaceRoot, string sidecar, string pdf, UnarchivedPdf item)
    {
        string relative = Relative(LocalUnarchiveDirectory(workspaceRoot, false), pdf),
            target = Path.Combine(LocalUnarchiveDirectory(workspaceRoot, true), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        target = UniqueDestination(Path.GetDirectoryName(target), Path.GetFileName(target));
        item.Filename = Path.GetFileName(target);
        item.AtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        WriteUnarchiveSidecar(target + UnarchiveSidecarSuffix, item);
        File.Move(pdf, target);
        TryDelete(sidecar);
    }

    private object[] UnarchiveReviewItems(string workspaceRoot)
    {
        return LocalUnarchivedPdfs(workspaceRoot, true)
            .Select(pair =>
                (object)
                    new Dictionary<string, object>
                    {
                        {
                            "key",
                            UnarchiveReviewKeyPrefix
                                + Relative(LocalUnarchiveDirectory(workspaceRoot, true), pair.Key)
                                    .Replace(Path.DirectorySeparatorChar, '/')
                        },
                        { "kind", "unarchive" },
                        { "path", FolderOf(pair.Value.Zip) + UnarchivedName(pair.Value.Zip, pair.Value) },
                        { "intended", pair.Value.Zip },
                        { "action", "unarchive" },
                        { "reason", pair.Value.Reason ?? "not copied at Commit" },
                        { "atUtc", pair.Value.AtUtc },
                    }
            )
            .ToArray();
    }

    // share-move-review with the unarchived PDFs left for review: GET lists them after the file moves; POST dismiss of
    // one removes the PDF from the local copy (its ZIP still holds it). Everything else is ShareMoveReview.
    public string FileReviewRoute(string systemId, string method, byte[] body)
    {
        lock (RootLock(systemId))
        {
            string workspace = LocalWorkspaceRoot(systemId);
            if (method == "GET")
            {
                Dictionary<string, object> listed = ObjectDictionary(
                    json.DeserializeObject(ShareMoveReview(systemId, method, body))
                );
                listed["items"] = ObjectArray(listed["items"])
                    .Concat(UnarchiveReviewItems(workspace))
                    .Take(5000)
                    .ToArray();
                return json.Serialize(listed);
            }
            Dictionary<string, object> request = null;
            try
            {
                request = ObjectDictionary(json.DeserializeObject(Encoding.UTF8.GetString(body ?? new byte[0])));
            }
            catch (Exception) { }
            string key = request == null ? null : MapField(request, "key");
            if (key == null || !key.StartsWith(UnarchiveReviewKeyPrefix, StringComparison.Ordinal))
                return ShareMoveReview(systemId, method, body);
            if (MapField(request, "operation") != "dismiss")
                throw new InvalidDataException("An unarchived PDF left for review can only be dismissed.");
            string sidecar = SafeRelativePath(
                LocalUnarchiveDirectory(workspace, true),
                key.Substring(UnarchiveReviewKeyPrefix.Length)
            );
            if (!sidecar.EndsWith(UnarchiveSidecarSuffix, StringComparison.OrdinalIgnoreCase) || !File.Exists(sidecar))
                throw new InvalidDataException("This unarchived PDF review no longer exists.");
            string pdf = sidecar.Substring(0, sidecar.Length - UnarchiveSidecarSuffix.Length);
            TryDelete(pdf);
            if (File.Exists(pdf))
                throw new IOException("The unarchived PDF could not be removed from the local copy.");
            TryDelete(sidecar);
            return json.Serialize(new Dictionary<string, object> { { "dismissed", true }, { "key", key } });
        }
    }
}
