using System;
using System.IO;

// The Commit gate. Before Commit's first write to the system folder (PublishWorkspace, inside the system's lock), the
// records in the system folder are read and checked: the bytes of the records catalog against its checksum file, and
// every organization's records section against the catalog. A damaged or missing part refuses the Commit there. The
// request was already saved in the local copy, so the work is kept.
//
// The sections are read by ReadManifestOptimized, which skips them only when this computer read and checked the same
// catalog in the last 10 minutes. SaveManifest then finds that check fresh, so one Commit reads the sections once.
internal sealed partial class PortableStorage
{
    private const string CommitRecordsCheckKey = "raptor-commit-records-check";

    // Returns the SHA-256 of the records catalog as the system folder holds it now, checked, or the absent-file value
    // when the system folder has no records yet. An interrupted storage transaction in the system folder is completed
    // first (RecoverTransactions), as SaveManifest did later in the same Commit before this check existed. A file or
    // network error is thrown as it is, so the background Commit job pauses and tries again.
    private string CheckSharedRecordsBeforeCommit(string sharedRoot, string sharedManifest, Action requireLease)
    {
        requireLease();
        if (!File.Exists(sharedManifest))
            return AbsentSharedManifestHash;
        try
        {
            RecoverTransactions(sharedRoot);
            string expected = ReadManifestChecksumHash(sharedManifest, false);
            bool cacheHit;
            ReadManifestOptimized(sharedRoot, sharedManifest, out cacheHit);
            // The recent check was accepted on the checksum file's text and the catalog's length and time. The
            // catalog's bytes are hashed here, so a catalog changed without those moving is still refused.
            if (
                cacheHit
                && !String.Equals(
                    Sha256Bytes(ReadAllBytesWithRetry(sharedManifest, ManifestLimit)),
                    expected,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new InvalidDataException("The records file failed its SHA-256 integrity check.");
            return expected;
        }
        catch (InvalidDataException error)
        {
            var refusal = new InvalidDataException(
                "This Commit run stopped before it copied any records or documents to the system folder: "
                    + error.Message
                    + " Your changes are kept in the local copy on this computer.",
                error
            );
            refusal.Data[CommitRecordsCheckKey] = true;
            throw refusal;
        }
    }

    // True for the refusal above. The background Commit job ends as failed and is kept (CommitJobFailure): running it
    // again cannot repair the records in the system folder, and a failed job releases its lease for the operator.
    private static bool IsCommitRecordsCheckFailed(Exception error)
    {
        return error is InvalidDataException && error.Data.Contains(CommitRecordsCheckKey);
    }
}
