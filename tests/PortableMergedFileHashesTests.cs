using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Which file an added hash is of, when the merge of two operators' records finds a Document at another path on one side
// (IsMergedFile, PortableMergedRecordHashes.cs). All names and files are synthetic.
internal static partial class PortableStorageTests
{
    // Another PDF with the Document's name, as a ZIP that waits for Commit. Returns the hash of the ZIP.
    private static string PutOtherWaitingFile(PortableStorage storage, string id, string tag)
    {
        string path = DocumentPath(tag),
            pdf = path.Substring(0, path.Length - ".zip".Length);
        string name = Path.GetFileName(pdf);
        File.WriteAllBytes(
            Path.Combine(storage.LocalWorkspacePath(id), "Organizations", "GOV", name),
            TaggedPdf("another file for " + tag)
        );
        storage.OrganizeEvidence(id, "Organizations/GOV/" + name, "DoD Cyber Cert");
        storage.CompressEvidence(id, pdf);
        return Sha256(File.ReadAllBytes(LocalEvidenceFile(storage, id, path)));
    }

    // Three records with no hash. Waits: another file waits here under its name, and the other operator renames the
    // recorded one, so this computer's Commit takes the waiting file for the record before it is refused. Fresh: a rename of
    // the recorded file waits here, that file is gone from the system folder, and the other operator commits another one
    // under its name. Proven: the local copy has the hash of the recorded file, and the other operator renames it.
    internal static void RunMergedFileHashes(string parent)
    {
        string[] tags = { "Waits", "Fresh", "Proven" };
        MoveFixture fixture = NewMoveFixture(parent, "merge-files");
        PortableStorage first = fixture.Storage;
        string id = fixture.SystemId;
        using (first)
        using (var own = new PortableStorage("DOMAIN\\own", Path.Combine(parent, id + "-own", "mappings.json")))
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id + "-other", "mappings.json")))
        {
            Func<PortableStorage, string, Dictionary<string, object>> open = (storage, session) =>
            {
                Assert(storage.MapForFullSession(id, fixture.Shared, session), session + " takes Full Access.");
                return (Dictionary<string, object>)Decode(storage.VerifyLatest(id, "system-1"))["manifest"];
            };
            Action<PortableStorage, Dictionary<string, object>, string> rename = (storage, records, tag) =>
            {
                string target = SweepTarget(fixture, "rename", DocumentPath(tag));
                fixture.Storage = storage;
                Queue(
                    fixture,
                    DocumentPath(tag),
                    target,
                    "rename",
                    Sha256(File.ReadAllBytes(SharePath(fixture, DocumentPath(tag))))
                );
                fixture.Storage = first;
                PointArtifact(SweepArtifact(records, tag), target);
            };
            Dictionary<string, object> page = Decode(Database("files@example.test"));
            string user = Json.Serialize(((object[])page["users"])[0]);
            page["users"] = tags.Concat(new[] { "Note" })
                .Select(tag =>
                {
                    Dictionary<string, object> item = Decode(user);
                    item["id"] = "user-" + tag;
                    item["email"] = tag.ToLowerInvariant() + "@example.test";
                    return (object)item;
                })
                .ToArray();
            foreach (string tag in tags)
                SweepLocalDocument(fixture, page, tag);
            first.PublishWorkspace(id, SweepRequest(page));
            first.ReleaseLease(id, id + "-session");
            Dictionary<string, string> hashes = tags.ToDictionary(
                tag => tag,
                tag => Sha256(File.ReadAllBytes(SharePath(fixture, DocumentPath(tag))))
            );
            page = open(other, "other-session");
            foreach (string tag in tags)
                SweepArtifact(page, tag).Remove("sha256");
            other.PublishWorkspace(id, SweepRequest(page));
            other.ReleaseLease(id, "other-session");

            Dictionary<string, object> mine = open(own, "own-session");
            Assert(tags.All(tag => SweepHash(SweepArtifact(mine, tag)) == null), "No record gives a hash.");
            Dictionary<string, object> unchanged = Decode(Json.Serialize(mine));
            string waiting = PutOtherWaitingFile(own, id, "Waits");
            rename(own, mine, "Fresh");
            SweepArtifact(mine, "Proven")["sha256"] = hashes["Proven"];
            SweepUser(mine, "Note")["middle"] = "Edited";
            own.SaveSystemState(id, SweepRequest(mine));
            own.ReleaseLease(id, "own-session");

            File.Delete(SharePath(fixture, DocumentPath("Fresh")));
            page = open(other, "other-session");
            rename(other, page, "Waits");
            rename(other, page, "Proven");
            string stored = PutOtherWaitingFile(other, id, "Fresh");
            page = (Dictionary<string, object>)Decode(other.PublishWorkspace(id, SweepRequest(page)))["manifest"];
            Assert(
                SweepHash(SweepArtifact(page, "Waits")) == null
                    && SweepHash(SweepArtifact(page, "Proven")) == null
                    && SweepHash(SweepArtifact(page, "Fresh")) == stored
                    && stored != hashes["Fresh"],
                "The other operator renames two files without a hash and stores a new one: " + Json.Serialize(page)
            );
            other.ReleaseLease(id, "other-session");

            Assert(own.MapForFullSession(id, fixture.Shared, "own-session"), "This operator takes over.");
            Assert(
                RefusalMessage(() => own.PublishWorkspace(id, SweepRequest(mine)))
                    .Contains("records file in the system folder changed"),
                "The Commit is refused because the records changed."
            );
            string refusal = RefusalMessage(() => own.VerifyLatest(id, "system-1"));
            Assert(
                refusal != null && refusal.Contains("changed the same 2 record(s): user user-Fresh, user user-Waits."),
                "The hash of another file is not merged into the record of a renamed one: " + refusal
            );
            // The two records as they were, and the refused Commit's hash in the local copy no longer.
            foreach (string tag in new[] { "Waits", "Fresh" })
                SweepUser(mine, tag)["artifacts"] = SweepUser(unchanged, tag)["artifacts"];
            own.SaveSystemState(id, SweepRequest(mine));
            // A file that cannot be read now is not shown to be the one with the hash: the operator is asked about its
            // record, as for any other file, and the next opening reads it again.
            string proven = SharePath(fixture, SweepTarget(fixture, "rename", DocumentPath("Proven"))),
                held = null;
            byte[] content = File.ReadAllBytes(proven);
            Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
            PortableStorage.NetworkRetryDelayForTests = milliseconds => 0;
            try
            {
                using (new FileStream(proven, FileMode.Open, FileAccess.Read, FileShare.None))
                    held = RefusalMessage(() => own.VerifyLatest(id, "system-1"));
            }
            finally
            {
                PortableStorage.NetworkRetryDelayForTests = delay;
            }
            // Over the size limit of a Document.
            using (FileStream file = File.OpenWrite(proven))
                file.SetLength(110L * 1024 * 1024 + 1);
            string large = RefusalMessage(() => own.VerifyLatest(id, "system-1"));
            File.WriteAllBytes(proven, content);
            Assert(
                new[] { held, large }.All(message =>
                    message != null && message.Contains("changed the same 1 record(s): user user-Proven.")
                ),
                "A file that another program has open or that is too large asks about its record: "
                    + held
                    + " | "
                    + large
            );
            page = (Dictionary<string, object>)Decode(own.VerifyLatest(id, "system-1"))["manifest"];
            Assert(
                SweepHash(SweepArtifact(page, "Waits")) == null
                    && SweepHash(SweepArtifact(page, "Fresh")) == stored
                    && SweepHash(SweepArtifact(page, "Proven")) == hashes["Proven"]
                    && waiting != hashes["Waits"]
                    && (string)SweepUser(page, "Note")["middle"] == "Edited"
                    && new[] { "Waits", "Proven" }.All(tag =>
                        (string)SweepArtifact(page, tag)["path"] == SweepTarget(fixture, "rename", DocumentPath(tag))
                        && Sha256(File.ReadAllBytes(SharePath(fixture, (string)SweepArtifact(page, tag)["path"])))
                            == hashes[tag]
                    ),
                "The hash of the renamed file itself is kept with its new name: " + Json.Serialize(page)
            );
        }
    }
}
