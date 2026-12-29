using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

// Names that are too long, and what this computer has of them: loose files with other contents, a PDF at its recorded
// place, a map entry whose local file is under such a name, and waiting Documents whose local file is gone. The helpers
// are in PortableLongNamesTests.cs and PortablePathLengthTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string LongNameChanged = "the local copy no longer matches the recorded version";

    private static void RunLongNameLocalFiles(string parent)
    {
        RunLongNameOtherLooseZip(parent);
        RunLongNameOtherLooseZips(parent);
        RunLongNameOtherLoosePdf(parent);
        RunLongNameSamePdfOtherZip(parent);
        RunLongNameFirstCommitPdf(parent);
        RunLongNameComplete(parent);
        RunLongNameCompleteRoom(parent);
        RunCompleteStopped(parent);
        RunLongNameArchiveDigits(parent);
        RunLongNameStoredAlready(parent);
        RunLongNameWaitingGone(parent);
        RunLongNameWaitingUnread(parent);
        RunLongNameOldLocalPath(parent);
        RunFolderLinkChecks(parent);
        RunFolderLinkStaleListings(parent);
        RunFolderLinkOrganizeReads(parent);
    }

    private static Dictionary<string, object>[] LongNameRecords(PortableStorage storage, string systemId)
    {
        return ((object[])Decode(storage.ReadManifest(systemId))["users"])
            .SelectMany(user => (object[])((Dictionary<string, object>)user)["artifacts"])
            .Cast<Dictionary<string, object>>()
            .ToArray();
    }

    // Every recorded Document is on the system folder with the recorded SHA-256.
    private static void LongNameRecordsHold(LongNameSystem system, PortableStorage storage, string when)
    {
        foreach (Dictionary<string, object> artifact in LongNameRecords(storage, system.SystemId))
        {
            string path = LongNameSharePath(system, (string)artifact["path"]);
            Assert(
                File.Exists(path)
                    && (
                        !artifact.ContainsKey("sha256") || Sha256(File.ReadAllBytes(path)) == (string)artifact["sha256"]
                    ),
                when + ": the recorded path holds the recorded file. " + Json.Serialize(artifact)
            );
        }
    }

    // A loose ZIP named like the other computer's long Document, with a different Document in it. When the records hold
    // its own SHA-256 it is stored beside the other one, as with a short name; else it stays here with the warning for a
    // changed file. The other computer's file is not touched, on the first Commit and later.
    private static void RunLongNameOtherLooseZip(string parent)
    {
        foreach (string recorded in new[] { "own", "none", "theirs" })
        {
            LongNameSystem system = NewLongNameSystem(parent, "ln-z" + recorded);
            string id = system.SystemId;
            using (PortableStorage storage = LongNamePc(system, false))
            {
                storage.VerifyLatest(id, "system-1", true);
                foreach (bool first in new[] { true, false })
                {
                    string when = "Loose ZIP, records hold " + recorded + (first ? ", first Commit" : ", later Commit"),
                        loose = Path.Combine(
                            storage.LocalWorkspacePath(id),
                            "Organizations",
                            "GOV",
                            Path.GetFileName(system.Relative)
                        );
                    byte[] different = EvidenceZip("Other.pdf", TaggedPdf("a different Document " + first));
                    File.WriteAllBytes(loose, different);
                    PointArtifact(system.Artifacts[0], system.Relative);
                    if (recorded == "own")
                        system.Artifacts[0]["sha256"] = Sha256(different);
                    else if (recorded == "none")
                        system.Artifacts[0].Remove("sha256");
                    Dictionary<string, object> result = LongNameCommit(system, storage);
                    string[] warnings = LongNameWarnings(result);
                    string stored = (string)LongNameRecords(storage, id)[0]["path"];
                    bool own = recorded == "own";
                    Assert(
                        Convert.ToInt32(result["publishedFiles"]) == (own ? 1 : 0)
                            && Convert.ToInt32(result["archivedConflicts"]) == (own ? 1 : 0)
                            && stored.Contains("_CONFLICT_") == own
                            && File.Exists(loose) == !own,
                        when + ": stored only when the records say so. " + stored + " " + Json.Serialize(result)
                    );
                    Assert(
                        own ? warnings.Length == 0 : warnings.Length == 1 && warnings[0].Contains(LongNameChanged),
                        when + ": a file that is left is named in a warning. " + String.Join(" | ", warnings)
                    );
                    Assert(
                        File.ReadAllBytes(LongNameSharePath(system, system.Relative)).SequenceEqual(system.Zip),
                        when + ": the other computer's file is unchanged."
                    );
                    LongNameRecordsHold(system, storage, when);
                }
            }
        }
    }

    // Two such ZIPs, both different from the recorded one, on the first Commit, which looks at every local file: they stay
    // here with one warning.
    private static void RunLongNameOtherLooseZips(string parent)
    {
        const string id = "ln-ztwo";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string root = storage.LocalWorkspacePath(id),
                name = PathLengthName(root.Length, PathLengthSaar, 260),
                stored = LongNameSharePath(system, PathLengthSaar + name);
            byte[] zip = EvidenceZip("Sample.pdf", TaggedPdf("the recorded one"));
            Directory.CreateDirectory(Path.GetDirectoryName(stored));
            File.WriteAllBytes(stored, zip);
            system.Artifacts.Add(PathLengthArtifact("SAAR", PathLengthSaar + name, zip));
            foreach (string folder in new[] { "", "GOV IA\\" })
            {
                string loose = Path.Combine(root, "Organizations", "GOV", folder + name);
                Directory.CreateDirectory(Path.GetDirectoryName(loose));
                File.WriteAllBytes(loose, EvidenceZip("Other.pdf", TaggedPdf("another one " + folder)));
            }
            File.Delete(Path.Combine(root, "System", "workspace-evidence-map.v2"));
            Dictionary<string, object> result = LongNameCommit(system, storage);
            Assert(
                LongNameWarnings(result).Length == 1
                    && LongNameWarnings(result)[0].Contains(LongNameChanged)
                    && Convert.ToInt32(result["publishedFiles"]) == 0
                    && Directory.GetFiles(Path.GetDirectoryName(stored)).Length == 1,
                "Files that are not the recorded Document are left with a warning. " + Json.Serialize(result)
            );
            LongNameRecordsHold(system, storage, "Two different loose ZIPs");
        }
    }

    // The same with a Document recorded as a PDF, which fits here while its ZIP does not. A different PDF that the
    // records name cannot be stored, so the Commit says why; one the records do not name is left with a warning.
    private static void RunLongNameOtherLoosePdf(string parent)
    {
        foreach (bool own in new[] { true, false })
        {
            string id = own ? "ln-pown" : "ln-pnone";
            PortableStorage storage;
            LongNameSystem system = NewLongNameCase(parent, id, out storage);
            using (storage)
            {
                string root = storage.LocalWorkspacePath(id),
                    name = PathLengthName(root.Length, PathLengthSaar, 258, "GEN_SAAR", ".pdf"),
                    stored = LongNameSharePath(system, PathLengthSaar + name),
                    loose = Path.Combine(root, "Organizations", "GOV", name);
                byte[] pdf = TaggedPdf("recorded as a PDF"),
                    different = TaggedPdf("a different PDF");
                Directory.CreateDirectory(Path.GetDirectoryName(stored));
                File.WriteAllBytes(stored, pdf);
                File.WriteAllBytes(loose, different);
                system.Artifacts.Add(PathLengthArtifact("SAAR", PathLengthSaar + name, different));
                if (own)
                    RefusedForLength(
                        storage,
                        id,
                        "Commit of a different PDF",
                        name + ".zip",
                        LocalSide,
                        3,
                        () => LongNameCommit(system, storage)
                    );
                else
                {
                    system.Artifacts[0].Remove("sha256");
                    string[] warnings = LongNameWarnings(LongNameCommit(system, storage));
                    Assert(
                        warnings.Length == 1 && warnings[0].Contains(LongNameChanged),
                        "A different PDF is left with a warning. " + String.Join(" | ", warnings)
                    );
                }
                Assert(
                    File.ReadAllBytes(loose).SequenceEqual(different)
                        && File.ReadAllBytes(stored).SequenceEqual(pdf)
                        && Directory.GetFiles(Path.GetDirectoryName(stored)).Length == 1,
                    "Neither PDF is changed."
                );
            }
        }
    }

    // The loose ZIP holds the same PDF as the ZIP on the system folder, but is another ZIP file, and the records hold
    // its SHA-256: nothing is stored again and the records get the SHA-256 of the file they name.
    private static void RunLongNameSamePdfOtherZip(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-rezip");
        string id = system.SystemId;
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(id, "system-1", true);
            byte[] again = EvidenceZip("Zipped_again.pdf", TaggedPdf(system.Name));
            Assert(Sha256(again) != Sha256(system.Zip), "The test needs another ZIP of the same PDF.");
            File.WriteAllBytes(
                Path.Combine(storage.LocalWorkspacePath(id), "Organizations", "GOV", system.Name),
                again
            );
            system.Artifacts[0]["sha256"] = Sha256(again);
            for (int commit = 0; commit < 2; commit++)
            {
                Dictionary<string, object> result = LongNameCommit(system, storage);
                Assert(
                    LongNameWarnings(result).Length == 0 && Convert.ToInt32(result["publishedFiles"]) == 0,
                    "The same PDF is not stored again. " + Json.Serialize(result)
                );
                LongNameRecordsHold(system, storage, "Another ZIP of the same PDF");
                LongNameKept(system, storage, "Another ZIP of the same PDF");
                // The next Commit sends the old SHA-256 again (the reply was lost) and is not told of a local change.
                string flag = Path.Combine(storage.LocalWorkspacePath(id), "System", "workspace-review-required.flag");
                typeof(PortableStorage)
                    .GetMethod("ResetLocalWorkspaceWatcher", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(storage, new object[] { id });
                File.Delete(flag);
            }
        }
    }

    // The first Commit of a local copy that holds the recorded PDF at its recorded place: its ZIP does not fit, and the
    // Document is unchanged and on the system folder, so the Commit goes on. With a second copy in the organization's
    // folder too.
    private static void RunLongNameFirstCommitPdf(string parent)
    {
        foreach (bool second in new[] { false, true })
        {
            LongNameSystem system = NewLongNameSystem(parent, second ? "ln-pdf2" : "ln-pdf1");
            string id = system.SystemId;
            using (PortableStorage storage = LongNamePc(system, false))
            {
                storage.VerifyLatest(id, "system-1", true);
                string root = storage.LocalWorkspacePath(id),
                    name = PathLengthName(root.Length, PathLengthSaar, 258, "GEN_SAAR", ".pdf"),
                    local = Path.Combine(root, "Organizations", "GOV", "GOV SAAR", name);
                byte[] pdf = TaggedPdf("recorded as a PDF");
                File.WriteAllBytes(LongNameSharePath(system, PathLengthSaar + name), pdf);
                Directory.CreateDirectory(Path.GetDirectoryName(local));
                File.WriteAllBytes(local, pdf);
                if (second)
                    File.WriteAllBytes(Path.Combine(root, "Organizations", "GOV", name), pdf);
                system.Artifacts.Add(PathLengthArtifact("SAAR", PathLengthSaar + name, pdf));
                for (int commit = 0; commit < 2; commit++)
                {
                    Dictionary<string, object> result = LongNameCommit(system, storage);
                    Assert(
                        LongNameWarnings(result).Length == 0 && File.ReadAllBytes(local).SequenceEqual(pdf),
                        "The unchanged PDF stops nothing and stays. " + Json.Serialize(result)
                    );
                    LongNameRecordsHold(system, storage, "Commit with the recorded PDF");
                    LongNameKept(system, storage, "Commit with the recorded PDF");
                }
            }
        }
    }

    // A Document whose name just fits its document-type folder: the Complete folder's name is longer, so the committed
    // local copy gets a shorter name there. Twice, with the same name in Complete.
    private static void RunLongNameComplete(string parent)
    {
        const string id = "ln-done";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string name = PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 259);
            for (int commit = 0; commit < 2; commit++)
            {
                storage.StoreEvidencePdf(id, "GOV", "SAAR", name, TaggedPdf("complete " + commit));
                byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthSaar + name));
                system.Artifacts.Clear();
                system.Artifacts.Add(PathLengthArtifact("SAAR", PathLengthSaar + name, zip));
                Dictionary<string, object> result = LongNameCommit(system, storage);
                Dictionary<string, object> entry = MoveLedgerMap(storage, id)
                    .Values.Single(item => (string)item["sha256"] == Sha256(zip));
                Assert(
                    LongNameWarnings(result).Length == 0
                        && Convert.ToInt32(result["completedFiles"]) == 1
                        && Equals(entry["pending"], false)
                        && ((string)entry["localPath"]).StartsWith(
                            "Organizations/GOV/GOV Complete/",
                            StringComparison.Ordinal
                        )
                        && File.ReadAllBytes(
                                Path.Combine(
                                    storage.LocalWorkspacePath(id),
                                    ((string)entry["localPath"]).Replace('/', '\\')
                                )
                            )
                            .SequenceEqual(zip),
                    "The committed copy moves to Complete under a name that fits. " + Json.Serialize(result)
                );
            }
        }
    }

    // The launcher stops after a committed local copy got another name in Complete, before the map has it: a shortened
    // name, or _1 beside an earlier version. The system folder holds another ZIP of the same PDF, so only that copy shows
    // that the Document is there. The next Commit keeps its record.
    private static void RunCompleteStopped(string parent)
    {
        foreach (bool longName in new[] { true, false })
        {
            string id = longName ? "ln-stop" : "ln-stop1";
            PortableStorage storage;
            LongNameSystem system = NewLongNameCase(parent, id, out storage);
            using (storage)
            {
                string root = storage.LocalWorkspacePath(id),
                    name = longName
                        ? PathLengthName(root.Length, PathLengthSaar, 257)
                        : "Sample_Person_GEN_SAAR_25SEP2026.pdf.zip",
                    relative = PathLengthSaar + name,
                    shared = LongNameSharePath(system, relative),
                    complete = Path.Combine(root, "Organizations", "GOV", "GOV Complete"),
                    support = Path.Combine(root, "System"),
                    saved = Path.Combine(parent, id + "-saved");
                byte[] pdf = TaggedPdf("stopped " + id);
                storage.StoreEvidencePdf(id, "GOV", "SAAR", name, pdf);
                byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, relative)),
                    other = EvidenceZip("Another name.pdf", pdf);
                Directory.CreateDirectory(Path.GetDirectoryName(shared));
                File.WriteAllBytes(shared, other);
                if (!longName)
                    File.WriteAllBytes(Path.Combine(complete, name), EvidenceZip("Old.pdf", TaggedPdf("earlier")));
                system.Artifacts.Add(PathLengthArtifact("SAAR", relative, zip));
                PortableStorage.StageReachedForTests = stage =>
                {
                    if (stage != "publication-local-finalize")
                        return;
                    Directory.CreateDirectory(saved);
                    foreach (string file in Directory.GetFiles(support))
                        File.Copy(file, Path.Combine(saved, Path.GetFileName(file)), true);
                };
                try
                {
                    LongNameCommit(system, storage);
                }
                finally
                {
                    PortableStorage.StageReachedForTests = null;
                }
                Assert(
                    Directory
                        .GetFiles(complete)
                        .Any(file => Path.GetFileName(file) != name && File.ReadAllBytes(file).SequenceEqual(zip)),
                    id + ": the local copy got another name in Complete."
                );
                // What the stopped launcher left: the file moved, the map as it was.
                foreach (string file in Directory.GetFiles(support))
                    File.Delete(file);
                foreach (string file in Directory.GetFiles(saved))
                    File.Copy(file, Path.Combine(support, Path.GetFileName(file)));
                Assert(Equals(MoveLedgerMap(storage, id)[relative]["pending"], true), id + ": the map still waits.");
                Dictionary<string, object> again = LongNameCommit(system, storage);
                Assert(
                    LongNameWarnings(again).Length == 0
                        && LongNameRecords(storage, id).Length == 1
                        && Equals(MoveLedgerMap(storage, id)[relative]["pending"], false)
                        && File.ReadAllBytes(shared).SequenceEqual(other),
                    id + ": the Document keeps its record. " + Json.Serialize(again)
                );
            }
        }
    }

    // The organization's name leaves its Complete folder too little room for a shortened name, or none for the folder. The
    // committed local copy goes to a folder named only "Complete", with a number for a name when that has little room too,
    // or stays where it is. The Document is committed once: nothing waits, and the next Commit has nothing to store.
    private static void RunLongNameCompleteRoom(string parent)
    {
        const string name = "Sample_SAAR_25SEP2026.pdf.zip";
        // How long the path of the organization's folder is here; how its name in "Complete" starts.
        CommitLongOrganization(parent, "ln-r1", 195, name, "Complete/Sample_SAAR_25SEP2026", false);
        CommitLongOrganization(parent, "ln-r2", 210, name, "Complete/Sample_SAAR_25SEP2026", false);
        CommitLongOrganization(parent, "ln-r3", 210, name, "Complete/Sample_SAAR_25SEP2026", true);
        CommitLongOrganization(parent, "ln-r4", 216, "Sample_Person_GEN_SAAR_25SEP2026.pdf.zip", "Complete/Sa", false);
        CommitLongOrganization(parent, "ln-r5", 224, name, "Complete/1.pdf.zip", false);
        // The local copy is so deep that some of its own files have no room either; Commit tries those again without a wait.
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = attempt => 0;
        try
        {
            CommitLongOrganization(parent, "ln-r6", 241, "S5SEP2026.pdf.zip", "S5SEP2026.pdf.zip", false);
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    private static void CommitLongOrganization(
        string parent,
        string id,
        int folderLength,
        string name,
        string completed,
        bool background
    )
    {
        var system = new LongNameSystem
        {
            Parent = parent,
            SystemId = id,
            Shared = Path.Combine(parent, id + "-share"),
            Organization = "SAMPLE" + new string('X', 29),
        };
        Directory.CreateDirectory(system.Shared);
        string cache = Path.Combine(parent, id + "-b");
        Func<PortableStorage> open = () => new PortableStorage("DOMAIN\\" + id, Path.Combine(cache, "mappings.json"));
        using (PortableStorage storage = open())
        {
            storage.MapForFullSession(id, system.Shared, LongNameSession(false));
            storage.ReleaseLease(id, LongNameSession(false));
            int here = LocalLength(storage, id, "Organizations/" + system.Organization);
            cache = PathOfLength(cache, cache.Length + folderLength - here);
        }
        using (PortableStorage storage = open())
        {
            Assert(
                storage.MapForFullSession(id, system.Shared, LongNameSession(false))
                    && LocalLength(storage, id, "Organizations/" + system.Organization) == folderLength,
                "The organization's folder has the length of this case. "
                    + LocalLength(storage, id, "Organizations/" + system.Organization)
            );
            LongNameCommit(system, storage);
            string folder = "Organizations/" + system.Organization + "/",
                local = storage.LocalWorkspacePath(id) + "\\",
                recorded = folder + system.Organization + " SAAR/" + name;
            byte[] zip = EvidenceZip("Sample.pdf", TaggedPdf(id));
            File.WriteAllBytes(local + (folder + name).Replace('/', '\\'), zip);
            system.Artifacts.Add(PathLengthArtifact("SAAR", recorded, zip));
            bool stays = completed == name;
            if (background)
            {
                PortableStorage.CommitJob job = storage.CreateCommitJob(id, LongNameRequest(system));
                Assert(storage.HandOffLeaseToCommitJob(id, LongNameSession(false), job), "The job gets the lease.");
                PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock));
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                    "The job completes. " + run.Message
                );
                Assert(storage.AcquireLease(id, LongNameSession(false)), "The page takes Full Access again.");
            }
            else
            {
                Dictionary<string, object> first = LongNameCommit(system, storage);
                string[] warnings = LongNameWarnings(first);
                Assert(
                    Convert.ToInt32(first["publishedFiles"]) == 1
                        && Convert.ToInt32(first["completedFiles"]) == (stays ? 0 : 1)
                        && (
                            stays ? warnings.Length == 1 && warnings[0].Contains("was committed") : warnings.Length == 0
                        ),
                    id + ": the Document is committed. " + Json.Serialize(first)
                );
            }
            Dictionary<string, object> entry = MoveLedgerMap(storage, id)[recorded];
            string kept = (string)entry["localPath"];
            Assert(
                Equals(entry["pending"], false)
                    && Convert.ToInt32(LongNameStatus(storage, id)["pendingEvidenceCount"]) == 0
                    && kept.StartsWith(folder + completed, StringComparison.Ordinal)
                    && File.ReadAllBytes(local + kept.Replace('/', '\\')).SequenceEqual(zip),
                id + ": nothing waits and the local copy is kept. " + Json.Serialize(entry)
            );
            for (int commit = 2; commit < 4; commit++)
            {
                Dictionary<string, object> later = LongNameCommit(system, storage);
                Assert(
                    Convert.ToInt32(later["publishedFiles"]) == 0
                        && Convert.ToInt32(later["completedFiles"]) == 0
                        && LongNameWarnings(later).Length == 0
                        && File.ReadAllBytes(local + kept.Replace('/', '\\')).SequenceEqual(zip),
                    id + ": a later Commit stores nothing. " + Json.Serialize(later)
                );
                LongNameRecordsHold(system, storage, id);
            }
            // Another copy of the committed Document is not stored again either.
            File.WriteAllBytes(local + (folder + name).Replace('/', '\\'), zip);
            Assert(
                Convert.ToInt32(LongNameCommit(system, storage)["publishedFiles"]) == 0
                    && Directory.GetFiles(Path.GetDirectoryName(LongNameSharePath(system, recorded))).Length == 1,
                id + ": a second copy is not stored."
            );
        }
    }

    // An archive name with room for _1 to _9 but not for _10: the names have one start whatever the number, so a Commit
    // that runs again finds the copy it made as _10 and an unarchived PDF finds its ZIP.
    private static void RunLongNameArchiveDigits(string parent)
    {
        const string id = "ln-digits";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string root = storage.LocalWorkspacePath(id),
                today = "Organizations/GOV/GOV Archive/" + DateTime.UtcNow.ToString("yyyy-MM-dd") + "/",
                name = PathLengthName(root.Length, today, 257, "DoD_Cyber_Cert"),
                archived = today + name;
            storage.StoreEvidencePdf(id, "GOV", "DoD Cyber Cert", name, TaggedPdf("archive digits"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + name));
            system.Artifacts.Add(PathLengthArtifact("DoD Cyber Cert", PathLengthCert + name, zip));
            LongNameCommit(system, storage);
            storage.ArchiveEvidence(id, PathLengthCert + name, "");
            PointArtifact(system.Artifacts[0], archived);
            Directory.CreateDirectory(Path.GetDirectoryName(LongNameSharePath(system, archived)));
            for (int index = 0; index < 10; index++)
            {
                string taken =
                    today
                    + (string)InvokePrivate(
                        null,
                        "ArchiveName",
                        system.Shared,
                        root,
                        today,
                        name,
                        ".pdf.zip",
                        index,
                        0
                    );
                Assert(LocalLength(storage, id, taken) <= 259, "Each archive name fits. " + taken);
                File.WriteAllBytes(
                    LongNameSharePath(system, taken),
                    EvidenceZip("Other.pdf", TaggedPdf("other " + index))
                );
            }
            PortableStorage.FailAfterStageForTests = "move-copy";
            string stopped = RefusalMessage(() => LongNameCommit(system, storage));
            PortableStorage.FailAfterStageForTests = null;
            Assert(stopped != null, "The test stops the Commit after its copy.");
            system.Revision--;
            LongNameCommit(system, storage);
            string recorded = ReadOnlyPaths(new MoveFixture { SystemId = id, Shared = system.Shared })[0];
            Assert(
                recorded.EndsWith("_10.pdf.zip", StringComparison.Ordinal)
                    && LocalLength(storage, id, recorded) <= 259
                    && File.ReadAllBytes(LongNameSharePath(system, recorded)).SequenceEqual(zip)
                    && Directory.GetFiles(Path.GetDirectoryName(LongNameSharePath(system, archived))).Length == 11,
                "The Commit that runs again uses its own copy. " + recorded
            );
            Assert(
                (bool)InvokePrivate(
                    null,
                    "IsGivenUpName",
                    system.Shared,
                    root,
                    archived,
                    MoveLedgerMap(storage, id)[recorded]
                ),
                "A PDF unarchived under the planned name still finds its ZIP."
            );
            PointArtifact(system.Artifacts[0], recorded);
            LongNameWorks(system, storage, "After an archive with a number of two digits");
        }
    }

    // A waiting Document whose local file is gone and whose ZIP is already on the system folder, as after a Commit that
    // stopped: its destination, or the place its local file had, is too long for the local copy. Commit records it as
    // committed.
    private static void RunLongNameStoredAlready(string parent)
    {
        foreach (bool destination in new[] { true, false })
        {
            string id = destination ? "ln-hasd" : "ln-hasl";
            PortableStorage storage;
            LongNameSystem system = NewLongNameCase(parent, id, out storage);
            using (storage)
            {
                const string start = "Organizations/GOV/",
                    fits = "Sample_SAAR_25SEP2026.pdf.zip";
                int root = storage.LocalWorkspacePath(id).Length;
                string recorded = PathLengthSaar + (destination ? PathLengthName(root, PathLengthSaar, 264) : fits),
                    localPath = start + (destination ? fits : PathLengthName(root, start, 264));
                byte[] zip = EvidenceZip("Sample.pdf", TaggedPdf("stored already"));
                Directory.CreateDirectory(Path.GetDirectoryName(LongNameSharePath(system, recorded)));
                File.WriteAllBytes(LongNameSharePath(system, recorded), zip);
                PutWaitingUnread(storage, id, recorded, localPath, Sha256(zip));
                system.Artifacts.Add(PathLengthArtifact("SAAR", recorded, zip));
                Dictionary<string, object> result = LongNameCommit(system, storage);
                Dictionary<string, object> entry;
                Assert(
                    LongNameWarnings(result).Length == 0
                        && MoveLedgerMap(storage, id).TryGetValue(recorded, out entry)
                        && Equals(entry["pending"], false),
                    "The stored Document is committed. " + Json.Serialize(result)
                );
                LongNameRecordsHold(system, storage, "A Document that is stored already");
                LongNameWorks(system, storage, "After a Document that was stored already");
            }
        }
    }

    // A waiting Document of which nothing is left, with a name that is too long: an earlier name, its name on the
    // system folder or the place its local file had. The folders are listed, so it is known that no file is there, and
    // the Document is reported as missing, as with short names. The rest is committed.
    private static void RunLongNameWaitingGone(string parent)
    {
        foreach (string place in new[] { "alias", "shared", "local" })
        {
            string id = "ln-g" + place;
            using (PortableStorage storage = PathLengthStorage(parent, id, 150))
            {
                string key = PutLongWaiting(storage, id, place, ".pdf.zip");
                Dictionary<string, object> result = Decode(
                    storage.PublishWorkspace(id, LongWaitingRequest(storage, id, key, 26))
                );
                Assert(
                    LongNameWarnings(result).Length == 1
                        && LongNameWarnings(result)[0].Contains("isolated as Missing")
                        && !MoveLedgerMap(storage, id).ContainsKey(key)
                        && LongNameRecords(storage, id).Length == 1
                        && Convert.ToInt32(result["publishedFiles"]) == 1,
                    "A Document of which nothing is left is missing: " + place + " " + Json.Serialize(result)
                );
                result = Decode(storage.PublishWorkspace(id, LongWaitingRequest(storage, id, null, 27)));
                Assert(LongNameWarnings(result).Length == 0, "The next Commit has no warning.");
            }
        }
    }

    // The same, but a file is there under the name that is too long to open: the Document is not called missing. Its map
    // entry and its record stay, each Commit names it in a warning, and every other Document is committed.
    private static void RunLongNameWaitingUnread(string parent)
    {
        foreach (string place in new[] { "alias", "shared", "local", "retained" })
        {
            string id = "ln-u" + place,
                link = Path.Combine(parent, "lnu");
            using (PortableStorage storage = PathLengthStorage(parent, id, 150))
            {
                bool retained = place == "retained";
                string key = PutLongWaiting(storage, id, retained ? "alias" : place, retained ? ".pdf" : ".pdf.zip"),
                    before = Json.Serialize(MoveLedgerMap(storage, id)[key]),
                    unread = LongWaitingName(storage, id, retained ? "alias" : place, ".pdf.zip"),
                    folder = Path.Combine(
                        place == "local" ? storage.LocalWorkspacePath(id) : LongWaitingRoot(storage, id),
                        unread.Substring(0, unread.LastIndexOf('/')).Replace('/', '\\')
                    ),
                    written = Path.Combine(link, Path.GetFileName(unread));
                Directory.CreateDirectory(folder);
                MakeShareJunction(link, folder);
                try
                {
                    File.WriteAllBytes(written, EvidenceZip("Sample.pdf", PdfBytes()));
                    for (int day = 26; day < 29; day++)
                    {
                        byte[] request = LongWaitingRequest(storage, id, key, day);
                        string[] warnings;
                        if (day < 28)
                            warnings = LongNameWarnings(Decode(storage.PublishWorkspace(id, request)));
                        else
                        {
                            PortableStorage.CommitJob job = storage.CreateCommitJob(id, request);
                            Assert(
                                storage.HandOffLeaseToCommitJob(id, id + "-session", job),
                                "The page's lease is handed to the job."
                            );
                            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(
                                id,
                                CommitJobOptions(CommitJobClock)
                            );
                            Assert(
                                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                                "The background Commit completes. " + run.Outcome + " " + run.Message
                            );
                            string line = PortableStorage.CommitJobAuditLine(run.Job);
                            Assert(
                                line.Contains("cannot be opened here")
                                    && !line.Contains(Path.GetFileName(key).Substring(0, 20)),
                                "The audit line has the warning without the names, as the page's has. " + line
                            );
                            warnings = null;
                        }
                        string when = "A file that cannot be opened: " + place + " " + day;
                        Assert(
                            warnings == null
                                || warnings.Length == 1
                                    && warnings[0].Length <= 500
                                    && warnings[0].Contains("File \"" + Path.GetFileName(key).Substring(0, 20))
                                    && warnings[0].Contains(place == "local" ? LocalSide : SharedSide)
                                    && warnings[0].Contains("3 characters too long"),
                            when + ": one warning names the Document. " + String.Join(" | ", warnings ?? new string[0])
                        );
                        Dictionary<string, object>[] records = LongNameRecords(storage, id);
                        Assert(
                            Json.Serialize(MoveLedgerMap(storage, id)[key]) == before
                                && records.Count(artifact => (string)artifact["path"] == key) == 1
                                && File.Exists(written),
                            when + ": its entry, its record and the file stay. " + Json.Serialize(records)
                        );
                        string other = LongWaitingOther(day);
                        Assert(
                            records.Any(artifact => (string)artifact["path"] == other)
                                && File.Exists(Path.Combine(LongWaitingRoot(storage, id), other.Replace('/', '\\'))),
                            when + ": the other Document is committed."
                        );
                    }
                }
                finally
                {
                    File.Delete(written);
                    Directory.Delete(link, false);
                }
            }
        }
    }

    private static string LongWaitingRoot(PortableStorage storage, string systemId)
    {
        return (string)InvokePrivate(storage, "Root", systemId);
    }

    // The place of a waiting Document that is 3 characters too long: an earlier name or its name on the system folder,
    // or the place of its local file.
    private static string LongWaitingName(PortableStorage storage, string systemId, string place, string end)
    {
        const string start = "Organizations/GOV/";
        return place == "local"
            ? start + PathLengthName(storage.LocalWorkspacePath(systemId).Length, start, 262, "GEN_SAAR", end)
            : PathLengthSaar
                + PathLengthName(LongWaitingRoot(storage, systemId).Length, PathLengthSaar, 262, "GEN_SAAR", end);
    }

    private static string PutLongWaiting(PortableStorage storage, string systemId, string place, string end)
    {
        string longName = LongWaitingName(storage, systemId, place, ".pdf.zip"),
            key = place == "shared"
                ? longName
                : (end == ".pdf" ? PathLengthArchive : PathLengthSaar) + "Sample_Person_(GOV)_SAAR_25SEP2026" + end;
        PutWaitingUnread(
            storage,
            systemId,
            key,
            place == "local" ? longName : "Organizations/GOV/Gone_SAAR_25SEP2026" + end,
            new string('b', 64)
        );
        if (place == "alias")
        {
            var map = MoveLedgerMap(storage, systemId);
            // A PDF is looked for as its ZIP.
            map[key]["aliases"] = new object[] { longName.Substring(0, longName.Length - ".pdf.zip".Length) + end };
            InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
        }
        return key;
    }

    private static string LongWaitingOther(int day)
    {
        return PathLengthSaar + "O_SAAR_" + day + "SEP2026.pdf.zip";
    }

    // The records with the waiting Document, when key is given, and a new one for day, which is put in the local copy.
    private static byte[] LongWaitingRequest(PortableStorage storage, string systemId, string key, int day)
    {
        string other = LongWaitingOther(day);
        storage.StoreEvidencePdf(systemId, "GOV", "SAAR", Path.GetFileName(other), TaggedPdf(other));
        var artifacts = new List<object>
        {
            PathLengthArtifact("SAAR", other, File.ReadAllBytes(LocalEvidenceFile(storage, systemId, other))),
        };
        if (key != null)
        {
            Dictionary<string, object> waiting = PathLengthArtifact("SAAR", key, new byte[0]);
            waiting["sha256"] = new string('b', 64);
            artifacts.Add(waiting);
        }
        return ChangedEvidenceRequest(artifacts.ToArray());
    }

    // A committed Document whose map entry names a local file with a path that is too long: no such file is here, so
    // Commit, Archive and a later move use the system folder.
    private static void RunLongNameOldLocalPath(string parent)
    {
        const string id = "ln-oldl";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string key = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip");
            LongNameCommit(system, storage);
            var map = MoveLedgerMap(storage, id);
            string longPath =
                PathLengthSaar + PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 268);
            map[key]["localPath"] = longPath;
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            LongNameWorks(system, storage, "A map with a local path that is too long");
            Type itemType = typeof(PortableStorage).GetNestedType(
                    "ShareMoveItem",
                    System.Reflection.BindingFlags.NonPublic
                ),
                cacheType = typeof(PortableStorage).GetNestedType(
                    "PublicationHashCache",
                    System.Reflection.BindingFlags.NonPublic
                );
            object item = Activator.CreateInstance(itemType, true);
            itemType.GetField("Entry").SetValue(item, MoveLedgerMap(storage, id)[key]);
            Assert(
                InvokePrivate(
                    storage,
                    "MatchingLocalCopy",
                    storage.LocalWorkspacePath(id),
                    item,
                    Activator.CreateInstance(cacheType, true)
                ) == null,
                "A waiting move has no local copy to use."
            );
            string archived = Convert.ToString(Decode(storage.ArchiveEvidence(id, key, ""))["archived"]);
            Assert(
                (string)MoveLedgerMap(storage, id)[archived]["localPath"] == longPath,
                "The entry keeps its local path."
            );
            PointArtifact(system.Artifacts[0], archived);
            LongNameWorks(system, storage, "After the archive of that Document");
            Assert(!File.Exists(LongNameSharePath(system, key)), "Commit applies the archive.");
        }
    }

    // What one action costs: reads of the map from its file, folders listed for the link check, and paths left to the
    // full walk (PortableSpeedHelpers.cs, FolderLinkChecks). The listed folders are added to listed and the walked paths
    // to walked.
    private static int[] FolderLinkCounts(Action action, List<string> listed = null, List<string> walked = null)
    {
        var counts = new int[3];
        PortableStorage.EvidenceMapLoadedForTests = systemId => counts[0]++;
        PortableStorage.FolderLinkCheckForTests = (kind, path) =>
        {
            counts[kind == "list" ? 1 : 2]++;
            if (kind == "list" && listed != null)
                listed.Add(path);
            if (kind == "walk" && walked != null)
                walked.Add(path);
        };
        try
        {
            action();
        }
        finally
        {
            PortableStorage.EvidenceMapLoadedForTests = null;
            PortableStorage.FolderLinkCheckForTests = null;
        }
        return counts;
    }

    private static void AddLinkCheckEntry(
        Dictionary<string, Dictionary<string, object>> map,
        Dictionary<string, object> model,
        string destination,
        string localPath = null
    )
    {
        map[destination] = new Dictionary<string, object>(model);
        map[destination]["destination"] = destination;
        map[destination]["localPath"] = localPath ?? destination;
    }

    // The map with count more entries, spread over six folders of three organizations.
    private static Dictionary<string, Dictionary<string, object>> LinkCheckMap(
        PortableStorage storage,
        string systemId,
        string key,
        int count
    )
    {
        var map = MoveLedgerMap(storage, systemId);
        for (int index = 0; index < count; index++)
        {
            string organization = "F" + (char)('A' + index % 3),
                folder = organization + (index % 2 == 0 ? " SAAR" : " DTA Training"),
                relative = "Organizations/" + organization + "/" + folder + "/Sample_Person" + index + ".pdf.zip",
                file = Path.Combine(storage.LocalWorkspacePath(systemId), relative.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            if (index % 50 == 0 && !File.Exists(file))
                File.WriteAllBytes(file, PdfBytes());
            AddLinkCheckEntry(map, map[key], relative);
        }
        return map;
    }

    // One read of the map checks each folder for links once, and gives every path the answer the full walk gives: a
    // junction is refused, and a folder with a link in it, or one that cannot be listed, is walked as before.
    private static void RunFolderLinkChecks(string parent)
    {
        const string id = "ln-flc";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string name = "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip",
                key = AddLongNameDocument(system, storage, name),
                root = storage.LocalWorkspacePath(id),
                target = Path.Combine(parent, "ln-flc-target"),
                linked = Path.Combine(root, "Organizations", "LNK", "LNK SAAR"),
                middle = Path.Combine(root, "Organizations", "MID", "LINK"),
                last = Path.Combine(linked, "Linked.pdf.zip"),
                beside = "Organizations/LNK/LNK SAAR/Beside.pdf.zip",
                named = "Organizations/LNK/LNK SAAR/Entry.pdf.zip",
                unseen = "Organizations/NEW/NEW SAAR/Unseen.pdf.zip",
                longPath = new string('d', 100) + "/" + new string('d', 100) + "/" + new string('d', 100) + ".zip";
            LongNameCommit(system, storage);
            string original = Json.Serialize(MoveLedgerMap(storage, id));
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(linked);
            Directory.CreateDirectory(Path.GetDirectoryName(middle));
            File.WriteAllBytes(Path.Combine(linked, "Beside.pdf.zip"), PdfBytes());
            var map = MoveLedgerMap(storage, id);
            AddLinkCheckEntry(map, map[key], beside);
            AddLinkCheckEntry(map, map[key], named, beside.Replace("Beside", "Linked"));
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);

            // The junction is alone in its organization here, so LNK SAAR is listed itself and its own listing shows it.
            MakeShareJunction(last, target);
            try
            {
                string refused = null;
                int[] counts = FolderLinkCounts(() => refused = RefusalMessage(() => MoveLedgerMap(storage, id)));
                // A path in a folder no read has seen: checks left open on this thread would list that folder.
                Action<string> closed = when =>
                {
                    counts = FolderLinkCounts(() => InvokePrivate(null, "RecordedPathUnder", root, unseen));
                    Assert(
                        counts[1] == 0 && counts[2] == 0,
                        when + " leaves no folder checks open for the next path on this thread."
                    );
                };
                Assert(
                    refused != null
                        && refused.StartsWith("UnauthorizedAccessException", StringComparison.Ordinal)
                        && refused.Contains("symbolic link or junction")
                        && counts[0] == 1,
                    "An entry whose local file is a junction is refused when the map is read. " + refused
                );
                closed("A refused read");
                map.Remove(named);
                InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
                var listed = new List<string>();
                var walked = new List<string>();
                FolderLinkCounts(() => map = MoveLedgerMap(storage, id), listed, walked);
                Assert(
                    map.ContainsKey(beside)
                        && listed.Contains(linked)
                        && walked.Contains(Path.Combine(linked, "Beside.pdf.zip"))
                        && walked.All(path => path.StartsWith(linked + "\\", StringComparison.Ordinal)),
                    "An entry beside a junction is read through the full walk, because its own folder's listing shows "
                        + "the junction. "
                        + String.Join(" | ", walked)
                );
                closed("A read");
                Directory.Delete(last, false);
                AddLinkCheckEntry(map, map[key], named, beside.Replace("Beside", "Linked"));
                InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
                counts = FolderLinkCounts(() => map = MoveLedgerMap(storage, id));
                Assert(
                    map.ContainsKey(named) && counts[1] > 0 && counts[2] == 0,
                    "With the junction gone the map is read and no path is walked. " + String.Join(",", counts)
                );
                MakeShareJunction(middle, target);
                var odd = new List<string>
                {
                    key,
                    key.ToUpperInvariant(),
                    key.Replace('/', '\\'),
                    PathLengthSaar + "Missing.pdf.zip",
                    "Organizations/GOV/GOV Missing/Missing.pdf.zip",
                    "Organizations/NONE/NONE SAAR/Missing.pdf.zip",
                    key + "/Child.pdf.zip",
                    key + "/Deeper/Child.pdf.zip",
                    "Organizations/MID/LINK/Inside.pdf.zip",
                    "Organizations/MID/LINK/Deeper/Inside.pdf.zip",
                    "Organizations/MID/LINK",
                    "Organizations/MID/link/Inside.pdf.zip",
                    "Organizations/MID/LINK/" + longPath,
                    beside,
                    "Organizations/LNK/LNK SAAR/Missing.pdf.zip",
                    "Organizations/GOV/GOV SAAR",
                    "Organizations/GOV/GOV SAAR/",
                    "Organizations/GOV/GOV SAAR./" + name,
                    "Organizations/GOV/../GOV/GOV SAAR/" + name,
                    PathLengthSaar + longPath,
                };
                foreach (int length in new[] { 258, 259, 260, 268 })
                    odd.Add(PathLengthSaar + PathLengthName(root.Length, PathLengthSaar, length));
                foreach (int length in new[] { 247, 248 })
                    odd.Add(
                        "Organizations/GOV/"
                            + new string('f', Math.Max(1, length - root.Length - "/Organizations/GOV/".Length))
                            + "/a.zip"
                    );
                int refusals = 0;
                foreach (string path in odd)
                {
                    string direct = RefusalMessage(() => InvokePrivate(null, "RecordedPathUnder", root, path)),
                        read = MapEntryRejection(storage, id, key, entry => entry["localPath"] = path);
                    Assert(
                        direct == read,
                        "A read of the map answers as the full walk does: " + path + " | " + direct + " | " + read
                    );
                    refusals += read == null ? 0 : 1;
                    if (path.StartsWith("Organizations/MID/LIN", StringComparison.OrdinalIgnoreCase))
                        Assert(
                            read != null && read.Contains("symbolic link or junction"),
                            "Refused: " + path + " " + read
                        );
                }
                Assert(refusals == 5, "Only the five paths through the junction are refused. " + refusals);
            }
            finally
            {
                foreach (string junction in new[] { last, middle })
                    if (Directory.Exists(junction))
                        Directory.Delete(junction, false);
            }
            InvokePrivate(
                storage,
                "WriteLocalEvidenceMap",
                id,
                MoveLedgerMap(storage, id)
                    .Where(item => !item.Key.Contains("/LNK/"))
                    .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase)
            );
            Assert(Json.Serialize(MoveLedgerMap(storage, id)) == original, "The test's entries are taken out again.");

            // More entries in the same folders cost no more listings, and no path is walked.
            var folders = new List<string>();
            var more = new List<string>();
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, LinkCheckMap(storage, id, key, 300));
            int[] small = FolderLinkCounts(() => map = MoveLedgerMap(storage, id), folders);
            Assert(map.Count == 301, "The map has 300 more entries. " + map.Count);
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, LinkCheckMap(storage, id, key, 600));
            int[] large = FolderLinkCounts(() => map = MoveLedgerMap(storage, id), more);
            Assert(
                map.Count == 601
                    && small[0] == 1
                    && large[0] == 1
                    && folders.Count >= 13
                    && folders.Distinct(StringComparer.OrdinalIgnoreCase).Count() == folders.Count
                    && folders.SequenceEqual(more)
                    && small[2] == 0
                    && large[2] == 0,
                "300 and 600 entries list the same folders once each and walk no path. "
                    + String.Join(",", small)
                    + " "
                    + String.Join(",", large)
                    + " "
                    + String.Join(" | ", folders.Select(folder => folder.Substring(root.Length)))
                    + " || "
                    + String.Join(" | ", more.Select(folder => folder.Substring(root.Length)))
            );

            // A folder that cannot be listed: its paths get the full walk, and the read still answers.
            var denied = new DirectoryInfo(Path.Combine(root, "Organizations", "FA", "FA SAAR"));
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.ListDirectory,
                System.Security.AccessControl.AccessControlType.Deny
            );
            System.Security.AccessControl.DirectorySecurity security = denied.GetAccessControl();
            security.AddAccessRule(rule);
            denied.SetAccessControl(security);
            try
            {
                string listing = RefusalMessage(() => Directory.GetFiles(denied.FullName));
                Assert(
                    listing != null && listing.StartsWith("UnauthorizedAccessException", StringComparison.Ordinal),
                    "The test folder cannot be listed. " + listing
                );
                int[] counts = FolderLinkCounts(() => map = MoveLedgerMap(storage, id));
                Assert(
                    map.Count == 601 && counts[1] == folders.Count && counts[2] == 200,
                    "The 100 entries of a folder that cannot be listed are walked, two paths each. "
                        + String.Join(",", counts)
                );
            }
            finally
            {
                security = denied.GetAccessControl();
                security.RemoveAccessRule(rule);
                denied.SetAccessControl(security);
            }

            // A test that answers for the reparse tags gets the full walk for every path.
            PortableStorage.ReparseTagOverrideForTests = path => null;
            try
            {
                int[] counts = FolderLinkCounts(() => map = MoveLedgerMap(storage, id));
                Assert(map.Count == 601 && counts[1] == 0, "No folder is listed then. " + String.Join(",", counts));
            }
            finally
            {
                PortableStorage.ReparseTagOverrideForTests = null;
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string name, string existing, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name,
        uint access,
        uint share,
        IntPtr security,
        uint disposition,
        uint flags,
        IntPtr template
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle,
        uint code,
        byte[] input,
        int inputLength,
        IntPtr output,
        int outputLength,
        out int returned,
        IntPtr overlapped
    );

    // Makes path a reparse point (FSCTL_SET_REPARSE_POINT; no privilege is needed) and returns the handle, still open.
    // Nothing asks for path by its name here, so its folder's listing may go on showing it as it was.
    private static SafeFileHandle SetReparsePointHeld(string path, byte[] data)
    {
        // GENERIC_WRITE, all sharing, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT.
        SafeFileHandle handle = CreateFileW(path, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        int returned;
        Assert(
            !handle.IsInvalid
                && DeviceIoControl(handle, 0x900A4, data, data.Length, IntPtr.Zero, 0, out returned, IntPtr.Zero),
            "The test reparse point could not be set: " + path
        );
        return handle;
    }

    // The reparse data of a junction to target.
    private static byte[] JunctionReparseData(string target)
    {
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target),
            print = Encoding.Unicode.GetBytes(target),
            data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)(data.Length - 8)).CopyTo(data, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(data, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(data, 12);
        BitConverter.GetBytes((ushort)print.Length).CopyTo(data, 14);
        substitute.CopyTo(data, 16);
        print.CopyTo(data, 16 + substitute.Length + 2);
        return data;
    }

    // The reparse data of a made-up tag with the name-surrogate bit, which the full walk refuses as it does a link.
    private static byte[] SurrogateReparseData()
    {
        var data = new byte[28];
        BitConverter.GetBytes(0x2000F00Du).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)4).CopyTo(data, 4);
        new Guid("5b0f1c2e-1111-4222-8333-444455556666").ToByteArray().CopyTo(data, 8);
        return data;
    }

    // A folder's listing can show a link as an ordinary folder or file: a junction whose maker still holds it open, and
    // a file made a reparse point through another hard link. A read of the map refuses each as the full walk does.
    private static void RunFolderLinkStaleListings(string parent)
    {
        const string id = "ln-fls";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string key = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip"),
                root = storage.LocalWorkspacePath(id),
                target = Path.Combine(parent, "ln-fls-target"),
                organization = Path.Combine(root, "Organizations", "HLD"),
                folder = Path.Combine(organization, "HLD SAAR"),
                leaf = Path.Combine(organization, "HLD NDA", "Leaf.pdf.zip"),
                twice = Path.Combine(organization, "HLD DTA Training", "Twice.pdf.zip"),
                other = Path.Combine(target, "Twice.bin");
            LongNameCommit(system, storage);
            object recorded = MoveLedgerMap(storage, id)[key]["localPath"];
            string original = Json.Serialize(MoveLedgerMap(storage, id));
            foreach (string made in new[] { target, folder, leaf, Path.GetDirectoryName(twice) })
                Directory.CreateDirectory(made);
            File.WriteAllBytes(Path.Combine(target, "Inside.pdf.zip"), PdfBytes());
            File.WriteAllBytes(twice, PdfBytes());
            var cases = new[]
            {
                Tuple.Create("Organizations/HLD/HLD SAAR/Inside.pdf.zip", folder, "A folder made a junction"),
                Tuple.Create("Organizations/HLD/HLD NDA/Leaf.pdf.zip", leaf, "A recorded name made a junction"),
                Tuple.Create("Organizations/HLD/HLD DTA Training/Twice.pdf.zip", twice, "A file made a reparse point"),
            };
            foreach (var item in cases)
            {
                var map = MoveLedgerMap(storage, id);
                map[key]["localPath"] = item.Item1;
                InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
                string read = null;
                int[] counts = FolderLinkCounts(() => read = RefusalMessage(() => MoveLedgerMap(storage, id)));
                Assert(
                    read == null && counts[2] == 0,
                    item.Item3 + ": before that, the entry is read and no path is walked. " + read
                );
                bool file = item.Item2 == twice;
                Assert(!file || CreateHardLinkW(other, twice, IntPtr.Zero), "The test hard link could not be made.");
                SafeFileHandle handle = file
                    ? SetReparsePointHeld(other, SurrogateReparseData())
                    : SetReparsePointHeld(item.Item2, JunctionReparseData(target));
                try
                {
                    // The read comes first: the full walk asks for the path by name, which corrects the listing.
                    read = RefusalMessage(() => MoveLedgerMap(storage, id));
                    string direct = RefusalMessage(() => InvokePrivate(null, "RecordedPathUnder", root, item.Item1));
                    Assert(
                        direct != null && direct.Contains("symbolic link or junction") && read == direct,
                        item.Item3 + " is refused by a read of the map as by the full walk: " + read + " | " + direct
                    );
                }
                finally
                {
                    handle.Dispose();
                    if (file)
                    {
                        File.Delete(twice);
                        File.Delete(other);
                    }
                    else
                        Directory.Delete(item.Item2, false);
                }
                map[key]["localPath"] = recorded;
                InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            }
            Assert(
                Json.Serialize(MoveLedgerMap(storage, id)) == original,
                "The test's local paths are taken out again."
            );
        }
    }

    // A first-time organize of a committed Document reads the map from its file four times on its own route. As the
    // one item of a batch it reads it once, because a batch holds a copy of the map (HeldEvidenceMap).
    private static void RunFolderLinkOrganizeReads(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "ln-flc-organize");
        using (fixture.Storage)
        {
            string source = (string)CommitDocument(fixture, "Counted")["path"],
                batched = (string)CommitDocument(fixture, "CountedInBatch")["path"];
            Dictionary<string, object> organize = null,
                item = null;
            int[] counts = FolderLinkCounts(() =>
                    organize = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training"))
                ),
                inBatch = FolderLinkCounts(() => item = OrganizeBatchItem(fixture, batched, "DTA Training"));
            Assert(
                Equals(organize["queued"], true) && counts[0] == 4 && counts[2] == 0,
                "A first-time organize reads the map four times and walks no path of it. " + String.Join(",", counts)
            );
            Assert(
                Equals(item["queued"], true) && inBatch[0] == 1 && inBatch[2] == 0,
                "The same organize as a batch item reads the map once. " + String.Join(",", inBatch)
            );
        }
    }
}
