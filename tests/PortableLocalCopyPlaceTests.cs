using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

// Where the local copy is (PortableLocalCopyPlace.cs): a new one at its short place, and an older one moved there by one
// rename or left where it is. Both places in use, an older release and shortened names are in
// PortableLocalCopyPlaceCasesTests.cs. The older place is used only when its path is at most 120 characters, so these
// tests have a folder of their own with a short path. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string NotShownText = "\"otherLocalCopy\":";

    private static void RunLocalCopyPlace(string parent)
    {
        string folder = Path.Combine(
            Path.GetDirectoryName(parent),
            "lcp-" + Guid.NewGuid().ToString("N").Substring(0, 6)
        );
        Directory.CreateDirectory(folder);
        try
        {
            RunLocalCopyNewPlace(folder);
            RunLocalCopyMoved(folder);
            RunLocalCopyMoveRefused(folder);
            RunLocalCopyLinks(folder);
            RunLocalCopyWaitingJob(folder);
            RunLocalCopyEndedJob(folder);
            RunLocalCopyStoppedWork(folder);
            RunLocalCopyBothPlaces(folder);
            RunLocalCopySyncLists(folder);
            RunLocalCopySecondOpens(folder);
            RunLocalCopyReworkWaits(folder, false);
            RunLocalCopyReworkWaits(folder, true);
            RunLocalCopyReworkOfWaiting(folder);
            RunLocalCopyChosenFolder(folder);
            RunLocalCopyOlderRelease(folder);
            RunLocalCopyShortenedNames(folder);
            RunLocalCopyStoppedMove(folder);
            RunAnotherLauncherSeen();
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static string LocalCopyKeyOf(string path)
    {
        return Sha256(Encoding.UTF8.GetBytes(Path.GetFullPath(path).TrimEnd('\\').ToUpperInvariant())).Substring(0, 24);
    }

    private static string NewPlace(CommitJobFixture fixture)
    {
        return Path.Combine(Path.GetDirectoryName(fixture.Cache), "W", LocalCopyKeyOf(fixture.Shared).Substring(0, 16));
    }

    private static string OlderPlace(CommitJobFixture fixture)
    {
        string path = Path.Combine(
            Path.GetDirectoryName(fixture.Cache),
            "Local Workspaces",
            LocalCopyKeyOf(fixture.Shared)
        );
        Assert(path.Length <= 120, "The test folder is short enough for the older place: " + path);
        return path;
    }

    // Two Documents wait for Commit in a local copy at the older place, as an earlier release leaves it.
    private static CommitJobFixture OlderLocalCopy(string folder, string id, out PortableStorage storage)
    {
        var fixture = new CommitJobFixture
        {
            Shared = Path.Combine(folder, id + "-share"),
            Cache = Path.Combine(folder, id, "mappings.json"),
        };
        Directory.CreateDirectory(OlderPlace(fixture));
        fixture = NewCommitJobFixture(folder, id, out storage);
        Assert(
            storage.LocalWorkspacePath(id) == OlderPlace(fixture) && !Directory.Exists(NewPlace(fixture)),
            "A local copy at the older place is used there until it is moved. " + storage.LocalWorkspacePath(id)
        );
        return fixture;
    }

    // The next launcher start: the older local copies are moved before anything asks for one.
    private static PortableStorage NextStart(CommitJobFixture fixture, bool onlyLauncher = true)
    {
        var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache);
        storage.MoveOlderLocalCopies(onlyLauncher);
        return storage;
    }

    private static string FolderFiles(string root)
    {
        return String.Join(
            "\n",
            Directory
                .GetFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => path.Substring(root.Length) + " " + Sha256(File.ReadAllBytes(path)))
                .OrderBy(line => line, StringComparer.Ordinal)
        );
    }

    // Only this Windows user and SYSTEM have access, and nothing is inherited from the folder above.
    private static bool OnlyOwnerHasAccess(string folder)
    {
        DirectorySecurity security = Directory.GetAccessControl(folder);
        var allowed = new[]
        {
            WindowsIdentity.GetCurrent().User,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
        };
        return security.AreAccessRulesProtected
            && security
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .All(rule => allowed.Contains((SecurityIdentifier)rule.IdentityReference));
    }

    private static int WaitingDocuments(PortableStorage storage, string id)
    {
        return MoveLedgerMap(storage, id).Values.Count(entry => Equals(entry["pending"], true));
    }

    private static int WaitingDocumentsReadOnly(PortableStorage storage, CommitJobFixture fixture)
    {
        storage.MapReadOnly(fixture.SystemId, fixture.Shared);
        return WaitingDocuments(storage, fixture.SystemId);
    }

    // The two waiting Documents are committed from the local copy the storage uses.
    private static void CommitsWaiting(PortableStorage storage, CommitJobFixture fixture, string when)
    {
        Assert(
            storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
            when + ": Full Access."
        );
        Assert(WaitingDocuments(storage, fixture.SystemId) == 2, when + ": both Documents still wait.");
        Dictionary<string, object> result = Decode(storage.PublishWorkspace(fixture.SystemId, fixture.Request));
        Assert(
            Convert.ToInt32(result["publishedFiles"]) == 2
                && LongNameWarnings(result).Length == 0
                && WaitingDocuments(storage, fixture.SystemId) == 0
                && CommitJobSharedZips(fixture).Length == 2
                && ReadOnlySeesCommit(fixture),
            when + ": both Documents are committed. " + Json.Serialize(result)
        );
    }

    // A new local copy is at the short place. With a Windows user name of 15 characters the standard name of a
    // Privileged User Training Document of an organization of 15 characters was 262 characters long at the older place.
    private static void RunLocalCopyNewPlace(string folder)
    {
        const string id = "lcp-new",
            organization = "SAMPLEXXXXXXXXX",
            name = "Lastname_Firstn_(" + organization + ")_Privileged_User_Training_Cert_25SEP2026.pdf.zip",
            recorded = "Organizations/" + organization + "/" + organization + " Privileged User Training/" + name;
        // %LOCALAPPDATA%\InformationSystemUserTracker for such a user is 67 characters.
        string cache = PathOfLength(Path.Combine(folder, "n"), 67),
            shared = Path.Combine(folder, id + "-share");
        var fixture = new CommitJobFixture
        {
            SystemId = id,
            Shared = shared,
            Cache = Path.Combine(cache, "mappings.json"),
        };
        Directory.CreateDirectory(shared);
        Assert(OlderPlace(fixture).Length + 1 + recorded.Length == 262, "The Document did not fit before.");
        using (PortableStorage storage = NextStart(fixture))
        {
            Assert(storage.MapForFullSession(id, shared, CommitJobPageSession), "The test takes Full Access.");
            storage.PublishWorkspace(id, PathLengthOrganizationRequest(organization));
            storage.StoreEvidencePdf(
                id,
                organization,
                "Privileged User Training Cert",
                name,
                TaggedPdf("standard name")
            );
            string root = storage.LocalWorkspacePath(id);
            Assert(
                root == NewPlace(fixture)
                    && root == storage.LocalWorkspaceFolder(shared)
                    && root.Length == 86
                    && OnlyOwnerHasAccess(root)
                    && !Directory.Exists(Path.Combine(cache, "Local Workspaces")),
                "A new local copy is made at the short place, for this Windows user only. " + root
            );
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, recorded));
            Dictionary<string, object> result = Decode(
                storage.PublishWorkspace(
                    id,
                    PathLengthOrganizationRequest(
                        organization,
                        PathLengthArtifact("Privileged User Training Cert", recorded, zip)
                    )
                )
            );
            Assert(
                Convert.ToInt32(result["publishedFiles"]) == 1
                    && LongNameWarnings(result).Length == 0
                    && File.ReadAllBytes(Path.Combine(shared, recorded.Replace('/', '\\'))).SequenceEqual(zip),
                "The Document with the standard name is added and committed. " + Json.Serialize(result)
            );
        }
    }

    // A used local copy with waiting Documents is moved whole and commits. Nothing in it that is used again names the
    // older place; the answer kept for a repeated request does, as text, and is given again as it was.
    private static void RunLocalCopyMoved(string folder)
    {
        const string id = "lcp-move";
        string operation = Guid.NewGuid().ToString("D"),
            request = Sha256(Encoding.UTF8.GetBytes("synthetic request")),
            answer,
            replayed;
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, id, out storage);
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            caches = Path.Combine(Path.GetDirectoryName(fixture.Cache), "performance-cache"),
            cache = Path.Combine(caches, LocalCopyKeyOf(older));
        using (storage)
        {
            answer = Json.Serialize(new Dictionary<string, object> { { "workspacePath", older } });
            storage.SaveOperationReceipt(id, operation, "state-commit", request, answer);
            storage.ScanWithJournal(id, "local-copy-place", false);
        }
        string journals = FolderFiles(cache),
            files = FolderFiles(older);
        Assert(journals.Contains("sync-"), "The test has a Sync journal of the local copy.");
        foreach (string file in Directory.GetFiles(older, "*", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            Assert(
                file.Contains("Operation Receipts")
                    || (text + ProtectedText(text)).IndexOf("Local Workspaces", StringComparison.OrdinalIgnoreCase) < 0,
                "No other file of the local copy holds its own path. " + file
            );
        }
        using (storage = NextStart(fixture, false))
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == older && FolderFiles(older) == files,
                "While another launcher may be open the local copy is not moved, and is used where it is."
            );
        using (storage = new PortableStorage("DOMAIN\\" + id, fixture.Cache))
        {
            storage.LocalWorkspaceFolder(fixture.Shared);
            storage.MoveOlderLocalCopies(true);
            Assert(
                Directory.Exists(older) && storage.LocalWorkspaceFolder(fixture.Shared) == older,
                "A local copy whose place was given out is not moved."
            );
        }
        using (storage = NextStart(fixture))
        {
            Assert(
                !Directory.Exists(older)
                    && FolderFiles(place) == files
                    && OnlyOwnerHasAccess(place)
                    && storage.LocalWorkspaceFolder(fixture.Shared) == place,
                "The local copy is moved whole, with its access rights."
            );
            Assert(
                FolderFiles(Path.Combine(caches, LocalCopyKeyOf(place))) == journals && !Directory.Exists(cache),
                "Its Sync journals go with it."
            );
            CommitsWaiting(storage, fixture, "After the move");
            Assert(
                storage.LocalWorkspacePath(id) == place
                    && OnlyOwnerHasAccess(place)
                    && storage.TryReplayOperation(id, operation, "state-commit", request, out replayed)
                    && replayed == answer
                    && !Directory.Exists(older)
                    && !storage.CachedMappings(false).Contains(NotShownText),
                "The moved local copy is used for everything, and nothing makes the older place again."
            );
        }
    }

    // The clear text of a protected file of the local copy; "" for any other file.
    private static string ProtectedText(string text)
    {
        if (!text.StartsWith("{", StringComparison.Ordinal))
            return "";
        var envelope = Json.DeserializeObject(text) as Dictionary<string, object>;
        return envelope == null || !envelope.ContainsKey("payload")
            ? ""
            : Encoding.UTF8.GetString(
                ProtectedData.Unprotect(
                    Convert.FromBase64String((string)envelope["payload"]),
                    Encoding.UTF8.GetBytes("RAPTOR protected local workspace v1\n" + envelope["purpose"]),
                    DataProtectionScope.CurrentUser
                )
            );
    }

    // Windows refuses the rename while a file is open: the older place is used, with everything working, and the next
    // start moves the copy.
    private static void RunLocalCopyMoveRefused(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-open", out storage);
        storage.Dispose();
        string older = OlderPlace(fixture),
            files = FolderFiles(older),
            open = Path.Combine(older, "System", "workspace-base.json");
        open = File.Exists(open) ? open : Directory.GetFiles(older, "*.zip", SearchOption.AllDirectories)[0];
        using (new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (storage = NextStart(fixture))
        {
            Assert(
                FolderFiles(older) == files
                    && !Directory.Exists(NewPlace(fixture))
                    && storage.LocalWorkspaceFolder(fixture.Shared) == older,
                "A local copy with an open file stays whole at the older place."
            );
            CommitsWaiting(storage, fixture, "With the move refused");
        }
        using (storage = NextStart(fixture))
            Assert(
                !Directory.Exists(older)
                    && storage.LocalWorkspaceFolder(fixture.Shared) == NewPlace(fixture)
                    && WaitingDocumentsReadOnly(storage, fixture) == 0,
                "The next start moves it."
            );
    }

    // A local copy that is a link, or is reached through one, is not moved.
    private static void RunLocalCopyLinks(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-link", out storage);
        storage.Dispose();
        string older = OlderPlace(fixture),
            files = FolderFiles(older),
            target = Path.Combine(folder, "lcp-link-target"),
            newer = Path.GetDirectoryName(NewPlace(fixture));
        foreach (string link in new[] { older, Path.GetDirectoryName(older), newer })
        {
            if (link == newer)
                Directory.CreateDirectory(target);
            else
                Directory.Move(link, target);
            MakeShareJunction(link, target);
            try
            {
                using (storage = NextStart(fixture))
                    Assert(
                        storage.LocalWorkspaceFolder(fixture.Shared) == older
                            && FolderFiles(older) == files
                            && !Directory.Exists(NewPlace(fixture)),
                        "A local copy behind a link stays at the older place. " + link
                    );
            }
            finally
            {
                Directory.Delete(link);
                if (link == newer)
                    Directory.Delete(target);
                else
                    Directory.Move(target, link);
            }
        }
        using (storage = NextStart(fixture))
            CommitsWaiting(storage, fixture, "Without the link");
        Assert(!Directory.Exists(older), "Without the link the local copy is moved.");
    }

    // A background Commit waits at the older place: the copy is not moved, the job is found, resumed and cleaned up with
    // its startup entry and its marker, and the start after that moves the copy.
    private static void RunLocalCopyWaitingJob(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-job", out storage);
        string older = OlderPlace(fixture),
            jobFile = Path.Combine(older, PortableStorage.CommitJobFilename),
            marker = Path.Combine(fixture.Shared, "System", PortableStorage.PendingPublicationFilename);
        CommitJobStartupEntry entry = TestStartupEntry("lcp-job");
        try
        {
            using (storage)
            {
                CommitJobRunner runner = WaitingRunner(storage, fixture, StartCommitJob(storage, fixture), entry);
                Assert(runner.StopAtCheckpoint(TimeSpan.FromSeconds(30)), "The job stops for Exit.");
            }
            Assert(File.Exists(jobFile) && File.Exists(marker) && entry.Read() != null, "The job waits.");
            using (storage = NextStart(fixture))
            {
                Assert(
                    File.Exists(jobFile)
                        && !Directory.Exists(NewPlace(fixture))
                        && storage.LocalWorkspaceFolder(fixture.Shared) == older,
                    "A local copy with a job stays where it is."
                );
                var runner = new CommitJobRunner(storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                Assert(runner.ResumeAtStartup(), "The job is found and resumed.");
                WaitUntil(() => !runner.Active, 90, "the job completes");
                Assert(
                    Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "completed"
                        && !File.Exists(jobFile)
                        && !File.Exists(marker)
                        && entry.Read() == null
                        && CommitJobSharedZips(fixture).Length == 2
                        && ReadOnlySeesCommit(fixture),
                    "The job completes, and its file, marker and startup entry are gone."
                );
            }
            File.WriteAllText(jobFile, "not a protected job file");
            using (storage = NextStart(fixture))
                Assert(
                    storage.LocalWorkspaceFolder(fixture.Shared) == older && File.Exists(jobFile),
                    "A job file that cannot be read keeps the local copy where it is."
                );
            File.Delete(jobFile);
            using (storage = NextStart(fixture))
                Assert(
                    !Directory.Exists(older) && WaitingDocumentsReadOnly(storage, fixture) == 0,
                    "The start after the job ended moves the local copy."
                );
        }
        finally
        {
            entry.Delete();
        }
    }

    // A background Commit that ended because a path at the older place was too long: its job file moves with the local
    // copy, the ended job is still found, and the same records then commit in the background.
    private static void RunLocalCopyEndedJob(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-end", out storage);
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            pdf = PathLengthName(older.Length, PathLengthSaar, 258, "GEN_SAAR", ".pdf"),
            jobId;
        CommitJobStartupEntry entry = TestStartupEntry("lcp-end");
        Func<CommitJobRunner> newRunner = () =>
            new CommitJobRunner(storage) { Options = () => CommitJobOptions(CommitJobClock), Startup = entry };
        try
        {
            using (storage)
            {
                PutWaiting(storage, fixture.SystemId, "Organizations/GOV/", PathLengthSaar + pdf, PdfBytes());
                fixture.Request = PathLengthRequest(fixture, pdf, Sha256(PdfBytes()));
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                jobId = job.JobId;
                CommitJobRunner runner = newRunner();
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false);
                WaitUntil(() => !runner.Active, 20, "the job ends for a path that is too long");
                Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId);
                Assert(
                    Convert.ToString(status["outcome"]) == "failed"
                        && Convert.ToString(status["error"]).Contains("3 characters too long")
                        && File.Exists(Path.Combine(older, PortableStorage.CommitJobFilename)),
                    "The background Commit ends at the older place. " + Json.Serialize(status)
                );
            }
            using (storage = NextStart(fixture))
            {
                PortableStorage.CommitJobLoadResult moved = storage.LoadCommitJobAt(place, fixture.SystemId);
                Assert(
                    !Directory.Exists(older)
                        && storage.LocalWorkspaceFolder(fixture.Shared) == place
                        && moved.Status == PortableStorage.CommitJobLoadStatus.Loaded
                        && moved.Job.JobId == jobId
                        && moved.Job.Phase == "failed",
                    "A local copy with an ended job is moved, with the job file."
                );
                CommitJobRunner runner = newRunner();
                Assert(
                    !runner.ResumeAtStartup()
                        && Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "failed",
                    "The ended job is found at the short place and reported, not run."
                );
                Assert(
                    storage.MapForFullSession(fixture.SystemId, fixture.Shared, CommitJobPageSession),
                    "The page takes Full Access."
                );
                PortableStorage.CommitJob again = StartCommitJob(storage, fixture);
                runner = newRunner();
                runner.Start(fixture.SystemId, again.JobId, again.MappedPath, false);
                WaitUntil(() => !runner.Active, 90, "the same records commit at the short place");
                Assert(
                    Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "completed"
                        && CommitJobSharedZips(fixture).Length == 3
                        && File.Exists(Path.Combine(fixture.Shared, "Organizations", "GOV", "GOV SAAR", pdf + ".zip"))
                        && !File.Exists(Path.Combine(place, PortableStorage.CommitJobFilename)),
                    "The same background Commit completes. " + Json.Serialize(RunnerStatus(runner, fixture.SystemId))
                );
            }
        }
        finally
        {
            entry.Delete();
        }
    }

    // A Commit or a file operation that stopped partway is finished at the older place first.
    private static void RunLocalCopyStoppedWork(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-stop", out storage);
        string older = OlderPlace(fixture),
            transactions = Path.Combine(older, "System", "Storage Transactions");
        using (storage)
        {
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            string stopped = RefusalMessage(() => storage.PublishWorkspace(fixture.SystemId, fixture.Request));
            PortableStorage.FailAfterStageForTests = null;
            Assert(stopped != null, "The test stops the Commit after a copy.");
        }
        using (storage = NextStart(fixture))
        {
            Assert(storage.LocalWorkspaceFolder(fixture.Shared) == older, "A stopped Commit keeps the copy there.");
            CommitsWaiting(storage, fixture, "The Commit that runs again");
        }
        Directory.CreateDirectory(transactions);
        foreach (string file in new[] { "pending.flag", "transaction-" + Guid.NewGuid().ToString("N") + ".json" })
        {
            string path = Path.Combine(transactions, file);
            File.WriteAllText(path, "1");
            using (storage = NextStart(fixture))
                Assert(storage.LocalWorkspaceFolder(fixture.Shared) == older, file + " keeps the copy there.");
            File.Delete(path);
        }
        using (storage = NextStart(fixture))
            Assert(!Directory.Exists(older), "Without unfinished work the copy is moved.");
    }

    // The computer stops around the rename: before it, with only the folder above made, the copy is at the older place;
    // after it, at the short one. The next start finds the one whole copy either way.
    private static void RunLocalCopyStoppedMove(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-crash", out storage);
        storage.Dispose();
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            files = FolderFiles(older);
        Directory.CreateDirectory(Path.GetDirectoryName(place));
        using (storage = NextStart(fixture))
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && FolderFiles(place) == files
                    && !Directory.Exists(older),
                "A stop before the rename: the next start moves the copy."
            );
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place && FolderFiles(place) == files,
                "A stop after the rename: the next start uses the moved copy."
            );
            CommitsWaiting(storage, fixture, "After a stop");
        }
    }
}
