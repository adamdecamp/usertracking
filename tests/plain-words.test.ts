import assert from 'node:assert/strict';
import {readFileSync, readdirSync} from 'node:fs';
import {test} from 'node:test';
import {elementAt} from './support/defined.ts';

// UI audit batch 6a: operator-visible text uses the agreed names, so these developer words cannot creep back.
// Audit entries (ALL-CAPS prefixes such as 'READ-ONLY SESSION START:') are records, not screen text, and are skipped.

const appDir = new URL('../app/', import.meta.url),
  screens = [
    ...readdirSync(new URL('components/', appDir))
      .filter(name => name.endsWith('.tsx'))
      .map(name => `components/${name}`),
    'page.tsx',
    'user-guide/page.tsx'
  ];
const banned: [RegExp, string][] = [
  [/shared master/i, 'records in the system folder'],
  [/editor lease|session lease|lease acquisition/i, 'Full Access'],
  [/protected (local )?(read )?cache|cached status|local cache/i, 'local copy'],
  [/JSON database|live database|shared database|authoritative database/i, 'records'],
  [/storage organi[sz]ation|Storage Orgs/i, 'Organization'],
  [/Verified Sync/, 'Sync'],
  [/Routine Sync/, 'Sync / Full Rescan'],
  [/Matched User Profile/, 'Matched User Record'],
  [/Earlier Database Copy/i, 'Earlier Records (before the latest Commit), or Restore Backup (daily backups)'],
  [/Shared Publication|to Shared Drive|Publishing Database/i, 'Commit Session / system folder'],
  [/Read-Only mode/, 'Read-Only Access'],
  [/Session Commit/, 'Commit Session (the button) or the next Commit'],
  [
    /Restore Previous Backup|Previous backup:/,
    'Earlier Records (the previous Commit), or Restore Backup (daily backups)'
  ],
  // UI batch 7d: the remaining developer words.
  [/recognition alias/i, 'Approved Filename Patterns'],
  [/ingested SAAR/i, 'Check Filed SAARs / filed SAARs'],
  [/Supporting Evidence|Paperwork/, 'supporting documents'],
  [/portable app/i, 'R.A.P.T.O.R. opened from its Windows launcher'],
  [/cached validation|audit chain|integrity checksum/i, 'Full Rescan / records, backup and audit log']
];

/** String literals and JSX text in a source file, with the line each starts on. */
function screenText(source: string) {
  return (
    [...source.matchAll(/'(?:[^'\\\n]|\\.)*'|"(?:[^"\\\n]|\\.)*"|`(?:[^`\\]|\\.)*`|>[^<>{}]+</g)]
      .map(match => ({text: match[0], line: source.slice(0, match.index).split('\n').length}))
      // Audit entries start with an ALL-CAPS action ('READ-ONLY SESSION START: …'), sometimes chosen by a condition.
      .filter(({text}) => !/^['"`][A-Z][A-Z0-9 /-]+:/.test(text) && !/'[A-Z][A-Z0-9-]+(?: [A-Z0-9-]+)+'/.test(text))
  );
}

test('screens and the user guide use the agreed names, not developer words', () => {
  const found: string[] = [];
  for (const file of screens) {
    const source = readFileSync(new URL(file, appDir), 'utf8');
    for (const {text, line} of screenText(source))
      for (const [pattern, instead] of banned)
        if (pattern.test(text)) found.push(`app/${file}:${line} "${text.slice(0, 80)}" (use: ${instead})`);
  }
  assert.deepEqual(found, []);
});

test('the guard really sees screen text', () => {
  const sample = screenText(
    `notify('The shared master is busy.'); <p>Storage Orgs</p>; x('READ-ONLY SESSION START: editor lease')`
  );
  assert.equal(sample.length, 2, 'the audit entry is skipped');
  assert.ok(banned.some(([pattern]) => pattern.test(elementAt(sample, 0).text)));
  assert.ok(banned.some(([pattern]) => pattern.test(elementAt(sample, 1).text)));
  assert.equal(screenText(`x('READ-ONLY SESSION START: editor lease')`).length, 0, 'audit entries are skipped');
});
