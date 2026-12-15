import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';

// UI audit batch 1: one main button per area, plain words on Choose Your Access, the SAAR first in Add User,
// cards that say what clicking does, readable access badge, larger small links, and reduced motion.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  css = read('../app/globals.css'),
  header = read('../app/components/OperatorDashboardHeader.tsx'),
  directory = read('../app/components/DirectoryHeader.tsx'),
  addUser = read('../app/components/AddUser.tsx'),
  page = read('../app/page.tsx');

test('the header has one gold button: Map System Folder until a folder is mapped, then Sync', () => {
  assert.match(header, /className=\{mapped\?'secondary':'primary'\}/);
  assert.match(header, /className=\{mapped\?'primary':'secondary'\}/);
  assert.equal((header.match(/className="primary/g) ?? []).length, 0, 'no other button is always gold');
});

test('Commit Session fills in while changes are waiting for the shared folder', () => {
  assert.match(
    header,
    /commitReady=Boolean\(props\.sessionChanges\.databaseChangePending\|\|props\.sessionChanges\.pendingEvidenceCount\)/
  );
  assert.match(header, /className=\{commitReady\?'secondary commit-ready':'secondary'\}/);
  assert.match(
    css,
    /\.hero \.commit-ready\{background:var\(--brand-500\);border-color:var\(--brand-500\);color:#fff\}/
  );
  assert.match(
    css,
    /\.hero\{--focus:var\(--brand-200\);--action:#fff;--action-hover:var\(--brand-100\);--on-action:var\(--brand-800\)\}/
  );
});

test('Dark Mode and Log Off are quiet links below the daily buttons', () => {
  assert.match(header, /<div className="hero-utility">/);
  assert.match(header, /className="hero-link theme"/);
  assert.match(header, /className="hero-link"[\s\S]{0,200}Log Off/);
  assert.doesNotMatch(header, /className="secondary theme"/);
});

test('Contact Users and Add User are plain buttons', () => {
  assert.match(header, /className="contact-users-button"/);
  assert.match(directory, /className="add-user-button"/);
  assert.doesNotMatch(directory, /className="primary"/);
});

test('Choose Your Access says what each choice lets you do, without storage jargon', () => {
  const panels = read('../app/components/SessionPanels.tsx');
  assert.match(panels, /Choose how you will work this session\. You can switch later\./);
  assert.match(panels, /View a status file someone sent you\. Nothing can be changed\./);
  assert.doesNotMatch(panels, /checksum|audit chain|Damage checked|integrity verification/);
});

test('Add User asks for the SAAR first, then the details it fills in, then the other documents', () => {
  const saar = addUser.indexOf('1. Add the Signed SAAR'),
    details = addUser.indexOf('2. Check the Details'),
    lastName = addUser.indexOf('Last Name'),
    others = addUser.indexOf('3. Add the Other Required Documents');
  assert.ok(saar > 0 && saar < details && details < lastName && lastName < others);
  assert.match(addUser, /\.filter\(kind=>kind==='SAAR'\)/);
  assert.match(addUser, /fileKinds\.some\(kind=>kind!=='SAAR'\)&&/);
});

test('each clickable card says what clicking does', () => {
  assert.equal(
    (page.match(/<em className="stat-action">Show in Directory <span aria-hidden="true">→<\/span><\/em>/g) ?? [])
      .length,
    2
  );
  assert.equal(
    (page.match(/<em className="stat-action">Contact These Users <span aria-hidden="true">→<\/span><\/em>/g) ?? [])
      .length,
    3
  );
  assert.match(page, /Every Required Item Current/);
});

test('the access badge is readable and small links are at least 24 pixels tall', () => {
  assert.match(css, /\.access-mode-badge\{font-size:var\(--text-xs\);/);
  assert.match(css, /\.access-mode-badge\.full\{color:var\(--brand-800\)\}/);
  assert.match(css, /\.compliance-trend-table>summary,\.user-link\{min-height:24px\}/);
  assert.match(css, /\.daily-actions \.hero-utility \.hero-link\{min-height:24px;/);
  assert.match(css, /\.guide-link\{display:inline-block;min-height:24px;/);
});

test('reduce motion stops the summary cards moving', () => {
  assert.match(
    css,
    /@media \(prefers-reduced-motion:reduce\)\{\.stats \.stat-card,\.stats \.stat-card:hover\{transition:none;transform:none\}\}/
  );
});
