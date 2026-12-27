using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Commits that stopped, or whose request is older than a file move, and what they left behind (the launcher files are
// named at each case). The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunOlderCommits(string parent)
    {
        RunUnarchiveAnotherZip(parent);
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
}
