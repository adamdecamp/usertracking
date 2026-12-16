import type {UserRecord} from '../domain/tracker-models';
import {userNextSteps} from '../application/user-next-steps';

/** The start of the User Record's Follow-Up section: what this user still needs and what to do about it. */
export function UserNextStepsPanel({user, organizationNotice}: {user: UserRecord; organizationNotice: boolean}) {
  const next = userNextSteps(user, new Date(), {organizationNotice});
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
