using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

// The start-up checks of a system folder as one launcher run remembers them (PortableStartChecks.cs), the first part of
// the Commit gate (EnsureStartChecks in PortableStartChecksCommit.cs) and the choke point in front of every other
// request that writes the system folder (LauncherPolicy.StartChecksGated). A "new launcher run" here is a new
// PortableStorage, or a new launcher context, on the same folders. The fixtures are in
// PortableShareMovesCommitTests.cs, PortableStartChecksGateTests.cs and PortableStorageTests.cs; all names and files
// are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunStartChecks(string parent)
    {
        RunStartChecksActionTable();
        RunStartChecksRecord(parent);
        RunStartChecksPendingCommit(parent);
        RunStartChecksFailedRecords(parent);
        RunStartChecksFailedAudit(parent);
        RunStartChecksShareErrors(parent);
        RunStartChecksBackupFlush(parent);
        RunStartChecksResumedJob(parent);
        RunStartChecksRoutes(parent);
        RunStartChecksJobCases(parent);
        RunStartChecksWrittenJobCases(parent);
        RunRecordsRepairCases(parent);
        RunStartChecksGuard(parent);
    }

    // Every action of the launcher's storage router with each method it answers, and its class:
    //   share   refused until the start-up checks have passed (LauncherPolicy.StartChecksGated): it writes the system
    //           folder, or it has not been shown to write only the local copy;
    //   rescan  refused as "share" is, except when the request says that it is no Full Rescan;
    //   guarded let through by name, and the handler refuses a file it would change in the system folder at once
    //           (LauncherPolicy.StartChecksGuardedInHandler);
    //   exempt  let through by name for another reason (LauncherPolicy.StartChecksExempt);
    //   local   not refused: it writes only the local copy, it only reads, or it needs no Full Access hold (choosing
    //           and mapping a folder).
    // tests/start-checks-routes.test.ts compares this table with the router's source, so an action added to the router
    // fails that test until it has a line here.
    private static readonly string[] StartChecksActionTable =
    {
        "select|POST|local",
        "select-readonly|POST|local",
        "select-confirm|POST|local",
        "unarchive-select-folder|POST|guarded",
        "unarchive-select-files|POST|guarded",
        "unarchive|POST|guarded",
        "manifest|GET|local",
        "local-manifest|GET|local",
        "manifest|POST|share",
        "csv|POST|share",
        "state-commit|POST|local",
        "workspace-status|POST|local",
        "workspace-progress|GET|local",
        "workspace-recovery|GET|local",
        "workspace-recovery-export|POST|exempt",
        "workspace-recovery-reset|POST|share",
        "sync-job|GET|local",
        "sync-job|POST|local",
        "sync-job|DELETE|local",
        "last-results|GET|local",
        "last-results|POST|local",
        "last-results|DELETE|local",
        "operation-status|GET|local",
        "recovery|GET|local",
        "recovery-defer|POST|exempt",
        "share-move-review|GET|local",
        "share-move-review|POST|local",
        "catalog-recovery|GET|local",
        "catalog-restore-previous|POST|exempt",
        "workspace-publish|POST|exempt",
        "commit-start|POST|exempt",
        "commit-status|GET|local",
        "workspace-open|POST|exempt",
        "backups|GET|local",
        "restore|POST|exempt",
        "restore-drill|POST|exempt",
        "verify|GET|exempt",
        "sync-cache-clear|POST|exempt",
        "sync-pipeline|POST|rescan",
        "scan|GET|local",
        "locations|GET|local",
        "sync-commit|POST|exempt",
        "renamer-queue|GET|local",
        "renamer-queue|POST|local",
        "renamer-queue|DELETE|local",
        "file|GET|local",
        "evidence-exists|GET|local",
        "file-location|POST|exempt",
        "archive|POST|guarded",
        "rework|POST|guarded",
        "rework-retention|POST|rescan",
        "compress|POST|exempt",
        "organize|POST|guarded",
        "organize-batch|POST|guarded",
        "normalize-batch|POST|guarded",
        "evidence-batch|POST|guarded",
        "restore-active|POST|share",
        "normalize-date|POST|guarded",
        "relabel-user-evidence|POST|guarded",
        "organizations|GET|local",
        "organizations|POST|local",
        "evidence|POST|exempt",
        "evidence-pdf|POST|exempt",
        "evidence-status|GET|local",
        "evidence-pdf-status|GET|local",
        "outlook-draft|POST|exempt",
        "outlook-folder|POST|exempt",
        "outlook-intake|POST|exempt",
        "outlook-sender|GET|local",
        "outlook-sender|POST|exempt",
        "outlook-held|GET|local",
        "outlook-held|POST|exempt",
        "saar-form|GET|local",
        "saar-form|POST|share",
        "saar-file|GET|local",
        "saar-copy|POST|local",
        "new-saar-list|GET|local",
        "new-saar-file|GET|local",
        "new-saar-open|POST|local",
        "new-saar-handle|POST|local",
        "new-saar-restore|POST|local",
        "new-saar-move|POST|local",
        "report|POST|local",
        "report-direct|POST|share",
        "error-report|POST|exempt",
        "audit|POST|exempt",
        "audit-batch|POST|exempt",
        "audit-view|GET|local",
        "operators|GET|local",
        "last-logon|GET|local",
        "lease-acquire|POST|exempt",
        "pending-publication|GET|local",
        "lease-renew|POST|exempt",
        "lease-release|POST|exempt",
    };

    private const string StartChecksPendingText =
        "The start-up checks of the system folder have not finished, so this change to the system folder was not made."
        + " Select Verify Storage to run the complete check, then try again.";

    private static void RunStartChecksActionTable()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string row in StartChecksActionTable)
        {
            string[] parts = row.Split('|');
            string action = parts[0],
                method = parts[1],
                kind = parts[2];
            Assert(
                parts.Length == 3 && seen.Add(action + "|" + method),
                row + " is one line of the table, and no action and method is listed twice."
            );
            bool gated = LauncherPolicy.StartChecksGated(action, method),
                exempt = LauncherPolicy.StartChecksExempt(action),
                guarded = LauncherPolicy.StartChecksGuardedInHandler(action),
                daily = LauncherPolicy.StartChecksGated(action, method, "0");
            Assert(
                (
                    kind == "share" ? gated && daily && !exempt
                    : kind == "rescan" ? gated && !daily && !exempt
                    : kind == "guarded" ? guarded && exempt && !gated
                    : kind == "exempt" ? exempt && !gated && !guarded
                    // Reading the setting or the list that the same name changes is no change.
                    : kind == "local" && !gated && (method == "GET" || !exempt)
                )
                    && LauncherPolicy.StartChecksGated(action, method, "1") == gated,
                row + " is classified as the table says. Refused: " + gated + ", exempt: " + exempt
            );
            // A "local" line is local for a reason the launcher's own rules give.
            if (kind == "local")
                Assert(
                    method == "GET"
                        || !LauncherPolicy.StorageActionRequiresLease(action, method)
                        || LauncherPolicy.StorageActionWritesOnlyLocalCopy(action, method),
                    row + " reads, needs no Full Access hold, or is on the list of local-copy-only actions."
                );
            // A "share" line is a change made under Full Access whose lease check reads the fence. So is every line that
            // was one until its handler was followed: the fence is still read for it.
            if (
                kind == "share"
                || kind == "rescan"
                || kind == "guarded"
                || (
                    kind == "exempt"
                    && StartChecksActionTable
                        .SkipWhile(item => item != "workspace-recovery-export|POST|exempt")
                        .Contains(row)
                    && !new[]
                    {
                        "catalog-restore-previous",
                        "workspace-publish",
                        "commit-start",
                        "restore",
                        "restore-drill",
                        "verify",
                        "error-report",
                        "audit",
                        "audit-batch",
                        "lease-acquire",
                        "lease-renew",
                        "lease-release",
                    }.Contains(action)
                )
            )
                Assert(
                    (method == "POST" || method == "DELETE")
                        && LauncherPolicy.StorageActionRequiresLease(action, method)
                        && LauncherPolicy.LeaseCheckReadsFence(action, method),
                    row + " changes something under Full Access and is not a local-copy-only action."
                );
        }
        Assert(
            LauncherPolicy.StartChecksGated("an-action-added-later", "POST")
                && LauncherPolicy.StartChecksGated("an-action-added-later", "DELETE")
                && !LauncherPolicy.StartChecksGated("an-action-added-later", "GET")
                && !LauncherPolicy.StartChecksExempt("an-action-added-later"),
            "An action nobody listed is refused by default when it changes something."
        );
        foreach (string action in new[] { "sync-pipeline", "rework-retention" })
            Assert(
                LauncherPolicy.StartChecksGated(action, "POST", null)
                    && LauncherPolicy.StartChecksGated(action, "POST", "1")
                    && !LauncherPolicy.StartChecksGated(action, "POST", "")
                    && !LauncherPolicy.StartChecksGated(action, "POST", "true"),
                action + " is refused when it is a Full Rescan, as its handler reads the value, or does not say."
            );
        Assert(
            LauncherPolicy.StartChecksGated("restore-active", "POST", "0")
                && LauncherPolicy.StartChecksGated("an-action-added-later", "POST", "0"),
            "The value decides for no other action."
        );
    }

    private static string StartChecksRecordFile(PortableStorage storage, string shared)
    {
        return (string)InvokePrivate(storage, "StartChecksRecordPath", shared);
    }

    private static byte[] ProtectStartChecksRecord(string text)
    {
        return ProtectedData.Protect(
            Encoding.UTF8.GetBytes(text),
            (byte[])InvokePrivate(null, "StartChecksEntropy"),
            DataProtectionScope.CurrentUser
        );
    }

    private static string StartChecksState(string records, string audit, string backup, string failure)
    {
        return "records=" + records + ";audit=" + audit + ";backup=" + backup + ";failure=" + failure;
    }

    // A new launcher run on the fixture's folders: the first storage is closed and a new one takes Full Access.
    private static void RestartLauncher(MoveFixture fixture, string parent)
    {
        fixture.Storage.Dispose();
        fixture.Storage = new PortableStorage(
            "DOMAIN\\" + fixture.SystemId,
            Path.Combine(parent, fixture.SystemId, "mappings.json")
        );
        Assert(
            fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
            "The new launcher run takes Full Access."
        );
        Assert(
            fixture
                .Storage.StartChecksSummary(fixture.SystemId)
                .StartsWith("records=pending;audit=pending;backup=pending;", StringComparison.Ordinal)
                && !fixture.Storage.StartChecksPassed(fixture.SystemId),
            "In a new launcher run every start-up check is pending. "
                + fixture.Storage.StartChecksSummary(fixture.SystemId)
        );
    }

    // The record on this computer: what is saved, that it is read by the next launcher run, that an unreadable file is
    // replaced by one that asks for the complete check, and that only a complete check that passes removes a failure.
    private static void RunStartChecksRecord(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-record");
        try
        {
            string path = StartChecksRecordFile(fixture.Storage, fixture.Shared);
            Assert(
                fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("passed", "passed", "passed", "none") + ";unfinished=0;needed=false"
                    && !File.Exists(path),
                "A system folder whose first records this launcher run wrote has nothing left to check, and no record is saved. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            RestartLauncher(fixture, parent);
            Assert(
                fixture.Storage.StartChecksRefusalText(fixture.SystemId) == StartChecksPendingText
                    && !File.Exists(path),
                "With the checks pending a request is told so, and no record is saved."
            );

            // A failure is saved, protected, and read by the next launcher run.
            InvokePrivate(
                fixture.Storage,
                "RecordStartCheckFailure",
                fixture.Shared,
                1,
                "Synthetic audit failure.",
                new string('a', 64)
            );
            byte[] saved = File.ReadAllBytes(path);
            var envelope = Decode(
                Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(
                        saved,
                        (byte[])InvokePrivate(null, "StartChecksEntropy"),
                        DataProtectionScope.CurrentUser
                    )
                )
            );
            var failure = (Dictionary<string, object>)envelope["failure"];
            DateTimeOffset at;
            Assert(
                Convert.ToInt32(envelope["version"]) == 1
                    && Convert.ToInt32(envelope["unfinishedStarts"]) == 0
                    && (string)failure["stage"] == "audit"
                    && (string)failure["message"] == "Synthetic audit failure."
                    && (string)failure["catalogSha256"] == new string('a', 64)
                    && (bool)failure["shown"] == false
                    && DateTimeOffset.TryParse((string)failure["atUtc"], out at)
                    && !Encoding.UTF8.GetString(saved).Contains("Synthetic"),
                "The saved record holds the version, the failure and the count, and is not readable as plain text. "
                    + Json.Serialize(envelope)
            );
            string told = fixture.Storage.StartChecksRefusalText(fixture.SystemId);
            Assert(
                fixture
                    .Storage.StartChecksSummary(fixture.SystemId)
                    .Contains("audit=failed;backup=pending;failure=audit")
                    && told.StartsWith("A check of the system folder found a problem on ", StringComparison.Ordinal)
                    && told.EndsWith(
                        " UTC: Synthetic audit failure. This change to the system folder was not made."
                            + " Select Verify Storage to run the complete check again.",
                        StringComparison.Ordinal
                    ),
                "A remembered failure is what a refused request is told. " + told
            );
            RestartLauncher(fixture, parent);
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == StartChecksState("pending", "pending", "pending", "audit") + ";unfinished=0;needed=false"
                    && fixture.Storage.StartChecksRefusalText(fixture.SystemId) == told
                    && File.ReadAllBytes(path).SequenceEqual(saved),
                "The next launcher run reads the failure from the record and leaves the file as it was. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );

            // Only a complete check that passes removes it.
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("passed", "passed", "passed", "none") + ";unfinished=0;needed=false"
                    && !File.Exists(path),
                "A complete check that passes marks every stage passed and removes the record. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );

            // A count of unfinished starts with no failure is kept and read; a complete check that passes removes it.
            File.WriteAllBytes(
                path,
                ProtectStartChecksRecord("{\"version\":1,\"failure\":null,\"unfinishedStarts\":2}")
            );
            RestartLauncher(fixture, parent);
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == StartChecksState("pending", "pending", "pending", "none") + ";unfinished=2;needed=false"
                    && File.Exists(path),
                "A record with a count and no failure is read and kept. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(!File.Exists(path), "A complete check that passes sets the count to nothing: the file is removed.");

            // A file that cannot be decrypted, is not the record's JSON, has another version or names no known stage is
            // replaced by one that asks for the complete check, also in the launcher run after it.
            foreach (
                byte[] unreadable in new[]
                {
                    Encoding.UTF8.GetBytes("not a protected record"),
                    ProtectStartChecksRecord("not JSON"),
                    ProtectStartChecksRecord("{\"version\":2,\"failure\":null,\"unfinishedStarts\":0}"),
                    ProtectStartChecksRecord(
                        "{\"version\":1,\"failure\":{\"stage\":\"elsewhere\",\"message\":\"x\",\"atUtc\":\"\","
                            + "\"catalogSha256\":\"\",\"shown\":false},\"unfinishedStarts\":0}"
                    ),
                    ProtectStartChecksRecord("{\"version\":1,\"failure\":null,\"unfinishedStarts\":-1}"),
                }
            )
            {
                File.WriteAllBytes(path, unreadable);
                RestartLauncher(fixture, parent);
                Assert(
                    fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("pending", "pending", "pending", "none") + ";unfinished=0;needed=true"
                        && !File.ReadAllBytes(path).SequenceEqual(unreadable)
                        && fixture.Storage.StartChecksRefusalText(fixture.SystemId) == StartChecksPendingText,
                    "A record that cannot be read asks for the complete check and nothing else is remembered from it. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
                RestartLauncher(fixture, parent);
                Assert(
                    fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("pending", "pending", "pending", "none") + ";unfinished=0;needed=true",
                    "The launcher run after it still asks for the complete check. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A Commit in a launcher run that made no start-up check runs every stage before its first copy, then publishes.
    // The next Commit in that run runs none of them again.
    private static void RunStartChecksPendingCommit(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-pending");
        try
        {
            AddWaitingDocument(fixture, "Gate");
            fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            RestartLauncher(fixture, parent);
            string section = GateSections(fixture.Shared).Single(),
                backups = Path.Combine(fixture.Shared, "System", "backup"),
                audit = Path.Combine(fixture.Shared, "System", "Audit Logs");
            Assert(
                AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11) == 1,
                "The saved read of the records is made older than 10 minutes."
            );
            var auditReads = new List<string>();
            PortableStorage.AuditShareProbeForTests = probe =>
            {
                lock (auditReads)
                    auditReads.Add(probe);
            };
            ShareTouchProbe.Start();
            Dictionary<string, object> result;
            string[] touches;
            try
            {
                result = Publish(fixture);
            }
            finally
            {
                touches = ShareTouchProbe.Stop(fixture.Shared);
                PortableStorage.AuditShareProbeForTests = null;
            }
            int firstWrite = Array.FindIndex(touches, touch => GateShareWrites(new[] { touch }).Length == 1),
                sectionRead = Array.FindIndex(
                    touches,
                    touch => String.Equals(touch, "read " + section, StringComparison.OrdinalIgnoreCase)
                ),
                backupList = Array.FindIndex(
                    touches,
                    touch => String.Equals(touch, "list " + backups, StringComparison.OrdinalIgnoreCase)
                );
            Assert(
                Convert.ToInt32(result["publishedFiles"], CultureInfo.InvariantCulture) == 1
                    && File.Exists(SharePath(fixture, (string)fixture.Artifacts[0]["path"]))
                    && fixture.Storage.StartChecksPassed(fixture.SystemId),
                "A Commit with every start-up check pending runs them, passes and publishes. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            Assert(
                sectionRead >= 0
                    && backupList > sectionRead
                    && firstWrite > backupList
                    && auditReads.Contains("list:" + audit)
                    && TouchCount(touches, "read", section) == 1,
                "The records section is read (once), the audit files are listed and the backups are listed before the first write to the system folder. "
                    + String.Join("; ", touches)
            );

            // The same launcher run: nothing is checked a second time.
            auditReads.Clear();
            fixture.Storage.AppendAudit(fixture.SystemId, "A SYNTHETIC ACTION");
            auditReads.Clear();
            PortableStorage.AuditShareProbeForTests = probe =>
            {
                lock (auditReads)
                    auditReads.Add(probe);
            };
            ShareTouchProbe.Start();
            try
            {
                Publish(fixture);
            }
            finally
            {
                touches = ShareTouchProbe.Stop(fixture.Shared);
                PortableStorage.AuditShareProbeForTests = null;
            }
            Assert(
                !touches.Any(touch => String.Equals(touch, "list " + backups, StringComparison.OrdinalIgnoreCase))
                    && !auditReads.Any(read => read.StartsWith("stat:", StringComparison.Ordinal)),
                "A later Commit in the same launcher run does not check the backups or the audit files again. "
                    + String.Join("; ", touches)
                    + " / "
                    + String.Join("; ", auditReads)
            );

            // With no usable backup the stage makes a new one from the checked records in the system folder, as the
            // complete check does, before the Commit copies its first Document.
            RestartLauncher(fixture, parent);
            foreach (string snapshot in Directory.GetFiles(backups, "user-tracker-*"))
                File.WriteAllText(snapshot, "not a backup");
            int before = Directory.GetFiles(backups, "user-tracker-*").Length;
            string committed = "\"R" + (fixture.Revision - 1).ToString(CultureInfo.InvariantCulture) + "\"",
                requested = "\"R" + fixture.Revision.ToString(CultureInfo.InvariantCulture) + "\"";
            AddWaitingDocument(fixture, "Rebuilt");
            ShareTouchProbe.Start();
            try
            {
                Publish(fixture);
            }
            finally
            {
                touches = ShareTouchProbe.Stop(fixture.Shared);
            }
            string[] writes = GateShareWrites(touches);
            string made = writes
                .Select(touch => touch.Substring(touch.IndexOf(' ') + 1))
                .FirstOrDefault(path =>
                    path.StartsWith(backups, StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)
                );
            int madeAt = Array.FindIndex(touches, touch => made != null && touch == "write " + made),
                documentAt = Array.FindIndex(
                    touches,
                    touch =>
                        touch.IndexOf(Path.Combine(fixture.Shared, "Organizations"), StringComparison.OrdinalIgnoreCase)
                        >= 0
                );
            string holds = made == null ? "" : GunzipText(made);
            Assert(
                made != null
                    && madeAt >= 0
                    && documentAt > madeAt
                    && holds.Contains(committed)
                    && !holds.Contains(requested)
                    && fixture.Storage.ReadManifest(fixture.SystemId).Contains(requested)
                    && File.Exists(SharePath(fixture, (string)fixture.Artifacts.Last()["path"])),
                "The backup stage's new backup is written before the Commit touches the first Document's place in the system folder, and holds the records the system folder held, not the ones being committed. "
                    + String.Join("; ", touches)
            );
            Assert(
                Directory.GetFiles(backups, "user-tracker-*").Length > before
                    && fixture.Storage.StartChecksPassed(fixture.SystemId)
                    && Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["backupRebuilt"]
                        .Equals(false),
                "With no usable backup the Commit's backup stage makes a new checked backup, and the complete check then finds one."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    private static string GunzipText(string path)
    {
        using (var file = File.OpenRead(path))
        using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip, Encoding.UTF8))
            return reader.ReadToEnd();
    }

    // Runs the action and returns what it read from and wrote to the system folder, and its refusal when it threw.
    private static string[] ShareTouchesOf(MoveFixture fixture, Action action, out string refusal)
    {
        ShareTouchProbe.Start();
        refusal = RefusalMessage(action);
        return ShareTouchProbe.Stop(fixture.Shared);
    }

    // A records section that fails its check in a launcher run with the stages pending: the Commit copies nothing, the
    // failure is remembered in this run and the next, and neither a repaired file, a new launcher run nor a complete
    // check that fails removes it. A complete check that passes does, and the work then commits.
    private static void RunStartChecksFailedRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-records");
        try
        {
            AddWaitingDocument(fixture, "Gate");
            RestartLauncher(fixture, parent);
            string section = GateSections(fixture.Shared).Single(),
                path = StartChecksRecordFile(fixture.Storage, fixture.Shared),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]);
            byte[] good = File.ReadAllBytes(section),
                damaged = good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray();
            File.WriteAllBytes(section, damaged);
            string refusal = RefusedCommit(fixture, "A damaged records section with the checks pending");
            Assert(
                refusal.Contains("A records section failed its SHA-256 integrity check.")
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("failed", "pending", "pending", "records") + ";unfinished=0;needed=false"
                    && File.Exists(path)
                    && !File.Exists(document),
                "The failed records stage is remembered, saved, and no Document was copied. "
                    + refusal
                    + " "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );

            // The file is repaired by hand. The failure stays: the next Commit reads and writes nothing.
            File.WriteAllBytes(section, good);
            string again;
            string before = SystemFolderSnapshot(fixture.Shared);
            string[] touches = ShareTouchesOf(fixture, () => Publish(fixture), out again);
            Assert(
                again != null
                    && again.StartsWith(
                        "InvalidDataException: This Commit run stopped before it copied any records or documents to the"
                            + " system folder: A check of the system folder found a problem on ",
                        StringComparison.Ordinal
                    )
                    && again.EndsWith(
                        " UTC: A records section failed its SHA-256 integrity check. Select Verify Storage to run the complete"
                            + " check again. Your changes are kept in the local copy on this computer.",
                        StringComparison.Ordinal
                    )
                    && touches.Length == 0
                    && SystemFolderSnapshot(fixture.Shared) == before
                    && !File.Exists(document),
                "With a failure remembered a Commit is refused with nothing read from or written to the system folder. "
                    + again
                    + " "
                    + String.Join("; ", touches)
            );

            // A new launcher run still knows it.
            RestartLauncher(fixture, parent);
            again = RefusedCommit(fixture, "A failure remembered from the launcher run before");
            Assert(
                again.Contains("A check of the system folder found a problem on ")
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == StartChecksState("pending", "pending", "pending", "records") + ";unfinished=0;needed=false"
                    && !File.Exists(document),
                "The next launcher run refuses the Commit for the saved failure and runs no stage. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );

            // A complete check that fails does not remove it; one that passes does.
            File.WriteAllBytes(section, damaged);
            Assert(
                RefusalMessage(() => fixture.Storage.VerifyLatest(fixture.SystemId, "system-1")) != null
                    && File.Exists(path)
                    && !fixture.Storage.StartChecksPassed(fixture.SystemId),
                "A complete check that fails leaves the failure remembered."
            );
            File.WriteAllBytes(section, good);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                !File.Exists(path) && fixture.Storage.StartChecksPassed(fixture.SystemId),
                "A complete check that passes removes the failure."
            );
            Assert(
                Convert.ToInt32(Publish(fixture)["publishedFiles"], CultureInfo.InvariantCulture) == 1
                    && File.Exists(document),
                "After the complete check passed, the work kept in the local copy commits."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // An audit entry changed in the system folder: the records stage passes, the audit stage fails, and the Commit
    // copies nothing.
    private static void RunStartChecksFailedAudit(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-audit");
        try
        {
            AddWaitingDocument(fixture, "Gate");
            fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            fixture.Storage.AppendAudit(fixture.SystemId, "A SYNTHETIC ACTION");
            RestartLauncher(fixture, parent);
            string log = Directory
                    .GetFiles(Path.Combine(fixture.Shared, "System", "Audit Logs"), "audit-*.jsonl")
                    .OrderBy(file => file, StringComparer.Ordinal)
                    .Last(),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]);
            byte[] good = File.ReadAllBytes(log);
            string changed = Encoding.UTF8.GetString(good).Replace("synthetic session", "synthetic sessioN");
            Assert(changed != Encoding.UTF8.GetString(good), "The fixture's audit log holds the entry to change.");
            File.WriteAllBytes(log, Encoding.UTF8.GetBytes(changed));
            string refusal = RefusedCommit(fixture, "A changed audit entry with the checks pending");
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == StartChecksState("passed", "failed", "pending", "audit") + ";unfinished=0;needed=false"
                    && !File.Exists(document)
                    && fixture
                        .Storage.StartChecksRefusalText(fixture.SystemId)
                        .Contains(
                            refusal
                                .Substring(
                                    0,
                                    refusal.Length - " Your changes are kept in the local copy on this computer.".Length
                                )
                                .Substring(
                                    "This Commit run stopped before it copied any records or documents to the system folder: ".Length
                                )
                        ),
                "The audit stage's failure is remembered after the records stage passed, and no Document was copied. "
                    + refusal
                    + " "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            File.WriteAllBytes(log, good);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                Convert.ToInt32(Publish(fixture)["publishedFiles"], CultureInfo.InvariantCulture) == 1
                    && File.Exists(document),
                "With the audit log as it was and a complete check passed, the work commits."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A system folder that cannot be read is not a failed check: nothing is remembered, the stage stays pending and
    // the next Commit runs it.
    private static void RunStartChecksShareErrors(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-io");
        try
        {
            AddWaitingDocument(fixture, "Gate");
            RestartLauncher(fixture, parent);
            string section = GateSections(fixture.Shared).Single(),
                catalog = GateCatalog(fixture.Shared),
                path = StartChecksRecordFile(fixture.Storage, fixture.Shared),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]),
                pending = StartChecksState("pending", "pending", "pending", "none") + ";unfinished=0;needed=false";
            string unreadable = WhileUnreadable(section, () => Publish(fixture));
            Assert(
                unreadable != null
                    && unreadable.StartsWith("IOException: ", StringComparison.Ordinal)
                    && fixture.Storage.StartChecksSummary(fixture.SystemId) == pending
                    && !File.Exists(path)
                    && !File.Exists(document),
                "A records section that cannot be read stops the Commit with a file error and is not remembered as a failure. "
                    + unreadable
            );

            // The folder stops listing its records file while a missing section is looked at: a file error, not damage.
            byte[] good = File.ReadAllBytes(section);
            File.Delete(section);
            int asked = 0;
            string outage;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "commit-records-check-failed" && asked++ == 0)
                    File.Move(catalog, catalog + ".away");
            };
            try
            {
                outage = RefusalMessage(() => Publish(fixture));
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                if (File.Exists(catalog + ".away"))
                    File.Move(catalog + ".away", catalog);
            }
            Assert(
                asked == 1
                    && outage != null
                    && outage.StartsWith("IOException: ", StringComparison.Ordinal)
                    && outage.Contains("The system folder no longer lists its records file")
                    && fixture.Storage.StartChecksSummary(fixture.SystemId) == pending
                    && !File.Exists(path)
                    && !File.Exists(document),
                "A system folder that stops answering during the records stage is a file error and is not remembered as a failure. "
                    + outage
            );
            File.WriteAllBytes(section, good);
            Assert(
                Convert.ToInt32(Publish(fixture)["publishedFiles"], CultureInfo.InvariantCulture) == 1
                    && fixture.Storage.StartChecksPassed(fixture.SystemId),
                "Once the system folder answers, the Commit runs the stages and publishes."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The due-backup flush asks the same test as the requests: with the checks pending or a failure remembered it
    // writes nothing and keeps the backup queued; once a complete check passed it writes it.
    private static void RunStartChecksBackupFlush(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sc-flush");
        try
        {
            string backups = Path.Combine(fixture.Shared, "System", "backup");
            Func<int> snapshots = () => Directory.GetFiles(backups, "user-tracker-*").Length;
            Assert(snapshots() > 0, "The fixture's first Commit wrote a backup.");
            Func<string, string> records = email =>
            {
                var database = Decode(Database(email));
                ((Dictionary<string, object>)((object[])database["users"])[0])["last"] = "Flush";
                return Json.Serialize(database);
            };
            foreach (bool failed in new[] { false, true })
            {
                RestartLauncher(fixture, parent);
                if (failed)
                {
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                    fixture.Storage.FinalizePendingBackups();
                }
                // SaveManifest queues its backup. (Over the launcher this request is refused while the checks have
                // not passed; the storage call stands in for a write that was let through.)
                string email = failed ? "failed@example.test" : "pending@example.test";
                byte[] csv = Encoding.UTF8.GetBytes("Email\n" + email);
                fixture.Storage.SaveManifest(fixture.SystemId, records(email));
                InvokePrivate(fixture.Storage, "QueueBackup", fixture.SystemId, Decode(records(email)), csv);
                if (failed)
                    InvokePrivate(
                        fixture.Storage,
                        "RecordStartCheckFailure",
                        fixture.Shared,
                        2,
                        "Synthetic backup failure.",
                        null
                    );
                int before = snapshots();
                string state = SystemFolderSnapshot(fixture.Shared),
                    refusal;
                string[] touches = ShareTouchesOf(fixture, () => fixture.Storage.FinalizePendingBackups(), out refusal);
                Assert(
                    refusal == null
                        && touches.Length == 0
                        && snapshots() == before
                        && SystemFolderSnapshot(fixture.Shared) == state,
                    "With the start-up checks "
                        + (failed ? "failed" : "pending")
                        + " the backup flush reads and writes nothing in the system folder. "
                        + refusal
                        + " "
                        + String.Join("; ", touches)
                );
                touches = ShareTouchesOf(fixture, () => fixture.Storage.FinalizeMappedBackups(), out refusal);
                Assert(
                    refusal == null && touches.Length == 0 && snapshots() == before,
                    "The backup of every mapped system is skipped the same way. " + String.Join("; ", touches)
                );
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                fixture.Storage.FinalizePendingBackups();
                string[] written = Directory.GetFiles(backups, "user-tracker-*.csv");
                Assert(
                    written.Length == 1 && File.ReadAllBytes(written[0]).SequenceEqual(csv),
                    "Once a complete check passed, the backup and CSV that stayed queued are written."
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A background Commit that continues in a new launcher run, which made no start-up check: its publish goes through
    // the gate. With the system folder in order the stages run before the first Document is copied and the job
    // completes. With a damaged records section, or a changed audit entry, the job ends as failed, is kept, and copied
    // nothing.
    private static void RunStartChecksResumedJob(string parent)
    {
        foreach (string damage in new[] { "none", "records", "audit" })
        {
            PortableStorage first;
            CommitJobFixture fixture = NewCommitJobFixture(parent, "sc-job-" + damage, out first);
            string backups = Path.Combine(fixture.Shared, "System", "backup"),
                section,
                before;
            using (first)
            {
                first.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
                StartCommitJob(first, fixture);
                section = GateSections(fixture.Shared).Single();
                before = CommitJobManifestHash(fixture);
            }
            using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                restarted.Map(fixture.SystemId, fixture.Shared);
                Assert(
                    !restarted.StartChecksPassed(fixture.SystemId),
                    "The launcher run that continues the job has made no start-up check."
                );
                if (damage == "records")
                    File.WriteAllBytes(
                        section,
                        File.ReadAllBytes(section).Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray()
                    );
                if (damage == "audit")
                {
                    string log = Directory
                        .GetFiles(Path.Combine(fixture.Shared, "System", "Audit Logs"), "audit-*.jsonl")
                        .OrderBy(file => file, StringComparer.Ordinal)
                        .Last();
                    File.WriteAllText(
                        log,
                        File.ReadAllText(log).Replace("synthetic session", "synthetic sessioN"),
                        new UTF8Encoding(false)
                    );
                }
                ShareTouchProbe.Start();
                PortableStorage.CommitJobRunResult run;
                string[] touches;
                try
                {
                    run = restarted.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                if (damage == "none")
                {
                    int backupList = Array.FindIndex(
                            touches,
                            touch => String.Equals(touch, "list " + backups, StringComparison.OrdinalIgnoreCase)
                        ),
                        sectionRead = Array.FindIndex(
                            touches,
                            touch => String.Equals(touch, "read " + section, StringComparison.OrdinalIgnoreCase)
                        ),
                        firstDocument = Array.FindIndex(
                            touches,
                            touch =>
                                touch.IndexOf(
                                    Path.Combine(fixture.Shared, "Organizations"),
                                    StringComparison.OrdinalIgnoreCase
                                ) >= 0
                        );
                    Assert(
                        run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                            && CommitJobSharedZips(fixture).Length == 2
                            && ReadOnlySeesCommit(fixture)
                            && restarted.StartChecksPassed(fixture.SystemId),
                        "A job that continues in a new launcher run passes the start-up checks and completes. "
                            + run.Message
                    );
                    Assert(
                        sectionRead >= 0 && backupList > sectionRead && firstDocument > backupList,
                        "The job's publish reads the records section and lists the backups before it touches the first Document's place in the system folder. "
                            + String.Join("; ", touches)
                    );
                    continue;
                }
                PortableStorage.CommitJobLoadResult kept = restarted.LoadCommitJob(fixture.SystemId);
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                        && kept.Status == PortableStorage.CommitJobLoadStatus.Loaded
                        && kept.Job.Phase == "failed"
                        && kept.Job.LastError.Contains("Your changes are kept in the local copy on this computer.")
                        && (
                            damage != "records"
                            || kept.Job.LastError.Contains("A records section failed its SHA-256 integrity check.")
                        ),
                    "A job that continues in a new launcher run and finds the "
                        + damage
                        + " damaged ends as failed and is kept. "
                        + run.Outcome
                        + " "
                        + run.Message
                );
                Assert(
                    CommitJobSharedZips(fixture).Length == 0
                        && CommitJobManifestHash(fixture) == before
                        && restarted.StartChecksSummary(fixture.SystemId).Contains(";failure=" + damage + ";")
                        && fixture.Filenames.All(name =>
                            restarted.ReadWorkingManifest(fixture.SystemId).Contains(name)
                        ),
                    "The refused job copied no Document, left the records as they were, and its work is in the local copy. "
                        + restarted.StartChecksSummary(fixture.SystemId)
                );
                restarted.DeleteCommitJob(fixture.SystemId);
            }
        }
    }

    // The choke point over the launcher: while the start-up checks have not passed, a request that writes the system
    // folder is answered 409 and writes nothing there; local-copy actions and the exempt actions are answered; and
    // once the complete check has passed the same request is carried out.
    private static void RunStartChecksRoutes(string parent)
    {
        string root = Path.Combine(parent, "sc-routes"),
            mapped = Path.Combine(root, "mapped");
        Directory.CreateDirectory(root);
        var first = new TrackerContext(root);
        try
        {
            // A system folder with no records file yet has nothing to check: the request is carried out although no
            // stage has passed. The first Commit writes the first records, and with them the stages have passed.
            var created = (PortableStorage)TrackerMember(first, "storage");
            string early = RawLauncherRequest(
                first,
                "POST",
                "/api/storage/e2e-system/csv",
                Encoding.UTF8.GetBytes("Email\nfirst@example.test"),
                true,
                true
            );
            Assert(
                early.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && !created.StartChecksPassed("e2e-system")
                    && created.StartChecksAllowWrites("e2e-system"),
                "Before the first records exist a request that writes the system folder is carried out: " + early
            );
            created.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));
            Assert(
                created.StartChecksPassed("e2e-system"),
                "The Commit that writes the first records leaves every stage passed. "
                    + created.StartChecksSummary("e2e-system")
            );
        }
        finally
        {
            first.StopE2E();
        }
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)TrackerMember(context, "storage");
            Func<string, string, byte[], string> send = (method, target, body) =>
                RawLauncherRequest(context, method, "/api/storage/e2e-system/" + target, body, true, true);
            Func<string, byte[]> records = email => Encoding.UTF8.GetBytes(Database(email));
            const string older = "User Evidence/GOV/Sample_Older_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
            var writers = new Dictionary<string, Func<string>>
            {
                { "manifest", () => send("POST", "manifest", records("second@example.test")) },
                { "csv", () => send("POST", "csv", Encoding.UTF8.GetBytes("Email\nsecond@example.test")) },
                {
                    "report-direct",
                    () => send("POST", "report-direct?filename=Synthetic_Report.csv", Encoding.UTF8.GetBytes("a,b"))
                },
                { "restore-active", () => send("POST", "restore-active", Encoding.UTF8.GetBytes("[]")) },
                { "saar-form", () => send("POST", "saar-form", Encoding.UTF8.GetBytes("{}")) },
                { "sync-pipeline, full", () => send("POST", "sync-pipeline?rules=start-checks&full=1", null) },
                { "sync-pipeline, not said", () => send("POST", "sync-pipeline?rules=start-checks", null) },
                { "rework-retention, full", () => send("POST", "rework-retention?rules=start-checks&full=1", null) },
                // Refused by the handler: the file is in an older layout and would be archived at once.
                {
                    "archive",
                    () => send("POST", "archive?path=" + Uri.EscapeDataString(older) + "&operation=op-guarded", null)
                },
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(mapped, older)));
            File.WriteAllBytes(Path.Combine(mapped, older), TaggedPdf("start checks older layout"));
            Assert(
                !storage.StartChecksPassed("e2e-system") && !storage.StartChecksAllowWrites("e2e-system"),
                "The new launcher run has made no start-up check, and the system folder has records to check."
            );
            string before = SystemFolderSnapshot(mapped);
            ShareTouchProbe.Start();
            var answers = new Dictionary<string, string>();
            string[] touches;
            try
            {
                foreach (KeyValuePair<string, Func<string>> writer in writers)
                    answers[writer.Key] = writer.Value();
            }
            finally
            {
                touches = ShareTouchProbe.Stop(mapped);
            }
            foreach (KeyValuePair<string, string> answer in answers)
                Assert(
                    answer.Value.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                        && ResponseBody(answer.Value) == StartChecksPendingText,
                    answer.Key + " is answered 409 while the start-up checks are pending: " + answer.Value
                );
            Assert(
                GateShareWrites(touches).Length == 0 && SystemFolderSnapshot(mapped) == before,
                "The refused requests wrote nothing to the system folder. "
                    + String.Join("; ", GateShareWrites(touches))
            );

            Dictionary<string, object> recovery = Decode(ResponseBody(send("GET", "recovery", null))),
                lastRun = (Dictionary<string, object>)recovery["recoveryRun"];
            Assert(
                Convert.ToInt32(recovery["pendingRetries"], CultureInfo.InvariantCulture) == 0
                    && (string)lastRun["action"] == "archive"
                    && (string)lastRun["stage"] == "refused"
                    && !(bool)lastRun["recoverable"]
                    && !Directory
                        .GetFiles(
                            storage.LocalWorkspacePath("e2e-system"),
                            "error-report-*",
                            SearchOption.AllDirectories
                        )
                        .Any(),
                "A refusal by the handler is no failed operation: nothing to retry and no error report. "
                    + Json.Serialize(recovery)
            );

            // Local-copy actions and the exempt actions are answered while the checks are pending.
            string backup = Path.GetFileName(
                Directory.GetFiles(Path.Combine(mapped, "System", "backup"), "user-tracker-*.json.gz").First()
            );
            var allowed = new Dictionary<string, string>
            {
                {
                    "state-commit",
                    send("POST", "state-commit", Encoding.UTF8.GetBytes(CommitJobBody("local@example.test")))
                },
                { "audit", send("POST", "audit", Encoding.UTF8.GetBytes("A SYNTHETIC ACTION")) },
                {
                    "audit-batch",
                    send("POST", "audit-batch", Encoding.UTF8.GetBytes("[\"ANOTHER SYNTHETIC ACTION\"]"))
                },
                {
                    "error-report",
                    send(
                        "POST",
                        "error-report?filename=error-report-2026-01-02.txt",
                        Encoding.UTF8.GetBytes("R.A.P.T.O.R. Error Entry\r\nDetails: synthetic")
                    )
                },
                { "lease-renew", send("POST", "lease-renew?session=e2e-session", null) },
                {
                    "evidence-pdf",
                    send(
                        "POST",
                        "evidence-pdf?organization=GOV&kind=SAAR&filename=Shaw_Vivian_(GOV)_GEN_SAAR_25SEP2026.pdf.zip",
                        TaggedPdf("start checks route")
                    )
                },
                { "sync-pipeline, daily", send("POST", "sync-pipeline?rules=start-checks&full=0", null) },
                { "rework-retention, daily", send("POST", "rework-retention?rules=start-checks&full=0", null) },
                { "sync-commit", send("POST", "sync-commit?run=" + Guid.NewGuid().ToString("D"), null) },
                { "sync-cache-clear", send("POST", "sync-cache-clear", null) },
                { "recovery-defer", send("POST", "recovery-defer?key=" + new string('a', 64), null) },
                { "restore-drill", send("POST", "restore-drill?logical=system-1&file=" + backup, null) },
                { "manifest (read)", send("GET", "manifest", null) },
            };
            foreach (KeyValuePair<string, string> answer in allowed)
                Assert(
                    answer.Value.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                    answer.Key + " is answered while the start-up checks are pending: " + answer.Value
                );
            Assert(!storage.StartChecksPassed("e2e-system"), "None of those requests made the start-up checks pass.");

            // Commit is let through and runs the checks itself.
            string published = send(
                "POST",
                "workspace-publish",
                Encoding.UTF8.GetBytes(CommitJobBody("local@example.test"))
            );
            Assert(
                published.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && storage.StartChecksPassed("e2e-system")
                    && storage.ReadManifest("e2e-system").Contains("local@example.test"),
                "workspace-publish is let through, runs the pending checks and publishes: " + published
            );
            Func<string> savedCsv = () =>
                Directory
                    .GetFiles(Path.Combine(mapped, "System", "backup"), "user-tracker-*.csv")
                    .Select(file => File.ReadAllText(file))
                    .SingleOrDefault();
            string carried = writers["csv"]();
            Assert(
                carried.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && savedCsv() == "Email\nsecond@example.test",
                "Once the checks have passed the same csv request is carried out: " + carried
            );

            // A remembered failure: the writers are told what was found, Commit is refused, and the complete check
            // (verify, let through) clears it.
            InvokePrivate(storage, "RecordStartCheckFailure", mapped, 2, "Synthetic backup failure.", null);
            before = SystemFolderSnapshot(mapped);
            string failed = send("POST", "csv", Encoding.UTF8.GetBytes("Email\nthird@example.test")),
                refusedCommit = send(
                    "POST",
                    "workspace-publish",
                    Encoding.UTF8.GetBytes(CommitJobBody("third@example.test"))
                );
            Assert(
                failed.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                    && ResponseBody(failed)
                        .StartsWith("A check of the system folder found a problem on ", StringComparison.Ordinal)
                    && ResponseBody(failed)
                        .EndsWith(
                            " UTC: Synthetic backup failure. This change to the system folder was not made. Select"
                                + " Verify Storage to run the complete check again.",
                            StringComparison.Ordinal
                        )
                    && refusedCommit.StartsWith("HTTP/1.1 400", StringComparison.Ordinal)
                    && refusedCommit.Contains(
                        "This Commit run stopped before it copied any records or documents to the system folder:"
                    )
                    && refusedCommit.Contains("Synthetic backup failure.")
                    && SystemFolderSnapshot(mapped) == before,
                "With a failure remembered the csv request is answered 409 with what was found, Commit is refused, and the system folder is as it was: "
                    + failed
                    + " / "
                    + refusedCommit
            );
            string verified = send("GET", "verify?logical=system-1&audit=manual", null);
            failed = send("POST", "csv", Encoding.UTF8.GetBytes("Email\nthird@example.test"));
            Assert(
                verified.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && storage.StartChecksPassed("e2e-system")
                    && failed.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && savedCsv() == "Email\nthird@example.test",
                "verify is let through, passes and removes the failure; the csv request is then carried out: "
                    + ResponseBody(verified)
                    + " / "
                    + failed
            );
        }
        finally
        {
            context.StopE2E();
        }
    }
}
