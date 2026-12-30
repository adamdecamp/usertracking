import {errorDetail} from '../error-utils.ts';
import {StartChecksUnfinishedError} from '../portable-request-utils.ts';
import type {StorageHealth} from '../tracker-workflow-types.ts';
import {
  startChecksFinding,
  startChecksPassed,
  startChecksRunning,
  startChecksStanding,
  type StartChecks,
  type StartChecksLine
} from './start-checks.ts';

/** What the page knows about the start-up checks of the open system folder. */
export type StartChecksView = {
  systemId: string;
  /** The start left checks to the launcher's background run, and the page has not said yet that they passed. */
  deferred: boolean;
  /** The line that stands while they have not passed or a problem stands. */
  standing: StartChecksLine | null;
};
/** The health line each action wrote for its system, and the start-up checks. shownHealth puts them together. */
export type HealthState = {health: Record<string, StorageHealth>; checks: StartChecksView | null};
export const noHealthYet: HealthState = {health: {}, checks: null};

/**
 * The health line the operator sees. An action that ends well (a save, a Commit without changes) writes 'healthy' for
 * itself. While start-up checks have not passed or a problem stands, that is never shown as the state of the storage:
 * the standing line gives the status and comes first, and the action's own words follow. A failed action keeps its
 * words first. While an action is under way its line is shown alone.
 *
 * fullAccess: the session is active with Full Access. After it ended, the line stands until a check passes, in words
 * that hold without Full Access: a problem in the system folder is still there, and checks that did not finish are not
 * told as passed.
 */
export function shownHealth(state: HealthState, systemId: string, fullAccess: boolean): StorageHealth | undefined {
  const health = state.health[systemId],
    line = state.checks?.systemId === systemId ? state.checks.standing : null,
    standing = line && !fullAccess ? {status: 'error' as const, message: line.afterFullAccess} : line;
  if (!health || !standing || (health.status !== 'healthy' && health.status !== 'error')) return health;
  const failed = health.status === 'error',
    words = failed ? [health.message, standing.message] : [standing.message, health.message];
  return {...health, status: failed ? 'error' : standing.status, message: words.filter(Boolean).join(' ')};
}

/** What one report of the launcher changes. The report comes with every lease renewal the launcher answered. */
export function afterStartChecksReport(state: HealthState, systemId: string, checks: StartChecks): HealthState {
  const deferred = state.checks?.systemId === systemId && state.checks.deferred,
    standing = startChecksStanding(checks, deferred),
    health = state.health[systemId];
  // The pass is said once, and never over an action under way or a failed one; it then follows at a later renewal.
  if (!deferred || standing || health?.status !== 'healthy') return {...state, checks: {systemId, deferred, standing}};
  return {
    health: {
      ...state.health,
      [systemId]: {...health, lastBackup: checks.backup || health.lastBackup, message: startChecksPassed(checks)}
    },
    checks: {systemId, deferred: false, standing: null}
  };
}

/**
 * Everything that changes the health line, in one place.
 * - change: applies an update to the state.
 * - showNotice: shows the start-up check notice in place of an earlier one; '' only closes it.
 */
export function storageHealthActions(
  change: (update: (state: HealthState) => HealthState) => void,
  showNotice: (message: string) => void
) {
  // The finding whose notice was shown, '' for none, so a notice the operator closed does not come back by itself.
  let shown = '';
  const notice = (finding: string, message: string) => {
    if (finding === shown) return;
    shown = finding;
    showNotice(message);
  };
  return {
    setStorageHealth: (
      next: Record<string, StorageHealth> | ((current: Record<string, StorageHealth>) => Record<string, StorageHealth>)
    ) => change(state => ({...state, health: typeof next === 'function' ? next(state.health) : next})),
    updateHealth: (systemId: string, update: Partial<StorageHealth>) =>
      change(state => ({
        ...state,
        health: {...state.health, [systemId]: {...(state.health[systemId] ?? {status: 'unmapped'}), ...update}}
      })),
    /**
     * A publish failed or was refused. It leaves the line at 'saving', which would hide a problem and switch the Verify
     * Storage button off. Nothing failed when it was refused because the checks have not finished: the line about them
     * shows again, and the pass is told after it. A line that another action wrote since stays.
     */
    publishFailed: (systemId: string, error: unknown) =>
      change(state => {
        const health = state.health[systemId];
        if (health?.status !== 'saving') return state;
        const waiting =
          error instanceof StartChecksUnfinishedError &&
          state.checks?.systemId === systemId &&
          state.checks.standing !== null;
        return {
          ...state,
          health: {
            ...state.health,
            [systemId]: {
              ...health,
              ...(waiting
                ? {status: 'healthy', message: ''}
                : {status: 'error', message: errorDetail(error, 'The Commit did not finish.')})
            }
          }
        };
      }),
    /**
     * A storage check has passed: a fast start (deferred), a complete check, or the checks a Commit makes before it
     * copies anything. The complete ones end what stood before, the notice included.
     */
    startChecksOpened: (systemId: string, deferred = false) => {
      notice('', '');
      change(state => ({...state, checks: {systemId, deferred, standing: deferred ? startChecksRunning : null}}));
    },
    /** A lease renewal was answered; checks is undefined when the launcher reported none. */
    startChecksReported: (systemId: string, checks: StartChecks | undefined) => {
      if (!checks) return;
      const failure = checks.failure;
      notice(failure ? `${failure.atUtc} ${failure.stage} ${failure.message}` : '', startChecksFinding(checks) ?? '');
      change(state => afterStartChecksReport(state, systemId, checks));
    },
    /** Full Access ended: what the notice says about saves and Commit no longer holds. */
    startChecksEnded: () => notice('', '')
  };
}
