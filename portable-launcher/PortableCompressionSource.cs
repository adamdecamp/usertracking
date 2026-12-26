using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    private const string CompressSharedRefusal =
        "Loose PDFs are compressed only in the protected local copy. Evidence in the system folder is never modified by the compression workflow.";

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
            live = ResolveLocalEvidencePath(systemId, relative, out liveRoot);
        }
        catch (FileNotFoundException) { }
        catch (PathTooLongException) { }
        Dictionary<string, object> zipped = null;
        var records = ReadLocalEvidenceMap(systemId);
        // An entry whose name the move ledger holds is another Document's. The ZIP of this PDF then waits under a free
        // name (PortableShareMovesZipNames.cs), and the resolver finds it.
        if (IsLedgerOccupied(records, relative.Replace('\\', '/') + ".zip"))
            receipt = live != null && live.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? live : null;
        else if (records.TryGetValue(relative.Replace('\\', '/') + ".zip", out zipped))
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
        // A live path inside New SAARs is never compressed, and no other copy is picked in its place.
        if (liveParts != null && liveParts.Take(liveParts.Length - 1).Any(IsNewSaarsDirectory))
            throw new InvalidDataException("Only active evidence files can be compressed.");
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
        {
            // Only the local copy is compressed, so a file found only in the system folder is refused here,
            // without reading the share or recovering its transactions.
            source = ResolveLocalEvidencePath(systemId, relative, out root);
            if (source == null)
                throw new InvalidOperationException(CompressSharedRefusal);
        }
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
