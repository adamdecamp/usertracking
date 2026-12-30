using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// The loop that checks the daily audit files, entry by entry. Moved out of PortableStorage.cs, and given a state and a
// range of files to work on, so that a check can carry on from a remembered state instead of always starting at the
// first entry. The complete check, VerifyAuditChain, starts from a new state and gives it every file. An append whose
// checkpoint is behind the share gives it the checkpoint's state and the part of the files that was added
// (TailAuditCheckpoint in PortableAuditCheckpoint.cs).
internal sealed partial class PortableStorage
{
    /// <summary>Reads at most a given number of bytes of a daily audit file, and closes the file with itself.</summary>
    private sealed class AuditRangeStream : Stream
    {
        private readonly Stream inner;
        private long left;

        internal AuditRangeStream(Stream inner, long length)
        {
            this.inner = inner;
            left = length;
        }

        public override bool CanRead
        {
            get { return true; }
        }

        public override bool CanSeek
        {
            get { return false; }
        }

        public override bool CanWrite
        {
            get { return false; }
        }

        public override long Length
        {
            get { throw new NotSupportedException(); }
        }

        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = left <= 0 ? 0 : inner.Read(buffer, offset, (int)Math.Min(count, left));
            left -= read;
            return read;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // Opens a daily audit file for the check: at its start, or at offset, which must be just after the end of an entry;
    // to its end, or to limit.
    private static Stream OpenAuditFileFrom(string path, long offset, long limit)
    {
        // The background run of the start-up checks reads without the audit lock, so it must not keep an entry out.
        Action<string> opening = startChecksFileOpening;
        if (opening != null)
            opening(path);
        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            opening == null ? FileShare.Read : StartChecksFileShare
        );
        try
        {
            if (opening != null)
                TellStartChecksTest("open", path);
            if (offset > 0)
            {
                stream.Seek(offset - 1, SeekOrigin.Begin);
                if (stream.ReadByte() != '\n')
                    throw new InvalidDataException(
                        Path.GetFileName(path) + " does not continue at the end of an audit entry."
                    );
            }
            return limit < 0 ? (Stream)stream : new AuditRangeStream(stream, limit - offset);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void ContinueAuditChain(AuditState state, string[] paths, int first, long offset, int end, long lastLimit)
    {
        ContinueAuditChain(state, paths, first, offset, end, lastLimit, null);
    }

    /// <summary>
    /// Checks the audit files paths[first] to paths[end - 1], in that order, as the continuation of the chain that
    /// state describes, and adds what it reads to state. offset 0 reads the first file whole. A larger offset is the
    /// length of that file that state already covers: the file is read from there on, the byte before must end a
    /// line, and the file's remembered length and time are replaced. lastLimit -1 reads the last file to its end; any
    /// other value stops at that length, which is then the length remembered for it. firstStamp is the length and
    /// time of the first file when the caller has just read them, so they are not read from the share twice.
    /// </summary>
    private void ContinueAuditChain(
        AuditState state,
        string[] paths,
        int first,
        long offset,
        int end,
        long lastLimit,
        AuditFileStamp firstStamp
    )
    {
        if (first < 0 || end > paths.Length || first > end)
            throw new ArgumentOutOfRangeException("first", "The range of audit files is outside the list.");
        if (offset < 0 || (offset > 0 && first == end))
            throw new ArgumentOutOfRangeException("offset", "The place to continue from is not inside an audit file.");
        if (lastLimit < -1 || (lastLimit != -1 && (first == end || lastLimit <= (end - 1 == first ? offset : 0))))
            throw new ArgumentOutOfRangeException(
                "lastLimit",
                "The limit on the last audit file leaves nothing to read."
            );
        if (firstStamp != null && (first == end || firstStamp.Name != Path.GetFileName(paths[first])))
            throw new ArgumentException(
                "The length and time given are not those of the first audit file.",
                "firstStamp"
            );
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
            // The part of this file that state already covers, and where to stop in it (-1: at its end).
            long from = index == first ? offset : 0,
                limit = index == end - 1 ? lastLimit : -1;
            AuditFileStamp covered = from > 0 ? FindAuditStamp(state, path) : null;
            if (from > 0 && covered == null)
                throw new ArgumentException("The state does not cover the audit file to continue in.", "offset");
            // Stat before reading: a line appended meanwhile leaves the remembered time old, so the next check sees
            // that the file has changed since.
            AuditFileStamp stamp = index == first && firstStamp != null ? firstStamp : StampAuditFile(path);
            if (stamp.Length <= 0 || stamp.Length > AuditFileLimit)
                throw new InvalidDataException(filename + " is empty or exceeds the audit-log size limit.");
            // The length checked before may be newer than what Windows answers by name.
            if (stamp.Length < from || stamp.Length < limit)
                stamp.Length = OpenedAuditFileLength(path, stamp.Length);
            if (stamp.Length < from || stamp.Length < limit)
                throw new InvalidDataException(filename + " is shorter than the part of it that was checked before.");
            if (limit >= 0)
                stamp = new AuditFileStamp
                {
                    Name = stamp.Name,
                    Length = limit,
                    ModifiedUnixMs = stamp.ModifiedUnixMs,
                };
            int fileEntries = 0;
            // A byte-order mark is looked for only at the start of a file, as when the whole file is read.
            using (Stream stream = OpenAuditFileFrom(path, from, limit))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), from == 0, 4096))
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
                    if (sequence == state.MarkedEntry)
                        state.MarkedHash = state.HeadHash;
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
                // What was read to the end of the file is what state covers. The length read before may be old.
                if (limit < 0)
                    stamp.Length = stream.Position;
            }
            if (covered != null)
            {
                state.FileStamps[state.FileStamps.IndexOf(covered)] = stamp;
                continue;
            }
            if (fileEntries == 0)
                throw new InvalidDataException(filename + " contains no audit entries.");
            state.Files++;
            state.FileStamps.Add(stamp);
        }
    }
}
