using System;
using System.Collections.Generic;
using System.Text;
using System.Web.Script.Serialization;

/// <summary>
/// Pure authorization, serialization, and request-size policy for the
/// loopback launcher. Keeping this policy out of the HTTP router makes every
/// endpoint rule directly testable and prevents route handlers from drifting.
/// </summary>
internal static class LauncherPolicy
{
    private const long KiB = 1024L;
    private const long MiB = 1024L * KiB;

    // Shared-folder reads and writes block a thread while Windows or the network is slow.
    // Starting this many threads at once keeps quick requests, such as a lease renewal,
    // from waiting for the thread pool to add threads one at a time.
    internal const int MinimumPoolThreads = 32;

    // Timer backups wait this long after the launcher starts, so they do not compete with
    // Windows starting other apps after a restart, and while operator work is running.
    internal const int BackupStartupGraceSeconds = 120;

    // A held backup is written anyway once it has waited this long.
    internal const int BackupMaximumHoldSeconds = 600;

    internal static int MinimumThreads(int current)
    {
        return Math.Max(current, MinimumPoolThreads);
    }

    internal static bool BackupDue(TimeSpan queuedFor, int coalesceSeconds, bool force, bool hold)
    {
        if (force)
            return true;
        if (queuedFor < TimeSpan.FromSeconds(coalesceSeconds))
            return false;
        return !hold || queuedFor >= TimeSpan.FromSeconds(BackupMaximumHoldSeconds);
    }

    // The backups that wait at a shutdown: two tries at once, then one every 30 seconds.
    internal static bool FinalizationDue(int attempts, TimeSpan sinceLast)
    {
        return attempts < 2 || sinceLast >= TimeSpan.FromSeconds(30);
    }

    internal static bool BackupsShouldWait(TimeSpan sinceLaunch, int activeStorageRequests)
    {
        return activeStorageRequests > 0 || sinceLaunch < TimeSpan.FromSeconds(BackupStartupGraceSeconds);
    }

    internal static bool StorageActionRequiresSerialization(string action)
    {
        action = action ?? "";
        return !String.Equals(action, "error-report", StringComparison.Ordinal)
            && !String.Equals(action, "workspace-status", StringComparison.Ordinal)
            && !String.Equals(action, "workspace-progress", StringComparison.Ordinal)
            && !String.Equals(action, "evidence-status", StringComparison.Ordinal)
            && !String.Equals(action, "evidence-pdf-status", StringComparison.Ordinal)
            && !String.Equals(action, "evidence-exists", StringComparison.Ordinal)
            && !String.Equals(action, "outlook-draft", StringComparison.Ordinal)
            // Choosing the intake folder waits on an Outlook dialog and writes only a
            // per-computer setting, so it must not hold the system storage queue.
            && !String.Equals(action, "outlook-folder", StringComparison.Ordinal)
            // Check Outlook reads Outlook first, which can take minutes or wait on an
            // Outlook prompt, then takes the queue itself only to file the copies.
            && !String.Equals(action, "outlook-intake", StringComparison.Ordinal)
            && !String.Equals(action, "file-location", StringComparison.Ordinal)
            && !String.Equals(action, "operators", StringComparison.Ordinal)
            && !String.Equals(action, "sync-job", StringComparison.Ordinal)
            && !String.Equals(action, "operation-status", StringComparison.Ordinal)
            && !String.Equals(action, "recovery", StringComparison.Ordinal)
            && !String.Equals(action, "catalog-recovery", StringComparison.Ordinal)
            // Reads one small file; the Read-Only banner asks for it while a background Commit holds the queue.
            && !String.Equals(action, "pending-publication", StringComparison.Ordinal)
            // The background Commit's status answers from memory while the job holds this queue for hours.
            && !String.Equals(action, "commit-status", StringComparison.Ordinal)
            // Acquisition and renewal must remain available while a long operation
            // owns the per-system queue. Release is different: it must enter that
            // queue so the Windows exclusive lock cannot be dropped while an
            // already-authorized file mutation is still running.
            && (
                !action.StartsWith("lease-", StringComparison.Ordinal)
                || String.Equals(action, "lease-release", StringComparison.Ordinal)
            );
    }

