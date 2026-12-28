import test from 'node:test';
import assert from 'node:assert/strict';
import {
  activeComplianceException,
  activeUserProtectsEvidenceFromDeletion,
  applySyncArtifactProvenance,
  archiveRetentionDisposition,
  automaticDatabaseCompressionCandidateIds,
  clearComplianceNotificationHistory,
  committedRecordWithExceptions,
  complianceNotificationAction,
  duplicateContentGroups,
  evidenceAssociationMatchesTransfer,
  evidenceBelongsToUserArchiveScope,
  hasActiveDuplicateEvidenceScope,
  newestSaarAccountState,
  notificationRecipientBatches,
  proposedNewUserArtifacts,
  reactivationSaarEligibility,
  reconcileEvidence,
  recordComplianceNotificationHistory,
  recordIndividualComplianceNotificationHistory,
  removePreflightArchivedArtifacts,
  requiresSaarFormClassification,
  saarAccountMetadata,
  saarAccountMetadataChanged,
  newUserSupportingEvidenceEligible,
  shouldDisableUserFromSaarState,
  type NotificationHistoryChange,
  type SyncProvenanceUser
} from '../app/workflow-utils.ts';
import {verifySyncProvenance} from '../app/provenance-utils.ts';
import {elementAt} from './support/defined.ts';

test('records stale provenance references per file while completing the rest of the batch', async () => {
  const targets = [
      {user: {last: 'Brown', first: 'Jacob'}, artifact: {filename: 'Brown_Jacob_(GOV)_GEN_SAAR_26AUG2026.pdf.zip'}},
      {user: {last: 'Shaw', first: 'Vivian'}, artifact: {filename: 'Shaw_Vivian_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip'}}
    ],
    evidence = targets.map((target, index) => ({
      filename: target.artifact.filename,
      path: `current/${index}.zip`,
      stale: index === 0
    }));
  const result = await verifySyncProvenance(
    targets,
    evidence,
    async item => {
      if (item.stale) throw new Error('The selected evidence file no longer exists.');
      return 'b'.repeat(64);
    },
    {concurrency: 2}
  );
  assert.equal(result.failures.length, 1);
  assert.match(elementAt(result.failures, 0).error, /no longer exists/i);
  assert.equal(result.verified.length, 1);
  assert.equal(elementAt(result.verified, 0).evidence.path, 'current/1.zip');
  const retry = await verifySyncProvenance(
    result.failures.map(item => item.target),
    [{...elementAt(evidence, 0), path: 'refreshed/0.zip', stale: false}],
    async () => 'a'.repeat(64)
  );
  assert.equal(retry.failures.length, 0);
  assert.equal(elementAt(retry.verified, 0).evidence.path, 'refreshed/0.zip');
});

test('resolves a bulk loose-PDF to verified-ZIP transition and records the refreshed path', async () => {
  const users: (SyncProvenanceUser & {organization: string})[] = Array.from({length: 51}, (_, index) => ({
      id: `u${index}`,
      last: `Last${index}`,
      first: `First${index}`,
      organization: 'GDMS',
      artifacts: [{kind: 'DoD Cyber Cert', filename: `Last${index}_First${index}_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf`}]
    })),
    targets = users.map(user => ({user, artifact: elementAt(user.artifacts, 0)})),
    evidence = users.map(user => ({
      filename: `${elementAt(user.artifacts, 0).filename}.zip`,
      path: `GDMS/DoD Cyber Cert/${elementAt(user.artifacts, 0).filename}.zip`,
      folderOrganization: 'GDMS',
      sha256: 'a'.repeat(64)
    }));
  const verified = await verifySyncProvenance(targets, evidence, async item => item.sha256, {concurrency: 4});
  assert.equal(verified.failures.length, 0);
  assert.equal(verified.verified.length, 51);
  const applied = applySyncArtifactProvenance(
    users,
    new Set(users.map(user => `${user.id}:DoD Cyber Cert`)),
    verified.verified.map(item => item.evidence),
    '2026-09-03T12:00:00.000Z',
    'DOMAIN\\operator'
  );
  assert.ok(
    applied.every(
      (user, index) =>
        elementAt(user.artifacts, 0).filename === elementAt(evidence, index).filename &&
        elementAt(user.artifacts, 0).path === elementAt(evidence, index).path &&
        elementAt(user.artifacts, 0).sha256 === 'a'.repeat(64)
    )
  );
});

