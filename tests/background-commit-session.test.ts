import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// Background Commit, BG-6: a Windows sign-out, a sleep and the next sign-in, and one launcher per Windows user.
// tests/PortableCommitJobSessionTests.cs proves the behaviour (startup entry, keep awake, the sign-out window, the
// check after a sleep, the UNC path, Offline Files, the mutex and the pipe); these checks keep the wiring in place.
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const session = readSource(new URL('../portable-launcher/PortableCommitJobSession.cs', import.meta.url), 'utf8');
const startup = readSource(new URL('../portable-launcher/PortableCommitJobStartup.cs', import.meta.url), 'utf8');
const share = readSource(new URL('../portable-launcher/PortableCommitJobShare.cs', import.meta.url), 'utf8');
const offline = readSource(new URL('../portable-launcher/PortableCommitJobOfflineFiles.cs', import.meta.url), 'utf8');
const instance = readSource(new URL('../portable-launcher/LauncherInstance.cs', import.meta.url), 'utf8');
const tray = readSource(new URL('../portable-launcher/PortableCommitJobTray.cs', import.meta.url), 'utf8');
const worker = readSource(new URL('../portable-launcher/PortableCommitJobWorker.cs', import.meta.url), 'utf8');
const reconciliation = readSource(
  new URL('../portable-launcher/PortableWorkspaceReconciliation.cs', import.meta.url),
  'utf8'
);
const build = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');
const sessionTests = readSource(new URL('./PortableCommitJobSessionTests.cs', import.meta.url), 'utf8');

test('background Commit is switched on, and tests can still run the switched-off paths', () => {
  assert.match(worker, /private const bool BackgroundCommitReleased = true;/);
});

test('one launcher per Windows user: a later launch forwards and closes, a tray-only start opens no browser', () => {
  const main = program.slice(program.indexOf('private static void Main()'));
  assert.ok(
    main.indexOf('LauncherInstance.Claim(Environment.GetCommandLineArgs())') <
      main.indexOf('Application.Run(new TrackerContext(instance))')
  );
  assert.match(main, /if \(instance\.Forwarded\) return;/);
  assert.match(program, /if \(!instance\.TrayOnly\) OpenTracker\(\);/);
  assert.match(instance, /internal const string TrayOnlyFlag = "--tray-only";/);
  assert.match(instance, /@"Local\\RAPTOR-" \+ sid/);
  // The pipe: owned by and open to this user only, never over the network; a launch talks only to a pipe it owns.
  assert.match(instance, /security\.SetOwner\(user\);security\.SetAccessRuleProtection\(true, false\);/);
  assert.match(instance, /WellKnownSidType\.NetworkSid, null\)[^;]*AccessControlType\.Deny/);
  assert.match(
    instance,
    /CurrentUser\(\)\.Equals\(client\.GetAccessControl\(\)\.GetOwner\(typeof\(SecurityIdentifier\)\)\)/
  );
});

test('the sign-out window is top-level, holds the block reason while a job is pending, and pauses locally', () => {
  assert.match(session, /internal const string BlockReason = "R\.A\.P\.T\.O\.R\. is publishing a Commit";/);
  assert.match(
    session,
    /CreateHandle\(new CreateParams \{ Caption = "R\.A\.P\.T\.O\.R\. Commit", ExStyle = ToolWindow \}\)/
  );
  assert.match(session, /if \(m\.Msg == QueryEndSession && jobPending\(\)\) \{ [^}]*m\.Result = IntPtr\.Zero;return;/);
  assert.match(session, /if \(m\.Msg == EndSession && m\.WParam != IntPtr\.Zero && jobPending\(\)\)/);
  assert.match(session, /ShutdownBlockReasonCreate\(IntPtr window, string reason\)/);
  assert.match(session, /ShutdownBlockReasonDestroy\(IntPtr window\)/);
  assert.match(session, /SystemEvents\.SessionEnding \+= OnSessionEnding;/);
  // The block follows the job's state when the UI thread runs, never a value a tray update read earlier.
  assert.match(tray, /UpdateShutdownBlock\(\);/);
  assert.match(
    session,
    /private void UpdateShutdownBlock\(\) \{ if \(commitJobWindow != null\) commitJobWindow\.Block\(CommitJobActive\); \}/
  );
  assert.match(session, /pending = pending && jobPending\(\);/);
  // Every wake: the window hears PBT_APMRESUMEAUTOMATIC itself (PowerModeChanged reports only PBT_APMRESUMESUSPEND).
  assert.match(session, /internal const int PowerBroadcast = 0x0218;/);
  assert.match(session, /internal const int ResumeAutomatic = 0x0012;/);
  assert.match(session, /m\.WParam == \(IntPtr\)ResumeAutomatic \|\| m\.WParam == \(IntPtr\)ResumeSuspend/);
  assert.match(session, /if \(e\.Mode == PowerModes\.Resume\) QueueResumeRecheck\(\);/);
  assert.match(session, /if \(!CommitJobActive \|\| !resumeGate\.TryEnter\(Stopwatch\.GetTimestamp\(\)\)\) return;/);
  // After a wake only a lock handle that closed gives the lease up; a fence that cannot be read keeps it.
  assert.match(startup, /if \(state == LeaseFenceState\.Lost && reason == "lock-lost"\)/);
  // A launcher closing for good refuses a later launch, which then waits for it to close.
  assert.match(session, /return !exiting && \(shutdownReason == null \|\| shutdownReason == "browser-closed"\);/);
  assert.match(instance, /bool accepted = onLaunch\(request == TrayRequest\);/);
  // The pause for a sign-out writes only the local job file: no system-folder call.
  const pause = share.slice(share.indexOf('internal bool PauseCommitJobForSignOut'));
  assert.doesNotMatch(pause, /MapForCommitJob|OwnsLease|ReleaseLease|PendingPublication|Root\(systemId\)/);
  const endSession = startup.slice(startup.indexOf('internal bool PauseForSignOut'));
  assert.doesNotMatch(endSession, /MapForCommitJob|OwnsLease|ReleaseLease|PendingPublication/);
});

