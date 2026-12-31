using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The list of the files R.A.P.T.O.R. added to the system folder itself (System\Publication Receipts): one list file with
// its checksum file, which names a section file for each organization and the hash of each section. Commit adds to it, a
// Full Rescan reads it. A list or a checksum that cannot be read now is an error, never an empty list: Commit would
// write that back, and a Full Rescan would then ask about good files. A list that is torn, or that a stop left without
// its own checksum, proves no entry by itself. A section counts when it has the hash the list gives; every other entry
// is checked against its file.
internal sealed partial class PortableStorage
{
    private const string ReceiptListUnreadable =
        "The list of files that R.A.P.T.O.R. added to the system folder cannot be checked right now, so it was left as it is. Try again. ";

    private sealed class ReceiptList
    {
        // The list has its own checksum and a format this release knows, or the folder lists no list at all.
        public bool Proven;

        // The list says which section each organization has. False for a torn list and for the old format.
        public bool NamesSections;
        public readonly Dictionary<string, Dictionary<string, object>> References = new Dictionary<
            string,
            Dictionary<string, object>
        >(StringComparer.OrdinalIgnoreCase);

        // The entries of a list in the old format, which holds them itself.
        public object[] Items = new object[0];
    }

    private static string ReceiptListPath(string root)
    {
        return Path.Combine(root, SystemDirectoryName, PublicationDirectoryName, PublicationIndexFilename);
    }

    private static string ReceiptSectionFile(string organization)
    {
        return "published-" + Sha256(organization.ToUpperInvariant()).Substring(0, 20) + ".json";
    }

    private static IOException ReceiptListError(Exception error)
    {
        return new IOException(ReceiptListUnreadable + CleanLine(error.Message, 200), error);
    }

