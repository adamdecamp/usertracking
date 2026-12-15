// Small typed helpers for app/evidence-storage.ts: folder listing in the browser and the launcher's evidence batch
// results. Kept apart so node tests can import them (evidence-storage.ts itself cannot be loaded by node tests).
import {booleanValue, optionalBoolean, stringValue} from './infrastructure/runtime-decoders.ts';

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

export type UnarchiveBatchResult = {unarchived: string; sourceRemoved: boolean; sourcePreserved?: boolean};
/** PortableStorage.UnarchiveEvidence sends {unarchived, sourceRemoved: false, sourcePreserved: true}. */
export function decodeUnarchiveBatchResult(value: Record<string, unknown>): UnarchiveBatchResult {
  const context = 'Evidence unarchive',
    sourcePreserved = optionalBoolean(value, 'sourcePreserved', context);
  return {
    unarchived: stringValue(value.unarchived, context, '$.unarchived'),
    sourceRemoved: booleanValue(value.sourceRemoved, context, '$.sourceRemoved'),
    ...(sourcePreserved === undefined ? {} : {sourcePreserved})
  };
}