test('keep awake is requested and cleared around one run, on the thread that runs it', () => {
  assert.match(startup, /TaskCreationOptions\.LongRunning/);
  assert.match(
    startup,
    /CommitJobKeepAwake\.Hold\(\);try \{ return storage\.RunCommitJobOnce\(system, options\); \} finally \{ CommitJobKeepAwake\.Release\(\); \}/
  );
  assert.match(startup, /internal const uint Continuous = 0x80000000;/);
  assert.match(startup, /internal const uint SystemRequired = 0x00000001;/);
});

test('the startup entry is the quoted program and the flag, and a test build never writes the real Run key', () => {
  assert.match(startup, /internal const string DefaultKeyPath = @"Software\\Microsoft\\Windows\\CurrentVersion\\Run";/);
  assert.match(startup, /#if RAPTOR_E2E\s*internal static readonly string TestKeyRoot = @"Software\\RAPTOR-Tests-"/);
  assert.match(startup, /"\\"" \+ Application\.ExecutablePath \+ "\\" " \+ LauncherInstance\.TrayOnlyFlag/);
  assert.match(startup, /if \(!PortableStorage\.BackgroundCommitEnabled\) \{ Startup\.Delete\(\);return false; \}/);
  assert.match(sessionTests, /CommitJobStartupEntry\.TestKeyRoot/);
  assert.doesNotMatch(sessionTests, /CurrentVersion\\\\Run/);
  assert.match(
    launcherTests,
    /finally \{ \/\/ The startup entry tests write only under this test key[^}]*DeleteStartupEntryTestKey\(\);/
  );
});

test('a mapped drive that has not reconnected is reached through its UNC path, and the local copy is not re-keyed', () => {
  assert.match(share, /\[DllImport\("mpr\.dll", CharSet = CharSet\.Unicode\)\]/);
  assert.match(share, /foreach \(string candidate in new\[\] \{ current, storedUncPath \}\)/);
  assert.match(reconciliation, /string workspace = LocalWorkspaceFolder\(LocalWorkspaceKeyRoot\(systemId\)\);/);
  assert.match(reconciliation, /Path\.GetFullPath\(sharedRoot\)/);
});

test('Offline Files refuses background Commit conservatively and is asked with the folder opened only off the page', () => {
  assert.match(offline, /\[DllImport\("cscapi\.dll"\)\]/);
  assert.match(offline, /FileRemoteProtocolInfo = 13/);
  assert.match(offline, /RemoteProtocolFlagOffline = 0x2/);
  assert.match(offline, /return OfflineFilesRefusal\(systemId, false\) == null;/);
  assert.match(tray, /string offline = storage\.OfflineFilesRefusal\(systemId, true\);/);
  assert.match(startup, /string offline = storage\.OfflineFilesRefusal\(system, true\);/);
});

test('the BG-6 partials are compiled into the release and the test build, and tested', () => {
  for (const file of [
    'PortableCommitJobShare.cs',
    'PortableCommitJobOfflineFiles.cs',
    'PortableCommitJobStartup.cs',
    'PortableCommitJobSession.cs',
    'LauncherInstance.cs'
  ]) {
    assert.ok(build.includes(file), file);
    assert.ok(storageTests.includes(file), file);
  }
  assert.ok(storageTests.includes('PortableCommitJobSessionTests.cs'));
  for (const name of [
    'RunCommitJobStartupEntry(Path.GetDirectoryName(root));',
    'RunLauncherSingleInstance();',
    'RunCommitJobSessionWindow();',
    'RunCommitJobSignOutPause(Path.GetDirectoryName(root));',
    'RunCommitJobResumeAfterSleep(Path.GetDirectoryName(root));',
    'RunCommitJobUncResume(Path.GetDirectoryName(root));',
    'RunCommitJobOfflineFiles(Path.GetDirectoryName(root));'
  ])
    assert.ok(launcherTests.includes(name), name);
});
