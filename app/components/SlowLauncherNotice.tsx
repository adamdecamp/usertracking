'use client';
import {useEffect, useState} from 'react';
import {launcherSlow} from '../storage-session';

/**
 * Tells the operator when the PC or the shared folder is answering slowly (for example just after a restart), so a
 * save that takes longer is waited for instead of tried again. It checks every two seconds and needs no props.
 */
export function SlowLauncherNotice() {
  const [slow, setSlow] = useState(false);
  useEffect(() => {
    const timer = window.setInterval(() => setSlow(launcherSlow()), 2000);
    return () => window.clearInterval(timer);
  }, []);
  if (!slow) return null;
  return (
    <section className="read-only-banner slow-launcher-notice" role="status">
      <div>
        <strong>The PC or the shared folder is responding slowly</strong>
        <span>
          Saves and other changes may take longer than usual. Wait for each one to finish instead of trying it again.
          This can happen for a few minutes after Windows restarts.
        </span>
      </div>
    </section>
  );
}