    internal static bool StorageActionRequiresLease(string action, string method)
    {
        action = action ?? "";
        if (action.StartsWith("lease-", StringComparison.Ordinal))
            return false;
        // After commit-start the job holds the lease, so the page asks for the status without one (Full Access only).
        if (String.Equals(action, "commit-status", StringComparison.Ordinal))
            return false;
        if (
            String.Equals(action, "select", StringComparison.Ordinal)
            || String.Equals(action, "select-readonly", StringComparison.Ordinal)
            || String.Equals(action, "select-confirm", StringComparison.Ordinal)
        )
            return false;
        if (
            String.Equals(action, "error-report", StringComparison.Ordinal)
            || String.Equals(action, "audit", StringComparison.Ordinal)
            || String.Equals(action, "audit-batch", StringComparison.Ordinal)
        )
            return false;
        return !ReadOnlyStorageActionAllowed(action, method);
    }

    // Owner decision: a request that writes only the local copy makes no Full Access check on the system folder;
    // the lease held in memory is enough (HoldsLease). The launcher checks the fence in the background instead
    // (PortableLeaseFencing.cs). Every other lease-gated request, including any that writes the system folder and
    // Session Commit, reads the fence after queueing (OwnsLease).
    internal static bool LeaseCheckReadsFence(string action, string method)
    {
        return !StorageActionWritesOnlyLocalCopy(action, method);
    }

    // Each of these handlers reads and writes only this Windows user's files on this computer (records, added Documents,
    // Commit preflight, Sync checkpoint, saved results, organization folders, the Document Renamer queue, reports and SAAR
    // copies waiting for Commit, the New SAARs folder and its handled area). Add an action here only after checking the
    // same.
    // "evidence" and "evidence-pdf" do not look whether the system folder already has another file with the Document's
    // name. The local evidence map refuses a name that a waiting file move holds; Commit finds the others and stores a
    // different file under a _CONFLICT_ name.
    internal static bool StorageActionWritesOnlyLocalCopy(string action, string method)
    {
        action = action ?? "";
        bool post = String.Equals(method, "POST", StringComparison.Ordinal),
            delete = String.Equals(method, "DELETE", StringComparison.Ordinal);
        if (post)
            return String.Equals(action, "state-commit", StringComparison.Ordinal)
                || String.Equals(action, "evidence", StringComparison.Ordinal)
                || String.Equals(action, "evidence-pdf", StringComparison.Ordinal)
                || String.Equals(action, "workspace-status", StringComparison.Ordinal)
                || String.Equals(action, "sync-job", StringComparison.Ordinal)
                || String.Equals(action, "last-results", StringComparison.Ordinal)
                || String.Equals(action, "organizations", StringComparison.Ordinal)
                || String.Equals(action, "renamer-queue", StringComparison.Ordinal)
                || String.Equals(action, "report", StringComparison.Ordinal)
                || String.Equals(action, "saar-copy", StringComparison.Ordinal)
                || String.Equals(action, "new-saar-open", StringComparison.Ordinal)
                || String.Equals(action, "new-saar-handle", StringComparison.Ordinal)
                || String.Equals(action, "new-saar-restore", StringComparison.Ordinal)
                || String.Equals(action, "new-saar-move", StringComparison.Ordinal)
                || String.Equals(action, "share-move-review", StringComparison.Ordinal);
        if (delete)
            return String.Equals(action, "sync-job", StringComparison.Ordinal)
                || String.Equals(action, "last-results", StringComparison.Ordinal)
                || String.Equals(action, "renamer-queue", StringComparison.Ordinal);
        // Reading the Document Renamer queue, the New SAARs reads and the file move review list still need Full
        // Access (they show local, uncommitted state), but they read only the local copy.
        return String.Equals(method, "GET", StringComparison.Ordinal)
            && (
                String.Equals(action, "renamer-queue", StringComparison.Ordinal)
                || String.Equals(action, "new-saar-list", StringComparison.Ordinal)
                || String.Equals(action, "new-saar-file", StringComparison.Ordinal)
                || String.Equals(action, "share-move-review", StringComparison.Ordinal)
            );
    }

