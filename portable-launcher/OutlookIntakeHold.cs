using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Outlook attachments that intake could not copy as-is: an unknown or hidden
/// sender, a filename outside the evidence format, an organization this system
/// does not have, a name already waiting for Sync with different content, a
/// different PDF under a recorded document's name, or a document that is not a
/// usable PDF. Instead of being skipped on every check,
/// each is held on this computer in a Needs Attention list until the operator
/// corrects or dismisses it. A corrected PDF goes to organization intake, where
/// Daily Sync still reviews it like any other new evidence. Nothing here
/// changes a user record.
/// </summary>
internal sealed partial class PortableStorage
{
    internal const int OutlookIntakeMaximumHeld = 500;
    internal const string OutlookHoldSender = "sender",
        OutlookHoldFilename = "filename",
        OutlookHoldOrganization = "organization",
        OutlookHoldConflict = "conflict",
        OutlookHoldInvalid = "invalid",
        OutlookHoldSameName = "same-name";
    private static readonly Regex OutlookHeldId = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    // Called with the system id inside the recorded-name check of a Needs Attention correction; a test can throw.
    internal static Action<string> OutlookHeldNameCheckForTests { get; set; }

    // Document types people commonly send instead of a PDF. Images are left out
    // because signature logos arrive as attachments on almost every message.
    internal static readonly string[] OutlookIntakeOtherDocumentExtensions =
    {
        ".doc",
        ".docx",
        ".rtf",
        ".odt",
        ".xps",
        ".tif",
        ".tiff",
    };

