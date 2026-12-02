import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {notificationRecipientBatches} from '../app/workflow-utils.ts';

test('the notification recipient count matches the batches when addresses differ only in case', () => {
  const source = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8');
  assert.match(
    source,
    /recipients=Array\.from\(new Set\(notices\.map\(n=>n\.user\.email\.trim\(\)\.toLowerCase\(\)\)\.filter\(validEmail\)\)\)/
  );
  const emails = ['Pat.Kim@example.test', 'pat.kim@example.test', 'jordan.lee@example.test'];
  const counted = new Set(emails.map(value => value.trim().toLowerCase())).size,
    batched = notificationRecipientBatches(emails).flat().length;
  assert.equal(counted, 2);
  assert.equal(batched, counted);
});
