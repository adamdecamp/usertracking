import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {lastLogonActionSummary, lastLogonFromAudit} from '../app/last-logon-utils.ts';
import type {AuditEntry} from '../app/audit-utils.ts';

function entry(sequence: number, action: string): AuditEntry {
  return {
    version: 1,
    sequence,
    timestampUtc: `2026-11-30T10:00:${String(sequence).padStart(2, '0')}.000Z`,
    actor: 'DOMAIN\\operator',
    action,
    previousHash: '0'.repeat(64),
    entryHash: '1'.repeat(64)
  };
}

test('previous logon counts exports as reports even when their details mention users or evidence', () => {
  const result = lastLogonFromAudit([
    entry(1, 'FULL ACCESS SESSION START: system opened'),
    entry(
      2,
      'EXPORT ORGANIZATION STATUS SNAPSHOT: organization GOV; 12 users including 1 disabled; evidence files and shared paths excluded'
    ),
    entry(3, 'EXPORT FILTERED USER DIRECTORY CSV: system Example; user status Active users'),
    entry(4, 'PREPARE ORGANIZATION COMPLIANCE EMAIL: organization GOV; recipients isso@example.test'),
    entry(5, 'EDIT USER INFORMATION: Lee, Jordan; email updated'),
    entry(6, 'EDIT SYSTEM: Example; disabled users unchanged')
  ]);
  assert.equal(result.actionCount, 5);
  assert.equal(result.reportActions, 3);
  assert.equal(result.userChanges, 1);
  assert.equal(result.administrativeActions, 1);
  assert.equal(
    lastLogonActionSummary(result),
    '1 user-record action, 3 report or communication actions and 1 administrative action.'
  );
});

test('the launcher classifies previous-logon actions the same way', () => {
  const launcher = readSource(new URL('../portable-launcher/PortableLastLogon.cs', import.meta.url), 'utf8');
  assert.match(launcher, /string name = colon >= 0 \? action\.Substring\(0, colon\) : action;/);
  assert.ok(
    launcher.indexOf('NameContains(name, "REPORT"') < launcher.indexOf('NameContains(name, "USER"'),
    'exports are checked before user changes'
  );
  assert.doesNotMatch(launcher, /action\.IndexOf\("USER"/);
});
