using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Background Commit, BG-3, in the tray app: the commit-start and commit-status routes, the request gate, the Exit
// path, the tray tooltip, balloons and menu. CommitJobRunner (PortableCommitJobRunner.cs) runs the job;
// EvaluateLifecycle counts a pending job as storage work and as an operation (Program.cs). Every part waits on
// PortableStorage.BackgroundCommitEnabled (PortableCommitJobWorker.cs): with it off no job can start, so the gate, the
// tray additions and the Exit question are never reached.
internal sealed partial class TrackerContext
{
    private const string CommitJobExitQuestion =
        "Publishing is not finished. Exit anyway?\n\nR.A.P.T.O.R. stops the Commit at the next safe point and resumes it the next time you open R.A.P.T.O.R. on this computer. If another operator opens Full Access for this system first, the Commit stops and your changes stay in the local copy.";
    private const string CommitJobLateExitQuestion =
        "The records are in the system folder, but R.A.P.T.O.R. is still finishing the Commit. Exit anyway?\n\nR.A.P.T.O.R. stops at the next safe point and finishes the Commit the next time you open R.A.P.T.O.R. on this computer. If another operator opens Full Access for this system first, the backup of this Commit may be missing.";
    private readonly object commitJobRunnerGate = new object();
    private CommitJobRunner commitJobRunner;
    private System.Threading.Timer commitJobTrayTimer;

    private CommitJobRunner CommitJobs
    {
        get
        {
            lock (commitJobRunnerGate)
            {
                if (commitJobRunner == null)
                    commitJobRunner = new CommitJobRunner(storage)
                    {
                        Notify = ShowCommitJobNotice,
                        SystemName = CommitJobSystemName,
                        SessionWantsLease = SessionInFullAccess,
                    };
                return commitJobRunner;
            }
        }
    }

    // True while a background Commit is pending on this computer: running, waiting to retry or paused.
    private bool CommitJobActive
    {
        get { return CommitJobs.Active; }
    }

    // EvaluateLifecycle's busy test: storage requests, a long page operation, or a pending background Commit. While
    // it is true, leases are not expired, no browser-closed or idle shutdown starts, and a shutdown already requested
    // (Log Off, Exit) neither finalizes nor exits.
    internal static bool LifecycleBusy(int activeStorageRequests, bool longOperationActive, bool commitJobActive)
    {
        return activeStorageRequests > 0 || longOperationActive || commitJobActive;
    }

    // At a shutdown the backups that wait are tried again while they fail, and R.A.P.T.O.R. closes without them once they
    // have failed for as long as a shutdown may wait. A folder that cannot be written must not keep it open for good; the
    // records are in the system folder, and the warning and the audit line of the Commit told of the missing backup.
    // Under lifecycleGate, as all of the following. finalizationFailing: how long the tries have failed, or null.
    private DateTime finalizationTriedUtc;
    private TimeSpan? finalizationFailing;

    // Changes with each shutdown whose tries begin anew. A try still running from before then counts for nothing.
    private int finalizationShutdown;

    private bool FinalizationDue
    {
        get { return LauncherPolicy.FinalizationDue(shutdownFinalizationAttempts, SinceFinalizationTry()); }
    }

    // Returns the shutdown that the try is for.
    private int BeginFinalizationTry()
    {
        shutdownFinalizationActive = true;
        shutdownFinalizationAttempts++;
        return finalizationShutdown;
    }

    // Whatever the clock was set to meanwhile.
    private TimeSpan SinceFinalizationTry()
    {
        return (DateTime.UtcNow - finalizationTriedUtc).Duration();
    }

    // A shutdown was cancelled, or another begins: what waits by then must be tried.
    private void ForgetFinalization()
    {
        finalizationShutdown++;
        shutdownFinalizationComplete = false;
        shutdownFinalizationAttempts = 0;
        finalizationFailing = null;
    }

    // RequestShutdown. Log Off or Exit after the browser was closed, or after an idle hour, begins anew. A closed window
    // or an Exit during Log Off does not, so that the time a shutdown may wait is not counted from the start again.
    private void ForgetFinalizationFor(string reason)
    {
        if (reason != shutdownReason && (shutdownReason == null || !shutdownReason.StartsWith("operator-")))
            ForgetFinalization();
    }

    // One try ended. True when the shutdown may go on. A try and the wait before it count for a minute at most, so that
    // a computer that slept in between still tries for a while after it wakes.
    private bool FinalizationEnded(bool completed)
    {
        TimeSpan since = SinceFinalizationTry(),
            most = TimeSpan.FromMinutes(1);
        finalizationTriedUtc = DateTime.UtcNow;
        if (completed)
        {
            finalizationFailing = null;
            return true;
        }
        finalizationFailing = finalizationFailing.HasValue
            ? finalizationFailing + (since < most ? since : most)
            : TimeSpan.Zero;
        if (finalizationFailing < ForcedShutdownLimit(shutdownReason))
            return false;
        Program.WriteLocalError(
            "Closing without a waiting backup",
            new IOException("The backup could not be written.")
        );
        return true;
    }

