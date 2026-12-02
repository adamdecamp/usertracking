using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The copies of a SAAR request's DD 2875: the form RAPTOR pre-filled, then each copy a signer returned. They live in
/// System\SAAR In Progress\&lt;request id&gt;\ as 01.pdf, 02.pdf and so on, each with a .sha256 sidecar, until Close Out
/// files the completed SAAR as evidence. Sync never scans System\, so a copy in progress is never read as evidence.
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

    private string SaarRequestDirectory(string systemId, string requestId, bool create)
    {
        string directory = Path.Combine(
            SupportDirectory(Root(systemId), SaarInProgressDirectoryName),
            ValidSaarRequestId(requestId)
        );
        if (create)
            Directory.CreateDirectory(directory);
        return directory;
    }

    private static bool SaarCopyName(string name)
    {
        return name != null && Regex.IsMatch(name, @"^[0-9]{2}\.pdf$", RegexOptions.CultureInvariant);
    }

    /// <summary>Stores the next copy of a request's form and returns its filename, SHA-256 and size.</summary>
    public string StoreSaarCopy(string systemId, string requestId, string expectedSha256, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0 || bytes.LongLength > SaarFormLimit)
            throw new InvalidDataException("The SAAR copy is empty or exceeds the 25 MB limit.");
        string hash = Sha256Bytes(bytes);
        if (!String.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The SAAR copy changed in transit. Try again.");
        using (var memory = new MemoryStream(bytes, false))
            ValidatePdfStream(memory, "SAAR copy.pdf", bytes.Length);
        lock (RootLock(systemId))
        {
            string directory = SaarRequestDirectory(systemId, requestId, true);
            int[] used = Directory
                .EnumerateFiles(directory, "*.pdf", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(SaarCopyName)
                .Select(name => Int32.Parse(name.Substring(0, 2), CultureInfo.InvariantCulture))
                .ToArray();
            int next = used.Length == 0 ? 1 : used.Max() + 1;
            if (next > SaarCopyLimit)
                throw new InvalidDataException(
                    "A SAAR request keeps at most " + SaarCopyLimit.ToString(CultureInfo.InvariantCulture) + " copies."
                );
            string filename = next.ToString("00", CultureInfo.InvariantCulture) + ".pdf",
                path = Path.Combine(directory, filename);
            AtomicWrite(path, bytes);
            try
            {
                AtomicWrite(path + ".sha256", Encoding.ASCII.GetBytes(hash + "  " + filename + "\n"));
            }
            catch
            {
                TryDelete(path);
                throw;
            }
            AppendAudit(
                systemId,
                "SAAR COPY STORED: request "
                    + requestId
                    + "; "
                    + SaarInProgressDirectoryName
                    + "\\"
                    + requestId
                    + "\\"
                    + filename
                    + "; SHA-256 "
                    + hash
            );
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "filename", filename },
                    { "sha256", hash },
                    { "size", bytes.Length },
                }
            );
        }
    }

    /// <summary>Checks a request for a SAAR copy attachment before Outlook is started.</summary>
    internal static void ValidateSaarCopyReference(string requestId, string filename, string attachmentName)
    {
        ValidSaarRequestId(requestId);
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

    /// <summary>Stages a stored SAAR copy, checked against its SHA-256, for an Outlook draft under the name the operator sees.</summary>
    public string StageOutlookSaarCopyAttachment(
        string systemId,
        string requestId,
        string filename,
        string attachmentName
    )
    {
        ValidateSaarCopyReference(requestId, filename, attachmentName);
        return StageOutlookAttachmentBytes(ReadSaarFile(systemId, requestId, filename), attachmentName);
    }

    /// <summary>Most SAAR copies one Outlook draft attaches, and their combined size, so one draft per organization stays sendable.</summary>
    internal const int OutlookSaarCopyLimit = 25;
    internal const long OutlookSaarCopyBytesLimit = 50L * 1024 * 1024;

    /// <summary>
    /// The SAAR copies an Outlook draft attaches, as request ID, copy name and attachment name: one copy
    /// (saarRequest, saarFile, saarAttachmentName) or a list (saarCopies of request, file, name), never both. Each is
    /// checked before Outlook starts, and attachment names must differ so no copy replaces another in the draft.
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
                references.Add(new[] { text(item, "request"), text(item, "file"), text(item, "name") });
            }
        }
        else if (single)
            references.Add(
                new[] { text(request, "saarRequest"), text(request, "saarFile"), text(request, "saarAttachmentName") }
            );
        foreach (string[] reference in references)
            ValidateSaarCopyReference(reference[0], reference[1], reference[2]);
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
                string path = StageOutlookSaarCopyAttachment(systemId, reference[0], reference[1], reference[2]);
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

    /// <summary>How long a copy folder with no open request is kept, so a copy stored just before its request is saved is never removed.</summary>
    internal static readonly TimeSpan SaarCopyCleanupGrace = TimeSpan.FromHours(1);

    /// <summary>
    /// Removes the copies of requests that are no longer open in the system's saved record: closed (the completed SAAR is
    /// filed as evidence), cancelled, or dropped from the list. Reads the open requests from the saved database itself,
    /// and removes nothing when the system is not found there.
    /// </summary>
    public string RemoveEndedSaarCopies(string systemId)
    {
        lock (RootLock(systemId))
        {
            string text = ReadWorkingManifest(systemId) ?? ReadManifest(systemId);
            Dictionary<string, object> system =
                text == null
                    ? null
                    : ObjectArray(ObjectDictionary(json.DeserializeObject(text))["systems"])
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
                return json.Serialize(new Dictionary<string, object> { { "removed", 0 } });
            object[] requests = system.ContainsKey("saarRequests")
                ? ObjectArray(system["saarRequests"])
                : new object[0];
            var open = new HashSet<string>(
                requests
                    .Select(value => value as Dictionary<string, object>)
                    .Where(value =>
                        value != null
                        && String.Equals(
                            Convert.ToString(value["status"], CultureInfo.InvariantCulture),
                            "open",
                            StringComparison.Ordinal
                        )
                    )
                    .Select(value => Convert.ToString(value["id"], CultureInfo.InvariantCulture)),
                StringComparer.Ordinal
            );
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "removed", RemoveSaarCopiesExcept(systemId, open, DateTime.UtcNow - SaarCopyCleanupGrace) },
                }
            );
        }
    }

    /// <summary>Removes each request folder not in open whose files were all written before the cutoff; returns how many went.</summary>
    internal int RemoveSaarCopiesExcept(string systemId, ISet<string> open, DateTime cutoffUtc)
    {
        lock (RootLock(systemId))
        {
            string parent = Path.Combine(Root(systemId), SystemDirectoryName, SaarInProgressDirectoryName);
            if (!Directory.Exists(parent))
                return 0;
            var removed = new List<string>();
            foreach (string directory in Directory.EnumerateDirectories(parent).ToArray())
            {
                string id = Path.GetFileName(directory);
                if (
                    !Regex.IsMatch(id, "^[A-Za-z0-9][A-Za-z0-9-]{0,99}$", RegexOptions.CultureInvariant)
                    || open.Contains(id)
                )
                    continue;
                string[] files = Directory.GetFiles(directory);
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
                    continue;
                if (
                    new DirectoryInfo(directory).LastWriteTimeUtc >= cutoffUtc
                    || files.Any(file => File.GetLastWriteTimeUtc(file) >= cutoffUtc)
                )
                    continue;
                foreach (string file in files)
                    File.Delete(file);
                Directory.Delete(directory, false);
                removed.Add(id);
            }
            if (removed.Count > 0)
                AppendAudit(
                    systemId,
                    "SAAR COPIES REMOVED: "
                        + removed.Count.ToString(CultureInfo.InvariantCulture)
                        + " ended request"
                        + (removed.Count == 1 ? "" : "s")
                        + " no longer open; "
                        + String.Join(", ", removed.Take(10))
                        + (
                            removed.Count > 10
                                ? " and " + (removed.Count - 10).ToString(CultureInfo.InvariantCulture) + " more"
                                : ""
                        )
                );
            return removed.Count;
        }
    }

    /// <summary>
    /// Reads the system's blank DD 2875 (no request) or one stored copy of a request, after checking it still matches the
    /// SHA-256 recorded when it was stored.
    /// </summary>
    public byte[] ReadSaarFile(string systemId, string requestId, string filename)
    {
        lock (RootLock(systemId))
        {
            if (String.IsNullOrEmpty(requestId))
            {
                Dictionary<string, object> status = SaarFormStatus(systemId);
                if (!Equals(status["configured"], true))
                    throw new InvalidDataException(
                        status.ContainsKey("problem")
                            ? Convert.ToString(status["problem"], CultureInfo.InvariantCulture)
                            : "Set up this system's DD 2875 form in System Tools first."
                    );
                byte[] blank = File.ReadAllBytes(SaarFormPath(systemId, SaarFormFilename));
                if (
                    !String.Equals(
                        Sha256Bytes(blank),
                        Convert.ToString(status["sha256"], CultureInfo.InvariantCulture),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    throw new InvalidDataException("The DD 2875 form changed while it was read. Try again.");
                return blank;
            }
            if (!SaarCopyName(filename))
                throw new InvalidDataException("The SAAR copy name is invalid.");
            string path = Path.Combine(SaarRequestDirectory(systemId, requestId, false), filename),
                sidecar = path + ".sha256";
            if (!File.Exists(path) || !File.Exists(sidecar))
                throw new FileNotFoundException("That SAAR copy is no longer in " + SaarInProgressDirectoryName + ".");
            if (new FileInfo(path).Length > SaarFormLimit)
                throw new InvalidDataException("The SAAR copy exceeds the 25 MB limit.");
            byte[] bytes = File.ReadAllBytes(path);
            string recorded = File.ReadAllText(sidecar, Encoding.ASCII).Split(' ')[0].Trim();
            if (!String.Equals(Sha256Bytes(bytes), recorded, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "The SAAR copy "
                        + requestId
                        + "\\"
                        + filename
                        + " changed after it was stored, so RAPTOR will not use it."
                );
            return bytes;
        }
    }
}
