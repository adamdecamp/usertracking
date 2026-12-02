export const publicationPhaseLabel = (phase: string) =>
  phase === 'prepared'
    ? 'Preparing Shared Publication'
    : phase === 'evidence-copy'
      ? 'Copying Evidence to Shared Drive'
      : phase === 'evidence-verified'
        ? 'Verifying Published Evidence'
        : phase === 'manifest-committed'
          ? 'Publishing Database'
          : phase === 'local-completion'
            ? 'Moving Local Files to Complete'
            : 'Publishing to Shared Drive';

export function publicationPollDelay(signal: AbortSignal) {
  return new Promise<void>((resolve, reject) => {
    if (signal.aborted) {
      reject(new DOMException('Operation stopped.', 'AbortError'));
      return;
    }
    const timer = globalThis.setTimeout(done, 750);
    function done() {
      signal.removeEventListener('abort', cancel);
      resolve();
    }
    function cancel() {
      globalThis.clearTimeout(timer);
      reject(new DOMException('Operation stopped.', 'AbortError'));
    }
    signal.addEventListener('abort', cancel, {once: true});
  });
}

/** Waits before re-checking an evidence write receipt; rejects with an AbortError when the operation is stopped. */
export const waitForEvidenceReceipt = (delayMs: number, signal?: AbortSignal) =>
  new Promise<void>((resolve, reject) => {
    if (signal?.aborted) {
      const error = new Error('The operation was stopped.');
      error.name = 'AbortError';
      reject(error);
      return;
    }
    const timer = setTimeout(done, delayMs);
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
