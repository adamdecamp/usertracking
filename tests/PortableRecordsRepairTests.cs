using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Restore Backup and Restore Earlier Records on damaged records (PortableRecordsRepair.cs). All records are synthetic.
internal static partial class PortableStorageTests
{
    private const string RepairFirst = "ordered1@example.mil";
    private const string RepairSecond = "ordered1-updated@example.mil";

    private static void RunRecordsRepairCases(string parent)
    {
        foreach (string damage in new[] { "section", "missing-section", "records", "checksum", "old-journal" })
            RunRepairFromBackup(parent, damage);
        RunRepairRefusesNewerRelease(parent);
        RunRepairEarlierRecords(parent);
        RunRepairKeepsLocalChanges(parent);
        RunRepairWithoutLocalCopy(parent);
        RunRepairShareError(parent);
        RunRepairThenCommit(parent);
        RunRepairHeadsBehind(parent);
        RunRepairInterrupted(parent);
        RunRepairJournals(parent);
        RunRepairKeepsIntactEarlier(parent);
        RunSaveRefusesDamagedSection(parent);
        RunRepairTriedAgain(parent);
        RunRepairOldChecksum(parent);
        RunRepairBackupFails(parent);
        RunRepairStoppedKeepsIntact(parent);
        RunRepairLocalState(parent);
        RunRepairAfterStoppedMove(parent);
    }

    // A system folder saved twice, with a backup of each. The second save changed one organization only.
    private static PortableStorage RepairStorage(string parent, string id, out string shared)
    {
        shared = Path.Combine(parent, id + "-share");
        Directory.CreateDirectory(shared);
        var storage = new PortableStorage("DOMAIN\\" + id, Path.Combine(parent, id, "mappings.json"));
        storage.Map(id, shared);
        storage.AppendAudit(id, "FULL ACCESS SESSION START: synthetic session");
        storage.SaveManifest(id, MultiOrganizationDatabase());
        storage.FinalizeMappedBackups();
        storage.SaveManifest(id, MultiOrganizationDatabase(RepairSecond));
        storage.FinalizeMappedBackups();
        return storage;
    }

    // The backups, newest first.
    private static string[] RepairBackups(PortableStorage storage, string id)
    {
        return ((object[])Json.DeserializeObject(storage.ListBackups(id, "system-1")))
            .Cast<Dictionary<string, object>>()
            .Where(item => (bool)item["valid"])
            .Select(item => (string)item["filename"])
            .ToArray();
    }

