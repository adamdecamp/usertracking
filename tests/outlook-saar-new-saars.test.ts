import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';

import {outlookHeldFixStatus, outlookIntakeLead, outlookIntakeRows} from '../app/application/outlook-intake.ts';
import {
  decodeOutlookHeldList,
  decodeOutlookIntakeResult,
  type OutlookIntakeFile,
  type OutlookIntakeResult
} from '../app/infrastructure/outlook-intake-contract.ts';

// Check Outlook routes a returned SAAR of an open request to the local "<ORG> New SAARs" folder (O-1). The launcher
// marks those copies newSaars; the results say where they wait instead of sending the operator to Daily Sync.
// All names and addresses are synthetic.

const base = {sender: 'robin.hale@example.mil', receivedUtc: '2026-12-01T15:00:00.000Z'};
const forSync: OutlookIntakeFile = {...base, filename: 'Shaw_Vivian_(GOV)_GEN_SAAR_01DEC2026.pdf', organization: 'GOV'},
  routed: OutlookIntakeFile = {
    ...base,
    filename: 'Hale_Robin_(GOV)_SAAR_copy_02.pdf',
    organization: 'GOV',
    newSaars: true
  },
  stored: OutlookIntakeFile = {
    ...base,
    filename: 'Hale_Robin_(GOV)_SAAR_copy_01.pdf',
    organization: 'GOV',
    reason:
      'Already a copy on the SAAR request for Robin Hale (GOV). This exact PDF is already stored on that request, so it was not copied.',
    recorded: true
  };
const result: OutlookIntakeResult = {
  cancelled: false,
  folder: 'RAPTOR Intake',
  scanned: 4,
  previouslyProcessed: 0,
  withoutPdf: 0,
  alreadyRecorded: 1,
  duplicates: 0,
  saved: [forSync, routed],
  skipped: [stored]
};

test('a copied file can carry the New SAARs flag; a skipped one cannot', () => {
  assert.deepEqual(decodeOutlookIntakeResult(result), result);
  assert.throws(() => decodeOutlookIntakeResult({...result, skipped: [{...stored, newSaars: true}]}), /New SAARs flag/);
  assert.throws(
    () => decodeOutlookIntakeResult({...result, saved: [{...routed, newSaars: 'yes' as unknown as true}]}),
    /New SAARs flag/
  );
  const assigned = {...routed};
  assert.deepEqual(decodeOutlookHeldList({held: [], organizations: ['GOV'], assigned}).assigned, assigned);
});

test('the results list routed SAARs in their own row and send the operator to SAAR Requests', () => {
  const rows = outlookIntakeRows(result);
  assert.deepEqual(
    rows.map(row => [row.key, row.files.map(file => file.filename)]),
    [
      ['copied', ['Shaw_Vivian_(GOV)_GEN_SAAR_01DEC2026.pdf']],
      ['new-saars', ['Hale_Robin_(GOV)_SAAR_copy_02.pdf']],
      ['recorded', ['Hale_Robin_(GOV)_SAAR_copy_01.pdf']],
      ['duplicate', []],
      ['held', []],
      ['skipped', []]
    ]
  );
  assert.match(rows[1]?.meaning ?? '', /New SAARs folder for SAAR Requests; Sync does not pick them up/);
  assert.equal(
    outlookIntakeRows({...result, saved: [forSync]}).some(row => row.key === 'new-saars'),
    false,
    'the New SAARs row shows only when something went there'
  );
  assert.equal(
    outlookIntakeLead(result, 7),
    'Copied 1 PDF from RAPTOR Intake. Start Daily Sync to review it; no user record changes until you approve. Also copied 1 returned SAAR to New SAARs folders. Open SAAR Requests to process it. Read 4 messages from the last week.'
  );
  assert.equal(
    outlookIntakeLead({...result, saved: [routed, {...routed, filename: 'x.pdf'}]}, 7),
    'Copied 2 returned SAARs from RAPTOR Intake to New SAARs folders. Open SAAR Requests to process them. Read 4 messages from the last week.'
  );
  assert.equal(
    outlookHeldFixStatus('0123456789abcdef0123456789abcdef', {
      held: [],
      organizations: ['GOV'],
      assigned: routed
    }),
    'Copied Hale_Robin_(GOV)_SAAR_copy_02.pdf to GOV New SAARs. Open SAAR Requests to process it.'
  );
});

test('the launcher test build reads the same shared copy-name vectors as the TypeScript matcher', () => {
  const script = readFileSync(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');
  assert.match(script, /\/resource:\$\(Join-Path \$projectRoot 'tests\\fixtures\\saar\\copy-name-vectors\.json'\)/);
  assert.match(script, /tests\\OutlookIntakeSaarRequestsTests\.cs/);
  assert.match(script, /portable-launcher\\OutlookIntakeSaarRequests\.cs/);
  const build = readFileSync(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
  assert.match(build, /"OutlookIntakeSaarRequests\.cs"/);
  const vectors = JSON.parse(
    readFileSync(new URL('./fixtures/saar/copy-name-vectors.json', import.meta.url), 'utf8')
  ) as {names: unknown[]; matches: {recognized: unknown[]; notRecognized: unknown[]}};
  assert.ok(vectors.names.length && vectors.matches.recognized.length && vectors.matches.notRecognized.length);
});

test('Outlook intake writes routed SAARs only to the local New SAARs folder', () => {
  const source = readFileSync(new URL('../portable-launcher/OutlookIntakeSaarRequests.cs', import.meta.url), 'utf8');
  assert.match(source, /return newSaars \? LocalNewSaarsDirectory\(systemId, organization\) : intake;/);
  assert.doesNotMatch(source, /Root\(systemId\)/, 'nothing here resolves the system folder');
});
