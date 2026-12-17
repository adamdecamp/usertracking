using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Background Commit, BG-3: the startup resume makes no shared write before it holds the lease, the Read-Only downgrade
// that lost the queue race to commit-start leaves the job its lease, and EvaluateLifecycle counts a pending job for
// every shutdown reason. The switch is turned on only inside these tests. All names and addresses are synthetic.
internal static partial class PortableStorageTests
{
    private static void SetTrackerField(TrackerContext context, string name, object value)
    {
        typeof(TrackerContext).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(context, value);
    }

    // Resume at startup while another operator holds Full Access: the job stops, and the system folder is only read.
    private static void RunCommitJobResumeForeignLease(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-resume-foreign", out storage);
        string journal;
        byte[] journalBytes = Encoding.UTF8.GetBytes("{\"synthetic\":\"journal left by another operator\"}");
        using (storage)
        {
            StartCommitJob(storage, fixture);
            string transactions = Directory
                .EnumerateDirectories(fixture.Shared, "Storage Transactions", SearchOption.AllDirectories)
                .First();
            journal = Path.Combine(transactions, "transaction-zz-synthetic.json");
        }
        using (
            var other = new PortableStorage(
                "DOMAIN\\other-operator",
                Path.Combine(parent, "commit-job-resume-foreign-other", "m.json")
            )
        )
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-operator-session"),
                "Another operator takes Full Access while the job's launcher is closed."
            );
            File.WriteAllBytes(journal, journalBytes);
            string organizations = Path.Combine(fixture.Shared, "Organizations");
            bool organizationsExisted = Directory.Exists(organizations);
            PortableStorage.BackgroundCommitEnabledForTests = true;
            string[] touches;
            try
            {
                using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
                {
                    var runner = new CommitJobRunner(restarted);
                    ShareTouchProbe.Start();
                    try
                    {
                        Assert(runner.ResumeAtStartup(), "The launcher finds the paused job and resumes it.");
                        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                        while (runner.Active && DateTime.UtcNow < deadline)
                            Thread.Sleep(50);
                    }
                    finally
                    {
                        touches = ShareTouchProbe.Stop(fixture.Shared);
                    }
                    var answer =
                        (Dictionary<string, object>)Json.DeserializeObject(runner.StatusJson(fixture.SystemId));
                    Assert(
                        !runner.Active && Convert.ToString(answer["outcome"]) == "stopped",
                        "A job whose fence names another operator stops. " + Json.Serialize(answer)
                    );
                }
            }
            finally
            {
                PortableStorage.BackgroundCommitEnabledForTests = false;
            }
            string[] writes = touches
                .Where(item =>
                    item.StartsWith("write ", StringComparison.Ordinal)
                    || item.StartsWith("append ", StringComparison.Ordinal)
                    || item.StartsWith("create-directory ", StringComparison.Ordinal)
                    || item.StartsWith("recover-transactions ", StringComparison.Ordinal)
                )
                .ToArray();
            Assert(
                writes.Length == 0
                    && File.Exists(journal)
                    && File.ReadAllBytes(journal).SequenceEqual(journalBytes)
                    && Directory.Exists(organizations) == organizationsExisted
                    && other.HoldsLease(fixture.SystemId, "other-operator-session")
                    && Convert.ToString(CommitJobFence(fixture)["sessionId"]) == "other-operator-session",
                "The resume replays no journal, creates no folder and leaves the other operator's lease. "
                    + String.Join("; ", writes)
            );
            File.Delete(journal);
        }
    }

    // With a job pending: EvaluateLifecycle neither expires its lease, starts a shutdown, nor finalizes or exits a
    // shutdown already requested, for every reason. Then a Read-Only downgrade that passed the gate before commit-start
    // started the job releases every lease except the job's.
    private static void RunCommitJobLifecycleAndDowngrade(string parent)
    {
        foreach (string reason in new[] { "operator-exit", "browser-closed", "operator-logoff", "idle" })
            Assert(
                !TrackerContext.ShutdownShouldExit(
                    reason,
                    TimeSpan.FromHours(5),
                    TrackerContext.LifecycleBusy(0, false, true),
                    true,
                    true,
                    true
                )
                    && TrackerContext.ShutdownShouldExit(
                        reason,
                        TimeSpan.FromHours(5),
                        TrackerContext.LifecycleBusy(0, false, false),
                        true,
                        true,
                        true
                    ),
                "A pending job alone keeps " + reason + " from exiting."
            );
        string root = Path.Combine(parent, "commit-job-lifecycle-e2e");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        var hold = new ManualResetEvent(false);
        try
        {
            var storage = (PortableStorage)TrackerMember(context, "storage");
            storage.PublishWorkspace("e2e-system", Encoding.UTF8.GetBytes(CommitJobBody("first@example.test")));
            PortableStorage.BackgroundCommitEnabledForTests = true;
            var runner = (CommitJobRunner)TrackerMember(context, "CommitJobs");
            // The runner waits before its first run, as if the downgrade took the queue slot first.
            runner.Options = () =>
            {
                hold.WaitOne(60000);
                return new PortableStorage.CommitJobWorkerOptions { SlotWait = TimeSpan.FromSeconds(30) };
            };
            string started = RawLauncherRequest(
                context,
                "POST",
                "/api/storage/e2e-system/commit-start?keep=1",
                Encoding.UTF8.GetBytes(CommitJobBody("second@example.test")),
                true,
                true
            );
            string jobId = runner.ActiveJobId;
            Assert(
                started.StartsWith("HTTP/1.1 202", StringComparison.Ordinal) && storage.HoldsLease("e2e-system", jobId),
                "commit-start hands the lease to the job. " + started
            );
            SetTrackerField(context, "exitStarted", 1);
            object held = (
                (System.Collections.IDictionary)
                    typeof(PortableStorage)
                        .GetField("heldLeases", BindingFlags.Instance | BindingFlags.NonPublic)
                        .GetValue(storage)
            )["e2e-system"];
            foreach (string reason in new[] { "browser-closed", "idle", "operator-logoff", "operator-exit", null })
            {
                held.GetType().GetField("LastRenewedUtc").SetValue(held, DateTime.UtcNow.AddHours(-3));
                SetTrackerField(
                    context,
                    "shutdownRequestedUtc",
                    reason == null ? null : (DateTime?)DateTime.UtcNow.AddHours(-1)
                );
                SetTrackerField(context, "shutdownReason", reason);
                SetTrackerField(context, "shutdownReady", reason != null);
                SetTrackerField(context, "shutdownFinalizationComplete", false);
                SetTrackerField(context, "shutdownFinalizationAttempts", 0);
                SetTrackerField(context, "lastPresenceUtc", DateTime.UtcNow.AddHours(-3));
                SetTrackerField(context, "lastActivityUtc", DateTime.UtcNow.AddHours(-3));
                TrackerMember(context, "EvaluateLifecycle");
                Assert(
                    storage.HoldsLease("e2e-system", jobId)
                        && (int)TrackerMember(context, "shutdownFinalizationAttempts") == 0
                        && !(bool)TrackerMember(context, "shutdownFinalizationActive")
                        && (reason != null || !((DateTime?)TrackerMember(context, "shutdownRequestedUtc")).HasValue),
                    "With the job pending ("
                        + (reason ?? "no shutdown requested")
                        + ") the lease stays, no shutdown starts and nothing finalizes."
                );
            }
            SetTrackerField(context, "shutdownRequestedUtc", null);
            SetTrackerField(context, "shutdownReason", null);

            var downgrade = (Task<bool>)TrackerMember(context, "DowngradeSessionAndReleaseLeases");
            Assert(
                downgrade.Wait(30000) && downgrade.Result && storage.HoldsLease("e2e-system", jobId),
                "A downgrade that passed the gate before the job started leaves the job its lease."
            );
            hold.Set();
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (runner.Active && DateTime.UtcNow < deadline)
                Thread.Sleep(100);
            var done = (Dictionary<string, object>)Json.DeserializeObject(runner.StatusJson("e2e-system"));
            Assert(
                Convert.ToString(done["outcome"]) == "completed"
                    && storage.ReadManifest("e2e-system").Contains("second@example.test")
                    && !storage.HoldsLease("e2e-system", jobId)
                    && !storage.HoldsLease("e2e-system", "e2e-session"),
                "The job completes; after the downgrade it releases the lease instead of handing it back. "
                    + Json.Serialize(done)
            );
        }
        finally
        {
            PortableStorage.BackgroundCommitEnabledForTests = false;
            hold.Set();
            context.StopE2E();
        }
    }
}
