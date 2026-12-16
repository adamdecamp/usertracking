import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import {readdirSync} from 'node:fs';
import test from 'node:test';

import {readPageSource} from './page-source.ts';

const page = readSource('app/page.tsx', 'utf8');
// The page plus the pop-up windows split out of it, where the confirmations now live.
const pageAndWindows = readPageSource();
const operatorHeader = readSource('app/components/OperatorDashboardHeader.tsx', 'utf8');
const chrome = `${page}\n${operatorHeader}`;
const styles = readSource('app/globals.css', 'utf8');
const guide = readSource('app/user-guide/page.tsx', 'utf8');
const modal = readSource('app/components/AccessibleModal.tsx', 'utf8');
const notifications = readSource('app/components/NotificationCenter.tsx', 'utf8');
const confirmations = readSource('app/components/ConfirmationCenter.tsx', 'utf8');
const history = readSource('app/components/useProcessingStatus.ts', 'utf8');
const directory = readSource('app/components/DirectoryHeader.tsx', 'utf8');

test('routine actions are separated from administration, reporting, and system tools', () => {
  assert.match(chrome, /daily-actions/);
  assert.match(chrome, /<summary[^>]*>User Administration<\/summary>/);
  assert.match(chrome, /<summary[^>]*>Reports &amp; Oversight<\/summary>/);
  assert.match(chrome, /<summary[^>]*>System Tools<\/summary>/);
  assert.match(styles, /\.action-menu/);
  assert.match(operatorHeader, /open=\{openMenu==='users'\}/);
  assert.match(operatorHeader, /open=\{openMenu==='reports'\}/);
  assert.match(operatorHeader, /open=\{openMenu==='tools'\}/);
  assert.match(operatorHeader, /setOpenMenu\(null\);action\(\)/);
  assert.match(operatorHeader, /event\.preventDefault\(\);setOpenMenu\(current=>\(?current===menu\?null:menu\)?\)/);
  assert.doesNotMatch(operatorHeader, /onToggle=/);
  assert.match(operatorHeader, /document\.addEventListener\('pointerdown',outside\)/);
  assert.match(operatorHeader, /document\.addEventListener\('focusin',outside\)/);
  assert.match(operatorHeader, /if\(event\.key!=='Escape'\)return;/);
  assert.match(operatorHeader, /href="\/user-guide"[^>]*target="_blank"[^>]*rel="noopener noreferrer"/);
});

test('local changes and the last five operations remain visible', () => {
  assert.match(
    readSource('app/components/StorageHealthCard.tsx', 'utf8'),
    /<SessionChangeIndicator summary=\{changes\}\/>/
  );
  assert.match(page, /<StorageHealthCard health=\{health\} changes=\{displayedSessionSummary\}/);
  assert.match(page, /<LiveProcessingStatus source=\{processingLive\} history=\{operationHistory\}/);
  assert.match(history, /\.slice\(0,5\)/);
  assert.match(page, /'workspace-status'/);
  assert.match(
    page,
    /sessionState!=='active'\|\|!accessModeCanWrite\(accessMode\)\)\{queueMicrotask\(\(\)=>setSessionChangeSummary\(\{state:'unavailable'\}\)\);return\}/,
    'Read-Only Access never asks the launcher for local commit status, which it would refuse'
  );
});

test('dialogs trap focus, close with Escape, and restore focus', () => {
  assert.match(modal, /focusableSelector/);
  assert.match(modal, /event\.key==='Escape'/);
  assert.match(modal, /event\.key!=='Tab'/);
  assert.match(modal, /returnFocus\.current\?\.focus/);
  assert.match(page, /<AccessibleModal label="Choose Sync Mode and Scope"/);
  // Every pop-up window goes through AccessibleModal. Checked in every component file, not only the page, so a
  // hand-built window in a split-out file cannot slip past.
  const componentFiles = readdirSync('app/components').filter(name => name.endsWith('.tsx'));
  assert.ok(componentFiles.length > 20, 'the component files were read');
  for (const name of ['../page.tsx', ...componentFiles]) {
    const source = readSource(`app/components/${name}`, 'utf8');
    assert.doesNotMatch(source, /className="backdrop" onMouseDown/, `${name} builds its own closable backdrop`);
    // The legacy-workspace recovery prompt is deliberately blocking: it has no close control and must be answered.
    if (name !== 'LegacyWorkspaceRecoveryPanel.tsx')
      assert.doesNotMatch(
        source,
        /className="modal[" ]/,
        `${name} builds its own window instead of using AccessibleModal`
      );
  }
  assert.match(
    readSource('app/components/OperationalPanels.tsx', 'utf8'),
    /recovery\.open&&<AccessibleModal label="Recovery Center" onClose=\{recovery\.close\}>/
  );
});

test('operator notices are nonblocking and blocking browser alerts are absent', () => {
  assert.match(page, /<NotificationCenter\/>/);
  assert.match(notifications, /aria-label="Notifications"/);
  assert.doesNotMatch(page, /(?:window\.)?alert\(/);
});

test('directory choices persist without retaining the search text', () => {
  assert.match(page, /directoryPreferencesKey/);
  assert.match(page, /visibleColumnKinds/);
  // Columns are one-click toggle chips, and every filter stays visible (no pop-overs to hunt through).
  assert.match(directory, /className="column-chips" role="group"/);
  assert.match(directory, /aria-pressed=\{props\.visibleColumnKinds\.includes\(kind\)\}/);
  assert.doesNotMatch(directory, /<details/);
  assert.match(directory, /disabled=\{!anyActive\} onClick=\{props\.onReset\}/);
  const persisted =
    page.match(/localStorage\.setItem\(directoryPreferencesKey,JSON\.stringify\(\{([^}]*)\}\)\)/)?.[1] ?? '';
  assert.doesNotMatch(persisted, /\bquery\b/, 'Free-text searches can contain PII and must remain session-only.');
  assert.match(styles, /\.directory \.table-wrap th:nth-child\(1\)/);
});

test('high-impact operations use reviewed confirmation summaries', () => {
  assert.doesNotMatch(
    pageAndWindows,
    /requestConfirmation\(\{title:`Delete \$\{system\.name\}\?`/,
    'R.A.P.T.O.R. has no system to delete'
  );
  assert.match(pageAndWindows, /requestConfirmation\(\{title:`Delete \$\{user\.last\}, \$\{user\.first\}\?`/);
  assert.match(
    pageAndWindows,
    /title:statusChange\?\(user\.disabled\?'Re-enable User':'Disable User'\):'Modify User Privileges'/
  );
  assert.match(confirmations, /confirmation-impact/);
});

test('read-only mode is unmistakable and documented', () => {
  assert.match(page, /read-only-mode/);
  assert.match(chrome, /className="read-only-banner"/);
  assert.match(styles, /\.read-only-mode/);
  assert.match(guide, /Dashboard Navigation and Status/);
  assert.match(guide, /Read-Only Access is identified by a persistent amber banner and frame/);
});