    internal static bool StorageActionUsesOperationReceipt(string action)
    {
        action = action ?? "";
        // Mapping is the bootstrap that makes the local receipt store available.
        // It cannot safely consult that store beforehand, and replaying a prior
        // folder-picker response would not recreate the in-memory mapping. These
        // session-boundary actions are deliberately repeatable instead of receipt-replayed.
        return !String.Equals(action, "select", StringComparison.Ordinal)
            && !String.Equals(action, "select-readonly", StringComparison.Ordinal)
            && !String.Equals(action, "select-confirm", StringComparison.Ordinal)
            // Renewal skips the per-system queue so it answers while a long operation
            // runs, but a receipt takes the per-system root lock that the operation
            // holds. Renewal only updates the held lease in memory, so it is repeatable.
            // Acquisition and release keep their receipts.
            && !String.Equals(action, "lease-renew", StringComparison.Ordinal);
    }

    // The start-checks choke point. A request is refused (409, PortableStartChecksGate.cs) until the start-up checks of
    // its system folder have passed in this launcher run when it holds Full Access, its lease check reads the fence
    // (so it is not a local-copy-only action), it is a POST or DELETE, and it is not exempt below. That is the
    // default for every action, so a new action that reaches the system folder is refused without being listed.
    //
    // full is the request's own "full" value, or null when it names none. It decides for the two parts of a Sync that
    // take one (StartChecksLocalSync).
    internal static bool StartChecksGated(string action, string method, string full = null)
    {
        return (
                String.Equals(method, "POST", StringComparison.Ordinal)
                || String.Equals(method, "DELETE", StringComparison.Ordinal)
            )
            && StorageActionRequiresLease(action, method)
            && LeaseCheckReadsFence(action, method)
            && !StartChecksExempt(action)
            && !StartChecksLocalSync(action, full);
    }

    // A daily Sync works on the local copy, and a Full Rescan (full=1, as the handlers read it) on the system folder. A
    // request that does not say which is taken as a Full Rescan.
    internal static bool StartChecksLocalSync(string action, string full)
    {
        return (
                String.Equals(action, "sync-pipeline", StringComparison.Ordinal)
                || String.Equals(action, "rework-retention", StringComparison.Ordinal)
            )
            && full != null
            && !String.Equals(full, "1", StringComparison.Ordinal);
    }

    // The actions the choke point lets through while the checks have not passed, each with its reason. Their lease check
    // still reads the fence (StorageActionWritesOnlyLocalCopy does not name them).
    internal static bool StartChecksExempt(string action)
    {
        action = action ?? "";
        // Commit runs the checks itself before its first copy and stops when one fails (EnsureStartChecks).
        return String.Equals(action, "workspace-publish", StringComparison.Ordinal)
            || String.Equals(action, "commit-start", StringComparison.Ordinal)
            // The complete check, and the repair tools: each checks what it reads before it writes.
            || String.Equals(action, "verify", StringComparison.Ordinal)
            || String.Equals(action, "restore", StringComparison.Ordinal)
            || String.Equals(action, "catalog-restore-previous", StringComparison.Ordinal)
            || String.Equals(action, "restore-drill", StringComparison.Ordinal)
            // Appends only: an audit entry follows a checked end of the chain and an error report is added to the
            // day's file. Neither rewrites older data.
            || String.Equals(action, "audit", StringComparison.Ordinal)
            || String.Equals(action, "audit-batch", StringComparison.Ordinal)
            || String.Equals(action, "error-report", StringComparison.Ordinal)
            // The Full Access hold: lock files only.
            || action.StartsWith("lease-", StringComparison.Ordinal)
            || StartChecksKeepsToLocalCopy(action)
            || StartChecksGuardedInHandler(action);
    }

