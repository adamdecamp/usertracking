import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  decodeTrainingCompletions,
  isDateRecordedKind,
  newestTrainingCompletion,
  withTrainingCompletion,
  type TrainingCompletion
} from '../app/domain/training-completions.ts';
import {daysUntilDueFor, evidenceDateFor, statusFor} from '../app/user-status-utils.ts';
import {currentManifestVersion, migrateManifestPayload, rollbackManifestV13ToV12} from '../app/data-migrations.ts';
import {individualNotificationBody, notificationBody} from '../app/notification-utils.ts';
import {organizationNoticeEmail} from '../app/application/organization-notice.ts';
import {csvRows} from '../app/csv-utils.ts';
import {organizationStatusPayload} from '../app/application/organization-share-email.ts';
import {createOrganizationStatusPackage, parseOrganizationStatusPackage} from '../app/organization-status-package.ts';
import {offlineSnapshotRecords} from '../app/application/offline-snapshot.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';

const completion = (completedOn: string, id = completedOn): TrainingCompletion => ({
    id,
    kind: 'DTA Training',
    completedOn,
    recordedAt: '2026-12-09T15:00:00.000Z',
    recordedBy: 'Synthetic Operator'
  }),
  system: SystemRecord = {id: 's1', name: 'Synthetic System', type: 'Test', organization: 'GOV', archived: false},
  dtaUser = (overrides: Partial<UserRecord> = {}): UserRecord => ({
    id: 'u1',
    systemId: 's1',
    organization: 'LM',
    affiliatedOrganizations: [],
    last: 'Lindqvist',
    first: 'Sofia',
    middle: '',
    email: 'sofia.lindqvist@example.test',
    disabled: false,
    roles: ['Privileged'],
    privilegedUsernames: [],
    privilegedTypes: ['S-DTA'],
    artifacts: [],
    changes: [],
    ...overrides
  }),
  asOf = new Date('2026-12-09T12:00:00Z');

test('only DTA Training is recorded by date', () => {
  assert.equal(isDateRecordedKind('DTA Training'), true);
  for (const kind of ['SAAR', 'DoD Cyber Cert', 'Privileged User Training Cert', '8140 Cert Memo'])
    assert.equal(isDateRecordedKind(kind), false);
});

test('stored completions decode only when every entry is valid', () => {
  assert.deepEqual(decodeTrainingCompletions([completion('2026-03-01')]), [completion('2026-03-01')]);
  assert.deepEqual(decodeTrainingCompletions([]), []);
  for (const bad of [
    'x',
    [completion('2026-02-30')],
    [completion('1999-12-31')],
    [{...completion('2026-03-01'), kind: 'DoD Cyber Cert'}],
    [{...completion('2026-03-01'), note: 'extra'}],
    [completion('2026-03-01', 'a'), completion('2025-03-01', 'a')],
    [{...completion('2026-03-01'), recordedBy: 'line\nbreak'}],
    Array.from({length: 101}, (_, index) => completion('2026-03-01', `id${index}`))
  ])
    assert.equal(decodeTrainingCompletions(bad), undefined);
});

