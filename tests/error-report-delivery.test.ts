import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {
  deliverErrorReport,
  errorReportWriteDefinitelyFailed,
  flushQueuedErrorReports,
  newErrorReportId,
  savedErrorReportPath,
  type QueuedErrorReport
} from '../app/application/error-report-delivery.ts';
import {OperationTimeoutError} from '../app/operation-timeout.ts';
import {PortableRequestTimeoutError, PortableRequestUnconfirmedError} from '../app/portable-request-utils.ts';

// An error report used to land twice in the daily file: a write that was slow, or whose 2xx reply could not be read,
// was queued and written again later as "Deferred:" with a new Report ID. All data here is synthetic.
const filename = 'error-report-2026-01-02.txt',
  later = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms));

test('a write still running at the safety limit is not queued when it then succeeds', async () => {
  let queued = 0,
    writes = 0;
  const delivery = await deliverErrorReport({
    write: async () => {
      writes++;
      await later(30);
      return `System/Error Reports/${filename}`;
    },
    queue: () => queued++,
    timeoutMs: 5
  });
  assert.deepEqual(delivery, {state: 'pending', path: ''});
  await later(60);
  assert.equal(queued, 0);
  assert.equal(writes, 1, 'the write is started once');
});

test('a write still running at the safety limit is queued exactly once if it then really fails', async () => {
  let queued = 0;
  const delivery = await deliverErrorReport({
    write: async () => {
      await later(30);
      throw new Error('The launcher refused the request. Operation ID: synthetic.');
    },
    queue: () => queued++,
    timeoutMs: 5
  });
  assert.equal(delivery.state, 'pending');
  await later(60);
  assert.equal(queued, 1);
});

test('a write still running at the safety limit is not queued if the launcher request then times out', async () => {
  let queued = 0;
  await deliverErrorReport({
    write: async () => {
      await later(30);
      throw new PortableRequestTimeoutError('The launcher had not confirmed the change.');
    },
    queue: () => queued++,
    timeoutMs: 5
  });
  await later(60);
  assert.equal(queued, 0);
});

test('a write that times out before the launcher confirms it is reported as unconfirmed, not queued', async () => {
  let queued = 0;
  const delivery = await deliverErrorReport({
    write: () => Promise.reject(new PortableRequestTimeoutError('The launcher had not confirmed the change.')),
    queue: () => queued++,
    timeoutMs: 1000
  });
  assert.deepEqual(delivery, {state: 'unconfirmed', path: ''});
  assert.equal(queued, 0);
});

test('a 2xx reply with an unreadable body counts as written to the daily file and is not queued', async () => {
  assert.equal(
    await savedErrorReportPath(new Response('not json', {status: 200}), filename),
    `System/Error Reports/${filename}`
  );
  assert.equal(
    await savedErrorReportPath(new Response('["no receipt"]', {status: 200}), filename),
    `System/Error Reports/${filename}`
  );
  assert.equal(
    await savedErrorReportPath(
      new Response(JSON.stringify({saved: `Protected Local Copy/System/Error Reports/${filename}`}), {status: 200}),
      filename
    ),
    `Protected Local Copy/System/Error Reports/${filename}`
  );
  let queued = 0;
  const delivery = await deliverErrorReport({
    write: () => savedErrorReportPath(new Response('{"saved":', {status: 200}), filename),
    queue: () => queued++,
    timeoutMs: 1000
  });
  assert.deepEqual(delivery, {state: 'written', path: `System/Error Reports/${filename}`});
  assert.equal(queued, 0);
});

test('a definite failure is queued exactly once and written once later with the same Report ID', async () => {
  const reportId = newErrorReportId('2026-01-02T03:04:05.678Z', 'abcdef12-0000-4000-8000-000000000000'),
    queue: QueuedErrorReport[] = [];
  assert.equal(reportId, 'ERR-20260102030405-ABCDEF12');
  let writes = 0;
  const delivery = await deliverErrorReport({
    write: () => {
      writes++;
      return Promise.reject(new TypeError('Failed to fetch'));
    },
    queue: () => queue.push({context: 'Synthetic failure.', detail: 'synthetic detail', reportId}),
    timeoutMs: 1000
  });
  assert.deepEqual(delivery, {state: 'queued', path: ''});
  assert.equal(writes, 1);
  assert.equal(queue.length, 1);
  const written: string[] = [],
    requeue = await flushQueuedErrorReports(queue.splice(0), async report => {
      written.push(report.reportId);
      return `System/Error Reports/${filename}`;
    });
  assert.deepEqual(written, [reportId], 'the deferred copy carries the original Report ID');
  assert.deepEqual(requeue, []);
});

