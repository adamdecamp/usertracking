/**
 * The "<ORG> New SAARs" folder holds returned SAARs that are not processed yet. It exists only in the launcher's
 * local workspace and is created on demand. It is never published, never a Commit source, never scanned by Sync and
 * never renamed, marked REWORK, archived or organized. The name ends in no document type, so it is never read as the
 * organization's SAAR document folder. Mirrors IsNewSaarsDirectory in portable-launcher/PortableNewSaars.cs.
 */
export const newSaarsFolderSuffix = ' New SAARs';

/** True for "New SAARs" and for any folder name that ends in " New SAARs". */
export function newSaarsDirectory(name: string) {
  const value = name.trim().toLowerCase();
  return value === 'new saars' || value.endsWith(newSaarsFolderSuffix.toLowerCase());
}
