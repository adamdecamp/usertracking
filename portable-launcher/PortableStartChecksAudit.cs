using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// The audit history stage of the background run (PortableStartChecksStages.cs).
internal sealed partial class PortableStorage
{
    // Audit history. Nothing is due when the checkpoint on this computer matches every audit file, no history is due and
    // the last complete check is under 7 days old: what a Full Access start asks. Otherwise every file the checkpoint
    // remembers is read from its first entry to its remembered length, with no lock, and must end at the remembered
    // entry. Then, under the locks, the entries added since are checked and the checkpoint is saved as completely
    // checked.
    private bool ReadDeferredAudit(DeferredStartChecks checks)
    {
        string directory = SupportDirectoryPath(checks.Root, "Audit Logs");
        AuditState known;
        lock (RootLock(checks.SystemId))
            known = LoadAuditCheckpoint(directory);
        if (
            known != null
            && known.HistoryDueSinceUtc == null
            && AuditFullVerificationRecent(known, DateTimeOffset.UtcNow, StartupAuditFullVerificationDays)
            && AuditFilesUnchanged(directory, known)
        )
            return DeferredAuditPassed(checks, known);
        AuditState history = ReadAuditHistory(checks, directory, known);
        // An empty history has nothing to remember, and no lock file is made for it.
        if (history.Entries != 0)
            lock (RootLock(checks.SystemId))
                using (AcquireAuditFileLock(directory))
                    FinishAuditHistory(checks, directory, history);
        return DeferredAuditPassed(checks, history);
    }

    private bool RepeatDeferredAudit(DeferredStartChecks checks)
    {
        string directory = SupportDirectoryPath(checks.Root, "Audit Logs");
        AuditState history;
        lock (RootLock(checks.SystemId))
        {
            // Without the folder there is no place for the lock file and nothing to keep others from.
            if (!Directory.Exists(directory))
                history = ReadAuditHistory(checks, directory, LoadAuditCheckpoint(directory));
            else
                using (AcquireAuditFileLock(directory))
                {
                    history = ReadAuditHistory(checks, directory, LoadAuditCheckpoint(directory));
                    if (history.Entries != 0)
                        FinishAuditHistory(checks, directory, history);
                }
        }
        return DeferredAuditPassed(checks, history);
    }

    private bool DeferredAuditPassed(DeferredStartChecks checks, AuditState audit)
    {
        lock (startChecksGate)
        {
            checks.Run.AuditEntries = audit.Entries;
            checks.Run.AuditHeadHash = audit.HeadHash;
        }
        return true;
    }

    private static bool AuditFilesUnchanged(string directory, AuditState known)
    {
        string[] current = ListAuditFiles(directory);
        return current.Length == known.FileStamps.Count
            && current
                .Select(StampAuditFile)
                .Zip(
                    known.FileStamps,
                    (found, stamp) =>
                        String.Equals(found.Name, stamp.Name, StringComparison.Ordinal)
                        && found.Length == stamp.Length
                        && found.ModifiedUnixMs == stamp.ModifiedUnixMs
                )
                .All(same => same);
    }

    // The audit files from the first entry to where known ends, or, with nothing remembered, to where the files end now.
    private AuditState ReadAuditHistory(DeferredStartChecks checks, string directory, AuditState known)
    {
        var history = new AuditState { FileStamps = new List<AuditFileStamp>() };
        string[] current = ListAuditFiles(directory);
        if (known == null || known.FileStamps.Count == 0)
        {
            // A folder that does not answer lists nothing as well.
            if (current.Length == 0)
                RequireSystemFolderAnswers(checks.Manifest);
            else
            {
                history.LegacyFiles = Directory
                    .EnumerateFiles(directory, "audit-*.txt", SearchOption.TopDirectoryOnly)
                    .Count();
                long end = StampAuditFile(current[current.Length - 1]).Length;
                ContinueAuditChain(history, current, 0, 0, current.Length, end > 0 ? end : -1);
            }
            return history;
        }
        RequireRememberedAuditFiles(current, known);
        history.LegacyFiles = known.LegacyFiles;
        history.MarkedEntry = known.Entries;
        int count = known.FileStamps.Count;
        long length = known.FileStamps[count - 1].Length;
        ContinueAuditChain(history, current, 0, 0, count, length);
        bool longer = history.Entries > known.Entries;
        // A checkpoint saved by a read that held no audit lock (the Audit Log viewer, the last-logon read) remembers the
        // length of the newest file as it was before the read. An entry added in between is then after that length, but
        // is counted. So the rest of the file is read as well, and must hold the remembered entry in its place.
        if (history.Entries < known.Entries)
        {
            long end = OpenedAuditFileLength(current[count - 1], StampAuditFile(current[count - 1]).Length);
            if (end > length)
                ContinueAuditChain(history, current, count - 1, length, count, end);
        }
        if (longer || !String.Equals(history.MarkedHash, known.HeadHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The audit log does not end where this computer last checked it.");
        return history;
    }

    private static void RequireRememberedAuditFiles(string[] current, AuditState known)
    {
        for (int index = 0; index < known.FileStamps.Count; index++)
            if (
                index >= current.Length
                || !String.Equals(
                    known.FileStamps[index].Name,
                    Path.GetFileName(current[index]),
                    StringComparison.Ordinal
                )
            )
                throw new InvalidDataException(
                    "The audit log no longer holds the daily files this computer last checked, from "
                        + known.FileStamps[index].Name
                        + " on."
                );
    }

    // Call under RootLock and audit-chain.lock. history covers the files up to some entry; what follows it now is
    // checked as its continuation, and the checkpoint is saved as completely checked with no history due. As after every
    // complete check, the next audited action checks the whole anchor log again.
    //
    // The history stays due when the newest file has a new time and the same length: nothing was added that explains
    // the new time, and the file was read before it changed. The next start or run then reads it again.
    private void FinishAuditHistory(DeferredStartChecks checks, string directory, AuditState history)
    {
        string[] current = ListAuditFiles(directory);
        RequireRememberedAuditFiles(current, history);
        int newest = history.FileStamps.Count - 1;
        AuditFileStamp covered = history.FileStamps[newest],
            found = StampAuditFile(current[newest]);
        found.Length = OpenedAuditFileLength(current[newest], found.Length);
        if (found.Length < covered.Length)
            throw new InvalidDataException(found.Name + " is shorter than the part of it that was checked before.");
        bool same = found.Length == covered.Length && found.ModifiedUnixMs == covered.ModifiedUnixMs;
        if (
            (!same || current.Length > newest + 1)
            && TailAuditCheckpoint(history, current, same ? null : found) == null
        )
            throw new InvalidDataException("The newest audit entries do not continue the audit chain.");
        history.Incremental = !same && found.Length == covered.Length;
        if (history.Incremental)
            history.FullVerifiedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        else
            history.HistoryDueSinceUtc = null;
        ForgetAuditAnchorCheckpoint(directory);
        WithoutStopping(checks, () => SaveStartupAuditCheckpoint(directory, history));
    }
}
