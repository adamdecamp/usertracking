using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Another computer's Document whose path fits the system folder but not this computer's local copy
// (PortableLongNames.cs). It blocks nothing here: opening the system, status, Sync, reading, both kinds of Commit and
// work on other Documents go on, and its record, its file and its name stay as they are. The two computers are two
// storage objects with local copies of different lengths. Maps an earlier release left, names at the limit and unsafe
// paths are in PortableLongNamesCasesTests.cs, local files in PortableLongNamesLocalTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class LongNameSystem
    {
        public string Parent;
        public string SystemId;
        public string Shared;
        public readonly List<Dictionary<string, object>> Artifacts = new List<Dictionary<string, object>>();
        public string Organization = "GOV";
        public int Revision;

        // The other computer's Document: its name, its path and its ZIP.
        public string Name;
        public string Relative;
        public byte[] Zip;
    }

    private static void RunLongNames(string parent)
    {
        RunLongNameOpenAndSync(parent);
        RunLongNameForegroundCommit(parent);
        RunLongNameBackgroundCommit(parent);
        RunLongNameActions(parent);
        RunLongNameLooseCopies(parent);
        RunLongNameOrganization(parent);
        RunLongNameOutlook(parent);
        RunLongNameCases(parent);
        RunLongNameLocalFiles(parent);
    }

    // One operator's launcher. This computer's local copy is 20 characters longer than the other one's: both folders are
    // long enough (79) for the short form of the local copy's name (PortableWorkspaceReconciliation.cs).
    private static PortableStorage LongNamePc(LongNameSystem system, bool other)
    {
        string cache = Path.Combine(system.Parent, system.SystemId + (other ? "-a" : "-b"));
        cache = PathOfLength(cache, Math.Max(cache.Length, 79) + (other ? 0 : 20));
        var storage = new PortableStorage(
            "DOMAIN\\" + system.SystemId + (other ? "-a" : "-b"),
            Path.Combine(cache, "mappings.json")
        );
        Assert(
            storage.MapForFullSession(system.SystemId, system.Shared, LongNameSession(other)),
            "The test takes Full Access."
        );
        return storage;
    }

    private static string LongNameSession(bool other)
    {
        return other ? "long-name-other-session" : "long-name-this-session";
    }

    private static byte[] LongNameRequest(LongNameSystem system)
    {
        var request =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    Encoding.UTF8.GetString(
                        PathLengthOrganizationRequest(system.Organization, system.Artifacts.Cast<object>().ToArray())
                    )
                );
        var user =
            (Dictionary<string, object>)((object[])((Dictionary<string, object>)request["database"])["users"])[0];
        user["middle"] = "R" + system.Revision++;
        return Encoding.UTF8.GetBytes(Json.Serialize(request));
    }

    private static Dictionary<string, object> LongNameCommit(LongNameSystem system, PortableStorage storage)
    {
        return Decode(storage.PublishWorkspace(system.SystemId, LongNameRequest(system)));
    }

    private static string AddLongNameDocument(LongNameSystem system, PortableStorage storage, string name)
    {
        string relative = PathLengthSaar + name;
        storage.StoreEvidencePdf(system.SystemId, "GOV", "SAAR", name, TaggedPdf(name));
        byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, system.SystemId, relative));
        system.Artifacts.Add(PathLengthArtifact("SAAR", relative, zip));
        return relative;
    }

    // The other computer commits a Document whose path is 5 characters too long for this one, and closes the system.
    private static LongNameSystem NewLongNameSystem(string parent, string systemId)
    {
        var system = new LongNameSystem
        {
            Parent = parent,
            SystemId = systemId,
            Shared = Path.Combine(parent, systemId + "-share"),
        };
        Directory.CreateDirectory(system.Shared);
        int here;
        using (PortableStorage storage = LongNamePc(system, false))
        {
            here = storage.LocalWorkspacePath(systemId).Length;
            storage.ReleaseLease(systemId, LongNameSession(false));
        }
        system.Name = PathLengthName(here, PathLengthSaar, 264);
        using (PortableStorage other = LongNamePc(system, true))
        {
            LongNameCommit(system, other);
            system.Relative = AddLongNameDocument(system, other, system.Name);
            LongNameCommit(system, other);
            other.ReleaseLease(systemId, LongNameSession(true));
        }
        system.Zip = File.ReadAllBytes(LongNameSharePath(system, system.Relative));
        return system;
    }

    private static string LongNameSharePath(LongNameSystem system, string relative)
    {
        return Path.Combine(system.Shared, relative.Replace('/', '\\'));
    }

    // The other computer's Document is recorded once under its own name and its file is unchanged, and every recorded
    // Document is on the system folder.
    private static void LongNameKept(LongNameSystem system, PortableStorage storage, string when)
    {
        var fixture = new MoveFixture { SystemId = system.SystemId, Shared = system.Shared };
        string[] paths = ReadOnlyPaths(fixture),
            missing = paths.Where(path => !File.Exists(LongNameSharePath(system, path))).ToArray();
        Assert(
            paths.Count(path => path == system.Relative) == 1
                && missing.Length == 0
                && File.ReadAllBytes(LongNameSharePath(system, system.Relative)).SequenceEqual(system.Zip)
                && storage.ReadRelativeFile(system.SystemId, system.Relative).SequenceEqual(system.Zip),
            when + ": the other computer's Document stays recorded, stored and readable. " + String.Join(", ", paths)
        );
    }

    private static Dictionary<string, object> LongNameStatus(PortableStorage storage, string systemId)
    {
        var request = new Dictionary<string, object> { { "stateHash", new string('a', 64) } };
        return Decode(storage.WorkspaceStatus(systemId, Encoding.UTF8.GetBytes(Json.Serialize(request))));
    }

    private static string[] LongNameWarnings(Dictionary<string, object> result)
    {
        return Strings(result["completionErrors"]);
    }

    // Opening the system, status, the organization list, daily Sync, its listing and a Full Rescan.
    private static void RunLongNameOpenAndSync(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-open");
        string id = system.SystemId;
        using (PortableStorage storage = LongNamePc(system, false))
        {
            var opened = Decode(storage.VerifyLatest(id, "system-1", true));
            Assert(Equals(opened["healthy"], true), "The system opens.");
            string waiting = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_26SEP2026.pdf.zip");
            storage.SaveSystemState(id, LongNameRequest(system));
            Assert(
                storage.ReadRelativeFile(id, waiting).Length > 0
                    && storage.ReadRelativeFile(id, system.Relative).SequenceEqual(system.Zip)
                    && storage.EvidenceLocation(id, system.Relative) == LongNameSharePath(system, system.Relative),
                "The long Document and another Document open."
            );
            var status = LongNameStatus(storage, id);
            Assert(Convert.ToInt32(status["pendingEvidenceCount"]) == 1, "Status counts the waiting Document only.");
            Assert(
                storage.ListOrganizations(id).Contains("GOV")
                    && !storage.ScanWithJournal(id, "long-names", false).Contains(system.Name)
                    && storage.ScanWithJournal(id, "long-names", true).Contains(system.Name),
                "Daily Sync lists local files only; a Full Rescan lists the long Document."
            );
            string listing = storage.ListEvidenceLocations(id, null, false);
            Assert(listing.Contains(system.Name), "The Sync listing has the recorded Document. " + listing);
            LongNameCommit(system, storage);
            LongNameKept(system, storage, "Commit after Sync");
        }
    }

    // The first Commit of a new local copy, with and without a new Document, and later Commits.
    private static void RunLongNameForegroundCommit(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-fore");
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(system.SystemId, "system-1", true);
            Dictionary<string, object> first = LongNameCommit(system, storage);
            Assert(LongNameWarnings(first).Length == 0, "The first Commit has no warning. " + Json.Serialize(first));
            LongNameKept(system, storage, "First Commit");
            foreach (string day in new[] { "26", "27" })
            {
                string added = AddLongNameDocument(
                    system,
                    storage,
                    "Sample_Person_(GOV)_GEN_SAAR_" + day + "SEP2026.pdf.zip"
                );
                Dictionary<string, object> result = LongNameCommit(system, storage);
                Assert(
                    Convert.ToInt32(result["publishedFiles"]) == 1
                        && Convert.ToInt32(result["completedFiles"]) == 1
                        && LongNameWarnings(result).Length == 0
                        && File.Exists(LongNameSharePath(system, added)),
                    "A new Document commits next to the long one. " + Json.Serialize(result)
                );
                LongNameKept(system, storage, "Commit of a new Document");
            }
        }
    }

    // The background job commits as the foreground Commit does, also as the first Commit of this local copy.
    private static void RunLongNameBackgroundCommit(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-back");
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(system.SystemId, "system-1", true);
            string added = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_26SEP2026.pdf.zip");
            PortableStorage.CommitJob job = storage.CreateCommitJob(system.SystemId, LongNameRequest(system));
            Assert(
                storage.HandOffLeaseToCommitJob(system.SystemId, LongNameSession(false), job),
                "The page's lease is handed to the job."
            );
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(
                system.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && File.Exists(LongNameSharePath(system, added)),
                "The background Commit completes. " + run.Outcome + " " + run.Message
            );
            Assert(
                storage.AcquireLease(system.SystemId, LongNameSession(false)),
                "The page takes Full Access again after the job."
            );
            LongNameKept(system, storage, "Background Commit");
        }
    }

    // What the operator can do with the long Document itself: Archive gives it a name that fits, and Rework, which needs a
    // longer working copy, and a Rename to another long name are refused. A shorter name puts it right for every computer.
    private static void RunLongNameActions(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-act");
        string id = system.SystemId;
        const string shorter = "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip";
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(id, "system-1", true);
            LongNameCommit(system, storage);
            int here = storage.LocalWorkspacePath(id).Length;
            string over = PathLengthName(here, PathLengthSaar, 262);
            RefusedForLength(
                storage,
                id,
                "Rename to another long name",
                over,
                LocalSide,
                3,
                () => storage.NormalizeEvidenceFilename(id, system.Relative, over)
            );
            // <local copy>\System\Rework Sources\<32>\<name>
            RefusedForLength(
                storage,
                id,
                "Rework",
                system.Name,
                LocalSide,
                here + 56 + system.Name.Length - 259,
                () => storage.MoveEvidenceToRework(id, system.Relative)
            );
            Assert(
                !Directory.Exists(Path.Combine(storage.LocalWorkspacePath(id), "System", "Rework Sources")),
                "A refused Rework leaves no folder."
            );
            string archived = Convert.ToString(
                Decode(storage.ArchiveEvidence(id, system.Relative, "", false, Sha256(system.Zip)))["archived"]
            );
            Assert(
                here + 1 + archived.Length <= 259 && archived.EndsWith("_25SEP2026.pdf.zip", StringComparison.Ordinal),
                "Archive gives the long Document a name that fits this computer too. " + archived
            );
            Dictionary<string, object> artifact = system.Artifacts[0];
            PointArtifact(artifact, archived);
            LongNameCommit(system, storage);
            Assert(
                File.ReadAllBytes(LongNameSharePath(system, archived)).SequenceEqual(system.Zip)
                    && !File.Exists(LongNameSharePath(system, system.Relative)),
                "Commit archives the long Document."
            );
        }
        system = NewLongNameSystem(parent, "ln-ren");
        id = system.SystemId;
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(id, "system-1", true);
            storage.NormalizeEvidenceFilename(id, system.Relative, shorter);
            // The rename can be taken back while it waits: the long name is not a new one.
            storage.NormalizeEvidenceFilename(id, PathLengthSaar + shorter, system.Name);
            Assert(LedgerCount(MoveLedgerMap(storage, id)) == 0, "Renaming back cancels the waiting move.");
            storage.NormalizeEvidenceFilename(id, system.Relative, shorter);
            PointArtifact(system.Artifacts[0], PathLengthSaar + shorter);
            LongNameCommit(system, storage);
            Assert(
                File.ReadAllBytes(LongNameSharePath(system, PathLengthSaar + shorter)).SequenceEqual(system.Zip)
                    && !File.Exists(LongNameSharePath(system, system.Relative))
                    && Equals(LongNameCommit(system, storage)["evidenceFastPath"], true),
                "The long Document is renamed at Commit and nothing is left to do."
            );
        }
    }

    // A loose copy of the long Document in this computer's organization folder, as a ZIP and as a PDF that is recorded as
    // one: the Document stays as recorded and the copy stays where it is, on the first Commit and later.
    private static void RunLongNameLooseCopies(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-loose");
        string id = system.SystemId;
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(id, "system-1", true);
            string organization = Path.Combine(storage.LocalWorkspacePath(id), "Organizations", "GOV"),
                pdfName = system.Name.Substring(0, system.Name.Length - ".zip".Length),
                stored = LongNameSharePath(system, PathLengthSaar + pdfName);
            byte[] pdf = TaggedPdf("recorded as a PDF");
            File.WriteAllBytes(Path.Combine(organization, system.Name), system.Zip);
            for (int commit = 0; commit < 3; commit++)
            {
                if (commit == 1)
                {
                    File.WriteAllBytes(stored, pdf);
                    File.WriteAllBytes(Path.Combine(organization, pdfName), pdf);
                    system.Artifacts.Add(PathLengthArtifact("SAAR", PathLengthSaar + pdfName, pdf));
                }
                Dictionary<string, object> result = LongNameCommit(system, storage);
                Assert(
                    LongNameWarnings(result).Length == 0
                        && Convert.ToInt32(result["publishedFiles"]) == 0
                        && File.ReadAllBytes(Path.Combine(organization, system.Name)).SequenceEqual(system.Zip)
                        && Directory.GetFiles(Path.GetDirectoryName(stored)).Length == (commit == 0 ? 1 : 2),
                    "A loose copy is not stored again. " + commit + " " + Json.Serialize(result)
                );
                LongNameKept(system, storage, "Commit " + commit + " with loose copies");
            }
            Assert(
                File.ReadAllBytes(Path.Combine(organization, pdfName)).SequenceEqual(pdf)
                    && File.ReadAllBytes(stored).SequenceEqual(pdf),
                "The PDF is neither compressed nor removed."
            );
        }
    }

    // An organization the other computer added, whose Complete folder is too long for this computer's local copy.
    private static void RunLongNameOrganization(string parent)
    {
        var system = new LongNameSystem
        {
            Parent = parent,
            SystemId = "ln-org",
            Shared = Path.Combine(parent, "ln-org-share"),
        };
        const string id = "ln-org";
        Directory.CreateDirectory(system.Shared);
        int here;
        using (PortableStorage storage = LongNamePc(system, false))
        {
            here = storage.LocalWorkspacePath(id).Length;
            storage.ReleaseLease(id, LongNameSession(false));
        }
        // <local copy>\Organizations\<organization>\<organization> Complete is over 247 characters.
        string organization = "SAMPLE" + new string('X', (248 - here - 25 + 1) / 2 - 6),
            folder = "Organizations/" + organization + "/" + organization + " SAAR/",
            name = "S_SAAR_25SEP2026.pdf.zip";
        system.Organization = organization;
        using (PortableStorage other = LongNamePc(system, true))
        {
            LongNameCommit(system, other);
            other.StoreEvidencePdf(id, organization, "SAAR", name, PdfBytes());
            system.Relative = folder + name;
            system.Zip = File.ReadAllBytes(LocalEvidenceFile(other, id, folder + name));
            system.Artifacts.Add(PathLengthArtifact("SAAR", folder + name, system.Zip));
            LongNameCommit(system, other);
            other.ReleaseLease(id, LongNameSession(true));
        }
        using (PortableStorage storage = LongNamePc(system, false))
        {
            storage.VerifyLatest(id, "system-1", true);
            Assert(storage.ListOrganizations(id).Contains(organization), "The organization is listed.");
            LongNameCommit(system, storage);
            storage.ScanWithJournal(id, "long-names", false);
            LongNameKept(system, storage, "Commit with a long organization name");
            Assert(
                LocalLength(storage, id, system.Relative) > 259
                    && Convert
                        .ToString(Decode(storage.MoveEvidenceToRework(id, system.Relative))["reworked"])
                        .StartsWith("Organizations/" + organization + "/REWORK_S_SAAR_", StringComparison.Ordinal),
                "Rework needs no file at the Document's own name, so it works."
            );
            string longer = organization + "Y",
                made = Path.Combine(storage.LocalWorkspacePath(id), "Organizations", longer);
            Assert(
                RefusedText(() => storage.CreateOrganization(id, longer)).Contains("too long for Windows")
                    && !Directory.Exists(made),
                "A new organization whose folders do not fit is refused and leaves no folder."
            );
        }
    }

    // The Outlook intake reads a recorded Document from the system folder when its name is too long for the local copy.
    private static void RunLongNameOutlook(string parent)
    {
        LongNameSystem system = NewLongNameSystem(parent, "ln-mail");
        using (PortableStorage storage = LongNamePc(system, false))
        {
            var zip = new OutlookRecordedZip { Path = system.Relative };
            object found = InvokePrivate(
                null,
                "OutlookRecordedEvidencePath",
                zip,
                storage.LocalWorkspacePath(system.SystemId),
                system.Shared,
                new Dictionary<string, string>()
            );
            Assert(
                Convert.ToString(found) == LongNameSharePath(system, system.Relative),
                "Outlook finds the recorded file on the system folder. " + found
            );
        }
    }
}