test('the newest recorded date decides DTA Training; files never count', () => {
  const withFileOnly = dtaUser({
    artifacts: [{kind: 'DTA Training', filename: 'Lindqvist_Sofia_(LM)_DTA_Training_01MAR2026.pdf'}]
  });
  assert.equal(statusFor(withFileOnly, 'DTA Training', asOf), 'Missing');
  assert.equal(evidenceDateFor(withFileOnly, 'DTA Training', asOf), undefined);

  const recorded = dtaUser({trainingCompletions: [completion('2025-01-15'), completion('2026-03-01')]});
  assert.equal(statusFor(recorded, 'DTA Training', asOf), 'Current');
  assert.equal(evidenceDateFor(recorded, 'DTA Training', asOf)?.toISOString().slice(0, 10), '2026-03-01');
  assert.equal(statusFor(dtaUser({trainingCompletions: [completion('2025-11-01')]}), 'DTA Training', asOf), 'Overdue');
  assert.equal(
    daysUntilDueFor(dtaUser({trainingCompletions: [completion('2025-12-20')]}), 'DTA Training', asOf) !== undefined,
    true,
    'a completion just under a year old is due within 30 days'
  );
  // A mistyped future date never counts.
  assert.equal(statusFor(dtaUser({trainingCompletions: [completion('2027-06-01')]}), 'DTA Training', asOf), 'Missing');
  assert.equal(
    newestTrainingCompletion([completion('2027-06-01'), completion('2026-01-01')], 'DTA Training', asOf)?.completedOn,
    '2026-01-01'
  );
  // Other requirements are still decided by files.
  assert.equal(
    statusFor(
      dtaUser({artifacts: [{kind: 'DoD Cyber Cert', filename: 'Lindqvist_Sofia_(LM)_DoD_Cyber_Cert_01MAR2026.pdf'}]}),
      'DoD Cyber Cert',
      asOf
    ),
    'Current'
  );
});

test('new completions are kept in date order, newest 100', () => {
  const many = Array.from({length: 100}, (_, index) =>
      completion(`2025-01-${String((index % 28) + 1).padStart(2, '0')}`, `id${index}`)
    ),
    added = withTrainingCompletion(many, completion('2026-03-01', 'new'));
  assert.equal(added.length, 100);
  assert.equal(elementAt(added, added.length - 1).id, 'new');
  assert.deepEqual(
    withTrainingCompletion([completion('2026-03-01', 'b')], completion('2025-03-01', 'a')).map(item => item.id),
    ['a', 'b']
  );
});

test('manifest v13 keeps completions; rolling back refuses while any are recorded', () => {
  assert.equal(currentManifestVersion, 14);
  const v12 = {
    version: 12,
    systems: [],
    users: [{id: 'u1'}],
    recognitionAliases: [],
    minimumApplicationVersion: '1.0.0',
    lastWriterVersion: '1.6.0'
  };
  assert.equal(migrateManifestPayload(v12)?.version, currentManifestVersion);
  assert.deepEqual(rollbackManifestV13ToV12({version: 13, users: [{id: 'u1', trainingCompletions: []}]}), {
    version: 12,
    users: [{id: 'u1'}]
  });
  assert.equal(
    rollbackManifestV13ToV12({version: 13, users: [{id: 'u1', trainingCompletions: [completion('2026-03-01')]}]}),
    undefined
  );
  assert.equal(rollbackManifestV13ToV12({version: 12, users: []}), undefined);
  const service = readSource(new URL('../app/application/manifest-service.ts', import.meta.url), 'utf8');
  assert.match(service, /decodeTrainingCompletions\(u\.trainingCompletions\)/);
  assert.match(service, /\.\.\.\(trainingCompletions\?\.length\?\{trainingCompletions\}:\{\}\)/);
});

test('notices ask for the DTA Training completion date, not a certificate file', () => {
  const single = notificationBody('Missing', 'DTA Training');
  assert.match(single, /reply with the date you completed DTA Training\. No certificate file is needed/);
  assert.doesNotMatch(single, /REQUIRED FILE NAME|DTA_Training_DDMMMYYYY/);

  const mixed = individualNotificationBody([
    {state: 'Missing', requirement: 'DTA Training'},
    {state: 'Overdue', requirement: 'DoD Cyber Cert'}
  ]);
  assert.match(mixed, /DTA Training: once complete, reply with the date you completed it\./);
  assert.match(mixed, /IMPORTANT — REQUIRED FILE NAMES\n\nDoD Cyber Cert\n/);
  assert.doesNotMatch(mixed, /DTA_Training_DDMMMYYYY/);

  const dateOnly = individualNotificationBody([{state: 'Overdue', requirement: 'DTA Training'}]);
  assert.doesNotMatch(dateOnly, /REQUIRED FILE NAMES|filename standards/);

  const organization = organizationNoticeEmail(
    {
      system,
      organization: 'LM',
      groupEmails: ['lm-accounts@example.test'],
      entries: [{user: dtaUser(), issues: [{state: 'Missing', requirement: 'DTA Training'}]}],
      operator: 'Synthetic Operator',
      generatedAt: asOf,
      noticeId: 'abcd1234'
    },
    []
  ).body;
  assert.match(organization, /DTA Training: no file is needed\. Send the date each user completed it/);
  assert.doesNotMatch(organization, /REQUIRED FILE NAMES|using the file names below/);
});

