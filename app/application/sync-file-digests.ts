import type {SaarFormFields} from '../saar-form-utils.ts';

/**
 * What the content check learned about one file while it held the file's bytes: its hashes and, for a SAAR, its form
 * fields. Sync's later analysis steps (new-user SAAR fields, collision and duplicate hashes) use it instead of reading
 * the same file from the shared folder again. Applying a review still reads each file, because files can change
 * between the scan and the apply.
 */
export type FileDigest = {
  size?: number | undefined;
  lastModifiedUnixMs?: number | undefined;
  containerSha256: string;
  pdfSha256: string;
  encryptedPdf: boolean;
  pdfName: string;
  saarFields?: SaarFormFields | undefined;
};
type LocatedFile = {path: string; size?: number | undefined; lastModifiedUnixMs?: number | undefined};

const key = (path: string) => path.replaceAll('\\', '/').toUpperCase();

/** The digests of one Sync. A file renamed or replaced during Sync is not matched, so it is read again. */
export function createSyncDigests() {
  const entries = new Map<string, FileDigest>();
  return {
    record(path: string, digest: FileDigest) {
      entries.set(key(path), digest);
    },
    /** Drops a path whose file was renamed or moved, so a later file at either path is read rather than trusted. */
    forget(path: string) {
      entries.delete(key(path));
    },
    /** The digest for a file this Sync checked, or undefined when it was not checked or its size or time differ. */
    find(file: LocatedFile) {
      const found = entries.get(key(file.path));
      if (!found) return;
      if (file.size !== undefined && found.size !== undefined && file.size !== found.size) return;
      if (
        file.lastModifiedUnixMs !== undefined &&
        found.lastModifiedUnixMs !== undefined &&
        file.lastModifiedUnixMs !== found.lastModifiedUnixMs
      )
        return;
      return found;
    },
    clear() {
      entries.clear();
    },
    get size() {
      return entries.size;
    }
  };
}
export type SyncDigests = ReturnType<typeof createSyncDigests>;
