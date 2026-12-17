using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The Commit queue, step 1: files. In Full Access, reports (Compliance Snapshot, Organization Notice, Reconciliation
/// report) and error-report entries are written to the protected local copy only, and Session Commit copies them to the
/// system folder. Commit also writes the backup snapshot and the daily CSV itself, while it holds the system folder, so
/// nothing waits 30 seconds after a Commit and then holds the save lock while it writes to the network.
/// Read-Only has no local copy to commit, so its error reports still go straight to the system folder.
/// Every step can run again after an interruption without leaving a second copy: a report is rewritten whole, and an
/// error-report file that was being appended when Commit stopped is appended only if the shared file lacks it.
/// </summary>
internal sealed partial class PortableStorage
{
    private const string ReportsDirectoryName = "Reports";
    private const string ErrorReportPublishingSuffix = ".publishing";
    private static readonly Regex QueuedErrorReportPattern = new Regex(
        @"^error-report-\d{4}-\d{2}-\d{2}\.txt$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase
    );

    private sealed class CommitFilesResult
    {
        public int Reports;
        public int ErrorReports;
    }

    // True when this launcher holds Full Access for the system. A Read-Only session never holds a lease.
    private bool HoldsFullAccess(string systemId)
    {
        lock (mapGate)
            return heldLeases.ContainsKey(systemId ?? "");
    }

    private static string LocalReportsDirectory(string workspaceRoot)
    {
        return Path.Combine(workspaceRoot, SystemDirectoryName, ReportsDirectoryName);
    }

    private static string LocalErrorReportsDirectory(string workspaceRoot)
    {
        return Path.Combine(workspaceRoot, SystemDirectoryName, ErrorReportsDirectoryName);
    }

    /// <summary>
    /// Keeps a report PDF and its SHA-256 file in the local copy until Session Commit copies both to System/Reports.
    /// Only Full Access can store a report (LauncherPolicy), and this touches nothing in the system folder.
    /// </summary>
    public string StoreReport(string systemId, string filename, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length > 25L * 1024 * 1024)
            throw new InvalidDataException("The compliance report is empty or exceeds the 25 MB limit.");
        string safeName = SafePart(filename, 180);
        if (!safeName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Compliance reports must use the PDF format.");
        using (var memory = new MemoryStream(bytes, false))
            ValidatePdfStream(memory, safeName, bytes.Length);
        lock (RootLock(systemId))
        {
            string directory = LocalReportsDirectory(LocalWorkspaceRoot(systemId)),
                path = Path.Combine(directory, safeName),
                hash = Sha256Bytes(bytes),
                saved = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            Directory.CreateDirectory(directory);
            AtomicWrite(path, bytes);
            try
            {
                AtomicWrite(path + ".sha256", Encoding.ASCII.GetBytes(hash + "  " + safeName + "\n"));
            }
            catch
            {
                TryDelete(path);
                throw;
            }
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "filename", safeName },
                    { "saved", saved },
                    { "sha256", hash },
                    { "publishAtCommit", true },
                }
            );
        }
    }

    // The local copy of a report that is still waiting for Commit, or null when there is none.
    private byte[] LocalReportForAttachment(string systemId, string filename)
    {
        string local = Path.Combine(LocalReportsDirectory(LocalWorkspaceRoot(systemId)), filename);
        return File.Exists(local) ? ReadAllBytesWithRetry(local, 25L * 1024 * 1024) : null;
    }

    // A Full Access error entry goes to the local copy's daily file; Session Commit appends it to System/Error Reports.
    // The caller holds errorReportGate.
    private string StoreLocalErrorReport(string systemId, string dailyName, byte[] entry)
    {
        string directory = LocalErrorReportsDirectory(LocalWorkspaceRoot(systemId));
        Directory.CreateDirectory(directory);
        long writtenAt = -1;
        byte[] payload = null;
        AppendErrorReportBytes(Path.Combine(directory, dailyName), entry, ref writtenAt, ref payload);
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "saved", "Protected Local Copy/System/" + ErrorReportsDirectoryName + "/" + dailyName },
                { "localFallback", false },
                { "publishAtCommit", true },
            }
        );
    }

    /// <summary>Reports and error-report files in the local copy that the next Session Commit copies to the system folder.</summary>
    private static int PendingCommitFileCount(string workspaceRoot)
    {
        int count = 0;
        string reports = LocalReportsDirectory(workspaceRoot),
            errors = LocalErrorReportsDirectory(workspaceRoot);
        if (Directory.Exists(reports))
            count += Directory.EnumerateFiles(reports, "*.pdf", SearchOption.TopDirectoryOnly).Count();
        if (Directory.Exists(errors))
            count += QueuedErrorReportNames(errors).Length;
        return count;
    }

    // Each daily name with a queued file, an interrupted one (.publishing) or both.
    private static string[] QueuedErrorReportNames(string directory)
    {
        return Directory
            .EnumerateFiles(directory, "error-report-*", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileName(path))
            .Select(name =>
                name.EndsWith(ErrorReportPublishingSuffix, StringComparison.OrdinalIgnoreCase)
                    ? name.Substring(0, name.Length - ErrorReportPublishingSuffix.Length)
                    : name
            )
            .Where(name => QueuedErrorReportPattern.IsMatch(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Copies every waiting report and error-report file to the system folder. Runs inside Session Commit after the
    /// fence check, under the system's lock. A file that cannot be copied stays in the local copy for the next Commit
    /// and is reported as a Commit warning; it never fails the Commit, because the records are already committed.
    /// </summary>
    private CommitFilesResult PublishCommitFiles(string sharedRoot, string workspaceRoot, List<string> warnings)
    {
        var result = new CommitFilesResult();
        string reports = LocalReportsDirectory(workspaceRoot);
        if (Directory.Exists(reports))
            foreach (
                string source in Directory
                    .EnumerateFiles(reports, "*.pdf", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            )
            {
                string name = Path.GetFileName(source);
                try
                {
                    PublishLocalReport(sharedRoot, source);
                    result.Reports++;
                }
                catch (InvalidDataException error)
                {
                    warnings.Add(name + ": " + CleanLine(error.Message, 300));
                }
                catch (Exception error)
                {
                    warnings.Add(
                        name
                            + ": the report was not copied to System/Reports and stays in the local copy for the next Commit. "
                            + CleanLine(error.Message, 240)
                    );
                }
            }
        string errors = LocalErrorReportsDirectory(workspaceRoot);
        if (Directory.Exists(errors))
            foreach (string dailyName in QueuedErrorReportNames(errors))
            {
                try
                {
                    result.ErrorReports += PublishLocalErrorReports(sharedRoot, errors, dailyName);
                }
                catch (Exception error)
                {
                    warnings.Add(
                        dailyName
                            + ": the error report was not copied to System/Error Reports and stays in the local copy for the next Commit. "
                            + CleanLine(error.Message, 240)
                    );
                }
            }
        return result;
    }

    private void PublishLocalReport(string sharedRoot, string source)
    {
        string name = Path.GetFileName(source),
            sidecar = source + ".sha256";
        byte[] bytes = File.ReadAllBytes(source);
        string hash = Sha256Bytes(bytes),
            recorded = File.Exists(sidecar) ? File.ReadAllText(sidecar, Encoding.ASCII).Trim() : "";
        if (!String.Equals(recorded, hash + "  " + name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "the local report no longer matches the SHA-256 recorded when it was generated, so it was not copied to System/Reports. It is kept in the local copy for review."
            );
        // The same name and bytes are written again after an interruption, so a second copy cannot appear.
        string destination = Path.Combine(SupportDirectory(sharedRoot, ReportsDirectoryName), name);
        AtomicWrite(destination, bytes);
        FailAfter("commit-report-copied");
        AtomicWrite(destination + ".sha256", Encoding.ASCII.GetBytes(hash + "  " + name + "\n"));
        // The SHA-256 file goes only after the PDF, so a PDF is never left without the hash it is checked against.
        TryDelete(source);
        if (!File.Exists(source))
            TryDelete(sidecar);
    }

    // Returns the number of local files appended. An interrupted file is finished first: when the shared daily file
    // already holds its bytes, it is only removed. New entries for the same day are then renamed under the gate, so an
    // error reported meanwhile starts a fresh queued file instead of landing in the one being copied.
    private int PublishLocalErrorReports(string sharedRoot, string directory, string dailyName)
    {
        int appended = 0;
        string queued = Path.Combine(directory, dailyName),
            publishing = queued + ErrorReportPublishingSuffix,
            shared = null;
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 1)
                lock (errorReportGate)
                {
                    if (!File.Exists(queued))
                        break;
                    File.Move(queued, publishing);
                }
            if (!File.Exists(publishing))
                continue;
            byte[] bytes = File.ReadAllBytes(publishing);
            if (bytes.Length > 0)
            {
                if (shared == null)
                    shared = Path.Combine(SupportDirectory(sharedRoot, ErrorReportsDirectoryName), dailyName);
                if (pass == 1 || !SharedErrorReportContains(shared, bytes))
                {
                    long writtenAt = -1;
                    byte[] payload = null;
                    try
                    {
                        AppendErrorReportBytes(shared, bytes, ref writtenAt, ref payload);
                    }
                    catch
                    {
                        if (!(writtenAt >= 0 && ErrorReportBytesLanded(shared, writtenAt, payload)))
                            throw;
                    }
                    FailAfter("commit-error-report-appended");
                    appended++;
                }
            }
            TryDelete(publishing);
        }
        return appended;
    }

    // Read only when a Commit stopped while appending: true when the shared daily file already holds these bytes.
    private static bool SharedErrorReportContains(string path, byte[] bytes)
    {
        if (!File.Exists(path))
            return false;
        string text = Encoding.UTF8.GetString(ReadAllBytesWithRetry(path, ErrorReportFileLimit));
        return text.IndexOf(Encoding.UTF8.GetString(bytes).TrimEnd('\r', '\n'), StringComparison.Ordinal) >= 0;
    }

    /// <summary>
    /// Writes the backup snapshot and daily CSV during Session Commit. A changed database always gets a new snapshot,
    /// written without first reading the newest one back. When the records were already committed by an interrupted
    /// Commit, today's newest snapshot is checked and written only if it differs. A failure never fails the Commit:
    /// the backup is queued for the launcher's background retry and logoff, and the Commit shows a warning.
    /// Returns when the snapshot was created, "" when none was needed, or null after a failure.
    /// </summary>
    private string WriteCommitBackup(
        string systemId,
        string sharedRoot,
        Dictionary<string, object> database,
        byte[] csvBytes,
        bool recordsChanged,
        List<string> warnings,
        out bool csvWritten
    )
    {
        csvWritten = false;
        try
        {
            string directory = SupportDirectory(sharedRoot, "backup"),
                csvPath = Path.Combine(directory, "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv");
            string created = database == null ? null : CreateSnapshot(directory, database, recordsChanged);
            FailAfter("commit-backup");
            if (recordsChanged || !File.Exists(csvPath) || new FileInfo(csvPath).Length != csvBytes.LongLength)
            {
                AtomicWrite(csvPath, csvBytes);
                csvWritten = true;
            }
            if (recordsChanged)
                lock (backupGate)
                    pendingBackups.Remove(systemId);
            return created ?? "";
        }
        catch (Exception error)
        {
            QueueBackup(systemId, database, csvBytes);
            warnings.Add(
                "The records were committed, but the backup snapshot or daily CSV could not be written to System/backup. R.A.P.T.O.R. tries again in the background and at logoff. "
                    + CleanLine(error.Message, 240)
            );
            return null;
        }
    }
}
