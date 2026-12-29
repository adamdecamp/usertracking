using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MapEntry = System.Collections.Generic.Dictionary<string, object>;

/// <summary>
/// Helpers that stop the launcher repeating work: a reused per-thread SHA-256 hasher with a direct hex
/// encoder, and the checks that let Sync leave an unchanged index shard in place instead of rewriting it.
/// None of them skips a hash or integrity check.
/// </summary>
internal sealed partial class PortableStorage
{
    // One hasher per thread, reused across calls; ComputeHash resets it each time, so results are unchanged.

    // Filename patterns run for every file a Sync or directory pass reads. .NET's static Regex cache holds only 15
    // patterns, so these are built once and compiled; each keeps the exact pattern and options it had inline.
    private const RegexOptions FilenamePatternOptions =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly Regex EvidenceDateDayMonthYear = new Regex(
        @"(?<![A-Za-z0-9])(0[1-9]|[12][0-9]|3[01])(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)((?:19|20)[0-9]{2})(?![A-Za-z0-9])",
        FilenamePatternOptions
    );
    private static readonly Regex EvidenceDateSeparatedDayMonthYear = new Regex(
        @"(?<![A-Za-z0-9])(0?[1-9]|[12][0-9]|3[01])[-_., ]+(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)[-_., ]+((?:19|20)[0-9]{2})(?![A-Za-z0-9])",
        FilenamePatternOptions
    );
    private static readonly Regex EvidenceDateMonthDayYear = new Regex(
        @"(?<![A-Za-z0-9])(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)[-_., ]*(0?[1-9]|[12][0-9]|3[01])[-_., ]*((?:19|20)[0-9]{2})(?![A-Za-z0-9])",
        FilenamePatternOptions
    );
    private static readonly Regex EvidenceDateIso = new Regex(
        @"(?<![A-Za-z0-9])((?:19|20)[0-9]{2})[-_., ]*(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12][0-9]|3[01])(?![A-Za-z0-9])",
        FilenamePatternOptions
    );
    private static readonly Regex EvidenceDateUs = new Regex(
        @"(?<![A-Za-z0-9])(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12][0-9]|3[01])[-_., ]*((?:19|20)[0-9]{2})(?![A-Za-z0-9])",
        FilenamePatternOptions
    );
    private static readonly Regex EvidenceDateSeparators = new Regex("[-_., ]+", FilenamePatternOptions);
    private static readonly Regex LongMonthNames = new Regex(
        "JANUARY|FEBRUARY|SEPTEMBER|NOVEMBER|DECEMBER|OCTOBER|AUGUST|MARCH|APRIL|JUNE|JULY|SEPT",
        FilenamePatternOptions
    );
    private static readonly Regex DisabledMarker = new Regex(
        @"(?:^|[^A-Za-z0-9])DISABLED(?:[^A-Za-z0-9]|$)",
        FilenamePatternOptions
    );
    private static readonly Regex IncompleteMarker = new Regex(
        @"(?:^|[^A-Za-z0-9])INCOMPLETE(?:[^A-Za-z0-9]|$)",
        FilenamePatternOptions
    );
    private static readonly Regex ConflictSuffix = new Regex(
        @"_CONFLICT_[A-F0-9]{8,64}(?:_[0-9]{1,3})?$",
        FilenamePatternOptions
    );

    [ThreadStatic]
    private static SHA256 threadSha256;

    private static string LowerHex(byte[] value)
    {
        var chars = new char[value.Length * 2];
        for (int index = 0; index < value.Length; index++)
        {
            chars[index * 2] = "0123456789abcdef"[value[index] >> 4];
            chars[index * 2 + 1] = "0123456789abcdef"[value[index] & 15];
        }
        return new String(chars);
    }

