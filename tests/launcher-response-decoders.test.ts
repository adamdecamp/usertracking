import test from 'node:test';
import assert from 'node:assert/strict';
import {compactSource, readSource} from './support/read-source.ts';
import {decodeJsonResponse, RuntimeDecodeError} from '../app/infrastructure/runtime-decoders.ts';
import {decodePathMutationResponse} from '../app/infrastructure/portable-contracts.ts';
import {createAuditAnchorReceipt} from '../app/audit-anchor.ts';
import {
  decodeActiveEvidenceRecoveryResponse,
  decodeAuditViewResponse,
  decodeComplianceReportReceipt,
  decodeErrorReportReceipt,
  decodeEvidenceExistsResponse,
  decodeEvidenceLocationsResponse,
  decodeLauncherShutdownControl,
  decodeOperatorProfileResponse,
  decodeRestoreCandidates,
  decodeRestoreDrillResponse,
  decodeReworkRetentionResponse,
  decodeSessionUserResponse,
  decodeStateCommitResponse,
  decodeSyncJobEnvelope,
  decodeSyncPipelineResponse,
  decodeUnarchiveSelectionResponse,
  launcherSerializerByteLimit
} from '../app/infrastructure/launcher-response-decoders.ts';
import {elementAt} from './support/defined.ts';

const hash = 'a'.repeat(64),
  root = new URL('../', import.meta.url),
  read = (path: string) => readSource(new URL(path, root), 'utf8'),
  rejects = (decode: () => unknown) => assert.throws(decode, RuntimeDecodeError),
  // readSource drops the space after a closing parenthesis, so a cast compacts to `.json())as{...}`.
  launcherReplyCast = /\.json\(\)\)?\s*as\b/;

test('the leftover-cast check matches the compacted form of the casts this batch removed', () => {
  for (const old of [
    'decodeSyncJobCheckpoint(((await response.json()) as {checkpoint?: unknown}).checkpoint);',
    'const result = (await response.json()) as {archived: string};',
    'const body = (await response.json()) as SessionUser;'
  ])
    assert.match(compactSource(old), launcherReplyCast, old);
  assert.doesNotMatch(compactSource("await decodeJsonResponse(response, 'Ctx', decodeX);"), launcherReplyCast);
  assert.doesNotMatch(compactSource('const assessed = (await response.json()) assessment;'), launcherReplyCast);
});

// Real-shaped samples taken from the C# routes. Extra fields the launcher sends are kept so the decoders are shown to
// ignore them.

test('unarchive selection accepts a cancel and a candidate list', () => {
  assert.deepEqual(decodeUnarchiveSelectionResponse({cancelled: true, items: []}), {cancelled: true, items: []});
  const item = {
    path: 'Organizations/ABC/Training/Doe_John.pdf.zip',
    filename: 'Doe_John.pdf.zip',
    folder: '',
    size: 2048
  };
  assert.deepEqual(decodeUnarchiveSelectionResponse({cancelled: false, items: [item]}), {
    cancelled: false,
    items: [item]
  });
  rejects(() => decodeUnarchiveSelectionResponse({cancelled: false, items: [{...item, size: '2048'}]}));
});

test('evidence existence accepts the missing and present branches', () => {
  assert.deepEqual(decodeEvidenceExistsResponse({exists: false}), {exists: false});
  assert.deepEqual(decodeEvidenceExistsResponse({exists: true, size: 10, lastModifiedUnixMs: 1765000000000}), {
    exists: true
  });
  rejects(() => decodeEvidenceExistsResponse({found: true}));
});

