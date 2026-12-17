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
  /** Set when the Full Access lease was lost: the error, and how many chosen files were not tried (that one included). */
  leaseLost?: {error: SessionLeaseLostError; notTried: number} | undefined;
};

/**
 * Sync review's Move to New SAARs folder for the chosen rows, one file at a time. Each move is local to this computer
 * and checked by the launcher; a refused file is reported and the others still move. A lost Full Access lease stops
 * the run, because every later move would be refused the same way; the files already moved stay in the result, so
 * the caller can still take them out of the review.
 */
export async function moveSyncSaarReturns(
  send: NewSaarsRequest,
  items: readonly SyncSaarReturn[]
): Promise<SyncSaarMoveResult> {
  const result: SyncSaarMoveResult = {movedIds: [], moved: [], failures: []};
  for (const [index, item] of items.entries()) {
    if (!syncSaarReturnMovable(item)) {
      result.failures.push(`${item.filename}: only a PDF directly in an organization folder can be moved.`);
      continue;
    }
    try {
      const moved = await moveSyncFileToNewSaars(send, {path: item.path, sha256: item.sha256});
      result.movedIds.push(item.id);
      result.moved.push(`${moved.organization} New SAARs/${moved.name}`);
    } catch (error) {
      if (error instanceof SessionLeaseLostError) {
        result.leaseLost = {error, notTried: items.length - index};
        break;
      }
      result.failures.push(`${item.filename}: ${error instanceof Error ? error.message : String(error)}`);
    }
  }
  return result;
}

const files = (count: number) => (count === 1 ? '1 file' : `${count} files`);

/** The message after a move: where each file went and is now called, then what stayed and why. */
export function syncSaarMoveMessage(result: SyncSaarMoveResult): string {
  const count = result.moved.length,
    one = count === 1,
    parts = [
      count
        ? `Moved ${files(count)} on this computer to:\n${result.moved.join('\n')}\n\n` +
          `To add ${one ? 'it to its request' : 'them to their requests'}, open SAAR Requests, choose Add Returned ` +
          `SAARs and pick ${one ? 'it from that New SAARs folder' : 'them from those New SAARs folders'} in the local copy.`
        : 'No file was moved.'
    ];
  if (result.failures.length) parts.push(`Left in place:\n${result.failures.join('\n')}`);
  if (result.leaseLost)
    parts.push(
      `Full Access ended, so the move stopped. ${
        result.leaseLost.notTried === 1
          ? '1 chosen file was not moved and stays'
          : `${result.leaseLost.notTried} chosen files were not moved and stay`
      } in the Sync review.`
    );
  return parts.join('\n\n');
}
