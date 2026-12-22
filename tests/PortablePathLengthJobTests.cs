using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// A background Commit that meets a path that is too long (PathLengthEndsCommitJob in PortablePathLength.cs): it ends
// and frees the system, unless its records may already be published or only the UNC stand-in is too long; then it
// pauses. The fixture is in PortableStorageTests.cs and the helpers in PortablePathLengthTests.cs. All names and files
// are synthetic.
internal static partial class PortableStorageTests
{
    // The fixture's records with one more Document.
    private static byte[] PathLengthRequest(CommitJobFixture fixture, string name, string sha256)
    {
        var request = (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(fixture.Request));
        var user =
            (Dictionary<string, object>)((object[])((Dictionary<string, object>)request["database"])["users"])[0];
        var artifact = new Dictionary<string, object>
        {
            { "kind", "SAAR" },
            { "filename", name },
            { "path", PathLengthSaar + name },
            { "sha256", sha256 },
        };
        user["artifacts"] = ((object[])user["artifacts"]).Concat(new object[] { artifact }).ToArray();
        return Encoding.UTF8.GetBytes(Json.Serialize(request));
    }

    // The job ends as failed with the operator's text, the system is free again, the waiting Documents are kept, and
    // the same records without the long name then commit. The foreground Commit is refused with the same reason.
    private static void RunPathLengthEndsJob(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "pl-job", out storage);
        CommitJobStartupEntry entry = TestStartupEntry("path-length");
        using (storage)
            try
            {
                // A waiting PDF whose ZIP is 3 characters too long under this computer's local copy.
                int root = storage.LocalWorkspacePath(fixture.SystemId).Length;
                string pdf = PathLengthName(root, PathLengthSaar, 258, "GEN_SAAR", ".pdf"),
                    name = pdf + ".zip";
                byte[] withoutIt = fixture.Request;
                PutWaiting(storage, fixture.SystemId, "Organizations/GOV/", PathLengthSaar + pdf, PdfBytes());
                fixture.Request = PathLengthRequest(fixture, pdf, Sha256(PdfBytes()));
                RefusedForLength(
                    storage,
                    fixture.SystemId,
                    "Foreground Commit",
                    name,
                    LocalSide,
                    3,
                    () => storage.PublishWorkspace(fixture.SystemId, fixture.Request)
                );
                string kept = PathLengthLocalFiles(storage, fixture.SystemId);
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                var runner = new CommitJobRunner(storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false);
                WaitUntil(() => !runner.Active, 20, "the job ends for a path that is too long");
                Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId);
                string error = Convert.ToString(status["error"]);
                Assert(
                    Convert.ToString(status["outcome"]) == "failed"
                        && error.Contains("File \"" + name + "\"")
                        && error.Contains("in this computer's local copy is 3 characters too long"),
                    "The job ends with the file, the side and by how much. " + Json.Serialize(status)
                );
                Assert(
                    LauncherPolicy.CommitJobRefusal(
                        true,
                        runner.ActiveSystemId,
                        fixture.SystemId,
                        "state-commit",
                        "POST"
                    ) == null
                        && entry.Read() == null
                        && !File.Exists(
                            Path.Combine(fixture.Shared, "System", PortableStorage.PendingPublicationFilename)
                        ),
                    "Changes are accepted again, and the ended job leaves no startup entry and no Commit pending marker."
                );
                using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, "pl-other", "m.json")))
                {
                    Assert(
                        other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                        "Another operator can take Full Access."
                    );
                    other.ReleaseLease(fixture.SystemId, "other-session");
                }
                Assert(
                    PathLengthLocalFiles(storage, fixture.SystemId) == kept && CommitJobSharedZips(fixture).Length == 0,
                    "The waiting Documents are kept in the local copy and nothing was published."
                );
                Assert(
                    storage.AcquireLease(fixture.SystemId, CommitJobPageSession),
                    "The page takes Full Access again."
                );
                storage.PublishWorkspace(fixture.SystemId, withoutIt);
                Assert(
                    CommitJobSharedZips(fixture).Length == 2 && ReadOnlySeesCommit(fixture),
                    "The kept Documents commit once the long name is out of the records."
                );
            }
            finally
            {
                entry.Delete();
            }
    }

    private static PortableStorage.CommitJobRunResult RunWithPathLengthError(
        PortableStorage storage,
        CommitJobFixture fixture,
        string stage
    )
    {
        PortableStorage.FailAfterStageForTests = stage;
        PortableStorage.FailAfterErrorForTests = at => new PathTooLongException("Injected after " + at + ".");
        try
        {
            return storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            PortableStorage.FailAfterErrorForTests = null;
        }
    }

    // A file whose copy fails for its path length reaches the job as the inner error of the Commit's own error.
    private static void RunPathLengthEndsJobInnerError(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "pl-inner", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.CommitJobRunResult ended = RunWithPathLengthError(
                storage,
                fixture,
                "publication-evidence-copy"
            );
            Assert(
                ended.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                    && ended.Message.Contains(fixture.Filenames[0])
                    && ended.Message.Contains("259 characters for a file")
                    && storage.AcquireLease(fixture.SystemId, "after-path-length"),
                "A path length error inside the Commit's error ends the job and frees Full Access. " + ended.Message
            );
            storage.ReleaseLease(fixture.SystemId, "after-path-length");
        }
    }

    // Once the records file may hold the job's records, a path that is too long only pauses the job, which finishes.
    private static void RunPathLengthPausesCommittedJob(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "pl-done", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.CommitJobRunResult paused = RunWithPathLengthError(
                storage,
                fixture,
                "publication-manifest-committed"
            );
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && !paused.Job.ManifestCommitted
                    && ReadOnlySeesCommit(fixture),
                "A path length error after the records file was written never ends the job. " + paused.Message
            );
            PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(1))
            );
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                "The published Commit finishes. " + done.Message
            );
        }
    }

    // A job that reaches the system folder by a longer UNC path (here a longer folder behind a junction) pauses while
    // only that path is too long, and completes once the mapped drive answers again. A path that is too long in the
    // local copy ends the job there too.
    private static void RunPathLengthPausesStandIn(string parent)
    {
        const string id = "pl-unc";
        string target = PathOfLength(Path.Combine(parent, "pl-target"), 144),
            link = Path.Combine(parent, "pl-drive"),
            unc = Path.Combine(target, "share"),
            stored = Path.Combine(link, "share"),
            name = PathLengthName(unc.Length, PathLengthSaar, 262);
        Directory.CreateDirectory(target);
        MakeShareJunction(link, target);
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage, stored);
        using (storage)
        {
            storage.StoreEvidencePdf(id, "GOV", "SAAR", name, PdfBytes());
            string zip = LocalEvidenceFile(storage, id, PathLengthSaar + name);
            fixture.Request = PathLengthRequest(fixture, name, Sha256(File.ReadAllBytes(zip)));
            storage.MappedDriveUnc = path => unc;
            StartCommitJob(storage, fixture);
        }
        Directory.Delete(link, false);
        PathLengthStandInRun(fixture, stored, unc, 0, PortableStorage.CommitJobRunOutcome.Paused);
        MakeShareJunction(link, target);
        PathLengthStandInRun(fixture, stored, unc, 1, PortableStorage.CommitJobRunOutcome.Completed);
        Assert(
            File.Exists(Path.Combine(stored, PathLengthSaar.Replace('/', '\\') + name)),
            "The Document is at its own path on the mapped drive."
        );
        // Another local copy, whose folder has a longer path than the UNC path.
        fixture.Cache = Path.Combine(PathOfLength(Path.Combine(parent, "pl-long"), 140), "mappings.json");
        using (storage = new PortableStorage("DOMAIN\\" + id, fixture.Cache))
        {
            Assert(storage.MapForFullSession(id, stored, CommitJobPageSession), "The page takes Full Access again.");
            string pdf = PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 258, "GEN_SAAR", ".pdf");
            PutWaiting(storage, id, "Organizations/GOV/", PathLengthSaar + pdf, PdfBytes());
            fixture.Request = PathLengthRequest(fixture, pdf, Sha256(PdfBytes()));
            storage.MappedDriveUnc = path => unc;
            StartCommitJob(storage, fixture);
        }
        Directory.Delete(link, false);
        PathLengthStandInRun(fixture, stored, unc, 2, PortableStorage.CommitJobRunOutcome.Failed);
    }

    // The same for a waiting file move: while only the stand-in's path is too long for its new name, the job pauses
    // instead of leaving the move for review, and it moves the file once the mapped drive answers again.
    private static void RunPathLengthPausesStandInMove(string parent)
    {
        const string id = "pl-uncm";
        string target = PathOfLength(Path.Combine(parent, "pl-mtarget"), 144),
            link = Path.Combine(parent, "pl-mdrive"),
            unc = Path.Combine(target, "share"),
            stored = Path.Combine(link, "share"),
            source = PathLengthSaar + "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip",
            name = PathLengthName(unc.Length, PathLengthSaar, 262);
        Directory.CreateDirectory(target);
        MakeShareJunction(link, target);
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, id, out storage, stored);
        using (storage)
        {
            string path = Path.Combine(stored, source.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, EvidenceZip(Path.GetFileNameWithoutExtension(path), TaggedPdf("stand-in move")));
            Assert(
                Equals(Decode(storage.NormalizeEvidenceFilename(id, source, name))["queued"], true),
                "The rename waits for Commit."
            );
            storage.MappedDriveUnc = given => unc;
            StartCommitJob(storage, fixture);
        }
        Directory.Delete(link, false);
        PathLengthStandInRun(fixture, stored, unc, 0, PortableStorage.CommitJobRunOutcome.Paused);
        MakeShareJunction(link, target);
        PathLengthStandInRun(fixture, stored, unc, 1, PortableStorage.CommitJobRunOutcome.Completed);
        Assert(
            File.Exists(Path.Combine(stored, PathLengthSaar.Replace('/', '\\') + name))
                && !File.Exists(Path.Combine(stored, source.Replace('/', '\\'))),
            "The file is at its new path on the mapped drive."
        );
    }

    private static void PathLengthStandInRun(
        CommitJobFixture fixture,
        string stored,
        string unc,
        int minutes,
        PortableStorage.CommitJobRunOutcome expected
    )
    {
        using (var storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.MappedDriveUnc = path => unc;
            storage.MapForCommitJob(fixture.SystemId, stored, unc);
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(minutes))
            );
            Assert(
                run.Outcome == expected && run.Message.Contains("too long") == (minutes != 1),
                "Run " + minutes + " through the stand-in or the drive should be " + expected + ". " + run.Message
            );
        }
    }
}
