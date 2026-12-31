using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// Background Commit, BG-3: the request gate, the shutdown rules with a job pending, commit-start and commit-status
// over the launcher, the tray Exit checkpoint and the startup resume. The switch is turned on only inside these tests.
// All names and addresses are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunCommitJobGatePolicy()
    {
        const string system = "commit-gate-system";
        Func<string, string, string, string> refusal = (systemId, action, method) =>
            LauncherPolicy.CommitJobRefusal(true, system, systemId, action, method);
        Assert(
            LauncherPolicy.CommitJobRefusal(false, null, system, "commit-start", "POST")
                == LauncherPolicy.CommitStartOffMessage
                && LauncherPolicy.CommitJobRefusal(false, null, system, "commit-status", "GET")
                    == LauncherPolicy.BackgroundCommitOffMessage
                && LauncherPolicy.CommitJobRefusal(false, null, system, "workspace-publish", "POST") == null
                && LauncherPolicy.CommitJobRefusal(true, null, system, "commit-start", "POST") == null
                && LauncherPolicy.CommitJobRefusal(true, null, null, "session-downgrade", "POST") == null,
            "With the switch off only the new routes are refused; with no job pending nothing is."
        );
        // The page commits in the foreground only after a commit-start answer that carries the refusal mark.
        Assert(
            LauncherPolicy.CommitStartOffMessage.StartsWith(
                LauncherPolicy.CommitStartRefusedPrefix,
                StringComparison.Ordinal
            )
                && LauncherPolicy.BackgroundCommitNotOfferedMessage.StartsWith(
                    LauncherPolicy.CommitStartRefusedPrefix,
                    StringComparison.Ordinal
                )
                && !LauncherPolicy.CommitInProgressMessage.StartsWith(
                    LauncherPolicy.CommitStartRefusedPrefix,
                    StringComparison.Ordinal
                )
                && !LauncherPolicy.BackgroundCommitOffMessage.StartsWith(
                    LauncherPolicy.CommitStartRefusedPrefix,
                    StringComparison.Ordinal
                ),
            "Only commit-start refusals carry the refusal mark; Commit in progress and the commit-status answer do not."
        );
        foreach (
            string blocked in new[]
            {
                "state-commit|POST",
                "workspace-publish|POST",
                "workspace-status|POST",
                "commit-start|POST",
                "audit-batch|POST",
                "audit|POST",
                "error-report|POST",
                "lease-acquire|POST",
                "lease-release|POST",
                "sync-job|DELETE",
                "evidence|POST",
                "evidence-pdf|POST",
            }
        )
            Assert(
                refusal(system, blocked.Split('|')[0], blocked.Split('|')[1]) == LauncherPolicy.CommitInProgressMessage,
                blocked + " is refused at once with Commit in progress while the job is pending."
            );
        Assert(
            new[] { "manifest|GET", "local-manifest|GET", "workspace-progress|GET", "file|HEAD", "audit-view|GET" }.All(
                item => refusal(system, item.Split('|')[0], item.Split('|')[1]) == null
            )
                && refusal(system, "commit-status", "GET") == null
                && refusal(system, "lease-renew", "POST") == null
                && refusal("another-system", "state-commit", "POST") == null,
            "Reads, commit-status and lease-renew pass the gate, and another system is not gated."
        );
        Assert(
            refusal("another-system", "select-confirm", "POST") == LauncherPolicy.CommitInProgressMessage
                && refusal("another-system", "select", "POST") == LauncherPolicy.CommitInProgressMessage
                && refusal("another-system", "select-readonly", "POST") == LauncherPolicy.CommitInProgressMessage
                && refusal(null, "session-downgrade", "POST") == LauncherPolicy.CommitInProgressMessage,
            "Remapping any folder and the Read-Only downgrade are refused while a job is pending."
        );
        Assert(
            LauncherPolicy.RequestBodyLimit("/api/storage/s/commit-start", "POST")
                == LauncherPolicy.RequestBodyLimit("/api/storage/s/workspace-publish", "POST")
                && LauncherPolicy.RequestBodyLimit("/api/storage/s/commit-status", "GET") == 0
                && LauncherPolicy.StorageActionRequiresLease("commit-start", "POST")
                && LauncherPolicy.LeaseCheckReadsFence("commit-start", "POST")
                && LauncherPolicy.StorageActionRequiresSerialization("commit-start")
                && LauncherPolicy.StorageQueueWaitMilliseconds("commit-start", "POST")
                    == LauncherPolicy.StorageQueueWaitMilliseconds("workspace-publish", "POST")
                && LauncherPolicy.StorageActionUsesOperationReceipt("commit-start")
                && !LauncherPolicy.ReadOnlyStorageActionAllowed("commit-start", "POST")
                && !LauncherPolicy.ReadOnlyStorageActionAllowed("commit-status", "GET")
                && !LauncherPolicy.StorageActionRequiresLease("commit-status", "GET")
                && !LauncherPolicy.StorageActionRequiresSerialization("commit-status")
                && LauncherPolicy.StorageSuccessStatus("commit-start") == 202
                && LauncherPolicy.StorageSuccessStatus("commit-status") == 200,
            "commit-start takes workspace-publish's limits under Full Access and the fence; commit-status is a Full Access read outside the queue."
        );
    }

    private static void RunCommitJobShutdownTables()
    {
        foreach (string reason in new[] { "operator-exit", "browser-closed", "operator-logoff", "idle" })
        foreach (int minutes in new[] { 0, 1, 5, 60, 600 })
        foreach (bool ready in new[] { false, true })
            Assert(
                !TrackerContext.ShutdownShouldExit(reason, TimeSpan.FromMinutes(minutes), true, true, true, ready),
                "A pending background Commit counts as an operation, so " + reason + " never exits under it."
            );
        Assert(
            TrackerContext.ShutdownShouldExit("operator-exit", TimeSpan.FromSeconds(3), false, true, true, false),
            "Without a job the operator exit still closes."
        );
    }

    private static string CommitJobBody(string email)
    {
        return Json.Serialize(
            new Dictionary<string, object>
            {
                { "database", Json.DeserializeObject(Database(email)) },
                { "csv", "Email\n" + email },
            }
        );
    }

    private static Dictionary<string, object> WaitForCommitJob(Func<string> status, string outcome)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(90);
        Dictionary<string, object> last = null;
        while (DateTime.UtcNow < deadline)
        {
            string response = status();
            if (response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
            {
                last =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            response.Substring(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)
                        );
                if (Convert.ToString(last["outcome"]) == outcome && !(bool)last["active"])
                    return last;
            }
            Thread.Sleep(100);
        }
        throw new Exception("The background Commit did not reach " + outcome + ": " + Json.Serialize(last));
    }

    private static object TrackerMember(TrackerContext context, string name, params object[] arguments)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        PropertyInfo property = typeof(TrackerContext).GetProperty(name, flags);
        if (property != null)
            return property.GetValue(context);
        FieldInfo field = typeof(TrackerContext).GetField(name, flags);
        if (field != null)
            return field.GetValue(context);
        return typeof(TrackerContext).GetMethod(name, flags).Invoke(context, arguments);
    }

    // commit-start, the 409 gate, commit-status, the lease, the shutdown rules while the job is pending, completion,
    // the tray Exit checkpoint and the resume at the next launch.
    private static void RunCommitJobRoutes(string parent)
    {
        string root = Path.Combine(parent, "commit-job-routes-e2e"),
            mapped = Path.Combine(root, "mapped"),
            manifestPath = Path.Combine(mapped, "System", "information-system-user-tracker.json");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        var release = new ManualResetEvent(false);
        var reached = new ManualResetEvent(false);
        bool contextStopped = false;
        try
        {
            var storage = (PortableStorage)TrackerMember(context, "storage");
            Func<string, string, byte[], string> send = (method, target, body) =>
                RawLauncherRequest(context, method, "/api/storage/e2e-system/" + target, body, true, true);
            Func<string> status = () => send("GET", "commit-status", null);
            storage.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));

            // Switched off: the routes refuse and workspace-status offers no background Commit.
            PortableStorage.BackgroundCommitDisabledForTests = true;
            string offStart = send(
                    "POST",
                    "commit-start?session=e2e-session",
                    Encoding.UTF8.GetBytes(CommitJobBody("second@example.test"))
                ),
                offStatus = status(),
                offWorkspace = send(
                    "POST",
                    "workspace-status",
                    Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
                );
            Assert(
                offStart.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                    && ResponseBody(offStart) == LauncherPolicy.CommitStartOffMessage
                    && offStatus.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                    && offWorkspace.Contains("\"backgroundCommit\":false")
                    && storage.LoadCommitJob("e2e-system").Status == PortableStorage.CommitJobLoadStatus.None
                    && storage.HoldsLease("e2e-system", "e2e-session"),
                "With the switch off commit-start and commit-status are refused, nothing is saved and the page keeps its lease. "
                    + offStart
            );

            PortableStorage.BackgroundCommitDisabledForTests = false;
            RunCommitStartAnswers(context, storage, send, status);
            PortableStorage.BeforeCommitJobPublishForTests = system =>
            {
                reached.Set();
                release.WaitOne(60000);
            };
            Assert(
                send(
                        "POST",
                        "workspace-status",
                        Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
                    )
                    .Contains("\"backgroundCommit\":true"),
                "With the switch on workspace-status offers background Commit."
            );
            string started = send(
                "POST",
                "commit-start?session=e2e-session&keep=1",
                Encoding.UTF8.GetBytes(CommitJobBody("second@example.test"))
            );
            var accepted =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        started.Substring(started.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)
                    );
            string jobId = Convert.ToString(accepted["jobId"]);
            Assert(
                started.StartsWith("HTTP/1.1 202 Accepted", StringComparison.Ordinal)
                    && (bool)accepted["handedOff"]
                    && storage.HoldsLease("e2e-system", jobId)
                    && !storage.HoldsLease("e2e-system", "e2e-session"),
                "commit-start answers 202 with the job id and hands the page's lease to the job. " + started
            );
            Assert(reached.WaitOne(30000), "The runner reaches the publish step.");

            // While the job is pending: every change is refused at once, reads and the status answer.
            var refused = new Dictionary<string, string>
            {
                {
                    "state-commit",
                    send("POST", "state-commit", Encoding.UTF8.GetBytes(CommitJobBody("x@example.test")))
                },
                { "audit-batch", send("POST", "audit-batch", Encoding.UTF8.GetBytes("{\"entries\":[]}")) },
                { "lease-release", send("POST", "lease-release?session=e2e-session", null) },
                { "select-confirm", send("POST", "select-confirm?selection=none", null) },
                {
                    "session-downgrade",
                    RawLauncherRequest(context, "POST", "/api/session-downgrade", null, true, true)
                },
                {
                    "commit-start",
                    send(
                        "POST",
                        "commit-start?session=e2e-session",
                        Encoding.UTF8.GetBytes(CommitJobBody("y@example.test"))
                    )
                },
            };
            foreach (KeyValuePair<string, string> answer in refused)
                Assert(
                    answer.Value.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                        && answer.Value.Contains("Commit in progress"),
                    answer.Key + " is refused with Commit in progress while the job is pending: " + answer.Value
                );
            string renew = send("POST", "lease-renew?session=e2e-session", null),
                pending = status(),
                read = send("GET", "workspace-progress", null);
            Assert(
                renew.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && renew.Contains("\"renewed\":false")
                    && pending.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && pending.Contains("\"active\":true")
                    && pending.Contains("\"handedOff\":true")
                    && pending.Contains(jobId)
                    && read.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && (string)TrackerMember(context, "sessionAccessMode") == "full",
                "lease-renew answers false after the hand-off, commit-status and reads answer, and Full Access stays. "
                    + pending
            );

            // The shutdown rules: with the page gone and the job's lease old, nothing expires and nothing exits.
            typeof(TrackerContext)
                .GetField("exitStarted", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(context, 1);
            typeof(TrackerContext)
                .GetField("lastPresenceUtc", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(context, DateTime.UtcNow.AddHours(-3));
            object held = (
                (System.Collections.IDictionary)
                    typeof(PortableStorage)
                        .GetField("heldLeases", BindingFlags.Instance | BindingFlags.NonPublic)
                        .GetValue(storage)
            )["e2e-system"];
            held.GetType().GetField("LastRenewedUtc").SetValue(held, DateTime.UtcNow.AddHours(-3));
            Assert((bool)TrackerMember(context, "CommitJobActive"), "The job is pending.");
            TrackerMember(context, "EvaluateLifecycle");
            Assert(
                storage.HoldsLease("e2e-system", jobId)
                    && !((DateTime?)TrackerMember(context, "shutdownRequestedUtc")).HasValue,
                "While the job is pending the lease is not expired and no browser-closed shutdown starts."
            );

            release.Set();
            Dictionary<string, object> done = WaitForCommitJob(status, "completed");
            Assert(
                Convert.ToString(done["jobId"]) == jobId
                    && Convert.ToString(done["finalManifestSha256"]) == Sha256(File.ReadAllBytes(manifestPath))
                    && storage.ReadManifest("e2e-system").Contains("second@example.test")
                    && storage.LoadCommitJob("e2e-system").Status == PortableStorage.CommitJobLoadStatus.None
                    && !storage.HoldsLease("e2e-system", jobId)
                    && storage.HoldsLease("e2e-system", "e2e-session")
                    && !(bool)TrackerMember(context, "CommitJobActive"),
                "The job publishes, reports the final manifest hash, deletes its file and hands the lease back to the page (keep=1). "
                    + Json.Serialize(done)
            );
            Assert(
                send("POST", "lease-acquire?session=e2e-session", null).Contains("\"acquired\":true"),
                "After the job the gate opens and the page's Full Access is current."
            );

            // Tray Exit during a job: stop before the records file, release the lease, keep the job, then shut down.
            reached.Reset();
            release.Reset();
            string third = send(
                "POST",
                "commit-start?session=e2e-session",
                Encoding.UTF8.GetBytes(CommitJobBody("third@example.test"))
            );
            string thirdJob = Convert.ToString(
                (
                    (Dictionary<string, object>)
                        Json.DeserializeObject(third.Substring(third.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4))
                )["jobId"]
            );
            Assert(reached.WaitOne(30000), "The second job reaches the publish step.");
            var exit = new Thread(() => TrackerMember(context, "StopCommitJobForExit"));
            exit.Start();
            Thread.Sleep(200);
            Assert(
                exit.IsAlive && !((DateTime?)TrackerMember(context, "shutdownRequestedUtc")).HasValue,
                "Exit waits for the job's safe point before the shutdown starts."
            );
            release.Set();
            Assert(exit.Join(60000), "The job stops at its safe point.");
            PortableStorage.CommitJobLoadResult kept = storage.LoadCommitJob("e2e-system");
            Assert(
                kept.Status == PortableStorage.CommitJobLoadStatus.Loaded
                    && kept.Job.JobId == thirdJob
                    && kept.Job.Phase == "paused"
                    && !kept.Job.ManifestCommitted
                    && kept.Job.LastError.Contains("R.A.P.T.O.R. was closed")
                    && !storage.ReadManifest("e2e-system").Contains("third@example.test")
                    && !storage.HoldsLease("e2e-system", thirdJob)
                    && !(bool)TrackerMember(context, "CommitJobActive")
                    && (string)TrackerMember(context, "shutdownReason") == "operator-exit",
                "Exit stops before the records file, keeps the paused job, releases the lease, then starts the operator exit."
            );
            PortableStorage.BeforeCommitJobPublishForTests = null;
            context.StopE2E();
            contextStopped = true;

            // The next launch: the saved mapping and the job's local copy resume it.
            var notices = new List<string>();
            using (var restarted = new PortableStorage("RAPTOR\\E2E", Path.Combine(root, "e2e-mappings.json")))
            {
                var runner = new CommitJobRunner(restarted)
                {
                    Notify = (message, warning) =>
                    {
                        lock (notices)
                            if (message != null)
                                notices.Add(message);
                    },
                };
                Assert(runner.ResumeAtStartup(), "A launch with a pending job for the mapped system resumes it.");
                DateTime deadline = DateTime.UtcNow.AddSeconds(90);
                while (runner.Active && DateTime.UtcNow < deadline)
                    Thread.Sleep(100);
                var resumed = (Dictionary<string, object>)Json.DeserializeObject(runner.StatusJson("e2e-system"));
                Assert(
                    !runner.Active
                        && Convert.ToString(resumed["outcome"]) == "completed"
                        && restarted.ReadManifest("e2e-system").Contains("third@example.test")
                        && restarted.LoadCommitJob("e2e-system").Status == PortableStorage.CommitJobLoadStatus.None
                        && notices.Any(item => item.StartsWith("Resuming Commit for ", StringComparison.Ordinal))
                        && notices.Any(item => item.Contains("(resumed when R.A.P.T.O.R. started)")),
                    "The resumed job finishes and says it resumed. "
                        + Json.Serialize(resumed)
                        + " "
                        + String.Join(" | ", notices)
                );
                Assert(runner.TrayText() == "R.A.P.T.O.R." && !runner.ResumeAtStartup(), "Nothing is left to resume.");
            }
        }
        finally
        {
            PortableStorage.BackgroundCommitDisabledForTests = false;
            PortableStorage.BeforeCommitJobPublishForTests = null;
            release.Set();
            if (!contextStopped)
                context.StopE2E();
        }
    }

    private static string ResponseBody(string response)
    {
        return response.Substring(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4);
    }

    // commit-start's answers by what exists when it fails. Before any job: a refusal with the mark (409), so the page
    // commits in the foreground. A saved job still pending: 409 Commit in progress, never a refusal. A hand-over that
    // failed: a refusal with the mark when its job file is gone, else none, and nothing is saved until it is gone. A
    // receipt that cannot be written after the job started does not turn the 202 into a failure.
    private static void RunCommitStartAnswers(
        TrackerContext context,
        PortableStorage storage,
        Func<string, string, byte[], string> send,
        Func<string> status
    )
    {
        string jobPath = storage.CommitJobPath("e2e-system");
        File.WriteAllBytes(jobPath, new byte[] { 1, 2, 3, 4 });
        string unreadable = send(
            "POST",
            "commit-start?session=e2e-session",
            Encoding.UTF8.GetBytes(CommitJobBody("refused@example.test"))
        );
        Assert(
            unreadable.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                && ResponseBody(unreadable)
                    .StartsWith(LauncherPolicy.CommitStartRefusedPrefix, StringComparison.Ordinal)
                && ResponseBody(unreadable).Contains("could not be read")
                && storage.HoldsLease("e2e-system", "e2e-session")
                && !(bool)TrackerMember(context, "CommitJobActive"),
            "A saved job that cannot be read is refused with the mark before any job exists, and the page keeps its lease. "
                + unreadable
        );
        File.Delete(jobPath);

        PortableStorage.CommitJob pending = storage.CreateCommitJob(
            "e2e-system",
            Encoding.UTF8.GetBytes(CommitJobBody("pending@example.test"))
        );
        string pendingStart = send(
            "POST",
            "commit-start?session=e2e-session",
            Encoding.UTF8.GetBytes(CommitJobBody("second@example.test"))
        );
        Assert(
            pendingStart.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                && ResponseBody(pendingStart).StartsWith("Commit in progress", StringComparison.Ordinal)
                && storage.LoadCommitJob("e2e-system").Job.JobId == pending.JobId
                && storage.HoldsLease("e2e-system", "e2e-session"),
            "A saved job still pending answers 409 Commit in progress, not a refusal or a plain 400. " + pendingStart
        );
        storage.DeleteCommitJob("e2e-system");

        // The job cannot be read back when Full Access is handed to it: a marked refusal, no job file, and the page keeps
        // Full Access, so it commits in the foreground.
        PortableStorage.CommitJobFilePlacedForTests = path =>
        {
            if (storage.LoadCommitJob("e2e-system").Job.HandedOver)
                throw new IOException("Synthetic read error.");
        };
        string failed;
        try
        {
            failed = send(
                "POST",
                "commit-start?session=e2e-session&keep=1",
                Encoding.UTF8.GetBytes(CommitJobBody("handoff@example.test"))
            );
        }
        finally
        {
            PortableStorage.CommitJobFilePlacedForTests = null;
        }
        Assert(
            failed.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                && ResponseBody(failed).StartsWith(LauncherPolicy.CommitStartRefusedPrefix, StringComparison.Ordinal)
                && !File.Exists(jobPath)
                && storage.OwnsLease("e2e-system", "e2e-session")
                && !(bool)TrackerMember(context, "CommitJobActive"),
            "A hand-over that failed is a marked refusal and leaves no job. " + failed
        );

        // The same at the first save, with the file held for a moment: the clean text, and the next request deletes it.
        FileStream holder = null;
        PortableStorage.CommitJobFilePlacedForTests = path =>
            holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        string first;
        try
        {
            first = send(
                "POST",
                "commit-start?session=e2e-session&keep=1",
                Encoding.UTF8.GetBytes(CommitJobBody("first-save@example.test"))
            );
        }
        finally
        {
            PortableStorage.CommitJobFilePlacedForTests = null;
        }
        holder.Dispose();
        Assert(
            first.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                && ResponseBody(first) == PortableStorage.LeftCommitStartMessage
                && File.Exists(jobPath),
            "A first save whose file is held says that the Commit did not start. " + first
        );
        string started = send(
            "POST",
            "commit-start?session=e2e-session&keep=1",
            Encoding.UTF8.GetBytes(CommitJobBody("first-save@example.test"))
        );
        Assert(
            started.StartsWith("HTTP/1.1 202", StringComparison.Ordinal),
            "The next Commit is not told that a Commit is in progress. " + started
        );
        WaitForCommitJob(status, "completed");

        // The job file cannot be deleted either: no marked refusal, and every change is refused with the reason until the
        // file is gone. Reads go on.
        holder = null;
        PortableStorage.CommitJobFilePlacedForTests = path =>
        {
            if (storage.LoadCommitJob("e2e-system").Job.HandedOver)
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        };
        string left;
        try
        {
            left = send(
                "POST",
                "commit-start?session=e2e-session&keep=1",
                Encoding.UTF8.GetBytes(CommitJobBody("handoff@example.test"))
            );
        }
        finally
        {
            PortableStorage.CommitJobFilePlacedForTests = null;
        }
        using (holder)
        {
            Assert(
                left.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                    && ResponseBody(left) == PortableStorage.LeftCommitStartMessage
                    && storage.OwnsLease("e2e-system", "e2e-session"),
                "A job file that cannot be deleted is no marked refusal. " + left
            );
            foreach (string change in new[] { "state-commit", "workspace-publish", "commit-start", "organizations" })
            {
                string refused = send(
                    "POST",
                    change + "?session=e2e-session",
                    change == "organizations" ? null : Encoding.UTF8.GetBytes(CommitJobBody("newer@example.test"))
                );
                Assert(
                    refused.StartsWith("HTTP/1.1 409", StringComparison.Ordinal)
                        && ResponseBody(refused)
                            == (
                                change == "workspace-publish" || change == "commit-start"
                                    ? PortableStorage.LeftCommitStartMessage
                                    : PortableStorage.LeftCommitJobMessage
                            ),
                    change + " is refused while the job file is there. " + refused
                );
            }
            Assert(
                send("GET", "organizations", null).StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "Reads go on."
            );
            // A Commit asks this first, so its second click is answered by commit-start too, with the text above.
            Assert(
                send(
                        "POST",
                        "workspace-status",
                        Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
                    )
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The check for uncommitted changes goes on."
            );
            // Not sent, because it opens a File Explorer window.
            Assert(
                !(
                    (System.Threading.Tasks.Task<bool>)TrackerMember(
                        context,
                        "RefuseForLeftCommitJob",
                        null,
                        "e2e-system",
                        "workspace-open",
                        "POST"
                    )
                ).Result,
                "Opening the local copy goes on."
            );
        }
        string newer = send(
            "POST",
            "state-commit?session=e2e-session",
            Encoding.UTF8.GetBytes(CommitJobBody("newer@example.test"))
        );
        Assert(
            newer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && !File.Exists(jobPath),
            "The first change after that deletes the file and is saved. " + newer
        );
        string later = send(
            "POST",
            "commit-start?session=e2e-session&keep=1",
            Encoding.UTF8.GetBytes(CommitJobBody("newer@example.test"))
        );
        Assert(later.StartsWith("HTTP/1.1 202", StringComparison.Ordinal), "The next Commit starts. " + later);
        Dictionary<string, object> done = WaitForCommitJob(status, "completed");
        Assert(
            storage.ReadManifest("e2e-system").Contains("newer@example.test")
                && storage.OwnsLease("e2e-system", "e2e-session"),
            "It publishes and hands Full Access back. " + Json.Serialize(done)
        );

        // After the job started: a receipt or recovery write that fails is logged, not thrown, for commit-start only.
        TrackerMember(
            context,
            "RecordStorageSuccess",
            "e2e-system",
            "commit-start",
            "op-receipt",
            "not-a-hash",
            "{}",
            null
        );
        bool otherThrew = false;
        try
        {
            TrackerMember(
                context,
                "RecordStorageSuccess",
                "e2e-system",
                "workspace-publish",
                "op-receipt",
                "not-a-hash",
                "{}",
                null
            );
        }
        catch (TargetInvocationException)
        {
            otherThrew = true;
        }
        Assert(otherThrew, "Another action's receipt failure still fails the request.");
    }

    private static void RunCommitJobTrayText()
    {
        Assert(
            new CommitJobRunner(null).TrayText() == "R.A.P.T.O.R."
                && !CommitJobRunner.IsTerminal("paused")
                && new[] { "stopped", "needs-reconciliation", "failed" }.All(CommitJobRunner.IsTerminal),
            "With no job the tray keeps its name; only stopped, needs-reconciliation and failed end a job for good."
        );
    }
}
