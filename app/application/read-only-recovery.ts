export type ReadOnlyRecoveryCategory =
  | 'availability'
  | 'exclusive-access'
  | 'database-integrity'
  | 'audit-integrity'
  | 'compatibility'
  | 'local-workspace'
  | 'unknown';

export type ReadOnlyRecovery = {
  systemId: string;
  context: string;
  detail: string;
  category: ReadOnlyRecoveryCategory;
  title: string;
  guidance: string;
  retryLabel: string;
  backupRestoreAvailable: boolean;
};

/** The one-time notice when an older workstation had several system folders mapped; R.A.P.T.O.R. now keeps one. */
export function droppedMappingsNotice(folders: readonly string[]) {
  const list =
    folders.length === 1 ? folders[0] : `${folders.slice(0, -1).join(', ')} and ${folders[folders.length - 1]}`;
  return `R.A.P.T.O.R. tracks one information system, so this computer now keeps only the system you used last. ${list} ${folders.length === 1 ? 'is' : 'are'} no longer mapped here; nothing in ${folders.length === 1 ? 'that system folder' : 'those system folders'} was changed.`;
}

/**
 * The notice when this computer has two local copies of the system and the one not shown may hold changes or files. Its
 * first line is all that shows until View Details is opened. What counts as work is LocalCopyUse
 * (PortableLocalCopyPlace.cs).
 */
export function otherLocalCopyNotice(folder: string) {
  return [
    'This computer has a second local copy of this system. It may hold changes or files not shown here. Finish and commit work here, then restart R.A.P.T.O.R.: it opens the second copy if work waits there. Keep both folders.',
    `The second copy is in ${folder}. Nothing was deleted.`,
    'If work waits in the second copy for Daily Sync, review or Commit, or in its New SAARs folders, R.A.P.T.O.R. opens it by the next start after no such work is left in the copy shown here. Outside the New SAARs folders, REWORK files that are not in the records, ZIPs whose PDF is also beside them as a REWORK file, and PDFs and ZIPs that only Legacy Import lists, do not count as work.',
    'If the second copy holds only such REWORK files, PDFs or ZIPs, R.A.P.T.O.R. opens it by the next start after the copy shown here has no work and none of them.',
    'If the second copy holds only files that were set aside, look for them in its folder.'
  ].join('\n');
}

let toldLocalCopy: string | undefined;

/**
 * The notice that replaces the last one, after the launcher named the second local copy of the system now open or
 * answered without one: undefined when nothing changed, empty when the last notice was about another local copy and
 * there is none now.
 */
export function changedLocalCopyNotice(folder: string | undefined) {
  if (folder === toldLocalCopy) return undefined;
  toldLocalCopy = folder;
  return folder ? otherLocalCopyNotice(folder) : '';
}

function recoveryDetail(error: unknown) {
  return error instanceof Error
    ? error.message
    : typeof error === 'string'
      ? error
      : 'The original failure did not provide additional detail.';
}

/** Why Full Access was not opened when the start-up check passed and the organization folder list then failed. */
export const organizationListFailed =
  'The system folder passed its start-up check, but the organization folder list could not be read.';

/**
 * A Full Access start reads the organization folder list, which only the Sync scope uses, after the start-up check and
 * the Previous Application Logon notice. When that read fails the start ends in Read-Only Access, as it did when the
 * list was read first, and the operator is told what failed: the check itself passed. Full Access is given back by the
 * caller before this runs.
 */
export async function organizationListRecovery(
  error: unknown,
  systemId: string,
  report: (
    context: string,
    error: unknown,
    systemId: string,
    options: {audit: false}
  ) => Promise<{message: string; detail: string}>,
  activate: (systemId: string, context: string, error: unknown, message: string, healthMessage: string) => Promise<void>
) {
  const reported = await report(organizationListFailed, error, systemId, {audit: false});
  await activate(
    systemId,
    organizationListFailed,
    error,
    `Full Access was not opened. Read-Only Access remains available. ${reported.message}`,
    reported.detail
  );
}

