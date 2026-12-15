/**
 * The User Record's main button says what it will do, instead of a bare "Submit". An account change (Disable,
 * Re-enable, Modify Privileges) names the change; otherwise the button names the files it will store or the Official
 * Email it will save. With nothing chosen it says so, and stays off.
 */
export function submitLabel({
  statusChange,
  modifyPrivileges,
  disabled,
  files = 0,
  emailUpdate = false
}: {
  statusChange: boolean;
  modifyPrivileges: boolean;
  disabled: boolean;
  /** Evidence files chosen in the record and not yet stored. */
  files?: number;
  /** A missing Official Email is about to be filled in. */
  emailUpdate?: boolean;
}) {
  if (statusChange && modifyPrivileges) return 'Apply These Changes';
  if (statusChange) return disabled ? 'Re-enable User' : 'Disable User';
  if (modifyPrivileges) return 'Apply Privilege Change';
  if (files > 0) return `Store ${files} File${files === 1 ? '' : 's'}`;
  if (emailUpdate) return 'Save Official Email';
  return 'Nothing to Save';
}

/** "4 of 6 required items current", plus any items covered by an active exception. */
export function requirementProgress(current: number, total: number, excepted: number) {
  if (!total) return 'No required items';
  const base = `${current} of ${total} required item${total === 1 ? '' : 's'} current`;
  return excepted ? `${base} · ${excepted} under exception` : base;
}
