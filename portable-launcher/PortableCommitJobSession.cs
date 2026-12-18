using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

// Background Commit, BG-6, in the tray app: a Windows sign-out, shutdown or sleep while a Commit is pending, and a later
// launch of R.A.P.T.O.R. while this one runs.
//
// Sign-out and shutdown (correction 1 of the plan): the dispatcher Control is parked under the WinForms message-only
// window, which Windows does not ask before a session ends, so a hidden top-level window (CommitJobSessionWindow) is
// made on the UI thread. While a job is pending it holds a shutdown block reason, so Windows can name R.A.P.T.O.R. on
// the sign-out screen, and it answers WM_QUERYENDSESSION with 0, which asks Windows to wait; the operator can wait for
// the Commit or sign out anyway. When the session ends anyway (WM_ENDSESSION), the job is only paused locally
// (CommitJobRunner.PauseForSignOut) and resumes at the next sign-in through the startup entry, or at the next launch.
// SystemEvents.SessionEnding is a second notice only: it puts the block reason in place too, and never answers Windows.
//
// This is best effort. Windows does not wait when the operator chooses to sign out or shut down anyway, for restarts
// that updates force, when AutoEndTasks is set, when an administrator signs a Remote Desktop session out, or on a power
// loss, and it may end an application without a visible window without showing its reason. The job then resumes from
// its last saved step.
//
// Sleep: after the computer resumes, the job's lease is checked again (CommitJobRunner.RecheckAfterResume).
internal sealed partial class TrackerContext
{
    private const int SignOutPauseMilliseconds = 1500;
    private CommitJobSessionWindow commitJobWindow;
    private LauncherInstance launcherInstance;

    // At the end of the constructor, on the UI thread.
    private void StartSessionHooks(LauncherInstance instance)
    {
        launcherInstance = instance;
        try
        {
            commitJobWindow = new CommitJobSessionWindow(
                () => CommitJobActive,
                () => CommitJobs.PauseForSignOut(TimeSpan.FromMilliseconds(SignOutPauseMilliseconds)),
                new WindowsShutdownBlock()
            );
        }
        catch (Exception error)
        {
            Program.WriteLocalError("Background Commit sign-out window", error);
        }
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        instance.Listen(OnLaterLaunch);
    }

    // From ExitThreadCore, on the UI thread. Never throws.
    private void StopSessionHooks()
    {
        try
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
        }
        catch { }
        try
        {
            if (launcherInstance != null)
                launcherInstance.StopListening();
        }
        catch { }
        try
        {
            if (commitJobWindow != null)
                commitJobWindow.Dispose();
        }
        catch { }
    }

    // On the UI thread (PortableCommitJobTray.cs calls it with every tray update).
    private void UpdateShutdownBlock(bool pending)
    {
        if (commitJobWindow != null)
            commitJobWindow.Block(pending);
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        if (commitJobWindow == null || !CommitJobActive)
            return;
        try
        {
            dispatcher.BeginInvoke(
                new Action(
                    delegate
                    {
                        UpdateShutdownBlock(CommitJobActive);
                    }
                )
            );
        }
        catch (InvalidOperationException) { }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || !CommitJobActive)
            return;
        // The fence read is a system-folder operation: never on the UI thread.
        Task.Run(
            delegate
            {
                try
                {
                    CommitJobs.RecheckAfterResume();
                }
                catch (Exception error)
                {
                    Program.WriteLocalError("Background Commit check after resume", error);
                }
            }
        );
    }

    // A later launch of R.A.P.T.O.R. by this user (LauncherInstance.cs), on the pipe's thread. A launch from the startup
    // entry (tray only) needs nothing: this launcher already resumes the job. Any other opens R.A.P.T.O.R. here.
    private void OnLaterLaunch(bool trayOnly)
    {
        if (trayOnly)
            return;
        RecordPresence();
        try
        {
            dispatcher.BeginInvoke(new Action(OpenTracker));
        }
        catch (InvalidOperationException) { }
    }
}

// The hidden top-level window that answers Windows before a session ends (see TrackerContext above). Never shown, and
// out of the taskbar and Alt+Tab. Every method runs on the thread that made it.
internal sealed class CommitJobSessionWindow : NativeWindow, IDisposable
{
    internal const int QueryEndSession = 0x0011;
    internal const int EndSession = 0x0016;
    internal const string BlockReason = "R.A.P.T.O.R. is publishing a Commit";
    private const int ToolWindow = 0x00000080;
    private readonly Func<bool> jobPending;
    private readonly Action pauseForEndSession;
    private readonly IShutdownBlock block;
    private bool blocked;

    internal interface IShutdownBlock
    {
        bool Create(IntPtr window, string reason);
        bool Destroy(IntPtr window);
    }

    internal CommitJobSessionWindow(Func<bool> jobPending, Action pauseForEndSession, IShutdownBlock block)
    {
        this.jobPending = jobPending;
        this.pauseForEndSession = pauseForEndSession;
        this.block = block;
        // No parent, unlike the dispatcher: a top-level window, which Windows asks before a session ends.
        CreateHandle(new CreateParams { Caption = "R.A.P.T.O.R. Commit", ExStyle = ToolWindow });
    }

    internal bool Blocked
    {
        get { return blocked; }
    }

    // While a job is pending the block reason stays in place; it goes when the job ends.
    internal void Block(bool pending)
    {
        if (Handle == IntPtr.Zero || pending == blocked)
            return;
        if (pending)
            blocked = block.Create(Handle, BlockReason);
        else
        {
            block.Destroy(Handle);
            blocked = false;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == QueryEndSession && jobPending())
        {
            // Asks Windows to wait; it shows the reason, and the operator chooses.
            Block(true);
            m.Result = IntPtr.Zero;
            return;
        }
        if (m.Msg == EndSession && m.WParam != IntPtr.Zero && jobPending())
        {
            // The session ends now: pause locally, within the budget, and return.
            try
            {
                pauseForEndSession();
            }
            catch { }
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero)
            return;
        Block(false);
        DestroyHandle();
    }
}

internal sealed class WindowsShutdownBlock : CommitJobSessionWindow.IShutdownBlock
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr window);

    public bool Create(IntPtr window, string reason)
    {
        return ShutdownBlockReasonCreate(window, reason);
    }

    public bool Destroy(IntPtr window)
    {
        return ShutdownBlockReasonDestroy(window);
    }
}
