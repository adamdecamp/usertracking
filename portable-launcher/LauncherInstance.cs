using System;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

// One R.A.P.T.O.R. launcher per Windows user (background Commit, BG-6). The first launch holds a mutex named for the
// user's SID in this sign-in session (Local\RAPTOR-<SID>) and listens on a named pipe that only that user, signed in on
// this computer, can open. A later launch finds the mutex taken, asks the running launcher over the pipe to open
// R.A.P.T.O.R. (or, from the startup entry with the tray-only flag, nothing) and closes, instead of failing on the port
// with "R.A.P.T.O.R. is already running".
//
// Limits: the loopback port is machine-wide, so a second Windows user on the same computer (fast user switching, Remote
// Desktop) still gets "R.A.P.T.O.R. is already running" from Main. Pipe names are not per user: when another account
// made a pipe of this name first, the running launcher cannot listen, and a later launch, which talks only to a pipe
// this user owns, falls back to the port message. A process of this same user could still answer in R.A.P.T.O.R.'s
// place; it would learn nothing (the request is one word), and the launch would only close without opening the page.
// When the running launcher does not answer, or refuses because it is closing for good, a launch waits up to 10
// seconds for it to close and then starts on its own; otherwise Main goes on without the mutex. Listen then tries the
// mutex once more (the old launcher may have closed just after the wait): when it is free, this launcher takes it and
// answers later launches; when it is still held, Main falls back to the port message, or, when the port was free, this
// launcher runs without answering, and a later launch waits, then gets the port message.
internal sealed class LauncherInstance : IDisposable
{
    // Starts the tray and resumes a pending background Commit without opening the browser (the startup entry).
    internal const string TrayOnlyFlag = "--tray-only";
    private const string OpenRequest = "open";
    private const string TrayRequest = "tray";
    private const string Accepted = "ok";
    private const string Refused = "no";
    private const int RequestTimeoutMilliseconds = 3000;
    private readonly string pipeName;
    private readonly object gate = new object();
    private Mutex mutex;
    private bool owned;
    private bool stopped;
    private Thread listener;
    private NamedPipeServerStream waiting;

    private LauncherInstance(string pipeName, bool trayOnly)
    {
        this.pipeName = pipeName;
        TrayOnly = trayOnly;
    }

    internal bool TrayOnly { get; private set; }

    // True when the running launcher took this launch's request: Main then closes.
    internal bool Forwarded { get; private set; }

    // True when this launch holds the mutex.
    internal bool Owned
    {
        get { return owned; }
    }

    // Main's claim, with the names for this user and sign-in session.
    internal static LauncherInstance Claim(string[] arguments)
    {
        string sid;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            sid = identity.User.Value;
        return Claim(
            arguments,
            @"Local\RAPTOR-" + sid,
            "RAPTOR-" + sid + "-" + Process.GetCurrentProcess().SessionId.ToString(CultureInfo.InvariantCulture),
            TimeSpan.FromSeconds(10)
        );
    }

    // arguments as Environment.GetCommandLineArgs gives them (the program first). Tests pass names of their own. Never
    // throws: when the mutex cannot be used, the launch goes on as if it were the only one.
    internal static LauncherInstance Claim(string[] arguments, string mutexName, string pipe, TimeSpan closingWait)
    {
        bool trayOnly = (arguments ?? new string[0])
            .Skip(1)
            .Any(argument => String.Equals(argument, TrayOnlyFlag, StringComparison.OrdinalIgnoreCase));
        var instance = new LauncherInstance(pipe, trayOnly);
        try
        {
            bool created;
            instance.mutex = new Mutex(true, mutexName, out created);
            if (created)
            {
                instance.owned = true;
                return instance;
            }
            if (Forward(pipe, trayOnly ? TrayRequest : OpenRequest))
            {
                instance.Forwarded = true;
                return instance;
            }
            // The running launcher did not answer: it may be closing.
            try
            {
                instance.owned = instance.mutex.WaitOne(closingWait);
            }
            catch (AbandonedMutexException)
            {
                instance.owned = true;
            }
        }
        catch { }
        return instance;
    }

    // True when another R.A.P.T.O.R. program runs on this computer, or that cannot be told. An older release gives up
    // the port before it has finished closing, and it has no mutex.
    internal static bool AnotherIsRunning()
    {
        try
        {
            using (Process current = Process.GetCurrentProcess())
                return Process
                    .GetProcesses()
                    .Any(other =>
                        other.Id != current.Id && IsLauncherProgram(other.ProcessName, current.ProcessName)
                    );
        }
        catch
        {
            return true;
        }
    }

