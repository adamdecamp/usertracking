using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    // The sections Commit has to write before it adds its own entries: none when the list has its checksum, all of an
    // old-format list, else those that the list does not prove. repair gets what was made again.
    private Dictionary<string, Dictionary<string, Dictionary<string, object>>> ReceiptSectionsToWrite(
        string root,
        ReceiptList list,
        Dictionary<string, object> database,
        ReceiptRepair repair
    )
    {
        var sections = new Dictionary<string, Dictionary<string, Dictionary<string, object>>>(
            StringComparer.OrdinalIgnoreCase
        );
        var unproven = new Dictionary<string, object[]>(StringComparer.OrdinalIgnoreCase);
        if (list.Proven)
        {
            foreach (
                IGrouping<string, object> group in list.Items.GroupBy(
                    ReceiptOrganization,
                    StringComparer.OrdinalIgnoreCase
                )
            )
                LoadPublishedEvidenceItems(
                    group.ToArray(),
                    group.Key,
                    sections[group.Key] = new Dictionary<string, Dictionary<string, object>>(
                        StringComparer.OrdinalIgnoreCase
                    )
                );
            return sections;
        }
        foreach (KeyValuePair<string, Dictionary<string, object>> reference in list.References)
            if (ProvenReceipts(root, reference.Value) == null)
                unproven[reference.Key] = UnprovenReceipts(root, reference.Value);
        HashSet<string> unlisted = AddUnlistedReceipts(root, list, unproven);
        // A torn list names no organization, and a torn section does not say whose it is: the records do.
        foreach (string organization in RecordOrganizations(database))
            if (
                !list.References.ContainsKey(organization)
                && !unproven.ContainsKey(organization)
                && (!list.NamesSections || unlisted.Contains(ReceiptSectionFile(organization)))
            )
                unproven[organization] = new object[0];
        foreach (KeyValuePair<string, object[]> item in unproven)
        {
            int leftOut = repair.LeftOut.Count;
            Dictionary<string, Dictionary<string, object>> records = RebuildPublishedEvidenceRecords(
                root,
                item.Key,
                database,
                item.Value,
                repair
            );
            if (
                records.Count > 0
                || item.Value.Length > 0
                || list.References.ContainsKey(item.Key)
                || repair.LeftOut.Count > leftOut
            )
                repair.Organizations.Add(item.Key);
            if (records.Count > 0)
                sections[item.Key] = records;
            else
                list.References.Remove(item.Key);
        }
        return sections;
    }

    // The entries of an organization Commit adds to, made again when its section does not have the hash the list gives.
    private Dictionary<string, Dictionary<string, object>> ReceiptsOf(
        string root,
        ReceiptList list,
        string organization,
        Dictionary<string, object> database,
        ReceiptRepair repair
    )
    {
        Dictionary<string, object> reference;
        if (!list.References.TryGetValue(organization, out reference))
            return new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Dictionary<string, object>> records = ProvenReceipts(root, reference);
        if (records != null)
            return records;
        repair.Organizations.Add(organization);
        return RebuildPublishedEvidenceRecords(root, organization, database, UnprovenReceipts(root, reference), repair);
    }

    // Each at most 300 characters, which is what a background Commit keeps of a warning.
    private static IEnumerable<string> ReceiptRepairWarnings(ReceiptRepair repair)
    {
        const string list = "the list of files that R.A.P.T.O.R. added to the system folder";
        Func<int, string> number = count => count.ToString(CultureInfo.InvariantCulture);
        string names = String.Join(", ", repair.Organizations);
        if (names.Length > 90)
            names = number(repair.Organizations.Count) + " organization(s)";
        yield return "T"
            + list.Substring(1)
            + " was damaged or out of date for "
            + names
            + ". It was made again from "
            + number(repair.Entries - repair.Kept.Count)
            + " checked file(s). The repair changed no Document and no record.";
        if (repair.LeftOut.Count > 0)
            yield return number(repair.LeftOut.Count)
                + " file(s) that changed or cannot be checked on this computer were left out of "
                + list
                + ". A Full Rescan may ask about them.";
        if (repair.Kept.Count > 0)
            yield return number(repair.Kept.Count)
                + " file(s) that cannot be checked on this computer kept their entries in "
                + list
                + ".";
    }

    // Adds the entries of sections the list does not name, and those of an old-format list, to unproven. Returns the names
    // of the section files the list does not name.
    private HashSet<string> AddUnlistedReceipts(string root, ReceiptList list, Dictionary<string, object[]> unproven)
    {
        var listed = new HashSet<string>(
            list.References.Values.Select(reference => MapField(reference, "file")),
            StringComparer.OrdinalIgnoreCase
        );
        var unlisted = new HashSet<string>(
            ReceiptSectionFiles(root).Where(file => !listed.Contains(file)),
            StringComparer.OrdinalIgnoreCase
        );
        var found = new List<KeyValuePair<string, object>>();
        foreach (string file in unlisted)
        {
            string organization;
            found.AddRange(
                UnprovenReceipts(root, file, out organization)
                    .Select(item => new KeyValuePair<string, object>(organization, item))
            );
        }
        found.AddRange(list.Items.Select(item => new KeyValuePair<string, object>(ReceiptOrganization(item), item)));
        foreach (var group in found.GroupBy(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase))
            if (!list.References.ContainsKey(group.Key))
                unproven[group.Key] = group.ToArray();
        return unlisted;
    }

    private static string[] ReceiptSectionFiles(string root)
    {
        string folder = Path.GetDirectoryName(ReceiptSectionPath(root, "section"));
        try
        {
            return Directory.EnumerateFiles(folder, "published-*.json").Select(Path.GetFileName).ToArray();
        }
        catch (IOException error)
        {
            if (error is DirectoryNotFoundException && IsProvenGone(root, Path.Combine(folder, "section")))
                return new string[0];
            throw ReceiptListError(error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw ReceiptListError(error);
        }
    }

    private static void AddReceipts(
        Dictionary<string, Dictionary<string, object>> receipts,
        Dictionary<string, Dictionary<string, object>> added
    )
    {
        foreach (KeyValuePair<string, Dictionary<string, object>> item in added)
            receipts[item.Key] = item.Value;
    }

    // The organizations whose folders the files of the records are in.
    private static HashSet<string> RecordOrganizations(Dictionary<string, object> database)
    {
        object users = null;
        if (database != null)
            database.TryGetValue("users", out users);
        return new HashSet<string>(
            ObjectArray(users ?? new object[0])
                .Select(ObjectDictionary)
                .Where(user => user.ContainsKey("artifacts"))
                .SelectMany(user => ObjectArray(user["artifacts"]))
                .Select(ReceiptOrganization)
                .Where(organization => organization != null),
            StringComparer.OrdinalIgnoreCase
        );
    }

    // True when the file with that SHA-256 is the Document the record is about: the file itself or the PDF in its ZIP has
    // the recorded SHA-256. A record of an older release may give none; then only an earlier entry can say otherwise.
    private static bool IsRecordedFile(string root, string relative, string hash, string recorded, bool contradicted)
    {
        if (String.IsNullOrEmpty(recorded))
            return !contradicted;
        if (SamePath(hash, recorded))
            return true;
        if (!relative.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return SamePath(EvidencePdfSha256(SafeRelativePath(root, relative)), recorded);
        }
        // Not a ZIP with one PDF in it.
        catch (InvalidDataException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
        catch (IOException error)
        {
            throw ListedFileError(relative, error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw ListedFileError(relative, error);
        }
    }

    // The entries of an organization made again: the earlier ones that still describe their file, then one for every
    // other Document of the records whose file is still the recorded one. A file that was replaced outside R.A.P.T.O.R.
    // gets none, so a Full Rescan asks about it. One that cannot be read now is an error.
    private Dictionary<string, Dictionary<string, object>> RebuildPublishedEvidenceRecords(
        string root,
        string organization,
        Dictionary<string, object> database,
        object[] earlier,
        ReceiptRepair repair
    )
    {
        Dictionary<string, Dictionary<string, object>> records = CheckedReceipts(root, organization, earlier, repair);
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        object users = null;
        if (database != null)
            database.TryGetValue("users", out users);
        foreach (object rawUser in ObjectArray(users ?? new object[0]))
        {
            Dictionary<string, object> user = ObjectDictionary(rawUser);
            if (!user.ContainsKey("artifacts"))
                continue;
            foreach (object rawArtifact in ObjectArray(user["artifacts"]))
            {
                Dictionary<string, object> artifact = ObjectDictionary(rawArtifact);
                string relative = artifact.ContainsKey("path")
                    ? Convert.ToString(artifact["path"], CultureInfo.InvariantCulture).Replace('\\', '/')
                    : "";
                if (String.IsNullOrWhiteSpace(relative))
                    continue;
                try
                {
                    if (
                        !String.Equals(
                            PublicationOrganization(relative),
                            organization,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        continue;
                }
                catch (InvalidDataException)
                {
                    continue;
                }
                if (records.ContainsKey(relative))
                    continue;
                long size,
                    modified;
                string hash = ListedFileHash(root, relative, out size, out modified);
                if (hash == null)
                    continue;
                if (
                    hash.Length == 0
                    || !IsRecordedFile(
                        root,
                        relative,
                        hash,
                        MapField(artifact, "sha256"),
                        repair.LeftOut.Contains(relative)
                    )
                )
                {
                    repair.LeftOut.Add(relative);
                    continue;
                }
                records[relative] = new Dictionary<string, object>
                {
                    {
                        "operationKey",
                        Sha256("recovered-publish-file-v1\n" + relative.ToUpperInvariant() + "\n" + hash)
                    },
                    { "path", relative },
                    { "size", size },
                    { "lastModifiedUnixMs", modified },
                    { "sha256", hash },
                    { "publishedAtUtc", now },
                    { "publishedBy", actor },
                    { "recovered", true },
                };
            }
        }
        repair.LeftOut.ExceptWith(records.Keys);
        repair.Entries += records.Count;
        return records;
    }
}
