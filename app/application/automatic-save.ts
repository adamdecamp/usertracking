import {LeftCommitJobError, PortableStorageBusyError} from '../portable-request-utils.ts';

/** How often a waiting automatic save tries again, and after how many tries it stops. */
export const automaticSaveRetryMs = 5000,
  automaticSaveRetryLimit = 12;

/**
 * What the page does after an automatic save failed. wait: it tries again as attempt nextAttempt. stopped: the next
 * change or the shutdown saves. blocked: the session ends, because the error says nothing about a later try.
 * session is the text for the operator, or undefined when the one on the screen stays.
 */
export type AutomaticSaveFailure =
  | {kind: 'wait'; nextAttempt: number; session: string; health: string}
  | {kind: 'stopped'; session: string | undefined; health: string}
  | {kind: 'blocked'};

/** commitRunning: a Commit can run for longer than a minute; waiting for its end uses up no attempt. */
export function automaticSaveFailure(error: unknown, attempt: number, commitRunning: boolean): AutomaticSaveFailure {
  if (!(error instanceof PortableStorageBusyError)) return {kind: 'blocked'};
  const left = error instanceof LeftCommitJobError ? error.message : undefined;
  if (attempt < automaticSaveRetryLimit)
    return {
      kind: 'wait',
      nextAttempt: commitRunning ? attempt : attempt + 1,
      session: left
        ? `Automatic save is waiting. ${left}`
        : 'Automatic save is waiting for another storage operation to finish. You still have Full Access.',
      health: left
        ? 'Automatic save is waiting until the file of a background Commit can be deleted.'
        : 'Automatic save is waiting for the current storage operation to finish.'
    };
  return {
    kind: 'stopped',
    session: left && `Automatic save has not run yet. ${left}`,
    health:
      'Automatic save has not run yet. Your next record change or shutdown will retry it. Full Access is still active.'
  };
}

/** The session text once an automatic save ran: a text about its waiting goes, any other stays. */
export const afterAutomaticSave = (session: string) =>
  /^Automatic save (?:is waiting|has not run)/.test(session) ? '' : session;