    // The handlers were followed to their last write: files on this computer, and at most an audit entry.
    private static bool StartChecksKeepsToLocalCopy(string action)
    {
        // Compress refuses a file that is not in the local copy, and closing a Sync run, clearing the evidence cache and
        // postponing a recovery item each write one local file.
        return String.Equals(action, "compress", StringComparison.Ordinal)
            || String.Equals(action, "sync-commit", StringComparison.Ordinal)
            || String.Equals(action, "sync-cache-clear", StringComparison.Ordinal)
            || String.Equals(action, "recovery-defer", StringComparison.Ordinal)
            // These open File Explorer.
            || String.Equals(action, "workspace-open", StringComparison.Ordinal)
            || String.Equals(action, "file-location", StringComparison.Ordinal)
            // The one write to the system folder is an audit entry, as for "audit" above.
            || String.Equals(action, "outlook-draft", StringComparison.Ordinal)
            || String.Equals(action, "outlook-folder", StringComparison.Ordinal)
            || String.Equals(action, "outlook-intake", StringComparison.Ordinal)
            || String.Equals(action, "outlook-sender", StringComparison.Ordinal)
            || String.Equals(action, "outlook-held", StringComparison.Ordinal)
            || String.Equals(action, "workspace-recovery-export", StringComparison.Ordinal);
    }

    // These queue a change of a file in the system folder for Commit, or change a file of the local copy. The few files
    // that cannot be queued are changed in the system folder at once: the handler refuses those itself, before its first
    // write there (RecoverTransactionsForChange). Choosing files to unarchive only lists them while the checks have not
    // passed.
    internal static bool StartChecksGuardedInHandler(string action)
    {
        return String.Equals(action, "archive", StringComparison.Ordinal)
            || String.Equals(action, "organize", StringComparison.Ordinal)
            || String.Equals(action, "normalize-date", StringComparison.Ordinal)
            || String.Equals(action, "relabel-user-evidence", StringComparison.Ordinal)
            || String.Equals(action, "rework", StringComparison.Ordinal)
            || String.Equals(action, "unarchive", StringComparison.Ordinal)
            || String.Equals(action, "organize-batch", StringComparison.Ordinal)
            || String.Equals(action, "normalize-batch", StringComparison.Ordinal)
            || String.Equals(action, "evidence-batch", StringComparison.Ordinal)
            || String.Equals(action, "unarchive-select-folder", StringComparison.Ordinal)
            || String.Equals(action, "unarchive-select-files", StringComparison.Ordinal);
    }

    internal static int StorageQueueWaitMilliseconds(string action, string method)
    {
        if (!StorageActionRequiresSerialization(action))
            return 0;
        // Session Commit can legitimately follow a long Sync or evidence operation.
        // The browser already gives workspace-publish a four-hour transport window,
        // so a two-minute queue deadline made Commit fail before publication began
        // on slow shared drives. Keep ordinary mutations bounded, but let the durable,
        // journaled publication wait for the operation ahead of it to finish.
        if (
            String.Equals(action, "workspace-publish", StringComparison.Ordinal)
            || String.Equals(action, "commit-start", StringComparison.Ordinal)
        )
            return 4 * 60 * 60 * 1000;
        if (String.Equals(action, "audit-batch", StringComparison.Ordinal))
            return 10 * 60 * 1000;
        return
            String.Equals(method, "GET", StringComparison.Ordinal)
            || String.Equals(method, "HEAD", StringComparison.Ordinal)
            ? 30000
            : 120000;
    }

