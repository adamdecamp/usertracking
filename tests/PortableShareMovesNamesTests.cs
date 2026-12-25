using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Commit requests older than a file move's result: sent again after the move was finished, or after its review was
// dismissed. The records must name the file where it is, with its own hash. Also the copy a stopped Commit made under a
// free archive name, the job's counts when only an old copy was left to remove, and the status while audit lines wait.
// The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveNames(string parent)
    {
        RunShareMoveResentReservedName(parent);
        RunShareMoveResentOtherContainer(parent);
        RunShareMoveResentAfterReopen(parent);
        RunShareMoveNamesOfOthers(parent);
        RunShareMoveDismissedAfterFailure(parent);
        RunShareMoveDismissedCopyLeft(parent);
        RunShareMoveDismissedNameOfOther(parent);
        RunShareMoveIntendedNameTaken(parent);
        RunShareMoveReservedCopyReused(parent);
        RunShareMoveJobRetiredOnly(parent);
        RunShareMoveStatusWaitingLines(parent);
        RunShareMoveNamesDamaged(parent);
    }

    private static string MoveNamesFile(MoveFixture fixture)
    {
        return Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            "System",
            "workspace-move-names.json"
        );
    }

    // Runs the fixture's next Commit up to stage, or to the end when stage is null; the next Publish sends the same
    // request again.
    private static string RunThenResend(MoveFixture fixture, string stage)
    {
        if (stage != null)
            return StopAfterRecords(fixture, stage);
        Publish(fixture);
        fixture.Revision--;
        return "completed";
    }

    private static readonly string[] ResendStages = { "move-retire-map-written", "publication-local-finalize", null };

    // The archive took _1 because an unrecorded file has the planned name. The request that still names the planned
    // name publishes the records at _1.
    private static void RunShareMoveResentReservedName(string parent)
    {
        for (int index = 0; index < ResendStages.Length; index++)
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-resend-name-" + index);
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "ResendName");
                string planned = ArchivePath(fixture, artifact),
                    reserved = ArchivePath(fixture, artifact, "_1"),
                    stopped;
                byte[] foreign = AddSharedFile(fixture, planned, "unrecorded file at the planned name");
                QueueArchive(fixture, artifact);
                stopped = RunThenResend(fixture, ResendStages[index]);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    string failure = RefusalMessage(() => Publish(fixture));
                    fixture.Revision--;
                    Assert(
                        stopped != null
                            && failure == null
                            && ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved })
                            && RecordedHash(fixture, reserved)
                                == Sha256(File.ReadAllBytes(SharePath(fixture, reserved)))
                            && File.ReadAllBytes(SharePath(fixture, planned)).SequenceEqual(foreign)
                            && ArchiveFiles(fixture).Length == 2,
                        "The same request after "
                            + (ResendStages[index] ?? "a finished Commit")
                            + " keeps the records at the name Commit chose: "
                            + failure
                            + " "
                            + String.Join(", ", ReadOnlyPaths(fixture))
                    );
                }
                // The page took the result: nothing has to be followed any more.
                fixture.Revision++;
                PointArtifact(artifact, reserved);
                Publish(fixture);
                Assert(
                    !File.Exists(MoveNamesFile(fixture)) && ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved }),
                    "A request with the new name ends the mapping."
                );
            }
        }
    }

    // The archive was uploaded from a local ZIP in another container: the request that still has the old container's
    // hash publishes the new one.
    private static void RunShareMoveResentOtherContainer(string parent)
    {
        for (int index = 0; index < ResendStages.Length; index++)
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-resend-hash-" + index);
            using (fixture.Storage)
            {
                AddLocalDocument(fixture, "ResendHash");
                Dictionary<string, object> artifact = fixture.Artifacts.Single();
                string source = (string)artifact["path"];
                AddSharedFile(fixture, source, "local ResendHash");
                Publish(fixture);
                Dictionary<string, object> entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[source];
                artifact["sha256"] = entry["publishedSha256"];
                string archived = ArchivePath(fixture, artifact);
                QueueArchive(fixture, artifact);
                File.WriteAllBytes(SharePath(fixture, source), TaggedPdf("changed before the upload"));
                RunThenResend(fixture, ResendStages[index]);
                string failure = RefusalMessage(() => Publish(fixture)),
                    stored = Sha256(File.ReadAllBytes(SharePath(fixture, archived)));
                Assert(
                    failure == null
                        && stored != (string)artifact["sha256"]
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                        && RecordedHash(fixture, archived) == stored,
                    "The same request after "
                        + (ResendStages[index] ?? "a finished Commit")
                        + " keeps the hash of the uploaded file: "
                        + failure
                );
            }
        }
    }

    // Stopped after the records file, then the system is opened again, which finishes the move: a request from before
    // that still follows it.
    private static void RunShareMoveResentAfterReopen(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-resend-reopen");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "ResendReopen");
            string reserved = ArchivePath(fixture, artifact, "_1");
            AddSharedFile(fixture, ArchivePath(fixture, artifact), "unrecorded file before the reopen");
            QueueArchive(fixture, artifact);
            StopAfterRecords(fixture, "publication-manifest-committed");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved }),
                "A request from before the system was opened again follows the move: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // After the archive took _1, the planned name gets a record of its own: another Document's records are never
    // pointed at _1, whether the request still has the old name or not.
    private static void RunShareMoveNamesOfOthers(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-resend-others");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "ResendOthers");
            string planned = ArchivePath(fixture, artifact),
                reserved = ArchivePath(fixture, artifact, "_1"),
                foreign = Sha256(AddSharedFile(fixture, planned, "file that gets its own record"));
            QueueArchive(fixture, artifact);
            Publish(fixture);
            AddRecord(fixture, planned, foreign);
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved, planned })
                    && RecordedHash(fixture, planned) == foreign,
                "Only the moved Document's records follow: " + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // A move left for review by a Commit that then failed: the page still names the intended path. Keep Where It Is
    // says where the records go back to, and a request that still names the intended path is published at the old name.
    private static void RunShareMoveDismissedAfterFailure(string parent)
    {
        foreach (string action in new[] { "archive", "relabel" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-dismissed-" + action);
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "Dismissed");
                string source = (string)artifact["path"],
                    intended = action == "archive" ? ArchivePath(fixture, artifact) : DocumentPath("DismissedRenamed"),
                    failure;
                Queue(fixture, source, intended, action, null);
                PointArtifact(artifact, intended);
                AddLocalDocument(fixture, "DismissedEvidence");
                string evidence = DocumentPath("DismissedEvidence");
                PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
                using (Lock(fixture, source))
                    failure = CommitFailure(fixture);
                Assert(failure != null && ReviewOf(fixture, source) != null, "The Commit fails after the review.");
                Dictionary<string, object> dismissed = PostReview(fixture, "dismiss", source, source);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Publish(fixture);
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { source, evidence })
                            && ReadOnlyPaths(fixture).All(path => File.Exists(SharePath(fixture, path))),
                        action
                            + ": after Keep Where It Is the records name the file where it is: "
                            + String.Join(", ", ReadOnlyPaths(fixture))
                    );
                }
                Assert(
                    dismissed.ContainsKey("from")
                        && (string)dismissed["from"] == intended
                        && (string)dismissed["to"] == source
                        && Strings(dismissed["sha256"]).Contains((string)artifact["sha256"]),
                    action + ": the page is told where its records go back to: " + Json.Serialize(dismissed)
                );
                PointArtifact(artifact, source);
                Publish(fixture);
                Assert(!File.Exists(MoveNamesFile(fixture)), "A Commit with the records at the old name ends it.");
                // The dismissed name is free for a later move of the same Document.
                Queue(fixture, source, intended, action, null);
                PointArtifact(artifact, intended);
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).SequenceEqual(new[] { intended, evidence })
                        && File.Exists(SharePath(fixture, intended))
                        && !File.Exists(SharePath(fixture, source)),
                    action + ": the same move queued again later is applied."
                );
            }
        }
    }

    // A Commit that stopped had copied the file to its new name. The next one leaves the move for review, because the
    // records name the old path as well, and the copy stays, because a record named it. After Keep Where It Is a
    // request that still names the intended path is published at the old name, where the Document is kept: the file
    // never had the intended name, so the copy there does not keep the record (ShareMoveName.Moved).
    private static void RunShareMoveDismissedCopyLeft(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-dismissed-copy");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "DismissedCopy");
            string source = (string)artifact["path"],
                intended = DocumentPath("DismissedCopyRenamed");
            Queue(fixture, source, intended, "relabel", null);
            PointArtifact(artifact, intended);
            string stopped = PublishStoppedAt(fixture, "move-copy");
            Dictionary<string, object> second = AddRecord(fixture, source, (string)artifact["sha256"]);
            Publish(fixture);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && ReviewOf(fixture, source) != null
                    && File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, intended)),
                "The move is left for review with the stopped Commit's copy at the intended name: " + stopped
            );
            fixture.Artifacts.Remove(second);
            PostReview(fixture, "dismiss", source, source);
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { source }) && File.Exists(SharePath(fixture, source)),
                "After Keep Where It Is the record goes back, also with a copy at the intended name: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // The intended name is another Document's: dismissing the review leaves that Document's records alone.
    private static void RunShareMoveDismissedNameOfOther(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-dismissed-other");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "DismissedOther");
            string source = (string)artifact["path"],
                planned = ArchivePath(fixture, artifact),
                foreign = Sha256(AddSharedFile(fixture, planned, "another recorded Document"));
            AddRecord(fixture, planned, foreign);
            Publish(fixture);
            QueueArchive(fixture, artifact);
            Publish(fixture);
            Assert(ReviewOf(fixture, source) != null, "A name another Document has is left for review.");
            Dictionary<string, object> dismissed = PostReview(fixture, "dismiss", source, source);
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { source, planned })
                    && RecordedHash(fixture, planned) == foreign
                    && dismissed.ContainsKey("sha256")
                    && !Strings(dismissed["sha256"]).Contains(foreign),
                "Only the dismissed Document's records go back: " + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // After a Commit that left a move for review failed, another Document's move takes the intended name. The request that
    // still names it for both is published with each Document at its own file, whether the review waits or was dismissed.
    private static void RunShareMoveIntendedNameTaken(string parent)
    {
        foreach (bool dismiss in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-intended-taken" + (dismiss ? "-kept" : ""));
            using (fixture.Storage)
            {
                Dictionary<string, object> first = CommitDocument(fixture, "TakenFirst"),
                    second = CommitDocument(fixture, "TakenSecond");
                string source = (string)first["path"],
                    intended = DocumentPath("TakenName"),
                    evidence = DocumentPath("TakenEvidence");
                Queue(fixture, source, intended, "relabel", null);
                PointArtifact(first, intended);
                AddLocalDocument(fixture, "TakenEvidence");
                PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
                using (Lock(fixture, source))
                    CommitFailure(fixture);
                if (dismiss)
                    PostReview(fixture, "dismiss", source, source);
                Queue(fixture, (string)second["path"], intended, "relabel", null);
                PointArtifact(second, intended);
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).SequenceEqual(new[] { source, intended, evidence })
                        && RecordedHash(fixture, intended) == (string)second["sha256"]
                        && Sha256(File.ReadAllBytes(SharePath(fixture, intended))) == (string)second["sha256"]
                        && File.Exists(SharePath(fixture, source)),
                    (dismiss ? "Dismissed: " : "Waiting: ")
                        + "each Document is recorded at its own file: "
                        + String.Join(", ", ReadOnlyPaths(fixture))
                );
            }
        }
    }

    // P changed and Q is taken, so the local copy is uploaded to _1, and the Commit stops before the map has that name:
    // the next one uses that copy instead of uploading another.
    private static void RunShareMoveReservedCopyReused(string parent)
    {
        foreach (bool duringCopy in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-reuse" + (duringCopy ? "-copy" : ""));
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "Reused");
                string source = (string)artifact["path"],
                    planned = ArchivePath(fixture, artifact),
                    reserved = ArchivePath(fixture, artifact, "_1");
                byte[] committed = File.ReadAllBytes(SharePath(fixture, source)),
                    changed = TaggedPdf("changed before the copy");
                QueueArchive(fixture, artifact);
                if (duringCopy)
                    // The name is taken while P, still unchanged, is copied; P changes after the stop.
                    PortableStorage.BeforeShareMoveCopyForTests = relative =>
                        AddSharedFile(fixture, planned, "took the planned name");
                else
                {
                    AddSharedFile(fixture, planned, "took the planned name");
                    File.WriteAllBytes(SharePath(fixture, source), changed);
                }
                PortableStorage.FailAfterStageForTests = "move-copy";
                try
                {
                    CommitFailure(fixture);
                }
                finally
                {
                    PortableStorage.BeforeShareMoveCopyForTests = null;
                }
                fixture.Revision--;
                if (duringCopy)
                    File.WriteAllBytes(SharePath(fixture, source), changed);
                Assert(File.Exists(SharePath(fixture, reserved)), "The stopped Commit made its copy at _1.");
                Dictionary<string, object> result = Publish(fixture);
                Assert(
                    ArchiveFiles(fixture)
                        .OrderBy(path => path, StringComparer.Ordinal)
                        .SequenceEqual(new[] { planned, reserved }.OrderBy(path => path, StringComparer.Ordinal))
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved })
                        && File.ReadAllBytes(SharePath(fixture, reserved)).SequenceEqual(committed)
                        && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(changed)
                        && MoveCount(result, "applied") == 1,
                    "The re-run records the copy the stopped Commit made: " + String.Join(", ", ArchiveFiles(fixture))
                );
            }
        }
    }

    // A job that published evidence and left an old copy behind, then stopped before it saved its result. Its next run
    // only removes that old copy, so the COMMIT line still says the counts are unknown.
    private static void RunShareMoveJobRetiredOnly(string parent)
    {
        foreach (bool givenUp in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-job-retired" + (givenUp ? "-given-up" : ""));
            using (fixture.Storage)
            {
                Dictionary<string, object> applied = CommitDocument(fixture, "RetiredApplied"),
                    reviewed = CommitDocument(fixture, "RetiredReviewed");
                string oldCopy = (string)applied["path"];
                QueueArchive(fixture, applied);
                QueueArchive(fixture, reviewed);
                AddLocalDocument(fixture, "RetiredEvidence");
                File.Delete(SharePath(fixture, DocumentPath("RetiredReviewed")));
                HandToJob(fixture);
                PortableStorage.CommitJob job = fixture.Storage.LoadCommitJob(fixture.SystemId).Job;
                job.PublishStarted = true;
                InvokePrivate(fixture.Storage, "SaveCommitJob", job);
                PortableStorage.CommitJobRunResult run;
                FileStream pin = Pin(fixture, oldCopy);
                try
                {
                    // With givenUp, the job's next run is the fifth attempt and lists the old copy instead.
                    for (int attempt = 0; attempt < (givenUp ? 4 : 1); attempt++)
                        fixture.Storage.PublishWorkspace(fixture.SystemId, job.Envelope, () => true);
                    if (!givenUp)
                        pin.Dispose();
                    run = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                }
                finally
                {
                    pin.Dispose();
                }
                string[] commits = AuditActions(fixture)
                    .Where(action => action.StartsWith("COMMIT LOCAL WORKSPACE: ", StringComparison.Ordinal))
                    .ToArray();
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && File.Exists(SharePath(fixture, oldCopy)) == givenUp
                        && ReviewItems(fixture).Any(item => (string)item["kind"] == "old-copy") == givenUp
                        && commits.Length == 1
                        && commits[0].Contains("counts are unknown"),
                    "A resumed job that only handled an old copy gives no false counts: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // While audit lines wait, the status never says there is nothing to commit: the page then calls the Commit that
    // writes them.
    private static void RunShareMoveStatusWaitingLines(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-status-lines");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "StatusLines");
            string source = (string)artifact["path"];
            QueueArchive(fixture, artifact);
            PortableStorage.BeforeShareMoveAuditAppendForTests = id =>
            {
                throw new IOException("The audit log is busy.");
            };
            Dictionary<string, object> result;
            try
            {
                using (Lock(fixture, source))
                    result = Publish(fixture);
            }
            finally
            {
                PortableStorage.BeforeShareMoveAuditAppendForTests = null;
            }
            Func<Dictionary<string, object>> status = () =>
                Decode(
                    fixture.Storage.WorkspaceStatus(
                        fixture.SystemId,
                        System.Text.Encoding.UTF8.GetBytes("{\"stateHash\":\"" + (string)result["stateHash"] + "\"}")
                    )
                );
            Dictionary<string, object> waiting = status();
            Assert(
                Equals(waiting["noChanges"], false)
                    && waiting.ContainsKey("moveAuditPending")
                    && Equals(waiting["moveAuditPending"], true),
                "The status says that audit lines wait: " + Json.Serialize(waiting)
            );
            PointArtifact(artifact, source);
            fixture.Revision--;
            result = Publish(fixture);
            Dictionary<string, object> written = status();
            Assert(
                Equals(result["noChanges"], true)
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1
                    && Equals(written["moveAuditPending"], false),
                "After the Commit that wrote them nothing waits: " + Json.Serialize(written)
            );
        }
    }

    // Damaged names stop the Commit once, with nothing published, instead of publishing an old name unseen.
    private static void RunShareMoveNamesDamaged(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-names-damaged");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "NamesDamaged");
            string reserved = ArchivePath(fixture, artifact, "_1"),
                names = MoveNamesFile(fixture);
            AddSharedFile(fixture, ArchivePath(fixture, artifact), "unrecorded file");
            QueueArchive(fixture, artifact);
            Publish(fixture);
            Assert(File.Exists(names), "The move's names are kept until a request has them.");
            File.WriteAllText(names, "{\"version\":1,\"pro");
            string failure = CommitFailure(fixture);
            Assert(
                failure != null
                    && failure.Contains("The names of files moved at an earlier Commit could not be read")
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved })
                    && !File.Exists(names)
                    && Directory.GetFiles(Path.GetDirectoryName(names), "workspace-move-names.corrupt-*.json").Length
                        == 1,
                "The file is set aside and nothing is published: " + failure
            );
            // The records of the reopened system have the new name.
            var manifest =
                (Dictionary<string, object>)
                    Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["manifest"];
            var user = (Dictionary<string, object>)((object[])manifest["users"])[0];
            PointArtifact(artifact, (string)((Dictionary<string, object>)((object[])user["artifacts"])[0])["path"]);
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved }),
                "After the system is opened again the Commit works."
            );
        }
    }
}