    private string OutlookHeldDirectory(string systemId)
    {
        string directory = Path.Combine(OutlookIntakeDirectory(systemId), "Unmatched");
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>The organization as it appears inside (ORG) in evidence filenames: the app's canonical file part, so "Acme Corp" is written Acme_Corp.</summary>
    internal static string OutlookOrganizationToken(string organization)
    {
        string value = Regex.Replace(CleanLine(organization, 80), "[<>:\"/\\\\|?*()]", " ");
        return Regex.Replace(value, "[^A-Za-z0-9'+.-]+", "_").Trim('_');
    }

    internal static bool OutlookOrganizationMatches(string code, string organization)
    {
        return String.Equals(
            OutlookOrganizationToken(code),
            OutlookOrganizationToken(organization),
            StringComparison.OrdinalIgnoreCase
        );
    }

    /// <summary>Replaces the (CODE) in a Last_First_(CODE)_... filename with the chosen organization.</summary>
    internal static string OutlookIntakeCorrectedFilename(string filename, string organization)
    {
        int open = filename.IndexOf('('),
            close = open > 0 ? filename.IndexOf(')', open + 1) : -1;
        if (open <= 0 || close <= open)
            throw new InvalidDataException(
                "This filename has no organization code to correct. Enter the corrected details instead."
            );
        return filename.Substring(0, open + 1) + OutlookOrganizationToken(organization) + filename.Substring(close);
    }

    /// <summary>An operator-corrected filename must be a plain PDF name whose (ORG) is the chosen organization.</summary>
    internal static string ValidOutlookIntakeFilename(string filename, string organization)
    {
        string value = (filename ?? "").Trim();
        if (
            value.Length == 0
            || value.Length > 180
            || SafePart(value, 180) != value
            || value.IndexOf("..", StringComparison.Ordinal) >= 0
        )
            throw new InvalidDataException("The corrected filename is not a valid file name.");
        string code = OutlookIntakeOrganizationCode(value);
        if (code == null)
            throw new InvalidDataException(
                "The corrected filename must follow Last_First_(ORG)_Document_DDMMMYYYY.pdf."
            );
        if (!OutlookOrganizationMatches(code, organization))
            throw new InvalidDataException(
                "The corrected filename must use the chosen organization, " + organization + "."
            );
        return value;
    }

    // The label is shortened so the whole instruction always fits in a hold's 400-character detail.
    internal static string OutlookSameNameDetail(OutlookRecordedNameMatch match)
    {
        string label = CleanLine(match.Label, 100);
        return match.Compared
            ? "A different PDF with this name is already recorded for "
                + label
                + ". It was not copied. Correct the name if it is a new document, choose Copy for Review to compare it with the recorded version in Sync, or Dismiss to keep the recorded version."
            : "A PDF with this name is already recorded for "
                + label
                + ", but the recorded copy could not be read to compare them (the shared folder may be offline). It was not copied. Correct the name if it is a new document, choose Copy for Review to let Sync compare them, or Dismiss to keep the recorded version.";
    }

    // Returns the hold id, or null when too many attachments are already waiting.
    private string HoldOutlookIntakeAttachment(
        string systemId,
        string reason,
        string detail,
        string filename,
        string code,
        string organization,
        string sender,
        string received,
        byte[] bytes
    )
    {
        string directory = OutlookHeldDirectory(systemId),
            hash = bytes == null ? "" : Sha256Bytes(bytes);
        List<Dictionary<string, object>> held = ReadOutlookHeld(systemId);
        Dictionary<string, object> existing = held.FirstOrDefault(entry =>
            Convert.ToString(entry["filename"]) == filename
            && (
                bytes != null
                    ? Convert.ToString(entry["sha256"]) == hash
                    : Convert.ToString(entry["sender"]) == sender && Convert.ToString(entry["receivedUtc"]) == received
            )
        );
        if (existing != null)
            return Convert.ToString(existing["id"]);
        if (held.Count >= OutlookIntakeMaximumHeld)
            return null;
        string id = Guid.NewGuid().ToString("N");
        if (bytes != null)
            AtomicWrite(Path.Combine(directory, id + ".pdf"), bytes);
        var entryValue = new Dictionary<string, object>
        {
            { "id", id },
            { "reason", reason },
            { "detail", CleanLine(detail, 400) },
            { "filename", filename },
            { "code", CleanLine(code ?? "", 100) },
            { "organization", organization ?? "" },
            { "sender", sender },
            { "receivedUtc", received },
            { "heldUtc", DateTime.UtcNow.ToString("o") },
            { "sha256", hash },
        };
        AtomicWrite(Path.Combine(directory, id + ".json"), Encoding.UTF8.GetBytes(json.Serialize(entryValue)));
        return id;
    }

    private Dictionary<string, object> OutlookHeldSkip(
        string systemId,
        string reason,
        string detail,
        string filename,
        string code,
        string organization,
        string sender,
        string received,
        byte[] bytes,
        out bool held
    )
    {
        string id = HoldOutlookIntakeAttachment(
            systemId,
            reason,
            detail,
            filename,
            code,
            organization,
            sender,
            received,
            bytes
        );
        held = id != null;
        var entry = OutlookIntakeEntry(
            filename,
            organization,
            sender,
            received,
            detail
                + (
                    held
                        ? ""
                        : " "
                            + OutlookIntakeMaximumHeld
                            + " attachments already need attention; correct or dismiss them, then check Outlook again."
                )
        );
        if (held)
            entry["held"] = id;
        return entry;
    }

    private List<Dictionary<string, object>> ReadOutlookHeld(string systemId)
    {
        var held = new List<Dictionary<string, object>>();
        foreach (string path in Directory.EnumerateFiles(OutlookHeldDirectory(systemId), "*.json"))
        {
            try
            {
                var entry = json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                if (
                    entry == null
                    || !entry.ContainsKey("id")
                    || Convert.ToString(entry["id"]) != Path.GetFileNameWithoutExtension(path)
                )
                    continue;
                if (!entry.ContainsKey("reason"))
                    entry["reason"] = OutlookHoldOrganization;
                foreach (string key in new[] { "detail", "code", "organization", "sha256" })
                    if (!entry.ContainsKey(key))
                        entry[key] = "";
                bool hasFile = File.Exists(Path.ChangeExtension(path, ".pdf"));
                if (!hasFile && Convert.ToString(entry["reason"]) != OutlookHoldInvalid)
                    continue;
                held.Add(entry);
            }
            catch (Exception) { }
        }
        return held.OrderByDescending(entry => Convert.ToString(entry["receivedUtc"]), StringComparer.Ordinal).ToList();
    }

    // Listing organizations reads and validates the whole working database, so a caller that already has the list passes it.
    private string OutlookHeldResponse(
        string systemId,
        Dictionary<string, object> extra,
        string[] knownOrganizations = null
    )
    {
        string[] organizations =
            knownOrganizations
            ?? ((object[])json.DeserializeObject(ListOrganizations(systemId)))
                .Select(value => Convert.ToString(value))
                .ToArray();
        string[] fields = { "id", "reason", "detail", "filename", "code", "organization", "sender", "receivedUtc" };
        var held = ReadOutlookHeld(systemId)
            .Select(entry => fields.ToDictionary(field => field, field => (object)Convert.ToString(entry[field])))
            .ToList();
        var response = new Dictionary<string, object> { { "held", held }, { "organizations", organizations } };
        if (extra != null)
            foreach (var pair in extra)
                response[pair.Key] = pair.Value;
        return json.Serialize(response);
    }

    private void DeleteOutlookHold(string directory, string id)
    {
        foreach (string extension in new[] { ".pdf", ".json" })
        {
            string path = Path.Combine(directory, id + extension);
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    // Works out the name a correction would copy to and checks it against recorded documents, before RootLock.
    // Returns null when the request is not valid or the hold's files are gone; the locked path then reports why.
    // Any other error is kept in Failure, so the locked path reports the real cause instead of saying the
    // attachment changed.
    private OutlookHeldNameCheck OutlookHeldCheckRecordedName(
        string systemId,
        string id,
        string organization,
        string filename
    )
    {
        var check = new OutlookHeldNameCheck();
        string metaPath = null,
            pdfPath = null,
            chosen = null,
            heldName = null;
        try
        {
            if (!OutlookHeldId.IsMatch(id))
                return null;
            string directory = OutlookHeldDirectory(systemId);
            metaPath = Path.Combine(directory, id + ".json");
            pdfPath = Path.Combine(directory, id + ".pdf");
            if (!File.Exists(metaPath) || !File.Exists(pdfPath))
                return null;
            var held = json.DeserializeObject(File.ReadAllText(metaPath, Encoding.UTF8)) as Dictionary<string, object>;
            if (held == null || !held.ContainsKey("filename"))
                return null;
            if (OutlookHeldNameCheckForTests != null)
                OutlookHeldNameCheckForTests(systemId);
            chosen = ((object[])json.DeserializeObject(ListOrganizations(systemId)))
                .Select(value => Convert.ToString(value))
                .FirstOrDefault(value =>
                    String.Equals(value, (organization ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                );
            if (chosen == null)
                return null;
            heldName = Convert.ToString(held["filename"]);
            if (filename.Trim().Length > 0)
                check.Corrected = ValidOutlookIntakeFilename(filename, chosen);
            else
                try
                {
                    check.Corrected = ValidOutlookIntakeFilename(
                        OutlookIntakeCorrectedFilename(heldName, chosen),
                        chosen
                    );
                }
                catch (InvalidDataException)
                {
                    // Not rejected yet: a copy name of an open request keeps its own name below.
                    check.Corrected = null;
                }
            check.Sha256 = Sha256Bytes(File.ReadAllBytes(pdfPath));
        }
        catch (InvalidDataException)
        {
            // A filename the locked path also rejects, with its own message.
            return null;
        }
        catch (Exception error)
        {
            // A not-found error means the hold went away meanwhile only when its own files are gone; the locked
            // path then says it no longer needs attention. A not-found error from anywhere else (for example
            // listing organizations) is kept like any other failure.
            if (
                (error is FileNotFoundException || error is DirectoryNotFoundException)
                && metaPath != null
                && (!File.Exists(metaPath) || !File.Exists(pdfPath))
            )
                return null;
            return new OutlookHeldNameCheck { Failure = error };
        }
        // Unreadable records name no recorded document, as when Check Outlook copies a new attachment.
        OutlookRecordedIndex recordedIndex = OutlookRecordedEvidence(systemId, TimeSpan.Zero);
        // A copy name of an open request for the chosen organization keeps its name when none was typed: its (ORG)
        // part is the copy-name part, which the organization token rewrite would change (St_Louis to St._Louis).
        check.KeptName = filename.Trim().Length == 0 && OutlookSaarKeepsHeldName(recordedIndex, heldName, chosen);
        if (check.KeptName)
            check.Corrected = heldName;
        else if (check.Corrected == null)
        {
            // A filename the locked path also rejects, with its own message.
            SaveOutlookRecordedCache(systemId, recordedIndex);
            return null;
        }
        check.Match = OutlookRecordedSameName(recordedIndex, check.Sha256, check.Corrected);
        // The same open SAAR request check as a new attachment, from the same read of the working database.
        check.SaarCopyOf = OutlookSaarCopyOwner(recordedIndex, check.Sha256);
        check.SaarNamed = OutlookSaarCopyNamed(recordedIndex, check.Corrected);
        SaveOutlookRecordedCache(systemId, recordedIndex);
        return check;
    }

    /// <summary>
    /// GET lists the Needs Attention attachments. POST {id, organization, filename?, forUser?}
    /// copies one to organization intake; POST {id, organization, override:true} copies a
    /// same-name hold under its own name for Sync review (a correction to a recorded name with
    /// different or uncomparable content turns the hold into a same-name hold instead of copying
    /// it); POST {id, dismiss:true} removes one;
    /// POST {dismissAll:true, reason?} removes every one (of that reason).
    /// </summary>
    public string OutlookIntakeHeld(string systemId, string method, byte[] body)
    {
        if (method == "GET")
            return OutlookHeldResponse(systemId, null);
        Dictionary<string, object> request;
        try
        {
            request =
                json.DeserializeObject(Encoding.UTF8.GetString(body ?? new byte[0])) as Dictionary<string, object>;
        }
        catch (Exception error)
        {
            throw new InvalidDataException("The Needs Attention request is not valid JSON.", error);
        }
        if (request == null)
            throw new InvalidDataException("The Needs Attention request is empty.");
        Func<string, string> text = key =>
            request.ContainsKey(key) && request[key] != null ? Convert.ToString(request[key]) : "";
        Func<string, bool> flag = key => request.ContainsKey(key) && request[key] is bool && (bool)request[key];
        // Reading the records (and maybe a recorded zip on the shared folder) happens before RootLock. A slow share
        // still holds up other storage work for this system: outlook-held waits in the per-system storage queue
        // (LauncherPolicy.StorageActionRequiresSerialization). The locked path trusts it only for the same name and
        // content.
        OutlookHeldNameCheck nameCheck =
            flag("dismissAll") || flag("dismiss")
                ? null
                : OutlookHeldCheckRecordedName(systemId, text("id"), text("organization"), text("filename"));
        lock (RootLock(systemId))
        {
            string directory = OutlookHeldDirectory(systemId);
            if (flag("dismissAll"))
            {
                string reason = text("reason");
                List<Dictionary<string, object>> targets = ReadOutlookHeld(systemId)
                    .Where(entry => reason.Length == 0 || Convert.ToString(entry["reason"]) == reason)
                    .ToList();
                foreach (var entry in targets)
                    DeleteOutlookHold(directory, Convert.ToString(entry["id"]));
                AppendAudit(
                    systemId,
                    "OUTLOOK INTAKE NEEDS ATTENTION CLEARED: "
                        + targets.Count
                        + " held attachments dismissed"
                        + (reason.Length > 0 ? " (" + CleanLine(reason, 20) + ")" : "")
                        + "; none copied to organization intake; no user record changed"
                );
                return OutlookHeldResponse(
                    systemId,
                    new Dictionary<string, object> { { "dismissedCount", targets.Count } }
                );
            }
            string id = text("id");
            if (!OutlookHeldId.IsMatch(id))
                throw new InvalidDataException("The Needs Attention request does not identify an attachment.");
            string metaPath = Path.Combine(directory, id + ".json"),
                pdfPath = Path.Combine(directory, id + ".pdf");
            if (!File.Exists(metaPath))
                throw new FileNotFoundException(
                    "That attachment no longer needs attention. Check Outlook again to refresh the list."
                );
            var held = (Dictionary<string, object>)json.DeserializeObject(File.ReadAllText(metaPath, Encoding.UTF8));
            string filename = Convert.ToString(held["filename"]),
                sender = Convert.ToString(held["sender"]),
                heldReason = held.ContainsKey("reason") ? Convert.ToString(held["reason"]) : OutlookHoldOrganization;
            if (flag("dismiss"))
            {
                DeleteOutlookHold(directory, id);
                AppendAudit(
                    systemId,
                    "OUTLOOK INTAKE HELD ATTACHMENT DISMISSED: "
                        + CleanLine(filename, 180)
                        + " from "
                        + CleanLine(sender, 254)
                        + " ("
                        + heldReason
                        + "); not copied to organization intake; no user record changed"
                );
                return OutlookHeldResponse(systemId, new Dictionary<string, object> { { "dismissed", filename } });
            }
            if (heldReason == OutlookHoldInvalid || !File.Exists(pdfPath))
                throw new InvalidOperationException(
                    "This attachment cannot be used as evidence. Dismiss it and ask the sender for a PDF."
                );
            string[] organizations = ((object[])json.DeserializeObject(ListOrganizations(systemId)))
                .Select(value => Convert.ToString(value))
                .ToArray();
            string chosen = organizations.FirstOrDefault(value =>
                String.Equals(value, text("organization").Trim(), StringComparison.OrdinalIgnoreCase)
            );
            if (chosen == null)
                throw new InvalidDataException("Choose an organization that exists in this information system.");
            byte[] bytes = File.ReadAllBytes(pdfPath);
            if (!String.Equals(Sha256Bytes(bytes), Convert.ToString(held["sha256"]), StringComparison.Ordinal))
                throw new InvalidDataException(
                    "The held attachment changed on disk after it was copied from Outlook. Dismiss it and check Outlook again."
                );
            bool copyForReview = flag("override");
            if (copyForReview && (heldReason != OutlookHoldSameName || text("filename").Trim().Length > 0))
                throw new InvalidOperationException(
                    "Copy for Review is only for an attachment held because a recorded document has the same name, and it keeps that name."
                );
            // A held copy name of an open request for this organization keeps its name (checked before RootLock).
            string corrected =
                text("filename").Trim().Length > 0 ? ValidOutlookIntakeFilename(text("filename"), chosen)
                : nameCheck != null && nameCheck.Failure == null && nameCheck.KeptName ? filename
                : ValidOutlookIntakeFilename(OutlookIntakeCorrectedFilename(filename, chosen), chosen);
            // A corrected name gets the same recorded-name check as a new attachment; only Copy for Review passes it.
            // The request passed every check above, so an error from the earlier name check is reported as itself.
            if (nameCheck != null && nameCheck.Failure != null)
                ExceptionDispatchInfo.Capture(nameCheck.Failure).Throw();
            if (
                nameCheck == null
                || !String.Equals(nameCheck.Corrected, corrected, StringComparison.Ordinal)
                || !String.Equals(nameCheck.Sha256, Sha256Bytes(bytes), StringComparison.Ordinal)
            )
                throw new InvalidOperationException(
                    "The attachment changed while its name was being checked against recorded documents. Try again."
                );
            OutlookRecordedNameMatch sameName = nameCheck.Match;
            // A converted hold keeps its first reason and chosen user, so later audit lines still show them.
            string originalReason = held.ContainsKey("originalReason")
                    ? CleanLine(Convert.ToString(held["originalReason"]), 20)
                    : "",
                forUser = CleanLine(text("forUser"), 200);
            if (forUser.Length == 0 && held.ContainsKey("forUser"))
                forUser = CleanLine(Convert.ToString(held["forUser"]), 200);
            if (sameName != null && sameName.Same)
                throw new InvalidOperationException(
                    "This exact PDF is already recorded for "
                        + sameName.Label
                        + " as "
                        + corrected
                        + ". Nothing needs to be copied; Dismiss it."
                );
            if (nameCheck.SaarCopyOf != null)
                throw new InvalidOperationException(
                    "This exact PDF is already a copy on the SAAR request for "
                        + nameCheck.SaarCopyOf
                        + ". Nothing needs to be copied; Dismiss it."
                );
            if (
                sameName != null
                && !copyForReview
                && (
                    heldReason != OutlookHoldSameName
                    || !String.Equals(corrected, filename, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                // Any other hold (sender, filename, organization, conflict) whose correct name is a recorded one
                // becomes a same-name hold under that name, so the operator can still choose Copy for Review.
                if (originalReason.Length == 0 && heldReason != OutlookHoldSameName)
                    held["originalReason"] = heldReason;
                if (forUser.Length > 0)
                    held["forUser"] = forUser;
                held["reason"] = OutlookHoldSameName;
                held["detail"] = CleanLine(OutlookSameNameDetail(sameName), 400);
                held["filename"] = corrected;
                held["code"] = CleanLine(OutlookIntakeOrganizationCode(corrected) ?? "", 100);
                held["organization"] = chosen;
                AtomicWrite(metaPath, Encoding.UTF8.GetBytes(json.Serialize(held)));
                AppendAudit(
                    systemId,
                    "OUTLOOK INTAKE HELD ATTACHMENT MOVED TO SAME NAME: "
                        + CleanLine(filename, 180)
                        + " from "
                        + CleanLine(sender, 254)
                        + " ("
                        + heldReason
                        + (originalReason.Length > 0 ? ", originally " + originalReason : "")
                        + ")"
                        + (forUser.Length > 0 ? "; accepted for " + forUser : "")
                        + "; held as "
                        + corrected
                        + " because a recorded document for "
                        + CleanLine(sameName.Label, 100)
                        + " has that name; not copied to organization intake; no user record changed"
                );
                return OutlookHeldResponse(systemId, null, organizations);
            }
            if (sameName != null && !copyForReview)
                throw new InvalidOperationException(
                    (
                        sameName.Compared
                            ? "A different PDF named " + corrected + " is already recorded for " + sameName.Label + "."
                            : "A PDF named "
                                + corrected
                                + " is already recorded for "
                                + sameName.Label
                                + ", and the recorded copy could not be read to compare them."
                    ) + " Correct the name if it is a new document, choose Copy for Review, or Dismiss it."
                );
            if (sameName == null && copyForReview)
                throw new InvalidOperationException(
                    "No recorded document is named "
                        + corrected
                        + " any more. Choose Correct to copy it to organization intake."
                );
            // A copy attachment name of an open SAAR request waits in the local New SAARs folder, not for Sync.
            bool newSaars = nameCheck.SaarNamed && !copyForReview;
            string waitingIn = newSaars ? "waiting in " + OutlookNewSaarsName(chosen) : "waiting for Sync",
                destination = Path.Combine(OutlookIntakeDestination(systemId, chosen, newSaars), corrected);
            bool alreadyWaiting = false;
            if (File.Exists(destination))
            {
                if (
                    !String.Equals(
                        Sha256Bytes(File.ReadAllBytes(destination)),
                        Sha256Bytes(bytes),
                        StringComparison.Ordinal
                    )
                )
                    throw new InvalidOperationException(
                        newSaars
                            ? "A different file named "
                                + corrected
                                + " is already "
                                + waitingIn
                                + ". Handle it in SAAR Requests first, then try again."
                            : "A different file named "
                                + corrected
                                + " is already waiting for Sync in "
                                + chosen
                                + ". Run Sync first, then try again."
                    );
                alreadyWaiting = true;
            }
            else
                AtomicWrite(destination, bytes);
            DeleteOutlookHold(directory, id);
            string outcome =
                alreadyWaiting ? "the same file was already " + waitingIn + " as " + corrected
                : newSaars ? "copied to " + OutlookNewSaarsName(chosen) + " as " + corrected + " for SAAR Requests"
                : "copied to organization intake as " + corrected + " for Sync review";
            if (copyForReview)
                AppendAudit(
                    systemId,
                    "OUTLOOK INTAKE COPIED DESPITE RECORDED NAME: "
                        + CleanLine(filename, 180)
                        + " from "
                        + CleanLine(sender, 254)
                        + (originalReason.Length > 0 ? " (originally " + originalReason + ")" : "")
                        + (forUser.Length > 0 ? "; accepted for " + forUser : "")
                        + "; "
                        + (
                            sameName.Compared
                                ? "content differs from the recorded version for "
                                : "the recorded version could not be compared for "
                        )
                        + sameName.Label
                        + "; "
                        + outcome
                        + "; no user record changed"
                );
            else
                AppendAudit(
                    systemId,
                    "OUTLOOK INTAKE CORRECTED BY OPERATOR: "
                        + CleanLine(filename, 180)
                        + " from "
                        + CleanLine(sender, 254)
                        + " ("
                        + heldReason
                        + (originalReason.Length > 0 ? ", originally " + originalReason : "")
                        + ")"
                        + (forUser.Length > 0 ? "; accepted for " + forUser : "")
                        + "; organization "
                        + chosen
                        + "; "
                        + outcome
                        + "; no user record changed"
                );
            var assigned = new Dictionary<string, object>
            {
                { "filename", corrected },
                { "organization", chosen },
                { "sender", sender },
                { "receivedUtc", Convert.ToString(held["receivedUtc"]) },
            };
            if (newSaars)
                assigned["newSaars"] = true;
            return OutlookHeldResponse(
                systemId,
                new Dictionary<string, object> { { "assigned", assigned } },
                organizations
            );
        }
    }
}
