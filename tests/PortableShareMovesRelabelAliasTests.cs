using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Relabel through an old name (PortableShareMovesRelabel.cs): an alias of a committed entry is trusted only while no
// file holds that name on the system folder; a stale record of a file whose move waits is chained without the
// published catalog; a Full Rescan run's relabel still uses only the local copy and the catalog. All names and files
// are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveRelabelAlias(string parent)
    {
        RunShareMoveRelabelAliases(parent);
        RunShareMoveRelabelWaitingStale(parent);
        RunShareMoveRelabelFullRescanStale(parent);
    }

    private static string RelabelTarget(string tag)
    {
        return "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName(tag, "GOV");
    }

    // Two relabels P to Q to R in one session leave Q as an alias of the committed entry R. A relabel through Q while Q
    // is not on the system folder moves R. Once another computer has moved the file back to Q, a relabel through Q moves
    // the file at Q, not the map's R, which is gone.
    private static void RunShareMoveRelabelAliases(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel-alias");
        using (fixture.Storage)
        {
            Dictionary<string, object> kept = CommitDocument(fixture, "AliasKept"),
                back = CommitDocument(fixture, "AliasBack");
            foreach (var pair in new[] { Tuple.Create(kept, "AliasKept"), Tuple.Create(back, "AliasBack") })
            {
                Relabel(fixture, (string)pair.Item1["path"], "GOV", RelabeledName(pair.Item2 + "Q", "GOV"), null);
                Relabel(fixture, RelabelTarget(pair.Item2 + "Q"), "GOV", RelabeledName(pair.Item2 + "R", "GOV"), null);
                PointArtifact(pair.Item1, RelabelTarget(pair.Item2 + "R"));
            }
            Dictionary<string, object> first = Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                MoveCount(first, "applied") == 2
                    && Strings(map[RelabelTarget("AliasKeptR")]["aliases"]).Contains(RelabelTarget("AliasKeptQ"))
                    && Strings(map[RelabelTarget("AliasBackR")]["aliases"]).Contains(RelabelTarget("AliasBackQ")),
                "The chained relabels are applied and the committed entries keep Q as an alias: "
                    + MoveLines(first)
                    + " "
                    + Json.Serialize(map)
            );
            Dictionary<string, object> throughAlias = Relabel(
                fixture,
                RelabelTarget("AliasKeptQ"),
                "GOV",
                RelabeledName("AliasKeptX", "GOV"),
                (string)kept["sha256"]
            );
            File.Move(SharePath(fixture, RelabelTarget("AliasBackR")), SharePath(fixture, RelabelTarget("AliasBackQ")));
            Dictionary<string, object> movedBack = Relabel(
                fixture,
                RelabelTarget("AliasBackQ"),
                "GOV",
                RelabeledName("AliasBackX", "GOV"),
                (string)back["sha256"]
            );
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(throughAlias["queued"], true)
                    && (string)map[RelabelTarget("AliasKeptX")]["shareSource"] == RelabelTarget("AliasKeptR")
                    && Equals(movedBack["queued"], true)
                    && (string)map[RelabelTarget("AliasBackX")]["shareSource"] == RelabelTarget("AliasBackQ"),
                "A relabel through an alias moves the map's file unless the alias names a file on the system folder: "
                    + Json.Serialize(new object[] { throughAlias, movedBack })
            );
            PointArtifact(kept, RelabelTarget("AliasKeptX"));
            PointArtifact(back, RelabelTarget("AliasBackX"));
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && File.Exists(SharePath(fixture, RelabelTarget("AliasKeptX")))
                    && !File.Exists(SharePath(fixture, RelabelTarget("AliasKeptR")))
                    && File.Exists(SharePath(fixture, RelabelTarget("AliasBackX")))
                    && !File.Exists(SharePath(fixture, RelabelTarget("AliasBackQ")))
                    && ReadOnlyPaths(fixture)
                        .OrderBy(path => path, StringComparer.Ordinal)
                        .SequenceEqual(new[] { RelabelTarget("AliasBackX"), RelabelTarget("AliasKeptX") }),
                "Commit moves both files to X and the records name X: " + MoveLines(result)
            );
        }
    }

    // A record names an older path X of a file whose relabel P to Q waits. The relabel of X back to P's name finds the
    // waiting move in the ledger, without the published catalog, and cancels it.
    private static void RunShareMoveRelabelWaitingStale(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel-waiting-stale");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "WaitStale");
            string source = (string)artifact["path"],
                sha256 = (string)artifact["sha256"];
            Relabel(fixture, source, "GOV", RelabeledName("WaitStaleQ", "GOV"), sha256);
            Dictionary<string, object> answer = null;
            string[] touches = Touches(
                () => answer = Relabel(fixture, DocumentPath("WaitStaleOld"), "GOV", Path.GetFileName(source), sha256),
                fixture.Shared
            );
            Assert(
                answer.ContainsKey("cancelled")
                    && (string)answer["path"] == source
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && !touches.Any(touch =>
                        touch.Contains(Path.DirectorySeparatorChar + "System" + Path.DirectorySeparatorChar)
                    ),
                "A stale record of a file whose move waits is chained through the ledger, not the catalog: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(answer)
            );
        }
    }

    // Inside a Full Rescan run the relabel moves at once and never trusts the map's path: a stale record whose map path
    // is gone from the system folder is reported missing, as before PR 8d.
    private static void RunShareMoveRelabelFullRescanStale(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel-rescan-stale");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "RescanStale");
            string source = (string)artifact["path"];
            File.Move(SharePath(fixture, source), SharePath(fixture, DocumentPath("RescanStaleMoved")));
            Dictionary<string, object> answer = null;
            string failure = RefusalMessage(() =>
                answer = Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        DocumentPath("RescanStaleOld"),
                        "GOV",
                        "DoD Cyber Cert",
                        RelabeledName("RescanStaleNew", "GOV"),
                        (string)artifact["sha256"],
                        true
                    )
                )
            );
            Assert(
                answer != null && Equals(answer["missing"], true),
                "A Full Rescan run's relabel of a stale record reads no map path: " + failure + Json.Serialize(answer)
            );
        }
    }
}
