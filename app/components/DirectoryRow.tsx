import {memo} from 'react';
import type {UserRecord} from '../domain/tracker-models';
import {daysOverdueFor, daysUntilDueFor, gapExceptionFor, statusFor} from '../user-status-utils';
import {requirementAppliesToUser, saarDisplayStatus} from '../user-requirements';
import {inProgressAccountTitle, isInProgressUser} from '../domain/user-account-status';
import {inProgressSaarText} from '../application/in-progress-users';
import {calendarDateLabel} from '../compliance-time-zone';
import {ComplianceBadge} from './ComplianceBadge';
import {Status} from './TrackerViewParts';

export type DirectoryColumn = readonly [label: string, kind: string];

/**
 * One User Directory row. It is memoized so a page update (processing progress, a modal, a busy flag) does not
 * recompute every shown user's statuses: a row re-renders only when its user record, the shown columns, the
 * privileged-type column or the minute it is evaluated at changes. The minute is passed as a number so the
 * comparison is by value; statuses only change by calendar day, so a minute is never stale for long. For an In
 * Progress user, `saarWaitingOn` is who the open SAAR request waits on, passed as text so the memo still compares by
 * value.
 */
export const DirectoryRow = memo(function DirectoryRow({
  user: u,
  columns,
  showPrivilegedTypes,
  asOfMinute,
  saarWaitingOn,
  onOpen
}: {
  user: UserRecord;
  columns: readonly DirectoryColumn[];
  showPrivilegedTypes: boolean;
  asOfMinute: number;
  saarWaitingOn?: string | undefined;
  onOpen: (user: UserRecord) => void;
}) {
  const asOf = new Date(asOfMinute * 60_000),
    inProgress = isInProgressUser(u);
  return (
    <tr>
      {/* The user's cell heads the row, so a screen reader names the user with each status in it. */}
      <th scope="row">
        <button className="user-link" onClick={() => onOpen(u)}>
          {u.last}, {u.first} {u.middle}
        </button>
        <small>
          {u.email || <span className="status missing">Official Email Missing · Manual Entry Required</span>}
        </small>
        {/* Only a disabled account is marked; an account state is not a compliance problem, so it is grey. */}
        {u.disabled && <span className="status not-applicable account-disabled">Disabled</span>}
        {inProgress && (
          <span className="status in-progress account-in-progress" title={inProgressAccountTitle}>
            In Progress
          </span>
        )}
      </th>
      <td>
        <ComplianceBadge user={u} asOf={asOf} />
      </td>
      <td>{u.organization}</td>
      <td>
        <div className="tags">
          {u.roles.map(r => (
            <span key={r}>{r}</span>
          ))}
        </div>
      </td>
      {showPrivilegedTypes && (
        <td>
          {u.privilegedTypes.length ? (
            <div className="tags">
              {u.privilegedTypes.map(type => (
                <span key={type}>{type}</span>
              ))}
            </div>
          ) : (
            <span>—</span>
          )}
        </td>
      )}
      {columns.map(([, kind]) => {
        if (!requirementAppliesToUser(u, kind))
          return (
            <td key={kind}>
              <span className="status not-applicable">N/A</span>
            </td>
          );
        const status = statusFor(u, kind, asOf),
          exception = u.disabled ? undefined : gapExceptionFor(u, kind, asOf);
        // An In Progress user's SAAR is the open request: never "Missing", and "Present (awaiting Close Out)" once filed.
        if (inProgress && kind === 'SAAR')
          return (
            <td key={kind}>
              {status === 'Current' ? (
                <span className="status present">{saarDisplayStatus(u, kind, status)}</span>
              ) : (
                <span className="status in-progress" title={inProgressAccountTitle}>
                  {inProgressSaarText(saarWaitingOn)}
                </span>
              )}
            </td>
          );
        return (
          <td key={kind}>
            <Status
              kind={kind}
              value={status}
              days={status === 'Overdue' ? daysOverdueFor(u, kind, asOf) : undefined}
              dueDays={status === 'Current' ? daysUntilDueFor(u, kind, asOf) : undefined}
            />
            {exception && (
              <small className="exception-note">Exception through {calendarDateLabel(exception.expiresOn)}</small>
            )}
          </td>
        );
      })}
    </tr>
  );
});
