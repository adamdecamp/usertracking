import {disabledSaarFilename} from '../filename-utils.ts';
import {usableFilenameIdentity} from '../manual-saar-utils.ts';
import {reactivationSaarEligibility, type ReactivationEvidenceUser} from '../workflow-utils.ts';
import type {SaarReadResult} from './saar-read-result.ts';

export const disabledSaarUploadRefusal =
  'This SAAR is marked DISABLED. A DISABLED SAAR can be attached only as the Updated SAAR for Disable User, which stores it under its DISABLED name. Choose an active SAAR here.';

/**
 * Why a SAAR chosen in the User Record cannot be used, or undefined when it can. The SAAR is read the same way Add
 * User reads it: a SAAR that is not a fillable form is refused, and an encrypted SAAR (whose fields cannot be read) is
 * accepted. A DISABLED SAAR is accepted only for Disable User.
 */
export function userRecordSaarRefusal(
  filename: string,
  read: Pick<SaarReadResult, 'error' | 'manualEntryAllowed'>,
  disabling: boolean
) {
  if (disabledSaarFilename(filename) && !disabling) return disabledSaarUploadRefusal;
  if (read.error && !read.manualEntryAllowed) return `SAAR: ${read.error}`;
  return undefined;
}

// Spacing, hyphens, apostrophes, and accents are not a different name: "Doe-Smith" and "Doe Smith", and "José" and
// "Jose", are the same person.
const nameKey = (value: string) =>
    value
      .normalize('NFD')
      .replace(/\p{M}/gu, '')
      .toUpperCase()
      .replace(/[^A-Z0-9]/g, ''),
  namesDiffer = (record: {last: string; first: string}, last: string, first: string) =>
    (!!nameKey(last) && nameKey(last) !== nameKey(record.last)) ||
    (!!nameKey(first) && nameKey(first) !== nameKey(record.first));

/**
 * Where the SAAR clearly names someone other than the record: a last or first name on the form that differs, a name in
 * the SAAR filename (or in the name of the PDF inside its ZIP) that differs, or an Official Email that differs (case is
 * ignored). The stored name is built from the record, not from the filename, so a filename that names someone else is
 * reported even when the form's name cannot be read. A value the SAAR or the record does not have is not compared.
 */
export function userRecordSaarDifferences(
  record: {last: string; first: string; email: string},
  read: Pick<SaarReadResult, 'identity' | 'email' | 'pdfName'>,
  filename = ''
) {
  const differences: string[] = [],
    formLast = read.identity?.last.trim() ?? '',
    formFirst = read.identity?.first.trim() ?? '';
  if (namesDiffer(record, formLast, formFirst))
    differences.push(
      `Name on the SAAR: ${formLast || record.last}, ${formFirst || record.first} (record: ${record.last}, ${record.first})`
    );
  const filenameIdentity = [filename, read.pdfName ?? '']
    .filter(Boolean)
    .map(usableFilenameIdentity)
    .find(identity => identity && namesDiffer(record, identity.last, identity.first));
  if (filenameIdentity)
    differences.push(
      `Name in the SAAR filename: ${filenameIdentity.last}, ${filenameIdentity.first} (record: ${record.last}, ${record.first})`
    );
  const formEmail = read.email.trim(),
    recordEmail = record.email.trim();
  if (formEmail && recordEmail && formEmail.toLowerCase() !== recordEmail.toLowerCase())
    differences.push(`Official Email on the SAAR: ${formEmail} (record: ${recordEmail})`);
  return differences;
}

/** The change record note for a SAAR the operator confirmed although it differs from the record. */
export const userRecordSaarDifferenceNote = (differences: string[]) =>
  differences.length ? `SAAR differs from the record, confirmed by the operator: ${differences.join('; ')}` : '';

/**
 * Re-enable with a SAAR runs the check Sync runs before it proposes a Re-enable: the SAAR, by the date in the name it
 * is stored under, must be newer than the disable. Undefined when it is.
 */
export function reenableSaarRefusal(user: ReactivationEvidenceUser, storedFilename: string) {
  const eligibility = reactivationSaarEligibility(user, storedFilename);
  return eligibility.eligible
    ? undefined
    : `This SAAR cannot be used to re-enable the user: ${eligibility.reason} The account remains Disabled. Choose a SAAR dated after the account was disabled.`;
}

type ChosenSaar = {filename: string; storedAs?: string | undefined};
/**
 * The SAAR checks Submit repeats, since Disable, Re-enable, and Modify Privileges can be changed after a SAAR is
 * chosen. The Updated SAAR is the one stored when both it and a row SAAR are chosen.
 */
export function userRecordSubmitSaarRefusal(input: {
  user: ReactivationEvidenceUser;
  statusChange: boolean;
  updatedSaar?: ChosenSaar | undefined;
  rowSaar?: ChosenSaar | undefined;
}) {
  const disabling = input.statusChange && !input.user.disabled,
    reactivating = input.statusChange && input.user.disabled;
  if (input.updatedSaar && !disabling && disabledSaarFilename(input.updatedSaar.filename))
    return disabledSaarUploadRefusal;
  if (input.rowSaar && disabledSaarFilename(input.rowSaar.filename)) return disabledSaarUploadRefusal;
  const used = input.updatedSaar ?? input.rowSaar;
  return reactivating && used?.storedAs ? reenableSaarRefusal(input.user, used.storedAs) : undefined;
}
