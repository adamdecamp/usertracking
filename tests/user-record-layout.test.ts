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
  assert.match(modal, /<h4>Temporary Exceptions<\/h4>/);
  assert.doesNotMatch(modal, /className="record-meta"/, 'the facts moved into the header line');
});

test('the header names the person, status, facts and progress, and stays at the top', () => {
  assert.match(modal, /<span className=\{`status \$\{draft\.disabled\?'missing':'current'\}`\}>/);
  assert.match(modal, /<span className="record-facts">\{draft\.organization\} · /);
  assert.match(modal, /<span className="record-progress">\{requirementProgress\(/);
  assert.match(modal, /className="link-button"/);
  assert.match(css, /\.modal \.record-name\{position:sticky;top:-28px;/);
  assert.equal(requirementProgress(4, 6, 0), '4 of 6 required items current');
  assert.equal(requirementProgress(1, 1, 0), '1 of 1 required item current');
  assert.equal(requirementProgress(3, 6, 2), '3 of 6 required items current · 2 under exception');
  assert.equal(requirementProgress(0, 0, 0), 'No required items');
});

test('Follow-Up holds the advice, the contacts and the draft, with no boxes and no second main button', () => {
  const followUp = modal.slice(modal.indexOf('id="record-follow-up"'), modal.indexOf('id="record-account-changes"'));
  assert.match(followUp, /<UserNextStepsPanel user=\{draft\}\/>/);
  assert.match(followUp, /<UserOrganizationContacts /);
  assert.match(followUp, /className="prepare-draft"/);
  assert.doesNotMatch(followUp, /className="primary"/);
  assert.doesNotMatch(read('../app/components/UserNextSteps.tsx'), /change-box/);
  assert.doesNotMatch(read('../app/components/UserOrganizationContacts.tsx'), /change-box/);
});

test('account changes are three plain choices that open their forms', () => {
  assert.match(modal, /<button type="button" aria-pressed=\{statusChange\} onClick=\{toggleStatusChange\}>/);
  assert.match(
    modal,
    /<button type="button" aria-pressed=\{modify\} onClick=\{toggleModify\}>Modify Privileges<\/button>/
  );
  assert.match(modal, /className="delete-choice" aria-pressed=\{deleteRequested\}/);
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
  assert.equal(modal.match(/className="primary"/g)?.length, 2, 'Save User Information and the action bar');
  assert.match(
    modal,
    /\{!systemArchived&&!deleteRequested&&<div className="record-actions"><button className="primary" disabled=\{!complete\|\|saving\}/
  );
  assert.match(css, /\.record-actions\{position:sticky;bottom:-28px;/);
});
