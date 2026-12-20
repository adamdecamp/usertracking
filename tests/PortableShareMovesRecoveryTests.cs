using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// File moves at Commit when something goes wrong: audit lines after a stopped Commit, records of other Documents at
// the same name, files that cannot be read, several old copies of one Document, a real rebase, and the background
// job's saved result. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveRecovery(string parent)
    {
        RunShareMoveAuditSurvives(parent);
        RunShareMoveAuditBound(parent);
        RunShareMoveOtherDocuments(parent);
        RunShareMoveJournalPhases(parent);
        RunShareMoveRetryUnreferenced(parent);
        RunShareMoveUnreadable(parent);
        RunShareMoveOldCopies(parent);
        RunShareMoveMoveOnly(parent);
        RunShareMoveRealRebase(parent);
        RunShareMoveJobResult(parent);
    }

    private static int LineCount(Dictionary<string, object> result, string text)
    {
        return Strings(Moves(result).ContainsKey("auditLines") ? Moves(result)["auditLines"] : null)
            .Count(line => line.Contains(text));
    }

    private static string DocumentPath(string tag)
    {
        return "Organizations/GOV/GOV DoD Cyber Cert/Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
    }

    private static string TodayArchive(MoveFixture fixture, string relative)
    {
        return "Organizations/GOV/GOV Archive/" + fixture.Today + "/" + Path.GetFileName(relative);
    }

    // A local Document waiting for its first Commit, added to the fixture's records.
    private static void AddLocalDocument(MoveFixture fixture, string tag)
    {
        string path = DocumentPath(tag),
            name = Path.GetFileName(path).Replace(".pdf.zip", ".pdf"),
            folder = Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV");
        File.WriteAllBytes(Path.Combine(folder, name), TaggedPdf("local " + tag));
        fixture.Storage.OrganizeEvidence(fixture.SystemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
        fixture.Storage.CompressEvidence(fixture.SystemId, path.Substring(0, path.Length - ".zip".Length));
        AddRecord(fixture, path, Sha256(File.ReadAllBytes(LocalEvidenceFile(fixture.Storage, fixture.SystemId, path))));
    }

    private static Dictionary<string, object> AddRecord(MoveFixture fixture, string path, string sha256)
    {
        var artifact = new Dictionary<string, object> { { "kind", "DoD Cyber Cert" }, { "sha256", sha256 } };
        PointArtifact(artifact, path);
        fixture.Artifacts.Add(artifact);
        return artifact;
    }

    // A Commit stopped after the records file. The next Publish sends the same request again, as the page does.
    private static string StopAfterRecords(MoveFixture fixture, string stage)
    {
        PortableStorage.FailAfterStageForTests = stage;
        string failure = CommitFailure(fixture);
        fixture.Revision--;
        return failure;
    }

    // A file on the system folder that this computer has no local copy of.
    private static byte[] AddSharedFile(MoveFixture fixture, string relative, string tag)
    {
        byte[] bytes = TimestampedEvidenceZip(
            Path.GetFileName(relative).Replace(".pdf.zip", ".pdf"),
            TaggedPdf(tag),
            4
        );
        Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, relative)));
        File.WriteAllBytes(SharePath(fixture, relative), bytes);
        return bytes;
    }

    // An archive of a file no record names (a released file).
    private static void QueueReleased(MoveFixture fixture, string source, string sha256)
    {
        QueueMove(
            fixture.Storage,
            fixture.SystemId,
            source,
            TodayArchive(fixture, source),
            "archive",
            fixture.Today,
            sha256,
            false
        );
    }

    // While this handle is open the file can be read and copied but not removed.
    private static FileStream Pin(MoveFixture fixture, string relative)
    {
        return new FileStream(SharePath(fixture, relative), FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static FileStream Lock(MoveFixture fixture, string relative)
    {
        return new FileStream(SharePath(fixture, relative), FileMode.Open, FileAccess.Read, FileShare.None);
    }

    private static Dictionary<string, object>[] ReviewItems(MoveFixture fixture)
    {
        return ((object[])Decode(fixture.Storage.ShareMoveReview(fixture.SystemId, "GET", null))["items"])
            .Cast<Dictionary<string, object>>()
            .ToArray();
    }

    private static Dictionary<string, object> PostReview(MoveFixture fixture, string operation, string key, string path)
    {
        var request = new Dictionary<string, object>
        {
            { "operation", operation },
            { "key", key },
            { "path", path },
        };
        return Decode(
            fixture.Storage.ShareMoveReview(fixture.SystemId, "POST", Encoding.UTF8.GetBytes(Json.Serialize(request)))
        );
    }

    private static Dictionary<string, object> PublicationJournal(MoveFixture fixture)
    {
        string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId);
        return Decode(
            (string)InvokePrivate(
                fixture.Storage,
                "ReadProtectedLocalJson",
                (string)InvokePrivate(fixture.Storage, "LocalWorkspacePublicationPath", workspace),
                "workspace-publication",
                16L * 1024 * 1024
            )
        );
    }

    // A Commit that stops after the map is written still delivers its review, cancel and old-copy lines, once.
    private static void RunShareMoveAuditSurvives(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-audit");
        using (fixture.Storage)
        {
            Dictionary<string, object> reviewed = CommitDocument(fixture, "AuditReview"),
                cancelled = CommitDocument(fixture, "AuditCancel"),
                pinned = CommitDocument(fixture, "AuditPinned"),
                freed = CommitDocument(fixture, "AuditFreed");
            string reviewedSource = (string)reviewed["path"],
                cancelledSource = (string)cancelled["path"],
                pinnedSource = (string)pinned["path"],
                freedSource = (string)freed["path"];
            Queue(fixture, reviewedSource, DocumentPath("AuditRenamed"), "relabel", null);
            PointArtifact(reviewed, DocumentPath("AuditRenamed"));
            File.Delete(SharePath(fixture, reviewedSource));
            Queue(fixture, cancelledSource, ArchivePath(fixture, cancelled), "archive", null);
            AddLocalDocument(fixture, "AuditEvidence");
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            string failure = CommitFailure(fixture);
            Assert(
                failure != null && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A failed evidence copy stops the Commit after the review and cancel are in the map: " + failure
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "reviewed") == 1
                    && LineCount(result, "COMMIT FILE MOVE REVIEW: " + reviewedSource) == 1
                    && LineCount(result, "COMMIT FILE MOVE CANCELLED: records still name " + cancelledSource) == 1,
                "The next Commit returns the review and cancel lines of the stopped one: " + MoveLines(result)
            );
            Assert(MoveLines(Publish(fixture)) == "", "Returned lines are not repeated by a later Commit.");
            PointArtifact(reviewed, reviewedSource);

            // Stopped after the old copies were handled and the map was written.
            Queue(fixture, pinnedSource, ArchivePath(fixture, pinned), "archive", null);
            PointArtifact(pinned, ArchivePath(fixture, pinned));
            using (Pin(fixture, pinnedSource))
            {
                failure = StopAfterRecords(fixture, "move-retire-map-written");
                result = Publish(fixture);
            }
            Assert(
                failure != null
                    && LineCount(result, "COMMIT FILE MOVE RETIRE: " + pinnedSource) == 1
                    && MoveCount(result, "retirePending") == 1,
                "The line of an old copy that could not be removed survives a stop: " + MoveLines(result)
            );

            // The same stop, but the old copy can be removed by the next Commit: the line no longer holds.
            Queue(fixture, freedSource, ArchivePath(fixture, freed), "archive", null);
            PointArtifact(freed, ArchivePath(fixture, freed));
            using (Pin(fixture, freedSource))
                StopAfterRecords(fixture, "move-retire-map-written");
            result = Publish(fixture);
            Assert(
                !File.Exists(SharePath(fixture, freedSource))
                    && LineCount(result, freedSource) == 0
                    && MoveCount(result, "oldCopies") == 0,
                "An old copy removed by the next Commit is not reported as left in place: " + MoveLines(result)
            );
        }
    }

    // Both Commits return at most 200 lines, the last of which says how many were left out.
    private static void RunShareMoveAuditBound(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-bound");
        using (fixture.Storage)
        {
            string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                path = (string)InvokePrivate(fixture.Storage, "ShareMoveAuditPath", workspace);
            object[] lines = Enumerable
                .Range(0, 250)
                .Select(index =>
                    (object)
                        new Dictionary<string, object>
                        {
                            { "key", "move:" + index },
                            { "kind", "review" },
                            { "line", "COMMIT FILE MOVE REVIEW: line " + index },
                        }
                )
                .ToArray();
            InvokePrivate(
                fixture.Storage,
                "WriteProtectedLocalJson",
                path,
                "workspace-move-audit",
                Json.Serialize(new Dictionary<string, object> { { "version", 1 }, { "lines", lines } })
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] returned = Strings(Moves(result)["auditLines"]);
            Assert(
                returned.Length == 200
                    && returned[199] == "COMMIT FILE MOVE LINES: 51 more file move lines not shown"
                    && MoveCount(result, "reviewed") == 250
                    && !File.Exists(path),
                "Lines past the bound are counted, not dropped silently: " + returned.Last()
            );
        }
    }

    // Records of another Document that name the same path are never pointed elsewhere, and a reserved archive name does
    // not hide the file that has the planned name.
    private static void RunShareMoveOtherDocuments(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-others");
        using (fixture.Storage)
        {
            // Another Document, recorded at the planned archive name.
            Dictionary<string, object> own = CommitDocument(fixture, "Shared"),
                free = CommitDocument(fixture, "Unrecorded");
            string source = (string)own["path"],
                planned = ArchivePath(fixture, own);
            AddRecord(fixture, planned, Sha256(AddSharedFile(fixture, planned, "another document")));
            Queue(fixture, source, planned, "archive", null);
            PointArtifact(own, planned);
            Dictionary<string, object> result = Publish(fixture);
            string expected = String.Join(" | ", source, (string)free["path"], planned);
            Assert(
                String.Join(" | ", ReadOnlyPaths(fixture)) == expected
                    && (string)ReviewOf(fixture, source)["reason"] == "name taken on the system folder"
                    && ArchiveFiles(fixture).SequenceEqual(new[] { planned }),
                "An archive name another Document's records use is left for review and those records stay: "
                    + MoveLines(result)
            );
            // While the review waits, a request built before it brings back only this Document's records.
            Publish(fixture);
            Assert(
                String.Join(" | ", ReadOnlyPaths(fixture)) == expected,
                "A request built before the review does not point the other Document's records at P."
            );
            PointArtifact(own, source);

            // The planned name is taken by a file no record names: the archive takes _1 and that file stays readable.
            string freeSource = (string)free["path"],
                freePlanned = ArchivePath(fixture, free),
                reserved = ArchivePath(fixture, free, "_1");
            byte[] unrecorded = AddSharedFile(fixture, freePlanned, "unrecorded file");
            Queue(fixture, freeSource, freePlanned, "archive", null);
            PointArtifact(free, freePlanned);
            Publish(fixture);
            Dictionary<string, object> entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[reserved];
            string read = (string)
                typeof(PortableStorage)
                    .GetMethod(
                        "ResolveEvidenceReadPath",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                    )
                    .Invoke(fixture.Storage, new object[] { fixture.SystemId, freePlanned, null });
            Assert(
                ReadOnlyPaths(fixture).Contains(reserved)
                    && !Strings(entry.ContainsKey("aliases") ? entry["aliases"] : null).Contains(freePlanned)
                    && !entry.ContainsKey("shareMoveReservedFrom")
                    && File.ReadAllBytes(read).SequenceEqual(unrecorded),
                "After the archive took a free name, the planned name still reads the file that has it: " + read
            );
        }
    }

    // The journal keeps the moves through the evidence copies (their phases go to the separate progress record), and
    // names a copy planned again before it is made.
    private static void RunShareMoveJournalPhases(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-journal");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Journal");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                again = ArchivePath(fixture, artifact, "_1");
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            AddLocalDocument(fixture, "JournalEvidence");
            PortableStorage.AfterPublicationEvidenceCopyForTests = relative =>
            {
                throw new IOException("Stopped after an evidence copy.");
            };
            try
            {
                CommitFailure(fixture);
            }
            finally
            {
                PortableStorage.AfterPublicationEvidenceCopyForTests = null;
            }
            Dictionary<string, object> journal = PublicationJournal(fixture);
            Assert(
                Convert.ToInt32(journal["version"]) == 3
                    && ((object[])journal["moves"]).Length == 1
                    && File.Exists(SharePath(fixture, archived)),
                "The journal still lists the move while evidence is copied: " + Json.Serialize(journal)
            );
            // Cancelled locally after that stop: the copy at Q is known from the journal and removed.
            Queue(fixture, archived, source, "relabel", null);
            PointArtifact(artifact, source);
            Publish(fixture);
            Assert(
                ArchiveFiles(fixture).Length == 0 && File.Exists(SharePath(fixture, source)),
                "A move cancelled after that stop leaves no copy behind: " + String.Join(", ", ArchiveFiles(fixture))
            );

            // A name taken during the copy: the copy goes to _1, which the journal lists, so a stop leaves no orphan.
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            byte[] foreign = null;
            PortableStorage.BeforeShareMoveCopyForTests = relative =>
                foreign = AddSharedFile(fixture, relative, "appeared during the copy");
            PortableStorage.FailAfterStageForTests = "move-copy";
            try
            {
                CommitFailure(fixture);
            }
            finally
            {
                PortableStorage.BeforeShareMoveCopyForTests = null;
            }
            var listed = (Dictionary<string, object>)((object[])PublicationJournal(fixture)["moves"]).Single();
            Assert(
                (string)listed["destination"] == again && File.Exists(SharePath(fixture, again)),
                "The journal lists the name planned again: " + Json.Serialize(listed)
            );
            Queue(fixture, archived, source, "relabel", null);
            PointArtifact(artifact, source);
            Publish(fixture);
            Assert(
                ArchiveFiles(fixture).SequenceEqual(new[] { archived })
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(foreign),
                "The copy at the planned-again name is removed and the other file is kept: "
                    + String.Join(", ", ArchiveFiles(fixture))
            );
        }
    }

    // Try Again on the archive of a file no record names (a released file) is applied at the next Commit.
    private static void RunShareMoveRetryUnreferenced(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-released");
        using (fixture.Storage)
        {
            string source = DocumentPath("Released"),
                archived = TodayArchive(fixture, source);
            QueueReleased(fixture, source, Sha256(AddSharedFile(fixture, source, "released file")));
            FileStream holder = null;
            PortableStorage.BeforeShareMoveCopyForTests = relative => holder = Lock(fixture, source);
            try
            {
                Publish(fixture);
            }
            finally
            {
                PortableStorage.BeforeShareMoveCopyForTests = null;
                if (holder != null)
                    holder.Dispose();
            }
            Assert(ReviewOf(fixture, source) != null, "A locked released file is left for review.");
            Dictionary<string, object> retried = PostReview(fixture, "retry", source, source),
                entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[archived];
            Assert(
                (string)retried["to"] == archived
                    && Equals(entry["shareMoveRecordsNamedSource"], false)
                    && (string)entry["shareMoveBucket"] == fixture.Today,
                "Try Again keeps that no record named the file, and its archive bucket: " + Json.Serialize(entry)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.Exists(SharePath(fixture, archived))
                    && !File.Exists(SharePath(fixture, source)),
                "The retried archive of a released file is applied: " + MoveLines(result)
            );
        }
    }

    // A file that cannot be read while planning is left for review; an old copy past the size limit is listed.
    private static void RunShareMoveUnreadable(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unreadable");
        using (fixture.Storage)
        {
            Dictionary<string, object> other = CommitDocument(fixture, "Readable"),
                oversized = CommitDocument(fixture, "Oversized");
            string source = DocumentPath("Unreadable"),
                otherArchive = ArchivePath(fixture, other),
                hash = Sha256(AddSharedFile(fixture, source, "unreadable"));
            Queue(fixture, source, TodayArchive(fixture, source), "archive", hash);
            Dictionary<string, object> artifact = AddRecord(fixture, TodayArchive(fixture, source), hash);
            Queue(fixture, (string)other["path"], otherArchive, "archive", null);
            PointArtifact(other, otherArchive);
            Dictionary<string, object> result;
            using (Lock(fixture, source))
                result = Publish(fixture);
            Assert(
                ((string)ReviewOf(fixture, source)["reason"]).StartsWith("could not be read on the system folder: ")
                    && ReadOnlyPaths(fixture).Contains(source)
                    && File.Exists(SharePath(fixture, otherArchive))
                    && MoveCount(result, "applied") == 1,
                "A file locked while planning is left for review and the other move commits: " + MoveLines(result)
            );
            PointArtifact(artifact, source);

            string large = (string)oversized["path"],
                largeArchive = ArchivePath(fixture, oversized);
            Queue(fixture, large, largeArchive, "archive", null);
            PointArtifact(oversized, largeArchive);
            StopAfterRecords(fixture, "publication-manifest-committed");
            using (var stream = new FileStream(SharePath(fixture, large), FileMode.Open, FileAccess.Write))
                stream.SetLength(111L * 1024 * 1024);
            result = Publish(fixture);
            Assert(
                (string)ReviewOf(fixture, largeArchive)["action"] == "old-copy-left"
                    && File.Exists(SharePath(fixture, large))
                    && LineCount(result, large + " left in place: changed on the system folder") == 1,
                "An old copy that grew past the size limit is listed as changed and the Commit succeeds: "
                    + MoveLines(result)
            );
        }
    }

    // Two old copies of one Document are each listed, retried and dismissed on their own.
    private static void RunShareMoveOldCopies(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-old-copies");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Copies");
            string first = (string)artifact["path"],
                second = ArchivePath(fixture, artifact),
                third = DocumentPath("CopiesRenamed");
            Func<string, string, Dictionary<string, object>> item = (kind, path) =>
                ReviewItems(fixture)
                    .SingleOrDefault(listed => (string)listed["kind"] == kind && (string)listed["path"] == path);
            Queue(fixture, first, second, "archive", null);
            PointArtifact(artifact, second);
            FileStream firstPin = Pin(fixture, first),
                secondPin = null;
            try
            {
                Publish(fixture);
                Assert(
                    ReviewItems(fixture).Length == 1
                        && Convert.ToInt32(item("retire-pending", first)["attempts"]) == 1
                        && (string)item("retire-pending", first)["intended"] == second,
                    "The review list shows an old copy waiting to be removed with its attempts: "
                        + Json.Serialize(ReviewItems(fixture))
                );
                Queue(fixture, second, third, "relabel", null);
                PointArtifact(artifact, third);
                secondPin = Pin(fixture, second);
                Publish(fixture);
                Assert(
                    Convert.ToInt32(item("retire-pending", first)["attempts"]) == 2
                        && Convert.ToInt32(item("retire-pending", second)["attempts"]) == 1,
                    "A second old copy waits for its own retries next to the first: "
                        + Json.Serialize(ReviewItems(fixture))
                );
                for (int attempt = 3; attempt <= 5; attempt++)
                    Publish(fixture);
                Dictionary<string, object> left = item("old-copy", first);
                Assert(
                    left != null
                        && (string)left["key"] == third
                        && (string)left["intended"] == third
                        && (string)left["action"] == "old-copy-left"
                        && Convert.ToInt32(item("retire-pending", second)["attempts"]) == 4,
                    "After its 5 attempts only the first old copy is left in place: "
                        + Json.Serialize(ReviewItems(fixture))
                );
                Publish(fixture);
                Assert(
                    item("old-copy", first) != null && item("old-copy", second) != null,
                    "A later old copy never replaces the earlier one in the list: "
                        + Json.Serialize(ReviewItems(fixture))
                );
                PostReview(fixture, "dismiss", third, first);
                Assert(
                    ReviewItems(fixture).Length == 1
                        && item("old-copy", second) != null
                        && File.Exists(SharePath(fixture, first)),
                    "Dismiss clears the old copy it names and leaves the file on the system folder."
                );
                PostReview(fixture, "dismiss", third, second);
                Assert(
                    ReviewItems(fixture).Length == 0 && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 1,
                    "With every old copy dismissed the map holds no ledger fields."
                );
            }
            finally
            {
                firstPin.Dispose();
                if (secondPin != null)
                    secondPin.Dispose();
            }
        }
    }

    // Move-only entries: a cancel keeps the old copy the entry still tracks, and a request built before the move was
    // queued keeps its own artifact paths.
    private static void RunShareMoveMoveOnly(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-only");
        using (fixture.Storage)
        {
            string source = DocumentPath("Only"),
                archived = TodayArchive(fixture, source),
                hash = Sha256(AddSharedFile(fixture, source, "move only"));
            Queue(fixture, source, archived, "archive", hash);
            AddRecord(fixture, archived, hash);
            using (Pin(fixture, source))
            {
                Publish(fixture);
                // A second move taken back before the Commit keeps the old copy too.
                Queue(fixture, archived, DocumentPath("OnlyRenamed"), "relabel", hash);
                Queue(fixture, DocumentPath("OnlyRenamed"), archived, "organize", hash);
                Assert(
                    (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[archived]["retireSource"] == source,
                    "A move-only entry moved back keeps the old copy it still has to remove."
                );
                // The records never take this second move: it is cancelled.
                Queue(fixture, archived, DocumentPath("OnlyRenamed"), "relabel", hash);
                Dictionary<string, object> cancelled = Publish(fixture);
                var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                Assert(
                    LineCount(cancelled, "COMMIT FILE MOVE CANCELLED: records still name " + archived) == 1
                        && map.ContainsKey(archived)
                        && (string)map[archived]["retireSource"] == source,
                    "Cancelling a move-only entry keeps the old copy it still has to remove: " + MoveLines(cancelled)
                );
            }
            Publish(fixture);
            Assert(
                !File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, archived))
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId).Count == 0,
                "The old copy is removed at the next Commit and the entry goes."
            );

            // A released file is queued for archive; a request built earlier still records it at its old name, next to
            // a Document of its own. The records decide: nothing is pointed at the archive name.
            string own = (string)CommitDocument(fixture, "OnlyOwn")["path"],
                released = DocumentPath("OnlyReleased");
            hash = Sha256(AddSharedFile(fixture, released, "released next to a request"));
            QueueReleased(fixture, released, hash);
            Dictionary<string, object> stale = AddRecord(fixture, released, hash),
                result = Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { archived, own, released })
                    && File.Exists(SharePath(fixture, released))
                    && !File.Exists(SharePath(fixture, TodayArchive(fixture, released))),
                "A request older than the queue keeps its artifact paths and the move-only entry is cancelled: "
                    + MoveLines(result)
            );
            // Queued again once the records no longer name the file: the archive leaves every other artifact alone.
            QueueReleased(fixture, released, hash);
            fixture.Artifacts.Remove(stale);
            result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { archived, own })
                    && File.Exists(SharePath(fixture, TodayArchive(fixture, released)))
                    && !File.Exists(SharePath(fixture, released)),
                "The archive of a released file changes no artifact: " + MoveLines(result)
            );
        }
    }

    // 3b through VerifyLatest: another operator's Commit released the file this computer had queued for archive. The
    // rebase leaves the move for review, so the next Commit uploads nothing and says why.
    private static void RunShareMoveRealRebase(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-overtaken");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Overtaken");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                session = fixture.SystemId + "-session";
            // This computer released the file, queued its archive and added a user.
            QueueReleased(fixture, source, (string)artifact["sha256"]);
            fixture.Artifacts.Clear();
            int revision = fixture.Revision;
            Dictionary<string, object> local = Decode(Encoding.UTF8.GetString(MoveRequest(fixture))),
                database = (Dictionary<string, object>)local["database"],
                added = Decode(Json.Serialize(((object[])database["users"])[0]));
            added["id"] = "user-2";
            added["last"] = "Second";
            added["email"] = "second@example.test";
            database["users"] = ((object[])database["users"]).Concat(new object[] { added }).ToArray();
            fixture.Storage.SaveSystemState(fixture.SystemId, Encoding.UTF8.GetBytes(Json.Serialize(local)));
            fixture.Storage.ReleaseLease(fixture.SystemId, session);
            // Meanwhile another operator committed the same release.
            string otherCache = Path.Combine(parent, fixture.SystemId + "-other", "mappings.json");
            using (var other = new PortableStorage("DOMAIN\\other", otherCache))
            {
                Assert(
                    other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                    "The other operator takes Full Access."
                );
                other.VerifyLatest(fixture.SystemId, "system-1");
                fixture.Revision = revision;
                other.PublishWorkspace(fixture.SystemId, MoveRequest(fixture));
                other.ReleaseLease(fixture.SystemId, "other-session");
            }
            Assert(
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, session),
                "This computer takes Full Access again."
            );
            Dictionary<string, object> verified = Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"));
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && (string)ReviewOf(fixture, source)["reason"] == "changed by another Commit",
                "Opening the newer records leaves the overtaken move for review."
            );
            local["database"] = verified["manifest"];
            Dictionary<string, object> result = Decode(
                fixture.Storage.PublishWorkspace(fixture.SystemId, Encoding.UTF8.GetBytes(Json.Serialize(local)))
            );
            Assert(
                ReadOnlyPaths(fixture).Length == 0
                    && File.Exists(SharePath(fixture, source))
                    && ArchiveFiles(fixture).Length == 0
                    && MoveCount(result, "reviewed") == 1
                    && MoveLines(result)
                        == "COMMIT FILE MOVE REVIEW: "
                            + source
                            + " → "
                            + archived
                            + " (archive) not moved: changed by another Commit; records keep "
                            + source,
                "The next Commit uploads nothing and its audit line names the overtaken move: " + MoveLines(result)
            );
        }
    }

    // The job stops after its publish result is saved and before the audit: the next run reads the counts and lines
    // from the job file and writes each line once. Covers a cancelled, a healed and a retire-pending move.
    private static void RunShareMoveJobResult(string parent)
    {
        bool enabled = PortableStorage.BackgroundCommitEnabledForTests;
        PortableStorage.BackgroundCommitEnabledForTests = true;
        MoveFixture fixture = NewMoveFixture(parent, "share-move-job-result");
        try
        {
            using (fixture.Storage)
            {
                Dictionary<string, object> cancelled = CommitDocument(fixture, "JobCancelled"),
                    healed = CommitDocument(fixture, "JobHealed"),
                    pinned = CommitDocument(fixture, "JobPinned");
                string cancelledSource = (string)cancelled["path"],
                    healedSource = (string)healed["path"],
                    pinnedSource = (string)pinned["path"];
                foreach (Dictionary<string, object> artifact in new[] { cancelled, healed, pinned })
                    Queue(fixture, (string)artifact["path"], ArchivePath(fixture, artifact), "archive", null);
                PointArtifact(healed, ArchivePath(fixture, healed));
                PointArtifact(pinned, ArchivePath(fixture, pinned));
                File.WriteAllBytes(SharePath(fixture, healedSource), TaggedPdf("changed before the job"));
                PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.SystemId, MoveRequest(fixture));
                Assert(
                    fixture.Storage.HandOffLeaseToCommitJob(fixture.SystemId, fixture.SystemId + "-session", job),
                    "The page's lease is handed to the job."
                );
                PortableStorage.CommitJobRunResult first;
                PortableStorage.BeforeCommitJobAuditForTests = id =>
                {
                    throw new IOException("Stopped before the audit line.");
                };
                try
                {
                    using (Pin(fixture, pinnedSource))
                        first = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                }
                finally
                {
                    PortableStorage.BeforeCommitJobAuditForTests = null;
                }
                PortableStorage.CommitJob saved = fixture.Storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && saved.ManifestCommitted
                        && !saved.AuditRecorded
                        && saved.S3Result.MovesApplied == 2
                        && saved.S3Result.MovesHealed == 1
                        && saved.S3Result.MovesReviewed == 0
                        && saved.S3Result.MovesOldCopies == 2
                        && saved.S3Result.MoveAuditLines.Length == 3,
                    "The job file keeps the move counts and lines between the publish and the audit: "
                        + first.Message
                        + " "
                        + String.Join(" | ", saved.S3Result.MoveAuditLines)
                );
                // A job record from before file moves has none of these keys and still loads.
                Dictionary<string, object> header = Decode(
                    Encoding.UTF8.GetString((byte[])InvokePrivate(fixture.Storage, "CommitJobHeaderBytes", saved))
                );
                var s3 = (Dictionary<string, object>)header["s3Result"];
                foreach (string key in s3.Keys.Where(key => key.StartsWith("move")).ToArray())
                    s3.Remove(key);
                byte[] record = Encoding.UTF8.GetBytes(Json.Serialize(header) + "\n").Concat(saved.Envelope).ToArray();
                var earlier = (PortableStorage.CommitJob)InvokePrivate(fixture.Storage, "ParseCommitJob", record);
                Assert(
                    earlier.S3Result.MovesApplied == 0
                        && earlier.S3Result.MoveAuditLines.Length == 0
                        && earlier.S3Result.PublishedFiles == saved.S3Result.PublishedFiles,
                    "A job record from before file moves loads with no moves."
                );

                PortableStorage.CommitJobRunResult second = fixture.Storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddHours(1))
                );
                string[] actions = ((object[])Decode(fixture.Storage.ReadAuditLogs(fixture.SystemId))["recent"])
                    .Select(entry => (string)((Dictionary<string, object>)entry)["action"])
                    .ToArray();
                Func<string, int> written = text => actions.Count(action => action.StartsWith(text));
                Assert(
                    second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && written("COMMIT LOCAL WORKSPACE: ") == 1
                        && actions.Any(action =>
                            action.Contains(
                                "; file moves: 2 applied, 1 restored from the local copy, 0 left for review, "
                                    + "2 old copies left in place; job "
                            )
                        )
                        && written("COMMIT FILE MOVE CANCELLED: records still name " + cancelledSource) == 1
                        && written("COMMIT FILE MOVE RETIRE: " + healedSource) == 1
                        && written("COMMIT FILE MOVE RETIRE: " + pinnedSource) == 1,
                    "The next run writes the COMMIT line and each move line once, from the saved job: "
                        + String.Join(" | ", actions.Take(6))
                );
            }
        }
        finally
        {
            PortableStorage.BackgroundCommitEnabledForTests = enabled;
        }
    }
}
