import test from 'node:test';
import assert from 'node:assert/strict';
import {
  advanceSyncJob,
  createSyncJob,
  decodeSyncJobCheckpoint,
  syncStageForProgress
} from '../app/application/sync-job-state.ts';

test('Sync checkpoint advances through recoverable stages without changing run identity', () => {
  const start = createSyncJob(
      'system-1',
      'Daily Sync',
      'LM Organization',
      '11111111-1111-4111-8111-111111111111',
      '2026-10-21T12:00:00.000Z'
    ),
    review = advanceSyncJob(start, 'ReviewReady', 'Operator review ready.', 42, 42, '2026-10-21T12:01:00.000Z');
  assert.equal(review.runId, start.runId);
  assert.equal(review.stage, 'ReviewReady');
  assert.equal(review.recoverable, true);
  assert.equal(decodeSyncJobCheckpoint(review)?.processed, 42);
});
test('completed Sync checkpoints are not recoverable', () => {
  const complete = advanceSyncJob(
    createSyncJob('system-1', 'Daily Sync', 'Entire System', '11111111-1111-4111-8111-111111111111'),
    'Completed',
    'Done',
    10,
    10
  );
  assert.equal(complete.recoverable, false);
});
test('malformed or oversized Sync checkpoint values fail closed', () => {
  assert.throws(() => decodeSyncJobCheckpoint({version: 1, systemId: 'x', runId: 'not-a-guid'}));
  assert.throws(() =>
    decodeSyncJobCheckpoint({
      ...createSyncJob('system-1', 'Daily Sync', 'Entire System', '11111111-1111-4111-8111-111111111111'),
      processed: 1000001
    })
  );
});
test('maps live progress into deterministic resumable Sync stages', () => {
  assert.equal(
    syncStageForProgress('Starting', {state: 'running', phase: 'Archive Preflight'}, false),
    'ArchivePreflight'
  );
  assert.equal(
    syncStageForProgress('Discovery', {state: 'running', phase: 'Normalizing Evidence Names'}, false),
    'Normalization'
  );
  assert.equal(syncStageForProgress('Applying', {state: 'complete', phase: 'Done'}, true), 'ReviewReady');
  assert.equal(syncStageForProgress('Applying', {state: 'error', phase: 'Failed'}, false), 'Failed');
});
test('checkpoint messages are safe single-line bounded strings', () => {
  const job = createSyncJob('storage-1', 'Daily Sync', 'Entire System', '11111111-1111-4111-8111-111111111111');
  assert.equal(advanceSyncJob(job, 'Discovery', 'Reading\r\nfile\0name').message, 'Reading file name');
});
