type PortableFetcher = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>;
/** Request options for launcher calls; `signal` may be left undefined because every call replaces it with its own timeout signal. */
export type PortableRequestInit = Omit<RequestInit, 'signal'> & {signal?: AbortSignal | null | undefined};

export const portablePresenceHeartbeatMs = 15_000;

export function startPortablePresenceHeartbeat(send: () => Promise<unknown>, intervalMs = portablePresenceHeartbeatMs) {
  let stopped = false,
    pending = false;
  const beat = () => {
    if (stopped || pending) return;
    pending = true;
    void Promise.resolve()
      .then(send)
      .catch(() => undefined)
      .finally(() => {
        pending = false;
      });
  };
  beat();
  const timer = setInterval(beat, Math.max(1, intervalMs));
  return () => {
    stopped = true;
    clearInterval(timer);
  };
}

export class PortableRequestTimeoutError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'PortableRequestTimeoutError';
  }
}

/**
 * An error-report write whose connection was lost after the launcher took it: the launcher reported it still running,
 * or its status could not be read, so the entry may yet be in the daily file. The message and stack are the original
 * connection error's.
 */
export class PortableRequestUnconfirmedError extends Error {
  constructor(cause: unknown) {
    super(cause instanceof Error ? cause.message : String(cause), {cause});
    this.name = 'PortableRequestUnconfirmedError';
    if (cause instanceof Error && cause.stack) this.stack = cause.stack;
  }
}

export class PortableStorageBusyError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'PortableStorageBusyError';
  }
}

/**
 * The launcher refused a save because the file of a background Commit that could not start is still on this computer
 * (409, LeftCommitJobMessage in PortableCommitJobLeftFile.cs). It is refused only until the file is gone, so the automatic
 * save tries it again. The name stays 'Error', which errorDetail does not put before the message.
 */
export class LeftCommitJobError extends PortableStorageBusyError {
  constructor(message: string) {
    super(message);
    this.name = 'Error';
  }
}
export const leftCommitJobRefusal = /^Nothing was saved: a background Commit could not start\b/;

/** The launcher refused a change because a background Commit of this system is still publishing (409). */
export class CommitInProgressError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'CommitInProgressError';
  }
}

/**
 * An action that has to wait for the copies of the last Commit did not start (refuseDuringCopies in late-copies.ts).
 * Nothing failed and nothing was recorded. The name stays 'Error', which errorDetail does not put before the message.
 */
export class CommitCopiesRunningError extends Error {}

/**
 * The launcher refused a change to the system folder because of the start-up checks (409, StartChecksRefusalText in
 * PortableStartChecks.cs): they have not passed, they found a problem, or their record on this computer could not be
 * read. The same request can pass later, so work that waits in a queue stays there (stopsQueuedMoves). The name stays
 * 'Error', which errorDetail does not put before the message.
 */
export class StartChecksRefusedError extends Error {}
/**
 * The refusal while the checks have not finished. Nothing failed and nothing was changed, so the operator gets the
 * launcher's words as they are, without an error report or an audit entry.
 */
export class StartChecksUnfinishedError extends StartChecksRefusedError {}
const startChecksUnfinished = /^The start-up checks (?:are still running|of the system folder have not finished)\b/,
  startChecksRefused =
    /^(?:A check of the system folder found a problem|The record of the start-up checks kept on this computer)\b.*\bthis change to the system folder was not made\b/i;
/**
 * The error of a refusal because of the start-up checks, or undefined for any other text. The text is that of a 409,
 * or of one file in a batch, which has no status of its own.
 */
export const startChecksError = (message: string) =>
  startChecksUnfinished.test(message)
    ? new StartChecksUnfinishedError(message.replace(/\s*Operation ID:.*$/i, ''))
    : startChecksRefused.test(message)
      ? new StartChecksRefusedError(message)
      : undefined;
/**
 * What reportOperationalError answers for that refusal, and for an action that waits for the copies of the last Commit:
 * the words of the refusal first, then what they were about.
 */
export const startChecksRefusal = (error: unknown, context: string) =>
  error instanceof StartChecksUnfinishedError || error instanceof CommitCopiesRunningError
    ? {
        detail: error.message,
        audit: 'skipped' as const,
        errorReport: '',
        message: `${error.message}\n\n${context}`
      }
    : undefined;

/**
 * The mark the launcher puts on a commit-start refusal answered before any job existed (409, LauncherPolicy's
 * CommitStartRefusedPrefix): background Commit switched off or not offered, Offline Files, a saved job it could not
 * read, or Full Access not handed over after the new job file was deleted.
 */