test('path mutation replies for archive, rework, organize, normalize and compress', () => {
  const archive = decodePathMutationResponse('archived', 'Evidence archive');
  assert.equal(
    archive({archived: 'Organizations/ABC/ABC Archive/2026-12-15/a.pdf'}).path,
    'Organizations/ABC/ABC Archive/2026-12-15/a.pdf'
  );
  assert.equal(archive({archived: 'x/a.pdf', alreadyCompleted: true}).path, 'x/a.pdf');
  const rework = decodePathMutationResponse('reworked', 'Evidence rework');
  assert.equal(
    rework({reworked: 'r/a.pdf', extracted: true, sourceRemoved: false, sourcePreserved: true}).path,
    'r/a.pdf'
  );
  assert.equal(
    rework({reworked: 'r/a.pdf', extracted: false, sourceRemoved: false, alreadyCompleted: true}).path,
    'r/a.pdf'
  );
  const organize = decodePathMutationResponse('organized', 'Evidence organization');
  assert.deepEqual(organize({organized: 'a/b.pdf', collision: true, existing: 'a/c.pdf'}), {
    path: 'a/b.pdf',
    collision: true,
    existing: 'a/c.pdf',
    missing: undefined,
    queued: undefined,
    cancelled: undefined,
    unrecorded: undefined,
    sha256: undefined
  });
  const renamed = decodePathMutationResponse('renamed', 'Evidence filename normalization');
  assert.equal(renamed({renamed: 'a/b.pdf', alreadyCompleted: true}).path, 'a/b.pdf');
  const compress = decodePathMutationResponse('compressed', 'Evidence compression');
  assert.equal(compress({compressed: 'a/b.pdf.zip', sourceRemoved: true, sourcePreserved: false}).path, 'a/b.pdf.zip');
  rejects(() => archive({path: 'a/b.pdf'}));
});

test('a relabel gives its hash as text, which does not make the answer unreadable', () => {
  // RelabelInLedger and RelabelEvidence (PortableShareMovesRelabel.cs, PortableStorage.cs) answer in these shapes.
  const relabel = decodePathMutationResponse('path', 'Evidence reassignment'),
    sha256 = 'a'.repeat(64);
  const queued = relabel({sha256, queued: true, path: 'a/b.pdf', filename: 'b.pdf', legacyHash: true});
  assert.equal(queued.path, 'a/b.pdf');
  assert.equal(queued.queued, true);
  assert.equal(relabel({path: 'a/b.pdf', filename: 'b.pdf', sha256}).path, 'a/b.pdf');
  assert.equal(relabel({sha256, cancelled: true, path: 'a/b.pdf', filename: 'b.pdf'}).cancelled, true);
  assert.equal(relabel({sha256, collision: true, existing: 'a/c.pdf', path: 'a/b.pdf'}).existing, 'a/c.pdf');
  const renamed = decodePathMutationResponse('renamed', 'Evidence filename normalization');
  assert.deepEqual(renamed({renamed: 'a/b.pdf', queued: true, sha256: [sha256]}).sha256, [sha256]);
  rejects(() => renamed({renamed: 'a/b.pdf', sha256}));
});

test('active evidence recovery accepts restored and error entries', () => {
  const sample = {
    restored: [
      {userId: 'u1', kind: 'Training', filename: 'a.pdf', source: 'A/a.pdf', path: 'B/a.pdf', alreadyActive: true},
      {userId: 'u2', kind: 'SAAR', filename: 'b.pdf', source: 'A/b.pdf', path: 'B/b.pdf', alreadyActive: false},
      {
        userId: 'u3',
        kind: 'SAAR',
        filename: 'c.pdf',
        source: 'A/c.pdf',
        path: 'B/c.pdf',
        alreadyActive: false,
        queued: true
      }
    ],
    errors: [{userId: '', filename: '', message: 'An Archive candidate could not be hashed: denied'}],
    checked: 3
  };
  assert.deepEqual(decodeActiveEvidenceRecoveryResponse(sample), sample);
  rejects(() => decodeActiveEvidenceRecoveryResponse({...sample, checked: undefined}));
  rejects(() => decodeActiveEvidenceRecoveryResponse({...sample, restored: [{...sample.restored[2], queued: 'yes'}]}));
});

const retention = {
  moved: [
    {source: 'O/a.txt', archived: 'O/REWORK_a.txt', bucket: 'Unaccepted File Format', evidenceDate: 'Not Applicable'},
    {source: 'O/b.pdf', archived: 'O/O Archive/Superseded/b.pdf', bucket: 'Superseded', evidenceDate: '2019-01-01'}
  ],
  compressed: [],
  deleted: [],
  preserved: [{source: 'O/INCOMPLETE_c.pdf', sha256: hash, reason: 'Operator-marked', auditRecorded: true}],
  errors: [{path: 'O/d.pdf', message: 'Rework extraction failed: bad zip'}],
  scanned: 4,
  skippedSaar: 1,
  current: 2,
  undated: 0,
  dailyFullSweep: false,
  unchangedSkipped: 7
};

