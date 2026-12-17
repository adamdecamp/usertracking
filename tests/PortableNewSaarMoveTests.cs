using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// Sync review's Move to New SAARs folder (R-A2): a local, SHA-256-checked move from directly in an organization
// folder of the local copy into that organization's New SAARs folder. It never overwrites or deletes, refuses a file
// that changed, a file recorded for Commit and any other path, makes no system-folder operation and is refused in
// Read-Only. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static Dictionary<string, object> SyncMove(PortableStorage storage, string path, string sha256)
    {
        return (Dictionary<string, object>)
            Json.DeserializeObject(
                storage.MoveSyncFileToNewSaars(
                    "nsm",
                    sha256 == null ? NewSaarBody("path", path) : NewSaarBody("path", path, "sha256", sha256)
                )
            );
    }

    internal static void RunNewSaarSyncMove(string parent)
    {
        string shared = Path.Combine(parent, "new-saar-move-share"),
            cache = Path.Combine(parent, "new-saar-move", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\new-saar-move", cache))
        {
            Assert(storage.MapForFullSession("nsm", shared, "nsm-session"), "The move test needs its own lease.");
            storage.CreateOrganization("nsm", "GOV");
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "nsm"),
                root = Path.Combine(workspace, "Organizations", "GOV"),
                folder = Path.Combine(root, "GOV New SAARs");
            byte[] copy = TaggedPdf("move copy two"),
                other = TaggedPdf("another copy two"),
                three = TaggedPdf("move copy three");
            string marked = "REWORK_Hale_Robin_(GOV)_SAAR_copy_02.pdf",
                plain = "Hale_Robin_(GOV)_SAAR_copy_02.pdf";
            File.WriteAllBytes(Path.Combine(root, marked), copy);
            File.WriteAllBytes(Path.Combine(root, "Hale_Robin_(GOV)_SAAR_copy_03.pdf"), three);
            ShareTouchProbe.Start();

            Dictionary<string, object> moved = SyncMove(storage, "Organizations/GOV/" + marked, Sha256(copy).ToUpperInvariant());
            Assert(
                Equals(moved["moved"], true)
                    && (string)moved["name"] == plain
                    && (string)moved["organization"] == "GOV"
                    && (string)moved["sha256"] == Sha256(copy)
                    && !File.Exists(Path.Combine(root, marked))
                    && File.ReadAllBytes(Path.Combine(folder, plain)).SequenceEqual(copy),
                "The file moves into the New SAARs folder unchanged, without its REWORK_ prefix: " + Json.Serialize(moved)
            );

            Assert(
                Refused<InvalidDataException>(() =>
                    SyncMove(storage, "Organizations/GOV/Hale_Robin_(GOV)_SAAR_copy_03.pdf", new string('0', 64))
                )
                    && File.ReadAllBytes(Path.Combine(root, "Hale_Robin_(GOV)_SAAR_copy_03.pdf")).SequenceEqual(three)
                    && !File.Exists(Path.Combine(folder, "Hale_Robin_(GOV)_SAAR_copy_03.pdf")),
                "A file whose SHA-256 differs from the one Sync listed is refused and left where it is."
            );
            Assert(
                (string)SyncMove(storage, "Organizations/GOV/Hale_Robin_(GOV)_SAAR_copy_03.pdf", null)["name"]
                        == "Hale_Robin_(GOV)_SAAR_copy_03.pdf"
                    && File.ReadAllBytes(Path.Combine(folder, "Hale_Robin_(GOV)_SAAR_copy_03.pdf")).SequenceEqual(three),
                "Without a listed SHA-256 the move still checks the moved bytes against the source."
            );

            // Collisions: a different file with the same name gets the next free name; the same bytes stay put.
            File.WriteAllBytes(Path.Combine(root, plain), other);
            Assert(
                (string)SyncMove(storage, "Organizations/GOV/" + plain, Sha256(other))["name"]
                        == "Hale_Robin_(GOV)_SAAR_copy_02 (2).pdf"
                    && File.ReadAllBytes(Path.Combine(folder, plain)).SequenceEqual(copy)
                    && File.ReadAllBytes(Path.Combine(folder, "Hale_Robin_(GOV)_SAAR_copy_02 (2).pdf")).SequenceEqual(other),
                "A different file with the same name never overwrites the waiting one."
            );
            File.WriteAllBytes(Path.Combine(root, marked), copy);
            bool sameRefused = false;
            try
            {
                SyncMove(storage, "Organizations/GOV/" + marked, Sha256(copy));
            }
            catch (InvalidDataException error)
            {
                sameRefused = error.Message.Contains("already waiting in the New SAARs folder");
            }
            Assert(
                sameRefused
                    && File.ReadAllBytes(Path.Combine(root, marked)).SequenceEqual(copy)
                    && Directory.GetFiles(folder).Length == 3,
                "The same bytes already waiting leave the file in the organization folder; nothing is deleted."
            );
            string renamed = "REWORK_Hale_Robin_(GOV)_SAAR_copy_07_1.pdf";
            File.WriteAllBytes(Path.Combine(root, renamed), three);
            string renamedRefusal = "";
            try
            {
                SyncMove(storage, "Organizations/GOV/" + renamed, Sha256(three));
            }
            catch (InvalidDataException error)
            {
                renamedRefusal = error.Message;
            }
            Assert(
                renamedRefusal.Contains("already waiting in the New SAARs folder as Hale_Robin_(GOV)_SAAR_copy_03.pdf")
                    && File.ReadAllBytes(Path.Combine(root, renamed)).SequenceEqual(three)
                    && Directory.GetFiles(folder).Length == 3,
                "The same bytes waiting under another name also leave the file in place: " + renamedRefusal
            );
            File.Delete(Path.Combine(root, renamed));

            // Only a PDF directly in a local organization folder, never one recorded for the next Session Commit.
            Directory.CreateDirectory(Path.Combine(root, "GOV SAAR"));
            File.WriteAllBytes(Path.Combine(root, "GOV SAAR", "Nested.pdf"), copy);
            File.WriteAllText(Path.Combine(root, "Note.txt"), "synthetic");
            foreach (
                string path in new[]
                {
                    "Organizations/GOV/GOV SAAR/Nested.pdf",
                    "Organizations/../GOV/" + marked,
                    "Organizations/GOV/../" + marked,
                    "Organizations/GOV/Note.txt",
                    "System/GOV/" + marked,
                    "GOV/" + marked,
                }
            )
                Assert(
                    Refused<InvalidDataException>(() => SyncMove(storage, path, null)),
                    "The move refuses " + path
                );
            Assert(
                Refused<FileNotFoundException>(() => SyncMove(storage, "Organizations/GOV/Missing.pdf", null)),
                "A file that is not in the local organization folder is refused."
            );
            string recorded = Path.Combine(root, "Hale_Robin_(GOV)_SAAR_copy_05.pdf");
            File.WriteAllBytes(recorded, TaggedPdf("recorded"));
            InvokePrivate(
                storage,
                "RegisterLocalEvidence",
                "nsm",
                recorded,
                "Organizations/GOV/GOV SAAR/Hale_Robin_(GOV)_GEN_SAAR_05DEC2026.pdf",
                null
            );
            Assert(
                Refused<InvalidDataException>(() =>
                    SyncMove(storage, "Organizations/GOV/Hale_Robin_(GOV)_SAAR_copy_05.pdf", null)
                ) && File.Exists(recorded),
                "A file recorded for the next Session Commit is never moved."
            );

            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.Length == 0,
                "Move to New SAARs folder makes no system-folder operation: " + String.Join("; ", touches)
            );
            Assert(
                !Directory
                    .EnumerateFileSystemEntries(shared, "*", SearchOption.AllDirectories)
                    .Any(path =>
                        path.IndexOf("New SAARs", StringComparison.OrdinalIgnoreCase) >= 0
                        || path.IndexOf("Hale_Robin", StringComparison.OrdinalIgnoreCase) >= 0
                    ),
                "Nothing is written to the system folder, and no audit line names the file."
            );
        }
        RunNewSaarSyncMoveOverHttp(parent);
    }

    // Over the launcher: Full Access only and refused in Read-Only, with a small body and no system-folder operation.
    private static void RunNewSaarSyncMoveOverHttp(string parent)
    {
        Assert(
            !LauncherPolicy.ReadOnlyStorageActionAllowed("new-saar-move", "POST")
                && LauncherPolicy.StorageActionRequiresLease("new-saar-move", "POST")
                && LauncherPolicy.StorageActionRequiresSerialization("new-saar-move")
                && !LauncherPolicy.LeaseCheckReadsFence("new-saar-move", "POST")
                && LauncherPolicy.RequestBodyLimit("/api/storage/e2e-system/new-saar-move", "POST") == 4096,
            "new-saar-move is Full Access only, serialized, refused in Read-Only, and takes a small body."
        );
        string root = Path.Combine(parent, "new-saar-move-e2e"),
            mapped = Path.Combine(root, "mapped");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)
                typeof(TrackerContext)
                    .GetField("storage", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(context);
            Func<byte[], string> post = content =>
                RawLauncherRequest(context, "POST", "/api/storage/e2e-system/new-saar-move", content, true, true);
            Assert(
                RawLauncherRequest(context, "POST", "/api/storage/e2e-system/organizations?name=GOV", null, true, true)
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The organization is created locally first."
            );
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "e2e-system"),
                organization = Path.Combine(workspace, "Organizations", "GOV"),
                name = "Moss_Avery_(GOV)_SAAR_copy_01.pdf";
            byte[] bytes = TaggedPdf("move over http"),
                body = NewSaarBody("path", "Organizations/GOV/" + name, "sha256", Sha256(bytes));
            File.WriteAllBytes(Path.Combine(organization, name), bytes);
            FieldInfo mode = typeof(TrackerContext).GetField(
                "sessionAccessMode",
                BindingFlags.NonPublic | BindingFlags.Instance
            );
            mode.SetValue(context, "read-only");
            string readOnly;
            try
            {
                readOnly = post(body);
            }
            finally
            {
                mode.SetValue(context, "full");
            }
            Assert(
                readOnly.StartsWith("HTTP/1.1 403", StringComparison.Ordinal)
                    && readOnly.Contains("Read-Only Access")
                    && File.Exists(Path.Combine(organization, name)),
                "Read-Only refuses the move and moves nothing: " + readOnly
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "POST",
                        "/api/storage/e2e-system/new-saar-move",
                        body,
                        true,
                        true,
                        null,
                        null
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(organization, name)),
                "Without the Full Access lease the move is refused."
            );
            ShareTouchProbe.Start();
            string moved = post(body);
            string[] touches = ShareTouchProbe.Stop(mapped);
            Assert(
                moved.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(organization, "GOV New SAARs", name))
                    && !File.Exists(Path.Combine(organization, name)),
                "Full Access moves the file over the launcher: " + moved
            );
            Assert(
                touches.Length == 0,
                "The move over the launcher makes no system-folder operation, not even a fence read: "
                    + String.Join("; ", touches)
            );
        }
        finally
        {
            context.StopE2E();
        }
    }
}
