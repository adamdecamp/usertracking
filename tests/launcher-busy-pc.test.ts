import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';

// After a restart Windows is busy, and the shared folder can answer slowly. The launcher starts enough pool threads
// that blocked shared-folder calls cannot hold up quick requests, and its timer backups wait while operator work runs
// or the launcher has just started. LauncherPolicy's rules are checked in PortableStorageTests.cs.

const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8'),
  storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8'),
  policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');

test('the launcher raises its minimum pool threads before it starts', () => {
  assert.ok(
    program.includes(
      'private static void Main() { int workerThreads, portThreads;ThreadPool.GetMinThreads(out workerThreads, out portThreads);ThreadPool.SetMinThreads(LauncherPolicy.MinimumThreads(workerThreads), LauncherPolicy.MinimumThreads(portThreads));Application.EnableVisualStyles();'
    )
  );
  assert.ok(policy.includes('internal const int MinimumPoolThreads = 32;'));
});

test('timer backups wait after launch and during operator work, but forced backups do not', () => {
  assert.ok(
    program.includes(
      'storage = new PortableStorage(operatorProfile.Actor);storage.BackupsShouldWait = () => { lock (lifecycleGate) return LauncherPolicy.BackupsShouldWait(DateTime.UtcNow - launchedUtc, activeStorageRequests); };'
    )
  );
  assert.ok(
    storage.includes(
      'Func<bool> shouldWait = BackupsShouldWait;bool hold = false;if (!force && shouldWait != null) try { hold = shouldWait(); } catch { } lock (backupGate) due = pendingBackups.Values.Where(item => LauncherPolicy.BackupDue(DateTime.UtcNow - item.QueuedUtc, BackupCoalesceSeconds, force, hold)).ToArray();'
    )
  );
  assert.ok(policy.includes('internal const int BackupStartupGraceSeconds = 120;'));
  assert.ok(policy.includes('internal const int BackupMaximumHoldSeconds = 600;'));
});
