// Full Access session plumbing shared by the page: the editor lease, launcher storage requests,
// browser-folder support directories, and audit and error-report writing. Moved unchanged from app/page.tsx.
import {checksumFilename, sha256Bytes} from './backup-utils';
import {auditGenesisHash, buildAuditEntry, verifyAuditText, type AuditChainState, type AuditEntry} from './audit-utils';
import {
  detailedErrorMessage,
  errorAuditAction,
  errorDetail,
  errorReportDetail,
  errorReportText,
  oneLineText as oneLine,
  withoutPathLengthFile
} from './error-utils';
import {OperationTimeoutError, withOperationTimeout, withReadRetry} from './operation-timeout';
import {
  PortableRequestTimeoutError,
  PortableStorageBusyError,
  SessionLeaseLostError,
  StartChecksUnfinishedError,
  startChecksRefusal,
  type PortableRequestInit
} from './portable-request-utils';
import {storageWorkInProgress, type AccessMode} from './session-utils';
import {syncIndexChecksumFilename, syncIndexFilename, throwIfSyncCancelled} from './sync-utils';
import {applicationVersion, complianceRuleSetVersion} from './version';
import {operatorIdentityLabel} from './operator-identity';
import type {DirectoryWithEntries, PortableRoot, StorageRoot} from './tracker-workflow-types';
import {createKeyedSerialQueue, writeBatchesWithBusyRetry} from './application/keyed-serial-queue';
import {browserFileExists} from './browser-rework';
import {decodeJsonResponse} from './infrastructure/runtime-decoders';
import {
  deliverErrorReport,
  newErrorReportId,
  savedErrorReportPath,
  type ErrorReportDelivery,
  type QueuedErrorReport
} from './application/error-report-delivery';
import {portableStorageRequest} from './infrastructure/portable-storage-request';
import {launcherHeaders, readLauncherControl} from './infrastructure/launcher-session-client';
import {
  decodeLeaseAcquireResponse,
  decodeLeaseRenewResponse,
  decodePendingPublicationStatus,
  type FullAccessWatch,
  type StartChecks,
  type LauncherControlResponse,
  type LeaseAcquireResponse
} from './infrastructure/portable-contracts';
import {pendingPublicationRefusal, staleTakeOverNotice} from './application/pending-publication';
import {notify} from './components/NotificationCenter';
import {auditEntryParts} from './application/audit-entry';
import {leaseRenewedRecently} from './application/lease-renewal';
import {fullRescanRefusal} from './application/start-checks';
import {
  isQuickLauncherStep,
  slowLauncherRequestNote,
  slowLauncherRequestRepeatMs,
  slowLauncherSource,
  slowNoticeClearMs,
  slowNoticeMs,
  type SlowSample
} from './application/slow-launcher-requests';

export const leaseRenewMs = 60 * 1000,
  leaseStaleMs = 3 * leaseRenewMs,
  leaseFile = 'tracker-active-session.json',
  backgroundSaveDebounceMs = 5000;
export const renamerQueueFilename = 'tracker-document-renamer-queue.json';
export const manifestFilename = 'information-system-user-tracker.json';
export const manifestChecksumFilename = checksumFilename(manifestFilename);
export const browserOperationalFilenames = [
  manifestFilename,
  manifestChecksumFilename,
  syncIndexFilename,
  syncIndexChecksumFilename,
  renamerQueueFilename,
  leaseFile
] as const;
export type TrackerWindow = Window & {
  __windowsUser?: string;
  __operatorFullName?: string;
  __portableHost?: boolean;
  __trackerSessionToken?: string;
  __trackerSessionId?: string;
  __trackerAccessMode?: AccessMode;
  __activeSystemId?: string;
  __systemRoots?: Map<string, StorageRoot>;
  showDirectoryPicker?: (options?: {mode?: 'read' | 'readwrite'}) => Promise<FileSystemDirectoryHandle>;
};
export const serverTrackerWindow = {} as TrackerWindow;
export const trackerWindow = () => (typeof window === 'undefined' ? serverTrackerWindow : (window as TrackerWindow));
export const systemRoots = () =>
  trackerWindow().__systemRoots ?? (trackerWindow().__systemRoots = new Map<string, StorageRoot>());
