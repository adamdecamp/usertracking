using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// The folders every case of the file move sweep starts from, and the rules it checks (PortableShareMovesSweepTests.cs):
//  I1  each recorded path holds that Document, with the recorded hash;
//  I2  no Document that existed before is lost;
//  I3  no other Document's file or record is changed;
//  I4  a stopped Commit can always be finished, by the same request and by opening the system again;
//  I5  each move has one true audit line once the log can be written, and the audit chain verifies;
//  I6  nothing is left over that is not listed for the operator;
//  I7  a Read-Only session at any stop point finds a file at each recorded path.
// A file that was changed or removed on the system folder by somebody else, with no other copy there, is the one
// exception to I1, I2 and I7: its record stays at P, as design section 3 (step 3c) says. A record made at the old name
// of the released file after the stop (SweepRecordedStyles) is checked as any other; a move it cancels has that one
// line, and the file is then at its old name only. Only the found- and put- styles make a record that gives no hash,
// for that file or for the other file put at its old name; a hash that a record gives is always checked, except that
// of a PDF changed on the system folder and moved by Try Again, whose record the page saved before (rework-unsaved). A
// file that is nobody's here is never listed as an old copy.
internal static partial class PortableStorageTests
{
    private const string SweepFolder = "Organizations/GOV/GOV DoD Cyber Cert/";

