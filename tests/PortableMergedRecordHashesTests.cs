using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The merge of two operators' records (PortableMergedRecordHashes.cs) when one of them added the hash of a Document that
// had none, as a Commit does: every pair of edits through the merge itself, then two launchers with waiting moves. All
// names and files are synthetic.
internal static partial class PortableStorageTests
{
    // A user's records with one edit made to them. Main is the Document whose hash is added, Second another one of its
    // type ("two" only) and Other one of another type.
    private sealed class MergeSide
    {
        public Dictionary<string, object> Database;
        public Dictionary<string, object> User;
        public Dictionary<string, object> Main;
        public Dictionary<string, object> Second;
        public Dictionary<string, object> Other;

        public void Documents(Func<IEnumerable<object>, IEnumerable<object>> change)
        {
            User["artifacts"] = change((object[])User["artifacts"]).ToArray();
        }
    }

    // stored-again and replaced: another file was stored for the Document, with no hash, at the same path or at another.
    // replaced-hash: the same with its hash, as every current screen stores one.
    private static readonly Dictionary<string, Action<MergeSide>> MergeEdits = new Dictionary<string, Action<MergeSide>>
    {
        { "none", side => { } },
        { "email", side => side.User["email"] = "edited@example.test" },
        { "field-order", side => MergeReorder(side.User) },
        { "document-field-order", side => MergeReorder(side.Main) },
        { "review-flag", side => side.Main["recognitionReviewRequired"] = true },
        {
            "add-document",
            side => side.Documents(items => items.Concat(new object[] { MergeDocument("SAAR", "New") }))
        },
        {
            "add-same-type",
            side => side.Documents(items => items.Concat(new object[] { MergeDocument("DoD Cyber Cert", "Third") }))
        },
        { "drop-main", side => side.Documents(items => items.Where(item => item != side.Main)) },
        { "drop-other", side => side.Documents(items => items.Where(item => item != side.Other)) },
        { "other-hash-gone", side => side.Other.Remove("sha256") },
        { "other-hash-changed", side => side.Other["sha256"] = MergeHash('d') },
        { "rename", side => PointArtifact(side.Main, "Organizations/GOV/GOV DoD Cyber Cert/Renamed.pdf.zip") },
        { "organize", side => PointArtifact(side.Main, "Organizations/GOV/GOV DTA Training/Main.pdf.zip") },
        { "archive", side => PointArtifact(side.Main, "Organizations/GOV/GOV Archive/2026-12-01/Main.pdf.zip") },
        { "hash", side => side.Main["sha256"] = MergeHash('a') },
        { "other-value", side => side.Main["sha256"] = MergeHash('b') },
        { "hash-gone", side => side.Main.Remove("sha256") },
        {
            "hash-email",
            side =>
            {
                side.Main["sha256"] = MergeHash('a');
                side.User["email"] = "edited@example.test";
            }
        },
        {
            "hash-rename",
            side =>
            {
                side.Main["sha256"] = MergeHash('a');
                PointArtifact(side.Main, "Organizations/GOV/GOV DoD Cyber Cert/Renamed.pdf.zip");
            }
        },
        { "second-hash", side => (side.Second ?? side.Other)["sha256"] = MergeHash('e') },
        { "stored-again", side => side.Main["storedAt"] = "2026-12-20T10:00:00.000Z" },
        {
            "replaced",
            side =>
            {
                side.Main["storedAt"] = "2026-12-20T10:00:00.000Z";
                PointArtifact(side.Main, "Organizations/GOV/GOV DoD Cyber Cert/Newer.pdf.zip");
            }
        },
        {
            "replaced-hash",
            side =>
            {
                side.Main["storedAt"] = "2026-12-20T10:00:00.000Z";
                side.Main["sha256"] = MergeHash('f');
                PointArtifact(side.Main, "Organizations/GOV/GOV DoD Cyber Cert/Newer.pdf.zip");
            }
        },
    };

    private static string MergeHash(char digit)
    {
        return new string(digit, 64);
    }

    private static Dictionary<string, object> MergeDocument(string kind, string name)
    {
        var document = new Dictionary<string, object> { { "kind", kind } };
        PointArtifact(document, "Organizations/GOV/GOV DoD Cyber Cert/" + name + ".pdf.zip");
        document["storedAt"] = "2026-01-02T10:00:00.000Z";
        return document;
    }