test('does not guess provenance when more than one current file matches the same user and artifact', async () => {
  const target = {
      user: {last: 'Brown', first: 'Jacob', organization: 'LM'},
      artifact: {kind: 'DoD Cyber Cert', filename: 'Brown_Jacob_(LM)_old-name.pdf'}
    },
    evidence = [
      {
        filename: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_25AUG2026.pdf.zip',
        path: 'LM/DoD Cyber Cert/one.zip',
        folderOrganization: 'LM'
      },
      {
        filename: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
        path: 'LM/DoD Cyber Cert/two.zip',
        folderOrganization: 'LM'
      }
    ];
  const result = await verifySyncProvenance([target], evidence, async () => 'a'.repeat(64));
  assert.equal(result.verified.length, 0);
  assert.match(elementAt(result.failures, 0).error, /Multiple current DoD Cyber Cert files/);
});

test('verifies the operator-selected collision winner by its refreshed exact path', async () => {
  const target = {
      user: {last: 'Evan', first: 'Avery', organization: 'LM'},
      artifact: {
        kind: 'DoD Cyber Cert',
        filename: 'Evan_Avery_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
        path: 'LM/DoD Cyber Cert/selected.pdf.zip'
      }
    },
    evidence = [
      {
        filename: 'Evan_Avery_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
        path: 'LM/DoD Cyber Cert/selected.pdf.zip',
        folderOrganization: 'LM'
      },
      {
        filename: 'Evan_Avery_(LM)_DoD_Cyber_Cert_25AUG2026.pdf.zip',
        path: 'LM/DoD Cyber Cert/other.pdf.zip',
        folderOrganization: 'LM'
      }
    ];
  const result = await verifySyncProvenance([target], evidence, async () => 'c'.repeat(64));
  assert.equal(result.failures.length, 0);
  assert.equal(elementAt(result.verified, 0).evidence.path, 'LM/DoD Cyber Cert/selected.pdf.zip');
});

test('groups exact duplicate PDF content hashes without trusting filenames', () => {
  const same = 'a'.repeat(64),
    groups = duplicateContentGroups([
      {filename: 'one.pdf', path: 'GOV/one.pdf', sha256: same},
      {filename: 'different-name.pdf.zip', path: 'GOV/different-name.pdf.zip', sha256: same.toUpperCase()},
      {filename: 'unique.pdf', path: 'GOV/unique.pdf', sha256: 'b'.repeat(64)},
      {filename: 'invalid.pdf', path: 'GOV/invalid.pdf', sha256: 'not-a-hash'}
    ]);
  assert.deepEqual(groups, [
    {
      sha256: same,
      files: [
        {filename: 'different-name.pdf.zip', path: 'GOV/different-name.pdf.zip'},
        {filename: 'one.pdf', path: 'GOV/one.pdf'}
      ]
    }
  ]);
});

test('classifies only loose SAAR PDFs and never reopens accepted ZIP evidence', () => {
  assert.equal(requiresSaarFormClassification('Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf'), true);
  assert.equal(requiresSaarFormClassification('Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.PDF'), true);
  assert.equal(requiresSaarFormClassification('Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf.zip'), false);
  assert.equal(requiresSaarFormClassification('Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.ZIP'), false);
  assert.equal(requiresSaarFormClassification('Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'), false);
});

test('returns only an active, unrevoked compliance exception', () => {
  const exceptions = [
    {
      id: 'old',
      artifact: '8140 Cert Memo',
      reason: 'old',
      approvedBy: 'A',
      createdAt: '2026-01-01T00:00:00Z',
      createdBy: 'B',
      expiresOn: '2026-01-31'
    },
    {
      id: 'active',
      artifact: '8140 Cert Memo',
      reason: 'temporary',
      approvedBy: 'A',
      createdAt: '2026-08-01T00:00:00Z',
      createdBy: 'B',
      expiresOn: '2026-09-30'
    }
  ];
  assert.equal(activeComplianceException(exceptions, '8140 Cert Memo', new Date('2026-08-28T12:00:00Z'))?.id, 'active');
  assert.equal(activeComplianceException(exceptions, 'SAAR', new Date('2026-08-28T12:00:00Z')), undefined);
});

test('uses five-year storage buckets only after an explicit archive action', () => {
  const asOf = new Date('2026-09-01T12:00:00Z');
  assert.equal(archiveRetentionDisposition('Brown_Jacob_(LM)_DoD_Cyber_Cert_31AUG2025.pdf', asOf), 'Archive');
  assert.equal(archiveRetentionDisposition('Brown_Jacob_(LM)_User_Agreement_31AUG2020.pdf.zip', asOf), 'Superseded');
  assert.equal(archiveRetentionDisposition('Brown_Jacob_(LM)_DoD_Cyber_Cert_NO_DATE.pdf', asOf), 'Archive');
  assert.equal(archiveRetentionDisposition('Brown_Jacob_(LM)_8570_Memo_31AUG2020.pdf.zip', asOf), 'Superseded');
});

