'use client';
import {useEffect, useState} from 'react';
import {slowSourceNotice, type SlowSource} from '../application/slow-launcher-requests';
import {checkLauncherResponse, launcherSlowSource} from '../storage-session';

/**
 * Tells the operator when this PC, the network share, or both are answering slowly (for example just after a
 * restart), so a save that takes longer is waited for instead of tried again. Every two seconds, while the page is
 * visible, it times a launcher check-in, which needs only this PC. Closing the notice hides it until the slowness
 * clears, or until what is slow changes.
 */
export function SlowLauncherNotice() {
  const [source, setSource] = useState<SlowSource>(),
    [closedFor, setClosedFor] = useState<SlowSource>();
  useEffect(() => {
    const timer = window.setInterval(() => {
      if (document.visibilityState === 'visible') void checkLauncherResponse();
      const current = launcherSlowSource();
      setSource(current);
      if (!current) setClosedFor(undefined);
    }, 2000);
    return () => window.clearInterval(timer);
  }, []);
  if (!source || source === closedFor) return null;
  const notice = slowSourceNotice[source];
  return (
    <section className="read-only-banner slow-launcher-notice" role="status">
      <div>
        <strong>{notice.title}</strong>
        <span>{notice.detail}</span>
      </div>
      <button
        type="button"
        className="secondary slow-launcher-notice-close"
        aria-label="Close this notice"
        onClick={() => setClosedFor(source)}
      >
        Close
      </button>
    </section>
  );
}
