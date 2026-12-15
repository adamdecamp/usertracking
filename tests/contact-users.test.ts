import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

const source = (path: string) => readSource(new URL(`../${path}`, import.meta.url), 'utf8');
const automation = source('app/components/MessageAutomation.tsx'),
  header = source('app/components/OperatorDashboardHeader.tsx'),
  page = source('app/page.tsx');

test('Contact Users offers individual users, organizations, and all users as separate views', () => {
  assert.match(automation, /<h2>Contact Users<\/h2>/);
  for (const label of ['Contact Individual Users', 'Contact Organizations', 'Contact All Users'])
    assert.ok(automation.includes(`label:'${label}'`), `${label} is offered`);
  assert.match(automation, /aria-pressed=\{view===item\.value\}/);
  // The filters come before the view buttons and apply to individual users and organizations.
  const filters = automation.indexOf('Compliance Status'),
    views = automation.indexOf('aria-label="How to Contact"');
  assert.ok(filters > 0 && filters < views, 'the filters are above the view buttons');
  assert.match(automation, /disabled=\{view==='all'\}/);
  // Each view shows only its own sections.
  assert.match(automation, /\{view==='individual'&&<><h3>/);
  assert.match(
    automation,
    /\{view==='organizations'&&<><label className="checkbox">[\s\S]*?\{policies\.length\?<section className="organization-notices"/
  );
  assert.match(automation, /\{view==='all'&&<AllUsersEmail /);
});

test('Contact Organizations explains how to turn on group email and links to Share with Organizations', () => {
  assert.match(automation, /No organization has turned off Direct User Email/);
  assert.match(automation, /onClick=\{onShareWithOrganizations\}>Share with Organizations/);
  assert.match(page, /onShareWithOrganizations=\{system\?\(\)=>setModal\('share'\):undefined\}/);
});

test('a Contact Users button opens the window for Full Access, on the list a status card chose', () => {
  assert.match(header, /\{props\.canWrite&&<button type="button" className="contact-users-button"/);
  assert.match(header, /props\.onContactUsers\(\)/);
  assert.match(page, /onContactUsers=\{openContactUsers\}/);
  assert.match(
    page,
    /function openContactUsers\(\)\{setMessagePreset\(statusFilter==='Due Within 30 Days'\|\|statusFilter==='Overdue'\|\|statusFilter==='Missing'\?statusFilter:'Missing'\);setMessageView\('individual'\);setModal\('messages'\)\}/
  );
  assert.match(page, /onClick=\{\(\)=>showStatus\('Overdue'\)\}/);
  assert.match(page, /key=\{`\$\{messagePreset\}:\$\{messageView\}:\$\{effectiveSelected\}`\}/);
});
