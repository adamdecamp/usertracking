import type {Artifact} from '../domain/tracker-models.ts';

/**
 * Text for files marked REWORK outside a Full Rescan run (portable-launcher/PortableShareMovesRework.cs): the launcher
 * leaves the new name of a PDF on the system folder for the next Commit, so no line says it was renamed there already.
 */

/** The suffix for `queued` of `total` files whose new name waits for Commit; it names the number only when some do not. */
export const queuedAtCommit = (queued: number, total: number) =>
  queued ? ` (${queued === total ? '' : `${queued} `}queued for the system folder at Commit)` : '';

/** The change history text for records dropped by Rework. queued holds the path keys of the files that wait. */
export function reworkHistory(
  removed: readonly Pick<Artifact, 'path'>[],
  queued: ReadonlySet<string>,
  pathKey: (path: string) => string
): string {
  const waiting = removed.filter(artifact => artifact.path && queued.has(pathKey(artifact.path))).length;
  return `Removed ${removed.length} evidence association${removed.length === 1 ? '' : 's'} after the source was marked REWORK, or extracted to a REWORK PDF, for correction${queuedAtCommit(waiting, removed.length)}.`;
}
