import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {calendarDateIn, instantOnCalendarDay} from '../app/compliance-time-zone.ts';

test('the reporting date falls on that same day in every system time zone', () => {
  for (const zone of [
    'Pacific/Kiritimati',
    'Pacific/Auckland',
    'Pacific/Guam',
    'Asia/Tokyo',
    'UTC',
    'America/New_York',
    'America/Phoenix',
    'Pacific/Honolulu',
    'Pacific/Pago_Pago'
  ]) {
    for (const date of ['2026-12-15', '2026-03-08', '2026-11-01', '2026-01-01']) {
      assert.equal(calendarDateIn(instantOnCalendarDay(date, zone), zone), date, `${date} in ${zone}`);
    }
  }
  // The old fixed moment, 23:59 UTC, is already the next day in Guam.
  assert.equal(calendarDateIn(new Date('2026-12-15T23:59:59.999Z'), 'Pacific/Guam'), '2026-12-16');
  assert.throws(() => instantOnCalendarDay('2026-02-30', 'UTC'));
});

test("the Compliance Snapshot computes each user on the reporting date in that user's system zone", () => {
  const modal = readSource(new URL('../app/components/ComplianceReportModal.tsx', import.meta.url), 'utf8');
  assert.ok(!modal.includes('T23:59:59.999Z'), 'the snapshot must not use one fixed UTC moment for every system');
  assert.match(
    modal,
    /asOfFor=\(systemId:string\)=>instantOnCalendarDay\(reportingDate,complianceTimeZoneFor\(systemId\)\)/
  );
  assert.match(modal, /scopeUsers\.flatMap\(user=>\{const asOf=asOfFor\(user\.systemId\);/);
});
