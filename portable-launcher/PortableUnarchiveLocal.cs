using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Unarchive from the local copy (local-first PR 8g). Outside a Full Rescan run, Unarchive of a ZIP that only the system
// folder holds changes nothing on the system folder: the PDF is extracted from the verified local copy of the ZIP, or,
// when that copy is missing or no longer matches, from one read of the ZIP on the system folder (never a write), into
// the local copy's System/Commit Files/Unarchive/<a folder named from the ZIP's path>/, with a protected sidecar that
// keeps the ZIP's path and both SHA-256 values. Read-Only never sees it. Commit (PortableUnarchiveCommit.cs), after it
// writes the records file and before it removes old copies, copies each PDF beside the ZIP's final committed place (the
// new name when the ZIP itself moves in the same Commit), only when that place is in an Archive folder and the ZIP is
// there; otherwise the PDF stays in the local copy (System/Commit Files/Unarchive Review) and is listed in the Recovery
// Center, so no loose PDF lands in an active folder. A copy that is already there with the same SHA-256 is not made
// again, a different file under the name gives _1, _2 and so on, and a Commit that stopped is finished by the next one.
// A ZIP whose final place is outside an Archive folder is refused here, since Commit would never publish its PDF. A ZIP
// the local copy holds as a waiting local file, and every request made inside a Full Rescan run, are still
// unarchived as before.
internal sealed partial class PortableStorage
{
    private const string UnarchiveSidecarSuffix = ".unarchive";
    private const string UnarchiveSidecarPurpose = "workspace-unarchive";
    private const string UnarchiveReviewKeyPrefix = "unarchive:";

    private sealed class UnarchivedPdf
    {
        public string Id;
        public string Zip;
        public string Filename;
        public string Sha256;
        public string ZipSha256;
        public string Reason;
        public string AtUtc;

        // The ZIP's old name when its move waited at Unarchive (the records name it again if that move is cancelled).
        public string From;

        // Where a Commit copied the PDF and beside which ZIP, kept as soon as the copy is made, with whether a file with
        // the same SHA-256 was already there (CopiedReused): a later Commit then only writes its line and cleans up.
        public string Copied;
        public string CopiedBeside;
        public bool CopiedReused;

        // The ZIP place a Commit copies beside, saved just before the copy, so a later Commit finds there by its
        // SHA-256 a copy whose record was not saved.
        public string CopyingBeside;

        // Set once the copy's line is kept, before the local file is removed, so a later Commit only removes it.
        public string Published;
    }

    private static string LocalUnarchiveDirectory(string workspaceRoot, bool review)
    {
        return Path.Combine(
            workspaceRoot,
            SystemDirectoryName,
            "Commit Files",
            review ? "Unarchive Review" : "Unarchive"
        );
    }

    // PDFs waiting to be copied at Commit. Counted from file names only, so the count never decrypts anything.
    private static int PendingUnarchiveCount(string workspaceRoot)
    {
        string directory = LocalUnarchiveDirectory(workspaceRoot, false);
        return Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*" + UnarchiveSidecarSuffix, SearchOption.AllDirectories).Count()
            : 0;
    }

