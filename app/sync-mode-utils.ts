export type SyncMode = 'daily' | 'legacy';

export function isLegacyImport(mode: SyncMode) {
  return mode === 'legacy';
}

export function syncModeLabel(mode: SyncMode) {
  return isLegacyImport(mode) ? 'Legacy Import' : 'Daily Sync';
}

export function syncModeDescription(mode: SyncMode) {
  return isLegacyImport(mode)
    ? 'For older collections: accepts looser filenames, reads SAAR details from the PDF when a filename falls short, and rechecks every REWORK file. Select Full Rescan to include network folders.'
    : 'Checks loose files and REWORK files in each selected organization folder, gives recognizable files their standard names, and files them by the strict naming rules. Network folders are included only with Full Rescan.';
}

export function shouldReadPdfForFilenameNormalization(mode: SyncMode, unchanged?: boolean) {
  return isLegacyImport(mode) || !unchanged;
}
