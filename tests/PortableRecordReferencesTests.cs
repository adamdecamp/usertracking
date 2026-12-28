using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// Commit's reference step (PortableRecordReferences.cs): a record is never pointed at another Document's file with the
// same name, a Commit that is sent again decides as it did, and a waiting ZIP with other content no longer stops every
// Commit while the recorded file is in place. Two users have a record of the same name: "own" is the one whose file has
// the name on the system folder, "other" the one that another file belongs to. The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class ReferenceCase
    {
        public string Kind;
        public string Tag;

        // The paths of the ZIP and of the loose PDF with this name.
        public string Zip;
        public string Pdf;
        public Dictionary<string, object> Own;
        public Dictionary<string, object> Other;

        // The records as they must be after the Commit; the hash is null when the record gives none.
        public string OwnPath;
        public string OwnHash;
        public string OtherPath;
        public string OtherHash;

        public bool Is(params string[] kinds)
        {
            return kinds.Contains(Kind, StringComparer.Ordinal);
        }
    }

    private sealed class ReferenceFixture
    {
        public MoveFixture Move;
        public List<ReferenceCase> Cases = new List<ReferenceCase>();
        public bool OtherFirst;

        public string Id
        {
            get { return Move.SystemId; }
        }

        public PortableStorage Storage
        {
            get { return Move.Storage; }
        }
    }

    // taken: another file waits for the ZIP name that the recorded file has, and gets a _CONFLICT_ name. taken-before:
    // that was an earlier Commit, and the record gives no hash and is made now. taken-before-hash: the same with its hash.
    // moved: the other file was committed there and renamed since, and a file was put at its old name. loose: the record
    // names a PDF, and another file waits for the name of its ZIP. loose-before and loose-before-hash: that ZIP is
    // committed already. gone: as taken, and the recorded file is missing. kept: the file is where the receipt of this
    // computer has it, so a record with no hash gets the hash. kept-pdf: the same for a record that still names the PDF.
    // replaced: the file at the receipt's name was replaced by hand. touched: it has another time. zip-gone: the record
    // names a PDF, and the ZIP with the same PDF that this computer has a receipt for was removed. mine: a new file was
    // stored for the record, whose name another file has, and the record gives no hash.
    private static readonly string[] ReferenceKinds =
    {
        "taken",
        "taken-before",
        "taken-before-hash",
        "moved",
        "loose",
        "loose-before",
        "loose-before-hash",
        "gone",
        "kept",
        "kept-pdf",
        "replaced",
        "touched",
        "zip-gone",
        "mine",
    };

    // The kinds whose records a Commit that is sent again could decide in another way, and where it stops: once the records
    // are written, and once the local copy has them and finishes the files (that Commit ends, with a warning).
    private static readonly string[] ReferenceStopKinds =
    {
        "taken",
        "taken-before",
        "moved",
        "loose",
        "kept-pdf",
        "mine",
    };
    private static readonly string[] ReferenceStops =
    {
        "publication-manifest-committed",
        "commit-completion-map-written",
    };

    private static ReferenceFixture NewReferenceFixture(string parent, string id, bool otherFirst)
    {
        return new ReferenceFixture { Move = NewMoveFixture(parent, id), OtherFirst = otherFirst };
    }

    private static Dictionary<string, object> ReferenceRecord(string path, string sha256)
    {
        var record = new Dictionary<string, object> { { "kind", "DoD Cyber Cert" } };
        PointArtifact(record, path);
        if (sha256 != null)
            record["sha256"] = sha256;
        return record;
    }

    // As Add User stores a chosen PDF: a ZIP that waits for Commit.
    private static Dictionary<string, object> StoreReferencePdf(
        ReferenceFixture fixture,
        ReferenceCase item,
        string tag
    )
    {
        Dictionary<string, object> stored = Decode(
            fixture.Storage.StoreEvidencePdf(
                fixture.Id,
                "GOV",
                "DoD Cyber Cert",
                Path.GetFileName(item.Zip),
                TaggedPdf(tag + " " + item.Tag)
            )
        );
        return ReferenceRecord((string)stored["path"], (string)stored["sha256"]);
    }

    private static byte[] ReferenceRequest(ReferenceFixture fixture)
    {
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database("robin@example.test"));
        var own = (Dictionary<string, object>)((object[])database["users"])[0];
        var other =
            (Dictionary<string, object>)
                ((object[])((Dictionary<string, object>)Json.DeserializeObject(Database("sam@example.test")))["users"])[
                    0
                ];
        own["middle"] = "R" + fixture.Move.Revision++;
        other["id"] = "user-2";
        Func<Func<ReferenceCase, Dictionary<string, object>>, object[]> records = pick =>
            fixture
                .Cases.Select(pick)
                .Where(record => record != null)
                .Select(record => (object)new Dictionary<string, object>(record))
                .ToArray();
        own["artifacts"] = records(item => item.Own);
        other["artifacts"] = records(item => item.Other);
        database["users"] = fixture.OtherFirst ? new object[] { other, own } : new object[] { own, other };
        return Encoding.UTF8.GetBytes(
            Json.Serialize(
                new Dictionary<string, object>
                {
                    { "database", database },
                    { "csv", PublicationCsvText(ReferenceCsvRows((object[])database["users"])) },
                }
            )
        );
    }

    // A row for each record, with the e-mail address of its user.
    private static string[] ReferenceCsvRows(object[] users)
    {
        return users
            .Cast<Dictionary<string, object>>()
            .SelectMany(user =>
                ((object[])user["artifacts"])
                    .Cast<Dictionary<string, object>>()
                    .Select(record =>
                        PublicationCsvRow("GOV", (string)record["filename"], "Current", (string)user["email"])
                    )
            )
            .ToArray();
    }

    // The CSV backup has the rows of the records that were written, and a Missing row for each user in missing, whose
    // record was removed.
    private static void AssertReferenceCsv(ReferenceFixture fixture, string when, params string[] missing)
    {
        fixture.Storage.FinalizeMappedBackups();
        string[] rows = File.ReadAllText(
                    Path.Combine(
                        fixture.Move.Shared,
                        "System",
                        "backup",
                        "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                    )
                )
                .Split('\n')
                .Skip(1)
                .OrderBy(row => row, StringComparer.Ordinal)
                .ToArray(),
            expected = ReferenceCsvRows((object[])Decode(fixture.Storage.ReadManifest(fixture.Id))["users"])
                .Concat(missing.Select(email => PublicationCsvRow("GOV", "", "Missing", email)))
                .OrderBy(row => row, StringComparer.Ordinal)
                .ToArray();
        Assert(
            rows.SequenceEqual(expected),
            "The CSV backup has the names in the records ("
                + when
                + "): "
                + String.Join(" | ", rows.Except(expected))
                + " instead of "
                + String.Join(" | ", expected.Except(rows))
        );
    }

    private static Dictionary<string, object> PublishReferences(ReferenceFixture fixture)
    {
        return Decode(fixture.Storage.PublishWorkspace(fixture.Id, ReferenceRequest(fixture)));
    }

    private static Dictionary<string, object> WrittenReference(ReferenceFixture fixture, string user, string tag)
    {
        return ((object[])Decode(fixture.Storage.ReadManifest(fixture.Id))["users"])
            .Cast<Dictionary<string, object>>()
            .Where(item => (string)item["id"] == user)
            .SelectMany(item => (object[])item["artifacts"])
            .Cast<Dictionary<string, object>>()
            .SingleOrDefault(record => ((string)record["path"]).Contains("Sample_" + tag + "_"));
    }

    private static string HashOf(Dictionary<string, object> record)
    {
        return record.ContainsKey("sha256") ? (string)record["sha256"] : null;
    }

    private static string ConflictPath(string zip, byte[] pdf)
    {
        return zip.Replace(".pdf.zip", "_CONFLICT_" + Sha256(pdf).Substring(0, 8).ToUpperInvariant() + ".pdf.zip");
    }

    private static ReferenceCase NewReferenceCase(string kind, string suffix)
    {
        // Two letters of each word: a longer name would be shortened where the test folder has a long path.
        string tag = String.Concat(kind.Split('-').Select(word => word.Substring(0, 2))) + suffix,
            pdf = OrganizeCyber + "Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
        return new ReferenceCase
        {
            Kind = kind,
            Tag = tag,
            Pdf = pdf,
            Zip = pdf + ".zip",
        };
    }

    // The record of the file at path, which must stay as it is.
    private static void KeepOwnReference(ReferenceFixture fixture, ReferenceCase item, string path, bool hashed)
    {
        item.Own = ReferenceRecord(path, hashed ? Sha256(File.ReadAllBytes(SharePath(fixture.Move, path))) : null);
        item.OwnPath = path;
        item.OwnHash = HashOf(item.Own);
    }

    private static void AddReferenceCases(ReferenceFixture fixture, string[] kinds)
    {
        PrepareReferenceCases(fixture, kinds, "");
        MakeReferenceRecords(fixture);
    }

    // What the cases have before the Commit that is tested, with two Commits for them all. waiting, waiting-loose and
    // unclaimed (not in ReferenceKinds) are taken and loose with another waiting file, or with one that has no record.
    // rename, organize and archive are for RunReferenceMoves.
    private static void PrepareReferenceCases(ReferenceFixture fixture, string[] kinds, params string[] suffixes)
    {
        fixture.Cases = suffixes.SelectMany(suffix => kinds.Select(kind => NewReferenceCase(kind, suffix))).ToList();
        foreach (ReferenceCase item in fixture.Cases)
        {
            if (item.Is("loose", "loose-before", "loose-before-hash", "waiting-loose", "zip-gone"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture.Move, item.Pdf)));
                File.WriteAllBytes(SharePath(fixture.Move, item.Pdf), TaggedPdf("own " + item.Tag));
            }
            else if (!item.Is("moved", "kept", "kept-pdf", "replaced", "touched", "rename", "organize", "archive"))
                AddSharedFile(fixture.Move, item.Zip, "own " + item.Tag);
            if (item.Is("taken", "gone", "waiting", "unclaimed"))
                KeepOwnReference(fixture, item, item.Zip, true);
            else if (item.Is("loose", "waiting-loose"))
                KeepOwnReference(fixture, item, item.Pdf, true);
            else if (item.Kind != "mine")
                item.Other = StoreReferencePdf(fixture, item, item.Kind == "zip-gone" ? "own" : "other");
        }
        PublishReferences(fixture);
        foreach (ReferenceCase item in fixture.Cases.Where(item => item.Other != null))
            item.Other = new Dictionary<string, object>(WrittenReference(fixture, "user-2", item.Tag));
        foreach (ReferenceCase item in fixture.Cases.Where(item => item.Kind == "moved"))
        {
            string name = "Sample_" + item.Tag + "_Moved_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            fixture.Storage.NormalizeEvidenceFilename(fixture.Id, item.Zip, name);
            PointArtifact(item.Other, OrganizeCyber + name);
        }
        PublishReferences(fixture);
    }

    // The files and records that the tested Commit finds.
    private static void MakeReferenceRecords(ReferenceFixture fixture)
    {
        foreach (ReferenceCase item in fixture.Cases)
        {
            string path = SharePath(fixture.Move, item.Zip),
                conflict = ConflictPath(item.Zip, TaggedPdf("other " + item.Tag));
            switch (item.Kind)
            {
                case "taken":
                case "loose":
                case "gone":
                    if (item.Kind == "gone")
                        File.Delete(path);
                    item.Other = StoreReferencePdf(fixture, item, "other");
                    item.OtherPath = item.Kind == "taken" ? conflict : item.Zip;
                    break;
                case "unclaimed":
                    StoreReferencePdf(fixture, item, "other");
                    break;
                case "taken-before":
                case "taken-before-hash":
                    KeepOwnReference(fixture, item, item.Zip, item.Kind == "taken-before-hash");
                    item.OtherPath = conflict;
                    break;
                case "moved":
                    AddSharedFile(fixture.Move, item.Zip, "own " + item.Tag);
                    KeepOwnReference(fixture, item, item.Zip, false);
                    item.OtherPath = (string)item.Other["path"];
                    break;
                case "loose-before":
                case "loose-before-hash":
                    KeepOwnReference(fixture, item, item.Pdf, item.Kind == "loose-before-hash");
                    item.OtherPath = item.Zip;
                    break;
                case "mine":
                    // The record gives no hash, so it stays with the file that has the name (PortableRecordLocalFiles.cs).
                    StoreReferencePdf(fixture, item, "other");
                    KeepOwnReference(fixture, item, item.Zip, false);
                    break;
                case "zip-gone":
                    item.Other = null;
                    File.Delete(path);
                    KeepOwnReference(fixture, item, item.Pdf, true);
                    break;
                case "kept":
                case "kept-pdf":
                case "replaced":
                case "touched":
                    item.Other = null;
                    item.Own = ReferenceRecord(item.Kind == "kept-pdf" ? item.Pdf : item.Zip, null);
                    item.OwnPath = item.Zip;
                    if (item.Is("kept", "kept-pdf"))
                        item.OwnHash = Sha256(File.ReadAllBytes(path));
                    else if (item.Kind == "replaced")
                        AddSharedFile(fixture.Move, item.Zip, "replaced " + item.Tag);
                    else
                        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-7));
                    break;
            }
            if (item.Other != null)
                item.OtherHash = HashOf(item.Other);
        }
    }

    // Each record names its own file, which is there with the recorded hash. Only the file of "gone" was removed by hand.
    private static void AssertReferences(ReferenceFixture fixture, string when)
    {
        Func<Dictionary<string, object>, string, string, bool, bool> holds = (record, path, hash, missing) =>
            record != null
            && (string)record["path"] == path
            && (string)record["filename"] == Path.GetFileName(path)
            && HashOf(record) == hash
            && (
                missing
                || (
                    File.Exists(SharePath(fixture.Move, path))
                    && (hash == null || Sha256(File.ReadAllBytes(SharePath(fixture.Move, path))) == hash)
                )
            );
        foreach (ReferenceCase item in fixture.Cases)
        {
            Dictionary<string, object> own = WrittenReference(fixture, "user-1", item.Tag),
                other = WrittenReference(fixture, "user-2", item.Tag);
            Assert(
                holds(own, item.OwnPath, item.OwnHash, item.Kind == "gone")
                    && (item.OtherPath == null ? other == null : holds(other, item.OtherPath, item.OtherHash, false)),
                "Each record names its own file ("
                    + item.Kind
                    + ", "
                    + when
                    + (fixture.OtherFirst ? ", the other user first" : "")
                    + "): "
                    + Json.Serialize(new[] { own, other })
                    + " instead of "
                    + String.Join(" | ", item.OwnPath, item.OwnHash, item.OtherPath, item.OtherHash)
            );
        }
    }

    internal static void RunRecordReferences(string parent)
    {
        RunReferenceKinds(parent);
        RunReferenceStops(parent, ReferenceStopKinds.Concat(new[] { "kept" }).ToArray(), ReferenceStops, false);
        RunReferenceStops(parent, ReferenceStopKinds, ReferenceStops.Take(1).ToArray(), true);
        RunReferenceWaitingZip(parent);
        RunReferenceUnclaimedZip(parent);
        RunReferenceStep(parent);
    }

    // The kinds in one Commit, then a Commit with the records of the answer and an edit.
    private static void RunReferenceKinds(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-r", false);
        using (fixture.Storage)
        {
            AddReferenceCases(fixture, ReferenceKinds);
            string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
            Assert(warnings.Length == 0, "No file was left out: " + String.Join(" | ", warnings));
            AssertReferences(fixture, "first Commit");
            AssertReferenceCsv(fixture, "first Commit");
            foreach (ReferenceCase item in fixture.Cases)
            {
                item.Own = new Dictionary<string, object>(WrittenReference(fixture, "user-1", item.Tag));
                if (item.Other != null)
                    item.Other = new Dictionary<string, object>(WrittenReference(fixture, "user-2", item.Tag));
            }
            PublishReferences(fixture);
            AssertReferences(fixture, "second Commit");
            AssertReferenceCsv(fixture, "second Commit");
        }
    }

    // The Commit stops once at each of the stop points and is sent again, by the page or by the background job. Before the
    // page sends it again, the files of kept and kept-pdf get another time. Their records follow the ones that were written
    // with a hash, so the Commit is finished instead of refused as changed. The other user comes first here, unlike in
    // RunReferenceKinds, and the records are checked at the stop as well.
    private static void RunReferenceStops(string parent, string[] kinds, string[] stops, bool job)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-stop" + (job ? "-job" : ""), true);
        using (fixture.Storage)
        {
            PrepareReferenceCases(fixture, kinds, stops.Select((stop, index) => "At" + index).ToArray());
            List<ReferenceCase> cases = fixture.Cases;
            for (int index = 0; index < stops.Length; index++)
            {
                fixture.Cases = cases.Skip(index * kinds.Length).Take(kinds.Length).ToList();
                MakeReferenceRecords(fixture);
                byte[] request = ReferenceRequest(fixture);
                string outcome = null;
                bool stopped = false;
                WithReferenceStages(
                    stage =>
                    {
                        if (stage != stops[index] || stopped)
                            return;
                        stopped = true;
                        AssertReferences(fixture, "stopped at " + stage);
                        throw new IOException("Synthetic stop");
                    },
                    () =>
                        outcome = job
                            ? RunReferenceJob(fixture, request)
                            : RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.Id, request))
                                + " then "
                                + (
                                    RefusalMessage(() =>
                                    {
                                        foreach (
                                            ReferenceCase item in fixture.Cases.Where(item =>
                                                item.Is("kept", "kept-pdf")
                                            )
                                        )
                                            File.SetLastWriteTimeUtc(
                                                SharePath(fixture.Move, item.Zip),
                                                new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc)
                                            );
                                        fixture.Storage.PublishWorkspace(fixture.Id, request);
                                    }) ?? "Completed"
                                )
                );
                Assert(
                    stopped && outcome.EndsWith("Completed", StringComparison.Ordinal),
                    "A Commit that stopped at " + stops[index] + " is finished: " + outcome
                );
                AssertReferences(fixture, (job ? "background Commit" : "Commit") + " sent again after " + stops[index]);
            }
        }
    }

    // Only the stop points of this thread: the backup timer of an open system passes some as well.
    private static void WithReferenceStages(Action<string> reached, Action action)
    {
        int thread = Thread.CurrentThread.ManagedThreadId;
        PortableStorage.StageReachedForTests = stage =>
        {
            if (Thread.CurrentThread.ManagedThreadId == thread)
                reached(stage);
        };
        try
        {
            action();
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
        }
    }

    // A background Commit with its retries. The page's session has the lease again afterwards.
    private static string RunReferenceJob(ReferenceFixture fixture, byte[] request)
    {
        string session = fixture.Id + "-session",
            outcomes = "";
        PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.Id, request);
        Assert(fixture.Storage.HandOffLeaseToCommitJob(fixture.Id, session, job), "The job gets the lease.");
        for (int run = 0; run < 3 && !outcomes.EndsWith("Completed", StringComparison.Ordinal); run++)
        {
            PortableStorage.CommitJobRunResult result = fixture.Storage.RunCommitJobOnce(
                fixture.Id,
                CommitJobOptions(CommitJobClock.AddHours(run))
            );
            outcomes += " " + result.Message + " " + result.Outcome;
        }
        Assert(
            fixture.Storage.MapForFullSession(fixture.Id, fixture.Move.Shared, session),
            "The page's session has the lease again:" + outcomes
        );
        return outcomes;
    }

    // A PDF with a recorded name and other content is dropped in the organization folder, and only the ZIP step of its
    // Sync row is applied. The recorded file is on the system folder, so the ZIP waits in the local copy, the record keeps
    // its version, and everything else is committed, with the warning each time. waiting-loose: the record names a PDF, and
    // the ZIP is one that was stored for a user who was not saved.
    private static void RunReferenceWaitingZip(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-wait", false);
        using (fixture.Storage)
        {
            AddReferenceCases(fixture, new[] { "waiting", "waiting-loose", "taken" });
            ReferenceCase waiting = fixture.Cases[0];
            ReferenceCase[] left = fixture.Cases.Take(2).ToArray();
            string filename = Path.GetFileName(waiting.Pdf);
            File.WriteAllBytes(
                Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.Id), "Organizations", "GOV", filename),
                TaggedPdf("waiting " + waiting.Tag)
            );
            fixture.Storage.OrganizeEvidence(fixture.Id, "Organizations/GOV/" + filename, "DoD Cyber Cert");
            fixture.Storage.CompressEvidence(fixture.Id, waiting.Pdf);
            StoreReferencePdf(fixture, left[1], "waiting");
            string local = LocalEvidenceFile(fixture.Storage, fixture.Id, waiting.Zip),
                recorded = SharePath(fixture.Move, waiting.OwnPath);
            byte[] bytes = File.ReadAllBytes(recorded);
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = PublishReferences(fixture);
                Dictionary<string, Dictionary<string, object>> map = MoveLedgerMap(fixture.Storage, fixture.Id);
                string[] warnings = Strings(result["completionErrors"]),
                    audit = AuditActions(fixture.Move);
                Assert(
                    warnings.Length == left.Length
                        && Convert.ToInt32(result["publishedFiles"]) == (commit == 1 ? 1 : 0)
                        && left.All(item =>
                            warnings.Contains(
                                PortableStorage.ChangedRecordedEvidenceWarning("GOV", (string)item.Own["filename"])
                            )
                            && Equals(map[item.Zip]["pending"], true)
                            && ZipHoldsPdf(
                                LocalEvidenceFile(fixture.Storage, fixture.Id, item.Zip),
                                TaggedPdf("waiting " + item.Tag)
                            )
                            && !ShareHoldsPdf(fixture.Move.Shared, TaggedPdf("waiting " + item.Tag))
                            && audit.Count(action =>
                                action.StartsWith(
                                    "COMMIT EVIDENCE LEFT AS RECORDED: " + item.Own["filename"] + " (GOV)",
                                    StringComparison.Ordinal
                                )
                            ) == commit
                        ),
                    "The waiting ZIPs are left out of Commit " + commit + ": " + String.Join(" | ", warnings)
                );
                AssertReferences(fixture, "waiting ZIPs with other content, Commit " + commit);
            }
            // The next Commit writes its records and stops, and the recorded file is changed by hand before the request is
            // sent again. The stopped Commit left the ZIP out, so this one does too.
            byte[] request = ReferenceRequest(fixture);
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            string stopped = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.Id, request));
            File.WriteAllBytes(recorded, bytes.Concat(new byte[] { 32 }).ToArray());
            string again = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.Id, request));
            File.WriteAllBytes(recorded, bytes);
            Assert(
                stopped != null && again == null,
                "The Commit that left the ZIP out is finished: " + stopped + " | " + again
            );
            // The ZIP is recorded for the other user: it is published, and the warning about it ends.
            waiting.OtherHash = Sha256(File.ReadAllBytes(local));
            waiting.Other = ReferenceRecord(waiting.Zip, waiting.OtherHash);
            waiting.OtherPath = ConflictPath(waiting.Zip, TaggedPdf("waiting " + waiting.Tag));
            string[] rest = Strings(PublishReferences(fixture)["completionErrors"]);
            Assert(rest.Length == 1, "Only the other ZIP is left out: " + String.Join(" | ", rest));
            AssertReferences(fixture, "the ZIP recorded for another user");
        }
    }

    // A waiting ZIP that no record claims still stops the Commit when the recorded file was changed or is missing.
    private static void RunReferenceUnclaimedZip(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-stays", false);
        using (fixture.Storage)
        {
            AddReferenceCases(fixture, new[] { "unclaimed" });
            ReferenceCase item = fixture.Cases[0];
            string recorded = SharePath(fixture.Move, item.Zip),
                records = fixture.Storage.ReadManifest(fixture.Id);
            foreach (bool changed in new[] { true, false })
            {
                if (changed)
                    AddSharedFile(fixture.Move, item.Zip, "changed by hand");
                else
                    File.Delete(recorded);
                string refusal = RefusalMessage(() => PublishReferences(fixture));
                Assert(
                    refusal
                        == "InvalidDataException: A recorded local ZIP changed before Commit: "
                            + Path.GetFileName(item.Zip)
                        && fixture.Storage.ReadManifest(fixture.Id) == records
                        && !ShareHoldsPdf(fixture.Move.Shared, TaggedPdf("other " + item.Tag)),
                    "The Commit stops before it writes anything: " + refusal
                );
            }
        }
    }

    private const string StepSystem = "rr-step";

    // The step itself, for a record with no hash and a file that this Commit stores. Commit prepares the local files first,
    // which can give such a record the hash of its own file (PrepareLocalPublicationEvidence), so these decisions are asked
    // for directly. asked: the name the file waits for; stored: the one it gets.
    private static void RunReferenceStep(string parent)
    {
        const string name = "Sample_Step_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf",
            top = "Organizations/GOV/" + name + ".zip",
            pdf = OrganizeCyber + name,
            zip = pdf + ".zip";
        string conflict = ConflictPath(zip, TaggedPdf("step")),
            hash = Sha256(TaggedPdf("step")),
            shared = Path.Combine(parent, StepSystem),
            loose = Path.Combine(shared, pdf.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(loose));
        using (
            var storage = new PortableStorage("DOMAIN\\step", Path.Combine(parent, "rr-step-cache", "mappings.json"))
        )
        {
            storage.MapForFullSession(StepSystem, shared, "rr-step-session");
            foreach (bool otherFirst in new[] { false, true })
            {
                Action<string, string, string, string, string, string, bool> check = (
                    title,
                    ownPath,
                    otherPath,
                    otherHash,
                    asked,
                    stored,
                    follows
                ) =>
                {
                    Dictionary<string, object> own = ReferenceRecord(ownPath, null),
                        other = otherPath == null ? null : ReferenceRecord(otherPath, otherHash);
                    ReconcileReferences(storage, shared, own, other, otherFirst, asked, stored, hash);
                    Assert(
                        (string)own["path"] == (follows ? stored : ownPath)
                            && HashOf(own) == (follows ? hash : null)
                            && (
                                other == null
                                || (string)other["path"] == (otherHash == null ? otherPath : stored)
                                    && HashOf(other) == otherHash
                            ),
                        title + (otherFirst ? " (the other user first): " : ": ") + Json.Serialize(new[] { own, other })
                    );
                };
                check("The only record follows its file", zip, null, null, zip, zip, true);
                check("The file goes to its document-type folder", top, null, null, top, zip, true);
                check("The record names the PDF of the ZIP", pdf, null, null, zip, zip, true);
                check("A file with a conflict name that another record claims", zip, zip, hash, zip, conflict, false);
                check("A file with a conflict name that no record claims", zip, null, null, zip, conflict, false);
                check("Another record claims the file by its hash", pdf, zip, hash, zip, zip, false);
                check("Another record has the name the file gets", top, zip, null, top, zip, false);
                check("Two records with no hash have the name", pdf, zip, null, zip, zip, false);
                File.WriteAllBytes(loose, TaggedPdf("loose"));
                check("A loose PDF is at the record's path", pdf, null, null, zip, zip, false);
                check("A loose PDF beside the ZIP that the record names", zip, null, null, zip, zip, true);
                File.Delete(loose);
                // The recorded file, a ZIP that holds the PDF whose hash the record gives, is in place, and so does the
                // waiting one: it is not another Document's, so the Commit stops.
                string inside = Sha256(TaggedPdf("inside"));
                File.WriteAllBytes(loose + ".zip", TimestampedEvidenceZip(name, TaggedPdf("inside"), 5));
                Dictionary<string, object> named = ReferenceRecord(zip, inside);
                Exception stop = null;
                try
                {
                    ReconcileReferences(storage, shared, named, null, otherFirst, zip, conflict, hash);
                }
                catch (TargetInvocationException error)
                {
                    stop = error.InnerException;
                }
                Assert(
                    stop is InvalidDataException
                        && stop.Message == "A recorded local ZIP changed before Commit: " + name + ".zip"
                        && (string)named["path"] == zip
                        && HashOf(named) == inside,
                    "A waiting ZIP that holds the recorded PDF stops the Commit: " + stop
                );
                File.Delete(loose + ".zip");
            }
        }
    }

    private static void ReconcileReferences(
        PortableStorage storage,
        string shared,
        Dictionary<string, object> own,
        Dictionary<string, object> other,
        bool otherFirst,
        string asked,
        string stored,
        string hash
    )
    {
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        Func<string, Type> nested = name => typeof(PortableStorage).GetNestedType(name, BindingFlags.NonPublic);
        Type evidence = nested("PublicationEvidence");
        object file = Activator.CreateInstance(evidence, true);
        foreach (
            KeyValuePair<string, object> field in new Dictionary<string, object>
            {
                { "Source", "local.zip" },
                { "OriginalRelative", asked },
                { "Relative", stored },
                { "SourceSha256", hash },
                { "Sha256", hash },
                { "PdfSha256", Sha256(TaggedPdf("inside")) },
                { "HasConflictName", stored.Contains("_CONFLICT_") },
            }
        )
            evidence.GetField(field.Key, any).SetValue(file, field.Value);
        var staged = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(evidence));
        staged.Add(file);
        Func<string, Dictionary<string, object>, object> user = (id, record) =>
            new Dictionary<string, object>
            {
                { "id", id },
                { "organization", "GOV" },
                { "artifacts", record == null ? new object[0] : new object[] { record } },
            };
        object[] users = { user("user-1", own), user("user-2", other) };
        if (otherFirst)
            Array.Reverse(users);
        typeof(PortableStorage)
            .GetMethod("ReconcilePublicationReferences", any)
            .Invoke(
                storage,
                new[]
                {
                    StepSystem,
                    shared,
                    new Dictionary<string, object> { { "users", users } },
                    new Dictionary<string, Dictionary<string, object>>(),
                    staged,
                    Activator.CreateInstance(nested("ShareMovePlan"), true),
                    new Dictionary<string, string>(),
                    Activator.CreateInstance(nested("PublicationHashCache"), true),
                    Activator.CreateInstance(nested("ChangedEvidenceSkips"), true),
                }
            );
    }
}