test('removes preflight-archived evidence from the active record so the requirement becomes Missing', () => {
  const users = [
    {
      id: 'u1',
      roles: ['General'],
      artifacts: [
        {
          kind: 'SAAR',
          filename: 'Brown_Jacob_(LM)_GEN_SAAR_01JAN2020.pdf.zip',
          path: 'LM/SAAR/Brown_Jacob_(LM)_GEN_SAAR_01JAN2020.pdf.zip'
        },
        {
          kind: 'User Agreement',
          filename: 'Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf',
          path: 'LM/User Agreement/Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf'
        }
      ],
      changes: []
    }
  ];
  const updated = removePreflightArchivedArtifacts(
    users,
    [
      {
        source: 'LM/User Agreement/Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf.zip',
        archived: 'LM/LM Archive/2026-09-01/Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf.zip',
        bucket: '2026-09-01'
      }
    ],
    '2026-09-01T12:00:00.000Z',
    'DOMAIN\\operator'
  );
  assert.deepEqual(
    elementAt(updated, 0).artifacts.map(item => item.kind),
    ['SAAR']
  );
  assert.equal(elementAt(updated, 0).changes.length, 1);
  assert.match(
    elementAt(elementAt(updated, 0).changes as {description: string}[], 0).description,
    /requirement is Missing/
  );
});

test('does not remove evidence for Rework extraction or unaccepted-file routing', () => {
  const users = [
    {
      id: 'u1',
      roles: ['General'],
      artifacts: [{kind: 'User Agreement', filename: 'Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf.zip'}]
    }
  ];
  const updated = removePreflightArchivedArtifacts(
    users,
    [
      {
        source: 'LM/LM Rework/Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf.zip',
        archived: 'LM/LM Rework/Brown_Jacob_(LM)_User_Agreement_01JAN2025.pdf',
        bucket: 'Rework Extraction'
      }
    ],
    '2026-09-01T12:00:00.000Z',
    'DOMAIN\\operator'
  );
  assert.equal(elementAt(updated, 0).artifacts.length, 1);
});

test('deduplicates and splits notification recipients by count and encoded length', () => {
  assert.deepEqual(notificationRecipientBatches(['A@example.mil', 'a@example.mil', 'b@example.mil'], 1), [
    ['a@example.mil'],
    ['b@example.mil']
  ]);
  assert.deepEqual(notificationRecipientBatches(['one@example.mil', 'two@example.mil'], 40, 20), [
    ['one@example.mil'],
    ['two@example.mil']
  ]);
});

test('automatically selects loose PDFs that are entering the database', () => {
  const candidates = [
    {
      id: 'existing',
      path: 'Organizations/LM/LM DoD Cyber Cert/Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
      filename: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'
    },
    {
      id: 'new-user',
      path: 'Organizations/GOV/GOV User Agreement/Shaw_Vivian_(GOV)_User_Agreement_26AUG2026.pdf',
      filename: 'Shaw_Vivian_(GOV)_User_Agreement_26AUG2026.pdf'
    },
    {
      id: 'unmatched',
      path: 'Organizations/NGC/NGC User Agreement/Unknown_Person_(NGC)_User_Agreement_26AUG2026.pdf',
      filename: 'Unknown_Person_(NGC)_User_Agreement_26AUG2026.pdf'
    }
  ];
  const updates = [{id: 'update-1', path: elementAt(candidates, 0).path}],
    discovered = [
      {last: 'Shaw', first: 'Vivian', organization: 'GOV', artifacts: [{filename: elementAt(candidates, 1).filename}]}
    ];
  assert.deepEqual(automaticDatabaseCompressionCandidateIds(candidates, updates, ['update-1'], discovered), [
    'existing',
    'new-user'
  ]);
  assert.deepEqual(automaticDatabaseCompressionCandidateIds(candidates, updates, [], []), []);
});

test('records paperwork draft dates and clears them when the user record is updated', () => {
  const users: {id: string; email: string; roles: string[]; changes: NotificationHistoryChange[]}[] = [
      {id: 'u1', email: 'jacob@example.mil', roles: ['General'], changes: []},
      {id: 'u2', email: 'vivian@example.mil', roles: ['General'], changes: []}
    ],
    timestamp = '2026-09-29T12:00:00.000Z';
  const recorded = recordComplianceNotificationHistory(
    users,
    ['u1'],
    'Missing',
    'User Agreement',
    timestamp,
    'DOMAIN\\operator',
    1,
    2
  );
  assert.equal(elementAt(recorded, 0).changes.at(-1)?.action, complianceNotificationAction);
  assert.match(elementAt(recorded, 0).changes.at(-1)?.description ?? '', /Missing User Agreement.*batch 1 of 2/);
  assert.equal(elementAt(recorded, 1).changes.length, 0);
  assert.deepEqual(clearComplianceNotificationHistory(elementAt(recorded, 0)).changes, []);
});