export const rootFor = (systemId?: string) => (systemId ? systemRoots().get(systemId) : undefined);
export const isPortableRoot = (root: StorageRoot): root is PortableRoot => 'kind' in root && root.kind === 'portable';
export const currentActor = () =>
  oneLine(
    operatorIdentityLabel(
      trackerWindow().__windowsUser || 'Browser Session (Unverified)',
      trackerWindow().__operatorFullName
    )
  );
export const portableNetworkWriteTimeoutMs = 10 * 60 * 1000;
export const shutdownPublicationTimeoutMs = 4 * 60 * 60 * 1000;
export const activePortableStorageRequests = new Map<string, string>();
/** When each launcher session last renewed or acquired its lease, keyed by system and session. */
const leaseRenewedAt = new Map<string, number>();
/**
 * When the last lease request the launcher accepted (an acquisition or renewal) started, keyed by system and session.
 * The launcher renewed the lease no earlier than that, so the page measures its renewal grace period from it.
 */
const leaseConfirmedAt = new Map<string, number>();
/** The launcher's latest Full Access check, from the last lease renewal it answered, keyed by system and session. */
const fullAccessWatches = new Map<string, FullAccessWatch | undefined>();
export function lastFullAccessWatch(root: StorageRoot, sessionId: string) {
  return isPortableRoot(root) ? fullAccessWatches.get(`${root.systemId}\u0000${sessionId}`) : undefined;
}
/** The launcher's start-up checks, from the last lease renewal it answered; undefined when that named none. */
const startChecksReports = new Map<string, StartChecks | undefined>();
export function lastStartChecks(root: StorageRoot, sessionId: string) {
  return isPortableRoot(root) ? startChecksReports.get(`${root.systemId}\u0000${sessionId}`) : undefined;
}
export function leaseConfirmedAtMs(root: StorageRoot, sessionId: string) {
  return isPortableRoot(root) ? leaseConfirmedAt.get(`${root.systemId}\u0000${sessionId}`) : undefined;
}
export function portableStorageActivity() {
  const labels = Array.from(activePortableStorageRequests.values());
  return {activeStorageRequests: labels.length, activeOperation: labels.at(-1) ?? ''};
}
export async function waitForPortableStorageIdle(
  onWaiting: (operation: string) => void,
  timeoutMs = shutdownPublicationTimeoutMs
) {
  const started = Date.now();
  for (;;) {
    const local = portableStorageActivity();
    let launcher: LauncherControlResponse = {activeStorageRequests: 0, longOperationActive: false};
    try {
      launcher = await readLauncherControl();
    } catch {}
    if (!storageWorkInProgress(local.activeStorageRequests, launcher)) return;
    if (Date.now() - started >= timeoutMs)
      throw new OperationTimeoutError(
        `The active storage operation did not finish within ${Math.ceil(timeoutMs / 60000)} minutes. The protected local copy remains available for recovery on the next launch.`
      );
    onWaiting(launcher.activeOperation || local.activeOperation || 'verified storage operation');
    await new Promise(resolve => window.setTimeout(resolve, 2000));
  }
}
/**
 * For the slow-response notice: quick launcher steps waiting now (by start time), quick steps that finished slowly,
 * and how long launcher check-ins took, which need only this PC.
 */
const quickStepsWaiting = new Map<symbol, number>(),
  slowQuickSteps: SlowSample[] = [],
  pcDelays: SlowSample[] = [];
let pcCheckStarted: number | undefined;
const keepRecent = (samples: SlowSample[], sample: SlowSample) => {
  samples.push(sample);
  for (
    let oldest = samples[0];
    oldest && (samples.length > 50 || sample.at - oldest.at >= slowNoticeClearMs);
    oldest = samples[0]
  )
    samples.shift();
};
/**
 * Times one launcher check-in, which answers from memory without touching the network share. It runs only while a
 * quick step is waiting or one was slow in the last minute, one at a time; a check-in still waiting counts for as long
 * as it has waited.
 */
