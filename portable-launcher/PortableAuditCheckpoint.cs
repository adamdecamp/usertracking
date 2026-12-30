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
// append lists the audit folder once and reads the length and modification time of the newest file only (the length from
// the opened file); older files' values are remembered in the checkpoint.
//
// When another computer has added entries since the checkpoint was saved (the newest file is longer, or newer days'
// files follow it), an append checks the added entries only, as the continuation of the chain the checkpoint holds
// (TailAuditCheckpoint). That does not read the earlier part of the newest file again, so the checkpoint is then
// marked "history due". The mark is removed only by a complete verification. While it is set, a last-logon read and a
// Full Access start that makes the complete check make the complete verification first, exactly as they did before the
// mark existed. A fast start (PortableStartQuick.cs) checks the added entries only, as an append does, and saves no
// checkpoint: its background run then makes the complete verification.
//
// A newest file with the same length and only a new modification time is accepted the same way: nothing was added, so
// its content is not read, its new time is remembered and the checkpoint is marked "history due". A change inside it that
// kept its length is therefore found by the next complete verification, not by that append.
//
// Any other difference (a file removed, renamed or inserted, a newest file that became shorter, added entries that do
// not continue the chain) means the whole chain is verified again at once. A change to an older file is caught by
// complete verification, which runs on Verify Storage, in the Audit Log viewer and Operators list, at startup when a
// file differs or history is due, for a start-up or last-logon read once the last complete verification is 7 days old,
// and before an append once it is 30 days old. After a fast start it runs in the background; when the last one is 30
// days old, before Full Access opens.
internal sealed partial class PortableStorage
{
    // Called with "list:<folder>" for each listing of the daily audit files and "stat:<filename>" for each daily file
    // whose length and modification time are read from the share, so a test can count what an append reads.
    internal static Action<string> AuditShareProbeForTests { get; set; }

