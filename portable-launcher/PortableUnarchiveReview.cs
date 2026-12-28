using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Unarchived PDFs a Commit did not copy (local-first PR 8g, PortableUnarchiveCommit.cs): they wait in the local copy's
// System/Commit Files/Unarchive Review, where nothing counts or copies them, and the Recovery Center lists them with the
// file moves (share-move-review). Dismiss removes one from the local copy; nothing else is offered. The audit line
// helpers Commit uses for each PDF are here too.
internal sealed partial class PortableStorage
{
    // Moves the PDF and its sidecar, with the reason, to Unarchive Review.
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

    // A sidecar that cannot be read: both files go to Unarchive Review as they are, with one review line keyed by the
    // sidecar's place (so a Commit run again keeps one), and Dismiss removes them. Without its PDF the sidecar is only
    // removed: there is nothing to list.
    private void SetAsideUnreadableUnarchive(string workspaceRoot, string sidecar, string pdf, List<string> warnings)
    {
        string name = Path.GetFileName(pdf),
            unreadable = name + ": the record of this unarchived PDF in the local copy cannot be read";
        if (!File.Exists(pdf))
        {
            try
            {
                File.Delete(sidecar);
                warnings.Add(
                    unreadable
                        + " and the PDF is no longer in the local copy, so the record was removed; this Commit copied nothing for it."
                );
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
                warnings.Add(
                    unreadable
                        + " and the PDF is no longer in the local copy; the record could not be removed, and the next Commit tries again. "
                        + CleanLine(error.Message, 240)
                );
            }
            return;
        }
        string key =
            UnarchiveReviewKeyPrefix
            + "unreadable/"
            + Relative(LocalUnarchiveDirectory(workspaceRoot, false), sidecar)
                .Replace(Path.DirectorySeparatorChar, '/');
        try
        {
            KeepUnarchiveLine(
                workspaceRoot,
                key,
                "COMMIT UNARCHIVE REVIEW: "
                    + name
                    + " not copied to the system folder at this Commit: the record of this unarchived PDF in the local copy cannot be read; kept in the local copy and listed in the Recovery Center"
            );
            string target = UnarchiveReviewTarget(workspaceRoot, pdf);
            File.Move(sidecar, target + UnarchiveSidecarSuffix);
            try
            {
                File.Move(pdf, target);
            }
            catch (Exception)
            {
                File.Move(target + UnarchiveSidecarSuffix, sidecar);
                throw;
            }
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            DropUnarchiveLine(workspaceRoot, key);
            warnings.Add(
                unreadable
                    + ", and it could not be set aside for review; it stays in the local copy for the next Commit. "
                    + CleanLine(error.Message, 240)
            );
            return;
        }
        warnings.Add(
            unreadable + ", so this Commit did not copy it to the system folder; it is listed in the Recovery Center."
        );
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

    // Its ZIP is not known, so the item names none, and its action tells the page to say neither where it came from
    // nor whether an earlier Commit copied it.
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
            { "intended", "an unknown ZIP" },
            { "action", "unarchive-unreadable" },
            { "reason", "the record of this unarchived PDF in the local copy cannot be read" },
            { "atUtc", File.GetLastWriteTimeUtc(sidecar).ToString("o", CultureInfo.InvariantCulture) },
        };
    }

    // share-move-review with the unarchived PDFs left for review: GET lists them after the file moves; POST dismiss of
    // one removes the PDF and its sidecar from the local copy. Everything else is ShareMoveReview.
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

    // The line is kept before the local file is removed or set aside, and appended with the file move lines
    // (PortableShareMovesAudit.cs). A Commit run again replaces it, so each PDF has one line.
    private void KeepUnarchiveLine(string workspaceRoot, string key, string line)
    {
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
        stored.RemoveAll(existing => existing.Key == key);
        stored.Add(NewShareMoveAuditLine(key, line));
        WriteShareMoveAudit(workspaceRoot, stored);
    }

    private void DropUnarchiveLine(string workspaceRoot, string key)
    {
        try
        {
            List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspaceRoot);
            if (stored.RemoveAll(existing => existing.Key == key) > 0)
                WriteShareMoveAudit(workspaceRoot, stored);
        }
        catch (Exception) { }
    }

    // A failure injected inside a step whose caller catches its errors. Unlike FailAfter it is not reported to
    // StageReachedForTests: the Commit does not stop there.
    private static void FailInside(string stage)
    {
        if (!String.Equals(FailAfterStageForTests, stage, StringComparison.Ordinal))
            return;
        FailAfterStageForTests = null;
        throw new IOException("Injected failure at " + stage + ".");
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
}
