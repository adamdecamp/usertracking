import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {addReturnedSaars, maxReturnedSaarBatch} from '../app/application/saar-batch-returns.ts';
import {createSaarRequest, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import {elementAt} from './support/defined.ts';
import {oneSaarTemplate} from './support/saar-templates.ts';

const actor = 'Synthetic Operator',
  now = () => '2026-11-20T10:00:00.000Z';
const names = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const map: SaarFieldMap = {
  requester: names[0],
  securityManager: names[1],
  supervisor: names[2],
  isso: names[3],
  accountCreated: names[4]
};
const templates = oneSaarTemplate(map);
const person = (last: string, email: string) => ({
  last,
  first: 'Ana',
  middle: '',
  organization: 'Example Org',
  email,
  designation: 'CIV' as const
});
const open = (id: string, last: string, email: string): SaarRequest => ({
  ...createSaarRequest(
    {person: person(last, email), accountType: 'General', privilegedTypes: [], justification: 'Lab access.'},
    {id, now: '2026-11-10T10:00:00.000Z', actor}
  ),
  stage: 'accountCreated'
});

async function saar(email: string | undefined, signed: readonly string[], fieldNames: readonly string[] = names) {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage(),
    form = pdf.getForm();
  if (email !== undefined) form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(email);
  for (const name of fieldNames) {
    const entry: Record<string, unknown> = {
      FT: 'Sig',
      T: PDFString.of(name),
      Type: 'Annot',
      Subtype: 'Widget',
      Rect: [0, 0, 100, 20],
      P: page.ref
    };
    if (signed.includes(name))
      entry.V = pdf.context.register(
        pdf.context.obj({
          Type: 'Sig',
          Filter: 'Adobe.PPKLite',
          ByteRange: [0, 100, 300, 50],
          Contents: PDFHexString.of('00ff')
        })
      );
    const ref = pdf.context.register(pdf.context.obj(entry as never));
    form.acroForm.addField(ref);
    page.node.addAnnot(ref);
  }
  return pdf.save({useObjectStreams: false});
}

/** A stand-in launcher that stores each copy as the next numbered file for its request. */
function launcher() {
  const stored: string[] = [],
    counts = new Map<string, number>();
  const send = async (action: string) => {
    const query = new URLSearchParams(action.slice(action.indexOf('?') + 1)),
      request = query.get('request')!,
      count = (counts.get(request) ?? 0) + 1;
    counts.set(request, count);
    stored.push(request);
    return new Response(
      JSON.stringify({filename: `${String(count).padStart(2, '0')}.pdf`, sha256: query.get('sha256')}),
      {headers: {'Content-Type': 'application/json'}}
    );
  };
  return {send, stored};
}

test("a batch of returned SAARs goes to each person's open request by the email on the form", async () => {
  const requests = [
    open('r-1', 'Rivera', 'ana.rivera@example.test'),
    open('r-2', 'Okafor', 'ana.okafor@example.test'),
    {...open('r-3', 'Shaw', 'ana.shaw@example.test'), status: 'closed' as const}
  ];
  const all = names,
    complete = await saar('Ana.Okafor@Example.test', all),
    partial = await saar('ana.rivera@example.test', names.slice(0, 4));
  const {send, stored} = launcher(),
    saves: {audit: string; requests: SaarRequest[]}[] = [],
    batches: string[][] = [];
  const files = [
    {name: 'okafor.pdf', bytes: complete},
    {name: 'rivera.pdf', bytes: partial},
    {name: 'shaw.pdf', bytes: await saar('ana.shaw@example.test', all)},
    {name: 'no-email.pdf', bytes: await saar(undefined, all)},
    {name: 'other-form.pdf', bytes: await saar('ana.rivera@example.test', [], ['Some Other Signature'])},
    {name: 'okafor-again.pdf', bytes: complete}
  ];
  const result = await addReturnedSaars(send, files, requests, templates, {
    now,
    actor,
    saves: {
      save: async (next, audit, deferred) => {
        saves.push({audit, requests: next});
        deferred.push(audit);
      },
      auditBatch: async lines => {
        batches.push(lines);
      }
    }
  });
  assert.deepEqual(
    batches,
    [saves.map(item => item.audit)],
    'each added copy is saved locally on its own; the batch writes its audit lines once, at the end'
  );
  assert.deepEqual(
    result.outcomes.map(item => [item.file, item.added]),
    [
      ['okafor.pdf', true],
      ['rivera.pdf', true],
      ['shaw.pdf', false],
      ['no-email.pdf', false],
      ['other-form.pdf', false],
      ['okafor-again.pdf', false]
    ]
  );
  assert.match(elementAt(result.outcomes, 0).message, /Okafor, Ana \(Example Org\): ready to close out/);
  assert.match(
    elementAt(result.outcomes, 1).message,
    /waiting on Account Created/,
    'a copy still missing Part IV stays at account creation'
  );
  assert.match(
    elementAt(result.outcomes, 2).message,
    /ana\.shaw@example\.test, who has no open SAAR request\. Use Start from Signed SAARs for it\./,
    'a closed request takes no more copies'
  );
  assert.match(elementAt(result.outcomes, 3).message, /no official email/);
  assert.match(
    elementAt(result.outcomes, 4).message,
    /could not be added: This PDF does not match any of this system's DD 2875 templates/
  );
  assert.match(elementAt(result.outcomes, 5).message, /already a copy/, 'the same file twice is added once');
  assert.deepEqual(stored, ['r-2', 'r-1'], 'only matched copies are stored, each under its own request');
  assert.equal(saves.length, 2, 'each added copy is saved before the next file is read');
  assert.match(
    elementAt(saves, 0).audit,
    /^SAAR COPY ADDED: Okafor, Ana \(Example Org\); okafor\.pdf stored as 01\.pdf; SHA-256 [0-9a-f]{64}; signed: .*Account Created.*; now ready to close out; added in a batch of 6$/
  );
  assert.equal(result.requests.find(item => item.id === 'r-2')?.stage, 'complete');
  assert.equal(result.requests.find(item => item.id === 'r-1')?.copies.length, 1);
  assert.deepEqual(
    elementAt(saves, 1).requests.find(item => item.id === 'r-2'),
    result.requests.find(item => item.id === 'r-2'),
    "the second save keeps the first file's copy"
  );
});

test('a failed save stops nothing already saved and is reported for that file', async () => {
  const requests = [open('r-1', 'Rivera', 'ana.rivera@example.test'), open('r-2', 'Okafor', 'ana.okafor@example.test')],
    {send} = launcher(),
    audited: string[] = [];
  let calls = 0;
  const result = await addReturnedSaars(
    send,
    [
      {name: 'a.pdf', bytes: await saar('ana.rivera@example.test', names)},
      {name: 'b.pdf', bytes: await saar('ana.okafor@example.test', names)}
    ],
    requests,
    templates,
    {
      now,
      actor,
      saves: {
        save: async (_next, audit, deferred) => {
          calls++;
          if (calls === 1) throw new Error('The share is offline.');
          deferred.push(audit);
        },
        auditBatch: async lines => {
          audited.push(...lines);
        }
      }
    }
  );
  assert.deepEqual(
    result.outcomes.map(item => item.added),
    [false, true]
  );
  assert.match(elementAt(result.outcomes, 0).message, /could not be added: The share is offline\./);
  assert.equal(result.requests.find(item => item.id === 'r-1')?.copies.length, 0, 'an unsaved copy is not counted');
  assert.equal(audited.length, 1, 'only the saved copy is audited');
  assert.match(elementAt(audited, 0), /^SAAR COPY ADDED: Okafor, Ana/);
});

test('a batch is capped so one pick cannot tie up the window', async () => {
  const {send} = launcher(),
    file = {name: 'x.pdf', bytes: new Uint8Array([1])};
  await assert.rejects(
    addReturnedSaars(
      send,
      Array.from({length: maxReturnedSaarBatch + 1}, () => file),
      [],
      templates,
      {now, actor, saves: {save: async () => {}, auditBatch: async () => {}}}
    ),
    /up to 50 SAARs/
  );
});

test('Full Access adds returned SAARs from the SAAR Requests toolbar', () => {
  const list = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8');
  assert.match(
    list,
    /\{canWrite&&send&&!draft&&<><input ref=\{returnedInput\} type="file" accept="application\/pdf,\.pdf" multiple aria-label="Add Signed Copies" disabled=\{busy\|\|!templates\} hidden onChange=\{event=>pickReturned\(event\.target\.files\)\}\/><button type="button"[^>]*onClick=\{\(\)=>returnedInput\.current\?\.click\(\)\}>Add Signed Copies…<\/button><\/>\}/
  );
  assert.match(
    list,
    /addReturnedSaars\(send,read,requests,templates,\{now:\(\)=>now\(\)\.toISOString\(\),actor,saves:batchSaves\}\)/
  );
  assert.match(
    list,
    /\.\.\.\(returnedOutcomes\?\?\[\]\)\.map\(item=>\(\{file:item\.file,result:item\.added\?'Added':'Not added',message:item\.message\}\)\)/,
    "each file's result is listed"
  );
  assert.match(list, /<summary>Each file \(\{eachFile\.length\}\)<\/summary>/, 'folded under the result line');
});
