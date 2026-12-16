export type UpdatedSaarRequirementInput = {
  statusChange: boolean;
  modifyingPrivileges: boolean;
  hasUpdatedSaar: boolean;
  overrideSelected: boolean;
  overrideComment: string;
};

export function accessChangeOverrideAllowed(
  input: Pick<UpdatedSaarRequirementInput, 'statusChange' | 'modifyingPrivileges'>
) {
  return input.statusChange || input.modifyingPrivileges;
}

export function updatedSaarRequirementSatisfied(input: UpdatedSaarRequirementInput) {
  if (!input.statusChange && !input.modifyingPrivileges) return true;
  if (input.hasUpdatedSaar) return true;
  return accessChangeOverrideAllowed(input) && input.overrideSelected && input.overrideComment.trim().length > 0;
}

export function reactivationEvidenceRequirementSatisfied(input: {
  reactivating: boolean;
  allRequiredEvidenceSelected: boolean;
  overrideAllowed: boolean;
  overrideSelected: boolean;
  overrideComment: string;
}) {
  if (!input.reactivating || input.allRequiredEvidenceSelected) return true;
  return input.overrideAllowed && input.overrideSelected && input.overrideComment.trim().length > 0;
}

export function manualAddEvidenceGate(input: {
  requiredKinds: string[];
  selectedKinds: string[];
  overrideSelected: boolean;
  overrideComment: string;
}) {
  const selected = new Set(input.selectedKinds),
    missingKinds = input.requiredKinds.filter(kind => !selected.has(kind)),
    missingSaar = missingKinds.includes('SAAR'),
    justification = input.overrideComment.trim();
  const overrideApplied = missingKinds.length > 0 && !missingSaar && input.overrideSelected && justification.length > 0;
  return {allowed: missingKinds.length === 0 || overrideApplied, missingKinds, overrideApplied, justification};
}

/** Plain-language reasons the Add User button is still disabled, in the order the form asks for them. */
export function addUserBlockers(input: {
  last: string;
  first: string;
  organization: string;
  emailValid: boolean;
  privilegedNeeded: boolean;
  privilegedValid: boolean;
  missingKinds: string[];
  overrideSelected: boolean;
  overrideComment: string;
  saarReading: boolean;
  /** Chosen files that cannot be given a stored name for the user as entered. */ unnameableKinds?: readonly string[];
}) {
  const blockers: string[] = [],
    supporting = input.missingKinds.filter(kind => kind !== 'SAAR');
  if (!input.last.trim()) blockers.push('Last Name');
  if (!input.first.trim()) blockers.push('First Name');
  if (!input.organization.trim()) blockers.push('Organization');
  if (!input.emailValid) blockers.push('a valid Official Email');
  if (input.privilegedNeeded && !input.privilegedValid)
    blockers.push('a Privileged Username ending in its type, such as name_admin');
  if (input.missingKinds.includes('SAAR')) blockers.push('the SAAR (it cannot be overridden)');
  if (supporting.length && !input.overrideSelected)
    blockers.push(`${supporting.join(', ')}, or check Override Missing Supporting Documents`);
  if (supporting.length && input.overrideSelected && !input.overrideComment.trim())
    blockers.push('an Override Justification');
  if (input.saarReading) blockers.push('the SAAR to finish reading');
  // A blank name or organization is already listed above and is why no stored name can be made.
  if (input.unnameableKinds?.length && input.last.trim() && input.first.trim() && input.organization.trim())
    blockers.push(
      `a stored name for ${input.unnameableKinds.join(', ')} (check the name, organization, and evidence date)`
    );
  return blockers;
}

const emailPattern = /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i;

export function officialEmailUpdate(currentEmail: string, nextEmail: string, otherEmails: string[] = []) {
  const current = currentEmail.trim(),
    next = nextEmail.trim();
  if (!next) {
    if (current)
      return {allowed: false, reason: 'Official Email cannot be removed from an existing user record.'} as const;
    return {allowed: true, email: ''} as const;
  }
  if (next.length > 254 || !emailPattern.test(next))
    return {allowed: false, reason: 'Enter a valid Official Email address.'} as const;
  if (current.toLowerCase() === next.toLowerCase()) return {allowed: true, email: next} as const;
  if (otherEmails.some(value => value.trim().toLowerCase() === next.toLowerCase()))
    return {allowed: false, reason: 'That Official Email is already assigned to another user record.'} as const;
  return {allowed: true, email: next} as const;
}

export function missingOfficialEmailUpdate(currentEmail: string, nextEmail: string, otherEmails: string[] = []) {
  const current = currentEmail.trim();
  // A blank entry fills nothing in. Allowing it once let the User Record offer "Save Official Email" for every
  // record missing one, then store the record unchanged and report the email as added.
  if (!nextEmail.trim()) return {allowed: false, reason: 'Enter the missing Official Email.'} as const;
  if (current)
    return {
      allowed: false,
      reason: 'Official Email can only be entered here when the user record is missing it.'
    } as const;
  return officialEmailUpdate(currentEmail, nextEmail, otherEmails);
}
