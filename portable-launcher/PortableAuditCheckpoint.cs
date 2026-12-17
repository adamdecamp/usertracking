using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// This Windows user's protected checkpoint of the shared audit chain, kept outside the shared folder. Moved out of
// PortableStorage.cs when appends stopped reading every daily audit file from the share.
//
// Every append goes to the newest day's file, and older days' files never change once their day has passed. So an
// append lists the audit folder once and reads the length and modification time of the newest file only; older files'
// values are remembered in the checkpoint. A file added or removed, or a newest file that changed, means the whole
// chain is verified again. A change to an older file is caught by complete verification, which runs on Verify, in the
// Audit Log viewer and Operators list, at startup when a file differs, and before any append or last-logon read once
// the last complete verification is 7 days old.
internal sealed partial class PortableStorage
{
    // Called with "list:<folder>" for each listing of the daily audit files and "stat:<filename>" for each daily file
    // whose length and modification time are read from the share, so a test can count what an append reads.
    internal static Action<string> AuditShareProbeForTests { get; set; }

    private sealed class AuditFileStamp
    {
        public string Name;
        public long Length;
        public long ModifiedUnixMs;
    }

    private static byte[] AuditCheckpointEntropy()
    {
        return Encoding.UTF8.GetBytes("RAPTOR verified audit checkpoint v1");
    }

