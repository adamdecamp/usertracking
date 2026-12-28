import assert from 'node:assert/strict';
import test from 'node:test';
import {unusablePathReason} from '../app/application/scan-rejection.ts';
import {readSource} from './support/read-source.ts';

const invalid = 'The evidence path is invalid or too long.',
  taken =
    'Another file has this name on the system folder. The waiting move to this name will be left for review at Commit.';

test('a listed file with no path is rejected with the reason the launcher gives', () => {
  assert.equal(unusablePathReason('', taken), taken);
  assert.equal(unusablePathReason('', `${taken}\r\n`), taken);
});

test('a path that cannot be used keeps the general reason', () => {
  assert.equal(unusablePathReason('', undefined), invalid);
  assert.equal(unusablePathReason('', ''), invalid);
  assert.equal(unusablePathReason('Organizations/GOV/' + 'a'.repeat(32767), 'Any other error'), invalid);
});

test('the scan rejects the launcher row of a taken name with that reason and with no path to act on', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    listing = readSource(new URL('../portable-launcher/PortableShareMovesListing.cs', import.meta.url), 'utf8');
  assert.ok(page.includes('rejected.push({filename:cleanName,reason:unusablePathReason(cleanPath,item.error)});'));
  assert.ok(listing.includes(`"${taken}"`));
  assert.ok(/\{\s*"path",\s*""\s*\}/.test(listing));
});