    // The same fields, the last one first.
    private static void MergeReorder(Dictionary<string, object> record)
    {
        KeyValuePair<string, object>[] fields = record.Reverse().ToArray();
        record.Clear();
        foreach (KeyValuePair<string, object> field in fields)
            record.Add(field.Key, field.Value);
    }

    // records: "one" Document of its type with no hash, "two" of them, or "hashed", one that has a hash already.
    private static MergeSide MergeRecords(string records, params string[] edits)
    {
        var side = new MergeSide { Database = Decode(Database("merge@example.test")) };
        // With the fields that opening the records adds.
        InvokePrivate(null, "ValidateDatabaseObject", side.Database);
        side.User = (Dictionary<string, object>)((object[])side.Database["users"])[0];
        side.Main = MergeDocument("DoD Cyber Cert", "Main");
        side.Other = MergeDocument("DTA Training", "Other");
        side.Other["sha256"] = MergeHash('c');
        if (records == "hashed")
            side.Main["sha256"] = MergeHash('9');
        if (records == "two")
            side.Second = MergeDocument("DoD Cyber Cert", "Second");
        side.Documents(items => new object[] { side.Main, side.Second, side.Other }.Where(item => item != null));
        foreach (string edit in edits)
            MergeEdits[edit](side);
        return side;
    }

    // The records as text, whatever the order of their fields.
    private static string MergeText(Dictionary<string, object> database)
    {
        return Json.Serialize(
            new[] { "systems", "users" }
                .Select(field =>
                    typeof(PortableStorage)
                        .GetMethod(
                            "Canonical",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
                        )
                        .Invoke(null, new[] { database[field] })
                )
                .ToArray()
        );
    }

    // The merged records, or null when the merge asks the operator to reconcile them. isFile: whether the file that a
    // record with no hash means is the one with the added hash (RunMergedFileHashes has the real files).
    private static string MergeOf(PortableStorage storage, Dictionary<string, object>[] sides, bool isFile = true)
    {
        Func<string[]> documents = () =>
            sides
                .Select(side => Json.Serialize(((Dictionary<string, object>)((object[])side["users"])[0])["artifacts"]))
                .ToArray();
        string[] before = documents();
        string merged = null,
            refusal = RefusalMessage(() =>
                merged = MergeText(
                    (Dictionary<string, object>)
                        InvokePrivate(
                            storage,
                            "MergeLocalWorkspaceDatabase",
                            sides[0],
                            sides[1],
                            sides[2],
                            new Func<string, string, bool, bool>((path, sha256, local) => isFile)
                        )
                )
            );
        Assert(
            refusal == null || refusal.Contains("changed the same 1 record(s): user user-1"),
            "A merge is refused only for the changed record: " + refusal
        );
        Assert(
            before.SequenceEqual(documents()),
            "The merge changes no Document of the records it reads; the shared ones are the next starting point."
        );
        return merged;
    }

    internal static void RunMergedRecordHashes(string parent)
    {
        RunMergedEdits(parent);
        RunMergedMoves(parent);
    }

