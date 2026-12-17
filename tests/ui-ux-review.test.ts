import assert from 'node:assert/strict';
import {readdirSync} from 'node:fs';
import {test} from 'node:test';
import {
  recoveryAction,
  recoveryDetail,
  recoveryNeedsRetry,
  recoveryRunState,
  recoveryStage,
  recoveryTime
} from '../app/application/recovery-wording.ts';
import {submitLabel} from '../app/application/user-record-actions.ts';
import {columnsPastEdge} from '../app/application/sideways-columns.ts';
import {readSource} from './support/read-source.ts';

// The December 2026 UI/UX review: fifteen fixes to the dashboard, User Directory, User Record, Add User, Recovery
// Center, Contact Users and dark mode.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  css = read('../app/globals.css'),
  page = read('../app/page.tsx'),
  header = read('../app/components/OperatorDashboardHeader.tsx'),
  directory = read('../app/components/DirectoryHeader.tsx'),
  storage = read('../app/components/StorageHealthCard.tsx'),
  panels = read('../app/components/OperationalPanels.tsx'),
  modal = read('../app/components/UserModal.tsx'),
  chart = read('../app/components/ComplianceTrendChart.tsx');

test('dashboard numbers use lining figures, so 0 never looks like the letter o', () => {
  assert.match(css, /\.stats article strong\{font:700 var\(--text-xl\) var\(--font-ui\);/);
  assert.match(css, /\.stats \.stat-card strong\{font:700 var\(--text-xl\) var\(--font-ui\);/);
  assert.doesNotMatch(css, /\.stats[^{]*strong\{font:[^;]*Georgia/);
  assert.match(
    css,
    /\.stats \.stat-card\{display:flex;flex-direction:column;align-items:flex-start;justify-content:flex-start\}/
  );
});

test('the directory says when columns are past its right edge and can scroll to them', () => {
  assert.equal(columnsPastEdge(1000, [200, 600, 999, 1001]), 0, 'a column one pixel over the edge does not count');
  assert.equal(columnsPastEdge(1000, [200, 1002, 1300]), 2);
  assert.equal(columnsPastEdge(1000, []), 0);
  assert.match(
    page,
    /<div ref=\{directoryTopPager\}><DirectoryPagination[^>]*\/><\/div>\{\/\*[^*]*\*\/\}<SidewaysScrollHint target=\{directoryTable\}\/><div className="table-wrap" ref=\{directoryTable\}>/
  );
});

test('a short laptop window gets a slimmer header, and seven summary cards fit on one row from 1000 pixels', () => {
  assert.match(css, /@media \(min-width:901px\) and \(max-height:700px\)\{\.hero\{padding:12px 24px;gap:18px\}/);
  assert.match(css, /@media \(min-width:1000px\)\{\.stats\{grid-template-columns:repeat\(7,1fr\)/);
  assert.match(css, /grid-template-columns:minmax\(0,auto\) auto;justify-content:start;align-items:baseline\}/);
});

test('Add User and Modify Privileges choose roles with checkboxes, not a Ctrl+click list', () => {
  for (const file of readdirSync(new URL('../app/components/', import.meta.url)).filter(name => name.endsWith('.tsx')))
    assert.doesNotMatch(read(`../app/components/${file}`), /<select multiple/, file);
  assert.match(read('../app/components/AddUser.tsx'), /<RoleChecks value=\{u\.roles\} onChange=\{setRoles\}\/>/);
  assert.match(modal, /<RoleChecks legend="Roles" value=\{draft\.roles\} onChange=\{setDraftRoles\}\/>/);
});

test('the Recovery Center uses plain words and only highlights Retry when something did not finish', () => {
  assert.equal(recoveryRunState('completed'), 'Finished');
  assert.equal(recoveryRunState('failed'), 'Did Not Finish');
  assert.equal(recoveryRunState(undefined), 'None');
  assert.equal(recoveryStage('committed'), 'Saved');
  assert.equal(recoveryAction('state-commit'), 'Saving records');
  assert.equal(recoveryAction('new-launcher-step'), 'New launcher step', 'an unknown step still reads as words');
  assert.equal(recoveryTime('not a time'), 'not a time');
  assert.notEqual(recoveryTime('2026-12-14T20:22:15.3817589Z'), '2026-12-14T20:22:15.3817589Z');
  assert.equal(recoveryDetail('completed', 'durable receipt'), 'Finished normally. Nothing needs to be recovered.');
  assert.equal(recoveryDetail('failed', 'The share was offline.'), 'The share was offline.');
  assert.equal(recoveryNeedsRetry('completed', 0), false);
  assert.equal(recoveryNeedsRetry('completed', 2), true);
  assert.equal(recoveryNeedsRetry('failed', 0), true);
  assert.doesNotMatch(panels, /Updated UTC|catalog heads|Pending Retries/);
});

test('Recovery Center and Switch to Read-Only Access sit in existing rows, not on rows of their own', () => {
  assert.doesNotMatch(page, /className="mode-switch"/);
  assert.doesNotMatch(panels, /className="mode-switch"/);
  assert.match(storage, /<button disabled=\{recoveryDisabled\} onClick=\{onRecovery\}>Recovery Center<\/button>/);
  assert.match(header, /className="access-mode-switch"/);
});

test('the User Record button says what it will do', () => {
  const label = (statusChange: boolean, modifyPrivileges: boolean, disabled: boolean, files = 0, emailUpdate = false) =>
    submitLabel({statusChange, modifyPrivileges, disabled, files, emailUpdate});
  assert.equal(label(false, false, false), 'Nothing to Save');
  assert.equal(label(true, false, false), 'Disable User');
  assert.equal(label(true, false, true), 'Re-enable User');
  assert.equal(label(false, true, false), 'Apply Privilege Change');
  assert.equal(label(true, true, false), 'Apply These Changes');
  // Choosing a file used to leave the button reading "Choose a Change Above" while it stored the file.
  assert.equal(label(false, false, false, 1), 'Store 1 File');
  assert.equal(label(false, false, false, 3), 'Store 3 Files');
  assert.equal(label(true, false, false, 2), 'Disable User', 'an account change names the change');
  assert.equal(label(false, false, false, 0, true), 'Save Official Email');
  assert.match(
    modal,
    /submitLabel\(\{statusChange,modifyPrivileges:modify,disabled:user\.disabled,files:Object\.keys\(uploads\)\.filter\(kind=>!\(saar&&kind==='SAAR'\)\)\.length\+\(saar\?1:0\),emailUpdate:emailUpdateReady\}\)/
  );
});

test('the storage message wraps to two lines, and the search hint fits its box', () => {
  assert.match(css, /\.health-summary small\{[^}]*-webkit-line-clamp:2;overflow:hidden\}/);
  assert.match(storage, /<small title=\{message\}>\{message\}<\/small>/);
  assert.match(directory, /placeholder="Search name, username, email, or organization…"/);
});

test('dark mode keeps the storage, chart and hint buttons dark, and the due and overdue card edges visible', () => {
  assert.match(css, /\}button\{border:1px solid var\(--control-border\);background:var\(--control-bg\);/);
  assert.match(css, /\.dark\{[^}]*--control-bg:var\(--tone-850\);/);
  assert.match(css, /\.dark \.stats \.due-soon\{border-top-color:var\(--due-line\)\}/);
  assert.match(css, /\.dark \.stats \.overdue-card\{border-top-color:var\(--bad-line\)\}/);
});

test('checkbox labels line up with their text', () => {
  assert.match(css, /label\.checkbox\{display:flex;flex-direction:row;align-items:center;gap:8px/);
});

test('the User Record puts what to do first and reference material last', () => {
  assert.ok(modal.indexOf('<ExtractionProvenancePanel') > modal.indexOf('className="requirements-table"'));
  // Exceptions are recorded from the item's own row; the form opens under that row.
  assert.match(modal, /aria-expanded=\{exceptionOpen===k\}/);
  assert.match(modal, /\{canExcept&&exceptionOpen===k&&<tr className="requirement-detail">/);
  assert.match(read('../app/components/ExtractionProvenancePanel.tsx'), /Where the Details Came From/);
  assert.match(css, /\.user-next-steps ul\{[^}]*font-size:var\(--text-sm\)\}/);
});

test('filters read the same way, sit together, and fill whole rows', () => {
  for (const label of [
    'Active and In Progress',
    'In Progress Users',
    'All SAAR Statuses',
    'All Email Statuses',
    'Official Email Missing'
  ])
    assert.match(directory, new RegExp(`>${label}</option>`));
  assert.match(directory, /className="reset-filters"/);
  assert.match(css, /\.directory-head \.more-filters\{grid-template-columns:repeat\(auto-fit,minmax\(150px,1fr\)\)\}/);
});

test('the system name appears once on the dashboard', () => {
  assert.match(directory, /<h2>\{props\.title\?'User Directory':'No Information System Set Up'\}<\/h2>/);
  assert.match(page, /\{system\?'Excludes Disabled and In Progress Users':'No System Selected'\}/);
});

test('the trend chart stays short until two weeks give it a line', () => {
  assert.match(chart, /\{plotted\.length>1&&<svg/);
  assert.match(chart, /!collapsed&&plotted\.length>1&&<div className="compliance-trend-range"/);
  assert.match(chart, /The chart draws a line once two weeks of status have been recorded\./);
});