export const commitStartRefusedPrefix = 'Background Commit did not start: ';

/**
 * commit-start answered with the launcher's refusal mark (commitStartRefusedPrefix), so no job took the Commit and the
 * page can commit in the foreground. The message is the reason without the mark. Any other commit-start failure keeps
 * its own error, since a job may hold the Commit.
 */
export class BackgroundCommitRefusedError extends Error {
  constructor(reason: string) {
    super(reason);
    this.name = 'BackgroundCommitRefusedError';
  }
}

export class SessionLeaseLostError extends Error {
  constructor(message = 'This tracker session is disconnected because another operator is active.') {
    super(message);
    this.name = 'SessionLeaseLostError';
  }
}

/**
 * The errors that must stop the file moves that record changes queued. They say nothing about one file, and the queued
 * request that met one must stay in the queue for a later Commit.
 */
export const stopsQueuedMoves = (error: unknown) =>
  error instanceof SessionLeaseLostError || error instanceof StartChecksRefusedError;

export function portableActionLabel(action: string) {
  // The action up to its query string, as split('?')[0] gives it.
  const value = (action.includes('?') ? action.slice(0, action.indexOf('?')) : action)
    .replace(/[^A-Za-z0-9_-]+/g, ' ')
    .replace(/[-_]+/g, ' ')
    .trim();
  return (value || 'storage request').slice(0, 100);
}

/**
 * sha256 is the hash of the file (ArchiveCandidate.sha256), which lets the launcher queue the archive of a committed
 * file without reading it from the system folder. fullRescanRun says a Full Rescan run asks: the launcher then holds the
 * move while the run's review is open (portable-launcher/PortableShareMovesRun.cs). dropFromRecords says the caller drops the file from the records (ArchiveCandidate.dropFromRecords).
 */
export function portableArchiveAction(
  path: string,
  requestedFilename?: string,
  allowReworkSource = false,
  sha256?: string,
  fullRescanRun = false,
  dropFromRecords = false
) {
  return `archive?path=${encodeURIComponent(path)}&filename=${encodeURIComponent(requestedFilename ?? '')}&rework=${allowReworkSource ? '1' : '0'}${sha256 ? `&sha256=${encodeURIComponent(sha256)}` : ''}${fullRescanRun ? '&fullRescan=1' : ''}${dropFromRecords ? '&dropFromRecords=1' : ''}`;
}

/**
 * The relabel of a User Record's file (relabel-user, restore-saar, a matched user, an identity edit). The launcher
 * queues the move of a committed file for the next Commit; fullRescanRun as for portableArchiveAction. sha256 is the recorded hash, sent empty when there is none.
 * unrecorded: sent for a file whose relabel waits already (path is its new name), when Apply leaves it out of the
 * records on purpose; Commit then renames it with no record.
 */
export function portableRelabelAction(
  path: string,
  organization: string,
  kind: string,
  filename: string,
  sha256: string,
  fullRescanRun = false,
  unrecorded = false
) {
  return `relabel-user-evidence?path=${encodeURIComponent(path)}&organization=${encodeURIComponent(organization)}&kind=${encodeURIComponent(kind)}&filename=${encodeURIComponent(filename)}&sha256=${encodeURIComponent(sha256)}${fullRescanRun ? '&fullRescan=1' : ''}${unrecorded ? '&unrecorded=1' : ''}`;
}

/**
 * Organize (into a document-type folder) and Normalize (rename in place, also clearing a REWORK marker) of one file.
 * The launcher queues the move of a committed file for the next Commit. fullRescanRun as for portableArchiveAction; the
 * new name is then also looked up on the system folder.
 */
export function portableOrganizeAction(path: string, folder: string, fullRescanRun = false) {
  return `organize?path=${encodeURIComponent(path)}&folder=${encodeURIComponent(folder)}${fullRescanRun ? '&fullRescan=1' : ''}`;
}

export function portableNormalizeAction(path: string, filename: string, fullRescanRun = false) {
  return `normalize-date?path=${encodeURIComponent(path)}&filename=${encodeURIComponent(filename)}${fullRescanRun ? '&fullRescan=1' : ''}`;
}

/**
 * Rework of one correction file. The launcher leaves the system folder unchanged: it extracts a ZIP's PDF in the local
 * copy only and queues the REWORK name of a PDF for the next Commit. fullRescanRun says a Full Rescan run asks.
 */
export function portableReworkAction(path: string, fullRescanRun = false) {
  return `rework?path=${encodeURIComponent(path)}${fullRescanRun ? '&fullRescan=1' : ''}`;
}

