using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// The note of the late copies in the background Commit's job file (PortableCommitLate.cs writes the copies and has the
// whole order), and which journal of the system folder belongs to them.
internal sealed partial class PortableStorage
{
    // In the job file: the copies still to do. An earlier release ignores it.
    internal sealed class CommitLateCopies
    {
        public bool Heads;
        public bool Backup;
        public bool Csv;

        // The file name of the journal that stays until the heads are done, or "".
        public string Journal = "";

        // "", "failed" or "lost", and whether the audit line about it is written.
        public string Problem = "";
        public bool Told;
    }

    private static Dictionary<string, object> LateCopiesHeader(CommitLateCopies late)
    {
        return late == null
            ? null
            : new Dictionary<string, object>
            {
                { "heads", late.Heads },
                { "backup", late.Backup },
                { "csv", late.Csv },
                { "journal", late.Journal },
                { "problem", late.Problem },
                { "told", late.Told },
            };
    }

    private static CommitLateCopies ParseLateCopies(Dictionary<string, object> header)
    {
        object value;
        if (!header.TryGetValue("lateCopies", out value) || value == null)
            return null;
        Dictionary<string, object> late = ObjectDictionary(value);
        return new CommitLateCopies
        {
            Heads = CommitJobBool(late, "heads"),
            Backup = CommitJobBool(late, "backup"),
            Csv = CommitJobBool(late, "csv"),
            Journal = CommitJobText(late, "journal"),
            Problem = CommitJobText(late, "problem"),
            Told = CommitJobBool(late, "told"),
        };
    }

    private static void ValidateLateCopies(CommitLateCopies late)
    {
        if (late == null)
            return;
        string name = late.Journal;
        if (
            name.Length > 0
            && (
                name.Length > 100
                || Path.GetFileName(name) != name
                || !name.StartsWith("transaction-", StringComparison.Ordinal)
                || !name.EndsWith(".json", StringComparison.Ordinal)
            )
        )
            throw new InvalidDataException("The journal the job names is invalid.");
        if (late.Problem != "" && late.Problem != "failed" && late.Problem != "lost")
            throw new InvalidDataException("The state of the job's late copies is not recognized.");
    }

    // What PublishWorkspace calls for a background Commit once the records are written: NoteLateCopies for its job.
    private delegate void LateCopiesNote(Dictionary<string, object> database, string csv, bool heads, bool backup);

    private bool IsLateJournal(string path)
    {
        LateStage stage = lateStage;
        return stage != null
            && String.Equals(Path.GetFileName(path), stage.Journal, StringComparison.OrdinalIgnoreCase);
    }

    private bool LateCopiesRun(string systemId)
    {
        LateStage stage = lateStage;
        return stage != null && String.Equals(stage.SystemId, systemId, StringComparison.Ordinal);
    }

    // SaveManifest for a job, under RootLock, in place of the heads: they come later, and the journal stays.
    private void LeaveHeadsForLater(string journal, CatalogRecoveryHead previous, HashSet<string> sections)
    {
        lateStage = new LateStage
        {
            Journal = Path.GetFileName(journal),
            Previous = previous,
            Sections = sections,
            Wrote = true,
        };
    }

    // Step 2. database and csv are the request as published. The note only grows: a run after a stop finds its records
    // committed or unchanged, which says nothing of the copies the run before still had to do.
    private void NoteLateCopies(CommitJob job, Dictionary<string, object> database, string csv, bool heads, bool backup)
    {
        CommitLateCopies late = job.LateCopies ?? new CommitLateCopies();
        if (heads)
        {
            late.Heads = true;
            late.Journal = lateStage.Journal;
        }
        late.Backup |= backup;
        late.Csv = true;
        job.Envelope = Encoding.UTF8.GetBytes(
            json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
        );
        job.RequestedStateHash = StateHash(database);
        job.LateCopies = late;
        SaveCommitJob(job);
        FailAfter("after-records-noted");
    }
}
