import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {latestReportingDate, registerSystemTimeZones} from '../app/compliance-time-zone.ts';

// 2026-12-01 20:00 UTC is already 2 DEC in Guam and still 1 DEC in Honolulu.
const now = new Date('2026-12-01T20:00:00Z');

test("the latest reporting date is the system's own current date", () => {
  registerSystemTimeZones([
    {id: 'guam', timeZone: 'Pacific/Guam'},
    {id: 'hawaii', timeZone: 'Pacific/Honolulu'}
  ]);
  assert.equal(latestReportingDate(['guam'], now), '2026-12-02');
  assert.equal(latestReportingDate(['hawaii'], now), '2026-12-01');
});

test('with several systems it is never a future date for any of them', () => {
  registerSystemTimeZones([
    {id: 'guam', timeZone: 'Pacific/Guam'},
    {id: 'hawaii', timeZone: 'Pacific/Honolulu'}
  ]);
  assert.equal(latestReportingDate(['guam', 'hawaii'], now), '2026-12-01');
  registerSystemTimeZones([]);
});

test('Compliance Snapshot uses the systems for its default and latest reporting date', () => {
  const source = readSource(new URL('../app/components/ComplianceReportModal.tsx', import.meta.url), 'utf8');
  assert.match(
    source,
    /const today=latestReportingDate\(systems\.filter\(system=>!system\.archived\)\.map\(system=>system\.id\)\),/
  );
  assert.doesNotMatch(source, /calendarDateIn\(new Date\(\),fallbackTimeZone\(\)\)/);
});
