import test from 'node:test';
import assert from 'node:assert/strict';
import {decodeJsonResponse, RuntimeDecodeError} from '../app/infrastructure/runtime-decoders.ts';
import {
  decodeCachedMappingResponse,
  decodeEvidenceFilenameResponse,
  decodeEvidenceStatusResponse,
  decodeLauncherControlResponse,
  decodeLegacyWorkspaceRecoveryResult,
  decodeLegacyWorkspaceRecoveryStatus,
  decodeLegacyWorkspaceReviewPackage,
  decodeLeaseAcquireResponse,
  decodeLeaseRenewResponse,
  decodeOperationReceipt,
  decodeOperatorDirectoryResponse,
  decodeOrganizationList,
  decodeOrganizationResponse,
  decodePathMutationResponse,
  decodePublishResponse,
  decodeSelectedFolderResponse,
  decodeStorageOperationReceipt,
  decodeStorageVerificationResponse,
  decodeStoredEvidenceResponse,
  decodeWorkspacePublicationProgress,
  decodeWorkspaceStatusResponse
} from '../app/infrastructure/portable-contracts.ts';
import {elementAt} from './support/defined.ts';

const hash = 'a'.repeat(64);

test('portable response contracts accept bounded valid payloads', () => {
  assert.deepEqual(decodeLeaseAcquireResponse({acquired: true}), {acquired: true, holder: undefined});
  assert.deepEqual(
    decodeLeaseAcquireResponse({
      acquired: false,
      holder: {
        actor: 'Jordan Synthetic (EXAMPLE\\op0001)',
        computer: 'WORKSTATION-1',
        startedAtUtc: '2026-11-10T10:00:00.000Z'
      }
    }).holder?.computer,
    'WORKSTATION-1'
  );
  assert.deepEqual(decodeLeaseRenewResponse({renewed: false}), {renewed: false});
  assert.equal(
    decodeWorkspaceStatusResponse({
      noChanges: true,
      stateHash: hash,
      databaseChangePending: false,
      pendingEvidenceCount: 0,
      interruptedRecovery: false,
      evidenceWorkPending: false,
      saved: '2026-10-16T00:00:00Z',
      backup: '2026-10-16T00:00:00Z'
    }).noChanges,
    true
  );
  assert.deepEqual(decodeEvidenceFilenameResponse({filename: 'A.pdf'}), {filename: 'A.pdf'});
  assert.deepEqual(decodeStoredEvidenceResponse({filename: 'A.zip', path: 'Org/A.zip', sha256: hash, stored: true}), {
    filename: 'A.zip',
    path: 'Org/A.zip',
    sha256: hash,
    pdfSha256: undefined,
    stored: true
  });
  assert.equal(
    decodeEvidenceStatusResponse({filename: 'A.zip', path: 'Org/A.zip', sha256: hash, stored: true}).stored,
    true
  );
  assert.deepEqual(decodeOrganizationList(['Alpha', 'Bravo']), ['Alpha', 'Bravo']);
  assert.deepEqual(decodeOrganizationResponse({organization: 'Alpha'}), {organization: 'Alpha'});
  assert.deepEqual(decodeOperationReceipt({operationId: 'op-1'}), {operationId: 'op-1'});
  assert.equal(
    elementAt(
      decodeOperatorDirectoryResponse({
        operators: [
          {
            fullName: 'Jordan Synthetic',
            windowsUser: 'EXAMPLE\\op0001',
            firstSeenUtc: '2026-11-10T10:00:00.000Z',
            lastSeenUtc: '2026-11-10T11:00:00.000Z',
            auditEntries: 3
          }
        ],
        generatedAtUtc: '2026-11-10T12:00:00.000Z',
        auditEntries: 3
      }).operators,
      0
    ).windowsUser,
    'EXAMPLE\\op0001'
  );
  assert.equal(
    decodeStorageOperationReceipt({
      completed: true,
      action: 'state-commit',
      completedAtUtc: '2026-10-22T12:00:00.000Z',
      responseAvailable: true,
      response: '{"saved":true}'
    }).completed,
    true
  );
  assert.deepEqual(
    decodeWorkspacePublicationProgress({
      active: true,
      phase: 'evidence-copy',
      processed: 7,
      total: 12,
      filename: 'Example.pdf.zip',
      updatedAtUtc: '2026-10-22T12:00:00.000Z'
    }),
    {
      active: true,
      phase: 'evidence-copy',
      processed: 7,
      total: 12,
      filename: 'Example.pdf.zip',
      updatedAtUtc: '2026-10-22T12:00:00.000Z'
    }
  );
  assert.deepEqual(
    decodeStorageOperationReceipt({
      completed: false,
      running: true,
      failed: false,
      action: 'workspace-publish',
      startedAtUtc: '2026-10-22T12:00:00.000Z',
      message: 'Publishing evidence.'
    }),
    {
      completed: false,
      running: true,
      failed: false,
      action: 'workspace-publish',
      startedAtUtc: '2026-10-22T12:00:00.000Z',
      message: 'Publishing evidence.'
    }
  );
  assert.deepEqual(
    decodeLauncherControlResponse({activeStorageRequests: 2, longOperationActive: true, activeOperation: 'sync'}),
    {activeStorageRequests: 2, longOperationActive: true, activeOperation: 'sync'}
  );
  assert.equal(decodePathMutationResponse('archived', 'Archive')({archived: 'Archive/A.zip'}).path, 'Archive/A.zip');
  assert.equal(
    decodePathMutationResponse('path', 'Evidence reassignment')({path: 'Organizations/GOV/A.pdf.zip', missing: true})
      .missing,
    true
  );
  assert.equal(
    decodeStorageVerificationResponse({
      saved: '2026-10-16T00:00:00Z',
      backup: '2026-10-16T00:00:00Z',
      filename: 'manifest.json',
      auditEntries: 1,
      auditHeadHash: hash,
      manifestSha256: hash,
      backupRecoveryWarning: 'Skipped one incomplete snapshot.',
      skippedBackupCount: 1,
      backupRebuilt: false
    }).skippedBackupCount,
    1
  );
  const publication = decodePublishResponse({
    saved: '2026-10-16T00:00:00Z',
    publishedFiles: 2,
    noChanges: false,
    evidenceFastPath: true,
    stateHash: hash
  });
  assert.equal(publication.publishedFiles, 2);
  assert.equal(publication.noChanges, false);
  assert.equal(publication.evidenceFastPath, true);
  assert.equal(publication.stateHash, hash);
  assert.deepEqual(decodeCachedMappingResponse({lastSystemId: 'one', mappings: []}), {
    lastSystemId: 'one',
    mappings: []
  });
  const mapping = decodeCachedMappingResponse({
    lastSystemId: 'one',
    mappings: [
      {
        storageId: 'storage-one',
        systemId: 'one',
        folderName: 'System One',
        manifest: {version: 2},
        source: 'local-cache',
        cachedAtUtc: '2026-10-16T00:00:00Z',
        stateHash: hash
      }
    ]
  });
  assert.ok(mapping.mappings);
  assert.equal(elementAt(mapping.mappings, 0).folderName, 'System One');
  assert.deepEqual(Object.keys(mapping.mappings?.[0] ?? {}).sort(), [
    'cachedAtUtc',
    'folderName',
    'manifest',
    'source',
    'stateHash',
    'storageId',
    'systemId'
  ]);
  assert.deepEqual(decodeSelectedFolderResponse({cancelled: true}), {
    cancelled: true,
    folderName: undefined,
    manifest: undefined
  });
  const reviewPackage = {
    created: true,
    filename: 'review.zip',
    path: 'C:\\Recovery\\review.zip',
    sha256: hash,
    createdAtUtc: '2026-10-22T12:00:00.000Z',
    sharedDataChanged: false,
    evidenceIncluded: false
  };
  assert.equal(
    decodeLegacyWorkspaceRecoveryStatus({
      required: true,
      dirty: true,
      legacy: true,
      baseSnapshotAvailable: false,
      systemName: 'System One',
      userCount: 2,
      savedAtUtc: '2026-10-20T12:00:00.000Z',
      baseSharedSha256: '',
      sharedManifestSha256: hash,
      sharedDataWillChange: false,
      automaticDeletion: false
    }).required,
    true
  );
  assert.equal(decodeLegacyWorkspaceReviewPackage(reviewPackage).created, true);
  assert.equal(
    decodeLegacyWorkspaceRecoveryResult({
      saved: '2026-10-22T12:00:00.000Z',
      backup: '2026-10-22T12:00:00.000Z',
      filename: 'backup.json.gz',
      auditEntries: 1,
      auditHeadHash: hash,
      manifestSha256: hash,
      recoveryCompleted: true,
      archivedWorkspacePath: 'C:\\Recovery\\workspace',
      reviewPackage
    }).recoveryCompleted,
    true
  );
});