    // Gives the answer for a daily file's length and time by its name, so a test can give an old one; null for the
    // real answer.
    internal static Func<string, FileInfo> AuditStatForTests { get; set; }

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
        FileInfo info = (AuditStatForTests == null ? null : AuditStatForTests(path)) ?? new FileInfo(path);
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
        // Only a day that has no file yet is not among the verified files.
        long start = known == null ? 0 : known.Length;
        AppendAuditBytes(path, bytes, start);
        if (state.FileStamps == null)
            return;
        // The entries are already written, so a failed read of the new length and time must not fail the action; a
        // retry would write them twice. Forgetting the stamps skips saving the checkpoint, and the saved one no longer
        // matches the newest file, so the next action reads the part added since it (and marks the history as due) or,
        // when that part is refused, verifies the whole chain.
        AuditFileStamp after;
        try
        {
            after = StampAuditFile(path);
            after.Length = start + bytes.Length;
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

    // tail is true for an append, which holds audit-chain.lock: entries another computer added are then checked as a
    // continuation of the checkpoint, and the complete verification waits up to 30 days. A last-logon read passes
    // false: it uses the checkpoint only when it matches the share exactly, no history is due and the last complete
    // verification is under 7 days old. A share error while the checkpoint is compared is retried here and leaves
    // the checkpoint in place.
    private AuditState VerifyAuditChainIncrementalWithRetry(string directory, bool tail)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                AuditState cached = ReadAuditCheckpoint(directory, false, tail);
                if (
                    cached != null
                    && (tail || cached.HistoryDueSinceUtc == null)
                    && AuditFullVerificationRecent(
                        cached,
                        DateTimeOffset.UtcNow,
                        tail ? AppendAuditFullVerificationDays : StartupAuditFullVerificationDays
                    )
                )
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
            // works from the checkpoint saved before: it reads the part added since, or verifies the whole chain.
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
                // Kept by a save that follows a tail read or a checkpoint; a complete verification removes it. A
                // launcher older than this field does not read it and leaves it out when it saves.
                { "historyDueSinceUtc", state.Incremental ? state.HistoryDueSinceUtc ?? "" : "" },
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
    /// This Windows user's saved checkpoint as it was saved, or null when there is none to use. Nothing on the share
    /// is read. A file that cannot be decrypted or decoded is deleted; one that cannot be read just now is left.
    /// </summary>
    private AuditState LoadAuditCheckpoint(string directory)
    {
        string path;
        byte[] saved;
        try
        {
            string root = Path.GetDirectoryName(Path.GetDirectoryName(directory));
            if (String.IsNullOrWhiteSpace(root))
                return null;
            path = Path.Combine(LocalPerformanceCacheDirectory(root, "Audit"), LocalAuditCheckpointFilename);
            if (!File.Exists(path) || new FileInfo(path).Length <= 0 || new FileInfo(path).Length > 10L * 1024 * 1024)
                return null;
            saved = File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }
        try
        {
            byte[] clear = UnprotectAuditCheckpoint(path, saved);
            Dictionary<string, object> envelope = ObjectDictionary(
                json.DeserializeObject(new UTF8Encoding(false, true).GetString(clear))
            );
            if (Convert.ToInt32(envelope["version"], CultureInfo.InvariantCulture) != AuditCheckpointVersion)
                return null;
            var stamps = new List<AuditFileStamp>();
            foreach (object file in ObjectArray(envelope["files"]))
            {
                Dictionary<string, object> cached = ObjectDictionary(file);
                stamps.Add(
                    new AuditFileStamp
                    {
                        Name = Convert.ToString(cached["name"], CultureInfo.InvariantCulture),
                        Length = Convert.ToInt64(cached["length"], CultureInfo.InvariantCulture),
                        ModifiedUnixMs = Convert.ToInt64(cached["modifiedUnixMs"], CultureInfo.InvariantCulture),
                    }
                );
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
                // A checkpoint saved before this value existed has none: no history is due.
                HistoryDueSinceUtc = envelope.ContainsKey("historyDueSinceUtc")
                    ? EmptyToNull(Convert.ToString(envelope["historyDueSinceUtc"], CultureInfo.InvariantCulture))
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
            TryDelete(path);
            return null;
        }
    }

    /// <summary>
    /// Returns the checkpoint when it still describes the share, or null, which means "verify the whole chain".
    /// statAll reads every remembered daily file's length and modification time (startup); otherwise only the newest
    /// remembered file's are read and older files' remembered values are kept. With tail, entries added since the
    /// checkpoint was saved are checked as its continuation and the result is marked "history due"; without it, any
    /// difference gives null. A share error is thrown to the caller, and the saved checkpoint stays as it is.
    /// </summary>
    private AuditState ReadAuditCheckpoint(string directory, bool statAll, bool tail)
    {
        AuditState state = LoadAuditCheckpoint(directory);
        if (state == null)
            return null;
        List<AuditFileStamp> known = state.FileStamps;
        string[] current = ListAuditFiles(directory);
        // A file added before or between the remembered ones, removed or renamed moves a name out of its place.
        if (current.Length < known.Count || (current.Length > known.Count && (!tail || known.Count == 0)))
            return null;
        for (int index = 0; index < known.Count; index++)
            if (!String.Equals(known[index].Name, Path.GetFileName(current[index]), StringComparison.Ordinal))
                return null;
        AuditFileStamp changed = null;
        for (int index = statAll ? 0 : Math.Max(0, known.Count - 1); index < known.Count; index++)
        {
            AuditFileStamp found = StampAuditFile(current[index]);
            // An append writes at this length, and the anchor log's length is asked in the same way: an old answer
            // about only one of them would make a healthy log look damaged.
            if (index == known.Count - 1)
                found.Length = OpenedAuditFileLength(current[index], found.Length);
            if (found.Length == known[index].Length && found.ModifiedUnixMs == known[index].ModifiedUnixMs)
                continue;
            // Only the newest remembered file may have grown or been written again, and only a tail read goes on.
            if (!tail || index != known.Count - 1 || found.Length < known[index].Length)
                return null;
            changed = found;
        }
        return changed == null && current.Length == known.Count ? state : TailAuditCheckpoint(state, current, changed);
    }

    // The share holds every file the checkpoint remembers, and more: the newest remembered file is longer or has a new
    // time (changed is its length and time now), or newer days' files follow it. Only what was added is read and
    // checked: the rest of the newest remembered file, then each newer file whole. The files before the newest
    // remembered one are not opened and their lengths and times are not read. Null when what was added does not
    // continue the remembered chain; the caller then verifies the whole chain, as it did before for any difference.
    private AuditState TailAuditCheckpoint(AuditState state, string[] current, AuditFileStamp changed)
    {
        int newest = state.FileStamps.Count - 1;
        long covered = state.FileStamps[newest].Length,
            entries = state.Entries;
        if (covered <= 0)
            return null;
        try
        {
            if (changed != null && changed.Length > covered)
                ContinueAuditChain(state, current, newest, covered, current.Length, -1, changed);
            else
            {
                // Nothing was added to the newest remembered file, so it is not read; its new time is taken over.
                if (changed != null)
                    state.FileStamps[newest] = changed;
                ContinueAuditChain(state, current, newest + 1, 0, current.Length, -1, null);
            }
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        state.AddedEntriesRead = state.Entries != entries;
        // The earlier part of the newest remembered file was not read again, so a complete verification is owed.
        state.HistoryDueSinceUtc =
            state.HistoryDueSinceUtc ?? DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        return state;
    }
}
