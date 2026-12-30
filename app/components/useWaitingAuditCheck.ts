'use client';
import {useEffect, useRef, useState} from 'react';
import {onAuditLinesKept} from '../application/launcher-audit.ts';

/** When to look again while only audit lines wait: the launcher writes left lines after the start-up checks end. */
export const waitingAuditCheckDelaysMs = [15_000, 30_000, 60_000, 120_000, 240_000];

/**
 * Plans the next look and returns its cancellation, or nothing when none is due: other changes wait too, nothing waits,
 * or every delay was used. looks counts them and starts again when something other than audit lines is shown.
 */
export function planWaitingAuditCheck(onlyAuditLines: boolean, looks: {current: number}, look: () => void) {
  if (!onlyAuditLines) looks.current = 0;
  const delay = onlyAuditLines ? waitingAuditCheckDelaysMs[looks.current] : undefined;
  if (delay === undefined) return undefined;
  const timer = setTimeout(() => {
    looks.current++;
    look();
  }, delay);
  return () => clearTimeout(timer);
}

/**
 * A number that changes when the change indicator has to look again: lines were kept for Commit without a change of the
 * records, or only audit lines wait (onlyAuditLines) and the launcher may have written them since.
 */
export function useWaitingAuditCheck(onlyAuditLines: boolean) {
  const [checks, setChecks] = useState(0),
    looks = useRef(0);
  useEffect(() => onAuditLinesKept(() => setChecks(count => count + 1)), []);
  useEffect(
    () => planWaitingAuditCheck(onlyAuditLines, looks, () => setChecks(count => count + 1)),
    [onlyAuditLines, checks]
  );
  return checks;
}