    private static bool SweepSame(string left, string right)
    {
        return String.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object> SweepUser(Dictionary<string, object> database, string id)
    {
        return ((object[])database["users"])
            .Cast<Dictionary<string, object>>()
            .Single(user => (string)user["id"] == "user-" + id);
    }

    private static Dictionary<string, object> SweepArtifact(Dictionary<string, object> database, string id)
    {
        return (Dictionary<string, object>)((object[])SweepUser(database, id)["artifacts"]).Single();
    }

    private static string SweepHash(Dictionary<string, object> artifact)
    {
        return artifact.ContainsKey("sha256") ? (string)artifact["sha256"] : null;
    }

    // sha256 null: the record gives no hash. It is the last field, where Commit adds one.
    private static void SweepRecord(Dictionary<string, object> database, string id, string path, string sha256)
    {
        var artifact = new Dictionary<string, object> { { "kind", "DoD Cyber Cert" } };
        PointArtifact(artifact, path);
        if (sha256 != null)
            artifact["sha256"] = sha256;
        SweepUser(database, id)["artifacts"] = new object[] { artifact };
    }

    // Each artifact with the id of its user, which is the name of its Document.
    private static IEnumerable<KeyValuePair<string, Dictionary<string, object>>> SweepArtifacts(
        Dictionary<string, object> database
    )
    {
        return ((object[])database["users"])
            .Cast<Dictionary<string, object>>()
            .SelectMany(user =>
                ((object[])user["artifacts"]).Select(artifact => new KeyValuePair<string, Dictionary<string, object>>(
                    ((string)user["id"]).Substring("user-".Length),
                    (Dictionary<string, object>)artifact
                ))
            );
    }

    private static byte[] SweepRequest(Dictionary<string, object> database)
    {
        string csv = PublicationCsvText(
            SweepArtifacts(database).Select(item => PublicationCsvRow("GOV", (string)item.Value["filename"]))
        );
        return Encoding.UTF8.GetBytes(
            Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
        );
    }

    // The page's next Commit: its records with one more change of their own.
    private static void SweepNewRequest(SweepRun run)
    {
        SweepUser(run.Page, "Note")["middle"] = "N" + (++run.Note).ToString(CultureInfo.InvariantCulture);
        run.Request = SweepRequest(run.Page);
    }

    // True when the records in the system folder are those of run.Request. Between the records file and its checksum
    // they cannot be read yet, but they are the Commit's.
    private static bool SweepPublished(SweepRun run)
    {
        string text = null,
            failure = RefusalMessage(() => text = run.Fixture.Storage.ReadManifest(run.Fixture.SystemId));
        if (failure != null && failure.Contains("failed its SHA-256 integrity check"))
            return true;
        if (failure != null)
            throw run.Broken("I4", "the records cannot be read: " + failure);
        Dictionary<string, object> database = Decode(text);
        return Equals(SweepUser(database, "Note")["middle"], SweepUser(run.Page, "Note")["middle"])
            // With no other change (SweepScenario.NoHash) the new name tells.
            && (
                !run.Case.Scenario.NoHash
                || SweepSame((string)SweepArtifact(database, run.Main.Name)["path"], run.Main.Target)
            );
    }

    // path: the file's name; a PDF is its own.
    private static string SweepPdfHash(byte[] bytes, string path)
    {
        if (IsSweepPdf(path))
            return Sha256(bytes);
        using (var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        using (Stream input = archive.Entries.Single().Open())
        using (var copy = new MemoryStream())
        {
            input.CopyTo(copy);
            return Sha256(copy.ToArray());
        }
    }

    private static byte[] SweepChanged()
    {
        return TimestampedEvidenceZip("Changed.pdf", TaggedPdf("changed on the system folder"), 9);
    }

    private static string SweepTarget(MoveFixture fixture, string kind, string source)
    {
        string name = Path.GetFileName(source);
        return kind.StartsWith("archive", StringComparison.Ordinal) ? TodayArchive(fixture, source)
            : kind == "organize" ? "Organizations/GOV/GOV DTA Training/" + name
            : SweepFolder + (kind == "relabel" ? "Relabeled_" : "Renamed_") + name;
    }

    // A local ZIP of a new Document, waiting for Commit, recorded for the user of the same name.
    private static void SweepLocalDocument(MoveFixture fixture, Dictionary<string, object> database, string tag)
    {
        string path = DocumentPath(tag),
            name = Path.GetFileName(path).Replace(".pdf.zip", ".pdf");
        File.WriteAllBytes(
            Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV", name),
            TaggedPdf("sweep " + tag)
        );
        fixture.Storage.OrganizeEvidence(fixture.SystemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
        fixture.Storage.CompressEvidence(fixture.SystemId, path.Substring(0, path.Length - ".zip".Length));
        SweepRecord(
            database,
            tag,
            path,
            Sha256(File.ReadAllBytes(LocalEvidenceFile(fixture.Storage, fixture.SystemId, path)))
        );
    }

    // One set of folders with every Document committed. Each case starts from a copy of it at the same path, because the
    // local copy's folder is named from the system folder's path.
    private static SweepBase NewSweepBase(string parent)
    {
        var result = new SweepBase { Live = Path.Combine(parent, "sw"), Saved = Path.Combine(parent, "sw-base") };
        // The launcher finds a system's SAAR requests by the name it is opened with, so that is the records' system id.
        MoveFixture fixture = NewMoveFixture(result.Live, "system-1");
        result.Fixture = fixture;
        string[] documents = { "Alpha", "Beta", "Gamma", "Stays" };
        using (fixture.Storage)
        {
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("sweep@example.test"));
            string user = Json.Serialize(((object[])database["users"])[0]);
            database["users"] = documents
                .Concat(new[] { "New", "Note", "Second", "Released", "Fixed", "Shelved", "Shelf" })
                .Concat(SweepPdfDocuments)
                .Select(id =>
                {
                    Dictionary<string, object> item = Decode(user);
                    item["id"] = "user-" + id;
                    item["last"] = "Sample";
                    item["first"] = id;
                    item["email"] = id.ToLowerInvariant() + "@example.test";
                    return (object)item;
                })
                .ToArray();
            foreach (string tag in documents)
                SweepLocalDocument(fixture, database, tag);
            AddSharedFile(fixture, DocumentPath("Gamma"), "sweep Gamma");
            SweepAddPdfs(fixture, database);
            SweepAddShelves(fixture, database);
            database =
                (Dictionary<string, object>)
                    Decode(fixture.Storage.PublishWorkspace(fixture.SystemId, SweepRequest(database)))["manifest"];
            AddSharedFile(fixture, DocumentPath("Released"), "sweep Released");
            foreach (string tag in documents.Concat(new[] { "Released", "Shelved", "Shelf" }).Concat(SweepPdfDocuments))
            {
                string source =
                    SweepPdfDocuments.Contains(tag) ? SweepPdfPath(tag)
                    : tag.StartsWith("Shel", StringComparison.Ordinal) ? SweepShelfPath(tag)
                    : DocumentPath(tag);
                result.Documents.Add(
                    new SweepDocument
                    {
                        Name = tag,
                        Source = source,
                        Pdf = SweepPdfHash(File.ReadAllBytes(SharePath(fixture, source)), source),
                        Recorded = !new[] { "Released", "Loose", "Memo", "Shelf" }.Contains(tag),
                    }
                );
            }
            result.Database = Json.Serialize(database);
        }
        SweepCopy(result.Live, result.Saved);
        return result;
    }

    // A second operator, who has no receipt of Alpha, commits its record without the hash, and this computer opens that.
    private static void SweepAddBareBase(SweepBase start)
    {
        MoveFixture fixture = start.Fixture;
        string bare = start.Saved + "-bare",
            folder = Path.Combine(start.Live, "other");
        SweepDelete(start.Live);
        SweepCopy(start.Saved, start.Live);
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(folder, "mappings.json")))
        {
            SweepTakeAccess(other, fixture);
            var records =
                (Dictionary<string, object>)Decode(other.VerifyLatest(fixture.SystemId, "system-1"))["manifest"];
            SweepArtifact(records, "Alpha").Remove("sha256");
            other.PublishWorkspace(fixture.SystemId, SweepRequest(records));
        }
        SweepDelete(folder);
        using (PortableStorage own = SweepOpen(fixture))
            start.BareDatabase = Json.Serialize(Decode(own.VerifyLatest(fixture.SystemId, "system-1"))["manifest"]);
        if (SweepHash(SweepArtifact(Decode(start.BareDatabase), "Alpha")) != null)
            throw new Exception("The record of Alpha still gives a hash.");
        SweepCopy(start.Live, bare);
        start.Bare = bare;
    }

