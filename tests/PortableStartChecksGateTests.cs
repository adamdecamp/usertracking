using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// The Commit gate (PortableStartChecksGate.cs): Commit reads and checks the records in the system folder before its
// first write to it, and SaveManifest never writes over records it could not read. The fixtures are in
// PortableShareMovesCommitTests.cs and PortableStorageTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunCommitRecordsGate(string parent)
    {
        RunCommitGateDamagedSection(parent, "damaged");
        RunCommitGateDamagedSection(parent, "missing");
        RunCommitGateChangedCatalog(parent, false);
        RunCommitGateChangedCatalog(parent, true);
        RunCommitGateReadsSectionsOnce(parent);
        RunSaveManifestReadError(parent);
        RunCommitReadErrorAtRecordsWrite(parent);
        RunCommitJobGateRefusal(parent);
        RunCommitJobGateShareError(parent);
        RunCommitJobGateOutage(parent);
        RunCommitJobGateAfterRecordsWritten(parent);
        RunCommitRetryAfterHalfWrittenRecords(parent);
    }

    private static string GateCatalog(string shared)
    {
        return Path.Combine(shared, "System", "information-system-user-tracker.json");
    }

    private static string[] GateSections(string shared)
    {
        return Directory.GetFiles(Path.Combine(shared, "System", "Database Shards"), "*", SearchOption.AllDirectories);
    }

    // Makes this computer's last complete read of the records the given number of minutes old. The launcher reads the
    // records sections again when that read is more than 10 minutes old. Returns the number of saved reads changed.
    private static int AgeRecordsCheck(string cacheDirectory, int minutes)
    {
        byte[] entropy = (byte[])
            typeof(PortableStorage)
                .GetMethod("ManifestCacheEntropy", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, null);
        string[] paths = Directory
            .EnumerateFiles(cacheDirectory, "verified-manifest.cache", SearchOption.AllDirectories)
            .ToArray();
        foreach (string path in paths)
        {
            var envelope =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        Encoding.UTF8.GetString(
                            ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser)
                        )
                    );
            envelope["verifiedAtUtc"] = DateTime
                .UtcNow.AddMinutes(-minutes)
                .ToString("o", CultureInfo.InvariantCulture);
            File.WriteAllBytes(
                path,
                ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(Json.Serialize(envelope)),
                    entropy,
                    DataProtectionScope.CurrentUser
                )
            );
        }
        return paths.Length;
    }

    // Every folder and file in the system folder with the file's SHA-256, or its length and time when it is held open.
    private static string SystemFolderSnapshot(string shared)
    {
        return String.Join(
            "\n",
            Directory
                .EnumerateFileSystemEntries(shared, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path =>
                {
                    string name = path.Substring(shared.Length);
                    if (Directory.Exists(path))
                        return name + " folder";
                    try
                    {
                        return name + " " + Sha256(File.ReadAllBytes(path));
                    }
                    catch (IOException)
                    {
                        var info = new FileInfo(path);
                        return name + " " + info.Length + " " + info.LastWriteTimeUtc.Ticks;
                    }
                })
        );
    }

    // The recorded operations that change the system folder: everything except reads, hashes, listings and checks.
    private static string[] GateShareWrites(string[] touches)
    {
        string[] reads = { "read ", "hash ", "list ", "path ", "fence-read ", "marker-read ", "recover-transactions " };
        return touches.Where(touch => !reads.Any(kind => touch.StartsWith(kind, StringComparison.Ordinal))).ToArray();
    }

    // A Document compressed in the local copy and named by the records, waiting for Commit.
    private static void AddWaitingDocument(MoveFixture fixture, string tag)
    {
        string name = "Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf",
            canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name;
        string organization = Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            "Organizations",
            "GOV"
        );
        File.WriteAllBytes(Path.Combine(organization, name), TaggedPdf("commit gate " + tag));
        fixture.Storage.OrganizeEvidence(fixture.SystemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
        fixture.Storage.CompressEvidence(fixture.SystemId, canonical);
        fixture.Artifacts.Add(
            new Dictionary<string, object>
            {
                { "kind", "DoD Cyber Cert" },
                { "filename", name + ".zip" },
                { "path", canonical + ".zip" },
                {
                    "sha256",
                    Sha256(File.ReadAllBytes(LocalEvidenceFile(fixture.Storage, fixture.SystemId, canonical + ".zip")))
                },
            }
        );
    }

    // Runs a Commit that must be refused by the gate, and checks that nothing in the system folder changed and that the
    // request is in the local copy. Returns the refusal.
    private static string RefusedCommit(MoveFixture fixture, string what)
    {
        string before = SystemFolderSnapshot(fixture.Shared);
        Exception refusal = null;
        ShareTouchProbe.Start();
        string[] touches;
        try
        {
            Publish(fixture);
        }
        catch (Exception error)
        {
            refusal = error;
        }
        finally
        {
            touches = ShareTouchProbe.Stop(fixture.Shared);
        }
        Assert(
            refusal is InvalidDataException,
            what
                + ": Commit is refused with an InvalidDataException. "
                + (refusal == null ? "none" : refusal.ToString())
        );
        string[] writes = GateShareWrites(touches);
        Assert(
            writes.Length == 0 && SystemFolderSnapshot(fixture.Shared) == before,
            what + ": a refused Commit writes nothing to the system folder. " + String.Join("; ", writes)
        );
        Assert(
            refusal.Message.StartsWith(
                "This Commit run stopped before it copied any records or documents to the system folder: ",
                StringComparison.Ordinal
            ) && refusal.Message.EndsWith(" Your changes are kept in the local copy on this computer."),
            what + ": the refusal says where Commit stopped and that the work is kept. " + refusal.Message
        );
        string working = fixture.Storage.ReadWorkingManifest(fixture.SystemId),
            revision = "R" + (fixture.Revision - 1).ToString(CultureInfo.InvariantCulture);
        Assert(
            ((object[])Decode(working)["users"]).Any(user =>
                (string)((Dictionary<string, object>)user)["middle"] == revision
            ) && fixture.Artifacts.All(item => working.Contains((string)item["filename"])),
            what + ": the refused request is saved in the local copy."
        );
        return refusal.Message;
    }

    // A records section that is damaged or missing refuses Commit before the waiting Document is copied. Once the
    // section is back, the same work commits.
    private static void RunCommitGateDamagedSection(string parent, string state)
    {
        MoveFixture fixture = NewMoveFixture(parent, "cg-" + state);
        using (fixture.Storage)
        {
            AddWaitingDocument(fixture, "Gate");
            string section = GateSections(fixture.Shared).Single();
            byte[] good = File.ReadAllBytes(section);
            Assert(
                AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11) == 1,
                "The fixture has one saved read of the records."
            );
            if (state == "missing")
                File.Delete(section);
            else
                File.WriteAllBytes(section, good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            string refusal = RefusedCommit(fixture, "A " + state + " records section");
            Assert(
                refusal.Contains(
                    state == "missing"
                        ? "A required records section is missing or outside managed storage."
                        : "A records section failed its SHA-256 integrity check."
                ),
                "The refusal names the " + state + " records section. " + refusal
            );
            File.WriteAllBytes(section, good);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                Convert.ToInt32(result["publishedFiles"], CultureInfo.InvariantCulture) == 1
                    && File.Exists(SharePath(fixture, (string)fixture.Artifacts[0]["path"])),
                "With the records section back (" + state + "), the work kept in the local copy commits."
            );
        }
    }

    // The bytes of the records catalog changed while its checksum file, its length and its time stayed the same. aged:
    // the last complete read is older than 10 minutes, so Commit reads everything again; else Commit accepts the recent
    // read for the sections, and still hashes the catalog's bytes.
    private static void RunCommitGateChangedCatalog(string parent, bool aged)
    {
        MoveFixture fixture = NewMoveFixture(parent, aged ? "cg-cat-old" : "cg-cat");
        using (fixture.Storage)
        {
            AddWaitingDocument(fixture, "Gate");
            string catalog = GateCatalog(fixture.Shared),
                checksum = File.ReadAllText(catalog + ".sha256");
            byte[] good = File.ReadAllBytes(catalog);
            DateTime written = File.GetLastWriteTimeUtc(catalog);
            byte[] changed = (byte[])good.Clone();
            int at = Array.LastIndexOf(changed, (byte)'e');
            changed[at] = (byte)'E';
            if (aged)
                Assert(
                    AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11) == 1,
                    "The saved read of the records is made older than 10 minutes."
                );
            File.WriteAllBytes(catalog, changed);
            File.SetLastWriteTimeUtc(catalog, written);
            if (!aged)
                Assert(
                    RefusalMessage(() => fixture.Storage.ReadManifest(fixture.SystemId)) == null,
                    "A read within 10 minutes of a complete read accepts the catalog on its checksum file, length and time."
                );
            string refusal = RefusedCommit(fixture, "A changed records catalog" + (aged ? " (older read)" : ""));
            // The same words on both paths. The sentence that Full Access is blocked, which ends this message when the
            // records are read to open Full Access, is untrue at Commit and is left out.
            Assert(
                refusal
                    == "This Commit run stopped before it copied any records or documents to the system folder: "
                        + "The records file failed its SHA-256 integrity check."
                        + " Your changes are kept in the local copy on this computer."
                    && !refusal.Contains("Full Access is blocked")
                    && File.ReadAllText(catalog + ".sha256") == checksum,
                "The refusal names the records file and nothing else, and its checksum file is as it was. " + refusal
            );
            File.WriteAllBytes(catalog, good);
            File.SetLastWriteTimeUtc(catalog, written);
            Assert(
                Convert.ToInt32(Publish(fixture)["publishedFiles"], CultureInfo.InvariantCulture) == 1,
                "With the records catalog back, the work kept in the local copy commits."
            );
        }
    }

    // How many times the file was touched in the given way ("read": all of its bytes were read; "hash": it was read
    // again to compute its SHA-256).
    private static int TouchCount(string[] touches, string kind, string path)
    {
        return touches.Count(touch =>
            String.Equals(touch, kind + " " + Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
        );
    }

    // The records sections that the records catalog in the system folder names, by organization.
    private static Dictionary<string, string> CatalogSections(string shared)
    {
        return ((object[])Decode(File.ReadAllText(GateCatalog(shared)))["userShards"])
            .Cast<Dictionary<string, object>>()
            .ToDictionary(
                item => (string)item["organization"],
                item => Path.Combine(shared, "System", ((string)item["file"]).Replace('/', Path.DirectorySeparatorChar))
            );
    }

    // Records with one user in each of two organizations. Each call changes the first user only (organization GOV).
    private static byte[] TwoOrganizationRequest(MoveFixture fixture)
    {
        var database = Decode(Database("first@example.test"));
        var first = (Dictionary<string, object>)((object[])database["users"])[0];
        first["middle"] = "R" + (fixture.Revision++).ToString(CultureInfo.InvariantCulture);
        var second = new Dictionary<string, object>(first);
        second["id"] = "user-2";
        second["organization"] = "CTR";
        second["middle"] = "";
        second["email"] = "second@example.test";
        database["users"] = new object[] { first, second };
        return Encoding.UTF8.GetBytes(
            Json.Serialize(
                new Dictionary<string, object>
                {
                    { "database", database },
                    { "csv", PublicationCsvText(new string[0]) },
                }
            )
        );
    }

    // What one Commit reads of the records sections in the system folder, measured on records with two organizations
    // when the Commit changes one. The gate reads each section once and the records write that follows accepts that
    // read. The section the Commit keeps is then read once more, to compute its SHA-256 before the new catalog names
    // it again (BuildShardedManifest; so it was before the gate). A Commit within 10 minutes of a complete read does
    // not read the sections for the gate; the gate hashes the catalog before anything is written.
    private static void RunCommitGateReadsSectionsOnce(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "cg-once");
        using (fixture.Storage)
        {
            string catalog = GateCatalog(fixture.Shared);
            fixture.Storage.PublishWorkspace(fixture.SystemId, TwoOrganizationRequest(fixture));
            Dictionary<string, string> before = CatalogSections(fixture.Shared);
            Assert(
                before.Count == 2 && AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11) == 1,
                "The records have two sections, and the saved read of them is made older than 10 minutes."
            );
            string[] touches = Touches(
                () => fixture.Storage.PublishWorkspace(fixture.SystemId, TwoOrganizationRequest(fixture)),
                fixture.Shared
            );
            Dictionary<string, string> after = CatalogSections(fixture.Shared);
            Assert(
                after["CTR"] == before["CTR"] && after["GOV"] != before["GOV"],
                "The Commit kept one records section and replaced the other."
            );
            Assert(
                TouchCount(touches, "read", before["GOV"]) == 1
                    && TouchCount(touches, "read", before["CTR"]) == 1
                    && TouchCount(touches, "hash", before["GOV"]) == 0
                    && TouchCount(touches, "hash", before["CTR"]) == 1,
                "A Commit whose last complete read is older than 10 minutes reads each records section once, and reads the section it keeps once more for its SHA-256. "
                    + String.Join("; ", touches.Where(touch => touch.Contains("Database Shards")))
            );
            before = after;
            touches = Touches(
                () => fixture.Storage.PublishWorkspace(fixture.SystemId, TwoOrganizationRequest(fixture)),
                fixture.Shared
            );
            int hashed = Array.FindIndex(
                    touches,
                    touch =>
                        String.Equals(touch, "read " + Path.GetFullPath(catalog), StringComparison.OrdinalIgnoreCase)
                ),
                written = Array.FindIndex(touches, touch => GateShareWrites(new[] { touch }).Length == 1);
            Assert(
                TouchCount(touches, "read", before["GOV"]) == 0
                    && TouchCount(touches, "read", before["CTR"]) == 0
                    && TouchCount(touches, "hash", before["GOV"]) == 0
                    && TouchCount(touches, "hash", before["CTR"]) == 1
                    && hashed >= 0
                    && written > hashed,
                "A Commit within 10 minutes of a complete read does not read the records sections for its check, reads the section it keeps once for its SHA-256, and hashes the catalog before it writes. "
                    + String.Join("; ", touches)
            );
        }
    }

    // Runs the action with the file held open so that no one else can read it, and with no wait between read attempts.
    private static string WhileUnreadable(string path, Action action)
    {
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = attempt => 0;
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                return RefusalMessage(action);
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    // SaveManifest stops when the records it is about to replace cannot be read. Before, it went on and wrote the
    // sections of the new records before the catalog.
    private static void RunSaveManifestReadError(string parent)
    {
        string shared = Path.Combine(parent, "cg-save-share"),
            cache = Path.Combine(parent, "cg-save");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\cg-save", Path.Combine(cache, "mappings.json")))
        {
            storage.Map("cg-save", shared);
            storage.SaveManifest("cg-save", Database("first@example.test"));
            string before = SystemFolderSnapshot(shared);
            AgeRecordsCheck(cache, 11);
            string failure = WhileUnreadable(
                GateCatalog(shared),
                () => storage.SaveManifest("cg-save", Database("second@example.test"))
            );
            Assert(
                failure != null && failure.StartsWith("IOException: ", StringComparison.Ordinal),
                "A save stops when the records in the system folder cannot be read. " + failure
            );
            Assert(
                SystemFolderSnapshot(shared) == before
                    && storage.ReadManifest("cg-save").Contains("first@example.test"),
                "A save that could not read the records wrote nothing over them."
            );
            storage.SaveManifest("cg-save", Database("second@example.test"));
            Assert(
                storage.ReadManifest("cg-save").Contains("second@example.test"),
                "The save goes through once the records can be read."
            );
        }
    }

    // The system folder stops answering between the gate and the records write: Commit fails, the records and their
    // sections are as they were, and the next Commit finishes the work.
    private static void RunCommitReadErrorAtRecordsWrite(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "cg-write");
        using (fixture.Storage)
        {
            AddWaitingDocument(fixture, "Gate");
            string catalog = GateCatalog(fixture.Shared),
                records = Path.Combine(fixture.Shared, "System"),
                before = null,
                failure = null;
            Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
            FileStream held = null;
            PortableStorage.NetworkRetryDelayForTests = attempt => 0;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage != "publication-evidence-verified" || held != null)
                    return;
                AgeRecordsCheck(Path.Combine(parent, fixture.SystemId), 11);
                before = String.Join(
                    "\n",
                    new[] { catalog, catalog + ".sha256" }
                        .Concat(GateSections(fixture.Shared))
                        .Select(path => path + " " + Sha256(File.ReadAllBytes(path)))
                );
                held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.None);
            };
            try
            {
                failure = RefusalMessage(() => Publish(fixture));
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                PortableStorage.NetworkRetryDelayForTests = delay;
                if (held != null)
                    held.Dispose();
            }
            Assert(
                before != null && failure != null && failure.StartsWith("IOException: ", StringComparison.Ordinal),
                "Commit fails when the records cannot be read just before they are written. " + failure
            );
            string after = String.Join(
                "\n",
                new[] { catalog, catalog + ".sha256" }
                    .Concat(GateSections(fixture.Shared))
                    .Select(path => path + " " + Sha256(File.ReadAllBytes(path)))
            );
            Assert(
                after == before && Directory.Exists(records),
                "A Commit that could not read the records wrote nothing over them or their sections."
            );
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, (string)fixture.Artifacts[0]["path"]))
                    && fixture
                        .Storage.ReadManifest(fixture.SystemId)
                        .Contains((string)fixture.Artifacts[0]["filename"]),
                "The next Commit writes the records."
            );
        }
    }

    // The background Commit job that the gate refuses ends as failed and is kept; it copies no Document, leaves the
    // records as they were, is not run again and releases its lease.
    private static void RunCommitJobGateRefusal(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "cg-job", out storage);
        using (storage)
        {
            string section = GateSections(fixture.Shared).Single(),
                before = CommitJobManifestHash(fixture);
            StartCommitJob(storage, fixture);
            AgeRecordsCheck(Path.GetDirectoryName(fixture.Cache), 11);
            byte[] good = File.ReadAllBytes(section);
            byte[] damaged = good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray();
            File.WriteAllBytes(section, damaged);
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            PortableStorage.CommitJobLoadResult kept = storage.LoadCommitJob(fixture.SystemId);
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                    && kept.Status == PortableStorage.CommitJobLoadStatus.Loaded
                    && kept.Job.Phase == "failed"
                    && kept.Job.LastError.Contains("A records section failed its SHA-256 integrity check.")
                    && kept.Job.LastError.Contains("Your changes are kept in the local copy on this computer."),
                "A background Commit that finds a damaged records section ends as failed and is kept. " + run.Message
            );
            Assert(
                CommitJobSharedZips(fixture).Length == 0
                    && CommitJobManifestHash(fixture) == before
                    && File.ReadAllBytes(section).SequenceEqual(damaged)
                    && fixture.Filenames.All(name => storage.ReadWorkingManifest(fixture.SystemId).Contains(name)),
                "The refused job copied no Document, left the records as they were, and its work is in the local copy."
            );
            Assert(
                storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1))).Outcome
                    == PortableStorage.CommitJobRunOutcome.Failed
                    && CommitJobSharedZips(fixture).Length == 0,
                "The failed job is not run again."
            );
            Assert(storage.AcquireLease(fixture.SystemId, "after-gate"), "The failed job released its lease.");
            storage.ReleaseLease(fixture.SystemId, "after-gate");
            storage.DeleteCommitJob(fixture.SystemId);
        }
    }

    // A records section that cannot be read (a file or network error) pauses the job, as before; it then completes.
    private static void RunCommitJobGateShareError(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "cg-job-io", out storage);
        using (storage)
        {
            string section = GateSections(fixture.Shared).Single();
            StartCommitJob(storage, fixture);
            AgeRecordsCheck(Path.GetDirectoryName(fixture.Cache), 11);
            PortableStorage.CommitJobRunResult paused = null;
            WhileUnreadable(
                section,
                () => paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock))
            );
            Assert(
                paused != null
                    && paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && CommitJobSharedZips(fixture).Length == 0,
                "A records section that cannot be read pauses the background Commit before any Document is copied. "
                    + (paused == null ? "" : paused.Message)
            );
            PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(15))
            );
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobSharedZips(fixture).Length == 2
                    && ReadOnlySeesCommit(fixture),
                "The paused job completes once the records section can be read. " + done.Message
            );
        }
    }

    // The system folder stops listing its records file while the gate checks a records section that is not there. That
    // is a file error, not damage: the job pauses, and completes when the folder answers and the section is back.
    private static void RunCommitJobGateOutage(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "cg-job-out", out storage);
        using (storage)
        {
            string section = GateSections(fixture.Shared).Single(),
                catalog = GateCatalog(fixture.Shared);
            StartCommitJob(storage, fixture);
            AgeRecordsCheck(Path.GetDirectoryName(fixture.Cache), 11);
            byte[] good = File.ReadAllBytes(section);
            File.Delete(section);
            int asked = 0;
            PortableStorage.CommitJobRunResult paused;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "commit-records-check-failed" && asked++ == 0)
                    File.Move(catalog, catalog + ".away");
            };
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                if (File.Exists(catalog + ".away"))
                    File.Move(catalog + ".away", catalog);
            }
            Assert(
                asked == 1
                    && paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && paused.Message.Contains("The system folder no longer lists its records file")
                    && CommitJobSharedZips(fixture).Length == 0,
                "A system folder that stops answering during the check pauses the background Commit; it is not reported as damaged records. "
                    + paused.Message
            );
            File.WriteAllBytes(section, good);
            PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(15))
            );
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobSharedZips(fixture).Length == 2
                    && ReadOnlySeesCommit(fixture),
                "The paused job completes once the system folder answers. " + done.Message
            );
        }
    }

    // A job whose earlier run wrote its records is not ended by damage found in a launcher run whose start-up checks
    // passed. Run 1 stops just after the records write;
    // run 2 stops after it has written its journal again as "prepared", so the journal no longer says that the records
    // were written; run 3 finds a damaged records section. The job pauses, and completes when the section is back.
    private static void RunCommitJobGateAfterRecordsWritten(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "cg-job-late", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.CommitJobRunResult first,
                second;
            try
            {
                PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
                first = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                PortableStorage.FailAfterStageForTests = "publication-prepared";
                second = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && second.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && second.Message.Contains("publication-prepared")
                    && !second.Job.ManifestCommitted
                    && ReadOnlySeesCommit(fixture),
                "The job wrote its records, then paused twice. " + first.Message + " / " + second.Message
            );
            Assert(
                AgeRecordsCheck(Path.GetDirectoryName(fixture.Cache), 11) == 1,
                "The saved read of the records is made older than 10 minutes."
            );
            Dictionary<string, byte[]> good = GateSections(fixture.Shared)
                .ToDictionary(path => path, File.ReadAllBytes);
            foreach (string path in good.Keys)
                File.WriteAllBytes(path, good[path].Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            PortableStorage.CommitJobRunResult third = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddHours(2))
            );
            Assert(
                third.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && storage.LoadCommitJob(fixture.SystemId).Job.Phase == "paused"
                    && third.Message
                        == "This run of the background Commit stopped at its check of the records in the system folder"
                            + " and copied no records or documents: A records section failed its SHA-256 integrity check."
                            + " An earlier run of this Commit may already have written its records there. Your changes"
                            + " are kept in the local copy on this computer. If this does not clear, exit R.A.P.T.O.R."
                            + " and open it again. If the check still fails then, this Commit ends, and Verify Storage and the"
                            + " repair tools can be used.",
                "A job that wrote its records in an earlier run pauses when the gate finds a damaged section. "
                    + third.Outcome
                    + " "
                    + third.Message
            );
            foreach (string path in good.Keys)
                File.WriteAllBytes(path, good[path]);
            PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddHours(3))
            );
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobSharedZips(fixture).Length == 2
                    && ReadOnlySeesCommit(fixture),
                "The job completes once the records section is back. " + done.Message
            );
        }
    }

    // A Commit wrote the records catalog and failed before it wrote the checksum file. The gate of the next Commit
    // completes that write and finds the first attempt's records in the system folder: different records are refused
    // as changed in the system folder and the first attempt's records stay; the first attempt's records then commit.
    private static void RunCommitRetryAfterHalfWrittenRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "cg-half");
        using (fixture.Storage)
        {
            string catalog = GateCatalog(fixture.Shared),
                failure;
            PortableStorage.FailAfterStageForTests = "manifest-write-before-checksum";
            try
            {
                failure = RefusalMessage(() => Publish(fixture));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            string written = Sha256(File.ReadAllBytes(catalog));
            Assert(
                failure != null
                    && failure.StartsWith("IOException: ", StringComparison.Ordinal)
                    && !File.ReadAllText(catalog + ".sha256").StartsWith(written, StringComparison.OrdinalIgnoreCase),
                "The Commit failed between the records catalog and its checksum file. " + failure
            );
            string refusal = RefusalMessage(() => Publish(fixture));
            Assert(
                refusal != null
                    && refusal.Contains("The records file in the system folder changed during this session.")
                    && Sha256(File.ReadAllBytes(catalog)) == written
                    && File.ReadAllText(catalog + ".sha256").StartsWith(written, StringComparison.OrdinalIgnoreCase),
                "Different records are refused after the half-written Commit, and the first attempt's records stay. "
                    + refusal
            );
            fixture.Revision -= 2;
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                Sha256(File.ReadAllBytes(catalog)) == written
                    && fixture.Storage.ReadManifest(fixture.SystemId).Contains("\"R" + (fixture.Revision - 1) + "\""),
                "The first attempt's records commit without another records write. " + Json.Serialize(result)
            );
        }
    }
}
