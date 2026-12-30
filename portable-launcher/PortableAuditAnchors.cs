using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

// Verifies the signed audit-anchor log that protects the audit chain's head. Moved out of PortableStorage.cs with the
// incremental check, which verifies only the anchors added since this run last verified the log.
internal sealed partial class PortableStorage
{
    // Verifies the audit chain and its anchor and saves the checkpoint, for the audit check and the audit listing.
    private AuditState VerifyAuditAndAnchor(string directory, bool retry)
    {
        AuditState state = retry ? VerifyAuditChainWithRetry(directory) : VerifyAuditChain(directory);
        EnsureAuditAnchor(directory, state, false);
        SaveAuditCheckpoint(directory, state);
        return state;
    }

    // repair is true only for an append, which holds audit-chain.lock: it writes the first anchor, or one that catches
    // up with entries written without one. Reads (Verify, the viewer, operators, last logon) check the log and never write.
    private void EnsureAuditAnchor(string directory, AuditState audit, bool repair)
    {
        string root = Path.GetDirectoryName(Path.GetDirectoryName(directory));
        if (String.IsNullOrWhiteSpace(root))
            throw new InvalidDataException("The audit root could not be resolved.");
        string path = Path.Combine(directory, AuditAnchorFilename),
            expectedLocalHash = ExpectedLocalAuditAnchorHash(root);
        if (!File.Exists(path))
        {
            if (!String.Equals(expectedLocalHash, AuditGenesisHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "The cryptographic audit-anchor log is missing after this Windows user previously verified it."
                );
            audit.AnchorHash = AuditGenesisHash;
            audit.AnchoredEntries = 0;
            audit.AnchorLength = 0;
            if (repair)
                AppendAuditAnchor(directory, audit);
            return;
        }
        // An append writes at this length, so it comes from the opened file.
        long length = OpenedAuditFileLength(path, -1);
        if (length < 0)
            length = new FileInfo(path).Length;
        if (length <= 0 || length > AuditFileLimit)
            throw new InvalidDataException("The cryptographic audit-anchor log is empty or exceeds its size limit.");
        // Every audited action used to re-read the whole anchor log and verify every anchor's signature, and then read the
        // whole audit history to confirm the newest anchor, so each action took longer as the system was used. This run
        // remembers how much of the log it has verified. When the last verified line is still exactly as it was, only the
        // lines added since are verified. A full audit-chain verification, or restarting the launcher, verifies it all again.
        AuditAnchorCheckpoint checkpoint;
        lock (anchorCheckpointGate)
            anchorCheckpoints.TryGetValue(path, out checkpoint);
        bool resume = checkpoint != null && length >= checkpoint.Length && AuditAnchorLineUnchanged(path, checkpoint);
        var anchors = resume ? checkpoint.State.Clone() : new AuditAnchorState();
        long start = resume ? checkpoint.Length : 0,
            lastLineStart = resume ? checkpoint.LastLineStart : -1;
        string lastLineHash = resume ? checkpoint.LastLineHash : null;
        byte[] added = length == start ? new byte[0] : ReadAuditAnchorBytes(path, start, length - start);
        var strict = new UTF8Encoding(false, true);
        int lineStart = 0;
        for (int index = 0; index <= added.Length; index++)
        {
            if (index < added.Length && added[index] != (byte)'\n')
                continue;
            int lineEnd = index;
            if (lineEnd > lineStart && added[lineEnd - 1] == (byte)'\r')
                lineEnd--;
            if (index == added.Length && lineEnd == lineStart)
                break;
            string line;
            try
            {
                line = strict.GetString(added, lineStart, lineEnd - lineStart);
            }
            catch
            {
                throw new InvalidDataException("The cryptographic audit-anchor log contains invalid text.");
            }
            VerifyAuditAnchorLine(line, anchors);
            // The remembered line includes its newline, exactly the bytes from its start to the end of the verified log.
            lastLineStart = start + lineStart;
            lastLineHash = Sha256Bytes(AuditAnchorRange(added, lineStart, Math.Min(index + 1, added.Length)));
            lineStart = index + 1;
        }
        if (anchors.Count == 0)
            throw new InvalidDataException("The cryptographic audit-anchor log contains no anchors.");
        if (
            !String.Equals(expectedLocalHash, AuditGenesisHash, StringComparison.OrdinalIgnoreCase)
            && !anchors.Hashes.Contains(expectedLocalHash)
        )
            throw new InvalidDataException(
                "The cryptographic audit-anchor log no longer contains the last head verified by this Windows user."
            );
        if (anchors.Entries > audit.Entries)
            throw new InvalidDataException("The cryptographic audit anchor is ahead of the audit log.");
        if (
            anchors.Entries == audit.Entries
            && !String.Equals(anchors.HeadHash, audit.HeadHash, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("The cryptographic audit anchor does not match the audit head.");
        // The newest anchor must name a head the audit chain really had. That needs a scan of the whole history, unless this
        // run already confirmed that exact anchor (or wrote it from the verified chain).
        bool prefixKnown =
            resume
            && checkpoint.ConfirmedEntries == anchors.Entries
            && String.Equals(checkpoint.ConfirmedHead, anchors.HeadHash, StringComparison.OrdinalIgnoreCase);
        if (
            anchors.Entries < audit.Entries
            && !prefixKnown
            && !String.Equals(
                VerifiedRecentHash(audit, anchors.Entries) ?? AuditHeadAtSequence(directory, anchors.Entries),
                anchors.HeadHash,
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException("The cryptographic audit anchor is not a valid prefix of the audit chain.");
        audit.AnchorHash = anchors.Hash;
        audit.AnchoredEntries = anchors.Entries;
        audit.AnchorLength = length;
        long confirmedEntries = anchors.Entries;
        string confirmedHead = anchors.HeadHash;
        if (repair && anchors.Entries < audit.Entries)
        {
            AppendAuditAnchor(directory, audit);
            confirmedEntries = audit.Entries;
            confirmedHead = audit.HeadHash;
        }
        // Remember only a log that ends with a complete line, so the next action starts exactly where this one stopped.
        bool complete = added.Length > 0 ? added[added.Length - 1] == (byte)'\n' : resume;
        var next =
            complete && lastLineStart >= 0
                ? new AuditAnchorCheckpoint
                {
                    Length = length,
                    LastLineStart = lastLineStart,
                    LastLineHash = lastLineHash,
                    State = anchors.Clone(),
                    ConfirmedEntries = confirmedEntries,
                    ConfirmedHead = confirmedHead,
                }
                : null;
        lock (anchorCheckpointGate)
        {
            if (next != null)
                anchorCheckpoints[path] = next;
            else
                anchorCheckpoints.Remove(path);
        }
    }

    private sealed class AuditAnchorCheckpoint
    {
        public long Length;
        public long LastLineStart;
        public string LastLineHash;
        public AuditAnchorState State;
        public long ConfirmedEntries = -1;
        public string ConfirmedHead;
    }

    private readonly Dictionary<string, AuditAnchorCheckpoint> anchorCheckpoints = new Dictionary<
        string,
        AuditAnchorCheckpoint
    >(StringComparer.OrdinalIgnoreCase);
    private readonly object anchorCheckpointGate = new object();

    /// <summary>
    /// The hash of the entry at a sequence when the complete verification that produced this state kept it among the
    /// newest entries, or null. A read with a slightly lagging anchor log then needs no second scan of the history.
    /// </summary>
    private static string VerifiedRecentHash(AuditState audit, long sequence)
    {
        if (audit.Incremental)
            return null;
        foreach (Dictionary<string, object> entry in audit.Recent)
            if (Convert.ToInt64(entry["sequence"], CultureInfo.InvariantCulture) == sequence)
                return Convert.ToString(entry["entryHash"], CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>Forgets what this run verified in a directory's anchor log, so the next action verifies all of it again.</summary>
    private void ForgetAuditAnchorCheckpoint(string directory)
    {
        lock (anchorCheckpointGate)
            anchorCheckpoints.Remove(Path.Combine(directory, AuditAnchorFilename));
    }

    private static byte[] AuditAnchorRange(byte[] bytes, int start, int end)
    {
        var range = new byte[end - start];
        Buffer.BlockCopy(bytes, start, range, 0, range.Length);
        return range;
    }

    /// <summary>True when the last line this run verified is still exactly the same bytes at the same place.</summary>
    private static bool AuditAnchorLineUnchanged(string path, AuditAnchorCheckpoint checkpoint)
    {
        try
        {
            if (checkpoint.LastLineStart < 0 || checkpoint.LastLineStart >= checkpoint.Length)
                return false;
            byte[] line = ReadAuditAnchorBytes(
                path,
                checkpoint.LastLineStart,
                checkpoint.Length - checkpoint.LastLineStart
            );
            return String.Equals(Sha256Bytes(line), checkpoint.LastLineHash, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static byte[] ReadAuditAnchorBytes(string path, long start, long count)
    {
        if (count < 0 || count > AuditFileLimit)
            throw new InvalidDataException("The cryptographic audit-anchor log exceeds its size limit.");
        var bytes = new byte[count];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            stream.Seek(start, SeekOrigin.Begin);
            int read = 0;
            while (read < bytes.Length)
            {
                int got = stream.Read(bytes, read, bytes.Length - read);
                if (got <= 0)
                    throw new InvalidDataException("The cryptographic audit-anchor log changed while it was read.");
                read += got;
            }
        }
        return bytes;
    }

    private void VerifyAuditAnchorLine(string line, AuditAnchorState anchors)
    {
        if (line.Length == 0 || line.Length > 32768)
            throw new InvalidDataException("The cryptographic audit-anchor log contains an invalid entry length.");
        Dictionary<string, object> entry;
        try
        {
            entry = ObjectDictionary(json.DeserializeObject(line));
        }
        catch
        {
            throw new InvalidDataException("The cryptographic audit-anchor log contains invalid JSON.");
        }
        int version,
            files;
        long entries;
        string timestamp,
            anchorActor,
            headHash,
            previousHash,
            publicKeyId,
            publicKey,
            signatureText,
            anchorHash;
        try
        {
            version = Convert.ToInt32(entry["version"], CultureInfo.InvariantCulture);
            timestamp = Convert.ToString(entry["timestampUtc"], CultureInfo.InvariantCulture);
            anchorActor = Convert.ToString(entry["actor"], CultureInfo.InvariantCulture);
            entries = Convert.ToInt64(entry["entries"], CultureInfo.InvariantCulture);
            files = Convert.ToInt32(entry["files"], CultureInfo.InvariantCulture);
            headHash = Convert.ToString(entry["headHash"], CultureInfo.InvariantCulture);
            previousHash = Convert.ToString(entry["previousAnchorHash"], CultureInfo.InvariantCulture);
            publicKeyId = Convert.ToString(entry["publicKeyId"], CultureInfo.InvariantCulture);
            publicKey = Convert.ToString(entry["publicKey"], CultureInfo.InvariantCulture);
            signatureText = Convert.ToString(entry["signature"], CultureInfo.InvariantCulture);
            anchorHash = Convert.ToString(entry["anchorHash"], CultureInfo.InvariantCulture);
        }
        catch
        {
            throw new InvalidDataException("The cryptographic audit-anchor log is missing required fields.");
        }
        DateTimeOffset instant;
        if (
            version != AuditAnchorVersion
            || entries < 0
            || files < 0
            || !timestamp.EndsWith("Z", StringComparison.Ordinal)
            || !DateTimeOffset.TryParse(
                timestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out instant
            )
            || !IsSha256(headHash)
            || !IsSha256(previousHash)
            || !IsSha256(publicKeyId)
            || !IsSha256(anchorHash)
            || !String.Equals(previousHash, anchors.Hash, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("The cryptographic audit-anchor chain is invalid.");
        byte[] publicBlob,
            signature;
        try
        {
            publicBlob = Convert.FromBase64String(publicKey);
            signature = Convert.FromBase64String(signatureText);
        }
        catch
        {
            throw new InvalidDataException("The cryptographic audit-anchor key or signature is invalid.");
        }
        if (!String.Equals(Sha256Bytes(publicBlob), publicKeyId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The cryptographic audit-anchor public key identifier is invalid.");
        string payload = AuditAnchorPayload(
                version,
                timestamp,
                anchorActor,
                entries,
                files,
                headHash,
                previousHash,
                publicKeyId,
                publicKey
            ),
            calculatedHash = Sha256(payload + "\n" + signatureText);
        if (!String.Equals(calculatedHash, anchorHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The cryptographic audit-anchor hash is invalid.");
        bool verified;
        try
        {
            AuditAnchorVerifier verifier = AuditAnchorVerifierFor(publicKeyId, publicBlob);
            verified = verifier.Rsa.VerifyData(Encoding.UTF8.GetBytes(payload), verifier.Sha, signature);
        }
        catch
        {
            verified = false;
        }
        if (!verified)
            throw new InvalidDataException("The cryptographic audit-anchor signature is invalid.");
        if (anchors.Count > 0 && entries <= anchors.Entries)
            throw new InvalidDataException("The cryptographic audit-anchor sequence is not increasing.");
        anchors.Hash = anchorHash.ToLowerInvariant();
        anchors.Entries = entries;
        anchors.HeadHash = headHash.ToLowerInvariant();
        anchors.Count++;
        anchors.Hashes.Add(anchors.Hash);
    }

    private sealed class AuditAnchorVerifier
    {
        internal RSACryptoServiceProvider Rsa;
        internal SHA256CryptoServiceProvider Sha;
    }

    // Importing a key into a new crypto provider costs far more than checking one signature, and every anchor in
    // the log is signed by the same few keys. A provider is reused only for the key whose SHA-256 identifier the
    // caller has already checked against its blob, so each signature is still verified against its own key.
    [ThreadStatic]
    private static Dictionary<string, AuditAnchorVerifier> auditAnchorVerifiers;

    private static AuditAnchorVerifier AuditAnchorVerifierFor(string publicKeyId, byte[] publicBlob)
    {
        if (auditAnchorVerifiers == null)
            auditAnchorVerifiers = new Dictionary<string, AuditAnchorVerifier>(StringComparer.OrdinalIgnoreCase);
        AuditAnchorVerifier verifier;
        if (auditAnchorVerifiers.TryGetValue(publicKeyId, out verifier))
            return verifier;
        if (auditAnchorVerifiers.Count >= 16)
        {
            foreach (AuditAnchorVerifier item in auditAnchorVerifiers.Values)
            {
                item.Rsa.Dispose();
                item.Sha.Dispose();
            }
            auditAnchorVerifiers.Clear();
        }
        var rsa = new RSACryptoServiceProvider();
        try
        {
            rsa.PersistKeyInCsp = false;
            rsa.ImportCspBlob(publicBlob);
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
        verifier = new AuditAnchorVerifier { Rsa = rsa, Sha = new SHA256CryptoServiceProvider() };
        auditAnchorVerifiers[publicKeyId] = verifier;
        return verifier;
    }

    // The signing key and the checkpoint are decrypted with DPAPI on every audited action. The clear bytes are
    // reused only while the encrypted file is byte-for-byte what this process last decrypted, so a changed or
    // replaced file is always decrypted (and, for the key, checked) again.
    private static readonly object AuditClearCacheLock = new object();
    private static readonly Dictionary<string, KeyValuePair<byte[], byte[]>> auditClearCache = new Dictionary<
        string,
        KeyValuePair<byte[], byte[]>
    >(StringComparer.OrdinalIgnoreCase);

    private static byte[] CachedAuditClear(string path, byte[] protectedBytes)
    {
        lock (AuditClearCacheLock)
        {
            KeyValuePair<byte[], byte[]> cached;
            if (!auditClearCache.TryGetValue(path, out cached) || cached.Key.Length != protectedBytes.Length)
                return null;
            for (int index = 0; index < protectedBytes.Length; index++)
                if (cached.Key[index] != protectedBytes[index])
                    return null;
            return (byte[])cached.Value.Clone();
        }
    }

    private static void RememberAuditClear(string path, byte[] protectedBytes, byte[] clear)
    {
        lock (AuditClearCacheLock)
        {
            if (auditClearCache.Count >= 64)
                auditClearCache.Clear();
            auditClearCache[path] = new KeyValuePair<byte[], byte[]>(
                (byte[])protectedBytes.Clone(),
                (byte[])clear.Clone()
            );
        }
    }

    private static byte[] UnprotectAuditCheckpoint(string path, byte[] protectedBytes)
    {
        byte[] clear = CachedAuditClear(path, protectedBytes);
        if (clear != null)
            return clear;
        clear = ProtectedData.Unprotect(protectedBytes, AuditCheckpointEntropy(), DataProtectionScope.CurrentUser);
        RememberAuditClear(path, protectedBytes, clear);
        return clear;
    }
}
