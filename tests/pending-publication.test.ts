import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  activityAge,
  currentAgeSeconds,
  pendingPublicationBanner,
  pendingPublicationRefusal,
  staleTakeOverNotice,
  takeOverAfterRefusal,
  takeOverConfirmation,
  takeOverJob,
  unreadablePendingPublicationJob
} from '../app/application/pending-publication.ts';
import {
  decodeLeaseAcquireResponse,
  decodePendingPublicationStatus,
  decodeWorkspaceStatusResponse,
  type LeaseAcquireResponse,
  type PendingPublication
} from '../app/infrastructure/portable-contracts.ts';
import {readPageSource} from './page-source.ts';

// Background Commit, BG-5: the shared "Commit pending" marker. tests/PortableCommitJobMarkerTests.cs proves the
// launcher side (the refusal after the lock file is open, the audited take-over and stale clear, the self-clear, the
// heartbeat, the clear retry, a heartbeat racing S5, a dropped share, an ended job's clear, an unreadable marker and
// the version gate). These tests cover the page's side and pin
// the wiring between the two.
const page = readPageSource();
const pageOnly = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const session = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
const layer = readSource(new URL('../app/components/PendingPublicationLayer.tsx', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const marker = readSource(new URL('../portable-launcher/PortableCommitJobMarker.cs', import.meta.url), 'utf8');
const markerNotice = readSource(
  new URL('../portable-launcher/PortableCommitJobMarkerNotice.cs', import.meta.url),
  'utf8'
);
const markerLease = readSource(
  new URL('../portable-launcher/PortableCommitJobMarkerLease.cs', import.meta.url),
  'utf8'
);
const markerClear = readSource(
  new URL('../portable-launcher/PortableCommitJobMarkerClear.cs', import.meta.url),
  'utf8'
);
// The startup resume (BG-6 moved it from PortableCommitJobRunner.cs).
const startup = readSource(new URL('../portable-launcher/PortableCommitJobStartup.cs', import.meta.url), 'utf8');
const worker = readSource(new URL('../portable-launcher/PortableCommitJobWorker.cs', import.meta.url), 'utf8');
const status = readSource(new URL('../portable-launcher/PortableWorkspaceStatus.cs', import.meta.url), 'utf8');
const tray = readSource(new URL('../portable-launcher/PortableCommitJobTray.cs', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');

const pending = (overrides: Partial<PendingPublication> = {}): PendingPublication => ({
  readable: true,
  actor: 'DOMAIN\\operator-a',
  computer: 'WORKSTATION-A',
  jobId: 'a'.repeat(32),
  startedUtc: '2026-12-17T14:00:00.0000000Z',
  heartbeatUtc: '2026-12-17T14:05:00.0000000Z',
  phase: 'publishing',
  heartbeatAgeSeconds: 12 * 60,
  stale: false,
  ...overrides
});
const refused = (marker = pending()): LeaseAcquireResponse => ({acquired: false, pendingPublication: marker});

test('activity ages are whole units of at least a minute', () => {
  assert.equal(activityAge(0), '1 minute');
  assert.equal(activityAge(12 * 60 + 59), '12 minutes');
  assert.equal(activityAge(3_600), '1 hour');
  assert.equal(activityAge(5 * 3_600 + 10), '5 hours');
  assert.equal(activityAge(7 * 86_400), '7 days');
  assert.equal(currentAgeSeconds(pending(), 1_000, 1_000 + 3 * 60_000), 15 * 60);
  assert.equal(currentAgeSeconds(pending(), 5_000, 1_000), 12 * 60, 'a clock that moved back never lowers the age');
});

test('the Read-Only banner names the operator, the computer and the last activity', () => {
  const banner = pendingPublicationBanner(pending());
  // The marker stays while the job waits, while its launcher is closed and until its clear succeeds, so the banner
  // never says the Commit is publishing right now.
  assert.match(
    banner,
    /^Commit pending: DOMAIN\\operator-a on WORKSTATION-A has a Commit to this system that has not finished \(started .+, last activity 12 minutes ago\)\. You are seeing the last committed records\.$/
  );
  assert.doesNotMatch(banner, /is publishing/);
  assert.match(pendingPublicationBanner(pending(), 2 * 3_600), /last activity 2 hours ago/);
  assert.match(
    pendingPublicationBanner(pending({phase: 'paused'})),
    /last activity 12 minutes ago\)\. It is paused\. You are seeing the last committed records\.$/
  );
  assert.match(
    pendingPublicationBanner(pending({stale: true, heartbeatAgeSeconds: 8 * 86_400})),
    /last activity 8 days ago\)\. You are seeing the last committed records\. With no activity for 7 days it counts as stale, so the next Full Access sign-in takes over\.$/
  );
  // The worker marks the marker paused when the job pauses (written by the next heartbeat) and at the tray Exit safe
  // point (written at once, before the lease is released).
  assert.match(worker, /SetPendingPublicationPhase\(job\.SystemId, "paused"\);/);
  assert.match(worker, /\.";PausePendingPublicationMarker\(job\);return job;/);
  assert.match(
    marker,
    /private void PausePendingPublicationMarker\(CommitJob job\) \{ SetPendingPublicationPhase\(job\.SystemId, "paused"\);/
  );
  assert.match(layer, /<section className="read-only-banner" role="status"><div><strong>Commit Pending<\/strong>/);
  assert.match(layer, /export const pendingPublicationPollMs=5\*60\*1000;/);
  assert.match(
    page,
    /<PendingPublicationLayer root=\{accessMode==='read-only'&&sessionState==='active'\?rootFor\(effectiveSelected\):undefined\}\/>/
  );
});

test('a lease refused by the marker decodes and is explained with the pending Commit', () => {
  const decoded = decodeLeaseAcquireResponse({acquired: false, holder: null, pendingPublication: pending()});
  assert.deepEqual(decoded.pendingPublication, pending());
  assert.equal(decodeLeaseAcquireResponse({acquired: false, holder: null}).pendingPublication, undefined);
  assert.equal(decodeLeaseAcquireResponse({acquired: true, holder: null, pendingPublication: null}).acquired, true);
  assert.throws(() => decodeLeaseAcquireResponse({acquired: true, holder: null, pendingPublication: pending()}));
  assert.throws(() => decodeLeaseAcquireResponse({acquired: false, pendingPublication: {...pending(), stale: 'no'}}));
  assert.match(
    pendingPublicationRefusal(pending()),
    /^Full Access is unavailable: DOMAIN\\operator-a on WORKSTATION-A has a Commit in progress \(started .+, last activity 12 minutes ago\)\. Open Read-Only, or try again later\.$/
  );
  assert.equal(
    pendingPublicationRefusal(pending({readable: false, actor: '', computer: '', jobId: ''})),
    'Full Access is unavailable: the Commit pending record in the system folder could not be read. Try again in a moment.'
  );
  assert.match(
    session,
    /export function leaseHolderMessage\(result:LeaseAcquireResponse\)\{if\(result\.pendingPublication\)return pendingPublicationRefusal\(result\.pendingPublication\);/
  );
  // A stale marker the acquire cleared without asking is reported once with the acquired lease.
  const stale = pending({stale: true, heartbeatAgeSeconds: 8 * 86_400});
  assert.deepEqual(decodeLeaseAcquireResponse({acquired: true, holder: null, takenOver: stale}), {
    acquired: true,
    holder: undefined,
    takenOver: stale
  });
  assert.throws(() => decodeLeaseAcquireResponse({acquired: false, holder: null, takenOver: stale}));
  assert.equal(
    staleTakeOverNotice(stale),
    'DOMAIN\\operator-a on WORKSTATION-A had a Commit to this system that had not finished and showed no activity for 8 days, so this Full Access sign-in took over. Unless its records were already committed, their Commit stops the next time it runs and their Recovery Center says so; their changes stay in the local copy on their computer. The take-over is recorded in the audit log.'
  );
  assert.equal(
    staleTakeOverNotice(
      pending({readable: false, actor: '', computer: '', jobId: '', heartbeatAgeSeconds: 9 * 86_400})
    ),
    'A Commit pending record in the system folder that could not be read had not changed for 9 days, so this Full Access sign-in took over. The take-over is recorded in the audit log.'
  );
  // Every acquire answer is reported in storage-session, so the folder choice's take-over (the page's plain
  // acquireLease right after select-confirm) and the take-over route cannot drop it, and the layer adds no second one.
  assert.match(
    session,
    /function reportStaleTakeOver\(result:LeaseAcquireResponse\)\{if\(result\.takenOver\)notify\(staleTakeOverNotice\(result\.takenOver\),'warning','Stale Pending Commit Taken Over'\)\}/
  );
  assert.equal(session.match(/reportStaleTakeOver\(result\);return result\}/g)?.length, 2);
  assert.match(
    session,
    /export async function acquireLease\(root:StorageRoot,sessionId:string\):Promise<LeaseAcquireResponse>\{if\(isPortableRoot\(root\)\)\{[^]*?reportStaleTakeOver\(result\);return result\}const current=/
  );
  assert.match(pageOnly, /const mappedLease=readOnly\?\{acquired:true\}:await acquireLease\(h,sessionId\)/);
  assert.doesNotMatch(layer, /staleTakeOverNotice|notify\(/);
  assert.match(
    markerNotice,
    /\+ ",\\"takenOver\\":" \+ \(stale == null \? "null" : json\.Serialize\(PendingPublicationView\(stale\.Item3, stale\.Item2\)\)\)/
  );
  assert.match(
    markerLease,
    /if \(clearance\.Action == PendingPublicationAction\.ClearStale\) lock \(pendingPublicationTakeovers\) pendingPublicationTakeovers\[systemId\] = Tuple\.Create\(sessionId, DateTime\.UtcNow, clearance\.Marker\);/
  );
  assert.deepEqual(decodePendingPublicationStatus({state: 'none'}), {state: 'none'});
  assert.deepEqual(decodePendingPublicationStatus({state: 'unknown'}), {state: 'unknown'});
  assert.deepEqual(decodePendingPublicationStatus({state: 'present', pendingPublication: pending()}), {
    state: 'present',
    pendingPublication: pending()
  });
  assert.throws(() => decodePendingPublicationStatus({state: 'gone'}));
});

test('taking over asks for a reason, then a confirmation naming the computer and the last activity', async () => {
  const calls: string[] = [];
  const steps = (reason: string | null, confirmed: boolean) => ({
    reason: async (marker: PendingPublication) => {
      calls.push(`reason ${marker.jobId.slice(0, 4)}`);
      return reason;
    },
    confirm: async (request: ReturnType<typeof takeOverConfirmation>) => {
      calls.push(`confirm ${request.items.join(' | ')}`);
      return confirmed;
    },
    send: async (job: string, sent: string): Promise<LeaseAcquireResponse> => {
      calls.push(`send ${job.slice(0, 4)} ${sent}`);
      return {acquired: true};
    }
  });

  const taken = await takeOverAfterRefusal(refused(), steps('  The workstation was rebuilt  ', true));
  assert.deepEqual(taken, {acquired: true});
  assert.deepEqual(calls, [
    'reason aaaa',
    'confirm Computer: WORKSTATION-A | Last activity: 12 minutes ago | Unless its records were already committed, their pending Commit stops the next time it runs; their changes stay in the local copy on their computer. | The take-over and your reason are recorded in the audit log; when their Commit stops, their Recovery Center says who took over and why.',
    'send aaaa The workstation was rebuilt'
  ]);

  for (const [reason, confirmed] of [
    [null, true],
    ['abc', true],
    ['The workstation was rebuilt', false]
  ] as const) {
    calls.length = 0;
    const first = refused();
    assert.equal(await takeOverAfterRefusal(first, steps(reason, confirmed)), first, String(reason));
    assert.equal(
      calls.some(call => call.startsWith('send')),
      false,
      'a cancelled step or a short reason sends nothing'
    );
  }

  calls.length = 0;
  const holder = {acquired: false, holder: {actor: 'DOMAIN\\b', computer: 'B', startedAtUtc: ''}};
  assert.equal(await takeOverAfterRefusal(holder, steps('The workstation was rebuilt', true)), holder);
  assert.deepEqual(calls, [], 'a lease held by a live session is never offered for take-over');

  const unreadable = pending({readable: false, actor: '', computer: '', jobId: ''});
  assert.equal(takeOverJob(unreadable), unreadablePendingPublicationJob);
  assert.equal(takeOverJob(pending()), 'a'.repeat(32));
  assert.deepEqual(takeOverConfirmation(unreadable).items.slice(0, 2), ['Computer: unknown', 'Last activity: unknown']);
  assert.equal(takeOverConfirmation(pending()).danger, true);
});

test('the take-over is wired from both Full Access acquires to the launcher', () => {
  assert.equal(pageOnly.match(/await (?:times\.fullAccess\()?acquireLeaseOrTakeOver\(root,sessionId\)/g)?.length, 2);
  assert.equal(pageOnly.match(/acquireLeaseOrTakeOver\(root,sessionId\)/g)?.length, 2);
  // The startup sign-in and Switch to Full Access offer the take-over. Reconnect and the Read-Only backup recovery
  // keep the plain acquire; a refusal there still names the pending Commit through leaseHolderMessage.
  // The startup sign-in also measures how long taking Full Access took (tests/startup-check-times.test.ts).
  assert.match(pageOnly, /const startupLease=await times\.fullAccess\(acquireLeaseOrTakeOver\(root,sessionId\)\);/);
  assert.match(
    pageOnly,
    /trackerWindow\(\)\.__trackerAccessMode='full';const lease=await acquireLeaseOrTakeOver\(root,sessionId\);if\(!lease\.acquired\)throw new SessionLeaseLostError\(leaseHolderMessage\(lease\)\);let verification:StorageVerificationResult;try\{verification=/
  );
  assert.match(
    layer,
    /return takeOverAfterRefusal\(first,\{reason:requestTakeOverReason,confirm:requestConfirmation,send:\(job,reason\)=>takeOverPendingPublication\(root,sessionId,job,reason\)\}\)/
  );
  assert.match(
    session,
    /`lease-acquire\?session=\$\{encodeURIComponent\(sessionId\)\}&override=\$\{encodeURIComponent\(jobId\)\}`,\{method:'POST',headers:\{'Content-Type':'application\/json'\},body:JSON\.stringify\(\{reason\}\)\}/
  );
  assert.match(
    program,
    /response = storage\.LeaseAcquireJson\(systemId, QueryValue\(target, "session"\), OptionalQueryValue\(target, "override"\), requestBody, requestStart\);/
  );
  assert.match(
    program,
    /else if \(action == "pending-publication" && parts\[0\] == "GET"\) response = storage\.PendingPublicationJson\(systemId\);/
  );
  assert.match(policy, /if \(action == "audit" \|\| action == "lease-acquire"\) return 8L \* KiB;/);
  assert.match(
    markerNotice,
    /if \(reason\.Length < 5\) throw new InvalidDataException\("Taking over a pending Commit needs a reason of at least 5 characters\."\);/
  );
});

test('with the version gate closed, workspace-status does not offer background Commit and Commit stays in the foreground', () => {
  const closed = decodeWorkspaceStatusResponse({
    noChanges: false,
    stateHash: 'b'.repeat(64),
    databaseChangePending: true,
    pendingEvidenceCount: 0,
    interruptedRecovery: false,
    saved: '2026-12-17T10:00:00Z',
    backup: '2026-12-17T10:00:00Z',
    evidenceWorkPending: false,
    pendingFileCount: 0,
    backgroundCommit: false
  });
  assert.equal(closed.backgroundCommit, false);
  assert.match(page, /background:status\.backgroundCommit===true\?background:undefined,/);
  // Offline Files (BG-6) is read from its last answer only.
  assert.match(
    status,
    /\{\s*"backgroundCommit", BackgroundCommitOffered\(systemId\) && OfflineFilesAllowBackgroundCommit\(systemId\) \},/
  );
  assert.match(
    tray,
    /if \(!storage\.BackgroundCommitOffered\(systemId\)\) throw new CommitStartConflictException\(LauncherPolicy\.BackgroundCommitNotOfferedMessage\);/
  );
  // The marker-aware release is fixed (the first build with the marker check); the current version only has to be at
  // or after it, which PortableCommitJobMarkerTests.cs checks, so a version bump does not move the gate.
  assert.match(marker, /internal const string MarkerAwareApplicationVersion = "1\.9\.8";/);
  // The minimum is read once per local records copy, when that copy is first checked, not parsed on every status.
  assert.match(
    marker,
    /internal bool BackgroundCommitOffered\(string systemId\) \{ if \(!BackgroundCommitEnabled\) return false;try \{ ManifestCacheRecord cached = ReadLocalManifestCacheRecord\(Root\(systemId\)\);return cached != null && MinimumVersionAllowsBackgroundCommit\(cached\.MinimumApplicationVersion\);/
  );
  assert.doesNotMatch(marker, /DeserializeObject\(cached\)/);
});

test('the marker is written after S1, kept by a heartbeat, and cleared at S5 and when the job ends', () => {
  assert.match(
    worker,
    /if \(lease == CommitJobLeaseState\.Unknown\) return PauseCommitJob\([^;]+;WritePendingPublicationMarker\(job\);/
  );
  assert.match(worker, /FinishPendingPublication\(job\);if \(!options\.KeepLease\)/);
  assert.match(worker, /message = EndCommitJobMarker\(job, phase, message\);/);
  assert.match(
    markerNotice,
    /ClearEndedCommitJobMarker\(job\.SystemId, job\.JobId, job\.MappedPath\);if \(phase != "stopped"\)/
  );
  assert.match(
    startup,
    /storage\.ClearEndedCommitJobMarker\(ended\.SystemId, ended\.JobId, ended\.MappedPath\);return false;/
  );
  // The clear and the heartbeat exclude each other under the lease lock.
  assert.match(
    markerClear,
    /internal bool ClearPendingPublicationMarker\(string systemId, string jobId\) \{ lock \(LeaseLock\(systemId\)\)/
  );
  assert.match(
    marker,
    /private bool HeartbeatPendingPublication\(string systemId, string jobId\) \{ lock \(LeaseLock\(systemId\)\)/
  );
  // Readers never block the owner's rewrite or delete.
  assert.match(marker, /FileMode\.Open, FileAccess\.Read, FileShare\.ReadWrite \| FileShare\.Delete,/);
  assert.match(worker, /private const bool BackgroundCommitReleased = true;/);
  assert.match(marker, /PendingPublicationFilename = "tracker-pending-publication\.json"/);
  assert.match(marker, /PendingPublicationHeartbeat = TimeSpan\.FromMinutes\(5\)/);
  assert.match(marker, /PendingPublicationStaleAfter = TimeSpan\.FromDays\(7\)/);
  // The check sits after the lock file is opened, whatever the background Commit switch says.
  assert.match(
    markerLease,
    /FileShare\.None[^]*?AfterLeaseLockOpenedForTests[^]*?DecidePendingPublication\(/,
    'the marker is read only after the lock file is open'
  );
  assert.doesNotMatch(markerLease, /BackgroundCommitEnabled/);
  for (const name of [
    'RunPendingPublicationRefusal',
    'RunPendingPublicationOverrideAndStale',
    'RunPendingPublicationSelfClear',
    'RunPendingPublicationHeartbeat',
    'RunPendingPublicationClearRetry',
    'RunPendingPublicationUnreadable',
    'RunPendingPublicationHeartbeatRace',
    'RunPendingPublicationShareDrop',
    'RunPendingPublicationEndedClear',
    'RunBackgroundCommitVersionGate'
  ])
    assert.match(launcherTests, new RegExp(`${name}\\(Path\\.GetDirectoryName\\(root\\)\\);`), name);
  assert.match(storageTests, /tests\\PortableCommitJobMarkerTests\.cs/);
});

// 4.7 (correction 16): a Read-Only session must not see a pending Commit's evidence ZIPs or receipt shards, which land
// in the system folder before its records file, as committed. Read-Only reads go through these actions only, and
// what was checked for each:
// - file, evidence-status, evidence-pdf-status, evidence-exists and saar-file take a path, file name or SHA-256 from
//   the records the page holds (the committed records file), so a ZIP no committed record names is never asked for;
// - organizations lists the local copy's folders only;
// - backups lists System\backup, which Commit writes only after the records file (WriteCommitBackup after
//   SaveSharedSystemState); every other snapshot is of a records file already committed;
// - audit-view, operators and last-logon read Audit Logs, where the job's COMMIT line is written only after the
//   records file (S4);
// - manifest and catalog-recovery read the committed records file and its catalog, which the records-file save
//   writes itself (a job pauses only between evidence files, before that save);
// - saar-form lists the system's blank DD 2875 forms, which Commit does not write; pending-publication reads the
//   marker; local-manifest, sync-job, last-results, operation-status, workspace-progress and recovery read the local
//   copy or this launcher's own files;
// - publication receipt shards are read only by Scan, relabel recovery and Commit, none of which Read-Only may call.
// A new action here needs the same check.
test('Read-Only reads stay on the audited list, each driven by the committed records file', () => {
  const start = policy.indexOf('internal static bool ReadOnlyStorageActionAllowed('),
    body = policy.slice(start, policy.indexOf('internal static long RequestBodyLimit(', start)),
    getActions = [
      ...body
        .slice(body.indexOf('return String.Equals(action, "local-manifest"'))
        .matchAll(/String\.Equals\(action, "([a-z-]+)"/g)
    ].map(match => match[1]);
  assert.ok(start >= 0);
  assert.deepEqual(getActions, [
    'local-manifest',
    'manifest',
    'file',
    'audit-view',
    'last-logon',
    'sync-job',
    'last-results',
    'operation-status',
    'workspace-progress',
    'recovery',
    'catalog-recovery',
    'operators',
    'organizations',
    'evidence-status',
    'evidence-pdf-status',
    'evidence-exists',
    'saar-form',
    'saar-file',
    'backups',
    'pending-publication'
  ]);
});
