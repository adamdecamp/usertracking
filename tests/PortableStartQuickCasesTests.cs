using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// When a fast start is asked for and the complete check is made instead (QuickOpen in PortableStartQuick.cs), and what
// is then refused. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunQuickStartCases(string parent)
    {
        RunQuickStartConditions(parent);
        RunQuickStartThreeUnfinished(parent);
        RunQuickStartRememberedFailure(parent);
        RunQuickStartAfterOtherComputer(parent);
        RunQuickStartWaitingMove(parent);
        RunQuickStartSaarCopy(parent);
        RunQuickStartRefusals(parent);
    }

    private static string LocalFile(MoveFixture fixture, string pathOf)
    {
        return (string)InvokePrivate(null, pathOf, fixture.Storage.LocalWorkspacePath(fixture.SystemId));
    }

    private static string SavedRecordsFile(MoveFixture fixture)
    {
        return Path.Combine(
            (string)InvokePrivate(fixture.Storage, "LocalPerformanceCacheDirectory", fixture.Shared, "Manifest"),
            "verified-manifest.cache"
        );
    }

    // Changes one value of the state of the local copy, as another release or an interrupted save could have left it.
    private static void ChangeLocalState(MoveFixture fixture, string field, object value)
    {
        string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId);
        object state = InvokePrivate(fixture.Storage, "ReadLocalWorkspaceState", workspace);
        state.GetType().GetField(field).SetValue(state, value);
        InvokePrivate(fixture.Storage, "WriteLocalWorkspaceState", workspace, state);
    }

    // Each condition for a fast start, broken on its own. Before each one the same system starts fast, so the change is
    // what makes the difference. The complete check then passes every stage and leaves nothing to run.
    private static void RunQuickStartConditions(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-each");
        try
        {
            string audit = AuditDirectory(fixture);
            var conditions = new Dictionary<string, Action>
            {
                { "the records have no checksum file", () => File.Delete(GateCatalog(fixture.Shared) + ".sha256") },
                {
                    "the record of the start-up checks cannot be decoded",
                    () =>
                    {
                        string record = StartChecksRecordFile(fixture.Storage, fixture.Shared);
                        Directory.CreateDirectory(Path.GetDirectoryName(record));
                        File.WriteAllText(record, "damaged");
                        RestartForQuick(fixture, parent);
                    }
                },
                { "a file move waits", () => ChangeLocalState(fixture, "PendingMoveCount", 1) },
                { "the review of a file move waits", () => ChangeLocalState(fixture, "MoveReviewCount", 1) },
                {
                    "the last complete audit check is 30 days old",
                    () => AgeAuditCheckpoint(fixture.Storage, audit, 30.01)
                },
                {
                    "this computer remembers no audit check",
                    () => File.Delete(AuditCheckpointPath(fixture.Storage, audit))
                },
                { "this computer has no complete read", () => File.Delete(SavedRecordsFile(fixture)) },
                {
                    "the state of the local copy is missing",
                    () => File.Delete(LocalFile(fixture, "LocalWorkspaceStatePath"))
                },
                { "the state names no records", () => ChangeLocalState(fixture, "DatabaseStateHash", "") },
                {
                    "the state names other records",
                    () => ChangeLocalState(fixture, "DatabaseStateHash", new string('a', 64))
                },
                {
                    "the local copy is based on another catalog",
                    () => ChangeLocalState(fixture, "BaseSharedSha256", new string('a', 64))
                },
                { "the base is missing", () => File.Delete(LocalFile(fixture, "LocalWorkspaceBasePath")) },
                { "the base is damaged", () => File.AppendAllText(LocalFile(fixture, "LocalWorkspaceBasePath"), "x") },
                {
                    "the working records are missing",
                    () => File.Delete(LocalFile(fixture, "LocalWorkspaceManifestPath"))
                },
                {
                    "the working records are damaged",
                    () => File.AppendAllText(LocalFile(fixture, "LocalWorkspaceManifestPath"), "x")
                },
                {
                    "Commit is stopped for the file move names",
                    () =>
                        File.WriteAllText(
                            Path.Combine(
                                fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                                "System",
                                "workspace-move-names.stopped"
                            ),
                            "synthetic stop"
                        )
                },
                {
                    "Full Access is not held",
                    () => fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session")
                },
            };
            foreach (KeyValuePair<string, Action> condition in conditions)
            {
                Assert(Deferred(QuickStart(fixture)), "Before the change the start is a fast one: " + condition.Key);
                CheckAndRestart(fixture, parent);
                condition.Value();
                Dictionary<string, object> answer = QuickStart(fixture);
                Assert(
                    !Deferred(answer)
                        && !(bool)answer["workspaceResumed"]
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == QuickSummary("passed", "passed", "passed", 0)
                        && StartChecksField(fixture, "Active") == null,
                    "The complete check is made when "
                        + condition.Key
                        + ". "
                        + fixture.Storage.StartChecksSummary(fixture.SystemId)
                );
                // A count the test wrote stays until it is written again, as a real one does.
                ChangeLocalState(fixture, "PendingMoveCount", 0);
                ChangeLocalState(fixture, "MoveReviewCount", 0);
                CheckAndRestart(fixture, parent);
            }
            // The limits themselves: a complete audit check just under 30 days old, and counts of file moves that are not
            // known while no file move is in the list.
            AgeAuditCheckpoint(fixture.Storage, audit, 29.9);
            ChangeLocalState(fixture, "PendingMoveCount", -1);
            ChangeLocalState(fixture, "MoveReviewCount", -1);
            Assert(
                Deferred(QuickStart(fixture)),
                "Under 30 days and with no file move in the list the start is a fast one."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Three starts whose checks did not finish: the fourth start makes the complete check, and the one after it is
    // a fast one again.
    private static void RunQuickStartThreeUnfinished(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-three");
        try
        {
            for (int start = 1; start <= 3; start++)
            {
                Assert(
                    Deferred(QuickStart(fixture))
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == QuickSummary("pending", "pending", "pending", start),
                    "Start " + start + " is a fast one and is counted as unfinished."
                );
                RestartForQuick(fixture, parent);
            }
            Assert(
                !Deferred(QuickStart(fixture))
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == QuickSummary("passed", "passed", "passed", 0),
                "After three unfinished starts the complete check is made and nothing is counted any more."
            );
            RestartForQuick(fixture, parent);
            Assert(Deferred(QuickStart(fixture)), "The start after it is a fast one again.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A problem the background run found is remembered: the next start makes the complete check, which says what is
    // wrong as long as it is, and forgets the problem once it passes.
    private static void RunQuickStartRememberedFailure(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-failure");
        try
        {
            string section = GateSections(fixture.Shared).Single();
            byte[] good = File.ReadAllBytes(section);
            File.WriteAllBytes(section, good.Select(value => value == (byte)'e' ? (byte)'E' : value).ToArray());
            Assert(Deferred(QuickStart(fixture)), "A fast start does not read the damaged section.");
            BeginChecks(fixture);
            WaitForChecks(fixture);
            Assert(ChecksState(fixture) == "failed", "The background run finds the damaged section.");
            Assert(
                RefusalMessage(() => QuickStart(fixture))
                    == "InvalidDataException: A records section failed its SHA-256 integrity check.",
                "In the same launcher run the next start makes the complete check, which fails."
            );
            RestartForQuick(fixture, parent);
            Assert(
                RefusalMessage(() => QuickStart(fixture))
                    == "InvalidDataException: A records section failed its SHA-256 integrity check."
                    && fixture.Storage.StartChecksSummary(fixture.SystemId).Contains(";failure=records;"),
                "In the next launcher run it does too, and the problem stays remembered."
            );
            File.WriteAllBytes(section, good);
            Assert(
                !Deferred(QuickStart(fixture))
                    && fixture.Storage.StartChecksSummary(fixture.SystemId)
                        == QuickSummary("passed", "passed", "passed", 0),
                "A complete check that passes forgets the problem."
            );
            RestartForQuick(fixture, parent);
            Assert(Deferred(QuickStart(fixture)), "The start after it is a fast one again.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // Another computer committed: the records are read in full and the local copy takes them over.
    private static void RunQuickStartAfterOtherComputer(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-other");
        try
        {
            fixture.Storage.Dispose();
            using (
                var other = new PortableStorage(
                    "DOMAIN\\operator-two",
                    Path.Combine(parent, "sq-other-computer", "mappings.json")
                )
            )
            {
                Assert(
                    other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-computer-session"),
                    "The other computer takes Full Access."
                );
                other.VerifyLatest(fixture.SystemId, "system-1", "startup");
                fixture.Revision = 77;
                other.PublishWorkspace(fixture.SystemId, MoveRequest(fixture));
            }
            RestartForQuick(fixture, parent);
            Dictionary<string, object> answer = QuickStart(fixture);
            Assert(
                !Deferred(answer) && Json.Serialize(answer["manifest"]).Contains("\"R77\""),
                "After another computer's Commit the complete check is made and its records are answered."
            );
            RestartForQuick(fixture, parent);
            answer = QuickStart(fixture);
            Assert(
                Deferred(answer) && Json.Serialize(answer["manifest"]).Contains("\"R77\""),
                "The start after it is a fast one, with those records."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A real file move waits in the local copy, and the state does not say so: it is found in the list of files.
    private static void RunQuickStartWaitingMove(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-move");
        try
        {
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup");
            Dictionary<string, object> document = CommitDocument(fixture, "Moved");
            Assert(
                (bool)
                    Decode(
                        fixture.Storage.ArchiveEvidence(
                            fixture.SystemId,
                            (string)document["path"],
                            "",
                            false,
                            (string)document["sha256"]
                        )
                    )["queued"],
                "The archive of the Document waits for Commit."
            );
            RestartForQuick(fixture, parent);
            ChangeLocalState(fixture, "PendingMoveCount", -1);
            ChangeLocalState(fixture, "MoveReviewCount", -1);
            Assert(!Deferred(QuickStart(fixture)), "The complete check is made while a file move waits.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A local SAAR copy that is not the one the records name: the complete check is made and sets it aside.
    private static void RunQuickStartSaarCopy(string parent)
    {
        string root = Path.Combine(parent, "sq-saar");
        MoveFixture fixture = NewMoveFixture(root, "system-1");
        try
        {
            fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
            byte[] form = PdfBytes();
            fixture.Storage.StoreSaarCopy(fixture.SystemId, "req-quick", Sha256(form), form, "0");
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("saar-quick@example.test"));
            ((Dictionary<string, object>)((object[])database["systems"])[0])["saarRequests"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "id", "req-quick" },
                    { "created", "2026-12-01T15:00:00.000Z" },
                    { "createdBy", "Synthetic Operator" },
                    {
                        "person",
                        new Dictionary<string, object>
                        {
                            { "last", "Example" },
                            { "first", "Pat" },
                            { "middle", "" },
                            { "organization", "GOV" },
                            { "email", "pat.example@example.test" },
                            { "designation", "CIV" },
                        }
                    },
                    { "accountType", "General" },
                    { "privilegedTypes", new object[0] },
                    { "justification", "Synthetic access." },
                    { "stage", "supervisor" },
                    { "stageSince", "2026-12-01T15:00:00.000Z" },
                    {
                        "copies",
                        new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "filename", "01.pdf" },
                                { "sha256", Sha256(form) },
                                { "received", "2026-12-01T16:00:00.000Z" },
                                { "receivedBy", "Synthetic Operator" },
                                { "signedStages", new object[0] },
                            },
                        }
                    },
                    { "drafts", new object[0] },
                    { "status", "open" },
                },
            };
            fixture.Storage.PublishWorkspace(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "saar" } })
                )
            );
            CheckAndRestart(fixture, root);
            Assert(Deferred(QuickStart(fixture)), "With the SAAR copy the records name the start is a fast one.");
            CheckAndRestart(fixture, root);
            string copy = Path.Combine(
                fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                "System",
                PortableStorage.SaarInProgressDirectoryName,
                "req-quick",
                "01.pdf"
            );
            File.WriteAllText(copy + ".sha256", new string('b', 64) + "  01.pdf\n");
            Assert(
                !Deferred(QuickStart(fixture)) && !File.Exists(copy),
                "With another SAAR copy the complete check is made, and the copy is set aside."
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // What the complete check refuses is refused in its words, and no background run is started: a catalog that fails its
    // checksum, a catalog of a later format, records that need a newer release, an audit entry that does not continue
    // the chain and a missing records file. The local copy says each time that it is based on this very catalog, so
    // the header of the catalog is what tells.
    private static void RunQuickStartRefusals(string parent)
    {
        MoveFixture fixture = NewQuickFixture(parent, "sq-refused");
        try
        {
            string catalog = GateCatalog(fixture.Shared),
                checksum = catalog + ".sha256",
                good = File.ReadAllText(catalog),
                goodChecksum = File.ReadAllText(checksum),
                newest = AuditHistoryFiles(AuditDirectory(fixture)).Last();
            byte[] entries = File.ReadAllBytes(newest);
            // Damage asks for the complete check at the next start too; a missing file does not.
            Func<string, bool, bool> refused = (expected, damage) =>
            {
                string quick = RefusalMessage(() => QuickStart(fixture)),
                    complete = RefusalMessage(() =>
                        fixture.Storage.VerifyLatest(fixture.SystemId, "system-1", "startup")
                    );
                Assert(
                    quick != null
                        && quick == complete
                        && quick.Contains(expected)
                        && StartChecksField(fixture, "Active") == null
                        && fixture.Storage.StartChecksSummary(fixture.SystemId)
                            == QuickSummary("pending", "pending", "pending", 0)
                                .Replace("needed=false", damage ? "needed=true" : "needed=false"),
                    "The start is refused as the complete check refuses it. " + quick + " / " + complete
                );
                return true;
            };
            File.WriteAllText(catalog, good.Replace("\"userCount\"", "\"userCOunt\""), new UTF8Encoding(false));
            refused("The records file failed its SHA-256 integrity check.", true);
            File.WriteAllText(catalog, good, new UTF8Encoding(false));
            CheckAndRestart(fixture, parent);
            Action<string, string> replaceHeader = (from, to) =>
            {
                Assert(good.Contains(from), "The catalog holds " + from);
                File.WriteAllText(catalog, good.Replace(from, to), new UTF8Encoding(false));
                string sha256 = Sha256(File.ReadAllBytes(catalog)),
                    workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                    records = fixture.Storage.ReadWorkingManifest(fixture.SystemId);
                File.WriteAllText(checksum, sha256 + "  " + Path.GetFileName(catalog) + "\n");
                InvokePrivate(fixture.Storage, "SaveLocalManifestCache", fixture.Shared, records, sha256, "");
                InvokePrivate(
                    fixture.Storage,
                    "WriteLocalWorkspaceBaseDatabase",
                    workspace,
                    Json.DeserializeObject(records),
                    sha256
                );
                InvokePrivate(
                    fixture.Storage,
                    "WriteLocalWorkspaceDatabase",
                    workspace,
                    Json.DeserializeObject(records),
                    sha256,
                    false
                );
            };
            // Proves that the local copy written this way would start fast for a catalog this release can open.
            replaceHeader("{", " {");
            Assert(Deferred(QuickStart(fixture)), "The rewritten catalog and local copy start fast.");
            File.WriteAllText(catalog, good, new UTF8Encoding(false));
            File.WriteAllText(checksum, goodChecksum);
            CheckAndRestart(fixture, parent);
            int version = Convert.ToInt32(Decode(good)["version"], CultureInfo.InvariantCulture);
            replaceHeader("\"version\":" + version, "\"version\":99");
            refused("The records catalog uses an unsupported version.", true);
            string minimum = (string)Decode(good)["minimumApplicationVersion"];
            replaceHeader(
                "\"minimumApplicationVersion\":\"" + minimum + "\"",
                "\"minimumApplicationVersion\":\"99.0.0\""
            );
            refused("99.0.0", true);
            File.WriteAllText(catalog, good, new UTF8Encoding(false));
            File.WriteAllText(checksum, goodChecksum);
            CheckAndRestart(fixture, parent);

            File.AppendAllText(newest, "{\"version\":1}\n");
            refused(Path.GetFileName(newest), true);
            File.WriteAllBytes(newest, entries);
            CheckAndRestart(fixture, parent);

            File.Move(catalog, catalog + ".away");
            refused("The current records file is missing.", false);
            File.Move(catalog + ".away", catalog);
            Assert(Deferred(QuickStart(fixture)), "With everything back the start is a fast one.");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }
}
