/** The live progress phases of the file moves inside a Commit (PortableShareMovesStage.cs and PortableShareMovesRetire.cs). */
export const movePhaseLabel = (phase: 'move-copy' | 'move-retire') =>
  phase === 'move-copy' ? 'Moving files on the system folder' : 'Removing old copies';

export const publicationPhaseLabel = (phase: string) =>
  phase === 'move-copy' || phase === 'move-retire'
    ? movePhaseLabel(phase)
    : phase === 'prepared'
      ? 'Preparing Commit'
      : phase === 'evidence-copy'
        ? 'Copying Evidence to System Folder'
        : phase === 'evidence-verified'
          ? 'Verifying Copied Evidence'
          : phase === 'manifest-committed'
            ? 'Saving Records to System Folder'
            : phase === 'local-completion'
              ? 'Moving Local Files to Complete'
              : 'Committing to System Folder';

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
