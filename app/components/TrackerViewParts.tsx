'use client';

import {useEffect, useRef, useState, type ReactNode} from 'react';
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
      <p className="eyebrow">Sync</p>
      <h2>Choose Sync Mode and Scope</h2>
      <p className="hint">
        Sync never starts automatically. For normal work, put new documents directly in their organization folder, leave
        any file that needs correction there with REWORK_ at the start of its name, then use Daily Sync. Use Legacy
        Import only to bring in an unmanaged collection of documents or repair historical files. Without Full Rescan,
        Sync uses the local copy; select Full Rescan to include network folders. You can scan the whole information
        system or one folder directly under <b>Organizations</b>, not a deeper subfolder.
      </p>
      {hasPendingResults && (
        <p className="restore-warning">
          <b>Fresh Result Set:</b> Starting another Sync closes the previous review and starts a new result set. User
          and document updates already applied to the local copy remain available for the next Commit. The new scan can
          find unresolved files again.
        </p>
      )}
      {/* Mode, scope and Full Rescan only choose how Sync runs; closing without starting loses nothing. */}
      <div className="form-grid" data-ignore-unsaved>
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
      <label className="checkbox" data-ignore-unsaved>
        <input type="checkbox" checked={forceFull} onChange={event => setForceFull(event.target.checked)} />
        Full Rescan — Check Every Active File Again, Including Network Folders
      </label>
      {!organizations.length && (
        <p className="hint">
          No organization folders are available yet. Use Manage Organizations to create one, or scan the entire
          information system.
        </p>
      )}
      <button
        className="primary full"
        disabled={targeted && !organization}
        onClick={() => onStart(forceFull, targeted ? organization : undefined, syncMode)}
      >
        {hasPendingResults ? `Start Another ${syncModeLabel(syncMode)}` : `Start ${syncModeLabel(syncMode)}`}
      </button>
      {outlook}
    </>
  );
}

export function Status({
  value,
  kind,
  days,
  dueDays
}: {
  value: string;
  kind?: string | undefined;
  days?: number | undefined;
  dueDays?: number | undefined;
}) {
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

export type PageStep = 'previous' | 'next';

export function DirectoryPagination({
  page,
  pageCount,
  start,
  end,
  total,
  pageSize,
  onPage,
  onPageSize,
  announce = false,
  emptyMessage = '',
  onPaged
}: {
  page: number;
  pageCount: number;
  start: number;
  end: number;
  total: number;
  pageSize: number;
  onPage: (page: number) => void;
  onPageSize: (pageSize: number) => void;
  /** Reads the range out when it changes. Only one pager on the screen does this, so it is not heard twice. */
  announce?: boolean | undefined;
  /** What the announcing pager reads out when nothing is listed; its live line stays on the page while it is empty. */
  emptyMessage?: string | undefined;
  /** Runs once the page Previous or Next chose is on screen, with the button pressed. */
  onPaged?: ((step: PageStep) => void) | undefined;
}) {
  const previous = useRef<HTMLButtonElement>(null),
    next = useRef<HTMLButtonElement>(null),
    paged = useRef<{step: PageStep; focus?: PageStep | undefined}>(undefined),
    onPagedRef = useRef(onPaged);
  useEffect(() => {
    onPagedRef.current = onPaged;
  });
  // The button for the first or last page is disabled once there, which drops focus to the page, so once the new
  // page is on screen focus moves to the other button in this pager.
  useEffect(() => {
    const done = paged.current;
    paged.current = undefined;
    if (!done) return;
    if (done.focus === 'previous') previous.current?.focus();
    else if (done.focus === 'next') next.current?.focus();
    onPagedRef.current?.(done.step);
  }, [page]);
  if (total === 0 && !announce) return null;
  const go = (target: number, step: PageStep) => {
    paged.current = {step, focus: target === 0 ? 'next' : target >= pageCount - 1 ? 'previous' : undefined};
    onPage(target);
  };
  // The announcing pager keeps its live line on the page with nothing listed, so the next range is read out too.
  return (
    <div className={total === 0 ? 'visually-hidden' : 'cleanup-pagination directory-pagination'}>
      <span aria-live={announce ? 'polite' : undefined} aria-atomic={announce ? true : undefined}>
        {total === 0 ? emptyMessage : `Users ${start + 1}–${end} of ${total} · Page ${page + 1} of ${pageCount}`}
      </span>
      {total > 0 && (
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
          <button
            ref={previous}
            type="button"
            data-page-step="previous"
            disabled={page === 0}
            onClick={() => go(page - 1, 'previous')}
          >
            Previous
          </button>
          <button
            ref={next}
            type="button"
            data-page-step="next"
            disabled={page >= pageCount - 1}
            onClick={() => go(page + 1, 'next')}
          >
            Next
          </button>
        </div>
      )}
    </div>
  );
}