export async function checkLauncherResponse() {
  const now = Date.now();
  if (
    pcCheckStarted !== undefined ||
    (!quickStepsWaiting.size && !slowQuickSteps.some(step => now - step.at < slowNoticeClearMs))
  )
    return;
  const started = (pcCheckStarted = now);
  try {
    await readLauncherControl();
  } catch {
  } finally {
    pcCheckStarted = undefined;
    keepRecent(pcDelays, {at: Date.now(), ms: Date.now() - started});
  }
}
/** What is answering slowly right now: this PC, the network share, both, or neither (undefined). */
export const launcherSlowSource = (now = Date.now()) =>
  slowLauncherSource(
    pcCheckStarted === undefined ? pcDelays : [...pcDelays, {at: now, ms: now - pcCheckStarted}],
    slowQuickSteps,
    Array.from(quickStepsWaiting.values()),
    now
  );
/** When each quick launcher step was last recorded as slow, so one slow period yields one entry per step. */
const slowStepReportedAt = new Map<string, number>();
function recordSlowLauncherRequest(
  systemId: string,
  stage: string,
  elapsedMs: number,
  alreadyRunning: string[],
  outcome: 'completed' | 'failed'
) {
  const note = slowLauncherRequestNote(stage, elapsedMs, alreadyRunning, outcome),
    key = `${systemId}\u0000${stage}`,
    now = Date.now();
  if (!note || now - (slowStepReportedAt.get(key) ?? -Infinity) < slowLauncherRequestRepeatMs) return;
  slowStepReportedAt.set(key, now);
  void writeErrorReport('Slow launcher request (diagnostic).', note, systemId).catch(() => undefined);
}
export async function portableRequest(root: PortableRoot, action: string, init?: PortableRequestInit) {
  // split always returns at least one element, so the default never applies.
  const [stage = ''] = action.split('?'),
    started = Date.now(),
    alreadyRunning = Array.from(activePortableStorageRequests.values()),
    waiting = isQuickLauncherStep(stage) ? Symbol(stage) : undefined;
  if (waiting) quickStepsWaiting.set(waiting, started);
  try {
    const response = await portableStorageRequest({
      systemId: root.systemId,
      action,
      init,
      networkWriteTimeoutMs: portableNetworkWriteTimeoutMs,
      launcherHeaders,
      onStart: (operationId, label) => activePortableStorageRequests.set(operationId, label),
      onFinish: operationId => activePortableStorageRequests.delete(operationId)
    });
    recordSlowLauncherRequest(root.systemId, stage, Date.now() - started, alreadyRunning, 'completed');
    return response;
  } catch (error) {
    // A timeout is already reported by whatever was waiting for it; a slow refusal or failure is recorded here.
    if (!(error instanceof PortableRequestTimeoutError))
      recordSlowLauncherRequest(root.systemId, stage, Date.now() - started, alreadyRunning, 'failed');
    // The launcher refused the lease, so the next save must renew instead of trusting the last renewal.
    if (error instanceof SessionLeaseLostError)
      for (const key of leaseRenewedAt.keys()) if (key.startsWith(`${root.systemId}\u0000`)) leaseRenewedAt.delete(key);
    throw error;
  } finally {
    if (waiting) {
      quickStepsWaiting.delete(waiting);
      if (Date.now() - started >= slowNoticeMs) keepRecent(slowQuickSteps, {at: Date.now(), ms: Date.now() - started});
    }
  }
}
export let lastAuditError = '';
export const pendingErrorReports: QueuedErrorReport[] = [];
/** Audit actions for a system whose folder is not mapped yet, such as setting it up; written to its log once it is mapped. */
export const pendingAudits: {systemId: string; action: string; atUtc: string}[] = [];
export type SessionLease = {sessionId: string; actor: string; updated: string; released?: boolean};
export async function readLease(root: StorageRoot) {
  if (isPortableRoot(root)) return null;
  try {
    const directory = await browserOperationalDirectory(root),
      handle = await directory.getFileHandle(leaseFile),
      file = await handle.getFile();
    if (file.size > 16 * 1024) throw new Error('The Full Access session file exceeds the size limit.');
    const value = JSON.parse(await file.text()) as Partial<SessionLease>;
    if (
      typeof value.sessionId === 'string' &&
      value.sessionId.length <= 100 &&
      typeof value.actor === 'string' &&
      value.actor.length <= 500 &&
      typeof value.updated === 'string' &&
      value.updated.length <= 50
    )
      return value as SessionLease;
  } catch (error) {
    if (!(error instanceof DOMException && error.name === 'NotFoundError'))
      void reportOperationalError('Session lease read failed.', error, trackerWindow().__activeSystemId, {
        audit: false
      });
  }
  return null;
}
export async function writeLease(root: FileSystemDirectoryHandle, lease: SessionLease) {
  const directory = await browserOperationalDirectory(root),
    handle = await directory.getFileHandle(leaseFile, {create: true}),
    writer = await handle.createWritable();
  await writer.write(JSON.stringify(lease, null, 2));
  await writer.close();
}
/**
 * Background Commit, BG-5: the launcher reports a stale pending Commit's marker that this session's acquire cleared
 * without asking (no activity for 7 days) once, with the next lease-acquire answer, even when the folder choice made
 * the acquire. Every acquire answer passes here, so no caller can drop that one report.
 */
