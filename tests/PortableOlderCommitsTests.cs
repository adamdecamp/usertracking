using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

// Commits that stopped, or whose request is older than a file move, and what they left behind (the launcher files are
// named at each case). The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunOlderCommits(string parent)
    {
        foreach (string state in new[] { "", "committed", "reopened", "removed", "rehashed", "same PDF" })
            RunUnarchiveAnotherZip(parent, state);
        RunCsvBackupRows();
        RunCsvBackupOfRenamedFile(parent);
        RunRootZipAfterStop(parent);
        RunRootZipsOfOnePdf(parent, "publication-prepared", true, false);
        RunRootZipsOfOnePdf(parent, "publication-prepared", false, false);
        RunRootZipsOfOnePdf(parent, "publication-evidence-copy", false, false);
        RunRootZipsOfOnePdf(parent, "publication-prepared", true, true);
        RunRootZipsOfOnePdf(parent, "publication-evidence-copy", true, true);
        RunRootZipOfNoRecord(parent);
        RunRootZipsOfOnePdfAndRecord(parent, 0);
        RunRootZipsOfOnePdfAndRecord(parent, 1);
        RunConflictNames();
        RunReviewedRecordWithoutHash(parent, true);
        RunReviewedRecordWithoutHash(parent, false);
        RunRenamedAfterCompletionFailure(parent, "", false);
        RunRenamedAfterCompletionFailure(parent, "", true);
        RunRenamedAfterCompletionFailure(parent, "DoD Cyber Cert", true);
        foreach (string action in new[] { "archive", "rename" })
        foreach (string state in new[] { "", "container", "conflict", "renamed" })
            RunMoveWhileLocalFileWaits(parent, action, state);
        foreach (string state in new[] { "", "container", "conflict", "locked", "no record" })
            RunReworkWhileLocalFileWaits(parent, state);
        RunMoveBesideAnotherLocalFile(parent);
    }

    // The ZIP of an unarchived PDF was replaced by another one before Commit (PortableUnarchivePlace.cs): the PDF is
    // not copied beside a ZIP it did not come from, and is listed for review with the reason. state: "" for an archive
    // that this computer has no entry for; else a Commit of this computer archived it, and its entry in the evidence map
    // gives the hashes of the ZIP that was there. The page then opened the system again, removed the record, or gave it
    // the hash of the other ZIP. "same PDF": the ZIP that is there now was made again of the same PDF, so the PDF is
    // copied beside it.
    private static void RunUnarchiveAnotherZip(string parent, string state)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-zip" + state.Replace(" ", ""));
        using (fixture.Storage)
        {
            string zip = "Organizations/GOV/GOV Archive/2026-01-01/Sample_Old_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            bool same = state == "same PDF";
            if (state == "")
            {
                CommitDocument(fixture, "Zip");
                AddSharedFile(fixture, zip, "unarchived");
            }
            else
                zip = (string)CommitArchivedDocument(fixture, "Zip")["path"];
            UnarchiveRoute(fixture, zip);
            byte[] other = same
                ? TimestampedEvidenceZip(
                    Path.GetFileName(UnarchivedPdfPath(zip)),
                    TaggedPdf("share move commit Zip"),
                    9
                )
                : AddSharedFile(fixture, zip, "another file with the name");
            if (same)
                File.WriteAllBytes(SharePath(fixture, zip), other);
            if (state == "reopened")
                ReopenOlderCommit(fixture);
            if (state == "removed")
                fixture.Artifacts.Clear();
            if (state == "rehashed")
                fixture.Artifacts[0]["sha256"] = Sha256(other);
            Publish(fixture);
            string[] lines = UnarchiveLines(fixture, "COMMIT UNARCHIVE");
            Assert(
                File.Exists(SharePath(fixture, UnarchivedPdfPath(zip))) == same
                    && File.ReadAllBytes(SharePath(fixture, zip)).SequenceEqual(other)
                    && lines.Length == 1
                    && lines[0]
                        .StartsWith(same ? "COMMIT UNARCHIVE: " : "COMMIT UNARCHIVE REVIEW: ", StringComparison.Ordinal)
                    && (same || lines[0].Contains("another file has the name " + zip))
                    && UnarchiveReviews(fixture).Length == (same ? 0 : 1)
                    && PendingUnarchives(fixture) == 0,
                "An unarchived PDF is copied beside a ZIP of its own name only when that ZIP holds it ("
                    + state
                    + "): "
                    + LoggedMoves(fixture)
            );
        }
    }

    private static string PublicationCsvOf(
        string csv,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        params string[] isolated
    )
    {
        return (string)
            typeof(PortableStorage)
                .GetMethod("PublicationCsvFilenames", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { csv, database, renamed, new HashSet<string>(isolated) });
    }

    // Commit changes the filename and status of a row, and nothing else (PortableCsvBackup.cs): in the columns that the
    // first row names, for the user whose file it is, with the ' that the page puts before a formula.
    private static void RunCsvBackupRows()
    {
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database("robin@example.test"));
        var other =
            (Dictionary<string, object>)
                ((object[])((Dictionary<string, object>)Json.DeserializeObject(Database("sam@example.test")))["users"])[
                    0
                ];
        other["id"] = "user-2";
        other["artifacts"] = new object[]
        {
            new Dictionary<string, object> { { "kind", "SAAR" }, { "filename", "Old.pdf.zip" } },
        };
        database["users"] = new object[] { ((object[])database["users"])[0], other };
        var renamed = new Dictionary<string, string>
        {
            { "Old.pdf.zip", "New.pdf.zip" },
            { "=Old.pdf.zip", "=New.pdf.zip" },
            { "Old, \"A\".pdf.zip", "-New, \"A\".pdf.zip" },
        };
        string[] isolated = { "GOV\0robin@example.test\0Gone.pdf.zip", "GOV\0Gone.pdf.zip" };
        Func<string, string, string, string> row = (filename, status, email) =>
            PublicationCsvRow("GOV", filename, status, email);
        string sent = PublicationCsvText(
                new[]
                {
                    row("Old.pdf.zip", "Current", "robin@example.test"),
                    row("Old.pdf.zip", "Current", "sam@example.test"),
                    row("Old.pdf.zip", "Overdue", ""),
                    row("'=Old.pdf.zip", "Current", "robin@example.test"),
                    row("Old, \"A\".pdf.zip", "Current", "robin@example.test"),
                    row("Gone.pdf.zip", "Current", "robin@example.test"),
                    row("Gone.pdf.zip", "Current", "sam@example.test"),
                    row("Gone.pdf.zip", "Present (awaiting Close Out)", ""),
                }
            ),
            wanted = PublicationCsvText(
                new[]
                {
                    row("New.pdf.zip", "Current", "robin@example.test"),
                    row("Old.pdf.zip", "Current", "sam@example.test"),
                    row("New.pdf.zip", "Overdue", ""),
                    row("'=New.pdf.zip", "Current", "robin@example.test"),
                    row("'-New, \"A\".pdf.zip", "Current", "robin@example.test"),
                    row("", "Missing", "robin@example.test"),
                    row("Gone.pdf.zip", "Current", "sam@example.test"),
                    row("", "In Progress", ""),
                }
            ),
            written = PublicationCsvOf(sent, database, renamed, isolated);
        Assert(written == wanted, "Commit changes the rows of the CSV backup: " + written + " instead of " + wanted);
        // Any other CSV is kept as it was sent: with no first row, and with a column of the same name twice.
        foreach (
            string unknown in new[]
            {
                row("Old.pdf.zip", "Current", ""),
                sent.Replace("\"Email\"", "\"Filename\""),
                sent.Replace("\"Filename\"", "\"File\""),
                "",
            }
        )
            Assert(
                PublicationCsvOf(unknown, database, renamed, isolated) == unknown,
                "A CSV that has none of the page's columns is kept as it was sent: " + unknown
            );
    }

    // An archive whose name another file has gets a free one at Commit, and so does its row in the CSV backup.
    private static void RunCsvBackupOfRenamedFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-csv");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Csv");
            string source = (string)artifact["path"],
                planned = ArchivePath(fixture, artifact);
            AddSharedFile(fixture, planned, "a file nobody here recorded");
            Queue(fixture, source, planned, "archive", null);
            PointArtifact(artifact, planned);
            Publish(fixture);
            fixture.Storage.FinalizeMappedBackups();
            string csv = File.ReadAllText(
                Path.Combine(
                    fixture.Shared,
                    "System",
                    "backup",
                    "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                )
            );
            Assert(
                csv == PublicationCsv("GOV", Path.GetFileName(ArchivePath(fixture, artifact, "_1"))),
                "The CSV backup has the archive name that Commit gave: " + csv
            );
        }
    }

    // A new ZIP is recorded in the organization folder, and another file has its name in the document-type folder:
    // Commit gives it a _CONFLICT_ name, and the records have that name once the Commit stopped. After the system is
    // opened, the ZIP that still waits under its first name is that record's (CommitPlaceOfWaitingZip). uploaded:
    // another ZIP of the same PDF is on the system folder already under the _CONFLICT_ name, so the record has the hash
    // of that one.
    private static void RunRootZipAfterStop(string parent)
    {
        foreach (string stage in new[] { "publication-prepared", "publication-evidence-copy", "uploaded" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "oc-root" + stage.Length);
            using (fixture.Storage)
            {
                CommitDocument(fixture, "Aa");
                string stored = DocumentPath("Root"),
                    name = Path.GetFileName(stored),
                    root = "Organizations/GOV/" + name,
                    conflict = ConflictPath(stored, TaggedPdf("own Root"));
                byte[] taken = AddSharedFile(fixture, stored, "a file nobody here recorded"),
                    zip = TimestampedEvidenceZip(name.Replace(".pdf.zip", ".pdf"), TaggedPdf("own Root"), 7);
                if (stage == "uploaded")
                    AddSharedFile(fixture, conflict, "own Root");
                File.WriteAllBytes(
                    Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV", name),
                    zip
                );
                Dictionary<string, object> artifact = ReferenceRecord(root, Sha256(zip));
                fixture.Artifacts.Add(artifact);
                PortableStorage.FailAfterStageForTests = stage == "uploaded" ? "publication-prepared" : stage;
                string stopped = CommitFailure(fixture);
                Assert(stopped != null, "The Commit of a ZIP in the organization folder stops at " + stage + ".");
                ReopenOlderCommit(fixture);
                string[] paths = fixture.Artifacts.Select(item => (string)item["path"]).ToArray(),
                    published = null;
                string failure = RefusalMessage(() => Publish(fixture));
                if (failure == null)
                    published = ReadOnlyPaths(fixture);
                Assert(
                    failure == null
                        && published.SequenceEqual(new[] { DocumentPath("Aa"), conflict })
                        && File.ReadAllBytes(SharePath(fixture, stored)).SequenceEqual(taken)
                        && EvidencePdfOf(SharePath(fixture, conflict)) == Sha256(TaggedPdf("own Root"))
                        && !MoveLedgerMap(fixture.Storage, fixture.SystemId)
                            .Values.Any(entry => Equals(entry["pending"], true)),
                    "A Commit that stopped with a ZIP of the organization folder is finished once the system is opened ("
                        + stage
                        + "): "
                        + failure
                        + " | opened with "
                        + String.Join(", ", paths)
                        + " | published "
                        + String.Join(", ", published ?? new string[0])
                );
            }
        }
    }

    // The page takes its records from the system it opens again.
    private static void ReopenOlderCommit(MoveFixture fixture)
    {
        Dictionary<string, object> page = Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1")),
            reopened = Decode(Json.Serialize(page["manifest"]));
        var records = (object[])((Dictionary<string, object>)((object[])reopened["users"])[0])["artifacts"];
        fixture.Artifacts.Clear();
        fixture.Artifacts.AddRange(records.Cast<Dictionary<string, object>>());
    }

    // A ZIP in the organization folder of the local copy, recorded as a Document of the kind.
    private static byte[] AddRootZip(MoveFixture fixture, string name, string tag, int day, string kind)
    {
        byte[] zip = TimestampedEvidenceZip(name.Replace(".pdf.zip", ".pdf"), TaggedPdf(tag), day);
        File.WriteAllBytes(
            Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV", name),
            zip
        );
        Dictionary<string, object> artifact = ReferenceRecord("Organizations/GOV/" + name, Sha256(zip));
        artifact["kind"] = kind;
        fixture.Artifacts.Add(artifact);
        return zip;
    }

    // As RunRootZipAfterStop, with two Documents that hold the same PDF: each ZIP goes to the _CONFLICT_ name made of
    // its own name (IsConflictNameOf). committed: the first is on the system folder before the second is added, else
    // the Commit that stops has both. sameName: they have the same name too, and are of different kinds.
    private static void RunRootZipsOfOnePdf(string parent, string stage, bool committed, bool sameName)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "oc-2" + (committed ? "c" : "n") + (sameName ? "s" : "d") + stage.Length
        );
        using (fixture.Storage)
        {
            string first = DocumentPath("One"),
                second = sameName
                    ? "Organizations/GOV/GOV DTA Training/" + Path.GetFileName(first)
                    : DocumentPath("Two"),
                name = Path.GetFileName(second);
            byte[] pdf = TaggedPdf("own Twin"),
                takenFirst = AddSharedFile(fixture, first, "a file nobody here recorded"),
                takenSecond = AddSharedFile(fixture, second, "another file nobody here recorded");
            byte[] one = AddRootZip(fixture, Path.GetFileName(first), "own Twin", 7, "DoD Cyber Cert");
            if (committed)
            {
                Publish(fixture);
                ReopenOlderCommit(fixture);
            }
            // With the same name, the same ZIP too: then only the system folder tells the two records apart.
            byte[] two = AddRootZip(
                fixture,
                name,
                "own Twin",
                sameName ? 7 : 8,
                sameName ? "DTA Training" : "DoD Cyber Cert"
            );
            PortableStorage.FailAfterStageForTests = stage;
            string stopped = CommitFailure(fixture);
            Assert(stopped != null, "The Commit of two ZIPs of one PDF stops at " + stage + ".");
            ReopenOlderCommit(fixture);
            string[] opened = fixture.Artifacts.Select(item => (string)item["path"]).ToArray(),
                places =  { ConflictPath(first, pdf), ConflictPath(second, pdf) };
            string failure = RefusalMessage(() => Publish(fixture));
            Assert(
                failure == null
                    && ReadOnlyPaths(fixture).SequenceEqual(places)
                    && File.ReadAllBytes(SharePath(fixture, places[0])).SequenceEqual(one)
                    && File.ReadAllBytes(SharePath(fixture, places[1])).SequenceEqual(two)
                    && File.ReadAllBytes(SharePath(fixture, first)).SequenceEqual(takenFirst)
                    && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(takenSecond)
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId)
                        .Values.Any(entry => Equals(entry["pending"], true)),
                "A Commit that stopped with ZIPs of one PDF in the organization folder is finished ("
                    + fixture.SystemId
                    + "): "
                    + failure
                    + " | opened with "
                    + String.Join(", ", opened)
                    + " | published "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // A Commit stopped with a ZIP of the organization folder, and its record was removed since. The ZIP is not stored
    // under the _CONFLICT_ name of another Document, whether it has that Document's first name or not: the Commit is
    // refused.
    private static void RunRootZipOfNoRecord(string parent)
    {
        foreach (string tag in new[] { "One", "Two" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "oc-none" + tag[0]);
            using (fixture.Storage)
            {
                string stored = DocumentPath("One"),
                    conflict = ConflictPath(stored, TaggedPdf("own One"));
                AddSharedFile(fixture, stored, "a file nobody here recorded");
                byte[] one = AddRootZip(fixture, Path.GetFileName(stored), "own One", 7, "DoD Cyber Cert");
                Publish(fixture);
                ReopenOlderCommit(fixture);
                string records = Json.Serialize(fixture.Artifacts),
                    name = Path.GetFileName(DocumentPath(tag));
                byte[] waiting = AddRootZip(fixture, name, "own waiting", 8, "DoD Cyber Cert");
                PortableStorage.FailAfterStageForTests = "publication-prepared";
                string stopped = CommitFailure(fixture);
                Assert(stopped != null, "The Commit of the second ZIP stops.");
                ReopenOlderCommit(fixture);
                fixture.Artifacts.RemoveAt(1);
                string failure = CommitFailure(fixture);
                Assert(
                    failure != null
                        && failure.Contains("is not associated with a Document in the user records")
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { conflict })
                        && Json.Serialize(fixture.Artifacts) == records
                        && File.ReadAllBytes(SharePath(fixture, conflict)).SequenceEqual(one)
                        && Directory.GetFiles(Path.GetDirectoryName(SharePath(fixture, conflict))).Length == 2
                        && File.ReadAllBytes(
                                Path.Combine(
                                    fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                                    "Organizations",
                                    "GOV",
                                    name
                                )
                            )
                            .SequenceEqual(waiting),
                    "A ZIP that no record names does not take the place of another Document ("
                        + tag
                        + "): "
                        + failure
                        + " | "
                        + Json.Serialize(fixture.Artifacts)
                );
            }
        }
    }

    // As RunRootZipOfNoRecord, with two new ZIPs of one PDF that both wait: the record that is left is the other ZIP's,
    // whose file is not on the system folder yet, so the ZIP with no record does not get its place. The Commit is
    // refused with that reason before it copies a file, and is finished once the page has the record again. removed:
    // the record that is missing.
    private static void RunRootZipsOfOnePdfAndRecord(string parent, int removed)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-left" + removed);
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string[] stored =  { DocumentPath("One"), DocumentPath("Two") },
                places = stored.Select(path => ConflictPath(path, TaggedPdf("own Twin"))).ToArray();
            foreach (string path in stored)
                AddSharedFile(fixture, path, "a file nobody here recorded");
            byte[][] zips = stored
                .Select(
                    (path, index) =>
                        AddRootZip(fixture, Path.GetFileName(path), "own Twin", 7 + index, "DoD Cyber Cert")
                )
                .ToArray();
            PortableStorage.FailAfterStageForTests = "publication-prepared";
            string stopped = CommitFailure(fixture);
            Assert(stopped != null, "The Commit of two ZIPs of one PDF stops.");
            ReopenOlderCommit(fixture);
            Dictionary<string, object> artifact = fixture.Artifacts[1 + removed];
            fixture.Artifacts.RemoveAt(1 + removed);
            string failure = CommitFailure(fixture);
            Assert(
                failure != null
                    && failure.Contains(
                        Path.GetFileName(stored[removed]) + " is not associated with a Document in the user records"
                    )
                    && !places.Any(path => File.Exists(SharePath(fixture, path)))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { DocumentPath("Aa") }),
                "A ZIP that no record names does not get the place of another ZIP that waits ("
                    + removed
                    + "): "
                    + failure
            );
            fixture.Artifacts.Insert(1 + removed, artifact);
            failure = RefusalMessage(() => Publish(fixture));
            Assert(
                failure == null
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { DocumentPath("Aa") }.Concat(places))
                    && places
                        .Select((path, index) => File.ReadAllBytes(SharePath(fixture, path)).SequenceEqual(zips[index]))
                        .All(same => same),
                "The Commit is finished once the page has the record again (" + removed + "): " + failure
            );
        }
    }

    // A _CONFLICT_ name is known by the name it was made of, also when it was shortened to fit its folder.
    private static void RunConflictNames()
    {
        Func<string, object[], object> call = (method, values) =>
            typeof(PortableStorage)
                .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, values);
        string stem = "Sample_" + new string('a', 60) + "_One_(GOV)_DoD_Cyber_Cert_02JAN2026",
            name = stem + ".pdf.zip",
            other = name.Replace("_One_", "_Two_");
        foreach (string suffix in new[] { "_CONFLICT_8D927246", "_CONFLICT_" + new string('A', 64) + "_2" })
        foreach (int length in new[] { 0, 110, 120 })
        {
            string candidate = stem + suffix + ".pdf.zip";
            if (length > 0)
                candidate = (string)call("ShortenFilename", new object[] { candidate, ".pdf.zip", length });
            Assert(
                Equals(call("IsConflictNameOf", new object[] { candidate, name }), true)
                    && Equals(call("IsConflictNameOf", new object[] { candidate, other }), false),
                candidate + " is known as the name made of " + name + " only."
            );
        }
    }

    private static string EvidencePdfOf(string path)
    {
        return SweepPdfHash(File.ReadAllBytes(path), path);
    }

    // Commit stored a new ZIP and failed to move the local file to Complete, so the local copy still lists it, and it
    // is renamed there. The next Commit keeps the record (HoldsRecordedFile), or takes the renamed file for its
    // Document (IsCommittedAsAnotherZip). kind: the document type it was organized as, or "" for a file that stayed in
    // the organization folder. container: another ZIP of the same PDF was on the system folder, so the record has the
    // hash of that one, and the page points the record at the new name.
    private static void RunRenamedAfterCompletionFailure(string parent, string kind, bool container)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-done" + kind.Length + (container ? "c" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string stored = DocumentPath("Done"),
                name = Path.GetFileName(stored),
                local = "Organizations/GOV/" + name,
                later = DocumentPath("Later");
            byte[] zip = TimestampedEvidenceZip(name.Replace(".pdf.zip", ".pdf"), TaggedPdf("own Done"), 7),
                published = container ? AddSharedFile(fixture, stored, "own Done") : zip;
            File.WriteAllBytes(
                Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV", name),
                zip
            );
            if (kind != "")
                fixture.Storage.OrganizeEvidence(fixture.SystemId, local, kind);
            fixture.Artifacts.Add(ReferenceRecord(kind == "" ? local : stored, Sha256(zip)));
            PortableStorage.FailAfterStageForTests = "commit-completion-map-written";
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                ((object[])result["completionErrors"]).Any(item => Convert.ToString(item).StartsWith(name))
                    && File.ReadAllBytes(SharePath(fixture, stored)).SequenceEqual(published),
                "The Commit stores the ZIP and fails its local completion."
            );
            var records = (object[])
                ((Dictionary<string, object>)((object[])((Dictionary<string, object>)result["manifest"])["users"])[0])[
                    "artifacts"
                ];
            fixture.Artifacts.Clear();
            fixture.Artifacts.AddRange(records.Cast<Dictionary<string, object>>());
            string renamed = (string)
                Decode(fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, local, Path.GetFileName(later)))[
                    "renamed"
                ];
            if (container)
                PointArtifact(fixture.Artifacts[1], renamed);
            string failure = RefusalMessage(() => result = Publish(fixture)),
                expected = container ? later : stored;
            Assert(
                failure == null
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { DocumentPath("Aa"), expected })
                    && File.ReadAllBytes(SharePath(fixture, expected)).SequenceEqual(zip)
                    && !((object[])result["completionErrors"]).Any(item =>
                        Convert.ToString(item).Contains("no longer matches the recorded version")
                    ),
                "The record of a stored ZIP is kept when its local file is renamed ("
                    + kind
                    + (container ? ", another ZIP" : "")
                    + "): "
                    + failure
                    + " "
                    + String.Join(", ", ReadOnlyPaths(fixture))
                    + " | "
                    + Json.Serialize(result["completionErrors"])
            );
        }
    }

    // Commit stored a ZIP of the organization folder and failed to move the local file to Complete, so that file still
    // waits. A move of the stored file is refused until a Commit finished the local one (RefuseMoveOfWaitingLocalZip):
    // else no Commit finds the place of the local file, and each one is refused. state: "container" when another ZIP of
    // the same PDF was on the system folder, "conflict" when another file had the name, "renamed" when the local file
    // got another name since: the move is then not refused, and the record stays (HoldsFileOfRecord).
    private static void RunMoveWhileLocalFileWaits(string parent, string action, string state)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-wait" + action[0] + state);
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string name = Path.GetFileName(DocumentPath("Wait")),
                stored = state == "conflict"
                    ? ConflictPath(DocumentPath("Wait"), TaggedPdf("own Wait"))
                    : DocumentPath("Wait");
            if (state == "container" || state == "conflict")
                AddSharedFile(
                    fixture,
                    DocumentPath("Wait"),
                    state == "container" ? "own Wait" : "a file nobody here recorded"
                );
            AddRootZip(fixture, name, "own Wait", 7, "DoD Cyber Cert");
            PortableStorage.FailAfterStageForTests = "commit-completion-map-written";
            Dictionary<string, object> result = Publish(fixture);
            byte[] published = File.ReadAllBytes(SharePath(fixture, stored));
            ReopenOlderCommit(fixture);
            if (state == "renamed")
                fixture.Storage.NormalizeEvidenceFilename(
                    fixture.SystemId,
                    "Organizations/GOV/" + name,
                    Path.GetFileName(DocumentPath("Later"))
                );
            string target = action == "archive" ? ArchivePath(fixture, fixture.Artifacts[1]) : DocumentPath("Moved"),
                hash = HashOf(fixture.Artifacts[1]);
            Func<string> queue = () => RefusalMessage(() => Queue(fixture, stored, target, action, hash));
            string refusal = queue(),
                finished = refusal == null ? null : RefusalMessage(() => Publish(fixture)),
                again = refusal == null ? null : queue();
            PointArtifact(fixture.Artifacts[1], target);
            string moved = RefusalMessage(() => Publish(fixture));
            string[] paths = ReadOnlyPaths(fixture);
            Assert(
                ((object[])result["completionErrors"]).Any(item => Convert.ToString(item).StartsWith(name))
                    && refusal == (state == "renamed" ? null : WaitingLocalZipRefusal)
                    && finished == null
                    && again == null
                    && moved == null
                    && paths.SequenceEqual(new[] { DocumentPath("Aa"), target })
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(published)
                    && !File.Exists(SharePath(fixture, stored))
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId)
                        .Values.Any(entry => Equals(entry["pending"], true)),
                "A stored file whose local file still waits moves after the next Commit ("
                    + fixture.SystemId
                    + "): "
                    + String.Join(" | ", new[] { refusal, finished, again, moved }.Concat(paths))
            );
        }
    }

    // As RunMoveWhileLocalFileWaits, for Rework of the stored ZIP, which queues no move: the page drops the record, by
    // which the next Commit finds the waiting ZIP's place. Refused before anything is extracted, and done after a Commit.
    // locked: another program has the local ZIP open, so it cannot be compared. no record: the record is gone already, so
    // Commit is refused and there is nothing left to keep: Rework is not refused.
    private static void RunReworkWhileLocalFileWaits(string parent, string state)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-rw" + state.Length);
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string name = Path.GetFileName(DocumentPath("Wait")),
                stored = state == "conflict"
                    ? ConflictPath(DocumentPath("Wait"), TaggedPdf("own Wait"))
                    : DocumentPath("Wait"),
                folder = Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV");
            if (state == "container" || state == "conflict")
                AddSharedFile(
                    fixture,
                    DocumentPath("Wait"),
                    state == "container" ? "own Wait" : "a file nobody here recorded"
                );
            AddRootZip(fixture, name, "own Wait", 7, "DoD Cyber Cert");
            PortableStorage.FailAfterStageForTests = "commit-completion-map-written";
            Publish(fixture);
            ReopenOlderCommit(fixture);
            Func<string> rework = () =>
                RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, stored));
            string refusal;
            if (state == "no record")
            {
                fixture.Artifacts.RemoveAt(1);
                string blocked = CommitFailure(fixture);
                refusal = rework();
                Assert(
                    blocked != null
                        && blocked.Contains("is not associated with a Document in the user records")
                        && refusal == null
                        && Directory.GetFiles(folder, "REWORK_*").Length == 1,
                    "A stored ZIP that no record names is reworked: " + blocked + " | " + refusal
                );
                return;
            }
            FileStream open =
                state == "locked"
                    ? File.Open(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.None)
                    : null;
            using (open)
                refusal = rework();
            int extracted = Directory.GetFiles(folder, "REWORK_*").Length;
            string finished = RefusalMessage(() => Publish(fixture)),
                again = rework();
            fixture.Artifacts.RemoveAt(1);
            string dropped = RefusalMessage(() => Publish(fixture));
            Assert(
                refusal == WaitingLocalZipRefusal
                    && extracted == 0
                    && finished == null
                    && again == null
                    && dropped == null
                    && Directory.GetFiles(folder, "REWORK_*").Length == 1
                    && File.Exists(SharePath(fixture, stored)),
                "A stored ZIP whose local file still waits is reworked after the next Commit ("
                    + fixture.SystemId
                    + "): "
                    + String.Join(" | ", new[] { refusal, finished, again, dropped })
            );
        }
    }

    private const string WaitingLocalZipRefusal =
        "InvalidDataException: A local copy of this file still waits for Commit. Commit first, then change it again.";

    // A new file with the name of a stored one waits in the organization folder, with a record of its own: the stored
    // one can still be archived, and Commit stores both.
    private static void RunMoveBesideAnotherLocalFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-beside");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Beside");
            string stored = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            byte[] first = File.ReadAllBytes(SharePath(fixture, stored)),
                second = AddRootZip(fixture, Path.GetFileName(stored), "own Beside", 7, "DoD Cyber Cert");
            Queue(fixture, stored, archived, "archive", null);
            PointArtifact(artifact, archived);
            Publish(fixture);
            string[] paths = ReadOnlyPaths(fixture);
            Assert(
                paths.Length == 2
                    && paths[0] == archived
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(first)
                    && File.ReadAllBytes(SharePath(fixture, paths[1])).SequenceEqual(second),
                "A stored file is archived while a new file of its name waits: " + String.Join(" | ", paths)
            );
        }
    }

    // A rename is left for review because another file has the new name on the system folder, and the Commit stops with
    // the review in the local copy. The page's record has the new name and lost its hash. own: the same request is sent
    // again, and puts the record back to the file's old name, as the first Commit did (RecordsOfUsersAt). Else the page
    // dropped that record since and recorded the other file for another user, with no hash: this record stays with its
    // file.
    private static void RunReviewedRecordWithoutHash(string parent, bool own)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "oc-review" + (own ? "" : "-other"), false);
        using (fixture.Storage)
        {
            ReferenceCase item = NewReferenceCase("bare", "");
            fixture.Cases.Add(item);
            item.Own = StoreReferencePdf(fixture, item, "own");
            PublishReferences(fixture);
            item.Own = new Dictionary<string, object>(WrittenReference(fixture, "user-1", item.Tag));
            string source = (string)item.Own["path"],
                target = source.Replace("Sample_", "Renamed_Sample_");
            Queue(fixture.Move, source, target, "rename", null);
            byte[] other = AddSharedFile(fixture.Move, target, "the other file");
            PointArtifact(item.Own, target);
            item.Own.Remove("sha256");
            PortableStorage.FailAfterStageForTests = "publication-prepared";
            string stopped = RefusalMessage(() => PublishReferences(fixture));
            Assert(
                stopped != null && ReviewItems(fixture.Move).Length == 1,
                "The Commit stops with the rename left for review: " + stopped
            );
            if (own)
                fixture.Move.Revision--;
            else
            {
                item.Own = null;
                item.Other = ReferenceRecord(target, null);
            }
            PublishReferences(fixture);
            Dictionary<string, object> written = WrittenReference(fixture, own ? "user-1" : "user-2", item.Tag);
            Assert(
                (string)written["path"] == (own ? source : target)
                    && File.ReadAllBytes(SharePath(fixture.Move, target)).SequenceEqual(other)
                    && (!own || HashOf(written) == Sha256(File.ReadAllBytes(SharePath(fixture.Move, source)))),
                "A record with no hash is published at the name of its own file ("
                    + (own ? "sent again" : "of the other file")
                    + "): "
                    + Json.Serialize(written)
            );
        }
    }
}
