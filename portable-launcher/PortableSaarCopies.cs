using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The copies of a SAAR request's DD 2875: the form RAPTOR pre-filled, then each copy a signer returned. They are kept
/// as 01.pdf, 02.pdf and so on, each with a .sha256 sidecar, in System\SAAR In Progress\&lt;request id&gt;\ of the
/// protected local copy, and Session Commit publishes them to the same folder in the system folder
/// (PortableSaarCopiesLocal.cs) until Close Out files the completed SAAR as evidence. Sync never scans System\, so a
/// copy in progress is never read as evidence.
/// </summary>
internal sealed partial class PortableStorage
{
    internal const string SaarInProgressDirectoryName = "SAAR In Progress";
    internal const int SaarCopyLimit = 50;

    internal static string ValidSaarRequestId(string requestId)
    {
        if (
            requestId == null
            || !Regex.IsMatch(requestId, "^[A-Za-z0-9][A-Za-z0-9-]{0,99}$", RegexOptions.CultureInvariant)
        )
            throw new InvalidDataException("The SAAR request ID is invalid.");
        return requestId;
    }

    /// <summary>A request's copy folder in the system folder. Reading never creates folders there.</summary>
    private string SaarRequestDirectory(string systemId, string requestId)
    {
        return Path.Combine(
            SupportDirectoryPath(Root(systemId), SaarInProgressDirectoryName),
            ValidSaarRequestId(requestId)
        );
    }

    private static bool SaarCopyName(string name)
    {
        return name != null && Regex.IsMatch(name, @"^[0-9]{2}\.pdf$", RegexOptions.CultureInvariant);
    }

    /// <summary>Checks a request for a SAAR copy attachment, with the SHA-256 its request recorded if given, before Outlook is started.</summary>
    internal static void ValidateSaarCopyReference(
        string requestId,
        string filename,
        string attachmentName,
        string sha256 = null
    )
    {
        ValidSaarRequestId(requestId);
        if (!String.IsNullOrEmpty(sha256) && !IsSha256(sha256))
            throw new InvalidDataException("The SAAR copy SHA-256 is invalid.");
        if (!SaarCopyName(filename))
            throw new InvalidDataException("The SAAR copy name is invalid.");
        if (
            String.IsNullOrWhiteSpace(attachmentName)
            || attachmentName.Length > 180
            || !attachmentName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || !String.Equals(SafePart(attachmentName, 180), attachmentName, StringComparison.Ordinal)
        )
            throw new InvalidDataException("The SAAR attachment name is invalid.");
    }

    /// <summary>
    /// Stages a stored SAAR copy, checked against its SHA-256, for an Outlook draft under the name the operator sees. In
    /// Full Access the local copy is attached when it matches the SHA-256 the request recorded (ReadSaarFile).
    /// </summary>
    public string StageOutlookSaarCopyAttachment(
        string systemId,
        string requestId,
        string filename,
        string attachmentName,
        string sha256 = null
    )
    {
        ValidateSaarCopyReference(requestId, filename, attachmentName, sha256);
        return StageOutlookAttachmentBytes(ReadSaarFile(systemId, requestId, filename, sha256), attachmentName);
    }

    /// <summary>Most SAAR copies one Outlook draft attaches, and their combined size, so one draft per organization stays sendable.</summary>
    internal const int OutlookSaarCopyLimit = 25;
    internal const long OutlookSaarCopyBytesLimit = 50L * 1024 * 1024;

