using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// A plain edit of a user makes these requests and no other of the system folder: the lease renewal, the save of the
// local copy, the audit line that waits, the removal of the last Sync review and the change indicator's question. Each is
// made here as the page makes it, first with the system folder in place, watched, and then with it gone. All names are
// synthetic.
internal static partial class PortableStorageTests
{
    private static void RunWaitingAuditPlainEdit(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-plain-edit");
        PortableStorage storage = fixture.Storage;
        string id = fixture.SystemId;
        Publish(fixture);
        string session = HeldSession(storage, id);
        int logged = Logged(fixture, "EDIT USER INFORMATION");
        Action<string> edit = tag =>
        {
            byte[] records = MoveRequest(fixture);
            string line = "EDIT USER INFORMATION: Sample, User; " + tag;
            Assert(storage.RenewLease(id, session), "The lease is renewed: " + tag);
            // Program.cs keeps these for every request that changes something.
            foreach (string action in new[] { "state-commit", "audit-batch" })
            {
                string run = storage.BeginRecoveryOperation(id, Guid.NewGuid().ToString("D"), action, "", "");
                if (action == "state-commit")
                    storage.SaveSystemState(id, records);
                else
                    storage.AppendAuditBatchJson(id, KeepBody(PageTime(DateTime.UtcNow), line));
                storage.CompleteRecoveryOperation(id, run, action);
            }
            storage.ClearLastResult(id, "sync");
            storage.WorkspaceStatus(id, Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}"));
        };

        var audit = new List<string>();
        string before = SystemFolderSnapshot(fixture.Shared);
        string[] touches;
        PortableStorage.AuditShareProbeForTests = audit.Add;
        ShareTouchProbe.Start();
        try
        {
            edit("with the system folder");
        }
        finally
        {
            touches = ShareTouchProbe.Stop(fixture.Shared);
            PortableStorage.AuditShareProbeForTests = null;
        }
        Assert(
            touches.Length == 0 && audit.Count == 0,
            "A plain edit touches nothing in the system folder: " + String.Join("; ", touches.Concat(audit))
        );
        Assert(SystemFolderSnapshot(fixture.Shared) == before, "A plain edit changes nothing in the system folder.");
        AssertWithoutShare(fixture, "A plain edit", () => edit("without the system folder"));
        Assert(
            WaitingFileText(fixture).Contains("with the system folder")
                && WaitingFileText(fixture).Contains("without the system folder"),
            "Both lines wait on this computer."
        );
        Assert(Logged(fixture, "EDIT USER INFORMATION") == logged, "Neither line is in the shared log.");
        storage.Dispose();
    }

    // Does the work with the system folder renamed away, so any use of it fails: no exception may be thrown, not even one
    // that is handled, and the folder may not be made again.
    private static void AssertWithoutShare(MoveFixture fixture, string name, Action work)
    {
        string away = fixture.Shared + "-away";
        // The open lease file would keep the folder from being renamed.
        foreach (object lease in HeldLeases(fixture.Storage).Values)
            ((FileStream)lease.GetType().GetField("Stream").GetValue(lease)).Dispose();
        Directory.Move(fixture.Shared, away);
        var thrown = new List<string>();
        int thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> watch = (sender, caught) =>
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId == thread)
                thrown.Add(caught.Exception.Message);
        };
        bool made;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += watch;
            try
            {
                work();
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= watch;
            }
            made = Directory.Exists(fixture.Shared);
        }
        finally
        {
            if (!Directory.Exists(fixture.Shared))
                Directory.Move(away, fixture.Shared);
        }
        Assert(
            !made && thrown.Count == 0,
            name + " is made without the system folder: " + made + " " + String.Join("; ", thrown)
        );
    }

    private static System.Collections.IDictionary HeldLeases(PortableStorage storage)
    {
        return (System.Collections.IDictionary)
            typeof(PortableStorage)
                .GetField(
                    "heldLeases",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                )
                .GetValue(storage);
    }

    private static string HeldSession(PortableStorage storage, string systemId)
    {
        object lease = HeldLeases(storage)[systemId];
        return (string)lease.GetType().GetField("SessionId").GetValue(lease);
    }
}
