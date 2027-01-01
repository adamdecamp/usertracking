using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// Editing while a background Commit writes its late copies, over the launcher's routes
// (PortableCommitEarlyEditing.cs). Restarts, take-overs and job files are in PortableCommitEarlyEditingCasesTests.cs. All
// names are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunCommitEarlyEditing(string parent)
    {
        RunEarlyEditingPolicy();
        RunEarlyEditingRoutes(parent);
        RunEarlyEditingQueued(parent);
        foreach (string leaving in new[] { "release", "downgrade", "exit" })
            RunEarlyEditingLeaves(parent, leaving);
        foreach (string blocked in new[] { "switch", "logoff", "read-only" })
            RunEarlyEditingNotReleased(parent, blocked);
        RunEarlyEditingOtherSystemLeft(parent);
        foreach (string when in new[] { "before", "during", "switch-off" })
            RunEarlyEditingWindowClosed(parent, when);
        RunEarlyEditingEndsBetweenReads(parent);
        foreach (bool on in new[] { true, false })
            RunEarlyEditingLogOffWaits(parent, on);
        RunEarlyEditingBackupFailed(parent);
        RunEarlyEditingCases(parent);
    }

    // A launcher with committed records, whose next background Commit stops before one of its late copies.
    private sealed class EarlyEditing : IDisposable
    {
        internal readonly TrackerContext Context;
        internal readonly PortableStorage Storage;
        internal readonly string Shared;
        internal string JobId;

        // Called before each late copy.
        internal Action<string> Copying = copy => { };
        private readonly ManualResetEvent reached = new ManualResetEvent(false);
        private readonly ManualResetEvent go = new ManualResetEvent(false);

        internal EarlyEditing(string parent, string name, string copy)
        {
            string root = Path.Combine(parent, name);
            Shared = Path.Combine(root, "mapped");
            Directory.CreateDirectory(root);
            Context = new TrackerContext(root);
            Storage = (PortableStorage)TrackerMember(Context, "storage");
            // No test may end the process.
            typeof(TrackerContext)
                .GetField("exitStarted", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(Context, 1);
            Storage.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));
            PortableStorage.BeforeLateCopyForTests = next =>
            {
                Copying(next);
                if (next != copy)
                    return;
                reached.Set();
                go.WaitOne(60000);
            };
        }

        internal CommitJobRunner Runner
        {
            get { return (CommitJobRunner)TrackerMember(Context, "CommitJobs"); }
        }

        internal string Send(string method, string target, string body = null, string session = "e2e-session")
        {
            return RawLauncherRequest(
                Context,
                method,
                "/api/storage/e2e-system/" + target,
                body == null ? null : Encoding.UTF8.GetBytes(body),
                true,
                true,
                null,
                session
            );
        }

        internal Dictionary<string, object> Status(string session = "e2e-session")
        {
            return (Dictionary<string, object>)
                Json.DeserializeObject(ResponseBody(Send("GET", "commit-status", null, session)));
        }

        internal void Start(string email, bool keep = true)
        {
            string answer = Send(
                "POST",
                "commit-start?session=e2e-session" + (keep ? "&keep=1" : ""),
                CommitJobBody(email)
            );
            Assert(answer.StartsWith("HTTP/1.1 202"), "The Commit starts. " + answer);
            JobId = (string)((Dictionary<string, object>)Json.DeserializeObject(ResponseBody(answer)))["jobId"];
        }

        internal void WaitForCopy()
        {
            Assert(reached.WaitOne(60000), "The Commit reaches its late copies.");
        }

        internal Dictionary<string, object> Finish()
        {
            go.Set();
            return WaitForCommitJob(() => Send("GET", "commit-status"), "completed");
        }

        internal void Go()
        {
            go.Set();
        }

        internal byte[] Fence()
        {
            return File.ReadAllBytes(Path.Combine(Shared, "System", "exclusive-editor-fence.json"));
        }

        internal string[] Backups()
        {
            return Directory
                .GetFiles(Path.Combine(Shared, "System", "backup"), "user-tracker-*.json.gz")
                .OrderBy(path => path)
                .ToArray();
        }

        internal string NewestBackup()
        {
            return Json.Serialize(LateBackupDatabase(Storage, Backups().Last()));
        }

        // Whether another computer can open the lock file now.
        internal bool LockFree()
        {
            try
            {
                string path = Path.Combine(Shared, "tracker-exclusive-session.lock");
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            PortableStorage.BeforeLateCopyForTests = null;
            PortableStorage.AfterCommitJobAuditForTests = null;
            PortableStorage.EditDuringCopiesForTests = null;
            go.Set();
            Context.StopE2E();
        }
    }

    private static void AssertRefused(string answer, string text, string what)
    {
        Assert(answer.StartsWith("HTTP/1.1 409") && ResponseBody(answer) == text, what + ": " + answer);
    }

    private static void AssertDone(string answer, string what)
    {
        Assert(answer.StartsWith("HTTP/1.1 200"), what + ": " + answer);
    }

    private static readonly string[] EarlyEditingPasses =
    {
        "POST state-commit",
        "POST evidence",
        "POST evidence-pdf",
        "POST organizations",
        "POST report",
        "POST saar-copy",
        "POST new-saar-open",
        "POST new-saar-handle",
        "POST new-saar-restore",
        "POST new-saar-move",
        "POST share-move-review",
        "POST sync-job",
        "DELETE sync-job",
        "POST last-results",
        "DELETE last-results",
        "POST renamer-queue",
        "DELETE renamer-queue",
        "POST workspace-status",
        "POST lease-renew",
        "POST lease-release",
        "POST audit",
        "POST audit-batch",
        "POST error-report",
        "POST file-location",
        "GET manifest",
        "GET local-manifest",
        "GET workspace-progress",
        "GET workspace-recovery",
        "GET sync-job",
        "GET last-results",
        "GET operation-status",
        "GET recovery",
        "GET share-move-review",
        "GET commit-status",
        "GET renamer-queue",
        "GET file",
        "GET evidence-exists",
        "GET evidence-status",
        "GET evidence-pdf-status",
        "GET organizations",
        "GET outlook-sender",
        "GET outlook-held",
        "GET saar-form",
        "GET saar-file",
        "GET new-saar-list",
        "GET new-saar-file",
        "GET audit-view",
        "GET operators",
        "GET last-logon",
        "GET pending-publication",
    };
    private static readonly string[] EarlyEditingWaits =
    {
        "POST commit-start",
        "POST workspace-publish",
        "POST workspace-open",
        "POST manifest",
        "POST csv",
        "POST sync-commit",
        "POST sync-pipeline",
        "POST rework-retention",
        "POST sync-cache-clear",
        "POST archive",
        "POST rework",
        "POST compress",
        "POST organize",
        "POST organize-batch",
        "POST normalize-date",
        "POST normalize-batch",
        "POST relabel-user-evidence",
        "POST evidence-batch",
        "POST unarchive",
        "POST unarchive-select-folder",
        "POST unarchive-select-files",
        "POST restore-active",
        "POST restore",
        "POST restore-drill",
        "POST catalog-restore-previous",
        "POST recovery-defer",
        "POST workspace-recovery-export",
        "POST workspace-recovery-reset",
        "POST report-direct",
        "POST saar-form",
        "POST outlook-draft",
        "POST outlook-folder",
        "POST outlook-intake",
        "POST outlook-sender",
        "POST outlook-held",
        "POST lease-acquire",
        "POST select",
        "POST select-readonly",
        "POST select-confirm",
        "GET scan",
        "GET locations",
        "GET verify",
        "GET catalog-recovery",
        "GET backups",
    };

    // Every route of Program.cs is in one of the two lists, and a route nobody listed waits.
    private static void RunEarlyEditingPolicy()
    {
        foreach (string route in EarlyEditingPasses)
            Assert(
                LauncherPolicy.CommitCopiesRefusal(route.Split(' ')[1], route.Split(' ')[0], false) == null,
                route + " works while the copies are written."
            );
        foreach (string route in EarlyEditingWaits)
            Assert(
                LauncherPolicy.CommitCopiesRefusal(route.Split(' ')[1], route.Split(' ')[0], false)
                    == LauncherPolicy.CommitCopiesInProgressMessage,
                route + " waits for the copies."
            );
        Assert(
            LauncherPolicy.CommitCopiesRefusal("error-report", "POST", true) != null
                && LauncherPolicy.CommitCopiesRefusal("some-new-route", "POST", false) != null
                && LauncherPolicy.CommitCopiesRefusal("evidence", "DELETE", false) != null
                && LauncherPolicy.CommitCopiesRefusal(null, null, false) != null,
            "A direct error report and every route that is not listed wait."
        );
        Assert(
            LauncherPolicy.CommitCopiesInProgressMessage.StartsWith("Commit in progress", StringComparison.Ordinal),
            "The page knows the answer by its first words."
        );
    }

    // The release, what may be saved, what waits, and that the running Commit and its copies hold nothing of it.
    private static void RunEarlyEditingRoutes(string parent)
    {
        using (var page = new EarlyEditing(parent, "early-routes", "heads"))
        {
            byte[] fence = page.Fence();
            string early = null;
            Dictionary<string, object> earlyStatus = null;
            bool heldEarly = true;
            PortableStorage.AfterCommitJobAuditForTests = id =>
            {
                early = page.Send("POST", "state-commit", CommitJobBody("early@example.test"));
                earlyStatus = page.Status();
                heldEarly = page.Storage.HoldsLease("e2e-system", "e2e-session");
            };
            page.Start("second@example.test");
            page.WaitForCopy();
            AssertRefused(early, LauncherPolicy.CommitInProgressMessage, "A save before the release");
            Assert(
                !heldEarly && !earlyStatus.ContainsKey("editing"),
                "After the COMMIT line and before the copies the system is still view-only."
            );
            Dictionary<string, object> shown = page.Status();
            Assert(
                Equals(shown["editing"], true)
                    && Equals(shown["active"], true)
                    && Equals(shown["phase"], "marker-clear-pending")
                    && ((string)shown["finalManifestSha256"]).Length == 64
                    && ((Dictionary<string, object>)shown["summary"]).ContainsKey("saved")
                    && page.Runner.StatusText()
                        .EndsWith("in the system folder. R.A.P.T.O.R. is writing the backup and other copies."),
                "The status lets the page edit, with the counts of the Commit. " + Json.Serialize(shown)
            );
            Assert(
                page.Storage.HoldsLease("e2e-system", "e2e-session") && page.Fence().SequenceEqual(fence),
                "The page has Full Access again, and the record in the system folder is as it was."
            );
            Assert(
                !page.Status("another-session").ContainsKey("editing") && !page.Status(null).ContainsKey("editing"),
                "Another page is not let edit."
            );
            foreach (string session in new[] { "another-session", null })
                AssertRefused(
                    page.Send("POST", "state-commit", CommitJobBody("other@example.test"), session),
                    LauncherPolicy.CommitInProgressMessage,
                    "A save of another page"
                );

            EarlyEditingSaves(page);
            EarlyEditingRefusals(page);

            Dictionary<string, object> done = page.Finish();
            string catalog = Sha256(
                File.ReadAllBytes(Path.Combine(page.Shared, "System", "information-system-user-tracker.json"))
            );
            Assert(
                !done.ContainsKey("editing")
                    && Equals(done["finalManifestSha256"], catalog)
                    && page.Storage.ReadManifest("e2e-system").Contains("second@example.test")
                    && !page.Storage.ReadManifest("e2e-system").Contains("third@example.test"),
                "The Commit ends with its own records. " + Json.Serialize(done)
            );
            string csv = File.ReadAllText(
                Directory.GetFiles(Path.Combine(page.Shared, "System", "backup"), "user-tracker-*.csv").Single()
            );
            Assert(
                page.NewestBackup().Contains("second@example.test")
                    && !page.NewestBackup().Contains("third@example.test")
                    && csv == "Email\nsecond@example.test"
                    && File.ReadAllText(Path.Combine(page.Shared, "System", "Database Catalogs", "catalog-heads.json"))
                        .Contains(catalog)
                    && !Directory
                        .GetFiles(page.Shared, "*", SearchOption.AllDirectories)
                        .Any(path =>
                            path.Contains("Early_Editing")
                            || path.Contains("early-report")
                            || path.Contains("req-early")
                        ),
                "The backup, the CSV and the heads are of the Commit, and no file saved meanwhile went with it."
            );
            Assert(
                page.Storage.HoldsLease("e2e-system", "e2e-session")
                    && page.Storage.OwnsLease("e2e-system", "e2e-session")
                    && page.Fence().SequenceEqual(fence)
                    && page.Storage.LocalWorkspaceInfo("e2e-system").Contains("\"dirty\":true"),
                "The page keeps Full Access, and its edits wait for the next Commit."
            );

            // The next Commit takes them, and then what was refused works.
            PortableStorage.BeforeLateCopyForTests = null;
            page.Start("third@example.test");
            WaitForCommitJob(() => page.Send("GET", "commit-status"), "completed");
            Assert(
                page.Storage.ReadManifest("e2e-system").Contains("third@example.test")
                    && page.NewestBackup().Contains("third@example.test")
                    && Directory
                        .GetFiles(page.Shared, "*", SearchOption.AllDirectories)
                        .Any(path => path.Contains("early-report"))
                    && Directory
                        .GetFiles(page.Shared, "*.zip", SearchOption.AllDirectories)
                        .Any(path => path.Contains("Early_Editing"))
                    && page.Storage.ReadAuditLogs("e2e-system").Contains("EARLY EDIT LINE"),
                "The next Commit publishes what was saved during the copies."
            );
            AssertCommitAuditChain(page.Storage, "e2e-system", "after editing during the copies");
            AssertDone(page.Send("GET", "catalog-recovery"), "The reader of the heads works again");
            AssertDone(page.Send("POST", "sync-cache-clear"), "So does a repair");
        }
    }

    // One save of each kind, without one write to the system folder but for the audit line of its own route.
    private static void EarlyEditingSaves(EarlyEditing page)
    {
        const string document = "Early_Editing_(GOV)_GEN_SAAR_25SEP2026.pdf.zip";
        byte[] zip = TimestampedEvidenceZip(
            document.Substring(0, document.Length - 4),
            Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"),
            25
        );
        string[] touched;
        ShareTouchProbe.Start();
        try
        {
            AssertDone(page.Send("POST", "state-commit", CommitJobBody("third@example.test")), "An edit");
            AssertDone(
                RawLauncherRequest(
                    page.Context,
                    "POST",
                    "/api/storage/e2e-system/evidence?organization=GOV&kind=SAAR&filename=" + document,
                    zip,
                    true,
                    true
                ),
                "A document"
            );
            AssertDone(page.Send("POST", "organizations?name=GOV"), "An organization folder");
            AssertDone(
                page.Send("POST", "report?filename=early-report.pdf", "%PDF-1.4\nreport\n%%EOF\n"),
                "A queued report"
            );
            byte[] copy = TaggedPdf("early request copy");
            AssertDone(
                RawLauncherRequest(
                    page.Context,
                    "POST",
                    "/api/storage/e2e-system/saar-copy?request=req-early&after=0&sha256=" + Sha256(copy),
                    copy,
                    true,
                    true
                ),
                "A SAAR copy"
            );
            AssertDone(page.Send("DELETE", "last-results?kind=sync"), "A result that is cleared");
            AssertDone(page.Send("DELETE", "sync-job"), "A Sync checkpoint that is cleared");
            AssertDone(
                page.Send("POST", "error-report?filename=error-report-2026-12-31.txt", "Synthetic entry"),
                "An error report"
            );
            AssertDone(
                page.Send("POST", "audit-batch", "{\"atCommit\":[\"EARLY EDIT LINE\"],\"atUtc\":\"\"}"),
                "An audit line that waits for Commit"
            );
            AssertDone(
                page.Send("POST", "workspace-status", "{\"stateHash\":\"" + new string('a', 64) + "\"}"),
                "The check for changes"
            );
            string renewed = page.Send("POST", "lease-renew?session=e2e-session");
            Assert(renewed.Contains("\"renewed\":true"), "The heartbeat of the page. " + renewed);
            AssertDone(RawLauncherRequest(page.Context, "GET", "/api/mappings", null, true, true), "The mappings");
        }
        finally
        {
            touched = ShareTouchProbe.Stop(page.Shared);
        }
        Assert(
            !touched.Any(item => item.StartsWith("write ") || item.Contains("-delete ")),
            "No save touches the system folder. " + String.Join("\n", touched)
        );
        AssertDone(page.Send("POST", "audit", "{\"action\":\"EARLY AUDIT\"}"), "An audit entry");
    }

    // Everything else, sent as the page sends it. None of them may begin.
    private static void EarlyEditingRefusals(EarlyEditing page)
    {
        foreach (string route in EarlyEditingWaits)
            AssertRefused(
                page.Send(route.Split(' ')[0], route.Split(' ')[1] + "?session=e2e-session", null),
                LauncherPolicy.CommitCopiesInProgressMessage,
                route
            );
        AssertRefused(
            page.Send("POST", "error-report?filename=error-report-2026-12-31.txt&direct=1", "x"),
            LauncherPolicy.CommitCopiesInProgressMessage,
            "A direct error report"
        );
        AssertRefused(
            page.Send("POST", "commit-start?session=e2e-session&keep=1", CommitJobBody("third@example.test")),
            LauncherPolicy.CommitCopiesInProgressMessage,
            "A second Commit"
        );
        AssertRefused(
            RawLauncherRequest(page.Context, "POST", "/api/session-downgrade", null, true, true),
            LauncherPolicy.CommitCopiesInProgressMessage,
            "Switching to Read-Only"
        );
        AssertRefused(
            RawLauncherRequest(page.Context, "POST", "/api/storage/other-system/select", null, true, true),
            LauncherPolicy.CommitCopiesInProgressMessage,
            "Choosing a folder for another system"
        );
        Assert(
            page.Storage.HoldsLease("e2e-system", "e2e-session"),
            "A refused request leaves the page its Full Access."
        );
    }

    // A request that passed the first check before the Commit began, and has its turn only now. It is asked again once it
    // has its turn, where nothing has been noted for the Recovery Center yet.
    private static void RunEarlyEditingQueued(string parent)
    {
        using (var page = new EarlyEditing(parent, "early-queued", "heads"))
        {
            var early = new List<string>();
            PortableStorage.AfterCommitJobAuditForTests = id =>
                early.Add(EarlyTurn(page, "workspace-publish", "POST", "e2e-session"));
            page.Start("second@example.test");
            page.WaitForCopy();
            Assert(
                early.SequenceEqual(new[] { "" }),
                "Before the release the check adds nothing; the page has no Full Access then."
            );
            foreach (
                string action in new[] { "workspace-publish", "archive", "sync-commit", "restore", "commit-start" }
            )
            {
                string answer = EarlyTurn(page, action, "POST", "e2e-session");
                AssertRefused(answer, LauncherPolicy.CommitCopiesInProgressMessage, action + ", waited");
            }
            Assert(
                EarlyTurn(page, "state-commit", "POST", "e2e-session") == ""
                    && EarlyTurn(page, "evidence", "POST", "e2e-session") == "",
                "A save goes on."
            );
            page.Finish();
            Assert(
                EarlyTurn(page, "workspace-publish", "POST", "e2e-session") == "",
                "After the Commit everything goes on."
            );
        }
    }

    // What the check after the wait for a turn answers, or "" when it lets the request go on.
    private static string EarlyTurn(EarlyEditing page, string action, string method, string session)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using (var client = new System.Net.Sockets.TcpClient())
            {
                client.Connect((System.Net.IPEndPoint)listener.LocalEndpoint);
                using (System.Net.Sockets.TcpClient server = listener.AcceptTcpClient())
                {
                    bool answered = (
                        (System.Threading.Tasks.Task<bool>)TrackerMember(
                            page.Context,
                            "RefuseForStartChecks",
                            server.GetStream(),
                            "e2e-system",
                            action,
                            method,
                            "/api/storage/e2e-system/" + action,
                            session
                        )
                    ).Result;
                    server.Close();
                    using (var reader = new StreamReader(client.GetStream()))
                    {
                        string text = reader.ReadToEnd();
                        Assert(answered == (text != ""), "It says whether it answered.");
                        return text;
                    }
                }
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    // The page goes during the copies. Full Access stays with the Commit until it has ended, and then nobody has it.
    private static void RunEarlyEditingLeaves(string parent, string leaving)
    {
        using (var page = new EarlyEditing(parent, "early-" + leaving, "backup"))
        {
            page.Start("second@example.test");
            page.WaitForCopy();
            AssertDone(page.Send("POST", "state-commit", CommitJobBody("third@example.test")), "An edit");
            if (leaving == "exit")
            {
                var exit = new Thread(() => TrackerMember(page.Context, "StopCommitJobForExit"));
                exit.Start();
                Thread.Sleep(200);
                page.Go();
                Assert(exit.Join(60000), "The Commit stops before its next copy.");
                string late = page.Send("POST", "workspace-publish", CommitJobBody("late@example.test"));
                Assert(late.StartsWith("HTTP/1.1 403"), "The page cannot write the system folder any more. " + late);
                PortableStorage.CommitJob kept = page.Storage.LoadCommitJob("e2e-system").Job;
                Assert(
                    kept.Phase == "paused" && kept.LateCopies.Backup && page.LockFree(),
                    "The Commit is kept for the next start, and the lock file is closed."
                );
                return;
            }
            if (leaving == "release")
                AssertDone(page.Send("POST", "lease-release?session=e2e-session"), "The window closes");
            else
                Assert(
                    (
                        (System.Threading.Tasks.Task<bool>)TrackerMember(
                            page.Context,
                            "DowngradeSessionAndReleaseLeases"
                        )
                    ).Result,
                    "A queued switch to Read-Only ends."
                );
            Assert(
                page.Storage.HoldsLease("e2e-system", page.JobId)
                    && !page.Storage.HoldsLease("e2e-system", "e2e-session")
                    && !page.LockFree(),
                leaving + ": the Commit has the lease alone, and the lock file stays open."
            );
            if (leaving == "release")
            {
                AssertRefused(
                    page.Send("POST", "state-commit", CommitJobBody("gone@example.test")),
                    LauncherPolicy.CommitInProgressMessage,
                    "A save after that"
                );
                Assert(!page.Status().ContainsKey("editing"), "The page may not edit any more.");
            }
            page.Go();
            WaitUntil(() => !page.Runner.Active, 60, "the Commit ends");
            Assert(
                page.NewestBackup().Contains("second@example.test")
                    && page.Storage.ReadWorkingManifest("e2e-system").Contains("third@example.test")
                    && page.LockFree(),
                leaving + ": the copies are made, the edit is kept, and Full Access is free."
            );
        }
    }

    // The window is reloaded before or during the copies. The browser sends only that it closes, not the release of Full
    // Access. Once the Commit has ended, the page opened meanwhile gets Full Access at its first try. With the switch off
    // the closed page is given it back, as in 1.9.29.
    private static void RunEarlyEditingWindowClosed(string parent, string when)
    {
        using (var page = new EarlyEditing(parent, "early-closed-" + when, "backup"))
        {
            Action<string> reload = session =>
            {
                foreach (string path in new[] { "/api/browser-closing", "/api/activity" })
                    AssertDone(
                        RawLauncherRequest(page.Context, "POST", path, new byte[0], true, true, null, session),
                        path
                    );
            };
            PortableStorage.EditDuringCopiesForTests = when != "switch-off";
            if (when == "before")
                PortableStorage.AfterCommitJobAuditForTests = id => reload("e2e-session");
            page.Start("second@example.test");
            page.WaitForCopy();
            reload("another-session");
            Assert(
                page.Runner.EditingAllowed("e2e-system", "e2e-session") == (when == "during"),
                when + ": only the release lets the page edit, and no other window ends that."
            );
            if (when == "during")
                AssertDone(page.Send("POST", "state-commit", CommitJobBody("third@example.test")), "An edit");
            if (when != "before")
                reload("e2e-session");
            Assert(!page.LockFree(), when + ": the Commit keeps the lock file.");
            page.Go();
            WaitUntil(() => !page.Runner.Active, 60, "the Commit ends");
            if (when == "switch-off")
            {
                Assert(page.Storage.HoldsLease("e2e-system", "e2e-session"), "With the switch off it is as before.");
                return;
            }
            Assert(page.LockFree(), when + ": Full Access is free at the end.");
            string taken = page.Send("POST", "lease-acquire?session=next-session", null, "next-session");
            Assert(
                taken.Contains("\"acquired\":true") && page.Storage.HoldsLease("e2e-system", "next-session"),
                when + ": the new page gets it at once. " + taken
            );
            if (when == "during")
                Assert(
                    page.Storage.ReadWorkingManifest("e2e-system").Contains("third@example.test"),
                    "The edit is kept."
                );
        }
    }

    // The Commit ends while the launcher asks whether a save has to wait: the save is never refused.
    private static void RunEarlyEditingEndsBetweenReads(string parent)
    {
        using (var page = new EarlyEditing(parent, "early-between", "backup"))
        {
            page.Start("second@example.test");
            page.WaitForCopy();
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var refusal =
                (Func<string, string, string, string, string, string>)
                    Delegate.CreateDelegate(
                        typeof(Func<string, string, string, string, string, string>),
                        page.Context,
                        typeof(TrackerContext).GetMethod("CommitJobRefusalNow", hidden)
                    );
            CommitJobRunner runner = page.Runner;
            FieldInfo active = typeof(CommitJobRunner).GetField("active", hidden);
            Func<string, string> ask = session =>
                refusal("e2e-system", "state-commit", "POST", session, "state-commit");
            Assert(
                ask("e2e-session") == null && ask("another-session") == LauncherPolicy.CommitInProgressMessage,
                "During the copies only the page that started the Commit saves."
            );
            int refused = 0;
            for (int end = 0; end < 3000; end++)
            {
                active.SetValue(runner, true);
                bool ended = false;
                using (var asking = new ManualResetEventSlim(false))
                {
                    var saves = System.Threading.Tasks.Task.Run(() =>
                    {
                        do
                        {
                            if (ask("e2e-session") != null)
                                Interlocked.Increment(ref refused);
                            asking.Set();
                        } while (!Volatile.Read(ref ended));
                    });
                    asking.Wait();
                    Thread.SpinWait(end % 97);
                    active.SetValue(runner, false);
                    Volatile.Write(ref ended, true);
                    saves.Wait();
                }
            }
            active.SetValue(runner, true);
            Assert(refused == 0, "No save is refused because of a Commit that has ended: " + refused);
            page.Finish();
        }
    }

    // The page gives up Full Access of another system during the copies. It goes on editing this one and keeps it.
    private static void RunEarlyEditingOtherSystemLeft(string parent)
    {
        using (var page = new EarlyEditing(parent, "early-other", "backup"))
        {
            page.Start("second@example.test");
            page.WaitForCopy();
            RawLauncherRequest(
                page.Context,
                "POST",
                "/api/storage/other-system/lease-release?session=e2e-session",
                null,
                true,
                true
            );
            page.Send("GET", "lease-release?session=e2e-session");
            page.Finish();
            Assert(
                page.Storage.HoldsLease("e2e-system", "e2e-session") && !page.LockFree(),
                "The page still has Full Access after the Commit."
            );
        }
    }

    // Log Off selected while the Commit still publishes: the page renews nothing any more, and the copies take longer
    // than a lease lasts. When they end, the page has the time for its last Commit, as in 1.9.29.
    private static void RunEarlyEditingLogOffWaits(string parent, bool on)
    {
        using (var page = new EarlyEditing(parent, "early-off-" + (on ? "on" : "no"), "backup"))
        {
            PortableStorage.EditDuringCopiesForTests = on;
            page.Start("second@example.test");
            page.WaitForCopy();
            Assert(page.Runner.EditingReleased == on, "The page edits only with the switch on.");
            object held = (
                (System.Collections.IDictionary)
                    typeof(PortableStorage)
                        .GetField("heldLeases", BindingFlags.Instance | BindingFlags.NonPublic)
                        .GetValue(page.Storage)
            )["e2e-system"];
            held.GetType().GetField("LastRenewedUtc").SetValue(held, DateTime.UtcNow.AddMinutes(-4));
            page.Finish();
            TrackerMember(page.Context, "EvaluateLifecycle");
            Assert(
                page.Storage.HoldsLease("e2e-system", "e2e-session"),
                "The lease counts as renewed when the Commit ends, switch " + on + "."
            );
            PortableStorage.BeforeLateCopyForTests = null;
            page.Start("third@example.test", false);
            WaitForCommitJob(() => page.Send("GET", "commit-status"), "completed");
            Assert(page.Storage.ReadManifest("e2e-system").Contains("third@example.test"), "Log Off commits.");
        }
    }

    // The backup fails before the page asks for the status the first time. The status that lets it edit says nothing of
    // it, so the page does not take it for a warning of the records; the last one does.
    private static void RunEarlyEditingBackupFailed(string parent)
    {
        using (var page = new EarlyEditing(parent, "early-failed", "csv"))
        {
            string folder = Path.Combine(page.Shared, "System", "backup");
            page.Copying = copy =>
            {
                if (copy != "backup")
                    return;
                Directory.Move(folder, folder + "-aside");
                File.WriteAllText(folder, "not a folder");
            };
            try
            {
                page.Start("second@example.test");
                page.WaitForCopy();
                Dictionary<string, object> first = page.Status();
                Assert(
                    Equals(first["editing"], true) && ((object[])first["warnings"]).Length == 0,
                    "The status of the release tells of the records only. " + Json.Serialize(first)
                );
                Dictionary<string, object> last = page.Finish();
                Assert(
                    Json.Serialize(last["warnings"]).Contains("the backup snapshot or daily CSV could not be written")
                        && !last.ContainsKey("editing"),
                    "The end tells of the backup. " + Json.Serialize(last)
                );
            }
            finally
            {
                if (Directory.Exists(folder + "-aside"))
                {
                    File.Delete(folder);
                    Directory.Move(folder + "-aside", folder);
                }
            }
            Assert(
                PortableStorage
                    .WarningsBeforeCopies(
                        new[]
                        {
                            "The records were committed, but not all of the backup and the daily CSV were written.",
                            "One file was left in place.",
                        }
                    )
                    .SequenceEqual(new[] { "One file was left in place." }),
                "Only the warnings about the copies wait."
            );
        }
    }

    // As in 1.9.29: view-only until the Commit has ended.
    private static void RunEarlyEditingNotReleased(string parent, string blocked)
    {
        using (var page = new EarlyEditing(parent, "early-no-" + blocked, "backup"))
        {
            if (blocked == "switch")
                PortableStorage.EditDuringCopiesForTests = false;
            if (blocked == "read-only")
                PortableStorage.AfterCommitJobAuditForTests = id => TrackerMember(page.Context, "DowngradeSession");
            page.Start("second@example.test", blocked != "logoff");
            page.WaitForCopy();
            Assert(
                !page.Runner.EditingReleased
                    && page.Storage.HoldsLease("e2e-system", page.JobId)
                    && !page.Storage.HoldsLease("e2e-system", "e2e-session")
                    && page.Runner.StatusText().EndsWith("R.A.P.T.O.R. is finishing the Commit."),
                blocked + ": the lease stays with the Commit."
            );
            if (blocked != "read-only")
            {
                Assert(!page.Status().ContainsKey("editing"), blocked + ": the answer is the one of before.");
                foreach (string route in new[] { "state-commit", "lease-release?session=e2e-session", "archive" })
                    AssertRefused(
                        page.Send("POST", route, route == "state-commit" ? CommitJobBody("third@example.test") : null),
                        LauncherPolicy.CommitInProgressMessage,
                        blocked + ", " + route
                    );
                Assert(
                    page.Send("POST", "lease-renew?session=e2e-session").Contains("\"renewed\":false"),
                    blocked + ": the heartbeat is answered as before."
                );
            }
            page.Go();
            WaitUntil(() => !page.Runner.Active, 60, "the Commit ends");
            Assert(
                page.Storage.HoldsLease("e2e-system", "e2e-session") == (blocked == "switch"),
                blocked + ": only the page of Commit Session gets Full Access back at the end."
            );
        }
    }
}