function reportStaleTakeOver(result: LeaseAcquireResponse) {
  if (result.takenOver) notify(staleTakeOverNotice(result.takenOver), 'warning', 'Stale Pending Commit Taken Over');
}
export async function acquireLease(root: StorageRoot, sessionId: string): Promise<LeaseAcquireResponse> {
  if (isPortableRoot(root)) {
    const started = Date.now(),
      response = await portableRequest(root, `lease-acquire?session=${encodeURIComponent(sessionId)}`, {
        method: 'POST'
      }),
      result = await decodeJsonResponse(response, 'Lease acquisition', decodeLeaseAcquireResponse);
    if (result.acquired) leaseConfirmedAt.set(`${root.systemId}\u0000${sessionId}`, started);
    reportStaleTakeOver(result);
    return result;
  }
  const current = await readLease(root),
    fresh = current && !current.released && Date.now() - Date.parse(current.updated) < leaseStaleMs;
  if (fresh && current.sessionId !== sessionId)
    return {
      acquired: false,
      holder: {actor: current.actor, computer: 'Browser Folder Session', startedAtUtc: current.updated}
    };
  await writeLease(root, {sessionId, actor: currentActor(), updated: new Date().toISOString()});
  const verified = await readLease(root);
  return {acquired: verified?.sessionId === sessionId && !verified.released};
}
/**
 * Background Commit, BG-5: the audited take-over of a pending Commit's marker. The launcher takes the lease only when
 * the marker still names jobId (the job the operator confirmed), records the reason in the audit log and leaves a
 * notice for the original operator.
 */
export async function takeOverPendingPublication(
  root: PortableRoot,
  sessionId: string,
  jobId: string,
  reason: string
): Promise<LeaseAcquireResponse> {
  const started = Date.now(),
    response = await portableRequest(
      root,
      `lease-acquire?session=${encodeURIComponent(sessionId)}&override=${encodeURIComponent(jobId)}`,
      {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({reason})}
    ),
    result = await decodeJsonResponse(response, 'Lease acquisition', decodeLeaseAcquireResponse);
  if (result.acquired) leaseConfirmedAt.set(`${root.systemId}\u0000${sessionId}`, started);
  reportStaleTakeOver(result);
  return result;
}
/** The Read-Only banner's read of the marker (GET pending-publication). */
export async function readPendingPublication(root: PortableRoot) {
  return decodeJsonResponse(
    await portableRequest(root, 'pending-publication'),
    'Commit pending status',
    decodePendingPublicationStatus
  );
}
export function leaseHolderMessage(result: LeaseAcquireResponse) {
  if (result.pendingPublication) return pendingPublicationRefusal(result.pendingPublication);
  if (!result.holder) return 'Another operator currently holds Full Access for this information system.';
  const started = new Date(result.holder.startedAtUtc),
    time = Number.isNaN(started.getTime()) ? result.holder.startedAtUtc : started.toLocaleString();
  return `Full Access is currently held by ${result.holder.actor} on ${result.holder.computer} (session started ${time}).`;
}
export async function renewLease(root: StorageRoot, sessionId: string) {
  if (isPortableRoot(root)) {
    const started = Date.now(),
      response = await portableRequest(root, `lease-renew?session=${encodeURIComponent(sessionId)}`, {
        method: 'POST'
      }),
      result = await decodeJsonResponse(response, 'Lease renewal', decodeLeaseRenewResponse);
    if (result.renewed) leaseConfirmedAt.set(`${root.systemId}\u0000${sessionId}`, started);
    startChecksReports.set(`${root.systemId}\u0000${sessionId}`, result.startChecks);
    fullAccessWatches.set(`${root.systemId}\u0000${sessionId}`, result.fullAccess);
    return result.renewed;
  }
  const current = await readLease(root);
  if (
    current &&
    !current.released &&
    current.sessionId !== sessionId &&
    Date.now() - Date.parse(current.updated) < leaseStaleMs
  )
    return false;
  await writeLease(root, {sessionId, actor: currentActor(), updated: new Date().toISOString()});
  return true;
}
const leaseRenewalKey = (root: PortableRoot, sessionId: string) => `${root.systemId}\u0000${sessionId}`;
export async function renewOrReacquireLease(root: StorageRoot, sessionId: string): Promise<LeaseAcquireResponse> {
  const result = (await renewLease(root, sessionId)) ? {acquired: true} : await acquireLease(root, sessionId);
  if (isPortableRoot(root)) {
    if (result.acquired) leaseRenewedAt.set(leaseRenewalKey(root, sessionId), Date.now());
    else leaseRenewedAt.delete(leaseRenewalKey(root, sessionId));
  }
  return result;
}
export async function requireActiveLease(root: StorageRoot) {
  const sessionId = (window as unknown as {__trackerSessionId?: string}).__trackerSessionId;
  if (!sessionId)
    throw new SessionLeaseLostError('Full Access session identity is unavailable. Reconnect to continue.');
  // The launcher checks the lease again before it saves, so a renewal in the last minute or so is enough; renewing
  // again would only add a request that can wait behind others.
  if (isPortableRoot(root) && leaseRenewedRecently(leaseRenewedAt.get(leaseRenewalKey(root, sessionId)), Date.now()))
    return;
  const result = await renewOrReacquireLease(root, sessionId);
  if (!result.acquired) throw new SessionLeaseLostError(leaseHolderMessage(result));
}
/**
 * Asked before a Full Rescan with the launcher begins, while its saved review, the moves held for it and the queue are
 * untouched. The lease is renewed first, because the last report can be a minute old or from an earlier Full Access.
 */