test('records one contact attempt for an individual multi-requirement draft', () => {
  const users: {id: string; email: string; roles: string[]; changes: NotificationHistoryChange[]}[] = [
      {id: 'u1', email: 'jacob@example.mil', roles: ['Privileged'], changes: []}
    ],
    timestamp = '2026-10-16T12:00:00.000Z';
  const recorded = recordIndividualComplianceNotificationHistory(
    users,
    'u1',
    [
      {state: 'Missing', requirement: 'User Agreement'},
      {state: 'Overdue', requirement: 'DoD Cyber Cert'}
    ],
    timestamp,
    'DOMAIN\\operator'
  );
  assert.equal(elementAt(recorded, 0).changes.length, 1);
  assert.equal(elementAt(elementAt(recorded, 0).changes, 0).action, complianceNotificationAction);
  assert.match(elementAt(elementAt(recorded, 0).changes, 0).description, /Individual Outlook draft prepared/);
  assert.match(
    elementAt(elementAt(recorded, 0).changes, 0).description,
    /User Agreement \(Missing\), DoD Cyber Cert \(Overdue\)/
  );
});

test('commits exception changes without leaking unrelated draft edits', () => {
  const committed = {id: 'u1', roles: ['General'], exceptions: []},
    draft = {...committed, roles: ['Privileged']},
    exception = {
      id: 'e1',
      artifact: 'DoD Cyber Cert',
      reason: 'temporary',
      approvedBy: 'AO',
      createdAt: '2026-08-28T12:00:00Z',
      createdBy: 'operator',
      expiresOn: '2026-09-30'
    };
  const updated = committedRecordWithExceptions(committed, [exception]);
  assert.deepEqual(updated.roles, ['General']);
  assert.deepEqual(updated.exceptions, [exception]);
  assert.deepEqual(draft.roles, ['Privileged']);
});

test('scopes delete-user archiving to the matching identity and authoritative organization', () => {
  const user = {last: 'Brown', first: 'Jacob', organization: 'GDMS'};
  assert.equal(
    evidenceBelongsToUserArchiveScope(
      {filename: 'Brown_Jacob_(WRONG)_DoD_Cyber_Cert_26AUG2026.pdf.zip', folderOrganization: 'GDMS'},
      user
    ),
    true
  );
  assert.equal(
    evidenceBelongsToUserArchiveScope(
      {filename: 'Brown_Jacob_(GDMS)_User_Agreement_26AUG2026.pdf.zip', folderOrganization: 'NGC'},
      user
    ),
    false
  );
  assert.equal(
    evidenceBelongsToUserArchiveScope(
      {filename: 'Brown_Jane_(GDMS)_User_Agreement_26AUG2026.pdf.zip', folderOrganization: 'GDMS'},
      user
    ),
    false
  );
});

test('protects evidence reassigned to an active duplicate record when the old record is deleted', () => {
  const sharedPath = 'Organizations/LM/DoD Cyber Cert/Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
    oldPath = 'Organizations/LM/SAAR/Brown_Jacob_(LM)_GEN_SAAR_25AUG2026.pdf.zip';
  const deleting = {
      id: 'duplicate',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM',
      disabled: false,
      artifacts: [{kind: 'SAAR', filename: oldPath.split('/').at(-1)!, path: oldPath}]
    },
    active = {
      id: 'correct',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM',
      disabled: false,
      artifacts: [{kind: 'DoD Cyber Cert', filename: sharedPath.split('/').at(-1)!, path: sharedPath}]
    };
  assert.equal(hasActiveDuplicateEvidenceScope(deleting, [deleting, active]), true);
  assert.equal(
    activeUserProtectsEvidenceFromDeletion(
      {kind: 'DoD Cyber Cert', filename: elementAt(active.artifacts, 0).filename, path: sharedPath},
      deleting,
      [deleting, active]
    ),
    true
  );
  assert.equal(
    activeUserProtectsEvidenceFromDeletion(
      {kind: 'SAAR', filename: elementAt(deleting.artifacts, 0).filename, path: oldPath},
      deleting,
      [deleting, active]
    ),
    false
  );
});

test('transfers only the same evidence association to the selected profile', () => {
  const target = {last: 'Brown', first: 'Jacob'},
    hash = 'a'.repeat(64),
    incoming = {
      kind: 'DoD Cyber Cert',
      filename: 'Brown_Jacob_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
      sha256: hash,
      path: 'User Evidence/GDMS/Brown_Jacob/current.zip'
    };
  assert.equal(
    evidenceAssociationMatchesTransfer(
      {kind: 'DoD Cyber Cert', filename: 'incorrect-owner-file.zip', sha256: hash},
      incoming,
      target
    ),
    true
  );
  assert.equal(
    evidenceAssociationMatchesTransfer({kind: 'DoD Cyber Cert', filename: incoming.filename}, incoming, target),
    true
  );
  assert.equal(
    evidenceAssociationMatchesTransfer(
      {kind: 'User Agreement', filename: incoming.filename, sha256: hash},
      incoming,
      target
    ),
    false
  );
  assert.equal(
    evidenceAssociationMatchesTransfer(
      {kind: 'DoD Cyber Cert', filename: 'Smith_Jane_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf.zip'},
      incoming,
      target
    ),
    false
  );
});

