using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Archive recovery in a Full Rescan queues its moves (local-first PR 9h, PortableRestoreActiveQueue.cs), and no move
// route changes the system folder for a file under Organizations. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string RestoreArchive = "Organizations/GOV/GOV Archive/2026-01-02/";

    internal static void RunRestoreActiveQueue(string parent)
    {
        RunRestoreMissing(parent);
        RunRestoreStopped(parent);
        RunRestoreHeld(parent);
        RunRestoreSettled(parent);
        RunRestoreChained(parent);
        RunRestoreActiveNames(parent);
        RunRestoreAnswers(parent);
        RunRestoreRefusals(parent);
        RunRestoreOvertaken(parent);
        RunRestoreRetried(parent);
        RunRestoreOldCopies(parent);
        RunMoveRoutesWriteNothing(parent);
    }

    // The three things the records can say of an archived file before Apply.
    private enum RestoreRecord
    {
        Target,
        Archived,
        Elsewhere,
    }

    private static Dictionary<string, object>[] RestoreRows(Dictionary<string, object> answer, string list = "restored")
    {
        return ((object[])answer[list]).Cast<Dictionary<string, object>>().ToArray();
    }

    private static bool IsQueuedRestore(Dictionary<string, object> answer, string source, string target)
    {
        Dictionary<string, object>[] rows = RestoreRows(answer);
        return RestoreRows(answer, "errors").Length == 0
            && rows.Length == 1
            && rows[0].ContainsKey("queued")
            && Equals(rows[0]["queued"], true)
            && Equals(rows[0]["alreadyActive"], false)
            && (string)rows[0]["source"] == source
            && (string)rows[0]["path"] == target;
    }

    private static bool WaitsAsRestore(MoveFixture fixture, string source, string target)
    {
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        return LedgerSource(fixture, target) == source
            && map[target].ContainsKey(HeldField)
            && MapText(map[target], "shareMoveAction") == "restore"
            && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 5
            && File.Exists(SharePath(fixture, source))
            && !File.Exists(SharePath(fixture, target));
    }

    // An archived file with a record, committed as the records say, and its move back queued by a Full Rescan. The
    // system folder does not change. record: the artifact of the run's records.
    private static void NewRestore(
        MoveFixture fixture,
        string tag,
        RestoreRecord names,
        out Dictionary<string, object> record,
        out string source,
        out string target
    )
    {
        target = DocumentPath(tag);
        source = RestoreArchive + Path.GetFileName(target);
        string path =
            names == RestoreRecord.Target ? target
            : names == RestoreRecord.Archived ? source
            : OrganizeTraining + Path.GetFileName(target);
        record = RecordFile(fixture, path, Sha256(AddSharedFile(fixture, source, "restore " + tag)));
        Publish(fixture);
        QueueRestore(fixture, path, source, target);
    }

    private static void QueueRestore(MoveFixture fixture, string path, string source, string target)
    {
        StartFullRescan(fixture);
        string before = ShareState(fixture);
        Dictionary<string, object> answer = RecoverActive(fixture, path, Path.GetFileName(target));
        Assert(
            IsQueuedRestore(answer, source, target)
                && ShareState(fixture) == before
                && WaitsAsRestore(fixture, source, target),
            "Archive recovery queues the move and changes nothing on the system folder: " + Json.Serialize(answer)
        );
    }

    // The record names the place the file is missing from, so the first Commit puts it back, with the review open. The
    // same for a Document this computer committed and has a copy of, and for one whose archive it did itself.
    private static void RunRestoreMissing(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-missing");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Missing", RestoreRecord.Target, out record, out source, out target);
            Dictionary<string, object> run = RunRestorePipeline(fixture);
            Assert(
                ScanPaths(run).Contains(target) && !ScanPaths(run).Contains(source),
                "The scan of the run lists the file at its place: " + String.Join(", ", ScanPaths(run))
            );
            SaveSyncReview(fixture);
            AssertRestored(fixture, source, target);

            Dictionary<string, object> known = CommitDocument(fixture, "Known");
            target = (string)known["path"];
            source = RestoreArchive + Path.GetFileName(target);
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, source)));
            File.Move(SharePath(fixture, target), SharePath(fixture, source));
            QueueRestore(fixture, target, source, target);
            var entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[target];
            Assert(
                entry.ContainsKey("publishedSha256") && !entry.ContainsKey("shareMoveOnly"),
                "The entry of a known Document moves with it: " + Json.Serialize(entry)
            );
            SaveSyncReview(fixture);
            AssertRestored(fixture, source, target);

            // A Document that this computer archived has its entry at the archived file already.
            Dictionary<string, object> archived = CommitDocument(fixture, "Twice");
            target = (string)archived["path"];
            source = ArchivePath(fixture, archived);
            Queue(fixture, target, source, "archive", null);
            PointArtifact(archived, source);
            Publish(fixture);
            QueueRestore(fixture, source, source, target);
            PointArtifact(archived, target);
            ClearSyncReview(fixture);
            AssertRestored(fixture, source, target);
        }
    }

    // The records name the place from the start, so this Commit writes the same records again. It is stopped, and
    // finished by the next Commit or by opening the system first. (The sweep has the restores that the records follow.)
    private static void RunRestoreStopped(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-stopped");
        using (fixture.Storage)
        {
            string[] stops =
            {
                "moves-staging",
                "move-copy",
                "publication-evidence-verified",
                "publication-prepared",
                "manifest-write",
                "publication-manifest-committed",
                "move-retire",
                "move-retire-map-written",
            };
            for (int index = 0; index < 2 * stops.Length; index++)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Stop" + index, RestoreRecord.Target, out record, out source, out target);
                byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
                StopCommit(fixture, stops[index / 2]);
                if (index % 2 == 1)
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                else
                    fixture.Revision--; // The same request again.
                Publish(fixture);
                Assert(
                    !File.Exists(SharePath(fixture, source))
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && ReadOnlyPaths(fixture).Contains(target)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ")
                            + Logged(fixture, "COMMIT FILE MOVE ALREADY DONE: ")
                            == index + 1,
                    "A Commit that stopped at "
                        + stops[index / 2]
                        + " is finished with one line: "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    private static Dictionary<string, object> RunRestorePipeline(MoveFixture fixture)
    {
        return Decode(fixture.Storage.RunSyncPipeline(fixture.SystemId, "restore-rules", true, null, false));
    }

    private static void AssertRestored(MoveFixture fixture, string source, string target)
    {
        byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
        Dictionary<string, object> result = Publish(fixture);
        Assert(
            MoveCount(result, "applied") == 1
                && MoveCount(result, "reviewed") + MoveCount(result, "held") == 0
                && MoveLines(result) == ""
                && !File.Exists(SharePath(fixture, source))
                && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                && ReadOnlyPaths(fixture).Contains(target)
                && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                && ConfirmMoves(fixture, target) == "yes",
            "Commit puts the archived file back: " + Json.Serialize(result) + LoggedMoves(fixture)
        );
    }

    // The record names the archived file, or a third path: a Commit with the review open leaves the move waiting. After
    // Apply it is done; when the review is dropped it is cancelled with one line, never left for review, and the next
    // Full Rescan finds the file in the Archive again.
    private static void RunRestoreHeld(string parent)
    {
        foreach (RestoreRecord names in new[] { RestoreRecord.Archived, RestoreRecord.Elsewhere })
        foreach (bool apply in new[] { true, false })
        {
            MoveFixture fixture = NewMoveFixture(parent, "restore-" + names.ToString().ToLowerInvariant() + apply);
            using (fixture.Storage)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Held", names, out record, out source, out target);
                string path = (string)record["path"];
                SaveSyncReview(fixture);
                Dictionary<string, object> open = Publish(fixture);
                Assert(
                    MoveCount(open, "held") == 1
                        && MoveCount(open, "applied") + MoveCount(open, "reviewed") == 0
                        && MoveLines(open) == ""
                        && WaitsAsRestore(fixture, source, target)
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { path })
                        && ConfirmMoves(fixture, target) == "yes",
                    "With the review open the move waits: " + Json.Serialize(open) + LoggedMoves(fixture)
                );
                ClearSyncReview(fixture);
                if (apply)
                {
                    PointArtifact(record, target);
                    AssertRestored(fixture, source, target);
                    continue;
                }
                Dictionary<string, object> dropped = Publish(fixture);
                Assert(
                    MoveCount(dropped, "applied") + MoveCount(dropped, "reviewed") == 0
                        && MoveLines(dropped)
                            == "COMMIT FILE MOVE CANCELLED: "
                                + (
                                    names == RestoreRecord.Archived
                                        ? "records still name " + source
                                        : "no record names " + target
                                )
                        && File.Exists(SharePath(fixture, source))
                        && !File.Exists(SharePath(fixture, target))
                        && LedgerSource(fixture, target) == null
                        && ReviewOf(fixture, source) == null
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { path })
                        && ConfirmMoves(fixture, target) == "no",
                    "A Commit after the review was dropped cancels the move: " + Json.Serialize(dropped)
                );
                QueueRestore(fixture, path, source, target);
            }
        }
    }

    // A Full Rescan first cancels the restores that an earlier run left with no record at their new names, whatever the
    // records name, and queues them again. One whose record is saved at the new name stays.
    private static void RunRestoreSettled(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-settled");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string[] sources = new string[3],
                targets = new string[3];
            foreach (RestoreRecord names in Enum.GetValues(typeof(RestoreRecord)))
            {
                int index = (int)names;
                targets[index] = DocumentPath(names.ToString());
                sources[index] = RestoreArchive + Path.GetFileName(targets[index]);
                RecordFile(
                    fixture,
                    names == RestoreRecord.Target ? targets[index]
                        : names == RestoreRecord.Archived ? sources[index]
                        : OrganizeTraining + Path.GetFileName(targets[index]),
                    Sha256(AddSharedFile(fixture, sources[index], "restore " + names))
                );
            }
            Publish(fixture);
            StartFullRescan(fixture);
            for (int index = 0; index < 3; index++)
            {
                record = fixture.Artifacts[index];
                RecoverActive(fixture, (string)record["path"], Path.GetFileName(targets[index]));
            }
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 3,
                "The requests of one run keep each other's moves."
            );
            string token = MapText(MoveLedgerMap(fixture.Storage, fixture.SystemId)[targets[2]], HeldField);
            StartFullRescan(fixture);
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1
                    && LedgerSource(fixture, targets[0]) == sources[0],
                "The next run cancels the two restores whose records name another path."
            );
            Dictionary<string, object> again = RecoverActive(
                fixture,
                (string)fixture.Artifacts[2]["path"],
                Path.GetFileName(targets[2])
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                IsQueuedRestore(again, sources[2], targets[2])
                    && token != null
                    && MoveCount(result, "applied") == 1
                    && Logged(fixture, "FILE MOVE CANCELLED BEFORE FULL RESCAN: records still name " + sources[1]) == 1
                    && Logged(fixture, "FILE MOVE CANCELLED BEFORE FULL RESCAN: no record names " + targets[2]) == 1
                    && Logged(fixture, "FILE MOVE CANCELLED BEFORE FULL RESCAN: ") == 2,
                "Each has one line, and the run queues the file again: " + String.Join(" | ", AuditActions(fixture))
            );
        }
    }

    // A relabel at Apply chains onto the restore. When its record is never saved, the relabel is cancelled as the
    // restore would be. A rename or an organize keeps the restore, which then follows only a record at the last name.
    private static void RunRestoreChained(string parent)
    {
        foreach (bool apply in new[] { true, false })
        {
            MoveFixture fixture = NewMoveFixture(parent, "restore-relabel" + apply);
            using (fixture.Storage)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Matched", RestoreRecord.Elsewhere, out record, out source, out target);
                SaveSyncReview(fixture);
                string name = "Relabeled_" + Path.GetFileName(target);
                Dictionary<string, object> answer = Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        target,
                        "GOV",
                        "DoD Cyber Cert",
                        name,
                        (string)record["sha256"],
                        true
                    )
                );
                string relabeled = OrganizeCyber + name;
                Assert(
                    Equals(answer["queued"], true)
                        && (string)answer["path"] == relabeled
                        && LedgerSource(fixture, relabeled) == source
                        && LedgerSource(fixture, target) == null,
                    "A relabel of a file just restored chains: " + Json.Serialize(answer)
                );
                Assert(MoveCount(Publish(fixture), "held") == 1, "The relabel still waits with the review.");
                ClearSyncReview(fixture);
                if (apply)
                {
                    PointArtifact(record, relabeled);
                    AssertRestored(fixture, source, relabeled);
                    continue;
                }
                Dictionary<string, object> dropped = Publish(fixture);
                Assert(
                    MoveLines(dropped) == "COMMIT FILE MOVE CANCELLED: no record names " + relabeled
                        && MoveCount(dropped, "reviewed") == 0
                        && File.Exists(SharePath(fixture, source)),
                    "Without its record it is cancelled, not left for review: " + Json.Serialize(dropped)
                );
            }
        }
        foreach (bool known in new[] { false, true })
            RunRestoreRenamed(parent, known);
    }

    // known: a Document this computer committed, whose entry keeps the names that a chain of moves gave it.
    private static void RunRestoreRenamed(string parent, bool known)
    {
        MoveFixture renamed = NewMoveFixture(parent, "restore-rename" + known);
        using (renamed.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            if (known)
            {
                record = CommitDocument(renamed, "Named");
                target = (string)record["path"];
                source = RestoreArchive + Path.GetFileName(target);
                Directory.CreateDirectory(Path.GetDirectoryName(SharePath(renamed, source)));
                File.Move(SharePath(renamed, target), SharePath(renamed, source));
                QueueRestore(renamed, target, source, target);
            }
            else
                NewRestore(renamed, "Named", RestoreRecord.Target, out record, out source, out target);
            SaveSyncReview(renamed);
            string name = "Renamed_" + Path.GetFileName(target);
            Decode(renamed.Storage.NormalizeEvidenceFilename(renamed.SystemId, target, name, true));
            Decode(renamed.Storage.OrganizeEvidence(renamed.SystemId, OrganizeCyber + name, "DTA Training", true));
            Assert(
                WaitsAsRestore(renamed, source, OrganizeTraining + name),
                "A rename and an organize keep the restore: "
                    + Json.Serialize(MoveLedgerMap(renamed.Storage, renamed.SystemId))
            );
            Dictionary<string, object> open = Publish(renamed);
            Assert(
                MoveCount(open, "held") == 1 && ReadOnlyPaths(renamed).SequenceEqual(new[] { target }),
                "A name the review has not approved is not given: " + Json.Serialize(open)
            );
            PointArtifact(record, OrganizeTraining + name);
            ClearSyncReview(renamed);
            AssertRestored(renamed, source, OrganizeTraining + name);
        }
    }

    private static Dictionary<string, object> RecoverItem(string user, string filename, string path, string sha256)
    {
        return new Dictionary<string, object>
        {
            { "userId", user },
            { "organization", "GOV" },
            { "kind", "DoD Cyber Cert" },
            { "filename", filename },
            { "path", path },
            { "sha256", sha256 },
        };
    }

    private static Dictionary<string, object> RecoverItems(
        MoveFixture fixture,
        params Dictionary<string, object>[] items
    )
    {
        return Decode(
            fixture.Storage.RestoreActiveEvidence(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(Json.Serialize(new Dictionary<string, object> { { "items", items } }))
            )
        );
    }

    // Two records of one archived file get one move and an answer each; one that would give it another name is told.
    // The same request in the same run is answered again. The archived file is read once for the request.
    private static void RunRestoreAnswers(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-answers");
        using (fixture.Storage)
        {
            string target = DocumentPath("Shared"),
                file = Path.GetFileName(target),
                source = RestoreArchive + file,
                sha256 = Sha256(AddSharedFile(fixture, source, "restore shared"));
            RecordFile(fixture, source, sha256);
            Publish(fixture);
            StartFullRescan(fixture);
            Dictionary<string, object> training = RecoverItem("user-3", file, null, sha256);
            training["kind"] = "DTA Training";
            Func<Dictionary<string, object>> ask = () =>
                RecoverItems(
                    fixture,
                    RecoverItem("user-1", file, source, sha256),
                    RecoverItem("user-2", file, OrganizeTraining + file, sha256),
                    training
                );
            Dictionary<string, object> first = null;
            string[] touches = Touches(() => first = ask(), fixture.Shared);
            Dictionary<string, object> second = ask();
            Assert(
                Json.Serialize(first) == Json.Serialize(second)
                    && RestoreRows(first).Length == 2
                    && RestoreRows(first).All(row => Equals(row["queued"], true) && (string)row["path"] == target)
                    && RestoreRows(first, "errors").Length == 1
                    && (string)RestoreRows(first, "errors")[0]["message"]
                        == "The archived file is already queued to move back to " + target + " for another record."
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1
                    && FullReads(fixture, touches, source) == 1,
                "One archived file has one move: "
                    + Json.Serialize(new object[] { first, second })
                    + String.Join(", ", touches)
            );
        }
    }

    // What Archive recovery leaves in the Archive: a file whose place another file, another record or a new local file
    // has, or whose Document has a move left for review. A file that is at its place already is answered as such, and a
    // record whose own new file waits in the local copy needs nothing.
    private static void RunRestoreRefusals(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-refused");
        using (fixture.Storage)
        {
            var tags = new[] { "Taken", "Same", "Named", "Local", "Waits", "Review" };
            Dictionary<string, string> targets = tags.ToDictionary(tag => tag, DocumentPath),
                sources = tags.ToDictionary(tag => tag, tag => RestoreArchive + Path.GetFileName(targets[tag]));
            Dictionary<string, object> reviewed = CommitDocument(fixture, "Review");
            Queue(fixture, targets["Review"], OrganizeTraining + Path.GetFileName(targets["Review"]), "organize", null);
            PointArtifact(reviewed, OrganizeTraining + Path.GetFileName(targets["Review"]));
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, targets["Review"]));
            File.Delete(SharePath(fixture, targets["Review"]));
            Publish(fixture);
            Assert(ReviewOf(fixture, targets["Review"]) != null, "The move of the missing file is left for review.");
            PointArtifact(reviewed, targets["Review"]);
            foreach (string tag in tags.Where(tag => tag != "Review"))
                AddSharedFile(fixture, sources[tag], "restore " + tag);
            File.WriteAllBytes(SharePath(fixture, sources["Review"]), bytes);
            AddSharedFile(fixture, targets["Taken"], "restore another");
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, targets["Same"])));
            File.Copy(SharePath(fixture, sources["Same"]), SharePath(fixture, targets["Same"]));
            RecordFile(fixture, targets["Named"], new string('c', 64));
            foreach (string tag in new[] { "Local", "Waits" })
            {
                string local = "Organizations/GOV/" + Path.GetFileName(targets[tag]);
                File.WriteAllBytes(
                    LocalOrganizationFile(fixture, local),
                    TimestampedEvidenceZip("New.pdf", TaggedPdf("restore new " + tag), 4)
                );
                Organize(fixture, local, "DoD Cyber Cert");
            }
            SaveRecords(fixture);
            StartFullRescan(fixture);
            string before = ShareState(fixture),
                entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> answer = RecoverItems(
                fixture,
                tags.Select(tag =>
                        RecoverItem(
                            tag,
                            Path.GetFileName(targets[tag]),
                            tag == "Waits" ? targets[tag] : null,
                            SharedSha256(fixture, sources[tag])
                        )
                    )
                    .ToArray()
            );
            Dictionary<string, string> errors = RestoreRows(answer, "errors")
                .ToDictionary(row => (string)row["userId"], row => (string)row["message"]);
            Assert(
                RestoreRows(answer).Length == 1
                    && (string)RestoreRows(answer)[0]["userId"] == "Same"
                    && Equals(RestoreRows(answer)[0]["alreadyActive"], true)
                    && !RestoreRows(answer)[0].ContainsKey("queued")
                    && errors.Count == 4
                    && errors["Taken"]
                        == "The active document-type folder already contains a different file with this associated filename."
                    && errors["Named"] == "The record of another file has the name this file goes back to."
                    && errors["Local"]
                        .StartsWith("The local copy has a new file with this name", StringComparison.Ordinal)
                    && errors["Review"].StartsWith("This file has a move left for review.", StringComparison.Ordinal)
                    && ShareState(fixture) == before
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries,
                "Archive recovery leaves these files where they are: " + Json.Serialize(answer)
            );
        }
    }

    // Another Commit changed the record of the archived file while its move waited. Opening the system leaves the move,
    // and the next Commit cancels it, since no record names the file any more; it is not left for review.
    private static void RunRestoreOvertaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-overtaken");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Overtaken", RestoreRecord.Archived, out record, out source, out target);
            Func<Dictionary<string, object>> records = () =>
                (Dictionary<string, object>)Decode(Encoding.UTF8.GetString(MoveRequest(fixture)))["database"];
            Dictionary<string, object> before = records();
            fixture.Artifacts.Clear();
            InvokePrivate(
                fixture.Storage,
                "ReviewShareMovesAfterRebase",
                fixture.SystemId,
                before,
                records(),
                records()
            );
            bool waits = WaitsAsRestore(fixture, source, target);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                waits
                    && MoveLines(result) == "COMMIT FILE MOVE CANCELLED: no record names " + target
                    && MoveCount(result, "reviewed") == 0
                    && File.Exists(SharePath(fixture, source)),
                "A restore that another Commit overtook is cancelled: " + Json.Serialize(result)
            );
        }
        // Another computer put the file back, while this one's restore had another name. The record and the file are
        // right, and nothing is left for review.
        foreach (bool relabel in new[] { false, true })
        {
            fixture = NewMoveFixture(parent, "overtaken" + relabel);
            using (fixture.Storage)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Overtaken", RestoreRecord.Archived, out record, out source, out target);
                if (relabel)
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        target,
                        "GOV",
                        "DoD Cyber Cert",
                        "Renamed_" + Path.GetFileName(target),
                        (string)record["sha256"],
                        true
                    );
                else
                    RenameRestored(fixture, source, target);
                Func<Dictionary<string, object>> records = () =>
                    (Dictionary<string, object>)Decode(Encoding.UTF8.GetString(MoveRequest(fixture)))["database"];
                Dictionary<string, object> before = records();
                PointArtifact(record, target);
                Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, target)));
                File.Move(SharePath(fixture, source), SharePath(fixture, target));
                InvokePrivate(
                    fixture.Storage,
                    "ReviewShareMovesAfterRebase",
                    fixture.SystemId,
                    before,
                    records(),
                    records()
                );
                Publish(fixture);
                Assert(
                    ReviewItems(fixture).Length == 0
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { target })
                        && SharedSha256(fixture, target) == (string)record["sha256"],
                    "A restore that another computer made is finished: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // The archived file changed after it was queued: the move is left for review with the record at the archived file.
    // Try Again keeps the hash the move had, so Commit does not put another file at the record's place.
    private static void RunRestoreRetried(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-retried");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Retried", RestoreRecord.Target, out record, out source, out target);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            AddSharedFile(fixture, source, "restore changed file");
            Dictionary<string, object> result = Publish(fixture),
                review = ReviewOf(fixture, source);
            Assert(
                MoveCount(result, "reviewed") == 1
                    && (string)review["action"] == "restore"
                    && (string)review["reason"] == "changed on the system folder"
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 5
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { source }),
                "A changed archived file is not put back: " + Json.Serialize(result) + Json.Serialize(review)
            );
            PointArtifact(record, source);
            StartFullRescan(fixture);
            Dictionary<string, object> again = RecoverActive(fixture, source, Path.GetFileName(target));
            Assert(
                RestoreRows(again).Length == 0
                    && Json.Serialize(again["errors"]).Contains("This file has a move left for review.")
                    && ReviewOf(fixture, source) != null
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The next Full Rescan leaves the review to the operator: " + Json.Serialize(again)
            );
            Dictionary<string, object> retried = PostReview(fixture, "retry", source, source);
            Assert(
                MapText(MoveLedgerMap(fixture.Storage, fixture.SystemId)[target], "shareMoveSha256")
                    == (string)record["sha256"],
                "Try Again keeps the recorded hash: " + Json.Serialize(retried)
            );
            File.WriteAllBytes(SharePath(fixture, source), bytes);
            PointArtifact(record, target);
            AssertRestored(fixture, source, target);
        }
    }

    // A Document that came back from the Archive to name, where its archived file could not be removed yet; its file at
    // name is gone since, so the archived one is the last.
    private static Dictionary<string, object> LastArchivedCopy(MoveFixture fixture, string tag, string name)
    {
        Dictionary<string, object> artifact = CommitDocument(fixture, tag);
        string source = RestoreArchive + Path.GetFileName((string)artifact["path"]),
            sha256 = (string)artifact["sha256"];
        Queue(fixture, (string)artifact["path"], source, "archive", sha256);
        PointArtifact(artifact, source);
        Publish(fixture);
        Queue(fixture, source, name, "restore-saar", sha256);
        PointArtifact(artifact, name);
        using (Pin(fixture, source))
            Publish(fixture);
        Assert(
            (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[name]["retireSource"] == source,
            "The archived file waits to be removed."
        );
        File.Delete(SharePath(fixture, name));
        return artifact;
    }

    // An archived file that waited to be removed as an old copy is the Document again once a restore of it is queued. A
    // cancelled restore must not leave it to be removed, and an applied one leaves one entry of the Document.
    private static void RunRestoreOldCopies(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restore-copies");
        using (fixture.Storage)
        {
            string target = DocumentPath("Dropped"),
                file = Path.GetFileName(target),
                source = RestoreArchive + file;
            Dictionary<string, object> dropped = LastArchivedCopy(fixture, "Dropped", target);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            PointArtifact(dropped, OrganizeTraining + file);
            SaveRecords(fixture);
            QueueRestore(fixture, OrganizeTraining + file, source, target);
            SaveSyncReview(fixture);
            ClearSyncReview(fixture);
            string line = MoveLines(Publish(fixture));
            Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                line == "COMMIT FILE MOVE CANCELLED: no record names " + target
                    && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes)
                    && map.ContainsKey(source)
                    && !map.ContainsKey(target)
                    && !map[source].ContainsKey("retireSource")
                    && ReviewItems(fixture).Length == 0,
                "A cancelled restore keeps the archived file: " + line + Json.Serialize(map) + LoggedMoves(fixture)
            );

            // Its last name was another one, and another old copy of it waits too.
            target = DocumentPath("Other");
            file = Path.GetFileName(target);
            source = RestoreArchive + file;
            string last = OrganizeCyber + "Renamed_" + file,
                older = RestoreArchive + "Older_" + file;
            Dictionary<string, object> other = LastArchivedCopy(fixture, "Other", last);
            File.Copy(SharePath(fixture, source), SharePath(fixture, older));
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map[last]["oldCopies"] = new object[]
            {
                new Dictionary<string, object> { { "retireSource", source }, { "retireAttempts", 1 } },
            };
            map[last]["retireSource"] = older;
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            PointArtifact(other, OrganizeTraining + file);
            SaveRecords(fixture);
            QueueRestore(fixture, OrganizeTraining + file, source, target);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                !map.ContainsKey(last)
                    && !map[target].ContainsKey("oldCopies")
                    && (string)map[target]["retireSource"] == older,
                "The restore has the entry of the Document with its other old copy: " + Json.Serialize(map)
            );
            PointArtifact(other, target);
            ClearSyncReview(fixture);
            AssertRestored(fixture, source, target);
            Publish(fixture);
            Assert(
                !File.Exists(SharePath(fixture, older)) && ReviewItems(fixture).Length == 0,
                "The other old copy is removed: " + LoggedMoves(fixture)
            );

            // The archived file has an entry of its own as well: the other one keeps track of its other old copy.
            target = DocumentPath("Beside");
            file = Path.GetFileName(target);
            source = RestoreArchive + file;
            last = OrganizeCyber + "Renamed_" + file;
            older = RestoreArchive + "Older_" + file;
            Dictionary<string, object> beside = LastArchivedCopy(fixture, "Beside", last);
            File.Copy(SharePath(fixture, source), SharePath(fixture, older));
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map[source] = map[last]
                .Where(field =>
                    !field.Key.StartsWith("retire", StringComparison.Ordinal) && field.Key != "evidenceAliases"
                )
                .ToDictionary(field => field.Key, field => field.Value);
            map[source]["destination"] = source;
            map[source]["localPath"] = MapText(map[last], "localPath").Replace(file, "Beside_" + file);
            map[last]["oldCopies"] = new object[]
            {
                new Dictionary<string, object> { { "retireSource", source }, { "retireAttempts", 1 } },
            };
            map[last]["retireSource"] = older;
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            PointArtifact(beside, OrganizeTraining + file);
            SaveRecords(fixture);
            QueueRestore(fixture, OrganizeTraining + file, source, target);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                (string)map[last]["retireSource"] == older && !map[last].ContainsKey("oldCopies"),
                "The other old copy is still tracked: " + Json.Serialize(map)
            );
            PointArtifact(beside, target);
            ClearSyncReview(fixture);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.Exists(SharePath(fixture, target))
                    && !File.Exists(SharePath(fixture, source)),
                "The restore is done: " + Json.Serialize(result["moves"]) + LoggedMoves(fixture)
            );

            // A move of the Document was left for review since: that is answered first.
            target = DocumentPath("Asked");
            file = Path.GetFileName(target);
            source = RestoreArchive + file;
            last = OrganizeCyber + "Renamed_" + file;
            Dictionary<string, object> asked = LastArchivedCopy(fixture, "Asked", last);
            Organize(fixture, last, "DTA Training");
            PointArtifact(asked, OrganizeTraining + "Renamed_" + file);
            Publish(fixture);
            StartFullRescan(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> answer = RecoverActive(fixture, OrganizeTraining + file, file);
            Assert(
                ReviewOf(fixture, last) != null
                    && RestoreRows(answer).Length == 0
                    && Json.Serialize(answer["errors"]).Contains("This file has a move left for review.")
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries,
                "The review of the Document is answered first: " + Json.Serialize(answer)
            );
        }
    }

    // Every route that moves a file: one request and a batch, in a Full Rescan run and out of one, for a file that a
    // record names and for one that none names. For a file under Organizations none writes to the system folder.
    private static void RunMoveRoutesWriteNothing(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "routes-read");
        using (fixture.Storage)
        {
            string id = fixture.SystemId;
            PortableStorage storage = fixture.Storage;
            Func<object, byte[]> body = item => Encoding.UTF8.GetBytes(Json.Serialize(new[] { item }));
            var routes = new Dictionary<string, Func<string, string, bool, string>>
            {
                { "archive", (path, sha256, run) => storage.ArchiveEvidence(id, path, "", false, null, run) },
                { "rework", (path, sha256, run) => storage.MoveEvidenceToRework(id, path, run) },
                { "rework pdf", (path, sha256, run) => storage.MoveEvidenceToRework(id, path, run) },
                { "organize", (path, sha256, run) => storage.OrganizeEvidence(id, path, "DTA Training", run) },
                {
                    "rename",
                    (path, sha256, run) =>
                        storage.NormalizeEvidenceFilename(id, path, "Renamed_" + Path.GetFileName(path), run)
                },
                {
                    "relabel",
                    (path, sha256, run) =>
                        storage.RelabelUserEvidence(
                            id,
                            path,
                            "EXT",
                            "DoD Cyber Cert",
                            "Relabeled_" + Path.GetFileName(path),
                            sha256,
                            run
                        )
                },
                {
                    "archive batch",
                    (path, sha256, run) =>
                        storage.EvidenceActionBatch(
                            id,
                            body(
                                new
                                {
                                    action = "archive",
                                    path,
                                    fullRescanRun = run,
                                }
                            ),
                            () => true
                        )
                },
                {
                    "rework batch",
                    (path, sha256, run) =>
                        storage.EvidenceActionBatch(
                            id,
                            body(
                                new
                                {
                                    action = "rework",
                                    path,
                                    fullRescanRun = run,
                                }
                            ),
                            () => true
                        )
                },
                {
                    "organize batch",
                    (path, sha256, run) =>
                        storage.OrganizeEvidenceBatch(
                            id,
                            body(
                                new
                                {
                                    path,
                                    folder = "DTA Training",
                                    fullRescanRun = run,
                                }
                            ),
                            () => true
                        )
                },
                {
                    "rename batch",
                    (path, sha256, run) =>
                        storage.NormalizeEvidenceFilenameBatch(
                            id,
                            body(
                                new
                                {
                                    path,
                                    filename = "Renamed_" + Path.GetFileName(path),
                                    fullRescanRun = run,
                                }
                            ),
                            () => true
                        )
                },
            };
            // Each file with its route, whether its request is one of the run, and what the answer has to say. Rework
            // of a ZIP extracts its PDF into the local copy and leaves the ZIP where it is.
            var files = new List<Tuple<string, string, bool, string>>();
            foreach (string route in routes.Keys)
            foreach (bool run in new[] { false, true })
            foreach (bool recorded in new[] { false, true })
            {
                string path = DocumentPath("R" + files.Count);
                AddSharedFile(fixture, path, "routes " + path);
                if (route == "rework pdf")
                {
                    File.Delete(SharePath(fixture, path));
                    path = path.Replace(".pdf.zip", ".pdf");
                    File.WriteAllBytes(SharePath(fixture, path), TaggedPdf("routes " + path));
                }
                if (recorded)
                    RecordFile(fixture, path, SharedSha256(fixture, path));
                files.Add(
                    Tuple.Create(
                        route,
                        path,
                        run,
                        route == "rework" || route == "rework batch" ? "\"sourcePreserved\":true" : "\"queued\":true"
                    )
                );
            }
            Publish(fixture);
            StartFullRescan(fixture);
            string before = ShareState(fixture);
            foreach (Tuple<string, string, bool, string> file in files)
            {
                string answer = null,
                    sha256 = SharedSha256(fixture, file.Item2);
                string[] touches = Touches(
                    () => answer = routes[file.Item1](file.Item2, sha256, file.Item3),
                    fixture.Shared
                );
                Assert(
                    answer.Contains(file.Item4)
                        && touches.All(touch => ShareReadTouches.Contains(touch.Split(' ')[0]))
                        && ShareState(fixture) == before,
                    "The " + file.Item1 + " of " + file.Item2 + " only reads: " + answer + String.Join(", ", touches)
                );
            }
            Assert(
                LedgerCount(MoveLedgerMap(storage, id)) == files.Count(file => file.Item4.Contains("queued")),
                "Every move waits for Commit in the local copy."
            );
        }
    }
}
