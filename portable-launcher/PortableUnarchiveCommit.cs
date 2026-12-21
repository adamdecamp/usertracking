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
    // review), preferring one with the ZIP's or the PDF's SHA-256; else, when the ZIP's move waited at Unarchive and was
    // cancelled, the entry back at its old name with those hashes; else, only when the system folder no longer holds the
    // ZIP's bytes at its name (a resumed Commit gave it up for _N and the move fields are gone), the entry at that name
    // plus _N with the ZIP's SHA-256; else the same name. So a ZIP no record names is never taken for another Document.
    private static string FinalUnarchiveZip(
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        UnarchivedPdf item
    )
    {
        Func<Dictionary<string, object>, bool, bool> sameHash = (entry, pdf) =>
            new[] { "sha256", "publishedSha256", "pdfSha256", "shareMoveSha256" }
                .Select(field => MapField(entry, field))
                .Any(hash => hash != null && (SamePath(hash, item.ZipSha256) || pdf && SamePath(hash, item.Sha256)));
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
        Func<Dictionary<string, object>, bool> zip = entry =>
            (MapField(entry, "destination") ?? "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        Dictionary<string, object> found =
            records.Values.FirstOrDefault(entry => zip(entry) && named(entry) && sameHash(entry, true))
            ?? records.Values.FirstOrDefault(entry => zip(entry) && named(entry))
            ?? (
                item.From == null
                    ? null
                    : records.Values.FirstOrDefault(entry =>
                        zip(entry) && SamePath(MapField(entry, "destination"), item.From) && sameHash(entry, true)
                    )
            );
        if (found == null)
        {
            string path = SafeRelativePath(sharedRoot, item.Zip);
            if (!ShareFileExists(sharedRoot, path) || !SamePath(ShareHash(path), item.ZipSha256))
                found = records.Values.FirstOrDefault(entry =>
                    IsGivenUpName(item.Zip, MapField(entry, "destination")) && sameHash(entry, false)
                );
        }
        return found == null ? item.Zip : MapField(found, "destination");
    }

    // True when candidate is name with _N before its extension, in the same folder (ReserveArchiveName's free name).
    private static bool IsGivenUpName(string name, string candidate)
    {
        string extension = name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase) ? ".pdf.zip" : ".zip",
            stem = name.Substring(0, name.Length - extension.Length) + "_";
        return candidate != null
            && candidate.Length > stem.Length + extension.Length
            && candidate.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            && candidate.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && candidate.Substring(stem.Length, candidate.Length - stem.Length - extension.Length).All(char.IsDigit);
    }

    // Commit, after the records file: copies each waiting PDF beside its ZIP, or lists it for review. The records are
    // already committed, so nothing here fails this Commit: a PDF that cannot be handled now stays for the next Commit
    // with a warning, and a line kept for it is dropped again so that Commit writes the one line. Returns the number
    // copied.
    private int PublishUnarchivedPdfs(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Action requireLease,
        List<string> warnings
    )
    {
        int copied = 0;
        List<KeyValuePair<string, UnarchivedPdf>> waiting;
        try
        {
            waiting = LocalUnarchivedPdfs(workspaceRoot, false);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            warnings.Add(
                "The unarchived PDFs in the local copy were not read; the next Commit tries again. " + error.Message
            );
            return 0;
        }
        foreach (KeyValuePair<string, UnarchivedPdf> pair in waiting)
        {
            string sidecar = pair.Key,
                pdf = sidecar.Substring(0, sidecar.Length - UnarchiveSidecarSuffix.Length),
                zip = null,
                published = null;
            UnarchivedPdf item = pair.Value;
            bool kept = false,
                reused = false;
            try
            {
                if (item == null)
                {
                    SetAsideUnreadableUnarchive(workspaceRoot, sidecar, pdf);
                    warnings.Add(
                        Path.GetFileName(pdf)
                            + ": the record of this unarchived PDF in the local copy cannot be read, so it was not copied to the system folder; it is listed in the Recovery Center."
                    );
                    continue;
                }
                if (!File.Exists(pdf) || item.Published != null)
                {
                    // Already copied by an earlier Commit, which wrote its line: only the local file is left to remove.
                    TryDelete(pdf);
                    if (!File.Exists(pdf))
                        TryDelete(sidecar);
                    continue;
                }
                zip = FinalUnarchiveZip(sharedRoot, records, item);
                if (!SamePath(zip, item.Zip))
                {
                    // The ZIP's final name is kept, so a later Commit finds it after the move fields are gone.
                    item.Zip = zip;
                    WriteUnarchiveSidecar(sidecar, item);
                }
                if (!IsArchiveEvidencePath(zip))
                    item.Reason = "the ZIP " + zip + " is no longer in an Archive folder";
                else if (!ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, zip)))
                    item.Reason = "the ZIP is not at " + zip + " on the system folder";
                else if (!SamePath(FileHashWithRetry(pdf, EvidenceLimit), item.Sha256))
                    item.Reason = "the local PDF no longer matches the SHA-256 recorded at Unarchive";
                else
                {
                    requireLease();
                    published = CopyUnarchivedPdf(sharedRoot, zip, item, pdf, out reused);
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
                    kept = true;
                }
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
                UnarchiveNotDone(workspaceRoot, item, pdf, kept, error, warnings);
                continue;
            }
            if (published == null)
            {
                FailAfter("unarchive-line-kept");
                try
                {
                    SetUnarchiveReview(workspaceRoot, sidecar, pdf, item);
                }
                catch (Exception error)
                {
                    if (error is OutOfMemoryException)
                        throw;
                    UnarchiveNotDone(workspaceRoot, item, pdf, true, error, warnings);
                }
                continue;
            }
            FailAfter("unarchive-pdf-copied");
            try
            {
                KeepUnarchiveLine(
                    workspaceRoot,
                    item,
                    "COMMIT UNARCHIVE: "
                        + published
                        + (
                            reused
                                ? " already beside "
                                    + zip
                                    + " with the same SHA-256 (copied by an earlier attempt or another computer), so not copied again"
                                : " copied beside " + zip + " from the local copy; SHA-256 verified"
                        )
                );
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
                UnarchiveNotDone(workspaceRoot, item, pdf, false, error, warnings);
                continue;
            }
            FailAfter("unarchive-line-kept");
            try
            {
                item.Published = published;
                WriteUnarchiveSidecar(sidecar, item);
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
                UnarchiveNotDone(workspaceRoot, item, pdf, true, error, warnings);
                continue;
            }
            TryDelete(pdf);
            if (!File.Exists(pdf))
                TryDelete(sidecar);
            copied++;
        }
        return copied;
    }

    // A PDF not finished at this Commit: its kept line is dropped, so the Commit that finishes it writes the only one.
    private void UnarchiveNotDone(
        string workspaceRoot,
        UnarchivedPdf item,
        string pdf,
        bool kept,
        Exception error,
        List<string> warnings
    )
    {
        if (kept)
            try
            {
                List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
                stored.RemoveAll(existing => existing.Key == UnarchiveReviewKeyPrefix + item.Id);
                WriteShareMoveAudit(workspaceRoot, stored);
            }
            catch (Exception) { }
        warnings.Add(
            Path.GetFileName(pdf)
                + ": the unarchived PDF was not copied to the system folder and stays in the local copy for the next Commit. "
                + CleanLine(error.Message, 240)
        );
    }

    // The PDF's name beside the ZIP, or the next free _N. A copy with the same SHA-256 already there (a stopped Commit
    // made it) is used again (reused). Written as a temporary file, checked, then moved into place without overwriting.
    private static string CopyUnarchivedPdf(
        string sharedRoot,
        string zip,
        UnarchivedPdf item,
        string pdf,
        out bool reused
    )
    {
        string folder = FolderOf(zip),
            name = UnarchivedName(zip, item),
            stem = Path.GetFileNameWithoutExtension(name),
            extension = Path.GetExtension(name);
        reused = false;
        for (int index = 0; index < 1000; index++)
        {
            string candidate =
                    folder
                    + (index == 0 ? name : stem + "_" + index.ToString(CultureInfo.InvariantCulture) + extension),
                path = SafeRelativePath(sharedRoot, candidate);
            if (ShareFileExists(sharedRoot, path))
            {
                reused = SamePath(ShareHash(path), item.Sha256);
                if (reused)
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
    }

    // Moves the PDF and its sidecar, with the reason, to Unarchive Review, where nothing counts or copies them.
    private void SetUnarchiveReview(string workspaceRoot, string sidecar, string pdf, UnarchivedPdf item)
    {
        string target = UnarchiveReviewTarget(workspaceRoot, pdf);
        item.Filename = Path.GetFileName(target);
        item.AtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        WriteUnarchiveSidecar(target + UnarchiveSidecarSuffix, item);
        try
        {
            File.Move(pdf, target);
        }
        catch (Exception)
        {
            TryDelete(target + UnarchiveSidecarSuffix);
            throw;
        }
        TryDelete(sidecar);
    }

    private static string UnarchiveReviewTarget(string workspaceRoot, string pdf)
    {
        string target = Path.Combine(
            LocalUnarchiveDirectory(workspaceRoot, true),
            Relative(LocalUnarchiveDirectory(workspaceRoot, false), pdf)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        return UniqueDestination(Path.GetDirectoryName(target), Path.GetFileName(target));
    }

    // A sidecar that cannot be read: both files go to Unarchive Review as they are, where Discard removes them.
    private static void SetAsideUnreadableUnarchive(string workspaceRoot, string sidecar, string pdf)
    {
        if (!File.Exists(pdf))
        {
            File.Delete(sidecar);
            return;
        }
        string target = UnarchiveReviewTarget(workspaceRoot, pdf);
        File.Move(pdf, target);
        File.Move(sidecar, target + UnarchiveSidecarSuffix);
    }

    private object[] UnarchiveReviewItems(string workspaceRoot)
    {
        return LocalUnarchivedPdfs(workspaceRoot, true)
            .Select(pair =>
                pair.Value == null
                    ? UnreadableUnarchiveReviewItem(workspaceRoot, pair.Key)
                    : (object)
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

    private static object UnreadableUnarchiveReviewItem(string workspaceRoot, string sidecar)
    {
        string name = Path.GetFileName(sidecar.Substring(0, sidecar.Length - UnarchiveSidecarSuffix.Length));
        return new Dictionary<string, object>
        {
            {
                "key",
                UnarchiveReviewKeyPrefix
                    + Relative(LocalUnarchiveDirectory(workspaceRoot, true), sidecar)
                        .Replace(Path.DirectorySeparatorChar, '/')
            },
            { "kind", "unarchive" },
            { "path", name },
            { "intended", "its ZIP (not known)" },
            { "action", "unarchive" },
            { "reason", "the record of this unarchived PDF in the local copy cannot be read" },
            { "atUtc", File.GetLastWriteTimeUtc(sidecar).ToString("o", CultureInfo.InvariantCulture) },
        };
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