test('portable response contracts reject type confusion, control characters, bad hashes, and oversized arrays', () => {
  assert.throws(() => decodeLeaseAcquireResponse({acquired: 'true'}), RuntimeDecodeError);
  assert.throws(
    () =>
      decodeLeaseAcquireResponse({
        acquired: true,
        holder: {actor: 'Operator', computer: 'PC', startedAtUtc: '2026-11-10T10:00:00.000Z'}
      }),
    /holder for an acquired lease/
  );
  assert.throws(
    () =>
      decodeLeaseAcquireResponse({
        acquired: false,
        holder: {actor: 'Operator', computer: 'PC', startedAtUtc: 'invalid'}
      }),
    /timestamp/
  );
  assert.throws(
    () =>
      decodeOperatorDirectoryResponse({
        operators: [
          {
            fullName: 'Operator',
            windowsUser: 'DOMAIN\\alias',
            firstSeenUtc: 'invalid',
            lastSeenUtc: '2026-11-10T10:00:00.000Z',
            auditEntries: 1
          }
        ],
        generatedAtUtc: '2026-11-10T10:00:00.000Z',
        auditEntries: 1
      }),
    /timestamp/
  );
  assert.throws(
    () =>
      decodeWorkspaceStatusResponse({
        noChanges: true,
        stateHash: hash,
        databaseChangePending: false,
        pendingEvidenceCount: 1,
        interruptedRecovery: false,
        evidenceWorkPending: false,
        saved: 'now',
        backup: 'now'
      }),
    /contradictory/
  );
  assert.throws(
    () => decodeLauncherControlResponse({activeStorageRequests: -1, longOperationActive: true}),
    RuntimeDecodeError
  );
  assert.throws(
    () => decodeLauncherControlResponse({activeStorageRequests: 1, longOperationActive: 'yes'}),
    RuntimeDecodeError
  );
  assert.throws(() => decodeEvidenceFilenameResponse({filename: 'bad\nname.pdf'}), RuntimeDecodeError);
  assert.throws(
    () => decodeStoredEvidenceResponse({filename: 'A.zip', path: 'A.zip', sha256: 'not-a-hash'}),
    /SHA-256/
  );
  assert.throws(() => decodeEvidenceStatusResponse({filename: 'A.zip', path: 'A.zip', sha256: hash}), /stored flag/);
  assert.throws(() => decodeOrganizationList(new Array(1001).fill('Org')), RuntimeDecodeError);
  assert.throws(() => decodeCachedMappingResponse({mappings: new Array(1001).fill({})}), /mappings list/);
  assert.throws(
    () => decodeCachedMappingResponse({mappings: [{systemId: 'one', folderName: 'One', manifest: null}]}),
    RuntimeDecodeError
  );
  assert.throws(
    () =>
      decodeCachedMappingResponse({
        mappings: [{storageId: 's', systemId: 'one', folderName: 'One', manifest: null, stateHash: 'bad'}]
      }),
    /state hash/
  );
  assert.throws(
    () =>
      decodeStorageVerificationResponse({
        saved: 'now',
        backup: 'now',
        filename: 'x',
        auditEntries: -1,
        auditHeadHash: hash,
        manifestSha256: hash
      }),
    RuntimeDecodeError
  );
  assert.throws(
    () => decodePublishResponse({saved: 'now', completionErrors: new Array(10001).fill('x')}),
    RuntimeDecodeError
  );
  assert.throws(() => decodePublishResponse({saved: 'now', stateHash: 'bad'}), /state hash/);
  assert.throws(
    () =>
      decodeStorageOperationReceipt({
        completed: true,
        action: 'archive',
        completedAtUtc: 'invalid',
        responseAvailable: false,
        response: ''
      }),
    /timestamp/
  );
  assert.throws(
    () =>
      decodeStorageOperationReceipt({
        completed: true,
        action: 'archive',
        completedAtUtc: '2026-10-22T12:00:00.000Z',
        responseAvailable: false,
        response: '{}'
      }),
    /contradictory/
  );
  assert.throws(
    () =>
      decodeLegacyWorkspaceRecoveryStatus({
        required: true,
        dirty: true,
        legacy: true,
        baseSnapshotAvailable: false,
        systemName: 'System',
        userCount: 1,
        savedAtUtc: 'now',
        baseSharedSha256: '',
        sharedManifestSha256: hash,
        sharedDataWillChange: true,
        automaticDeletion: false
      }),
    /unsafe recovery policy/
  );
  assert.throws(
    () =>
      decodeLegacyWorkspaceReviewPackage({
        created: true,
        filename: 'x.zip',
        path: 'x.zip',
        sha256: hash,
        createdAtUtc: 'now',
        sharedDataChanged: false,
        evidenceIncluded: true
      }),
    /unsafe or invalid/
  );
});

