import type {ChangeRecord} from '../domain/tracker-models.ts';

/**
 * Versions before 1.9.7 could write "added missing Official Email" into a User Record's history when no Official Email
 * was saved: a blank entry passed the email check, so every save of a record with no email claimed to add one. Those
 * history entries (and their audit lines) stay as written; the User Record only shows a note beside them. Nothing here
 * changes stored data.
 */
export const falseEmailAction = 'added missing Official Email';

/** The description the main button wrote when the email claim was the only thing in the action. */
export const falseEmailCannedDescription = 'Official Email added to a record where the SAAR parser did not recover it.';

/**
 * 1.2.63 (2026-09-28) removed the only Official Email field the main button used. From then until the fix, that
 * button could not save an email, so every entry it wrote claiming one is false. The cutoff is local midnight, to match
 * the local date the User Record shows, so an entry shown on 2026-09-27 is never caught by this rule.
 */
const mainButtonEmailRemovedAt = new Date(2026, 8, 28).getTime();

/** Edit User Information records an email it saved on a record without one as "Official Email blank to <email>". */
const emailSavedLaterPattern = /Official Email blank to /;

export const falseEmailNoteText =
  'No Official Email was saved by this action. Versions before 1.9.7 recorded this in error.';
export const falseEmailNoteWithDescriptionText =
  'No Official Email was saved by this action, and the description above is also in error. Versions before 1.9.7 recorded this in error.';

/**
 * The note to show under one history entry, or null for none. `index` is the entry's position in the record's full
 * change list (not in a filtered or shortened list), so "a later change" means a later one in the stored history.
 *
 * The entry is known to be false when the record still has no Official Email (an email can never be removed), when a
 * later Edit User Information entry saved one onto a blank record, or when it was written after the main button lost
 * its email field. An older entry on a record that now has an email cannot be told apart from a real one, so it gets no
 * note. Only the email clause is in question; the action's other parts are left alone.
 */
export function falseEmailHistoryNote(
  userEmail: string,
  changes: readonly ChangeRecord[],
  index: number
): string | null {
  const change = changes[index];
  if (!change || !change.action.split('; ').includes(falseEmailAction)) return null;
  const timestamp = Date.parse(change.timestamp),
    stillBlank = !userEmail.trim(),
    savedLater = changes
      .slice(index + 1)
      .some(later => later.action === 'Edit User Information' && emailSavedLaterPattern.test(later.description)),
    afterFieldRemoved = Number.isFinite(timestamp) && timestamp >= mainButtonEmailRemovedAt;
  if (!stillBlank && !savedLater && !afterFieldRemoved) return null;
  return change.description.trim() === falseEmailCannedDescription
    ? falseEmailNoteWithDescriptionText
    : falseEmailNoteText;
}