    private UnarchivedPdf ReadUnarchiveSidecar(string path)
    {
        Dictionary<string, object> value = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, UnarchiveSidecarPurpose, 64 * 1024))
        );
        var item = new UnarchivedPdf
        {
            Id = MapField(value, "id"),
            Zip = MapField(value, "zip"),
            Filename = MapField(value, "filename"),
            Sha256 = MapField(value, "sha256"),
            ZipSha256 = MapField(value, "zipSha256"),
            Reason = MapField(value, "reason"),
            AtUtc = MapField(value, "atUtc"),
            From = MapField(value, "from"),
            Copied = MapField(value, "copied"),
            CopiedBeside = MapField(value, "copiedBeside"),
            CopiedReused = MapFlag(value, "copiedReused"),
            CopyingBeside = MapField(value, "copyingBeside"),
            Published = MapField(value, "published"),
        };
        Guid id;
        if (
            !Guid.TryParseExact(item.Id ?? "", "N", out id)
            || String.IsNullOrWhiteSpace(item.Zip)
            || !item.Zip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || !String.Equals(
                item.Filename,
                Path.GetFileName(path.Substring(0, path.Length - UnarchiveSidecarSuffix.Length)),
                StringComparison.Ordinal
            )
            || !IsSha256(item.Sha256)
            || item.Copied != null && item.CopiedBeside == null
        )
            throw new InvalidDataException("An unarchived PDF's sidecar in the local copy is invalid.");
        return item;
    }

    private void WriteUnarchiveSidecar(string path, UnarchivedPdf item)
    {
        var value = new Dictionary<string, object>
        {
            { "id", item.Id },
            { "zip", item.Zip },
            { "filename", item.Filename },
            { "sha256", item.Sha256 },
            { "zipSha256", item.ZipSha256 },
            { "atUtc", item.AtUtc },
        };
        if (item.Reason != null)
            value["reason"] = item.Reason;
        if (item.From != null)
            value["from"] = item.From;
        if (item.Copied != null)
        {
            value["copied"] = item.Copied;
            value["copiedBeside"] = item.CopiedBeside;
            value["copiedReused"] = item.CopiedReused;
        }
        if (item.CopyingBeside != null)
            value["copyingBeside"] = item.CopyingBeside;
        if (item.Published != null)
            value["published"] = item.Published;
        WriteProtectedLocalJson(path, UnarchiveSidecarPurpose, json.Serialize(value));
    }

    private static string FolderOf(string relative)
    {
        int slash = relative.LastIndexOf('/');
        return slash < 0 ? "" : relative.Substring(0, slash + 1);
    }

    // The PDF's name beside the ZIP: a ZIP named <name>.pdf.zip gives <name>.pdf, so it follows a rename of the ZIP.
    private static string UnarchivedName(string zip, UnarchivedPdf item)
    {
        string name = zip.Substring(FolderOf(zip).Length);
        return name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase)
            ? name.Substring(0, name.Length - ".zip".Length)
            : item.Filename;
    }

    // Null when the local copy holds the ZIP as a waiting local file: the route's own branch unarchives it.
    private string UnarchiveCommittedLocally(string systemId, string relative)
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
            return null;
        }
        if (!source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only a ZIP containing exactly one PDF can be unarchived.");
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry =
            FindShareMoveEntry(systemId, records, source) ?? CommittedMapEntry(records, source);
        // An old name (alias) is trusted only while the system folder has no file at that name: another computer may
        // have put a file there, and then that file is the one to unarchive (a read only).
        if (
            entry != null
            && !records.ContainsKey(source)
            && !SamePath(MapField(entry, "shareSource"), source)
            && File.Exists(SafeRelativePath(Root(systemId), source))
        )
            entry = null;
        string zip = entry == null ? source : MapField(entry, "destination"),
            readRoot,
            readPath = entry == null
                ? SafeRelativePath(Root(systemId), source)
                : CommittedEntryReadPath(systemId, entry, records, out readRoot);
        // A PDF beside a ZIP outside the archive tree would be new intake, so Commit never copies one there.
        if (!IsArchiveEvidencePath(zip))
            throw new InvalidDataException(
                "This ZIP is not in an Archive folder. Outside a Full Rescan only a ZIP in an Archive folder is unarchived, so that Commit can copy its PDF beside it."
            );
        string workspace = LocalEvidenceRoot(systemId),
            directory = LocalUnarchiveDirectory(workspace, false),
            folder = FolderOf(zip);
        RecoverTransactions(workspace);
        // One short folder per ZIP name, so the same ZIP finds its PDF again and long names stay within path limits.
        directory = Path.Combine(directory, Sha256(zip.ToUpperInvariant()).Substring(0, 16));
        // Nothing is written for a PDF whose note, or whose ZIP's working copy, would not fit in the local copy.
        string name = zip.Substring(folder.Length),
            copyFolder = Path.Combine(
                SupportDirectoryPath(workspace, "Unarchive Sources"),
                Guid.NewGuid().ToString("N").Substring(0, 8)
            );
        if (name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase))
            RequireExtractedPdfFits(
                workspace,
                Path.Combine(directory, name.Substring(0, name.Length - ".zip".Length)),
                UnarchiveSidecarSuffix.Length
            );
        RequireExtractedPdfFits(workspace, Path.Combine(copyFolder, name), 0);
        byte[] bytes;
        try
        {
            bytes = ReadAllBytesWithRetry(readPath, EvidenceLimit);
        }
        catch (FileNotFoundException)
        {
            throw new FileNotFoundException("The selected ZIP evidence no longer exists.");
        }
        string scratch = SupportDirectoryPath(workspace, "Unarchive Sources");
        try
        {
            if (Directory.Exists(scratch))
                Directory.Delete(scratch, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        string copy = Path.Combine(copyFolder, name),
            extracted;
        Directory.CreateDirectory(copyFolder);
        File.WriteAllBytes(copy, bytes);
        try
        {
            extracted = ExtractEvidenceZip(
                workspace,
                copy,
                directory,
                "unarchive-extract",
                "Unarchive",
                null,
                UnarchiveSidecarSuffix.Length
            );
        }
        catch (PathTooLongException)
        {
            // The name of the PDF inside the ZIP is the long one; nothing was extracted.
            TryDeleteFolder(copyFolder);
            throw;
        }
        TryDeleteFolder(copyFolder);
        var item = new UnarchivedPdf
        {
            Id = Guid.NewGuid().ToString("N"),
            Zip = zip,
            Filename = Path.GetFileName(extracted),
            Sha256 = FileHashWithRetry(extracted, EvidenceLimit).ToLowerInvariant(),
            ZipSha256 = Sha256Bytes(bytes).ToLowerInvariant(),
            AtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            From =
                entry == null || SamePath(MapField(entry, "shareSource"), zip) ? null : MapField(entry, "shareSource"),
        };
        string sidecar = extracted + UnarchiveSidecarSuffix;
        // Unarchive of the same ZIP again finds the same PDF: it keeps its identifier, so it has one Commit line, and a
        // copy of these bytes a Commit made but has not written a line for yet stays recorded.
        if (File.Exists(sidecar))
            try
            {
                UnarchivedPdf previous = ReadUnarchiveSidecar(sidecar);
                item.Id = previous.Id;
                if (
                    previous.Published == null
                    && SamePath(previous.Sha256, item.Sha256)
                    && SamePath(previous.ZipSha256, item.ZipSha256)
                )
                {
                    item.Copied = previous.Copied;
                    item.CopiedBeside = previous.CopiedBeside;
                    item.CopiedReused = previous.CopiedReused;
                    item.CopyingBeside = previous.CopyingBeside;
                }
            }
            catch (Exception) { }
        WriteUnarchiveSidecar(sidecar, item);
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "unarchived", folder + item.Filename },
                { "sourceRemoved", false },
                { "sourcePreserved", true },
                { "queued", true },
            }
        );
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // The unarchive picker lists the system folder; the local copy adds what it knows. A ZIP whose move waits is listed
    // at the name Commit gives it, and a waiting move into a chosen folder lists the ZIP there. A ZIP whose PDF waits in
    // the local copy is marked extracted. Reads the local copy, and the size of a ZIP whose move waits.
    private void MergeLocalUnarchiveCandidates(
        string systemId,
        string root,
        string[] selectedPaths,
        bool recursive,
        Dictionary<string, Dictionary<string, object>> candidates
    )
    {
        var records = ReadLocalEvidenceMap(systemId);
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        string[] folders = recursive
            ? selectedPaths
                .Select(path => SafeSelectedPath(root, path))
                .Select(full =>
                    String.Equals(
                        full.TrimEnd(Path.DirectorySeparatorChar),
                        fullRoot,
                        StringComparison.OrdinalIgnoreCase
                    )
                        ? ""
                        : Relative(root, full).Replace(Path.DirectorySeparatorChar, '/') + "/"
                )
                .ToArray()
            : new string[0];
        Func<string, bool> chosen = path =>
            !recursive || folders.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        foreach (string path in candidates.Keys.ToArray())
        {
            Dictionary<string, object> entry = FindShareMoveEntry(systemId, records, path);
            if (entry == null || !SamePath(MapField(entry, "shareSource"), path))
                continue;
            Dictionary<string, object> listed = candidates[path];
            candidates.Remove(path);
            string moved = MapField(entry, "destination");
            if (moved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && chosen(moved))
                candidates[moved] = UnarchiveCandidate(
                    moved,
                    Convert.ToInt64(listed["size"], CultureInfo.InvariantCulture)
                );
        }
        if (recursive)
            foreach (Dictionary<string, object> entry in records.Values.Where(HasPendingShareMove))
            {
                string moved = MapField(entry, "destination");
                if (
                    !moved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || !chosen(moved)
                    || candidates.ContainsKey(moved)
                )
                    continue;
                object length;
                // Without a verified local copy the old file is the only source; once it is gone there is nothing to
                // extract, and Commit lists that move for review.
                var old = new FileInfo(SafeRelativePath(root, MapField(entry, "shareSource")));
                if (entry.TryGetValue("sharedLength", out length))
                    candidates[moved] = UnarchiveCandidate(
                        moved,
                        Convert.ToInt64(length, CultureInfo.InvariantCulture)
                    );
                else if (old.Exists)
                    candidates[moved] = UnarchiveCandidate(moved, old.Length);
            }
        var extracted = new HashSet<string>(
            LocalUnarchivedPdfs(LocalWorkspaceRoot(systemId), false)
                .Where(pair => pair.Value != null && pair.Value.Published == null)
                .Select(pair => pair.Value.Zip),
            StringComparer.OrdinalIgnoreCase
        );
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in candidates)
            if (extracted.Contains(pair.Key))
                pair.Value["extracted"] = true;
    }

    private static Dictionary<string, object> UnarchiveCandidate(string relative, long size)
    {
        return new Dictionary<string, object>
        {
            { "path", relative },
            { "filename", relative.Substring(FolderOf(relative).Length) },
            { "folder", FolderOf(relative).TrimEnd('/') },
            { "size", size },
        };
    }

    // Each PDF with its sidecar, by the sidecar's path; null for a sidecar that cannot be read, so one damaged file never
    // stops a Commit, the picker or the Recovery list. A PDF whose sidecar was not written (a stopped Unarchive) is left
    // out: Unarchive makes it again.
    private List<KeyValuePair<string, UnarchivedPdf>> LocalUnarchivedPdfs(string workspaceRoot, bool review)
    {
        var items = new List<KeyValuePair<string, UnarchivedPdf>>();
        string directory = LocalUnarchiveDirectory(workspaceRoot, review);
        if (!Directory.Exists(directory))
            return items;
        foreach (
            string sidecar in Directory
                .EnumerateFiles(directory, "*" + UnarchiveSidecarSuffix, SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        )
        {
            UnarchivedPdf item = null;
            try
            {
                item = ReadUnarchiveSidecar(sidecar);
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
            }
            items.Add(new KeyValuePair<string, UnarchivedPdf>(sidecar, item));
        }
        return items;
    }
}
