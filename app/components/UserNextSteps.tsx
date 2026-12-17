import type {UserRecord} from '../domain/tracker-models';
import {userNextSteps} from '../application/user-next-steps';

/** The start of the User Record's Follow-Up section: what this user still needs and what to do about it. */
export function UserNextStepsPanel({
  user,
  organizationNotice,
  saarWaitingOn
}: {
  user: UserRecord;
  organizationNotice: boolean;
  /** For an In Progress user: who the open SAAR request waits on ("waiting on ISSO"). */
  saarWaitingOn?: string | undefined;
}) {
  const next = userNextSteps(user, new Date(), {organizationNotice, saarWaitingOn});
  return (
    <section className="user-next-steps" aria-label="What to Do Next">
      <strong>What to Do Next</strong>
      <p className="hint">{next.summary}</p>
      {next.steps.length > 0 && (
        <ul>
          {next.steps.map(step => (
            <li key={step}>{step}</li>
          ))}
        </ul>
      )}
    </section>
  );
}
