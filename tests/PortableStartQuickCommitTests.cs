using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

// A Commit soon after a fast start (PortableStartChecksCommit.cs): it waits for the checks, says so in its progress,
// and stops before its first write when Full Access was released or taken over meanwhile. All names and files are
// synthetic.
internal static partial class PortableStorageTests
{
    private static void RunQuickStartCommitCases(string parent)
    {
        RunQuickCommitWaits(parent);
        RunQuickCommitJobShowsWait(parent);
        foreach (string loss in new[] { "released", "taken over" })
        foreach (string moment in new[] { "waiting", "checking" })
            RunQuickCommitLosesFullAccess(parent, loss, moment);
    }

    // The Commit of the page's session on its own thread, as the route makes it.
    private static Thread SessionCommit(MoveFixture fixture, Action<Dictionary<string, object>, Exception> ended)
    {
        byte[] request = MoveRequest(fixture);
        var thread = new Thread(() =>
        {
            try
            {
                ended(
                    Decode(fixture.Storage.PublishForSession(fixture.SystemId, request, fixture.SystemId + "-session")),
                    null
                );
            }
            catch (Exception error)
            {
                ended(null, error);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return thread;
    }

    private static string CommitProgress(PortableStorage storage, string systemId)
    {
        return (string)Decode(storage.ReadWorkspacePublicationProgress(systemId))["phase"];
    }

    // The checks of a fast start wait 10 minutes. The Commit makes them begin at once and waits for them. The section
    // is read once by the run and once by Commit's own check, and the Document is copied after that.
    private static void RunQuickCommitWaits(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-wait");
        try
        {
            AddWaitingDocument(fixture, "Waits");
            AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11);
            Assert(Deferred(QuickStart(fixture)), "The start is a fast one with a Document waiting.");
            string section = GateSections(fixture.Shared).Single(),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]);
            using (var held = new ManualResetEvent(false))
            using (var go = new ManualResetEvent(false))
            using (var reads = new BackgroundReads(fixture))
            {
                reads.Opening = (file, count, locked) =>
                {
                    if (file != section)
                        return;
                    held.Set();
                    go.WaitOne(60000);
                };
                Dictionary<string, object> result = null;
                Exception refusal = null;
                string[] touches;
                ShareTouchProbe.Start();
                try
                {
                    Thread commit = SessionCommit(
                        fixture,
                        (answer, error) =>
                        {
                            result = answer;
                            refusal = error;
                        }
                    );
                    Assert(held.WaitOne(30000), "The Commit makes the waiting run begin at once.");
                    Assert(
                        !commit.Join(500)
                            && !File.Exists(document)
                            && CommitProgress(fixture.Storage, fixture.SystemId) == "start-checks",
                        "The Commit waits, says so and has copied nothing. "
                            + CommitProgress(fixture.Storage, fixture.SystemId)
                    );
                    go.Set();
                    Assert(commit.Join(60000), "The Commit goes on when the run has ended.");
                }
                finally
                {
                    go.Set();
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                int firstWrite = Array.FindIndex(
                        touches,
                        touch => touch.StartsWith("write ", StringComparison.Ordinal)
                    ),
                    confirmed = Array.FindIndex(
                        touches,
                        touch => touch.StartsWith("fence-read ", StringComparison.Ordinal)
                    );
                Assert(
                    refusal == null
                        && Convert.ToInt32(result["publishedFiles"], CultureInfo.InvariantCulture) == 1
                        && File.Exists(document)
                        && CommitProgress(fixture.Storage, fixture.SystemId) != "start-checks"
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == QuickSummary("passed", "passed", "passed", 0),
                    "The Commit publishes once the checks have passed. " + refusal
                );
                Assert(
                    reads.Count("free", section) == 1
                        && reads.Count("locked", section) == 0
                        && confirmed >= 0
                        && confirmed < firstWrite
                        && touches
                            .Take(firstWrite)
                            .Count(touch => String.Equals(touch, "read " + section, StringComparison.OrdinalIgnoreCase))
                            == 2,
                    "The run and the Commit each read the section once, and Full Access is confirmed before the first write. "
                        + String.Join("; ", touches)
                );
            }
            // With the checks passed the next Commit neither waits nor asks again.
            fixture.Storage.AppendAudit(fixture.SystemId, "A SYNTHETIC ACTION");
            Exception second = new InvalidOperationException("The second Commit did not end.");
            ShareTouchProbe.Start();
            string[] later;
            try
            {
                SessionCommit(fixture, (answer, error) => second = error).Join(60000);
            }
            finally
            {
                later = ShareTouchProbe.Stop(fixture.Shared);
            }
            Assert(
                second == null && !later.Any(touch => touch.StartsWith("fence-read ", StringComparison.Ordinal)),
                "A Commit after the checks passed does not read the fence for them. " + second
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The background Commit makes the checks itself in a new launcher run and says so in its progress, which the status
    // of the job answers from.
    private static void RunQuickCommitJobShowsWait(string parent)
    {
        PortableStorage first;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "sq-job", out first);
        first.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
        first.Dispose();
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            Assert(
                storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                "The page session takes Full Access in the new launcher run."
            );
            StartCommitJob(storage, fixture);
            bool shown = false;
            PortableStorage.AuditShareProbeForTests = probe =>
                shown |= CommitProgress(storage, fixture.SystemId) == "start-checks";
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && shown
                    && CommitProgress(storage, fixture.SystemId) != "start-checks",
                "The background Commit says that it finishes the start-up checks. " + run.Message
            );
        }
    }

    // Full Access is released, or another computer takes it over, while the Commit waits for the run or makes the
    // checks itself. The Commit stops with nothing copied, and the work is kept.
    private static void RunQuickCommitLosesFullAccess(string parent, string loss, string moment)
    {
        bool waiting = moment == "waiting";
        MoveFixture fixture = NewQuickFixture(
            parent,
            "sq-" + (loss == "released" ? "rel" : "take") + (waiting ? "-wait" : "-check")
        );
        try
        {
            AddWaitingDocument(fixture, "Lost");
            string section = GateSections(fixture.Shared).Single(),
                document = SharePath(fixture, (string)fixture.Artifacts[0]["path"]),
                catalog = Sha256(File.ReadAllBytes(GateCatalog(fixture.Shared)));
            bool lost = false;
            Action lose = () =>
            {
                if (lost)
                    return;
                lost = true;
                if (loss == "released")
                    fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                else
                    MoveCommitJobFence(new CommitJobFixture { Shared = fixture.Shared });
            };
            Exception refusal = null;
            using (var held = new ManualResetEvent(false))
            using (var go = new ManualResetEvent(false))
            using (var reads = new BackgroundReads(fixture))
            {
                if (waiting)
                {
                    reads.Opening = (file, count, locked) =>
                    {
                        if (file != section)
                            return;
                        held.Set();
                        go.WaitOne(60000);
                    };
                    Assert(Deferred(QuickStart(fixture)), "The start is a fast one.");
                }
                else
                    PortableStorage.AuditShareProbeForTests = probe => lose();
                Thread commit = SessionCommit(fixture, (answer, error) => refusal = error);
                if (waiting)
                {
                    Assert(held.WaitOne(30000) && !commit.Join(200), "The Commit waits for the run.");
                    lose();
                    go.Set();
                }
                Assert(commit.Join(60000), "The Commit ends.");
            }
            PortableStorage.AuditShareProbeForTests = null;
            Assert(
                lost
                    && refusal is PublicationLeaseLostException
                    && !File.Exists(document)
                    && Sha256(File.ReadAllBytes(GateCatalog(fixture.Shared))) == catalog
                    && fixture
                        .Storage.ReadWorkingManifest(fixture.SystemId)
                        .Contains((string)fixture.Artifacts[0]["filename"])
                    && CommitProgress(fixture.Storage, fixture.SystemId) != "start-checks",
                "Full Access "
                    + loss
                    + " while "
                    + moment
                    + ": the Commit copies nothing and keeps the work. "
                    + refusal
            );
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
            fixture.Storage.Dispose();
        }
    }
}
