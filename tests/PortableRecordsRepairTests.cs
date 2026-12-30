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
                "damaged-records-" + Sha256(damaged) + ".json"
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
                message != null && message.Contains("Select a newer backup") && RepairFiles(shared) == before,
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
