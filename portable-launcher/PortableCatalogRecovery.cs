using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

internal sealed partial class PortableStorage
{
    private const int CatalogHeadsVersion = 1;
    private const long CatalogHeadsLimit = 256L * 1024;

    private sealed class CatalogRecoveryHead
    {
        public string File;
        public string Sha256;
        public string SavedAtUtc;
    }

    private static string CatalogRecoveryDirectory(string root)
    {
        string path = Path.Combine(root, SystemDirectoryName, "Database Catalogs");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CatalogHeadsPath(string root)
    {
        return Path.Combine(CatalogRecoveryDirectory(root), "catalog-heads.json");
    }

    private CatalogRecoveryHead CaptureCatalogRecoveryHead(string root, string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath))
                return null;
            byte[] bytes = ReadAllBytesWithRetry(manifestPath, ManifestLimit);
            string hash = Sha256Bytes(bytes),
                expected = ReadManifestChecksumHash(manifestPath, false);
            if (!String.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
                return null;
            return PersistCatalogRecoveryCopy(root, bytes, hash);
        }
        catch
        {
            return null;
        }
    }

    private CatalogRecoveryHead PersistCatalogRecoveryCopy(string root, byte[] bytes, string hash)
    {
        if (!IsSha256(hash) || !String.Equals(hash, Sha256Bytes(bytes), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A catalog recovery copy failed SHA-256 validation.");
        string file = "catalog-" + hash.ToLowerInvariant() + ".json",
            path = Path.Combine(CatalogRecoveryDirectory(root), file);
        if (!File.Exists(path) || !String.Equals(TryFileHash(path), hash, StringComparison.OrdinalIgnoreCase))
            AtomicWrite(path, bytes);
        return new CatalogRecoveryHead
        {
            File = file,
            Sha256 = hash.ToLowerInvariant(),
            SavedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        };
    }

    private void CommitCatalogRecoveryHeads(
        string root,
        byte[] currentBytes,
        string currentHash,
        CatalogRecoveryHead previous,
        string journal = null
    )
    {
        CatalogRecoveryHead current = PersistCatalogRecoveryCopy(root, currentBytes, currentHash);
        CatalogRecoveryHead priorCurrent = null;
        string headsPath = CatalogHeadsPath(root);
        try
        {
            // Asked only when the caller knows no earlier records.
            if (previous == null && File.Exists(headsPath))
            {
                Dictionary<string, object> existing = ObjectDictionary(
                        json.DeserializeObject(ReadText(headsPath, CatalogHeadsLimit))
                    ),
                    head = existing.ContainsKey("current") && existing["current"] != null
                        ? ObjectDictionary(existing["current"])
                        : null;
                if (head != null)
                    priorCurrent = ParseCatalogHead(head);
            }
        }
        catch { }
        if (previous == null)
            previous = priorCurrent;
        var value = new Dictionary<string, object>
        {
            { "version", CatalogHeadsVersion },
            { "updatedAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            { "current", CatalogHeadObject(current) },
            {
                "previous",
                previous == null || String.Equals(previous.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : CatalogHeadObject(previous)
            },
        };
        byte[] headsBytes = Encoding.UTF8.GetBytes(json.Serialize(value));
        AtomicReplace(headsPath, headsBytes, journal);
        AtomicWrite(
            headsPath + ".sha256",
            Encoding.ASCII.GetBytes(Sha256Bytes(headsBytes) + "  " + Path.GetFileName(headsPath) + Environment.NewLine)
        );
        foreach (
            string stale in Directory
                .EnumerateFiles(CatalogRecoveryDirectory(root), "catalog-*.json", SearchOption.TopDirectoryOnly)
                .Where(path =>
                    !String.Equals(Path.GetFileName(path), "catalog-heads.json", StringComparison.OrdinalIgnoreCase)
                    && !String.Equals(Path.GetFileName(path), current.File, StringComparison.OrdinalIgnoreCase)
                    && (
                        previous == null
                        || !String.Equals(Path.GetFileName(path), previous.File, StringComparison.OrdinalIgnoreCase)
                    )
                )
                .ToArray()
        )
            TryDelete(stale);
    }

    private void EnsureCatalogRecoveryHeads(string root, string manifestPath)
    {
        byte[] bytes = ReadAllBytesWithRetry(manifestPath, ManifestLimit);
        string hash = Sha256Bytes(bytes),
            headsPath = CatalogHeadsPath(root);
        try
        {
            if (File.Exists(headsPath))
            {
                byte[] headsBytes = ReadAllBytesWithRetry(headsPath, CatalogHeadsLimit);
                Dictionary<string, object> heads = ObjectDictionary(
                    json.DeserializeObject(Encoding.UTF8.GetString(headsBytes))
                );
                CatalogRecoveryHead current = ParseCatalogHead(ObjectDictionary(heads["current"]));
                string currentPath = Path.Combine(CatalogRecoveryDirectory(root), current.File);
                // A stop between the heads and their checksum leaves the checksum of the heads before.
                if (
                    String.Equals(current.Sha256, hash, StringComparison.OrdinalIgnoreCase)
                    && ReadText(headsPath + ".sha256", 1024)
                        .StartsWith(Sha256Bytes(headsBytes) + " ", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(currentPath)
                    && String.Equals(TryFileHash(currentPath), hash, StringComparison.OrdinalIgnoreCase)
                )
                    return;
            }
        }
        catch { }
        // The heads are behind: a save or a restore stopped before them. Records that are damaged are no earlier records.
        CommitCatalogRecoveryHeads(root, bytes, hash, IntactEarlierHead(root, hash));
    }

    private static Dictionary<string, object> CatalogHeadObject(CatalogRecoveryHead head)
    {
        return new Dictionary<string, object>
        {
            { "file", head.File },
            { "sha256", head.Sha256 },
            { "savedAtUtc", head.SavedAtUtc },
        };
    }

    private static CatalogRecoveryHead ParseCatalogHead(Dictionary<string, object> value)
    {
        string file = Convert.ToString(value["file"], CultureInfo.InvariantCulture),
            hash = Convert.ToString(value["sha256"], CultureInfo.InvariantCulture),
            saved = Convert.ToString(value["savedAtUtc"], CultureInfo.InvariantCulture);
        DateTime parsed;
        if (
            String.IsNullOrWhiteSpace(file)
            || Path.GetFileName(file) != file
            || !file.StartsWith("catalog-", StringComparison.Ordinal)
            || !file.EndsWith(".json", StringComparison.Ordinal)
            || !IsSha256(hash)
            || !DateTime.TryParse(saved, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed)
        )
            throw new InvalidDataException("A catalog recovery head is invalid.");
        return new CatalogRecoveryHead
        {
            File = file,
            Sha256 = hash.ToLowerInvariant(),
            SavedAtUtc = saved,
        };
    }

    // The section files the current and the earlier catalog name. Throws when the heads or a copy they name
    // cannot be read, so that nothing is pruned that time.
    private HashSet<string> CatalogRecoveryShardFiles(string root)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string headsPath = CatalogHeadsPath(root);
        if (!File.Exists(headsPath))
            return result;
        const string folder = ManifestShardDirectoryName + "/";
        Dictionary<string, object> heads = ObjectDictionary(
            json.DeserializeObject(ReadText(headsPath, CatalogHeadsLimit))
        );
        foreach (string key in new[] { "current", "previous" })
        {
            if (!heads.ContainsKey(key) || heads[key] == null)
                continue;
            CatalogRecoveryHead head = ParseCatalogHead(ObjectDictionary(heads[key]));
            string path = Path.Combine(CatalogRecoveryDirectory(root), head.File);
            if (FileIsAbsent(path))
                continue;
            byte[] bytes = ReadAllBytesWithRetry(path, ManifestLimit);
            if (!String.Equals(Sha256Bytes(bytes), head.Sha256, StringComparison.OrdinalIgnoreCase))
                continue;
            Dictionary<string, object> catalog = ObjectDictionary(
                json.DeserializeObject(Encoding.UTF8.GetString(bytes))
            );
            if (!catalog.ContainsKey("userShards"))
                continue;
            foreach (object shardValue in ObjectArray(catalog["userShards"]))
            {
                Dictionary<string, object> shard = ObjectDictionary(shardValue);
                string file = Convert.ToString(shard["file"], CultureInfo.InvariantCulture);
                if (file.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                    file = file.Substring(folder.Length);
                if (Path.GetFileName(file) == file)
                    result.Add(file);
            }
        }
        return result;
    }

    public string ReadCatalogRecoveryStatus(string systemId)
    {
        // Between the late heads and their checksum they do not fit each other (PortableCommitLate.cs).
        lock (lateCopiesGate)
            return CatalogRecoveryStatus(systemId);
    }

    private string CatalogRecoveryStatus(string systemId)
    {
        lock (RootLock(systemId))
        {
            string root = Root(systemId),
                path = CatalogHeadsPath(root);
            if (!File.Exists(path))
                return "{\"available\":false,\"current\":null,\"previous\":null}";
            byte[] bytes = ReadAllBytesWithRetry(path, CatalogHeadsLimit);
            string checksumPath = path + ".sha256",
                actual = Sha256Bytes(bytes),
                expected = File.Exists(checksumPath)
                    ? ReadText(checksumPath, 1024)
                        .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault()
                    : "";
            if (!String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The catalog recovery heads failed their SHA-256 integrity check.");
            Dictionary<string, object> value = ObjectDictionary(json.DeserializeObject(Encoding.UTF8.GetString(bytes)));
            if (Convert.ToInt32(value["version"], CultureInfo.InvariantCulture) != CatalogHeadsVersion)
                throw new InvalidDataException("The catalog recovery heads version is unsupported.");
            CatalogRecoveryHead current = ParseCatalogHead(ObjectDictionary(value["current"]));
            string manifest = SystemFilePath(root, ManifestFilename);
            if (HeadsAreBehind(manifest, current))
            {
                string inUse = ReadManifestChecksumHash(manifest, true);
                value["previous"] = value["current"];
                value["current"] = CatalogHeadObject(
                    new CatalogRecoveryHead
                    {
                        File = "catalog-" + inUse + ".json",
                        Sha256 = inUse,
                        SavedAtUtc = Convert.ToString(value["updatedAtUtc"], CultureInfo.InvariantCulture),
                    }
                );
            }
            value["available"] = true;
            value["automaticRollback"] = false;
            return json.Serialize(value);
        }
    }

    // expectedSha256: the earlier records the operator confirmed, or null. When a first try wrote them and then
    // stopped, trying again finishes that restore; without this it would bring back the records it replaced.
    public string RestorePreviousCatalog(string systemId, string expectedSha256 = null)
    {
        lock (RootLock(systemId))
        {
            string root = Root(systemId),
                manifest = SystemFile(root, ManifestFilename),
                headsPath = CatalogHeadsPath(root);
            FinishRecordsJournals(root, manifest);
            string[] leftJournals = StorageJournalPaths(root);
            if (!File.Exists(headsPath))
                throw new InvalidDataException("No catalog recovery history is available.");
            Dictionary<string, object> heads = ObjectDictionary(
                json.DeserializeObject(ReadText(headsPath, CatalogHeadsLimit))
            );
            CatalogRecoveryHead current = ParseCatalogHead(ObjectDictionary(heads["current"]));
            string storedMinimum;
            byte[] inUse =
                IsSha256(expectedSha256) && File.Exists(manifest)
                    ? ReadAllBytesWithRetry(manifest, ManifestLimit)
                    : null;
            if (inUse != null && String.Equals(Sha256Bytes(inUse), expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                // The bytes are the confirmed ones, so only the sections are checked; the checksum file may be an old one.
                Dictionary<string, object> restored = ReadEarlierRecords(root, inUse, out storedMinimum);
                WriteManifestChecksum(manifest, expectedSha256.ToLowerInvariant());
                EnsureCatalogRecoveryHeads(root, manifest);
                RemoveRecordsJournals(root, leftJournals);
                SetLocalChangesAside(systemId);
                RestartLocalCopy(systemId, restored, expectedSha256, "RESTORE EARLIER RECORDS");
                return RestoredCatalogResult(expectedSha256.ToLowerInvariant());
            }
            bool behind = HeadsAreBehind(manifest, current);
            if (!behind && (!heads.ContainsKey("previous") || heads["previous"] == null))
                throw new InvalidDataException("No previous catalog is available to restore.");
            CatalogRecoveryHead previous = behind ? current : ParseCatalogHead(ObjectDictionary(heads["previous"]));
            if (
                IsSha256(expectedSha256)
                && !String.Equals(expectedSha256, previous.Sha256, StringComparison.OrdinalIgnoreCase)
            )
                throw new InvalidDataException(
                    "The earlier records are not the ones you confirmed any more. Nothing was changed. Open the Recovery Center again."
                );
            string source = Path.Combine(CatalogRecoveryDirectory(root), previous.File);
            byte[] bytes = ReadAllBytesWithRetry(source, ManifestLimit);
            if (!String.Equals(Sha256Bytes(bytes), previous.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The previous catalog failed its SHA-256 integrity check.");
            Dictionary<string, object> logical = ReadEarlierRecords(root, bytes, out storedMinimum),
                replaced = File.Exists(manifest) ? RecordsBeforeRestore(root, manifest) : null;
            if (replaced != null)
                CreateSnapshot(SupportDirectory(root, "backup"), replaced, true);
            SetLocalChangesAside(systemId);
            CatalogRecoveryHead kept =
                replaced != null
                    ? CaptureCatalogRecoveryHead(root, manifest)
                    : IntactEarlierHead(root, previous.Sha256);
            string transaction = BeginTransaction(
                root,
                "manifest-write",
                manifest,
                manifest,
                TryFileHash(manifest),
                previous.Sha256
            );
            FailAfter("restore-before-write");
            AtomicReplace(manifest, bytes, transaction);
            // A backup that still waits has the records of before, which were backed up above.
            DropWaitingBackup(systemId);
            FailAfter("manifest-write-before-checksum");
            WriteManifestChecksum(manifest, previous.Sha256, transaction);
            CommitCatalogRecoveryHeads(root, bytes, previous.Sha256, kept, transaction);
            SaveLocalManifestCache(root, json.Serialize(logical), previous.Sha256, storedMinimum);
            CompleteTransaction(transaction);
            RemoveRecordsJournals(root, leftJournals);
            RestartLocalCopy(systemId, logical, previous.Sha256, "RESTORE EARLIER RECORDS");
            return RestoredCatalogResult(previous.Sha256);
        }
    }

    private string RestoredCatalogResult(string sha256)
    {
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "restored", true },
                { "manifestSha256", sha256 },
                { "restoredAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            }
        );
    }

    // The records Restore Earlier Records brings back. Normally the heads name the records in use as current. When
    // they are one save behind (a save that stopped, or a restore by an older release), their current records are the
    // earlier ones. The records in use are known by their checksum file, also when they are damaged.
    private static bool HeadsAreBehind(string manifestPath, CatalogRecoveryHead current)
    {
        string inUse;
        try
        {
            inUse = ReadManifestChecksumHash(manifestPath, true);
        }
        catch (InvalidDataException)
        {
            return false;
        }
        return IsSha256(inUse) && !String.Equals(inUse, current.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    // The newest records the heads name, other than exceptSha256, that can still be read completely. Kept as the
    // earlier records when a restore replaces damaged ones; null when there are none.
    private CatalogRecoveryHead IntactEarlierHead(string root, string exceptSha256)
    {
        string headsPath = CatalogHeadsPath(root);
        if (!File.Exists(headsPath))
            return null;
        byte[] bytes = ReadAllBytesWithRetry(headsPath, CatalogHeadsLimit);
        foreach (string key in new[] { "current", "previous" })
            try
            {
                object value;
                Dictionary<string, object> heads = ObjectDictionary(
                    json.DeserializeObject(Encoding.UTF8.GetString(bytes))
                );
                if (!heads.TryGetValue(key, out value) || value == null)
                    continue;
                CatalogRecoveryHead head = ParseCatalogHead(ObjectDictionary(value));
                string path = Path.Combine(CatalogRecoveryDirectory(root), head.File),
                    storedMinimum;
                if (String.Equals(head.Sha256, exceptSha256, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                    continue;
                byte[] catalog = ReadAllBytesWithRetry(path, ManifestLimit);
                if (!String.Equals(Sha256Bytes(catalog), head.Sha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                ReadDatabaseManifest(root, Encoding.UTF8.GetString(catalog), out storedMinimum);
                return head;
            }
            catch (Exception error)
            {
                if (error is IOException || error is UnauthorizedAccessException || error is OutOfMemoryException)
                    throw;
            }
        return null;
    }

    private Dictionary<string, object> ReadEarlierRecords(string root, byte[] bytes, out string storedMinimum)
    {
        try
        {
            return ReadDatabaseManifest(root, Encoding.UTF8.GetString(bytes), out storedMinimum);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException(EarlierRecordsDamaged + error.Message, error);
        }
    }
}