    private static readonly Regex SyncIndexGeneratedPattern = new Regex(
        "\"generatedAtUtc\":\"(\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(?:\\.\\d{1,7})?Z)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    private string SyncIndexText(
        string ruleSetVersion,
        string organization,
        string generatedAtUtc,
        List<Dictionary<string, object>> files
    )
    {
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "version", SyncIndexVersion },
                { "ruleSetVersion", ruleSetVersion },
                { "organization", organization },
                { "generatedAtUtc", generatedAtUtc ?? DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                { "files", files.ToArray() },
            }
        );
    }

    // Reads only the start of the local copy, which holds the generation time ahead of the file list.
    private static string SyncIndexGeneratedAt(string localPath)
    {
        try
        {
            if (!File.Exists(localPath))
                return null;
            var buffer = new byte[1024];
            int read;
            using (var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                read = stream.Read(buffer, 0, buffer.Length);
            Match match = SyncIndexGeneratedPattern.Match(Encoding.UTF8.GetString(buffer, 0, read));
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool SameFileLength(string path, long length)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == length;
        }
        catch
        {
            return false;
        }
    }

    // Streams the file through the per-thread hasher instead of reading it whole, so a large Incomplete
    // file does not need its full size in memory just to record its SHA-256.
    private static string StreamedFileSha256(string path)
    {
        using (Stream input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            return Sha256Stream(input);
    }

    // Writes the Sync retention pass's preserved-Incomplete entries as chained batches, so the audit chain is
    // verified once per batch rather than once per file. Each entry is marked recorded only after its batch is
    // written; a failed batch reports every file in it, exactly as a failed single entry did.
    private void AppendPreservedIncompleteAudits(
        string systemId,
        string root,
        List<Tuple<string, string, Dictionary<string, object>>> pending,
        List<Dictionary<string, object>> errors
    )
    {
        const int batchSize = 1000;
        for (int start = 0; start < pending.Count; start += batchSize)
        {
            var batch = pending.GetRange(start, Math.Min(batchSize, pending.Count - start));
            try
            {
                AppendAuditBatch(systemId, batch.Select(item => item.Item1).ToArray());
                foreach (var item in batch)
                    item.Item3["auditRecorded"] = true;
            }
            catch (Exception auditError)
            {
                foreach (var item in batch)
                    errors.Add(
                        RetentionError(
                            root,
                            item.Item2,
                            "Incomplete evidence was preserved, but its tamper-evident audit entry failed: "
                                + CleanLine(auditError.Message, 220)
                        )
                    );
            }
        }
    }

    // Called with the system id each time the local evidence map is read from its file, so a test can count the reads.
    internal static Action<string> EvidenceMapLoadedForTests { get; set; }

    // Called with "list" and the folder for each folder FolderLinkChecks lists, and with "walk" and the path for each
    // path it leaves to the full walk.
    internal static Action<string, string> FolderLinkCheckForTests { get; set; }

    // One read of the local evidence map checks each folder of the local copy for links once, instead of walking every
    // recorded path (SafeRelativePath). A folder is listed at most once in a read. It is Clean when its parent is Clean
    // and neither it, asked for by name, nor any child in its listing is a reparse point of any kind, Absent when
    // Windows says it is not there, and Probe otherwise. A path skips EnsureReparseSafePath only when each of its
    // parents is Clean, or Absent under Clean ones, and the path itself, asked for by name, is not a reparse point;
    // every other path gets that walk unchanged. No name is looked for in a listing, so short names, letter case and
    // trailing dots make no difference. Nothing is kept after the read, and no check made before a file is opened
    // comes through here.
    private sealed class FolderLinkChecks : IDisposable
    {
        private const byte Clean = 1,
            Absent = 2,
            Probe = 3;

        [ThreadStatic]
        private static FolderLinkChecks current;

        private readonly FolderLinkChecks outer = current;
        private readonly Dictionary<string, byte> folders = new Dictionary<string, byte>(StringComparer.Ordinal);

        // The root with its separator, as SafeRelativePath makes it.
        private readonly string prefix;
        private bool rootChecked;

        // The path this read last asked for by name and found plain. An entry's destination and local path are mostly
        // one path, checked one straight after the other.
        private string plain;

        private FolderLinkChecks(string root)
        {
            prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }

        // Opened around the entry loop of ReadLocalEvidenceMap only; the using there closes it when an entry throws.
        internal static FolderLinkChecks Open(string root)
        {
            return current = new FolderLinkChecks(root);
        }

        public void Dispose()
        {
            current = outer;
        }

        // True when this thread's open read has found every parent of full, a path under fullRoot, free of links.
        internal static bool Covers(string fullRoot, string full)
        {
            FolderLinkChecks checks = current;
            if (
                checks == null
                || ReparseTagOverrideForTests != null
                || !String.Equals(checks.prefix, fullRoot, StringComparison.OrdinalIgnoreCase)
            )
                return false;
            if (!checks.rootChecked)
                CheckEscapingReparsePoint(fullRoot.TrimEnd(Path.DirectorySeparatorChar));
            checks.rootChecked = true;
            int slash = full.LastIndexOf(Path.DirectorySeparatorChar);
            bool covered =
                slash >= fullRoot.Length - 1
                && slash < full.Length - 1
                && checks.State(full.Substring(0, slash)) != Probe
                && (full == checks.plain || PlainByName(full, FilePathLimit));
            checks.plain = covered ? full : null;
            if (!covered && FolderLinkCheckForTests != null)
                FolderLinkCheckForTests("walk", full);
            return covered;
        }

        private byte State(string folder)
        {
            byte state;
            if (folders.TryGetValue(folder, out state))
                return state;
            state =
                folder.Length < prefix.Length
                    ? Clean
                    : State(folder.Substring(0, folder.LastIndexOf(Path.DirectorySeparatorChar)));
            if (state == Clean)
                state = PlainByName(folder, FolderPathLimit) ? Listed(folder) : Probe;
            folders[folder] = state;
            return state;
        }

        // Asks Windows for path by its own name: false when it is a reparse point of any kind, is longer than limit, or
        // cannot be asked about. A listing alone is not proof. It goes on showing a junction as an ordinary folder
        // while the program that made it holds it open, and a file made a reparse point through another hard link as
        // an ordinary file.
        private static bool PlainByName(string path, int limit)
        {
            if (path.Length > limit)
                return false;
            uint attributes = GetFileAttributesW(path);
            if (attributes != InvalidFileAttributes)
                return ((FileAttributes)attributes & FileAttributes.ReparsePoint) == 0;
            // File not found, path not found, and "the directory name is invalid": it is not there to be a link.
            int error = Marshal.GetLastWin32Error();
            return error == 2 || error == 3 || error == 267;
        }

        private static byte Listed(string folder)
        {
            if (FolderLinkCheckForTests != null)
                FolderLinkCheckForTests("list", folder);
            NativeFindData data;
            IntPtr handle = FindFirstFileW(folder + Path.DirectorySeparatorChar + "*", out data);
            if (handle == InvalidFindHandle)
            {
                // File not found, path not found, and "the directory name is invalid" for a file in a folder's place.
                int error = Marshal.GetLastWin32Error();
                return error == 2 || error == 3 || error == 267 ? Absent : Probe;
            }
            try
            {
                do
                {
                    if (
                        (data.Attributes & FileAttributes.ReparsePoint) != 0
                        && data.FileName != "."
                        && data.FileName != ".."
                    )
                        return Probe;
                } while (FindNextFileW(handle, out data));
                // Anything but "no more files" is a listing that did not finish.
                return Marshal.GetLastWin32Error() == 18 ? Clean : Probe;
            }
            finally
            {
                FindClose(handle);
            }
        }
    }

    // One batch request of queued evidence moves (RunEvidenceMoveBatch) reads, unprotects, parses and validates the
    // local evidence map once and keeps a copy for this thread. Later reads in the batch get a deep copy of their own,
    // in the same order and with the same types and comparers, so a caller that changes its copy and is then refused
    // leaves no trace. WriteLocalEvidenceMap drops the held copy before it touches the disk, so the read after a write
    // is a full read. The copy is also dropped when the batch ends, by an exception too, and on anything unexpected:
    // another storage object, file, length or write time, a value of an unknown type, an entry the read took a field
    // out of. Nothing is held between requests, by a Commit, or for a map file that is absent.
    private sealed class HeldEvidenceMap : IDisposable
    {
        [ThreadStatic]
        private static HeldEvidenceMap current;

        private readonly HeldEvidenceMap outer = current;
        private PortableStorage owner;
        private string path;
        private long[] stamp;
        private Dictionary<string, MapEntry> map;

        // The stamp the read in progress found before it read the file, or null when its result is not to be held.
        private long[] reading;

        internal static HeldEvidenceMap Open(PortableStorage owner)
        {
            return current = new HeldEvidenceMap { owner = owner };
        }

        public void Dispose()
        {
            current = outer;
        }

        // Drops every copy this thread holds. It is the first statement of WriteLocalEvidenceMap.
        internal static void Forget()
        {
            for (HeldEvidenceMap scope = current; scope != null; scope = scope.outer)
                scope.map = null;
        }

        // The read in progress took a field out of an entry (ValidateShareMoveEntry). That leaves a gap which the next
        // field added fills, and a copy has no gap, so the fields of a copy could come out in another order.
        internal static void LeaveUnheld()
        {
            if (current != null)
                current.reading = null;
        }

        // The file's length and last write time, or null. It is a backstop only: the map has one writer, and a batch
        // request has the system's storage slot (PortableStorageQueue.cs) from start to end.
        private static long[] StampOf(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new[] { info.Length, info.LastWriteTimeUtc.Ticks } : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // True, with a private copy in records, when this thread's batch holds the map of this file as it is now. If
        // not, the caller reads the file; its stamp is taken here, before that read, for Hold.
        internal static bool Copy(PortableStorage owner, string path, ref Dictionary<string, MapEntry> records)
        {
            HeldEvidenceMap scope = current;
            if (scope == null)
                return false;
            long[] now = scope.reading = StampOf(path);
            Dictionary<string, MapEntry> copy =
                scope.map != null
                && now != null
                && ReferenceEquals(scope.owner, owner)
                && String.Equals(scope.path, path, StringComparison.Ordinal)
                && scope.stamp[0] == now[0]
                && scope.stamp[1] == now[1]
                    ? CopyOf(scope.map)
                    : null;
            if (copy == null)
                Forget();
            else
                records = copy;
            return copy != null;
        }

        // Keeps a copy of what a full read of the file at path has just returned. The caller's own result is not kept.
        internal static void Hold(PortableStorage owner, string path, Dictionary<string, MapEntry> records)
        {
            HeldEvidenceMap scope = current;
            Forget();
            if (scope == null || scope.reading == null || !ReferenceEquals(scope.owner, owner))
                return;
            scope.path = path;
            scope.stamp = scope.reading;
            scope.map = CopyOf(records);
        }

        // A deep copy in the same order, or null when a value is not of a type the reader produces.
        private static Dictionary<string, MapEntry> CopyOf(Dictionary<string, MapEntry> source)
        {
            try
            {
                var copy = new Dictionary<string, MapEntry>(source.Count, source.Comparer);
                foreach (KeyValuePair<string, MapEntry> pair in source)
                    copy.Add(pair.Key, (MapEntry)Deep(pair.Value));
                return copy;
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

        // Text and boxed numbers and flags cannot be changed, so a copy shares them. Other types are compared exactly.
        private static object Deep(object value)
        {
            if (value == null || value is string || value is bool || value is int || value is long)
                return value;
            if (value is string[])
                return ((string[])value).Clone();
            if (value.GetType() == typeof(object[]))
                return Array.ConvertAll((object[])value, Deep);
            if (value.GetType() != typeof(Dictionary<string, object>))
                throw new NotSupportedException();
            var from = (Dictionary<string, object>)value;
            var to = new Dictionary<string, object>(from.Count, from.Comparer);
            foreach (KeyValuePair<string, object> pair in from)
                to.Add(pair.Key, Deep(pair.Value));
            return to;
        }
    }
}
