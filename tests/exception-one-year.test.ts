import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {calendarDateYearsLater, exceptionMaximumYears} from '../app/compliance-time-zone.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('a temporary exception may run for at most one year', () => {
  assert.equal(exceptionMaximumYears, 1);
  assert.equal(calendarDateYearsLater('2026-12-01', 1), '2027-12-01');
  assert.equal(calendarDateYearsLater('2028-02-29', 1), '2029-02-28', '29 February moves to the last day of February');
  assert.equal(calendarDateYearsLater('2027-02-28', 1), '2028-02-28');
  assert.equal(calendarDateYearsLater('2026-12-31', 1), '2027-12-31');
});

test('the User Record limits the expiration date and refuses a later one', () => {
  const modal = read('../app/components/UserModal.tsx');
  assert.match(
    modal,
    /max=\{calendarDateYearsLater\(calendarDateIn\(new Date\(\),complianceTimeZoneFor\(draft\.systemId\)\),exceptionMaximumYears\)\}/
  );
  assert.match(
    modal,
    /const latest=calendarDateYearsLater\(today,exceptionMaximumYears\);if\(exceptionExpires>latest\)\{notify\(/
  );
  assert.match(
    modal,
    /'Exception Too Long'\);return\}const item:ComplianceException=/,
    'the check runs before the exception is created'
  );
});

test('the User Guide states the one-year limit', () => {
  assert.match(
    read('../app/user-guide/page.tsx'),
    /An exception can last at most one year from the day it is recorded\./
  );
});
