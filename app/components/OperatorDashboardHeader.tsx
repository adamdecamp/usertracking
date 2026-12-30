'use client';

import {useEffect, useRef, useState} from 'react';
import type {SystemRecord} from '../domain/tracker-models';
import type {AccessMode} from '../session-utils';
import type {SessionChangeSummary} from './SessionChangeIndicator';
import {SlowLauncherNotice} from './SlowLauncherNotice';
import {isOfflineSnapshotSystem} from '../application/offline-snapshot';

/** The only labels the Sync button shows: idle, while scanning, and while a stop is in progress. */
export type SyncButtonLabel = 'Sync' | 'Scanning…' | 'Stopping…';

type Props = {
  dark: boolean;
  onToggleTheme: () => void;
  accessMode: AccessMode;
  sessionState: 'unmapped' | 'starting' | 'active' | 'idle' | 'logged-off' | 'blocked';
  syncRunning: boolean;
  canWrite: boolean;
  portableHost: boolean;
  system?: SystemRecord | undefined;
  selectedSystemId: string;
  folderName?: string | undefined;
  version: string;
  syncText: SyncButtonLabel;
  pendingCleanupCount: number;
  /** Sync updates and new users still waiting in an unfinished Sync review. */
  pendingReviewCount: number;
  storageStatus: string;
  sessionChanges: SessionChangeSummary;
  onMap: () => void;
  onSync: () => void;
  onStopSync: () => void;
  onCleanup: () => void;
  onCommit: () => void;
  onLogOff: () => void;
  onManageSystems: () => void;
  onManageOrganizations: () => void;
  onContacts: () => void;
  onUnarchive: () => void;
  onOperatorDirectory: () => void;
  onReconciliation: () => void;
  onLastResults?: (() => void) | undefined;
  onAuditLog: () => void;
  onOpenWorkspace: () => void;
  onColorScheme: () => void;
  onSaarForm: () => void;
  onSaarRequests: () => void;
  onRestore: () => void;
  onComplianceSnapshot: () => void;
  /** Opens Contact Users: emails to individual users, organizations, or all users. */
  onContactUsers: () => void;
  onSwitchAccess?: (() => void) | undefined;
  switchAccessDisabled?: boolean | undefined;
  /** The warning shown while the launcher's background check reports Full Access lost (fullAccessLostWarning). */
  fullAccessWarning?: string | null | undefined;
};

/** Focuses the button of the toolbar menu that holds focus, so hiding the menu does not drop focus to the page. */
function focusOpenMenuSummary() {
  const active = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  active?.closest('details.action-menu')?.querySelector<HTMLElement>(':scope > summary')?.focus();
}

