import type {UserRecord} from '../domain/tracker-models.ts';
import {calendarDateLabel} from '../compliance-time-zone.ts';
import {isDateRecordedKind} from '../domain/training-completions.ts';
import {
  daysOverdueFor,
  daysToDueFor,
  daysUntilDueFor,
  directoryStatusFor,
  gapExceptionFor,
  requiredKinds
} from '../user-status-utils.ts';

const validEmail = (value: string) => value.length <= 254 && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);
const days = (count: number) => `${count} day${count === 1 ? '' : 's'}`;

export type UserNextSteps = {summary: string; steps: string[]};

/**
 * Plain-language next steps for a User Record: what is missing, overdue, or due
 * soon, and what the operator does about it. It uses the same statuses as the
 * directory, so the advice always matches what the record shows.
 */
export function userNextSteps(
  user: UserRecord,
  asOf = new Date(),
  {organizationNotice = false}: {organizationNotice?: boolean} = {}
): UserNextSteps {
  if (user.disabled)
    return {
      summary: 'This user is disabled.',
      steps: ['No compliance action is needed unless the user is re-enabled.']
    };
  const steps: string[] = [];
  let attention = 0,
    // Items a draft would cover: every attention item except a Missing or Overdue one under an active exception.
    draftable = 0,
    soonest: {kind: string; days: number} | undefined;
  const hasEmail = validEmail(user.email.trim());
  if (!hasEmail)
    steps.push('Add the user’s Official Email with Edit User Information. Outlook drafts and Check Outlook need it.');
  for (const kind of requiredKinds(user)) {
    const status = directoryStatusFor(user, kind, asOf),
      exception = gapExceptionFor(user, kind, asOf),
      byDate = isDateRecordedKind(kind),
      covered = exception ? ` An exception is approved through ${calendarDateLabel(exception.expiresOn)}.` : '';
    if (status === 'Missing') {
      attention++;
      if (!exception) draftable++;
      steps.push(
        `${kind}: missing. ${byDate ? 'Ask the user when they completed it, then record the date.' : 'Ask the user to send it.'}${covered}`
      );
    } else if (status === 'Overdue') {
      attention++;
      if (!exception) draftable++;
      steps.push(
        `${kind}: overdue ${days(daysOverdueFor(user, kind, asOf))}. ${byDate ? 'Ask the user to retake it, then record the new completion date.' : 'Ask the user for a current copy.'}${covered}`
      );
    } else if (status === 'Due Within 30 Days') {
      const left = daysUntilDueFor(user, kind, asOf) ?? 0;
      attention++;
      draftable++;
      steps.push(`${kind}: ${left === 0 ? 'due today' : `due in ${days(left)}`}. Remind the user before then.`);
    } else {
      const left = daysToDueFor(user, kind, asOf);
      if (left !== undefined && (!soonest || left < soonest.days)) soonest = {kind, days: left};
    }
  }
  // The same button the User Record shows: an organization that asked for notices gets one, without the user's email.
  if (draftable && organizationNotice)
    steps.push(
      'Choose Prepare Organization Notice below to draft a notice to the user’s organization about these items.'
    );
  else if (draftable && hasEmail) steps.push('Choose Prepare Outlook Draft below to email the user about these items.');
  if (!attention)
    return {
      summary: hasEmail ? 'Nothing is needed now. Every required item is current.' : 'Every required item is current.',
      steps: [...steps, ...(soonest ? [`Next item due: ${soonest.kind} in ${days(soonest.days)}.`] : [])]
    };
  if (!draftable)
    return {
      summary:
        'Not Compliant — only under exception. Every open item is under an active exception, so no draft is needed.',
      steps
    };
  return {summary: `${attention} item${attention === 1 ? ' needs' : 's need'} attention.`, steps};
}