    internal static bool ReadOnlyStorageActionAllowed(string action, string method)
    {
        action = action ?? "";
        method = method ?? "";
        if (
            (
                String.Equals(action, "select-readonly", StringComparison.Ordinal)
                || String.Equals(action, "select-confirm", StringComparison.Ordinal)
            ) && String.Equals(method, "POST", StringComparison.Ordinal)
        )
            return true;
        if (
            String.Equals(action, "error-report", StringComparison.Ordinal)
            && String.Equals(method, "POST", StringComparison.Ordinal)
        )
            return true;
        if (
            (
                String.Equals(action, "audit", StringComparison.Ordinal)
                || String.Equals(action, "audit-batch", StringComparison.Ordinal)
            ) && String.Equals(method, "POST", StringComparison.Ordinal)
        )
            return true;
        if (
            String.Equals(action, "restore-drill", StringComparison.Ordinal)
            && String.Equals(method, "POST", StringComparison.Ordinal)
        )
            return true;
        if (
            !String.Equals(method, "GET", StringComparison.Ordinal)
            && !String.Equals(method, "HEAD", StringComparison.Ordinal)
        )
            return false;
        return String.Equals(action, "local-manifest", StringComparison.Ordinal)
            || String.Equals(action, "manifest", StringComparison.Ordinal)
            || String.Equals(action, "file", StringComparison.Ordinal)
            || String.Equals(action, "audit-view", StringComparison.Ordinal)
            || String.Equals(action, "last-logon", StringComparison.Ordinal)
            || String.Equals(action, "sync-job", StringComparison.Ordinal)
            || String.Equals(action, "last-results", StringComparison.Ordinal)
            || String.Equals(action, "operation-status", StringComparison.Ordinal)
            || String.Equals(action, "workspace-progress", StringComparison.Ordinal)
            || String.Equals(action, "recovery", StringComparison.Ordinal)
            || String.Equals(action, "catalog-recovery", StringComparison.Ordinal)
            || String.Equals(action, "operators", StringComparison.Ordinal)
            || String.Equals(action, "organizations", StringComparison.Ordinal)
            || String.Equals(action, "evidence-status", StringComparison.Ordinal)
            || String.Equals(action, "evidence-pdf-status", StringComparison.Ordinal)
            || String.Equals(action, "evidence-exists", StringComparison.Ordinal)
            || String.Equals(action, "saar-form", StringComparison.Ordinal)
            || String.Equals(action, "saar-file", StringComparison.Ordinal)
            || String.Equals(action, "backups", StringComparison.Ordinal)
            || String.Equals(action, "pending-publication", StringComparison.Ordinal);
    }

    internal static long RequestBodyLimit(string path, string method)
    {
        if (
            !String.Equals(method, "POST", StringComparison.Ordinal)
            && !String.Equals(method, "DELETE", StringComparison.Ordinal)
        )
            return 0;
        if (String.Equals(path, "/api/operator-profile", StringComparison.Ordinal))
            return 4L * KiB;
        if (String.IsNullOrWhiteSpace(path) || !path.StartsWith("/api/storage/", StringComparison.Ordinal))
            return 0;
        string tail = path.Substring("/api/storage/".Length);
        int separator = tail.IndexOf('/');
        string action = separator >= 0 ? tail.Substring(separator + 1) : "";
        int query = action.IndexOf('?');
        if (query >= 0)
            action = action.Substring(0, query);
        if (action == "evidence" || action == "evidence-pdf")
            return 110L * MiB;
        if (action == "state-commit" || action == "workspace-publish" || action == "commit-start")
            return 100L * MiB;
        if (
            action == "workspace-status"
            || action == "workspace-recovery-export"
            || action == "workspace-recovery-reset"
        )
            return 4L * KiB;
        if (action == "sync-job")
            return 64L * KiB;
        if (action == "last-results")
            return 50L * MiB;
        if (action == "manifest" || action == "csv" || action == "report" || action == "report-direct")
            return 50L * MiB;
        if (action == "outlook-draft")
            return 40L * MiB;
        if (action == "outlook-intake")
            return 2L * MiB;
        if (action == "outlook-sender" || action == "outlook-held")
            return 4L * KiB;
        if (action == "saar-form")
            return 40L * MiB;
        if (action == "saar-copy")
            return 26L * MiB;
        if (
            action == "new-saar-open"
            || action == "new-saar-handle"
            || action == "new-saar-restore"
            || action == "new-saar-move"
        )
            return 4L * KiB;
        // A file move review answer: one operation and one key.
        if (action == "share-move-review")
            return 4L * KiB;
        if (action == "renamer-queue")
            return 20L * MiB;
        if (action == "restore-active")
            return 10L * MiB;
        if (action == "organize-batch" || action == "normalize-batch" || action == "evidence-batch")
            return 256L * KiB;
        if (action == "audit-batch")
            return 5L * MiB;
        if (action == "error-report")
            return 1L * MiB;
        if (action == "audit" || action == "lease-acquire")
            return 8L * KiB;
        return 0;
    }