    /// <summary>
    /// The SAAR copies an Outlook draft attaches, as request ID, copy name, attachment name and the SHA-256 the request
    /// recorded: one copy (saarRequest, saarFile, saarAttachmentName, saarSha256) or a list (saarCopies of request, file,
    /// name, sha256), never both. Each is checked before Outlook starts, and attachment names must differ so no copy
    /// replaces another in the draft.
    /// </summary>
    internal static string[][] OutlookSaarCopyReferences(Dictionary<string, object> request)
    {
        Func<Dictionary<string, object>, string, string> text = (item, key) =>
            item.ContainsKey(key) ? Convert.ToString(item[key], CultureInfo.InvariantCulture) ?? "" : "";
        bool single =
            text(request, "saarRequest").Length > 0
            || text(request, "saarFile").Length > 0
            || text(request, "saarAttachmentName").Length > 0;
        var references = new List<string[]>();
        if (request.ContainsKey("saarCopies"))
        {
            object[] list = request["saarCopies"] as object[];
            if (single || list == null || list.Length == 0 || list.Length > OutlookSaarCopyLimit)
                throw new InvalidDataException(
                    "The SAAR copy list is invalid. A draft attaches 1 to "
                        + OutlookSaarCopyLimit.ToString(CultureInfo.InvariantCulture)
                        + " SAAR copies."
                );
            foreach (object value in list)
            {
                var item = value as Dictionary<string, object>;
                if (item == null)
                    throw new InvalidDataException("The SAAR copy list is invalid.");
                references.Add(new[] { text(item, "request"), text(item, "file"), text(item, "name"), text(item, "sha256") });
            }
        }
        else if (single)
            references.Add(
                new[]
                {
                    text(request, "saarRequest"),
                    text(request, "saarFile"),
                    text(request, "saarAttachmentName"),
                    text(request, "saarSha256"),
                }
            );
        foreach (string[] reference in references)
            ValidateSaarCopyReference(reference[0], reference[1], reference[2], reference[3]);
        if (
            references.Select(reference => reference[2]).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            != references.Count
        )
            throw new InvalidDataException("Each SAAR copy in a draft needs its own attachment name.");
        return references.ToArray();
    }

    /// <summary>Stages every SAAR copy for one draft, each checked against its SHA-256; removes what it staged if any copy fails or the total is too large.</summary>
    public string[] StageOutlookSaarCopyAttachments(string systemId, string[][] references)
    {
        var staged = new List<string>();
        long total = 0;
        try
        {
            foreach (string[] reference in references)
            {
                string path = StageOutlookSaarCopyAttachment(
                    systemId,
                    reference[0],
                    reference[1],
                    reference[2],
                    reference.Length > 3 ? reference[3] : null
                );
                staged.Add(path);
                total += new FileInfo(path).Length;
                if (total > OutlookSaarCopyBytesLimit)
                    throw new InvalidDataException(
                        "The SAAR copies for this draft exceed 50 MB together. Prepare fewer at a time."
                    );
            }
            return staged.ToArray();
        }
        catch
        {
            foreach (string path in staged)
            {
                try
                {
                    File.Delete(path);
                    Directory.Delete(Path.GetDirectoryName(path), false);
                }
                catch { }
            }
            throw;
        }
    }

    /// <summary>How long a copy folder is kept after its last write, so a copy stored moments ago is never removed.</summary>
    internal static readonly TimeSpan SaarCopyCleanupGrace = TimeSpan.FromHours(1);

    /// <summary>
    /// Runs only after a Commit has published the records file: removes the copies of requests that the database just
    /// published records as closed (the completed SAAR is filed as evidence) or cancelled. A folder whose request is
    /// open, or is not in the published record at all (for example a request another computer has not committed yet),
    /// is kept. The same Commit also tidies the local copies (CleanLocalSaarCopiesAfterCommit). Best effort: a failure
    /// is returned as a Commit warning and the folders are tried again at the next Commit.
    /// </summary>
    internal List<string> RemoveEndedSaarCopiesAfterCommit(string systemId, Dictionary<string, object> database)
    {
        CommitStep("documents");
        try
        {
            Dictionary<string, object> system = ObjectArray(database["systems"])
                .Select(value => value as Dictionary<string, object>)
                .FirstOrDefault(value =>
                    value != null
                    && String.Equals(
                        Convert.ToString(value["id"], CultureInfo.InvariantCulture),
                        systemId,
                        StringComparison.Ordinal
                    )
                );
            if (system == null)
                return new List<string>();
            var warnings = new List<string>();
            CleanLocalSaarCopiesAfterCommit(systemId, database, warnings);
            if (!system.ContainsKey("saarRequests"))
                return warnings;
            var ended = new HashSet<string>(
                ObjectArray(system["saarRequests"])
                    .Select(value => value as Dictionary<string, object>)
                    .Where(value =>
                        value != null
                        && !String.Equals(
                            Convert.ToString(value["status"], CultureInfo.InvariantCulture),
                            "open",
                            StringComparison.Ordinal
                        )
                    )
                    .Select(value => Convert.ToString(value["id"], CultureInfo.InvariantCulture)),
                StringComparer.Ordinal
            );
            var failures = new List<string>();
            if (ended.Count > 0)
                RemoveEndedSaarCopyFolders(systemId, ended, DateTime.UtcNow - SaarCopyCleanupGrace, failures);
            if (failures.Count > 0)
                warnings.Add(
                    "Some copies of ended SAAR requests could not be removed from System\\"
                        + SaarInProgressDirectoryName
                        + "; RAPTOR tries again at a later Commit. "
                        + CleanLine(String.Join("; ", failures.Take(5)), 300)
                );
            return warnings;
        }
        catch (Exception error)
        {
            return new List<string>
            {
                "The copies of ended SAAR requests could not be removed from System\\"
                    + SaarInProgressDirectoryName
                    + "; RAPTOR tries again at a later Commit. "
                    + CleanLine(error.Message, 300),
            };
        }
    }

