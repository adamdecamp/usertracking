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
        RunOtherLocalFiles(parent);
        MoveFixture moves = NewMoveFixture(parent, "rl-moves");
        using (moves.Storage)
            foreach (
                Action<MoveFixture> test in new Action<MoveFixture>[]
                {
                    RunLocalFileOfMovedName,
                    RunLocalFileOfReviewedMove,
                    RunCommittedMoves,
                }
            )
            {
                test(moves);
                // The next one has records of its own.
                moves.Artifacts.Clear();
            }
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-few", false);
        using (fixture.Storage)
            foreach (
                Action<ReferenceFixture> test in new Action<ReferenceFixture>[]
                {
                    RunTwoRecordsOfOneLocalFile,
                    RunLocalFileGone,
                    RunLocalFileStops,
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
        bool pdf =
            item.Kind.EndsWith("-pdf", StringComparison.Ordinal) || names.Is("loose", "organized", "organized-same");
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

    // Some of the kinds whose local files a Commit stores or takes: these get new records, so the first Commit of an old
    // local copy finds new files. The other such kinds have only files there that were committed before.
    private static readonly string[] FirstCommitFiles = { "stored", "taken", "gone-place", "claimed-pdf" };

    // Three Commits. The first one also stores the own new files of other records with no hash, which get the hash
    // (OwnNewFiles). The second one has the records that the first one wrote. The third one is the first Commit of an old
    // local copy, one from before the local evidence map, which looks at every local file: those the others left, and the
    // ones of more records (FirstCommitFiles and one new-zip). The other user's records come first there.
    private static void RunOtherLocalFiles(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-other", false);
        using (fixture.Storage)
        {
            Func<string[], string, List<LocalFileCase>> prepare = (kinds, suffix) =>
            {
                List<LocalFileCase> items = kinds.Select(kind => NewLocalFileCase(fixture, kind, suffix)).ToList();
                foreach (LocalFileCase item in items)
                    PrepareLocalFileCase(fixture, item);
                return items;
            };
            List<LocalFileCase> first = prepare(FirstCommitFiles, "Fi"),
                cases = prepare(OtherLocalFiles.Concat(OtherWaitingFiles).ToArray(), "");
            PublishReferences(fixture);
            foreach (LocalFileCase item in cases)
                PutLocalFileCase(fixture, item);
            cases.AddRange(OwnNewFiles.Select(kind => NewOwnFile(fixture, kind, "")));
            AssertLocalFiles(fixture, cases, PublishReferences(fixture), "a Commit");
            TakeWrittenReferences(fixture, cases);
            // The record of the file that this computer committed has its hash again, so the file that Sync has not
            // recorded is looked at, as for any record with a hash.
            LocalFileCase stored = cases.Single(item => item.Kind == "stored");
            stored.Warned = true;
            AssertLocalFiles(fixture, cases, PublishReferences(fixture), "the next Commit");
            // The first Commit of an old local copy stores such a file with no record.
            File.Delete(LocalCopyFile(fixture, TopPath(stored.Left)));
            cases.Remove(stored);
            fixture.Cases.Remove(stored.Item);
            foreach (LocalFileCase item in first)
                PutLocalFileCase(fixture, item);
            cases.AddRange(first);
            cases.Add(NewOwnFile(fixture, "new-zip", "Fi"));
            File.Delete(LocalCopyFile(fixture, "System/workspace-evidence-map.v2"));
            fixture.OtherFirst = true;
            Dictionary<string, object> result = PublishReferences(fixture);
            // It also takes the ZIP of the recorded Document for the one on the system folder, as before.
            foreach (LocalFileCase item in cases.Where(item => item.Kind == "same"))
            {
                item.Hashed = true;
                item.Left = null;
            }
            AssertLocalFiles(fixture, cases, result, "first Commit of an old local copy");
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
    // The same Commit stores archived PDFs (PrepareArchivedLocalFiles), and sent-zip, a record that RunLocalFileGone uses
    // next.
    private static void RunTwoRecordsOfOneLocalFile(ReferenceFixture fixture)
    {
        PrepareLocalNameCase(fixture, "sent-zip");
        Dictionary<string, string> archived = PrepareArchivedLocalFiles(fixture);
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
        AssertArchivedLocalFiles(fixture, archived);
    }

    // A new PDF that no Commit has stored is archived, and records with no hash name it in the Archive folder. Commit stores
    // the ZIP of every archived PDF, so there is no warning that the file was left out. taken: the system folder has another
    // file with the name, so the ZIP gets one of its own. twice: two records name the PDF. The records stay as they are.
    // Returns the archived path of each.
    private static Dictionary<string, string> PrepareArchivedLocalFiles(ReferenceFixture fixture)
    {
        var archived = new Dictionary<string, string>();
        foreach (string kind in new[] { "taken", "twice" })
        {
            ReferenceCase names = NewLocalFileCase(fixture, kind, "Ar").Item;
            PutLocalFile(fixture, TopPath(names.Pdf), "new " + names.Tag);
            fixture.Storage.OrganizeEvidence(fixture.Id, TopPath(names.Pdf), "DoD Cyber Cert");
            string path = (string)Decode(fixture.Storage.ArchiveEvidence(fixture.Id, names.Pdf))["archived"];
            archived.Add(kind, path);
            names.Own = ReferenceRecord(path, null);
            if (kind == "twice")
                names.Other = ReferenceRecord(path, null);
            else
                PutSharedFile(fixture, path + ".zip", "own " + names.Tag);
        }
        return archived;
    }

    private static void AssertArchivedLocalFiles(ReferenceFixture fixture, Dictionary<string, string> archived)
    {
        Func<string, string, string, string> stored = (kind, user, path) =>
        {
            ReferenceCase names = fixture.Cases.Single(item => item.Kind == kind);
            Dictionary<string, object> record = WrittenReference(fixture, user, names.Tag);
            return
                (string)record["path"] == archived[kind]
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
                ConflictPath(
                    archived["taken"] + ".zip",
                    TaggedPdf("new " + fixture.Cases.Single(item => item.Kind == "taken").Tag)
                )
            )
            + stored("twice", "user-1", archived["twice"] + ".zip")
            + stored("twice", "user-2", archived["twice"] + ".zip");
        Assert(faults.Length == 0, "An archived new PDF is stored: " + faults);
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

    // A Commit of new files stops at each of the stop points in turn, and the same request is sent again each time. At
    // compression-source-delete the ZIP of the next file is there and nothing else knows it: the PDF is gone, and the local
    // evidence map has no entry yet. reopened: the system is opened each time before the request is sent again, which ends
    // the interrupted compression and moves the files of the Incoming folder. A record gives no hash, or that of the PDF
    // (hash).
    private static void RunLocalFileStops(ReferenceFixture fixture)
    {
        const string deleted = "compression-source-delete";
        string faults =
            LocalFileStopFault(
                fixture,
                new[] { NewOwnFile(fixture, "new-top", "Sa"), NewOwnFile(fixture, "new-top", "Sb", true) },
                new[] { deleted, deleted, "publication-evidence-copy" },
                false
            )
            + LocalFileStopFault(
                fixture,
                new[]
                {
                    NewOwnFile(fixture, "new-in", "Sc"),
                    NewOwnFile(fixture, "new-in", "Sd", true),
                    NewOwnFile(fixture, "new", "Se", true),
                },
                new[] { deleted, deleted, deleted },
                true
            );
        Assert(faults.Length == 0, "A Commit of new files is finished when it is sent again:" + faults);
    }

    private static string LocalFileStopFault(
        ReferenceFixture fixture,
        LocalFileCase[] items,
        string[] stops,
        bool reopened
    )
    {
        fixture.Cases = items.Select(item => item.Item).ToList();
        byte[] request = ReferenceRequest(fixture);
        for (int index = 0; index < stops.Length; index++)
        {
            string answer = null;
            WithReferenceStages(
                stage =>
                {
                    if (stage == stops[index])
                        throw new IOException("Synthetic stop");
                },
                () => answer = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.Id, request))
            );
            int left = Directory
                .GetFiles(LocalCopyFile(fixture, ReworkRoot), "*.pdf", SearchOption.AllDirectories)
                .Length;
            if (answer == null || !answer.Contains("Synthetic stop") || left != Math.Max(0, items.Length - index - 1))
                return "\n  stop " + index + " with " + left + " PDFs left: " + answer;
            // A Commit of this record alone would look at its ZIP as well.
            bool looks = index >= items.Length || LooksAtLocalFiles(fixture, items[index].Item.Own);
            if (reopened)
            {
                fixture.Storage.LocalWorkspaceInfo(fixture.Id);
                looks = looks && LooksAtLocalFiles(fixture, items[index].Item.Own);
            }
            if (!looks)
                return "\n  stop " + index + ": a Commit does not look at the ZIP";
        }
        Dictionary<string, object> result = null;
        string again = RefusalMessage(() => result = Decode(fixture.Storage.PublishWorkspace(fixture.Id, request)));
        if (again != null)
            return "\n  sent again: " + again;
        string[] warnings = Strings(result["completionErrors"]);
        return String.Concat(items.Select(item => LocalFileFault(fixture, item, warnings)));
    }

    // New PDFs, recorded with no hash, whose names a ZIP on the system folder has. Plain, Moved, Old: the ZIP leaves the
    // name at this Commit, as a waiting move or as an old copy that waits to be removed. The record would then name no file,
    // so the PDF is stored under a name of its own. Kept: the ZIP stays, so the PDF is left out with the warning. Plain is
    // in a Commit that does not stop. The others are in one that stops once the records are written and the ZIPs are gone;
    // then the kept ZIP is removed by hand. That name is free when the same request is sent again, but the Commit decides
    // as the stopped one did, and is finished.
    private static void RunLocalFileOfMovedName(MoveFixture fixture)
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
            queue(plain);
            put(plain);
            string[] warnings = left(Publish(fixture));
            Assert(warnings.Length == 0, "No PDF is left out: " + Json.Serialize(warnings));
            AssertStoredBesideMoved(fixture, new[] { plain }, "no stop");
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
                .SequenceEqual(new[] { PortableStorage.ChangedRecordedEvidenceWarning("GOV", Path.GetFileName(kept)) }),
            "Only the PDF that was left out has the warning: " + Json.Serialize(result["completionErrors"])
        );
    }

    // New PDFs, recorded with no hash, whose names ZIPs have that wait to be moved. The Commit stores each PDF under a name
    // of its own, but leaves the moves for review, as other files have the new names. The ZIPs then keep their names. The
    // same request still gives the records the new files when it is sent again: after a stop before the records file is
    // written, after a stop behind that, and after a lost answer. Bare: no record names the ZIP. Named: one with no hash does.
    // Hashed: this computer stored the ZIP, so its record gives the hash, and Sync filed the PDF.
    private static void RunLocalFileOfReviewedMove(MoveFixture fixture)
    {
        string named = OrganizeCyber + ReworkPdfName("NamedLeft") + ".zip",
            bare = OrganizeCyber + ReworkPdfName("BareLeft") + ".zip";
        AddSharedFile(fixture, named, "first " + named);
        AddSharedFile(fixture, bare, "first " + bare);
        string hashed = (string)StoreDocument(fixture, "HashedLeft")["path"];
        string[] zips = { hashed, named, bare };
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
        foreach (string stop in new[] { "publication-evidence-verified", "publication-manifest-committed", null, null })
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
                            .Select(
                                (path, index) =>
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

    // The records of pdfs have the new files, under names of their own. The one of kept, which comes last, stays at its
    // PDF's name, and that PDF is in the local copy only.
    private static void AssertStoredBesideMoved(MoveFixture fixture, string[] pdfs, string when, params string[] kept)
    {
        string[] paths = ReadOnlyPaths(fixture),
            stored = pdfs.Select(pdf => ConflictPath(pdf + ".zip", TaggedPdf("new " + pdf))).ToArray();
        Assert(
            paths.SequenceEqual(stored.Concat(kept))
                && stored
                    .Select(
                        (path, index) =>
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

    // True when a Commit with this record alone looks at the local files, although no record changed.
    private static bool LooksAtLocalFiles(ReferenceFixture fixture, Dictionary<string, object> record)
    {
        var user = new Dictionary<string, object>
        {
            { "organization", "GOV" },
            { "artifacts", new object[] { record } },
        };
        return (bool)InvokePrivate(
            null,
            "HasUnindexedAssociatedLocalEvidence",
            fixture.Storage.LocalWorkspacePath(fixture.Id),
            new Dictionary<string, object> { { "users", new object[] { user } } }
        );
    }

    // A file in the Incoming folder that has the name of a record with no hash is no work for Commit, so a Commit with no
    // change looks at nothing. It is looked at for a record that gives a hash, or that names the file there. The records in
    // the fixture are the committed ones, and item's file is not in the local copy yet.
    private static void AssertLocalFileFastPath(ReferenceFixture fixture, LocalFileCase item)
    {
        PutLocalFileCase(fixture, item);
        Dictionary<string, object> result = Decode(
            fixture.Storage.PublishWorkspace(fixture.Id, UneditedReferenceRequest(fixture))
        );
        Func<bool> looks = () => LooksAtLocalFiles(fixture, item.Item.Own);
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
            moved = NewLocalFileCase(fixture, "moved", ""),
            incoming = NewLocalFileCase(fixture, "incoming", "");
        foreach (LocalFileCase item in new[] { other, same, moved, incoming })
            PrepareLocalFileCase(fixture, item);
        PublishReferences(fixture);
        AssertLocalFileFastPath(fixture, incoming);
        fixture.Cases.Remove(incoming.Item);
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

    // Also for a record whose name only the other form has on the system folder: a loose PDF for a ZIP (zip-loose), or a ZIP
    // for a PDF.
    private static LocalFileCase PrepareLocalNameCase(ReferenceFixture fixture, string kind)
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
    }

    // A waiting file that has the name of a recorded one is deleted in the local copy. The record with no hash stays when
    // the system folder has a file at its path, a ZIP (waiting) or a loose PDF (loose). Else it is removed, as its file is
    // nowhere: gone; also when only the other form of the name is there, which is another file (zip-loose: the record names
    // the ZIP; pdf-zip: the PDF), unless the record was committed like that (sent-zip, in RunTwoRecordsOfOneLocalFile).
    private static void RunLocalFileGone(ReferenceFixture fixture)
    {
        LocalFileCase[] cases = new[] { "waiting", "loose", "gone", "zip-loose", "pdf-zip", "sent-zip" }
            .Select(kind => PrepareLocalNameCase(fixture, kind))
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
                && IsLocalFileRecord(fixture, records[5], cases[5].OwnPath, null, false)
                && warnings.Length == cases.Length,
            "Only the record whose file is nowhere is removed: " + Json.Serialize(new object[] { records, warnings })
        );
    }

    // As Add User stores a chosen PDF, with its record, for the next Commit.
    private static Dictionary<string, object> StoreDocument(MoveFixture fixture, string tag)
    {
        Dictionary<string, object> stored = Decode(
            fixture.Storage.StoreEvidencePdf(
                fixture.SystemId,
                "GOV",
                "DoD Cyber Cert",
                ReworkPdfName(tag) + ".zip",
                TaggedPdf("stored " + tag)
            )
        );
        return RecordFile(fixture, (string)stored["path"], (string)stored["sha256"]);
    }

    // A Commit of waiting moves stops after they have left the ledger, and the same request is sent again.
    //
    // The published index has an entry for the new name of each moved file. It is marked as recovered when nothing proves
    // the hash: this computer has no receipt for the file, and no record gives its hash. Receipt: this computer committed
    // the file, and no record names it any more. Reviewed: the move was left for review and tried again. Zipped: the record
    // gives the hash of the PDF in the ZIP. Unnamed: no record names the file.
    //
    // Two, One: an archived file was changed on the system folder, so Commit uploads the local copy. A record with no hash
    // gets that copy's hash when it is the only one with the name. Two such records get none, also when sent again.
    private static void RunCommittedMoves(MoveFixture fixture)
    {
        Dictionary<string, object> receipt = StoreDocument(fixture, "Receipt");
        Dictionary<string, object>[] archived = new[] { "Two", "One" }
            .Select(tag => StoreDocument(fixture, tag))
            .ToArray();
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
        fixture.Artifacts.Remove(receipt);
        var targets = new Dictionary<string, string>();
        Action<string> move = tag =>
        {
            Dictionary<string, object> answer = Organize(fixture, sources[tag], "DTA Training");
            targets[tag] = (string)answer["organized"];
            Assert(Equals(answer["queued"], true), tag + " waits for Commit: " + Json.Serialize(answer));
            if (tag != "Unnamed" && tag != "Receipt")
                PointArtifact(fixture.Artifacts.Single(item => (string)item["path"] == sources[tag]), targets[tag]);
        };
        move("Reviewed");
        AddSharedFile(fixture, targets["Reviewed"], "somebody else's");
        Publish(fixture);
        Assert(ReviewOf(fixture, sources["Reviewed"]) != null, "The move is left for review.");
        File.Delete(SharePath(fixture, targets["Reviewed"]));
        PostReview(fixture, "retry", sources["Reviewed"], sources["Reviewed"]);
        foreach (string tag in sources.Keys.Where(tag => tag != "Reviewed"))
            move(tag);
        string[] archive = archived.Select(record => ArchivePath(fixture, record)).ToArray();
        for (int index = 0; index < archive.Length; index++)
        {
            string source = (string)archived[index]["path"];
            Queue(fixture, source, archive[index], "archive", null);
            archived[index].Remove("sha256");
            PointArtifact(archived[index], archive[index]);
            AddSharedFile(fixture, source, "changed by hand " + archive[index]);
        }
        RecordFile(fixture, archive[0], null);
        string stopped = PublishStoppedAt(fixture, "publication-local-finalize");
        Assert(stopped != null && stopped.Contains("Synthetic stop"), "The Commit stops: " + stopped);
        AssertCommittedMoves(fixture, targets, archive, "stopped");
        fixture.Revision--;
        string again = RefusalMessage(() => Publish(fixture));
        Assert(again == null, "The Commit is finished: " + again);
        AssertCommittedMoves(fixture, targets, archive, "sent again");
    }

    // targets: the new name of each file whose entry in the published index is looked at. archive: the path that two records
    // have, and the path that one has.
    private static void AssertCommittedMoves(
        MoveFixture fixture,
        Dictionary<string, string> targets,
        string[] archive,
        string when
    )
    {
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
            "Only moves with an unproven hash are marked (" + when + "): " + String.Join(", ", marked)
        );
        string[] hashes = archive
            .SelectMany(path =>
                ((object[])Decode(fixture.Storage.ReadManifest(fixture.SystemId))["users"])
                    .Cast<Dictionary<string, object>>()
                    .SelectMany(user => ((object[])user["artifacts"]).Cast<Dictionary<string, object>>())
                    .Where(record => (string)record["path"] == path)
                    .Select(record => HashOf(record) ?? "none")
            )
            .ToArray();
        Assert(
            hashes.SequenceEqual(new[] { "none", "none", SharedSha256(fixture, archive[1]) }),
            "Only the one record of a moved file gets its hash (" + when + "): " + Json.Serialize(hashes)
        );
    }
}