export function OperatorDashboardHeader(props: Props) {
  const mapped = Boolean(props.selectedSystemId && props.folderName),
    active = props.sessionState === 'active',
    snapshot = isOfflineSnapshotSystem(props.selectedSystemId),
    commitReady = Boolean(
      props.sessionChanges.databaseChangePending ||
      props.sessionChanges.pendingEvidenceCount ||
      props.sessionChanges.pendingFileCount ||
      // Also when only audit lines wait.
      props.sessionChanges.state === 'pending'
    );
  const [openMenu, setOpenMenu] = useState<'users' | 'reports' | 'tools' | null>(null),
    menuGroup = useRef<HTMLDivElement>(null);
  useEffect(() => {
    function outside(event: PointerEvent | FocusEvent) {
      if (!menuGroup.current?.contains(event.target as Node)) setOpenMenu(null);
    }
    function escape(event: KeyboardEvent) {
      if (event.key !== 'Escape') return;
      // Escape hides the focused menu item, so focus moves to that menu's button first instead of being lost.
      if (menuGroup.current?.contains(document.activeElement)) focusOpenMenuSummary();
      setOpenMenu(null);
    }
    document.addEventListener('pointerdown', outside);
    document.addEventListener('focusin', outside);
    document.addEventListener('keydown', escape);
    return () => {
      document.removeEventListener('pointerdown', outside);
      document.removeEventListener('focusin', outside);
      document.removeEventListener('keydown', escape);
    };
  }, []);
  const toggleMenu = (menu: 'users' | 'reports' | 'tools') => (event: React.MouseEvent<HTMLElement>) => {
      event.preventDefault();
      setOpenMenu(current => (current === menu ? null : menu));
    },
    runMenuAction = (action: () => void) => {
      // A dialog returns focus to whatever had it when it opened: give it the menu's button, which stays on screen.
      focusOpenMenuSummary();
      setOpenMenu(null);
      action();
    };
  return (
    <>
      <header className="hero">
        <div className="hero-brand">
          {/* eslint-disable-next-line @next/next/no-img-element -- The portable Vite build serves this small static launcher logo directly. */}
          <img
            className="brand-logo"
            src="/raptor-icon.png"
            alt="R.A.P.T.O.R. raptor claw and verified document logo"
          />
          <div>
            <h1>R.A.P.T.O.R.</h1>
            <p className="subtitle">Role-Based Access Personnel Tracking &amp; Oversight - RockNet</p>
            <p className="brand-tagline">NIST SP 800-53-Aligned Administrative Tracking</p>
            <a href="/user-guide" className="guide-link" target="_blank" rel="noopener noreferrer">
              Open the User Guide <span aria-hidden="true">→</span>
              <span className="visually-hidden"> (opens in a new window)</span>
            </a>
          </div>
        </div>
        <div className="hero-actions daily-actions">
          <div className="access-mode-row">
            <span className={`access-mode-badge ${props.accessMode}`}>
              {props.accessMode === 'read-only'
                ? 'Read-Only Access'
                : props.accessMode === 'full'
                  ? 'Full Access'
                  : 'Choose Access'}
            </span>
            {/* Read-Only Access offers Switch to Full Access in its banner below the header. */}
            {props.accessMode === 'full' && !snapshot && props.onSwitchAccess && (
              <button
                type="button"
                className="access-mode-switch"
                disabled={props.switchAccessDisabled}
                onClick={props.onSwitchAccess}
              >
                Switch to Read-Only Access
              </button>
            )}
          </div>
          {/* One main button: Map System Folder until a folder is mapped, then Sync. Commit Session stands out
              while there are changes the shared folder does not have yet. */}
          <div className="hero-main-actions">
            {!snapshot && (
              <button
                className={mapped ? 'secondary' : 'primary'}
                disabled={props.syncRunning || props.accessMode === 'unselected' || props.sessionState === 'starting'}
                onClick={props.onMap}
              >
                {props.accessMode === 'read-only' ? 'Map Existing System Folder' : 'Map System Folder'}
              </button>
            )}
            {props.canWrite && (
              <button
                className={mapped ? 'primary' : 'secondary'}
                disabled={props.syncRunning || !props.system}
                onClick={props.onSync}
              >
                {props.syncText}
              </button>
            )}
            {props.canWrite && props.syncRunning && (
              <button className="secondary" onClick={props.onStopSync}>
                Stop Sync
              </button>
            )}
            {props.canWrite && props.portableHost && (
              <button
                className={commitReady ? 'secondary commit-ready' : 'secondary'}
                disabled={props.syncRunning || !mapped || props.storageStatus === 'saving'}
                onClick={props.onCommit}
              >
                Commit Session
                {/* Said in words too, so the waiting changes do not rely on the button's colour alone. */}
                {commitReady && <span className="commit-waiting"> · Changes Waiting</span>}
              </button>
            )}
            {props.canWrite && (
              <button
                className="secondary"
                disabled={props.syncRunning || !(props.pendingCleanupCount || props.pendingReviewCount)}
                onClick={props.onCleanup}
              >
                {/* With no clean-up left, the same button reopens an unfinished Sync review. */}
                {props.pendingCleanupCount || !props.pendingReviewCount
                  ? `Clean Up${props.pendingCleanupCount ? ` (${props.pendingCleanupCount})` : ''}`
                  : `Resume Sync Review (${props.pendingReviewCount})`}
              </button>
            )}
          </div>
          {/* Settings and leaving sit apart from the daily work, as quiet links. */}
          <div className="hero-utility">
            <small>
              Version {props.version} · {props.folderName ? `Folder: ${props.folderName}` : 'Folder Not Mapped'}
            </small>
            <button type="button" className="hero-link theme" aria-pressed={props.dark} onClick={props.onToggleTheme}>
              Dark Mode
            </button>
            <button
              type="button"
              className="hero-link"
              disabled={props.syncRunning || !(active || props.sessionState === 'unmapped')}
              onClick={props.onLogOff}
            >
              Log Off
            </button>
          </div>
        </div>
      </header>
      {props.fullAccessWarning && (
        <section className="read-only-banner full-access-lost-banner" role="alert">
          <div>
            <strong>Full Access Lost</strong>
            <span>{props.fullAccessWarning}</span>
          </div>
        </section>
      )}
      {!snapshot && <SlowLauncherNotice />}
      {props.accessMode === 'read-only' && !snapshot && (
        <section className="read-only-banner" role="status">
          <div>
            <strong>Read-Only Access</strong>
            <span>
              You can review, search, and filter, and view the audit log and export its receipt. To export the
              directory, run reports, or change records, switch to Full Access. Only one person can have Full Access at
              a time.
            </span>
          </div>
          {props.onSwitchAccess && (
            <button
              type="button"
              className="secondary"
              disabled={props.switchAccessDisabled}
              onClick={props.onSwitchAccess}
            >
              Switch to Full Access
            </button>
          )}
        </section>
      )}
      <section className="toolbar">
        <div className="system-select">
          <label>Information System</label>
          <h2 className="system-name">{props.system?.name ?? 'No System Set Up'}</h2>
          <span>
            {props.system?.type ??
              (props.accessMode === 'full'
                ? 'Set Up the System or Map Its Folder to Begin'
                : 'Map the System Folder to Begin')}
          </span>
        </div>
        <div ref={menuGroup} className="toolbar-menus">
          {props.canWrite && (
            <button
              type="button"
              className="contact-users-button"
              disabled={props.syncRunning || !mapped}
              onClick={() => {
                setOpenMenu(null);
                props.onContactUsers();
              }}
            >
              Contact Users
            </button>
          )}
          <details className="action-menu" open={openMenu === 'users'}>
            <summary aria-expanded={openMenu === 'users'} onClick={toggleMenu('users')}>
              User Administration
            </summary>
            <div>
              {/* Full Access before any folder is mapped is exactly when a new workstation sets up its system. */}
              {props.accessMode === 'full' && (
                <button disabled={props.syncRunning} onClick={() => runMenuAction(props.onManageSystems)}>
                  {props.system ? 'Edit System' : 'Set Up System'}
                </button>
              )}
              {props.canWrite && (
                <button
                  disabled={props.syncRunning || !active || !mapped}
                  onClick={() => runMenuAction(props.onManageOrganizations)}
                >
                  Manage Organizations
                </button>
              )}
              <button disabled={props.syncRunning || !props.system} onClick={() => runMenuAction(props.onContacts)}>
                Organization Contacts
              </button>
              {props.portableHost && (
                <button disabled={props.syncRunning || !mapped} onClick={() => runMenuAction(props.onSaarRequests)}>
                  SAAR Requests
                </button>
              )}
              <button
                disabled={props.syncRunning || !mapped || !props.portableHost}
                onClick={() => runMenuAction(props.onOperatorDirectory)}
              >
                Operator Directory
              </button>
              {props.canWrite && (
                <button
                  disabled={props.syncRunning || !active || !mapped}
                  onClick={() => runMenuAction(props.onUnarchive)}
                >
                  Unarchive Evidence
                </button>
              )}
            </div>
          </details>
          <details className="action-menu" open={openMenu === 'reports'}>
            <summary aria-expanded={openMenu === 'reports'} onClick={toggleMenu('reports')}>
              Reports &amp; Oversight
            </summary>
            <div>
              {props.canWrite && (
                <button disabled={props.syncRunning || !mapped} onClick={() => runMenuAction(props.onReconciliation)}>
                  Reconciliation
                </button>
              )}
              {props.canWrite && props.portableHost && props.onLastResults && (
                <button disabled={props.syncRunning || !mapped} onClick={() => runMenuAction(props.onLastResults!)}>
                  Last Results
                </button>
              )}
              <button disabled={props.syncRunning || !mapped} onClick={() => runMenuAction(props.onAuditLog)}>
                View Audit Log
              </button>
              {props.canWrite && (
                <button
                  disabled={props.syncRunning || !props.system}
                  onClick={() => runMenuAction(props.onComplianceSnapshot)}
                >
                  Compliance Snapshot (PDF)
                </button>
              )}
            </div>
          </details>
          {/* Color Scheme is for everyone; the other System Tools items need write access. */}
          <details className="action-menu" open={openMenu === 'tools'}>
            <summary aria-expanded={openMenu === 'tools'} onClick={toggleMenu('tools')}>
              System Tools
            </summary>
            <div>
              {props.canWrite && props.portableHost && (
                <button disabled={props.syncRunning || !mapped} onClick={() => runMenuAction(props.onOpenWorkspace)}>
                  Open Local Copy Folder
                </button>
              )}
              {props.canWrite && (
                <button disabled={props.syncRunning || !props.system} onClick={() => runMenuAction(props.onRestore)}>
                  Restore Backup
                </button>
              )}
              {props.portableHost && (
                <button disabled={!mapped} onClick={() => runMenuAction(props.onSaarForm)}>
                  DD 2875 Form
                </button>
              )}
              <button onClick={() => runMenuAction(props.onColorScheme)}>Color Scheme</button>
            </div>
          </details>
        </div>
      </section>
    </>
  );
}
