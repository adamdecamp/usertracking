using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

// The record of a Commit that runs in the background (BG-1 of the background Commit plan). It lives in the local copy,
// protected for this Windows user, so a Commit stopped by a closed window, a sign-out or a lost share can resume later.
// It extends, and does not replace, the publication journal (workspace-publication.json).
//
// The protected file holds the job's fields as one JSON line, then a line break, then the {database, csv} request
// exactly as the page sends it to workspace-publish. The request can be 100 MB, so it is kept as raw bytes rather than
// as a string inside the JSON, which would escape it and outgrow the serializer's limit.
//
// Reading a job never deletes or rewrites the file. A file that cannot be unprotected (a temporary profile, a reset
// password) or that fails any check is reported as unreadable, never as "no job", and stays as it is.
internal sealed partial class PortableStorage
{
    internal const string CommitJobFilename = "commit-job.json";
    private const int CommitJobVersion = 1;
    private const int CommitJobHeaderLimit = 256 * 1024;
    private const int CommitJobTextLimit = 1024;
    private const int CommitJobErrorLimit = 4000;
    private const int CommitJobWarningLimit = 500;
    private const long CommitJobFileLimit = ManifestLimit * 2 + 1024L * 1024;
    private static readonly string[] CommitJobPhases =
    {
        "accepted",
        "lease",
        "queued-moves",
        "publish",
        "audit",
        "marker-clear-pending",
        "paused",
        "needs-reconciliation",
        "failed",
    };
    private readonly object commitJobGate = new object();

    internal sealed class CommitJobS3Result
    {
        public int PublishedFiles;
        public int CompletedFiles;
        public string[] Warnings = new string[0];
        public string FinalManifestSha256 = "";
    }

    internal sealed class CommitJob
    {
        public string JobId = "";
        public string SystemId = "";
        public string MappedPath = "";
        public string ResolvedUncPath = "";
        public string Actor = "";
        public string Computer = "";
        public string CreatedUtc = "";
        public string StartedUtc = "";
        public string RequestedStateHash = "";
        public string BaseSharedSha256 = "";

        // The {database, csv} request body, byte for byte as the page sent it to workspace-publish.
        public byte[] Envelope = new byte[0];
        public string Phase = "accepted";
        public int Attempt;
        public string NextRetryUtc = "";
        public string LastError = "";
        public long FenceGeneration;

        // Stored with ManifestCommitted before the audit step, so a re-run counts from what the first run published.
        public CommitJobS3Result S3Result;
        public bool ManifestCommitted;
    }

    internal enum CommitJobLoadStatus
    {
        None,
        Loaded,
        Unreadable,
    }

    internal sealed class CommitJobLoadResult
    {
        public CommitJobLoadStatus Status;
        public CommitJob Job;
        public string Reason = "";
    }

    private static byte[] CommitJobEntropy()
    {
        return Encoding.UTF8.GetBytes("RAPTOR background commit job v1");
    }

    internal string CommitJobPath(string systemId)
    {
        ValidateSystemId(systemId);
        return Path.Combine(LocalWorkspaceRoot(systemId), CommitJobFilename);
    }

