using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Names that are too long for the local copy, more cases (PortableLongNames.cs): a map and a move ledger an earlier
// release left with such names, the conflict and archive names Commit makes at the limit, a Document that is never
// reported missing because its path is too long to look at, and unsafe paths, which are refused however long they are.
// The helpers are in PortablePathLengthTests.cs and PortableLongNamesTests.cs. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunLongNameCases(string parent)
    {
        RunLongNameOldMap(parent);
        RunLongNameOldLedger(parent);
        RunLongNameOldCompress(parent);
        RunLongNameConflict(parent);
        RunLongNameConflictStopped(parent);
        RunLongNameConflictNoRoom(parent);
        RunLongNameArchiveNoRoom(parent);
        RunLongNameArchiveNumber(parent);
        RunLongNameWaitingArchive(parent);
        RunLongNameFullRescanArchive(parent);
        RunLongNameNeverMissing(parent);
        RunLongNameUnsafe(parent);
    }

    // One computer whose local copy has a longer path than the system folder; its first records are published.
    private static LongNameSystem NewLongNameCase(string parent, string systemId, out PortableStorage storage)
    {
        var system = new LongNameSystem
        {
            Parent = parent,
            SystemId = systemId,
            Shared = Path.Combine(parent, systemId + "-share"),
        };
        Directory.CreateDirectory(system.Shared);
        storage = LongNamePc(system, false);
        LongNameCommit(system, storage);
        return system;
    }

    private static int LocalLength(PortableStorage storage, string systemId, string relative)
    {
        return storage.LocalWorkspacePath(systemId).Length + 1 + relative.Length;
    }

    // Everything that reads the map works: opening the system and Documents, status, Sync and a Commit with a new
    // Document, which leaves every name in the map as it was.
    private static void LongNameWorks(LongNameSystem system, PortableStorage storage, string when)
    {
        string id = system.SystemId,
            organization = system.Organization,
            name = "O_" + (10 + system.Revision) + "SEP2026.pdf.zip",
            other = "Organizations/" + organization + "/" + organization + " SAAR/" + name;
        storage.StoreEvidencePdf(id, organization, "SAAR", name, TaggedPdf(name));
        system.Artifacts.Add(
            PathLengthArtifact("SAAR", other, File.ReadAllBytes(LocalEvidenceFile(storage, id, other)))
        );
        storage.VerifyLatest(id, "system-1", true);
        LongNameStatus(storage, id);
        storage.ScanWithJournal(id, "long-names", false);
        storage.ListEvidenceLocations(id, null, false);
        foreach (Dictionary<string, object> artifact in system.Artifacts)
            Assert(
                Sha256(storage.ReadRelativeFile(id, (string)artifact["path"])) == (string)artifact["sha256"],
                when + ": every recorded Document opens. " + artifact["path"]
            );
        Dictionary<string, object> result = LongNameCommit(system, storage);
        Assert(
            LongNameWarnings(result).Length == 0 && File.Exists(LongNameSharePath(system, other)),
            when + ": a new Document commits. " + Json.Serialize(result)
        );
        Assert(
            system.Artifacts.All(artifact => File.Exists(LongNameSharePath(system, (string)artifact["path"]))),
            when + ": every recorded Document is on the system folder."
        );
    }

    // What an earlier release wrote after a _CONFLICT_ Commit: the committed entry's name is too long for the local copy.
    private static void RunLongNameOldMap(string parent)
    {
        const string id = "ln-map";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string first = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip");
            LongNameCommit(system, storage);
            string longName =
                PathLengthSaar + PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 268);
            File.Move(LongNameSharePath(system, first), LongNameSharePath(system, longName));
            PointArtifact(system.Artifacts[0], longName);
            var map = MoveLedgerMap(storage, id);
            Dictionary<string, object> entry = map[first];
            map.Remove(first);
            entry["destination"] = longName;
            entry["publicationSourceDestination"] = longName;
            entry["aliases"] = new object[] { first, longName + "x.zip" };
            map[longName] = entry;
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            LongNameWorks(system, storage, "A map with a name that is too long");
            entry = MoveLedgerMap(storage, id)[longName];
            Assert(
                (string)entry["publicationSourceDestination"] == longName && Strings(entry["aliases"]).Length == 2,
                "The entry is kept as it was."
            );
            string archived = Convert.ToString(Decode(storage.ArchiveEvidence(id, longName, ""))["archived"]);
            Assert(LocalLength(storage, id, archived) <= 259, "The Document can be archived. " + archived);
            PointArtifact(system.Artifacts[0], archived);
            LongNameWorks(system, storage, "After its archive");
        }
    }

    // A waiting move, a review, old copies and saved move names whose names are all too long.
    private static void RunLongNameOldLedger(string parent)
    {
        const string id = "ln-led",
            moved = "Sample_Person_(GOV)_GEN_SAAR_27SEP2026.pdf.zip";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string moving = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip"),
                reviewed = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_26SEP2026.pdf.zip");
            LongNameCommit(system, storage);
            string longName =
                PathLengthSaar + PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 268);
            storage.NormalizeEvidenceFilename(id, moving, moved);
            var map = MoveLedgerMap(storage, id);
            Dictionary<string, object> entry = map[PathLengthSaar + moved],
                review = MoveReview(longName + "z.zip", "archive", "changed", DateTime.UtcNow.ToString("o"));
            map.Remove(PathLengthSaar + moved);
            entry["destination"] = longName;
            entry["shareMoveReservedFrom"] = longName + "x.zip";
            entry["retireSource"] = longName + "y.zip";
            map[longName] = entry;
            review["reservedFrom"] = longName + "w.zip";
            map[reviewed]["shareMoveReview"] = review;
            map[reviewed]["oldCopies"] = new object[]
            {
                new Dictionary<string, object> { { "retireSource", longName + "v.zip" } },
            };
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            var name = new Dictionary<string, object>
            {
                { "from", longName + "u.zip" },
                { "to", longName + "t.zip" },
                { "identity", new object[] { new string('a', 64) } },
            };
            InvokePrivate(
                storage,
                "WriteProtectedLocalJson",
                Path.Combine(storage.LocalWorkspacePath(id), "System", "workspace-move-names.json"),
                "workspace-move-names",
                Json.Serialize(new Dictionary<string, object> { { "version", 1 }, { "names", new object[] { name } } })
            );
            PointArtifact(system.Artifacts[0], longName);
            Assert(storage.ShareMoveReview(id, "GET", null).Contains("z.zip"), "The review list opens.");
            LongNameWorks(system, storage, "A ledger with names that are too long");
            Assert(
                !File.Exists(LongNameSharePath(system, moving))
                    && File.Exists(LongNameSharePath(system, reviewed))
                    && MoveLedgerMap(storage, id)[reviewed].ContainsKey("shareMoveReview"),
                "Commit applies the waiting move; the review stays."
            );
        }
    }

    // What an earlier release left after a refused Compress: the map names the PDF, whose ZIP is too long to be named
    // here, and only the ZIP is in the local copy. Its place on the system folder fits, so Commit stores it.
    private static void RunLongNameOldCompress(string parent)
    {
        const string id = "ln-comp";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string root = storage.LocalWorkspacePath(id),
                name = PathLengthName(root.Length, PathLengthCert, 257, "DoD_Cyber_Cert", ".pdf"),
                relative = PathLengthCert + name,
                local = Path.Combine(root, "Organizations", "GOV", name);
            byte[] pdf = TaggedPdf("old compress");
            PutWaiting(storage, id, "Organizations/GOV/", relative, pdf);
            File.Delete(local);
            File.WriteAllBytes(local + ".zip", EvidenceZip(name, pdf));
            system.Artifacts.Add(PathLengthArtifact("DoD Cyber Cert", relative, pdf));
            LongNameCommit(system, storage);
            string[] recorded = ReadOnlyPaths(new MoveFixture { SystemId = id, Shared = system.Shared });
            Assert(
                recorded.SequenceEqual(new[] { relative + ".zip" })
                    && File.Exists(LongNameSharePath(system, relative + ".zip")),
                "The Document stays recorded, as its ZIP. " + String.Join(", ", recorded)
            );
            system.Artifacts[0] = PathLengthArtifact(
                "DoD Cyber Cert",
                relative + ".zip",
                File.ReadAllBytes(LongNameSharePath(system, relative + ".zip"))
            );
            LongNameWorks(system, storage, "After the ZIP is stored");
        }
    }

    // A Document at the limit whose name another file has on the system folder.
    private static string ConflictDocument(LongNameSystem system, PortableStorage storage, string folder, string name)
    {
        string taken = LongNameSharePath(system, folder + name);
        storage.StoreEvidencePdf(system.SystemId, system.Organization, "SAAR", name, TaggedPdf("this Document"));
        byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, system.SystemId, folder + name));
        system.Artifacts.Add(PathLengthArtifact("SAAR", folder + name, zip));
        Directory.CreateDirectory(Path.GetDirectoryName(taken));
        File.WriteAllBytes(taken, EvidenceZip(name.Substring(0, name.Length - 4), TaggedPdf("another file")));
        return taken;
    }

    // The recorded name of the only Document, and the files in its folder on the system folder.
    private static string ConflictStored(LongNameSystem system, out string[] files)
    {
        string recorded = ReadOnlyPaths(new MoveFixture { SystemId = system.SystemId, Shared = system.Shared })[0];
        files = Directory.GetFiles(Path.GetDirectoryName(LongNameSharePath(system, recorded)));
        PointArtifact(system.Artifacts[0], recorded);
        return recorded;
    }

    private static void RunLongNameConflict(string parent)
    {
        const string id = "ln-conf";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string name = PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 251),
                taken = ConflictDocument(system, storage, PathLengthSaar, name);
            byte[] before = File.ReadAllBytes(taken);
            Dictionary<string, object> result = LongNameCommit(system, storage);
            string[] files;
            string recorded = ConflictStored(system, out files);
            Assert(
                Convert.ToInt32(result["archivedConflicts"]) == 1
                    && LocalLength(storage, id, recorded) == 259
                    && recorded.EndsWith(
                        "_CONFLICT_"
                            + Sha256(TaggedPdf("this Document")).Substring(0, 8).ToUpperInvariant()
                            + ".pdf.zip",
                        StringComparison.Ordinal
                    )
                    && files.Length == 2
                    && File.ReadAllBytes(taken).SequenceEqual(before),
                "The conflict name fits the local copy too and the other file is not touched. " + recorded
            );
            Assert(MoveLedgerMap(storage, id).ContainsKey(recorded), "The map has the conflict name.");
            LongNameWorks(system, storage, "After a conflict at the limit");
        }
    }

    // A Commit of an earlier release that stopped after its copy: that copy is used, under its longer name.
    private static void RunLongNameConflictStopped(string parent)
    {
        const string id = "ln-stop";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string name = PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthSaar, 251),
                taken = ConflictDocument(system, storage, PathLengthSaar, name),
                earlier =
                    (string)InvokePrivate(
                        null,
                        "FitFilenameForDirectory",
                        Path.GetDirectoryName(taken),
                        name.Substring(0, name.Length - ".pdf.zip".Length)
                            + "_CONFLICT_"
                            + Sha256(TaggedPdf("this Document")).Substring(0, 8).ToUpperInvariant()
                            + ".pdf.zip",
                        ".pdf.zip",
                        true
                    );
            Assert(LocalLength(storage, id, PathLengthSaar + earlier) > 259, "The earlier name is too long here.");
            File.Copy(
                LocalEvidenceFile(storage, id, PathLengthSaar + name),
                Path.Combine(Path.GetDirectoryName(taken), earlier)
            );
            LongNameCommit(system, storage);
            string[] files;
            string recorded = ConflictStored(system, out files);
            Assert(
                recorded == PathLengthSaar + earlier && files.Length == 2,
                "The copy a stopped Commit left is used, not made again. " + String.Join(", ", files)
            );
            LongNameWorks(system, storage, "After the earlier copy is used");
        }
    }

    // The folder leaves the local copy no room for a conflict name: the Commit goes on with the name the system folder
    // takes, and this computer reads the Document and works on.
    private static void RunLongNameConflictNoRoom(string parent)
    {
        const string id = "ln-deep",
            name = "S_25SEP2026.pdf.zip";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            // <local copy>\Organizations\<organization>\<organization> SAAR\<name> has 254 or 255 characters.
            int length = (255 - (storage.LocalWorkspacePath(id).Length + 22 + name.Length)) / 2;
            system.Organization = "SAMPLE" + new string('X', length - 6);
            string folder = "Organizations/" + system.Organization + "/" + system.Organization + " SAAR/";
            ConflictDocument(system, storage, folder, name);
            Dictionary<string, object> result = LongNameCommit(system, storage);
            string[] files;
            string recorded = ConflictStored(system, out files);
            Assert(
                recorded.Contains("_CONFLICT_") && LocalLength(storage, id, recorded) > 259 && files.Length == 2,
                "The conflict is stored although its name does not fit here. " + recorded + " " + Json.Serialize(result)
            );
            LongNameWorks(system, storage, "After a conflict with no room here");
        }
    }

    // An Archive whose folder leaves the local copy no room for a name is refused before anything changes.
    private static void RunLongNameArchiveNoRoom(string parent)
    {
        const string id = "ln-none",
            name = "S_SAAR_25SEP2026.pdf.zip";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            // The archive folder in the local copy has 236 or 237 characters; the one on the system folder has room.
            int length = (237 - (storage.LocalWorkspacePath(id).Length + 29)) / 2;
            system.Organization = "SAMPLE" + new string('X', length - 6);
            string start = "Organizations/" + system.Organization + "/" + system.Organization,
                relative = start + " SAAR/" + name;
            storage.StoreEvidencePdf(id, system.Organization, "SAAR", name, PdfBytes());
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, relative));
            system.Artifacts.Add(PathLengthArtifact("SAAR", relative, zip));
            LongNameCommit(system, storage);
            RefusedForLength(
                storage,
                id,
                "Archive with no room here",
                name,
                LocalSide,
                LocalLength(storage, id, start + " SAAR Archive/" + name) - 259,
                () => storage.ArchiveEvidence(id, relative, "")
            );
        }
    }

    // An archive at the limit whose name is taken when Commit applies it: the _1 name fits, also when the Commit stops
    // after the copy and runs again, and each file is on the system folder once.
    private static void RunLongNameArchiveNumber(string parent)
    {
        foreach (string stage in new[] { null, "move-copy", "publication-manifest-committed" })
        {
            string id = "ln-num" + (stage ?? "").Length;
            PortableStorage storage;
            LongNameSystem system = NewLongNameCase(parent, id, out storage);
            using (storage)
            {
                string today = "Organizations/GOV/GOV Archive/" + DateTime.UtcNow.ToString("yyyy-MM-dd") + "/",
                    name = PathLengthName(storage.LocalWorkspacePath(id).Length, today, 259, "DoD_Cyber_Cert"),
                    archived = today + name;
                storage.StoreEvidencePdf(id, "GOV", "DoD Cyber Cert", name, TaggedPdf("archive number"));
                byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + name));
                system.Artifacts.Add(PathLengthArtifact("DoD Cyber Cert", PathLengthCert + name, zip));
                LongNameCommit(system, storage);
                Assert(
                    storage.ArchiveEvidence(id, PathLengthCert + name, "").Contains(archived),
                    "An archive name exactly at the limit is kept."
                );
                Directory.CreateDirectory(Path.GetDirectoryName(LongNameSharePath(system, archived)));
                File.WriteAllBytes(LongNameSharePath(system, archived), EvidenceZip("Other.pdf", TaggedPdf("other")));
                PointArtifact(system.Artifacts[0], archived);
                PortableStorage.FailAfterStageForTests = stage;
                string stopped = RefusalMessage(() => LongNameCommit(system, storage));
                PortableStorage.FailAfterStageForTests = null;
                Assert(
                    (stopped == null) == (stage == null),
                    "The Commit stops only where the test stops it. " + stopped
                );
                if (stage != null)
                {
                    system.Revision--;
                    LongNameCommit(system, storage);
                }
                string recorded = ReadOnlyPaths(new MoveFixture { SystemId = id, Shared = system.Shared })[0];
                Assert(
                    LocalLength(storage, id, recorded) <= 259
                        && recorded.EndsWith("_25SEP2026_1.pdf.zip", StringComparison.Ordinal)
                        && File.ReadAllBytes(LongNameSharePath(system, recorded)).SequenceEqual(zip)
                        && Directory.GetFiles(Path.GetDirectoryName(LongNameSharePath(system, archived))).Length == 2
                        && !File.Exists(LongNameSharePath(system, PathLengthCert + name)),
                    "The numbered name fits, and there is one copy. " + stage + " " + recorded
                );
                Assert(
                    (bool)InvokePrivate(
                        null,
                        "IsGivenUpName",
                        system.Shared,
                        storage.LocalWorkspacePath(id),
                        archived,
                        MoveLedgerMap(storage, id)[recorded]
                    ),
                    "A PDF unarchived under the planned name still finds its ZIP."
                );
                PointArtifact(system.Artifacts[0], recorded);
                LongNameWorks(system, storage, "After a numbered archive at the limit " + stage);
            }
        }
    }

    // An Archive that makes a path at the limit too long shortens the name: of a committed Document, of one that waits
    // for Commit, and of a second one with the same name.
    private static void RunLongNameWaitingArchive(string parent)
    {
        const string id = "ln-arc",
            kind = "DoD Cyber Cert";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string name = PathLengthName(storage.LocalWorkspacePath(id).Length, PathLengthCert, 259, "DoD_Cyber_Cert");
            var archived = new List<string>();
            foreach (bool committed in new[] { true, false, false })
            {
                storage.StoreEvidencePdf(id, "GOV", kind, name, TaggedPdf("waiting archive " + archived.Count));
                byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + name));
                var artifact = PathLengthArtifact(kind, PathLengthCert + name, zip);
                system.Artifacts.Add(artifact);
                if (committed)
                    LongNameCommit(system, storage);
                archived.Add(
                    Convert.ToString(Decode(storage.ArchiveEvidence(id, PathLengthCert + name, ""))["archived"])
                );
                PointArtifact(artifact, archived.Last());
                if (committed)
                    LongNameCommit(system, storage);
            }
            Assert(
                archived.All(path =>
                    LocalLength(storage, id, path) <= 259 && path.Contains("_25SEP2026") && path.EndsWith(".zip")
                )
                    && archived.Distinct().Count() >= 2,
                "Each archive name fits and keeps its date. " + String.Join(", ", archived)
            );
            LongNameCommit(system, storage);
            string[] recorded = ReadOnlyPaths(new MoveFixture { SystemId = id, Shared = system.Shared });
            Assert(
                recorded.Distinct().Count() == 3 && recorded.All(path => File.Exists(LongNameSharePath(system, path))),
                "The three archives are stored under three names. " + String.Join(", ", recorded)
            );
        }
    }

    // In a Full Rescan run Archive and the retention sweep move the file at once; their names fit this computer too.
    private static void RunLongNameFullRescanArchive(string parent)
    {
        const string id = "ln-full";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            int root = storage.LocalWorkspacePath(id).Length;
            string name = PathLengthName(root, PathLengthCert, 259, "DoD_Cyber_Cert"),
                swept = PathLengthName(root, PathLengthSaar, 259, "GEN_SAAR", "_DISABLED.pdf.zip");
            storage.StoreEvidencePdf(id, "GOV", "DoD Cyber Cert", name, TaggedPdf("full rescan archive"));
            byte[] zip = File.ReadAllBytes(LocalEvidenceFile(storage, id, PathLengthCert + name));
            system.Artifacts.Add(PathLengthArtifact("DoD Cyber Cert", PathLengthCert + name, zip));
            LongNameCommit(system, storage);
            string archived = Convert.ToString(
                Decode(storage.ArchiveEvidence(id, PathLengthCert + name, "", false, null, true))["archived"]
            );
            File.WriteAllBytes(LongNameSharePath(system, "Organizations/GOV/" + swept), zip);
            var moved =
                (Dictionary<string, object>)
                    ((object[])Decode(storage.ProcessReworkRetention(id, "long-names", true))["moved"])[0];
            foreach (string path in new[] { archived, (string)moved["archived"] })
                Assert(
                    LocalLength(storage, id, path) <= 259
                        && path.Contains("_25SEP2026")
                        && File.ReadAllBytes(LongNameSharePath(system, path)).SequenceEqual(zip),
                    "A Full Rescan archive name fits this computer. " + path
                );
        }
    }

    // A waiting Document in the map whose file is not in the local copy.
    private static void PutWaitingUnread(
        PortableStorage storage,
        string systemId,
        string relative,
        string localPath,
        string sha256
    )
    {
        var map = MoveLedgerMap(storage, systemId);
        map[relative] = new Dictionary<string, object>
        {
            { "destination", relative },
            { "localPath", localPath },
            { "sha256", sha256 },
            { "pending", true },
        };
        InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
    }

    // A waiting Document that is not found where the map says is dropped only when every place it can be was looked at.
    private static void RunLongNameNeverMissing(string parent)
    {
        foreach (bool local in new[] { true, false })
        {
            string id = local ? "ln-seel" : "ln-sees";
            int shared = local ? 0 : 150;
            using (PortableStorage storage = PathLengthStorage(parent, id, shared))
            {
                const string start = "Organizations/GOV/",
                    fits = "Sample_SAAR_25SEP2026.pdf.zip";
                string name = local
                        ? PathLengthName(storage.LocalWorkspacePath(id).Length, start, 262)
                        : PathLengthName(shared, PathLengthSaar, 262),
                    recorded = PathLengthSaar + (local ? fits : name);
                byte[] zip = EvidenceZip("Sample.pdf", PdfBytes());
                PutWaitingUnread(storage, id, recorded, start + (local ? name : fits), Sha256(zip));
                RefusedForLength(
                    storage,
                    id,
                    "Commit of a Document that cannot be looked at",
                    name,
                    local ? LocalSide : SharedSide,
                    3,
                    () =>
                        storage.PublishWorkspace(id, ChangedEvidenceRequest(PathLengthArtifact("SAAR", recorded, zip)))
                );
                Assert(MoveLedgerMap(storage, id).ContainsKey(recorded), "The Document is still in the map.");
            }
        }
    }

    // Tolerance is for length only: names in the map, the ledger and the records are refused when they are unsafe.
    private static void RunLongNameUnsafe(string parent)
    {
        const string id = "ln-safe";
        PortableStorage storage;
        LongNameSystem system = NewLongNameCase(parent, id, out storage);
        using (storage)
        {
            string key = AddLongNameDocument(system, storage, "Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip"),
                root = storage.LocalWorkspacePath(id),
                part = new string('d', 100),
                longPath = part + "/" + part + "/" + part + ".zip",
                junction = Path.Combine(root, "Organizations", "LINK"),
                target = Path.Combine(parent, "ln-safe-target");
            LongNameCommit(system, storage);
            Func<string, string, string> read = (field, path) =>
                MapEntryRejection(
                    storage,
                    id,
                    key,
                    entry => entry[field] = field == "aliases" ? (object)new object[] { path } : path
                );
            string[] fields = { "destination", "localPath", "publicationSourceDestination", "aliases" };
            Directory.CreateDirectory(target);
            MakeShareJunction(junction, target);
            foreach (string field in fields)
            {
                string refused =
                    read(field, "Organizations/" + longPath) ?? read(field, "Organizations\\GOV\\" + longPath);
                Assert(refused == null, "A name that is only too long is read: " + field + " " + refused);
            }
            foreach (
                string unsafePath in new[]
                {
                    "Organizations/../../" + longPath,
                    "Organizations/../" + longPath,
                    "Organizations/GOV/../GOV/" + longPath,
                    "Organizations/GOV/.. /" + longPath,
                    "Organizations/GOV/.../" + longPath,
                    "Organizations/GOV//" + longPath,
                    "Organizations/GOV/ /" + longPath,
                    "Organizations/C:/" + longPath,
                    "Organizations/GOV/NUL/" + longPath,
                    "Organizations/GOV/a*b/" + longPath,
                    "Organizations/GOV/a|b/" + longPath,
                    "Organizations/GOV/a\tb/" + longPath,
                    "Organizations/GOV/" + longPath + ":stream",
                    "Organizations/LINK/" + longPath,
                    "C:/Organizations/" + longPath,
                    "/Organizations/" + longPath,
                    "//server/share/" + longPath,
                    "",
                }
            )
            {
                foreach (string field in fields)
                    LongNameRefused(field + " " + unsafePath, read(field, unsafePath));
                foreach (string method in new[] { "LedgerPath", "RecordedPathUnder" })
                    LongNameRefused(
                        method + " " + unsafePath,
                        RefusalMessage(() => InvokePrivate(null, method, root, unsafePath))
                    );
            }
            Directory.Delete(junction, false);
            Assert(read("sha256", "x") != null, "A corrupt map is refused.");
            // A record of an older layout never puts a name in the map that the map's reader refuses.
            var map = MoveLedgerMap(storage, id);
            InvokePrivate(
                null,
                "RegisterLocalEvidenceInMap",
                map,
                root,
                Path.Combine(root, "Organizations", "GOV", "Sample_SAAR.pdf.zip"),
                PathLengthSaar + "Sample_SAAR.pdf.zip",
                "User Evidence/GOV/Sample_SAAR.pdf.zip",
                new string('a', 64)
            );
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            Assert(MoveLedgerMap(storage, id).Count == map.Count, "The map that was written is read again.");
        }
    }

    private static void LongNameRefused(string what, string refusal)
    {
        Assert(
            refusal != null
                && !refusal.StartsWith("PathTooLongException", StringComparison.Ordinal)
                && !refusal.StartsWith("NullReferenceException", StringComparison.Ordinal),
            "An unsafe path is refused as unsafe, however long it is: " + what + " " + refusal
        );
    }
}