test('archive preflight accepts every list and the optional fields', () => {
  assert.deepEqual(decodeReworkRetentionResponse(retention), retention);
  const required = {...retention, dailyFullSweep: undefined, unchangedSkipped: undefined};
  assert.equal(decodeReworkRetentionResponse(required).dailyFullSweep, undefined);
  rejects(() => decodeReworkRetentionResponse({...retention, moved: [{source: 'a'}]}));
  const queued = {...retention, moved: retention.moved.map(item => ({...item, queued: true}))};
  assert.deepEqual(decodeReworkRetentionResponse(queued), queued, 'a move that waits for Commit');
  rejects(() => decodeReworkRetentionResponse({...retention, moved: [{...retention.moved[0], queued: 'yes'}]}));
});

test('Sync pipeline decodes retention and passes the scan and diagnostics through', () => {
  const scan = {items: [], runId: 'r1'},
    diagnostics = {totalDurationMs: 12, scope: 'system', singlePassReused: true};
  const decoded = decodeSyncPipelineResponse({retention, scan, diagnostics});
  assert.deepEqual(decoded.retention, retention);
  assert.equal(decoded.scan, scan);
  assert.deepEqual(decoded.diagnostics, diagnostics);
  assert.throws(
    () => decodeSyncPipelineResponse({retention: {...retention, errors: undefined}, scan}),
    /Archive preflight returned invalid data at \$\.retention\.errors/
  );
});

test('report storage requires its SHA-256 receipt', () => {
  const receipt = {filename: 'Report.pdf', saved: '2026-12-15T10:00:00.0000000Z', sha256: hash};
  assert.deepEqual(decodeComplianceReportReceipt(receipt), receipt);
  rejects(() => decodeComplianceReportReceipt({...receipt, sha256: 'nope'}));
});

test('evidence locations accept scanned, recorded and unreadable entries', () => {
  const sample = {
    items: [
      {name: 'a.pdf', path: 'O/T/a.pdf', size: 10, lastModifiedUnixMs: 1765000000000},
      {name: 'b.pdf', path: 'O/T/b.pdf', recorded: true},
      {name: 'c.pdf', path: 'O/T/c.pdf', error: 'File metadata could not be read after network-aware retries: busy'},
      {name: 'old.pdf', path: 'O/T/old.pdf', size: 0, lastModifiedUnixMs: -11644473600000}
    ],
    skippedZips: 1,
    skippedArchives: 2
  };
  const decoded = decodeEvidenceLocationsResponse(sample);
  assert.equal(decoded.items?.length, 4);
  assert.ok(decoded.items);
  assert.equal(elementAt(decoded.items, 1).size, undefined);
  assert.equal(elementAt(decoded.items, 2).error?.startsWith('File metadata'), true);
  assert.equal(decoded.skippedArchives, 2);
  rejects(() => decodeEvidenceLocationsResponse({items: [{name: 'a.pdf'}]}));
});

test('backup listing accepts valid and invalid snapshots', () => {
  const sample = [
    {filename: 'snap-1.json', created: '2026-12-01T00:00:00Z', systemName: 'Alpha', userCount: 4, valid: true},
    {filename: 'snap-0.json', valid: false, error: 'The snapshot belongs to a different information system.'}
  ];
  assert.deepEqual(decodeRestoreCandidates(sample), [
    {...sample[0], error: undefined},
    {...sample[1], created: undefined, systemName: undefined, userCount: undefined}
  ]);
  assert.deepEqual(decodeRestoreCandidates([]), []);
  rejects(() => decodeRestoreCandidates({backups: sample}));
});

test('restore drill requires a non-destructive result', () => {
  const sample = {
    healthy: true,
    filename: 'snap-1.json',
    created: '2026-12-01T00:00:00Z',
    systemName: 'Alpha',
    userCount: 4,
    contentHash: hash,
    testedAtUtc: '2026-12-15T10:00:00.0000000Z',
    nonDestructive: true
  };
  assert.deepEqual(decodeRestoreDrillResponse(sample), sample);
  rejects(() => decodeRestoreDrillResponse({...sample, nonDestructive: false}));
  rejects(() => decodeRestoreDrillResponse({...sample, userCount: '4'}));
});

