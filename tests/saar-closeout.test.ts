import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {
  closeSaarRequest,
  completedSaarCopy,
  completedSaarHandoffName,
  saarCloseOutEvidence
} from '../app/application/saar-closeout.ts';
import {
  createSaarRequest,
  decodeSaarRequests,
  type SaarRequest,
  type SaarRequestCopy
} from '../app/domain/saar-requests.ts';
import type {Artifact, UserRecord} from '../app/domain/tracker-models.ts';
import {canonicalManualEvidenceFilename, validateNewUserSaarFilename} from '../app/filename-utils.ts';

const actor = 'Synthetic Operator',
  started = '2026-12-01T15:00:00.000Z',
  completedAt = '2026-12-05T10:00:00.000Z';
const copy = (
  filename: string,
  received: string,
  signed: SaarRequestCopy['signedStages'],
  extra: Partial<SaarRequestCopy> = {}
): SaarRequestCopy => ({filename, sha256: 'a'.repeat(64), received, receivedBy: actor, signedStages: signed, ...extra});
const base = createSaarRequest(
  {
    person: {
      last: 'Rivera',
      first: 'Ana',
      middle: '',
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      designation: 'CIV'
    },
    accountType: 'General',
    privilegedTypes: [],
    justification: 'Lab access.'
  },
  {id: 'req-1', now: started, actor}
);
const complete: SaarRequest = {
  ...base,
  stage: 'complete',
  stageSince: completedAt,
  copies: [
    copy('01.pdf', started, ['requester', 'supervisor']),
    copy('02.pdf', completedAt, ['requester', 'supervisor', 'informationOwner', 'isso', 'accountCreated'])
  ]
};
const saar = (filename: string, storedAt: string): Artifact => ({
  kind: 'SAAR',
  filename,
  sha256: 'b'.repeat(64),
  path: `Organizations/Example Org/SAAR/${filename}`,
  storedAt,
  source: 'Manual Add'
});
const user = (artifacts: Artifact[], extra: Partial<UserRecord> = {}): UserRecord => ({
  id: 'u-1',
  systemId: 'sys',
  organization: 'Example Org',
  affiliatedOrganizations: [],
  last: 'Rivera',
  first: 'Ana',
  middle: '',
  email: 'ana.rivera@example.test',
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts,
  changes: [],
  exceptions: [],
  extractionProvenance: {},
  ...extra
});

test('the completed copy is the one with Part IV signed', () => {
  assert.equal(completedSaarCopy(complete)?.filename, '02.pdf');
  assert.equal(completedSaarCopy(base), undefined);
});

test('the completed SAAR goes to Add User under the Document Renamer name, dated the way Sync dates a SAAR', () => {
  const past: SaarRequest = {
    ...complete,
    created: '2026-10-01T15:00:00.000Z',
    copies: complete.copies.map(item => ({...item, received: '2026-11-05T10:00:00.000Z'}))
  };
  const name = completedSaarHandoffName(past, {
    createdDate: '2026-11-04',
    createdBySigned: true,
    requestDate: '2026-10-20'
  });
  assert.match(name, /^Rivera_Ana_\(Example[ _]Org\)_GEN_SAAR_04NOV2026\.pdf$/, 'the signed Part IV date first');
  assert.match(
    completedSaarHandoffName(past, {createdDate: '2026-11-04', createdBySigned: false, requestDate: '2026-10-20'}),
    /_GEN_SAAR_20OCT2026\.pdf$/,
    'then the request date'
  );
  assert.match(completedSaarHandoffName(past), /_GEN_SAAR_05NOV2026\.pdf$/, 'then the day the completed copy came in');
  assert.match(
    completedSaarHandoffName(
      {...past, accountType: 'Privileged', privilegedTypes: ['Domain Admin']},
      {requestDate: '2026-10-20'}
    ),
    /_PRIV_DOMAIN-ADMIN_SAAR_20OCT2026\.pdf$/
  );
  // Every privileged type an operator can type reads back as Privileged with that type, so Add User opens the user as
  // Privileged instead of General with a GEN_SAAR name.
  const handoffCases: [typed: string, expected: string][] = [
    ['SA', 'SA'],
    ['sdta', 'S-DTA'],
    ['Domain Admin', 'DOMAIN-ADMIN'],
    ['Domain_Admin', 'DOMAIN-ADMIN'],
    ['SA.ADMIN', 'SA-ADMIN'],
    ['Tier 1', 'TIER-1'],
    ['A&B', 'A-B']
  ];
  for (const [typed, expected] of handoffCases) {
    const privileged = completedSaarHandoffName(
        {...past, accountType: 'Privileged', privilegedTypes: [typed]},
        {requestDate: '2026-10-20'}
      ),
      read = validateNewUserSaarFilename(privileged);
    assert.ok(read.valid, `${typed}: ${privileged}`);
    if (read.valid) {
      assert.equal(read.role, 'Privileged', typed);
      assert.deepEqual(read.privilegedTypes, [expected], typed);
    }
  }
  const validation = validateNewUserSaarFilename(name);
  assert.equal(validation.valid, true, 'Add User reads the name, organization, account type and date from it');
  assert.ok(
    canonicalManualEvidenceFilename({
      filename: name,
      kind: 'SAAR',
      last: 'Rivera',
      first: 'Ana',
      organization: 'Example Org',
      role: 'GEN'
    }),
    'and can name the stored evidence'
  );
});