    // A new Document, a report, an error report and a SAAR copy that wait for the same Commit.
    private static void SweepAddWaitingFiles(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        SweepLocalDocument(fixture, run.Page, "New");
        run.Documents.Add(
            new SweepDocument
            {
                Name = "New",
                Source = DocumentPath("New"),
                Pdf = Sha256(TaggedPdf("sweep New")),
                Recorded = true,
            }
        );
        fixture.Storage.StoreReport(fixture.SystemId, "Compliance-Snapshot_SWEEP.pdf", PdfBytes());
        fixture.Storage.StoreErrorReport(fixture.SystemId, "e.txt", "R.A.P.T.O.R. Error Entry\r\nsweep");
        byte[] copy = TaggedPdf("sweep request copy");
        fixture.Storage.StoreSaarCopy(fixture.SystemId, "req-sweep", Sha256(copy), copy, "0");
        ((Dictionary<string, object>)((object[])run.Page["systems"])[0])["saarRequests"] = new object[]
        {
            Decode(
                "{\"id\":\"req-sweep\",\"created\":\"2026-12-01T15:00:00.000Z\",\"createdBy\":\"Synthetic Operator\","
                    + "\"person\":{\"last\":\"Example\",\"first\":\"Pat\",\"middle\":\"\",\"organization\":\"GOV\","
                    + "\"email\":\"pat.example@example.test\",\"designation\":\"CIV\"},\"accountType\":\"General\","
                    + "\"privilegedTypes\":[],\"justification\":\"Synthetic access.\",\"stage\":\"supervisor\","
                    + "\"stageSince\":\"2026-12-01T15:00:00.000Z\",\"copies\":[{\"filename\":\"01.pdf\",\"sha256\":\""
                    + Sha256(copy)
                    + "\",\"received\":\"2026-12-01T16:00:00.000Z\",\"receivedBy\":\"Synthetic Operator\","
                    + "\"signedStages\":[]}],\"drafts\":[],\"status\":\"open\"}"
            ),
        };
    }

