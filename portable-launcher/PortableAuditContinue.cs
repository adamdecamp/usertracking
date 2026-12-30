using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// The loop that checks the daily audit files, entry by entry. Moved out of PortableStorage.cs unchanged, and given a
// state and a range of files to work on, so that a check can later carry on from a remembered state instead of always
// starting at the first entry. Today its only caller is the complete check, VerifyAuditChain, which starts from a new
// state and gives it every file.
internal sealed partial class PortableStorage
{
    /// <summary>
    /// Checks the audit files paths[first] to paths[end - 1], in that order, as the continuation of the chain that
    /// state describes, and adds what it reads to state. Each file is read whole: offset must be 0 and lastLimit -1,
    /// the two values that mean "from the start of the first file" and "the last file to its end".
    /// </summary>
    private void ContinueAuditChain(AuditState state, string[] paths, int first, long offset, int end, long lastLimit)
    {
        if (first < 0 || end > paths.Length || first > end)
            throw new ArgumentOutOfRangeException("first", "The range of audit files is outside the list.");
        // No caller starts inside a file or stops before the end of one. Refused rather than ignored, so a caller
        // cannot take a whole-file read for the part it asked for.
        if (offset != 0)
            throw new ArgumentOutOfRangeException("offset", "A check that starts inside an audit file is not built.");
        if (lastLimit != -1)
            throw new ArgumentOutOfRangeException("lastLimit", "A limit on the last audit file is not built.");
        for (int index = first; index < end; index++)
        {
            string path = paths[index];
            string filename = Path.GetFileName(path),
                dayText;
            DateTime fileDay;
            if (
                filename.Length != 22
                || !filename.StartsWith("audit-", StringComparison.Ordinal)
                || !filename.EndsWith(".jsonl", StringComparison.Ordinal)
                || !DateTime.TryParseExact(
                    dayText = filename.Substring(6, 10),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out fileDay
                )
            )
                throw new InvalidDataException("An audit-log filename is invalid.");
            // Stat before reading: a line appended meanwhile leaves the remembered length short, forcing a full check.
            AuditFileStamp stamp = StampAuditFile(path);
            if (stamp.Length <= 0 || stamp.Length > AuditFileLimit)
                throw new InvalidDataException(filename + " is empty or exceeds the audit-log size limit.");
            int fileEntries = 0;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true, 4096))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line.Length > 8192)
                        throw new InvalidDataException(filename + " contains an invalid audit entry length.");
                    Dictionary<string, object> entry;
                    try
                    {
                        entry = ObjectDictionary(json.DeserializeObject(line));
                    }
                    catch (Exception)
                    {
                        throw new InvalidDataException(filename + " contains invalid audit JSON.");
                    }
                    int version;
                    long sequence;
                    string timestamp,
                        entryActor,
                        entryAction,
                        previousHash,
                        entryHash;
                    try
                    {
                        version = Convert.ToInt32(entry["version"], CultureInfo.InvariantCulture);
                        sequence = Convert.ToInt64(entry["sequence"], CultureInfo.InvariantCulture);
                        timestamp = Convert.ToString(entry["timestampUtc"], CultureInfo.InvariantCulture);
                        entryActor = Convert.ToString(entry["actor"], CultureInfo.InvariantCulture);
                        entryAction = Convert.ToString(entry["action"], CultureInfo.InvariantCulture);
                        previousHash = Convert.ToString(entry["previousHash"], CultureInfo.InvariantCulture);
                        entryHash = Convert.ToString(entry["entryHash"], CultureInfo.InvariantCulture);
                    }
                    catch (Exception)
                    {
                        throw new InvalidDataException(filename + " is missing required audit fields.");
                    }
                    DateTimeOffset instant;
                    if (
                        version != AuditVersion
                        || sequence != state.Entries + 1
                        || String.IsNullOrWhiteSpace(timestamp)
                        || !timestamp.EndsWith("Z", StringComparison.Ordinal)
                        || !DateTimeOffset.TryParse(
                            timestamp,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out instant
                        )
                        || instant.Offset != TimeSpan.Zero
                        || instant.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != dayText
                    )
                        throw new InvalidDataException(filename + " contains an invalid sequence or UTC timestamp.");
                    if (state.LastInstant.HasValue && instant <= state.LastInstant.Value)
                        throw new InvalidDataException(filename + " contains a non-increasing UTC timestamp.");
                    if (
                        !IsSha256(previousHash)
                        || !IsSha256(entryHash)
                        || !String.Equals(previousHash, state.HeadHash, StringComparison.OrdinalIgnoreCase)
                    )
                        throw new InvalidDataException(filename + " has a broken audit hash chain.");
                    string expected = AuditEntryHash(
                        version,
                        sequence,
                        timestamp,
                        entryActor,
                        entryAction,
                        previousHash
                    );
                    if (!String.Equals(entryHash, expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(filename + " failed its audit-entry integrity check.");
                    state.Entries = sequence;
                    state.HeadHash = entryHash.ToLowerInvariant();
                    state.FirstTimestamp = state.FirstTimestamp ?? timestamp;
                    state.LastTimestamp = timestamp;
                    state.LastInstant = instant;
                    TrackLogonActivity(state, entryActor, timestamp, entryAction);
                    TrackOperator(state, entryActor, timestamp);
                    state.Recent.Add(
                        new Dictionary<string, object>
                        {
                            { "version", version },
                            { "sequence", sequence },
                            { "timestampUtc", timestamp },
                            { "actor", entryActor },
                            { "action", entryAction },
                            { "previousHash", previousHash },
                            { "entryHash", entryHash },
                        }
                    );
                    // Trimmed in bulk rather than once per entry; ReadAuditLogs keeps the newest 500.
                    if (state.Recent.Count > 1000)
                        state.Recent.RemoveRange(0, state.Recent.Count - 500);
                    fileEntries++;
                }
            }
            if (fileEntries == 0)
                throw new InvalidDataException(filename + " contains no audit entries.");
            state.Files++;
            state.FileStamps.Add(stamp);
        }
    }
}
