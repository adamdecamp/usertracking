type IdleScheduler = {
  requestIdleCallback?: (callback: () => void, options?: {timeout: number}) => number;
  cancelIdleCallback?: (handle: number) => void;
};

/**
 * Resolves once the browser is idle (or after `timeout` ms at most), so main-thread work that can wait, such as
 * serializing the whole system to check for unsaved changes, does not compete with typing or a modal opening.
 * Resolves false when `signal` aborts first; the caller then skips the work.
 */
export function waitForIdle(signal: AbortSignal, timeout = 1000): Promise<boolean> {
  if (signal.aborted) return Promise.resolve(false);
  const scheduler = globalThis as IdleScheduler;
  return new Promise(resolve => {
    let idleHandle: number | undefined, timer: ReturnType<typeof setTimeout> | undefined;
    const done = (idle: boolean) => {
      signal.removeEventListener('abort', aborted);
      resolve(idle);
    };
    const aborted = () => {
      if (idleHandle !== undefined) scheduler.cancelIdleCallback?.(idleHandle);
      if (timer !== undefined) clearTimeout(timer);
      done(false);
    };
    signal.addEventListener('abort', aborted, {once: true});
    if (scheduler.requestIdleCallback) idleHandle = scheduler.requestIdleCallback(() => done(true), {timeout});
    else timer = setTimeout(() => done(true), 0);
  });
}
