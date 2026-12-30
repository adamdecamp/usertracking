using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// The background run of the start-up checks (PortableStartChecksRun.cs, PortableStartChecksStages.cs and
// PortableStartChecksAudit.cs): what it reads without a lock, how it ends, what the lease heartbeat says about it, that
// it keeps nobody waiting and that it stops with Full Access. Problems it finds are in
// PortableStartChecksRunFindingsTests.cs, a Commit beside it in PortableStartChecksRunCommitTests.cs, and what changes
// under it in PortableStartChecksRunFolderTests.cs. The tests here start the run themselves; the start that does it is
// in PortableStartQuickTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunStartChecksBackground(string parent)
    {
        RunBackgroundChecksPass(parent);
        RunBackgroundChecksHeartbeat(parent);
        RunBackgroundChecksRenewalRepeated(parent);
        RunBackgroundChecksJoinAndStop(parent);
        RunBackgroundChecksKeepNobodyWaiting(parent);
        RunBackgroundChecksMappingAgain(parent);
        RunBackgroundChecksFindings(parent);
        RunBackgroundChecksCommitCases(parent);
        RunBackgroundChecksChanges(parent);
        RunStartQuick(parent);
    }

    // The files a run read, each with whether it held the system's lock then, and what a test does at each of them.
    private sealed class BackgroundReads : IDisposable
    {
        private readonly MoveFixture fixture;
        private readonly object systemLock;
        private readonly List<string> reads = new List<string>();

        // Called with the file, how often it has been opened, and whether the system's lock is held.
        public Action<string, int, bool> Opening;
        public Action<string, bool> Open;
        public bool AlwaysBackground = true;

        public BackgroundReads(MoveFixture fixture)
        {
            this.fixture = fixture;
            systemLock = InvokePrivate(fixture.Storage, "RootLock", fixture.SystemId);
            PortableStorage.StartChecksFileForTests = Seen;
        }

        private void Seen(string moment, string path)
        {
            bool locked = Monitor.IsEntered(systemLock);
            int count = 0;
            if (!path.StartsWith(fixture.Shared, StringComparison.OrdinalIgnoreCase))
                return;
            if (moment == "opening")
                lock (reads)
                {
                    AlwaysBackground &= Thread.CurrentThread.IsBackground;
                    reads.Add((locked ? "locked " : "free ") + path);
                    count = reads.Count(read => read.EndsWith(" " + path, StringComparison.OrdinalIgnoreCase));
                }
            if (moment == "opening" && Opening != null)
                Opening(path, count, locked);
            if (moment == "open" && Open != null)
                Open(path, locked);
        }

        public string[] All
        {
            get
            {
                lock (reads)
                    return reads.ToArray();
            }
        }

        public int Count(string kind, string path)
        {
            return All.Count(read => String.Equals(read, kind + " " + path, StringComparison.OrdinalIgnoreCase));
        }

        public void Dispose()
        {
            PortableStorage.StartChecksFileForTests = null;
        }
    }

    // A committed system in a new launcher run: every stage is pending. The run's waits are taken out.
    private static MoveFixture NewBackgroundFixture(string parent, string name)
    {
        MoveFixture fixture = NewMoveFixture(parent, name);
        fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
        fixture.Storage.AppendAudit(fixture.SystemId, "A SYNTHETIC ACTION");
        RestartForBackground(fixture, parent);
        return fixture;
    }

    private static void RestartForBackground(MoveFixture fixture, string parent)
    {
        RestartLauncher(fixture, parent);
        fixture.Storage.StartChecksDelay = TimeSpan.Zero;
        fixture.Storage.StartChecksRetryDelay = TimeSpan.Zero;
    }

    private static bool ScheduleChecks(MoveFixture fixture)
    {
        return fixture.Storage.ScheduleStartChecks(fixture.SystemId, "system-1");
    }

    private static object StartChecksField(MoveFixture fixture, string name)
    {
        object run = InvokePrivate(fixture.Storage, "StartChecksRunFor", fixture.Shared);
        return run.GetType().GetField(name).GetValue(run);
    }

    private static void WaitFor(Func<bool> reached, string what)
    {
        DateTime limit = DateTime.UtcNow.AddSeconds(60);
        while (!reached())
        {
            Assert(DateTime.UtcNow < limit, "Waited 60 seconds for " + what + ".");
            Thread.Sleep(10);
        }
    }

    private static void WaitForChecks(MoveFixture fixture)
    {
        WaitFor(() => StartChecksField(fixture, "Active") == null, "the start-up checks to end");
    }

    // Runs work on another thread and fails when it has not ended after 30 seconds: something keeps it waiting.
    private static void DoneInTime(string what, Action work)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception error)
            {
                failure = error;
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        Assert(thread.Join(30000), what + " ends while the start-up checks run.");
        Assert(failure == null, what + " succeeds while the start-up checks run. " + failure);
    }

    private static Dictionary<string, object> ChecksHeartbeat(MoveFixture fixture)
    {
        Dictionary<string, object> answer = Decode(
            fixture.Storage.RenewLeaseJson(fixture.SystemId, fixture.SystemId + "-session")
        );
        Assert((bool)answer["renewed"], "The lease is renewed.");
        return (Dictionary<string, object>)answer["startChecks"];
    }

    private static string ChecksState(MoveFixture fixture)
    {
        return (string)ChecksHeartbeat(fixture)["state"];
    }

    private static string AuditDirectory(MoveFixture fixture)
    {
        return Path.Combine(fixture.Shared, "System", "Audit Logs");
    }

    private static string[] Snapshots(MoveFixture fixture)
    {
        return Directory
            .GetFiles(Path.Combine(fixture.Shared, "System", "backup"), "user-tracker-*.json.gz")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    // Replaces the audit log by a history of several days that this computer has checked and remembers, and starts the
    // launcher again. The last complete check is then the given number of days old.
    private static string[] UseAuditDays(MoveFixture fixture, string parent, int days, double checkedDaysAgo)
    {
        string directory = AuditDirectory(fixture);
        foreach (string file in Directory.GetFiles(directory))
            File.Delete(file);
        File.Delete(AuditCheckpointPath(fixture.Storage, directory));
        WriteTailHistory(directory, days, 3);
        RememberAuditHistory(fixture.Storage, directory);
        AgeAuditCheckpoint(fixture.Storage, directory, checkedDaysAgo);
        RestartForBackground(fixture, parent);
        return AuditHistoryFiles(directory);
    }

    // Changes one letter of a file and keeps its length.
    private static void ChangeLetter(string path, string from, string to)
    {
        string text = File.ReadAllText(path);
        Assert(from.Length == to.Length && text.Contains(from), "The file holds the text to change.");
        File.WriteAllText(
            path,
            text.Substring(0, text.IndexOf(from, StringComparison.Ordinal))
                + to
                + text.Substring(text.IndexOf(from, StringComparison.Ordinal) + from.Length),
            new UTF8Encoding(false)
        );
    }

    // Every stage passes: nothing is read under the system's lock, nothing is written to the system folder and no
    // interrupted transaction is completed there. The count of unfinished starts goes up and back to 0.
    private static void RunBackgroundChecksPass(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-pass");
        try
        {
            string path = StartChecksRecordFile(fixture.Storage, fixture.Shared),
                section = GateSections(fixture.Shared).Single(),
                snapshot = Snapshots(fixture).First(),
                before = SystemFolderSnapshot(fixture.Shared),
                whileRunning = null,
                saved = null,
                told = null;
            long entries = AuditActions(fixture).Length;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file != section)
                        return;
                    whileRunning = fixture.Storage.StartChecksSummary(fixture.SystemId);
                    saved = File.Exists(path) ? "saved" : "none";
                    told = fixture.Storage.StartChecksRefusalText(fixture.SystemId);
                };
                ShareTouchProbe.Start();
                bool started;
                string[] touches;
                try
                {
                    started = ScheduleChecks(fixture);
                    WaitForChecks(fixture);
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                Assert(
                    started
                        && fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == StartChecksState("passed", "passed", "passed", "none") + ";unfinished=0;unreadable=false"
                        && !File.Exists(path),
                    "A background run passes every stage and leaves no record. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
                Assert(
                    reads.AlwaysBackground
                        && reads.Count("free", GateCatalog(fixture.Shared)) == 1
                        && reads.Count("free", section) == 1
                        && reads.Count("free", snapshot) == 1
                        && reads.All.All(read => read.StartsWith("free ", StringComparison.Ordinal)),
                    "The run reads the catalog, the section and the newest backup once, on a background thread, without the system's lock. "
                        + String.Join("; ", reads.All)
                );
                Assert(
                    !touches.Any(touch => touch.StartsWith("recover-transactions ", StringComparison.Ordinal))
                        && GateShareWrites(touches).Length == 0
                        && SystemFolderSnapshot(fixture.Shared) == before,
                    "A run that finds everything in order writes nothing to the system folder. "
                        + String.Join("; ", touches)
                );
            }
            Assert(
                whileRunning.Contains(";unfinished=1;") && saved == "saved",
                "While the run is active the start is counted, and saved, as unfinished. " + whileRunning
            );
            Assert(
                told
                    == "The start-up checks are still running. Try again when the health line shows they are finished.",
                "A request that writes the system folder is told that the checks are running. " + told
            );
            Dictionary<string, object> heartbeat = ChecksHeartbeat(fixture);
            Assert(
                (string)heartbeat["state"] == "passed"
                    && (string)heartbeat["filename"] == Path.GetFileName(snapshot)
                    && (string)heartbeat["backup"] != ""
                    && (string)heartbeat["backupRecoveryWarning"] == ""
                    && Convert.ToInt64(heartbeat["auditEntries"]) == entries
                    && fixture.Storage.StartChecksAllowWrites(fixture.SystemId),
                "The heartbeat names the backup and the number of audit entries checked. " + Json.Serialize(heartbeat)
            );
            Assert(!ScheduleChecks(fixture), "With every stage passed there is nothing to run.");

            // A newer backup that cannot be used is passed over, with the warning of the complete check.
            RestartForBackground(fixture, parent);
            string newer = Path.Combine(
                Path.GetDirectoryName(snapshot),
                "user-tracker-2999-01-01T00-00-00-0000000Z.json.gz"
            );
            File.WriteAllText(newer, "not a backup");
            ScheduleChecks(fixture);
            WaitForChecks(fixture);
            heartbeat = ChecksHeartbeat(fixture);
            string complete = (string)
                Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["backupRecoveryWarning"];
            Assert(
                (string)heartbeat["state"] == "passed"
                    && (string)heartbeat["filename"] == Path.GetFileName(snapshot)
                    && ((string)heartbeat["backupRecoveryWarning"]).StartsWith("1 newer or invalid backup")
                    && (string)heartbeat["backupRecoveryWarning"] == complete,
                "An older usable backup is enough, and the warning is the one the complete check gives. "
                    + Json.Serialize(heartbeat)
            );
            File.Delete(newer);

            // A start whose run never ended is still counted after the launcher was closed.
            for (int start = 1; start <= 3; start++)
            {
                RestartForBackground(fixture, parent);
                fixture.Storage.StartChecksDelay = TimeSpan.FromMinutes(10);
                ScheduleChecks(fixture);
                Assert(
                    fixture.Storage.StartChecksSummary(fixture.SystemId).Contains(";unfinished=" + start + ";"),
                    "Start "
                        + start
                        + " in a row without a finished run is counted. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The shape of startChecks in the lease-renew answer, in each state, and that the answer reads no file.
    private static void RunBackgroundChecksHeartbeat(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-heartbeat");
        try
        {
            string[] names =
            {
                "state",
                "stage",
                "backup",
                "filename",
                "auditEntries",
                "backupRecoveryWarning",
                "failure",
            };
            Dictionary<string, object> none = ChecksHeartbeat(fixture);
            Assert(
                none.Keys.SequenceEqual(names)
                    && Json.Serialize(none)
                        == "{\"state\":\"none\",\"stage\":\"\",\"backup\":\"\",\"filename\":\"\",\"auditEntries\":0,"
                            + "\"backupRecoveryWarning\":\"\",\"failure\":null}",
                "Before any run the state is none. " + Json.Serialize(none)
            );
            Dictionary<string, object> running = null,
                waiting;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase))
                        running = ChecksHeartbeat(fixture);
                };
                fixture.Storage.StartChecksDelay = TimeSpan.FromSeconds(1);
                ScheduleChecks(fixture);
                ShareTouchProbe.Start();
                waiting = ChecksHeartbeat(fixture);
                string[] touches = ShareTouchProbe.Stop(fixture.Shared);
                Assert(
                    touches.Length == 0,
                    "The heartbeat reads nothing in the system folder. " + String.Join("; ", touches)
                );
                WaitForChecks(fixture);
            }
            Assert(
                (string)waiting["state"] == "running" && (string)waiting["stage"] == "",
                "A run that has not read yet is running, with no stage. " + Json.Serialize(waiting)
            );
            Assert(
                (string)running["state"] == "running"
                    && (string)running["stage"] == "backup"
                    && running["failure"] == null,
                "While the backups are read the stage is backup. " + Json.Serialize(running)
            );

            // A failure of the launcher run before: known once the record was read, and nothing is started.
            InvokePrivate(
                fixture.Storage,
                "RecordStartCheckFailure",
                fixture.Shared,
                1,
                "Synthetic audit failure.",
                null
            );
            RestartForBackground(fixture, parent);
            Assert(!ScheduleChecks(fixture), "With a failure remembered no run is started.");
            Dictionary<string, object> failed = ChecksHeartbeat(fixture),
                failure = (Dictionary<string, object>)failed["failure"];
            Assert(
                (string)failed["state"] == "failed"
                    && (string)failed["stage"] == "audit"
                    && failure.Keys.SequenceEqual(new[] { "stage", "message", "atUtc" })
                    && (string)failure["stage"] == "audit"
                    && (string)failure["message"] == "Synthetic audit failure."
                    && ((string)failure["atUtc"]).EndsWith("Z", StringComparison.Ordinal),
                "A failure is in the heartbeat after a restart. " + Json.Serialize(failed)
            );
            Dictionary<string, object> refused = Decode(
                fixture.Storage.RenewLeaseJson(fixture.SystemId, "another-session")
            );
            Assert(
                !(bool)refused["renewed"] && refused.ContainsKey("startChecks") && refused["startChecks"] == null,
                "A renewal that is refused says nothing about the checks. " + Json.Serialize(refused)
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Dictionary<string, object> passed = ChecksHeartbeat(fixture);
            Assert(
                (string)passed["state"] == "passed"
                    && passed["failure"] == null
                    && (string)passed["filename"] == Path.GetFileName(Snapshots(fixture).First()),
                "A complete check that passes clears the failure and names its backup. " + Json.Serialize(passed)
            );

            // A failure found after a complete check began is not cleared by it.
            PortableStorage.AuditShareProbeForTests = probe =>
            {
                PortableStorage.AuditShareProbeForTests = null;
                InvokePrivate(
                    fixture.Storage,
                    "RecordStartCheckFailure",
                    fixture.Shared,
                    0,
                    "Synthetic later failure.",
                    null
                );
            };
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == StartChecksState("failed", "passed", "passed", "records") + ";unfinished=0;unreadable=false"
                    && File.Exists(StartChecksRecordFile(fixture.Storage, fixture.Shared)),
                "A failure found while a complete check was running stays. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                fixture.Storage.StartChecksPassed(fixture.SystemId),
                "The next complete check that passes clears it."
            );
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
            fixture.Storage.Dispose();
        }
    }

    // A renewal sent again under the same operation id, after the checks went on, is answered and not refused as a
    // different answer to the same operation.
    private static void RunBackgroundChecksRenewalRepeated(string parent)
    {
        string root = Path.Combine(parent, "sr-renew");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)TrackerMember(context, "storage");
            storage.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));
            string operation = Guid.NewGuid().ToString("D"),
                first = LeaseRequestWithOperation(context, "lease-renew", operation);
            InvokePrivate(
                storage,
                "RecordStartCheckFailure",
                Path.Combine(root, "mapped"),
                0,
                "Synthetic failure.",
                null
            );
            string second = LeaseRequestWithOperation(context, "lease-renew", operation);
            Assert(
                first.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && second.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && first.Contains("\"renewed\":true")
                    && second.Contains("\"renewed\":true")
                    && first.Contains("\"startChecks\":{\"state\":\"passed\"")
                    && second.Contains("\"startChecks\":{\"state\":\"failed\""),
                "A renewal repeated with the same operation id gives the state of now. " + first + " / " + second
            );
        }
        finally
        {
            context.StopE2E();
        }
    }

    // Two requests join one run. A release of Full Access stops the run at the next file, with nothing remembered but
    // the unfinished start.
    private static void RunBackgroundChecksJoinAndStop(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-stop");
        try
        {
            string section = GateSections(fixture.Shared).Single(),
                session = fixture.SystemId + "-session";
            bool joined = false;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file == section)
                        joined = ScheduleChecks(fixture) && ScheduleChecks(fixture);
                };
                bool started = ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    started
                        && joined
                        && reads.Count("free", section) == 1
                        && fixture.Storage.StartChecksPassed(fixture.SystemId),
                    "Requests made while a run is active join it, and the section is read once. "
                        + String.Join("; ", reads.All)
                );
            }
            RestartForBackground(fixture, parent);
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file == section)
                        fixture.Storage.ReleaseLease(fixture.SystemId, session);
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    reads.All.Last() == "free " + section
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == StartChecksState("pending", "pending", "pending", "none")
                                + ";unfinished=1;unreadable=false",
                    "A run stops at the file it would open next once Full Access is released. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                        + " "
                        + String.Join("; ", reads.All)
                );
                int read = reads.All.Length;
                Assert(!ScheduleChecks(fixture) && reads.All.Length == read, "Without Full Access no run is started.");
            }

            // The launcher closes while a run is active: the run stops the same way.
            RestartForBackground(fixture, parent);
            object closed = StartChecksField(fixture, "Stages");
            using (var reads = new BackgroundReads(fixture))
            {
                PortableStorage closing = fixture.Storage;
                reads.Opening = (file, count, locked) =>
                {
                    if (file == section)
                        closing.Dispose();
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    reads.All.Last() == "free " + section && closed != null,
                    "A run stops at the next file when the launcher closes. " + String.Join("; ", reads.All)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // While the run has a file open, a local save, an audit entry and a replacement of that very file go through at
    // once: the run holds no lock and its open file keeps nobody out.
    private static void RunBackgroundChecksKeepNobodyWaiting(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-open");
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        try
        {
            string section = GateSections(fixture.Shared).Single(),
                snapshot = Snapshots(fixture).First(),
                log = AuditHistoryFiles(AuditDirectory(fixture)).Last();
            AgeAuditCheckpoint(fixture.Storage, AuditDirectory(fixture), 8);
            int retries = 0,
                tried = 0;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Open = (file, locked) =>
                {
                    if (locked || (file != section && file != snapshot && file != log))
                        return;
                    tried++;
                    PortableStorage.NetworkRetryDelayForTests = attempt =>
                    {
                        retries++;
                        return 0;
                    };
                    DoneInTime(
                        "A save in the local copy",
                        () => fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture))
                    );
                    DoneInTime(
                        "An audit entry",
                        () => fixture.Storage.AppendAudit(fixture.SystemId, "AN ACTION DURING THE CHECKS")
                    );
                    if (file != log)
                        DoneInTime(
                            "A replacement of the open file",
                            () => InvokePrivate(null, "AtomicWrite", file, File.ReadAllBytes(file))
                        );
                    PortableStorage.NetworkRetryDelayForTests = delay;
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    tried == 3
                        && retries == 0
                        && fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && reads.Count("free", section) == 1
                        && reads.Count("free", snapshot) == 1
                        && reads.Count("free", log) == 1,
                    "Nothing waited, nothing had to be written twice, and the run passed. Tried: "
                        + tried
                        + ", retries: "
                        + retries
                        + ", "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                        + " "
                        + String.Join("; ", reads.All)
                );
            }
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
            fixture.Storage.Dispose();
        }
    }

    // Mapping the folder again takes the lease lock and then the system's lock. A run that holds the system's lock and
    // reads the fence must not ask for the lease lock, or neither would go on.
    private static void RunBackgroundChecksMappingAgain(string parent)
    {
        MoveFixture fixture = NewBackgroundFixture(parent, "sr-map");
        try
        {
            string bad = Snapshots(fixture).First();
            foreach (string snapshot in Snapshots(fixture).Skip(1))
                File.Delete(snapshot);
            File.WriteAllText(bad, "not a backup");
            object leaseLock = InvokePrivate(fixture.Storage, "LeaseLock", fixture.SystemId);
            Thread mapping = null;
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (!locked || mapping != null || file != bad)
                        return;
                    mapping = new Thread(() => fixture.Storage.Map(fixture.SystemId, fixture.Shared))
                    {
                        IsBackground = true,
                    };
                    mapping.Start();
                    WaitFor(
                        () =>
                        {
                            if (!Monitor.TryEnter(leaseLock))
                                return true;
                            Monitor.Exit(leaseLock);
                            return false;
                        },
                        "the mapping to hold the lease lock"
                    );
                };
                ScheduleChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    mapping != null
                        && mapping.Join(30000)
                        && fixture.Storage.StartChecksPassed(fixture.SystemId)
                        && Snapshots(fixture).Length == 2,
                    "A mapping that holds the lease lock and a run that holds the system's lock both go on. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }
}