export async function requireChecksForFullRescan(root: StorageRoot, sessionId: string) {
  if (!isPortableRoot(root)) return;
  const refusal = fullRescanRefusal(await currentStartChecks(root, sessionId));
  if (refusal) throw new StartChecksUnfinishedError(refusal);
}
/** The launcher's start-up checks now. A lease that had to be taken again names none, so it is renewed once more. */
async function currentStartChecks(root: PortableRoot, sessionId: string) {
  for (let attempt = 1; ; attempt++) {
    const lease = await renewOrReacquireLease(root, sessionId);
    if (!lease.acquired) throw new SessionLeaseLostError(leaseHolderMessage(lease));
    const checks = lastStartChecks(root, sessionId);
    if (checks || attempt === 2) return checks;
  }
}
/**
 * Does the first step of a Commit, which hands the queued file moves to the launcher. The launcher queues them at any
 * time, except a file in an older folder layout, which it moves at once and so refuses while the start-up checks run.
 * The Commit then waits for the checks and does the step again. Checks that did not pass keep the refusal.
 */
export async function afterStartChecks<T>(
  root: StorageRoot,
  sessionId: string,
  step: () => Promise<T>,
  onWait: () => void,
  signal?: AbortSignal,
  pollMs = 5000
): Promise<T> {
  try {
    return await step();
  } catch (error) {
    if (!(error instanceof StartChecksUnfinishedError) || !isPortableRoot(root)) throw error;
    let checks = await currentStartChecks(root, sessionId);
    while (checks?.state === 'running') {
      onWait();
      await new Promise(resolve => setTimeout(resolve, pollMs));
      throwIfSyncCancelled(signal);
      checks = await currentStartChecks(root, sessionId);
    }
    if (checks?.state !== 'passed') throw error;
  }
  return step();
}
export async function verifyBrowserAudit(directory: FileSystemDirectoryHandle) {
  const names: string[] = [];
  for await (const [name, entry] of (directory as DirectoryWithEntries).entries()) {
    if (entry.kind !== 'file' || !name.startsWith('audit-') || !name.endsWith('.jsonl')) continue;
    if (!/^audit-\d{4}-\d{2}-\d{2}\.jsonl$/.test(name)) throw new Error('An audit-log filename is invalid.');
    names.push(name);
  }
  if (names.length > 10000) throw new Error('The audit-log file count exceeds the verification limit.');
  let state: AuditChainState = {entries: 0, headHash: auditGenesisHash};
  const recent: AuditEntry[] = [];
  for (const name of names.sort()) {
    const text = await withReadRetry(
      async operationSignal => {
        throwIfSyncCancelled(operationSignal);
        const handle = await directory.getFileHandle(name),
          file = await handle.getFile();
        if (file.size <= 0 || file.size > 100 * 1024 * 1024)
          throw new Error(`${name} is empty or exceeds the audit-log size limit.`);
        const value = await file.text();
        throwIfSyncCancelled(operationSignal);
        return value;
      },
      {
        timeoutMs: 30000,
        retryTimeoutMs: 60000,
        message: `Audit verification could not read ${name} within 30 seconds.`,
        retryMessage: `Audit verification could not read ${name} after one retry within 60 seconds.`
      }
    );
    state = await verifyAuditText(text, state, name.slice(6, 16));
    for (const line of text.split(/\r?\n/).filter(Boolean)) {
      recent.push(JSON.parse(line) as AuditEntry);
      if (recent.length > 500) recent.shift();
    }
  }
  return {...state, files: names.length, legacyFiles: 0, recent: recent.reverse()};
}
export const queueAuditWrite = createKeyedSerialQueue();
export async function appendAudits(actions: string[], systemId = trackerWindow().__activeSystemId) {
  return queueAuditWrite(systemId ?? 'unmapped', () => appendAuditsNow(actions, systemId));
}
export async function appendAuditsNow(actions: string[], systemId = trackerWindow().__activeSystemId) {
  const h = rootFor(systemId),
    cleanActions = actions.flatMap(action => auditEntryParts(withoutPathLengthFile(action)));
  if (!h || !cleanActions.length) {
    if (!h && systemId && cleanActions.length) {
      const atUtc = new Date().toISOString();
      pendingAudits.push(...cleanActions.map(action => ({systemId, action, atUtc})));
      if (pendingAudits.length > 500) pendingAudits.splice(0, pendingAudits.length - 500);
    }
    lastAuditError = '';
    return true;
  }
  try {
    if (isPortableRoot(h)) {
      await writeBatchesWithBusyRetry(
        cleanActions,
        10000,
        batch =>
          portableRequest(h, 'audit-batch', {
            method: 'POST',
            headers: {'Content-Type': 'application/json'},
            body: JSON.stringify(batch)
          }),
        () => waitForPortableStorageIdle(() => undefined, portableNetworkWriteTimeoutMs),
        error => error instanceof PortableStorageBusyError
      );
      lastAuditError = '';
      return true;
    }
    const dir = await browserSupportDirectory(h, 'Audit Logs'),
      verified = await verifyBrowserAudit(dir);
    let state: AuditChainState = verified,
      requestedTime = Date.now();
    const daily = new Map<string, string[]>();
    for (const action of cleanActions) {
      if (state.lastTimestamp) requestedTime = Math.max(requestedTime, Date.parse(state.lastTimestamp) + 1);
      const entry = await buildAuditEntry(state, currentActor(), action, new Date(requestedTime).toISOString()),
        day = entry.timestampUtc.slice(0, 10),
        lines = daily.get(day);
      if (lines) lines.push(JSON.stringify(entry));
      else daily.set(day, [JSON.stringify(entry)]);
      state = {
        entries: entry.sequence,
        headHash: entry.entryHash,
        firstTimestamp: state.firstTimestamp ?? entry.timestampUtc,
        lastTimestamp: entry.timestampUtc
      };
      requestedTime++;
    }
    for (const [day, lines] of daily) {
      const file = await dir.getFileHandle(`audit-${day}.jsonl`, {create: true}),
        existing = await file.getFile(),
        w = await file.createWritable({keepExistingData: true});
      await w.write({type: 'write', position: existing.size, data: `${lines.join('\n')}\n`});
      await w.close();
    }
    lastAuditError = '';
    return true;
  } catch (error) {
    lastAuditError = oneLine(
      error instanceof Error ? error.message : 'The audit log could not be verified or extended.'
    );
    console.error('Unable to write or verify audit log', error);
    void reportOperationalError('Audit log write or verification failed.', error, systemId, {audit: false});
    return false;
  }
}
export const appendAudit = (action: string, systemId = trackerWindow().__activeSystemId) =>
  appendAudits([action], systemId);
