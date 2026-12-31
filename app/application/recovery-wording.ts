// Plain wording for the Recovery Center. The launcher records operation names, stages and times in the form it needs
// for recovery (for example "state-commit", "committed", an ISO UTC time); operators see them in everyday words.

const runStates: Readonly<Record<string, string>> = {
  running: 'In Progress',
  completed: 'Finished',
  failed: 'Did Not Finish'
};
const stages: Readonly<Record<string, string>> = {
  authorized: 'Started',
  committed: 'Saved',
  failed: 'Stopped'
};
const actions: Readonly<Record<string, string>> = {
  'state-commit': 'Saving records',
  'audit-batch': 'Writing the audit log',
  'workspace-publish': 'Committing the session',
  'evidence-batch': 'Storing evidence',
  'normalize-batch': 'Renaming evidence files',
  'organize-batch': 'Filing evidence',
  'renamer-queue': 'Renaming documents',
  'restore-active': 'Recovering archived documents',
  'outlook-draft': 'Preparing an Outlook draft',
  organizations: 'Saving organizations',
  'last-logon': 'Recording last logon',
  'sync-job': 'Sync',
  'catalog-restore-previous': 'Restoring the earlier records',
  'saar-copy-publish': 'Publishing a SAAR copy at Commit',
  'saar-copy-quarantine': 'Setting aside a local SAAR copy'
};
const words = (value: string) => value.replace(/[-_]+/g, ' ').replace(/^\w/, letter => letter.toUpperCase());

export const recoveryRunState = (state?: string) => (state ? (runStates[state] ?? words(state)) : 'None');
export const recoveryStage = (stage?: string) => (stage ? (stages[stage] ?? words(stage)) : 'Unknown');
export const recoveryAction = (action?: string) => (action ? (actions[action] ?? words(action)) : 'Unknown');

/** A launcher UTC time shown in this PC's local time, or the text as recorded when it is not a time. */
export function recoveryTime(utc?: string) {
  if (!utc) return 'Unknown';
  const time = new Date(utc);
  return Number.isNaN(time.getTime()) ? utc : time.toLocaleString();
}

/** The detail line: a finished run needs no launcher wording, and anything else keeps the launcher's own message. */
export const recoveryDetail = (state?: string, message?: string) =>
  state === 'completed' ? 'Finished normally. Nothing needs to be recovered.' : (message ?? 'No detail recorded.');

/** Retry Through Sync is the main button only when something did not finish. */
export const recoveryNeedsRetry = (state: string | undefined, pendingRetries: number) =>
  pendingRetries > 0 || state === 'failed' || state === 'running';
