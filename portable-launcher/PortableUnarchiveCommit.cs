using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Commit's part in Unarchive from the local copy (local-first PR 8g, PortableUnarchiveLocal.cs): after the records file
// is written and before old copies are removed, each PDF waiting in System/Commit Files/Unarchive is copied beside its
// ZIP's final place (PortableUnarchivePlace.cs) when that place is in an Archive folder and the ZIP is there, else it
// is set aside in Unarchive Review and listed in the Recovery Center (PortableUnarchiveReview.cs). A copy is recorded
// in the PDF's sidecar as soon as it is made, so a later Commit only writes its line and cleans up; the place it is
// copied beside is saved before the copy, so a copy whose record was lost is found there. Each outcome has one audit
// line, appended with the file move lines.
internal sealed partial class PortableStorage
{
    // Commit, after the records file: copies each waiting PDF beside its ZIP, or lists it for review. The records are
    // already committed, so nothing here fails this Commit: a PDF that cannot be handled now stays for the next Commit
    // with a warning, and a line kept for it is dropped again so that Commit writes the one line. Returns the number
    // whose copy got its line.
    private int PublishUnarchivedPdfs(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        ShareMovePlan plan,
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
            // Which names the PDFs need is not known, so all of them stay.
            plan.Names.ForEach(name => name.Used = true);
            warnings.Add(
                "The unarchived PDFs in the local copy were not read; the next Commit tries again. " + error.Message
            );
            return 0;
        }
        foreach (KeyValuePair<string, UnarchivedPdf> pair in waiting)
        {
            string sidecar = pair.Key,
                pdf = sidecar.Substring(0, sidecar.Length - UnarchiveSidecarSuffix.Length);
            UnarchivedPdf item = pair.Value;
            if (item == null)
                SetAsideUnreadableUnarchive(workspaceRoot, sidecar, pdf, warnings);
            else if (item.Published != null)
                // Its line was kept by an earlier Commit: only the local file is left to remove.
                RemoveUnarchived(sidecar, pdf);
            else if (item.Copied == null && !File.Exists(pdf))
                // Nothing was copied and the local PDF is gone: only its record is left to remove.
                TryDelete(sidecar);
            else if (
                (
                    item.Copied != null
                    || CopyUnarchivedOrSetAside(
                        sharedRoot,
                        workspaceRoot,
                        records,
                        plan,
                        requireLease,
                        sidecar,
                        pdf,
                        item,
                        warnings
                    )
                ) && FinishUnarchiveCopy(workspaceRoot, sidecar, pdf, item, warnings)
            )
                copied++;
        }
        return copied;
    }

    // Copies the PDF beside the ZIP's final place and records the copy in its sidecar, or sets it aside for review with
    // its line. True when the copy is recorded, or found beside the place saved before a copy whose record was lost,
    // and only its line and the cleanup are left.
    private bool CopyUnarchivedOrSetAside(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        ShareMovePlan plan,
        Action requireLease,
        string sidecar,
        string pdf,
        UnarchivedPdf item,
        List<string> warnings
    )
    {
        string zip,
            published = null;
        bool reused = false;
        // A PDF that stays for the next Commit still needs the name kept for its ZIP: its sidecar has the old one.
        List<ShareMoveName> kept = plan.Names.Where(name => IsKeptNameOfZip(name, item)).ToList();
        try
        {
            published = item.CopyingBeside == null ? null : FindUnarchivedCopy(sharedRoot, item.CopyingBeside, item);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            kept.ForEach(name => name.Used = true);
            UnarchiveNotDone(
                workspaceRoot,
                item,
                pdf,
                error,
                warnings,
                ": the system folder could not be checked for a copy of the unarchived PDF beside "
                    + item.CopyingBeside
                    + ", where a Commit that stopped may have copied it. The local PDF stays, and the next Commit looks there again before it writes an audit line. "
            );
            return false;
        }
        if (published != null)
        {
            // Whether this copy was made by a Commit or was already there is not known, so its line says it was there.
            item.Copied = published;
            item.CopiedBeside = item.CopyingBeside;
            item.CopiedReused = true;
            return true;
        }
        try
        {
            bool another;
            zip = FinalUnarchiveZip(sharedRoot, workspaceRoot, records, plan.Names, item, out another);
            // Where the ZIP will be is not decided yet: the PDF waits with its move (PortableShareMovesPlanRules.cs).
            if (plan.Left.Any(entry => SamePath(MapField(entry, "destination"), zip)))
            {
                kept.ForEach(name => name.Used = true);
                return false;
            }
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
            else if (another)
                item.Reason = "another file has the name " + zip + " on the system folder";
            else if (!SamePath(FileHashWithRetry(pdf, EvidenceLimit), item.Sha256))
                item.Reason = "the local PDF no longer matches the SHA-256 recorded at Unarchive";
            else
            {
                // Saved before the copy, so a copy whose record is lost is found beside it; unsaved, nothing is copied.
                string intended = item.CopyingBeside;
                item.CopyingBeside = zip;
                try
                {
                    FailInside("unarchive-intent-recording");
                    WriteUnarchiveSidecar(sidecar, item);
                }
                catch (Exception)
                {
                    item.CopyingBeside = intended;
                    throw;
                }
                requireLease();
                published = CopyUnarchivedPdf(sharedRoot, zip, item, pdf, out reused);
            }
            if (published == null)
                KeepUnarchiveLine(
                    workspaceRoot,
                    UnarchiveReviewKeyPrefix + item.Id,
                    "COMMIT UNARCHIVE REVIEW: "
                        + FolderOf(zip)
                        + UnarchivedName(zip, item)
                        + " not copied to the system folder: "
                        + item.Reason
                        + "; kept in the local copy and listed in the Recovery Center"
                );
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            kept.ForEach(name => name.Used = true);
            UnarchiveNotDone(workspaceRoot, item, pdf, error, warnings);
            return false;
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
                UnarchiveNotDone(workspaceRoot, item, pdf, error, warnings);
            }
            return false;
        }
        FailAfter("unarchive-pdf-copied");
        item.Copied = published;
        item.CopiedBeside = zip;
        item.CopiedReused = reused;
        try
        {
            FailInside("unarchive-copy-recording");
            WriteUnarchiveSidecar(sidecar, item);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            // The copy is on the system folder but its sidecar only says where it was to be copied, so the next Commit
            // looks there for it first.
            item.Copied = null;
            item.CopiedBeside = null;
            item.CopiedReused = false;
            UnarchiveNotDone(
                workspaceRoot,
                item,
                pdf,
                error,
                warnings,
                ": the unarchived PDF was copied to "
                    + published
                    + " on the system folder, but this copy could not be recorded in the local copy. The local PDF stays, and the next Commit looks for this copy beside "
                    + zip
                    + " before it writes an audit line. "
            );
            return false;
        }
        return true;
    }

    // A recorded copy: its line is kept, then the sidecar says so, then the local file is removed. True when the line
    // is kept.
    private bool FinishUnarchiveCopy(
        string workspaceRoot,
        string sidecar,
        string pdf,
        UnarchivedPdf item,
        List<string> warnings
    )
    {
        try
        {
            FailInside("unarchive-copy-saved");
            KeepUnarchiveLine(
                workspaceRoot,
                UnarchiveReviewKeyPrefix + item.Id,
                "COMMIT UNARCHIVE: "
                    + item.Copied
                    + (
                        item.CopiedReused
                            ? " already beside " + item.CopiedBeside + " with the same SHA-256, so not copied again"
                            : " copied beside " + item.CopiedBeside + " from the local copy; SHA-256 verified"
                    )
            );
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            UnarchiveNotDone(workspaceRoot, item, pdf, error, warnings);
            return false;
        }
        FailAfter("unarchive-line-kept");
        try
        {
            item.Published = item.Copied;
            WriteUnarchiveSidecar(sidecar, item);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            UnarchiveNotDone(workspaceRoot, item, pdf, error, warnings);
            return false;
        }
        RemoveUnarchived(sidecar, pdf);
        return true;
    }

    private static void RemoveUnarchived(string sidecar, string pdf)
    {
        TryDelete(pdf);
        if (!File.Exists(pdf))
            TryDelete(sidecar);
    }

    // A PDF not finished at this Commit: its line, kept now or by a Commit that stopped, is dropped, so the Commit that
    // finishes it writes the only one. The warning says whether the PDF is already on the system folder, unless the
    // caller says what is known (state).
    private void UnarchiveNotDone(
        string workspaceRoot,
        UnarchivedPdf item,
        string pdf,
        Exception error,
        List<string> warnings,
        string state = null
    )
    {
        DropUnarchiveLine(workspaceRoot, UnarchiveReviewKeyPrefix + item.Id);
        warnings.Add(
            Path.GetFileName(pdf)
                + (
                    state != null ? state
                    : item.Copied == null
                        ? ": the unarchived PDF was not copied to the system folder and stays in the local copy for the next Commit. "
                    : ": the unarchived PDF was copied to "
                        + item.Copied
                        + " on the system folder; its audit line and the removal of the local file finish at the next Commit. "
                )
                + CleanLine(error.Message, 240)
        );
    }

    // The PDF's name beside the ZIP, or the next free _N. A file with the same SHA-256 already there is used again
    // (reused), whoever put it there. Written as a temporary file, checked, then moved into place without overwriting.
    private static string CopyUnarchivedPdf(
        string sharedRoot,
        string zip,
        UnarchivedPdf item,
        string pdf,
        out bool reused
    )
    {
        reused = false;
        for (int index = 0; index < 1000; index++)
        {
            string candidate = UnarchivedCandidate(zip, item, index),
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

    // A file with the PDF's SHA-256 beside zip, at the PDF's name or an _N name before the first free one (where
    // CopyUnarchivedPdf puts it), or null.
    private static string FindUnarchivedCopy(string sharedRoot, string zip, UnarchivedPdf item)
    {
        for (int index = 0; index < 1000; index++)
        {
            string candidate = UnarchivedCandidate(zip, item, index),
                path = SafeRelativePath(sharedRoot, candidate);
            if (!ShareFileExists(sharedRoot, path))
                return null;
            if (SamePath(ShareHash(path), item.Sha256))
                return candidate;
        }
        return null;
    }

    private static string UnarchivedCandidate(string zip, UnarchivedPdf item, int index)
    {
        string name = UnarchivedName(zip, item);
        return FolderOf(zip)
            + (
                index == 0
                    ? name
                    : Path.GetFileNameWithoutExtension(name)
                        + "_"
                        + index.ToString(CultureInfo.InvariantCulture)
                        + Path.GetExtension(name)
            );
    }
}