    // Every file under Organizations on the system folder, with its own hash and that of its PDF. Any PDF that is not
    // one of the sweep's own Documents is checked in SweepCheckUnarchived.
    private static Dictionary<string, KeyValuePair<string, string>> SweepShareFiles(SweepRun run)
    {
        return Directory
            .GetFiles(Path.Combine(run.Fixture.Shared, "Organizations"), "*", SearchOption.AllDirectories)
            .Where(path => !IsSweepPdf(path) || IsSweepPdfDocument(path))
            .ToDictionary(
                path => path.Substring(run.Fixture.Shared.Length + 1).Replace('\\', '/'),
                path =>
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    return new KeyValuePair<string, string>(Sha256(bytes), SweepPdfHash(bytes, path));
                },
                StringComparer.OrdinalIgnoreCase
            );
    }

    // I7: the records as a Read-Only session on another computer reads them now.
    private static Dictionary<string, object> SweepReadOnly(SweepRun run)
    {
        string cache = Path.Combine(run.Base.Live, "reader-" + Guid.NewGuid().ToString("N").Substring(0, 8)),
            text = null,
            failure = RefusalMessage(() =>
            {
                using (var reader = new PortableStorage("DOMAIN\\reader", Path.Combine(cache, "mappings.json")))
                {
                    reader.MapReadOnly(run.Fixture.SystemId, run.Fixture.Shared);
                    text = reader.ReadManifest(run.Fixture.SystemId);
                }
            });
        // Between the records file and its checksum file no session reads any records (as before file moves).
        if (
            failure != null
            && run.Case.Stop.StartsWith("manifest-write-before-checksum", StringComparison.Ordinal)
            && failure.Contains("failed its SHA-256 integrity check")
        )
            return null;
        if (failure != null)
            throw run.Broken("I7", "Read-Only cannot read the records: " + failure);
        Dictionary<string, object> database = Decode(text);
        foreach (KeyValuePair<string, Dictionary<string, object>> item in SweepArtifacts(database))
        {
            string path = (string)item.Value["path"];
            SweepDocument document = run.Documents.FirstOrDefault(known => known.Name == item.Key);
            if (
                !File.Exists(SharePath(run.Fixture, path))
                && !(document != null && document.Damaged && SweepSame(path, document.Source))
            )
                throw run.Broken("I7", "the records name " + path + ", which is not there");
        }
        return database;
    }

    private static void SweepCheck(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        Dictionary<string, object> database = SweepReadOnly(run);
        Dictionary<string, KeyValuePair<string, string>> files = SweepShareFiles(run);
        Dictionary<string, object>[] reviews = ReviewItems(fixture);
        string state =
            "; records "
            + String.Join(", ", SweepArtifacts(database).Select(item => (string)item.Value["path"]))
            + "; files "
            + String.Join(", ", files.Keys)
            + "; reviews "
            + Json.Serialize(reviews)
            + "; log "
            + LoggedMoves(fixture);
        // The Document each recorded path belongs to.
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, Dictionary<string, object>> item in SweepArtifacts(database))
        {
            string path = (string)item.Value["path"],
                hash = SweepHash(item.Value);
            // The found- and put- styles record the released file with no hash, and the put- styles the other file
            // they put at its old name, for the user Second. A record that lost its hash (NoHash) gets it back from the
            // receipt that this computer has of the file, and it has none of the PDF of rework-unsaved. One that never
            // had a hash (NeverHash) may stay so once the second operator, who has no receipt, moved the file.
            bool put = run.Case.Style.StartsWith("put-", StringComparison.Ordinal),
                bare =
                    hash == null
                    && (
                        item.Key == run.Main.Name
                            ? put
                                || run.Case.Style.StartsWith("found-", StringComparison.Ordinal)
                                || (run.Case.Scenario.NoHash && run.Case.Kind == "rework-unsaved")
                                || (run.Case.Scenario.NeverHash && run.OtherMoved)
                            : put && item.Key == "Second"
                    );
            SweepDocument document = run.Documents.FirstOrDefault(known => known.Name == item.Key);
            bare |= document != null && document.ReadAgain;
            if (named.ContainsKey(path))
                throw run.Broken("I1", "two records name " + path + state);
            named[path] = item.Key;
            if (document != null && document.Damaged && SweepSame(path, document.Source))
                continue;
            if (
                !files.ContainsKey(path)
                || (document != null && files[path].Value != document.Pdf)
                || (document == null && !run.Foreign.ContainsKey(path))
                || (!bare && hash != files[path].Key && hash != files[path].Value)
                || Path.GetFileName(path) != (string)item.Value["filename"]
            )
                throw run.Broken("I1", path + " does not hold " + item.Key + " as recorded" + state);
        }
        foreach (SweepDocument document in run.Documents)
            SweepCheckDocument(run, document, database, files, named, state);
        foreach (KeyValuePair<string, string> file in run.Foreign)
            if (!files.ContainsKey(file.Key) || files[file.Key].Key != file.Value)
                throw run.Broken("I3", "the other file at " + file.Key + " was changed" + state);
        SweepCheckLeftovers(run, files, named, reviews, state);
        SweepCheckUnarchived(run, files, reviews, state);
        SweepCheckAudit(run, files, named, state);
    }

    private static void SweepCheckDocument(
        SweepRun run,
        SweepDocument document,
        Dictionary<string, object> database,
        Dictionary<string, KeyValuePair<string, string>> files,
        Dictionary<string, string> named,
        string state
    )
    {
        string recorded = named.FirstOrDefault(item => item.Value == document.Name).Key;
        if (document.Plain != null && SweepSame(recorded, document.Plain))
            document.Source = document.Plain;
        bool held = files.Any(file =>
            file.Value.Value == document.Pdf && (document.Recorded || SweepOwnName(document, file.Key))
        );
        if ((!held && !document.Damaged) || (document.Recorded && !SweepOwnName(document, recorded)))
            throw run.Broken("I2", document.Name + " is lost, or recorded at " + recorded + state);
        // A Document with no move keeps its file and its record.
        if (
            document.Target == null
            && (
                !files.ContainsKey(document.Source)
                || files[document.Source].Value != document.Pdf
                || (
                    run.Base.Documents.Any(item => item.Name == document.Name && item.Recorded)
                    && document.Recorded
                    && Json.Serialize(SweepArtifact(database, document.Name))
                        != Json.Serialize(SweepArtifact(Decode(run.Base.Database), document.Name))
                )
            )
        )
            throw run.Broken("I3", document.Name + " was changed" + state);
    }

    // P, Q or a free name next to Q.
    private static bool SweepOwnName(SweepDocument document, string path)
    {
        return path != null && (SweepSame(path, document.Source) || SweepAtTarget(document, path));
    }

    private static bool SweepAtTarget(SweepDocument document, string path)
    {
        if (document.Target == null)
            return false;
        string extension = IsSweepPdf(document.Target) ? Path.GetExtension(document.Target) : ".pdf.zip";
        return Regex.IsMatch(
            path,
            "^" + Regex.Escape(document.Target.Replace(extension, "")) + "(_[0-9]+)?" + Regex.Escape(extension) + "$",
            RegexOptions.IgnoreCase
        );
    }

    // I6: every file on the system folder is recorded, somebody else's, a file no record names once (the released file,
    // the loose PDF and a reworked file), or listed for the operator (or was, until they dismissed it); and no state of
    // the Commit is left behind.
    private static void SweepCheckLeftovers(
        SweepRun run,
        Dictionary<string, KeyValuePair<string, string>> files,
        Dictionary<string, string> named,
        Dictionary<string, object>[] reviews,
        string state
    )
    {
        var known = new HashSet<string>(
            named
                .Keys.Concat(run.Foreign.Keys)
                .Concat(run.Dismissed)
                .Concat(reviews.Select(item => (string)item["path"])),
            StringComparer.OrdinalIgnoreCase
        );
        string listed = reviews
            .Where(item => (string)item["kind"] != "move")
            .Select(item => (string)item["path"])
            .FirstOrDefault(run.Foreign.ContainsKey);
        if (listed != null)
            throw run.Broken("I6", listed + ", which is nobody's here, is listed as an old copy" + state);
        // Once a record names such a file, no other copy of it is left. (A record made since is that of a style.)
        SweepDocument[] loose = run
            .Documents.Where(document =>
                !document.Recorded || run.Base.Documents.Any(item => item.Name == document.Name && !item.Recorded)
            )
            .ToArray();
        string extra = files
            .Keys.Where(path => !known.Contains(path) && loose.All(document => files[path].Value != document.Pdf))
            .FirstOrDefault();
        foreach (SweepDocument document in loose)
            if (
                files.Count(file => file.Value.Value == document.Pdf && !known.Contains(file.Key))
                > (document.Recorded ? 0 : 1)
            )
                extra = "a second " + document.Name;
        if (extra != null)
            throw run.Broken("I6", extra + " is left over" + state);
        var map = MoveLedgerMap(run.Fixture.Storage, run.Fixture.SystemId);
        if (
            LedgerCount(map) > 0
            || Directory.GetFiles(run.Fixture.Shared, "*.tmp*", SearchOption.AllDirectories).Any()
            || File.Exists(
                Path.Combine(
                    run.Fixture.Storage.LocalWorkspacePath(run.Fixture.SystemId),
                    "System",
                    "workspace-publication.json"
                )
            )
        )
            throw run.Broken("I6", "a finished Commit left a waiting move or temporary files" + state);
        string stray = map
            .Values.Where(entry => !entry.ContainsKey("shareMoveOnly"))
            .Select(entry => (string)entry["destination"])
            .FirstOrDefault(path =>
                !named.ContainsKey(path)
                && !run.Documents.Any(document => !document.Recorded && SweepOwnName(document, path))
            );
        if (stray != null)
            throw run.Broken("I6", "the local copy of " + stray + " belongs to no record" + state);
    }

    private static void SweepCheckAudit(
        SweepRun run,
        Dictionary<string, KeyValuePair<string, string>> files,
        Dictionary<string, string> named,
        string state
    )
    {
        string failure = RefusalMessage(() =>
            InvokePrivate(
                run.Fixture.Storage,
                "VerifyAuditChain",
                Path.Combine(run.Fixture.Shared, "System", "Audit Logs")
            )
        );
        if (failure != null)
            throw run.Broken("I5", "the audit chain does not verify: " + failure);
        string[] lines = AuditActions(run.Fixture)
            .Where(action => action.StartsWith("COMMIT FILE MOVE", StringComparison.Ordinal))
            .ToArray();
        if (File.Exists(MoveAuditFile(run.Fixture)))
            throw run.Broken("I5", "lines still wait" + state);
        if (lines.Select(line => line.Substring(line.Length - 32)).Distinct().Count() != lines.Length)
            throw run.Broken("I5", "a line was written twice" + state);
        Match[] counts = lines
            .Select(line => Regex.Match(line, "^COMMIT FILE MOVES APPLIED: ([0-9]+) \\(([0-9]+) restored "))
            .Where(match => match.Success)
            .ToArray();
        int applied = counts.Sum(match => Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)),
            restored = counts.Sum(match => Int32.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)),
            healed = 0,
            done = lines.Count(line => line.StartsWith("COMMIT FILE MOVE ALREADY DONE: ", StringComparison.Ordinal)),
            moved = run.MoreMoves + (run.OtherMoved ? 1 : 0);
        foreach (SweepDocument document in run.Documents.Where(item => item.Target != null))
        {
            Func<string, int> count = text => lines.Count(line => line.StartsWith(text, StringComparison.Ordinal));
            bool atTarget = document.Recorded
                ? named.Any(item => item.Value == document.Name && SweepAtTarget(document, item.Key))
                : files.Any(file => file.Value.Value == document.Pdf && SweepAtTarget(document, file.Key));
            int review = count("COMMIT FILE MOVE REVIEW: " + document.Source + " "),
                left = count("COMMIT FILE MOVE RETIRE: " + document.Source + " ");
            // The archive of a file dropped from the records, in a request from before another operator's Commit, is
            // left for review (ReviewShareMovesAfterRebase), also when the file is in the Archive already.
            bool overtaken =
                IsSweepDrop(run.Case.Kind)
                && run.Case.Other != null
                && lines.Any(line =>
                    line.StartsWith("COMMIT FILE MOVE REVIEW: " + document.Source + " ", StringComparison.Ordinal)
                    && line.Contains(" not moved: changed by another Commit")
                );
            if (atTarget && !overtaken)
                moved++;
            if (atTarget && document.Damaged && !overtaken)
                healed++;
            if (review > 1 + run.Retries + (run.OtherReviewed ? 1 : 0) || (!atTarget && review == 0))
                throw run.Broken("I5", review + " review lines for " + document.Name + state);
            if (atTarget && review > 0 && run.Retries == 0 && !run.OtherMoved && !overtaken)
                throw run.Broken("I5", "a review line for " + document.Name + ", which was moved" + state);
            // Only a file that a record names is kept by the records. A line that fills its 460 characters, before
            // its identifier, is cut and may not say so.
            if (
                lines.Any(line =>
                    line.StartsWith("COMMIT FILE MOVE REVIEW: " + document.Source + " ", StringComparison.Ordinal)
                    && line.Contains("; records keep ") != document.Recorded
                    && !(document.Recorded && line.IndexOf("; line ", StringComparison.Ordinal) == 460)
                )
            )
                throw run.Broken("I5", "a review line that is wrong about the records of " + document.Name + state);
            // A file that somebody put at the old name since is not an old copy: no line says it was left in place.
            bool other = run.Foreign.ContainsKey(document.Source);
            if (
                left > (other ? 0 : 1)
                || (atTarget && left == 0 && !other && !overtaken && files.ContainsKey(document.Source))
            )
                throw run.Broken("I5", left + " old copy lines for " + document.Name + state);
        }
        if (done == 0 && restored != healed)
            throw run.Broken("I5", restored + " restored for " + healed + state);
        if (applied + done != moved || lines.Count(line => line.Contains("CANCELLED")) != (run.Cancelled ? 1 : 0))
            throw run.Broken("I5", applied + " applied and " + done + " already done for " + moved + " moved" + state);
    }
}
