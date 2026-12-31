using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;

// Files of a Commit that do not depend on each other are written at the same time: up to three, each of which can take
// many seconds on a slow file server. Only the part between the Documents and the records file does this:
//
//   receipts   the list of added files: its sections, the list, its checksum, one after another
//   sections   the records sections, one after another
//   Commit     the thread of the Commit goes on with the SAAR copies, the audit lines, the journal of the records write
//              and the copy of the records that are replaced, in their old order
//
// None of them reads or names what another one writes. Before the records file is replaced, every one of them must have
// ended, with each file read back and compared (AtomicWrite), and Full Access is asked for once more. So a stop or a
// failure of any of them leaves the records of before in use:
//   receipts   as a stop at the same file always left them; the next Commit finds what fits (PortableReceiptList.cs).
//   sections   files that no records name; the next Commit uses them, or the next one that ends removes them.
//   journal    it names the records in place as those of before, so the next one to finish journals only removes it.
//              That is all any release does with it, as the records file was not touched.
//
// The order is as before when a Document failed (the receipts of the good ones are written, then the Commit stops), when
// the records are in the system folder already, for a save or restore outside a Commit, and with the switch off.
//
// A second thread must not call anything that takes RootLock, which this Commit holds, or mapGate, and it reaches no
// stop point: FailAfter runs on the thread of the Commit, after the others have ended.
internal sealed partial class PortableStorage
{
    // The switch. Set to false, a Commit writes every file one after another again. No const: with false the compiler
    // would refuse the code that is then never reached.
    private static readonly bool CommitSideBySideReleased = true;

    // Tests only: runs the switched-off path with the switch on.
    internal static bool CommitSideBySideDisabledForTests { get; set; }

    private sealed class CommitBeside : IDisposable
    {
        private sealed class Work
        {
            // The step of the Commit times that waits for it.
            internal string Step;
            internal Action[] Files;
            internal int Next;

            // The stop point between the last two files, which belong together; null when no two do.
            internal string StopPoint;
            internal volatile bool Stop;
            internal volatile bool Failed;
            internal ExceptionDispatchInfo Error;
            internal CommitTimes Times;
            internal long Ticks;
            internal Thread Thread;

            internal bool AtLastOfTwo
            {
                get { return StopPoint != null && Next == Files.Length - 1; }
            }
        }

        // The one of the Commit on this thread.
        [ThreadStatic]
        private static CommitBeside current;

        private readonly Action requireLease;
        private readonly List<Work> works = new List<Work>();

        private CommitBeside(Action requireLease)
        {
            this.requireLease = requireLease;
        }

        // Null when everything is to be written one after another.
        internal static CommitBeside Open(bool allowed, Action requireLease)
        {
            return CommitSideBySideReleased && !CommitSideBySideDisabledForTests && allowed
                ? current = new CommitBeside(requireLease)
                : null;
        }

        // Writes files, in their order, on a thread of their own.
        internal void Start(string step, List<Action> files, string stopPoint)
        {
            if (files.Count == 0)
                return;
            var work = new Work
            {
                Step = step,
                Files = files.ToArray(),
                StopPoint = stopPoint,
                Times = commitTimes == null ? null : commitTimes.ForHelper(),
            };
            work.Thread = new Thread(() => Run(work)) { IsBackground = true, Name = "R.A.P.T.O.R. Commit " + step };
            work.Thread.Start();
            works.Add(work);
        }

        private static void Run(Work work)
        {
            long from = Stopwatch.GetTimestamp();
            commitTimes = work.Times;
            try
            {
                for (; work.Next < work.Files.Length; work.Next++)
                {
                    // A test asked for the stop point here: the thread of the Commit reaches it and writes the last file.
                    if (work.AtLastOfTwo ? StopPointAsked(work.StopPoint) : work.Stop)
                        return;
                    work.Files[work.Next]();
                }
            }
            catch (Exception error)
            {
                // Thrown again, as it is, on the thread of the Commit.
                work.Error = ExceptionDispatchInfo.Capture(error);
                work.Failed = true;
            }
            finally
            {
                commitTimes = null;
                work.Ticks = Stopwatch.GetTimestamp() - from;
            }
        }

        private static void Ended(Work work)
        {
            work.Thread.Join();
            if (commitTimes != null)
                commitTimes.AddHelper(work.Step, work.Times, work.Ticks);
        }

        // Waits for every file and throws the first error, in the order a Commit without this would meet them.
        internal void Join()
        {
            while (works.Count > 0)
            {
                Work work = works[0];
                string step = CommitStep(work.Step);
                Ended(work);
                works.RemoveAt(0);
                if (work.Error != null)
                    work.Error.Throw();
                if (work.AtLastOfTwo)
                {
                    FailAfter(work.StopPoint);
                    work.Files[work.Next]();
                }
                CommitStep(step);
            }
        }

        // Before more is written: the error of one that failed already.
        internal void ThrowIfFailed()
        {
            if (works.Exists(work => work.Failed))
                Join();
        }

        // The last step before the records file. When it fails, the journal of the write goes: nothing was written.
        // Left behind, it would stop every save once another computer had saved. The error of the Commit counts, not
        // that of the removal.
        internal void JoinBeforeRecords(string journal)
        {
            try
            {
                Join();
                requireLease();
            }
            catch
            {
                try
                {
                    CompleteTransaction(journal);
                }
                catch (Exception) { }
                throw;
            }
        }

        // Full Access is gone: no other file is begun. The list of added files still gets its checksum when the list
        // itself was written, as one without the other would have to be checked file by file.
        internal static void LeaseLost()
        {
            if (current != null)
                foreach (Work work in current.works)
                    work.Stop = true;
        }

        // A stop point on the thread of the Commit: the others end first, so a test finds the same files every time.
        internal static void JoinForStopPoint()
        {
            if (current != null)
                current.Join();
        }

        // No thread is left behind. After an error of the Commit the receipts are finished, as they were before anything
        // could follow them, and no other section is begun. Errors in here are dropped: the next run meets them again.
        public void Dispose()
        {
            current = null;
            foreach (Work work in works)
                work.Stop |= work.StopPoint == null;
            foreach (Work work in works)
            {
                Ended(work);
                if (work.Error == null && work.AtLastOfTwo)
                    try
                    {
                        work.Files[work.Next]();
                    }
                    catch (Exception) { }
            }
            works.Clear();
        }
    }

    private static bool StopPointAsked(string stage)
    {
        return StageReachedForTests != null || String.Equals(FailAfterStageForTests, stage, StringComparison.Ordinal);
    }

    // The sections, the list and its checksum, in this order: beside the rest of the Commit, or before it.
    private void WriteReceiptFiles(
        string directory,
        ReceiptList list,
        Dictionary<string, Dictionary<string, Dictionary<string, object>>> sections,
        CommitBeside beside
    )
    {
        var files = new List<Action>();
        foreach (var item in sections)
        {
            var section = item;
            files.Add(() =>
                list.References[section.Key] = WritePublishedEvidenceShard(directory, section.Key, section.Value)
            );
        }
        byte[] written = null;
        files.Add(() => written = WritePublishedEvidenceCatalog(directory, list.References));
        files.Add(() => WritePublishedEvidenceChecksum(directory, written));
        if (beside != null)
        {
            beside.Start("receipts", files, "receipt-list-before-checksum");
            return;
        }
        for (int index = 0; index < files.Count; index++)
        {
            if (index == files.Count - 1)
                FailAfter("receipt-list-before-checksum");
            files[index]();
        }
    }
}
