import {
  BackgroundCommitRefusedError,
  CommitInProgressError,
  commitStartRefusedPrefix,
  LeftCommitJobError,
  leftCommitJobRefusal,
  PortableRequestTimeoutError,
  PortableRequestUnconfirmedError,
  PortableStorageBusyError,
  SessionLeaseLostError,
  portableErrorMessage,
  portableFetch,
  startChecksError,
  type PortableRequestInit
} from '../portable-request-utils.ts';
import {decodeStorageOperationReceipt} from './portable-contracts.ts';
import {decodeJsonResponse} from './runtime-decoders.ts';

type StorageRequestOptions = {
  systemId: string;
  action: string;
  init?: PortableRequestInit | undefined;
  networkWriteTimeoutMs: number;
  launcherHeaders: (initial?: HeadersInit) => Headers;
  onStart: (operationId: string, stage: string) => void;
  onFinish: (operationId: string) => void;
  reconciliationPollDelayMs?: number;
  /** How long one lease renewal attempt may take; tests shorten it. */
  leaseRenewTimeoutMs?: number;
  /** How long to keep asking whether a timed-out change was applied; tests shorten it. */
  confirmationWaitMs?: number;
  /** Replaces every quick step's per-attempt limit; tests shorten it. */
  quickStepTimeoutMs?: number;
};

/**
 * Per-attempt limits for steps that normally answer within a second. A stalled attempt is retried on a fresh request
 * rather than holding the screen for the general five minutes. Steps that read from memory or the local disk get
 * 20 seconds (45 when they can wait up to 30 seconds behind other work for the system); steps that read the shared
 * folder get 60.
 */
export const quickStepTimeouts: Readonly<Record<string, {method: 'GET' | 'POST'; timeoutMs: number}>> = {
  'lease-acquire': {method: 'POST', timeoutMs: 60_000},
  organizations: {method: 'GET', timeoutMs: 60_000},
  'last-logon': {method: 'GET', timeoutMs: 60_000},
  'last-results': {method: 'GET', timeoutMs: 45_000},
  'sync-job': {method: 'GET', timeoutMs: 20_000},
  operators: {method: 'GET', timeoutMs: 20_000},
  'workspace-progress': {method: 'GET', timeoutMs: 20_000},
  // Polled while a background Commit runs; a launcher that stopped answering is noticed within a few reads.
  'commit-status': {method: 'GET', timeoutMs: 20_000},
  // The Read-Only banner's read of the Commit pending marker in the system folder.
  'pending-publication': {method: 'GET', timeoutMs: 60_000}
};

/**
 * After a change times out, the page keeps asking the launcher this long whether it was applied, because the
 * launcher may still finish it (for example once the work ahead of it is done).
 */
export const timedOutChangeConfirmationMs = 2 * 60 * 1000;
const timeoutStem = (error: PortableRequestTimeoutError) =>
  error.message.replace(/ The request was stopped in the browser.*$/, '');
/** A timed-out read or lease step changed no records, so the operator can simply try again. */
export function nothingSavedTimeout(error: PortableRequestTimeoutError) {
  return new PortableRequestTimeoutError(`${timeoutStem(error)} Nothing was saved, so it is safe to try again.`);
}
/** A timed-out change the launcher never confirmed: it may still be applied, so the operator checks before redoing it. */
export function unconfirmedChangeTimeout(error: PortableRequestTimeoutError, waitedMs: number) {
  const waited =
    waitedMs >= 60_000
      ? `${Math.round(waitedMs / 60_000)} more minute${Math.round(waitedMs / 60_000) === 1 ? '' : 's'}`
      : `${Math.round(waitedMs / 1000)} more seconds`;
  return new PortableRequestTimeoutError(
    `${timeoutStem(error)} The launcher had not confirmed the change after ${waited} either, so it may still be applied. Reopen the record to see whether it took before trying again.`
  );
}

/**
 * A lease renewal is answered from the launcher's memory, so it finishes in milliseconds. Each attempt gets this
 * long, and a stuck one is retried on a fresh request, instead of holding a save for the general five minutes.
 */
export const leaseRenewAttemptTimeoutMs = 15_000;