    internal void SaveCommitJob(CommitJob job)
    {
        if (job == null)
            throw new InvalidDataException("The background Commit job is missing.");
        ValidateCommitJob(job, job.SystemId);
        var header = new Dictionary<string, object>
        {
            { "version", CommitJobVersion },
            { "jobId", job.JobId },
            { "systemId", job.SystemId },
            { "mappedPath", job.MappedPath },
            { "resolvedUncPath", job.ResolvedUncPath ?? "" },
            { "actor", job.Actor },
            { "computer", job.Computer },
            { "createdUtc", job.CreatedUtc },
            { "startedUtc", job.StartedUtc ?? "" },
            { "requestedStateHash", job.RequestedStateHash.ToLowerInvariant() },
            { "baseSharedSha256", (job.BaseSharedSha256 ?? "").ToLowerInvariant() },
            { "envelopeLength", job.Envelope.LongLength },
            { "envelopeSha256", Sha256Bytes(job.Envelope) },
            { "phase", job.Phase },
            { "attempt", job.Attempt },
            { "nextRetryUtc", job.NextRetryUtc ?? "" },
            { "lastError", job.LastError ?? "" },
            { "fenceGeneration", job.FenceGeneration },
            {
                "s3Result",
                job.S3Result == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        { "publishedFiles", job.S3Result.PublishedFiles },
                        { "completedFiles", job.S3Result.CompletedFiles },
                        { "warnings", job.S3Result.Warnings ?? new string[0] },
                        { "finalManifestSha256", (job.S3Result.FinalManifestSha256 ?? "").ToLowerInvariant() },
                    }
            },
            { "manifestCommitted", job.ManifestCommitted },
        };
        byte[] headerBytes = Encoding.UTF8.GetBytes(json.Serialize(header));
        if (headerBytes.Length > CommitJobHeaderLimit)
            throw new InvalidDataException("The background Commit job record is too large.");
        var clear = new byte[headerBytes.LongLength + 1 + job.Envelope.LongLength];
        Buffer.BlockCopy(headerBytes, 0, clear, 0, headerBytes.Length);
        clear[headerBytes.Length] = (byte)'\n';
        Buffer.BlockCopy(job.Envelope, 0, clear, headerBytes.Length + 1, job.Envelope.Length);
        byte[] encrypted = ProtectedData.Protect(clear, CommitJobEntropy(), DataProtectionScope.CurrentUser);
        string path = CommitJobPath(job.SystemId);
        lock (commitJobGate)
            AtomicWrite(path, encrypted);
    }

    internal CommitJobLoadResult LoadCommitJob(string systemId)
    {
        return LoadCommitJobAt(Path.GetDirectoryName(CommitJobPath(systemId)), systemId);
    }

    // For the startup scan, expectedSystemId may be null: the job then names its own system.
    internal CommitJobLoadResult LoadCommitJobAt(string workspaceRoot, string expectedSystemId)
    {
        string path = Path.Combine(workspaceRoot, CommitJobFilename);
        byte[] protectedBytes;
        lock (commitJobGate)
        {
            if (!File.Exists(path))
                return new CommitJobLoadResult { Status = CommitJobLoadStatus.None };
            try
            {
                protectedBytes = ReadAllBytesWithRetry(path, CommitJobFileLimit);
            }
            catch (Exception error)
            {
                return UnreadableCommitJob("The job file could not be read. " + CleanLine(error.Message, 300));
            }
        }
        byte[] clear;
        try
        {
            clear = ProtectedData.Unprotect(protectedBytes, CommitJobEntropy(), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            return UnreadableCommitJob(
                "The job file could not be unprotected for this Windows user. Sign in with the profile that started the Commit."
            );
        }
        try
        {
            CommitJob job = ParseCommitJob(clear);
            ValidateCommitJob(job, expectedSystemId);
            return new CommitJobLoadResult { Status = CommitJobLoadStatus.Loaded, Job = job };
        }
        catch (Exception error)
        {
            return UnreadableCommitJob("The job file is malformed. " + CleanLine(error.Message, 300));
        }
    }

    private static CommitJobLoadResult UnreadableCommitJob(string reason)
    {
        return new CommitJobLoadResult { Status = CommitJobLoadStatus.Unreadable, Reason = reason };
    }

    internal void DeleteCommitJob(string systemId)
    {
        string path = CommitJobPath(systemId);
        lock (commitJobGate)
            if (File.Exists(path))
                File.Delete(path);
    }

    // The local copies that hold a job file, for the startup scan. Lists only this user's local folders.
    internal string[] CommitJobWorkspaceRoots()
    {
        string parent = LocalWorkspaceParentDirectory();
        var roots = new List<string>();
        foreach (string folder in new[] { "Local Workspaces", "W" })
        {
            string directory = Path.Combine(parent, folder);
            if (!Directory.Exists(directory))
                continue;
            foreach (string workspace in Directory.EnumerateDirectories(directory))
                if (File.Exists(Path.Combine(workspace, CommitJobFilename)))
                    roots.Add(workspace);
        }
        return roots.OrderBy(root => root, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private CommitJob ParseCommitJob(byte[] clear)
    {
        int newline = Array.IndexOf(clear, (byte)'\n', 0, Math.Min(clear.Length, CommitJobHeaderLimit + 1));
        if (newline <= 0)
            throw new InvalidDataException("The job record has no header.");
        Dictionary<string, object> header = ObjectDictionary(
            json.DeserializeObject(new UTF8Encoding(false, true).GetString(clear, 0, newline))
        );
        if (CommitJobLong(header, "version") != CommitJobVersion)
            throw new InvalidDataException("The job record version is not supported.");
        var envelope = new byte[clear.LongLength - newline - 1];
        Buffer.BlockCopy(clear, newline + 1, envelope, 0, envelope.Length);
        if (
            CommitJobLong(header, "envelopeLength") != envelope.LongLength
            || !String.Equals(
                CommitJobText(header, "envelopeSha256"),
                Sha256Bytes(envelope),
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException("The stored Commit request does not match its recorded length and hash.");
        var job = new CommitJob
        {
            JobId = CommitJobText(header, "jobId"),
            SystemId = CommitJobText(header, "systemId"),
            MappedPath = CommitJobText(header, "mappedPath"),
            ResolvedUncPath = CommitJobText(header, "resolvedUncPath"),
            Actor = CommitJobText(header, "actor"),
            Computer = CommitJobText(header, "computer"),
            CreatedUtc = CommitJobText(header, "createdUtc"),
            StartedUtc = CommitJobText(header, "startedUtc"),
            RequestedStateHash = CommitJobText(header, "requestedStateHash"),
            BaseSharedSha256 = CommitJobText(header, "baseSharedSha256"),
            Envelope = envelope,
            Phase = CommitJobText(header, "phase"),
            Attempt = checked((int)CommitJobLong(header, "attempt")),
            NextRetryUtc = CommitJobText(header, "nextRetryUtc"),
            LastError = CommitJobText(header, "lastError"),
            FenceGeneration = CommitJobLong(header, "fenceGeneration"),
            ManifestCommitted = CommitJobBool(header, "manifestCommitted"),
        };
        if (!header.ContainsKey("s3Result"))
            throw new InvalidDataException("The job record is missing s3Result.");
        if (header["s3Result"] != null)
        {
            Dictionary<string, object> s3 = ObjectDictionary(header["s3Result"]);
            job.S3Result = new CommitJobS3Result
            {
                PublishedFiles = checked((int)CommitJobLong(s3, "publishedFiles")),
                CompletedFiles = checked((int)CommitJobLong(s3, "completedFiles")),
                Warnings = ObjectArray(s3.ContainsKey("warnings") ? s3["warnings"] : null)
                    .Select(item =>
                    {
                        var warning = item as string;
                        if (warning == null)
                            throw new InvalidDataException("A stored Commit warning is not text.");
                        return warning;
                    })
                    .ToArray(),
                FinalManifestSha256 = CommitJobText(s3, "finalManifestSha256"),
            };
        }
        return job;
    }

    private static string CommitJobText(Dictionary<string, object> values, string key)
    {
        object value;
        if (!values.TryGetValue(key, out value) || !(value is string))
            throw new InvalidDataException("The job record field " + key + " is missing or not text.");
        return (string)value;
    }

    private static long CommitJobLong(Dictionary<string, object> values, string key)
    {
        object value;
        long parsed;
        if (
            !values.TryGetValue(key, out value)
            || !(value is int || value is long || value is decimal)
            || !Int64.TryParse(
                Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out parsed
            )
        )
            throw new InvalidDataException("The job record field " + key + " is missing or not a whole number.");
        return parsed;
    }

    private static bool CommitJobBool(Dictionary<string, object> values, string key)
    {
        object value;
        if (!values.TryGetValue(key, out value) || !(value is bool))
            throw new InvalidDataException("The job record field " + key + " is missing or not true or false.");
        return (bool)value;
    }

    // The same checks on save and on load, so a job that saves always loads.
    private void ValidateCommitJob(CommitJob job, string expectedSystemId)
    {
        ValidateSystemId(job.SystemId);
        if (expectedSystemId != null && !String.Equals(job.SystemId, expectedSystemId, StringComparison.Ordinal))
            throw new InvalidDataException("The job belongs to a different information system.");
        if (String.IsNullOrEmpty(job.JobId) || job.JobId.Length > 64 || !job.JobId.All(IsCommitJobIdCharacter))
            throw new InvalidDataException("The job identifier is invalid.");
        RequireCommitJobText(job.MappedPath, "mapped path", true);
        RequireCommitJobText(job.ResolvedUncPath, "resolved UNC path", false);
        RequireCommitJobText(job.Actor, "actor", true);
        RequireCommitJobText(job.Computer, "computer", true);
        RequireCommitJobTime(job.CreatedUtc, "created time", true);
        RequireCommitJobTime(job.StartedUtc, "start time", false);
        RequireCommitJobTime(job.NextRetryUtc, "next retry time", false);
        if (!IsSha256(job.RequestedStateHash))
            throw new InvalidDataException("The requested state hash is invalid.");
        if (!String.IsNullOrEmpty(job.BaseSharedSha256) && !IsSha256(job.BaseSharedSha256))
            throw new InvalidDataException("The base shared manifest hash is invalid.");
        if (!CommitJobPhases.Contains(job.Phase ?? "", StringComparer.Ordinal))
            throw new InvalidDataException("The job phase is not recognized.");
        if (job.Attempt < 0 || job.FenceGeneration < 0)
            throw new InvalidDataException("The job attempt or fence generation is negative.");
        if (job.LastError != null && job.LastError.Length > CommitJobErrorLimit)
            throw new InvalidDataException("The job's last error is too long.");
        if (job.S3Result != null)
        {
            CommitJobS3Result s3 = job.S3Result;
            if (s3.PublishedFiles < 0 || s3.CompletedFiles < 0)
                throw new InvalidDataException("The stored publication counts are negative.");
            if (
                s3.Warnings == null
                || s3.Warnings.Length > CommitJobWarningLimit
                || s3.Warnings.Any(warning => warning == null || warning.Length > CommitJobErrorLimit)
            )
                throw new InvalidDataException("The stored publication warnings are missing or too long.");
            if (!String.IsNullOrEmpty(s3.FinalManifestSha256) && !IsSha256(s3.FinalManifestSha256))
                throw new InvalidDataException("The stored final manifest hash is invalid.");
        }
        if (job.ManifestCommitted && (job.S3Result == null || !IsSha256(job.S3Result.FinalManifestSha256)))
            throw new InvalidDataException("A committed manifest needs its stored publication result.");
        ValidateCommitJobEnvelope(job.Envelope);
    }

    private static bool IsCommitJobIdCharacter(char value)
    {
        return value >= 'a' && value <= 'z'
            || value >= 'A' && value <= 'Z'
            || value >= '0' && value <= '9'
            || value == '-';
    }

    private static void RequireCommitJobText(string value, string label, bool required)
    {
        if (required && String.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("The job's " + label + " is missing.");
        if (value != null && (value.Length > CommitJobTextLimit || value.Any(Char.IsControl)))
            throw new InvalidDataException("The job's " + label + " is too long or has control characters.");
    }

    private static void RequireCommitJobTime(string value, string label, bool required)
    {
        DateTime parsed;
        if (String.IsNullOrEmpty(value) && !required)
            return;
        if (
            String.IsNullOrEmpty(value)
            || value.Length > 64
            || !DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out parsed
            )
        )
            throw new InvalidDataException("The job's " + label + " is missing or invalid.");
    }

    // The limits workspace-publish enforces: a 100 MB request, a valid records object and a 50 MB CSV backup.
    private void ValidateCommitJobEnvelope(byte[] envelope)
    {
        if (envelope == null || envelope.LongLength <= 0 || envelope.LongLength > ManifestLimit * 2)
            throw new InvalidDataException("The stored Commit request is empty or exceeds the 100 MB safety limit.");
        Dictionary<string, object> value = ObjectDictionary(
            json.DeserializeObject(new UTF8Encoding(false, true).GetString(envelope))
        );
        if (!value.ContainsKey("database") || !value.ContainsKey("csv"))
            throw new InvalidDataException("The stored Commit request is missing its records or CSV backup.");
        var csv = value["csv"] as string;
        if (csv == null || Encoding.UTF8.GetByteCount(csv) > ManifestLimit)
            throw new InvalidDataException("The stored CSV backup is missing or exceeds the 50 MB safety limit.");
        ValidateDatabaseObject(ObjectDictionary(value["database"]));
    }
}
