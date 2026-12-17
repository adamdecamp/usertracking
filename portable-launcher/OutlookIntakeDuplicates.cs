using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// PDFs that Check Outlook has already taken in but that are not recorded yet:
/// files waiting for Sync in this computer's organization intake folders, returned
/// SAARs waiting in its local New SAARs folders, files held in Needs Attention, and
/// copies taken earlier in the same check. A
/// re-sent PDF matches by content, so a new name or a second email does not
/// create a second copy.
/// </summary>
internal sealed class OutlookWaitingIndex
{
    /// <summary>PDF SHA-256 to a plain description of where the same PDF already is.</summary>
    internal readonly Dictionary<string, string> Hashes = new Dictionary<string, string>(
        StringComparer.OrdinalIgnoreCase
    );
}

internal sealed partial class PortableStorage
{
    private const int OutlookWaitingFileLimit = 5000;

    // The New SAARs folders have their own budget, so a full intake folder never hides a returned SAAR already waiting.
    private const int OutlookWaitingNewSaarsFileLimit = 2000;

    // Hashes of waiting PDFs from earlier checks, reused while the file's size, creation and last-write times are
    // unchanged. This index only spots duplicates of files already waiting for Sync; Sync re-hashes every file.
    private static readonly object WaitingPdfHashLock = new object();
    private static readonly Dictionary<string, KeyValuePair<string, string>> waitingPdfHashes = new Dictionary<
        string,
        KeyValuePair<string, string>
    >(StringComparer.OrdinalIgnoreCase);

    private static string WaitingPdfHash(string path, FileInfo info)
    {
        string stamp =
            info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ":"
            + info.CreationTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ":"
            + info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        KeyValuePair<string, string> cached;
        lock (WaitingPdfHashLock)
            if (waitingPdfHashes.TryGetValue(path, out cached) && cached.Key == stamp)
                return cached.Value;
        string hash;
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            hash = Sha256Stream(input);
        lock (WaitingPdfHashLock)
        {
            if (waitingPdfHashes.Count >= 4 * (OutlookWaitingFileLimit + OutlookWaitingNewSaarsFileLimit))
                waitingPdfHashes.Clear();
            waitingPdfHashes[path] = new KeyValuePair<string, string>(stamp, hash);
        }
        return hash;
    }

    internal OutlookWaitingIndex OutlookWaitingEvidence(string systemId)
    {
        var index = new OutlookWaitingIndex();
        string organizationsRoot = Path.Combine(LocalEvidenceRoot(systemId), "Organizations");
        int files = 0,
            newSaarsFiles = 0;
        // Returned SAARs that Check Outlook routed to a local New SAARs folder wait there for SAAR Requests. One budget
        // covers every New SAARs folder; a folder that cannot be listed is skipped, and the folders after it still count.
        try
        {
            foreach (KeyValuePair<string, string> folder in OutlookNewSaarsFolders(organizationsRoot))
            {
                if (newSaarsFiles >= OutlookWaitingNewSaarsFileLimit)
                    break;
                try
                {
                    foreach (string path in Directory.EnumerateFiles(folder.Value, "*.pdf"))
                    {
                        if (++newSaarsFiles > OutlookWaitingNewSaarsFileLimit)
                            break;
                        OutlookWaitingHash(
                            index,
                            path,
                            "already waiting in " + OutlookNewSaarsName(folder.Key) + " as "
                        );
                    }
                }
                catch (Exception) { } // This folder cannot prove a duplicate; what was read from it counts.
            }
        }
        catch (Exception) { } // The organization folders cannot be listed; the New SAARs folders read so far count.
        // New and REWORK-marked intake waits in the organization folder itself; a legacy Rework folder is still checked.
        foreach (
            string organizationRoot in Directory.Exists(organizationsRoot)
                ? Directory.EnumerateDirectories(organizationsRoot)
                : Enumerable.Empty<string>()
        )
        {
            string organization = Path.GetFileName(organizationRoot);
            foreach (
                string folder in new[]
                {
                    organizationRoot,
                    Path.Combine(organizationRoot, SafePart(organization, 80) + " Rework"),
                }
            )
            {
                if (!Directory.Exists(folder))
                    continue;
                foreach (string path in Directory.EnumerateFiles(folder, "*.pdf"))
                {
                    if (++files > OutlookWaitingFileLimit)
                        return index;
                    OutlookWaitingHash(index, path, "already waiting for Sync as ", " in " + organization);
                }
            }
        }
        foreach (Dictionary<string, object> held in ReadOutlookHeld(systemId))
        {
            string hash = Convert.ToString(held["sha256"]);
            if (IsSha256(hash) && !index.Hashes.ContainsKey(hash))
                index.Hashes[hash] =
                    "already in Needs Attention as " + CleanLine(Convert.ToString(held["filename"]), 180);
        }
        return index;
    }

    // Adds one waiting PDF to the index as "<before><name><after>"; an unreadable file cannot prove a duplicate.
    private static void OutlookWaitingHash(OutlookWaitingIndex index, string path, string before, string after = "")
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > EvidenceLimit)
                return;
            string hash = WaitingPdfHash(path, info);
            if (!index.Hashes.ContainsKey(hash))
                index.Hashes[hash] = before + info.Name + after;
        }
        catch (Exception) { }
    }

    /// <summary>Remembers a PDF this check copied or held, so a later attachment with the same content is skipped.</summary>
    internal static void OutlookWaitingAdd(OutlookWaitingIndex index, string pdfSha256, string description)
    {
        if (index != null && !index.Hashes.ContainsKey(pdfSha256))
            index.Hashes[pdfSha256] = description;
    }
}
