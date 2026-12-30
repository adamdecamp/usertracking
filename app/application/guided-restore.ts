/** The launcher's refusal when a backup cannot be combined with this computer's uncommitted changes (PortableRecordsRepair.cs). */
const cannotCombine = 'This backup cannot be combined with the changes on this computer that were not committed.';

/** The launcher restored the system folder and only this computer's local copy is behind (PortableRecordsRepair.cs). */
const localCopyBehind = 'The records in the system folder were restored, but the local copy on this computer could not';

/** The operator chose not to restore: no failure, so nothing is reported or logged. */
export class RestoreCancelledError extends Error {}

type Confirm = (request: {
  title: string;
  summary: string;
  items: string[];
  confirmLabel: string;
  danger: true;
}) => Promise<boolean>;

/**
 * Asks the launcher to restore a backup. In guided recovery (confirm given) this computer's uncommitted changes are
 * kept. When they cannot be combined with the backup nothing was restored, and the operator may restore it without
 * them: the launcher then sets them aside.
 */
export async function requestRestore(
  request: (action: string, init: {method: 'POST'}) => Promise<Response>,
  systemId: string,
  filename: string,
  confirm?: Confirm
) {
  const action = `restore?logical=${encodeURIComponent(systemId)}&file=${encodeURIComponent(filename)}`,
    init = {method: 'POST'} as const;
  if (!confirm) return request(action, init);
  try {
    return await request(`${action}&keep=local`, init);
  } catch (error) {
    const message = error instanceof Error ? error.message : '';
    if (!message.includes(cannotCombine)) throw error;
    if (
      !(await confirm({
        title: 'Restore Without the Uncommitted Changes?',
        summary: message,
        items: [
          'If a newer backup is listed, cancel and select it: it may fit the changes',
          'Uncommitted changes to records on this computer: not in the restored records; a copy is kept in Recovery Archives on this computer',
          'Files waiting for Commit on this computer: kept'
        ],
        confirmLabel: 'Restore Without Them',
        danger: true
      }))
    )
      throw new RestoreCancelledError('Nothing was restored.');
    return request(action, init);
  }
}

export const restoreAudit = (filename: string, created: string, users: number, guided: boolean) =>
  `RESTORE BACKUP: ${filename}; snapshot ${created}; restored ${users} users${guided ? '; guided Read-Only recovery' : ''}`;

export const restoredAnyway = (error: unknown) => error instanceof Error && error.message.includes(localCopyBehind);

export const restoreFailure = (restored: boolean) =>
  restored ? 'The backup was restored, but a step after it failed.' : 'Backup restoration failed.';
