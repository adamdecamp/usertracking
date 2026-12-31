import assert from 'node:assert/strict';
import test from 'node:test';
import {
  accountStateSaarPassesStorageGate,
  preflightArchivedDisabledSaars,
  preflightArchivedProposalFilenames,
  preflightArchivedSaarArtifacts,
  syncProvenanceEvidence
} from '../app/application/sync-saar-account.ts';
import {addSaarCandidate} from '../app/application/sync-changed-evidence.ts';
import {resolveSyncProvenanceEvidence, verifySyncProvenance} from '../app/provenance-utils.ts';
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
  addSaarCandidate(candidates, {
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
  assert.match(page, /addSaarCandidate\(candidates,\{id:candidateId,/);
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
  addSaarCandidate(candidates, {
    ...first(candidates),
    path: 'Organizations/EXAMPLE/older.pdf.zip',
    roles: ['General']
  });
  assert.equal(candidates[0]?.path, 'Organizations/EXAMPLE/newer.pdf.zip');
  assert.equal(candidates[0]?.roles, undefined);
  addSaarCandidate(candidates, {...first(candidates), id: 'u2:SAAR', userId: 'u2'});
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
  assert.equal(shouldDisableUserFromSaarState({disabled: false}, state), true);
  // Both the launcher and browser-folder Sync feed the preflight's moved list into the account-state grouping.
  assert.match(page, /preflightDisabledSaars=preflightArchivedDisabledSaars\(retention\.moved,skipAccountStatePath\);/);
  assert.match(page, /\.\.\.scanResult\.evidence\.map\([^;]*\),\.\.\.preflightDisabledSaars\]\)\{/);
  assert.match(page, /if\(!accountStateSaarPassesStorageGate\(evidence\.filename,folderOrganization\)\)continue;/);
});

test('Apply verifies a disabled historical user against the exact SAAR the Archive preflight moved to the SAAR Archive', async () => {
  // Same test as the page's insidePermanentSaarArchive; evidence-storage.ts cannot load under the test runner.
  const insideSaarArchive = (path: string) => path.split('/').some(part => /^(?:.* )?saar archive$/i.test(part.trim())),
    disabledName = 'Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_10DEC2026.pdf.zip',
    archivedPath = `Organizations/EXAMPLE/EXAMPLE SAAR Archive/${disabledName}`,
    otherSaar = {
      path: 'Organizations/EXAMPLE/Doe_Jane_(EXAMPLE)_GEN_SAAR_01JAN2026.pdf.zip',
      filename: 'Doe_Jane_(EXAMPLE)_GEN_SAAR_01JAN2026.pdf.zip',
      folderOrganization: 'EXAMPLE'
    },
    olderArchived = {
      path: 'Organizations/EXAMPLE/EXAMPLE SAAR Archive/Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_01JAN2025.pdf.zip',
      filename: 'Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_01JAN2025.pdf.zip',
      folderOrganization: 'EXAMPLE'
    },
    historical = {
      record: {
        id: 'h1',
        last: 'Doe',
        first: 'Jane',
        organization: 'EXAMPLE',
        artifacts: [{kind: 'SAAR', filename: disabledName, path: archivedPath}]
      }
    },
    active = {
      record: {
        id: 'n1',
        last: 'Roe',
        first: 'Sam',
        organization: 'EXAMPLE',
        artifacts: [{kind: 'SAAR', filename: 'Roe_Sam_(EXAMPLE)_GEN_SAAR_01DEC2026.pdf.zip', path: 'x.pdf.zip'}]
      }
    },
    preflight = [{path: archivedPath, filename: disabledName}],
    targets = preflightArchivedSaarArtifacts(preflight, [historical, active]);
  assert.deepEqual(
    targets.map(item => item.artifact.path),
    [archivedPath]
  );
  // The scan and the location refresh never list the SAAR Archive copy; Apply adds it at its exact path.
  const scanned = [otherSaar, olderArchived],
    archived = targets.map(item => ({
      path: item.artifact.path,
      filename: item.artifact.filename,
      folderOrganization: 'EXAMPLE'
    })),
    evidence = syncProvenanceEvidence(scanned, archived, insideSaarArchive),
    target = {user: historical.record, artifact: first(historical.record.artifacts)};
  assert.deepEqual(
    evidence.map(item => item.path),
    [otherSaar.path, archivedPath]
  );
  const resolved = resolveSyncProvenanceEvidence(target, evidence);
  assert.ok('evidence' in resolved);
  assert.equal(resolved.evidence.path, archivedPath);
  // Without the archived path, the same-kind fallback would check the historical user against another SAAR.
  const withoutArchived = resolveSyncProvenanceEvidence(
    target,
    scanned.filter(item => !insideSaarArchive(item.path))
  );
  assert.ok('evidence' in withoutArchived);
  assert.equal(withoutArchived.evidence.path, otherSaar.path);
  const hashed: string[] = [],
    result = await verifySyncProvenance([target], evidence, async item => {
      hashed.push(item.path);
      return 'a'.repeat(64);
    });
  assert.equal(result.failures.length, 0);
  assert.deepEqual(hashed, [archivedPath]);
  // A SAAR Archive file this Sync did not move stays out, and nothing is added without a preflight entry.
  assert.deepEqual(
    syncProvenanceEvidence(scanned, [], insideSaarArchive).map(item => item.path),
    [otherSaar.path]
  );
  assert.deepEqual(preflightArchivedSaarArtifacts(undefined, [historical]), []);
  // Sync keeps the preflight list in the review, and Apply builds its provenance evidence from it.
  assert.match(
    page,
    /preflightDisabledSaars:preflightDisabledSaars\.map\(\(\{path,filename\}\)=>\(\{path,filename\}\)\)/
  );
  assert.match(page, /preflightArchivedSaarArtifacts\(pendingSync\.preflightDisabledSaars,newDiscoveries\)/);
  assert.match(page, /syncProvenanceEvidence\(items,archivedHistoricalSaars,insidePermanentSaarArchive\)/);
});

test('the Sync review names the proposals whose DISABLED SAAR this Sync already archived', () => {
  const disabledName = 'Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_10DEC2026.pdf.zip',
    historicalName = 'Roe_Sam_(EXAMPLE)_GEN_SAAR_DISABLED_09DEC2026.pdf.zip',
    archive = 'Organizations/EXAMPLE/EXAMPLE SAAR Archive';
  assert.deepEqual(
    preflightArchivedProposalFilenames({
      preflightDisabledSaars: [
        {path: `${archive}/${disabledName}`, filename: disabledName},
        {path: `${archive}/${historicalName}`, filename: historicalName}
      ],
      disabledStatusUpdates: [
        {filename: disabledName},
        {filename: 'Poe_Ann_(EXAMPLE)_GEN_SAAR_DISABLED_01DEC2026.pdf.zip'}
      ],
      newUsers: [
        {record: {artifacts: [{kind: 'SAAR', filename: historicalName, path: `${archive}/${historicalName}`}]}},
        {record: {artifacts: [{kind: 'SAAR', filename: 'Roe_Kim_(EXAMPLE)_GEN_SAAR_01DEC2026.pdf.zip', path: 'y.zip'}]}}
      ]
    }),
    [disabledName, historicalName]
  );
  assert.deepEqual(
    preflightArchivedProposalFilenames({disabledStatusUpdates: [{filename: disabledName}], newUsers: []}),
    []
  );
  const review = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8');
  assert.match(review, /Later Syncs do not read the SAAR Archive and will not offer these again\./);
  // After a Full Rescan the move of a file no record names waits for Commit, and is not offered again either.
  assert.match(review, /Later Syncs may not offer these again, even before the files move\./);
  assert.match(review, /those on the system folder can wait for the next Commit\./);
});
