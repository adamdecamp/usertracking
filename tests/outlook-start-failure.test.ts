import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const intake = read('../portable-launcher/OutlookIntake.cs'),
  program = read('../portable-launcher/Program.cs');

test('an Outlook that cannot be started is not blamed on security settings', () => {
  assert.match(
    intake,
    /cause is COMException && cause\.HResult == unchecked\(\(int\)0x80080005\)/,
    'CO_E_SERVER_EXEC_FAILURE is recognized by its HRESULT, not its wording'
  );
  const start = intake.indexOf(
      'if (OutlookStartFailed(failure)) throw new InvalidOperationException(OutlookStartFailedMessage, failure);'
    ),
    refused = intake.indexOf(
      'if (failure is COMException) throw new InvalidOperationException("Microsoft Outlook refused the request: '
    );
  assert.ok(
    start > 0 && start < refused,
    'intake explains a start failure before the generic security-settings message'
  );
  const message = /OutlookStartFailedMessage = "([^"]+)"/.exec(intake)?.[1] ?? '';
  assert.match(message, /Run as administrator/);
  assert.match(message, /still starting, closing, or not responding/);
  assert.doesNotMatch(message, /security settings/i);
  assert.match(
    program,
    /string failure = OutlookDialogOpen\(error\) \? OutlookDialogOpenMessage : OutlookStartFailed\(error\) \? OutlookStartFailedMessage : /,
    'drafts show the same explanation'
  );
});

test('every Outlook start tries again briefly while Outlook is loading', () => {
  assert.match(intake, /return OutlookInstance\(\(\) => Activator\.CreateInstance\(outlookType\)\);/);
  assert.match(program, /outlook = OutlookInstance\(\(\) => Activator\.CreateInstance\(outlookType\)\);/);
  for (const source of [intake, program])
    assert.doesNotMatch(source, /(?:return|outlook =) Activator\.CreateInstance\(outlookType\)/);
  assert.match(
    intake,
    /catch \(Exception error\) \{ if \(attempt >= attempts \|\| !OutlookStartFailed\(error\)\) throw;Thread\.Sleep\(waitMilliseconds\); \}/,
    'only a start failure is retried'
  );
});