    // Each edit against each other one, both ways: the merged records have both, or the merge is refused. Without an
    // added hash the merge is what it always was: one side changed nothing, or both made the same change.
    private static void RunMergedEdits(string parent)
    {
        string[] adding = { "hash", "other-value", "hash-email", "hash-rename", "replaced-hash" };
        var merges = new HashSet<string>(StringComparer.Ordinal);
        var otherFile = new HashSet<string>(StringComparer.Ordinal);
        var wrong = new List<string>();
        using (var storage = new PortableStorage("DOMAIN\\merge", Path.Combine(parent, "merge", "mappings.json")))
            foreach (string records in new[] { "one", "two", "hashed" })
            {
                // Only a Document that has a hash can lose it.
                string[] edits = MergeEdits.Keys.Where(edit => edit != "hash-gone" || records == "hashed").ToArray();
                Dictionary<string, string> alone = edits.ToDictionary(
                    edit => edit,
                    edit => MergeText(MergeRecords(records, edit).Database)
                );
                foreach (string local in edits)
                foreach (string shared in edits)
                {
                    string pair = records + ": " + local + " | " + shared,
                        merged = MergeOf(
                            storage,
                            new[]
                            {
                                MergeRecords(records).Database,
                                MergeRecords(records, local).Database,
                                MergeRecords(records, shared).Database,
                            }
                        );
                    bool plain =
                        alone[local] == alone["none"]
                        || alone[shared] == alone["none"]
                        || alone[local] == alone[shared];
                    if (merged == null)
                    {
                        if (plain)
                            wrong.Add(pair + " was refused");
                        continue;
                    }
                    merges.Add(pair);
                    // Only one side's record gives the hash, and the other one can mean another file.
                    if (
                        !plain
                        && MergeOf(
                            storage,
                            new[]
                            {
                                MergeRecords(records).Database,
                                MergeRecords(records, local).Database,
                                MergeRecords(records, shared).Database,
                            },
                            false
                        ) != null
                    )
                        otherFile.Add(pair);
                    string both = MergeText(MergeRecords(records, local, shared).Database);
                    if (
                        local == shared
                            ? merged != alone[local]
                            : merged != both || both != MergeText(MergeRecords(records, shared, local).Database)
                    )
                        wrong.Add(pair + " lost an edit");
                    if (
                        !plain
                        && (
                            records == "hashed"
                            || !new[] { local, shared }.Any(edit =>
                                adding.Contains(edit) || (records == "two" && edit == "second-hash")
                            )
                        )
                    )
                        wrong.Add(pair + " merged two changes, and neither is an added hash");
                }
            }
        // The merged records keep the hash and the other edit, both ways.
        Action<string, string, bool, string> expect = (records, list, merged, adds) =>
        {
            foreach (string edit in list.Split(' '))
            foreach (string pair in new[] { adds + " | " + edit, edit + " | " + adds })
                if (merges.Contains(records + ": " + pair) != merged)
                    wrong.Add(records + ": " + pair + (merged ? " was refused" : " was merged"));
        };
        expect(
            "one",
            "none email field-order document-field-order review-flag add-document drop-other other-hash-changed rename "
                + "organize archive hash hash-email hash-rename",
            true,
            "hash"
        );
        expect("one", "other-value drop-main stored-again replaced replaced-hash", false, "hash");
        // Both made the same move, and one of them added the hash with it.
        expect("one", "rename", true, "hash-rename");
        expect("one", "organize hash-email", false, "hash-rename");
        // With two of the type and one of them at another path, nothing tells which it was.
        expect("two", "email review-flag add-document add-same-type second-hash hash-email", true, "hash");
        expect("two", "rename organize archive other-value stored-again", false, "hash");
        expect("hashed", "email rename hash-gone other-value", false, "hash");
        // For another file, only a record with the path that the system folder's records give the hash with gets it.
        foreach (string edit in "email review-flag rename organize archive".Split(' '))
        {
            if (otherFile.Contains("one: hash | " + edit))
                wrong.Add("one: hash | " + edit + " gave the hash to another file");
            if (otherFile.Contains("one: " + edit + " | hash") != (edit == "email" || edit == "review-flag"))
                wrong.Add("one: " + edit + " | hash is wrong for another file");
        }
        if (otherFile.Contains("one: hash-rename | rename") || !otherFile.Contains("one: rename | hash-rename"))
            wrong.Add("one: the same rename on both sides is wrong for another file");
        Assert(wrong.Count == 0, wrong.Count + " merges are wrong: " + String.Join("; ", wrong.Take(60)));
    }

