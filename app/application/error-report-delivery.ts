// Writing a text error report without leaving two copies of it. A report is queued for a later write only when its
// write really failed; a write that is still running, or that ran out of time before the launcher confirmed it, may
// already be in the daily file, so it is not written again. A queued report keeps its Report ID, so a copy written
// later can be matched to the original.
import {OperationTimeoutError} from '../operation-timeout.ts';
import {PortableRequestTimeoutError, PortableRequestUnconfirmedError} from '../portable-request-utils.ts';
import {decodeJsonResponse, RuntimeDecodeError} from '../infrastructure/runtime-decoders.ts';
import {decodeErrorReportReceipt} from '../infrastructure/launcher-response-decoders.ts';

/** A report held until it can be written, with the Report ID it was given when the error happened. */
export type QueuedErrorReport = {context: string; detail: string; reportId: string};

/** `ERR-<UTC yyyyMMddHHmmss>-<8 hex>`, the Report ID format each daily entry carries. */
export function newErrorReportId(generatedAtUtc: string, uuid: string) {
  return `ERR-${generatedAtUtc.replace(/[-:.TZ]/g, '').slice(0, 14)}-${uuid.slice(0, 8).toUpperCase()}`;
}

/**
 * True when the write certainly did not land: the launcher refused it (a non-2xx reply), the connection failed and
 * the launcher did not know the request, or the browser folder could not be written. A timeout is not a definite
 * failure, nor is a lost connection while the launcher was still running the write or its status could not be read:
 * the launcher may still have appended the entry.
 */
export function errorReportWriteDefinitelyFailed(error: unknown) {
  return !(
    error instanceof OperationTimeoutError ||
    error instanceof PortableRequestTimeoutError ||
    error instanceof PortableRequestUnconfirmedError
  );
}

/**
 * The path the launcher reported for a 2xx error-report reply. The launcher has appended the entry once it answers
 * 2xx, so a reply that cannot be read still means the entry was written, to the usual daily file.
 */
export async function savedErrorReportPath(response: Response, filename: string) {
  const fallback = `System/Error Reports/${filename}`;
  try {
    return (await decodeJsonResponse(response, 'Error report', decodeErrorReportReceipt)).saved ?? fallback;
  } catch (error) {
    if (error instanceof RuntimeDecodeError) return fallback;
    throw error;
  }
}

/**
 * - written: the entry is in the daily file at `path`.
 * - pending: the safety limit passed while the write was still running; it is queued only if that write later fails.
 * - unconfirmed: the write timed out before the launcher confirmed it, so it may be in the file and is not queued.
 * - queued: the write failed, so the report is held for the next time the system folder is mapped or restored.
 */
export type ErrorReportDelivery =
  {state: 'written'; path: string} | {state: 'pending' | 'unconfirmed' | 'queued'; path: ''};

/** Starts one write and waits up to timeoutMs for it. The write is never started twice. */
export async function deliverErrorReport(options: {
  write: () => Promise<string>;
  queue: () => void;
  timeoutMs: number;
}): Promise<ErrorReportDelivery> {
  const writing = options.write();
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timedOut = Symbol('timed out'),
    outcome = await Promise.race([
      writing.then(
        path => ({path}),
        (error: unknown) => ({error})
      ),
      new Promise<typeof timedOut>(resolve => {
        timer = setTimeout(() => resolve(timedOut), Math.max(1, options.timeoutMs));
      })
    ]);
  clearTimeout(timer);
  if (outcome === timedOut) {
    writing.then(
      () => undefined,
      (error: unknown) => {
        if (errorReportWriteDefinitelyFailed(error)) options.queue();
      }
    );
    return {state: 'pending', path: ''};
  }
  if ('path' in outcome) return {state: 'written', path: outcome.path};
  if (!errorReportWriteDefinitelyFailed(outcome.error)) return {state: 'unconfirmed', path: ''};
  options.queue();
  return {state: 'queued', path: ''};
}

/**
 * Writes queued reports in order and returns the ones to queue again. A definite failure keeps that report and the
 * rest; a timeout keeps only the rest, since the report it was writing may already be in the file.
 */
export async function flushQueuedErrorReports(
  pending: readonly QueuedErrorReport[],
  write: (report: QueuedErrorReport) => Promise<unknown>
): Promise<QueuedErrorReport[]> {
  for (const [index, report] of pending.entries())
    try {
      await write(report);
    } catch (error) {
      return pending.slice(errorReportWriteDefinitelyFailed(error) ? index : index + 1);
    }
  return [];
}