test('adds provenance only to Sync-touched artifacts', () => {
  const users = [
      {
        id: 'u1',
        last: 'Brown',
        first: 'Jacob',
        artifacts: [
          {kind: 'SAAR', filename: 'Brown_Jacob_(GOV)_GEN_SAAR_26AUG2026.pdf.zip'},
          {kind: 'DoD Cyber Cert', filename: 'Brown_Jacob_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf.zip'}
        ]
      }
    ],
    hash = 'a'.repeat(64),
    storedAt = '2026-08-28T12:00:00Z';
  const updated = applySyncArtifactProvenance(
    users,
    new Set(['u1:SAAR']),
    [
      {
        filename: elementAt(elementAt(users, 0).artifacts, 0).filename,
        path: 'User Evidence/GOV/Brown_Jacob/saar.zip',
        sha256: hash
      }
    ],
    storedAt,
    'operator'
  );
  assert.deepEqual(elementAt(updated, 0).artifacts[0], {
    ...elementAt(users, 0).artifacts[0],
    sha256: hash,
    path: 'User Evidence/GOV/Brown_Jacob/saar.zip',
    storedAt,
    storedBy: 'operator',
    source: 'Sync'
  });
  assert.deepEqual(elementAt(updated, 0).artifacts[1], elementAt(users, 0).artifacts[1]);
});

test('seeds a new user from the SAAR before matching supporting evidence', () => {
  const saar = 'Brown_Jacob_(GDMS)_GENSAAR_26AUG2026.pdf',
    files = [
      saar,
      'Brown_Jacob_(GDMS)_DoDCyberCert_26AUG2026.pdf',
      'Brown_Jacob_(GDMS)_GENUserAgreement_26AUG2026.pdf',
      'Someone_Else_(GDMS)_DoDCyberCert_26AUG2026.pdf'
    ];
  assert.deepEqual(
    proposedNewUserArtifacts(
      files,
      {last: 'Brown', first: 'Jacob'},
      ['SAAR', 'DoD Cyber Cert', 'User Agreement'],
      saar
    ),
    [
      {kind: 'SAAR', filename: saar},
      {kind: 'DoD Cyber Cert', filename: 'Brown_Jacob_(GDMS)_DoDCyberCert_26AUG2026.pdf'},
      {kind: 'User Agreement', filename: 'Brown_Jacob_(GDMS)_GENUserAgreement_26AUG2026.pdf'}
    ]
  );
});

test('never attaches an archive-only disabled SAAR to a new user', () => {
  const saar = 'Brown_Jacob_(GDMS)_GEN_SAAR_DISABLED_26AUG2026.pdf';
  assert.deepEqual(
    proposedNewUserArtifacts([saar], {last: 'Brown', first: 'Jacob', organization: 'GDMS'}, ['SAAR'], saar),
    []
  );
});

test('uses the newest dated SAAR as the mutually exclusive active or disabled account state', () => {
  const olderDisabled = 'Brown_Jacob_(GDMS)_GEN_SAAR_25AUG2026_DISABLED.pdf.zip',
    newerActive = 'Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf.zip',
    newerDisabled = 'Brown_Jacob_(GDMS)_GEN_SAAR_27AUG2026_DISABLED.pdf.zip';
  const activeState = newestSaarAccountState([olderDisabled, newerActive]),
    disabledState = newestSaarAccountState([newerActive, newerDisabled]);
  assert.deepEqual(activeState, {filename: newerActive, date: new Date('2026-08-26T00:00:00.000Z'), disabled: false});
  assert.deepEqual(disabledState, {
    filename: newerDisabled,
    date: new Date('2026-08-27T00:00:00.000Z'),
    disabled: true
  });
  assert.equal(shouldDisableUserFromSaarState({disabled: false}, activeState), false);
  assert.equal(shouldDisableUserFromSaarState({disabled: false}, disabledState), true);
  assert.equal(shouldDisableUserFromSaarState({disabled: true}, activeState), false);
  assert.equal(newestSaarAccountState(['Brown_Jacob_(GDMS)_User_Agreement_28AUG2026.pdf.zip']), undefined);
});