test('a flush queues again only on a definite failure, and never the report a timeout may have written', async () => {
  const reports: QueuedErrorReport[] = ['A', 'B', 'C'].map(id => ({
    context: `Synthetic ${id}.`,
    detail: 'synthetic detail',
    reportId: `ERR-20260102030405-0000000${id}`
  }));
  const refused = await flushQueuedErrorReports(reports, async report => {
    if (report.reportId.endsWith('B')) throw new Error('The launcher refused the request.');
  });
  assert.deepEqual(
    refused.map(report => report.reportId.slice(-1)),
    ['B', 'C']
  );
  const timedOut = await flushQueuedErrorReports(reports, async report => {
    if (report.reportId.endsWith('B')) throw new PortableRequestTimeoutError('The launcher had not confirmed it.');
  });
  assert.deepEqual(
    timedOut.map(report => report.reportId.slice(-1)),
    ['C']
  );
  assert.deepEqual(await flushQueuedErrorReports(reports, async () => 'ok'), []);
});

test('a lost connection while the launcher was still writing is unconfirmed, not queued', async () => {
  let queued = 0;
  const delivery = await deliverErrorReport({
    write: () => Promise.reject(new PortableRequestUnconfirmedError(new TypeError('connection lost'))),
    queue: () => queued++,
    timeoutMs: 1000
  });
  assert.deepEqual(delivery, {state: 'unconfirmed', path: ''});
  assert.equal(queued, 0);
});

test('timeouts and unconfirmed lost connections are the only failures that may have landed', () => {
  assert.equal(errorReportWriteDefinitelyFailed(new OperationTimeoutError('limit')), false);
  assert.equal(errorReportWriteDefinitelyFailed(new PortableRequestTimeoutError('limit')), false);
  assert.equal(errorReportWriteDefinitelyFailed(new PortableRequestUnconfirmedError(new TypeError('lost'))), false);
  assert.equal(errorReportWriteDefinitelyFailed(new Error('refused')), true);
  assert.equal(errorReportWriteDefinitelyFailed(new TypeError('Failed to fetch')), true);
});

// storage-session.ts and system-storage.ts use extensionless imports node cannot load, so their wiring is pinned here.
const session = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8'),
  storage = readSource(new URL('../app/system-storage.ts', import.meta.url), 'utf8');

test('the page creates the Report ID once, carries it in the queue, and reuses it for a deferred write', () => {
  const report = session.slice(session.indexOf('export async function reportOperationalError('));
  assert.match(session, /export const pendingErrorReports:QueuedErrorReport\[\]=\[\];/);
  assert.match(
    session,
    /export function queueErrorReport\(context:string,detail:string,reportId:string\)\{pendingErrorReports\.push\(\{context:oneLine\(context\),detail:errorReportText\(detail\),reportId\}\);/
  );
  assert.match(report, /reportId=newErrorReportId\(new Date\(\)\.toISOString\(\),crypto\.randomUUID\(\)\);/);
  assert.match(
    report,
    /deliverErrorReport\(\{write:\(\)=>writeErrorReport\(context,reportDetail,systemId,reportId\),queue:\(\)=>queueErrorReport\(context,reportDetail,reportId\),timeoutMs:persistenceTimeoutMs\}\)/
  );
  assert.equal(report.split('writeErrorReport(').length - 1, 1, 'one write per report');
  assert.match(session, /return savedErrorReportPath\(response,filename\)\}/);
  assert.match(
    storage,
    /flushQueuedErrorReports\(pendingErrorReports\.splice\(0\),report=>writeErrorReport\(`Deferred: \$\{report\.context\}`,report\.detail,systemId,report\.reportId\)\);pendingErrorReports\.unshift\(\.\.\.requeue\)\}/
  );
});

test('each reported error appends one audit entry, and deferred reports append none', () => {
  const report = session.slice(
      session.indexOf('export async function reportOperationalError('),
      session.indexOf('export async function browserSystemDirectory(')
    ),
    flush = storage.slice(
      storage.indexOf('export async function flushPendingErrorReports('),
      storage.indexOf('export async function writeTextFile(')
    );
  assert.equal(report.split('appendAudit(').length - 1, 1);
  assert.equal(report.split('appendAudits(').length - 1, 0);
  assert.doesNotMatch(flush.replace('void flushPendingAudits(systemId);', ''), /appendAudits?\(|flushPendingAudits/);
});

test('the launcher retries an error-report append only before writing, and skips the local copy only once it landed', () => {
  const launcher = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  assert.match(launcher, /if \(attempt >= 2 \|\| writtenAt >= 0\)\s*throw;/);
  assert.match(launcher, /writtenAt = stream\.Position;/);
  assert.match(
    launcher,
    /if \(sharedWriteStarted && ErrorReportBytesLanded\(sharedPath, sharedWrittenAt, sharedPayload\)\)\s*return json\.Serialize\(/
  );
  assert.doesNotMatch(launcher, /SetLength\(existingLength\)/, 'the shared file is never cut back before a retry');
});
