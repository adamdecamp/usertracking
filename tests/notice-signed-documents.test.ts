import assert from 'node:assert/strict';
import test from 'node:test';
import {
  digitalSignatureNotice,
  individualNotificationBody,
  notificationBody,
  signedDocumentsNotice
} from '../app/notification-utils.ts';

test('a notice says plainly when the requested document must be digitally signed', () => {
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const) {
    const body = notificationBody(state, 'User Agreement');
    assert.match(
      body,
      /The User Agreement must be digitally signed\. A copy without a digital signature cannot be accepted\./
    );
    assert.ok(
      body.indexOf(digitalSignatureNotice) < body.indexOf('The User Agreement must be digitally signed'),
      'it follows the general signing advice'
    );
  }
  assert.match(notificationBody('Overdue', '8140 Cert Memo'), /The 8140 Cert Memo must be digitally signed\./);
  assert.doesNotMatch(
    notificationBody('Overdue', 'DoD Cyber Cert'),
    /must be digitally signed/,
    'types that need no signature say nothing more'
  );
});

test('a draft about several documents names each one that must be signed, once', () => {
  const body = individualNotificationBody([
    {state: 'Missing', requirement: 'User Agreement'},
    {state: 'Overdue', requirement: '8140 Cert Memo'},
    {state: 'Overdue', requirement: 'DoD Cyber Cert'},
    {state: 'Overdue', requirement: 'User Agreement'}
  ]);
  assert.match(
    body,
    /The User Agreement and 8140 Cert Memo must be digitally signed\. Copies without a digital signature cannot be accepted\./
  );
  assert.equal(body.split('must be digitally signed').length - 1, 1);
  assert.equal(signedDocumentsNotice(['DoD Cyber Cert', 'SAAR']), '');
});
