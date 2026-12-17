'use client';

import {daysAtSaarStage, saarFollowUpDays, type SaarQueueLine, type SaarRequest} from '../domain/saar-requests';
import {saarPersonName} from './SaarRequestPanel';

export type SaarStatusTableProps = {
  /** The requests in view: open ones, plus closed and cancelled ones while those are shown. */
  requests: readonly SaarRequest[];
  /** Every request the system has, so an empty list can say whether any request exists. */
  total: number;
  /** Open requests grouped by who they wait on. */
  queue: readonly SaarQueueLine[];
  waitingOn: (request: SaarRequest) => string;
  followUpShown: (request: SaarRequest) => boolean;
  today: Date;
};

/**
 * SAAR Requests for Read-Only Access: status only. One line says who the open requests wait on; the table gives each
 * person, their Organization, the status and the days at that stage. There is nothing to select and no button, and the
 * contact, access and request details stay with Full Access.
 */
export function SaarStatusTable({requests, total, queue, waitingOn, followUpShown, today}: SaarStatusTableProps) {
  return (
    <>
      {queue.length > 0 && (
        <p className="saar-queue">
          Open requests:{' '}
          {queue
            .map(
              line =>
                `${line.waitingOn}: ${line.count}${line.followUps > 0 ? ` (${line.followUps} due a follow-up)` : ''}`
            )
            .join(' · ')}
        </p>
      )}
      {!requests.length ? (
        <div className="empty">{total ? 'No open SAAR requests.' : 'No SAAR requests yet.'}</div>
      ) : (
        <table className="saar-request-table saar-status-table">
          <thead>
            <tr>
              <th scope="col">Person</th>
              <th scope="col">Organization</th>
              <th scope="col">Status</th>
              <th scope="col">Days at Stage</th>
            </tr>
          </thead>
          <tbody>
            {requests.map(request => (
              <tr key={request.id}>
                <th scope="row">{saarPersonName(request)}</th>
                <td>{request.person.organization}</td>
                <td>{waitingOn(request)}</td>
                <td>
                  {request.status === 'open' ? daysAtSaarStage(request, today) : '—'}
                  {followUpShown(request) && (
                    <>
                      <br />
                      <small
                        className="saar-follow-up"
                        title={`No reply for ${saarFollowUpDays} days or more since the last email for this stage`}
                      >
                        Follow Up
                      </small>
                    </>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </>
  );
}
