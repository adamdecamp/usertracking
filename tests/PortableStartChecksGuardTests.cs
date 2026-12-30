using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

// What requests other than Commit do while the start-up checks are pending, and what the next start is told about
// damage found outside the checks (PortableStartChecksGuard.cs). The routes are in PortableStartChecksTests.cs. All
// names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunStartChecksGuard(string parent)
    {
        RunGuardedOlderLayout(parent);
        RunUnarchiveListWritesNothing(parent);
        RunDamageAsksForCompleteCheck(parent, "complete check");
        RunDamageAsksForCompleteCheck(parent, "Commit");
        RunDamageNotBelievedWithoutFullAccess(parent, true);
        RunDamageNotBelievedWithoutFullAccess(parent, false);
        RunWaitingBackupKeepsCompleteCheck(parent);
        RunStartChecksProgressRemoved(parent);
    }

    // A file in an older layout cannot be queued, so it would be changed in the system folder at once. Each handler
    // refuses that before its first write while the checks are pending, a batch keeps the text for that one file, and a
    // file the ledger can hold is queued. Once the checks have passed the older file is moved.
    private static void RunGuardedOlderLayout(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sg-older");
        try
        {
            string older = "User Evidence/GOV/" + OrganizeName("GuardOlder"),
                current = "Organizations/GOV/" + OrganizeName("GuardCurrent");
            byte[] bytes = AddSharedFile(fixture, older, "guard older layout");
            AddSharedFile(fixture, current, "guard current layout");
            Assert(Deferred(QuickStart(fixture)), "The start is a fast one.");
            string refusal =
                "The start-up checks are still running. Try again when the health line shows they are finished.";
            var handlers = new Dictionary<string, Func<string>>
            {
                { "archive", () => fixture.Storage.ArchiveEvidence(fixture.SystemId, older) },
                { "organize", () => fixture.Storage.OrganizeEvidence(fixture.SystemId, older, "DoD Cyber Cert") },
                {
                    "normalize",
                    () =>
                        fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, older, OrganizeName("GuardRenamed"))
                },
                {
                    "relabel",
                    () =>
                        fixture.Storage.RelabelUserEvidence(
                            fixture.SystemId,
                            older,
                            "GOV",
                            "DoD Cyber Cert",
                            OrganizeName("GuardRelabeled"),
                            Sha256(bytes),
                            false
                        )
                },
                { "rework", () => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, older) },
            };
            string before = SystemFolderSnapshot(fixture.Shared);
            foreach (KeyValuePair<string, Func<string>> handler in handlers)
            {
                ShareTouchProbe.Start();
                string answer;
                string[] touches;
                try
                {
                    answer = RefusalMessage(() => handler.Value());
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                Assert(
                    answer == "StartChecksRefusedException: " + refusal
                        && GateShareWrites(touches).Length == 0
                        && !touches.Any(touch => touch.StartsWith("recover-transactions ", StringComparison.Ordinal))
                        && SystemFolderSnapshot(fixture.Shared) == before,
                    handler.Key
                        + " refuses the older file while the checks are pending and writes nothing. "
                        + answer
                        + " "
                        + String.Join("; ", touches)
                );
            }
            Dictionary<string, object>[] batch = RunBatch(
                fixture,
                "organize-batch",
                new[] { older, "DoD Cyber Cert" },
                new[] { current, "DoD Cyber Cert" }
            );
            Assert(
                (string)batch[0]["error"] == refusal
                    && Equals(RunResult(batch[1])["queued"], true)
                    && SystemFolderSnapshot(fixture.Shared) == before,
                "A batch names the refusal for the one file and queues the other. " + Json.Serialize(batch)
            );
            BeginChecks(fixture);
            WaitForChecks(fixture);
            Dictionary<string, object> archived = Decode(handlers["archive"]());
            Assert(
                !File.Exists(SharePath(fixture, older))
                    && File.Exists(SharePath(fixture, (string)archived["archived"])),
                "Once the checks have passed the older file is moved at once. " + Json.Serialize(archived)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Choosing files to unarchive only reads the system folder while the checks are pending: an interrupted transaction
    // there is left for them. Once they have passed it is completed first, as before.
    private static void RunUnarchiveListWritesNothing(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sg-list");
        try
        {
            Assert(Deferred(QuickStart(fixture)), "The start is a fast one.");
            string folder = Path.Combine(fixture.Shared, "Organizations", "GOV", "GOV Archive"),
                source = Path.Combine(folder, "synthetic-source.pdf");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(source, PdfBytes());
            string journal =
                    (string)InvokePrivate(
                        fixture.Storage,
                        "BeginTransaction",
                        fixture.Shared,
                        "rename",
                        source,
                        Path.Combine(folder, "synthetic-destination.pdf"),
                        Sha256(File.ReadAllBytes(source)),
                        ""
                    ),
                before = SystemFolderSnapshot(fixture.Shared);
            fixture.Storage.ListUnarchiveCandidates(fixture.SystemId, new[] { folder }, true);
            Assert(
                File.Exists(journal) && SystemFolderSnapshot(fixture.Shared) == before,
                "Listing files to unarchive writes nothing to the system folder before the checks have passed."
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            fixture.Storage.ListUnarchiveCandidates(fixture.SystemId, new[] { folder }, true);
            Assert(!File.Exists(journal), "After the checks an interrupted transaction is completed.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Damage found by the complete check, or by the check of the records every Commit makes, is known at the next
    // start, also in another launcher run: it makes the complete check until one passes. Commit itself is only refused
    // while the damage is there.
    private static void RunDamageAsksForCompleteCheck(string parent, string finder)
    {
        bool commit = finder == "Commit";
        MoveFixture fixture = NewQuickFixture(parent, commit ? "sg-commit" : "sg-complete");
        try
        {
            string section = GateSections(fixture.Shared).Single();
            byte[] good = File.ReadAllBytes(section),
                damaged = good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray();
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            File.WriteAllBytes(section, damaged);
            if (commit)
            {
                AddWaitingDocument(fixture, "Needed");
                AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11);
                RefusedCommit(fixture, "A section is damaged after the checks passed");
            }
            else
                RefusalMessage(() => fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "complete"));
            Assert(
                fixture.Storage.StartChecksSummary(fixture.SystemId)
                    == QuickSummary("passed", "passed", "passed", 0).Replace("needed=false", "needed=true")
                    && fixture.Storage.StartChecksRefusalText(fixture.SystemId) == null,
                "Damage found by the "
                    + finder
                    + " asks for the complete check at the next start and refuses nothing by itself. "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
            );
            for (int start = 0; start < 2; start++)
            {
                RestartForQuick(fixture, parent);
                Assert(
                    RefusalMessage(() => QuickStart(fixture))
                        == "InvalidDataException: A records section failed its SHA-256 integrity check.",
                    "After damage found by the " + finder + " start " + start + " makes the complete check."
                );
            }
            File.WriteAllBytes(section, good);
            RestartForQuick(fixture, parent);
            Assert(
                !Deferred(QuickStart(fixture))
                    && fixture.Storage.StartChecksSummary(fixture.SystemId).EndsWith(";needed=false"),
                "The complete check that passes forgets it."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Another computer takes Full Access over while Commit reads damaged records, first (in the checks Commit makes
    // itself) or in its own check of the records. The damage may be that computer's half-written records: Commit stops
    // for Full Access, does not read (and so does not write) a second time, and nothing is remembered.
    private static void RunDamageNotBelievedWithoutFullAccess(string parent, bool stages)
    {
        MoveFixture fixture = NewQuickFixture(parent, stages ? "sg-fence-stage" : "sg-fence-gate");
        try
        {
            if (!stages)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            AddWaitingDocument(fixture, "Fence");
            AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11);
            string section = GateSections(fixture.Shared).Single();
            byte[] good = File.ReadAllBytes(section);
            File.WriteAllBytes(section, good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            int failures = 0;
            Exception refusal = null;
            string[] touches;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "commit-records-check-failed" && ++failures == 1)
                    MoveCommitJobFence(new CommitJobFixture { Shared = fixture.Shared });
            };
            ShareTouchProbe.Start();
            try
            {
                Assert(
                    SessionCommit(fixture, (answer, error) => refusal = error).Join(60000),
                    "The Commit ends when Full Access was taken over."
                );
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                touches = ShareTouchProbe.Stop(fixture.Shared);
            }
            Assert(
                failures == 1
                    && refusal is PublicationLeaseLostException
                    && touches.Count(touch => touch.StartsWith("recover-transactions ", StringComparison.Ordinal)) == 1
                    && fixture
                        .Storage.StartChecksSummary(fixture.SystemId)
                        .EndsWith(";failure=none;unfinished=0;needed=false"),
                "Damage read without Full Access is not believed. "
                    + failures.ToString(CultureInfo.InvariantCulture)
                    + " "
                    + fixture.Storage.StartChecksSummary(fixture.SystemId)
                    + " "
                    + refusal
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A backup that Commit could not write waits until the launcher is idle or the operator logs off. A start in the same launcher run
    // would set the checks back to pending and the backup would be skipped, so it makes the complete check.
    private static void RunWaitingBackupKeepsCompleteCheck(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sg-backup");
        try
        {
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            PortableStorage.FailAfterStageForTests = "commit-backup";
            try
            {
                Publish(fixture);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            var waiting = (IDictionary)
                typeof(PortableStorage)
                    .GetField("pendingBackups", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(fixture.Storage);
            Assert(waiting.Count == 1, "The backup of the Commit waits.");
            Assert(
                !Deferred(QuickStart(fixture)) && fixture.Storage.StartChecksAllowWrites(fixture.SystemId),
                "While a backup waits to be written the complete check is made."
            );
            waiting.Clear();
            Assert(Deferred(QuickStart(fixture)), "With no backup waiting the start is a fast one.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // The progress that says Commit waits for the checks: a reader that holds the file for a moment does not keep it,
    // the next Commit removes one that was left, and the progress of another phase stays.
    private static void RunStartChecksProgressRemoved(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sg-progress");
        try
        {
            string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                file = Path.Combine(workspace, "System", "workspace-publication-live.json");
            Action finish = () =>
                InvokeMethod(
                    fixture.Storage,
                    "FinishStartChecksForCommit",
                    fixture.SystemId,
                    null,
                    (Action)(() => { })
                );
            InvokePrivate(fixture.Storage, "ShowStartChecksProgress", workspace);
            Assert(CommitProgress(fixture.Storage, fixture.SystemId) == "start-checks", "The progress is shown.");
            using (var opened = new ManualResetEvent(false))
            {
                var reader = new Thread(() =>
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        opened.Set();
                        Thread.Sleep(120);
                    }
                });
                reader.Start();
                opened.WaitOne(10000);
                InvokePrivate(fixture.Storage, "RemoveStartChecksProgress", fixture.SystemId);
                reader.Join();
            }
            Assert(!File.Exists(file), "The progress is removed although it was being read for a moment.");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            InvokePrivate(fixture.Storage, "ShowStartChecksProgress", workspace);
            finish();
            Assert(!File.Exists(file), "A Commit that begins with the checks passed removes one that was left.");
            InvokePrivate(fixture.Storage, "ShowStartChecksProgress", workspace);
            InvokeMethod(fixture.Storage, "WriteLiveProgress", workspace, "documents", "", 0, 0, null);
            finish();
            Assert(File.Exists(file), "The progress of another phase is left alone.");
            File.Delete(file);
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    private static void InvokeMethod(object target, string name, params object[] arguments)
    {
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(target, arguments);
    }
}