/** Each entry carries a Report ID; a queued report written later passes the ID it was given, so the two can be matched. */
export async function writeErrorReport(
  context: string,
  detail: string,
  systemId?: string,
  reportId = newErrorReportId(new Date().toISOString(), crypto.randomUUID())
) {
  const root = systemId ? rootFor(systemId) : undefined;
  if (!root) return '';
  const generatedAtUtc = new Date().toISOString(),
    day = generatedAtUtc.slice(0, 10),
    filename = `error-report-${day}.txt`,
    body = [
      `R.A.P.T.O.R. Error Entry`,
      `Application: Role-Based Access Personnel Tracking & Oversight - RockNet`,
      `Report ID: ${reportId}`,
      `Generation Time UTC: ${generatedAtUtc}`,
      `Windows Operator: ${currentActor()}`,
      `Application Version: ${applicationVersion}`,
      `Rule-Set Version: ${complianceRuleSetVersion}`,
      `Information System ID: ${systemId ?? 'Unavailable'}`,
      `Context: ${oneLine(context)}`,
      'Details:',
      errorReportText(detail),
      '',
      'Review this daily report in Notepad. Preserve it with inspection records if an error affected evidence processing.'
    ].join('\r\n');
  if (isPortableRoot(root)) {
    // A system other than the session's own (held only briefly) has no Commit here, so its entry is written now.
    const direct = systemId !== trackerWindow().__activeSystemId ? '&direct=1' : '',
      response = await portableRequest(root, `error-report?filename=${encodeURIComponent(filename)}${direct}`, {
        method: 'POST',
        headers: {'Content-Type': 'text/plain; charset=utf-8'},
        body
      });
    // portableRequest throws on a non-2xx reply; a 2xx reply means the launcher appended the entry.
    return savedErrorReportPath(response, filename);
  }
  const directory = await browserSupportDirectory(root, 'Error Reports'),
    file = await directory.getFileHandle(filename, {create: true}),
    existing = await file.getFile(),
    entry = `${existing.size ? '\r\n' : ''}${body}\r\n`,
    entryBytes = new TextEncoder().encode(entry);
  if (existing.size + entryBytes.byteLength > 100 * 1024 * 1024)
    throw new Error('The daily error report exceeds the 100 MB safety limit.');
  const writer = await file.createWritable({keepExistingData: true});
  try {
    await writer.write({type: 'write', position: existing.size, data: entry});
    await writer.close();
  } catch (error) {
    await writer.abort().catch(() => undefined);
    throw error;
  }
  return `System/Error Reports/${filename}`;
}
export function queueErrorReport(context: string, detail: string, reportId: string) {
  pendingErrorReports.push({context: oneLine(context), detail: errorReportText(detail), reportId});
  if (pendingErrorReports.length > 200) pendingErrorReports.shift();
}
function errorReportNote(delivery: ErrorReportDelivery, reportId: string, mapped: boolean, timeoutMs: number) {
  if (delivery.state === 'written') return `\n\nError Report: ${delivery.path}`;
  if (!mapped) return '\n\nThe error was queued and will be written after an information system is mapped.';
  if (delivery.state === 'pending')
    return `\n\nThe text error report was still being written after ${timeoutMs / 1000} seconds. It is queued only if that write fails. Report ID: ${reportId}`;
  if (delivery.state === 'unconfirmed')
    return `\n\nThe launcher did not confirm the text error report in time. It may already be in today's error report file, so it was not queued again. Report ID: ${reportId}`;
  return `\n\nThe error was queued because the text error report could not be written. It is written with the same Report ID when the system folder is mapped or restored. Report ID: ${reportId}`;
}
export async function reportOperationalError(
  context: string,
  error: unknown,
  systemId = trackerWindow().__activeSystemId,
  options?: {audit?: boolean; fallback?: string}
) {
  const refusal = startChecksRefusal(error, context);
  if (refusal) return refusal;
  const detail = errorDetail(error, options?.fallback),
    reportDetail = errorReportDetail(error, options?.fallback),
    root = systemId ? rootFor(systemId) : undefined,
    reportId = newErrorReportId(new Date().toISOString(), crypto.randomUUID());
  console.error(context, error);
  const persistenceTimeoutMs = root && isPortableRoot(root) ? 60_000 : 10_000,
    bounded = <T>(operation: () => Promise<T>, message: string) =>
      withOperationTimeout(() => operation(), {timeoutMs: persistenceTimeoutMs, message});
  if (!root) queueErrorReport(context, reportDetail, reportId);
  // One write per report, queued only if that write really fails: a slow write may still land in the daily file.
  const reportPromise: Promise<ErrorReportDelivery> = root
    ? deliverErrorReport({
        write: () => writeErrorReport(context, reportDetail, systemId, reportId),
        queue: () => queueErrorReport(context, reportDetail, reportId),
        timeoutMs: persistenceTimeoutMs
      })
    : Promise.resolve({state: 'queued', path: ''});
  const auditPromise =
    options?.audit !== false && systemId && root
      ? bounded(
          () => appendAudit(errorAuditAction(context, detail), systemId),
          `The audit error entry could not be written within ${persistenceTimeoutMs / 1000} seconds.`
        ).catch(error => {
          lastAuditError = errorDetail(error, 'The audit error entry timed out.');
          return false;
        })
      : Promise.resolve(false);
  const [delivery, auditOk] = await Promise.all([reportPromise, auditPromise]);
  const audit: 'recorded' | 'unavailable' | 'failed' | 'skipped' =
      options?.audit === false ? 'skipped' : !systemId || !root ? 'unavailable' : auditOk ? 'recorded' : 'failed',
    base = detailedErrorMessage(context, detail, audit, audit === 'failed' ? lastAuditError : '');
  return {
    detail,
    audit,
    errorReport: delivery.path,
    message: `${base}${errorReportNote(delivery, reportId, !!root, persistenceTimeoutMs)}`
  };
}
export async function browserSystemDirectory(root: FileSystemDirectoryHandle) {
  return root.getDirectoryHandle('System', {create: true});
}
export const browserOperationalMigrations = new WeakMap<
  FileSystemDirectoryHandle,
  Promise<FileSystemDirectoryHandle>