test('gives a same-day disabled SAAR precedence over an active copy', () => {
  const active = 'Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf.zip',
    disabled = 'Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026_DISABLED.pdf.zip';
  assert.equal(newestSaarAccountState([active, disabled])?.filename, disabled);
});

test('requires a strictly newer active SAAR before proposing disabled-user reactivation', () => {
  const user = {
    disabled: true,
    artifacts: [{filename: 'Brown_Jacob_(LM)_GEN_SAAR_DISABLED_26AUG2026.pdf.zip'}],
    changes: []
  };
  const newer = reactivationSaarEligibility(user, 'Brown_Jacob_(LM)_GEN_SAAR_27AUG2026.pdf.zip'),
    sameDay = reactivationSaarEligibility(user, 'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf.zip'),
    older = reactivationSaarEligibility(user, 'Brown_Jacob_(LM)_GEN_SAAR_25AUG2026.pdf.zip');
  assert.equal(newer.eligible, true);
  assert.equal(newer.disabledDate?.toISOString(), '2026-08-26T00:00:00.000Z');
  assert.equal(sameDay.eligible, false);
  assert.equal(older.eligible, false);
  assert.equal(
    reactivationSaarEligibility(
      {disabled: true, artifacts: [], changes: []},
      'Brown_Jacob_(LM)_GEN_SAAR_27AUG2026.pdf.zip'
    ).eligible,
    false
  );
});

test('uses a recorded disable action timestamp when the disabled SAAR filename is unavailable', () => {
  const user = {
    disabled: true,
    artifacts: [],
    changes: [
      {
        timestamp: '2026-08-26T18:45:00.000Z',
        action: 'disabled user under documented override',
        description: 'Administrative disable',
        files: []
      }
    ]
  };
  const newer = reactivationSaarEligibility(user, 'Brown_Jacob_(LM)_GEN_SAAR_27AUG2026.pdf.zip'),
    older = reactivationSaarEligibility(user, 'Brown_Jacob_(LM)_GEN_SAAR_25AUG2026.pdf.zip');
  assert.equal(newer.eligible, true);
  assert.equal(newer.disabledDate?.toISOString(), '2026-08-26T18:45:00.000Z');
  assert.equal(older.eligible, false);
});

test('does not mistake a re-enable history entry for the disable date', () => {
  const user = {
    disabled: true,
    artifacts: [],
    changes: [
      {timestamp: '2026-08-26T18:45:00.000Z', action: 'Re-enabled user', description: 'Earlier reactivation', files: []}
    ]
  };
  assert.equal(reactivationSaarEligibility(user, 'Brown_Jacob_(LM)_GEN_SAAR_27AUG2026.pdf.zip').eligible, false);
});

test('normalizes and detects account metadata from a privileged SAAR', () => {
  assert.deepEqual(saarAccountMetadata('Privileged', ['_dev', 'DEV']), {
    roles: ['Privileged'],
    privilegedTypes: ['DEV']
  });
  assert.equal(saarAccountMetadataChanged({roles: ['General'], privilegedTypes: []}, 'Privileged', ['dev']), true);
  assert.equal(
    saarAccountMetadataChanged({roles: ['Privileged'], privilegedTypes: ['DEV']}, 'Privileged', ['_dev']),
    false
  );
  assert.deepEqual(saarAccountMetadata('General', ['DEV']), {roles: ['General'], privilegedTypes: []});
  // A record that already holds the SAAR's role and type is unchanged; Sync never removes a role or type.
  assert.equal(
    saarAccountMetadataChanged({roles: ['General', 'Privileged'], privilegedTypes: ['DEV', 'ADM']}, 'Privileged', [
      'DEV'
    ]),
    false
  );
  for (const type of ['DADM', 'ADM', 'PADM', 'CYBER', 'DTA', 'DEV', 'CDA', 'CCL']) {
    assert.deepEqual(saarAccountMetadata('Privileged', [`_${type.toLowerCase()}`]), {
      roles: ['Privileged'],
      privilegedTypes: [type]
    });
    assert.equal(
      saarAccountMetadataChanged({roles: ['General'], privilegedTypes: []}, 'Privileged', [`_${type}`]),
      true
    );
  }
});

