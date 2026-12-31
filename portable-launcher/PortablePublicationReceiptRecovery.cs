using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    // The sections Commit has to write before it adds its own entries: none when the list has its checksum, all of an
    // old-format list, else those that the list does not prove. repaired gets each organization whose entries were made
    // again, with their number.
    private Dictionary<string, Dictionary<string, Dictionary<string, object>>> ReceiptSectionsToWrite(
        string root,
        ReceiptList list,
        Dictionary<string, object> database,
        Dictionary<string, int> repaired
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
            Dictionary<string, Dictionary<string, object>> records = RebuildPublishedEvidenceRecords(
                root,
                item.Key,
                database,
                item.Value
            );
            if (records.Count > 0 || item.Value.Length > 0 || list.References.ContainsKey(item.Key))
                repaired[item.Key] = records.Count;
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
        Dictionary<string, int> repaired
    )
    {
        Dictionary<string, object> reference;
        if (!list.References.TryGetValue(organization, out reference))
            return new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Dictionary<string, object>> records = ProvenReceipts(root, reference);
        if (records != null)
            return records;
        records = RebuildPublishedEvidenceRecords(root, organization, database, UnprovenReceipts(root, reference));
        repaired[organization] = records.Count;
        return records;
    }

    private static string ReceiptRepairWarning(Dictionary<string, int> repaired)
    {
        return "The list of files that R.A.P.T.O.R. added to the system folder was damaged or out of date for "
            + String.Join(", ", repaired.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            + ". It was made again from "
            + repaired.Values.Sum().ToString(CultureInfo.InvariantCulture)
            + " checked file(s). The repair changed no Document and no record.";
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

    // The entries of an organization made again: the earlier ones that still describe their file, then one for every
    // other file the records name. Only a file that is really gone is left out; one that cannot be read now is an error.
    private Dictionary<string, Dictionary<string, object>> RebuildPublishedEvidenceRecords(
        string root,
        string organization,
        Dictionary<string, object> database,
        object[] earlier
    )
    {
        Dictionary<string, Dictionary<string, object>> records = CheckedReceipts(root, organization, earlier, false);
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        if (database == null || !database.ContainsKey("users"))
            return records;
        foreach (object rawUser in ObjectArray(database["users"]))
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
        return records;
    }
}
