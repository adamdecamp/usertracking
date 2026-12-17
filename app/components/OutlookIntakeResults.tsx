'use client';

import type {OutlookIntakeResult} from '../infrastructure/outlook-intake-contract';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {outlookIntakeLead, outlookIntakeRows, sentOnBehalf} from '../application/outlook-intake';
import type {UserRecord} from '../domain/tracker-models';

/** Check Outlook's result: one line on what happened, then a count for each outcome with its files. */
export function OutlookIntakeResults({
  result,
  days,
  users,
  systemId,
  noticePolicies = []
}: {
  result: OutlookIntakeResult;
  days: number;
  users: readonly UserRecord[];
  systemId: string;
  noticePolicies?: readonly OrganizationNoticePolicy[];
}) {
  return (
    <div className="outlook-results">
      <p className="hint" role="status">
        {outlookIntakeLead(result, days)}
      </p>
      <table aria-label="Check Outlook Results">
        <thead>
          <tr>
            <th>Result</th>
            <th>Count</th>
            <th>What It Means</th>
          </tr>
        </thead>
        <tbody>
          {outlookIntakeRows(result).map(row => (
            <tr key={row.key} className={row.files.length ? undefined : 'empty-result'}>
              <th scope="row">{row.label}</th>
              <td>{row.files.length}</td>
              <td>
                {row.meaning}
                {row.files.length > 0 && row.key !== 'held' && (
                  <details open={row.key === 'copied' || row.key === 'new-saars'}>
                    <summary>Show {row.files.length === 1 ? 'File' : `${row.files.length} Files`}</summary>
                    <ul className="outlook-intake-list">
                      {row.files.map((file, index) => (
                        <li key={`${index}:${file.organization ?? ''}/${file.filename}`}>
                          <b>{file.filename}</b>{' '}
                          <small>
                            {file.sender ? `from ${file.sender}` : ''}
                            {file.reason ? `${file.sender ? ': ' : ''}${file.reason}` : ''}
                          </small>
                          {row.key === 'copied' && sentOnBehalf(file, users, systemId, noticePolicies) && (
                            <small className="restore-warning">
                              {' '}
                              Sent for someone else. Confirm the identity in Sync review.
                            </small>
                          )}
                        </li>
                      ))}
                    </ul>
                  </details>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