    // Another operator has unsaved edits and waiting moves of Documents with no hash, and this computer, which has their
    // receipts, commits and so adds the hashes. The other operator's Commit is then refused, and a background Commit ends,
    // because the records changed; opening the system merges the records, and the next Commit is made.
    private static void RunMergedMoves(string parent)
    {
        string[] tags = { "Edit", "rename", "organize", "archive" };
        MoveFixture fixture = NewMoveFixture(parent, "merge-moves");
        PortableStorage own = fixture.Storage;
        string id = fixture.SystemId,
            session = id + "-session";
        using (own)
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id + "-other", "mappings.json")))
        {
            Func<PortableStorage, string, Dictionary<string, object>> open = (storage, name) =>
            {
                Assert(storage.MapForFullSession(id, fixture.Shared, name), name + " takes Full Access.");
                return (Dictionary<string, object>)Decode(storage.VerifyLatest(id, "system-1"))["manifest"];
            };
            Func<PortableStorage, Dictionary<string, object>, Dictionary<string, object>> commit = (storage, records) =>
            {
                Dictionary<string, object> answer = Decode(storage.PublishWorkspace(id, SweepRequest(records)));
                Assert(Strings(answer["completionErrors"]).Length == 0, "The Commit has no warning.");
                return (Dictionary<string, object>)answer["manifest"];
            };
            Dictionary<string, object> page = Decode(Database("moves@example.test"));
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
            Dictionary<string, string> hashes = SweepArtifacts(commit(own, page))
                .ToDictionary(item => item.Key, item => (string)item.Value["sha256"]);
            own.ReleaseLease(id, session);

            // As an older release left them: no record gives a hash.
            page = open(other, "other-session");
            foreach (KeyValuePair<string, Dictionary<string, object>> item in SweepArtifacts(page))
                item.Value.Remove("sha256");
            page = commit(other, page);
            Assert(
                SweepArtifacts(page).All(item => !item.Value.ContainsKey("sha256")),
                "A computer with no receipt adds no hash."
            );
            var names = new Dictionary<string, string>();
            fixture.Storage = other;
            foreach (string tag in tags)
            {
                names[tag] = tag == "Edit" ? DocumentPath(tag) : SweepTarget(fixture, tag, DocumentPath(tag));
                SweepUser(page, tag)["middle"] = "Edited";
                if (tag == "Edit")
                    continue;
                Queue(fixture, DocumentPath(tag), names[tag], tag, hashes[tag]);
                PointArtifact(SweepArtifact(page, tag), names[tag]);
            }
            fixture.Storage = own;
            byte[] waiting = SweepRequest(page);
            other.SaveSystemState(id, waiting);
            other.ReleaseLease(id, "other-session");

            Dictionary<string, object> committed = open(own, session);
            SweepUser(committed, "Note")["middle"] = "Noted";
            committed = commit(own, committed);
            Assert(
                tags.All(tag => (string)SweepArtifact(committed, tag)["sha256"] == hashes[tag]),
                "The Commit of the computer with the receipts adds the hashes."
            );
            own.ReleaseLease(id, session);

            Assert(other.MapForFullSession(id, fixture.Shared, "other-session"), "The other operator takes over.");
            Assert(
                RefusalMessage(() => other.PublishWorkspace(id, waiting))
                    .Contains("records file in the system folder changed"),
                "The Commit is refused because the records changed."
            );
            Assert(
                other.HandOffLeaseToCommitJob(id, "other-session", other.CreateCommitJob(id, waiting))
                    && other.RunCommitJobOnce(id, CommitJobOptions(CommitJobClock)).Outcome
                        == PortableStorage.CommitJobRunOutcome.NeedsReconciliation,
                "A background Commit ends because the records changed."
            );
            page = open(other, "other-session");
            Action<Dictionary<string, object>, string> check = (records, when) =>
                Assert(
                    (string)SweepUser(records, "Note")["middle"] == "Noted"
                        && tags.All(tag =>
                            (string)SweepUser(records, tag)["middle"] == "Edited"
                            && (string)SweepArtifact(records, tag)["path"] == names[tag]
                            && (string)SweepArtifact(records, tag)["sha256"] == hashes[tag]
                        ),
                    "The records have both operators' changes and the hashes (" + when + "): " + Json.Serialize(records)
                );
            check(page, "opened");
            Assert(
                LedgerCount(MoveLedgerMap(other, id)) == 3
                    && tags.All(tag => File.Exists(SharePath(fixture, DocumentPath(tag)))),
                "The moves still wait, and the system folder is untouched."
            );
            SweepUser(page, "Edit")["first"] = "Again";
            check(commit(other, page), "committed");
            fixture.Storage = other;
            Assert(
                tags.All(tag =>
                    Sha256(File.ReadAllBytes(SharePath(fixture, names[tag]))) == hashes[tag]
                    && (tag == "Edit" || !File.Exists(SharePath(fixture, DocumentPath(tag))))
                )
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(other, id)) == 0,
                "Each file is at its recorded name with the recorded hash, and nothing is left for review."
            );
            fixture.Storage = own;
        }
    }
}