export function portableErrorMessage(serverMessage: string, operationId: string) {
  const message = serverMessage.trim() || 'The Windows storage service request failed.';
  return /(?:^|\s)Operation ID:/i.test(message) ? message : `${message} Operation ID: ${operationId}.`;
}

function aborted(error: unknown, signal?: AbortSignal | null) {
  return (
    signal?.aborted === true ||
    (error instanceof DOMException && error.name === 'AbortError') ||
    (error instanceof Error && error.name === 'AbortError')
  );
}

function wait(delayMs: number, signal?: AbortSignal | null) {
  return new Promise<void>((resolve, reject) => {
    if (signal?.aborted) {
      const error = new Error('The operation was stopped.');
      error.name = 'AbortError';
      reject(error);
      return;
    }
    const timer = setTimeout(done, Math.max(0, delayMs));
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

async function timedFetch(
  fetcher: PortableFetcher,
  url: string,
  action: string,
  init: PortableRequestInit | undefined,
  timeoutMs: number
) {
  const external = init?.signal,
    controller = new AbortController(),
    stage = portableActionLabel(action);
  let timedOut = false;
  if (external?.aborted) {
    const error = new Error('The operation was stopped.');
    error.name = 'AbortError';
    throw error;
  }
  let timer: ReturnType<typeof setTimeout> | undefined,
    cancelReject: (error: Error) => void = () => undefined;
  const cancelled = new Promise<never>((_resolve, reject) => {
      cancelReject = reject;
    }),
    cancel = () => {
      controller.abort();
      const error = new Error('The operation was stopped.');
      error.name = 'AbortError';
      cancelReject(error);
    },
    timeout =
      timeoutMs > 0
        ? new Promise<never>((_resolve, reject) => {
            timer = setTimeout(() => {
              timedOut = true;
              controller.abort();
              reject(
                new PortableRequestTimeoutError(
                  `The local Windows launcher did not finish ${stage} within ${Math.ceil(timeoutMs / 1000)} seconds. The request was stopped in the browser and its operation ID can be used to reconcile any late filesystem completion.`
                )
              );
            }, timeoutMs);
          })
        : undefined;
  external?.addEventListener('abort', cancel, {once: true});
  try {
    const request = fetcher(url, {...init, signal: controller.signal}),
      pending = [request, cancelled, ...(timeout ? [timeout] : [])];
    return await Promise.race(pending);
  } catch (error) {
    if (timedOut && !(error instanceof PortableRequestTimeoutError))
      throw new PortableRequestTimeoutError(
        `The local Windows launcher did not finish ${stage} within ${Math.ceil(timeoutMs / 1000)} seconds. The request was stopped in the browser and its operation ID can be used to reconcile any late filesystem completion.`
      );
    throw error;
  } finally {
    if (timer !== undefined) clearTimeout(timer);
    external?.removeEventListener('abort', cancel);
  }
}

export async function portableFetch(
  fetcher: PortableFetcher,
  url: string,
  action: string,
  init?: PortableRequestInit,
  retrySafe = false,
  delayMs = 200,
  timeoutMs = 120000
) {
  const attempts = retrySafe ? 5 : 1,
    transientStatuses = new Set([408, 425, 429, 502, 503, 504]);
  for (let attempt = 1; attempt <= attempts; attempt++)
    try {
      const response = await timedFetch(fetcher, url, action, init, timeoutMs);
      if (retrySafe && attempt < attempts && transientStatuses.has(response.status)) {
        const retryAfter = response.headers.get('Retry-After'),
          seconds = retryAfter && /^\d+$/.test(retryAfter) ? Number(retryAfter) : 0;
        await response.body?.cancel().catch(() => undefined);
        await wait(
          seconds ? Math.min(10_000, seconds * 1000) : Math.min(8000, delayMs * Math.pow(2, attempt - 1)),
          init?.signal
        );
        continue;
      }
      return response;
    } catch (error) {
      if (aborted(error, init?.signal)) throw error;
      if (attempt < attempts) {
        await wait(Math.min(8000, delayMs * Math.pow(2, attempt - 1)), init?.signal);
        continue;
      }
      const stage = portableActionLabel(action),
        suffix = attempts === 1 ? '' : ` after ${attempts - 1} safe retries`;
      if (error instanceof PortableRequestTimeoutError) throw error;
      throw new Error(
        `The local Windows launcher stopped responding during ${stage}${suffix}. The browser connection may have been interrupted or the launcher may have exited. Reopen the application if its system-tray icon is no longer present.`,
        {cause: error}
      );
    }
  throw new Error('The local Windows launcher request did not complete.');
}
