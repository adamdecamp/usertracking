import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {calendarDateLabel} from '../app/compliance-time-zone.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('an exception end date shows the same calendar day west of UTC', () => {
  const previous = process.env.TZ;
  process.env.TZ = 'America/Phoenix';
  try {
    // As a local time, UTC midnight is the evening before in Arizona, so the old display showed the 14th.
    assert.equal(new Date('2026-12-15T00:00:00Z').getDate(), 14);
    assert.match(calendarDateLabel('2026-12-15'), /(^|\D)15(\D|$)/);
    assert.doesNotMatch(calendarDateLabel('2026-12-15'), /(^|\D)14(\D|$)/);
  } finally {
    if (previous === undefined) delete process.env.TZ;
    else process.env.TZ = previous;
  }
  assert.equal(calendarDateLabel('not a date'), 'not a date');
});

test('exception dates in User Record and Message Automation use calendarDateLabel', () => {
  for (const file of ['../app/components/UserModal.tsx', '../app/components/MessageAutomation.tsx']) {
    const source = read(file);
    assert.ok(
      !source.includes('T00:00:00Z`).toLocaleDateString()'),
      `${file} must not show a calendar date as a local time`
    );
    assert.match(source, /calendarDateLabel\((exception|item)\.expiresOn\)/);
  }
});