    private static string[] ListAuditFiles(string directory)
    {
        Action<string> probe = AuditShareProbeForTests;
        if (probe != null)
            probe("list:" + directory);
        try
        {
            return Directory
                .EnumerateFiles(directory, "audit-*.jsonl", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return new string[0];
        }
    }

    private static AuditFileStamp StampAuditFile(string path)
    {
        Action<string> probe = AuditShareProbeForTests;
        if (probe != null)
            probe("stat:" + Path.GetFileName(path));
        var info = new FileInfo(path);
        return new AuditFileStamp
        {
            Name = info.Name,
            Length = info.Length,
            ModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
        };
    }

    private static AuditFileStamp FindAuditStamp(AuditState state, string path)
    {
        string name = Path.GetFileName(path);
        if (state.FileStamps != null)
            foreach (AuditFileStamp stamp in state.FileStamps)
                if (String.Equals(stamp.Name, name, StringComparison.Ordinal))
                    return stamp;
        return null;
    }

    private static bool AuditFileKnown(AuditState state, string path)
    {
        return state.FileStamps == null ? File.Exists(path) : FindAuditStamp(state, path) != null;
    }

    /// <summary>Appends entries to one daily file under the audit lock and remembers its new length and time.</summary>
    private static void AppendAuditEntries(AuditState state, string path, byte[] bytes)
    {
        AuditFileStamp known = FindAuditStamp(state, path);
        AppendAuditBytes(path, bytes, known == null ? -1 : known.Length);
        if (state.FileStamps == null)
            return;
        // The entries are already written, so a failed read of the new length and time must not fail the action; a
        // retry would write them twice. Forgetting the stamps skips saving the checkpoint, and the saved one no longer
        // matches the newest file, so the next action verifies the whole chain.
        AuditFileStamp after;
        try
        {
            after = StampAuditFile(path);
        }
        catch (IOException)
        {
            state.FileStamps = null;
            return;
        }
        catch (UnauthorizedAccessException)
        {
            state.FileStamps = null;
            return;
        }
        state.FileStamps.Remove(known);
        state.FileStamps.Add(after);
        state.FileStamps.Sort((left, right) => String.CompareOrdinal(left.Name, right.Name));
    }

    private AuditState VerifyAuditChainIncrementalWithRetry(string directory)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                AuditState cached = ReadAuditCheckpoint(directory, false);
                if (cached != null && AuditFullVerificationRecent(cached, DateTimeOffset.UtcNow))
                {
                    cached.Incremental = true;
                    return cached;
                }
                return VerifyAuditChain(directory);
            }
            catch (IOException)
            {
                if (attempt >= 2)
                    throw;
                Thread.Sleep(75 * (attempt + 1));
            }
        }
    }

    private void SaveAuditCheckpoint(string directory, AuditState state)
    {
        try
        {
            string root = Path.GetDirectoryName(Path.GetDirectoryName(directory));
            // Without the files the state was verified against there is nothing safe to remember; the next action then
            // verifies the whole chain.
            if (String.IsNullOrWhiteSpace(root) || state.FileStamps == null)
                return;
            var files = new List<object>();
            foreach (AuditFileStamp stamp in state.FileStamps)
                files.Add(
                    new Dictionary<string, object>
                    {
                        { "name", stamp.Name },
                        { "length", stamp.Length },
                        { "modifiedUnixMs", stamp.ModifiedUnixMs },
                    }
                );
            var envelope = new Dictionary<string, object>
            {
                { "version", AuditCheckpointVersion },
                { "verifiedAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                {
                    "fullVerifiedAtUtc",
                    state.Incremental
                        ? state.FullVerifiedAtUtc ?? ""
                        : DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                },
                { "entries", state.Entries },
                { "filesCount", state.Files },
                { "legacyFiles", state.LegacyFiles },
                { "headHash", state.HeadHash },
                { "anchorHash", state.AnchorHash ?? AuditGenesisHash },
                { "anchoredEntries", state.AnchoredEntries },
                { "firstTimestamp", state.FirstTimestamp ?? "" },
                { "lastTimestamp", state.LastTimestamp ?? "" },
                { "lastLogonActor", state.LastLogonActor ?? "" },
                { "lastLogonTimestamp", state.LastLogonTimestamp ?? "" },
                { "lastLogonAccessMode", state.LastLogonAccessMode ?? "" },
                { "lastLogonActionCount", state.LastLogonActionCount },
                { "lastLogonSyncActions", state.LastLogonSyncActions },
                { "lastLogonUserChanges", state.LastLogonUserChanges },
                { "lastLogonEvidenceActions", state.LastLogonEvidenceActions },
                { "lastLogonReportActions", state.LastLogonReportActions },
                { "lastLogonAdministrativeActions", state.LastLogonAdministrativeActions },
                { "files", files.ToArray() },
            };
            byte[] clear = Encoding.UTF8.GetBytes(json.Serialize(envelope)),
                encrypted = ProtectedData.Protect(clear, AuditCheckpointEntropy(), DataProtectionScope.CurrentUser);
            AtomicWrite(
                Path.Combine(LocalPerformanceCacheDirectory(root, "Audit"), LocalAuditCheckpointFilename),
                encrypted
            );
        }
        catch { }
    }

    /// <summary>
    /// Returns the checkpoint when it still matches the share, or null. statAll reads every daily file's length and
    /// modification time (startup); otherwise only the newest file is read and older files' remembered values are kept.
    /// </summary>
    private AuditState ReadAuditCheckpoint(string directory, bool statAll)
    {
        string path = null;
        try
        {
            string root = Path.GetDirectoryName(Path.GetDirectoryName(directory));
            if (String.IsNullOrWhiteSpace(root))
                return null;
            path = Path.Combine(LocalPerformanceCacheDirectory(root, "Audit"), LocalAuditCheckpointFilename);
            if (!File.Exists(path) || new FileInfo(path).Length <= 0 || new FileInfo(path).Length > 10L * 1024 * 1024)
                return null;
            byte[] clear = UnprotectAuditCheckpoint(path, File.ReadAllBytes(path));
            Dictionary<string, object> envelope = ObjectDictionary(
                json.DeserializeObject(new UTF8Encoding(false, true).GetString(clear))
            );
            if (Convert.ToInt32(envelope["version"], CultureInfo.InvariantCulture) != AuditCheckpointVersion)
                return null;
            object[] cachedFiles = ObjectArray(envelope["files"]);
            string[] current = ListAuditFiles(directory);
            if (cachedFiles.Length != current.Length)
                return null;
            var stamps = new List<AuditFileStamp>(current.Length);
            for (int index = 0; index < current.Length; index++)
            {
                Dictionary<string, object> cached = ObjectDictionary(cachedFiles[index]);
                var remembered = new AuditFileStamp
                {
                    Name = Convert.ToString(cached["name"], CultureInfo.InvariantCulture),
                    Length = Convert.ToInt64(cached["length"], CultureInfo.InvariantCulture),
                    ModifiedUnixMs = Convert.ToInt64(cached["modifiedUnixMs"], CultureInfo.InvariantCulture),
                };
                if (!String.Equals(remembered.Name, Path.GetFileName(current[index]), StringComparison.Ordinal))
                    return null;
                if (statAll || index == current.Length - 1)
                {
                    AuditFileStamp found = StampAuditFile(current[index]);
                    if (found.Length != remembered.Length || found.ModifiedUnixMs != remembered.ModifiedUnixMs)
                        return null;
                }
                stamps.Add(remembered);
            }
            string headHash = Convert.ToString(envelope["headHash"], CultureInfo.InvariantCulture),
                firstTimestamp = Convert.ToString(envelope["firstTimestamp"], CultureInfo.InvariantCulture),
                lastTimestamp = Convert.ToString(envelope["lastTimestamp"], CultureInfo.InvariantCulture);
            if (!IsSha256(headHash))
                return null;
            DateTimeOffset instant;
            DateTimeOffset? parsedInstant =
                String.IsNullOrWhiteSpace(lastTimestamp) ? (DateTimeOffset?)null
                : DateTimeOffset.TryParse(
                    lastTimestamp,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out instant
                )
                    ? instant
                : (DateTimeOffset?)null;
            if (!String.IsNullOrWhiteSpace(lastTimestamp) && !parsedInstant.HasValue)
                return null;
            string anchorHash = Convert.ToString(envelope["anchorHash"], CultureInfo.InvariantCulture);
            if (!IsSha256(anchorHash))
                return null;
            return new AuditState
            {
                Entries = Convert.ToInt64(envelope["entries"], CultureInfo.InvariantCulture),
                Files = Convert.ToInt32(envelope["filesCount"], CultureInfo.InvariantCulture),
                LegacyFiles = Convert.ToInt32(envelope["legacyFiles"], CultureInfo.InvariantCulture),
                HeadHash = headHash.ToLowerInvariant(),
                AnchorHash = anchorHash.ToLowerInvariant(),
                AnchoredEntries = Convert.ToInt64(envelope["anchoredEntries"], CultureInfo.InvariantCulture),
                FirstTimestamp = String.IsNullOrWhiteSpace(firstTimestamp) ? null : firstTimestamp,
                LastTimestamp = String.IsNullOrWhiteSpace(lastTimestamp) ? null : lastTimestamp,
                LastInstant = parsedInstant,
                Incremental = true,
                FileStamps = stamps,
                FullVerifiedAtUtc = envelope.ContainsKey("fullVerifiedAtUtc")
                    ? EmptyToNull(Convert.ToString(envelope["fullVerifiedAtUtc"], CultureInfo.InvariantCulture))
                    : null,
                LastLogonActor = EmptyToNull(
                    Convert.ToString(envelope["lastLogonActor"], CultureInfo.InvariantCulture)
                ),
                LastLogonTimestamp = EmptyToNull(
                    Convert.ToString(envelope["lastLogonTimestamp"], CultureInfo.InvariantCulture)
                ),
                LastLogonAccessMode = EmptyToNull(
                    Convert.ToString(envelope["lastLogonAccessMode"], CultureInfo.InvariantCulture)
                ),
                LastLogonActionCount = Convert.ToInt32(envelope["lastLogonActionCount"], CultureInfo.InvariantCulture),
                LastLogonSyncActions = Convert.ToInt32(envelope["lastLogonSyncActions"], CultureInfo.InvariantCulture),
                LastLogonUserChanges = Convert.ToInt32(envelope["lastLogonUserChanges"], CultureInfo.InvariantCulture),
                LastLogonEvidenceActions = Convert.ToInt32(
                    envelope["lastLogonEvidenceActions"],
                    CultureInfo.InvariantCulture
                ),
                LastLogonReportActions = Convert.ToInt32(
                    envelope["lastLogonReportActions"],
                    CultureInfo.InvariantCulture
                ),
                LastLogonAdministrativeActions = Convert.ToInt32(
                    envelope["lastLogonAdministrativeActions"],
                    CultureInfo.InvariantCulture
                ),
            };
        }
        catch
        {
            if (!String.IsNullOrWhiteSpace(path))
                TryDelete(path);
            return null;
        }
    }
}
