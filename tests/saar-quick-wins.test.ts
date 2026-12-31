import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {saarAuditChunk, withSaarAuditBatch, type SaarBatchSaves} from '../app/application/saar-batch-audit.ts';
import {requestSaarTemplate, withReturnedSaarCopy, type ReturnedSaarCopy} from '../app/application/saar-routing.ts';
import type {SaarFormRequest} from '../app/application/saar-form-setup.ts';
import {createSaarRequest, decodeSaarRequests, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import {runPdfCheck} from '../app/pdf-check-handler.ts';
import {elementAt} from './support/defined.ts';
import {saarTemplate} from './support/saar-templates.ts';

const map: SaarFieldMap = {
  requester: 'A USER SIGNATURE',
  supervisor: 'A SUPERVISOR SIGNATURE',
  isso: 'A IAO SIGNATURE',
  securityManager: 'A SECURITY MANAGER SIGNATURE',
  accountCreated: 'A CREATED BY SIGNATURE'
};
const at = '2026-12-05T15:00:00.000Z',
  actor = 'Synthetic Operator';
const request = createSaarRequest(
  {
    person: {
      last: 'Example',
      first: 'Pat',
      middle: '',
      organization: 'Example Org',
      email: 'pat.example@example.test',
      designation: 'CIV'
    },
    accountType: 'General',
    privilegedTypes: [],
    justification: 'Synthetic access.'
  },
  {id: 'req-1', now: '2026-12-01T15:00:00.000Z', actor}
);

/** A save that keeps each request list locally and defers its audit line, counting both kinds of write. */
function recorder() {
  const saved: SaarRequest[][] = [],
    batches: string[][] = [];
  const saves: SaarBatchSaves = {
    save: async (requests, audit, deferred) => {
      saved.push(requests);
      deferred.push(audit);
    },
    auditBatch: async lines => {
      batches.push([...lines]);
    }
  };
  return {saved, batches, saves};
}

test('a batch of 50 rows makes 50 local saves and five audit writes of ten lines', async () => {
  const {saved, batches, saves} = recorder();
  const result = await withSaarAuditBatch(saves, async apply => {
    for (let index = 0; index < 50; index++) await apply([request], `ROW ${index}`);
    return 'done';
  });
  assert.equal(result, 'done');
  assert.equal(saved.length, 50, 'each row is still saved locally on its own');
  assert.equal(batches.length, 50 / saarAuditChunk, 'the audit lines are written in chunks');
  assert.deepEqual(
    batches.flat(),
    Array.from({length: 50}, (_, index) => `ROW ${index}`),
    'every line is written once, in order'
  );
});

test('a window that closes mid-batch leaves at most one chunk of saved rows unaudited', async () => {
  const {batches, saves} = recorder();
  let saved = 0;
  // The run never settles, as when the WebView closes or crashes partway through a batch.
  void withSaarAuditBatch(saves, async apply => {
    for (let index = 0; index < 12; index++) {
      await apply([request], `ROW ${index}`);
      saved++;
    }
    await new Promise(() => undefined);
  });
  for (let tick = 0; tick < 100 && saved < 12; tick++) await Promise.resolve();
  assert.equal(saved, 12);
  assert.deepEqual(
    batches,
    [Array.from({length: saarAuditChunk}, (_, index) => `ROW ${index}`)],
    'the first ten saved rows are already in the audit log'
  );
});

test('with the launcher each saved row keeps its line at once', async () => {
  const {saved, batches, saves} = recorder();
  await withSaarAuditBatch({...saves, chunk: 1}, async apply => {
    for (let index = 0; index < 3; index++) {
      await apply([request], `ROW ${index}`);
      assert.equal(batches.length, saved.length, 'its line is kept before the next row starts');
    }
  });
  assert.deepEqual(batches, [['ROW 0'], ['ROW 1'], ['ROW 2']]);
});

test('a batch that stops partway still audits every row it saved, and one with nothing saved writes nothing', async () => {
  const {batches, saves} = recorder();
  await assert.rejects(
    withSaarAuditBatch(saves, async apply => {
      await apply([request], 'FIRST');
      await apply([request], 'SECOND');
      throw new Error('The window closed.');
    }),
    /The window closed\./
  );
  assert.deepEqual(batches, [['FIRST', 'SECOND']]);
  const empty = recorder();
  await withSaarAuditBatch(empty.saves, async () => undefined);
  assert.deepEqual(empty.batches, [], 'no audit write when no row was saved');
});

test('a row whose local save fails is not audited', async () => {
  const batches: string[][] = [];
  await withSaarAuditBatch(
    {
      save: async (_requests, audit, deferred) => {
        if (audit === 'FAILS') throw new Error('disk full');
        deferred.push(audit);
      },
      auditBatch: async lines => {
        batches.push([...lines]);
      }
    },
    async apply => {
      await apply([request], 'SAVED');
      await apply([request], 'FAILS').catch(() => undefined);
    }
  );
  assert.deepEqual(batches, [['SAVED']]);
});

const copyRecord = {filename: '01.pdf', sha256: 'b'.repeat(64), received: at, receivedBy: actor, signedStages: []};

test('copies decode with and without the template they matched, and an invalid template id is refused', () => {
  const withCopies = (copy: object) => decodeSaarRequests([{...request, copies: [copy]}]);
  assert.equal(withCopies(copyRecord)?.[0]?.copies[0]?.matchedTemplateId, undefined, 'older copies have none');
  assert.equal(withCopies({...copyRecord, matchedTemplateId: 'rev2'})?.[0]?.copies[0]?.matchedTemplateId, 'rev2');
  assert.equal(withCopies({...copyRecord, matchedTemplateId: 'rev1'}), undefined);
  assert.equal(withCopies({...copyRecord, matchedTemplateId: '../x'}), undefined);
  assert.equal(withCopies({...copyRecord, matchedTemplateId: 2}), undefined);
  const both = {...copyRecord, matchedTemplateId: 'rev2', matchedTemplateSha256: 'c'.repeat(64)};
  assert.equal(withCopies(both)?.[0]?.copies[0]?.matchedTemplateSha256, 'c'.repeat(64));
  assert.equal(withCopies({...both, matchedTemplateSha256: 'C'.repeat(64)}), undefined, 'lower-case hex only');
  assert.equal(withCopies({...both, matchedTemplateSha256: 'c'.repeat(63)}), undefined);
  assert.equal(
    withCopies({...copyRecord, matchedTemplateSha256: 'c'.repeat(64)}),
    undefined,
    'the SHA-256 is only kept with the template it names'
  );
  const validation = readSource(new URL('../portable-launcher/PortableManifestValidation.cs', import.meta.url), 'utf8');
  assert.match(
    validation,
    /if \(copy\.ContainsKey\("matchedTemplateId"\) && !SaarTemplateId\(copy\["matchedTemplateId"\] as string\)\) throw new InvalidDataException\("A SAAR request copy names an invalid DD 2875 template\."\);/,
    'the launcher accepts the field only with a template id it would accept'
  );
  assert.match(
    validation,
    /if \(copy\.ContainsKey\("matchedTemplateSha256"\) && \(!copy\.ContainsKey\("matchedTemplateId"\) \|\| !IsSha256\(copy\["matchedTemplateSha256"\] as string\)\)\) throw new InvalidDataException/,
    'the launcher keeps the template SHA-256 only as a SHA-256 next to the template id'
  );
});

test('a returned copy records the template it matched', () => {
  const read: ReturnedSaarCopy = {
    bytes: new Uint8Array([1]),
    signedFieldNames: ['A USER SIGNATURE'],
    formFieldOrder: ['A USER SIGNATURE', 'A SUPERVISOR SIGNATURE', 'A IAO SIGNATURE'],
    map,
    template: {id: 'rev2', label: 'Current form', filename: 'DD2875_rev2.pdf', sha256: 'e'.repeat(64)},
    severalTemplates: true
  };
  const next = withReturnedSaarCopy(request, {filename: '01.pdf', sha256: 'c'.repeat(64), size: 1}, read, at, actor);
  assert.equal(elementAt(next.copies, -1).matchedTemplateId, 'rev2');
  assert.equal(elementAt(next.copies, -1).matchedTemplateSha256, 'e'.repeat(64), 'with the SHA-256 it matched');
});

test("a copy that recorded its template is not downloaded to find the request's form", async () => {
  const actions: string[] = [];
  const send: SaarFormRequest = async action => {
    actions.push(action);
    return new Response('The SAAR copy could not be read.', {status: 500});
  };
  const old = saarTemplate(map, {sha256: 'd'.repeat(64), saved: '2026-12-01T00:00:00.000Z'}),
    current = saarTemplate(
      {...map, requester: 'B USER SIGNATURE'},
      {id: 'rev2', filename: 'DD2875_rev2.pdf', sha256: 'e'.repeat(64), saved: '2026-12-02T00:00:00.000Z'}
    ),
    templates = {templates: [old, current], defaultId: 'rev2'};
  const recorded: SaarRequest = {
    ...request,
    copies: [{...copyRecord, matchedTemplateId: 'blank', matchedTemplateSha256: 'd'.repeat(64)}]
  };
  assert.equal(await requestSaarTemplate(send, recorded, templates), old);
  assert.deepEqual(actions, [], 'no saar-file read');
  // The same template id replaced after the copy came back may read it differently, so the copy is read again.
  const replaced = {templates: [{...old, sha256: 'f'.repeat(64), saved: '2026-12-06T00:00:00.000Z'}, current]};
  assert.equal(await requestSaarTemplate(send, recorded, {...replaced, defaultId: 'rev2'}), undefined);
  assert.equal(actions.length, 1);
  assert.match(elementAt(actions, 0), /^saar-file\?request=req-1&file=01\.pdf&sha256=[0-9a-f]{64}$/);
});

test('a replaced template is caught by its SHA-256, not by comparing clocks of different computers', async () => {
  const actions: string[] = [];
  const send: SaarFormRequest = async action => {
    actions.push(action);
    return new Response('The SAAR copy could not be read.', {status: 500});
  };
  const current = saarTemplate(
    {...map, requester: 'B USER SIGNATURE'},
    {id: 'rev2', filename: 'DD2875_rev2.pdf', sha256: 'e'.repeat(64), saved: '2026-12-02T00:00:00.000Z'}
  );
  // Replaced on a computer whose clock runs slow: its saved time is before the copy came back on another computer.
  const replacedSlow = saarTemplate(map, {sha256: 'f'.repeat(64), saved: '2026-12-04T00:00:00.000Z'}),
    templates = {templates: [replacedSlow, current], defaultId: 'rev2'};
  const matchedOld: SaarRequest = {
    ...request,
    copies: [
      {
        ...copyRecord,
        received: '2026-12-05T00:00:00.000Z',
        matchedTemplateId: 'blank',
        matchedTemplateSha256: 'd'.repeat(64)
      }
    ]
  };
  assert.equal(await requestSaarTemplate(send, matchedOld, templates), undefined);
  assert.equal(actions.length, 1, 'the copy is read again against the replaced map');
  // A copy that recorded only the template id (no SHA-256) is read too.
  const idOnly: SaarRequest = {
    ...request,
    copies: [{...copyRecord, sha256: '9'.repeat(64), matchedTemplateId: 'rev2'}]
  };
  assert.equal(await requestSaarTemplate(send, idOnly, templates), undefined);
  assert.equal(actions.length, 2);
});

test('returned copies are read in the background PDF reader, several at a time', async () => {
  const routing = readSource(new URL('../app/application/saar-routing.ts', import.meta.url), 'utf8'),
    returns = readSource(new URL('../app/application/saar-batch-returns.ts', import.meta.url), 'utf8');
  assert.match(
    routing,
    /const read=await\(await import\('\.\.\/pdf-check-client\.ts'\)\)\.readSaarCopyFieldsOffThread\(bytes\)/
  );
  assert.doesNotMatch(routing, /readSaarFormFields\(/, 'the person fields are read in the worker too');
  assert.match(returns, /const reads=await mapWithConcurrency\(files,returnedSaarReads,/);
  await assert.rejects(
    runPdfCheck({op: 'saar-copy-fields', bytes: new TextEncoder().encode('not a pdf')}),
    /The PDF could not be opened as a form/,
    'the worker reports a file that is not a PDF as before'
  );
});

test('SAAR Requests batches save locally per row and write their audit lines once', () => {
  const component = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8'),
    page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
  assert.match(
    component,
    /const batchSaves:SaarBatchSaves=\{save:onSave,auditBatch:onAuditBatch,chunk:send\?1:undefined\};/
  );
  assert.equal(component.match(/saves:batchSaves/g)?.length, 3, 'returns, received batch and filed SAAR links');
  assert.match(
    page,
    /if\(deferred\)deferred\.push\(\.\.\.lines\);else for\(const line of lines\)warnAuditFailure\(await appendAudit\(line,systemId\)\)\}/
  );
  assert.match(page, /if\(lines\.length\)warnAuditFailure\(await appendAudits\(lines,systemId\)\)\}/);
  assert.match(
    page,
    /onSave=\{\(requests,audit,deferred,patch\)=>saveSaarRequests\(system\.id,requests,audit,deferred,patch\)\} onAuditBatch=\{lines=>auditSaarBatch\(system\.id,lines\)\}/
  );
});
