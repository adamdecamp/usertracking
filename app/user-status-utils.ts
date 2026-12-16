import type {ComplianceStatus} from './compliance-report.ts';
import {evidenceDaysOverdue, evidenceDaysToDue, evidenceDaysUntilDue, evidenceStatusAt} from './compliance-rules.ts';
import {complianceTimeZoneFor} from './compliance-time-zone.ts';
import {acceptsEvidenceExtension} from './evidence-validation.ts';
import {
  canonicalArtifactKind,
  disabledSaarFilename,
  evidenceDateIsInFuture,
  filenameMatchesKind,
  parseDate
} from './filename-utils.ts';
import type {UserRecord} from './domain/tracker-models.ts';
import {completionDate, isDateRecordedKind, newestTrainingCompletion} from './domain/training-completions.ts';
import {requiredKindsForUser} from './user-requirements.ts';
import {activeComplianceException} from './workflow-utils.ts';

/** Newest evidence of `kind` by filename date. Future-dated files (typos such as 2099) never count. */
export function newestMatch<T>(items: T[], kind: string, nameOf: (item: T) => string, now = new Date()) {
  let match: T | undefined,
    newest = -Infinity;
  for (const item of items) {
    const name = nameOf(item);
    if (!filenameMatchesKind(name, kind)) continue;
    const date = parseDate(name),
      time = date?.getTime();
    if (date && time !== undefined && !evidenceDateIsInFuture(date, now) && time > newest) {
      match = item;
      newest = time;
    }
  }
  return match;
}
export function newestArtifactFor(user: UserRecord, kind: string, asOf = new Date()) {
  return newestMatch(
    user.artifacts.filter(
      artifact =>
        canonicalArtifactKind(artifact.kind) === kind &&
        acceptsEvidenceExtension(artifact.filename) &&
        (kind !== 'SAAR' || user.disabled || !disabledSaarFilename(artifact.filename))
    ),
    kind,
    artifact => artifact.filename,
    asOf
  );
}
/**
 * The date that decides a requirement's status: the newest evidence file's filename date, or for training
 * recorded by date (DTA Training) the newest completion date the operator entered. Files never count for those.
 */
export function evidenceDateFor(user: UserRecord, kind: string, asOf = new Date()): Date | undefined {
  // The answer depends only on the user's evidence, completions and disabled flag, and on the UTC day of asOf (future
  // dates are judged by day). It is cached per user and reused only while a snapshot of every one of those inputs,
  // down to each file's name and kind, still matches, so a record changed in any way is always judged again.
  const day = Math.floor(asOf.getTime() / 86_400_000),
    inputs = evidenceInputs(user);
  let entry = evidenceDateCache.get(user);
  if (!entry || entry.day !== day || !sameInputs(entry.inputs, inputs)) {
    entry = {day, inputs, dates: new Map()};
    evidenceDateCache.set(user, entry);
  }
  if (entry.dates.has(kind)) {
    const cached = entry.dates.get(kind);
    return cached === undefined ? undefined : new Date(cached);
  }
  const date = uncachedEvidenceDateFor(user, kind, asOf);
  entry.dates.set(kind, date?.getTime());
  return date;
}
type EvidenceDateEntry = {day: number; inputs: unknown[]; dates: Map<string, number | undefined>};
const evidenceDateCache = new WeakMap<UserRecord, EvidenceDateEntry>();
function evidenceInputs(user: UserRecord) {
  const inputs: unknown[] = [user.disabled, user.artifacts.length];
  for (const artifact of user.artifacts) inputs.push(artifact, artifact.kind, artifact.filename);
  inputs.push(user.trainingCompletions?.length ?? -1);
  for (const completion of user.trainingCompletions ?? [])
    inputs.push(completion, completion.kind, completion.completedOn);
  return inputs;
}
function sameInputs(left: unknown[], right: unknown[]) {
  if (left.length !== right.length) return false;
  for (let index = 0; index < left.length; index++) if (left[index] !== right[index]) return false;
  return true;
}
function uncachedEvidenceDateFor(user: UserRecord, kind: string, asOf: Date): Date | undefined {
  if (isDateRecordedKind(kind)) {
    const completion = newestTrainingCompletion(user.trainingCompletions, kind, asOf);
    return completion ? completionDate(completion.completedOn) : undefined;
  }
  const artifact = newestArtifactFor(user, kind, asOf);
  return artifact ? parseDate(artifact.filename) : undefined;
}
/** Due dates follow the time zone recorded on the user's information system. */
const zoneFor = (user: UserRecord) => complianceTimeZoneFor(user.systemId);
export function statusFor(user: UserRecord, kind: string, asOf = new Date()): ComplianceStatus {
  const date = evidenceDateFor(user, kind, asOf);
  return date ? evidenceStatusAt(kind, date, asOf, zoneFor(user)) : 'Missing';
}
export function daysOverdueFor(user: UserRecord, kind: string, asOf: Date) {
  const date = evidenceDateFor(user, kind, asOf);
  return date ? evidenceDaysOverdue(kind, date, asOf, zoneFor(user)) : 0;
}
export function daysUntilDueFor(user: UserRecord, kind: string, asOf: Date) {
  const date = evidenceDateFor(user, kind, asOf);
  return date ? evidenceDaysUntilDue(kind, date, asOf, zoneFor(user)) : undefined;
}
export function daysToDueFor(user: UserRecord, kind: string, asOf: Date) {
  const date = evidenceDateFor(user, kind, asOf);
  return date ? evidenceDaysToDue(kind, date, asOf, zoneFor(user)) : undefined;
}
export function isDueWithin30Days(user: UserRecord, kind: string, asOf = new Date()) {
  return statusFor(user, kind, asOf) === 'Current' && daysUntilDueFor(user, kind, asOf) !== undefined;
}
export function directoryStatusFor(user: UserRecord, kind: string, asOf: Date) {
  return isDueWithin30Days(user, kind, asOf) ? 'Due Within 30 Days' : statusFor(user, kind, asOf);
}
export const exceptionFor = (user: UserRecord, kind: string, asOf = new Date()) =>
  activeComplianceException(user.exceptions, kind, asOf, zoneFor(user));
/**
 * The active exception for an item, but only while the item is a gap (Missing or Overdue). An exception stays on
 * record until its end date, yet a Current or due-soon item is not excepted: reminders go out and nothing shows it
 * as excepted. If the item lapses again before the end date, the exception covers it again.
 */
export function gapExceptionFor(user: UserRecord, kind: string, asOf = new Date()) {
  const status = statusFor(user, kind, asOf);
  return status === 'Missing' || status === 'Overdue' ? exceptionFor(user, kind, asOf) : undefined;
}
export const needsElevatedRole = (roles: string[]) => roles.includes('Privileged');
export const requiredKinds = (user: UserRecord) => requiredKindsForUser(user);
