using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Commit applies the move ledger (local-first PR 8b): copy, verify, records file, then remove the old copy; a move
// that cannot be done becomes a review item with the records back at the old name. Every case runs through
// PublishWorkspace, and the background job through RunCommitJobOnce. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class MoveFixture
    {
        public PortableStorage Storage;
        public string SystemId;
        public string Shared;
        public string Today;
        public readonly List<Dictionary<string, object>> Artifacts = new List<Dictionary<string, object>>();
        public int Revision;

        // Audit log entries already returned with a Commit result (WithMoveLines).
        public int LoggedActions;
    }

    private static MoveFixture NewMoveFixture(string parent, string systemId)
    {
        var fixture = new MoveFixture
        {
            SystemId = systemId,
            Today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        fixture.Storage = ChangedEvidenceStorage(parent, systemId, out fixture.Shared);
        return fixture;
    }

    // Adds a committed Document (a local ZIP published by a Commit) and returns its artifact.
    private static Dictionary<string, object> CommitDocument(MoveFixture fixture, string tag)
    {
        string name = "Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf",
            canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name;
        string organization = Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            "Organizations",
            "GOV"
        );
        File.WriteAllBytes(Path.Combine(organization, name), TaggedPdf("share move commit " + tag));
        fixture.Storage.OrganizeEvidence(fixture.SystemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
        fixture.Storage.CompressEvidence(fixture.SystemId, canonical);
        var artifact = new Dictionary<string, object>
        {
            { "kind", "DoD Cyber Cert" },
            { "filename", name + ".zip" },
            { "path", canonical + ".zip" },
            {
                "sha256",
                Sha256(File.ReadAllBytes(LocalEvidenceFile(fixture.Storage, fixture.SystemId, canonical + ".zip")))
            },
        };
        fixture.Artifacts.Add(artifact);
        Publish(fixture);
        return artifact;
    }

    private static string ArchivePath(MoveFixture fixture, Dictionary<string, object> artifact, string suffix = "")
    {
        string name = (string)artifact["filename"];
        return "Organizations/GOV/GOV Archive/"
            + fixture.Today
            + "/"
            + name.Substring(0, name.Length - ".pdf.zip".Length)
            + suffix
            + ".pdf.zip";
    }

    private static string SharePath(MoveFixture fixture, string relative)
    {
        return Path.Combine(fixture.Shared, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static void PointArtifact(Dictionary<string, object> artifact, string relative)
    {
        artifact["path"] = relative;
        artifact["filename"] = Path.GetFileName(relative);
    }

    // The Commit request: the fixture's artifacts, one CSV row for each, and a changing note so every Commit has a
    // records change.
    private static byte[] MoveRequest(MoveFixture fixture)
    {
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database("changed@example.mil"));
        var user = (Dictionary<string, object>)((object[])database["users"])[0];
        user["last"] = "Test";
        user["first"] = "User";
        user["middle"] = "R" + (fixture.Revision++).ToString(CultureInfo.InvariantCulture);
        user["artifacts"] = fixture.Artifacts.Select(item => (object)new Dictionary<string, object>(item)).ToArray();
        string csv = String.Join(
            "\n",
            fixture.Artifacts.Select(item => PublicationCsv("GOV", (string)item["filename"]))
        );
        return Encoding.UTF8.GetBytes(
            Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
        );
    }

    private static Dictionary<string, object> Publish(MoveFixture fixture)
    {
        return WithMoveLines(fixture, Decode(fixture.Storage.PublishWorkspace(fixture.SystemId, MoveRequest(fixture))));
    }

    // Adds the file move lines written to the shared audit log since the last result, without their identifiers. The
    // line for the number of moves applied is left out; the result's counts are asserted instead.
    private static Dictionary<string, object> WithMoveLines(MoveFixture fixture, Dictionary<string, object> result)
    {
        string[] actions = AuditActions(fixture);
        result["moveLines"] = actions
            .Skip(fixture.LoggedActions)
            .Where(action =>
                action.StartsWith("COMMIT FILE MOVE", StringComparison.Ordinal)
                && !action.StartsWith("COMMIT FILE MOVES APPLIED: ", StringComparison.Ordinal)
            )
            .Select(action => action.Substring(0, action.LastIndexOf("; line ", StringComparison.Ordinal)))
            .Cast<object>()
            .ToArray();
        fixture.LoggedActions = actions.Length;
        return result;
    }

    private static string Queue(MoveFixture fixture, string source, string destination, string action, string sha256)
    {
        return QueueMove(
            fixture.Storage,
            fixture.SystemId,
            source,
            destination,
            action,
            action == "archive" ? fixture.Today : null,
            sha256,
            true
        );
    }

    // The artifact paths in the records file on the system folder, as a Read-Only operator reads it.
    private static string[] ReadOnlyPaths(MoveFixture fixture)
    {
        string cache = Path.Combine(
            Path.GetDirectoryName(fixture.Shared),
            fixture.SystemId + "-reader-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            "mappings.json"
        );
        using (var reader = new PortableStorage("DOMAIN\\reader", cache))
        {
            reader.MapReadOnly(fixture.SystemId, fixture.Shared);
            var database = Decode(reader.ReadManifest(fixture.SystemId));
            return ((object[])database["users"])
                .SelectMany(user => (object[])((Dictionary<string, object>)user)["artifacts"])
                .Select(artifact => (string)((Dictionary<string, object>)artifact)["path"])
                .ToArray();
        }
    }

    private static string[] ArchiveFiles(MoveFixture fixture)
    {
        string archive = Path.Combine(fixture.Shared, "Organizations", "GOV", "GOV Archive");
        return Directory.Exists(archive)
            ? Directory
                .GetFiles(archive, "*", SearchOption.AllDirectories)
                .Select(path => path.Substring(fixture.Shared.Length + 1).Replace(Path.DirectorySeparatorChar, '/'))
                .ToArray()
            : new string[0];
    }

    private static Dictionary<string, object> Moves(Dictionary<string, object> result)
    {
        return result.ContainsKey("moves")
            ? (Dictionary<string, object>)result["moves"]
            : new Dictionary<string, object>();
    }

    private static int MoveCount(Dictionary<string, object> result, string key)
    {
        Dictionary<string, object> moves = Moves(result);
        return moves.ContainsKey(key) ? Convert.ToInt32(moves[key]) : 0;
    }

    private static string MoveLines(Dictionary<string, object> result)
    {
        return String.Join(" | ", Strings(result["moveLines"]));
    }

    private static Dictionary<string, object> ReviewOf(MoveFixture fixture, string key)
    {
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        return map.ContainsKey(key) && map[key].ContainsKey("shareMoveReview")
            ? (Dictionary<string, object>)map[key]["shareMoveReview"]
            : null;
    }

    private static string CommitFailure(MoveFixture fixture)
    {
        return RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.SystemId, MoveRequest(fixture)));
    }

    internal static void RunShareMoveCommit(string parent)
    {
        RunShareMoveCommitApplies(parent);
        RunShareMoveCommitKillPoints(parent);
        RunShareMoveCommitClassification(parent);
        RunShareMoveCommitRecordsCheck(parent);
        RunShareMoveCommitLocks(parent);
        RunShareMoveCommitNames(parent);
        RunShareMoveCommitOrphans(parent);
        RunShareMoveCommitLeaseAndShare(parent);
        RunShareMoveCommitRebase(parent);
        RunShareMoveCommitReviewRoute(parent);
        RunShareMoveCommitJob(parent);
    }

    // An archive of a committed Document: copied, recorded, P removed, the entry finished and a receipt for Q.
    private static void RunShareMoveCommitApplies(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-commit");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Applied");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            byte[] committed = File.ReadAllBytes(SharePath(fixture, source));
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            Dictionary<string, object> result = Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Dictionary<string, object> entry = map[archived];
            var receipts = (System.Collections.IDictionary)
                typeof(PortableStorage)
                    .GetMethod(
                        "LoadPublishedEvidence",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                    )
                    .Invoke(fixture.Storage, new object[] { fixture.Shared, "GOV", null });
            Assert(
                File.Exists(SharePath(fixture, archived))
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(committed)
                    && !File.Exists(SharePath(fixture, source))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                    && MoveCount(result, "applied") == 1
                    && MoveCount(result, "retired") == 1
                    && MoveCount(result, "reviewed") == 0
                    && LedgerCount(map) == 0
                    && !entry.ContainsKey("shareMoveId")
                    && !Strings(entry.ContainsKey("aliases") ? entry["aliases"] : null).Contains(source)
                    && Convert.ToInt64(entry["sharedLength"]) == new FileInfo(SharePath(fixture, archived)).Length
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 1
                    && receipts.Contains(archived),
                "Commit applies a waiting archive: Q holds P's bytes, P is gone, the entry is finished and Q has a receipt: "
                    + Json.Serialize(result.ContainsKey("moves") ? result["moves"] : null)
            );
            // Q now reads its local copy as a committed Document, and a Commit with nothing waiting takes the fast path.
            Assert(
                Equals(Publish(fixture)["evidenceFastPath"], true),
                "After the move is applied the next Commit needs no evidence work."
            );
        }
    }

    // A Commit stopped at each step and run again: the records file holds Q once, P is removed once, no orphan copy,
    // and Read-Only reads P (with P on the system folder) until the records file is written.
    private static void RunShareMoveCommitKillPoints(string parent)
    {
        string[] stages =
        {
            "moves-staging",
            "move-copy",
            "publication-prepared",
            "publication-manifest-committed",
            "move-retire",
            "move-retire-map-written",
            "publication-local-finalize",
            "commit-completion-map-written",
        };
        MoveFixture fixture = NewMoveFixture(parent, "share-move-kill");
        using (fixture.Storage)
        {
            foreach (string stage in stages)
            {
                Dictionary<string, object> artifact = CommitDocument(
                    fixture,
                    "Kill" + (char)('A' + Array.IndexOf(stages, stage))
                );
                string source = (string)artifact["path"],
                    archived = ArchivePath(fixture, artifact);
                Queue(fixture, source, archived, "archive", null);
                PointArtifact(artifact, archived);
                // A new local Document in the same Commit, so the local completion step runs too.
                string extraName =
                        "Sample_Extra"
                        + (char)('A' + Array.IndexOf(stages, stage))
                        + "_(GOV)_DoD_Cyber_Cert_03JAN2026.pdf",
                    extraPath = "Organizations/GOV/GOV DoD Cyber Cert/" + extraName;
                File.WriteAllBytes(
                    Path.Combine(
                        fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                        "Organizations",
                        "GOV",
                        extraName
                    ),
                    TaggedPdf("extra " + stage)
                );
                fixture.Storage.OrganizeEvidence(fixture.SystemId, "Organizations/GOV/" + extraName, "DoD Cyber Cert");
                fixture.Storage.CompressEvidence(fixture.SystemId, extraPath);
                fixture.Artifacts.Add(
                    new Dictionary<string, object>
                    {
                        { "kind", "DoD Cyber Cert" },
                        { "filename", extraName + ".zip" },
                        { "path", extraPath + ".zip" },
                        {
                            "sha256",
                            Sha256(
                                File.ReadAllBytes(
                                    LocalEvidenceFile(fixture.Storage, fixture.SystemId, extraPath + ".zip")
                                )
                            )
                        },
                    }
                );
                PortableStorage.FailAfterStageForTests = stage;
                Dictionary<string, object> stopped = null;
                string failure = RefusalMessage(() => stopped = Publish(fixture));
                PortableStorage.FailAfterStageForTests = null;
                bool recordsWritten =
                    Array.IndexOf(stages, stage) >= Array.IndexOf(stages, "publication-manifest-committed");
                string[] readOnly = ReadOnlyPaths(fixture);
                // The local completion step catches its own failure, rolls that file back and reports it; it is not a stop.
                bool reported = stage == "commit-completion-map-written";
                Assert(
                    (
                        reported
                            ? failure == null
                                && Strings(stopped["completionErrors"])
                                    .Any(error => error.Contains("Injected interruption after " + stage))
                            : failure != null && failure.Contains("Injected interruption after " + stage)
                    )
                        && readOnly.Contains(recordsWritten ? archived : source)
                        && !readOnly.Contains(recordsWritten ? source : archived)
                        && (recordsWritten || File.Exists(SharePath(fixture, source))),
                    stage
                        + ": Read-Only reads P, with P on the system folder, until the records file is written: "
                        + failure
                );
                fixture.Revision--;
                Dictionary<string, object> result = Publish(fixture);
                var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                Assert(
                    File.Exists(SharePath(fixture, archived))
                        && !File.Exists(SharePath(fixture, source))
                        && ReadOnlyPaths(fixture).Contains(archived)
                        && !ReadOnlyPaths(fixture).Contains(source)
                        && LedgerCount(map) == 0
                        && !map.Values.Any(item =>
                            item.ContainsKey("retireSource") || item.ContainsKey("shareMoveReview")
                        )
                        && ArchiveFiles(fixture).Count(path => path.Contains("_Kill"))
                            == Array.IndexOf(stages, stage) + 1
                        && !Directory.GetFiles(fixture.Shared, "*.tmp", SearchOption.AllDirectories).Any(),
                    stage
                        + ": the re-run finishes the move once, with no orphan copy: "
                        + Json.Serialize(result.ContainsKey("moves") ? result["moves"] : null)
                        + " archive "
                        + String.Join(", ", ArchiveFiles(fixture))
                );
            }
        }
    }

    // Every row of the share classification table.
    private static void RunShareMoveCommitClassification(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-classify");
        using (fixture.Storage)
        {
            // Q already holds P's bytes (someone did the move): copied, P removed.
            // Every Document is committed first: a Commit applies the moves already waiting.
            Dictionary<string, object> done = CommitDocument(fixture, "Done"),
                changed = CommitDocument(fixture, "Changed"),
                relabel = CommitDocument(fixture, "Relabel"),
                missing = CommitDocument(fixture, "Missing");
            string doneSource = (string)done["path"],
                doneArchive = ArchivePath(fixture, done);
            Queue(fixture, doneSource, doneArchive, "archive", null);
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, doneArchive)));
            File.Copy(SharePath(fixture, doneSource), SharePath(fixture, doneArchive));
            PointArtifact(done, doneArchive);

            // P changed with a verified local copy, for an archive: Q gets the committed bytes, P stays and is listed.
            string changedSource = (string)changed["path"],
                changedArchive = ArchivePath(fixture, changed);
            byte[] changedCommitted = File.ReadAllBytes(SharePath(fixture, changedSource));
            Queue(fixture, changedSource, changedArchive, "archive", null);
            File.WriteAllBytes(SharePath(fixture, changedSource), TaggedPdf("changed on the share"));
            PointArtifact(changed, changedArchive);

            // P changed, for a relabel: review, records stay at P.
            string relabelSource = (string)relabel["path"],
                relabelTarget =
                    "Organizations/GOV/GOV DoD Cyber Cert/Sample_Relabeled_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, relabelSource, relabelTarget, "relabel", null);
            File.WriteAllBytes(SharePath(fixture, relabelSource), TaggedPdf("relabel changed on the share"));
            PointArtifact(relabel, relabelTarget);

            // P missing without a resume: review, nothing uploaded.
            string missingSource = (string)missing["path"],
                missingArchive = ArchivePath(fixture, missing);
            Queue(fixture, missingSource, missingArchive, "archive", null);
            File.Delete(SharePath(fixture, missingSource));
            PointArtifact(missing, missingArchive);

            // P changed with no local copy (a move-only entry): review.
            string loneName = "Sample_Lone_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip",
                loneSource = "Organizations/GOV/GOV DoD Cyber Cert/" + loneName,
                loneArchive = "Organizations/GOV/GOV Archive/" + fixture.Today + "/" + loneName;
            File.WriteAllBytes(
                SharePath(fixture, loneSource),
                TimestampedEvidenceZip(loneName.Substring(0, loneName.Length - 4), TaggedPdf("lone changed"), 4)
            );
            Queue(fixture, loneSource, loneArchive, "archive", Sha256(TaggedPdf("lone original")));
            var lone = new Dictionary<string, object>
            {
                { "kind", "DoD Cyber Cert" },
                { "sha256", Sha256(TaggedPdf("lone original")) },
            };
            PointArtifact(lone, loneArchive);
            fixture.Artifacts.Add(lone);

            // A recorded PDF hash (.pdf.zip) on a move-only entry still moves by server copy.
            string pdfName = "Sample_PdfHash_(GOV)_DoD_Cyber_Cert_05JAN2026.pdf.zip",
                pdfSource = "Organizations/GOV/GOV DoD Cyber Cert/" + pdfName,
                pdfArchive = "Organizations/GOV/GOV Archive/" + fixture.Today + "/" + pdfName;
            byte[] pdfBytes = TaggedPdf("pdf hash");
            File.WriteAllBytes(
                SharePath(fixture, pdfSource),
                TimestampedEvidenceZip(pdfName.Substring(0, pdfName.Length - 4), pdfBytes, 5)
            );
            Queue(fixture, pdfSource, pdfArchive, "archive", Sha256(pdfBytes));
            var pdfArtifact = new Dictionary<string, object>
            {
                { "kind", "DoD Cyber Cert" },
                { "sha256", Sha256(pdfBytes) },
            };
            PointArtifact(pdfArtifact, pdfArchive);
            fixture.Artifacts.Add(pdfArtifact);

            Dictionary<string, object> result = Publish(fixture);
            string[] paths = ReadOnlyPaths(fixture);
            string lines = MoveLines(result);
            Assert(
                File.Exists(SharePath(fixture, doneArchive))
                    && !File.Exists(SharePath(fixture, doneSource))
                    && paths.Contains(doneArchive),
                "Q already holding P's bytes counts as copied and P is removed."
            );
            Assert(
                File.ReadAllBytes(SharePath(fixture, changedArchive)).SequenceEqual(changedCommitted)
                    && File.Exists(SharePath(fixture, changedSource))
                    && paths.Contains(changedArchive)
                    && ReviewOf(fixture, changedArchive) != null
                    && (string)ReviewOf(fixture, changedArchive)["action"] == "old-copy-left"
                    && MoveCount(result, "healed") == 1,
                "A changed P with a verified local copy: the archive gets the committed bytes and P is left and listed: "
                    + lines
            );
            Assert(
                paths.Contains(relabelSource)
                    && !paths.Contains(relabelTarget)
                    && !File.Exists(SharePath(fixture, relabelTarget))
                    && ReviewOf(fixture, relabelSource) != null
                    && (string)ReviewOf(fixture, relabelSource)["reason"] == "changed on the system folder"
                    && lines.Contains(
                        "COMMIT FILE MOVE REVIEW: "
                            + relabelSource
                            + " → "
                            + relabelTarget
                            + " (relabel) not moved: changed on the system folder; records keep "
                            + relabelSource
                    ),
                "A changed P for a relabel becomes review with the records at P: " + lines
            );
            Assert(
                paths.Contains(missingSource)
                    && !File.Exists(SharePath(fixture, missingArchive))
                    && (string)ReviewOf(fixture, missingSource)["reason"] == "missing on the system folder",
                "P missing without a resume becomes review and nothing is uploaded: " + lines
            );
            Assert(
                paths.Contains(loneSource)
                    && !File.Exists(SharePath(fixture, loneArchive))
                    && ReviewOf(fixture, loneSource) != null,
                "A changed P with no local copy becomes review."
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                File.Exists(SharePath(fixture, pdfArchive))
                    && !File.Exists(SharePath(fixture, pdfSource))
                    && paths.Contains(pdfArchive)
                    && !map.ContainsKey(pdfArchive)
                    && MoveCount(result, "applied") == 3
                    && MoveCount(result, "reviewed") == 3,
                "A recorded PDF hash moves by server copy, and the move-only entry is gone afterwards: "
                    + Json.Serialize(result["moves"])
            );
            string csv = File.ReadAllText(
                Path.Combine(
                    fixture.Shared,
                    "System",
                    "backup",
                    "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                )
            );
            Assert(
                csv.Contains(Path.GetFileName(relabelSource)) && !csv.Contains(Path.GetFileName(relabelTarget)),
                "A review revert renames the CSV row back to P's filename."
            );

            // P missing with a resume and a verified local copy: the archive is uploaded from the local copy.
            Dictionary<string, object> resumed = CommitDocument(fixture, "Resumed");
            string resumedSource = (string)resumed["path"],
                resumedArchive = ArchivePath(fixture, resumed);
            Queue(fixture, resumedSource, resumedArchive, "archive", null);
            PointArtifact(resumed, resumedArchive);
            PortableStorage.FailAfterStageForTests = "moves-staging";
            CommitFailure(fixture);
            File.Delete(SharePath(fixture, resumedSource));
            result = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, resumedArchive))
                    && ReadOnlyPaths(fixture).Contains(resumedArchive)
                    && MoveCount(result, "healed") == 1,
                "P missing on a resume is uploaded from the verified local copy: " + MoveLines(result)
            );
        }
    }

    // 3a: the records decide. A move the records never took is cancelled; the runner run twice makes one entry.
    private static void RunShareMoveCommitRecordsCheck(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-records");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Records");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            // Stopped between the archive route and the records write: the records still name P.
            Queue(fixture, source, archived, "archive", null);
            Dictionary<string, object> result = Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                LedgerCount(map) == 0
                    && map.ContainsKey(source)
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, archived))
                    && ReadOnlyPaths(fixture).Contains(source)
                    && MoveLines(result) == "COMMIT FILE MOVE CANCELLED: records still name " + source,
                "A move the records do not name is cancelled at Commit and the file stays at P: " + MoveLines(result)
            );
            // The v9 runner run twice before Commit: one entry and one Q.
            string first = Queue(fixture, source, archived, "archive", null),
                second = Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            result = Publish(fixture);
            Assert(
                first == archived
                    && second == archived
                    && MoveCount(result, "applied") == 1
                    && ArchiveFiles(fixture).Length == 1
                    && !File.Exists(SharePath(fixture, source)),
                "Running the queue twice before Commit moves the file once."
            );
            // A review revert changes the records path, filename and state hash, and the journal's target is the final
            // hash, which the job's records check accepts.
            Dictionary<string, object> other = CommitDocument(fixture, "Revert");
            string otherSource = (string)other["path"],
                otherTarget =
                    "Organizations/GOV/GOV DoD Cyber Cert/Sample_Reverted_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, otherSource, otherTarget, "relabel", null);
            File.WriteAllBytes(SharePath(fixture, otherSource), TaggedPdf("changed before the revert"));
            PointArtifact(other, otherTarget);
            byte[] request = MoveRequest(fixture);
            PortableStorage.FailAfterStageForTests = "publication-prepared";
            RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.SystemId, request));
            string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId);
            var journal = Decode(
                (string)InvokePrivate(
                    fixture.Storage,
                    "ReadProtectedLocalJson",
                    (string)InvokePrivate(fixture.Storage, "LocalWorkspacePublicationPath", workspace),
                    "workspace-publication",
                    16L * 1024 * 1024
                )
            );
            var local =
                (Dictionary<string, object>)InvokePrivate(fixture.Storage, "ReadLocalWorkspaceDatabase", workspace);
            string localPath = ((object[])((Dictionary<string, object>)((object[])local["users"])[0])["artifacts"])
                .Select(item => (string)((Dictionary<string, object>)item)["path"])
                .First(path => path.Contains("Revert"));
            string stateHash = (string)InvokePrivate(fixture.Storage, "StateHash", local);
            Assert(
                localPath == otherSource
                    && (string)journal["targetStateHash"] == stateHash
                    && Convert.ToInt32(journal["version"]) == 3
                    && ((object[])journal["moves"]).Length == 0,
                "The review revert is saved in the local records before the journal is prepared, with the final hash as target."
            );
            Dictionary<string, object> resumed = Decode(fixture.Storage.PublishWorkspace(fixture.SystemId, request));
            Assert(
                ReadOnlyPaths(fixture).Contains(otherSource) && (string)resumed["stateHash"] == stateHash,
                "The resumed Commit publishes the reverted records with the same hash."
            );
            PointArtifact(other, otherSource);
        }
    }

    // A locked P at copy becomes review while the rest commits; a P that cannot be removed waits in retireSource, never
    // blocks, becomes an old copy left after 5 attempts, and a later move of that entry still removes it.
    private static void RunShareMoveCommitLocks(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-locks");
        using (fixture.Storage)
        {
            Dictionary<string, object> locked = CommitDocument(fixture, "Locked"),
                free = CommitDocument(fixture, "Free");
            string lockedSource = (string)locked["path"],
                lockedArchive = ArchivePath(fixture, locked),
                freeSource = (string)free["path"],
                freeArchive = ArchivePath(fixture, free);
            Queue(fixture, lockedSource, lockedArchive, "archive", null);
            Queue(fixture, freeSource, freeArchive, "archive", null);
            PointArtifact(locked, lockedArchive);
            PointArtifact(free, freeArchive);
            FileStream holder = null;
            PortableStorage.BeforeShareMoveCopyForTests = relative =>
            {
                if (relative == lockedArchive)
                    holder = new FileStream(
                        SharePath(fixture, lockedSource),
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.None
                    );
            };
            Dictionary<string, object> result;
            try
            {
                result = Publish(fixture);
            }
            finally
            {
                PortableStorage.BeforeShareMoveCopyForTests = null;
                if (holder != null)
                    holder.Dispose();
            }
            Assert(
                ReadOnlyPaths(fixture).Contains(lockedSource)
                    && ReviewOf(fixture, lockedSource) != null
                    && File.Exists(SharePath(fixture, freeArchive))
                    && !File.Exists(SharePath(fixture, freeSource))
                    && MoveCount(result, "reviewed") == 1
                    && MoveCount(result, "applied") == 1,
                "A locked P at copy becomes review while the other move commits: " + MoveLines(result)
            );
            PointArtifact(locked, lockedSource);

            // Locked at retire: the copy reads P, but P cannot be deleted while this handle is open.
            Dictionary<string, object> pinned = CommitDocument(fixture, "Pinned");
            string pinnedSource = (string)pinned["path"],
                pinnedArchive = ArchivePath(fixture, pinned);
            Queue(fixture, pinnedSource, pinnedArchive, "archive", null);
            PointArtifact(pinned, pinnedArchive);
            using (new FileStream(SharePath(fixture, pinnedSource), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = Publish(fixture);
                bool workPending;
                var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                Assert(
                    File.Exists(SharePath(fixture, pinnedArchive))
                        && File.Exists(SharePath(fixture, pinnedSource))
                        && (string)map[pinnedArchive]["retireSource"] == pinnedSource
                        && WaitingMoveStatus(fixture.Storage, fixture.SystemId, out workPending) == 0
                        && (int)InvokePrivate(fixture.Storage, "PendingShareMoveCount", fixture.SystemId) == 0
                        && RefusalMessage(() =>
                            fixture.Storage.ProcessReworkRetention(fixture.SystemId, "retire-rules", true)
                        ) == null
                        && MoveCount(result, "retirePending") == 1,
                    "A P that cannot be removed waits in retireSource and blocks neither a Full Rescan nor the fast path: "
                        + MoveLines(result)
                );
                for (int attempt = 2; attempt <= 5; attempt++)
                    result = Publish(fixture);
                map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                Assert(
                    !map[pinnedArchive].ContainsKey("retireSource")
                        && (string)ReviewOf(fixture, pinnedArchive)["action"] == "old-copy-left"
                        && MoveLines(result)
                            .Contains(
                                "COMMIT FILE MOVE RETIRE: "
                                    + pinnedSource
                                    + " left in place: could not be removed after 5 attempts"
                            ),
                    "After 5 attempts the old copy becomes an old copy left in place: " + MoveLines(result)
                );
            }
            // A later move Q -> R of an entry whose old copy waits still removes that old copy.
            Dictionary<string, object> again = CommitDocument(fixture, "Again");
            string againSource = (string)again["path"],
                againArchive = ArchivePath(fixture, again),
                againRelabel =
                    "Organizations/GOV/GOV Archive/"
                    + fixture.Today
                    + "/Sample_AgainRenamed_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, againSource, againArchive, "archive", null);
            PointArtifact(again, againArchive);
            using (new FileStream(SharePath(fixture, againSource), FileMode.Open, FileAccess.Read, FileShare.Read))
                Publish(fixture);
            Queue(fixture, againArchive, againRelabel, "relabel", null);
            PointArtifact(again, againRelabel);
            result = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, againRelabel))
                    && !File.Exists(SharePath(fixture, againArchive))
                    && !File.Exists(SharePath(fixture, againSource))
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId)[againRelabel].ContainsKey("retireSource"),
                "A later move of the entry still removes its waiting old copy: " + MoveLines(result)
            );

            // Retire skips a P the written records still name while it holds the old copy. A P they name that holds
            // another file has no old copy left: it counts as removed, and the file is not touched.
            foreach (bool oldCopy in new[] { true, false })
            {
                string reason = null;
                object[] arguments =
                {
                    fixture.Shared,
                    againRelabel,
                    new Dictionary<string, object>(),
                    oldCopy ? Sha256(File.ReadAllBytes(SharePath(fixture, againRelabel))) : new string('0', 64),
                    againArchive,
                    false,
                    false,
                    new HashSet<string>(new[] { againRelabel }, StringComparer.OrdinalIgnoreCase),
                    MoveLedgerMap(fixture.Storage, fixture.SystemId),
                    (Action)(() => { }),
                    reason,
                };
                string status = (string)
                    typeof(PortableStorage)
                        .GetMethod(
                            "RetireOldCopy",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        )
                        .Invoke(fixture.Storage, arguments);
                Assert(
                    status == (oldCopy ? "retire-skipped" : "retired")
                        && (string)arguments[10] == (oldCopy ? "still referenced" : null)
                        && File.Exists(SharePath(fixture, againRelabel)),
                    "Retire skips an old copy the written records still name, and leaves another file they name: "
                        + status
                );
            }
        }
    }

    // _N reservation: two archives against a foreign Q get distinct names; a Q created during the copy is planned again.
    private static void RunShareMoveCommitNames(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-names");
        using (fixture.Storage)
        {
            Dictionary<string, object> first = CommitDocument(fixture, "Twin"),
                second = CommitDocument(fixture, "Twins");
            string firstArchive = ArchivePath(fixture, first),
                secondArchive = ArchivePath(fixture, first, "_1");
            Queue(fixture, (string)first["path"], firstArchive, "archive", null);
            Queue(fixture, (string)second["path"], secondArchive, "archive", null);
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, firstArchive)));
            File.WriteAllBytes(SharePath(fixture, firstArchive), TaggedPdf("foreign file"));
            PointArtifact(first, firstArchive);
            PointArtifact(second, secondArchive);
            Dictionary<string, object> result = Publish(fixture);
            string[] paths = ReadOnlyPaths(fixture);
            Assert(
                paths.Contains(ArchivePath(fixture, first, "_2"))
                    && paths.Contains(secondArchive)
                    && File.ReadAllBytes(SharePath(fixture, firstArchive)).SequenceEqual(TaggedPdf("foreign file"))
                    && File.Exists(SharePath(fixture, ArchivePath(fixture, first, "_2"))),
                "Two archives against a foreign Q get distinct names: " + String.Join(", ", paths)
            );
            // A file that appears at Q during the copy is never overwritten: the archive takes the next name, a relabel
            // becomes review.
            Dictionary<string, object> race = CommitDocument(fixture, "Race"),
                raceRelabel = CommitDocument(fixture, "RaceRelabel");
            string raceArchive = ArchivePath(fixture, race),
                relabelTarget =
                    "Organizations/GOV/GOV DoD Cyber Cert/Sample_RaceTaken_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, (string)race["path"], raceArchive, "archive", null);
            Queue(fixture, (string)raceRelabel["path"], relabelTarget, "relabel", null);
            PointArtifact(race, raceArchive);
            string relabelSource = (string)raceRelabel["path"];
            PointArtifact(raceRelabel, relabelTarget);
            PortableStorage.BeforeShareMoveCopyForTests = relative =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, relative)));
                File.WriteAllBytes(SharePath(fixture, relative), TaggedPdf("appeared during copy " + relative));
            };
            try
            {
                result = Publish(fixture);
            }
            finally
            {
                PortableStorage.BeforeShareMoveCopyForTests = null;
            }
            paths = ReadOnlyPaths(fixture);
            Assert(
                paths.Contains(ArchivePath(fixture, race, "_1"))
                    && File.ReadAllBytes(SharePath(fixture, raceArchive))
                        .SequenceEqual(TaggedPdf("appeared during copy " + raceArchive))
                    && paths.Contains(relabelSource)
                    && File.ReadAllBytes(SharePath(fixture, relabelTarget))
                        .SequenceEqual(TaggedPdf("appeared during copy " + relabelTarget))
                    && (string)ReviewOf(fixture, relabelSource)["reason"] == "name taken on the system folder",
                "A Q created during the copy is planned again, never overwritten: " + MoveLines(result)
            );
        }
    }

    // Two crashes in a row with a cancelled move: the orphan Q is carried forward and then removed.
    private static void RunShareMoveCommitOrphans(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-orphans");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Orphan");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            PortableStorage.FailAfterStageForTests = "move-copy";
            CommitFailure(fixture);
            Assert(File.Exists(SharePath(fixture, archived)), "The first stop leaves a copy at Q.");
            // The move is cancelled locally, then the next Commit stops again after its journal.
            Queue(fixture, archived, source, "archive", null);
            PointArtifact(artifact, source);
            PortableStorage.FailAfterStageForTests = "moves-staging";
            CommitFailure(fixture);
            Assert(File.Exists(SharePath(fixture, archived)), "The second stop happens before the orphan rule runs.");
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                !File.Exists(SharePath(fixture, archived))
                    && File.Exists(SharePath(fixture, source))
                    && ReadOnlyPaths(fixture).Contains(source),
                "After two stops the orphan copy at Q is still removed: " + MoveLines(result)
            );
        }
    }

    // Lease lost mid-copy and a system folder that fails: nothing reaches the records file.
    private static void RunShareMoveCommitLeaseAndShare(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-lease");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Lease");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            byte[] request = MoveRequest(fixture);
            string failure = RefusalMessage(() =>
                InvokePrivate(fixture.Storage, "PublishWorkspace", fixture.SystemId, request, (Func<bool>)(() => false))
            );
            Assert(
                failure != null
                    && failure.StartsWith("PublicationLeaseLostException")
                    && ReadOnlyPaths(fixture).Contains(source)
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, archived)),
                "A lost lease stops the Commit before any copy and before the records file: " + failure
            );
            PortableStorage.FailAfterErrorForTests = stage => new IOException("The network path was not found.");
            PortableStorage.FailAfterStageForTests = "moves-staging";
            try
            {
                failure = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.SystemId, request));
            }
            finally
            {
                PortableStorage.FailAfterErrorForTests = null;
            }
            Assert(
                failure == "IOException: The network path was not found." && ReadOnlyPaths(fixture).Contains(source),
                "A system folder that fails stops the foreground Commit with an error and no records written: "
                    + failure
            );
            Assert(
                MoveCount(Decode(fixture.Storage.PublishWorkspace(fixture.SystemId, request)), "applied") == 1
                    && ReadOnlyPaths(fixture).Contains(archived),
                "The next Commit applies the move."
            );
        }
    }

    // 3b: another Commit overtook the move (the newer records no longer name P): the rebase check on its own. The
    // rebase through VerifyLatest is in PortableShareMovesRecoveryTests.cs.
    private static void RunShareMoveCommitRebase(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-rebase");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Rebase");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                elsewhere = "Organizations/GOV/GOV Archive/2026-12-01/" + Path.GetFileName(source);
            Queue(fixture, source, archived, "archive", null);
            Func<string, Dictionary<string, object>> records = path =>
            {
                var copy = Decode(Encoding.UTF8.GetString(MoveRequest(fixture)));
                var database = (Dictionary<string, object>)copy["database"];
                var item =
                    (Dictionary<string, object>)
                        ((object[])((Dictionary<string, object>)((object[])database["users"])[0])["artifacts"])[0];
                PointArtifact(item, path);
                return database;
            };
            Dictionary<string, object> before = records(source),
                after = records(elsewhere),
                merged = records(archived);
            InvokePrivate(fixture.Storage, "ReviewShareMovesAfterRebase", fixture.SystemId, before, after, merged);
            var mergedPath = (string)
                (
                    (Dictionary<string, object>)
                        ((object[])((Dictionary<string, object>)((object[])merged["users"])[0])["artifacts"])[0]
                )["path"];
            Assert(
                mergedPath == source
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && (string)ReviewOf(fixture, source)["reason"] == "changed by another Commit",
                "A move another Commit overtook becomes review at rebase and the merged records go back to P."
            );
            // The artifact still points at the archive name in a request built before the rebase.
            PointArtifact(artifact, archived);
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                    && !File.Exists(SharePath(fixture, archived))
                    && File.Exists(SharePath(fixture, source)),
                "The published records name P and nothing is uploaded."
            );
        }
    }

    // The Recovery Center route: list, retry and dismiss.
    private static void RunShareMoveCommitReviewRoute(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-review");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Review");
            string source = (string)artifact["path"],
                target = "Organizations/GOV/GOV DoD Cyber Cert/Sample_Reviewed_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, source, target, "relabel", null);
            PointArtifact(artifact, target);
            byte[] original = File.ReadAllBytes(SharePath(fixture, source));
            File.WriteAllBytes(SharePath(fixture, source), TaggedPdf("changed for review"));
            Publish(fixture);
            PointArtifact(artifact, source);
            var list = (object[])Decode(fixture.Storage.ShareMoveReview(fixture.SystemId, "GET", null))["items"];
            var item = (Dictionary<string, object>)list.Single();
            Assert(
                (string)item["key"] == source
                    && (string)item["kind"] == "move"
                    && (string)item["intended"] == target
                    && (string)item["action"] == "relabel",
                "The review list names the file, the intended name and the action: " + Json.Serialize(list)
            );
            File.WriteAllBytes(SharePath(fixture, source), original);
            var retried = Decode(
                fixture.Storage.ShareMoveReview(
                    fixture.SystemId,
                    "POST",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(new Dictionary<string, object> { { "operation", "retry" }, { "key", source } })
                    )
                )
            );
            Assert(
                Equals(retried["retried"], true)
                    && (string)retried["to"] == target
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                "Retry arms the move again for the next Commit."
            );
            PointArtifact(artifact, target);
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, target)) && !File.Exists(SharePath(fixture, source)),
                "The retried move is applied at the next Commit."
            );
            // Dismiss keeps the file where it is.
            Dictionary<string, object> kept = CommitDocument(fixture, "Kept");
            string keptSource = (string)kept["path"],
                keptTarget =
                    "Organizations/GOV/GOV DoD Cyber Cert/Sample_KeptRenamed_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, keptSource, keptTarget, "relabel", null);
            File.Delete(SharePath(fixture, keptSource));
            PointArtifact(kept, keptTarget);
            Publish(fixture);
            PointArtifact(kept, keptSource);
            var dismissed = Decode(
                fixture.Storage.ShareMoveReview(
                    fixture.SystemId,
                    "POST",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object> { { "operation", "dismiss" }, { "key", keptSource } }
                        )
                    )
                )
            );
            Assert(
                Equals(dismissed["dismissed"], true) && ReviewOf(fixture, keptSource) == null,
                "Dismiss drops the review and keeps the file at P."
            );
            Assert(
                LauncherPolicy.StorageActionWritesOnlyLocalCopy("share-move-review", "GET")
                    && LauncherPolicy.StorageActionWritesOnlyLocalCopy("share-move-review", "POST")
                    && LauncherPolicy.StorageActionRequiresLease("share-move-review", "GET")
                    && !LauncherPolicy.ReadOnlyStorageActionAllowed("share-move-review", "GET"),
                "The review route is Full Access and local-only, so it reads no fence."
            );
        }
    }

    // The background job runs the same Commit: the move is applied, and the COMMIT line and the move lines after it are
    // written once.
    private static void RunShareMoveCommitJob(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-job");
        using (fixture.Storage)
        {
            Dictionary<string, object> applied = CommitDocument(fixture, "JobApplied"),
                reviewed = CommitDocument(fixture, "JobReview");
            string appliedSource = (string)applied["path"],
                appliedArchive = ArchivePath(fixture, applied),
                reviewedSource = (string)reviewed["path"],
                reviewedTarget =
                    "Organizations/GOV/GOV DoD Cyber Cert/Sample_JobRenamed_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Queue(fixture, appliedSource, appliedArchive, "archive", null);
            Queue(fixture, reviewedSource, reviewedTarget, "relabel", null);
            File.Delete(SharePath(fixture, reviewedSource));
            PointArtifact(applied, appliedArchive);
            PointArtifact(reviewed, reviewedTarget);
            PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.SystemId, MoveRequest(fixture));
            Assert(
                fixture.Storage.HandOffLeaseToCommitJob(fixture.SystemId, fixture.SystemId + "-session", job),
                "The page's lease is handed to the job."
            );
            PortableStorage.FailAfterStageForTests = "move-copy";
            PortableStorage.CommitJobRunResult first = fixture.Storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            PortableStorage.CommitJobRunResult second = fixture.Storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddHours(1))
            );
            var log = Decode(fixture.Storage.ReadAuditLogs(fixture.SystemId));
            string[] actions = ((object[])log["recent"])
                .Select(entry => (string)((Dictionary<string, object>)entry)["action"])
                .ToArray();
            string[] commits = actions.Where(action => action.StartsWith("COMMIT LOCAL WORKSPACE: ")).ToArray(),
                reviews = actions.Where(action => action.StartsWith("COMMIT FILE MOVE REVIEW: ")).ToArray();
            Assert(
                first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && File.Exists(SharePath(fixture, appliedArchive))
                    && !File.Exists(SharePath(fixture, appliedSource))
                    && ReadOnlyPaths(fixture).Contains(reviewedSource)
                    && commits.Length == 1
                    && reviews.Length == 1
                    && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 (0 restored from the local copy)") == 1
                    && Array.IndexOf(actions, reviews[0]) == Array.IndexOf(actions, commits[0]) - 1,
                "The job pauses on a failed copy, then applies the move and writes the COMMIT and move lines once: "
                    + first.Outcome
                    + " "
                    + second.Outcome
                    + " "
                    + String.Join(" | ", actions.Take(6))
            );
        }
    }
}
