import {isCalendarDay} from './compliance-log.ts';

/**
 * Manifest v13: training the operator records by completion date instead of by evidence file. DTA Training
 * (required for DTA and S-DTA users) is tracked this way: its status comes only from the newest recorded
 * date, and DTA Training files never count toward it.
 */
export const dateRecordedKinds = ['DTA Training'] as const;
export type DateRecordedKind = (typeof dateRecordedKinds)[number];

export type TrainingCompletion = {
  id: string;
  kind: DateRecordedKind;
  /** The calendar day (YYYY-MM-DD) the user completed the training. */
  completedOn: string;
  recordedAt: string;
  recordedBy: string;
};

export const trainingCompletionLimit = 100;
/** The earliest completion date accepted; anything older is a typing mistake. */
export const earliestTrainingCompletion = '2000-01-01';

export function isDateRecordedKind(kind: string): kind is DateRecordedKind {
  return (dateRecordedKinds as readonly string[]).includes(kind);
}

const boundedText = (value: unknown, limit: number): value is string =>
  typeof value === 'string' && value.trim().length > 0 && value.length <= limit && !/[\r\n\u0000]/.test(value);

/** Decodes an untrusted stored list. Any invalid or duplicate entry rejects the whole list. */
export function decodeTrainingCompletions(value: unknown): TrainingCompletion[] | undefined {
  if (!Array.isArray(value) || value.length > trainingCompletionLimit) return;
  const ids = new Set<string>(),
    list: TrainingCompletion[] = [];
  for (const item of value) {
    if (!item || typeof item !== 'object' || Array.isArray(item)) return;
    const entry = item as Partial<TrainingCompletion>;
    if (
      Object.keys(entry).length !== 5 ||
      !boundedText(entry.id, 100) ||
      ids.has(entry.id) ||
      typeof entry.kind !== 'string' ||
      !isDateRecordedKind(entry.kind) ||
      !isCalendarDay(entry.completedOn) ||
      entry.completedOn < earliestTrainingCompletion ||
      !boundedText(entry.recordedAt, 50) ||
      !boundedText(entry.recordedBy, 500)
    )
      return;
    ids.add(entry.id);
    list.push({
      id: entry.id,
      kind: entry.kind,
      completedOn: entry.completedOn,
      recordedAt: entry.recordedAt,
      recordedBy: entry.recordedBy
    });
  }
  return list;
}

/** The UTC-midnight date of a YYYY-MM-DD day, the same form filename dates use. */
export const completionDate = (completedOn: string) => new Date(`${completedOn}T00:00:00.000Z`);

/** The newest recorded completion of `kind`. A date after tomorrow (a typing mistake) never counts. */
export function newestTrainingCompletion(
  completions: readonly TrainingCompletion[] | undefined,
  kind: string,
  asOf = new Date()
) {
  const latest = Math.floor(asOf.getTime() / 86_400_000) + 1;
  let newest: TrainingCompletion | undefined;
  for (const item of completions ?? [])
    if (
      item.kind === kind &&
      Math.floor(completionDate(item.completedOn).getTime() / 86_400_000) <= latest &&
      (!newest || item.completedOn > newest.completedOn)
    )
      newest = item;
  return newest;
}

/** Adds a completion, keeping the newest `trainingCompletionLimit` entries. */
export function withTrainingCompletion(
  completions: readonly TrainingCompletion[] | undefined,
  item: TrainingCompletion
) {
  return [...(completions ?? []), item]
    .sort((a, b) => a.completedOn.localeCompare(b.completedOn) || a.recordedAt.localeCompare(b.recordedAt))
    .slice(-trainingCompletionLimit);
}
