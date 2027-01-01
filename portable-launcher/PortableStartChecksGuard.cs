using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

// How a request other than Commit waits for the start-up checks of its system folder (PortableStartChecks.cs).
//
// Most requests that change the system folder are refused before their handler runs (RefuseForStartChecks). The handlers
// that move, rename or extract a Document queue the change for Commit, so they run while the checks are pending. The
// few files they cannot queue, such as one in an older folder layout, they change in the system folder at once. For
// those the handler refuses itself, before its first write there (RecoverTransactionsForChange). The page gets the same
// 409 and the same text both ways; a batch keeps the text as the result of that one file.
//
// Here too: the request for a complete check at the next start, made when damage was found outside the stages.
internal sealed partial class PortableStorage
{
    /// <summary>
    /// Completes an interrupted storage transaction before a handler changes a file under root. When root is the system
    /// folder and its start-up checks have not passed, throws the refusal instead and writes nothing.
    /// </summary>
    private void RecoverTransactionsForChange(string systemId, string root)
    {
        string refusal = IsLocalWorkspaceRoot(systemId, root) ? null : StartChecksRefusalText(systemId);
        if (refusal != null)
            throw new StartChecksRefusedException(refusal);
        RecoverTransactions(root);
    }

    /// <summary>
    /// Ends the recovery record of a request its handler refused. The request changed nothing, so there is nothing to
    /// recover and nothing for the Recovery Center to list.
    /// </summary>
    internal void EndRefusedOperation(string systemId, string runId, string action, Exception refusal)
    {
        if (!String.IsNullOrWhiteSpace(runId))
            UpdateRecoveryOperation(systemId, runId, action, "failed", "refused", refusal.Message, false, null, null);
    }

    // Damage was found by the complete check, or by the check of the records that every Commit makes. The next start
    // then makes the complete check, until one passes. Nothing else changes: Commit checks the records again each time.
    private void RequireCompleteCheckNext(string systemId)
    {
        try
        {
            string keyRoot = LocalWorkspaceKeyRoot(systemId);
            StartChecksRun run = StartChecksRunFor(keyRoot);
            lock (startChecksGate)
            {
                run.Record = run.Record ?? new StartChecksRecord();
                run.Record.CompleteCheckNeeded = true;
            }
            SaveRememberedStartChecks(keyRoot, run);
        }
        catch (Exception error)
        {
            // The check's own refusal is what the operator is told.
            WriteStartChecksError("The need for a complete check could not be saved", error);
        }
    }
}

/// <summary>A handler refused a change in the system folder because the start-up checks have not passed.</summary>
internal sealed class StartChecksRefusedException : InvalidOperationException
{
    internal StartChecksRefusedException(string message)
        : base(message) { }
}

internal sealed partial class TrackerContext
{
    // The start-checks choke point (LauncherPolicy.StartChecksGated), asked once a request holds the system's queue
    // slot and its Full Access was checked. True when it answered 409: the request then did nothing.
    private async Task<bool> RefuseForStartChecks(
        NetworkStream stream,
        string systemId,
        string action,
        string method,
        string target,
        string leaseSession
    )
    {
        // A request that waited for its turn since before the Commit meets the same refusals as one sent now.
        if (await RefuseWhileEditing(stream, systemId, action, method, leaseSession, target))
            return true;
        if (await RefuseForLeftCommitJob(stream, systemId, action, method))
            return true;
        // The handlers read "full" from the same first value of the request.
        string refusal = LauncherPolicy.StartChecksGated(action, method, OptionalQueryValue(target, "full"))
            ? storage.StartChecksRefusalText(systemId)
            : null;
        if (refusal == null)
            return false;
        await RespondStartChecksRefusal(stream, refusal);
        return true;
    }

    private Task RespondStartChecksRefusal(NetworkStream stream, string refusal)
    {
        return Respond(stream, 409, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal), false, "no-store");
    }

    // The same answer when the handler refused. False for any other error. It is no failed operation, so no error
    // report is written and nothing is listed for a retry.
    private bool AnswerStartChecksRefusal(
        NetworkStream stream,
        string systemId,
        string action,
        string recoveryRunId,
        Exception error
    )
    {
        if (!(error is StartChecksRefusedException))
            return false;
        try
        {
            storage.EndRefusedOperation(systemId, recoveryRunId, action, error);
        }
        catch { }
        try
        {
            RespondStartChecksRefusal(stream, error.Message).GetAwaiter().GetResult();
        }
        catch (IOException) { }
        catch (SocketException) { }
        return true;
    }
}
