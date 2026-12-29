import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {readPageSource} from './page-source.ts';

const page = readPageSource();
const syncScopeComponent = readSource(new URL('../app/components/TrackerViewParts.tsx', import.meta.url), 'utf8');
const syncUi = `${page}\n${syncScopeComponent}`;
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');

test('does not start Sync while restoring or mapping the system', () => {
  const between = (start: string, end: string) => {
    const from = page.indexOf(start);
    assert.ok(from >= 0, `marker not found: ${start}`);
    const to = page.indexOf(end, from);
    assert.ok(to > from + 200, `the code after ${start} was not found, so the check would be vacuous`);
    return page.slice(from, to);
  };
  const restore = between('||mappingRestoreStarted.current)return;', '// Persist only the actively leased system');
  assert.match(restore, /mappingRestoreStarted\.current=true/, 'the slice covers the startup mapping restore');
  const mapping = between('async function mapFolder', 'async function scan');

  assert.doesNotMatch(restore, /syncMapped\s*\(/);
  assert.doesNotMatch(mapping, /syncMapped\s*\(/);

  assert.match(syncUi, /Sync never starts automatically/);
});

test('offers only entire-system or immediate-organization Sync scope', () => {
  assert.match(syncUi, /<option value="daily">Daily Sync — Fast and Strict<\/option>/);
  assert.match(syncUi, /<option value="legacy">Legacy Import — Historical Recovery<\/option>/);
  assert.match(syncUi, /<option value="system">Entire Information System<\/option>/);
  assert.match(syncUi, /<option value="organization"[^>]*>One Organization<\/option>/);
  assert.match(
    syncUi,
    /You can scan the whole information system or one folder directly under <b>Organizations<\/b>, not a deeper subfolder/
  );
  assert.match(
    syncUi,
    /put new documents directly in their organization folder, leave any file that needs correction there with REWORK_ at the start of its name/
  );
  assert.match(syncUi, /Full Rescan — Check Every Active File Again, Including Network Folders/);
  assert.match(page, /dailyIncomingOnly=!legacyImport&&!forceFull/);
  assert.match(page, /Checking new files at the top of each organization folder, including REWORK files/);
  assert.doesNotMatch(page, /onClick=\{\(\)=>void sync\(true\)\}/);
});

test('starts another scoped Sync with a fresh review result set', () => {
  const openScope = page.slice(page.indexOf('async function openSyncScope'), page.indexOf('function stopSync'));
  const startSync = page.slice(
    page.indexOf('async function syncMapped'),
    page.indexOf('async function sync(forceFull')
  );
  assert.doesNotMatch(openScope, /if\(pendingSync\).*sync-review/);
  assert.match(openScope, /setModal\(null\);setSyncScopeOpen\(true\)/);
  assert.match(syncUi, /Fresh Result Set/);
  assert.doesNotMatch(syncUi, /Previous Results Remain Available/);
  assert.match(
    syncUi,
    /hasPendingResults\?`Start Another \$\{syncModeLabel\(syncMode\)\}`:`Start \$\{syncModeLabel\(syncMode\)\}`/
  );
  assert.match(startSync, /prior=pendingSyncBySystem\.current\.get\(systemId\)/);
  assert.match(startSync, /await commitSyncRuns\(h,prior\.syncRunIds\)/);
  assert.match(startSync, /pendingSyncBySystem\.current\.delete\(systemId\)/);
  assert.match(startSync, /setPendingSync\(null\)/);
  assert.ok(startSync.indexOf('setPendingSync(null)') < startSync.indexOf('await persistSyncJob'));
  assert.match(page, /tracker:start-another-sync/);
  assert.match(page, />Start Another Sync<\/button>/);
  assert.doesNotMatch(page, /setSyncText\('Review Matches'\)/);
});

test('passes the validated organization scope to every launcher discovery stage', () => {
  assert.match(
    launcher,
    /ScanWithJournal\([^\r\n]+OptionalQueryValue\(target, "organization"\)[^\r\n]+OptionalQueryValue\(target, "legacy"\)/
  );
  assert.match(
    launcher,
    /ListEvidenceLocations\(systemId, OptionalQueryValue\(target, "organization"\), String\.Equals\(OptionalQueryValue\(target, "full"\)/
  );
  assert.match(launcher, /ProcessReworkRetention\([^\r\n]+OptionalQueryValue\(target, "organization"\)/);
  assert.match(launcher, /ProcessReworkRetention\([^\r\n]+OptionalQueryValue\(target, "legacy"\)/);
  assert.match(page, /processReworkRetention\(h,controller\.signal,forceFull,organization,legacyImport\)/);
});

test('Daily Sync retains renaming while supporting discovery applies to both modes', () => {
  const syncFlow = page.slice(page.indexOf('async function syncMapped'), page.indexOf('async function sync(forceFull'));
  assert.match(syncFlow, /legacyImport=isLegacyImport\(syncMode\)/);
  assert.match(syncFlow, /normalizableByPath=new Map[\s\S]*?for\(const item of scanResult\.evidence\)/);
  assert.match(
    syncFlow,
    /syncRenamerCandidates=scanResult\.evidence\.filter\(item=>shouldReadPdfForFilenameNormalization\(syncMode,item\.unchanged\)/
  );
  assert.match(syncFlow, /saarPreparations=legacyImport\?/);
  assert.match(syncFlow, /newUsers\.push\(\.\.\.documentOnlyUsers\(activeEvidence,/);
  assert.doesNotMatch(syncFlow, /if\(legacyImport\)\{for\(const item of activeEvidence\)/);
  assert.match(syncFlow, /requiresSaarFormClassification\(item\.filename\)&&\(legacyImport\|\|!item\.unchanged/);
});

test('launch discovers new local organization folders without starting Sync', () => {
  const startup = page.slice(
    page.indexOf('// This effect intentionally runs once after hydration'),
    page.indexOf('// Persist only the actively leased system')
  );
  assert.match(startup, /setSyncOrganizations\(await organizationFolderNames\(root\)\)/);
  // Read-Only reads the list first, as before. Full Access reads it after the Previous Application Logon notice
  // (tests/startup-check-times.test.ts); every way a start can go reads it.
  assert.ok(
    startup.indexOf('setSyncOrganizations(await organizationFolderNames(root))') <
      startup.indexOf("if(accessMode==='read-only')")
  );
  assert.match(startup, /if\(accessMode==='read-only'\)\{await loadOrganizations\(\);try\{/);
  assert.equal(startup.split('await loadOrganizations();').length - 1, 3);
  assert.doesNotMatch(startup, /syncMapped\s*\(/);
});
