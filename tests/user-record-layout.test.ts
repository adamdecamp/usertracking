import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';
import {requirementProgress} from '../app/application/user-record-actions.ts';

// UI audit batch 5a: the User Record is a header, four ruled sections and one action bar.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  modal = read('../app/components/UserModal.tsx'),
  css = read('../app/globals.css');

test('the sections come in working order: Requirements, Follow-Up, Account Changes, History', () => {
  const order = [
    'id="record-requirements"',
    'id="record-follow-up"',
    'id="record-account-changes"',
    'id="record-history"'
  ];
  const at = order.map(marker => modal.indexOf(marker));
  for (const [index, position] of at.entries()) assert.ok(position > 0, order[index]);
  assert.deepEqual(
    [...at].sort((a, b) => a - b),
    at
  );
  assert.match(modal, /<h3 id="record-requirements">Requirements<\/h3>/);
  assert.match(modal, /<table className="requirements-table">/);
  assert.doesNotMatch(modal, /className="record-meta"/, 'the facts moved into the header line');
});

test('the header names the person, status, facts and progress, and stays at the top', () => {
  assert.match(
    modal,
    /<span className=\{`status \$\{draft\.disabled\?'missing':inProgress\?'in-progress':'current'\}`\} title=\{inProgress\?inProgressAccountTitle:undefined\}>\{accountStateLabel\(draft\)\}<\/span>/
  );
  assert.match(modal, /<span className="record-facts">\{draft\.organization\} · /);
  assert.match(modal, /<span className="record-progress">\{userComplianceDetail\(draft\)\} · \{requirementProgress\(/);
  assert.match(modal, /className="link-button"/);
  assert.match(css, /\.modal \.record-name\{position:sticky;top:-28px;/);
  assert.equal(requirementProgress(4, 6, 0), '4 of 6 required items current');
  assert.equal(requirementProgress(1, 1, 0), '1 of 1 required item current');
  assert.equal(requirementProgress(3, 6, 2), '3 of 6 required items current · 2 under exception');
  assert.equal(requirementProgress(0, 0, 0), 'No required items');
});

test('Follow-Up holds the advice, the contacts and the draft, with no boxes and no second main button', () => {
  const followUp = modal.slice(modal.indexOf('id="record-follow-up"'), modal.indexOf('id="record-account-changes"'));
  assert.match(
    followUp,
    /<UserNextStepsPanel user=\{draft\} organizationNotice=\{!!noticePolicy\} saarWaitingOn=\{inProgress\?inProgressSaarWaitingOn\(system\.saarRequests\?\?\[\]\)\.get\(draft\.id\):undefined\}\/>/
  );
  assert.match(followUp, /<UserOrganizationContacts /);
  assert.match(followUp, /className="prepare-draft"/);
  assert.doesNotMatch(followUp, /className="primary"/);
  assert.doesNotMatch(read('../app/components/UserNextSteps.tsx'), /change-box/);
  assert.doesNotMatch(read('../app/components/UserOrganizationContacts.tsx'), /change-box/);
});

test('account changes are three plain choices that open their forms', () => {
  assert.match(
    modal,
    /<button type="button" aria-pressed=\{statusChange\} data-marks-unsaved onClick=\{toggleStatusChange\}>/
  );
  assert.match(
    modal,
    /<button type="button" aria-pressed=\{modify\} data-marks-unsaved onClick=\{toggleModify\}>Modify Privileges<\/button>/
  );
  assert.match(modal, /className="delete-choice" aria-pressed=\{deleteRequested\} data-marks-unsaved/);
  assert.match(
    modal,
    /\{deleteRequested&&<section className="danger-zone" aria-label="Delete User"><p className="hint">/
  );
  assert.doesNotMatch(modal, /type="checkbox" checked=\{(statusChange|modify|deleteRequested)\}/);
});

test('history is closed until needed, with counts', () => {
  assert.equal(modal.match(/<details className="record-history">/g)?.length, 3);
  assert.match(modal, /<summary>Administrative Change History \(\{administrativeChanges\.length\}\)<\/summary>/);
  assert.match(
    modal,
    /<ExtractionProvenancePanel provenance=\{draft\.extractionProvenance\} snapshot=\{isOfflineSnapshotSystem\(draft\.systemId\)\} inline\/>/
  );
});

test('one main button, in an action bar at the bottom, hidden while Delete is open', () => {
  assert.equal(
    modal.match(/className="primary"/g)?.length,
    3,
    'Save User Information, Record Exception in its form, and the action bar'
  );
  assert.match(
    modal,
    /\{!systemArchived&&!deleteRequested&&<div className="dialog-actions"><button className="primary" disabled=\{!complete\|\|saving\}/
  );
  assert.match(css, /\.dialog-actions\{position:sticky;bottom:-28px;/);
});

test('choosing an account change counts as unsaved work, like the checkboxes it replaced', () => {
  const accessible = read('../app/components/AccessibleModal.tsx');
  assert.match(accessible, /closest<HTMLElement>\('\[data-marks-unsaved\]'\)/);
  assert.match(accessible, /if\(event\.isTrusted&&choice\)changed\.current\.add\(choice\)/);
  assert.match(accessible, /dialog\?\.addEventListener\('click',markChoice\)/);
  assert.match(accessible, /dialog\?\.removeEventListener\('click',markChoice\)/);
  assert.equal(modal.match(/data-marks-unsaved/g)?.length, 3);
});

test('the button counts what Submit stores, and a closed change form keeps no Updated SAAR', () => {
  assert.match(modal, /files:Object\.keys\(uploads\)\.filter\(kind=>!\(saar&&kind==='SAAR'\)\)\.length\+\(saar\?1:0\)/);
  assert.match(modal, /dropUpdatedSaarUnless\(next\|\|modify\)/);
  assert.match(modal, /dropUpdatedSaarUnless\(next\|\|statusChange\)/);
  assert.match(
    modal,
    // An Updated SAAR still being read when the form closes is dropped too.
    /function dropUpdatedSaarUnless\(stillOpen:boolean\)\{if\(stillOpen\)return;nextSelection\('Updated SAAR'\);setSaarReading\(current=>\(\{\.\.\.current,updated:false\}\)\);setSaar\(null\);setSaarSource\(null\)\}/
  );
});

test('keyboard focus is scrolled clear of the pinned header and action bar', () => {
  assert.match(css, /\.modal:has\(>\.record-name\)\{scroll-padding:170px 0 90px\}/);
  assert.match(css, /@media \(max-height:640px\)\{\.modal \.record-name\{position:static\}/);
});

test('requirements are one ruled row per item: item, status, file or date, actions', () => {
  assert.match(modal, /<th scope="col">Item<\/th><th scope="col">Status<\/th><th scope="col">File or Date<\/th>/);
  assert.match(modal, /<span className="visually-hidden">Actions<\/span>/);
  assert.match(modal, /<th scope="row">\{k\}<\/th>/);
  // An active exception on a Missing or Overdue item shows on its own row, with who approved it, why, and Revoke.
  // One still on record for a Current item shows as on record, with Revoke.
  assert.match(modal, /Exception through \{calendarDateLabel\(exception\.expiresOn\)\}/);
  assert.match(
    modal,
    /<small className="exception-note">Approved by \{exception\.approvedBy\} · \{exception\.reason\}<\/small>/
  );
  assert.match(
    modal,
    /\{recordedException&&!systemArchived&&<button type="button" aria-label=\{`Revoke \$\{k\} Exception`\} disabled=\{saving\} onClick=\{\(\)=>void revokeException\(recordedException\)\}>Revoke Exception<\/button>/
  );
  assert.match(modal, /canExcept=!systemArchived&&exceptionKinds\.includes\(k\)/);
  assert.match(
    modal,
    /closeExceptionForm\(item\.artifact,`Revoke \$\{item\.artifact\} Exception`\)\}catch/,
    'a recorded exception closes its form'
  );
  assert.match(css, /\.requirements-table\{width:100%;min-width:0;/);
  assert.match(css, /\.requirements-table tr\.dragging>\*\{/);
});

test('the exception form names its item, never leaves stale unsaved fields, and hands focus back to the row', () => {
  assert.match(
    modal,
    /role="group" aria-labelledby="requirement-exception-title"><strong className="span2" id="requirement-exception-title">Temporary Exception for \{k\}<\/strong>/
  );
  assert.match(modal, /aria-label=\{`Record \$\{k\} Exception`\} aria-expanded=\{exceptionOpen===k\}/);
  assert.match(modal, /aria-label=\{`Revoke \$\{k\} Exception`\}/);
  // Closing marks the form's fields saved while they are still on screen, then clears them.
  assert.match(
    modal,
    /function closeExceptionForm\(kind:string,focusAction:string\)\{markSaved\(exceptionRef\.current\);setExceptionReason\(''\);setExceptionApprover\(''\);setExceptionOpen\(null\);/
  );
  assert.match(modal, /if\(exceptionOpen\)markSaved\(exceptionRef\.current\);/);
  assert.match(modal, /closeExceptionForm\(item\.artifact,`Revoke \$\{item\.artifact\} Exception`\)/);
  assert.match(modal, /focusRow\.current=\{kind:item\.artifact,action:`Record \$\{item\.artifact\} Exception`\}/);
  assert.match(
    modal,
    /\(buttons\.find\(button=>button\.getAttribute\('aria-label'\)===target\.action\)\?\?firstButton\)\.focus\(\)/
  );
});

test('warnings and exception notes in a requirement row keep their colours', () => {
  assert.match(
    css,
    /\.evidence-picker p small\.evidence-name-warning,\.requirement-file small\.evidence-name-warning\{/
  );
  assert.match(
    css,
    /\.dark \.evidence-picker p small\.evidence-name-warning,\.dark \.requirement-file small\.evidence-name-warning\{/
  );
  assert.match(css, /\.requirement-file small\.exception-note\{color:var\(--exc\)\}/);
});
