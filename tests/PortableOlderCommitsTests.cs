using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

// Commits that stopped, or whose request is older than a file move, and what they left behind (the launcher files are
// named at each case). The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunOlderCommits(string parent)
    {
        RunUnarchiveAnotherZip(parent);
        RunCsvBackupRows();
        RunCsvBackupOfRenamedFile(parent);
    }

    // The ZIP of an unarchived PDF was replaced by another one before Commit (PortableUnarchivePlace.cs): the PDF is not
    // copied beside a ZIP it did not come from, and is listed for review with the reason.
    private static void RunUnarchiveAnotherZip(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-zip");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Zip");
            string zip = "Organizations/GOV/GOV Archive/2026-01-01/Sample_Old_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            AddSharedFile(fixture, zip, "unarchived");
            UnarchiveRoute(fixture, zip);
            byte[] other = AddSharedFile(fixture, zip, "another file with the name");
            Publish(fixture);
            string[] lines = UnarchiveLines(fixture, "COMMIT UNARCHIVE");
            Assert(
                !File.Exists(SharePath(fixture, UnarchivedPdfPath(zip)))
                    && File.ReadAllBytes(SharePath(fixture, zip)).SequenceEqual(other)
                    && lines.Length == 1
                    && lines[0].StartsWith("COMMIT UNARCHIVE REVIEW: ", StringComparison.Ordinal)
                    && lines[0].Contains("another file has the name " + zip)
                    && UnarchiveReviews(fixture).Length == 1
                    && PendingUnarchives(fixture) == 0,
                "An unarchived PDF is never copied beside another ZIP that took the name of its own: "
                    + LoggedMoves(fixture)
            );
        }
    }

    private static string PublicationCsvOf(
        string csv,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        params string[] isolated
    )
    {
        return (string)
            typeof(PortableStorage)
                .GetMethod("PublicationCsvFilenames", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { csv, database, renamed, new HashSet<string>(isolated) });
    }

    // Commit changes the filename and status of a row, and nothing else (PortableCsvBackup.cs): in the columns that the
    // first row names, for the user whose file it is, with the ' that the page puts before a formula.
    private static void RunCsvBackupRows()
    {
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database("robin@example.test"));
        var other = (Dictionary<string, object>)
            ((object[])((Dictionary<string, object>)Json.DeserializeObject(Database("sam@example.test")))["users"])[0];
        other["id"] = "user-2";
        other["artifacts"] = new object[]
        {
            new Dictionary<string, object> { { "kind", "SAAR" }, { "filename", "Old.pdf.zip" } },
        };
        database["users"] = new object[] { ((object[])database["users"])[0], other };
        var renamed = new Dictionary<string, string>
        {
            { "Old.pdf.zip", "New.pdf.zip" },
            { "=Old.pdf.zip", "=New.pdf.zip" },
            { "Old, \"A\".pdf.zip", "-New, \"A\".pdf.zip" },
        };
        string[] isolated = { "GOV\0robin@example.test\0Gone.pdf.zip", "GOV\0Gone.pdf.zip" };
        Func<string, string, string, string> row = (filename, status, email) =>
            PublicationCsvRow("GOV", filename, status, email);
        string sent = PublicationCsvText(
                new[]
                {
                    row("Old.pdf.zip", "Current", "robin@example.test"),
                    row("Old.pdf.zip", "Current", "sam@example.test"),
                    row("Old.pdf.zip", "Overdue", ""),
                    row("'=Old.pdf.zip", "Current", "robin@example.test"),
                    row("Old, \"A\".pdf.zip", "Current", "robin@example.test"),
                    row("Gone.pdf.zip", "Current", "robin@example.test"),
                    row("Gone.pdf.zip", "Current", "sam@example.test"),
                    row("Gone.pdf.zip", "Present (awaiting Close Out)", ""),
                }
            ),
            wanted = PublicationCsvText(
                new[]
                {
                    row("New.pdf.zip", "Current", "robin@example.test"),
                    row("Old.pdf.zip", "Current", "sam@example.test"),
                    row("New.pdf.zip", "Overdue", ""),
                    row("'=New.pdf.zip", "Current", "robin@example.test"),
                    row("'-New, \"A\".pdf.zip", "Current", "robin@example.test"),
                    row("", "Missing", "robin@example.test"),
                    row("Gone.pdf.zip", "Current", "sam@example.test"),
                    row("", "In Progress", ""),
                }
            ),
            written = PublicationCsvOf(sent, database, renamed, isolated);
        Assert(written == wanted, "Commit changes the rows of the CSV backup: " + written + " instead of " + wanted);
        // Any other CSV is kept as it was sent: with no first row, and with a column of the same name twice.
        foreach (
            string unknown in new[]
            {
                row("Old.pdf.zip", "Current", ""),
                sent.Replace("\"Email\"", "\"Filename\""),
                sent.Replace("\"Filename\"", "\"File\""),
                "",
            }
        )
            Assert(
                PublicationCsvOf(unknown, database, renamed, isolated) == unknown,
                "A CSV that has none of the page's columns is kept as it was sent: " + unknown
            );
    }

    // An archive whose name another file has gets a free one at Commit, and so does its row in the CSV backup.
    private static void RunCsvBackupOfRenamedFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "oc-csv");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Csv");
            string source = (string)artifact["path"],
                planned = ArchivePath(fixture, artifact);
            AddSharedFile(fixture, planned, "a file nobody here recorded");
            Queue(fixture, source, planned, "archive", null);
            PointArtifact(artifact, planned);
            Publish(fixture);
            fixture.Storage.FinalizeMappedBackups();
            string csv = File.ReadAllText(
                Path.Combine(
                    fixture.Shared,
                    "System",
                    "backup",
                    "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                )
            );
            Assert(
                csv == PublicationCsv("GOV", Path.GetFileName(ArchivePath(fixture, artifact, "_1"))),
                "The CSV backup has the archive name that Commit gave: " + csv
            );
        }
    }
}