    internal const string CommitInProgressMessage =
        "Commit in progress: R.A.P.T.O.R. is publishing this system's changes in the background. The system is view-only on this computer until the Commit finishes.";
    internal const string BackgroundCommitOffMessage =
        "Background Commit is not turned on in this version of R.A.P.T.O.R. Use Commit Session.";

    // The mark on a commit-start refusal answered before any job existed (409, CommitStartConflictException in
    // PortableCommitJobTray.cs). The page commits in the foreground only after an answer that starts with it.
    internal const string CommitStartRefusedPrefix = "Background Commit did not start: ";
    internal const string CommitStartOffMessage =
        CommitStartRefusedPrefix
        + "it is not turned on in this version of R.A.P.T.O.R. R.A.P.T.O.R. commits in the foreground instead.";
    internal const string BackgroundCommitNotOfferedMessage =
        CommitStartRefusedPrefix
        + "it is not available for this system right now. R.A.P.T.O.R. commits in the foreground instead.";

    // The request gate in front of the per-system queue (background Commit, BG-3). activeSystemId is the system with
    // a pending background Commit, or null. Returns the 409 answer, or null to let the request through:
    // - commit-start (with the refusal mark) and commit-status are refused while background Commit is switched off;
    // - while a job is pending, every request that changes something on its system is refused at once instead of
    //   waiting hours behind the job, except commit-status and lease-renew; reads (GET and HEAD) still pass;
    // - choosing or mapping a folder (which drops the held lease) is refused for any system, and a session-level
    //   request (systemId null: the Read-Only downgrade, which releases every lease) is refused.
    internal static string CommitJobRefusal(
        bool enabled,
        string activeSystemId,
        string systemId,
        string action,
        string method
    )
    {
        action = action ?? "";
        method = method ?? "";
        if (
            !enabled
            && (
                String.Equals(action, "commit-start", StringComparison.Ordinal)
                || String.Equals(action, "commit-status", StringComparison.Ordinal)
            )
        )
            return String.Equals(action, "commit-start", StringComparison.Ordinal)
                ? CommitStartOffMessage
                : BackgroundCommitOffMessage;
        if (String.IsNullOrEmpty(activeSystemId))
            return null;
        if (
            systemId == null
            || String.Equals(action, "select", StringComparison.Ordinal)
            || String.Equals(action, "select-readonly", StringComparison.Ordinal)
            || String.Equals(action, "select-confirm", StringComparison.Ordinal)
        )
            return CommitInProgressMessage;
        if (!String.Equals(systemId, activeSystemId, StringComparison.Ordinal))
            return null;
        if (
            String.Equals(method, "GET", StringComparison.Ordinal)
            || String.Equals(method, "HEAD", StringComparison.Ordinal)
            || String.Equals(action, "commit-status", StringComparison.Ordinal)
            || String.Equals(action, "lease-renew", StringComparison.Ordinal)
        )
            return null;
        return CommitInProgressMessage;
    }

    internal const string CommitCopiesInProgressMessage =
        "Commit in progress: the records are committed, and R.A.P.T.O.R. is still writing the backup and other copies to the system folder. You can keep editing. This action can start when they have finished.";