test('audit view accepts entries and the null timestamps of an empty log', () => {
  const entry = {
    version: 1,
    sequence: 1,
    timestampUtc: '2026-12-15T10:00:00.0000000Z',
    actor: 'Jane Doe (DOMAIN\\jdoe)',
    action: 'OPEN SESSION',
    previousHash: '0'.repeat(64),
    entryHash: hash
  };
  const sample = {
    healthy: true,
    entries: 1,
    files: 1,
    legacyFiles: 0,
    firstTimestamp: entry.timestampUtc,
    lastTimestamp: entry.timestampUtc,
    headHash: hash,
    anchorHash: hash,
    anchoredEntries: 1,
    anchorAlgorithm: 'RSA-SHA256',
    recent: [entry]
  };
  const decoded = decodeAuditViewResponse(sample);
  assert.deepEqual(decoded.recent, [entry]);
  assert.equal(decoded.firstTimestamp, entry.timestampUtc);
  const empty = decodeAuditViewResponse({...sample, entries: 0, firstTimestamp: null, lastTimestamp: null, recent: []});
  // An empty log keeps null (as the old cast did), so the audit-anchor receipt bytes do not change.
  assert.equal(empty.firstTimestamp, null);
  assert.equal(empty.lastTimestamp, null);
  const absent = decodeAuditViewResponse({...sample, firstTimestamp: undefined, lastTimestamp: undefined});
  assert.equal(absent.firstTimestamp, undefined);
  rejects(() => decodeAuditViewResponse({...sample, firstTimestamp: 5}));
  rejects(() => decodeAuditViewResponse({...sample, recent: [{...entry, version: 2}]}));
});

test('audit anchor receipt from an empty portable log is byte-identical to the pre-decoder cast', async () => {
  const raw = {
      healthy: true,
      entries: 0,
      files: 0,
      legacyFiles: 0,
      firstTimestamp: null,
      lastTimestamp: null,
      headHash: hash,
      recent: []
    },
    cast: {entries: number; files: number; firstTimestamp: null; lastTimestamp: null; headHash: string} = raw,
    decoded = decodeAuditViewResponse(raw),
    common = {
      generatedAtUtc: '2026-12-15T00:00:00.000Z',
      operator: 'Operator',
      applicationVersion: '1.0.0',
      ruleSetVersion: 'rules',
      system: {id: 'sys', name: 'System'}
    },
    pick = (view: typeof cast | typeof decoded) => ({
      entries: view.entries,
      files: view.files,
      firstTimestamp: view.firstTimestamp,
      lastTimestamp: view.lastTimestamp,
      headHash: view.headHash
    }),
    before = await createAuditAnchorReceipt({...common, audit: pick(cast)}),
    after = await createAuditAnchorReceipt({...common, audit: pick(decoded)});
  assert.equal(JSON.stringify(after), JSON.stringify(before));
  assert.match(JSON.stringify(after.record), /"firstTimestamp":null,"lastTimestamp":null/);
});

test('records save accepts the local-copy reply', () => {
  const sample = {
    saved: '2026-12-15T10:00:00.0000000Z',
    backup: '2026-12-15T09:00:00.0000000Z',
    snapshotCreated: false,
    backupPending: true,
    unchanged: false,
    stateHash: hash,
    localWorkspace: true,
    workspacePath: 'C:\\Users\\x\\AppData\\Local\\RAPTOR',
    sharedCommitPending: true
  };
  assert.deepEqual(decodeStateCommitResponse(sample), {saved: sample.saved, backup: sample.backup, unchanged: false});
  rejects(() => decodeStateCommitResponse({unchanged: true}));
});

test('operator profile and session user replies', () => {
  const sample = {user: 'DOMAIN\\jdoe', fullName: 'Jane Doe', actor: 'Jane Doe (DOMAIN\\jdoe)', profileRequired: false};
  assert.deepEqual(decodeOperatorProfileResponse(sample), {
    user: sample.user,
    fullName: sample.fullName,
    actor: sample.actor
  });
  rejects(() => decodeOperatorProfileResponse({...sample, actor: null}));
  assert.deepEqual(decodeSessionUserResponse({...sample, fullName: '', profileRequired: true}), {
    user: sample.user,
    fullName: ''
  });
  rejects(() => decodeSessionUserResponse({user: 7}));
});

test('launcher shutdown control reads the shutdown fields only', () => {
  const sample = {
    shutdownRequested: true,
    reason: 'idle',
    backupClean: false,
    shutdownFinalizationActive: false,
    shutdownFinalizationComplete: false,
    activeStorageRequests: 0,
    longOperationActive: false,
    activeOperation: ''
  };
  assert.deepEqual(decodeLauncherShutdownControl(sample), {shutdownRequested: true, reason: 'idle'});
  rejects(() => decodeLauncherShutdownControl({shutdownRequested: 'yes'}));
});