export function readOnlyRecoveryFor(systemId: string, context: string, error: unknown): ReadOnlyRecovery {
  const detail = recoveryDetail(error),
    combined = `${context} ${detail}`;
  // Named by its context, never by words in the failure: nothing in the records, backups or audit log was refused.
  if (context === organizationListFailed)
    return {
      systemId,
      context,
      detail,
      category: 'unknown',
      title: 'Organization Folders Could Not Be Listed',
      guidance:
        'Read-Only lookup remains available. Retry Full Access; the system folder is checked again before Full Access opens.',
      retryLabel: 'Retry Full Access',
      backupRestoreAvailable: false
    };
  if (/audit|hash chain|chain head|signature receipt/i.test(combined))
    return {
      systemId,
      context,
      detail,
      category: 'audit-integrity',
      title: 'Audit Integrity Requires Attention',
      guidance:
        'The audit chain must be repaired or independently reviewed before Full Access can reopen. A backup cannot replace audit history.',
      retryLabel: 'Verify Audit And Retry',
      backupRestoreAvailable: false
    };
  if (/schema|database version|client version|requires (?:a )?newer|unsupported version|incompatible/i.test(combined))
    return {
      systemId,
      context,
      detail,
      category: 'compatibility',
      title: 'Application Update Required',
      guidance:
        'Use the current approved R.A.P.T.O.R. release, then retry. This version will not overwrite records created by a newer client.',
      retryLabel: 'Retry After Updating',
      backupRestoreAvailable: false
    };
  if (
    /another operator|exclusive|editor lease|lease.*(?:owned|held|acquire)|in use|full access (?:hold|fencing)/i.test(
      combined
    )
  )
    return {
      systemId,
      context,
      detail,
      category: 'exclusive-access',
      title: 'Another Editor Has Full Access',
      guidance:
        'Read-Only lookup can continue. Retry after the other operator commits or ends the Full Access session.',
      retryLabel: 'Retry Full Access',
      backupRestoreAvailable: false
    };
  if (/protected local|local workspace|local copy|decrypt|windows account|dpapi|local working database/i.test(combined))
    return {
      systemId,
      context,
      detail,
      category: 'local-workspace',
      title: 'Protected Local Copy Requires Attention',
      guidance:
        'Leave the local copy in place. Retry after confirming the same Windows account is in use, or use the legacy local copy recovery when it is offered.',
      retryLabel: 'Retry Protected Local Copy',
      backupRestoreAvailable: false
    };
  if (
    /network|vpn|shared folder|unavailable|offline|failed to fetch|timed? out|stopped responding|connection|path.*(?:missing|not found)|file system/i.test(
      combined
    )
  )
    return {
      systemId,
      context,
      detail,
      category: 'availability',
      title: 'System Folder Is Unavailable',
      guidance:
        'The protected local copy remains available for lookup. Confirm the system folder or VPN is connected, then retry the verified Full Access check.',
      retryLabel: 'Retry System Folder',
      backupRestoreAvailable: false
    };
  if (
    /database|manifest|records file|records catalog|records section|checksum|sha-?256|snapshot|backup|content hash|integrity|malformed|invalid data/i.test(
      combined
    )
  )
    return {
      systemId,
      context,
      detail,
      category: 'database-integrity',
      title: 'Records Integrity Requires Recovery',
      guidance:
        'Retry verification first. If it still fails, select a verified backup and run Test Restore before restoring it with Full Access.',
      retryLabel: 'Verify And Retry Full Access',
      backupRestoreAvailable: true
    };
  return {
    systemId,
    context,
    detail,
    category: 'unknown',
    title: 'Full Access Could Not Be Verified',
    guidance:
      'Read-Only lookup remains available. Retry the controlled verification; the failure will remain in the daily error report.',
    retryLabel: 'Retry Full Access',
    backupRestoreAvailable: false
  };
}