test('close-out finds the SAAR filed after the completed copy arrived, and nothing before it is filed', () => {
  assert.equal(
    saarCloseOutEvidence(complete, [user([saar('OLD_SAAR.pdf', '2026-11-01T00:00:00.000Z')])], 'sys'),
    undefined,
    'an earlier SAAR never closes the request'
  );
  assert.equal(
    saarCloseOutEvidence(complete, [], 'sys'),
    undefined,
    'a new person has no user until Add User files the SAAR'
  );
  const filed = saarCloseOutEvidence(
    complete,
    [
      user([
        saar('OLD_SAAR.pdf', '2026-11-01T00:00:00.000Z'),
        saar('A.pdf', '2026-12-05T11:00:00.000Z'),
        saar('B.pdf', '2026-12-05T12:00:00.000Z'),
        {...saar('UA.pdf', '2026-12-06T00:00:00.000Z'), kind: 'User Agreement'}
      ])
    ],
    'sys'
  );
  assert.equal(filed?.artifact.filename, 'B.pdf', 'the newest SAAR filed since');
  assert.equal(filed?.user.id, 'u-1');
  assert.equal(
    saarCloseOutEvidence({...complete, stage: 'isso'}, [user([saar('B.pdf', '2026-12-05T12:00:00.000Z')])], 'sys'),
    undefined,
    'only a complete request closes'
  );
  assert.equal(
    saarCloseOutEvidence(complete, [user([saar('B.pdf', '2026-12-05T12:00:00.000Z')], {systemId: 'other'})], 'sys'),
    undefined
  );
});

test('an ingested SAAR is found by the evidence name the link recorded', () => {
  const ingested: SaarRequest = {
    ...complete,
    userId: 'u-1',
    copies: [copy('01.pdf', completedAt, ['requester', 'accountCreated'], {evidence: 'Rivera_Ana_GEN_SAAR.pdf'})]
  };
  assert.equal(
    saarCloseOutEvidence(
      ingested,
      [
        user([
          saar('rivera_ana_gen_saar.pdf', '2026-12-05T09:00:00.000Z'),
          saar('Other.pdf', '2026-12-06T00:00:00.000Z')
        ])
      ],
      'sys'
    )?.artifact.filename,
    'rivera_ana_gen_saar.pdf'
  );
  assert.equal(
    saarCloseOutEvidence(ingested, [user([saar('Other.pdf', '2026-12-06T00:00:00.000Z')])], 'sys'),
    undefined,
    'a removed evidence file is not replaced by a guess'
  );
});