>();
export async function browserOperationalDirectory(root: FileSystemDirectoryHandle) {
  const existing = browserOperationalMigrations.get(root);
  if (existing) return existing;
  const migration = (async () => {
    const system = await browserSystemDirectory(root);
    for (const name of browserOperationalFilenames)
      try {
        const sourceHandle = await root.getFileHandle(name),
          source = await sourceHandle.getFile(),
          sourceBytes = new Uint8Array(await source.arrayBuffer());
        let target: string = name;
        if (await browserFileExists(system, target)) {
          const destination = await system.getFileHandle(target),
            destinationBytes = new Uint8Array(await (await destination.getFile()).arrayBuffer());
          if ((await sha256Bytes(sourceBytes)) === (await sha256Bytes(destinationBytes))) {
            await root.removeEntry(name);
            continue;
          }
          const dot = name.lastIndexOf('.'),
            stem = dot > 0 ? name.slice(0, dot) : name,
            extension = dot > 0 ? name.slice(dot) : '';
          target = `${stem}_Legacy_${crypto.randomUUID().slice(0, 8)}${extension}`;
        }
        const destination = await system.getFileHandle(target, {create: true}),
          writer = await destination.createWritable();
        try {
          await writer.write(sourceBytes);
          await writer.close();
          const written = new Uint8Array(await (await destination.getFile()).arrayBuffer());
          if ((await sha256Bytes(written)) !== (await sha256Bytes(sourceBytes)))
            throw new Error('An operational-file migration failed SHA-256 verification.');
          await root.removeEntry(name);
        } catch (error) {
          await writer.abort().catch(() => undefined);
          await system.removeEntry(target).catch(() => undefined);
          throw error;
        }
      } catch (error) {
        if (!(error instanceof DOMException && error.name === 'NotFoundError')) throw error;
      }
    return system;
  })();
  browserOperationalMigrations.set(root, migration);
  try {
    return await migration;
  } catch (error) {
    browserOperationalMigrations.delete(root);
    throw error;
  }
}
export async function browserSupportDirectory(
  root: FileSystemDirectoryHandle,
  name:
    'Audit Logs' | 'backup' | 'Reports' | 'Sync Journals' | 'Storage Transactions' | 'Archive Review' | 'Error Reports'
) {
  return (await browserSystemDirectory(root)).getDirectoryHandle(name, {create: true});
}