    // By its program name, which can be the release's own file name or the name this program was given.
    internal static bool IsLauncherProgram(string program, string thisProgram)
    {
        return program.StartsWith("RAPTOR", StringComparison.OrdinalIgnoreCase)
            || String.Equals(program, thisProgram, StringComparison.OrdinalIgnoreCase);
    }

    // The pipe's access: this user only, and never over the network (the NETWORK group is denied), so only this user's
    // own processes on this computer can open it. The user owns it, which a later launch checks (Forward).
    internal static PipeSecurity CurrentUserPipeSecurity()
    {
        SecurityIdentifier user = CurrentUser();
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(
            new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny
            )
        );
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    // Answers later launches on a background thread until StopListening. onLaunch gets true for a tray-only launch and
    // returns false to refuse it (the later launch then waits for this one to close). Call it on the thread that called
    // Claim: a launch that did not get the mutex in Claim tries it once more here, and a mutex belongs to its thread.
    internal void Listen(Func<bool, bool> onLaunch)
    {
        lock (gate)
        {
            if (!owned && mutex != null && !stopped)
                try
                {
                    owned = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }
                catch { }
            if (!owned || stopped || listener != null)
                return;
            listener = new Thread(() => Serve(onLaunch)) { IsBackground = true, Name = "R.A.P.T.O.R. later launches" };
            listener.Start();
        }
    }

    internal void StopListening()
    {
        NamedPipeServerStream server;
        lock (gate)
        {
            stopped = true;
            server = waiting;
            waiting = null;
        }
        if (server != null)
            try
            {
                server.Dispose();
            }
            catch { }
    }

    public void Dispose()
    {
        StopListening();
        if (mutex == null)
            return;
        if (owned)
            try
            {
                mutex.ReleaseMutex();
            }
            catch { }
        mutex.Dispose();
        mutex = null;
    }

    private static SecurityIdentifier CurrentUser()
    {
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            return identity.User;
    }

    // A later launch's side: true when the running launcher accepted the request. A pipe of that name that another
    // account owns (made first by someone else) is not told anything: the launch then goes on as if none answered.
    internal static bool Forward(string pipe, string request)
    {
        try
        {
            using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                client.Connect(RequestTimeoutMilliseconds);
                if (!CurrentUser().Equals(client.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
                    return false;
                byte[] bytes = Encoding.ASCII.GetBytes(request + "\n");
                client.Write(bytes, 0, bytes.Length);
                return ReadLine(client) == Accepted;
            }
        }
        catch
        {
            return false;
        }
    }

    private void Serve(Func<bool, bool> onLaunch)
    {
        int failures = 0;
        while (true)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    64,
                    64,
                    CurrentUserPipeSecurity()
                );
            }
            catch (Exception error)
            {
                // The name is taken (another process made it first) or the pipe cannot be made: later launches fall
                // back to the port message.
                if (++failures >= 5)
                {
                    Program.WriteLocalError("R.A.P.T.O.R. later-launch pipe", error);
                    return;
                }
                Thread.Sleep(1000);
                continue;
            }
            lock (gate)
            {
                if (stopped)
                {
                    server.Dispose();
                    return;
                }
                waiting = server;
            }
            try
            {
                server.EndWaitForConnection(server.BeginWaitForConnection(null, null));
                failures = 0;
                string request = ReadLine(server);
                if (request == OpenRequest || request == TrayRequest)
                {
                    bool accepted = onLaunch(request == TrayRequest);
                    byte[] answer = Encoding.ASCII.GetBytes((accepted ? Accepted : Refused) + "\n");
                    server.Write(answer, 0, answer.Length);
                    server.WaitForPipeDrain();
                }
            }
            catch (Exception error)
            {
                lock (gate)
                    if (stopped)
                        return;
                Program.WriteLocalError("R.A.P.T.O.R. later launch", error);
            }
            finally
            {
                lock (gate)
                    if (waiting == server)
                        waiting = null;
                server.Dispose();
            }
        }
    }

    // One short line, within the request timeout; null when none arrives.
    private static string ReadLine(PipeStream pipe)
    {
        var buffer = new byte[16];
        int count = 0;
        Stopwatch clock = Stopwatch.StartNew();
        while (count < buffer.Length)
        {
            IAsyncResult pending = pipe.BeginRead(buffer, count, buffer.Length - count, null, null);
            int left = RequestTimeoutMilliseconds - (int)clock.ElapsedMilliseconds;
            if (left <= 0 || !pending.AsyncWaitHandle.WaitOne(left))
                return null;
            int read = pipe.EndRead(pending);
            if (read <= 0)
                return null;
            count += read;
            int end = Array.IndexOf(buffer, (byte)'\n', 0, count);
            if (end >= 0)
                return Encoding.ASCII.GetString(buffer, 0, end);
        }
        return null;
    }
}
