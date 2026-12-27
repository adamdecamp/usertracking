using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Commit prepares the local file of a record that gives no hash (PortableRecordLocalFiles.cs): only the record's own new
// file is taken, never another one with its name. Each case goes through a whole Commit, so through the reference step
// as well. "Own" is the record with no hash, of the first user; "Other" is a record of the second one. The fixture is in
// PortableRecordReferencesTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class LocalFileCase
    {
        public string Kind;
        public ReferenceCase Item;

        // What the PDF of the file at the record's path says after the Commit; null: no file is there.
        public string OwnText;
        public string OtherText;

        // The record must have the hash of its file after the Commit; false: it must have none.
        public bool Hashed;

        // A local file that must stay as it is, and whether the Commit warns about it.
        public string Left;
        public byte[] LeftBytes;
        public bool Warned;

        // What the PDF of a file says that the Commit stores with no record.
        public string Unnamed;

        public string OwnPath;
        public string OtherPath;
    }

    // Another file with the recorded name is in the local copy. incoming: a ZIP in the Incoming folder that waits for
    // Sync. incoming-pdf: a PDF there, and the record names a PDF. incoming-gone: as incoming, and the recorded file is on
    // neither side. stored: this computer committed the recorded file, so it has an entry for it. top, top-pdf: in the
    // organization folder, where new files are put. organized: Sync filed that PDF, which waits, and then a record got its
    // name. organized-same: the same, and that PDF is the recorded Document. compressed: Sync compressed the PDF in the
    // Incoming folder.
    // there, there-pdf: at the recorded place, put there by hand. same, same-pdf: that file is the recorded Document.
    private static readonly string[] OtherLocalFiles =
    {
        "incoming",
        "incoming-pdf",
        "incoming-gone",
        "stored",
        "top",
        "top-pdf",
        "organized",
        "organized-same",
        "compressed",
        "there",
        "there-pdf",
        "same",
        "same-pdf",
    };

    // Another file waits for the recorded name with an entry in the local evidence map. waiting: Add User stored it, and no
    // record names it. taken, loose: it is the other user's, and the recorded file is a ZIP or a loose PDF. gone, gone-pdf:
    // the same, and the recorded file is on neither side. gone-place: as gone, and the two records have other names: the
    // one with no hash names the place in the local copy where the other user's file waits, and the other one, which gives
    // no hash either, the name that the file waits for. claimed-pdf: the other user's file is a PDF at the recorded place,
    // with no entry.
    private static readonly string[] OtherWaitingFiles =
    {
        "waiting",
        "taken",
        "loose",
        "gone",
        "gone-pdf",
        "gone-place",
        "claimed-pdf",
    };

    // The record's own new file, whose name nothing on the system folder has. new: a PDF where the record says. new-top,
    // new-in, new-marked: a PDF recorded in the organization folder, in its Incoming folder, or with the REWORK marker.
    // new-filed: Sync filed the PDF. new-zip: Add User stored it. new-put: a ZIP that was put there by hand.
    private static readonly string[] OwnNewFiles =
    {
        "new",
        "new-top",
        "new-in",
        "new-marked",
        "new-filed",
        "new-zip",
        "new-put",
    };

    internal static void RunRecordLocalFiles(string parent)
    {
        RunOtherLocalFiles(parent, false);
        RunOtherLocalFiles(parent, true);
        RunLocalFileStops(parent);
        RunLocalFileOfMovedName(parent);
        RunLocalFileOfReviewedMove(parent);
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-few", false);
        using (fixture.Storage)
            foreach (
                Action<ReferenceFixture> test in new Action<ReferenceFixture>[]
                {
                    RunTwoRecordsOfOneLocalFile,
                    RunArchivedLocalFile,
                    RunLocalFileFastPath,
                    RunLocalFileGone,
                    RunLocalFileRoutes,
                    RunLocalFileChanged,
                }
            )
            {
                test(fixture);
                // Nothing is left in the local copy for the next one.
                fixture.Cases.Clear();
                foreach (
                    string file in Directory.GetFiles(
                        LocalCopyFile(fixture, "Organizations"),
                        "*",
                        SearchOption.AllDirectories
                    )
                )
                    File.Delete(file);
            }
        RunMoveIndexEntries(parent);
        RunMovedNamesOfTwoRecords(parent);
    }

    private static string LocalCopyFile(ReferenceFixture fixture, string relative)
    {
        return LocalOrganizationFile(fixture.Move, relative);
    }

    private static byte[] PutLocalFile(ReferenceFixture fixture, string relative, string text)
    {
        byte[] pdf = TaggedPdf(text),
            bytes = relative.EndsWith(".zip", StringComparison.Ordinal)
                ? TimestampedEvidenceZip(Path.GetFileName(relative).Replace(".pdf.zip", ".pdf"), pdf, 9)
                : pdf;
        string path = LocalCopyFile(fixture, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
        return bytes;
    }

    private static void PutSharedFile(ReferenceFixture fixture, string relative, string text)
    {
        if (relative.EndsWith(".zip", StringComparison.Ordinal))
        {
            AddSharedFile(fixture.Move, relative, text);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture.Move, relative)));
        File.WriteAllBytes(SharePath(fixture.Move, relative), TaggedPdf(text));
    }

    private static LocalFileCase NewLocalFileCase(ReferenceFixture fixture, string kind, string suffix)
    {
        var item = new LocalFileCase { Kind = kind, Item = NewReferenceCase(kind, suffix) };
        fixture.Cases.Add(item.Item);
        return item;
    }

    private static string TopPath(string path)
    {
        return ReworkRoot + Path.GetFileName(path);
    }

    private static string IncomingPath(string path)
    {
        return ReworkRoot + "GOV Incoming/" + Path.GetFileName(path);
    }

    // The files on the system folder and the records that an earlier Commit has.
    private static void PrepareLocalFileCase(ReferenceFixture fixture, LocalFileCase item)
    {
        ReferenceCase names = item.Item;
        bool pdf = item.Kind.EndsWith("-pdf", StringComparison.Ordinal) || names.Is("loose", "organized", "organized-same");
        item.OwnPath =
            pdf ? names.Pdf
            : names.Is("gone-place") ? TopPath(names.Zip)
            : names.Zip;
        names.Own = ReferenceRecord(item.OwnPath, null);
        if (item.Kind == "claimed-pdf" || item.Kind.Contains("gone"))
            return;
        item.OwnText = "own " + names.Tag;
        if (item.Kind == "stored")
        {
            names.Own = StoreReferencePdf(fixture, names, "own");
            item.Hashed = true;
        }
        else
            PutSharedFile(fixture, item.OwnPath, item.OwnText);
        // Sync files a PDF only while no record has its name.
        if (names.Is("organized", "organized-same"))
            names.Own = null;
    }

    // The local files that the tested Commit finds.
    private static void PutLocalFileCase(ReferenceFixture fixture, LocalFileCase item)
    {
        ReferenceCase names = item.Item;
        string other = "other " + names.Tag;
        Action<string, string, bool> put = (path, text, warned) =>
        {
            item.LeftBytes = PutLocalFile(fixture, path, text);
            item.Left = path;
            item.Warned = warned;
        };
        switch (item.Kind)
        {
            case "stored":
                names.Own.Remove("sha256");
                put(IncomingPath(names.Zip), other, false);
                break;
            case "incoming":
            case "incoming-gone":
                put(IncomingPath(names.Zip), other, false);
                break;
            case "incoming-pdf":
                put(IncomingPath(names.Pdf), other, false);
                break;
            case "top":
                put(TopPath(names.Zip), other, false);
                break;
            case "top-pdf":
                put(TopPath(names.Pdf), other, false);
                break;
            case "organized":
            case "organized-same":
                put(TopPath(names.Pdf), names.Is("organized") ? other : item.OwnText, names.Is("organized"));
                fixture.Storage.OrganizeEvidence(fixture.Id, item.Left, "DoD Cyber Cert");
                names.Own = ReferenceRecord(names.Pdf, null);
                break;
            case "there":
                put(names.Zip, other, true);
                break;
            case "there-pdf":
                put(names.Pdf, other, true);
                break;
            case "same":
                put(names.Zip, item.OwnText, false);
                break;
            case "same-pdf":
                put(names.Pdf, item.OwnText, false);
                break;
            case "compressed":
                put(IncomingPath(names.Pdf), other, false);
                fixture.Storage.CompressEvidence(fixture.Id, item.Left);
                item.Left += ".zip";
                item.LeftBytes = File.ReadAllBytes(LocalCopyFile(fixture, item.Left));
                break;
            case "waiting":
                StoreReferencePdf(fixture, names, "other");
                item.Unnamed = other;
                break;
            case "claimed-pdf":
                PutLocalFile(fixture, names.Pdf, other);
                names.Other = ReferenceRecord(names.Pdf, Sha256(TaggedPdf(other)));
                item.OtherPath = names.Zip;
                item.OtherText = other;
                break;
            default:
                names.Other = StoreReferencePdf(fixture, names, "other");
                item.OtherPath = names.Is("taken") ? ConflictPath(names.Zip, TaggedPdf(other)) : names.Zip;
                item.OtherText = other;
                if (names.Is("gone-place"))
                    names.Other.Remove("sha256");
                break;
        }
    }

    // True when the record is at path with the hash of the file there, or with none, and that file has the PDF that says
    // text; null: no file is there. path null: there is no record.
    private static bool IsLocalFileRecord(
        ReferenceFixture fixture,
        Dictionary<string, object> record,
        string path,
        string text,
        bool hashed
    )
    {
        if (path == null || record == null)
            return path == null && record == null;
        string file = SharePath(fixture.Move, path);
        return (string)record["path"] == path
            && (string)record["filename"] == Path.GetFileName(path)
            && File.Exists(file) == (text != null)
            && (
                text == null
                || (
                    path.EndsWith(".zip", StringComparison.Ordinal)
                        ? ZipHoldsPdf(file, TaggedPdf(text))
                        : File.ReadAllBytes(file).SequenceEqual(TaggedPdf(text))
                )
            )
            && HashOf(record) == (hashed ? Sha256(File.ReadAllBytes(file)) : null);
    }

    // What is wrong with the case after the Commit; empty when nothing is.
    private static string LocalFileFault(ReferenceFixture fixture, LocalFileCase item, string[] warnings)
    {
        ReferenceCase names = item.Item;
        Dictionary<string, object> own = WrittenReference(fixture, "user-1", names.Tag),
            other = WrittenReference(fixture, "user-2", names.Tag);
        var faults = new List<string>();
        // The other user's file is where the record with no hash still is.
        string ownText = item.OwnText ?? (item.OtherPath == item.OwnPath ? item.OtherText : null);
        if (!IsLocalFileRecord(fixture, own, item.OwnPath, ownText, item.Hashed))
            faults.Add("the record is " + Json.Serialize(own));
        if (!IsLocalFileRecord(fixture, other, item.OtherPath, item.OtherText, true))
            faults.Add("the other record is " + Json.Serialize(other));
        if (item.Left != null)
        {
            // Commit moves the files of the Incoming folder to the organization folder.
            string left = LocalCopyFile(fixture, item.Left.Contains("/GOV Incoming/") ? TopPath(item.Left) : item.Left);
            if (!File.Exists(left) || !File.ReadAllBytes(left).SequenceEqual(item.LeftBytes))
                faults.Add("the local file is gone");
            if (ShareHoldsPdf(fixture.Move.Shared, TaggedPdf("other " + names.Tag)))
                faults.Add("the local file was published");
        }
        if (
            item.Unnamed != null
            && !File.Exists(SharePath(fixture.Move, ConflictPath(names.Zip, TaggedPdf(item.Unnamed))))
        )
            faults.Add("the waiting file was not stored under a name of its own");
        if (warnings.Any(warning => warning.Contains(Path.GetFileName(names.Pdf))) != item.Warned)
            faults.Add(item.Warned ? "there is no warning" : "there is a warning");
        return faults.Count == 0
            ? ""
            : "\n  " + item.Kind + " (" + names.Tag + "): " + String.Join("; ", faults.ToArray());
    }

    private static void AssertLocalFiles(
        ReferenceFixture fixture,
        List<LocalFileCase> cases,
        Dictionary<string, object> result,
        string when
    )
    {
        string[] warnings = Strings(result["completionErrors"]);
        string faults = String.Concat(cases.Select(item => LocalFileFault(fixture, item, warnings)));
        Assert(
            faults.Length == 0,
            "Each record has its own file (" + when + "):" + faults + "\n  " + Json.Serialize(warnings)
        );
    }

    // The next request has the records that the last Commit wrote.
    private static void TakeWrittenReferences(ReferenceFixture fixture, IEnumerable<LocalFileCase> cases)
    {
        foreach (LocalFileCase item in cases)
        {
            item.Item.Own = new Dictionary<string, object>(WrittenReference(fixture, "user-1", item.Item.Tag));
            if (item.Item.Other != null)
                item.Item.Other = new Dictionary<string, object>(WrittenReference(fixture, "user-2", item.Item.Tag));
        }
    }

    // Two Commits: the second one has the records that the first one wrote. first: only one, the other user's records come
    // first, and the local copy is one from before the local evidence map, whose first Commit looks at every local file. The
    // same Commit stores the own new files of other records with no hash, which get the hash (OwnNewFiles).
    private static void RunOtherLocalFiles(string parent, bool first)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, first ? "rl-first" : "rl-other", first);
        using (fixture.Storage)
        {
            List<LocalFileCase> cases = OtherLocalFiles
                .Concat(OtherWaitingFiles)
                .Select(kind => NewLocalFileCase(fixture, kind, ""))
                .ToList();
            foreach (LocalFileCase item in cases)
                PrepareLocalFileCase(fixture, item);
            PublishReferences(fixture);
            foreach (LocalFileCase item in cases)
                PutLocalFileCase(fixture, item);
            cases.AddRange(OwnNewFiles.Select(kind => NewOwnFile(fixture, kind, "")));
            if (first)
                File.Delete(LocalCopyFile(fixture, "System/workspace-evidence-map.v2"));
            Dictionary<string, object> result = PublishReferences(fixture);
            // It also takes the ZIP of the recorded Document for the one on the system folder, as before.
            foreach (LocalFileCase item in cases.Where(item => first && item.Kind == "same"))
            {
                item.Hashed = true;
                item.Left = null;
            }
            AssertLocalFiles(fixture, cases, result, first ? "first Commit of an old local copy" : "a Commit");
            if (first)
                return;
            TakeWrittenReferences(fixture, cases);
            // The record of the file that this computer committed has its hash again, so the file that Sync has not
            // recorded is looked at, as for any record with a hash.
            foreach (LocalFileCase item in cases.Where(item => item.Kind == "stored"))
                item.Warned = true;
            AssertLocalFiles(fixture, cases, PublishReferences(fixture), "the next Commit");
        }
    }

    // A record's own new file in the local copy, with its record.
    private static LocalFileCase NewOwnFile(ReferenceFixture fixture, string kind, string suffix, bool hashed = false)
    {
        LocalFileCase item = NewLocalFileCase(fixture, kind, suffix);
        ReferenceCase names = item.Item;
        string text = "new " + names.Tag,
            path = kind == "new-top" ? TopPath(names.Pdf)
            : kind == "new-in" ? IncomingPath(names.Pdf)
            : kind == "new-marked" ? ReworkRoot + "REWORK_" + Path.GetFileName(names.Pdf)
            : kind == "new-zip" || kind == "new-put" ? names.Zip
            : names.Pdf;
        if (kind == "new-zip")
            StoreReferencePdf(fixture, names, "new");
        else
            PutLocalFile(fixture, kind == "new-filed" ? TopPath(path) : path, text);
        if (kind == "new-filed")
            fixture.Storage.OrganizeEvidence(fixture.Id, TopPath(path), "DoD Cyber Cert");
        names.Own = ReferenceRecord(path, hashed ? Sha256(TaggedPdf(text)) : null);
        item.OwnPath = OrganizeCyber + Path.GetFileName(path).Replace(".zip", "") + ".zip";
        item.OwnText = text;
        item.Hashed = true;
        return item;
    }

    // Two records with no hash name one local PDF in the organization folder, and nothing on the system folder: neither gets
    // the file, and there is a warning, as nothing else would say that the file was not stored.
    // Beside: a PDF recorded there with its hash is loose on the system folder, and a ZIP of it is at that place in the
    // local copy. The record means the loose PDF, so the ZIP is not stored beside it.
    private static void RunTwoRecordsOfOneLocalFile(ReferenceFixture fixture)
    {
        ReferenceCase names = NewLocalFileCase(fixture, "both", "").Item;
        string pdf = TopPath(names.Pdf),
            zip = TopPath(names.Zip);
        names.Own = ReferenceRecord(pdf, null);
        names.Other = ReferenceRecord(zip, null);
        byte[] local = PutLocalFile(fixture, pdf, "other " + names.Tag);
        ReferenceCase beside = NewLocalFileCase(fixture, "zip-beside", "").Item;
        string besideText = "own " + beside.Tag;
        PutSharedFile(fixture, TopPath(beside.Pdf), besideText);
        beside.Own = ReferenceRecord(TopPath(beside.Pdf), Sha256(TaggedPdf(besideText)));
        byte[] besideZip = PutLocalFile(fixture, TopPath(beside.Zip), besideText);
        string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]),
            expected =  { PortableStorage.ChangedRecordedEvidenceWarning("GOV", Path.GetFileName(names.Pdf)) };
        Dictionary<string, object> own = WrittenReference(fixture, "user-1", names.Tag),
            other = WrittenReference(fixture, "user-2", names.Tag);
        Assert(
            IsLocalFileRecord(fixture, own, pdf, null, false)
                && IsLocalFileRecord(fixture, other, zip, null, false)
                && File.ReadAllBytes(LocalCopyFile(fixture, pdf)).SequenceEqual(local)
                && warnings.SequenceEqual(expected),
            "Neither of two records with no hash gets the local file: "
                + Json.Serialize(new object[] { own, other, warnings })
        );
        own = WrittenReference(fixture, "user-1", beside.Tag);
        Assert(
            IsLocalFileRecord(fixture, own, TopPath(beside.Pdf), besideText, true)
                && !File.Exists(SharePath(fixture.Move, TopPath(beside.Zip)))
                && !File.Exists(SharePath(fixture.Move, beside.Zip))
                && File.ReadAllBytes(LocalCopyFile(fixture, TopPath(beside.Zip))).SequenceEqual(besideZip),
            "The ZIP of a loose recorded PDF is not stored: " + Json.Serialize(own)
        );
    }

    // A new PDF that no Commit has stored is archived, and records with no hash name it in the Archive folder. Commit stores
    // the ZIP of every archived PDF, so there is no warning that the file was left out. taken: the system folder has another
    // file with the name, so the ZIP gets one of its own. both: two records name the PDF. The records stay as they are.
    private static void RunArchivedLocalFile(ReferenceFixture fixture)
    {
        var archived = new Dictionary<string, string>();
        foreach (string kind in new[] { "taken", "both" })
        {
            ReferenceCase names = NewLocalFileCase(fixture, kind, "Ar").Item;
            PutLocalFile(fixture, TopPath(names.Pdf), "new " + names.Tag);
            fixture.Storage.OrganizeEvidence(fixture.Id, TopPath(names.Pdf), "DoD Cyber Cert");
            string path = (string)Decode(fixture.Storage.ArchiveEvidence(fixture.Id, names.Pdf))["archived"];
            archived.Add(kind, path);
            names.Own = ReferenceRecord(path, null);
            if (kind == "both")
                names.Other = ReferenceRecord(path, null);
            else
                PutSharedFile(fixture, path + ".zip", "own " + names.Tag);
        }
        string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
        Func<string, string, string, string> stored = (kind, user, path) =>
        {
            ReferenceCase names = fixture.Cases.Single(item => item.Kind == kind);
            Dictionary<string, object> record = WrittenReference(fixture, user, names.Tag);
            return (string)record["path"] == archived[kind]
                && HashOf(record) == null
                && File.Exists(SharePath(fixture.Move, path))
                && ZipHoldsPdf(SharePath(fixture.Move, path), TaggedPdf("new " + names.Tag))
                ? ""
                : kind + " " + user + ": " + Json.Serialize(record) + "; ";
        };
        string faults =
            stored(
                "taken",
                "user-1",
                ConflictPath(archived["taken"] + ".zip", TaggedPdf("new " + fixture.Cases[0].Tag))
            )
            + stored("both", "user-1", archived["both"] + ".zip")
            + stored("both", "user-2", archived["both"] + ".zip");
        Assert(
            faults.Length == 0 && warnings.Length == 0,
            "An archived new PDF is stored with no warning: " + faults + Json.Serialize(warnings)
        );
    }

    // The ZIP that Add User stored for a record with no hash was changed since. It is not taken for the record's file: the
    // Commit is refused, and nothing is stored.
    private static void RunLocalFileChanged(ReferenceFixture fixture)
    {
        ReferenceCase names = NewLocalFileCase(fixture, "changed", "").Item;
        names.Own = StoreReferencePdf(fixture, names, "new");
        names.Own.Remove("sha256");
        File.WriteAllBytes(
            LocalEvidenceFile(fixture.Storage, fixture.Id, names.Zip),
            TimestampedEvidenceZip(Path.GetFileName(names.Pdf), TaggedPdf("other " + names.Tag), 9)
        );
        string refused = RefusalMessage(() => PublishReferences(fixture));
        Assert(
            refused != null
                && refused.Contains("A locally prepared evidence file changed before Commit.")
                && WrittenReference(fixture, "user-1", names.Tag) == null
                && !ShareHoldsPdf(fixture.Move.Shared, TaggedPdf("other " + names.Tag)),
            "A changed waiting file is not taken: " + refused
        );
    }

    // A Commit of a new file stops, and the same request is sent again. At compression-source-delete the ZIP is there and
    // nothing else knows it: the PDF is gone, and the local evidence map has no entry yet. reopened: the system is opened
    // before, which ends the interrupted compression and moves the files of the Incoming folder. The record gives no hash,
    // or that of the PDF.
    private static void RunLocalFileStops(string parent)
    {
        string[][] cases =
        {
            new[] { "new-top", "compression-source-delete" },
            new[] { "new-top", "publication-evidence-copy" },
            new[] { "new-in", "compression-source-delete", "reopened" },
            new[] { "new-top", "compression-source-delete", "hash" },
            new[] { "new-in", "compression-source-delete", "hash", "reopened" },
            new[] { "new", "compression-source-delete", "hash", "reopened" },
        };
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-stop", false);
        using (fixture.Storage)
        {
            PublishReferences(fixture);
            string faults = "";
            for (int index = 0; index < cases.Length; index++)
            {
                LocalFileCase item = NewOwnFile(
                    fixture,
                    cases[index][0],
                    "S" + (char)('a' + index),
                    cases[index].Contains("hash")
                );
                string fault = LocalFileStopFault(fixture, item, cases[index][1], cases[index].Contains("reopened"));
                if (fault.Length > 0)
                    faults += fault + " (" + String.Join(", ", cases[index]) + ")";
                fixture.Cases.Remove(item.Item);
            }
            Assert(faults.Length == 0, "A Commit of a new file is finished when it is sent again:" + faults);
        }
    }

    private static string LocalFileStopFault(ReferenceFixture fixture, LocalFileCase item, string stop, bool reopened)
    {
        byte[] request = ReferenceRequest(fixture);
        bool stopped = false;
        string again = null;
        Dictionary<string, object> result = null;
        WithReferenceStages(
            stage =>
            {
                if (stage != stop || stopped)
                    return;
                stopped = true;
                throw new IOException("Synthetic stop");
            },
            () =>
            {
                RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.Id, request));
                if (reopened)
                    fixture.Storage.LocalWorkspaceInfo(fixture.Id);
                again = RefusalMessage(() => result = Decode(fixture.Storage.PublishWorkspace(fixture.Id, request)));
            }
        );
        return !stopped ? "\n  " + item.Kind + " did not stop"
            : again != null ? "\n  " + item.Kind + ": " + again
            : LocalFileFault(fixture, item, Strings(result["completionErrors"]));
    }

    // New PDFs, recorded with no hash, whose names a ZIP on the system folder has. Plain, Moved, Old: the ZIP leaves the
    // name at this Commit, as a waiting move or as an old copy that waits to be removed. The record would then name no file,
    // so the PDF is stored under a name of its own. Kept: the ZIP stays, so the PDF is left out with the warning. Plain is
    // in a Commit that does not stop. The others are in one that stops once the records are written and the ZIPs are gone;
    // then the kept ZIP is removed by hand. That name is free when the same request is sent again, but the Commit decides
    // as the stopped one did, and is finished.
    private static void RunLocalFileOfMovedName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rl-held");
        using (fixture.Storage)
        {
            string plain = OrganizeCyber + ReworkPdfName("Plain"),
                moved = OrganizeCyber + ReworkPdfName("Moved"),
                old = OrganizeCyber + ReworkPdfName("Old"),
                kept = OrganizeCyber + ReworkPdfName("Kept");
            foreach (string pdf in new[] { plain, moved, old, kept })
                AddSharedFile(fixture, pdf + ".zip", "first " + pdf);
            Action<string> queue = pdf =>
                Assert(
                    Equals(Organize(fixture, pdf + ".zip", "DTA Training")["queued"], true),
                    "The ZIP waits to be moved: " + pdf
                );
            Action<string> put = pdf =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LocalOrganizationFile(fixture, pdf)));
                File.WriteAllBytes(LocalOrganizationFile(fixture, pdf), TaggedPdf("new " + pdf));
                RecordFile(fixture, pdf, null);
            };
            Func<Dictionary<string, object>, string[]> left = answer =>
                Strings(answer["completionErrors"]).Where(warning => warning.Contains("no longer matches")).ToArray();
            queue(old);
            using (new FileStream(SharePath(fixture, old + ".zip"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Publish(fixture);
                queue(plain);
                put(plain);
                string[] warnings = left(Publish(fixture));
                Assert(warnings.Length == 0, "No PDF is left out: " + Json.Serialize(warnings));
                AssertStoredBesideMoved(fixture, new[] { plain }, "no stop");
                fixture.Revision--;
                Publish(fixture);
                AssertStoredBesideMoved(fixture, new[] { plain }, "answer lost");
            }
            Assert(File.Exists(SharePath(fixture, old + ".zip")), "The old copy waits to be removed.");
            fixture.Artifacts.Clear();
            queue(moved);
            foreach (string pdf in new[] { moved, old, kept })
                put(pdf);
            // The routes do not refuse the PDFs that Commit takes for their records (RefuseWaitingUnderRecordedName).
            string[] hidden = new[] { moved, old, kept }
                .Where(pdf =>
                    (bool)InvokePrivate(
                        fixture.Storage,
                        "HidesFileWithoutHash",
                        fixture.SystemId,
                        pdf,
                        LocalOrganizationFile(fixture, pdf)
                    )
                )
                .ToArray();
            Assert(hidden.SequenceEqual(new[] { kept }), "Only the PDF left out is refused: " + Json.Serialize(hidden));
            string stopped = PublishStoppedAt(fixture, "move-retire-map-written");
            Assert(stopped != null && stopped.Contains("Synthetic stop"), "The Commit stops: " + stopped);
            AssertStoredBesideMoved(fixture, new[] { moved, old }, "stopped", kept);
            File.Delete(SharePath(fixture, kept + ".zip"));
            fixture.Revision--;
            Dictionary<string, object> result = null;
            string refused = RefusalMessage(() => result = Publish(fixture));
            Assert(refused == null, "The Commit is finished: " + refused);
            AssertStoredBesideMoved(fixture, new[] { moved, old }, "sent again", kept);
            Assert(
                left(result)
                    .SequenceEqual(
                        new[] { PortableStorage.ChangedRecordedEvidenceWarning("GOV", Path.GetFileName(kept)) }
                    ),
                "Only the PDF that was left out has the warning: " + Json.Serialize(result["completionErrors"])
            );
        }
    }

    // New PDFs, recorded with no hash, whose names ZIPs have that wait to be moved. The Commit stores each PDF under a name
    // of its own, but leaves the moves for review, as other files have the new names. The ZIPs then keep their names. The
    // same request still gives the records the new files when it is sent again: after a stop before the records file is
    // written, after a stop behind that, and after a lost answer. Bare: no record names the ZIP. Named: one with no hash does.
    // Hashed: this computer stored the ZIP, so its record gives the hash, and Sync filed the PDF.
    private static void RunLocalFileOfReviewedMove(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rl-review");
        using (fixture.Storage)
        {
            string named = OrganizeCyber + ReworkPdfName("Named") + ".zip",
                hashed = (string)CommitDocument(fixture, "Hashed")["path"],
                bare = OrganizeCyber + ReworkPdfName("Bare") + ".zip";
            string[] zips = { hashed, named, bare };
            AddSharedFile(fixture, named, "first " + named);
            AddSharedFile(fixture, bare, "first " + bare);
            RecordFile(fixture, named, null);
            Publish(fixture);
            string[] first = zips.Select(zip => SharedSha256(fixture, zip)).ToArray(),
                pdfs = zips.Select(zip => zip.Substring(0, zip.Length - ".zip".Length)).ToArray();
            for (int index = 0; index < zips.Length; index++)
            {
                string target = (string)Organize(fixture, zips[index], "DTA Training")["organized"],
                    put = index == 0 ? TopPath(pdfs[index]) : pdfs[index],
                    local = LocalOrganizationFile(fixture, put);
                if (index < 2)
                    PointArtifact(fixture.Artifacts[index], target);
                AddSharedFile(fixture, target, "somebody else's " + target);
                Directory.CreateDirectory(Path.GetDirectoryName(local));
                File.WriteAllBytes(local, TaggedPdf("new " + pdfs[index]));
                if (index == 0)
                    fixture.Storage.OrganizeEvidence(fixture.SystemId, put, "DoD Cyber Cert");
            }
            foreach (string pdf in pdfs)
                RecordFile(fixture, pdf, null);
            string[] stored = pdfs.Select(pdf => ConflictPath(pdf + ".zip", TaggedPdf("new " + pdf))).ToArray();
            string faults = "";
            foreach (
                string stop in new[] { "publication-evidence-verified", "publication-manifest-committed", null, null }
            )
            {
                string answer = PublishStoppedAt(fixture, stop);
                fixture.Revision--;
                string[] paths = ReadOnlyPaths(fixture);
                if (
                    stop == "publication-evidence-verified"
                        ? answer == null || !answer.Contains("Synthetic stop")
                        : (stop == null ? answer != null : answer == null || !answer.Contains("Synthetic stop"))
                            || !paths.SequenceEqual(new[] { hashed, named }.Concat(stored))
                            || !zips.Select(zip => SharedSha256(fixture, zip)).SequenceEqual(first)
                            || !stored
                                .Select((path, index) =>
                                    File.Exists(SharePath(fixture, path))
                                    && ZipHoldsPdf(SharePath(fixture, path), TaggedPdf("new " + pdfs[index]))
                                )
                                .All(right => right)
                )
                    faults += "\n  " + (stop ?? "no stop") + ": " + Json.Serialize(new object[] { answer, paths });
            }
            Assert(faults.Length == 0, "The records have their new files when the Commit is sent again:" + faults);
            Assert(zips.All(zip => ReviewOf(fixture, zip) != null), "The moves are left for review.");
        }
    }

    // The records of pdfs have the new files, under names of their own. The one of kept, which comes last, stays at its
    // PDF's name, and that PDF is in the local copy only.
    private static void AssertStoredBesideMoved(MoveFixture fixture, string[] pdfs, string when, params string[] kept)
    {
        string[] paths = ReadOnlyPaths(fixture),
            stored = pdfs.Select(pdf => ConflictPath(pdf + ".zip", TaggedPdf("new " + pdf))).ToArray();
        Assert(
            paths.SequenceEqual(stored.Concat(kept))
                && stored
                    .Select((path, index) =>
                        File.Exists(SharePath(fixture, path))
                        && ZipHoldsPdf(SharePath(fixture, path), TaggedPdf("new " + pdfs[index]))
                        && !File.Exists(SharePath(fixture, pdfs[index] + ".zip"))
                    )
                    .All(right => right)
                && kept.All(pdf =>
                    !ShareHoldsPdf(fixture.Shared, TaggedPdf("new " + pdf))
                    && File.ReadAllBytes(LocalOrganizationFile(fixture, pdf)).SequenceEqual(TaggedPdf("new " + pdf))
                ),
            "Each record names a file after its name's ZIP is moved away ("
                + when
                + "): "
                + Json.Serialize(paths)
                + "\n"
                + ShareSnapshot(fixture)
        );
    }

    // A file in the Incoming folder that has the name of a record with no hash is no work for Commit, so a Commit with no
    // change looks at nothing. It is looked at for a record that gives a hash, or that names the file there.
    private static void RunLocalFileFastPath(ReferenceFixture fixture)
    {
        LocalFileCase item = NewLocalFileCase(fixture, "incoming", "");
        PrepareLocalFileCase(fixture, item);
        PublishReferences(fixture);
        PutLocalFileCase(fixture, item);
        Dictionary<string, object> result = Decode(
                fixture.Storage.PublishWorkspace(fixture.Id, UneditedReferenceRequest(fixture))
            ),
            user = new Dictionary<string, object>
            {
                { "organization", "GOV" },
                { "artifacts", new object[] { item.Item.Own } },
            },
            database = new Dictionary<string, object> { { "users", new object[] { user } } };
        Func<bool> looks = () =>
            (bool)InvokePrivate(
                null,
                "HasUnindexedAssociatedLocalEvidence",
                fixture.Storage.LocalWorkspacePath(fixture.Id),
                database
            );
        bool bare = looks();
        item.Item.Own["sha256"] = Sha256(TaggedPdf("any"));
        bool hashed = looks();
        item.Item.Own.Remove("sha256");
        PointArtifact(item.Item.Own, item.Left);
        Assert(
            Equals(result["evidenceFastPath"], true) && Equals(result["unchanged"], true) && !bare && hashed && looks(),
            "Commit looks only at a file that can be the record's: "
                + Json.Serialize(new[] { result["evidenceFastPath"], bare, hashed, looks() })
        );
    }

    // The routes that move a file, asked for the recorded file by its name while another file has that name in the local
    // copy: with no hash in the record they refuse as they do with one, so the record is never pointed at the other file.
    // moved: the recorded file gets that name at the next Commit.
    private static void RunLocalFileRoutes(ReferenceFixture fixture)
    {
        LocalFileCase other = NewLocalFileCase(fixture, "there", ""),
            same = NewLocalFileCase(fixture, "same", ""),
            moved = NewLocalFileCase(fixture, "moved", "");
        foreach (LocalFileCase item in new[] { other, same, moved })
            PrepareLocalFileCase(fixture, item);
        PublishReferences(fixture);
        foreach (LocalFileCase item in new[] { other, same })
            PutLocalFileCase(fixture, item);
        string waits = (string)Decode(RenameReference(fixture, moved.Item))["renamed"];
        PointArtifact(moved.Item.Own, waits);
        fixture.Storage.SaveSystemState(fixture.Id, ReferenceRequest(fixture));
        byte[] put = PutLocalFile(fixture, waits, "other " + moved.Item.Tag);
        string expected = "InvalidDataException: " + PortableStorage.WaitingUnderRecordedName(other.Item.Zip, false);
        string[] answers =
        {
            RefusalMessage(() => RenameReference(fixture, other.Item)),
            RefusalMessage(() => fixture.Storage.OrganizeEvidence(fixture.Id, other.Item.Zip, "DTA Training")),
            RefusalMessage(() => fixture.Storage.ArchiveEvidence(fixture.Id, other.Item.Zip)),
        };
        Assert(
            answers.All(answer => answer == expected)
                && File.ReadAllBytes(LocalCopyFile(fixture, other.Left)).SequenceEqual(other.LeftBytes),
            "The recorded file is not taken for the one in the local copy: " + Json.Serialize(answers)
        );
        string renamed = RefusalMessage(() => RenameReference(fixture, same.Item)),
            again = RefusalMessage(() => fixture.Storage.OrganizeEvidence(fixture.Id, waits, "DTA Training"));
        Assert(renamed == null, "A local copy of the recorded Document is renamed: " + renamed);
        Assert(
            again == "InvalidDataException: " + PortableStorage.WaitingUnderRecordedName(waits, false)
                && File.ReadAllBytes(LocalCopyFile(fixture, waits)).SequenceEqual(put),
            "A recorded file that waits to be renamed is not taken for the one in the local copy: " + again
        );
    }

    // A waiting file that has the name of a recorded one is deleted in the local copy. The record with no hash stays when
    // the system folder has a file at its path, a ZIP (waiting) or a loose PDF (loose). Else it is removed, as its file is
    // nowhere: gone; also when only the other form of the name is there, which is another file (zip-loose: the record names
    // the ZIP; pdf-zip: the PDF), unless the record was committed like that (sent-zip).
    private static void RunLocalFileGone(ReferenceFixture fixture)
    {
        Func<string, LocalFileCase> prepare = kind =>
        {
            LocalFileCase item = NewLocalFileCase(fixture, kind, "");
            if (!item.Item.Is("zip-loose", "pdf-zip", "sent-zip"))
            {
                PrepareLocalFileCase(fixture, item);
                return item;
            }
            bool zip = kind == "zip-loose";
            item.OwnPath = zip ? item.Item.Zip : item.Item.Pdf;
            item.Item.Own = ReferenceRecord(item.OwnPath, null);
            PutSharedFile(fixture, zip ? item.Item.Pdf : item.Item.Zip, "own " + item.Item.Tag);
            return item;
        };
        LocalFileCase sent = prepare("sent-zip");
        PublishReferences(fixture);
        LocalFileCase[] cases = new[] { "waiting", "loose", "gone", "zip-loose", "pdf-zip" }
            .Select(prepare)
            .Concat(new[] { sent })
            .ToArray();
        foreach (LocalFileCase item in cases)
        {
            StoreReferencePdf(fixture, item.Item, "other");
            File.Delete(LocalEvidenceFile(fixture.Storage, fixture.Id, item.Item.Zip));
        }
        string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
        Dictionary<string, object>[] records = cases
            .Select(item => WrittenReference(fixture, "user-1", item.Item.Tag))
            .ToArray();
        Assert(
            cases
                .Take(2)
                .Select((item, index) => IsLocalFileRecord(fixture, records[index], item.OwnPath, item.OwnText, false))
                .All(right => right)
                && records.Skip(2).Take(3).All(record => record == null)
                && IsLocalFileRecord(fixture, records[5], sent.OwnPath, null, false)
                && warnings.Length == cases.Length,
            "Only the record whose file is nowhere is removed: " + Json.Serialize(new object[] { records, warnings })
        );
    }

    // The published index has an entry for the new name of each moved file. It is marked as recovered when nothing proves
    // the hash: this computer has no receipt for the file, and no record gives its hash. Receipt: this computer committed
    // the file, and no record names it any more. Reviewed: the move was left for review and tried again. Zipped: the record
    // gives the hash of the PDF in the ZIP. Unnamed: no record names the file.
    private static void RunMoveIndexEntries(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rl-index");
        using (fixture.Storage)
        {
            Dictionary<string, object> receipt = CommitDocument(fixture, "Receipt");
            fixture.Artifacts.Remove(receipt);
            var sources = new Dictionary<string, string> { { "Receipt", (string)receipt["path"] } };
            foreach (string tag in new[] { "Bare", "Reviewed", "Hashed", "Zipped", "Unnamed" })
            {
                string path = OrganizeCyber + ReworkPdfName(tag) + ".zip";
                sources[tag] = path;
                byte[] zip = AddSharedFile(fixture, path, "moved " + tag);
                if (tag != "Unnamed")
                    RecordFile(
                        fixture,
                        path,
                        tag == "Hashed" ? Sha256(zip)
                            : tag == "Zipped" ? Sha256(TaggedPdf("moved " + tag))
                            : null
                    );
            }
            Publish(fixture);
            var targets = new Dictionary<string, string>();
            foreach (string tag in sources.Keys)
            {
                Dictionary<string, object> answer = Organize(fixture, sources[tag], "DTA Training");
                targets[tag] = (string)answer["organized"];
                Assert(Equals(answer["queued"], true), tag + " waits for Commit: " + Json.Serialize(answer));
                if (tag != "Unnamed" && tag != "Receipt")
                    PointArtifact(fixture.Artifacts.Single(item => (string)item["path"] == sources[tag]), targets[tag]);
            }
            AddSharedFile(fixture, targets["Reviewed"], "somebody else's");
            Publish(fixture);
            Assert(ReviewOf(fixture, sources["Reviewed"]) != null, "The move is left for review.");
            File.Delete(SharePath(fixture, targets["Reviewed"]));
            PostReview(fixture, "retry", sources["Reviewed"], sources["Reviewed"]);
            Publish(fixture);
            var index =
                (Dictionary<string, Dictionary<string, object>>)
                    typeof(PortableStorage)
                        .GetMethod(
                            "LoadPublishedEvidence",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        )
                        .Invoke(fixture.Storage, new object[] { fixture.Shared, "GOV", null });
            string[] marked = targets
                .Where(item => index.ContainsKey(item.Value) && index[item.Value].ContainsKey("recovered"))
                .Select(item => item.Key)
                .OrderBy(tag => tag, StringComparer.Ordinal)
                .ToArray();
            Assert(
                targets.All(item => index.ContainsKey(item.Value) && File.Exists(SharePath(fixture, item.Value)))
                    && marked.SequenceEqual(new[] { "Bare", "Reviewed", "Unnamed" }),
                "Only moves with an unproven hash are marked: " + String.Join(", ", marked)
            );
        }
    }

    // An archived file was changed on the system folder, so Commit uploads the local copy. A record with no hash gets that
    // copy's hash when it is the only one with the name. Two such records get none, also when the Commit stops after the move
    // has left the ledger and the same request is sent again.
    private static void RunMovedNamesOfTwoRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rl-moved");
        using (fixture.Storage)
        {
            var archived = new Dictionary<string, string>();
            foreach (string tag in new[] { "Two", "One" })
            {
                Dictionary<string, object> record = CommitDocument(fixture, tag);
                archived[tag] = ArchivePath(fixture, record);
            }
            foreach (Dictionary<string, object> record in fixture.Artifacts.ToArray())
            {
                string source = (string)record["path"],
                    target = ArchivePath(fixture, record);
                Queue(fixture, source, target, "archive", null);
                record.Remove("sha256");
                PointArtifact(record, target);
                if (target == archived["Two"])
                    RecordFile(fixture, target, null);
                AddSharedFile(fixture, source, "changed by hand " + target);
            }
            Func<string, string[]> hashes = tag =>
                ((object[])Decode(fixture.Storage.ReadManifest(fixture.SystemId))["users"])
                    .Cast<Dictionary<string, object>>()
                    .SelectMany(user => ((object[])user["artifacts"]).Cast<Dictionary<string, object>>())
                    .Where(record => (string)record["path"] == archived[tag])
                    .Select(record => HashOf(record) ?? "none")
                    .ToArray();
            string stopped = PublishStoppedAt(fixture, "publication-local-finalize");
            string[] two = hashes("Two"),
                one = hashes("One");
            fixture.Revision--;
            string again = RefusalMessage(() => Publish(fixture));
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && again == null
                    && two.SequenceEqual(new[] { "none", "none" })
                    && one.SequenceEqual(new[] { SharedSha256(fixture, archived["One"]) })
                    && hashes("Two").SequenceEqual(two)
                    && hashes("One").SequenceEqual(one),
                "Only the one record of a moved file gets its hash: "
                    + Json.Serialize(new object[] { stopped, again, two, one, hashes("Two"), hashes("One") })
            );
        }
    }
}
