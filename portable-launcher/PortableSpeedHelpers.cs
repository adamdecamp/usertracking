using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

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
}
