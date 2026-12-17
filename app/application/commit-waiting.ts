/**
 * The files the next Session Commit copies to the system folder, in words: reports and error reports, and SAAR copies.
 * The launcher's pendingFileCount counts all of them; pendingSaarCopyCount is the SAAR copies among them.
 */
export function waitingFilesText(pendingFileCount = 0, pendingSaarCopyCount = 0) {
  const copies = Math.min(Math.max(0, pendingSaarCopyCount), Math.max(0, pendingFileCount)),
    reports = Math.max(0, pendingFileCount - copies);
  return [
    reports ? `${reports} report${reports === 1 ? '' : 's'}` : '',
    copies ? `${copies} SAAR cop${copies === 1 ? 'y' : 'ies'}` : ''
  ]
    .filter(Boolean)
    .join(' and ');
}
