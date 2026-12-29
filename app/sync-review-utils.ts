import type {UserRecord} from './domain/tracker-models';
import {oneLineText} from './error-utils.ts';
import {existingOrganizationName} from './organization-name.ts';

type SyncReviewUser = {
  record: UserRecord;
  emailRequired?: boolean | undefined;
  filenameOnly?: boolean | undefined;
  possibleMatches?: readonly unknown[] | undefined;
  missingOfficialEmail?: boolean | undefined;
  encryptedFilenameOverride?: boolean | undefined;
};

export function syncNewUserReviewText(item: SyncReviewUser) {
  const role = `Role: ${item.record.roles.join(', ')} · ${item.record.artifacts.length} evidence file${item.record.artifacts.length === 1 ? '' : 's'} matched`;
  if (item.record.disabled)
    return 'The newest dated SAAR is marked DISABLED. This historical account is created as Disabled, and its archived evidence remains associated so Current, Missing, and Overdue statuses stay visible for possible re-enablement.';
  if (item.encryptedFilenameOverride)
    return `Encrypted SAAR accepted by the complete filename gate; PDF contents and signatures were not verified. Official Email remains Missing until entered manually · ${role}`;
  if (item.missingOfficialEmail)
    return `${item.record.email ? 'Official Email was entered manually during Sync Review.' : 'Official Email Missing — manual entry is required in Sync Review or the User Record.'} The validated SAAR remains associated with this user · ${role}`;
  if (item.filenameOnly)
    return `This person comes from a file name only. SAAR, Official Email and all documents are Missing. No file is recorded for this person until its name passes the file name check: a name that passes has the form Last_First_(ORG)_Document_DDMMMYYYY, with a document type the app recognises and a date that is not in the future. Rename the file, then run Sync again. This proposal starts unselected; select its check box to add the person${item.possibleMatches?.length ? '. Choosing an existing user record here renames and records nothing' : ''} · ${role}`;
  if (item.emailRequired === false)
    return `Supporting evidence created this record; SAAR and Official Email are Missing · ${role}`;
  return `Email read from the fillable SAAR · ${role}`;
}

/**
 * A new user approved in Sync review, with the names the operator typed trimmed to one line and kept within
 * what a saved record allows (100 characters for each name, 200 for the organization). An organization that
 * matches an existing one ignoring case keeps the existing spelling.
 */
export function approvedNewUserRecord(record: UserRecord, existingOrganizations: readonly string[]): UserRecord {
  const line = (value: string, limit: number) => oneLineText(value).slice(0, limit).trim();
  return {
    ...record,
    last: line(record.last, 100),
    first: line(record.first, 100),
    organization: existingOrganizationName(line(record.organization, 200), existingOrganizations)
  };
}
