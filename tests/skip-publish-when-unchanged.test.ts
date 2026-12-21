import assert from 'node:assert/strict';
import test from 'node:test';
import {readPageSource} from './page-source.ts';

// Session Commit and log-off skip publication when nothing changed. The launcher's own noChanges compares state hashes in
// two different formats and was never true, so publication always ran in full. The skip now uses the same signals as the
// change indicator.
const page = readPageSource(),
  publish = page.slice(
    page.indexOf('async function publishSystemWorkspace'),
    page.indexOf('async function publishForShutdown')
  );

test('publication is skipped only when the records are saved, nothing is unpublished, and no evidence work waits', () => {
  assert.match(
    publish,
    /const nothingToPublish=status\.dirty===undefined\|\|status\.metadataCurrent===undefined\?status\.noChanges:committedStateHashes\.current\.get\(systemId\)===stateHash&&!status\.dirty&&status\.metadataCurrent&&!status\.evidenceWorkPending&&!status\.pendingFileCount&&!status\.moveAuditPending;/
  );
  assert.ok(
    publish.indexOf('if(nothingToPublish){') < publish.indexOf("'workspace-publish'"),
    'the check comes before any publication'
  );
});

test('the change indicator and the publication skip agree', () => {
  assert.match(
    page,
    /recordsClean=!databaseChangePending&&!status\.evidenceWorkPending&&!status\.pendingFileCount,clean=recordsClean&&!status\.moveAuditPending;/
  );
  assert.match(
    page,
    /committedStateHashes\.current\.get\(effectiveSelected\)!==stateHash\|\|status\.dirty\|\|!status\.metadataCurrent/
  );
});
