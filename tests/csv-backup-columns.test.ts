import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {csvRows} from '../app/csv-utils.ts';
import {inProgressAccountStatus} from '../app/domain/user-account-status.ts';
import {saarDisplayStatus} from '../app/user-requirements.ts';
import {defined} from './support/defined.ts';

// Commit changes the filename and status of rows in the CSV that the page sends (PortableCsvBackup.cs). It finds the
// columns by their names, so a name changed on one side only would leave old filenames in the CSV backup.
const launcher = readSource('portable-launcher/PortableCsvBackup.cs', 'utf8');
const header = defined(csvRows([], []).split('\n')[0]).slice(1, -1).split('","');

test('the launcher names the columns of the CSV that the page sends', () => {
  const columns = [...launcher.matchAll(/private const string Csv(\w+)Column = "([^"]+)";/g)];
  assert.deepEqual(
    columns.map(([, name]) => name),
    ['Email', 'Organization', 'Status', 'Filename']
  );
  for (const [, , title] of columns)
    assert.equal(header.filter(name => name === title).length, 1, `${title} is one column of the page's CSV`);
});

test('the launcher tests use the first row that the page sends', () => {
  const source = readSource('tests/PortableStorageTests.cs', 'utf8'),
    list = defined(/PublicationCsvHeader =\s*\{([^}]*)\}/.exec(source)?.[1]);
  assert.deepEqual(
    [...list.matchAll(/"([^"]*)"/g)].map(match => match[1]),
    header
  );
});

test('the launcher uses the words the page has for the SAAR of an In Progress user', () => {
  const user = {disabled: false, accountStatus: inProgressAccountStatus};
  for (const status of ['Current', 'Missing'])
    assert.ok(launcher.includes(`status == "${saarDisplayStatus(user, 'SAAR', status)}"`), status);
  assert.ok(launcher.includes(`? "${saarDisplayStatus(user, 'SAAR', 'Missing')}" : "Missing"`));
});
