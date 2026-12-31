using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The record of a Commit that runs in the background (BG-1 of the background Commit plan). It lives in the local copy,
// protected for this Windows user, so a Commit stopped by a closed window, a sign-out or a lost share can resume later.
// It extends, and does not replace, the publication journal (workspace-publication.json).
//
// The protected file holds the job's fields as one JSON line, then a line break, then the {database, csv} request
// exactly as the page sends it to workspace-publish. The request can be 100 MB, so it is kept as raw bytes rather than
// as a string inside the JSON, which would escape it and outgrow the serializer's limit.
//
// This file holds the record and its checks; PortableCommitJobFile.cs reads and writes the protected file.
internal sealed partial class PortableStorage
{
    internal const string CommitJobFilename = "commit-job.json";
    private const int CommitJobVersion = 1;

    // The limits agree with each other: a JSON escape is at most 6 bytes a character, so the worst case header is
    // 6 x (4 x 1024 text + 4000 last error + 200 x 300 warnings) plus a few hundred bytes of names, about 410 KB.
    private const int CommitJobHeaderLimit = 512 * 1024;
    private const int CommitJobTextLimit = 1024;
    private const int CommitJobErrorLimit = 4000;
    private const int CommitJobWarningLimit = 200;
    private const int CommitJobWarningLength = 300;
    private const long CommitJobFileLimit = ManifestLimit * 2 + 1024L * 1024;
    private static readonly string[] CommitJobPhases =
    {
        "accepted",
        "lease",
        // Reserved: S2 runs inside the publish step (PortableCommitJobWorker.cs), so no job writes it, but a job file
        // that has it still loads and goes on from the lease step.
        "queued-moves",
        "publish",
        "audit",
        "marker-clear-pending",
        "paused",
        // The lease was lost or the fence moved, so the worker stopped writing to the system folder; it does not
        // retry on its own (PortableCommitJobWorker.cs).
        "stopped",
        "needs-reconciliation",
        "failed",
    };

    internal sealed class CommitJobS3Result
    {
        public int PublishedFiles;
        public int CompletedFiles;
        public string[] Warnings = new string[0];
        public string FinalManifestSha256 = "";

        // For the job's COMMIT audit line (BG-4), worded as the page's foreground line. WarningCount is the full count,
        // which Warnings may cut short. Resumed: an earlier run of this job had already started the publish.
        public bool NoChanges;
        public bool EvidenceFastPath;
        public int PublishedReports;
        public int PublishedErrorReports;
        public int WarningCount;
        public bool Resumed;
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

        // Extra fields, which a release before them ignores and leaves out when it saves the job. HandedOver:
        // the page's lease was handed to this job, and the fence then had this name and FenceGeneration
        // (PortableCommitJobHandOver.cs). LocalStateHash: the state hash of the records in the local copy when the job
        // was made, "" when there were none or they could not be read.
        public bool HandedOver;
        public string FenceSessionId = "";
        public string LocalStateHash = "";

        // Another extra field: what the job still writes after its COMMIT line (PortableCommitLate.cs). From then on
        // Envelope is the request as published.
        public CommitLateCopies LateCopies;

        // Stored with ManifestCommitted before the audit step, so a re-run counts from what the first run published.
        public CommitJobS3Result S3Result;
        public bool ManifestCommitted;

        // Set when a run first calls PublishWorkspace, and never cleared.
        public bool PublishStarted;

        // S4 is done: the job's COMMIT audit line is in the audit log, or it needed none (PortableCommitJobAudit.cs).
        public bool AuditRecorded;

        // The earliest time a run reached S4, saved before its append, so a later run still reads the daily audit file
        // that append named after the clock moved (PortableCommitJobAudit.cs).
        public string AuditFromUtc = "";

        // Not stored: PublishWorkspace's answer from this launcher's run, for the page's Commit summary.
        public string PublishResponse = "";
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

    // Brings the fields a Commit fills in as it runs (the last error and the publication warnings) inside the limits,
    // so the checkpoint written right after the shared manifest is committed never fails on size. The warning count
    // keeps the full number before the list is cut short. SaveCommitJob calls it, and calling it again changes nothing.
    internal static void BoundCommitJob(CommitJob job)
    {
        if (job.LastError != null && job.LastError.Length > CommitJobErrorLimit)
            job.LastError = job.LastError.Substring(0, CommitJobErrorLimit);
        if (job.S3Result != null)
        {
            int count = job.S3Result.Warnings == null ? 0 : job.S3Result.Warnings.Length;
            job.S3Result.WarningCount = Math.Max(job.S3Result.WarningCount, count);
            job.S3Result.Warnings = BoundCommitJobWarnings(job.S3Result.Warnings);
        }
    }

    // Keeps the first warnings, each as one line of at most CommitJobWarningLength characters, and replaces the rest
    // with a count, so any list PublishWorkspace returns fits the record.
    internal static string[] BoundCommitJobWarnings(IEnumerable<string> warnings)
    {
        string[] clean = (warnings ?? new string[0])
            .Select(warning => CleanLine(warning, CommitJobWarningLength))
            .ToArray();
        if (clean.Length <= CommitJobWarningLimit)
            return clean;
        int omitted = clean.Length - (CommitJobWarningLimit - 1);
        return clean
            .Take(CommitJobWarningLimit - 1)
            .Concat(new[] { omitted.ToString(CultureInfo.InvariantCulture) + " more warnings were not stored." })
            .ToArray();
    }