function random(seed: number) {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let value = state;
    value = Math.imul(value ^ (value >>> 15), value | 1);
    value ^= value + Math.imul(value ^ (value >>> 7), value | 61);
    return ((value ^ (value >>> 14)) >>> 0) / 4294967296;
  };
}
function randomJson(next: () => number, depth = 0): unknown {
  const choice = Math.floor(next() * (depth > 3 ? 5 : 7));
  if (choice === 0) return null;
  if (choice === 1) return next() < 0.5;
  if (choice === 2) return Math.floor((next() - 0.5) * Number.MAX_SAFE_INTEGER * 2);
  if (choice === 3)
    return String.fromCharCode(...Array.from({length: Math.floor(next() * 24)}, () => Math.floor(next() * 128)));
  if (choice === 4) return next() < 0.2 ? undefined : `value-${Math.floor(next() * 10000)}`;
  if (choice === 5) return Array.from({length: Math.floor(next() * 8)}, () => randomJson(next, depth + 1));
  const record: Record<string, unknown> = {};
  for (let index = 0; index < Math.floor(next() * 8); index++) record[`key${index}`] = randomJson(next, depth + 1);
  return record;
}

test('all portable decoders fail deterministically and never hang on randomized JSON-shaped input', () => {
  const decoders = [
    decodeLeaseAcquireResponse,
    decodeLeaseRenewResponse,
    decodeEvidenceFilenameResponse,
    decodeStoredEvidenceResponse,
    decodeEvidenceStatusResponse,
    decodeSelectedFolderResponse,
    decodeCachedMappingResponse,
    decodeLauncherControlResponse,
    decodeStorageVerificationResponse,
    decodePathMutationResponse('path', 'Path mutation'),
    decodeOrganizationList,
    decodeOrganizationResponse,
    decodeOperationReceipt,
    decodeOperatorDirectoryResponse,
    decodeStorageOperationReceipt,
    decodePublishResponse,
    decodeWorkspaceStatusResponse,
    decodeLegacyWorkspaceRecoveryStatus,
    decodeLegacyWorkspaceReviewPackage,
    decodeLegacyWorkspaceRecoveryResult
  ];
  const seed = 0x52415054,
    next = random(seed);
  for (let caseIndex = 0; caseIndex < 2500; caseIndex++) {
    const value = randomJson(next);
    for (const decoder of decoders) {
      try {
        const decoded = decoder(value);
        assert.notEqual(decoded, undefined, `decoder returned undefined at seed ${seed}, case ${caseIndex}`);
      } catch (error) {
        assert.ok(error instanceof Error, `non-Error throw at seed ${seed}, case ${caseIndex}`);
        assert.ok(
          error.message.length > 0 && error.message.length < 2000,
          `unbounded error at seed ${seed}, case ${caseIndex}`
        );
      }
    }
  }
});

test('JSON response decoding rejects malformed bodies without leaking parser details', async () => {
  await assert.rejects(
    decodeJsonResponse(
      new Response('{not-json', {headers: {'content-type': 'application/json'}}),
      'Manifest',
      value => value
    ),
    (error: unknown) => error instanceof RuntimeDecodeError && /valid JSON/.test(error.message)
  );
  await assert.rejects(
    decodeJsonResponse(new Response(JSON.stringify({value: 'x'.repeat(100)})), 'Bounded response', value => value, 32),
    (error: unknown) => error instanceof RuntimeDecodeError && /no larger than 32 bytes/.test(error.message)
  );
  await assert.rejects(
    decodeJsonResponse(
      new Response('{}', {headers: {'content-length': '999'}}),
      'Declared response',
      value => value,
      32
    ),
    (error: unknown) => error instanceof RuntimeDecodeError && /no larger than 32 bytes/.test(error.message)
  );
});
