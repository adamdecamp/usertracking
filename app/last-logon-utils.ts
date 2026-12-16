import type {AuditEntry} from './audit-utils.ts';
import type {LastLogonRecord} from './infrastructure/portable-contracts.ts';

export const emptyLastLogonRecord = (): LastLogonRecord => ({
  available: false,
  actor: '',
  timestampUtc: '',
  accessMode: '',
  actionCount: 0,
  syncActions: 0,
  userChanges: 0,
  evidenceActions: 0,
  reportActions: 0,
  administrativeActions: 0
});
const startsSession = (action: string) =>
  /^(?:READ-ONLY SESSION START|FULL ACCESS SESSION START|MAP SYSTEM FOLDER)\b/i.test(action);
// Errors, log-offs, and session ends are not actions the operator took, and their wording (e.g. "User Administration", "evidence") would otherwise be miscounted.
const notAnAction = (action: string) => /^ERROR:|LOG OFF|SESSION END|APPLICATION SHUTDOWN/i.test(action);

// Only the action's name, before its details, is classified: details such as "12 users" or "evidence files
// excluded" would otherwise count an export as a user change. Exports and drafts are checked before user changes
// so that "EXPORT FILTERED USER DIRECTORY CSV" counts as a report. The launcher's PortableLastLogon.cs matches this.
const actionName = (action: string) => {
  const end = action.indexOf(':');
  return end === -1 ? action : action.slice(0, end);
};

function classify(record: LastLogonRecord, action: string) {
  record.actionCount++;
  const name = actionName(action);
  if (/SYNC|CLEAN UP|RECONCILIATION/i.test(name)) record.syncActions++;
  else if (/REPORT|SNAPSHOT|EXPORT|OUTLOOK|DRAFT|NOTIFICATION|EMAIL/i.test(name)) record.reportActions++;
  else if (/USER|PRIVILEGE|ACCOUNT|DISABLE|REENABLE/i.test(name)) record.userChanges++;
  else if (/EVIDENCE|ARCHIVE|REWORK|COMPRESS|ORGANIZE|NORMALIZE/i.test(name)) record.evidenceActions++;
  else record.administrativeActions++;
}

export function lastLogonFromAudit(entries: AuditEntry[]): LastLogonRecord {
  const record = emptyLastLogonRecord();
  for (const entry of [...entries].sort((a, b) => a.sequence - b.sequence)) {
    if (startsSession(entry.action)) {
      Object.assign(record, emptyLastLogonRecord(), {
        available: true,
        actor: entry.actor,
        timestampUtc: entry.timestampUtc,
        accessMode: /^READ-ONLY/i.test(entry.action) ? 'Read-Only' : 'Full Access'
      });
      continue;
    }
    if (
      !record.available ||
      entry.actor.toLocaleLowerCase() !== record.actor.toLocaleLowerCase() ||
      notAnAction(entry.action)
    )
      continue;
    classify(record, entry.action);
  }
  return record;
}

export function lastLogonActionSummary(record: LastLogonRecord): string {
  if (!record.available) return 'No prior application logon is recorded for this information system.';
  const parts: [number, string][] = [
    [record.syncActions, 'sync or cleanup'],
    [record.userChanges, 'user-record'],
    [record.evidenceActions, 'evidence'],
    [record.reportActions, 'report or communication'],
    [record.administrativeActions, 'administrative']
  ];
  const described = parts
    .filter(([count]) => count > 0)
    .map(([count, label]) => `${count} ${label} action${count === 1 ? '' : 's'}`);
  if (!described.length) return 'No recorded changes or exports followed that logon.';
  return `${described.join(described.length === 1 ? '' : described.length === 2 ? ' and ' : ', ').replace(/, ([^,]+)$/, ' and $1')}.`;
}
