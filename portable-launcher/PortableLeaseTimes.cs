using System;
using System.Collections.Generic;

// Start-up, step 1: how long each stage of taking Full Access took, for the lease-acquire answer, and which way the lock
// record was put in place. It only measures: no operation, check, retry or error of the lock is added, moved or left out
// for it.
//
// The page shows the total as it saw it, from its request until Full Access was given. These stages are part of that
// total and do not add up to it. The rest is the request and the answer between the page and the launcher, waits for
// the launcher's own locks after the handler began, the waits between two tries of the fence write (writeAttempt tells
// that there were any), saving the folder mapping and the operation receipt on this computer, and for a take-over the
// refused first request, the operator's questions and answers, and the take-over's audit line, notice and marker delete.
internal sealed partial class PortableStorage
{
    // The acquire this thread is timing, set by LeaseAcquireJson alone, and the same recorder again while the fence
    // itself is written. AtomicWrite is shared by every write in the launcher: for every other write, on this thread
    // (the audit line and notice of a take-over, the folder mapping) or on another one, fenceWriteTimes is null.
    [ThreadStatic]
    private static LeaseTimes leaseTimes;

    [ThreadStatic]
    private static LeaseTimes fenceWriteTimes;

    private sealed class LeaseTimes
    {
        // preparation: this launcher's work on the request before the handler, with the check for an earlier answer to
        //   the same request and, on first use, the local folder's permissions. A wait for the system's own lock in the
        //   launcher is inside it.
        // open: opening the lock file, the first contact with the system folder.
        // marker: reading the Commit pending marker.
        // readRecord: reading the lock record (the fence) of the session before.
        // write: making sure the System folder exists and writing the new record to a temporary file.
        // replace: putting that file in the record's place: the rename (PortableLeaseFenceRename.cs), and when it failed
        //   the read that made sure, the Windows replace, and the copy fallback and its own check when it ran.
        // readBack: reading the new record and comparing it.
        // tidyUp: removing the previous record's copy and the temporary file.
        // lockDetails: writing who holds the lock into the lock file.
        private readonly StageClock clock = new StageClock(
            "preparation",
            "open",
            "marker",
            "readRecord",
            "write",
            "replace",
            "readBack",
            "tidyUp",
            "lockDetails"
        );
        private string running;
        internal int WriteAttempt;
        internal bool CopyFallback;

        // How the record was put in place by the step that did it last, and the Windows error of a rename that failed.
        internal string PlacedBy;
        internal int RenameError;
        internal bool Complete;

        // requestStart is the Stopwatch time at which the launcher began this request; 0 when it is not known.
        internal LeaseTimes(long requestStart)
        {
            if (requestStart > 0)
                clock.Add(
                    "preparation",
                    (long)(
                        (System.Diagnostics.Stopwatch.GetTimestamp() - requestStart)
                        * 1000.0
                        / System.Diagnostics.Stopwatch.Frequency
                    )
                );
        }

        // Ends the running stage and starts another; null starts none, so the time until the next one is in no stage.
        internal void Begin(string stage)
        {
            if (running == null)
                clock.Skip();
            else
                clock.End(running);
            running = stage;
        }

        internal Dictionary<string, object> Stages
        {
            get { return clock.Stages; }
        }
    }

    // TryAcquireLease with its stages timed.
    private LeaseAcquireOutcome TryAcquireLeaseTimed(
        string systemId,
        string sessionId,
        PendingPublicationTakeover takeover,
        LeaseTimes times,
        out PendingPublicationMarker marker
    )
    {
        leaseTimes = times;
        try
        {
            return TryAcquireLease(systemId, sessionId, takeover, out marker);
        }
        finally
        {
            leaseTimes = null;
        }
    }

    private static void LeaseStage(string stage)
    {
        if (leaseTimes != null)
            leaseTimes.Begin(stage);
    }

    // The lock is taken: only then are the stages complete and sent.
    private static void LeaseStagesComplete()
    {
        if (leaseTimes == null)
            return;
        leaseTimes.Begin(null);
        leaseTimes.Complete = true;
    }

    // The fence write: the only one that tries a rename first, and the only one that is timed, while an acquire is.
    private static void WriteLeaseFence(string path, byte[] bytes)
    {
        fenceWriteTimes = leaseTimes;
        try
        {
            WriteAndVerify(path, bytes, true);
        }
        finally
        {
            fenceWriteTimes = null;
        }
    }

    // Asked before each try puts the record in place, and throws when it must not (WithdrawLeftCommit alone sets it).
    [ThreadStatic]
    private static Action beforeFencePlaced;

    // Called by WriteAndVerify; for any write but a timed fence write only a Commit's own times are told
    // (PortableCommitTimes.cs). A try that fails ends its running stage, so the wait before the next try is in no stage.
    private static void FenceWriteStage(string stage)
    {
        if (stage == "replace" && beforeFencePlaced != null)
            beforeFencePlaced();
        CommitFileStage(stage);
        if (fenceWriteTimes != null)
            fenceWriteTimes.Begin(stage);
    }

    private static void FenceWriteAttempt(int attempt)
    {
        CommitFileStage("write");
        if (fenceWriteTimes == null)
            return;
        fenceWriteTimes.Begin("write");
        fenceWriteTimes.WriteAttempt = attempt;
    }

    // Called after the step that put the record in place, never before it.
    private static void FencePlaced(string way)
    {
        if (way == "move")
            CommitFileStage("new");
        if (fenceWriteTimes != null)
            fenceWriteTimes.PlacedBy = way;
    }

    private static void FenceRenameRefused(int error)
    {
        if (fenceWriteTimes != null)
            fenceWriteTimes.RenameError = error;
    }

    private static void FenceCopyFallback()
    {
        if (fenceWriteTimes != null)
            fenceWriteTimes.CopyFallback = true;
    }

    // The optional fields of a lease-acquire answer that took the lock. Nothing is added when this session held Full
    // Access already: the lock was then not taken again. writeAttempt is sent when the fence needed more than one try,
    // copyFallback when the copy fallback ran in any try. placedBy is the way that put the record in place in the end:
    // rename, replace, copy, or move when no record was there to replace; renameError is the Windows error of a rename
    // that failed.
    private string LeaseTimesFields(LeaseTimes times)
    {
        if (!times.Complete)
            return "";
        return ",\"stageMilliseconds\":"
            + json.Serialize(times.Stages)
            + (
                times.WriteAttempt > 1
                    ? ",\"writeAttempt\":"
                        + times.WriteAttempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : ""
            )
            + (times.CopyFallback ? ",\"copyFallback\":true" : "")
            + ",\"placedBy\":\""
            + times.PlacedBy
            + "\""
            + (
                times.RenameError != 0
                    ? ",\"renameError\":"
                        + times.RenameError.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : ""
            );
    }

    // The text the operation receipt keeps: a lease-acquire answer without its times, which LeaseAcquireJson puts last.
    // lease-acquire does not wait in the system's queue, so when the page sends a slow request again under the same
    // operation id, both can run to the end. The second finds Full Access held and has no times, and a receipt refuses
    // two different answers for one id: with the times in it, one of the two requests would fail for them alone.
    internal static string ReceiptText(string action, string response)
    {
        if (response == null || !String.Equals(action, "lease-acquire", StringComparison.Ordinal))
            return response;
        int times = response.LastIndexOf(",\"stageMilliseconds\":", StringComparison.Ordinal);
        return times < 0 ? response : response.Substring(0, times) + "}";
    }
}
