import assert from 'node:assert/strict';
import test from 'node:test';
import {
  accountStateSaarPassesStorageGate,
  placeSaarCandidate,
  preflightArchivedDisabledSaars
} from '../app/application/sync-saar-account.ts';
import {insideArchiveTree, organizationFromFolderPath} from '../app/document-renamer-utils.ts';
import {
  evidenceFilenamePassesStorageGate,
  identityFromFilename,
  validateNewUserSaarFilename
} from '../app/filename-utils.ts';
import type {SyncCandidate} from '../app/tracker-workflow-types.ts';
import {
  newestSaarAccountState,
  saarAccountMetadata,
  saarAccountMetadataChanged,
  saarAccountMetadataUpdate,
  shouldDisableUserFromSaarState
} from '../app/workflow-utils.ts';
import {readSource} from './support/read-source.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const first = <T>(items: readonly T[]) => {
  const [item] = items;
  assert.ok(item);
  return item;
};
const saarPath = 'Organizations/EXAMPLE/Doe_Jane_(EXAMPLE)_PRIV_DEV_SAAR_01DEC2026.pdf.zip';

test('a new SAAR for an existing user keeps its roles, email, affiliations and provenance on the first Sync', () => {
  // The required-document pass runs first and records a bare candidate for the same file.
  const candidates: SyncCandidate[] = [
    {
      id: 'u1:SAAR',
      userId: 'u1',
      kind: 'SAAR',
      filename: 'Doe_Jane_(EXAMPLE)_PRIV_DEV_SAAR_01DEC2026.pdf.zip',
      path: saarPath,
      status: 'Complete',
      organization: 'EXAMPLE'
    }
  ];
  const user: {roles: string[]; privilegedTypes: string[]} = {roles: ['General'], privilegedTypes: []},
    detected = saarAccountMetadata('Privileged', ['DEV']),
    account = saarAccountMetadataUpdate(user, detected.roles, detected.privilegedTypes);
  placeSaarCandidate(candidates, {
    ...first(candidates),
    roles: account.roles,
    privilegedTypes: account.privilegedTypes,
    email: 'jane.doe@example.test',
    affiliatedOrganizations: ['CIV'],
    extractionProvenance: {}
  });
  assert.equal(candidates.length, 1);
  const [candidate] = candidates;
  assert.deepEqual(candidate?.roles, ['General', 'Privileged']);
  assert.deepEqual(candidate?.privilegedTypes, ['DEV']);
  assert.equal(candidate?.email, 'jane.doe@example.test');
  assert.deepEqual(candidate?.affiliatedOrganizations, ['CIV']);
  assert.ok(candidate?.extractionProvenance);
  // Apply adds the SAAR's role and type from that candidate.
  const applied = saarAccountMetadataUpdate(user, candidate?.roles ?? [], candidate?.privilegedTypes ?? []);
  assert.equal(applied.changed, true);
  assert.deepEqual(applied.roles, ['General', 'Privileged']);
  assert.deepEqual(applied.privilegedTypes, ['DEV']);
  // The Sync uses this placement rather than skipping a candidate id that is already taken.
  assert.match(page, /placeSaarCandidate\(candidates,\{id:candidateId,/);
  assert.doesNotMatch(page, /if\(!candidates\.some\(candidate=>candidate\.id===candidateId\)\)/);
});

test('a SAAR candidate for a different file does not replace the required-document candidate', () => {
  const candidates: SyncCandidate[] = [
    {
      id: 'u1:SAAR',
      userId: 'u1',
      kind: 'SAAR',
      filename: 'newer.pdf.zip',
      path: 'Organizations/EXAMPLE/newer.pdf.zip',
      status: 'Complete'
    }
  ];
  placeSaarCandidate(candidates, {
    ...first(candidates),
    path: 'Organizations/EXAMPLE/older.pdf.zip',
    roles: ['General']
  });
  assert.equal(candidates[0]?.path, 'Organizations/EXAMPLE/newer.pdf.zip');
  assert.equal(candidates[0]?.roles, undefined);
  placeSaarCandidate(candidates, {...first(candidates), id: 'u2:SAAR', userId: 'u2'});
  assert.equal(candidates.length, 2);
});

test('Sync never proposes removing an Access Role or privileged type', () => {
  assert.equal(
    saarAccountMetadataChanged({roles: ['General', 'Privileged'], privilegedTypes: ['DEV']}, 'General', []),
    false
  );
  assert.equal(
    saarAccountMetadataChanged({roles: ['Privileged'], privilegedTypes: ['DEV', 'ADM']}, 'Privileged', ['DEV']),
    false
  );
  assert.equal(
    saarAccountMetadataChanged({roles: ['General', 'Privileged'], privilegedTypes: ['DEV', 'ADM']}, 'Privileged', [
      '_adm'
    ]),
    false
  );
  assert.deepEqual(saarAccountMetadataUpdate({roles: ['General'], privilegedTypes: []}, ['Privileged'], ['DEV']), {
    roles: ['General', 'Privileged'],
    privilegedTypes: ['DEV'],
    changed: true
  });
  assert.deepEqual(saarAccountMetadataUpdate({roles: ['Privileged'], privilegedTypes: ['DEV']}, ['General'], []), {
    roles: ['General', 'Privileged'],
    privilegedTypes: ['DEV'],
    changed: true
  });
  assert.deepEqual(
    saarAccountMetadataUpdate({roles: ['Privileged'], privilegedTypes: ['DEV']}, ['Privileged'], ['ADM']),
    {
      roles: ['Privileged'],
      privilegedTypes: ['DEV', 'ADM'],
      changed: true
    }
  );
  // Apply keeps the record's privileged usernames, because no role or type is removed.
  assert.doesNotMatch(page, /privilegedUsernames:roles\.includes\('Privileged'\)\?user\.privilegedUsernames:\[\]/);
});

test('a DISABLED SAAR the Archive preflight moved from the organization folder still reaches the account-state check', () => {
  // The page also skips SAAR Archive and REWORK paths; evidence-storage.ts cannot load under the test runner.
  const skip = (path: string) => insideArchiveTree(path) || /SAAR Archive\//i.test(path),
    disabledName = 'Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_10DEC2026.pdf.zip',
    entries = preflightArchivedDisabledSaars(
      [
        {
          source: `Organizations/EXAMPLE/${disabledName}`,
          archived: `Organizations/EXAMPLE/EXAMPLE SAAR Archive/${disabledName}`,
          bucket: 'Permanent SAAR',
          evidenceDate: '2026-12-10'
        },
        {
          source:
            'Organizations/EXAMPLE/EXAMPLE Archive/2026-01-01/Doe_John_(EXAMPLE)_GEN_SAAR_DISABLED_01JAN2026.pdf.zip',
          archived: 'Organizations/EXAMPLE/EXAMPLE SAAR Archive/Doe_John_(EXAMPLE)_GEN_SAAR_DISABLED_01JAN2026.pdf.zip',
          bucket: 'Permanent SAAR',
          evidenceDate: '2026-01-01'
        },
        {
          source: 'Organizations/EXAMPLE/EXAMPLE Archive/2026-01-01/Doe_Jim_(EXAMPLE)_GEN_SAAR_01JAN2026.pdf.zip',
          archived: 'Organizations/EXAMPLE/EXAMPLE SAAR Archive/Doe_Jim_(EXAMPLE)_GEN_SAAR_01JAN2026.pdf.zip',
          bucket: 'Permanent SAAR',
          evidenceDate: '2026-01-01'
        },
        {
          source: 'Organizations/EXAMPLE/Doe_Jane_(EXAMPLE)_Cyber_Awareness_01JAN2020.pdf',
          archived: 'Organizations/EXAMPLE/EXAMPLE Archive/Superseded/Doe_Jane_(EXAMPLE)_Cyber_Awareness_01JAN2020.pdf',
          bucket: 'Superseded',
          evidenceDate: '2020-01-01'
        }
      ],
      skip
    );
  assert.deepEqual(entries, [
    {
      path: `Organizations/EXAMPLE/EXAMPLE SAAR Archive/${disabledName}`,
      folderPath: `Organizations/EXAMPLE/${disabledName}`,
      filename: disabledName
    }
  ]);
  const entry = first(entries),
    organization = organizationFromFolderPath(entry.folderPath, 'Root', identityFromFilename(entry.filename));
  assert.equal(organization, 'EXAMPLE');
  // The plain storage gate refuses every DISABLED name; the account-state gate checks it without the marker.
  assert.equal(evidenceFilenamePassesStorageGate(entry.filename, organization), false);
  assert.equal(accountStateSaarPassesStorageGate(entry.filename, organization), true);
  assert.equal(
    accountStateSaarPassesStorageGate('Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_10DEC2026.pdf.zip', 'OTHER'),
    false
  );
  assert.equal(
    accountStateSaarPassesStorageGate('Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_extra_10DEC2026.pdf.zip', organization),
    false
  );
  assert.equal(validateNewUserSaarFilename(entry.filename, {organization, allowDisabled: true}).valid, true);
  const state = newestSaarAccountState(['Doe_Jane_(EXAMPLE)_GEN_SAAR_01JAN2026.pdf.zip', entry.filename]);
  assert.equal(shouldDisableUserFromSaarState(false, state), true);
  // Both the launcher and browser-folder Sync feed the preflight's moved list into the account-state grouping.
  assert.match(page, /\.\.\.preflightArchivedDisabledSaars\(retention\.moved,skipAccountStatePath\)/);
  assert.match(page, /if\(!accountStateSaarPassesStorageGate\(evidence\.filename,folderOrganization\)\)continue;/);
});
