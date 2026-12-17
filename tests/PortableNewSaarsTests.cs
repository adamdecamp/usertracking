using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// The "<ORG> New SAARs" folder rules: local only, created on demand, never scanned, published or exposed.
// All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static object InvokePrivate(object target, string name, params object[] arguments)
    {
        Type type = typeof(PortableStorage);
        MethodInfo method = type.GetMethod(
            name,
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
            null,
            arguments.Select(argument => argument == null ? typeof(string) : argument.GetType()).ToArray(),
            null
        );
        if (method == null)
            throw new MissingMethodException("PortableStorage", name);
        try
        {
            return method.Invoke(method.IsStatic ? null : target, arguments);
        }
        catch (TargetInvocationException error)
        {
            throw error.InnerException;
        }
    }

    private static bool StaticPredicate(string name, string value)
    {
        return (bool)InvokePrivate(null, name, value);
    }

    private static string[] NewSaarsFolders(string root)
    {
        return Directory.Exists(root)
            ? Directory
                .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path).EndsWith("New SAARs", StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : new string[0];
    }

    // A valid PDF whose bytes, and so its SHA-256, differ from PdfBytes().
    private static byte[] OtherPdfBytes()
    {
        return Encoding.ASCII.GetBytes("%PDF-1.4\n% other\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
    }

    private static string[] SharedFilesNamed(string shared, string prefix)
    {
        return Directory
            .EnumerateFiles(shared, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(path => path.Substring(shared.Length))
            .ToArray();
    }

    // Runs one Session Commit with a single GOV user whose artifacts are given. Removing the recovery marker makes it
    // take the full evidence path (the recovery walk and the recorded-source search) rather than the fast path. A
    // refusal is allowed; the callers check what was published and what stayed local.
    private static void CommitArtifacts(PortableStorage storage, string systemId, string filename, object[] artifacts)
    {
        string marker = (string)InvokePrivate(
            null,
            "SystemFile",
            (string)InvokePrivate(storage, "LocalWorkspaceRoot", systemId),
            "workspace-evidence-map.v2"
        );
        Assert(File.Exists(marker), "The evidence recovery marker must exist before the New SAARs Commit checks.");
        File.Delete(marker);
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database(systemId + "@example.mil"));
        ((Dictionary<string, object>)((object[])database["users"])[0])["artifacts"] = artifacts;
        try
        {
            storage.PublishWorkspace(
                systemId,
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "database", database },
                            { "csv", PublicationCsv("GOV", filename) },
                        }
                    )
                )
            );
        }
        catch (InvalidDataException) { }
        catch (IOException) { }
    }

    private static void WaitForWatcher()
    {
        Thread.Sleep(900);
    }

    internal static void RunNewSaarsFolder(string parent)
    {
        // Folder names: "<ORG> New SAARs" is managed and never a document folder, while "<ORG> SAAR" still is.
        foreach (string name in new[] { "GOV New SAARs", "New SAARs", "gov new saars" })
            Assert(
                StaticPredicate("IsNewSaarsDirectory", name)
                    && StaticPredicate("IsManagedStorageDirectory", name)
                    && !StaticPredicate("IsArtifactStorageDirectory", name),
                name + " must be the managed New SAARs folder and never a SAAR document folder."
            );
        foreach (string name in new[] { "ABC SAAR", "SAAR", "Fort New SAAR", "ABC New SAAR" })
            Assert(
                StaticPredicate("IsArtifactStorageDirectory", name)
                    && !StaticPredicate("IsNewSaarsDirectory", name)
                    && !StaticPredicate("IsManagedStorageDirectory", name),
                name + " must still be a SAAR document folder."
            );
        foreach (
            string name in new[]
            {
                "GOV New SAARs",
                "New SAARs",
                "NEW-SAARS",
                "Gov new saars",
                "NewSAARs",
                "GOV-New-SAARs",
            }
        )
            Assert(
                StaticPredicate("ReservedOrganizationName", name),
                "An organization may not be named like the New SAARs folder: " + name
            );
        Assert(
            !StaticPredicate("ReservedOrganizationName", "Fort New")
                && !StaticPredicate("ReservedOrganizationName", "SAARS Group"),
            "Ordinary organization names stay valid."
        );

        string shared = Path.Combine(parent, "new-saars-share"),
            cache = Path.Combine(parent, "new-saars", "mappings.json");
        Directory.CreateDirectory(Path.Combine(shared, "Organizations", "GOV"));
        using (var storage = new PortableStorage("DOMAIN\\new-saars", cache))
        {
            Assert(
                storage.MapForFullSession("new-saars", shared, "new-saars-session"),
                "The New SAARs test requires its own editor lease."
            );
            foreach (string requested in new[] { "GOV New SAARs", "New SAARs" })
            {
                bool refused = false;
                try
                {
                    storage.CreateOrganization("new-saars", requested);
                }
                catch (InvalidDataException)
                {
                    refused = true;
                }
                Assert(refused, "An organization literally named like the folder must be refused: " + requested);
            }
            storage.CreateOrganization("new-saars", "ABC");
            storage.ListOrganizations("new-saars");
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "new-saars");
            Assert(
                NewSaarsFolders(shared).Length == 0 && NewSaarsFolders(workspace).Length == 0,
                "Map, the Organizations list and organization creation must create no New SAARs folder anywhere."
            );
            // A folder named like New SAARs at the organization level is never listed as an organization.
            string misplaced = Path.Combine(workspace, "Organizations", "Old New SAARs");
            Directory.CreateDirectory(misplaced);
            string listed = storage.ListOrganizations("new-saars");
            Assert(
                listed.Contains("\"ABC\"") && !listed.Contains("New SAARs"),
                "The Organizations list must skip a folder named like New SAARs: " + listed
            );
            Directory.Delete(misplaced, true);

            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("new-saars@example.mil"));
            var user = (Dictionary<string, object>)((object[])database["users"])[0];
            string localOrganization = Path.Combine(workspace, "Organizations", "GOV"),
                localNewSaars = Path.Combine(localOrganization, "GOV New SAARs"),
                sharedNewSaars = Path.Combine(shared, "Organizations", "GOV", "GOV New SAARs"),
                waitingZip = "Hale_Robin_(GOV)_GEN_SAAR_03DEC2026.pdf.zip";
            byte[] waitingZipBytes = EvidenceZip(waitingZip.Substring(0, waitingZip.Length - 4), PdfBytes());
            Directory.CreateDirectory(localNewSaars);
            File.WriteAllBytes(Path.Combine(localNewSaars, waitingZip), waitingZipBytes);
            // The record even names the New SAARs path, so canonicalization must move it to the SAAR folder.
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", waitingZip },
                    { "path", "Organizations/GOV/GOV New SAARs/" + waitingZip },
                    { "sha256", Sha256(waitingZipBytes) },
                },
            };
            // The first Commit runs the one-time unindexed recovery walk and the recorded-source search.
            try
            {
                storage.PublishWorkspace(
                    "new-saars",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", database },
                                { "csv", PublicationCsv("GOV", waitingZip) },
                            }
                        )
                    )
                );
            }
            catch (InvalidDataException) { }
            Assert(
                !Directory
                    .EnumerateFiles(shared, "*", SearchOption.AllDirectories)
                    .Any(path => Path.GetFileName(path).StartsWith("Hale_Robin", StringComparison.OrdinalIgnoreCase))
                    && NewSaarsFolders(shared).Length == 0
                    && File.Exists(Path.Combine(localNewSaars, waitingZip)),
                "Commit must never publish a file waiting in New SAARs, by the recovery walk or the recorded-source search."
                    + " System folder: "
                    + String.Join(
                        "; ",
                        Directory
                            .EnumerateFiles(shared, "*", SearchOption.AllDirectories)
                            .Select(path => path.Substring(shared.Length))
                    )
                    + " Local copy kept: "
                    + File.Exists(Path.Combine(localNewSaars, waitingZip))
            );

            object found = InvokePrivate(
                storage,
                "FindLocalPublicationSource",
                workspace,
                "GOV",
                waitingZip,
                Sha256(waitingZipBytes)
            );
            Assert(
                found.GetType().GetField("Path").GetValue(found) == null,
                "FindLocalPublicationSource must not offer a New SAARs file as a Commit source."
            );

            // The recorded-source fallback: a differing same-named PDF in the SAAR folder sends Commit to the record's
            // own path, which names New SAARs and holds the recorded version. That file is still never published.
            string fallbackPdf = "Lane_Morgan_(GOV)_GEN_SAAR_09DEC2026.pdf",
                fallbackSaar = Path.Combine(localOrganization, "GOV SAAR");
            Directory.CreateDirectory(fallbackSaar);
            File.WriteAllBytes(Path.Combine(localNewSaars, fallbackPdf), PdfBytes());
            File.WriteAllBytes(Path.Combine(fallbackSaar, fallbackPdf), OtherPdfBytes());
            CommitArtifacts(
                storage,
                "new-saars",
                fallbackPdf,
                new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "kind", "SAAR" },
                        { "filename", fallbackPdf },
                        { "path", "Organizations/GOV/GOV New SAARs/" + fallbackPdf },
                        { "sha256", Sha256(PdfBytes()) },
                    },
                }
            );
            Assert(
                SharedFilesNamed(shared, "Lane_Morgan").Length == 0
                    && File.Exists(Path.Combine(localNewSaars, fallbackPdf))
                    && Sha256(File.ReadAllBytes(Path.Combine(localNewSaars, fallbackPdf))) == Sha256(PdfBytes())
                    && File.Exists(Path.Combine(fallbackSaar, fallbackPdf)),
                "The recorded-source fallback must never publish a New SAARs file. System folder: "
                    + String.Join("; ", SharedFilesNamed(shared, "Lane_Morgan"))
            );
            File.Delete(Path.Combine(localNewSaars, fallbackPdf));
            File.Delete(Path.Combine(fallbackSaar, fallbackPdf));

            // The moved-evidence walk: a pending map entry whose file is gone is never re-pointed at a hash-identical
            // copy that waits only in New SAARs, so Commit publishes nothing.
            string movedPdf = "Pike_Jordan_(GOV)_GEN_SAAR_10DEC2026.pdf",
                movedDestination = "Organizations/GOV/GOV SAAR/" + movedPdf;
            File.WriteAllBytes(Path.Combine(localNewSaars, movedPdf), PdfBytes());
            var map =
                (Dictionary<string, Dictionary<string, object>>)
                    InvokePrivate(storage, "ReadLocalEvidenceMap", "new-saars");
            map[movedDestination] = new Dictionary<string, object>
            {
                { "destination", movedDestination },
                { "localPath", movedDestination },
                { "sha256", Sha256(PdfBytes()) },
                { "pending", true },
            };
            InvokePrivate(storage, "WriteLocalEvidenceMap", "new-saars", map);
            CommitArtifacts(
                storage,
                "new-saars",
                movedPdf,
                new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "kind", "SAAR" },
                        { "filename", movedPdf },
                        { "path", movedDestination },
                        { "sha256", Sha256(PdfBytes()) },
                    },
                }
            );
            var after =
                (Dictionary<string, Dictionary<string, object>>)
                    InvokePrivate(storage, "ReadLocalEvidenceMap", "new-saars");
            string[] repointed = after
                .Values.Select(item => Convert.ToString(item["localPath"], CultureInfo.InvariantCulture))
                .Where(path => path.IndexOf("New SAARs", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToArray();
            Assert(
                repointed.Length == 0
                    && SharedFilesNamed(shared, "Pike_Jordan").Length == 0
                    && File.Exists(Path.Combine(localNewSaars, movedPdf)),
                "A pending map entry must never be re-pointed at New SAARs or published from it. Map: "
                    + String.Join("; ", repointed)
                    + " System folder: "
                    + String.Join("; ", SharedFilesNamed(shared, "Pike_Jordan"))
            );
            after.Remove(movedDestination);
            InvokePrivate(storage, "WriteLocalEvidenceMap", "new-saars", after);
            File.Delete(Path.Combine(localNewSaars, movedPdf));

            // An organization that already has a name now reserved for the folder stops Commit with a message that
            // names it, not the generic refusal.
            var reservedDatabase = (Dictionary<string, object>)Json.DeserializeObject(Database("reserved@example.mil"));
            ((Dictionary<string, object>)((object[])reservedDatabase["users"])[0])["organization"] = "Field-New-SAARs";
            string reservedMessage = null;
            try
            {
                storage.PublishWorkspace(
                    "new-saars",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", reservedDatabase },
                                { "csv", PublicationCsv("Field-New-SAARs", "none.pdf") },
                            }
                        )
                    )
                );
            }
            catch (InvalidDataException error)
            {
                reservedMessage = error.Message;
            }
            Assert(
                reservedMessage != null
                    && reservedMessage.Contains("\"Field-New-SAARs\"")
                    && reservedMessage.Contains("reserved for the New SAARs folder"),
                "Commit must name an organization whose name is now reserved: " + reservedMessage
            );

            // The fast-path check: a recorded PDF waiting only in New SAARs is not unindexed evidence.
            string waitingPdf = "Hale_Robin_(GOV)_GEN_SAAR_04DEC2026.pdf";
            File.WriteAllBytes(Path.Combine(localNewSaars, waitingPdf), PdfBytes());
            var fastDatabase = (Dictionary<string, object>)Json.DeserializeObject(Database("fast@example.mil"));
            ((Dictionary<string, object>)((object[])fastDatabase["users"])[0])["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", waitingPdf },
                    { "path", "Organizations/GOV/GOV SAAR/" + waitingPdf },
                    { "sha256", Sha256(PdfBytes()) },
                },
            };
            Assert(
                !(bool)InvokePrivate(null, "HasUnindexedAssociatedLocalEvidence", workspace, fastDatabase),
                "The Commit fast path must ignore a recorded PDF that waits only in New SAARs."
            );
            string localSaar = Path.Combine(localOrganization, "GOV SAAR");
            Directory.CreateDirectory(localSaar);
            File.WriteAllBytes(Path.Combine(localSaar, waitingPdf), PdfBytes());
            Assert(
                (bool)InvokePrivate(null, "HasUnindexedAssociatedLocalEvidence", workspace, fastDatabase),
                "The same PDF in the SAAR document folder is still unindexed evidence."
            );
            File.Delete(Path.Combine(localSaar, waitingPdf));

            // Sync, Full Rescan, legacy import, archive preflight and the evidence listing never read the folder,
            // while the SAAR document folder is still read.
            string waitingScan = "Moss_Avery_(GOV)_GEN_SAAR_05DEC2026.pdf",
                filedScan = "Moss_Avery_(GOV)_GEN_SAAR_06DEC2026.pdf",
                sharedSaar = Path.Combine(shared, "Organizations", "GOV", "GOV SAAR");
            Directory.CreateDirectory(sharedNewSaars);
            Directory.CreateDirectory(sharedSaar);
            Directory.CreateDirectory(Path.Combine(localNewSaars, "Nested"));
            foreach (string directory in new[] { localNewSaars, sharedNewSaars, Path.Combine(localNewSaars, "Nested") })
                File.WriteAllBytes(Path.Combine(directory, waitingScan), PdfBytes());
            File.WriteAllBytes(Path.Combine(localSaar, filedScan), PdfBytes());
            File.WriteAllBytes(Path.Combine(sharedSaar, filedScan), PdfBytes());
            var answers = new Dictionary<string, string>
            {
                { "Full Rescan", storage.ScanWithJournal("new-saars", "new-saars-rules", true, null, false) },
                { "legacy import", storage.ScanWithJournal("new-saars", "new-saars-rules", false, null, true) },
                { "daily Sync", storage.ScanWithJournal("new-saars", "new-saars-rules", false, null, false) },
                { "ListEvidenceLocations", storage.ListEvidenceLocations("new-saars", null, false) },
                { "ListEvidenceLocations full", storage.ListEvidenceLocations("new-saars", null, true) },
                {
                    "archive preflight",
                    storage.ProcessReworkRetention("new-saars", "new-saars-rules", false, null, true)
                },
                {
                    "archive preflight full",
                    storage.ProcessReworkRetention("new-saars", "new-saars-rules", true, null, false)
                },
            };
            foreach (KeyValuePair<string, string> answer in answers)
                Assert(
                    answer.Value.IndexOf("New SAARs", StringComparison.OrdinalIgnoreCase) < 0
                        && answer.Value.IndexOf(waitingScan, StringComparison.OrdinalIgnoreCase) < 0,
                    answer.Key + " must ignore files in New SAARs: " + answer.Value
                );
            foreach (string key in new[] { "Full Rescan", "legacy import", "ListEvidenceLocations full" })
                Assert(
                    answers[key].IndexOf(filedScan, StringComparison.OrdinalIgnoreCase) >= 0,
                    key + " must still read the SAAR document folder: " + answers[key]
                );
            Assert(
                File.Exists(Path.Combine(localNewSaars, waitingScan))
                    && File.Exists(Path.Combine(localNewSaars, "Nested", waitingScan))
                    && File.Exists(Path.Combine(sharedNewSaars, waitingScan)),
                "Sync and the archive preflight must leave New SAARs files where they are."
            );
            Directory.Delete(sharedNewSaars, true);
        }

        // The path helper creates the folder on demand, touches nothing on the share and does not mark the local
        // copy changed. The watcher it attaches ignores New SAARs events but still sees other edits.
        string quietShared = Path.Combine(parent, "new-saars-quiet-share"),
            quietCache = Path.Combine(parent, "new-saars-quiet", "mappings.json");
        Directory.CreateDirectory(Path.Combine(quietShared, "Organizations", "GOV"));
        using (var storage = new PortableStorage("DOMAIN\\new-saars-quiet", quietCache))
        {
            storage.Map("new-saars-quiet", quietShared);
            storage.CreateOrganization("new-saars-quiet", "GOV");
            storage.ListOrganizations("new-saars-quiet");
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "new-saars-quiet"),
                expected = Path.Combine(workspace, "Organizations", "GOV", "GOV New SAARs");
            Func<bool> pending = () =>
                (bool)InvokePrivate(storage, "LocalWorkspaceReviewPending", "new-saars-quiet", workspace);
            Assert(!Directory.Exists(expected) && !pending(), "Before it is asked for, the folder does not exist.");
            ShareTouchProbe.Start();
            string directory = storage.LocalNewSaarsDirectory("new-saars-quiet", "GOV");
            string[] touches = ShareTouchProbe.Stop(quietShared);
            Assert(
                touches.Length == 0,
                "Opening the New SAARs folder must make no system-folder operation: " + String.Join("; ", touches)
            );
            Assert(
                String.Equals(directory, expected, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(directory)
                    && NewSaarsFolders(quietShared).Length == 0,
                "The folder is created on demand in the local workspace only. Path: " + directory
            );
            Assert(
                String.Equals(storage.LocalNewSaarsDirectory("new-saars-quiet", "GOV"), directory)
                    && Directory.Exists(directory),
                "Asking again returns the same folder."
            );
            string handled = storage.LocalNewSaarsHandledDirectory("new-saars-quiet", "GOV");
            Assert(
                String.Equals(
                    handled,
                    Path.Combine(workspace, "System", "New SAARs Handled", "GOV"),
                    StringComparison.OrdinalIgnoreCase
                ) && !Directory.Exists(handled),
                "The handled area is the local System\\New SAARs Handled\\<ORG> path and is not created by asking."
            );
            bool missingRefused = false;
            try
            {
                storage.LocalNewSaarsDirectory("new-saars-quiet", "NOFOLDER");
            }
            catch (DirectoryNotFoundException)
            {
                missingRefused = true;
            }
            bool reservedRefused = false;
            try
            {
                storage.LocalNewSaarsDirectory("new-saars-quiet", "GOV New SAARs");
            }
            catch (InvalidDataException)
            {
                reservedRefused = true;
            }
            Assert(
                missingRefused
                    && reservedRefused
                    && !Directory.Exists(Path.Combine(workspace, "Organizations", "NOFOLDER")),
                "The helper refuses an organization with no local folder and a reserved name, and creates nothing."
            );

            WaitForWatcher();
            Assert(!pending(), "Opening the New SAARs folder must not mark the local copy changed.");
            string waiting = Path.Combine(directory, "Reed_Casey_(GOV)_GEN_SAAR_07DEC2026.pdf");
            File.WriteAllBytes(waiting, PdfBytes());
            File.Move(waiting, waiting + ".renamed.pdf");
            Directory.CreateDirectory(Path.Combine(directory, "Batch"));
            Directory.Move(Path.Combine(directory, "Batch"), Path.Combine(directory, "Batch Two"));
            File.Delete(waiting + ".renamed.pdf");
            WaitForWatcher();
            Assert(!pending(), "The workspace watcher must ignore events inside New SAARs.");

            // A rename with only one side inside New SAARs still counts.
            string organizations = Path.Combine(workspace, "Organizations");
            Func<string, string, bool> ignoredRename = (newPath, oldPath) =>
                (bool)
                    typeof(PortableStorage)
                        .GetMethod("IgnoredLocalWorkspaceEvent", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(
                            null,
                            new object[]
                            {
                                organizations,
                                WatcherChangeTypes.Renamed,
                                Path.Combine(organizations, newPath),
                                Path.Combine(organizations, oldPath),
                            }
                        );
            Assert(
                ignoredRename("GOV\\GOV New SAARs\\b.pdf", "GOV\\GOV New SAARs\\a.pdf")
                    && !ignoredRename("GOV\\GOV Holding", "GOV\\GOV New SAARs")
                    && !ignoredRename("GOV\\GOV New SAARs", "GOV\\GOV Holding")
                    && !ignoredRename("GOV\\b.pdf", "GOV\\a.pdf"),
                "A rename is ignored only when both paths are inside New SAARs."
            );
            Directory.Move(directory, Path.Combine(workspace, "Organizations", "GOV", "GOV Holding"));
            WaitForWatcher();
            Assert(pending(), "Renaming the folder out of New SAARs must mark the local copy changed.");
        }
    }
}