function reconciliationDelay(delayMs: number, signal?: AbortSignal | null) {
  return new Promise<void>((resolve, reject) => {
    if (signal?.aborted) {
      const error = new Error('The operation was stopped.');
      error.name = 'AbortError';
      reject(error);
      return;
    }
    const timer = setTimeout(done, Math.max(1, delayMs));
    function done() {
      signal?.removeEventListener('abort', cancel);
      resolve();
    }
    function cancel() {
      clearTimeout(timer);
      const error = new Error('The operation was stopped.');
      error.name = 'AbortError';
      reject(error);
    }
    signal?.addEventListener('abort', cancel, {once: true});
  });
}

export async function portableStorageRequest(options: StorageRequestOptions) {
  const {
      systemId,
      action,
      init,
      networkWriteTimeoutMs,
      launcherHeaders,
      onStart,
      onFinish,
      reconciliationPollDelayMs = 1000,
      leaseRenewTimeoutMs = leaseRenewAttemptTimeoutMs,
      confirmationWaitMs = timedOutChangeConfirmationMs,
      quickStepTimeoutMs
    } = options,
    method = (init?.method ?? 'GET').toUpperCase(),
    // The action up to its query string, as split('?')[0] gives it.
    stage = action.includes('?') ? action.slice(0, action.indexOf('?')) : action,
    leaseRenewal = method === 'POST' && stage === 'lease-renew',
    ownQuickStep = Object.hasOwn(quickStepTimeouts, stage) ? quickStepTimeouts[stage] : undefined,
    quickStep = ownQuickStep?.method === method ? ownQuickStep : undefined,
    // Renewing or acquiring the same session's lease again is harmless, and the quick steps are reads.
    retrySafe =
      leaseRenewal ||
      !!quickStep ||
      (method === 'GET' &&
        /^(?:manifest|scan|locations|backups|verify|audit-view|last-logon|recovery|catalog-recovery|workspace-progress|file|organizations|evidence-status|evidence-pdf-status|evidence-exists)(?:[?]|$)/.test(
          action
        )),
    operationId = crypto.randomUUID(),
    headers = launcherHeaders(init?.headers);
  headers.set('X-Tracker-Operation-Id', operationId);
  const timeoutMs = leaseRenewal
      ? leaseRenewTimeoutMs
      : quickStep
        ? (quickStepTimeoutMs ?? quickStep.timeoutMs)
        : stage === 'scan' ||
            stage === 'rework-retention' ||
            stage === 'sync-pipeline' ||
            stage === 'workspace-publish' ||
            // The launcher lets commit-start wait as long as workspace-publish behind other work on the system.
            stage === 'commit-start'
          ? 4 * 60 * 60 * 1000
          : stage === 'select' ||
              stage === 'select-readonly' ||
              stage.startsWith('unarchive-select') ||
              stage === 'restore'
            ? 15 * 60 * 1000
            : stage === 'manifest' ||
                stage === 'csv' ||
                stage === 'state-commit' ||
                stage === 'audit-batch' ||
                stage === 'organize-batch' ||
                stage === 'normalize-batch' ||
                stage === 'evidence-batch'
              ? networkWriteTimeoutMs
              : stage === 'evidence' || stage === 'evidence-pdf' || stage === 'file'
                ? 5 * 60 * 1000
                : stage === 'evidence-status' || stage === 'evidence-pdf-status'
                  ? 90_000
                  : 5 * 60 * 1000,
    requestInit = {credentials: 'same-origin' as const, cache: 'no-store' as const, ...init, headers};
  onStart(operationId, stage.replaceAll('-', ' '));
  try {
    let response: Response;
    try {
      response = await portableFetch(
        fetch,
        `/api/storage/${encodeURIComponent(systemId)}/${action}`,
        action,
        requestInit,
        retrySafe,
        750,
        timeoutMs
      );
    } catch (error) {
      const mayHaveCompleted =
        (method === 'POST' || method === 'DELETE') &&
        !['select', 'select-readonly'].includes(stage) &&
        !stage.startsWith('lease-') &&
        !init?.signal?.aborted;
      if (!mayHaveCompleted)
        throw error instanceof PortableRequestTimeoutError && !init?.signal?.aborted
          ? nothingSavedTimeout(error)
          : error;
      // commit-start too: the launcher may still take it after a timeout, and the receipt then carries the job id.
      const durablePublication = stage === 'workspace-publish' || stage === 'audit-batch' || stage === 'commit-start',
        // A lost connection is checked for ten seconds; a timeout keeps asking longer, since the launcher may still be
        // working through the change.
        timedOut = error instanceof PortableRequestTimeoutError,
        confirmationStarted = Date.now(),
        detectionDeadline = confirmationStarted + (timedOut && !durablePublication ? confirmationWaitMs : 10_000);
      let observedRunning = false,
        // True once a status reply showed the launcher neither running, finishing nor failing this operation.
        observedUnknown = false,
        recoveryDeadline = durablePublication ? Date.now() + timeoutMs : Date.now();
      do {
        let backgroundFailure: Error | undefined;
        try {
          const receiptResponse = await portableFetch(
            fetch,
            `/api/storage/${encodeURIComponent(systemId)}/operation-status?operation=${encodeURIComponent(operationId)}`,
            'operation status',
            {credentials: 'same-origin', cache: 'no-store', headers: launcherHeaders(), signal: init?.signal},
            true,
            500,
            30_000
          );
          if (receiptResponse.ok) {
            const receipt = await decodeJsonResponse(
              receiptResponse,
              'Storage operation receipt',
              decodeStorageOperationReceipt,
              2 * 1024 * 1024 + 4096
            );
            if (receipt.completed && receipt.action === stage && receipt.responseAvailable && receipt.response)
              return new Response(receipt.response, {
                status: 200,
                headers: {
                  'Content-Type': 'application/json; charset=utf-8',
                  'X-RAPTOR-Reconciled-Operation': operationId
                }
              });
            if (receipt.failed && receipt.action === stage)
              backgroundFailure = new Error(
                receipt.message || `The background ${stage.replaceAll('-', ' ')} operation failed.`
              );
            if (!receipt.completed && !receipt.running && !receipt.failed) observedUnknown = true;
            if (receipt.running && receipt.action === stage) {
              observedRunning = true;
              onStart(operationId, `${stage.replaceAll('-', ' ')} · reconnecting`);
              if (receipt.startedAtUtc) {
                const started = Date.parse(receipt.startedAtUtc);
                if (Number.isFinite(started)) recoveryDeadline = Math.min(recoveryDeadline, started + timeoutMs);
              }
            }
          }
        } catch (receiptError) {
          if (init?.signal?.aborted) throw receiptError;
          // A transient status-read failure must not turn a known-running durable
          // publication into a false Session Commit failure.
        }
        if (backgroundFailure) throw backgroundFailure;
        if (
          durablePublication
            ? (!observedRunning && Date.now() >= detectionDeadline) ||
              (observedRunning && Date.now() >= recoveryDeadline)
            : !timedOut || Date.now() >= detectionDeadline
        )
          break;
        await reconciliationDelay(reconciliationPollDelayMs, init?.signal);
      } while (true);
      if (timedOut && !durablePublication) throw unconfirmedChangeTimeout(error, Date.now() - confirmationStarted);
      // Error reports only: the launcher took the entry and was still writing it, or its status could not be read, so
      // it may yet be in the daily file. Every other request keeps its plain connection error.
      if (stage === 'error-report' && (observedRunning || !observedUnknown))
        throw new PortableRequestUnconfirmedError(error);
      throw error;
    }
    if (!response.ok) {
      const message = portableErrorMessage((await response.text()).replace(/[\r\n\0]+/g, ' ').trim(), operationId);
      if (response.status === 503) throw new PortableStorageBusyError(message);
      if (response.status === 409 && /^Commit in progress/.test(message)) throw new CommitInProgressError(message);
      if (response.status === 409 && leftCommitJobRefusal.test(message)) throw new LeftCommitJobError(message);
      const refused = response.status === 409 ? startChecksError(message) : undefined;
      if (refused) throw refused;
      if (response.status === 403 && /exclusive Full Access lease/i.test(message))
        throw new SessionLeaseLostError(message);
      // Only commit-start's marked refusal: answered before any job existed (see BackgroundCommitRefusedError).
      if (stage === 'commit-start' && response.status === 409 && message.startsWith(commitStartRefusedPrefix))
        throw new BackgroundCommitRefusedError(message.slice(commitStartRefusedPrefix.length));
      throw new Error(message);
    }
    return response;
  } finally {
    onFinish(operationId);
  }
}
