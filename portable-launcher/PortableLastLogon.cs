using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

internal sealed partial class PortableStorage
{
    private const int StartupAuditFullVerificationDays = 7;

    /// <summary>True when the checkpoint's last complete chain verification ran less than 7 days ago.</summary>
    private static bool AuditFullVerificationRecent(AuditState cached, DateTimeOffset now)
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
            && now - fullyVerified < TimeSpan.FromDays(StartupAuditFullVerificationDays);
    }

    // Startup reuses this Windows user's protected checkpoint when every audit filename, length, and
    // modification time still matches it and a complete chain verification ran within the last week.
    // Otherwise, and for another Windows user or computer, startup verifies the whole chain. Explicit
    // verification, restoration, and audit viewing always verify the whole chain.
    private AuditState VerifyAuditChainForStartup(string directory)
    {
        AuditState cached = ReadAuditCheckpoint(directory, true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (cached != null && AuditFullVerificationRecent(cached, now))
        {
            cached.Incremental = true;
            return cached;
        }
        AuditState full = VerifyAuditChainWithRetry(directory);
        if (
            cached == null
            || cached.Entries != full.Entries
            || !String.Equals(cached.HeadHash, full.HeadHash, StringComparison.OrdinalIgnoreCase)
        )
            return full;
        // The checkpoint covers exactly the chain just verified, so record the full verification on it, with the file
        // lengths and times read during that verification. The audit lock and a second checkpoint read make sure no
        // entry was appended in between.
        try
        {
            using (AcquireAuditFileLock(directory))
            {
                AuditState locked = ReadAuditCheckpoint(directory, false);
                if (
                    locked != null
                    && locked.Entries == full.Entries
                    && String.Equals(locked.HeadHash, full.HeadHash, StringComparison.OrdinalIgnoreCase)
                )
                {
                    locked.Incremental = true;
                    locked.FullVerifiedAtUtc = now.ToString("o", CultureInfo.InvariantCulture);
                    locked.FileStamps = full.FileStamps;
                    SaveAuditCheckpoint(directory, locked);
                }
            }
        }
        catch (IOException) { }
        return full;
    }

    public string ReadLastLogon(string systemId)
    {
        lock (RootLock(systemId))
        {
            string directory = SupportDirectory(Root(systemId), "Audit Logs");
            AuditState state = VerifyAuditChainIncrementalWithRetry(directory);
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