    // True only when a folder that can be listed shows that the file, or a folder above it, is not there. A folder that
    // cannot be listed now proves nothing.
    private static bool IsProvenGone(string root, string path)
    {
        string name = Path.GetFileName(path),
            folder = Path.GetDirectoryName(path),
            top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        try
        {
            return !Directory
                .EnumerateFiles(folder, name)
                .Any(item => String.Equals(Path.GetFileName(item), name, StringComparison.OrdinalIgnoreCase));
        }
        catch (DirectoryNotFoundException) { }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        while (folder.TrimEnd(Path.DirectorySeparatorChar).Length > top.Length)
        {
            string missing = Path.GetFileName(folder);
            folder = Path.GetDirectoryName(folder);
            try
            {
                return !Directory
                    .EnumerateDirectories(folder, missing)
                    .Any(item => String.Equals(Path.GetFileName(item), missing, StringComparison.OrdinalIgnoreCase));
            }
            catch (DirectoryNotFoundException) { }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        return false;
    }

    // The bytes of a file of the list; null when it is really gone, none when it is larger than such a file may be. Any
    // other failure is an error, after the retries every read of the system folder has.
    private static byte[] ReadReceiptFile(string root, string path, long limit)
    {
        try
        {
            return File.Exists(path) || !IsProvenGone(root, path) ? ReadAllBytesWithRetry(path, limit) : null;
        }
        catch (InvalidDataException)
        {
            return new byte[0];
        }
        catch (IOException error)
        {
            throw ReceiptListError(error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw ReceiptListError(error);
        }
    }

    private ReceiptList ReadReceiptList(string root)
    {
        string path = ReceiptListPath(root);
        var list = new ReceiptList();
        byte[] bytes = ReadReceiptFile(root, path, SyncIndexLimit),
            checksum = ReadReceiptFile(root, path + ".sha256", 1024);
        if (bytes == null)
        {
            list.Proven = list.NamesSections = checksum == null;
            return list;
        }
        string[] parts = Encoding
            .ASCII.GetString(checksum ?? new byte[0])
            .Trim()
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        bool proven =
            parts.Length == 2
            && String.Equals(parts[1], Path.GetFileName(path), StringComparison.Ordinal)
            && String.Equals(parts[0], Sha256Bytes(bytes), StringComparison.OrdinalIgnoreCase);
        try
        {
            Dictionary<string, object> envelope = ObjectDictionary(
                json.DeserializeObject(new UTF8Encoding(false, true).GetString(bytes))
            );
            object format;
            envelope.TryGetValue("storageFormat", out format);
            if (String.Equals(format as string, PublicationIndexStorageFormat, StringComparison.Ordinal))
            {
                foreach (Dictionary<string, object> reference in ReceiptReferences(ObjectArray(envelope["shards"])))
                    list.References[
                        ValidOrganizationName(Convert.ToString(reference["organization"], CultureInfo.InvariantCulture))
                    ] = reference;
                list.NamesSections = true;
            }
            else if (Convert.ToInt32(envelope["version"], CultureInfo.InvariantCulture) == PublicationIndexVersion)
            {
                list.Items = ObjectArray(envelope["items"]).Where(item => ReceiptOrganization(item) != null).ToArray();
                LoadPublishedEvidenceItems(
                    list.Items,
                    null,
                    new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase)
                );
            }
            else
                return list;
            list.Proven = proven;
        }
        catch (Exception error)
        {
            // Not the JSON of a list: torn.
            if (error is OutOfMemoryException)
                throw;
        }
        return list;
    }

    // The organization of an entry, or null when its path is in none: no file has such an entry.
    private static string ReceiptOrganization(object item)
    {
        try
        {
            return PublicationOrganization(MapField(ObjectDictionary(item), "path"));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    // Throws when one of them is no reference to a section file.
    private static List<Dictionary<string, object>> ReceiptReferences(object[] sections)
    {
        if (sections.Length > 1000)
            throw new InvalidDataException("The list names too many sections.");
        return sections
            .Select(value =>
            {
                Dictionary<string, object> reference = ObjectDictionary(value);
                string file = Convert.ToString(reference["file"], CultureInfo.InvariantCulture);
                ValidOrganizationName(Convert.ToString(reference["organization"], CultureInfo.InvariantCulture));
                if (
                    !String.Equals(file, Path.GetFileName(file), StringComparison.Ordinal)
                    || !file.StartsWith("published-", StringComparison.Ordinal)
                    || !file.EndsWith(".json", StringComparison.Ordinal)
                    || !IsSha256(Convert.ToString(reference["sha256"], CultureInfo.InvariantCulture))
                )
                    throw new InvalidDataException("The list names a section that is not valid.");
                return reference;
            })
            .ToList();
    }

    // For the removal of a leftover copy (IsRedundantCopy): only a whole list in the current format can prove that a file
    // has no entry.
    private bool ReceiptListIsWhole(string root)
    {
        try
        {
            ReceiptList list = ReadReceiptList(root);
            return list.Proven && list.NamesSections && File.Exists(ReceiptListPath(root));
        }
        catch (IOException)
        {
            return false;
        }
    }

    // The entries of the section when it has the hash the list gives, else null.
    private Dictionary<string, Dictionary<string, object>> ProvenReceipts(
        string root,
        Dictionary<string, object> reference
    )
    {
        var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        string path = ReceiptSectionPath(root, Convert.ToString(reference["file"], CultureInfo.InvariantCulture));
        try
        {
            LoadPublishedEvidenceShard(Path.GetDirectoryName(Path.GetDirectoryName(path)), reference, result);
            return result;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException error)
        {
            if ((error is FileNotFoundException || error is DirectoryNotFoundException) && IsProvenGone(root, path))
                return null;
            throw ReceiptListError(error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw ReceiptListError(error);
        }
    }

    private static string ReceiptSectionPath(string root, string file)
    {
        return Path.Combine(Path.GetDirectoryName(ReceiptListPath(root)), PublicationIndexShardDirectoryName, file);
    }

    private object[] UnprovenReceipts(string root, Dictionary<string, object> reference)
    {
        string organization;
        return UnprovenReceipts(root, MapField(reference, "file"), out organization);
    }

    // What a section file says, without any proof: its organization ("" when it cannot be told) and its entries.
    private object[] UnprovenReceipts(string root, string file, out string organization)
    {
        organization = "";
        byte[] bytes = ReadReceiptFile(root, ReceiptSectionPath(root, file), SyncIndexLimit);
        if (bytes == null)
            return new object[0];
        try
        {
            Dictionary<string, object> section = ObjectDictionary(
                json.DeserializeObject(new UTF8Encoding(false, true).GetString(bytes))
            );
            organization = ValidOrganizationName(
                Convert.ToString(section["organization"], CultureInfo.InvariantCulture)
            );
            return ObjectArray(section["items"]);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            return new object[0];
        }
    }

    // The entries among items that belong to the organization and describe a file as it is now, each checked by size and
    // SHA-256. keepUnread is for a reader that writes nothing: it keeps the entry of a file that cannot be read now.
    private Dictionary<string, Dictionary<string, object>> CheckedReceipts(
        string root,
        string organization,
        object[] items,
        bool keepUnread
    )
    {
        var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        foreach (object value in items)
        {
            var single = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                LoadPublishedEvidenceItems(new[] { value }, organization, single);
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException)
                    throw;
            }
            foreach (KeyValuePair<string, Dictionary<string, object>> item in single)
                try
                {
                    long size,
                        modified;
                    string hash = ListedFileHash(root, item.Key, out size, out modified);
                    if (
                        hash == null
                        || size != Convert.ToInt64(item.Value["size"], CultureInfo.InvariantCulture)
                        || !SamePath(hash, MapField(item.Value, "sha256"))
                    )
                        continue;
                    item.Value["lastModifiedUnixMs"] = modified;
                    result[item.Key] = item.Value;
                }
                catch (IOException)
                {
                    if (!keepUnread)
                        throw;
                    result[item.Key] = item.Value;
                }
        }
        return result;
    }

    // The SHA-256, size and time of a file that the list or the records name; null when it is really gone, or when the
    // name leads out of the system folder. A file that cannot be read now is an error, never a file to leave out.
    private static string ListedFileHash(string root, string relative, out long size, out long modified)
    {
        size = modified = 0;
        string path;
        try
        {
            path = SafeRelativePath(root, relative);
        }
        catch (Exception error)
        {
            if (error is IOException && !(error is PathTooLongException))
                throw ReceiptListError(error);
            return null;
        }
        try
        {
            if (!File.Exists(path) && IsProvenGone(root, path))
                return null;
            var info = new FileInfo(path);
            string hash = FileHashWithRetry(path, Int64.MaxValue).ToLowerInvariant();
            info.Refresh();
            size = info.Length;
            modified = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            return hash;
        }
        catch (IOException error)
        {
            throw ReceiptListError(error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw ReceiptListError(error);
        }
    }
}
