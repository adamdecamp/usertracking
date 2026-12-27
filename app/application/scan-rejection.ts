import {oneLineText} from '../error-utils.ts';

/**
 * Why a listed file with no usable path is rejected. The launcher leaves the path out for one kind of file and says why:
 * another file that has the name of a file move that waits for Commit. Its path means the waiting file to every read and
 * action, so the row must not offer one.
 */
export function unusablePathReason(path: string, error: string | undefined) {
  return (!path && oneLineText(error ?? '')) || 'The evidence path is invalid or too long.';
}
