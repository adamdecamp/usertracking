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
/** How a Commit whose copies followed its records ended: the health line, and the time of the backup it made. */
export type LateCopiesHealth = {problem: boolean; lastBackup: string | undefined; message: string};
/**
 * The health line each action wrote for its system, the start-up checks, and what is said while the last Commit still
 * writes its backup and other copies (late-copies.ts). shownHealth puts them together.
 */
export type HealthState = {
  health: Record<string, StorageHealth>;
  checks: StartChecksView | null;
  copies?: {systemId: string; text: string} | undefined;
  /** What went wrong with the copies of the last Commit: it stands until a later Commit or a complete check. */
  copiesProblem?: {systemId: string; message: string} | undefined;
};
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
 *
 * While the last Commit still writes its copies, the line about them comes before the words of a save, since a long line
 * is cut off at its end. A problem with the copies stands in the same way until a later Commit or a complete check.
 */
export function shownHealth(state: HealthState, systemId: string, fullAccess: boolean): StorageHealth | undefined {
  const health = state.health[systemId],
    line = state.checks?.systemId === systemId ? state.checks.standing : null,
    checks = line && !fullAccess ? {status: 'error' as const, message: line.afterFullAccess} : line,
    problem = state.copiesProblem?.systemId === systemId ? state.copiesProblem.message : '',
    copies = state.copies?.systemId === systemId ? state.copies.text : '',
    standing = [checks?.message, problem, copies].filter(Boolean).join(' ');
  if (!health || !standing || (health.status !== 'healthy' && health.status !== 'error')) return health;
  const failed = health.status === 'error',
    words = failed ? [health.message, standing] : [standing, health.message];
  return {
    ...health,
    status: failed || problem ? 'error' : (checks?.status ?? health.status),
    message: words.filter(Boolean).join(' ')
  };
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
      change(state => {
        const current: StorageHealth = state.health[systemId] ?? {status: 'unmapped'},
          next = {...current, ...update};
        // A save during the late copies answers with its own time; the backup of the Commit is not made yet.
        if (state.copies?.systemId === systemId) next.lastBackup = current.lastBackup;
        return {...state, health: {...state.health, [systemId]: next}};
      }),
    /** The last Commit still writes its copies: text is shown before the words of a save until copiesEnded. */
    copiesShown: (systemId: string, text: string) => change(state => ({...state, copies: {systemId, text}})),
    /**
     * It has ended. A save under way or one that failed keeps its own line. A problem with the copies stands beside it,
     * so that no later save takes it away.
     */
    copiesEnded: (systemId: string, end: LateCopiesHealth) =>
      change(state => {
        const {copies, ...others} = state,
          rest = end.problem ? {...others, copiesProblem: {systemId, message: end.message}} : others,
          health = state.health[systemId];
        if (copies?.systemId !== systemId) return state;
        if (!health) return rest;
        return {
          ...rest,
          health: {
            ...state.health,
            [systemId]: {
              ...health,
              ...(end.lastBackup ? {lastBackup: end.lastBackup} : {}),
              ...(health.status === 'healthy' ? {message: end.problem ? '' : end.message} : {})
            }
          }
        };
      }),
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
     * copies anything. The complete ones end what stood before, the notice and a problem with the copies of an earlier
     * Commit included.
     */
    startChecksOpened: (systemId: string, deferred = false) => {
      notice('', '');
      change(state => ({
        ...state,
        checks: {systemId, deferred, standing: deferred ? startChecksRunning : null},
        copiesProblem: deferred ? state.copiesProblem : undefined
      }));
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
