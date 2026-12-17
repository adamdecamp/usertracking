using System;
using System.IO;
using System.Text.RegularExpressions;

/// <summary>
/// Attaches a stored Compliance Snapshot or Organization Notice to an Outlook
/// draft: the local copy's waiting report first, otherwise the one in the
/// system's Reports folder. The browser names the stored report and its SHA-256
/// instead of uploading the PDF again, so the attachment is the exact audited
/// copy and nothing outside the Reports folders can be attached.
/// </summary>
internal sealed partial class PortableStorage
{
    private static readonly Regex ComplianceReportFilenamePattern = new Regex(
        @"^(Compliance-Snapshot|Organization-Notice)_[A-Za-z0-9_-]{1,160}\.pdf$",
        RegexOptions.CultureInvariant
    );

    /// <summary>True for an Organization Notice stored in Reports (a Compliance Snapshot otherwise).</summary>
    internal static bool IsOrganizationNoticeReport(string filename)
    {
        return filename != null && filename.StartsWith("Organization-Notice_", StringComparison.Ordinal);
    }

    /// <summary>
    /// A draft carries one kind of attachment, except an Organization Notice: for an
    /// organization whose users are not emailed directly, its stored report, the
    /// organization's compliance spreadsheet and the templates its users need go to
    /// the group email together.
    /// </summary>
    internal static void ValidateOutlookAttachmentKinds(
        bool templates,
        bool snapshot,
        bool spreadsheet,
        bool report,
        string reportFilename,
        bool saarCopy
    )
    {
        if (report && IsOrganizationNoticeReport(reportFilename))
        {
            if (!snapshot || !spreadsheet || saarCopy)
                throw new InvalidDataException(
                    "An Organization Notice draft attaches its report and the organization's compliance spreadsheet, and only managed templates besides."
                );
            return;
        }
        if ((templates ? 1 : 0) + (snapshot ? 1 : 0) + (report ? 1 : 0) + (saarCopy ? 1 : 0) > 1)
            throw new InvalidDataException(
                "Only one kind of attachment (template documents, an organization snapshot, a Compliance Snapshot, or a SAAR copy) can be added to an Outlook draft."
            );
    }

    internal static void ValidateOutlookReportReference(string filename, string expectedSha256)
    {
        if (
            String.IsNullOrEmpty(filename)
            || filename.Length > 180
            || !ComplianceReportFilenamePattern.IsMatch(filename)
            || !String.Equals(Path.GetFileName(filename), filename, StringComparison.Ordinal)
        )
            throw new InvalidDataException("The report attachment name is invalid.");
        if (!IsSha256(expectedSha256))
            throw new InvalidDataException("The report attachment checksum is invalid.");
    }

    /// <summary>Copies the stored report to a private temporary folder after checking its checksum and PDF structure.</summary>
    public string StageOutlookReportAttachment(string systemId, string filename, string expectedSha256)
    {
        ValidateOutlookReportReference(filename, expectedSha256);
        // A report waiting for Session Commit is attached from the local copy, so the draft never waits on the
        // system folder. One that was already committed is read from System/Reports.
        byte[] bytes = LocalReportForAttachment(systemId, filename);
        if (bytes == null || !String.Equals(Sha256Bytes(bytes), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            string source = Path.Combine(Root(systemId), SystemDirectoryName, "Reports", filename);
            if (File.Exists(source))
                bytes = ReadAllBytesWithRetry(source, 25L * 1024 * 1024);
            else if (bytes == null)
                throw new FileNotFoundException(
                    "The report is no longer in this system's Reports folder, so it was not attached."
                );
        }
        if (!String.Equals(Sha256Bytes(bytes), expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The stored report changed after it was generated, so it was not attached.");
        string directory = Path.Combine(
                Path.GetTempPath(),
                "RAPTOR",
                "Outlook Attachments",
                Guid.NewGuid().ToString("N")
            ),
            destination = Path.Combine(directory, filename);
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(destination, bytes);
            string validationError;
            if (!TryValidateEvidenceFile(destination, out validationError))
                throw new InvalidDataException("The report did not pass PDF validation. " + validationError);
            return destination;
        }
        catch
        {
            try
            {
                if (File.Exists(destination))
                    File.Delete(destination);
            }
            catch { }
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, false);
            }
            catch { }
            throw;
        }
    }
}
