'use client';

import {useState, type ReactNode} from 'react';
import {directoryPageSizes} from '../pagination-utils';
import {requirementStatusLabel} from '../user-requirements';
import {isLegacyImport, syncModeDescription, syncModeLabel, type SyncMode} from '../sync-mode-utils';

export function SyncScopeModal({
  organizations,
  hasPendingResults,
  onStart,
  outlook
}: {
  organizations: string[];
  hasPendingResults: boolean;
  onStart: (forceFull: boolean, organization: undefined | string, syncMode: SyncMode) => void;
  outlook?: ReactNode;
}) {
  const [scope, setScope] = useState<'system' | 'organization'>('system'),
    [organization, setOrganization] = useState(organizations[0] ?? ''),
    [forceFull, setForceFull] = useState(false),
    [syncMode, setSyncMode] = useState<SyncMode>('daily'),
    targeted = scope === 'organization';
  return (
    <>
      <p className="eyebrow">Operator-Initiated Scan</p>
      <h2>Choose Sync Mode and Scope</h2>
      <p className="hint">
        Sync never starts automatically. For normal operations, place new evidence directly in the applicable
        organization folder and leave evidence that needs correction there with REWORK_ at the start of its filename,
        then use Daily Sync. Choose Legacy Import only when onboarding an unmanaged evidence collection or repairing
        historical files. Routine Sync uses the local JSON database and workspace. Select Full Rescan to include network
        folders. Scan the mapped information system or one immediate folder beneath <b>Organizations</b>; deeper
        subfolders cannot be selected as a separate scope.
      </p>
      {hasPendingResults && (
        <p className="restore-warning">
          <b>Fresh Result Set:</b> Starting another Sync closes the previous review and starts a new result set. User
          and evidence updates already applied to the local database remain available for Session Commit. Unresolved
          files that still require action can be found again by the new scan.
        </p>
      )}
      <div className="form-grid">
        <label>
          <span>Sync Mode</span>
          <select
            aria-label="Sync Mode"
            value={syncMode}
            onChange={event => setSyncMode(event.target.value as SyncMode)}
          >
            <option value="daily">Daily Sync — Fast and Strict</option>
            <option value="legacy">Legacy Import — Historical Recovery</option>
          </select>
        </label>
        <label>
          <span>Sync Scope</span>
          <select
            aria-label="Sync Scope"
            value={scope}
            onChange={event => setScope(event.target.value as 'system' | 'organization')}
          >
            <option value="system">Entire Information System</option>
            <option value="organization" disabled={!organizations.length}>
              One Organization
            </option>
          </select>
        </label>
        {targeted && (
          <label>
            <span>Organization</span>
            <select
              aria-label="Target Organization"
              value={organization}
              onChange={event => setOrganization(event.target.value)}
            >
              {organizations.map(value => (
                <option key={value}>{value}</option>
              ))}
            </select>
          </label>
        )}
      </div>
      <p className={isLegacyImport(syncMode) ? 'restore-warning' : 'hint'}>
        <b>{syncModeLabel(syncMode)}:</b> {syncModeDescription(syncMode)}
      </p>
      <label className="checkbox">
        <input type="checkbox" checked={forceFull} onChange={event => setForceFull(event.target.checked)} />
        Full Rescan — Inspect Active Document Folders and Ignore Cached Validation
      </label>
      {!organizations.length && (
        <p className="hint">
          No organization folders are available yet. Use Manage Organizations to create one, or scan the entire
          information system.
        </p>
      )}
      {outlook}
      <button
        className="primary full"
        disabled={targeted && !organization}
        onClick={() => onStart(forceFull, targeted ? organization : undefined, syncMode)}
      >
        {hasPendingResults ? `Start Another ${syncModeLabel(syncMode)}` : `Start ${syncModeLabel(syncMode)}`}
      </button>
    </>
  );
}

export function Status({value, kind, days, dueDays}: {value: string; kind?: string; days?: number; dueDays?: number}) {
  const due = value === 'Current' && dueDays !== undefined,
    displayValue = kind ? requirementStatusLabel(kind, value) : value,
    label =
      value === 'Overdue' && days
        ? `Overdue ${days} Day${days === 1 ? '' : 's'}`
        : due
          ? dueDays === 0
            ? 'Due Today'
            : `Due in ${dueDays} Day${dueDays === 1 ? '' : 's'}`
          : displayValue;
  return <span className={`status ${due ? 'due' : displayValue.toLowerCase()}`}>{label}</span>;
}

export function DirectoryPagination({
  page,
  pageCount,
  start,
  end,
  total,
  pageSize,
  onPage,
  onPageSize
}: {
  page: number;
  pageCount: number;
  start: number;
  end: number;
  total: number;
  pageSize: number;
  onPage: (page: number) => void;
  onPageSize: (pageSize: number) => void;
}) {
  if (total === 0) return null;
  return (
    <div className="cleanup-pagination directory-pagination">
      <span>
        Users {start + 1}–{end} of {total} · Page {page + 1} of {pageCount}
      </span>
      <div>
        <label>
          Users Per Page
          <select
            aria-label="Users Per Page"
            value={pageSize}
            onChange={event => onPageSize(Number(event.target.value))}
          >
            {directoryPageSizes.map(size => (
              <option key={size} value={size}>
                {size}
              </option>
            ))}
          </select>
        </label>
        <button type="button" disabled={page === 0} onClick={() => onPage(page - 1)}>
          Previous
        </button>
        <button type="button" disabled={page >= pageCount - 1} onClick={() => onPage(page + 1)}>
          Next
        </button>
      </div>
    </div>
  );
}
