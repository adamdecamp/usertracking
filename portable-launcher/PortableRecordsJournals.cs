using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The journals of writes of the records file (System\Storage Transactions). A write keeps one until the records file has
// its checksum; the next save, Commit, restore or complete check with Full Access finishes what a stop left.
internal sealed partial class PortableStorage
{
    private string[] StorageJournalPaths(string root)
    {
        return Directory
            .EnumerateFiles(
                SupportDirectory(root, "Storage Transactions"),
                "transaction-*.json",
                SearchOption.TopDirectoryOnly
            )
            // The background Commit keeps this one until its late copies are done (PortableCommitLate.cs).
            .Where(path => !IsLateJournal(path))
            .ToArray();
    }

    // The journals in the system folder, or those of paths, each with what it holds, or null when it is no journal that
    // can be read. A file error is thrown: an unread journal may be the one that shows the records are whole.
    private IEnumerable<KeyValuePair<string, Dictionary<string, object>>> StorageJournals(
        string root,
        string[] paths = null
    )
    {
        foreach (string path in paths ?? StorageJournalPaths(root))
        {
            string text = Encoding.UTF8.GetString(ReadAllBytesWithRetry(path, 1024 * 1024));
            Dictionary<string, object> item = null;
            try
            {
                item = json.DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            yield return new KeyValuePair<string, Dictionary<string, object>>(path, item);
        }
    }

    // The hash of the records file that a write is about to replace, for its journal; "" when the folder lists none. A
    // journal without it could not tell later that nothing was written, so a file that cannot be read now stops the write.
    private static string RecordsHashBeforeWrite(string manifestPath)
    {
        FailAfter("records-before-hash");
        return RecordsHashNow(manifestPath);
    }

    private static string RecordsHashNow(string manifestPath)
    {
        string hash = TryFileHash(manifestPath);
        if (!IsSha256(hash) && !FileIsAbsent(manifestPath))
            throw new IOException(
                "The records file in the system folder cannot be read right now, so the records were not changed. Try again."
            );
        return hash;
    }

    // The records file that a save is about to replace, read once: for the hash in the journal and for the copy that is
    // kept as the earlier records. Bytes is null when there is no records file or only its hash could be had.
    private sealed class RecordsInPlace
    {
        public byte[] Bytes;
        public string Sha256 = "";
        public string Stamp;
    }

    // The size and time of the records file, which can be asked without opening it.
    private static string RecordsStamp(string manifestPath)
    {
        var info = new FileInfo(manifestPath);
        info.Refresh();
        return info.Length + " " + info.LastWriteTimeUtc.Ticks;
    }

    // As RecordsHashBeforeWrite, with the bytes. The size and time are asked before the read, so a file that changes from
    // then on no longer has them.
    private static RecordsInPlace ReadRecordsInPlace(string manifestPath)
    {
        var records = new RecordsInPlace();
        FailAfter("records-before-hash");
        try
        {
            records.Stamp = RecordsStamp(manifestPath);
            records.Bytes = ReadAllBytesWithRetry(manifestPath, ManifestLimit);
            records.Sha256 = Sha256Bytes(records.Bytes);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            // The hash can still be had while another program has the file open for writing.
            records.Sha256 = RecordsHashNow(manifestPath);
        }
        return records;
    }

    // For a save: the bytes it read for its journal are kept, without reading them or the checksum file again, when they
    // are the ones it checked at its start and the file still has its size and time. This computer may have slept since,
    // and another one saved: then the file is read as it is now.
    private CatalogRecoveryHead CaptureCatalogRecoveryHead(
        string root,
        string manifestPath,
        RecordsInPlace inPlace,
        string checkedHash
    )
    {
        try
        {
            if (
                inPlace.Bytes != null
                && String.Equals(inPlace.Sha256, checkedHash, StringComparison.OrdinalIgnoreCase)
                && String.Equals(inPlace.Stamp, RecordsStamp(manifestPath), StringComparison.Ordinal)
            )
                return PersistCatalogRecoveryCopy(root, inPlace.Bytes, inPlace.Sha256);
        }
        catch
        {
            return null;
        }
        return CaptureCatalogRecoveryHead(root, manifestPath);
    }

    // After a write of the records failed: its journal goes only when nothing was written, which is so when the records
    // file was read and is the one of before, or when there was none and the folder still lists none. In every other
    // case, a file that cannot be read now included, the journal stays: the next save, Commit, restore or complete check
    // with Full Access needs it to finish the write.
    private static void DropUnneededRecordsJournal(string transaction, string manifestPath, string sourceHash)
    {
        if (
            IsSha256(sourceHash)
                ? String.Equals(TryFileHash(manifestPath), sourceHash, StringComparison.OrdinalIgnoreCase)
                : FileIsAbsent(manifestPath)
        )
            CompleteTransaction(transaction);
    }

    private static bool IsRecordsJournal(Dictionary<string, object> journal)
    {
        object operation;
        return journal != null
            && journal.TryGetValue("operation", out operation)
            && String.Equals(operation as string, "manifest-write", StringComparison.Ordinal);
    }

    // For the journals of stopped writes of the records. When one of them wrote the records file that is in place, the
    // file is whole: it gets its checksum, and every records journal goes, that one last, because an earlier one says
    // nothing about this file. Else those go whose write changed nothing, without a new checksum (RecoverTransactions
    // says why): after the next write they would fit no file and stop every later save. True when the file is whole.
    private bool FinishRecordsJournals(string root, string manifestPath)
    {
        var journals = StorageJournals(root).Where(item => IsRecordsJournal(item.Value)).ToArray();
        if (journals.Length == 0)
            return false;
        string live = File.Exists(manifestPath) ? Sha256Bytes(ReadAllBytesWithRetry(manifestPath, ManifestLimit)) : "";
        if (live.Length == 0 && !FileIsAbsent(manifestPath))
            return false;
        Func<KeyValuePair<string, Dictionary<string, object>>, bool> wroteIt = journal =>
            live.Length > 0 && SamePath(MapField(journal.Value, "destinationHash"), live);
        bool whole = journals.Any(wroteIt);
        if (whole)
        {
            WriteManifestChecksum(manifestPath, live, journals.First(wroteIt).Key);
            EnsureCatalogRecoveryHeads(root, manifestPath);
        }
        foreach (var journal in journals.OrderBy(wroteIt))
            if (whole || live.Length == 0 || SamePath(MapField(journal.Value, "sourceHash"), live))
                CompleteTransaction(journal.Key);
        return whole;
    }

    // A write that copied over the records file, because the rename was refused, stopped part-way and left a torn file.
    // The records of before that write are put back from the copy that is made before each write, so the folder is as it
    // was when the write began: its checksum file and catalog heads are still those of before, its sections are pruned
    // only after the journal is gone, and no save or Commit answered that the write was made. Every one of these must
    // hold, or nothing is written and the torn file stops everyone as before:
    // - One journal of the records, and the checksum file still names the records it says were there.
    // - The file in place is neither those records nor the new ones, and is no JSON. Whole records of an unknown write
    //   are never replaced.
    // - The copy has the hash of the records of before, and every section it names is there and whole.
    // - This launcher has Full Access, read from the record now: on another computer the write may still be going on.
    // A writer on another computer that slept or lost its link is not gone: it stops at its next try, because its journal
    // is (RequireWriteUnsettled). The torn file is kept beside the catalogs. Called under RootLock. A file error is
    // thrown.
    private bool PutBackTornRecords(string root, string manifestPath)
    {
        var journals = StorageJournals(root).Where(item => IsRecordsJournal(item.Value)).ToArray();
        string systemId;
        lock (mapGate)
            systemId = roots
                .Where(item => String.Equals(item.Value, root, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Key)
                .FirstOrDefault(heldLeases.ContainsKey);
        if (journals.Length != 1 || systemId == null)
            return false;
        string before = MapField(journals[0].Value, "sourceHash");
        if (!IsSha256(before))
            return false;
        string copy = Path.Combine(CatalogRecoveryDirectory(root), "catalog-" + before.ToLowerInvariant() + ".json");
        if (!File.Exists(copy))
            return false;
        byte[] torn = ReadAllBytesWithRetry(manifestPath, ManifestLimit),
            earlier = ReadAllBytesWithRetry(copy, ManifestLimit);
        string live = Sha256Bytes(torn);
        if (
            SamePath(live, before)
            || SamePath(live, MapField(journals[0].Value, "destinationHash"))
            || !SamePath(Sha256Bytes(earlier), before)
            || !IsTornJson(torn)
        )
            return false;
        try
        {
            string storedMinimum;
            if (!SamePath(ReadManifestChecksumHash(manifestPath, false), before))
                return false;
            ReadDatabaseManifest(root, Encoding.UTF8.GetString(earlier), out storedMinimum);
        }
        catch (InvalidDataException)
        {
            return false;
        }
        if (!FullAccessForRecordsJournals(systemId, root))
            return false;
        string kept = KeepDamagedRecords(root, torn);
        AtomicReplace(manifestPath, earlier, journals[0].Key);
        // The line comes after the journal is gone: while the journal is there, the writer that stopped may go on. When
        // the journal cannot be removed, the line is written all the same, as the records are back.
        try
        {
            CompleteTransaction(journals[0].Key);
        }
        finally
        {
            AuditRecordsPutBack(systemId, kept);
        }
        return true;
    }

    // One audit line for the operator who holds Full Access. When the audit log cannot be written now, the line waits on
    // this computer for Commit (PortableWaitingAudit.cs); its identifier keeps it from being written twice. When it
    // cannot be kept either, there is no line: the records are back, and nothing here stops the open, check or save.
    private void AuditRecordsPutBack(string systemId, string kept)
    {
        try
        {
            DateTime now = DateTime.UtcNow;
            ShareMoveAuditLine line = NewShareMoveAuditLine(
                WaitingWorkKey,
                "RECORDS PUT BACK: a stopped write had left the records file in the system folder damaged. R.A.P.T.O.R. put back the records from before that write; they do not have the changes of that write. The damaged file is kept in System\\Database Catalogs as "
                    + kept
                    + " (done "
                    + now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                    + ")"
            );
            line.Key += line.Id;
            line.Move = line.Id;
            line.Actor = actor;
            var lines = new List<ShareMoveAuditLine> { line };
            try
            {
                AppendLoggedLines(systemId, SupportDirectory(Root(systemId), "Audit Logs"), lines, null, null);
            }
            catch (Exception)
            {
                TryKeepWorkLines(systemId, lines, now);
            }
        }
        catch (Exception) { }
    }

    private bool IsTornJson(byte[] bytes)
    {
        try
        {
            return json.DeserializeObject(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')) == null;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    // A stopped write of the records is finished before the complete check reads them, or the check would call whole
    // records damaged. This writes the system folder, so the fence must name this computer's Full Access: another
    // computer may have taken it over unnoticed, and the journal may be that of its write. A file error counts only when
    // the check cannot do without this step; else the next save, Commit or complete check does the rest.
    private void FinishRecordsBeforeCheck(string systemId, string manifestPath)
    {
        string root = Root(systemId),
            directory = SupportDirectory(root, "Storage Transactions");
        try
        {
            if (
                !StartChecksMayRun(systemId, root)
                || !WithSharedDirectory(
                    directory,
                    () => Directory.EnumerateFiles(directory, "transaction-*.json").Any()
                )
            )
                return;
            lock (RootLock(systemId))
                if (FullAccessForRecordsJournals(systemId, root) && !FinishRecordsJournals(root, manifestPath))
                    PutBackTornRecords(root, manifestPath);
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException) || !RecordsFitChecksum(manifestPath))
                throw;
        }
    }

    // Asked under RootLock, as Full Access may have been released during the wait for it. False when it was released or
    // lost. An answer that cannot be had now is a file error: whole records must not be called damaged for it.
    private bool FullAccessForRecordsJournals(string systemId, string root)
    {
        HeldLease held;
        lock (mapGate)
            heldLeases.TryGetValue(systemId, out held);
        if (held == null || !StartChecksFolderMapped(systemId, root))
            return false;
        string reason;
        LeaseFenceState state = ReadLeaseFence(systemId, held, true, out reason);
        if (state == LeaseFenceState.Unknown)
            throw new IOException(
                "Full Access cannot be checked in the system folder right now, so R.A.P.T.O.R. did not look for a stopped write of the records file. Try again."
            );
        return state == LeaseFenceState.Current;
    }

    private static bool RecordsFitChecksum(string manifestPath)
    {
        try
        {
            return VerifyManifestChecksum(manifestPath, false) != null;
        }
        catch (Exception error)
        {
            if (error is InvalidDataException || error is IOException || error is UnauthorizedAccessException)
                return false;
            throw;
        }
    }

    // The restored records replaced whatever an interrupted save of the records left, so its journal, which would
    // otherwise stop every later save, has nothing more to say. A journal that is itself damaged is renamed and kept,
    // as nothing could ever finish it. Journals of other files stay.
    // found: the journals that were there when the restore began. No others are removed: this computer may have slept
    // during the restore, and a later journal is that of a write by the computer that took over.
    private void RemoveRecordsJournals(string root, string[] found)
    {
        if (found.Length == 0)
            return;
        string[] left = StorageJournalPaths(root).Intersect(found, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var journal in StorageJournals(root, left).ToArray())
            if (IsRecordsJournal(journal.Value))
                CompleteTransaction(journal.Key);
            else if (journal.Value == null)
            {
                string directory = Path.GetDirectoryName(journal.Key);
                File.Move(
                    journal.Key,
                    Path.Combine(directory, Path.GetFileName(journal.Key).Replace("transaction-", "unreadable-"))
                );
                RefreshTransactionPendingMarker(directory);
            }
    }
}
