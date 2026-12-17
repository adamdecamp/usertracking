import type {UserRecord} from '../domain/tracker-models';
import {inProgressAccountTitle} from '../domain/user-account-status';
import {
  complianceLabels,
  onlyUnderExceptionText,
  userComplianceLabel,
  userIsOnlyUnderException
} from '../application/user-compliance';

const badgeClass = (label: string) =>
  label === complianceLabels.compliant
    ? 'current'
    : label === complianceLabels.disabled
      ? 'not-applicable'
      : label === complianceLabels.inProgress
        ? 'in-progress'
        : 'missing';

/** The User Directory's Compliance cell, using the same rule as the dashboard tiles and the CSV export. */
export function ComplianceBadge({user, asOf}: {user: UserRecord; asOf: Date}) {
  const label = userComplianceLabel(user, asOf);
  return (
    <>
      <span
        className={`status ${badgeClass(label)}`}
        title={label === complianceLabels.inProgress ? inProgressAccountTitle : undefined}
      >
        {label}
      </span>
      {userIsOnlyUnderException(user, asOf) && <small className="exception-note">{onlyUnderExceptionText}</small>}
    </>
  );
}