    private static string RepairFiles(string shared)
    {
        return String.Join(
            "\n",
            new[] { GateCatalog(shared), GateCatalog(shared) + ".sha256" }
                .Concat(GateSections(shared))
                .Where(File.Exists)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => path + " " + Sha256(File.ReadAllBytes(path)))
        );
    }

    private static string RepairError(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (InvalidDataException error)
        {
            return error.Message;
        }
    }

    // A section the two saves share (organization GOV) or the one that changed (LM).
    private static string RepairSection(string shared, string organization)
    {
        var catalog = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(GateCatalog(shared)));
        string file = ((object[])catalog["userShards"])
            .Cast<Dictionary<string, object>>()
            .Where(section => (string)section["organization"] == organization)
            .Select(section => (string)section["file"])
            .Single();
        return Path.Combine(shared, "System", file.Replace('/', '\\'));
    }

    private static void RunRepairFromBackup(string parent, string damage)
    {
        string id = "repair-" + damage,
            shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string catalog = GateCatalog(shared),
                newest = RepairBackups(storage, id)[0],
                journal = Path.Combine(shared, "System", "Storage Transactions", "transaction-" + id + ".json");
            if (damage == "section")
                File.WriteAllText(RepairSection(shared, "GOV"), "damaged");
            else if (damage == "missing-section")
                File.Delete(RepairSection(shared, "GOV"));
            else if (damage == "checksum")
                File.WriteAllText(catalog + ".sha256", "damaged");
            else
                File.WriteAllText(catalog, "damaged");
            byte[] damaged = File.ReadAllBytes(catalog);
            if (damage == "old-journal")
                File.WriteAllText(
                    journal,
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "version", 1 },
                            { "operation", "manifest-write" },
                            { "source", "System/information-system-user-tracker.json" },
                            { "destination", "System/information-system-user-tracker.json" },
                            { "sourceHash", new string('a', 64) },
                            { "destinationHash", new string('b', 64) },
                        }
                    )
                );
            Assert(
                RepairError(() => storage.VerifyLatest(id, "system-1")) != null
                    && (
                        damage != "old-journal"
                        || RepairError(() => storage.SaveManifest(id, MultiOrganizationDatabase())) != null
                    ),
                damage + ": the complete check finds the damage."
            );
            string restored = storage.Restore(id, "system-1", newest);
            string verified = storage.VerifyLatest(id, "system-1");
            Assert(
                restored.Contains(RepairSecond)
                    && verified.Contains(RepairSecond)
                    && !File.Exists(journal)
                    && storage.StartChecksSummary(id).Contains("failure=none"),
                damage + ": the backup is restored and the complete check passes."
            );
            string kept = Path.Combine(
                shared,
                "System",
                "Database Catalogs",
                "damaged-" + Sha256(damaged).Substring(0, 32) + ".json"
            );
            Assert(
                File.Exists(kept) && File.ReadAllBytes(kept).SequenceEqual(damaged),
                damage + ": the records file as it was is kept."
            );
            storage.SaveManifest(id, MultiOrganizationDatabase());
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairFirst),
                damage + ": later saves work after the repair."
            );
        }
    }

    private static void RunRepairRefusesNewerRelease(string parent)
    {
        const string id = "repair-newer";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string catalog = GateCatalog(shared),
                text = File.ReadAllText(catalog),
                newest = RepairBackups(storage, id)[0];
            string minimum = (string)
                ((Dictionary<string, object>)Json.DeserializeObject(text))["minimumApplicationVersion"];
            foreach (
                string newer in new[]
                {
                    text.Replace(
                        "\"minimumApplicationVersion\":\"" + minimum,
                        "\"minimumApplicationVersion\":\"99.0.0"
                    ),
                    text.Replace("\"minimumApplicationVersion\":\"" + minimum, "\"minimumApplicationVersion\":\"99.0.0")
                        .TrimEnd('}'),
                    text.Replace("\"version\":7,", "\"version\":8,"),
                }
            )
            {
                Assert(newer != text, "The test changed the records file.");
                File.WriteAllText(catalog, newer, new UTF8Encoding(false));
                string before = RepairFiles(shared),
                    message = RepairError(() => storage.Restore(id, "system-1", newest));
                Assert(
                    message != null && message.Contains("newer R.A.P.T.O.R. release") && RepairFiles(shared) == before,
                    "Records of a newer release are never replaced. " + message
                );
            }
        }
    }

    private static void RunRepairEarlierRecords(string parent)
    {
        const string id = "repair-earlier";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string changed = RepairSection(shared, "LM");
            storage.RestorePreviousCatalog(id);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairFirst) && File.Exists(changed),
                "The earlier records are restored with the section the later save had replaced."
            );
            File.WriteAllText(changed, "damaged");
            string before = RepairFiles(shared),
                message = RepairError(() => storage.RestorePreviousCatalog(id));
            Assert(
                message != null
                    && message.Contains("Restore a verified backup instead")
                    && RepairFiles(shared) == before,
                "Earlier records with a damaged section change nothing and point to a backup. " + message
            );
        }
        using (PortableStorage storage = RepairStorage(parent, id + "-after", out shared))
        {
            storage.Restore(id + "-after", "system-1", RepairBackups(storage, id + "-after").Last());
            storage.RestorePreviousCatalog(id + "-after");
            Assert(
                storage.VerifyLatest(id + "-after", "system-1").Contains(RepairSecond),
                "After a backup is restored the earlier records are the ones it replaced."
            );
        }
        using (PortableStorage storage = RepairStorage(parent, id + "-stop", out shared))
        {
            PortableStorage.FailAfterStageForTests = "manifest-write-before-checksum";
            try
            {
                storage.RestorePreviousCatalog(id + "-stop");
                Assert(false, "The restore is interrupted.");
            }
            catch (IOException) { }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            storage.Map(id + "-stop", shared);
            Assert(
                storage.VerifyLatest(id + "-stop", "system-1").Contains(RepairFirst),
                "An interrupted restore of the earlier records is finished at the next start."
            );
        }
    }

    // One user changed on this computer and not committed.
    private static void RepairLocalChange(PortableStorage storage, string id, string from, string to)
    {
        storage.SaveSystemState(
            id,
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", Json.DeserializeObject(storage.ReadWorkingManifest(id).Replace(from, to)) },
                        { "csv", "header" },
                    }
                )
            )
        );
    }

    private static void RunRepairKeepsLocalChanges(string parent)
    {
        const string id = "repair-local",
            local = "local-change@example.mil";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            storage.VerifyLatest(id, "system-1");
            string[] backups = RepairBackups(storage, id);
            RepairLocalChange(storage, id, RepairSecond, local);
            File.WriteAllText(RepairSection(shared, "GOV"), "damaged");
            string before = RepairFiles(shared),
                message = RepairError(() => storage.Restore(id, "system-1", backups.Last(), true));
            Assert(
                message != null && message.StartsWith(RepairCannotCombine) && RepairFiles(shared) == before,
                "A backup that cannot be combined with the uncommitted changes restores nothing. " + message
            );
            storage.Restore(id, "system-1", backups[0], true);
            string verified = storage.VerifyLatest(id, "system-1");
            Assert(
                verified.Contains(local)
                    && !verified.Contains(RepairSecond)
                    && verified.Contains("\"workspaceRebased\":true")
                    && storage.ReadWorkingManifest(id).Contains(local),
                "The uncommitted change is kept through the repair."
            );
            // The local copy itself is damaged: the message says so, and a restore without it works.
            File.WriteAllText(
                (string)InvokePrivate(
                    storage,
                    "LocalWorkspaceManifestPath",
                    (string)InvokePrivate(storage, "LocalWorkspaceRoot", id)
                ) + ".sha256",
                new string('0', 64)
            );
            File.WriteAllText(RepairSection(shared, "GOV"), "damaged");
            message = RepairError(() => storage.Restore(id, "system-1", backups[0], true));
            Assert(
                message != null && message.StartsWith(RepairCannotCombine) && message.Contains("local copy failed"),
                "A damaged local copy is named as the reason. " + message
            );
            storage.Restore(id, "system-1", backups[0]);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairSecond)
                    && RepairArchives(parent, id).Any(path => path.Contains("before-restore-")),
                "The operator can restore without the local changes, which are kept."
            );
        }
    }

    private const string RepairCannotCombine =
        "This backup cannot be combined with the changes on this computer that were not committed. Nothing was restored. ";

    private static string[] RepairArchives(string parent, string id)
    {
        return Directory
            .GetFiles(Path.Combine(parent, id), "*", SearchOption.AllDirectories)
            .Where(path => path.Contains("Recovery Archives"))
            .ToArray();
    }

    private static void RepairCommit(PortableStorage storage, string id)
    {
        storage.PublishWorkspace(
            id,
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", Json.DeserializeObject(storage.ReadWorkingManifest(id)) },
                        { "csv", "header" },
                    }
                )
            )
        );
    }

    // After each repair in a Full Access session the operator edits the very record the repair changed and commits.
    private static void RunRepairThenCommit(string parent)
    {
        foreach (string repair in new[] { "earlier", "backup", "damaged" })
        {
            string id = "repair-commit-" + repair,
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                storage.VerifyLatest(id, "system-1");
                RepairLocalChange(storage, id, RepairSecond, "uncommitted@example.mil");
                if (repair == "damaged")
                    File.WriteAllText(RepairSection(shared, "GOV"), "damaged");
                if (repair == "earlier")
                    storage.RestorePreviousCatalog(id);
                else
                    storage.Restore(id, "system-1", RepairBackups(storage, id).Last());
                Assert(
                    storage.ReadWorkingManifest(id).Contains(RepairFirst)
                        && RepairArchives(parent, id).Any(path => path.EndsWith(".zip")),
                    repair + ": the local copy holds the restored records and the uncommitted change is kept aside."
                );
                RepairLocalChange(storage, id, RepairFirst, "after-repair@example.mil");
                if (repair == "damaged")
                    storage.VerifyLatest(id, "system-1");
                RepairCommit(storage, id);
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains("after-repair@example.mil")
                        && storage.ReadManifest(id).Contains("after-repair@example.mil"),
                    repair + ": the next Commit works."
                );
            }
        }
    }

    // The heads one save behind the records in use: Restore Earlier Records goes back one save, not two, and the
    // replaced records stay available.
    private static void RunRepairHeadsBehind(string parent)
    {
        const string id = "repair-behind",
            third = "third@example.mil";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string heads = Path.Combine(shared, "System", "Database Catalogs", "catalog-heads.json");
            byte[] older = File.ReadAllBytes(heads),
                olderHash = File.ReadAllBytes(heads + ".sha256");
            string[] copies = Directory.GetFiles(Path.GetDirectoryName(heads), "catalog-*.json");
            Dictionary<string, byte[]> kept = copies.ToDictionary(path => path, File.ReadAllBytes),
                sections = GateSections(shared).ToDictionary(path => path, File.ReadAllBytes);
            storage.SaveManifest(id, MultiOrganizationDatabase(third));
            // As a release before this one left them after a restore.
            foreach (var file in kept.Concat(sections))
                File.WriteAllBytes(file.Key, file.Value);
            File.WriteAllBytes(heads, older);
            File.WriteAllBytes(heads + ".sha256", olderHash);
            var status = Decode(storage.ReadCatalogRecoveryStatus(id));
            Assert(
                (string)((Dictionary<string, object>)status["current"])["sha256"]
                    == Sha256(File.ReadAllBytes(GateCatalog(shared))),
                "The Recovery Center names the records in use as current."
            );
            storage.RestorePreviousCatalog(id);
            Assert(storage.VerifyLatest(id, "system-1").Contains(RepairSecond), "It goes back one save only.");
            storage.RestorePreviousCatalog(id);
            Assert(storage.VerifyLatest(id, "system-1").Contains(third), "The replaced records can be brought back.");

            PortableStorage.FailAfterStageForTests = "manifest-write";
            try
            {
                storage.SaveManifest(id, MultiOrganizationDatabase("fourth@example.mil"));
            }
            catch (IOException) { }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            storage.Map(id, shared);
            storage.RestorePreviousCatalog(id);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(third),
                "A save that stopped before the heads and was finished at start-up is followed by the save before it."
            );
        }
    }

    // A restore that stops before it writes must not make the damaged records pass as whole.
    private static void RunRepairInterrupted(string parent)
    {
        foreach (bool earlier in new[] { false, true })
        {
            string id = "repair-stopped-" + (earlier ? "earlier" : "backup"),
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    newest = RepairBackups(storage, id)[0],
                    text = File.ReadAllText(catalog);
                File.WriteAllText(
                    catalog,
                    text.Replace("\"updated\":\"20", "\"updated\":\"19"),
                    new UTF8Encoding(false)
                );
                Assert(File.ReadAllText(catalog) != text, "The test changed the records file.");
                PortableStorage.FailAfterStageForTests = "restore-before-write";
                try
                {
                    if (earlier)
                        storage.RestorePreviousCatalog(id);
                    else
                        storage.Restore(id, "system-1", newest);
                    Assert(false, "The restore is interrupted.");
                }
                catch (IOException) { }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                }
                storage.Map(id, shared);
                Assert(
                    RepairError(() => storage.VerifyLatest(id, "system-1")) != null
                        && RepairError(() => storage.SaveManifest(id, MultiOrganizationDatabase("x@example.mil")))
                            != null,
                    id + ": the damaged records are still refused."
                );
            }
        }
    }

    private static void RunRepairJournals(string parent)
    {
        const string id = "repair-journal",
            third = "third@example.mil";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string journals = Path.Combine(shared, "System", "Storage Transactions"),
                bad = Path.Combine(journals, "transaction-" + new string('a', 32) + ".json"),
                newest = RepairBackups(storage, id)[0];
            PortableStorage.FailAfterStageForTests = "manifest-write-before-checksum";
            try
            {
                storage.SaveManifest(id, MultiOrganizationDatabase(third));
            }
            catch (IOException) { }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            // The journal is held: the restore stops, because it may show that the records are whole.
            string journal = Directory.GetFiles(journals, "transaction-*.json").Single(),
                before = RepairFiles(shared);
            bool stopped = false;
            using (new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None))
                try
                {
                    storage.Restore(id, "system-1", newest);
                }
                catch (IOException)
                {
                    stopped = true;
                }
            Assert(stopped && RepairFiles(shared) == before, "A held journal stops the restore.");
            // Not held any more, and beside a damaged one: the save is finished, backed up and then replaced.
            File.WriteAllText(bad, "{ damaged");
            storage.Restore(id, "system-1", newest);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairSecond)
                    && !Directory.GetFiles(journals, "transaction-*.json").Any()
                    && Directory.GetFiles(journals, "unreadable-*.json").Length == 1,
                "No journal stops later saves, and the damaged one is kept under another name."
            );
            storage.RestorePreviousCatalog(id);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(third),
                "The interrupted save was whole and is still available."
            );
            // Restore Earlier Records clears a journal nothing can finish, as Restore Backup does.
            File.WriteAllText(GateCatalog(shared), "damaged");
            File.WriteAllText(
                bad,
                "{\"version\":1,\"operation\":\"manifest-write\",\"source\":\"System/information-system-user-tracker.json\","
                    + "\"destination\":\"System/information-system-user-tracker.json\",\"sourceHash\":\"b\",\"destinationHash\":\"c\"}"
            );
            storage.RestorePreviousCatalog(id);
            storage.Map(id, shared);
            storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
            Assert(
                storage.VerifyLatest(id, "system-1").Contains("later@example.mil"),
                "After the earlier records are restored the folder opens and saves work."
            );
        }
    }

    private static void RunRepairKeepsIntactEarlier(string parent)
    {
        const string id = "repair-intact";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            storage.SaveManifest(id, MultiOrganizationDatabase("third@example.mil"));
            File.WriteAllText(RepairSection(shared, "LM"), "damaged");
            storage.Restore(id, "system-1", RepairBackups(storage, id).Last());
            Assert(storage.VerifyLatest(id, "system-1").Contains(RepairFirst), "The backup is restored.");
            storage.RestorePreviousCatalog(id);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairSecond),
                "The last intact earlier records are kept, not the damaged ones."
            );
            // A catalog copy another program holds: the save works and nothing is pruned.
            string heads = Path.Combine(shared, "System", "Database Catalogs", "catalog-heads.json");
            string current = (string)((Dictionary<string, object>)Decode(File.ReadAllText(heads))["current"])["file"];
            using (
                new FileStream(
                    Path.Combine(Path.GetDirectoryName(heads), current),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None
                )
            )
                storage.SaveManifest(id, MultiOrganizationDatabase("held@example.mil"));
            storage.RestorePreviousCatalog(id);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairSecond),
                "The sections of the held copy were not pruned."
            );
        }
    }

    // The first try wrote the records and then failed: trying again with the records the operator confirmed finishes it.
    private static void RunRepairTriedAgain(string parent)
    {
        foreach (string stop in new[] { "manifest-write-before-checksum", "local-workspace-database-before-state" })
        {
            string id = "repair-again-" + stop.Split('-')[0],
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                storage.VerifyLatest(id, "system-1");
                string expected = (string)
                    ((Dictionary<string, object>)Decode(storage.ReadCatalogRecoveryStatus(id))["previous"])["sha256"];
                string failure = null;
                PortableStorage.FailAfterStageForTests = stop;
                try
                {
                    storage.RestorePreviousCatalog(id, expected);
                }
                catch (Exception error)
                {
                    failure = error.Message;
                }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                }
                Assert(
                    failure != null
                        && failure.StartsWith("The records in the system folder were restored, but the local copy")
                            == stop.StartsWith("local"),
                    stop + ": the failure says whether the system folder was restored. " + failure
                );
                storage.RestorePreviousCatalog(id, expected);
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains(RepairFirst)
                        && storage.ReadWorkingManifest(id).Contains(RepairFirst),
                    stop + ": the second try leaves the earlier records in use."
                );
                Assert(
                    RepairError(() => storage.RestorePreviousCatalog(id, new string('a', 64))).Contains("confirmed")
                        && storage.VerifyLatest(id, "system-1").Contains(RepairFirst),
                    stop + ": records the operator did not confirm are not restored."
                );
            }
        }
    }

    // The records file was put back by hand but its checksum was not: the confirmed records are accepted.
    private static void RunRepairOldChecksum(string parent)
    {
        const string id = "repair-old-checksum";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            var previous = (Dictionary<string, object>)Decode(storage.ReadCatalogRecoveryStatus(id))["previous"];
            File.Copy(
                Path.Combine(shared, "System", "Database Catalogs", (string)previous["file"]),
                GateCatalog(shared),
                true
            );
            Assert(RepairError(() => storage.VerifyLatest(id, "system-1")) != null, "The checksum does not match.");
            storage.RestorePreviousCatalog(id, (string)previous["sha256"]);
            Assert(storage.VerifyLatest(id, "system-1").Contains(RepairFirst), "The earlier records are in use.");
        }
    }

    // The new backup after a restore fails: the message says what was restored, and the next check passes.
    private static void RunRepairBackupFails(string parent)
    {
        const string id = "repair-no-backup";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            storage.VerifyLatest(id, "system-1");
            RepairLocalChange(storage, id, RepairSecond, "uncommitted@example.mil");
            string backups = Path.Combine(shared, "System", "backup"),
                aside = backups + "-aside",
                message = null;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage != "manifest-write-before-checksum")
                    return;
                Directory.Move(backups, aside);
                File.WriteAllText(backups, "in the way");
            };
            try
            {
                message = RepairError(() => storage.Restore(id, "system-1", RepairBackups(storage, id).Last()));
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                File.Delete(backups);
                Directory.Move(aside, backups);
            }
            Assert(
                message != null
                    && message.StartsWith("The records in the system folder were restored, but a new backup")
                    && storage.VerifyLatest(id, "system-1").Contains(RepairFirst)
                    && storage.ReadWorkingManifest(id).Contains(RepairFirst),
                "The restore holds here and in the system folder. " + message
            );
        }
    }

    // A restore over damaged records stops before the heads: the start that finishes it keeps the intact earlier ones.
    private static void RunRepairStoppedKeepsIntact(string parent)
    {
        const string id = "repair-stop-intact";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            storage.SaveManifest(id, MultiOrganizationDatabase("third@example.mil"));
            File.WriteAllText(RepairSection(shared, "LM"), "damaged");
            PortableStorage.FailAfterStageForTests = "manifest-write-before-checksum";
            try
            {
                storage.Restore(id, "system-1", RepairBackups(storage, id).Last());
                Assert(false, "The restore is interrupted.");
            }
            catch (IOException) { }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            storage.Map(id, shared);
            Assert(storage.VerifyLatest(id, "system-1").Contains(RepairFirst), "The start finishes the restore.");
            storage.RestorePreviousCatalog(id);
            Assert(
                storage.VerifyLatest(id, "system-1").Contains(RepairSecond),
                "The intact earlier records are still available."
            );
        }
    }

    private static string RepairLocalPath(PortableStorage storage, string id, string method)
    {
        return (string)InvokePrivate(storage, method, (string)InvokePrivate(storage, "LocalWorkspaceRoot", id));
    }

    // A state file that cannot be read does not mean there is nothing to keep.
    private static void RunRepairLocalState(string parent)
    {
        const string local = "local-change@example.mil";
        foreach (string state in new[] { "held", "damaged", "guided" })
        {
            string id = "repair-state-" + state,
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                storage.VerifyLatest(id, "system-1");
                RepairLocalChange(storage, id, RepairSecond, local);
                string path = RepairLocalPath(storage, id, "LocalWorkspaceStatePath"),
                    backup = RepairBackups(storage, id).Last();
                if (state == "held")
                {
                    var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    PortableStorage.StageReachedForTests = stage =>
                    {
                        if (stage == "restore-before-write")
                            held.Dispose();
                    };
                    try
                    {
                        storage.Restore(id, "system-1", backup);
                    }
                    finally
                    {
                        PortableStorage.StageReachedForTests = null;
                        held.Dispose();
                    }
                }
                else
                {
                    File.WriteAllText(path, "damaged");
                    if (state == "guided")
                        Assert(
                            RepairError(() => storage.Restore(id, "system-1", RepairBackups(storage, id)[0], true))
                                .StartsWith(RepairCannotCombine),
                            "Guided recovery asks first."
                        );
                    storage.Restore(id, "system-1", backup);
                }
                Assert(
                    RepairArchives(parent, id).Any(file => file.Contains("before-restore-") && file.EndsWith(".zip")),
                    state + ": the uncommitted changes are kept."
                );
                RepairLocalChange(storage, id, RepairFirst, "after@example.mil");
                RepairCommit(storage, id);
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains("after@example.mil"),
                    state + ": the next Commit works."
                );
            }
        }
    }

    // A Commit moved a file, wrote its records and stopped. The restored records name the new place, and so does the
    // local copy afterwards; no line says that the file was not moved.
    private static void RunRepairAfterStoppedMove(string parent)
    {
        foreach (string stop in new[] { "publication-manifest-committed", "move-retire" })
        {
            string id = "repair-move-" + stop.Split('-').Last();
            MoveFixture fixture = NewMoveFixture(parent, id);
            using (fixture.Storage)
            {
                fixture.Storage.AppendAudit(id, "FULL ACCESS SESSION START: synthetic session");
                Dictionary<string, object> artifact = CommitDocument(fixture, "Doc");
                string source = (string)artifact["path"],
                    moved = ArchivePath(fixture, artifact);
                Queue(fixture, source, moved, "archive", null);
                PointArtifact(artifact, moved);
                PublishStoppedAt(fixture, stop);
                fixture.Storage.Restore(id, "system-1", RepairBackups(fixture.Storage, id)[0]);
                Assert(
                    fixture.Storage.ReadWorkingManifest(id).Contains(moved)
                        && !fixture.Storage.ReadWorkingManifest(id).Contains(source),
                    stop + ": the local copy names the file where it is."
                );
                RepairCommit(fixture.Storage, id);
                Assert(
                    File.Exists(SharePath(fixture, moved))
                        && !File.Exists(SharePath(fixture, source))
                        && !LoggedMoves(fixture).Contains("changed by another Commit"),
                    stop + ": the move is finished and the audit log is right. " + LoggedMoves(fixture)
                );
            }
        }
    }

    // Only a restore writes a damaged section again. A Commit within ten minutes of a complete check meets no other
    // check of the sections.
    private static void RunSaveRefusesDamagedSection(string parent)
    {
        const string id = "repair-save";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            storage.VerifyLatest(id, "system-1");
            File.WriteAllText(RepairSection(shared, "GOV"), "damaged");
            string before = RepairFiles(shared);
            RepairLocalChange(storage, id, RepairSecond, "x@example.mil");
            Assert(
                RepairError(() => RepairCommit(storage, id)) != null
                    && RepairError(() => storage.SaveManifest(id, MultiOrganizationDatabase("x@example.mil"))) != null
                    && RepairFiles(shared) == before,
                "A save never writes over a damaged section."
            );
        }
    }

    private static void RunRepairWithoutLocalCopy(string parent)
    {
        const string id = "repair-other";
        string shared;
        using (RepairStorage(parent, id, out shared)) { }
        File.WriteAllText(RepairSection(shared, "GOV"), "damaged");
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id + "-2", "mappings.json")))
        {
            other.Map(id, shared);
            other.Restore(id, "system-1", RepairBackups(other, id)[0], true);
            Assert(
                other.VerifyLatest(id, "system-1").Contains(RepairSecond)
                    && other.ReadWorkingManifest(id).Contains(RepairSecond),
                "A computer without a local copy repairs the records too."
            );
        }
    }

    // A records file another program holds open is a file error, not damage: nothing is replaced.
    private static void RunRepairShareError(string parent)
    {
        const string id = "repair-held";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string newest = RepairBackups(storage, id)[0],
                before = RepairFiles(shared);
            bool refused = false;
            using (new FileStream(RepairSection(shared, "GOV"), FileMode.Open, FileAccess.Read, FileShare.None))
                try
                {
                    storage.Restore(id, "system-1", newest);
                }
                catch (IOException)
                {
                    refused = true;
                }
            Assert(refused && RepairFiles(shared) == before, "A file error stops the restore before anything changes.");
        }
    }
}
