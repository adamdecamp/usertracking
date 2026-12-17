import {moveSyncFileToNewSaars, type NewSaarsRequest} from '../infrastructure/new-saars-client.ts';
import {SessionLeaseLostError} from '../portable-request-utils.ts';
import {syncSaarReturnMovable, type SyncSaarReturn} from './sync-saar-returns.ts';

export type SyncSaarMoveResult = {
  /** The Sync review row ids whose files moved. */
  movedIds: string[];
  /** "<ORG> New SAARs/<name>" for each moved file, as named in the folder. */
  moved: string[];
  /** One line per file that stayed where it was, with the reason. */
  failures: string[];
};

/**
 * Sync review's Move to New SAARs folder for the chosen rows, one file at a time. Each move is local to this computer
 * and checked by the launcher; a refused file is reported and the others still move. A lost Full Access lease stops
 * the run, because every later move would be refused the same way.
 */
export async function moveSyncSaarReturns(
  send: NewSaarsRequest,
  items: readonly SyncSaarReturn[]
): Promise<SyncSaarMoveResult> {
  const result: SyncSaarMoveResult = {movedIds: [], moved: [], failures: []};
  for (const item of items) {
    if (!syncSaarReturnMovable(item)) {
      result.failures.push(`${item.filename}: only a PDF directly in an organization folder can be moved.`);
      continue;
    }
    try {
      const moved = await moveSyncFileToNewSaars(send, {path: item.path, sha256: item.sha256});
      result.movedIds.push(item.id);
      result.moved.push(`${moved.organization} New SAARs/${moved.name}`);
    } catch (error) {
      if (error instanceof SessionLeaseLostError) throw error;
      result.failures.push(`${item.filename}: ${error instanceof Error ? error.message : String(error)}`);
    }
  }
  return result;
}

/** The message after a move. */
export function syncSaarMoveMessage(result: SyncSaarMoveResult): string {
  const count = result.moved.length,
    moved = count
      ? `Moved ${count === 1 ? '1 file' : `${count} files`} to New SAARs folders on this computer. Open SAAR Requests to process ${count === 1 ? 'it' : 'them'}.`
      : 'No file was moved.';
  return result.failures.length ? `${moved}\n\nLeft in place:\n${result.failures.join('\n')}` : moved;
}
