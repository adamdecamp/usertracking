using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

internal sealed partial class PortableStorage
{
    private const int StartupAuditFullVerificationDays = 7;

    // An append may go on from the checkpoint for longer, because every Full Access start in between has the complete
    // verification made after 7 days or when history is due (before Full Access opens, or after a fast start in the
    // background), and so does every last-logon read. A fast start goes on from the checkpoint for as long.
    private const int AppendAuditFullVerificationDays = 30;

    /// <summary>True when the checkpoint's last complete chain verification ran less than the given days ago.</summary>
    private static bool AuditFullVerificationRecent(AuditState cached, DateTimeOffset now, int days)
    {
        DateTimeOffset fullyVerified;
        return cached.FullVerifiedAtUtc != null
            && DateTimeOffset.TryParse(
                cached.FullVerifiedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out fullyVerified
            )
            && fullyVerified <= now.AddMinutes(5)
            && now - fullyVerified < TimeSpan.FromDays(days);
    }

    // The audit check of a start that makes the complete check, and of Commit when it makes the start-up checks itself.
    // It reuses this Windows user's protected checkpoint when every audit filename, length, and modification time
    // still matches it, no history is due (an append on this computer went on from entries
    // another computer added, without reading the whole history) and a complete chain verification ran within the
    // last week. Otherwise, and for another Windows user or computer, startup verifies the whole chain. Explicit
    // verification, restoration, and audit viewing always verify the whole chain.
    private AuditState VerifyAuditChainForStartup(string directory)
    {
        AuditState cached = null;
        try
        {
            cached = ReadAuditCheckpoint(directory, true, false);
        }
        // The share could not be read while the checkpoint was compared. The complete verification below has its
        // own retries, and the saved checkpoint stays as it is.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (
            cached != null
            && cached.HistoryDueSinceUtc == null
            && AuditFullVerificationRecent(cached, now, StartupAuditFullVerificationDays)
        )
        {
            cached.Incremental = true;
            return cached;
        }
        AuditState full = VerifyAuditChainWithRetry(directory);
        if (
            cached != null
            && (
                cached.Entries != full.Entries
                || !String.Equals(cached.HeadHash, full.HeadHash, StringComparison.OrdinalIgnoreCase)
            )
        )
            return full;
        // An empty history has nothing to read again, and no lock file is made for it.
        if (cached == null && full.Entries == 0)
            return full;
        // Remember the complete verification, with the file lengths and times read before each file was read, so the
        // first audited action of this run does not read the whole history again. The audit lock and a second
        // checkpoint read make sure no entry was appended in between.
        try
        {
            using (AcquireAuditFileLock(directory))
            {
                AuditState locked = ReadAuditCheckpoint(directory, false, false);
                if (
                    locked != null
                    && locked.Entries == full.Entries
                    && String.Equals(locked.HeadHash, full.HeadHash, StringComparison.OrdinalIgnoreCase)
                )
                {
                    // The checkpoint covers exactly the chain just verified, so record the full verification on it.
                    locked.Incremental = true;
                    locked.FullVerifiedAtUtc = now.ToString("o", CultureInfo.InvariantCulture);
                    locked.HistoryDueSinceUtc = null;
                    locked.FileStamps = full.FileStamps;
                    SaveAuditCheckpoint(directory, locked);
                }
                else if (locked == null && cached == null)
                    SaveStartupAuditCheckpoint(directory, full);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return full;
    }

    // No checkpoint matched the audit files, at start-up and again under the audit lock, and the whole chain has just
    // passed its check. The saved lengths and times are the ones read before each file was read: an entry or a file
    // added since then leaves them not matching: the next start reads the whole chain again, and an append reads the
    // added part and marks the history as due. The anchor log is not
    // read here, so the anchor this Windows user last verified stays as it was remembered; the first audited action
    // still verifies the anchor log against it (EnsureAuditAnchor).
    private void SaveStartupAuditCheckpoint(string directory, AuditState full)
    {
        string root = Path.GetDirectoryName(Path.GetDirectoryName(directory));
        if (String.IsNullOrWhiteSpace(root))
            return;
        full.AnchorHash = ExpectedLocalAuditAnchorHash(root);
        SaveAuditCheckpoint(directory, full);
    }

    // The time each stage of the storage check took, for stageMilliseconds in its answer. A stage ended twice adds up.
    // It is kept in this partial, beside the start-up audit check it times, to leave PortableStorage.cs its line budget.
    private sealed class StageClock
    {
        // The page refuses a stage longer than a day (decodeStorageVerificationResponse). The stopwatch also counts
        // while the computer sleeps, so a longer stage is answered as one day and a healthy check is never refused.
        internal const long StageLimitMilliseconds = 24L * 60 * 60 * 1000;

        internal readonly long StartedTick = System.Diagnostics.Stopwatch.GetTimestamp();
        private readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        internal readonly Dictionary<string, object> Stages = new Dictionary<string, object>();

        internal StageClock()
            : this("records", "audit", "backup", "localCopy") { }

        // Another operation's stages, in the order they are answered (PortableLeaseTimes.cs).
        internal StageClock(params string[] stages)
        {
            foreach (string stage in stages)
                Stages.Add(stage, 0L);
        }

        internal void End(string stage)
        {
            Add(stage, watch.ElapsedMilliseconds);
            watch.Restart();
        }

        // The time since the last stage ended belongs to no stage.
        internal void Skip()
        {
            watch.Restart();
        }

        internal void Add(string stage, long milliseconds)
        {
            Stages[stage] = Math.Min(StageLimitMilliseconds, (long)Stages[stage] + Math.Max(0L, milliseconds));
        }
    }

    public string ReadLastLogon(string systemId)
    {
        lock (RootLock(systemId))
        {
            string directory = SupportDirectory(Root(systemId), "Audit Logs");
            AuditState state = VerifyAuditChainIncrementalWithRetry(directory, false);
            EnsureAuditAnchor(directory, state, false);
            SaveAuditCheckpoint(directory, state);
            return json.Serialize(LastLogonResult(state));
        }
    }

    private static string EmptyToNull(string value)
    {
        return String.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool IsLogonAction(string action)
    {
        return action.StartsWith("READ-ONLY SESSION START", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("FULL ACCESS SESSION START", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("MAP SYSTEM FOLDER", StringComparison.OrdinalIgnoreCase);
    }

    private static void TrackLogonActivity(AuditState state, string entryActor, string timestamp, string action)
    {
        if (IsLogonAction(action))
        {
            state.LastLogonActor = CleanLine(entryActor, 500);
            state.LastLogonTimestamp = timestamp;
            state.LastLogonAccessMode = action.StartsWith("READ-ONLY", StringComparison.OrdinalIgnoreCase)
                ? "Read-Only"
                : "Full Access";
            state.LastLogonActionCount =
                state.LastLogonSyncActions =
                state.LastLogonUserChanges =
                state.LastLogonEvidenceActions =
                state.LastLogonReportActions =
                state.LastLogonAdministrativeActions =
                    0;
            return;
        }
        if (
            String.IsNullOrWhiteSpace(state.LastLogonActor)
            || !String.Equals(state.LastLogonActor, CleanLine(entryActor, 500), StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)
            || action.IndexOf("LOG OFF", StringComparison.OrdinalIgnoreCase) >= 0
            || action.IndexOf("SESSION END", StringComparison.OrdinalIgnoreCase) >= 0
            || action.IndexOf("APPLICATION SHUTDOWN", StringComparison.OrdinalIgnoreCase) >= 0
        )
            return; // errors and log-offs are not operator actions
        state.LastLogonActionCount++;
        // Only the action's name, before its details, is classified, and exports are checked before user
        // changes, as in app/last-logon-utils.ts. Details such as "12 users" would otherwise miscount an export.
        int colon = action.IndexOf(':');
        string name = colon >= 0 ? action.Substring(0, colon) : action;
        if (NameContains(name, "SYNC", "CLEAN UP", "RECONCILIATION"))
            state.LastLogonSyncActions++;
        else if (NameContains(name, "REPORT", "SNAPSHOT", "EXPORT", "OUTLOOK", "DRAFT", "NOTIFICATION", "EMAIL"))
            state.LastLogonReportActions++;
        else if (NameContains(name, "USER", "PRIVILEGE", "ACCOUNT", "DISABLE", "REENABLE"))
            state.LastLogonUserChanges++;
        else if (NameContains(name, "EVIDENCE", "ARCHIVE", "REWORK", "COMPRESS", "ORGANIZE", "NORMALIZE"))
            state.LastLogonEvidenceActions++;
        else
            state.LastLogonAdministrativeActions++;
    }

    private static bool NameContains(string name, params string[] words)
    {
        foreach (string word in words)
            if (name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        return false;
    }

    private static Dictionary<string, object> LastLogonResult(AuditState state)
    {
        bool available =
            !String.IsNullOrWhiteSpace(state.LastLogonActor) && !String.IsNullOrWhiteSpace(state.LastLogonTimestamp);
        return new Dictionary<string, object>
        {
            { "available", available },
            { "actor", state.LastLogonActor ?? "" },
            { "timestampUtc", state.LastLogonTimestamp ?? "" },
            { "accessMode", state.LastLogonAccessMode ?? "" },
            { "actionCount", state.LastLogonActionCount },
            { "syncActions", state.LastLogonSyncActions },
            { "userChanges", state.LastLogonUserChanges },
            { "evidenceActions", state.LastLogonEvidenceActions },
            { "reportActions", state.LastLogonReportActions },
            { "administrativeActions", state.LastLogonAdministrativeActions },
        };
    }
}