    private byte[] CommitJobHeaderBytes(CommitJob job)
    {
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
            { "handedOver", job.HandedOver },
            { "fenceSessionId", job.FenceSessionId ?? "" },
            { "localStateHash", (job.LocalStateHash ?? "").ToLowerInvariant() },
            {
                "s3Result",
                job.S3Result == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        { "publishedFiles", job.S3Result.PublishedFiles },
                        { "completedFiles", job.S3Result.CompletedFiles },
                        { "warnings", job.S3Result.Warnings },
                        { "finalManifestSha256", (job.S3Result.FinalManifestSha256 ?? "").ToLowerInvariant() },
                        { "noChanges", job.S3Result.NoChanges },
                        { "evidenceFastPath", job.S3Result.EvidenceFastPath },
                        { "publishedReports", job.S3Result.PublishedReports },
                        { "publishedErrorReports", job.S3Result.PublishedErrorReports },
                        { "warningCount", job.S3Result.WarningCount },
                        { "resumed", job.S3Result.Resumed },
                    }
            },
            { "manifestCommitted", job.ManifestCommitted },
            { "publishStarted", job.PublishStarted },
            { "auditRecorded", job.AuditRecorded },
            { "auditFromUtc", job.AuditFromUtc ?? "" },
            { "lateCopies", LateCopiesHeader(job.LateCopies) },
        };
        byte[] headerBytes = Encoding.UTF8.GetBytes(json.Serialize(header));
        // Does not trip for a validated job: the field limits are sized so that even fully escaped they fit.
        if (headerBytes.Length > CommitJobHeaderLimit)
            throw new InvalidDataException("The background Commit job record is too large.");
        return headerBytes;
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
            HandedOver = header.ContainsKey("handedOver") && CommitJobBool(header, "handedOver"),
            FenceSessionId = header.ContainsKey("fenceSessionId") ? CommitJobText(header, "fenceSessionId") : "",
            LocalStateHash = header.ContainsKey("localStateHash") ? CommitJobText(header, "localStateHash") : "",
            ManifestCommitted = CommitJobBool(header, "manifestCommitted"),
            PublishStarted = CommitJobBool(header, "publishStarted"),
            AuditRecorded = CommitJobBool(header, "auditRecorded"),
            AuditFromUtc = CommitJobText(header, "auditFromUtc"),
            LateCopies = ParseLateCopies(header),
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
                NoChanges = CommitJobBool(s3, "noChanges"),
                EvidenceFastPath = CommitJobBool(s3, "evidenceFastPath"),
                PublishedReports = checked((int)CommitJobLong(s3, "publishedReports")),
                PublishedErrorReports = checked((int)CommitJobLong(s3, "publishedErrorReports")),
                WarningCount = checked((int)CommitJobLong(s3, "warningCount")),
                Resumed = CommitJobBool(s3, "resumed"),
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
        RequireCommitJobTime(job.AuditFromUtc, "audit start time", false);
        if (!IsSha256(job.RequestedStateHash))
            throw new InvalidDataException("The requested state hash is invalid.");
        if (!String.IsNullOrEmpty(job.BaseSharedSha256) && !IsSha256(job.BaseSharedSha256))
            throw new InvalidDataException("The base shared manifest hash is invalid.");
        if (!CommitJobPhases.Contains(job.Phase ?? "", StringComparer.Ordinal))
            throw new InvalidDataException("The job phase is not recognized.");
        if (job.Attempt < 0 || job.FenceGeneration < 0)
            throw new InvalidDataException("The job attempt or fence generation is negative.");
        if (!String.IsNullOrEmpty(job.FenceSessionId))
            ValidateSessionId(job.FenceSessionId);
        if (job.HandedOver && (String.IsNullOrEmpty(job.FenceSessionId) || job.FenceGeneration < 1))
            throw new InvalidDataException("A job that was handed Full Access does not say which.");
        if (!String.IsNullOrEmpty(job.LocalStateHash) && !IsSha256(job.LocalStateHash))
            throw new InvalidDataException("The local records hash is invalid.");
        if (job.LastError != null && job.LastError.Length > CommitJobErrorLimit)
            throw new InvalidDataException("The job's last error is too long.");
        if (job.S3Result != null)
        {
            CommitJobS3Result s3 = job.S3Result;
            if (
                s3.PublishedFiles < 0
                || s3.CompletedFiles < 0
                || s3.PublishedReports < 0
                || s3.PublishedErrorReports < 0
                || s3.Warnings != null && s3.WarningCount < s3.Warnings.Length
            )
                throw new InvalidDataException("The stored publication counts are negative or short.");
            if (
                s3.Warnings == null
                || s3.Warnings.Length > CommitJobWarningLimit
                || s3.Warnings.Any(warning => warning == null || warning.Length > CommitJobWarningLength)
            )
                throw new InvalidDataException("The stored publication warnings are missing or too long.");
            if (!String.IsNullOrEmpty(s3.FinalManifestSha256) && !IsSha256(s3.FinalManifestSha256))
                throw new InvalidDataException("The stored final manifest hash is invalid.");
        }
        if (job.ManifestCommitted && (job.S3Result == null || !IsSha256(job.S3Result.FinalManifestSha256)))
            throw new InvalidDataException("A committed manifest needs its stored publication result.");
        if (job.AuditRecorded && !job.ManifestCommitted)
            throw new InvalidDataException("The job's audit step is recorded before its records were committed.");
        ValidateLateCopies(job.LateCopies);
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
