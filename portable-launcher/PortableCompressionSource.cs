using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    // Picks the file CompressEvidence works on when the canonical local path is not there. Returns
    // the "already done" reply when only a committed receipt is left; otherwise null, with root and
    // source set.
    private string ResolveCompressionSource(
        string systemId,
        string relative,
        string localRoot,
        out string root,
        out string source
    )
    {
        root = null;
        source = null;
        // A loose PDF that is live now (a pending record or alias for this path) wins
        // over a '<relative>.zip' receipt: after a Commit that receipt points into
        // '<Org> Complete', and a re-submitted PDF with the same name must be compressed,
        // not reported as already done or as missing. A ZIP the resolver finds through
        // an alias is an earlier compression of this PDF, so the receipt handles it.
        string liveRoot = null,
            live = null,
            receipt = null;
        try
        {
            live = ResolveEvidencePath(systemId, relative, out liveRoot);
        }
        catch (FileNotFoundException) { }
        catch (PathTooLongException) { }
        Dictionary<string, object> zipped;
        if (ReadLocalEvidenceMap(systemId).TryGetValue(relative.Replace('\\', '/') + ".zip", out zipped))
            receipt = SafeRelativePath(
                localRoot,
                Convert.ToString(zipped["localPath"], CultureInfo.InvariantCulture)
            );
        bool committedReceipt = receipt != null && IsFinalCompleteLocalEvidencePath(localRoot, receipt);
        // Any '<Org> Complete' folder, its Pending Upload included, holds no live submission.
        string[] liveParts =
            live != null && IsLocalWorkspaceRoot(systemId, liveRoot)
                ? Relative(localRoot, live).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : null;
        if (
            liveParts != null
            && live.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            && File.Exists(live)
            && !liveParts.Take(liveParts.Length - 1).Any(IsCompleteStorageDirectory)
        )
        {
            root = liveRoot;
            source = live;
        }
        else if (receipt != null && !committedReceipt)
        {
            root = localRoot;
            source = receipt.Substring(0, receipt.Length - 4);
        }
        else if (committedReceipt)
        {
            // Only the Complete receipt is left: a retry after Commit is already done when the
            // committed ZIP still holds the receipt's PDF, and it stays committed (not pending).
            if (!IsCommittedReceiptIntact(zipped, receipt))
                throw new FileNotFoundException("The selected PDF no longer exists.");
            return CommittedCompressionResult(relative);
        }
        else
            source = ResolveEvidencePath(systemId, relative, out root);
        return null;
    }

    // True when the receipt's committed '<Org> Complete' ZIP still exists, is valid evidence and
    // holds the receipt's PDF.
    private static bool IsCommittedReceiptIntact(Dictionary<string, object> receipt, string zipPath)
    {
        object recorded;
        string hash =
                receipt.TryGetValue("pdfSha256", out recorded) && recorded != null
                    ? Convert.ToString(recorded, CultureInfo.InvariantCulture)
                    : "",
            validationError;
        return IsSha256(hash.ToLowerInvariant())
            && File.Exists(zipPath)
            && TryValidateEvidenceFile(zipPath, out validationError)
            && String.Equals(hash, EvidencePdfSha256(zipPath), StringComparison.OrdinalIgnoreCase);
    }

    private string CommittedCompressionResult(string relative)
    {
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "compressed", relative.Replace('\\', '/') + ".zip" },
                { "alreadyCompleted", true },
                { "sourceRemoved", true },
                { "sourcePreserved", false },
            }
        );
    }
}
