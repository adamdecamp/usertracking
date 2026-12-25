using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

internal sealed partial class PortableStorage
{
    // Local copies whose SHA-256 was checked in this launcher run, by full path. A copy is hashed again only when its
    // size or time changes, so a committed Document is hashed at most once per change.
    private readonly Dictionary<string, Tuple<long, long, string>> committedCopyHashes = new Dictionary<
        string,
        Tuple<long, long, string>
    >(StringComparer.OrdinalIgnoreCase);
    private readonly object committedCopyHashGate = new object();

    // Test hook: runs with the local copy's path just before its receipt sizes and times are recorded.
    internal static Action<string> BeforeCommittedCopyReceiptForTests { get; set; }

    // Commit adds the size and time of both copies to the receipt. A later read uses them to tell, from file metadata
    // alone, that neither copy changed since Commit. The local size and time are recorded only when the local copy
    // still hashes to expectedSha256 (a local read) and did not change while it was hashed; otherwise the first read
    // hashes it again. Never throws: without the sizes and times, reads use the system folder as before.
    private static void RecordCommittedCopyReceipt(
        Dictionary<string, object> entry,
        string localPath,
        string sharedPath,
        string expectedSha256
    )
    {
        try
        {
            if (BeforeCommittedCopyReceiptForTests != null)
                BeforeCommittedCopyReceiptForTests(localPath);
            var local = new FileInfo(localPath);
            var shared = new FileInfo(sharedPath);
            if (!local.Exists || !shared.Exists || !IsSha256(expectedSha256))
                return;
            long length = local.Length,
                ticks = local.LastWriteTimeUtc.Ticks;
            string actual = TryFileHash(localPath);
            local.Refresh();
            entry["sharedLength"] = shared.Length;
            entry["sharedLastWriteUtcTicks"] = shared.LastWriteTimeUtc.Ticks;
            if (
                !local.Exists
                || local.Length != length
                || local.LastWriteTimeUtc.Ticks != ticks
                || !String.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)
            )
                return;
            entry["localLength"] = length;
            entry["localLastWriteUtcTicks"] = ticks;
        }
        catch { }
    }

    // For reads only (file bytes, evidence-exists, evidence-status). Writes and moves keep ResolveEvidencePath, and
    // Open file location keeps showing the system-folder file.
    private string ResolveEvidenceReadPath(string systemId, string relative, out string evidenceRoot)
    {
        // Read-Only: without a lease held in this launcher's memory, the local copy is never used, because it can hold
        // files nobody committed.
        if (!HoldsAnyLeaseLocally(systemId))
        {
            evidenceRoot = Root(systemId);
            return SafeRelativePath(evidenceRoot, relative);
        }
        // One read of the local evidence map serves both the path lookup and the committed-copy check.
        var records = ReadLocalEvidenceMap(systemId);
        // A file whose move waits for Commit: Q, P and its other old names read the same bytes.
        Dictionary<string, object> moving = FindShareMoveEntry(systemId, records, relative);
        if (moving != null)
            return CommittedEntryReadPath(systemId, moving, records, out evidenceRoot);
        string path = ResolveEvidencePathFromMap(systemId, relative, records, out evidenceRoot);
        if (!String.Equals(evidenceRoot, Root(systemId), StringComparison.OrdinalIgnoreCase))
            return path;
        string local = CommittedLocalEvidenceCopy(systemId, relative, records);
        if (local == null)
            return CommittedAliasReadPath(systemId, relative, records, path, out evidenceRoot);
        evidenceRoot = LocalWorkspaceRoot(systemId);
        return local;
    }

    // The verified '<Org> Complete' copy Commit left for this system-folder path, or null to read the system folder.
    // Full Access only: Read-Only sessions hold no editor lease and keep reading the system folder. The copy is used
    // only when its bytes are the bytes Commit published (sha256 == publishedSha256, checked again by hash whenever
    // the local copy's size or time changed) and the system-folder file still has the size and time Commit recorded,
    // so a later change to the system-folder file is read from there and never hidden. That check is one metadata
    // query; the file's contents are not read from the system folder.
    private string CommittedLocalEvidenceCopy(
        string systemId,
        string relative,
        Dictionary<string, Dictionary<string, object>> records
    )
    {
        lock (mapGate)
            if (!heldLeases.ContainsKey(systemId))
                return null;
        try
        {
            Dictionary<string, object> entry;
            if (
                !records.TryGetValue((relative ?? "").Replace('\\', '/'), out entry)
                || Convert.ToBoolean(entry["pending"], CultureInfo.InvariantCulture)
                || !entry.ContainsKey("publishedSha256")
            )
                return null;
            string sha256 = Convert.ToString(entry["sha256"], CultureInfo.InvariantCulture);
            if (
                !String.Equals(
                    sha256,
                    Convert.ToString(entry["publishedSha256"], CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return null;
            long sharedLength,
                sharedTicks,
                localLength,
                localTicks;
            if (
                !TryReceiptNumber(entry, "sharedLength", out sharedLength)
                || !TryReceiptNumber(entry, "sharedLastWriteUtcTicks", out sharedTicks)
            )
                return null;
            string workspace = LocalWorkspaceRoot(systemId),
                localPath = SafeRelativePath(
                    workspace,
                    Convert.ToString(entry["localPath"], CultureInfo.InvariantCulture)
                );
            var local = new FileInfo(localPath);
            if (!local.Exists || local.Length != sharedLength || local.Length > EvidenceLimit)
                return null;
            // While a move waits for Commit, the receipt describes the system-folder file still at shareSource.
            var shared = new FileInfo(
                SafeRelativePath(
                    Root(systemId),
                    MapField(entry, "shareSource") ?? Convert.ToString(entry["destination"], CultureInfo.InvariantCulture)
                )
            );
            if (!shared.Exists || shared.Length != sharedLength || shared.LastWriteTimeUtc.Ticks != sharedTicks)
                return null;
            bool unchangedSinceCommit =
                TryReceiptNumber(entry, "localLength", out localLength)
                && TryReceiptNumber(entry, "localLastWriteUtcTicks", out localTicks)
                && local.Length == localLength
                && local.LastWriteTimeUtc.Ticks == localTicks;
            return unchangedSinceCommit || CommittedCopyHashMatches(local, sha256) ? localPath : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private bool CommittedCopyHashMatches(FileInfo local, string expected)
    {
        long length = local.Length,
            ticks = local.LastWriteTimeUtc.Ticks;
        Tuple<long, long, string> known;
        lock (committedCopyHashGate)
            if (
                committedCopyHashes.TryGetValue(local.FullName, out known)
                && known.Item1 == length
                && known.Item2 == ticks
            )
                return String.Equals(known.Item3, expected, StringComparison.OrdinalIgnoreCase);
        string actual = TryFileHash(local.FullName);
        local.Refresh();
        if (!IsSha256(actual) || local.Length != length || local.LastWriteTimeUtc.Ticks != ticks)
            return false;
        lock (committedCopyHashGate)
        {
            if (committedCopyHashes.Count >= 4096)
                committedCopyHashes.Clear();
            committedCopyHashes[local.FullName] = Tuple.Create(length, ticks, actual);
        }
        return String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReceiptNumber(Dictionary<string, object> entry, string key, out long value)
    {
        value = 0;
        if (!entry.ContainsKey(key) || entry[key] == null)
            return false;
        try
        {
            value = Convert.ToInt64(entry[key], CultureInfo.InvariantCulture);
            return value >= 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
