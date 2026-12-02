import assert from 'node:assert/strict';
import test from 'node:test';
import {
  nextSaarStage,
  saarFieldMapProblems,
  saarStageOrder,
  signedSaarStages,
  suggestSaarFieldMap,
  suggestedSaarStage,
  type SaarFieldMap
} from '../app/domain/saar-stages.ts';

const fields = [
  '11 USER SIGNATURE',
  '18 SUPERVISOR SIGNATURE',
  '20 SIGNATURE OF INFORMATION OWNER/OPR',
  '21 SIGNATURE OF IAO OR APPOINTEE',
  '32 SECURITY MANAGER SIGNATURE',
  'CREATED BY SIGNATURE',
  'DISABLED BY SIGNATURE'
];
const full: SaarFieldMap = {
  requester: fields[0],
  supervisor: fields[1],
  informationOwner: fields[2],
  isso: fields[3],
  securityManager: fields[4],
  accountCreated: fields[5]
};

test('suggests a stage from the words in a signature field name, most specific first', () => {
  assert.deepEqual(suggestSaarFieldMap(fields), full);
  assert.equal(
    suggestedSaarStage('Supervisor User Signature'),
    'supervisor',
    "a supervisor field that also says USER is the supervisor's"
  );
  assert.equal(suggestedSaarStage('ISSO_Signature'), 'isso');
  assert.equal(suggestedSaarStage('SecMgr Sign'), 'securityManager');
  assert.equal(suggestedSaarStage('Processed By'), 'accountCreated');
  assert.equal(suggestedSaarStage('DISABLED BY SIGNATURE'), undefined, 'disabling an account is never a request stage');
  assert.equal(suggestedSaarStage('Signature3'), undefined, 'a generic name is left for the operator to choose');
});

test('leaves a stage unsuggested when two fields name it', () => {
  const map = suggestSaarFieldMap(['User Signature', 'Requester Signature', 'Supervisor Signature']);
  assert.equal(map.requester, undefined);
  assert.equal(map.supervisor, 'Supervisor Signature');
});

test('a map needs every required stage, fields the form has, and each field once', () => {
  assert.deepEqual(saarFieldMapProblems(full, fields), []);
  const withoutOwner = {...full};
  delete withoutOwner.informationOwner;
  assert.deepEqual(saarFieldMapProblems(withoutOwner, fields), [], 'the Information Owner signature is optional');
  const missing = {...full};
  delete missing.securityManager;
  assert.match(saarFieldMapProblems(missing, fields).join(' '), /Choose the signature field for Security Manager\./);
  assert.match(
    saarFieldMapProblems({...full, isso: 'Not A Field'}, fields).join(' '),
    /form has no signature field named "Not A Field"/
  );
  assert.match(
    saarFieldMapProblems({...full, isso: fields[1]}, fields).join(' '),
    /is chosen for both Supervisor \/ Sponsor and ISSO \/ ISSM \/ IAO/
  );
});

test('the next stage is the first mapped stage not yet signed', () => {
  assert.equal(nextSaarStage(full, []), 'requester');
  assert.equal(nextSaarStage(full, [fields[0]]), 'supervisor');
  assert.equal(nextSaarStage(full, [fields[0], fields[1]]), 'informationOwner');
  assert.equal(
    nextSaarStage(full, [fields[0], fields[3]]),
    'supervisor',
    'a later signature never skips an earlier unsigned stage'
  );
  assert.deepEqual(signedSaarStages(full, [fields[3], fields[0]]), ['requester', 'isso']);
  const withoutOwner = {...full};
  delete withoutOwner.informationOwner;
  assert.equal(nextSaarStage(withoutOwner, [fields[0], fields[1]]), 'isso', 'an unmapped optional stage is skipped');
  assert.equal(nextSaarStage(full, fields.slice(0, 6)), 'complete');
  assert.equal(nextSaarStage(full, [fields[6]]), 'requester', 'a Disabled By signature advances nothing');
});

/** The signature fields of a customized SAAR, in form order, as the organization's own blank form names them. */
const customized = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '21 SIL PM Signature',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature',
  'Part IV Row 1 Disabled By Digital Signature',
  'Part IV Row 2 Created By Digital Signature',
  'Part IV Row 2 Disabled By Digital Signature',
  'Part IV Row 3 Created By Digital Signature',
  'Part IV Row 4 Created By Digital Signature',
  'SIL PM Signature Mod 1',
  'SIL ISSM/O Signature Mod 1',
  'SIL PM Signature Mod 2',
  'SIL ISSM/O Signature Mod 2'
];

test('a customized SAAR is mapped from its own field names, skipping modification blocks and later Part IV rows', () => {
  const map = suggestSaarFieldMap(customized);
  assert.deepEqual(map, {
    requester: '12 User Signature',
    supervisor: '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
    informationOwner: '21 SIL PM Signature',
    isso: '22 SIL ISSM/O DIGITAL SIGNATURE',
    securityManager: '14a Security Manager Digital Signature',
    accountCreated: 'Part IV Row 1 Created By Digital Signature'
  });
  assert.deepEqual(saarFieldMapProblems(map, customized), []);
  assert.equal(suggestedSaarStage('SIL PM Signature Mod 1'), undefined);
  assert.equal(suggestedSaarStage('Part IV Row 2 Created By Digital Signature'), undefined);
});

test('the signing order follows the form: here the Security Manager signs on page 1 before the sponsor', () => {
  const map = suggestSaarFieldMap(customized);
  assert.deepEqual(saarStageOrder(map, customized), [
    'requester',
    'securityManager',
    'supervisor',
    'informationOwner',
    'isso',
    'accountCreated'
  ]);
  assert.equal(nextSaarStage(map, [customized[0]], customized), 'securityManager');
  assert.equal(
    nextSaarStage(map, [customized[0], customized[2]], customized),
    'securityManager',
    'the sponsor signing first never skips the Security Manager'
  );
  assert.equal(nextSaarStage(map, customized.slice(0, 6), customized), 'complete');
  assert.deepEqual(
    saarStageOrder({...map, accountCreated: customized[5]}, [customized[5], ...customized.slice(0, 5)]).at(-1),
    'accountCreated',
    'Part IV is always last'
  );
  assert.deepEqual(
    saarStageOrder(full),
    ['requester', 'supervisor', 'informationOwner', 'isso', 'securityManager', 'accountCreated'],
    'without the form, the standard DD 2875 order applies'
  );
});
