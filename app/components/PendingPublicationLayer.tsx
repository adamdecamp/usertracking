'use client';

import {useEffect, useState} from 'react';
import {AccessibleModal} from './AccessibleModal';
import {requestConfirmation} from './ConfirmationCenter';
import {notify} from './NotificationCenter';
import {
  currentAgeSeconds,
  pendingPublicationBanner,
  staleTakeOverNotice,
  takeOverAfterRefusal,
  takeOverReasonMinimum
} from '../application/pending-publication';
import type {PendingPublication} from '../infrastructure/portable-contracts';
import {acquireLease, isPortableRoot, readPendingPublication, takeOverPendingPublication} from '../storage-session';
import type {StorageRoot} from '../tracker-workflow-types';

/** How often the Read-Only banner reads the marker again; the job's heartbeat is every 5 minutes. */
export const pendingPublicationPollMs = 5 * 60 * 1000;

type ReasonRequest = {marker: PendingPublication; resolve: (reason: string | null) => void};
const reasonListeners = new Set<(request: ReasonRequest) => void>();

/** Asks for the take-over reason; null when cancelled, or when no layer is mounted to ask. */
export function requestTakeOverReason(marker: PendingPublication) {
  return new Promise<string | null>(resolve => {
    const listener = reasonListeners.values().next().value;
    if (!listener) resolve(null);
    else listener({marker, resolve});
  });
}

/**
 * Takes Full Access, and when a pending background Commit's marker refuses it, offers the audited take-over: a typed
 * reason, then a second confirmation naming the computer and the last activity. Returns the refusal unchanged when
 * the operator does not take over. When the acquire cleared a stale marker (no activity for 7 days), says whose
 * pending Commit was taken over.
 */
export async function acquireLeaseOrTakeOver(root: StorageRoot, sessionId: string) {
  const first = await acquireLease(root, sessionId);
  if (!isPortableRoot(root)) return first;
  if (first.takenOver) notify(staleTakeOverNotice(first.takenOver), 'warning', 'Stale Pending Commit Taken Over');
  return takeOverAfterRefusal(first, {
    reason: requestTakeOverReason,
    confirm: requestConfirmation,
    send: (job, reason) => takeOverPendingPublication(root, sessionId, job, reason)
  });
}

/**
 * The Read-Only banner for a pending background Commit (root is set only in an active Read-Only session), and the
 * take-over reason window. A read that fails or comes back unknown keeps what the banner showed.
 */
export function PendingPublicationLayer({root}: {root?: StorageRoot | undefined}) {
  const portable = root && isPortableRoot(root) ? root : undefined,
    [seen, setSeen] = useState<{systemId: string; marker: PendingPublication; readAtMs: number} | null>(null),
    [now, setNow] = useState(() => Date.now()),
    [asking, setAsking] = useState<ReasonRequest | null>(null),
    [reason, setReason] = useState('');
  useEffect(() => {
    const listener = (request: ReasonRequest) => {
      setReason('');
      setAsking(request);
    };
    reasonListeners.add(listener);
    return () => {
      reasonListeners.delete(listener);
    };
  }, []);
  useEffect(() => {
    if (!portable) return;
    let stopped = false;
    const read = () =>
      void readPendingPublication(portable)
        .then(status => {
          if (stopped || status.state === 'unknown') return;
          setSeen(
            status.state === 'present'
              ? {systemId: portable.systemId, marker: status.pendingPublication, readAtMs: Date.now()}
              : null
          );
        })
        .catch(() => undefined);
    read();
    const poll = setInterval(read, pendingPublicationPollMs),
      clock = setInterval(() => setNow(Date.now()), 60_000);
    return () => {
      stopped = true;
      clearInterval(poll);
      clearInterval(clock);
    };
  }, [portable]);
  function finish(value: string | null) {
    asking?.resolve(value);
    setAsking(null);
  }
  const trimmed = reason.trim();
  return (
    <>
      {seen && portable && seen.systemId === portable.systemId && (
        <section className="read-only-banner" role="status">
          <div>
            <strong>Commit Pending</strong>
            <span>{pendingPublicationBanner(seen.marker, currentAgeSeconds(seen.marker, seen.readAtMs, now))}</span>
          </div>
        </section>
      )}
      {asking && (
        <AccessibleModal
          label="Take Over the Pending Commit"
          onClose={() => finish(null)}
          contentClassName="confirmation-dialog"
        >
          <p className="eyebrow">Full Access Is Unavailable</p>
          <h2>Take Over the Pending Commit?</h2>
          <p>
            {asking.marker.readable
              ? `${asking.marker.actor} on ${asking.marker.computer} has a Commit in progress that has not finished.`
              : 'A Commit pending record in the system folder could not be read.'}{' '}
            Take over only when that Commit cannot finish, for example when its computer is lost or rebuilt. Type the
            reason; it is recorded in the audit log.
          </p>
          <label>
            Reason
            <textarea value={reason} maxLength={300} rows={3} onChange={event => setReason(event.target.value)} />
          </label>
          <div className="confirmation-actions">
            <button type="button" onClick={() => finish(null)}>
              Cancel
            </button>
            <button
              type="button"
              className="danger-button"
              disabled={trimmed.length < takeOverReasonMinimum}
              onClick={() => finish(trimmed)}
            >
              Continue
            </button>
          </div>
        </AccessibleModal>
      )}
    </>
  );
}
