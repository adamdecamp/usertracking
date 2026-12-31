// Small typed helpers for app/evidence-storage.ts: folder listing in the browser and the launcher's evidence batch
// results. Kept apart so node tests can import them (evidence-storage.ts itself cannot be loaded by node tests).
import {booleanValue, objectValue, optionalBoolean, stringValue} from './infrastructure/runtime-decoders.ts';
import type {MoveAnswers} from './application/move-answers.ts';
import type {EvidenceMoveOutcome} from './application/evidence-move-batch.ts';
import type {ArchiveCandidate} from './tracker-workflow-types.ts';

/** A folder entry from the File System Access API: every entry is either a file or a folder. */
export type DirectoryEntry = FileSystemDirectoryHandle | FileSystemFileHandle;
type ListableDirectory = FileSystemDirectoryHandle & {
  entries: () => AsyncIterableIterator<[string, DirectoryEntry]>;
};

/**
 * Returns the folder's own entries() iterator, unchanged. Each entry's kind ('file' or 'directory') then tells the
 * compiler which handle it is, so callers need no casts.
 */
export function directoryEntries(
  directory: FileSystemDirectoryHandle
): AsyncIterableIterator<[string, DirectoryEntry]> {
  // The tsconfig lib has no dom.asynciterable, so entries() is missing from FileSystemDirectoryHandle; the spec
  // yields only FileSystemFileHandle or FileSystemDirectoryHandle values.
  return (directory as ListableDirectory).entries();
}

/**
 * Reads the path a launcher evidence batch item reports under `field` ('archived', 'reworked' or 'compressed').
 * PortableStorage.ArchiveEvidence, MoveEvidenceToRework and CompressEvidence always send it as a relative path
 * string, the same field the single-file calls already decode with decodePathMutationResponse.
 */
export function evidenceBatchPath(field: 'archived' | 'reworked' | 'compressed', context: string) {
  return (value: Record<string, unknown>) => stringValue(value[field], context, `$.${field}`);
}

/**
 * The launcher's archive result: the archive path, and queued when the file is a committed one whose move waits for
 * the next Commit (PortableShareMovesArchive.cs). An archive asked for again (alreadyCompleted) that is still waiting
 * for Commit also carries queued. Without queued the file was archived at once, or had been archived already; local
 * says that only the local copy has the file, so nothing in the system folder changed.
 */
export function decodeArchiveResult(value: unknown): {path: string; queued: boolean; local?: true} {
  const context = 'Evidence archive',
    record = objectValue(value, context);
  return {
    path: stringValue(record.archived, context, '$.archived'),
    queued: optionalBoolean(record, 'queued', context) === true,
    ...(optionalBoolean(record, 'local', context) ? {local: true} : {})
  };
}

/** Reads an archive batch item's path; the path of each archive left waiting for Commit goes into queued. */
export function archiveBatchPath(queued?: Set<string>, answers?: MoveAnswers) {
  return (value: Record<string, unknown>) => {
    const result = decodeArchiveResult(value);
    if (result.queued) queued?.add(result.path);
    if (result.queued || result.local) answers?.answeredWithoutChange();
    return result.path;
  };
}

/**
 * The paths the candidates had, of the rework outcomes whose new name (in waiting, from reworkBatchPath) waits for
 * Commit. The records that Rework drops still have those paths.
 */
export function queuedReworkPaths(
  candidates: readonly {path: string}[],
  outcomes: readonly EvidenceMoveOutcome<string>[],
  waiting: ReadonlySet<string>
): string[] {
  return candidates.flatMap((candidate, index) => {
    const outcome = outcomes[index];
    return outcome?.ok && waiting.has(outcome.value) ? [candidate.path] : [];
  });
}

/** Reads a rework batch item's path; that of a PDF whose REWORK name waits for Commit goes into queued. */
export function reworkBatchPath(queued: Set<string>) {
  return (value: Record<string, unknown>) => {
    const context = 'Evidence rework',
      path = evidenceBatchPath('reworked', context)(value);
    if (optionalBoolean(value, 'queued', context) && !optionalBoolean(value, 'cancelled', context)) queued.add(path);
    return path;
  };
}

/**
 * Clean Up's archive request. Apply drops a superseded file (a candidate for a user whose recorded filename differs)
 * from that user's artifacts and records no archive name, the same test as Apply's archivedForUser filter.
 */
export function cleanUpArchiveRequest(candidate: ArchiveCandidate): ArchiveCandidate {
  return {...candidate, dropFromRecords: !!candidate.userId && candidate.filename !== candidate.currentFilename};
}

export type UnarchiveBatchResult = {
  unarchived: string;
  sourceRemoved: boolean;
  sourcePreserved?: boolean;
  queued?: boolean;
};
/**
 * PortableStorage.UnarchiveEvidence sends {unarchived, sourceRemoved: false, sourcePreserved: true}, plus queued: true
 * when the PDF went to the local copy and Commit copies it to the system folder (PortableUnarchiveLocal.cs).
 */
export function decodeUnarchiveBatchResult(value: Record<string, unknown>): UnarchiveBatchResult {
  const context = 'Evidence unarchive',
    sourcePreserved = optionalBoolean(value, 'sourcePreserved', context),
    queued = optionalBoolean(value, 'queued', context);
  return {
    unarchived: stringValue(value.unarchived, context, '$.unarchived'),
    sourceRemoved: booleanValue(value.sourceRemoved, context, '$.sourceRemoved'),
    ...(sourcePreserved === undefined ? {} : {sourcePreserved}),
    ...(queued === undefined ? {} : {queued})
  };
}
