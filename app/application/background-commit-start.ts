import {BackgroundCommitRefusedError} from '../portable-request-utils.ts';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';
import {decodeCommitStartResponse, type BackgroundCommitRequest} from './background-commit.ts';

/** The launcher requests that take a Commit, each with the same {database, csv} body. */
export type CommitStage = 'commit-start' | 'commit-start?keep=1' | 'workspace-publish';

/** Where the Commit went: a background job (commit-start answered 202), or workspace-publish in the foreground. */
export type CommitStartOutcome =
  {mode: 'background'; jobId: string; keepSession: boolean} | {mode: 'foreground'; response: Response};

/**
 * Hands the Commit to a background job or publishes it in the foreground (Commit Session and Log Off, BG-3).
 *
 * With background set (the caller asked for it and workspace-status offered it), beforeHandOff runs, then commit-start.
 * Once the launcher accepted it, the system joins handedOff and onHandedOff runs. Only a commit-start the launcher
 * marked as refused before any job existed (BackgroundCommitRefusedError) falls back: the system leaves offered,
 * onRefused runs with the reason, and workspace-publish runs with the same body. Any other commit-start failure is
 * thrown, since a job may already hold the Commit and a foreground publish would race it or fail on its lease.
 *
 * foreground wraps the workspace-publish request (the page's phases and progress monitor).
 */
export async function startCommit(options: {
  systemId: string;
  body: string;
  background?: BackgroundCommitRequest | undefined;
  request: (stage: CommitStage, body: string) => Promise<Response>;
  offered: Set<string>;
  handedOff: Set<string>;
  foreground?: ((publish: () => Promise<Response>) => Promise<Response>) | undefined;
}): Promise<CommitStartOutcome> {
  const {systemId, body, background, request, offered, handedOff} = options;
  if (background) {
    await background.beforeHandOff?.();
    let jobId: string | undefined;
    try {
      const response = await request(background.keepSession ? 'commit-start?keep=1' : 'commit-start', body);
      jobId = (await decodeJsonResponse(response, 'Background Commit start', decodeCommitStartResponse, 4096)).jobId;
    } catch (error) {
      if (!(error instanceof BackgroundCommitRefusedError)) throw error;
      offered.delete(systemId);
      await background.onRefused?.(error.message);
    }
    if (jobId !== undefined) {
      handedOff.add(systemId);
      background.onHandedOff?.();
      return {mode: 'background', jobId, keepSession: background.keepSession};
    }
  }
  const publish = () => request('workspace-publish', body);
  return {mode: 'foreground', response: await (options.foreground ? options.foreground(publish) : publish())};
}