test('permits SAAR-missing user discovery from supporting evidence of this year or an earlier one', () => {
  const scanDate = new Date('2026-10-07T18:00:00.000Z');
  assert.equal(
    newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_Privileged_User_Training_Cert_06OCT2026.pdf.zip', scanDate),
    true
  );
  assert.equal(newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_8140_Cert_Memo_31DEC2025.pdf', scanDate), true);
  assert.equal(newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_8140_Cert_Memo_01JAN2027.pdf', scanDate), false);
  assert.equal(newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_GEN_SAAR_06OCT2026.pdf', scanDate), false);
  assert.equal(newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_User_Agreement_2026.pdf', scanDate), false);
});

test('judges a later year by the system’s calendar, not UTC, around New Year', () => {
  const newYearsEveInDenver = new Date('2027-01-01T03:00:00.000Z'),
    newYearsDayInTokyo = new Date('2026-12-31T20:00:00.000Z');
  assert.equal(
    newUserSupportingEvidenceEligible(
      'Brown_Jacob_(LM)_DTA_Training_01JAN2027.pdf',
      newYearsEveInDenver,
      'America/Denver'
    ),
    false,
    'it is still 2026 in Denver'
  );
  assert.equal(
    newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_DTA_Training_01JAN2027.pdf', newYearsEveInDenver, 'UTC'),
    true
  );
  assert.equal(
    newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_DTA_Training_01JAN2027.pdf', newYearsDayInTokyo, 'Asia/Tokyo'),
    true,
    'it is already 2027 in Tokyo'
  );
  assert.equal(
    newUserSupportingEvidenceEligible('Brown_Jacob_(LM)_DTA_Training_01JAN2027.pdf', newYearsDayInTokyo, 'UTC'),
    false
  );
});

test('scopes supporting evidence for a new SAAR user to the same organization', () => {
  const saar = 'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf',
    files = [saar, 'Brown_Jacob_(GOV)_DoD_Cyber_Cert_30AUG2026.pdf', 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'];
  assert.deepEqual(
    proposedNewUserArtifacts(
      files,
      {last: 'Brown', first: 'Jacob', organization: 'LM'},
      ['SAAR', 'DoD Cyber Cert'],
      saar
    ),
    [
      {kind: 'SAAR', filename: saar},
      {kind: 'DoD Cyber Cert', filename: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'}
    ]
  );
});

test('treats the containing organization folder as authoritative during reconciliation', () => {
  const users = [
    {
      id: 'u1',
      last: 'Brown',
      first: 'Jacob',
      email: 'jacob@example.invalid',
      organization: 'GDMS',
      artifacts: [{kind: 'DoD Cyber Cert', filename: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'}]
    }
  ];
  const issues = reconcileEvidence(
    users,
    [
      {
        filename: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
        path: 'GDMS/Brown_Jacob/file.pdf',
        folderOrganization: 'GDMS'
      }
    ],
    []
  );
  assert.ok(issues.some(issue => issue.id.startsWith('folder-organization:') && issue.detail.includes('GDMS')));
  assert.ok(!issues.some(issue => issue.id.startsWith('organization:u1:')));
});

test('reconciles only database-recorded active evidence', () => {
  const users = [
    {
      id: 'u1',
      last: 'Brown',
      first: 'Jacob',
      email: 'shared@example.mil',
      organization: 'LM',
      artifacts: [{kind: 'SAAR', filename: 'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf.zip'}]
    },
    {
      id: 'u2',
      last: 'Brown',
      first: 'Jacob',
      email: 'shared@example.mil',
      organization: 'GOV',
      artifacts: [
        {kind: 'DoD Cyber Cert', filename: 'Brown_Jacob_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf.zip', sha256: 'a'.repeat(64)}
      ]
    }
  ];
  const evidence = [
    {
      filename: 'Brown_Jacob_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
      path: 'User Evidence/GOV/Brown_Jacob/cert.zip',
      sha256: 'b'.repeat(64),
      folderOrganization: 'LM'
    },
    {filename: 'Smith_Jill_(LM)_GEN_SAAR_26AUG2026.pdf.zip', path: 'User Evidence/LM/Smith_Jill/file.zip'}
  ];
  const issues = reconcileEvidence(users, evidence, [
    {
      filename: 'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf.zip',
      reason: 'Unreadable',
      path: 'User Evidence/LM/Brown_Jacob/saar.zip'
    },
    {filename: 'bad.pdf', reason: 'Unreadable', path: 'bad.pdf'}
  ]);
  assert.ok(issues.some(issue => issue.category === 'Content Changed'));
  assert.ok(issues.some(issue => issue.category === 'Organization Conflict'));
  assert.ok(issues.some(issue => issue.category === 'Duplicate Identity'));
  assert.ok(issues.some(issue => issue.category === 'Duplicate Email'));
  assert.ok(issues.some(issue => issue.category === 'Rejected Evidence'));
  assert.ok(!issues.some(issue => issue.summary.includes('missing')));
  assert.ok(!issues.some(issue => issue.summary.includes('bad.pdf')));
});

test('reconciliation excludes recorded filenames found only in Archive or Rework', () => {
  const filename = 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
    users = [
      {
        id: 'u1',
        last: 'Brown',
        first: 'Jacob',
        email: 'jacob@example.mil',
        organization: 'LM',
        artifacts: [{kind: 'DoD Cyber Cert', filename, sha256: 'a'.repeat(64)}]
      }
    ],
    evidence = [
      {
        filename,
        path: `Organizations/LM/LM Archive/2026-09-30/${filename}`,
        sha256: 'b'.repeat(64),
        folderOrganization: 'LM'
      },
      {filename, path: `Organizations/LM/LM Rework/${filename}`, sha256: 'b'.repeat(64), folderOrganization: 'GOV'},
      {
        filename: 'Smith_Jill_(GOV)_GEN_SAAR_26AUG2026.pdf.zip',
        path: 'Organizations/GOV/GOV SAAR/Smith_Jill_(GOV)_GEN_SAAR_26AUG2026.pdf.zip',
        folderOrganization: 'GOV'
      }
    ];
  const issues = reconcileEvidence(users, evidence, [
    {filename, reason: 'Archive copy unreadable', path: `Organizations/LM/LM Archive/2026-09-30/${filename}`}
  ]);
  assert.deepEqual(issues, []);
});

test('reconciliation reports a conflicting active location instead of treating it as a missing compliance item', () => {
  const filename = 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
    recordedPath = `Organizations/LM/LM DoD Cyber Cert/${filename}`,
    users = [
      {
        id: 'u1',
        last: 'Brown',
        first: 'Jacob',
        email: 'jacob@example.mil',
        organization: 'LM',
        artifacts: [{kind: 'DoD Cyber Cert', filename, path: recordedPath}]
      }
    ];
  const issues = reconcileEvidence(
    users,
    [{filename, path: `Organizations/GOV/GOV DoD Cyber Cert/${filename}`, folderOrganization: 'GOV'}],
    []
  );
  assert.ok(issues.length > 0);
  assert.ok(issues.every(issue => issue.category === 'Organization Conflict'));
});

test('reconciliation detects active file collisions without reporting absent artifacts', () => {
  const filename = 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
    users = [
      {
        id: 'u1',
        last: 'Brown',
        first: 'Jacob',
        email: 'jacob@example.mil',
        organization: 'LM',
        artifacts: [
          {
            kind: 'DoD Cyber Cert',
            filename,
            path: `Organizations/LM/LM DoD Cyber Cert/${filename}`,
            sha256: 'a'.repeat(64)
          },
          {kind: 'User Agreement', filename: 'Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf.zip'}
        ]
      }
    ],
    evidence = [
      {
        filename,
        path: `Organizations/LM/LM DoD Cyber Cert/${filename}`,
        folderOrganization: 'LM',
        sha256: 'a'.repeat(64)
      },
      {filename, path: `Organizations/LM/Loose/${filename}`, folderOrganization: 'LM', sha256: 'a'.repeat(64)}
    ];
  const issues = reconcileEvidence(users, evidence, []);
  assert.equal(issues.filter(issue => issue.category === 'File Collision').length, 1);
  assert.ok(issues.some(issue => issue.detail.includes('duplicate copies')));
  assert.ok(!issues.some(issue => issue.summary.includes('User Agreement')));
});

test('reconciliation surfaces contradictory Active and Disabled duplicate records', () => {
  const users = [
    {
      id: 'u1',
      last: 'Brown',
      first: 'Jacob',
      email: 'jacob@example.mil',
      organization: 'LM',
      disabled: false,
      artifacts: []
    },
    {
      id: 'u2',
      last: 'Brown',
      first: 'Jacob',
      email: 'JACOB@example.mil',
      organization: 'LM',
      disabled: true,
      artifacts: []
    }
  ];
  const issues = reconcileEvidence(users, [], []);
  assert.equal(issues.filter(issue => issue.category === 'Account State Conflict').length, 1);
});

test('full-scan storage repair preserves disabled-user evidence history in local JSON', () => {
  const source = 'Organizations/LM/LM Archive/Superseded/Brown_Jacob_(LM)_GEN_SAAR_DISABLED_01JAN2025.pdf.zip',
    destination = 'Organizations/LM/LM SAAR Archive/Brown_Jacob_(LM)_GEN_SAAR_DISABLED_01JAN2025.pdf.zip',
    filename = source.split('/').at(-1)!;
  const disabled = {
    id: 'disabled',
    disabled: true,
    roles: ['General'],
    artifacts: [{kind: 'SAAR', filename, path: source}],
    changes: []
  };
  const result = removePreflightArchivedArtifacts(
    [disabled],
    [{source, archived: destination, bucket: 'Permanent SAAR'}],
    '2026-10-16T00:00:00.000Z',
    'operator'
  );
  assert.equal(elementAt(result, 0).disabled, true);
  assert.deepEqual(elementAt(result, 0).artifacts, [{kind: 'SAAR', filename, path: destination}]);
  assert.deepEqual(elementAt(result, 0).changes, []);
});
