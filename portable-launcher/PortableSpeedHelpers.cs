using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
}