test('closing records the filed SAAR and the user, and still decodes', () => {
  const evidence = saarCloseOutEvidence(
    complete,
    [user([saar('Rivera_Ana_(Example Org)_GEN_SAAR_05DEC2026.pdf', '2026-12-05T12:00:00.000Z')])],
    'sys'
  )!;
  const result = closeSaarRequest(complete, evidence, {now: '2026-12-06T00:00:00.000Z', actor});
  assert.deepEqual(
    {
      status: result.request.status,
      ended: result.request.ended,
      endedBy: result.request.endedBy,
      closedArtifact: result.request.closedArtifact,
      userId: result.request.userId
    },
    {
      status: 'closed',
      ended: '2026-12-06T00:00:00.000Z',
      endedBy: actor,
      closedArtifact: 'Rivera_Ana_(Example Org)_GEN_SAAR_05DEC2026.pdf',
      userId: 'u-1'
    }
  );
  assert.match(
    result.audit,
    /^SAAR REQUEST CLOSED: Rivera, Ana \(Example Org\); filed as Rivera_Ana_\(Example Org\)_GEN_SAAR_05DEC2026\.pdf; SHA-256 b{64}; user Rivera, Ana; 2 copies in System\\SAAR In Progress\\req-1 to be removed$/
  );
  assert.deepEqual(decodeSaarRequests([result.request]), [result.request]);
  assert.throws(
    () => closeSaarRequest(result.request, evidence, {now: started, actor}),
    /Only an open SAAR request with Part IV signed/
  );
  assert.throws(
    () => closeSaarRequest({...complete, stage: 'accountCreated'}, evidence, {now: started, actor}),
    /Only an open SAAR request with Part IV signed/
  );
});

