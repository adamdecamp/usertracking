using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// The harder cases of where the local copy is (PortableLocalCopyPlace.cs): both places in use, an older release started
// after the move, and names that were shortened to fit the older place. The helpers are in
// PortableLocalCopyPlaceTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(destination + directory.Substring(source.Length));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, destination + file.Substring(source.Length));
    }

    // Both places exist, in each combination: the one with more to lose is used, the short one when they are equal.
    // Neither is changed or moved, and the one not shown is named once when it may hold changes.
    private static void RunLocalCopyBothPlaces(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-both", out storage);
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            samples = Path.Combine(folder, "s"),
            receipts = Path.Combine(samples, "receipts", "System", "Operation Receipts");
        Func<string, string> sample = use => Path.Combine(samples, use);
        // How much there is to lose in each sample.
        var uses = new[]
        {
            Tuple.Create("empty", 0),
            Tuple.Create("receipts", 0),
            Tuple.Create("committed", 1),
            Tuple.Create("ended job", 2),
            Tuple.Create("loose", 2),
            Tuple.Create("no state", 2),
            Tuple.Create("waiting", 2),
            Tuple.Create("only the map", 2),
            Tuple.Create("job", 3),
        };
        using (storage)
        {
            CopyFolder(older, sample("waiting"));
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CopyFolder(older, sample("job"));
            job.Phase = "failed";
            storage.SaveCommitJob(job);
            CopyFolder(older, sample("ended job"));
            storage.DeleteCommitJob(fixture.SystemId);
            storage.ReleaseLease(fixture.SystemId, job.JobId);
            Assert(storage.AcquireLease(fixture.SystemId, CommitJobPageSession), "The page takes Full Access again.");
            storage.PublishWorkspace(fixture.SystemId, fixture.Request);
        }
        // Opening the local copy's folder in the fixture left the note that it may have been changed by hand.
        File.Delete(Path.Combine(older, "System", "workspace-review-required.flag"));
        CopyFolder(older, sample("committed"));
        CopyFolder(older, sample("loose"));
        CopyFolder(older, sample("no state"));
        // Nothing but the local evidence map says that a Document waits.
        using (storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            storage.MapReadOnly(fixture.SystemId, fixture.Shared);
            Dictionary<string, Dictionary<string, object>> map = MoveLedgerMap(storage, fixture.SystemId);
            map.Values.First()["pending"] = true;
            InvokePrivate(storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
        }
        // Reading the map through the test helper opened the folder again.
        File.Delete(Path.Combine(older, "System", "workspace-review-required.flag"));
        CopyFolder(older, sample("only the map"));
        File.WriteAllBytes(Path.Combine(sample("loose"), "Organizations", "GOV", "loose.pdf"), TaggedPdf("loose"));
        File.Delete(Path.Combine(sample("no state"), "System", "workspace-state.json"));
        Directory.CreateDirectory(sample("empty"));
        Directory.CreateDirectory(receipts);
        File.WriteAllText(Path.Combine(receipts, "sample.json.dpapi"), "{}");
        foreach (Tuple<string, int> shortUse in uses)
        foreach (Tuple<string, int> olderUse in uses)
        {
            Directory.Delete(older, true);
            if (Directory.Exists(place))
                Directory.Delete(place, true);
            CopyFolder(sample(shortUse.Item1), place);
            CopyFolder(sample(olderUse.Item1), older);
            string what = shortUse.Item1 + " at the short place, " + olderUse.Item1 + " at the older one: ",
                expected = shortUse.Item2 >= olderUse.Item2 ? place : older,
                other = expected == place ? older : place,
                before = FolderFiles(place) + "\n--\n" + FolderFiles(older);
            bool tells = (expected == place ? olderUse : shortUse).Item2 >= 2;
            using (storage = NextStart(fixture))
            {
                string used = storage.LocalWorkspaceFolder(fixture.Shared),
                    first = storage.CachedMappings(false, true),
                    again = storage.CachedMappings(false, true);
                Assert(
                    used == expected
                        && first.Contains(NotShownText) == tells
                        && (!tells || first.Contains(NotShownText + Json.Serialize(other)))
                        && !again.Contains(NotShownText)
                        && FolderFiles(place) + "\n--\n" + FolderFiles(older) == before,
                    what + "used " + used + ". " + first.Substring(Math.Max(0, first.Length - 200))
                );
                Directory.Delete(expected, true);
                Assert(
                    storage.LocalWorkspaceFolder(fixture.Shared) == expected,
                    what + "the answer stays the same until the launcher closes."
                );
                Directory.CreateDirectory(expected);
            }
        }
    }

    // An operator starts an older release after the move: it makes a fresh copy at the older place and does not show the
    // waiting Documents. They are shown again by this release, and work left in the older place afterwards is shown once
    // the short place has nothing waiting. Everything reaches the system folder.
    private static void RunLocalCopyOlderRelease(string folder)
    {
        PortableStorage storage;
        CommitJobFixture fixture = OlderLocalCopy(folder, "lcp-back", out storage);
        storage.Dispose();
        NextStart(fixture).Dispose();
        string id = fixture.SystemId,
            older = OlderPlace(fixture),
            place = NewPlace(fixture),
            aside = place + "-aside",
            later = "Shaw_Vivian_(GOV)_GEN_SAAR_27SEP2026.pdf.zip";
        // The older release knows only the older place, so the short one is put out of its sight.
        Func<PortableStorage> olderRelease = () =>
        {
            Directory.Move(place, aside);
            Directory.CreateDirectory(older);
            var run = new PortableStorage("DOMAIN\\" + id, fixture.Cache);
            Assert(
                run.MapForFullSession(id, fixture.Shared, CommitJobPageSession)
                    && run.LocalWorkspaceFolder(fixture.Shared) == older,
                "The older release uses the older place."
            );
            run.VerifyLatest(id, "system-1", true);
            return run;
        };
        using (storage = olderRelease())
            Assert(WaitingDocuments(storage, id) == 0, "The older release does not show the waiting Documents.");
        Directory.Move(aside, place);
        string untouched = FolderFiles(older);
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && !storage.CachedMappings(false).Contains(NotShownText),
                "This release shows the waiting Documents again."
            );
            CommitsWaiting(storage, fixture, "After an older release ran");
            Assert(FolderFiles(older) == untouched, "The older place is left as it was.");
        }
        byte[] zip = EvidenceZip(later.Substring(0, later.Length - 4), TaggedPdf("older release"));
        var request = (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(fixture.Request));
        var user =
            (Dictionary<string, object>)((object[])((Dictionary<string, object>)request["database"])["users"])[0];
        user["artifacts"] = ((object[])user["artifacts"])
            .Concat(new object[] { PathLengthArtifact("SAAR", "Organizations/GOV/GOV SAAR/" + later, zip) })
            .ToArray();
        fixture.Request = Encoding.UTF8.GetBytes(Json.Serialize(request));
        using (storage = olderRelease())
            storage.StoreEvidence(id, "GOV", "SAAR", later, zip);
        Directory.Move(aside, place);
        using (storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == older
                    && storage.MapForFullSession(id, fixture.Shared, CommitJobPageSession)
                    && WaitingDocuments(storage, id) == 1,
                "What the older release left waiting is shown once the short place has nothing waiting."
            );
            storage.PublishWorkspace(id, fixture.Request);
        }
        using (storage = NextStart(fixture))
            Assert(
                storage.LocalWorkspaceFolder(fixture.Shared) == place
                    && !storage.CachedMappings(false).Contains(NotShownText)
                    && CommitJobSharedZips(fixture).Length == 3
                    && File.ReadAllBytes(Path.Combine(fixture.Shared, "Organizations", "GOV", "GOV SAAR", later))
                        .SequenceEqual(zip),
                "Everything is on the system folder and the short place is used again."
            );
    }

    // A Document whose archive name was shortened to fit the older place keeps that name, opens and commits after the
    // move, and an archive name given with _N there is still known.
    private static void RunLocalCopyShortenedNames(string folder)
    {
        const string id = "lcp-names";
        var system = new LongNameSystem
        {
            Parent = folder,
            SystemId = id,
            Shared = Path.Combine(folder, id + "-share"),
        };
        var fixture = new CommitJobFixture
        {
            SystemId = id,
            Shared = system.Shared,
            Cache = Path.Combine(folder, id, "mappings.json"),
        };
        string older = OlderPlace(fixture),
            place = NewPlace(fixture),
            today = "Organizations/GOV/GOV Archive/" + DateTime.UtcNow.ToString("yyyy-MM-dd") + "/",
            // It fits both places in its own folder; the archive folder is longer, and only the older place has no room.
            name = PathLengthName(older.Length, PathLengthCert, 259, "DoD_Cyber_Cert"),
            archived;
        Directory.CreateDirectory(system.Shared);
        Directory.CreateDirectory(older);
        using (var storage = new PortableStorage("DOMAIN\\" + id, fixture.Cache))
        {
            Assert(storage.MapForFullSession(id, system.Shared, LongNameSession(false)), "Full Access.");
            LongNameCommit(system, storage);
            storage.StoreEvidencePdf(id, "GOV", "DoD Cyber Cert", name, TaggedPdf("shortened"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + name));
            system.Artifacts.Add(PathLengthArtifact("DoD Cyber Cert", PathLengthCert + name, zip));
            LongNameCommit(system, storage);
            storage.ArchiveEvidence(id, PathLengthCert + name, "");
            archived = MoveLedgerMap(storage, id).Keys.Single(key => key.StartsWith(today, StringComparison.Ordinal));
            Assert(
                Path.GetFileName(archived).Length < name.Length
                    && older.Length + 1 + archived.Length <= 259
                    && place.Length + 1 + today.Length + name.Length <= 259,
                "The archive name was shortened for the older place and would not be for the short one. " + archived
            );
            PointArtifact(system.Artifacts[0], archived);
        }
        using (PortableStorage storage = NextStart(fixture))
        {
            Assert(
                storage.LocalWorkspaceFolder(system.Shared) == place && !Directory.Exists(older),
                "A local copy with a move waiting for Commit is moved."
            );
            Assert(storage.MapForFullSession(id, system.Shared, LongNameSession(false)), "Full Access.");
            Dictionary<string, object> result = LongNameCommit(system, storage);
            Assert(
                LongNameWarnings(result).Length == 0
                    && File.Exists(LongNameSharePath(system, archived))
                    && !File.Exists(LongNameSharePath(system, PathLengthCert + name))
                    && MoveLedgerMap(storage, id).ContainsKey(archived),
                "The Commit after the move uses the name given before it. " + Json.Serialize(result)
            );
            LongNameWorks(system, storage, "After the move of the local copy");
            string numbered =
                today + (string)InvokePrivate(null, "ArchiveName", system.Shared, older, today, name, ".pdf.zip", 1, 0);
            Assert(
                (bool)InvokePrivate(
                    null,
                    "IsGivenUpName",
                    system.Shared,
                    place,
                    today + name,
                    new Dictionary<string, object> { { "destination", numbered } }
                ),
                "A PDF unarchived before the move still finds its renamed ZIP. " + numbered
            );
        }
    }
}
