using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What a Commit that stopped between two writes left (PortableShareMovesStopped.cs). The move sweep stops at the same
// points and finishes in every way (PortableShareMovesSweepTests.cs). The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveStopped(string parent)
    {
        foreach (bool retention in new[] { false, true })
        foreach (
            string stop in new[]
            {
                "manifest-write-before-checksum",
                "manifest-write",
                "publication-manifest-committed",
                "move-retire",
            }
        )
            RunShareMoveStoppedArchiveOpen(parent, stop, retention);
    }

    // A recorded file is archived and dropped from the records, and the Commit stops as it writes them. Another program
    // has the archived file open while the system is opened again, so it cannot be checked then. The move waits: there is
    // no review and no line says that the file was not moved. The next Commit finishes it, with the file in the Archive
    // only. retention: Archive Preflight queued the archive.
    private static void RunShareMoveStoppedArchiveOpen(string parent, string stop, bool retention)
    {
        MoveFixture fixture = NewMoveFixture(parent, "stopped-open-" + stop + (retention ? "-r" : ""));
        using (fixture.Storage)
        {
            Dictionary<string, object> stays = CommitDocument(fixture, "Stays"),
                dropped = CommitDocument(fixture, "Dropped");
            string source = (string)dropped["path"];
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Dictionary<string, object> answer = retention
                ? (Dictionary<string, object>)
                    InvokePrivate(
                        fixture.Storage,
                        "ArchiveRetentionFile",
                        fixture.SystemId,
                        fixture.Shared,
                        SharePath(fixture, source),
                        true,
                        "Permanent SAAR",
                        "Permanent SAAR",
                        true,
                        (Func<string, bool>)(taken => false)
                    )
                : Decode(
                    fixture.Storage.ArchiveEvidence(
                        fixture.SystemId,
                        source,
                        "",
                        false,
                        (string)dropped["sha256"],
                        true,
                        true
                    )
                );
            string archived = (string)answer["archived"];
            fixture.Artifacts.Remove(dropped);
            SaveRecords(fixture);
            StopCommit(fixture, stop);
            using (new FileStream(SharePath(fixture, archived), FileMode.Open, FileAccess.Read, FileShare.None))
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                map.ContainsKey(archived)
                    && MapText(map[archived], "shareSource") == source
                    && ReviewItems(fixture).Length == 0,
                "An archived file that is open while the system is opened after a stop at "
                    + stop
                    + " leaves its move waiting: "
                    + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && !File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes)
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { (string)stays["path"] })
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).Length == 0
                    && !LoggedMoves(fixture).Contains("changed by another Commit"),
                "The next Commit finishes the archive that stopped at "
                    + stop
                    + ", with the file in the Archive only: "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }
}
