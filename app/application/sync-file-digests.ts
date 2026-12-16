import {sha256Bytes} from '../backup-utils.ts';
import type {InspectedEvidence} from '../evidence-validation.ts';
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
    /**
     * Carries a digest to the path a SHA-256-verified move put the file at, such as Sync organizing it into its
     * document-type folder. The recorded size and time stay, so a file whose size or time changed in the move is not
     * matched and is read again. With no digest at the old path, nothing is trusted at the new one either.
     */
    move(from: string, to: string) {
      const found = entries.get(key(from));
      entries.delete(key(from));
      if (found) entries.set(key(to), found);
      else entries.delete(key(to));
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

/**
 * The digest of a file whose bytes a Sync check already read, as the browser-folder (no launcher) scan does, so "Changed
 * since recorded" works there too without reading the file again. The size and time are the file's as it was read.
 */
export async function digestOfCheckedBytes(
  bytes: Uint8Array,
  inspected: InspectedEvidence,
  encryptedPdf: boolean,
  located: {size?: number | undefined; lastModifiedUnixMs?: number | undefined}
): Promise<FileDigest> {
  const containerSha256 = await sha256Bytes(bytes),
    pdfSha256 = inspected.pdfBytes === bytes ? containerSha256 : await sha256Bytes(inspected.pdfBytes);
  return {
    size: located.size,
    lastModifiedUnixMs: located.lastModifiedUnixMs,
    containerSha256,
    pdfSha256,
    encryptedPdf,
    pdfName: inspected.pdfName
  };
}