test('Full Access files the completed SAAR through Add User or the user update, then closes out', () => {
  const list = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8'),
    panel = readSource(new URL('../app/components/SaarRequestPanel.tsx', import.meta.url), 'utf8'),
    page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    add = readSource(new URL('../app/components/AddUser.tsx', import.meta.url), 'utf8'),
    modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  // The selected request's next step: Close Out once the SAAR is filed, otherwise file it on the user record.
  assert.match(
    list,
    /next=\{saarNextStep\(selected,\{filed:!!saarCloseOutEvidence\(selected,users,system\.id\),completedCopy:!!completedSaarCopy\(selected\),userRecord:!!saarRequestUser\(selected,users,system\.id\),/
  );
  assert.match(
    list,
    /onCloseOut=\{\(\)=>void closeOut\(selected\)\} onFile=\{onFileCompletedSaar\?\(\)=>void fileCompleted\(selected\):undefined\}/
  );
  assert.match(
    panel,
    /case 'closeOut':return <><p className="hint">The completed SAAR is filed on the user record\.<\/p><div className="directory-actions"><button type="button" className="primary" disabled=\{off\} onClick=\{onCloseOut\}>Close Out<\/button>/
  );
  // Saving the user record only brings the operator back; the request closes once the filed SAAR is found on it.
  assert.match(
    panel,
    /<p className="hint">File the completed SAAR on the user record\. Saving it there brings you back here; the request closes once the filed SAAR is on the record\.<\/p>/
  );
  assert.doesNotMatch(panel, /brings you back here and closes this request/);
  assert.match(
    panel,
    /\{onFile&&<button type="button" className="primary" disabled=\{off\} onClick=\{onFile\}>\{next\.userRecord\?'File on User Record…':'Add User and File SAAR…'\}<\/button>\}/
  );
  assert.match(
    page,
    /closeAfterFiling=\{closeAfterFiling\} onCloseAfterFilingUsed=\{\(\)=>setCloseAfterFiling\(undefined\)\} onFileCompletedSaar=\{\(requestId,userId,file\)=>\{const target=userId\?users\.find\(item=>item\.id===userId\):undefined;setHandoffSaar\(file\);setSaarReturn\(requestId\);if\(target\)\{setActiveUser\(target\);setModal\('user'\)\}else setModal\('add'\)\}\}/
  );
  assert.match(
    page,
    /<AddUser system=\{system\}[^\n]*?setCloseAfterFiling\(saarReturn\);setModal\(saarReturn\?'saar-requests':null\)\}\} initialSaar=\{handoffSaar\} onInitialSaarUsed=\{\(\)=>setHandoffSaar\(undefined\)\}\/>/
  );
  assert.match(
    page,
    /<UserModal user=\{activeUser\} initialSaar=\{handoffSaar\} onInitialSaarUsed=\{\(\)=>setHandoffSaar\(undefined\)\}/
  );
  assert.match(
    page,
    /onSaved=\{\(\)=>\{setCloseAfterFiling\(saarReturn\);setModal\(saarReturn\?'saar-requests':null\)\}\}/,
    'saving the user returns to SAAR Requests and closes the request just filed'
  );
  assert.match(
    page,
    /if\(saarReturnModal!==modal\)\{setSaarReturnModal\(modal\);if\(modal!=='user'&&modal!=='add'\)setSaarReturn\(undefined\)\}/,
    'closing the window without saving forgets the return'
  );
  assert.match(
    list,
    /const filed=closeAfterFiling\?requests\.find\(item=>item\.id===closeAfterFiling\):undefined;if\(closeAfterFiling\)onCloseAfterFilingUsed\?\.\(\);\s*if\(filed&&saarCloseOutEvidence\(filed,users,system\.id\)\)void closeOut\(filed,true\);else void linkIngested\(false\)/,
    'the filed request closes as SAAR Requests opens, only when its SAAR is on the user, and never alongside the ingest link'
  );
  assert.match(
    list,
    /onFiling\?`\$\{result\.audit\}; closed when the completed SAAR was filed`:result\.audit/,
    'the audit line says it closed on filing'
  );
  assert.match(
    add,
    /onInitialSaarUsed\?\.\(\);void selectUpload\('SAAR',initialSaar\)/,
    'Add User reads the SAAR as if the operator dropped it'
  );
  assert.match(
    modal,
    /onInitialSaarUsed\?\.\(\);void selectEvidenceUpload\('SAAR',initialSaar\)/,
    'the user update validates it like any SAAR upload'
  );
});

test('a completed request keeps returned copies and history but has nothing left to route', () => {
  const actions = readSource(new URL('../app/components/SaarRequestPanel.tsx', import.meta.url), 'utf8');
  // "Email a different signature…" is for a request still collecting signatures; a complete one keeps Add Signed
  // Copy (a wrong or replacement Part IV copy) beside its step, and its history.
  assert.match(actions, /\{open&&request\.stage!=='complete'&&<details className="saar-other-signature">/);
  for (const kind of ['closeOut', 'file', 'noCompletedCopy'])
    assert.match(actions, new RegExp(`case '${kind}':return <>[\\s\\S]*?\\{addCopyButton\\(false\\)\\}`), kind);
  assert.match(actions, /\{history\.length>0&&<div className="saar-panel-section"><h4>History<\/h4>/);
});

test('two active users with the same name and organization are told apart by email when starting a request', () => {
  const list = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8');
  assert.match(
    list,
    /twin=active\.some\(other=>other\.id!==user\.id&&[^\n]*?\.toLowerCase\(\)===label\.toLowerCase\(\)\);return <option key=\{user\.id\} value=\{user\.id\}>\{twin&&user\.email\?`\$\{label\} · \$\{user\.email\}`:label\}<\/option>/
  );
});

test('the SAAR request table fits the SAAR Requests window instead of the directory table width', () => {
  const css = readSource(new URL('../app/globals.css', import.meta.url), 'utf8');
  assert.match(
    css,
    /\.saar-request-table\{min-width:0\}\.saar-request-table small\{overflow-wrap:anywhere\}/,
    'the global table min-width would push Actions off the window'
  );
});

test("SAAR Requests never removes copies itself; the launcher removes ended requests' copies after Commit", () => {
  const component = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8'),
    program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8'),
    storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  assert.doesNotMatch(component, /saar-copy-cleanup|removeEndedSaarCopies/, 'opening the window removes nothing');
  assert.doesNotMatch(program, /saar-copy-cleanup/, 'no route removes copies outside Commit');
  assert.match(
    storage,
    /completionErrors\.AddRange\(AuditChangedRecordedEvidence\(systemId, skips\)\);completionErrors\.AddRange\(RemoveEndedSaarCopiesAfterCommit\(systemId, requestedDatabase\)\);/,
    'cleanup runs after the records file is published, from the database that Commit published'
  );
});