    /// <summary>
    /// Removes each request folder named in ended whose files were all written before the cutoff; returns how many went.
    /// Each folder is removed on its own: one that cannot be removed (for example a copy open on another computer) is
    /// added to failures and the rest are still tried. Every folder removed, wholly or in part, is audited, also when a
    /// later folder fails. PDFs go before their .sha256 sidecars, so a partial removal never leaves a PDF unverifiable.
    /// </summary>
    internal int RemoveEndedSaarCopyFolders(string systemId, ISet<string> ended, DateTime cutoffUtc, List<string> failures)
    {
        lock (RootLock(systemId))
        {
            string parent = Path.Combine(Root(systemId), SystemDirectoryName, SaarInProgressDirectoryName);
            if (!Directory.Exists(parent))
                return 0;
            var removed = new List<string>();
            var partly = new List<string>();
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(parent).ToArray())
                {
                    string id = Path.GetFileName(directory);
                    if (
                        !Regex.IsMatch(id, "^[A-Za-z0-9][A-Za-z0-9-]{0,99}$", RegexOptions.CultureInvariant)
                        || !ended.Contains(id)
                    )
                        continue;
                    int deleted = 0;
                    try
                    {
                        string[] files = Directory.GetFiles(directory);
                        if (!RemovableSaarCopyFolder(directory, files, cutoffUtc))
                            continue;
                        foreach (
                            string file in files.OrderBy(file =>
                                file.EndsWith(".sha256", StringComparison.Ordinal) ? 1 : 0
                            )
                        )
                        {
                            File.Delete(file);
                            deleted++;
                        }
                        Directory.Delete(directory, false);
                        removed.Add(id);
                    }
                    catch (Exception error)
                    {
                        if (deleted > 0)
                            partly.Add(id);
                        failures.Add(id + ": " + CleanLine(error.Message, 200));
                    }
                }
            }
            finally
            {
                if (removed.Count > 0 || partly.Count > 0)
                    AppendAudit(systemId, SaarCopiesRemovedAudit(removed, partly));
            }
            return removed.Count;
        }
    }

    /// <summary>True when the folder holds only stored copies and their sidecars, all written before the cutoff.</summary>
    private static bool RemovableSaarCopyFolder(string directory, string[] files, DateTime cutoffUtc)
    {
        if (
            Directory.GetDirectories(directory).Length > 0
            || files.Any(file =>
                !SaarCopyName(Path.GetFileName(file))
                && !(
                    Path.GetFileName(file).EndsWith(".pdf.sha256", StringComparison.Ordinal)
                    && SaarCopyName(Path.GetFileName(file).Substring(0, Path.GetFileName(file).Length - 7))
                )
            )
        )
            return false;
        return new DirectoryInfo(directory).LastWriteTimeUtc < cutoffUtc
            && files.All(file => File.GetLastWriteTimeUtc(file) < cutoffUtc);
    }

    private static string SaarCopiesRemovedAudit(List<string> removed, List<string> partly)
    {
        string line =
            "SAAR COPIES REMOVED: "
            + removed.Count.ToString(CultureInfo.InvariantCulture)
            + " ended request"
            + (removed.Count == 1 ? "" : "s")
            + " no longer open"
            + (removed.Count > 0 ? "; " + String.Join(", ", removed.Take(10)) : "")
            + (
                removed.Count > 10
                    ? " and " + (removed.Count - 10).ToString(CultureInfo.InvariantCulture) + " more"
                    : ""
            );
        if (partly.Count > 0)
            line +=
                "; partly removed, rest kept for a later Commit: "
                + String.Join(", ", partly.Take(10))
                + (
                    partly.Count > 10
                        ? " and " + (partly.Count - 10).ToString(CultureInfo.InvariantCulture) + " more"
                        : ""
                );
        return line;
    }

}
