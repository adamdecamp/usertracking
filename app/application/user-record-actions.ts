/**
 * The User Record's main button says what it will do, instead of a bare "Submit": it applies only the account changes
 * chosen in the checkboxes above it.
 */
export function submitLabel(statusChange: boolean, modifyPrivileges: boolean, disabled: boolean) {
  if (statusChange && modifyPrivileges) return 'Apply These Changes';
  if (statusChange) return disabled ? 'Re-enable User' : 'Disable User';
  if (modifyPrivileges) return 'Apply Privilege Change';
  return 'Choose a Change Above';
}