    // The same gate for the page that edits again while a background Commit writes its late copies
    // (PortableCommitEarlyEditing.cs). Saves go to the local copy only, so what passes here is a fixed list and every
    // other action, a new one too, waits for the end of the Commit. Add one only after following its handler to its last
    // write. An audit entry is the exception: it is appended to the log in the system folder, under the locks every
    // append takes, and the late copies never touch the log. errorReportDirect: written to the system folder (direct=1).
    internal static string CommitCopiesRefusal(string action, string method, bool errorReportDirect)
    {
        action = action ?? "";
        bool passes;
        if (
            String.Equals(method, "GET", StringComparison.Ordinal)
            || String.Equals(method, "HEAD", StringComparison.Ordinal)
        )
            // These five read, and some repair, what the Commit is still writing.
            passes = Array.IndexOf(CommitCopiesRefusedReads, action) < 0;
        else
            passes =
                StorageActionWritesOnlyLocalCopy(action, method)
                || Array.IndexOf(CommitCopiesOtherActions, action) >= 0
                || String.Equals(action, "error-report", StringComparison.Ordinal) && !errorReportDirect;
        return passes ? null : CommitCopiesInProgressMessage;
    }

    private static readonly string[] CommitCopiesRefusedReads =
    {
        "scan",
        "locations",
        "verify",
        "catalog-recovery",
        "backups",
    };
    private static readonly string[] CommitCopiesOtherActions =
    {
        "commit-status",
        "lease-renew",
        "lease-release",
        "audit",
        "audit-batch",
        "file-location",
    };

    // commit-start answers 202 Accepted: the job was saved and handed the lease, and runs on.
    internal static int StorageSuccessStatus(string action)
    {
        return String.Equals(action, "commit-start", StringComparison.Ordinal) ? 202 : 200;
    }

    // Escapes text for use inside a JSON string literal; the caller writes the surrounding quotes.
    // Every U+0000-U+001F, quote, backslash, U+2028 and U+2029 is escaped. Everything else,
    // including '/', is copied unchanged, so ordinary text gives the same bytes as before.
    internal static string JsonStringContent(string value)
    {
        if (String.IsNullOrEmpty(value))
            return "";
        StringBuilder result = null;
        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];
            string escaped;
            switch (character)
            {
                case '\\':
                    escaped = "\\\\";
                    break;
                case '"':
                    escaped = "\\\"";
                    break;
                case '\b':
                    escaped = "\\b";
                    break;
                case '\f':
                    escaped = "\\f";
                    break;
                case '\n':
                    escaped = "\\n";
                    break;
                case '\r':
                    escaped = "\\r";
                    break;
                case '\t':
                    escaped = "\\t";
                    break;
                default:
                    escaped =
                        character < '\u0020' || character == '\u2028' || character == '\u2029'
                            ? "\\u" + ((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture)
                            : null;
                    break;
            }
            if (escaped == null)
            {
                if (result != null)
                    result.Append(character);
                continue;
            }
            if (result == null)
                result = new StringBuilder(value.Length + 16).Append(value, 0, index);
            result.Append(escaped);
        }
        return result == null ? value : result.ToString();
    }

    // Serialized rather than concatenated: activeOperation comes from the request path, so the
    // /api/control reply must stay valid JSON whatever characters reach it.
    internal static string ControlJson(
        bool shutdownRequested,
        string reason,
        bool backupClean,
        bool shutdownFinalizationActive,
        bool shutdownFinalizationComplete,
        int activeStorageRequests,
        bool longOperationActive,
        string activeOperation
    )
    {
        return new JavaScriptSerializer { MaxJsonLength = 64 * 1024, RecursionLimit = 2 }.Serialize(
            new Dictionary<string, object>
            {
                { "shutdownRequested", shutdownRequested },
                { "reason", reason ?? "" },
                { "backupClean", backupClean },
                { "shutdownFinalizationActive", shutdownFinalizationActive },
                { "shutdownFinalizationComplete", shutdownFinalizationComplete },
                { "activeStorageRequests", activeStorageRequests },
                { "longOperationActive", longOperationActive },
                { "activeOperation", activeOperation ?? "" },
            }
        );
    }
}