test('error report receipt and Sync checkpoint envelope', () => {
  assert.deepEqual(
    decodeErrorReportReceipt({saved: 'System/Error Reports/error-report-2026-12-15.txt', localFallback: false}),
    {
      saved: 'System/Error Reports/error-report-2026-12-15.txt'
    }
  );
  assert.deepEqual(
    decodeErrorReportReceipt({saved: 'Protected Local Copy/System/Error Reports/x.txt', localFallback: true}).saved,
    'Protected Local Copy/System/Error Reports/x.txt'
  );
  rejects(() => decodeErrorReportReceipt({saved: 1}));
  assert.deepEqual(decodeSyncJobEnvelope({checkpoint: null}), {checkpoint: null});
  assert.deepEqual(decodeSyncJobEnvelope({checkpoint: {stage: 'scan'}}), {checkpoint: {stage: 'scan'}});
  rejects(() => decodeSyncJobEnvelope(null));
});

test('decodeJsonResponse applies the larger cap for serializer-sized replies', async () => {
  const body = JSON.stringify({retention, scan: {}, diagnostics: {}});
  const decoded = await decodeJsonResponse(
    new Response(body),
    'Sync pipeline',
    decodeSyncPipelineResponse,
    launcherSerializerByteLimit
  );
  assert.equal(decoded.retention.scanned, 4);
  assert.equal(launcherSerializerByteLimit > 100 * 1024 * 1024, true);
  await assert.rejects(
    decodeJsonResponse(new Response('{"retention":"x"}'), 'Sync pipeline', decodeSyncPipelineResponse),
    RuntimeDecodeError
  );
});

test('each launcher reply site decodes at the boundary', () => {
  const sites: [string, string[]][] = [
    [
      'app/components/EvidenceUnarchiveModal.tsx',
      ["decodeJsonResponse(response,'Unarchive selection',decodeUnarchiveSelectionResponse)"]
    ],
    [
      'app/evidence-storage.ts',
      [
        "decodeJsonResponse(response,'Evidence archive',decodeArchiveResult)",
        "'Archived evidence verification',decodeEvidenceExistsResponse)",
        "'Active evidence recovery',decodeActiveEvidenceRecoveryResponse,launcherSerializerByteLimit)",
        "decodePathMutationResponse('reworked','Evidence rework')",
        "decodeJsonResponse(response,'Archive preflight',decodeReworkRetentionResponse,launcherSerializerByteLimit)",
        "decodePathMutationResponse('organized','Evidence organization')",
        "decodePathMutationResponse('renamed','Evidence filename normalization')",
        "decodePathMutationResponse('compressed','Evidence compression')",
        "decodeJsonResponse(response,'Report storage',decodeComplianceReportReceipt)",
        "decodeJsonResponse(response,'Evidence locations',decodeEvidenceLocationsResponse,launcherSerializerByteLimit)"
      ]
    ],
    [
      'app/page.tsx',
      [
        "decodeJsonResponse(response,'Operator profile',decodeOperatorProfileResponse)",
        "decodeJsonResponse(commitResponse,'Records save',decodeStateCommitResponse)",
        "decodeJsonResponse(response,'Sync pipeline',decodeSyncPipelineResponse,launcherSerializerByteLimit)",
        "decodeJsonResponse(response,'Backup listing',decodeRestoreCandidates)",
        "decodeJsonResponse(response,'Restore drill',decodeRestoreDrillResponse)",
        "decodeJsonResponse(response,'Audit log view',decodeAuditViewResponse)"
      ]
    ],
    [
      'app/application/error-report-delivery.ts',
      ["decodeJsonResponse(response,'Error report',decodeErrorReportReceipt)"]
    ],
    ['app/system-storage.ts', ["decodeJsonResponse(response,'Sync checkpoint',decodeSyncJobEnvelope)"]],
    [
      'portable/src/main.tsx',
      [
        "decodeJsonResponse(response,'Launcher shutdown control',decodeLauncherShutdownControl)",
        "decodeJsonResponse(response,'Session user',decodeSessionUserResponse)"
      ]
    ]
  ];
  for (const [path, pins] of sites) {
    const source = read(path);
    for (const pin of pins) assert.ok(source.includes(pin), `${path} should contain ${pin}`);
    assert.doesNotMatch(source, launcherReplyCast, `${path} still casts a launcher reply`);
  }
});
