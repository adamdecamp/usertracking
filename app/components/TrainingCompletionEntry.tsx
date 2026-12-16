'use client';
import {useState} from 'react';
import {calendarDateLabel} from '../compliance-time-zone';
import {earliestTrainingCompletion, type TrainingCompletion} from '../domain/training-completions';

/**
 * DTA Training is recorded by completion date, not by file. The operator enters the date the user completed it;
 * the newest date decides the status. A date on an older DTA Training file can be offered as a starting point,
 * but nothing counts until the operator records it.
 */
export function TrainingCompletionEntry({
  kind,
  completions,
  today,
  suggestedDate,
  suggestedFrom,
  disabled,
  locked = false,
  onRecord
}: {
  kind: string;
  completions: readonly TrainingCompletion[];
  today: string;
  suggestedDate?: string | undefined;
  suggestedFrom?: string | undefined;
  disabled: boolean;
  /** A privilege or account-status change is in progress; recording a date would save it unfinished. */
  locked?: boolean | undefined;
  onRecord: (completedOn: string) => Promise<boolean>;
}) {
  const [completedOn, setCompletedOn] = useState(''),
    recorded = completions
      .filter(item => item.kind === kind)
      .slice(-3)
      .reverse(),
    valid = completedOn >= earliestTrainingCompletion && completedOn <= today;
  return (
    <div className="training-completion">
      {!disabled && locked && (
        <small>Finish or cancel the privilege or account change before recording a {kind} date.</small>
      )}
      {!disabled && !locked && (
        <>
          <label>
            Completion Date
            <input
              type="date"
              value={completedOn}
              min={earliestTrainingCompletion}
              max={today}
              onChange={event => setCompletedOn(event.target.value)}
            />
          </label>
          <button
            type="button"
            disabled={!valid}
            onClick={() =>
              void onRecord(completedOn).then(recorded => {
                if (recorded) setCompletedOn('');
              })
            }
          >
            Record {kind} Date
          </button>
          {suggestedDate && suggestedFrom && !recorded.length && (
            <button type="button" onClick={() => setCompletedOn(suggestedDate)}>
              Use {calendarDateLabel(suggestedDate)} from {suggestedFrom}
            </button>
          )}
        </>
      )}
      <small>
        {recorded.length
          ? recorded
              .map(item => `Completed ${calendarDateLabel(item.completedOn)} · recorded by ${item.recordedBy}`)
              .join(' | ')
          : `No ${kind} date recorded. ${kind} is tracked by completion date; files do not count toward it.`}
      </small>
    </div>
  );
}
