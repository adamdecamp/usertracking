using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

// The fast start (QuickOpen in PortableStartQuick.cs): what it reads and answers, that it changes nothing, and that its
// checks run after it. When it is not taken is in PortableStartQuickCasesTests.cs, and a Commit soon after it in
// PortableStartQuickCommitTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunStartQuick(string parent)
    {
        RunQuickStartReadsNothingElse(parent);
        RunQuickStartAfterCommit(parent);
        RunQuickStartKeepsLocalChanges(parent);
        RunQuickStartAgain(parent);
        RunQuickStartWritesNoTransaction(parent);
        RunQuickStartCases(parent);
        RunQuickStartCommitCases(parent);
    }

    // A committed system that this computer has checked in full, in a new launcher run. The background run that a fast
    // start begins waits 10 minutes, so a test decides when it goes on (BeginChecks).
    private static MoveFixture NewQuickFixture(string parent, string name)
    {
        MoveFixture fixture = NewMoveFixture(parent, name);
        fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
        CheckAndRestart(fixture, parent);
        return fixture;
    }

    // Makes the complete check, which forgets every earlier start, and starts the launcher again.
    private static void CheckAndRestart(MoveFixture fixture, string parent)
    {
        fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
        RestartForQuick(fixture, parent);
    }

    private static void RestartForQuick(MoveFixture fixture, string parent)
    {
        RestartForBackground(fixture, parent);
        fixture.Storage.StartChecksDelay = TimeSpan.FromMinutes(10);
    }

    private static Dictionary<string, object> QuickStart(MoveFixture fixture)
    {
        return Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "quick"));
    }

    private static bool Deferred(Dictionary<string, object> answer)
    {
        bool deferred = (bool)answer["deferred"];
        Assert(
            (bool)answer["recordsRead"] == !deferred
                && ((string)answer["backup"] == "") == deferred
                && ((string)answer["filename"] == "") == deferred,
            "Checks were left for later exactly when the sections were not read and no backup is named."
        );
        return deferred;
    }

    // Lets the waiting background run go on.
    private static void BeginChecks(MoveFixture fixture)
    {
        object active = StartChecksField(fixture, "Active");
        ((ManualResetEventSlim)active.GetType().GetField("Begin").GetValue(active)).Set();
    }

    // Every file this computer keeps for the system with its content and time, without the record of the start-up checks.
    private static string LocalFiles(MoveFixture fixture, string parent)
    {
        string record = StartChecksRecordFile(fixture.Storage, fixture.Shared);
        return String.Join(
            "\n",
            new[]
            {
                Path.Combine(parent, fixture.SystemId),
                fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                Path.GetDirectoryName(Path.GetDirectoryName(record)),
            }
                .SelectMany(folder => Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(file => !String.Equals(file, record, StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file, StringComparer.Ordinal)
                .Select(file =>
                    file + " " + Sha256(File.ReadAllBytes(file)) + " " + File.GetLastWriteTimeUtc(file).Ticks
                )
        );
    }

    private static string QuickSummary(string records, string audit, string backup, int unfinished)
    {
        return StartChecksState(records, audit, backup, "none")
            + ";unfinished="
            + unfinished.ToString(CultureInfo.InvariantCulture)
            + ";needed=false";
    }

    // The records sections, the backups and every audit file but the newest are held open so that nobody can read them:
    // the fast start does not notice. It checks the entry another computer added, answers what the complete check
    // answered, and changes no file. Its checks then run and pass.
    private static void RunQuickStartReadsNothingElse(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-reads");
        try
        {
            string[] days = UseAuditDays(fixture, parent, 4, 1);
            Dictionary<string, object> complete = Decode(
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup")
            );
            Assert(!Deferred(complete), "The complete check says that nothing was left for later.");
            RestartForQuick(fixture, parent);
            WriteAuditElsewhere(AuditDirectory(fixture), "AN ACTION ON ANOTHER COMPUTER");
            string local = LocalFiles(fixture, parent),
                system = SystemFolderSnapshot(fixture.Shared);
            var probes = new List<string>();
            string[] touches;
            Dictionary<string, object> answer;
            var held = new List<FileStream>();
            try
            {
                foreach (
                    string file in GateSections(fixture.Shared)
                        .Concat(Snapshots(fixture))
                        .Concat(days.Take(days.Length - 1))
                )
                    held.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None));
                PortableStorage.AuditShareProbeForTests = probe => probes.Add(probe);
                ShareTouchProbe.Start();
                try
                {
                    answer = QuickStart(fixture);
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                    PortableStorage.AuditShareProbeForTests = null;
                }
            }
            finally
            {
                held.ForEach(stream => stream.Dispose());
            }
            Assert(
                held.Count >= 5 && Deferred(answer),
                "The start is a fast one while the sections, the backups and the older audit files cannot be read."
            );
            Assert(
                probes.Count == 2
                    && probes[0].StartsWith("list:", StringComparison.Ordinal)
                    && probes[1] == "stat:" + Path.GetFileName(days.Last()),
                "The audit folder is listed once and only the newest file is looked at. " + String.Join("; ", probes)
            );
            Assert(
                GateShareWrites(touches).Length == 0
                    && !touches.Any(touch => touch.StartsWith("recover-transactions ", StringComparison.Ordinal))
                    && SystemFolderSnapshot(fixture.Shared) == system,
                "A fast start writes nothing to the system folder. " + String.Join("; ", touches)
            );
            Assert(LocalFiles(fixture, parent) == local, "A fast start changes no file on this computer.");
            Assert(
                (bool)answer["healthy"]
                    && (bool)answer["auditHealthy"]
                    && Convert.ToInt64(answer["auditEntries"]) == Convert.ToInt64(complete["auditEntries"]) + 1
                    && (string)answer["auditVerification"] == "new-lines"
                    && !(bool)answer["workspaceResumed"]
                    && Json.Serialize(answer["manifest"]) == Json.Serialize(complete["manifest"])
                    && complete
                        .Keys.Where(key =>
                            !new[]
                            {
                                "backup",
                                "filename",
                                "auditEntries",
                                "auditHeadHash",
                                "auditVerification",
                                "stageMilliseconds",
                                "lastLogon",
                                "deferred",
                                "recordsRead",
                                "manifest",
                            }.Contains(key)
                        )
                        .All(key => Json.Serialize(answer[key]) == Json.Serialize(complete[key]))
                    && answer.Keys.OrderBy(key => key).SequenceEqual(complete.Keys.OrderBy(key => key)),
                "A fast start answers the fields of the complete check, with the added entry counted. "
                    + Json.Serialize(answer)
            );
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId) == QuickSummary("pending", "pending", "pending", 1)
                    && ChecksState(fixture) == "running"
                    && !fixture.Storage.StartChecksAllowWrites(fixture.SystemId),
                "Its checks are running and the system folder is not written before they pass. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            BeginChecks(fixture);
            WaitForChecks(fixture);
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId) == QuickSummary("passed", "passed", "passed", 0)
                    && (string)ChecksHeartbeat(fixture)["filename"] == (string)complete["filename"]
                    && SavedHistoryDue(fixture.Storage, AuditDirectory(fixture)) == "",
                "The background run makes the checks that were left. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The start after a Commit made on this computer is a fast one: Commit leaves the same records in the saved read,
    // the base and the local copy.
    private static void RunQuickStartAfterCommit(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-commit");
        try
        {
            AddWaitingDocument(fixture, "Before");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            Publish(fixture);
            RestartForQuick(fixture, parent);
            Dictionary<string, object> answer = QuickStart(fixture);
            Assert(
                Deferred(answer)
                    && Json.Serialize(answer["manifest"]).Contains((string)fixture.Artifacts[0]["filename"]),
                "The start after this computer's own Commit is a fast one, with the committed records."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Changes that wait in the local copy are answered as they are, and stay as they are.
    private static void RunQuickStartKeepsLocalChanges(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-dirty");
        try
        {
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            fixture.Revision = 41;
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            RestartForQuick(fixture, parent);
            string local = LocalFiles(fixture, parent);
            Dictionary<string, object> answer = QuickStart(fixture);
            Assert(
                Deferred(answer)
                    && (bool)answer["workspaceResumed"]
                    && !(bool)answer["workspaceRebased"]
                    && (string)answer["auditVerification"] == "verified-checkpoint"
                    && Json.Serialize(answer["manifest"]).Contains("\"R41\"")
                    && LocalFiles(fixture, parent) == local,
                "A fast start continues the unsaved changes of the local copy and changes no file of it."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A second fast start in one launcher run runs the checks again. One made while they run joins them and is not
    // counted as another unfinished start.
    private static void RunQuickStartAgain(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-again");
        try
        {
            Assert(Deferred(QuickStart(fixture)), "The first start is a fast one.");
            object active = StartChecksField(fixture, "Active");
            Assert(
                Deferred(QuickStart(fixture))
                    && Object.ReferenceEquals(StartChecksField(fixture, "Active"), active)
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == QuickSummary("pending", "pending", "pending", 1),
                "A start while the checks run joins them. " + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            BeginChecks(fixture);
            WaitForChecks(fixture);
            Assert(
                fixture.Storage.StartChecksAllowWrites(fixture.SystemId),
                "The checks passed. " + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            string section = GateSections(fixture.Shared).Single();
            using (var reads = new BackgroundReads(fixture))
            {
                Assert(
                    Deferred(QuickStart(fixture))
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == QuickSummary("pending", "pending", "pending", 1)
                        && !fixture.Storage.StartChecksAllowWrites(fixture.SystemId),
                    "The next start in the same launcher run makes every check pending again. "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
                BeginChecks(fixture);
                WaitForChecks(fixture);
                Assert(
                    reads.Count("free", section) == 1
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == QuickSummary("passed", "passed", "passed", 0),
                    "The checks are made again. " + String.Join("; ", reads.All)
                );
            }
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A Full Rescan and a listing of the whole system folder read it while the checks are pending, but do not complete
    // an interrupted storage transaction there. Once the checks have passed they do.
    private static void RunQuickStartWritesNoTransaction(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-scan");
        try
        {
            Assert(Deferred(QuickStart(fixture)), "The start is a fast one.");
            string organization = Path.Combine(fixture.Shared, "Organizations", "GOV"),
                source = Path.Combine(organization, "synthetic-source.pdf"),
                destination = Path.Combine(organization, "synthetic-destination.pdf");
            Directory.CreateDirectory(organization);
            File.WriteAllBytes(source, PdfBytes());
            string journal = (string)InvokePrivate(
                fixture.Storage,
                "BeginTransaction",
                fixture.Shared,
                "rename",
                source,
                destination,
                Sha256(File.ReadAllBytes(source)),
                ""
            );
            string before = SystemFolderSnapshot(fixture.Shared);
            ShareTouchProbe.Start();
            string scanned,
                listed;
            string[] touches;
            try
            {
                scanned = fixture.Storage.ScanWithJournal(fixture.SystemId, "quick-rules", true, null, false);
                listed = fixture.Storage.ListEvidenceLocations(fixture.SystemId, null, true);
            }
            finally
            {
                touches = ShareTouchProbe.Stop(fixture.Shared);
            }
            Assert(
                scanned.Contains("synthetic-source.pdf")
                    && listed.Contains("\"items\"")
                    && File.Exists(journal)
                    && SystemFolderSnapshot(fixture.Shared) == before
                    && GateShareWrites(touches).Length == 0
                    && !touches.Any(touch => touch.StartsWith("recover-transactions ", StringComparison.Ordinal)),
                "A full scan and listing read the system folder and write nothing before the checks passed. "
                    + String.Join("; ", touches)
            );
            BeginChecks(fixture);
            WaitForChecks(fixture);
            Assert(
                File.Exists(journal) && fixture.Storage.StartChecksAllowWrites(fixture.SystemId),
                "The background run passed and left the interrupted transaction. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            fixture.Storage.ScanWithJournal(fixture.SystemId, "quick-rules", true, null, false);
            Assert(!File.Exists(journal), "After the checks passed the scan completes the interrupted transaction.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }
}
