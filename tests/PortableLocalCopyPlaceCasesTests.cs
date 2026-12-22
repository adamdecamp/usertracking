using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

// The harder cases of where the local copy is (PortableLocalCopyPlace.cs): both places in use, an older release started
// after the move, and names that were shortened to fit the older place. The helpers are in
// PortableLocalCopyPlaceTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    // Main only waits for its input to close when it is started with this.
    private const string OnlyWaitArgument = "only-wait";

    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(destination + directory.Substring(source.Length));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, destination + file.Substring(source.Length));
    }

    private static void LocalCopySample(string root, string relative, byte[] bytes)
    {
        string path = Path.Combine(root, relative.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
    }

    // The status record of an edit in the records that was saved and not committed.
    private static void LocalCopyMarkDirty(PortableStorage storage, string root)
    {
        string path = Path.Combine(root, "System", "workspace-state.json");
        var state = (Dictionary<string, object>)Json.DeserializeObject(ProtectedText(File.ReadAllText(path)));
        Assert(Equals(state["dirty"], false), "The committed copy has no edits.");
        state["dirty"] = true;
        InvokePrivate(storage, "WriteProtectedLocalJson", path, "workspace-state", Json.Serialize(state));
    }

    // Both places exist, in each combination: the one with more to lose is used, the short one when they are equal.
    // Neither is changed or moved, and every mappings answer of the run names the one not shown when it may hold changes
    // or files.
    private static void RunLocalCopyBothPlaces(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-both", out storage);
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            samples = Path.Combine(folder, "s"),
            receipts = Path.Combine(samples, "receipts", "System", "Operation Receipts");
        Func<string, string> sample = use => Path.Combine(samples, use);
        // How much there is to lose in each sample.
        var uses = new[]
        {
            Tuple.Create("empty", 0),
            Tuple.Create("receipts", 0),
            Tuple.Create("committed", 1),
            Tuple.Create("set aside", 2),
            Tuple.Create("can wait", 3),
            Tuple.Create("no state", 4),
            Tuple.Create("waiting", 4),
            Tuple.Create("job", 5),
        };
        // Each of these is the committed copy with one thing more, and is tried with the set-aside copy and the one with
        // a file that can wait, which tells a rank of 1, 2, 3 and 4 apart in either place.
        var single = new List<Tuple<string, int>>();
        byte[] endedJob;
        using (storage)
        {
            CopyFolder(older, sample("waiting"));
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CopyFolder(older, sample("job"));
            job.Phase = "failed";
            storage.SaveCommitJob(job);
            endedJob = File.ReadAllBytes(Path.Combine(older, PortableStorage.CommitJobFilename));
            storage.DeleteCommitJob(fixture.SystemId);
            storage.ReleaseLease(fixture.SystemId, job.JobId);
            Assert(storage.AcquireLease(fixture.SystemId, CommitJobPageSession), "The page takes Full Access again.");
            storage.PublishWorkspace(fixture.SystemId, fixture.Request);
        }
        // Opening the local copy's folder in the fixture left the note that it may have been changed by hand.
        File.Delete(Path.Combine(older, "System", "workspace-review-required.flag"));
        CopyFolder(older, sample("committed"));
        // Writes protected files only; it is asked for no local copy.
        var writer = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache);
        CopyFolder(older, sample("no state"));
        CopyFolder(older, sample("set aside"));
        LocalCopySample(sample("set aside"), "Organizations/GOV/GOV Rework/old.pdf", TaggedPdf("old"));
        CopyFolder(older, sample("can wait"));
        LocalCopySample(
            sample("can wait"),
            "Organizations/GOV/GOV User Agreement/unlisted.pdf",
            TaggedPdf("unlisted")
        );
        Action<string, int, Action<string>> one = (use, rank, change) =>
        {
            CopyFolder(older, sample(use));
            change(sample(use));
            single.Add(Tuple.Create(use, rank));
        };
        Action<string, int, string> file = (use, rank, path) =>
            one(use, rank, root => LocalCopySample(root, path, TaggedPdf(use)));
        one("ended job", 1, root => LocalCopySample(root, PortableStorage.CommitJobFilename, endedJob));
        file("Windows file", 1, "Organizations/GOV/Thumbs.db");
        file("old Rework folder", 2, "Organizations/GOV/GOV Rework/old.pdf");
        file("in an Archive folder", 2, "Organizations/GOV/GOV Archive/GOV SAAR/old.pdf");
        file("unlisted Document", 3, "Organizations/GOV/GOV SAAR/unlisted.pdf");
        file("unlisted REWORK Document", 3, "Organizations/GOV/GOV SAAR/REWORK_unlisted.pdf");
        file("in a folder of its own", 3, "Organizations/GOV/Old Files/unlisted.zip");
        file("not a PDF", 2, "Organizations/GOV/note.txt");
        file("handled SAAR", 2, "System/New SAARs Handled/GOV/0123abcd_saar.pdf");
        one(
            "Commit counter of handled SAARs",
            1,
            root =>
            {
                // Handling a SAAR makes the folder, and each later Commit counts itself in it.
                Directory.CreateDirectory(Path.Combine(root, "System", "New SAARs Handled", "GOV"));
                InvokePrivate(null, "MarkNewSaarsCommitted", root);
                Assert(
                    File.Exists(Path.Combine(root, "System", "New SAARs Handled", ".last-commit")),
                    "The Commit was counted."
                );
            }
        );
        file("note without its SAAR", 1, "System/New SAARs Handled/GOV/0123abcd_saar.pdf.note.json");
        file("SAAR quarantine", 2, "System/SAAR In Progress Quarantine/request-1/01-20260925T000000000.pdf");
        file("review PDF without its record", 2, "System/Commit Files/Unarchive Review/GOV/left.pdf");
        file("rejected report", 2, "System/Reports/Rejected/report.pdf");
        file("error report kept here", 2, "System/Error Reports/Fallback/error-report-2026-09-25.txt");
        one(
            "held SAAR copy",
            2,
            root =>
            {
                LocalCopySample(root, "System/SAAR In Progress/request-1/01.pdf", TaggedPdf("held"));
                LocalCopySample(root, "System/SAAR In Progress/request-1/01.pdf.held", new byte[0]);
            }
        );
        one(
            "published SAAR copy",
            1,
            root =>
            {
                LocalCopySample(root, "System/SAAR In Progress/request-1/01.pdf", TaggedPdf("published"));
                LocalCopySample(root, "System/SAAR In Progress/request-1/01.pdf.published", new byte[0]);
                LocalCopySample(root, "System/SAAR In Progress/request-1/01.pdf.held", new byte[0]);
            }
        );
        file("REWORK file", 3, "Organizations/GOV/REWORK_loose.pdf");
        file("REWORK ZIP in an Incoming folder", 3, "Organizations/GOV/GOV Incoming/REWORK_loose.pdf.zip");
        file("PDF outside Organizations", 3, "dropped.pdf");
        file("PDF in a folder outside Organizations", 3, "GOV Returned/returned.pdf");
        file("other file outside Organizations", 1, "GOV Returned/note.txt");
        file("PDF in a folder of the app", 1, "Template/form.pdf");
        file("PDF in a Complete folder outside Organizations", 1, "Old Complete/old.pdf");
        one(
            "PDF without an Organizations folder",
            3,
            root =>
            {
                Directory.Delete(Path.Combine(root, "Organizations"), true);
                LocalCopySample(root, "dropped.pdf", TaggedPdf("dropped"));
            }
        );
        // A ZIP that was marked REWORK stays beside the PDF taken out of it; any other ZIP is work.
        byte[] kept = EvidenceZip("kept.pdf", TaggedPdf("kept"));
        const string marked = "Organizations/GOV/REWORK_kept.pdf";
        foreach (
            Tuple<string, int, string, byte[], string, string> zip in new[]
            {
                Tuple.Create("ZIP marked REWORK", 3, "Organizations/GOV/any name.zip", kept, marked, "kept"),
                Tuple.Create("ZIP with another PDF", 4, "Organizations/GOV/kept.pdf.zip", kept, marked, "corrected"),
                Tuple.Create(
                    "ZIP marked REWORK elsewhere",
                    4,
                    "Organizations/GOV/kept.pdf.zip",
                    kept,
                    "Organizations/OTHER/REWORK_kept.pdf",
                    "kept"
                ),
                Tuple.Create(
                    "ZIP beside its loose PDF",
                    4,
                    "Organizations/GOV/a.zip",
                    kept,
                    "Organizations/GOV/b.pdf",
                    "kept"
                ),
                Tuple.Create("New SAAR as a ZIP", 4, "Organizations/GOV/GOV New SAARs/kept.zip", kept, marked, "kept"),
                Tuple.Create("damaged ZIP", 4, "Organizations/GOV/kept.zip", new byte[] { 1, 2, 3 }, marked, "kept"),
            }
        )
            one(
                zip.Item1,
                zip.Item2,
                root =>
                {
                    LocalCopySample(root, zip.Item3, zip.Item4);
                    LocalCopySample(root, zip.Item5, TaggedPdf(zip.Item6));
                }
            );
        one(
            "two ZIPs, one marked REWORK",
            4,
            root =>
            {
                LocalCopySample(root, "Organizations/GOV/kept.zip", kept);
                LocalCopySample(root, "Organizations/GOV/new.zip", EvidenceZip("new.pdf", TaggedPdf("new")));
                LocalCopySample(root, marked, TaggedPdf("kept"));
            }
        );
        one(
            "ZIP marked REWORK before the map",
            4,
            root =>
            {
                File.Delete(Path.Combine(root, "System", "workspace-evidence-map.v2"));
                LocalCopySample(root, "Organizations/GOV/kept.zip", kept);
                LocalCopySample(root, marked, TaggedPdf("kept"));
            }
        );
        file("loose PDF", 4, "Organizations/GOV/loose.pdf");
        file("Incoming", 4, "Organizations/GOV/GOV Incoming/returned.pdf");
        file("New SAAR", 4, "Organizations/GOV/GOV New SAARs/returned.pdf");
        file("New SAAR marked REWORK", 4, "Organizations/GOV/GOV New SAARs/REWORK_returned.pdf");
        file("waiting SAAR copy", 4, "System/SAAR In Progress/request-1/01.pdf");
        file("queued report", 4, "System/Reports/report.pdf");
        file("unarchived PDF in review", 4, "System/Commit Files/Unarchive Review/GOV/left.pdf.unarchive");
        file("changed by hand", 4, "System/workspace-review-required.flag");
        file("changed recorded Document", 4, "System/workspace-changed-evidence.v1");
        file("stopped Commit", 4, "System/workspace-publication.json");
        file("stopped file operation", 4, "System/Storage Transactions/pending.flag");
        file("file operation journal", 4, "System/Storage Transactions/transaction-1.json");
        file("unreadable job", 4, PortableStorage.CommitJobFilename);
        one(
            "file move audit lines",
            4,
            root => File.WriteAllText((string)InvokePrivate(null, "ShareMoveAuditPath", root), "synthetic")
        );
        one("edited records", 4, root => LocalCopyMarkDirty(writer, root));
        one(
            "before the map",
            4,
            root =>
            {
                File.Delete(Path.Combine(root, "System", "workspace-evidence-map.v2"));
                LocalCopySample(root, "Organizations/GOV/GOV SAAR/unlisted.pdf", TaggedPdf("before the map"));
            }
        );
        one(
            "REWORK file before the map",
            4,
            root =>
            {
                File.Delete(Path.Combine(root, "System", "workspace-evidence-map.v2"));
                LocalCopySample(root, "Organizations/GOV/REWORK_loose.pdf", TaggedPdf("before the map"));
            }
        );
        // Nothing but the local evidence map says that something waits.
        string mapFile = Path.Combine(older, "System", "workspace-evidence.json"),
            committedMap = File.ReadAllText(mapFile);
        foreach (
            Tuple<string, int, string, object> entry in new[]
            {
                Tuple.Create("map - a Document", 4, "pending", (object)true),
                Tuple.Create("map - a file move", 4, "shareSource", (object)(PathLengthSaar + "before.pdf.zip")),
                Tuple.Create(
                    "map - a move to review",
                    4,
                    "shareMoveReview",
                    (object)new Dictionary<string, object> { { "action", "archive" } }
                ),
                Tuple.Create("map - an old copy", 2, "retireSource", (object)(PathLengthSaar + "before.pdf.zip")),
            }
        )
        {
            Dictionary<string, object> map = (Dictionary<string, object>)
                Json.DeserializeObject(ProtectedText(committedMap));
            ((Dictionary<string, object>)((object[])map["items"])[0])[entry.Item3] = entry.Item4;
            one(
                entry.Item1,
                entry.Item2,
                root =>
                    InvokePrivate(
                        writer,
                        "WriteProtectedLocalJson",
                        root + mapFile.Substring(older.Length),
                        "workspace-evidence",
                        Json.Serialize(map)
                    )
            );
        }
        writer.Dispose();
        File.Delete(Path.Combine(sample("no state"), "System", "workspace-state.json"));
        Directory.CreateDirectory(sample("empty"));
        Directory.CreateDirectory(receipts);
        File.WriteAllText(Path.Combine(receipts, "sample.json.dpapi"), "{}");
        Tuple<string, int>[] between = uses.Where(use => use.Item2 == 2 || use.Item2 == 3).ToArray();
        foreach (
            Tuple<Tuple<string, int>, Tuple<string, int>> pair in uses.SelectMany(first =>
                    uses.Select(second => Tuple.Create(first, second))
                )
                .Concat(single.SelectMany(use => between.Select(second => Tuple.Create(use, second))))
                .Concat(single.SelectMany(use => between.Select(first => Tuple.Create(first, use))))
        )
        {
            Tuple<string, int> shortUse = pair.Item1,
                olderUse = pair.Item2;
            Directory.Delete(older, true);
            if (Directory.Exists(place))
                Directory.Delete(place, true);
            CopyFolder(sample(shortUse.Item1), place);
            CopyFolder(sample(olderUse.Item1), older);
            string what = shortUse.Item1 + " at the short place, " + olderUse.Item1 + " at the older one: ",
                expected = shortUse.Item2 >= olderUse.Item2 ? place : older,
                other = expected == place ? older : place,
                before = FolderFiles(place) + "\n--\n" + FolderFiles(older);
            bool tells = (expected == place ? olderUse : shortUse).Item2 >= 2;
            using (storage = NextStart(fixture))
            {
                string used = storage.LocalWorkspaceFolder(fixture.Shared),
                    first = storage.CachedMappings(false, true),
                    again = storage.CachedMappings(false, true);
                Assert(
                    used == expected
                        && first.Contains(NotShownText) == tells
                        && (!tells || first.Contains(NotShownText + Json.Serialize(other)))
                        && again == first
                        && FolderFiles(place) + "\n--\n" + FolderFiles(older) == before,
                    what + "used " + used + ". " + first.Substring(Math.Max(0, first.Length - 200))
                );
                Directory.Delete(expected, true);
                Assert(
                    storage.LocalWorkspaceFolder(fixture.Shared) == expected,
                    what + "the answer stays the same until the launcher closes."
                );
                Directory.CreateDirectory(expected);
            }
        }
    }

    // What the two rankings of loose files rest on: Daily Sync lists a file from an Incoming folder and one marked REWORK,
    // and only Legacy Import lists an unmapped one in a Document folder, a folder of its own or outside Organizations.
    // Neither lists the files left in Rework and Archive folders and in the app's own ones.
    private static void RunLocalCopySyncLists(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-list", out storage);
        using (storage)
        {
            string root = OlderPlace(fixture);
            foreach (
                string path in new[]
                {
                    "GOV Incoming/incoming.pdf",
                    "GOV SAAR/unlisted.pdf",
                    "Old Files/own.pdf",
                    "GOV Rework/rework.pdf",
                    "GOV Archive/GOV SAAR/archived.pdf",
                    "REWORK_waits.pdf",
                }
            )
                LocalCopySample(root, "Organizations/GOV/" + path, TaggedPdf(path));
            foreach (string path in new[] { "dropped.pdf", "GOV Returned/returned.pdf", "Template/form.pdf" })
                LocalCopySample(root, path, TaggedPdf(path));
            string daily = storage.ScanWithJournal(fixture.SystemId, "rules", false, null, false),
                legacy = storage.ScanWithJournal(fixture.SystemId, "rules", false, null, true);
            Func<string, string, bool> lists = (scan, path) => scan.Contains("\"Organizations/GOV/" + path + "\"");
            Assert(
                lists(daily, "incoming.pdf")
                    && lists(daily, "REWORK_waits.pdf")
                    && !daily.Contains("dropped.pdf")
                    && !daily.Contains("returned.pdf")
                    && legacy.Contains("\"dropped.pdf\"")
                    && legacy.Contains("\"GOV Returned/returned.pdf\"")
                    && !(daily + legacy).Contains("form.pdf")
                    && !lists(daily, "GOV SAAR/unlisted.pdf")
                    && !lists(daily, "Old Files/own.pdf")
                    && lists(legacy, "GOV SAAR/unlisted.pdf")
                    && lists(legacy, "Old Files/own.pdf")
                    && !(daily + legacy).Contains("rework.pdf")
                    && !(daily + legacy).Contains("archived.pdf"),
                "Daily: " + daily + " Legacy: " + legacy
            );
        }
    }

    // A run of an older release after the move. It knows only the older place, so the short one is put out of its
    // sight; the caller puts it back.
    private static PortableStorage OlderRelease(CommitJobFixture fixture, string aside)
    {
        Directory.Move(NewPlace(fixture), aside);
        Directory.CreateDirectory(OlderPlace(fixture));
        var run = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache);
        Assert(
            run.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession)
                && run.LocalWorkspaceFolder(fixture.Shared) == OlderPlace(fixture),
            "The older release uses the older place."
        );
        run.VerifyLatest(fixture.SystemId, "system-1", true);
        return run;
    }

    // The fixture's records with one more SAAR.
    private static byte[] WithSaar(CommitJobFixture fixture, string name, byte[] zip)
    {
        var request = (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(fixture.Request));
        var user =
            (Dictionary<string, object>)((object[])((Dictionary<string, object>)request["database"])["users"])[0];
        user["artifacts"] = ((object[])user["artifacts"])
            .Concat(new object[] { PathLengthArtifact("SAAR", PathLengthSaar + name, zip) })
            .ToArray();
        return Encoding.UTF8.GetBytes(Json.Serialize(request));
    }

    // Documents wait at both places, and the short one also holds files the app never lists: a Rework folder of an
    // earlier release and an ended job. Once its Documents are committed, the next start opens the other copy, as the
    // notice says, and tells where the short one is. Everything reaches the system folder and no file is lost.
    private static void RunLocalCopySecondOpens(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-two", out storage);
        string id = fixture.SystemId,
            older = OlderPlace(fixture),
            place = NewPlace(fixture),
            aside = place + "-aside",
            later = "Shaw_Vivian_(GOV)_GEN_SAAR_27SEP2026.pdf.zip";
        using (storage)
        {
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            job.Phase = "failed";
            storage.SaveCommitJob(job);
            storage.ReleaseLease(id, job.JobId);
        }
        // Moved by hand, so that this test does not depend on whether an ended job lets the copy move.
        Directory.CreateDirectory(Path.GetDirectoryName(place));
        Directory.Move(older, place);
        LocalCopySample(place, "Organizations/GOV/GOV Rework/old.pdf", TaggedPdf("old"));
        byte[] zip = EvidenceZip(later.Substring(0, later.Length - 4), TaggedPdf("older release"));
        using (storage = OlderRelease(fixture, aside))
            storage.StoreEvidence(id, "GOV", "SAAR", later, zip);
        Directory.Move(aside, place);
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && storage.CachedMappings(false, true).Contains(NotShownText + Json.Serialize(older)),
                "The short place is used first and the other copy is named."
            );
            CommitsWaiting(storage, fixture, "With two copies in use");
        }
        fixture.Request = WithSaar(fixture, later, zip);
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == older
                    && storage.CachedMappings(false, true).Contains(NotShownText + Json.Serialize(place)),
                "Once nothing waits at the short place, the other copy opens and the short one is named."
            );
            Assert(
                storage.MapForFullSession(id, fixture.Shared, CommitJobPageSession)
                    && WaitingDocuments(storage, id) == 1,
                "The other copy's Document waits."
            );
            // As the page does when it opens the system: the other copy's records are older than the Commit above.
            storage.VerifyLatest(id, "system-1", true);
            storage.PublishWorkspace(id, fixture.Request);
            Assert(CommitJobSharedZips(fixture).Length == 3, "The work in both copies is on the system folder.");
        }
        using (storage = NextStart(fixture))
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && !storage.CachedMappings(false, true).Contains(NotShownText)
                    && File.Exists(Path.Combine(place, "Organizations", "GOV", "GOV Rework", "old.pdf")),
                "The short place, which still holds the file that was left there, is used again."
            );
    }

    // A file marked REWORK is left in the short place, where it can wait for weeks, and a Document waits at the older one.
    // The older place opens and the short one is named; after the Commit the short place is used again, with its file.
    // fromZip: the file comes from a badly named ZIP, which stays beside it and which Daily Sync keeps listing.
    private static void RunLocalCopyReworkWaits(string folder, bool fromZip)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, fromZip ? "lcp-rezip" : "lcp-rework", out storage);
        storage.Dispose();
        string id = fixture.SystemId,
            older = OlderPlace(fixture),
            place = NewPlace(fixture),
            aside = place + "-aside",
            rework = Path.Combine(place, "Organizations", "GOV", "REWORK_Shaw SAAR.pdf"),
            source = "Organizations/GOV/Shaw scan.zip",
            later = "Shaw_Vivian_(GOV)_GEN_SAAR_27SEP2026.pdf.zip";
        using (storage = NextStart(fixture))
        {
            CommitsWaiting(storage, fixture, "Before the REWORK file");
            if (fromZip)
            {
                LocalCopySample(place, source, EvidenceZip("Shaw SAAR.pdf", TaggedPdf("rework")));
                Func<bool> listed = () =>
                    storage.ScanWithJournal(id, "rules", false, null, false).Contains("\"" + source + "\"");
                Assert(listed(), "Daily Sync lists the ZIP.");
                storage.MoveEvidenceToRework(id, source);
                Assert(listed() && File.Exists(rework), "Marked REWORK, the ZIP is kept and still listed.");
                storage.PublishWorkspace(id, fixture.Request);
            }
            else
                File.WriteAllBytes(rework, TaggedPdf("rework"));
        }
        byte[] zip = EvidenceZip(later.Substring(0, later.Length - 4), TaggedPdf("older release"));
        fixture.Request = WithSaar(fixture, later, zip);
        using (storage = OlderRelease(fixture, aside))
            storage.StoreEvidence(id, "GOV", "SAAR", later, zip);
        Directory.Move(aside, place);
        if (fromZip)
            using (new FileStream(rework, FileMode.Open, FileAccess.Read, FileShare.None))
            using (storage = NextStart(fixture))
                Assert(
                    storage.LocalWorkspaceFolder(fixture.Shared) == place
                        && storage.CachedMappings(false, true).Contains(NotShownText + Json.Serialize(older)),
                    "While the REWORK file cannot be read, the ZIP counts as work."
                );
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == older
                    && storage.CachedMappings(false, true).Contains(NotShownText + Json.Serialize(place)),
                "The REWORK file does not keep the waiting Document from opening, and its place is named. Used "
                    + storage.LocalWorkspaceFolder(fixture.Shared)
            );
            Assert(
                storage.MapForFullSession(id, fixture.Shared, CommitJobPageSession)
                    && WaitingDocuments(storage, id) == 1,
                "The Document waits."
            );
            storage.PublishWorkspace(id, fixture.Request);
            Assert(CommitJobSharedZips(fixture).Length == 3, "The Document is committed.");
        }
        using (storage = NextStart(fixture))
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && !storage.CachedMappings(false, true).Contains(NotShownText)
                    && File.ReadAllBytes(rework).SequenceEqual(TaggedPdf("rework"))
                    && File.Exists(Path.Combine(place, source.Replace('/', '\\'))) == fromZip,
                "After the Commit the short place is used again, with the REWORK file."
            );
    }

    // Documents that were saved in the records and not committed are marked REWORK. The evidence map forgets them, but the
    // local copy still counts as one that holds changes, until the Commit; after it the REWORK files can wait,
    // and so can the ZIPs they came from, which are kept.
    private static void RunLocalCopyReworkOfWaiting(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-mark", out storage);
        string id = fixture.SystemId,
            older = OlderPlace(fixture),
            records;
        var request = (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(fixture.Request));
        Func<PortableStorage, string> use = asked => InvokePrivate(asked, "UseOfLocalCopy", older).ToString();
        using (storage)
        {
            storage.SaveSystemState(id, fixture.Request);
            foreach (string name in fixture.Filenames)
                storage.MoveEvidenceToRework(id, PathLengthSaar + name);
            var database = (Dictionary<string, object>)request["database"];
            ((Dictionary<string, object>)((object[])database["users"])[0])["artifacts"] = new object[0];
            records = Json.Serialize(request);
            storage.SaveSystemState(id, Encoding.UTF8.GetBytes(records));
            Assert(WaitingDocuments(storage, id) == 0, "The evidence map forgets them.");
        }
        // The note that the folder was opened would count as well.
        File.Delete(Path.Combine(older, "System", "workspace-review-required.flag"));
        using (storage = NextStart(fixture, false))
        {
            Assert(use(storage) == "MayHoldChanges", "Before the Commit: " + use(storage));
            Assert(storage.MapForFullSession(id, fixture.Shared, CommitJobPageSession), "Full Access.");
            storage.PublishWorkspace(id, Encoding.UTF8.GetBytes(records));
            Assert(
                use(storage) == "HoldsFilesThatCanWait"
                    && Directory.GetFiles(Path.Combine(older, "Organizations", "GOV"), "REWORK_*.pdf").Length == 2
                    && fixture.Filenames.All(name => File.Exists(Path.Combine(older, "Organizations", "GOV", name))),
                "After the Commit: " + use(storage)
            );
        }
    }

    // A folder chosen during the session, for Full Access and for Read-Only: the answer that maps it names the other
    // local copy when there are two.
    private static void RunLocalCopyChosenFolder(string folder)
    {
        string root = Path.Combine(folder, "lcp-pick");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            ((PortableStorage)TrackerMember(context, "storage")).PublishWorkspace(
                "e2e-system",
                Encoding.UTF8.GetBytes(CommitJobBody("first@example.test"))
            );
            foreach (bool readOnly in new[] { false, true })
            foreach (bool two in new[] { false, true })
            {
                string name = (readOnly ? "read-only" : "full") + (two ? "-two" : "-one"),
                    id = "chosen-" + name;
                var chosen = new CommitJobFixture
                {
                    Shared = Path.Combine(root, name),
                    Cache = Path.Combine(root, "e2e-mappings.json"),
                };
                CopyFolder(Path.Combine(root, "mapped", "System"), Path.Combine(chosen.Shared, "System"));
                if (two)
                    foreach (string place in new[] { NewPlace(chosen), OlderPlace(chosen) })
                        LocalCopySample(place, "Organizations/GOV/loose.pdf", TaggedPdf("loose"));
                string selection = (string)
                        TrackerMember(context, "RememberFolderSelection", id, chosen.Shared, readOnly),
                    answer = RawLauncherRequest(
                        context,
                        "POST",
                        "/api/storage/" + id + "/select-confirm?selection=" + selection,
                        null,
                        true,
                        true
                    );
                Assert(answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), name + ": " + answer);
                var body = (Dictionary<string, object>)
                    Json.DeserializeObject(answer.Substring(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4));
                object other;
                body.TryGetValue("otherLocalCopy", out other);
                Assert(
                    Equals(body["folderName"], name)
                        && body["manifest"] is Dictionary<string, object>
                        && body.ContainsKey("otherLocalCopy") == two
                        && (!two || Equals(other, OlderPlace(chosen))),
                    name + " names the other local copy when there is one: " + answer
                );
            }
        }
        finally
        {
            context.StopE2E();
        }
    }

    // Another program of this program's own name is seen while it runs. It is a second copy of this test program that
    // only waits; R.A.P.T.O.R. itself is not started. Others can run on a developer's computer, so the answer after the
    // copy ends is compared with a look at the running programs.
    private static void RunAnotherLauncherSeen()
    {
        Func<Process[]> others = () =>
        {
            using (Process current = Process.GetCurrentProcess())
                return Process
                    .GetProcesses()
                    .Where(other =>
                        other.Id != current.Id
                        && (
                            other.ProcessName == current.ProcessName
                            || other.ProcessName.StartsWith("RAPTOR", StringComparison.OrdinalIgnoreCase)
                        )
                    )
                    .ToArray();
        };
        var start = new ProcessStartInfo(typeof(PortableStorageTests).Assembly.Location, OnlyWaitArgument)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        using (Process copy = Process.Start(start))
        {
            Assert(
                LauncherInstance.AnotherIsRunning() && !copy.HasExited,
                "A second program of the same name is seen while it runs."
            );
            copy.StandardInput.Close();
            Assert(copy.WaitForExit(30000), "The second program ends when its input closes.");
        }
        Assert(
            LauncherInstance.AnotherIsRunning() == (others().Length > 0),
            "Without another program of these names none is seen."
        );
        foreach (string name in new[] { "RAPTOR", "RAPTOR-1.9.7", "raptor (1)", "Renamed" })
            Assert(LauncherInstance.IsLauncherProgram(name, "renamed"), name + " is a launcher.");
        foreach (string name in new[] { "explorer", "Renamed2", "" })
            Assert(!LauncherInstance.IsLauncherProgram(name, "renamed"), name + " is not a launcher.");
    }

    // An operator starts an older release after the move: it makes a fresh copy at the older place and does not show the
    // waiting Documents. They are shown again by this release, and work left in the older place afterwards is shown once
    // the short place has nothing waiting. Everything reaches the system folder.
    private static void RunLocalCopyOlderRelease(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-back", out storage);
        storage.Dispose();
        NextStart(fixture).Dispose();
        string id = fixture.SystemId,
            older = OlderPlace(fixture),
            place = NewPlace(fixture),
            aside = place + "-aside",
            later = "Shaw_Vivian_(GOV)_GEN_SAAR_27SEP2026.pdf.zip";
        using (storage = OlderRelease(fixture, aside))
            Assert(WaitingDocuments(storage, id) == 0, "The older release does not show the waiting Documents.");
        Directory.Move(aside, place);
        string untouched = FolderFiles(older);
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && !storage.CachedMappings(false).Contains(NotShownText),
                "This release shows the waiting Documents again."
            );
            CommitsWaiting(storage, fixture, "After an older release ran");
            Assert(FolderFiles(older) == untouched, "The older place is left as it was.");
        }
        byte[] zip = EvidenceZip(later.Substring(0, later.Length - 4), TaggedPdf("older release"));
        fixture.Request = WithSaar(fixture, later, zip);
        using (storage = OlderRelease(fixture, aside))
            storage.StoreEvidence(id, "GOV", "SAAR", later, zip);
        Directory.Move(aside, place);
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == older
                    && storage.MapForFullSession(id, fixture.Shared, CommitJobPageSession)
                    && WaitingDocuments(storage, id) == 1,
                "What the older release left waiting is shown once the short place has nothing waiting."
            );
            storage.PublishWorkspace(id, fixture.Request);
        }
        using (storage = NextStart(fixture))
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && !storage.CachedMappings(false).Contains(NotShownText)
                    && CommitJobSharedZips(fixture).Length == 3
                    && File.ReadAllBytes(Path.Combine(fixture.Shared, "Organizations", "GOV", "GOV SAAR", later))
                        .SequenceEqual(zip),
                "Everything is on the system folder and the short place is used again."
            );
    }

    // A Document whose archive name was shortened to fit the older place keeps that name, opens and commits after the
    // move, and an archive name given with _N there is still known.
    private static void RunLocalCopyShortenedNames(string folder)
    {
        const string id = "lcp-names";
        var system = new LongNameSystem
        {
            Parent = folder,
            SystemId = id,
            Shared = Path.Combine(folder, id + "-share"),
        };
        var fixture = new CommitJobFixture
        {
            SystemId = id,
            Shared = system.Shared,
            Cache = Path.Combine(folder, id, "mappings.json"),
        };
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            today = "Organizations/GOV/GOV Archive/" + DateTime.UtcNow.ToString("yyyy-MM-dd") + "/",
            // It fits both places in its own folder; the archive folder is longer, and only the older place has no room.
            name = PathLengthName(older.Length, PathLengthCert, 259, "DoD_Cyber_Cert"),
            archived;
        Directory.CreateDirectory(system.Shared);
        Directory.CreateDirectory(older);
        using (var storage = new PortableStorage("DOMAIN\\" + id, fixture.Cache))
        {
            Assert(storage.MapForFullSession(id, system.Shared, LongNameSession(false)), "Full Access.");
            LongNameCommit(system, storage);
            storage.StoreEvidencePdf(id, "GOV", "DoD Cyber Cert", name, TaggedPdf("shortened"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + name));
            system.Artifacts.Add(PathLengthArtifact("DoD Cyber Cert", PathLengthCert + name, zip));
            LongNameCommit(system, storage);
            storage.ArchiveEvidence(id, PathLengthCert + name, "");
            archived = MoveLedgerMap(storage, id).Keys.Single(key => key.StartsWith(today, StringComparison.Ordinal));
            Assert(
                Path.GetFileName(archived).Length < name.Length
                    && older.Length + 1 + archived.Length <= 259
                    && place.Length + 1 + today.Length + name.Length <= 259,
                "The archive name was shortened for the older place and would not be for the short one. " + archived
            );
            PointArtifact(system.Artifacts[0], archived);
        }
        using (PortableStorage storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(system.Shared) == place && !Directory.Exists(older),
                "A local copy with a move waiting for Commit is moved."
            );
            Assert(storage.MapForFullSession(id, system.Shared, LongNameSession(false)), "Full Access.");
            Dictionary<string, object> result = LongNameCommit(system, storage);
            Assert(
                LongNameWarnings(result).Length == 0
                    && File.Exists(LongNameSharePath(system, archived))
                    && !File.Exists(LongNameSharePath(system, PathLengthCert + name))
                    && MoveLedgerMap(storage, id).ContainsKey(archived),
                "The Commit after the move uses the name given before it. " + Json.Serialize(result)
            );
            LongNameWorks(system, storage, "After the move of the local copy");
            string numbered =
                today + (string)InvokePrivate(null, "ArchiveName", system.Shared, older, today, name, ".pdf.zip", 1, 0);
            Assert(
                (bool)InvokePrivate(
                    null,
                    "IsGivenUpName",
                    system.Shared,
                    place,
                    today + name,
                    new Dictionary<string, object> { { "destination", numbered } }
                ),
                "A PDF unarchived before the move still finds its renamed ZIP. " + numbered
            );
        }
    }
}
