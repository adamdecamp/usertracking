using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

// Path length (PortablePathLength.cs): a new name that is too long is refused before a file or the local evidence map
// changes, on whichever side is too long, and the operator is told the file, the side, by how much and what helps.
// Every test works out its names from the real lengths of its folders, so it does not depend on where the test folder
// is. The background Commit is in PortablePathLengthJobTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string PathLengthSaar = "Organizations/GOV/GOV SAAR/";
    private const string PathLengthCert = "Organizations/GOV/GOV DoD Cyber Cert/";
    private const string LocalSide = "this computer's local copy";
    private const string SharedSide = "the system folder";

    private static void RunPathLength(string parent, string launcherSources)
    {
        RunPathLengthRules(launcherSources);
        RunPathLengthAdd(parent);
        RunPathLengthAddSystemFolder(parent);
        RunPathLengthRenameAndRelabel(parent);
        RunPathLengthCompress(parent);
        RunPathLengthMoves(parent);
        RunPathLengthRoute(parent);
        RunPathLengthEndsJob(parent);
        RunPathLengthEndsJobInnerError(parent);
        RunPathLengthPausesCommittedJob(parent);
        RunPathLengthPausesStandIn(parent);
        RunPathLengthPausesStandInMove(parent);
        RunPathLengthCases(parent);
    }

    // A system in Full Access. shared, when given, is the length of its folder's path; the first records are published
    // unless that length is over what a Commit can write (156).
    private static PortableStorage PathLengthStorage(string parent, string systemId, int shared = 0)
    {
        string folder = PathOfLength(Path.Combine(parent, systemId + "-share"), shared);
        Directory.CreateDirectory(folder);
        var storage = new PortableStorage("DOMAIN\\" + systemId, Path.Combine(parent, systemId, "mappings.json"));
        Assert(storage.MapForFullSession(systemId, folder, systemId + "-session"), "The test takes Full Access.");
        if (shared <= 156)
            storage.PublishWorkspace(systemId, ChangedEvidenceRequest());
        return storage;
    }

    private static string PathOfLength(string path, int length)
    {
        Assert(length == 0 || length >= path.Length, "The test folder's path is too long for this test: " + path);
        return path.PadRight(Math.Max(length, path.Length), 'p');
    }

    // A Document name with which its path under a root of rootLength characters has exactly length characters.
    private static string PathLengthName(
        int rootLength,
        string folder,
        int length,
        string type = "GEN_SAAR",
        string end = ".pdf.zip"
    )
    {
        string start = "Sample_Person_(GOV)_" + type + "_",
            date = "_25SEP2026" + end;
        int fill = length - (rootLength + 1 + folder.Length) - start.Length - date.Length;
        Assert(fill > 0, "The test needs room for a name of its own.");
        return start + new string('X', fill) + date;
    }

    // The local copy's Documents, its organization folders and the evidence map, each file with its SHA-256.
    private static string PathLengthLocalFiles(PortableStorage storage, string systemId)
    {
        string root = storage.LocalWorkspacePath(systemId),
            organizations = Path.Combine(root, "Organizations");
        return String.Join(
            "\n",
            Directory
                .GetFiles(organizations, "*", SearchOption.AllDirectories)
                .Concat(Directory.GetFiles(root, "workspace-evidence.json", SearchOption.AllDirectories))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => path + " " + Sha256(File.ReadAllBytes(path)))
                .Concat(Directory.GetDirectories(organizations))
        );
    }

    private static string PathLengthText(Exception error)
    {
        return (string)
            typeof(TrackerContext)
                .GetMethod("StorageError", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { error, "evidence-pdf" });
    }

    // The action is refused for its length and nothing in the local copy changed. The operator's text says the file,
    // the side, by how much and what helps; the error's own text, which is written to reports, does not name the file.
    private static void RefusedForLength(
        PortableStorage storage,
        string systemId,
        string what,
        string name,
        string side,
        int over,
        Action action
    )
    {
        string before = PathLengthLocalFiles(storage, systemId);
        Exception refused = null;
        try
        {
            action();
        }
        catch (Exception error)
        {
            refused = error;
        }
        Assert(refused is PathTooLongException, what + " with a path that is too long is refused. " + refused);
        string after = PathLengthLocalFiles(storage, systemId);
        Assert(
            after == before,
            what + ", refused, leaves the files and the map as they were.\nbefore:\n" + before + "\nafter:\n" + after
        );
        string text = PathLengthText(refused);
        Assert(
            text.Contains("File \"" + name + "\"")
                && text.Contains(
                    " in " + side + " is " + over + (over == 1 ? " character " : " characters ") + "too long"
                )
                && !refused.ToString().Contains(name),
            what + ", refused, says the file, the side and by how much. " + text
        );
        Assert(
            side == SharedSide
                ? text.Contains("by a shorter path, such as a drive letter; that starts a new local copy")
                : text.Contains("Another drive letter does not help."),
            what + ", refused, gives advice that is true for that side. " + text
        );
    }

    private static Exception PathLengthRefusal(string method, string path)
    {
        try
        {
            typeof(PortableStorage)
                .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { @"C:\Synthetic Root\System", path });
            return null;
        }
        catch (TargetInvocationException error)
        {
            return error.InnerException;
        }
    }

    private static void RunPathLengthRules(string launcherSources)
    {
        // Parts of an ordinary length, so that only the length of the whole path can be refused.
        string part = new string('d', 100),
            longPath = String.Join("/", part, part, part),
            scanned = longPath.Replace('/', '\\');
        Assert(
            PathLengthRefusal("SafeRelativePath", longPath) is PathTooLongException,
            "The launcher runs under the Windows path limit."
        );
        foreach (
            string escape in new[]
            {
                "../../" + longPath,
                "..\\" + longPath,
                "Organizations/../../" + longPath,
                "Organizations/.. /../" + longPath,
                longPath + "/../../../../" + longPath,
            }
        )
        {
            Exception refused = PathLengthRefusal("SafeRelativePath", escape);
            Assert(
                refused is UnauthorizedAccessException,
                "A path that leaves its root and is too long is refused as unsafe: " + escape + " " + refused
            );
        }
        Assert(
            PathLengthRefusal("Relative", @"C:\Synthetic Root\System\" + scanned) is PathTooLongException
                && PathLengthRefusal("Relative", @"C:\Synthetic Root\Other\" + scanned) is UnauthorizedAccessException
                && PathLengthRefusal("Relative", @"C:\Synthetic Root\System\..\Other\" + scanned)
                    is UnauthorizedAccessException,
            "A scanned path that is too long is refused as unsafe when it is outside the root."
        );
        // An error Windows raised says no side; the text for it gives both limits.
        string plain = PathLengthText(new PathTooLongException()),
            wrapped = PathLengthText(new IOException("Compatible write failed.", new PathTooLongException()));
        Assert(
            plain.Contains("259 characters for a file and 247 for a folder")
                && wrapped.Contains("Compatible write failed.")
                && wrapped.Contains("259 characters for a file")
                && !wrapped.Contains("network share may be offline")
                && !(plain + wrapped).Contains("long-path support"),
            "The text for any path that is too long is true. " + plain + " / " + wrapped
        );
        Assert(
            !Directory
                .GetFiles(launcherSources, "*.cs")
                .Any(path => File.ReadAllText(path).Contains("AppContext.SetSwitch")),
            "The launcher sets no path-handling switch: set after the launcher's start, they have no effect."
        );
    }

    // The local copy is the longer side: one character over is refused and leaves no ZIP; exactly 259 is stored.
    private static void RunPathLengthAdd(string parent)
    {
        const string id = "pl-add";
        using (PortableStorage storage = PathLengthStorage(parent, id))
        {
            string root = storage.LocalWorkspacePath(id),
                over = PathLengthName(root.Length, PathLengthSaar, 260),
                fits = PathLengthName(root.Length, PathLengthSaar, 259),
                shorter = PathLengthName(root.Length, PathLengthSaar, 220);
            byte[] zip = EvidenceZip(over.Substring(0, over.Length - 4), PdfBytes());
            Action<string> addZip = organization => storage.StoreEvidence(id, organization, "SAAR", over, zip),
                addPdf = organization => storage.StoreEvidencePdf(id, organization, "SAAR", over, PdfBytes());
            RefusedForLength(storage, id, "A ZIP added", over, LocalSide, 1, () => addZip("GOV"));
            RefusedForLength(storage, id, "A PDF added", over, LocalSide, 1, () => addPdf("GOV"));
            // The organization's name is in the path twice, and a refusal makes no folder for it.
            RefusedForLength(storage, id, "A PDF for a new organization", over, LocalSide, 7, () => addPdf("SAMPLE"));
            storage.StoreEvidencePdf(id, "GOV", "SAAR", fits, PdfBytes());
            Assert(
                File.Exists(Path.Combine(root, "Organizations", "GOV", fits)),
                "A Document whose path is exactly at the limit is stored."
            );
            storage.NormalizeEvidenceFilename(id, PathLengthSaar + fits, shorter);
            Assert(
                File.Exists(Path.Combine(root, "Organizations", "GOV", shorter)),
                "A Document at the limit can still be renamed: only new names are measured."
            );
        }
    }

    // The system folder is the longer side: the file's path there, and a folder too deep for Commit's temporary name.
    private static void RunPathLengthAddSystemFolder(string parent)
    {
        const string id = "pl-share",
            deep = "pl-deep",
            name = "Sample_SAAR_25SEP2026.pdf.zip";
        string over = PathLengthName(150, PathLengthSaar, 262);
        using (PortableStorage storage = PathLengthStorage(parent, id, 150))
            RefusedForLength(
                storage,
                id,
                "A PDF added",
                over,
                SharedSide,
                3,
                () => storage.StoreEvidencePdf(id, "GOV", "SAAR", over, PdfBytes())
            );
        using (PortableStorage storage = PathLengthStorage(parent, deep, 188))
            RefusedForLength(
                storage,
                deep,
                "A PDF for a folder too deep for Commit",
                name,
                SharedSide,
                3,
                () => storage.StoreEvidencePdf(deep, "GOV", "SAAR", name, PdfBytes())
            );
    }

    private static void RunPathLengthRenameAndRelabel(string parent)
    {
        const string id = "pl-name",
            name = "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip",
            relabeled = "Sample_Person_(GOV)_GEN_SAAR_26SEP2026.pdf.zip",
            moved = "Sample_Person_(GOV)_GEN_SAAR_27SEP2026.pdf.zip";
        using (PortableStorage storage = PathLengthStorage(parent, id))
        {
            string root = storage.LocalWorkspacePath(id),
                over = PathLengthName(root.Length, PathLengthSaar, 261),
                fits = PathLengthName(root.Length, PathLengthSaar, 259),
                other = PathLengthName(root.Length, PathLengthSaar, 258);
            Action relabel = () => storage.RelabelUserEvidence(id, PathLengthSaar + relabeled, "GOV", "SAAR", over),
                move = () => storage.RelabelUserEvidence(id, PathLengthSaar + moved, "SAMPLE", "SAAR", over);
            foreach (string stored in new[] { name, relabeled, moved })
                storage.StoreEvidencePdf(id, "GOV", "SAAR", stored, TaggedPdf(stored));
            RefusedForLength(
                storage,
                id,
                "Rename",
                over,
                LocalSide,
                2,
                () => storage.NormalizeEvidenceFilename(id, PathLengthSaar + name, over)
            );
            RefusedForLength(storage, id, "Relabel", over, LocalSide, 2, relabel);
            RefusedForLength(storage, id, "Relabel to a new organization", over, LocalSide, 8, move);
            storage.NormalizeEvidenceFilename(id, PathLengthSaar + name, fits);
            storage.RelabelUserEvidence(id, PathLengthSaar + fits, "GOV", "SAAR", other);
            Assert(
                File.Exists(Path.Combine(root, "Organizations", "GOV", other)),
                "Rename and Relabel to a path that fits still work."
            );
        }
    }

    // A PDF whose ZIP would be too long stays a PDF, by the Compress action and in the Commit that would compress it.
    private static void RunPathLengthCompress(string parent)
    {
        const string id = "pl-zip";
        using (PortableStorage storage = PathLengthStorage(parent, id))
        {
            string root = storage.LocalWorkspacePath(id),
                name = PathLengthName(root.Length, PathLengthSaar, 257, "GEN_SAAR", ".pdf"),
                recorded = PathLengthName(root.Length, PathLengthSaar, 258, "GEN_SAAR", ".pdf");
            byte[] pdf = TaggedPdf("path length compress"),
                request = ChangedEvidenceRequest(
                    new Dictionary<string, object>
                    {
                        { "kind", "SAAR" },
                        { "filename", recorded },
                        { "path", PathLengthSaar + recorded },
                        { "sha256", Sha256(pdf) },
                    }
                );
            foreach (string waiting in new[] { name, recorded })
                PutWaiting(storage, id, "Organizations/GOV/", PathLengthSaar + waiting, pdf);
            Action compress = () => storage.CompressEvidence(id, PathLengthSaar + name),
                commit = () => storage.PublishWorkspace(id, request);
            RefusedForLength(storage, id, "Compress", name + ".zip", LocalSide, 2, compress);
            RefusedForLength(storage, id, "Commit of a PDF", recorded + ".zip", LocalSide, 3, commit);
            Assert(
                File.Exists(Path.Combine(root, "Organizations", "GOV", name))
                    && File.Exists(Path.Combine(root, "Organizations", "GOV", recorded)),
                "Both PDFs are kept."
            );
        }
    }

    // A move that waits for Commit, and an Archive of a Document not committed yet, are measured on the system folder.
    private static void RunPathLengthMoves(string parent)
    {
        const string id = "pl-move",
            kind = "DoD Cyber Cert",
            committed = "Sample_Person_(GOV)_DoD_Cyber_Cert_25SEP2026.pdf.zip";
        string over = PathLengthName(156, PathLengthCert, 260, "DoD_Cyber_Cert"),
            waiting = PathLengthName(156, PathLengthCert, 259, "DoD_Cyber_Cert");
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            storage.StoreEvidencePdf(id, "GOV", kind, committed, TaggedPdf("path length committed"));
            string stored = LocalEvidenceFile(storage, id, PathLengthCert + committed);
            storage.PublishWorkspace(
                id,
                ChangedEvidenceRequest(
                    new Dictionary<string, object>
                    {
                        { "kind", kind },
                        { "filename", committed },
                        { "path", PathLengthCert + committed },
                        { "sha256", Sha256(File.ReadAllBytes(stored)) },
                    }
                )
            );
            RefusedForLength(
                storage,
                id,
                "Rename of a committed Document",
                over,
                SharedSide,
                1,
                () => storage.NormalizeEvidenceFilename(id, PathLengthCert + committed, over)
            );
            storage.StoreEvidencePdf(id, "GOV", kind, waiting, TaggedPdf("path length waiting"));
            string archived = Convert.ToString(
                Decode(storage.ArchiveEvidence(id, PathLengthCert + waiting, ""))["archived"]
            );
            Assert(
                157 + archived.Length <= 259 && archived.EndsWith("_25SEP2026.pdf.zip", StringComparison.Ordinal),
                "Archive of a Document not committed yet shortens a name that does not fit. " + archived
            );
        }
    }

    // Over the launcher: the answer names the file; the error report the launcher writes for it does not.
    private static void RunPathLengthRoute(string parent)
    {
        string root = Path.Combine(parent, "pl-e2e");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)TrackerMember(context, "storage");
            string shared =
                    (string)
                        typeof(PortableStorage)
                            .GetMethod("Root", BindingFlags.NonPublic | BindingFlags.Instance)
                            .Invoke(storage, new object[] { "e2e-system" }),
                name = PathLengthName(
                    Math.Max(storage.LocalWorkspacePath("e2e-system").Length, shared.TrimEnd('\\').Length),
                    PathLengthSaar,
                    263
                ),
                answer = RawLauncherRequest(
                    context,
                    "POST",
                    "/api/storage/e2e-system/evidence-pdf?organization=GOV&kind=SAAR&filename="
                        + Uri.EscapeDataString(name),
                    PdfBytes(),
                    true,
                    true
                );
            Assert(
                answer.StartsWith("HTTP/1.1 400", StringComparison.Ordinal)
                    && ResponseBody(answer).Contains("File \"" + name + "\"")
                    && ResponseBody(answer).Contains("is 4 characters too long"),
                "The launcher's answer names the file and by how much it is too long. " + answer
            );
            string[] reports = Directory
                .GetFiles(root, "error-report-*.txt", SearchOption.AllDirectories)
                .Select(path => File.ReadAllText(path))
                .ToArray();
            Assert(
                reports.Any(text => text.Contains("is 4 characters too long"))
                    && !reports.Any(text => text.Contains(name)),
                "The error report has the reason without the Document's name."
            );
        }
        finally
        {
            context.StopE2E();
        }
    }
}
