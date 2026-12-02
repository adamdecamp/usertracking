import {canonicalArtifactKind} from './filename-utils.ts';
import {dayNumberOfUtcDate, fallbackTimeZone, localDayNumber} from './compliance-time-zone.ts';

export const annualRevalidationKinds = [
  'DoD Cyber Cert',
  'User Agreement',
  '8140 Cert Memo',
  'Privileged User Training Cert',
  'DTA Training'
] as const;

const annualRevalidationKindSet = new Set<string>(annualRevalidationKinds);

export function isAnnualRevalidationRequirement(kind: string) {
  return annualRevalidationKindSet.has(canonicalArtifactKind(kind));
}

/**
 * The calendar due date (stored as UTC midnight) one year after the evidence date. Evidence dated 29 February is due
 * on 28 February of the next year, never 1 March, so the year is never longer than twelve months. A compliance
 * exception's one-year end date follows the same rule (`calendarDateYearsLater`).
 */
export function requirementDueDate(kind: string, evidenceDate: Date) {
  if (!isAnnualRevalidationRequirement(kind)) return;
  const due = new Date(evidenceDate),
    day = due.getUTCDate(),
    year = due.getUTCFullYear() + 1,
    lastDay = new Date(Date.UTC(year, due.getUTCMonth() + 1, 0)).getUTCDate();
  due.setUTCDate(1);
  due.setUTCFullYear(year);
  due.setUTCDate(Math.min(day, lastDay));
  return due;
}

/**
 * Days from today to the due date in the system's time zone: 0 on the due
 * date, negative once overdue. Undefined for evidence that never expires.
 */
function daysToDue(kind: string, evidenceDate: Date, asOf: Date, timeZone: string) {
  const due = requirementDueDate(kind, evidenceDate);
  return due ? dayNumberOfUtcDate(due) - localDayNumber(asOf, timeZone) : undefined;
}

/** Evidence stays Current through its due date and is Overdue from the next local day. */
export function evidenceStatusAt(
  kind: string,
  evidenceDate: Date,
  asOf: Date,
  timeZone = fallbackTimeZone()
): 'Current' | 'Overdue' {
  const days = daysToDue(kind, evidenceDate, asOf, timeZone);
  return days !== undefined && days < 0 ? 'Overdue' : 'Current';
}

export function evidenceDaysOverdue(kind: string, evidenceDate: Date, asOf: Date, timeZone = fallbackTimeZone()) {
  const days = daysToDue(kind, evidenceDate, asOf, timeZone);
  return days !== undefined && days < 0 ? -days : 0;
}

/** Days until due when within 30 days (0 means due today); otherwise undefined. */
export function evidenceDaysUntilDue(kind: string, evidenceDate: Date, asOf: Date, timeZone = fallbackTimeZone()) {
  const days = daysToDue(kind, evidenceDate, asOf, timeZone);
  return days !== undefined && days >= 0 && days <= 30 ? days : undefined;
}
/** Days until the requirement is due, at any distance (negative once overdue); undefined when it never expires. */
export function evidenceDaysToDue(kind: string, evidenceDate: Date, asOf: Date, timeZone = fallbackTimeZone()) {
  return daysToDue(kind, evidenceDate, asOf, timeZone);
}
