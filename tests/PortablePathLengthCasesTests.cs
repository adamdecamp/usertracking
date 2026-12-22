using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Path length, more cases (PortablePathLength.cs): a PDF is measured as the ZIP that Commit stores, a Commit that is
// refused changes no waiting PDF, the system folder's side of Organize, Rename and Relabel, folders too deep for
// Commit's temporary names, Unarchive, and the text for an archive folder with little room. The helpers are in
// PortablePathLengthTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string PathLengthArchive = "Organizations/GOV/GOV Archive/2026-01-02/";
    private const string PathLengthRetained = "Organizations/GOV/GOV Complete/Pending Upload/";

    private static void RunPathLengthCases(string parent)
    {
        RunPathLengthPdfNames(parent);
        RunPathLengthCommitZipShared(parent);
        RunPathLengthCommitZipRetained(parent);
        RunPathLengthCommitZipStored(parent);
        RunPathLengthWaitingShared(parent);
        RunPathLengthMovesAgain(parent);
        RunPathLengthCopyRoom(parent);
        RunPathLengthMoveRoom(parent);
        RunPathLengthReviewedName(parent);
        RunPathLengthUnarchive(parent);
        RunPathLengthArchiveRoom(parent);
    }

    // A waiting Document written straight into the local copy and its map, as an earlier release could leave it: the
    // actions refuse a name this long. localFolder is where the file is; relative is where Commit stores it.
    private static void PutWaiting(
        PortableStorage storage,
        string systemId,
        string localFolder,
        string relative,
        byte[] bytes
    )
    {
        string local = localFolder + Path.GetFileName(relative),
            path = Path.Combine(storage.LocalWorkspacePath(systemId), local.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
        var map = MoveLedgerMap(storage, systemId);
        map[relative] = new Dictionary<string, object>
        {
            { "destination", relative },
            { "localPath", local },
            { "sha256", Sha256(bytes) },
            { "pending", true },
        };
        InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
    }

    private static Dictionary<string, object> PathLengthArtifact(string kind, string relative, byte[] bytes)
    {
        return new Dictionary<string, object>
        {
            { "kind", kind },
            { "filename", Path.GetFileName(relative) },
            { "path", relative },
            { "sha256", Sha256(bytes) },
        };
    }

    // The records of a user in organization, which is long enough to make its folders deep.
    private static byte[] PathLengthOrganizationRequest(string organization, params object[] artifacts)
    {
        var request =
            (Dictionary<string, object>)
                Json.DeserializeObject(Encoding.UTF8.GetString(ChangedEvidenceRequest(artifacts)));
        var user =
            (Dictionary<string, object>)((object[])((Dictionary<string, object>)request["database"])["users"])[0];
        user["organization"] = organization;
        return Encoding.UTF8.GetBytes(Json.Serialize(request));
    }

    private static string RefusedText(Action action)
    {
        try
        {
            action();
            return "";
        }
        catch (Exception error)
        {
            return PathLengthText(error);
        }
    }

    // Commit stores <name>.pdf as <name>.pdf.zip, so Organize, Rename and Relabel measure that name, and Archive makes room
    // for it.
    private static void RunPathLengthPdfNames(string parent)
    {
        const string id = "pl-pdf",
            kept = "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf";
        using (PortableStorage storage = PathLengthStorage(parent, id))
        {
            int root = storage.LocalWorkspacePath(id).Length;
            string organization = Path.Combine(storage.LocalWorkspacePath(id), "Organizations", "GOV"),
                over = PathLengthName(root, PathLengthSaar, 256, "GEN_SAAR", ".pdf"),
                fits = PathLengthName(root, PathLengthSaar, 255, "GEN_SAAR", ".pdf");
            foreach (string loose in new[] { over, kept })
                File.WriteAllBytes(Path.Combine(organization, loose), TaggedPdf(loose));
            Action organize = () => storage.OrganizeEvidence(id, "Organizations/GOV/" + over, "SAAR"),
                rename = () => storage.NormalizeEvidenceFilename(id, PathLengthSaar + kept, over),
                relabel = () => storage.RelabelUserEvidence(id, PathLengthSaar + kept, "GOV", "SAAR", over);
            RefusedForLength(storage, id, "Organize of a PDF", over + ".zip", LocalSide, 1, organize);
            File.Delete(Path.Combine(organization, over));
            storage.OrganizeEvidence(id, "Organizations/GOV/" + kept, "SAAR");
            RefusedForLength(storage, id, "Rename of a PDF", over + ".zip", LocalSide, 1, rename);
            RefusedForLength(storage, id, "Relabel of a PDF", over + ".zip", LocalSide, 1, relabel);
            storage.NormalizeEvidenceFilename(id, PathLengthSaar + kept, fits);
            storage.PublishWorkspace(
                id,
                ChangedEvidenceRequest(PathLengthArtifact("SAAR", PathLengthSaar + fits, TaggedPdf(kept)))
            );
            Assert(
                File.Exists(Path.Combine(parent, id + "-share", PathLengthSaar.Replace('/', '\\') + fits + ".zip")),
                "A PDF whose ZIP is exactly at the limit is committed."
            );
        }
        const string archive = "pl-pdfa";
        using (PortableStorage storage = PathLengthStorage(parent, archive, 156))
        {
            string today = "Organizations/GOV/GOV Archive/" + DateTime.UtcNow.ToString("yyyy-MM-dd") + "/",
                name = PathLengthName(156, today, 257, "DoD_Cyber_Cert", ".pdf");
            PutWaiting(storage, archive, "Organizations/GOV/", PathLengthCert + name, TaggedPdf("pdf archive"));
            string archived = Convert.ToString(
                Decode(storage.ArchiveEvidence(archive, PathLengthCert + name, ""))["archived"]
            );
            Assert(
                157 + archived.Length + ".zip".Length <= 259
                    && archived.EndsWith("_25SEP2026.pdf", StringComparison.Ordinal),
                "Archive of a PDF makes room for its ZIP. " + archived
            );
        }
    }

    // The system folder is the longer side: Commit refuses the PDF's ZIP before it replaces the PDF, and the recorded
    // PDF can then be given the shorter name the message asks for and committed.
    private static void RunPathLengthCommitZipShared(string parent)
    {
        const string id = "pl-czip",
            shorter = "Sample_Person_(GOV)_GEN_SAAR_26SEP2026.pdf";
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            string name = PathLengthName(156, PathLengthSaar, 257, "GEN_SAAR", ".pdf");
            byte[] pdf = TaggedPdf("path length commit zip");
            PutWaiting(storage, id, "Organizations/GOV/", PathLengthSaar + name, pdf);
            RefusedForLength(
                storage,
                id,
                "Commit of a PDF",
                name + ".zip",
                SharedSide,
                2,
                () =>
                    storage.PublishWorkspace(
                        id,
                        ChangedEvidenceRequest(PathLengthArtifact("SAAR", PathLengthSaar + name, pdf))
                    )
            );
            storage.NormalizeEvidenceFilename(id, PathLengthSaar + name, shorter);
            storage.PublishWorkspace(
                id,
                ChangedEvidenceRequest(PathLengthArtifact("SAAR", PathLengthSaar + shorter, pdf))
            );
            Assert(
                File.Exists(
                    Path.Combine(
                        PathOfLength(Path.Combine(parent, id + "-share"), 156),
                        PathLengthSaar.Replace('/', '\\') + shorter + ".zip"
                    )
                ),
                "The recorded PDF is renamed as the message says and committed."
            );
        }
    }

    // The same for a retained PDF, which no record names: on the local side and on the system folder's side.
    private static void RunPathLengthCommitZipRetained(string parent)
    {
        foreach (int shared in new[] { 0, 156 })
        {
            string id = shared == 0 ? "pl-ret" : "pl-rets";
            using (PortableStorage storage = PathLengthStorage(parent, id, shared))
            {
                int root = shared == 0 ? storage.LocalWorkspacePath(id).Length : shared;
                string name = PathLengthName(root, PathLengthArchive, 257, "DoD_Cyber_Cert", ".pdf");
                PutWaiting(storage, id, "Organizations/GOV/", PathLengthArchive + name, TaggedPdf("retained"));
                RefusedForLength(
                    storage,
                    id,
                    "Commit of a retained PDF",
                    name + ".zip",
                    shared == 0 ? LocalSide : SharedSide,
                    2,
                    () => storage.PublishWorkspace(id, ChangedEvidenceRequest())
                );
            }
        }
    }

    // A ZIP with the same PDF that is already in a system folder too deep for Commit's temporary name needs no copy, so
    // the Commit is not refused; with a different PDF there, it is, and the waiting PDF stays.
    private static void RunPathLengthCommitZipStored(string parent)
    {
        const string organization = "SAMPLELONGORGANIZATIONXY",
            folder = "Organizations/" + organization + "/" + organization + " SAAR/",
            name = "Sample_SAAR_25SEP2026.pdf";
        foreach (bool same in new[] { false, true })
        {
            string id = same ? "pl-same" : "pl-diff",
                shared = PathOfLength(Path.Combine(parent, id + "-share"), 156),
                stored = Path.Combine(shared, folder.Replace('/', '\\') + name + ".zip");
            byte[] pdf = TaggedPdf("already stored");
            using (PortableStorage storage = PathLengthStorage(parent, id, 156))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(stored));
                File.WriteAllBytes(stored, EvidenceZip(name, same ? pdf : TaggedPdf("another file")));
                PutWaiting(storage, id, "Organizations/" + organization + "/", folder + name, pdf);
                Action commit = () =>
                    storage.PublishWorkspace(
                        id,
                        PathLengthOrganizationRequest(organization, PathLengthArtifact("SAAR", folder + name, pdf))
                    );
                if (same)
                    commit();
                else
                    RefusedForLength(
                        storage,
                        id,
                        "Commit of a PDF to a folder too deep for Commit",
                        name + ".zip",
                        SharedSide,
                        157 + folder.Length + 46 - 259,
                        commit
                    );
                Assert(
                    Directory.GetFiles(Path.GetDirectoryName(stored)).Length == 1,
                    "The ZIP on the system folder is the only file there."
                );
            }
        }
    }

    // The system folder's side of the actions on a Document that waits for Commit.
    private static void RunPathLengthWaitingShared(string parent)
    {
        const string id = "pl-wait",
            name = "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip";
        using (PortableStorage storage = PathLengthStorage(parent, id, 150))
        {
            string over = PathLengthName(150, PathLengthSaar, 262),
                loose = over.Substring(0, over.Length - ".zip".Length);
            Action organize = () => storage.OrganizeEvidence(id, "Organizations/GOV/" + loose, "SAAR"),
                rename = () => storage.NormalizeEvidenceFilename(id, PathLengthSaar + name, over),
                relabel = () => storage.RelabelUserEvidence(id, PathLengthSaar + name, "GOV", "SAAR", over);
            storage.StoreEvidencePdf(id, "GOV", "SAAR", name, PdfBytes());
            RefusedForLength(storage, id, "Rename of a waiting Document", over, SharedSide, 3, rename);
            RefusedForLength(storage, id, "Relabel of a waiting Document", over, SharedSide, 3, relabel);
            File.WriteAllBytes(
                Path.Combine(storage.LocalWorkspacePath(id), "Organizations", "GOV", loose),
                TaggedPdf("path length organize")
            );
            RefusedForLength(storage, id, "Organize for the system folder", over, SharedSide, 3, organize);
        }
    }

    // A committed Document whose move already waits, and a Relabel to an organization the local copy has no folders for.
    private static void RunPathLengthMovesAgain(string parent)
    {
        const string id = "pl-again",
            kind = "DoD Cyber Cert",
            committed = "Sample_Person_(GOV)_DoD_Cyber_Cert_25SEP2026.pdf.zip",
            other = "Organizations/SAMPLE/SAMPLE DoD Cyber Cert/";
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            storage.StoreEvidencePdf(id, "GOV", kind, committed, TaggedPdf("path length again"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + committed));
            storage.PublishWorkspace(
                id,
                ChangedEvidenceRequest(PathLengthArtifact(kind, PathLengthCert + committed, zip))
            );
            string organization = PathLengthName(156, other, 260, "DoD_Cyber_Cert"),
                fits = PathLengthName(156, PathLengthCert, 259, "DoD_Cyber_Cert"),
                over = PathLengthName(156, PathLengthCert, 260, "DoD_Cyber_Cert");
            Action relabel = () =>
                    storage.RelabelUserEvidence(id, PathLengthCert + committed, "SAMPLE", kind, organization),
                again = () => storage.NormalizeEvidenceFilename(id, PathLengthCert + fits, over);
            RefusedForLength(storage, id, "Relabel to a new organization", organization, SharedSide, 1, relabel);
            storage.NormalizeEvidenceFilename(id, PathLengthCert + committed, fits);
            RefusedForLength(storage, id, "A second Rename before Commit", over, SharedSide, 1, again);
        }
    }

    // A waiting ZIP whose folder on the system folder is too deep for the name Commit writes first: the Commit says so
    // and does not create the folder.
    private static void RunPathLengthCopyRoom(string parent)
    {
        const string id = "pl-room",
            organization = "SAMPLELONGORGANIZATIONXY",
            folder = "Organizations/" + organization + "/" + organization + " SAAR/",
            name = "Sample_SAAR_25SEP2026.pdf.zip";
        string shared = PathOfLength(Path.Combine(parent, id + "-share"), 156);
        byte[] zip = EvidenceZip(name.Substring(0, name.Length - 4), PdfBytes());
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            PutWaiting(storage, id, "Organizations/" + organization + "/", folder + name, zip);
            string text = RefusedText(() =>
                storage.PublishWorkspace(
                    id,
                    PathLengthOrganizationRequest(organization, PathLengthArtifact("SAAR", folder + name, zip))
                )
            );
            Assert(
                text.Contains(name)
                    && text.Contains(
                        "The file's folder in the system folder is "
                            + (157 + folder.Length + 46 - 259)
                            + " characters too long to write the file there."
                    ),
                "Commit says that the folder on the system folder is too long. " + text
            );
            Assert(
                !Directory.Exists(Path.Combine(shared, folder.Replace('/', '\\'))),
                "The refused copy creates no folder on the system folder."
            );
        }
    }

    // The end of the review reason: what a shorter path to the system folder costs.
    private const string PathLengthLocalCopyWarning = "that starts a new local copy without your uncommitted changes.";

    private static string PathLengthReviewLine(PortableStorage storage, string systemId)
    {
        return AuditActions(storage, systemId, "COMMIT FILE MOVE REVIEW: ").Single();
    }

    // A move left for review because its new path is too long, whose file was then put at that path through a shorter
    // one. A request that still names the path stops the Commit with the length: its record is right, and pointing it
    // back at the old name would name no file.
    private static void RunPathLengthReviewedName(string parent)
    {
        const string id = "pl-rname",
            organization = "GOV",
            kind = "DoD Cyber Cert",
            folder = "Organizations/GOV/GOV DoD Cyber Cert/",
            name = "Sample_DoD_Cyber_Cert_25SEP2026.pdf.zip",
            queued = "Sample_DoD_Cyber_Cert_26SEP2026.pdf.zip";
        string shared = PathOfLength(Path.Combine(parent, id + "-share"), 156),
            over = PathLengthName(shared.Length, folder, 262, "DoD_Cyber_Cert"),
            link = Path.Combine(parent, "pl-r");
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            storage.StoreEvidencePdf(id, organization, kind, name, TaggedPdf("path length reviewed name"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, folder + name));
            storage.PublishWorkspace(
                id,
                PathLengthOrganizationRequest(organization, PathLengthArtifact(kind, folder + name, zip))
            );
            storage.NormalizeEvidenceFilename(id, folder + name, queued);
            var map = MoveLedgerMap(storage, id);
            Dictionary<string, object> entry = map[folder + queued];
            map.Remove(folder + queued);
            entry["destination"] = folder + over;
            map[folder + over] = entry;
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            byte[] request = PathLengthOrganizationRequest(organization, PathLengthArtifact(kind, folder + over, zip));
            storage.PublishWorkspace(id, request);
            string reason = Convert.ToString(
                ((Dictionary<string, object>)MoveLedgerMap(storage, id)[folder + name]["shareMoveReview"])["reason"]
            );
            Assert(
                reason.Contains("The file's path in the system folder is 3 characters too long")
                    && reason.EndsWith(PathLengthLocalCopyWarning, StringComparison.Ordinal)
                    && PathLengthReviewLine(storage, id)
                        .Contains("3 characters too long (the limit is 259); records keep "),
                "The review says the whole reason. " + reason + " " + PathLengthReviewLine(storage, id)
            );
            string records = storage.ReadManifest(id);
            MakeShareJunction(link, Path.Combine(shared, folder.TrimEnd('/').Replace('/', '\\')));
            try
            {
                File.Move(Path.Combine(link, name), Path.Combine(link, over));
                RefusedForLength(
                    storage,
                    id,
                    "Commit of a record whose file is at a name",
                    over,
                    SharedSide,
                    3,
                    () => storage.PublishWorkspace(id, request)
                );
                Assert(
                    storage.ReadManifest(id) == records && records.Contains(folder + name),
                    "The records in the system folder did not change."
                );
                File.Move(Path.Combine(link, over), Path.Combine(link, name));
            }
            finally
            {
                Directory.Delete(link, false);
            }
        }
    }

    // The same for a waiting move. Archive is refused for such a folder; a move an earlier release queued is left for
    // review with the reason (PR 9a), so it does not stop the Commit, and the Document and its record stay where they
    // were.
    private static void RunPathLengthMoveRoom(string parent)
    {
        const string id = "pl-mroom",
            organization = "SAMPLEORGXYZ",
            kind = "DoD Cyber Cert",
            folder = "Organizations/" + organization + "/" + organization + " " + kind + "/",
            name = "Sample_DoD_Cyber_Cert_25SEP2026.pdf.zip",
            queued = "Sample_DoD_Cyber_Cert_26SEP2026.pdf.zip";
        string shared = PathOfLength(Path.Combine(parent, id + "-share"), 156),
            today = DateTime.UtcNow.ToString("yyyy-MM-dd"),
            archive = "Organizations/" + organization + "/" + organization + " Archive/" + today + "/";
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            storage.StoreEvidencePdf(id, organization, kind, name, TaggedPdf("path length move room"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, folder + name));
            storage.PublishWorkspace(
                id,
                PathLengthOrganizationRequest(organization, PathLengthArtifact(kind, folder + name, zip))
            );
            int over = 157 + archive.Length + 47 - 259;
            RefusedForLength(
                storage,
                id,
                "Archive to a folder too deep for Commit",
                name,
                SharedSide,
                over,
                () => storage.ArchiveEvidence(id, folder + name, "", false, Sha256(zip))
            );
            storage.NormalizeEvidenceFilename(id, folder + name, queued);
            var map = MoveLedgerMap(storage, id);
            Dictionary<string, object> entry = map[folder + queued];
            map.Remove(folder + queued);
            entry["destination"] = archive + name;
            entry["shareMoveAction"] = "archive";
            entry["shareMoveBucket"] = today;
            map[archive + name] = entry;
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            Dictionary<string, object> result = Decode(
                storage.PublishWorkspace(
                    id,
                    PathLengthOrganizationRequest(organization, PathLengthArtifact(kind, archive + name, zip))
                )
            );
            map = MoveLedgerMap(storage, id);
            string reason = Convert.ToString(
                    ((Dictionary<string, object>)map[folder + name]["shareMoveReview"])["reason"]
                ),
                recorded = Json.Serialize(result["manifest"]);
            Assert(
                MoveCount(result, "reviewed") == 1
                    && MoveCount(result, "applied") == 0
                    && reason.Contains("The file's folder in the system folder is " + over + " characters too long")
                    && reason.EndsWith(PathLengthLocalCopyWarning, StringComparison.Ordinal)
                    && !reason.Contains(name)
                    && recorded.Contains(folder + name)
                    && !recorded.Contains(archive + name)
                    && LedgerCount(map) == 0,
                "Commit leaves a move to a folder too deep for it for review and says by how much. " + reason
            );
            string line = PathLengthReviewLine(storage, id);
            Assert(
                line.Contains(over + " characters too long to write the file there; records keep "),
                "The audit line says by how much, and stops there. " + line
            );
            Assert(
                File.Exists(Path.Combine(shared, folder.Replace('/', '\\') + name))
                    && !Directory.Exists(Path.Combine(shared, archive.Replace('/', '\\'))),
                "The Document stays where it was and no archive folder is created."
            );
        }
    }

    // Unarchive keeps the PDF and a note beside it in the local copy; both must fit before anything is written there.
    private static void RunPathLengthUnarchive(string parent)
    {
        const string id = "pl-unarc";
        using (PortableStorage storage = PathLengthStorage(parent, id))
        {
            string root = storage.LocalWorkspacePath(id),
                system = Path.Combine(root, "System"),
                shared = Path.Combine(parent, id + "-share", PathLengthArchive.Replace('/', '\\'));
            // System/Commit Files/Unarchive/<16>/<name>.pdf.unarchive
            const string folder = "System/Commit Files/Unarchive/0123456789abcdef/";
            string over = PathLengthName(root.Length, folder, 262 - 10, "DoD_Cyber_Cert", ".pdf"),
                fits = PathLengthName(root.Length, folder, 259 - 10, "DoD_Cyber_Cert", ".pdf");
            Directory.CreateDirectory(shared);
            File.WriteAllBytes(Path.Combine(shared, over + ".zip"), EvidenceZip(over, TaggedPdf("over")));
            File.WriteAllBytes(Path.Combine(shared, "Sample.zip"), EvidenceZip(over, TaggedPdf("inside")));
            File.WriteAllBytes(Path.Combine(shared, fits + ".zip"), EvidenceZip(fits, TaggedPdf("fits")));
            foreach (string zip in new[] { over + ".zip", "Sample.zip" })
            {
                RefusedForLength(
                    storage,
                    id,
                    "Unarchive of " + zip,
                    over,
                    LocalSide,
                    3,
                    () => storage.UnarchiveEvidence(id, PathLengthArchive + zip)
                );
                Assert(
                    !Directory
                        .GetFiles(system, "*", SearchOption.AllDirectories)
                        .Any(path => path.EndsWith(".pdf") || path.EndsWith(".zip") || path.EndsWith(".unarchive")),
                    "A refused Unarchive leaves no file in the local copy: " + zip
                );
            }
            storage.UnarchiveEvidence(id, PathLengthArchive + fits + ".zip");
            Assert(
                Directory.GetFiles(system, fits + ".unarchive", SearchOption.AllDirectories).Length == 1,
                "A PDF whose note is exactly at the limit is unarchived."
            );
        }
    }

    // An archive folder with little room takes a short name, and the text says how short.
    private static void RunPathLengthArchiveRoom(string parent)
    {
        const string id = "pl-arc",
            name = "A_B_DoD_Cyber_Cert_25SEP2026.pdf.zip",
            shorter = "A_B_IA_25SEP26.pdf.zip";
        string shared = Path.Combine(parent, id + "-share"),
            cache = PathOfLength(Path.Combine(parent, id), 170 - @"\W\0123456789abcdef".Length);
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\" + id, Path.Combine(cache, "mappings.json")))
        {
            Assert(storage.MapForFullSession(id, shared, id + "-session"), "The test takes Full Access.");
            Assert(storage.LocalWorkspacePath(id).Length == 170, "The test knows the local copy's length.");
            PutWaiting(
                storage,
                id,
                "Organizations/GOV/",
                PathLengthCert + name,
                EvidenceZip(name.Substring(0, name.Length - 4), PdfBytes())
            );
            string text = RefusedText(() => storage.ArchiveEvidence(id, PathLengthCert + name, ""));
            Assert(
                text.Contains(
                    "File \""
                        + name
                        + "\": The file's path in this computer's local copy is 13 characters too long: its folder leaves room for a file name of 23 characters, ending included. Use a shorter file name or a shorter organization name. Another drive letter does not help."
                ),
                "Archive says how short the name must be. " + text
            );
            storage.ArchiveEvidence(id, PathLengthCert + name, shorter);
            Assert(
                File.Exists(
                    Path.Combine(storage.LocalWorkspacePath(id), PathLengthRetained.Replace('/', '\\') + shorter)
                ),
                "A name that short is archived."
            );
        }
        // Beside a different file with the same name on the system folder no name can be written, however short.
        string conflict = RefusedText(() =>
                InvokePrivate(
                    null,
                    "FitFilenameForDirectory",
                    @"C:\".PadRight(214, 'd'),
                    "Sample_CONFLICT_0A1B2C3D.pdf.zip",
                    ".pdf.zip",
                    true
                )
            ),
            none = RefusedText(() =>
                InvokePrivate(
                    null,
                    "FitFilenameForDirectory",
                    @"C:\".PadRight(231, 'd'),
                    "Sample.pdf.zip",
                    ".pdf.zip",
                    false
                )
            );
        Assert(
            conflict.Contains("is 2 characters too long to write the file there. A shorter file name does not help.")
                && none.Contains("is 1 character too long to write the file there. A shorter file name does not help."),
            "A folder with room for no name says that a shorter name does not help. " + conflict + " / " + none
        );
    }
}
