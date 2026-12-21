using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Unarchive from the local copy (local-first PR 8g), the harder cases: a ZIP no record names that holds the same bytes as
// a Document, a ZIP outside an Archive folder, a ZIP removed before Commit (tracked, or named by no record), a local PDF
// that cannot be moved or removed at Commit, a sidecar that cannot be read (with or without its PDF), a waiting archive
// whose old file is gone, a ZIP no record names at a Document's old name, a copy whose line or record could not be kept
// (found again after its ZIP left), and a place to copy beside that could not be saved. The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunUnarchiveCases(string parent)
    {
        RunUnarchiveUntrackedDuplicate(parent);
        RunUnarchiveActiveZip(parent);
        RunUnarchiveZipGone(parent);
        RunUnarchiveUntrackedGone(parent, false);
        RunUnarchiveUntrackedGone(parent, true);
        RunUnarchiveLockedCopy(parent);
        RunUnarchiveLockedReview(parent);
        RunUnarchiveUnreadableSidecar(parent);
        RunUnarchiveUnreadableGone(parent);
        RunUnarchiveWaitingSourceGone(parent);
        RunUnarchiveAliasName(parent);
        RunUnarchiveCopyNotRecorded(parent);
        RunUnarchiveCopyRecordNotSaved(parent);
        RunUnarchiveLostRecord(parent, "unarchive-pdf-copied", false);
        RunUnarchiveLostRecord(parent, "unarchive-copy-recording", true);
        RunUnarchiveIntentNotSaved(parent);
    }

    private static Dictionary<string, object>[] UnarchiveReviews(MoveFixture fixture)
    {
        return ((object[])Decode(fixture.Storage.FileReviewRoute(fixture.SystemId, "GET", null))["items"])
            .Cast<Dictionary<string, object>>()
            .Where(item => (string)item["kind"] == "unarchive")
            .ToArray();
    }

    private static string[] LocalUnarchiveFiles(MoveFixture fixture, bool review)
    {
        string directory = Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            "System",
            "Commit Files",
            review ? "Unarchive Review" : "Unarchive"
        );
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            : new string[0];
    }

    private static string DismissUnarchive(MoveFixture fixture, Dictionary<string, object> item)
    {
        return fixture.Storage.FileReviewRoute(
            fixture.SystemId,
            "POST",
            Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "operation", "dismiss" }, { "key", item["key"] } })
            )
        );
    }

    // A ZIP in an Archive folder that no record names, byte for byte the same as an active Document: Commit copies
    // the PDF beside that ZIP, not beside the Document, and its line names that ZIP.
    private static void RunUnarchiveUntrackedDuplicate(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-dup");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Dup");
            string active = (string)artifact["path"],
                copy = "Organizations/GOV/GOV Archive/2026-01-01/Sample_Copy_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                pdf = UnarchivedPdfPath(copy);
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, copy)));
            File.Copy(SharePath(fixture, active), SharePath(fixture, copy));
            UnarchiveRoute(fixture, copy);
            Dictionary<string, object> committed = Publish(fixture);
            Assert(
                Equals(committed["publishedUnarchivedPdfs"], 1)
                    && File.Exists(SharePath(fixture, pdf))
                    && !File.Exists(SharePath(fixture, UnarchivedPdfPath(active)))
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf + " copied beside " + copy).Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && UnarchiveReviews(fixture).Length == 0,
                "The PDF of a ZIP no record names goes beside that ZIP, not beside a Document with the same bytes: "
                    + Json.Serialize(UnarchiveReviews(fixture))
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A ZIP in an active folder is not unarchived outside a Full Rescan: its PDF could never be published, so the item
    // fails with the reason and nothing is extracted or written.
    private static void RunUnarchiveActiveZip(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-act");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Act");
            string zip = (string)artifact["path"];
            Dictionary<string, string> before = UnarchiveShareFiles(fixture);
            var outcome =
                (Dictionary<string, object>)
                    (
                        (object[])
                            Json.DeserializeObject(
                                fixture.Storage.EvidenceActionBatch(
                                    fixture.SystemId,
                                    Encoding.UTF8.GetBytes(
                                        Json.Serialize(
                                            new object[]
                                            {
                                                new Dictionary<string, object>
                                                {
                                                    { "action", "unarchive" },
                                                    { "path", zip },
                                                },
                                            }
                                        )
                                    ),
                                    () => true
                                )
                            )
                    )[0];
            Assert(
                Equals(outcome["ok"], false)
                    && Convert.ToString(outcome["error"]).Contains("not in an Archive folder")
                    && LocalUnarchiveFiles(fixture, false).Length == 0
                    && UnarchiveShareFiles(fixture).SequenceEqual(before),
                "Unarchive of a ZIP in an active folder is refused with its reason: " + Json.Serialize(outcome)
            );
        }
    }

    // The ZIP is removed from the system folder after Unarchive and before Commit: no PDF is copied into the Archive
    // folder, one review line and item say why.
    private static void RunUnarchiveZipGone(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-gone");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Gone");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            File.Delete(SharePath(fixture, zip));
            Dictionary<string, object> committed = Publish(fixture);
            Dictionary<string, object>[] reviews = UnarchiveReviews(fixture);
            Assert(
                !File.Exists(SharePath(fixture, pdf))
                    && Equals(committed["publishedUnarchivedPdfs"], 0)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE REVIEW: ").Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE REVIEW: ")[0].Contains("the ZIP is not at " + zip)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: ").Length == 0
                    && reviews.Length == 1
                    && PendingUnarchives(fixture) == 0,
                "A ZIP removed before Commit gets no PDF beside its old place and one review item: "
                    + Json.Serialize(reviews)
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A ZIP no record names, unarchived and then removed from the system folder before Commit, while a Document with
    // the same bytes is tracked elsewhere (in an active folder, or archived in another Archive folder): the PDF goes
    // to review with the true reason, and nothing is copied beside the other Document's ZIP.
    private static void RunUnarchiveUntrackedGone(string parent, bool archived)
    {
        MoveFixture fixture = NewMoveFixture(parent, archived ? "ua-ugoa" : "ua-ugo");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = archived
                ? CommitArchivedDocument(fixture, "Twin")
                : CommitDocument(fixture, "Twin");
            string twin = (string)artifact["path"],
                copy = "Organizations/GOV/GOV Archive/2025-01-01/Sample_Copy_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, copy)));
            File.Copy(SharePath(fixture, twin), SharePath(fixture, copy));
            UnarchiveRoute(fixture, copy);
            File.Delete(SharePath(fixture, copy));
            Dictionary<string, object> committed = Publish(fixture);
            string[] review = UnarchiveLines(fixture, "COMMIT UNARCHIVE REVIEW: ");
            Assert(
                Equals(committed["publishedUnarchivedPdfs"], 0)
                    && !File.Exists(SharePath(fixture, UnarchivedPdfPath(twin)))
                    && !File.Exists(SharePath(fixture, UnarchivedPdfPath(copy)))
                    && review.Length == 1
                    && review[0].Contains("the ZIP is not at " + copy)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: ").Length == 0
                    && UnarchiveReviews(fixture).Length == 1
                    && Directory
                        .GetFiles(Path.GetDirectoryName(SharePath(fixture, twin)))
                        .All(file => file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)),
                "A removed ZIP no record names is never taken for a Document with the same bytes ("
                    + (archived ? "archived" : "active")
                    + "): "
                    + Json.Serialize(UnarchiveReviews(fixture))
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The local PDF cannot be removed after it is copied (a scanner holds it): the next Commit removes it and writes
    // no second line.
    private static void RunUnarchiveLockedCopy(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-lockc");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "LockC");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            Dictionary<string, object> first;
            using (new FileStream(LocalUnarchivedFile(fixture, pdf), FileMode.Open, FileAccess.Read, FileShare.Read))
                first = Publish(fixture);
            Dictionary<string, object> second = Publish(fixture);
            Assert(
                Equals(first["publishedUnarchivedPdfs"], 1)
                    && Equals(second["publishedUnarchivedPdfs"], 0)
                    && File.Exists(SharePath(fixture, pdf))
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && LocalUnarchiveFiles(fixture, false).Length == 0,
                "A local PDF that could not be removed is removed by the next Commit, with one line: "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The local PDF cannot be set aside for review (a scanner holds it): the Commit still completes with a warning
    // and no line, and the next Commit sets it aside with one line.
    private static void RunUnarchiveLockedReview(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-lockr");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "LockR");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            File.Delete(SharePath(fixture, zip));
            Dictionary<string, object> first;
            using (new FileStream(LocalUnarchivedFile(fixture, pdf), FileMode.Open, FileAccess.Read, FileShare.Read))
                first = Publish(fixture);
            bool waited =
                PendingUnarchives(fixture) == 1
                && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0
                && UnarchiveReviews(fixture).Length == 0
                && ((object[])first["completionErrors"]).Any(error =>
                    Convert.ToString(error).Contains("stays in the local copy for the next Commit")
                );
            Publish(fixture);
            Assert(
                waited
                    && PendingUnarchives(fixture) == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE REVIEW: ").Length == 1
                    && UnarchiveReviews(fixture).Length == 1,
                "A PDF that cannot be set aside leaves the Commit complete, and the next Commit lists it once: "
                    + Json.Serialize(first["completionErrors"])
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A sidecar that cannot be read never fails a Commit, the picker or the Recovery list: Commit sets the PDF aside,
    // the Recovery Center lists it, and Discard removes both files.
    private static void RunUnarchiveUnreadableSidecar(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-bad");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Bad");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            File.WriteAllText(LocalUnarchivedFile(fixture, pdf) + ".unarchive", "damaged");
            fixture.Storage.ListUnarchiveCandidates(
                fixture.SystemId,
                new[] { Path.GetDirectoryName(SharePath(fixture, zip)) },
                true
            );
            Dictionary<string, object> committed = Publish(fixture);
            Publish(fixture);
            Dictionary<string, object>[] reviews = UnarchiveReviews(fixture);
            string[] lines = UnarchiveLines(fixture, "COMMIT UNARCHIVE");
            Assert(
                !File.Exists(SharePath(fixture, pdf))
                    && PendingUnarchives(fixture) == 0
                    && reviews.Length == 1
                    && (string)reviews[0]["action"] == "unarchive-unreadable"
                    && !((string)reviews[0]["intended"]).Contains("its ZIP")
                    && lines.Length == 1
                    && lines[0].StartsWith("COMMIT UNARCHIVE REVIEW: " + Path.GetFileName(pdf) + " not copied")
                    && lines[0].Contains("cannot be read")
                    && ((object[])committed["completionErrors"]).Any(error =>
                        Convert.ToString(error).Contains("it is listed in the Recovery Center")
                    ),
                "A PDF whose sidecar cannot be read is set aside and listed, with one review line: "
                    + Json.Serialize(reviews)
                    + " "
                    + String.Join(" | ", lines)
            );
            DismissUnarchive(fixture, reviews[0]);
            Assert(
                UnarchiveReviews(fixture).Length == 0 && LocalUnarchiveFiles(fixture, true).Length == 0,
                "Discard removes the PDF and its sidecar from the local copy."
            );
        }
    }

    // A waiting archive of a file this computer has no copy of, whose old file is then removed on the system folder:
    // the picker still lists the other ZIPs.
    private static void RunUnarchiveWaitingSourceGone(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-src");
        using (fixture.Storage)
        {
            string source = "Organizations/GOV/GOV DoD Cyber Cert/Sample_Src_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                kept = "Organizations/GOV/GOV Archive/2026-01-01/Sample_Kept_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            byte[] bytes = AddSharedFile(fixture, source, "waiting source");
            AddSharedFile(fixture, kept, "kept archive");
            QueueReleased(fixture, source, Sha256(bytes));
            File.Delete(SharePath(fixture, source));
            object[] listed = (object[])
                Decode(
                    fixture.Storage.ListUnarchiveCandidates(
                        fixture.SystemId,
                        new[] { Path.Combine(fixture.Shared, "Organizations", "GOV") },
                        true
                    )
                )["items"];
            Assert(
                listed
                    .Cast<Dictionary<string, object>>()
                    .Select(item => (string)item["path"])
                    .SequenceEqual(new[] { kept }),
                "A waiting archive whose old file is gone is left out of the picker: " + Json.Serialize(listed)
            );
        }
    }

    // A ZIP no record names, at the old name (alias) of an archived Document that two relabels renamed: Commit copies
    // its PDF beside that ZIP, never beside the Document's ZIP, and its one line says so.
    private static void RunUnarchiveAliasName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-alias");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Alias");
            string old =
                    (string)
                        Decode(
                            fixture.Storage.RelabelUserEvidence(
                                fixture.SystemId,
                                (string)artifact["path"],
                                "GOV",
                                "DoD Cyber Cert",
                                "Sample_AliasOld_(GOV)_DoD_Cyber_Cert_03JAN2026.pdf.zip",
                                null
                            )
                        )["path"],
                kept =
                    (string)
                        Decode(
                            fixture.Storage.RelabelUserEvidence(
                                fixture.SystemId,
                                old,
                                "GOV",
                                "DoD Cyber Cert",
                                "Sample_AliasKept_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip",
                                null
                            )
                        )["path"];
            PointArtifact(artifact, kept);
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, kept))
                    && !File.Exists(SharePath(fixture, old))
                    && Strings(MoveLedgerMap(fixture.Storage, fixture.SystemId)[kept]["aliases"]).Contains(old),
                "The archived Document is renamed twice and keeps its middle name as an alias: "
                    + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
            );
            AddSharedFile(fixture, old, "an unrelated archive at the old name");
            UnarchiveRoute(fixture, old);
            Dictionary<string, object> committed = Publish(fixture);
            Assert(
                Equals(committed["publishedUnarchivedPdfs"], 1)
                    && File.Exists(SharePath(fixture, UnarchivedPdfPath(old)))
                    && !File.Exists(SharePath(fixture, UnarchivedPdfPath(kept)))
                    && UnarchiveLines(
                        fixture,
                        "COMMIT UNARCHIVE: " + UnarchivedPdfPath(old) + " copied beside " + old
                    ).Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && UnarchiveReviews(fixture).Length == 0,
                "The PDF of a ZIP at a Document's old name goes beside that ZIP: " + LoggedMoves(fixture)
            );
        }
    }

    // The PDF is copied to the system folder but the sidecar that records the copy cannot be saved: the warning says
    // where it was copied and that the copy was not recorded, without promising that the next Commit writes its line,
    // and no line is kept. The next Commit finds the same PDF beside the place saved before the copy.
    private static void RunUnarchiveCopyRecordNotSaved(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-rns");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Rns");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            PortableStorage.FailAfterStageForTests = "unarchive-copy-recording";
            Dictionary<string, object> first;
            try
            {
                first = Publish(fixture);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            string[] errors = ((object[])first["completionErrors"]).Select(Convert.ToString).ToArray();
            bool warned =
                File.Exists(SharePath(fixture, pdf))
                && PendingUnarchives(fixture) == 1
                && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0
                && errors.Any(error =>
                    error.Contains("was copied to " + pdf) && error.Contains("this copy could not be recorded")
                )
                && !errors.Any(error => error.Contains("finish at the next Commit") || error.Contains("not copied"));
            Dictionary<string, object> second = Publish(fixture);
            Assert(
                warned
                    && Equals(second["publishedUnarchivedPdfs"], 1)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf + " already beside " + zip).Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && UnarchiveReviews(fixture).Length == 0
                    && PendingUnarchives(fixture) == 0,
                "A copy whose record could not be saved is not promised a line, and the next Commit finds it: "
                    + Json.Serialize(errors)
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The PDF is copied to the system folder but its audit line cannot be kept: the warning says where it was copied,
    // and the next Commit writes that one line and removes the local file without looking for the ZIP again (here the
    // ZIP is removed in between, which would otherwise set the PDF aside for review).
    private static void RunUnarchiveCopyNotRecorded(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-rec");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Rec");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            PortableStorage.FailAfterStageForTests = "unarchive-copy-saved";
            Dictionary<string, object> first;
            try
            {
                first = Publish(fixture);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            object[] errors = (object[])first["completionErrors"];
            bool waited =
                File.Exists(SharePath(fixture, pdf))
                && PendingUnarchives(fixture) == 1
                && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0
                && errors.Any(error => Convert.ToString(error).Contains("was copied to " + pdf))
                && !errors.Any(error => Convert.ToString(error).Contains("not copied"));
            File.Delete(SharePath(fixture, zip));
            Dictionary<string, object> second = Publish(fixture);
            Assert(
                waited
                    && Equals(second["publishedUnarchivedPdfs"], 1)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf + " copied beside " + zip).Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && UnarchiveReviews(fixture).Length == 0
                    && PendingUnarchives(fixture) == 0
                    && LocalUnarchiveFiles(fixture, false).Length == 0,
                "A copy whose line could not be kept is recorded by the next Commit with one line: "
                    + Json.Serialize(errors)
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The PDF is copied but its copy is not recorded (a Commit stopped right after the copy, or the record could not be
    // saved), then the ZIP leaves its Archive folder (moved, or deleted) before the next Commit. That Commit finds the
    // copy beside the place saved before it was made: one true line, nothing for review, nothing left in the local copy.
    private static void RunUnarchiveLostRecord(string parent, string stage, bool deleteZip)
    {
        MoveFixture fixture = NewMoveFixture(Path.Combine(parent, stage.Substring(10, 4)), "ua-lost");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Lost");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip),
                share = SharePath(fixture, zip);
            UnarchiveRoute(fixture, zip);
            string inner = Sha256(File.ReadAllBytes(LocalUnarchivedFile(fixture, pdf))),
                failure = null;
            if (stage == "unarchive-pdf-copied")
                failure = StopAfterRecords(fixture, stage);
            else
            {
                PortableStorage.FailAfterStageForTests = stage;
                try
                {
                    Publish(fixture);
                }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                }
            }
            bool stopped =
                (failure == null) == (stage != "unarchive-pdf-copied")
                && Sha256(File.ReadAllBytes(SharePath(fixture, pdf))) == inner
                && PendingUnarchives(fixture) == 1
                && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0;
            if (deleteZip)
                File.Delete(share);
            else
                File.Move(
                    share,
                    Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(share)), Path.GetFileName(share))
                );
            Dictionary<string, object> next = Publish(fixture);
            Assert(
                stopped
                    && Equals(next["publishedUnarchivedPdfs"], 1)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf + " already beside " + zip).Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && UnarchiveReviews(fixture).Length == 0
                    && LocalUnarchiveFiles(fixture, false).Length == 0
                    && LocalUnarchiveFiles(fixture, true).Length == 0
                    && !File.Exists(SharePath(fixture, pdf.Substring(0, pdf.Length - ".pdf".Length) + "_1.pdf")),
                "A copy whose record was lost at "
                    + stage
                    + " is found beside its ZIP's saved place after the ZIP left: "
                    + Json.Serialize(next["completionErrors"])
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The place to copy beside cannot be saved before the copy: nothing is copied to the system folder at this Commit,
    // the warning says so, and the next Commit copies it with one line.
    private static void RunUnarchiveIntentNotSaved(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-int");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Int");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            PortableStorage.FailAfterStageForTests = "unarchive-intent-recording";
            Dictionary<string, object> first;
            try
            {
                first = Publish(fixture);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            string[] errors = ((object[])first["completionErrors"]).Select(Convert.ToString).ToArray();
            bool held =
                !File.Exists(SharePath(fixture, pdf))
                && !ReadOnlyFinds(fixture, pdf)
                && Equals(first["publishedUnarchivedPdfs"], 0)
                && PendingUnarchives(fixture) == 1
                && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0
                && errors.Any(error => error.Contains("was not copied to the system folder"));
            Dictionary<string, object> second = Publish(fixture);
            Assert(
                held
                    && Equals(second["publishedUnarchivedPdfs"], 1)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf + " copied beside " + zip).Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && PendingUnarchives(fixture) == 0,
                "A place to copy beside that cannot be saved copies nothing at that Commit: "
                    + Json.Serialize(errors)
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A sidecar that cannot be read, with no PDF beside it: the record is removed, nothing is listed, and the warning
    // does not say it is listed.
    private static void RunUnarchiveUnreadableGone(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ua-badg");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "BadG");
            string zip = (string)artifact["path"];
            UnarchiveRoute(fixture, zip);
            string local = LocalUnarchivedFile(fixture, UnarchivedPdfPath(zip));
            File.WriteAllText(local + ".unarchive", "damaged");
            File.Delete(local);
            object[] errors = (object[])Publish(fixture)["completionErrors"];
            Assert(
                LocalUnarchiveFiles(fixture, false).Length == 0
                    && UnarchiveReviews(fixture).Length == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0
                    && errors.Any(error => Convert.ToString(error).Contains("no longer in the local copy"))
                    && !errors.Any(error => Convert.ToString(error).Contains("Recovery Center")),
                "An unreadable record without its PDF is removed and not listed: " + Json.Serialize(errors)
            );
        }
    }
}
