import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {readPageSource} from './page-source.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const page = readPageSource();

test('Sync does not insert the organization into a filename with no recognizable document type', () => {
  assert.match(
    page,
    /organizationNormalization=deferSaarOrganization\|\|!identity\|\|!artifactKindFromFilename\(dated\)\?undefined:normalizeFilenameOrganization\(dated,folderOrganization\)/
  );
});

test('Review Sync Results leads with counts and folds the rule explanation away', () => {
  assert.match(
    page,
    /<div className="audit-summary sync-summary"><span><b>\{pending\.scanned\}<\/b>Files Scanned<\/span>/
  );
  assert.match(page, /finished in \{pending\.scanDurationMs<1000\?'under a second':/);
  assert.match(page, /<details className="hint sync-rules"><summary>How Sync Checked These Files<\/summary>/);
});

test('an unreadable SAAR is described in plain words, not as an internal parser fault', () => {
  const reader = read('../app/application/saar-reader.ts');
  assert.match(
    reader,
    /return\{email:'',error:saarReadFailureMessage\(error\),emailRecoveryAttempted:recoverOfficialEmailFromText\}/
  );
  assert.match(
    reader,
    /const internalErrorNames=new Set\(\['TypeError','RangeError','ReferenceError','SyntaxError','InternalError'\]\)/
  );
  assert.match(
    reader,
    /Its form fields could not be read\. Attach the completed fillable SAAR, or check that the file opens normally in a PDF reader\./
  );
});

test('the user list fits more columns at laptop width and keeps status badges on one line', () => {
  const css = read('../app/globals.css');
  assert.match(css, /\.status\{white-space:nowrap\}/);
  assert.match(css, /@media \(max-width:1280px\)\{\.directory \.table-wrap th\{padding:10px 8px/);
});

test('fields that had no accessible name are named for screen readers', () => {
  // The set-up fields have visible labels, like the Edit System form, instead of placeholders that vanish on typing.
  assert.match(page, /<label><span>System Name<span className="required-marker">\(required\)<\/span><\/span><input/);
  assert.match(page, /<label><span>System Type<span className="required-marker">\(required\)<\/span><\/span><input/);
  assert.match(page, /<label>Organization<input maxLength=\{200\} value=\{org\}/);
  assert.match(read('../app/components/OrganizationsModal.tsx'), /aria-label="New Organization Name"/);
  assert.match(
    read('../app/components/OperatorDashboardHeader.tsx'),
    /<label>Information System<\/label><h2 className="system-name">\{props\.system\?\.name\?\?'No System Set Up'\}<\/h2>/,
    'the one system is named, not chosen'
  );
});
