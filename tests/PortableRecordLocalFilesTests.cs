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
    // name. compressed: Sync compressed the PDF in the Incoming folder.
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
        "compressed",
        "there",
        "there-pdf",
        "same",
        "same-pdf",
    };

    // Another file waits for the recorded name with an entry in the local evidence map. waiting: Add User stored it, and no
    // record names it. taken, loose: it is the other user's, and the recorded file is a ZIP or a loose PDF. gone, gone-pdf:
    // the same, and the recorded file is on neither side. claimed-pdf: the other user's file is a PDF at the recorded place,
    // with no entry.
    private static readonly string[] OtherWaitingFiles =
    {
        "waiting",
        "taken",
        "loose",
        "gone",
        "gone-pdf",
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
        RunOwnNewFiles(parent);
        RunTwoRecordsOfOneLocalFile(parent);
        RunLocalFileStops(parent);
        RunLocalFileOfMovedName(parent);
        RunLocalFileFastPath(parent);
        RunLocalFileRoutes(parent);
        RunLocalFileGone(parent);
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
        bool pdf = item.Kind.EndsWith("-pdf", StringComparison.Ordinal) || names.Is("loose", "organized");
        item.OwnPath = pdf ? names.Pdf : names.Zip;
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
        if (item.Kind == "organized")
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
                put(TopPath(names.Pdf), other, true);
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
    // first, and the local copy is one from before the local evidence map, whose first Commit looks at every local file.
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

    // Guards the first Commit of a record's own new file: the file is stored, and the record gets its hash.
    private static void RunOwnNewFiles(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-new", false);
        using (fixture.Storage)
        {
            PublishReferences(fixture);
            List<LocalFileCase> cases = OwnNewFiles.Select(kind => NewOwnFile(fixture, kind, "")).ToList();
            AssertLocalFiles(fixture, cases, PublishReferences(fixture), "new files");
        }
    }

    // Two records with no hash name one local PDF in the organization folder, and nothing on the system folder: neither gets
    // the file, and there is a warning, as nothing else would say that the file was not stored.
    private static void RunTwoRecordsOfOneLocalFile(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-two", false);
        using (fixture.Storage)
        {
            ReferenceCase names = NewLocalFileCase(fixture, "both", "").Item;
            string pdf = TopPath(names.Pdf),
                zip = TopPath(names.Zip);
            names.Own = ReferenceRecord(pdf, null);
            names.Other = ReferenceRecord(zip, null);
            byte[] local = PutLocalFile(fixture, pdf, "other " + names.Tag);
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
        }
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
            new[] { "new-top", "publication-manifest-committed" },
            new[] { "new-in", "compression-source-delete", "reopened" },
            new[] { "new-marked", "compression-source-delete" },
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

    // A ZIP on the system folder waits to be moved, and a new PDF has its name in the local copy, recorded with no hash. The
    // record can mean either, so the PDF is left out with the warning. The Commit moves the ZIP and stops, and the name is
    // free when it is sent again: it leaves the PDF out again, and is finished. The next Commit stores the PDF.
    private static void RunLocalFileOfMovedName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rl-held");
        using (fixture.Storage)
        {
            string pdf = OrganizeCyber + ReworkPdfName("Held"),
                local = LocalOrganizationFile(fixture, pdf);
            AddSharedFile(fixture, pdf + ".zip", "moved away");
            Publish(fixture);
            Assert(
                Equals(Organize(fixture, pdf + ".zip", "DTA Training")["queued"], true),
                "The ZIP waits to be moved."
            );
            Directory.CreateDirectory(Path.GetDirectoryName(local));
            File.WriteAllBytes(local, TaggedPdf("new"));
            RecordFile(fixture, pdf, null);
            string stopped = PublishStoppedAt(fixture, "move-retire-map-written");
            fixture.Revision--;
            Dictionary<string, object> result = null;
            string again = RefusalMessage(() => result = Publish(fixture));
            string[] first = ReadOnlyPaths(fixture);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && again == null
                    && first.SequenceEqual(new[] { pdf })
                    && !File.Exists(SharePath(fixture, pdf + ".zip"))
                    && File.ReadAllBytes(local).SequenceEqual(TaggedPdf("new"))
                    && Strings(result["completionErrors"])
                        .Contains(PortableStorage.ChangedRecordedEvidenceWarning("GOV", Path.GetFileName(pdf))),
                "The Commit sent again leaves the PDF out as the stopped one did: "
                    + Json.Serialize(new object[] { stopped, again, first, result })
            );
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { pdf + ".zip" })
                    && ZipHoldsPdf(SharePath(fixture, pdf + ".zip"), TaggedPdf("new")),
                "The next Commit stores the PDF: " + ShareSnapshot(fixture)
            );
        }
    }

    // A file in the Incoming folder that has the name of a record with no hash is no work for Commit, so a Commit with no
    // change looks at nothing. It is looked at for a record that gives a hash, or that names the file there.
    private static void RunLocalFileFastPath(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-fast", false);
        using (fixture.Storage)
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
                Equals(result["evidenceFastPath"], true)
                    && Equals(result["unchanged"], true)
                    && !bare
                    && hashed
                    && looks(),
                "Commit looks only at a file that can be the record's: "
                    + Json.Serialize(new[] { result["evidenceFastPath"], bare, hashed, looks() })
            );
        }
    }

    // The routes that move a file, asked for the recorded file by its name while another file has that name in the local
    // copy: with no hash in the record they refuse as they do with one, so the record is never pointed at the other file.
    // moved: the recorded file gets that name at the next Commit.
    private static void RunLocalFileRoutes(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-routes", false);
        using (fixture.Storage)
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
            string expected =
                "InvalidDataException: " + PortableStorage.WaitingUnderRecordedName(other.Item.Zip, false);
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
    }

    // A waiting file that has the name of a recorded one is deleted in the local copy. The record with no hash stays when
    // the system folder has a file with that name, a ZIP or a loose PDF. Else it is removed, as its file is nowhere.
    private static void RunLocalFileGone(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rl-gone", false);
        using (fixture.Storage)
        {
            LocalFileCase[] cases = new[] { "waiting", "loose", "gone" }
                .Select(kind => NewLocalFileCase(fixture, kind, ""))
                .ToArray();
            foreach (LocalFileCase item in cases)
            {
                PrepareLocalFileCase(fixture, item);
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
                    .Select(
                        (item, index) => IsLocalFileRecord(fixture, records[index], item.OwnPath, item.OwnText, false)
                    )
                    .All(right => right)
                    && records[2] == null
                    && warnings.Length == cases.Length,
                "Only the record whose file is nowhere is removed: "
                    + Json.Serialize(new object[] { records, warnings })
            );
        }
    }

    // The published index has an entry for the new name of each moved file. It is marked as recovered when nothing proves
    // the hash: this computer has no receipt for the file, and no record gives its hash. Reviewed: the move was left for
    // review and tried again. Zipped: the record gives the hash of the PDF in the ZIP. Unnamed: no record names the file.
    private static void RunMoveIndexEntries(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rl-index");
        using (fixture.Storage)
        {
            Dictionary<string, object> receipt = CommitDocument(fixture, "Receipt");
            receipt.Remove("sha256");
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
                if (tag != "Unnamed")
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
