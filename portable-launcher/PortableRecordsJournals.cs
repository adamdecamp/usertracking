using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// The journals of writes of the records file (System\Storage Transactions). A write keeps one until the records file has
// its checksum; the next save, Commit, restore or complete check with Full Access finishes what a stop left.
internal sealed partial class PortableStorage
{
    // The journals in the system folder, each with what it holds, or null when it is no journal that can be read. A
    // file error is thrown: an unread journal may be the one that shows the records are whole.
    private IEnumerable<KeyValuePair<string, Dictionary<string, object>>> StorageJournals(string root)
    {
        foreach (
            string path in Directory
                .EnumerateFiles(
                    SupportDirectory(root, "Storage Transactions"),
                    "transaction-*.json",
                    SearchOption.TopDirectoryOnly
                )
                .ToArray()
        )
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
        string hash = TryFileHash(manifestPath);
        if (!IsSha256(hash) && !FileIsAbsent(manifestPath))
            throw new IOException(
                "The records file in the system folder cannot be read right now, so the records were not changed. Try again."
            );
        return hash;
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
            WriteManifestChecksum(manifestPath, live);
            EnsureCatalogRecoveryHeads(root, manifestPath);
        }
        foreach (var journal in journals.OrderBy(wroteIt))
            if (whole || live.Length == 0 || SamePath(MapField(journal.Value, "sourceHash"), live))
                CompleteTransaction(journal.Key);
        return whole;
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
                if (FullAccessForRecordsJournals(systemId, root))
                    FinishRecordsJournals(root, manifestPath);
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
    private void RemoveRecordsJournals(string root)
    {
        foreach (var journal in StorageJournals(root).ToArray())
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