    private bool SessionInFullAccess()
    {
        lock (sessionGate)
            return String.Equals(sessionAccessMode, "full", StringComparison.Ordinal);
    }

    private string CommitJobSystemName(string systemId)
    {
        try
        {
            return storage.FolderName(systemId);
        }
        catch
        {
            return systemId;
        }
    }

    // The request gate in front of the per-system queue (LauncherPolicy.CommitJobRefusal). True when it answered.
    private async Task<bool> RefuseForCommitJob(
        NetworkStream stream,
        string systemId,
        string action,
        string method,
        string leaseSession = null,
        string target = null
    )
    {
        string refusal = CommitJobRefusalNow(systemId, action, method, leaseSession, target);
        if (refusal == null)
            return false;
        await Respond(stream, 409, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal), false, "no-store");
        return true;
    }

    // POST commit-start, run inside the system's queue slot after the lease was checked against the fence: S0 saves
    // the {database, csv} request as the job, S1 hands the page's lease to it, and the runner takes over. The page's
    // lease-renew then answers false, which the page reads as handed off. With keep=1 (Commit Session) the job hands
    // the lease back to the page session when it completes; otherwise (Log Off) it releases it.
    // Refusals answered before any job existed carry the refusal mark (CommitStartConflictException); the page then
    // commits in the foreground. Any other exception is a plain 400, after which the page cannot know the job state.
    private string StartCommitJob(string systemId, byte[] body, string leaseSession, string target, long requestStart)
    {
        if (!PortableStorage.BackgroundCommitEnabled)
            throw new CommitStartConflictException(LauncherPolicy.CommitStartOffMessage);
        // The version gate (D9), checked again: the page asks only after workspace-status offered background Commit,
        // so this refuses only when the local copy of the records file changed or could not be read in between.
        if (!storage.BackgroundCommitOffered(systemId))
            throw new CommitStartConflictException(LauncherPolicy.BackgroundCommitNotOfferedMessage);
        // Offline Files (BG-6, PortableCommitJobOfflineFiles.cs): asked here with the folder opened, since workspace-status
        // reads only the last answer. Once refused, workspace-status stops offering background Commit for 10 minutes.
        string offline = storage.OfflineFilesRefusal(systemId, true);
        if (offline != null)
            throw new CommitStartConflictException(
                LauncherPolicy.CommitStartRefusedPrefix + offline + " R.A.P.T.O.R. commits in the foreground instead."
            );
        PortableStorage.CommitJobLoadResult existing = storage.LoadCommitJob(systemId);
        if (existing.Status == PortableStorage.CommitJobLoadStatus.Unreadable)
            throw new CommitStartConflictException(
                LauncherPolicy.CommitStartRefusedPrefix
                    + "a saved background Commit on this computer could not be read, so a new one was not started. R.A.P.T.O.R. commits in the foreground instead. "
                    + existing.Reason
            );
        // A saved job still pending (not driven yet, for example before the startup resume): 409 Commit in progress,
        // never a refusal, so the page does not publish over it.
        if (
            existing.Status == PortableStorage.CommitJobLoadStatus.Loaded
            && !CommitJobRunner.IsTerminal(existing.Job.Phase)
        )
            throw new CommitStartConflictException(LauncherPolicy.CommitInProgressMessage);
        PortableStorage.CommitJob job;
        try
        {
            job = storage.CreateCommitJob(systemId, body);
        }
        catch
        {
            RequireNoLeftCommitJobAtStart(systemId);
            throw;
        }
        if (!storage.HandOffLeaseToCommitJob(systemId, leaseSession, job))
        {
            // The hand-over deleted the job file. A file it could not delete is no marked refusal: the page must not
            // commit in the foreground beside it, and every change is refused until it is gone.
            RequireNoLeftCommitJobAtStart(systemId);
            throw new CommitStartConflictException(
                LauncherPolicy.CommitStartRefusedPrefix
                    + "Full Access could not be handed to it. R.A.P.T.O.R. commits in the foreground instead."
            );
        }
        CommitJobs.Start(
            systemId,
            job.JobId,
            job.MappedPath,
            false,
            OptionalQueryValue(target, "keep") == "1" ? leaseSession : null,
            commitRequestStart: requestStart
        );
        return "{\"accepted\":true,\"handedOff\":true,\"jobId\":\"" + Json(job.JobId) + "\"}";
    }

    // After a storage request succeeded: its operation receipt (operationId null for none) and the end of its recovery
    // run. For commit-start the job already holds the lease and runs, so a write that fails here is logged and the
    // answer stays 202: it must not read as a commit-start that did not happen. Other actions throw as before.
    private void RecordStorageSuccess(
        string systemId,
        string action,
        string operationId,
        string requestSha256,
        string response,
        string recoveryRunId
    )
    {
        bool started = String.Equals(action, "commit-start", StringComparison.Ordinal);
        try
        {
            if (!String.IsNullOrWhiteSpace(operationId))
                storage.SaveOperationReceipt(
                    systemId,
                    operationId,
                    action,
                    requestSha256,
                    PortableStorage.ReceiptText(action, response)
                );
        }
        catch (Exception error)
        {
            if (!started)
                throw;
            Program.WriteLocalError("Background Commit started; its operation receipt was not saved", error);
        }
        try
        {
            if (!String.IsNullOrWhiteSpace(recoveryRunId))
                storage.CompleteRecoveryOperation(systemId, recoveryRunId, action);
        }
        catch (Exception error)
        {
            if (!started)
                throw;
            Program.WriteLocalError("Background Commit started; its recovery record was not completed", error);
        }
    }

    // Adds "Commit status" and "Retry now" to the tray menu (shown only while a job is pending), then resumes a job
    // left for the mapped system.
    private void StartCommitJobs(ContextMenuStrip menu)
    {
        var status = new ToolStripMenuItem(
            "Commit status",
            null,
            delegate
            {
                MessageBox.Show(
                    CommitJobs.StatusText(),
                    "R.A.P.T.O.R. Commit Status",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                );
            }
        )
        {
            Visible = false,
        };
        var retry = new ToolStripMenuItem(
            "Retry now",
            null,
            delegate
            {
                CommitJobs.RetryNow();
            }
        )
        {
            Visible = false,
        };
        menu.Items.Add(status);
        menu.Items.Add(retry);
        menu.Opening += delegate
        {
            bool pending = CommitJobActive;
            status.Visible = pending;
            retry.Visible = pending;
        };
        Task.Run(
            delegate
            {
                try
                {
                    CommitJobs.ResumeAtStartup();
                }
                catch (Exception error)
                {
                    Program.WriteLocalError("Background Commit resume at startup", error);
                }
            }
        );
    }

    // Tray Exit. With no job pending it is the usual operator exit. During a job (D7) it asks first, then stops the
    // job at its next safe point and releases the lease before the shutdown begins, so the exit watchdog in
    // ExitThreadCore starts only after that.
    private void ExitFromTray()
    {
        if (!CommitJobActive)
        {
            RequestShutdown("operator-exit");
            return;
        }
        if (
            MessageBox.Show(
                CommitJobs.EditingReleased ? CommitJobLateExitQuestion + CommitJobNewEditsExitText
                    : CommitJobs.RecordsPublished ? CommitJobLateExitQuestion
                    : CommitJobExitQuestion,
                "R.A.P.T.O.R.",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2
            ) != DialogResult.Yes
        )
            return;
        ShowCommitJobNotice("Stopping the Commit at the next safe point, then closing.", false);
        Task.Run(
            delegate
            {
                StopCommitJobForExit();
            }
        );
    }

    private void StopCommitJobForExit()
    {
        CommitJobs.StopAtCheckpoint(Timeout.InfiniteTimeSpan);
        RequestShutdown("operator-exit");
    }

    private void ShowCommitJobNotice(string message, bool warning)
    {
        if (tray == null || dispatcher == null)
            return;
        bool pending = CommitJobActive;
        lock (commitJobRunnerGate)
        {
            if (pending && commitJobTrayTimer == null)
                commitJobTrayTimer = new System.Threading.Timer(
                    delegate
                    {
                        ShowCommitJobNotice(null, false);
                    },
                    null,
                    2000,
                    2000
                );
            else if (!pending && commitJobTrayTimer != null)
            {
                commitJobTrayTimer.Dispose();
                commitJobTrayTimer = null;
            }
        }
        string text = CommitJobs.TrayText();
        try
        {
            dispatcher.BeginInvoke(
                new Action(
                    delegate
                    {
                        tray.Text = text;
                        // The sign-out block reason follows the job (BG-6, PortableCommitJobSession.cs).
                        UpdateShutdownBlock();
                        if (message != null)
                            tray.ShowBalloonTip(
                                10000,
                                "R.A.P.T.O.R.",
                                message,
                                warning ? ToolTipIcon.Warning : ToolTipIcon.Info
                            );
                    }
                )
            );
        }
        // The tray is closing.
        catch (InvalidOperationException) { }
    }
}

// A commit-start answer given before any job state existed: a refusal (its message starts with
// LauncherPolicy.CommitStartRefusedPrefix) or a saved job still pending (Commit in progress). The storage catch-all in
// Program.cs answers it 409 with the message as it is; every other commit-start failure stays a plain 400.
internal sealed class CommitStartConflictException : Exception
{
    internal CommitStartConflictException(string message)
        : base(message) { }
}