test('the compliance spreadsheet shows the recorded completion date', () => {
  const csv = csvRows([dtaUser({trainingCompletions: [completion('2026-03-01')]})], [system], ['DTA Training']);
  assert.match(csv, /Completed 2026-03-01 \(recorded by date\)/);
});

test('organization snapshots carry recorded dates so shared copies show the same status', async () => {
  const user = dtaUser({trainingCompletions: [completion('2026-03-01')]}),
    payload = organizationStatusPayload(system, [user], 'LM', asOf);
  assert.deepEqual(elementAt(payload.users, 0).trainingCompletions, [
    {kind: 'DTA Training', completedOn: '2026-03-01'}
  ]);
  const parsed = await parseOrganizationStatusPackage(JSON.stringify(await createOrganizationStatusPackage(payload))),
    offline = elementAt(offlineSnapshotRecords(parsed.payload).users, 0);
  assert.equal(statusFor(offline, 'DTA Training', asOf), 'Current');
  assert.equal(
    statusFor(
      elementAt(offlineSnapshotRecords(organizationStatusPayload(system, [dtaUser()], 'LM', asOf)).users, 0),
      'DTA Training',
      asOf
    ),
    'Missing'
  );
});

test('the User Record records DTA Training by date, audited, in place of the file picker', () => {
  const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8'),
    entry = readSource(new URL('../app/components/TrainingCompletionEntry.tsx', import.meta.url), 'utf8');
  assert.match(modal, /\{dated&&<tr className="requirement-detail"><td colSpan=\{4\}><TrainingCompletionEntry/);
  assert.match(modal, /RECORD TRAINING COMPLETION:/);
  assert.match(modal, /disabled=\{systemArchived\|\|saving\}/);
  assert.match(modal, /allReactivationEvidenceSelected=newRequired\.every\(evidenceReady\)/);
  assert.match(entry, /max=\{today\}/);
  assert.match(entry, /files do not count toward it/);
  const launcher = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  assert.match(launcher, /ValidateUserTrainingCompletions\(user\);/);
  assert.match(launcher, /version != 14/);
});

test('Add User asks for no DTA Training file, and next steps ask for a date', async () => {
  const addUser = readSource(new URL('../app/components/AddUser.tsx', import.meta.url), 'utf8'),
    modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.match(addUser, /fileKinds=required\.filter\(kind=>!isDateRecordedKind\(kind\)\)/);
  assert.match(addUser, /requiredKinds:fileKinds/);
  // Every file kind gets a picker: the SAAR first, then the others.
  assert.match(addUser, /\{fileKinds\.filter\(kind=>kind==='SAAR'\)\.map\(kind=>\(?<EvidenceFilePicker/);
  assert.match(addUser, /\{fileKinds\.filter\(kind=>kind!=='SAAR'\)\.map\(kind=>\(?<EvidenceFilePicker/);
  assert.match(modal, /locked=\{modify\|\|statusChange\}/);
  const {userNextSteps} = await import('../app/application/user-next-steps.ts'),
    missing = userNextSteps(dtaUser(), asOf).steps.join('\n'),
    overdue = userNextSteps(dtaUser({trainingCompletions: [completion('2025-01-01')]}), asOf).steps.join('\n');
  assert.match(missing, /DTA Training: missing\. Ask the user when they completed it, then record the date\./);
  assert.match(overdue, /DTA Training: overdue .*Ask the user to retake it, then record the new completion date\./);
});
