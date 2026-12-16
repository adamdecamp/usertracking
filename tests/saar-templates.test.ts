import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {sha256Bytes} from '../app/backup-utils.ts';
import {addReturnedSaars} from '../app/application/saar-batch-returns.ts';
import {readReceivedSaarBatch} from '../app/application/saar-batch-intake.ts';
import {openAccountCreationDraft, sharedAccountCreatedField} from '../app/application/saar-batch-send.ts';
import {
  readSaarTemplates,
  saveSaarForm,
  setSaarDefaultTemplate,
  type SaarFormRequest
} from '../app/application/saar-form-setup.ts';
import {linkIngestedSaars} from '../app/application/saar-ingest-link.ts';
import {
  readReturnedSaarCopy,
  readSaarCopyForm,
  requestSaarTemplate,
  storeSaarCopy,
  withReturnedSaarCopy
} from '../app/application/saar-routing.ts';
import {createSaarRequest, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import {
  matchSaarTemplate,
  sameSignatureFieldSet,
  saarTemplateIdPattern,
  saarTemplateLabel,
  saarTemplateProblemText,
  type SaarTemplateSet
} from '../app/domain/saar-templates.ts';
import type {Artifact, UserRecord} from '../app/domain/tracker-models.ts';
import {decodeSaarTemplatesStatus} from '../app/infrastructure/saar-form-contract.ts';
import {elementAt} from './support/defined.ts';
import {saarTemplate} from './support/saar-templates.ts';

const actor = 'Synthetic Operator',
  started = '2026-12-01T15:00:00.000Z';

/** The revision being phased in: its signature fields, in form order, and its map. */
const newNames = [
  '12 USER SIGNATURE',
  '14a SECURITY MANAGER SIGNATURE',
  '20 SUPERVISOR SIGNATURE',
  '22 ISSM SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const newMap: SaarFieldMap = {
  requester: newNames[0],
  securityManager: newNames[1],
  supervisor: newNames[2],
  isso: newNames[3],
  accountCreated: newNames[4]
};
/** The revision being phased out: other names, and the supervisor signs before the security manager. */
const oldNames = ['11 SIGNATURE', '17 SUPERVISOR SIG', '20 IAO SIG', '24 SEC MGR SIG', 'CREATED BY'];
const oldMap: SaarFieldMap = {
  requester: oldNames[0],
  supervisor: oldNames[1],
  isso: oldNames[2],
  securityManager: oldNames[3],
  accountCreated: oldNames[4]
};

/** A synthetic AcroForm DD 2875 built in memory, with the named signature fields and some of them signed. */
async function makeForm(names: readonly string[], signed: readonly string[] = [], email?: string) {
  // No metadata dates, so the same fields always give the same bytes and SHA-256, whatever second the test runs in.
  const pdf = await PDFDocument.create({updateMetadata: false}),
    page = pdf.addPage(),
    form = pdf.getForm();
  if (email !== undefined) form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(email);
  for (const name of names) {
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
    // pdf-lib types a dictionary literal narrowly; this synthetic signature widget is a plain PDF dictionary.
    const ref = pdf.context.register(pdf.context.obj(entry as never));
    form.acroForm.addField(ref);
    page.node.addAnnot(ref);
  }
  return pdf.save({useObjectStreams: false});
}

const json = (value: unknown, status = 200) =>
  new Response(JSON.stringify(value), {status, headers: {'Content-Type': 'application/json'}});

/**
 * A stand-in launcher keeping two blanks, "blank" (the old form) and "rev2" (the new one), stored SAAR copies, and
 * Outlook drafts. The default can be moved between them.
 */
async function launcher(defaultId: 'blank' | 'rev2' = 'rev2', label = 'Current form') {
  const blanks = new Map<string, Uint8Array>([
      ['blank', await makeForm(oldNames)],
      ['rev2', await makeForm(newNames)]
    ]),
    copies = new Map<string, Uint8Array>(),
    actions: string[] = [],
    drafts: Record<string, unknown>[] = [],
    state: {defaultId: string; tampered: boolean} = {defaultId, tampered: false};
  const row = async (id: string, map: SaarFieldMap, rowLabel: string) => {
    const bytes = elementAtMap(blanks, id);
    return {
      id,
      label: rowLabel,
      filename: id === 'blank' ? 'DD2875_Blank.pdf' : `DD2875_${id}.pdf`,
      sha256: state.tampered ? 'b'.repeat(64) : await sha256Bytes(bytes),
      size: bytes.length,
      saved: started,
      map,
      default: state.defaultId === id
    };
  };
  const status = async () => {
    const rows = [await row('blank', oldMap, ''), await row('rev2', newMap, label)],
      chosen = rows.find(item => item.id === state.defaultId) ?? elementAt(rows, 0);
    return {
      configured: true,
      filename: chosen.filename,
      sha256: chosen.sha256,
      size: chosen.size,
      saved: chosen.saved,
      map: chosen.map,
      default: state.defaultId,
      templates: rows
    };
  };
  const send: SaarFormRequest = async (action, init) => {
    actions.push(action);
    const url = new URL(action, 'http://launcher.test/');
    if (action === 'saar-form') return json(await status());
    if (url.pathname === '/saar-file') {
      const request = url.searchParams.get('request'),
        file = url.searchParams.get('file') ?? '';
      const bytes = request ? copies.get(`${request}/${file}`) : blanks.get(file);
      // TypeScript types Uint8Array<ArrayBufferLike> apart from BodyInit; a Uint8Array body is valid at run time.
      return bytes ? new Response(bytes as BodyInit) : new Response('Not found.', {status: 404});
    }
    if (url.pathname === '/saar-copy') {
      const request = url.searchParams.get('request') ?? '',
        bytes = new Uint8Array(await new Response(init?.body).arrayBuffer()),
        count = [...copies.keys()].filter(key => key.startsWith(`${request}/`)).length + 1,
        filename = `${String(count).padStart(2, '0')}.pdf`;
      copies.set(`${request}/${filename}`, bytes);
      return json({filename, sha256: url.searchParams.get('sha256'), size: bytes.length});
    }
    if (action === 'outlook-draft') {
      drafts.push(JSON.parse(String(init?.body)));
      return json({operationId: 'OP1'});
    }
    return new Response('Unknown action.', {status: 400});
  };
  return {send, actions, drafts, state, blanks};
}

function elementAtMap<T>(map: Map<string, T>, key: string): T {
  const value = map.get(key);
  if (value === undefined) throw new Error(`No ${key} in the test launcher.`);
  return value;
}

const requestFor = (id: string, email: string, last = 'Doe'): SaarRequest =>
  createSaarRequest(
    {
      person: {last, first: 'Jane', middle: '', organization: 'Example Org', email, designation: 'CIV'},
      accountType: 'General',
      privilegedTypes: [],
      justification: 'Lab access.'
    },
    {id, now: started, actor}
  );

test('the matcher takes the one template whose mapped fields are on the copy', () => {
  const older = saarTemplate(oldMap),
    newer = saarTemplate(newMap, {id: 'rev2', filename: 'DD2875_rev2.pdf', label: 'Current form'});
  const match = matchSaarTemplate(oldNames, [older, newer], 'rev2');
  assert.ok('template' in match && match.template.id === 'blank');
  const none = matchSaarTemplate(['Signature1'], [older, newer], 'rev2');
  assert.ok('problem' in none && none.problem === 'none');
  assert.deepEqual(none.missing, [
    {label: 'DD 2875 (first template)', names: [oldNames[0], oldNames[1], oldNames[2], oldNames[3], oldNames[4]]},
    {label: 'Current form', names: [newNames[0], newNames[2], newNames[3], newNames[1], newNames[4]]}
  ]);
  assert.deepEqual(matchSaarTemplate(oldNames, [], null), {problem: 'none', missing: []});
});

test('templates with identical maps read the same, so the default is used; different maps are told apart only by the exact field set', () => {
  const first = saarTemplate(newMap, {fields: [...newNames, 'Extra A']}),
    second = saarTemplate(newMap, {id: 'rev2', filename: 'DD2875_rev2.pdf', fields: [...newNames, 'Extra B']});
  const same = matchSaarTemplate([...newNames, 'Extra C'], [first, second], 'rev2');
  assert.ok('template' in same && same.template.id === 'rev2', 'identical maps take the default');
  const noDefault = matchSaarTemplate([...newNames, 'Extra C'], [first, second], null);
  assert.ok('template' in noDefault && noDefault.template.id === 'blank', 'or the first when the default is neither');
  // Two forms whose mapped names are all on a copy, mapped to different stages.
  const swapped = {...newMap, supervisor: newNames[3], isso: newNames[2]},
    a = saarTemplate(newMap, {fields: [...newNames, 'Extra A'], label: 'Form A'}),
    b = saarTemplate(swapped, {id: 'rev3', filename: 'DD2875_rev3.pdf', fields: [...newNames], label: 'Form B'});
  const exact = matchSaarTemplate([...newNames], [a, b], 'blank');
  assert.ok('template' in exact && exact.template.id === 'rev3', 'the exact signature field set decides');
  assert.deepEqual(matchSaarTemplate([...newNames, 'Signed Later'], [a, b], 'blank'), {
    problem: 'ambiguous',
    labels: ['Form A', 'Form B']
  });
  assert.ok(sameSignatureFieldSet(['A', 'B'], ['B', 'A', 'A']));
  assert.ok(!sameSignatureFieldSet(['A', 'B'], ['A', 'B', 'C']));
  const exactNone = matchSaarTemplate([], [saarTemplate(newMap)], null);
  assert.ok('problem' in exactNone, 'a template with no known fields never matches a copy with none by "exact set"');
});

test('template ids and labels follow the shared contract', () => {
  for (const id of ['blank', 'rev2', 'rev9', 'rev10', 'rev9999']) assert.ok(saarTemplateIdPattern.test(id), id);
  for (const id of ['rev1', 'rev0', 'rev02', 'REV2', 'rev10000', '../x', 'templates', 'Blank', ''])
    assert.ok(!saarTemplateIdPattern.test(id), id);
  assert.equal(saarTemplateLabel({id: 'blank', label: '', filename: 'DD2875_Blank.pdf'}), 'DD 2875 (first template)');
  assert.equal(saarTemplateLabel({id: 'rev2', label: '', filename: 'DD2875_rev2.pdf'}), 'DD2875_rev2.pdf');
  assert.equal(saarTemplateLabel({id: 'rev2', label: 'Current form', filename: 'DD2875_rev2.pdf'}), 'Current form');
});

test("a launcher reply with one form is read as the template 'blank'; a template list keeps problem rows apart", () => {
  const single = {
    configured: true,
    filename: 'DD2875_Blank.pdf',
    sha256: 'a'.repeat(64),
    size: 10,
    saved: started,
    map: newMap
  };
  assert.deepEqual(decodeSaarTemplatesStatus(single), {
    form: single,
    defaultId: 'blank',
    templates: [{id: 'blank', label: '', ...single}],
    problems: []
  });
  assert.deepEqual(decodeSaarTemplatesStatus({configured: false, problem: 'Set up the form again.'}), {
    form: {configured: false, problem: 'Set up the form again.'},
    defaultId: null,
    templates: [],
    problems: [{id: 'blank', filename: 'DD2875_Blank.pdf', problem: 'Set up the form again.'}]
  });
  assert.deepEqual(decodeSaarTemplatesStatus({configured: false}).problems, []);
  const listed = decodeSaarTemplatesStatus({
    ...single,
    default: 'blank',
    templates: [
      {...single, id: 'blank', label: '  Previous form ', default: true},
      {id: 'rev2', filename: 'DD2875_rev2.pdf', problem: 'Template\\DD2875_rev2.pdf was changed by hand.'}
    ]
  });
  assert.equal(listed.defaultId, 'blank');
  assert.deepEqual(
    listed.templates.map(item => [item.id, item.label]),
    [['blank', 'Previous form']]
  );
  assert.deepEqual(listed.problems, [
    {id: 'rev2', filename: 'DD2875_rev2.pdf', problem: 'Template\\DD2875_rev2.pdf was changed by hand.'}
  ]);
  assert.equal(
    decodeSaarTemplatesStatus({...single, default: 'rev2', templates: [{...single, id: 'blank'}]}).defaultId,
    null,
    'a default that is not usable is never offered'
  );
  const row = {...single, id: 'rev2', filename: 'DD2875_rev2.pdf'};
  const cases: [unknown, RegExp][] = [
    [{...row, label: 'x'.repeat(81)}, /label/],
    [{...row, label: 'tab\there'}, /label/],
    [{...row, filename: `${'x'.repeat(181)}.pdf`}, /filename/],
    [{...row, size: 25 * 1024 * 1024 + 1}, /size/],
    [{...row, sha256: 'xyz'}, /SHA-256/],
    [{...row, id: '../x'}, /template id/],
    [{...row, map: {approver: 'X'}}, /known signature stage/]
  ];
  for (const [bad, pattern] of cases)
    assert.throws(() => decodeSaarTemplatesStatus({...single, templates: [bad]}), pattern);
  assert.throws(() => decodeSaarTemplatesStatus({...single, templates: [row, row]}), /template id used once/);
  assert.throws(() => decodeSaarTemplatesStatus({...single, templates: {}}), /array of DD 2875 templates/);
});

test('the replies the launcher writes decode as written, and each problem names its file once', () => {
  // The exact shapes PortableSaarTemplates.cs serializes: no forms yet, and two forms plus two with a problem.
  assert.deepEqual(decodeSaarTemplatesStatus(JSON.parse('{"configured":false,"default":null,"templates":[]}')), {
    form: {configured: false},
    defaultId: null,
    templates: [],
    problems: []
  });
  const hash = 'b'.repeat(64),
    usable = (id: string, label: string, sha256: string, isDefault: boolean) => ({
      id,
      label,
      filename: id === 'blank' ? 'DD2875_Blank.pdf' : `DD2875_${id}.pdf`,
      sha256,
      size: 2048,
      saved: started,
      map: newMap,
      default: isDefault
    }),
    reply = JSON.parse(
      JSON.stringify({
        configured: true,
        filename: 'DD2875_rev2.pdf',
        sha256: hash,
        size: 2048,
        saved: started,
        map: newMap,
        default: 'rev2',
        templates: [
          usable('blank', '', 'c'.repeat(64), false),
          usable('rev2', 'Current form', hash, true),
          {
            id: 'rev3',
            filename: 'DD2875_rev3.pdf',
            problem:
              'Template\\DD2875_rev3.pdf changed after it was set up, so its signature map no longer applies. Set up the form again.'
          },
          {
            id: 'rev4',
            filename: 'DD2875_rev4.pdf',
            problem: 'The DD 2875 signature map has no field for the isso stage. Set up the form again.'
          }
        ]
      })
    ),
    status = decodeSaarTemplatesStatus(reply);
  assert.equal(status.defaultId, 'rev2');
  assert.deepEqual(
    status.templates.map(item => [item.id, saarTemplateLabel(item)]),
    [
      ['blank', 'DD 2875 (first template)'],
      ['rev2', 'Current form']
    ]
  );
  assert.deepEqual(status.problems.map(saarTemplateProblemText), [
    'Template\\DD2875_rev3.pdf changed after it was set up, so its signature map no longer applies. Set up the form again.',
    'Template\\DD2875_rev4.pdf: The DD 2875 signature map has no field for the isso stage. Set up the form again.'
  ]);
  // The launcher refuses any control character in a label, C1 included, so the client does too.
  assert.throws(
    () => decodeSaarTemplatesStatus({...reply, templates: [usable('rev2', 'a\u0085b', hash, true)]}),
    /label/
  );
});

test("each template's blank is downloaded by its id, checked against its SHA-256, and read once", async () => {
  const {send, actions, state} = await launcher();
  const read = await readSaarTemplates(send);
  assert.deepEqual(
    read.templates.map(item => [item.id, item.fields]),
    [
      ['blank', oldNames],
      ['rev2', newNames]
    ]
  );
  assert.equal(read.defaultId, 'rev2');
  assert.deepEqual(read.problems, []);
  assert.deepEqual(actions, ['saar-form', 'saar-file?file=blank', 'saar-file?file=rev2']);
  actions.length = 0;
  await readSaarTemplates(send);
  assert.deepEqual(actions, ['saar-form'], 'a blank already read is not downloaded again');
  // A blank that no longer matches its hash is still usable by its map, and the problem is listed.
  state.tampered = true;
  const broken = await readSaarTemplates(send);
  assert.equal(broken.templates.length, 2);
  assert.match(elementAt(broken.problems, 0).problem, /no longer matches the SHA-256/);
});

test('a blank that could not be read is not downloaded again, and one template is used without reading anything', async () => {
  const {send, actions, state} = await launcher();
  state.tampered = true;
  const first = await readSaarTemplates(send);
  assert.equal(first.problems.length, 2);
  actions.length = 0;
  const again = await readSaarTemplates(send);
  assert.deepEqual(actions, ['saar-form'], 'a blank that did not match its hash is remembered for the session');
  assert.deepEqual(
    again.problems.map(item => [item.id, item.problem]),
    first.problems.map(item => [item.id, item.problem])
  );
  const single: string[] = [],
    one = saarTemplate(newMap, {sha256: 'c'.repeat(64)}),
    stub: SaarFormRequest = async action => {
      single.push(action);
      return new Response(
        JSON.stringify({
          configured: true,
          filename: one.filename,
          sha256: one.sha256,
          size: one.size,
          saved: one.saved,
          map: one.map,
          default: 'blank',
          templates: [{...one, fields: undefined, default: true}]
        }),
        {headers: {'Content-Type': 'application/json'}}
      );
    };
  const read = await readSaarTemplates(stub, {readSingleBlank: false});
  assert.deepEqual(single, ['saar-form'], 'one stored template: its blank is not downloaded for the request list');
  assert.deepEqual(
    read.templates.map(item => item.id),
    ['blank']
  );
  const withCopy: SaarRequest = {
    ...requestFor('req-one', 'jane.doe@example.test'),
    copies: [{filename: '01.pdf', sha256: 'd'.repeat(64), received: started, receivedBy: actor, signedStages: []}]
  };
  assert.equal(
    await requestSaarTemplate(stub, withCopy, {templates: read.templates, defaultId: 'blank'}),
    read.templates[0],
    "one stored template is every request's template, without reading its copy"
  );
  assert.deepEqual(single, ['saar-form']);
});

test('a label with a bidi override, a zero-width character, a line separator or a semicolon is refused', async () => {
  const {send} = await launcher();
  for (const label of ['2022\u202Erevision', '2022\u200Brevision', 'a\u2028b', 'x; SHA-256 0'])
    await assert.rejects(
      saveSaarForm(
        send,
        await makeForm(['Signature A', 'Signature B', 'Signature C', 'Signature D', 'Signature E']),
        {
          requester: 'Signature A',
          supervisor: 'Signature B',
          isso: 'Signature C',
          securityManager: 'Signature D',
          accountCreated: 'Signature E'
        },
        {label}
      ),
      /80 characters of plain text, with no semicolon/
    );
  const reply = {
    configured: false,
    default: null,
    templates: [
      {
        id: 'blank',
        label: 'x; SHA-256 0',
        filename: 'DD2875_Blank.pdf',
        sha256: 'a'.repeat(64),
        size: 10,
        saved: started,
        map: newMap,
        default: false
      }
    ]
  };
  assert.throws(() => decodeSaarTemplatesStatus(reply), /label/);
});

test('saving refuses a form another template already holds, or one with the same signature fields', async () => {
  const {send, actions} = await launcher();
  const posted: Record<string, unknown>[] = [];
  const recording: SaarFormRequest = async (action, init) => {
    if (init?.method === 'POST') posted.push(JSON.parse(String(init.body)));
    return send(action, init);
  };
  await assert.rejects(
    saveSaarForm(recording, await makeForm(newNames), newMap),
    /This form is already stored as Current form\./
  );
  const sameFields = await makeForm([...newNames].reverse());
  await assert.rejects(
    saveSaarForm(recording, sameFields, newMap),
    /This is the same form as Current form; use Replace on that template\./
  );
  assert.equal(posted.length, 0, 'nothing refused reaches the launcher');
  await saveSaarForm(recording, sameFields, newMap, {id: 'rev2', label: ' Current form ', makeDefault: true});
  assert.deepEqual(
    Object.keys(elementAt(posted, 0)).sort(),
    ['id', 'label', 'makeDefault', 'map', 'pdf', 'sha256'],
    'replacing a template with the same fields is allowed'
  );
  assert.equal(elementAt(posted, 0).label, 'Current form');
  assert.equal(elementAt(posted, 0).id, 'rev2');
  const third = await makeForm(['Signature A', 'Signature B', 'Signature C', 'Signature D', 'Signature E']);
  const thirdMap = {
    requester: 'Signature A',
    supervisor: 'Signature B',
    isso: 'Signature C',
    securityManager: 'Signature D',
    accountCreated: 'Signature E'
  };
  await saveSaarForm(recording, third, thirdMap, {label: 'Another form'});
  assert.equal(elementAt(posted, 1).id, undefined, 'without an id the form is added');
  await assert.rejects(saveSaarForm(recording, third, thirdMap, {id: 'rev7'}), /no longer stored/);
  await assert.rejects(saveSaarForm(recording, third, thirdMap, {id: '../x'}), /not a DD 2875 template/);
  await assert.rejects(saveSaarForm(recording, third, thirdMap, {label: 'x'.repeat(81)}), /80 characters/);
  actions.length = 0;
  await setSaarDefaultTemplate(recording, 'blank');
  assert.deepEqual(posted.at(-1), {op: 'default', id: 'blank'});
  await assert.rejects(setSaarDefaultTemplate(recording, 'rev1'), /not a DD 2875 template/);
});

test('with both forms stored, an old returned copy is read with the old map and a new one with the new map', async () => {
  const {send} = await launcher();
  const templates: SaarTemplateSet = await readSaarTemplates(send);
  const request = requestFor('req-old', 'jane.doe@example.test');
  const old = await readReturnedSaarCopy(
    await makeForm(oldNames, oldNames.slice(0, 2), 'jane.doe@example.test'),
    templates,
    request
  );
  assert.equal(old.template.id, 'blank');
  const stored = await storeSaarCopy(send, request, old.bytes);
  const next = withReturnedSaarCopy(request, stored, old, started, actor);
  assert.deepEqual(elementAt(next.copies, 0).signedStages, ['requester', 'supervisor']);
  assert.equal(next.stage, 'isso', 'on the old form the IAO signs after the supervisor');
  const fresh = await readReturnedSaarCopy(
    await makeForm(newNames, newNames.slice(0, 2), 'jane.doe@example.test'),
    templates,
    request
  );
  assert.equal(fresh.template.id, 'rev2');
  const afterNew = withReturnedSaarCopy(request, stored, fresh, started, actor);
  assert.deepEqual(elementAt(afterNew.copies, 0).signedStages, ['requester', 'securityManager']);
  assert.equal(afterNew.stage, 'supervisor');
  const read = await readSaarCopyForm(await makeForm(oldNames), templates);
  assert.deepEqual(read.map, oldMap);
  assert.equal(read.template.id, 'blank');
});

test('an open request whose first copy was the old form still advances on the next old copy after the default moves', async () => {
  const {send, state} = await launcher('blank');
  let templates = await readSaarTemplates(send);
  const request = requestFor('req-move', 'jane.doe@example.test');
  const first = await readReturnedSaarCopy(
    await makeForm(oldNames, oldNames.slice(0, 1), 'jane.doe@example.test'),
    templates,
    request
  );
  const withFirst = withReturnedSaarCopy(
    request,
    await storeSaarCopy(send, request, first.bytes),
    first,
    started,
    actor
  );
  assert.equal(withFirst.stage, 'supervisor');
  state.defaultId = 'rev2';
  templates = await readSaarTemplates(send);
  assert.equal(templates.defaultId, 'rev2');
  assert.deepEqual(
    (await requestSaarTemplate(send, withFirst, templates))?.map,
    oldMap,
    "the request's map still comes from its old copy"
  );
  assert.deepEqual((await requestSaarTemplate(send, request, templates))?.map, newMap, 'no copy: the default');
  const second = await readReturnedSaarCopy(
    await makeForm(oldNames, oldNames.slice(0, 3), 'jane.doe@example.test'),
    templates,
    withFirst
  );
  const withSecond = withReturnedSaarCopy(
    withFirst,
    await storeSaarCopy(send, withFirst, second.bytes),
    second,
    started,
    actor
  );
  assert.deepEqual(elementAt(withSecond.copies, 1).signedStages, ['requester', 'supervisor', 'isso']);
  assert.equal(withSecond.stage, 'securityManager');
});

test('a PDF on no stored form is refused everywhere a SAAR comes in, and the message says how to fix it', async () => {
  const {send} = await launcher();
  const templates = await readSaarTemplates(send),
    other = await makeForm(['Signature1', 'Signature2'], [], 'jane.doe@example.test'),
    request = requestFor('req-x', 'jane.doe@example.test'),
    fix =
      /does not match any of this system's DD 2875 templates \(DD 2875 \(first template\): missing "11 SIGNATURE", .*; Current form: missing "12 USER SIGNATURE", .*\)\. Add its blank form in System Tools > DD 2875 Form\./;
  await assert.rejects(readReturnedSaarCopy(other, templates, request), fix);
  const returned = await addReturnedSaars(send, [{name: 'other.pdf', bytes: other}], [request], templates, {
    now: () => started,
    actor,
    saves: {save: async () => {}, auditBatch: async () => {}}
  });
  assert.match(elementAt(returned.outcomes, 0).message, fix);
  const rows = await readReceivedSaarBatch([{name: 'other.pdf', bytes: other}], templates, {
    users: [],
    systemId: 'sys',
    organizations: [],
    requests: []
  });
  assert.match(elementAt(rows, 0).problem ?? '', fix);
  const filed: Artifact = {
    kind: 'SAAR',
    filename: 'Doe_Jane_(Example Org)_GEN_SAAR_02DEC2026.pdf',
    sha256: await sha256Bytes(other),
    path: 'Organizations/Example Org/SAAR/Doe_Jane_(Example Org)_GEN_SAAR_02DEC2026.pdf',
    storedAt: '2026-12-02T00:00:00.000Z',
    source: 'Sync'
  };
  const person: UserRecord = {
    id: 'u-1',
    systemId: 'sys',
    organization: 'Example Org',
    affiliatedOrganizations: [],
    last: 'Doe',
    first: 'Jane',
    middle: '',
    email: 'jane.doe@example.test',
    disabled: false,
    roles: ['General'],
    privilegedUsernames: [],
    privilegedTypes: [],
    artifacts: [filed],
    changes: [],
    exceptions: [],
    extractionProvenance: {}
  };
  let evidenceReads = 0;
  const link = () =>
    linkIngestedSaars({
      send,
      requests: [request],
      users: [person],
      systemId: 'sys',
      templates,
      readEvidence: async () => {
        evidenceReads++;
        return other;
      },
      now: () => new Date('2026-12-03T00:00:00.000Z'),
      actor,
      saves: {save: async () => {}, auditBatch: async () => {}}
    });
  const linked = await link();
  assert.deepEqual(linked.linked, []);
  assert.match(elementAt(linked.skipped, 0), fix);
  assert.match(
    elementAt(linked.skipped, 0),
    /RAPTOR reads it again once a DD 2875 form is added or replaced, or after RAPTOR restarts; this message stops once its blank form is added and it is linked\.$/
  );
  const again = await link();
  assert.equal(evidenceReads, 1, 'a filed SAAR that matched no template is not downloaded again on the next open');
  assert.deepEqual(again.skipped, linked.skipped, 'it is still listed with the same reason');
  await linkIngestedSaars({
    send,
    requests: [request],
    users: [person],
    systemId: 'sys',
    templates: {...templates, templates: templates.templates.map(item => ({...item, sha256: 'f'.repeat(64)}))},
    readEvidence: async () => {
      evidenceReads++;
      return other;
    },
    now: () => new Date('2026-12-03T00:00:00.000Z'),
    actor,
    saves: {save: async () => {}, auditBatch: async () => {}}
  });
  assert.equal(evidenceReads, 2, 'a replaced template makes RAPTOR read it again');
});

test('a copy that two stored forms would read differently is refused, never guessed', async () => {
  const swapped = {...newMap, supervisor: newNames[3], isso: newNames[2]};
  const templates: SaarTemplateSet = {
    templates: [
      saarTemplate(newMap, {fields: [...newNames, 'Extra A'], label: 'Form A'}),
      saarTemplate(swapped, {
        id: 'rev2',
        filename: 'DD2875_rev2.pdf',
        fields: [...newNames, 'Extra B'],
        label: 'Form B'
      })
    ],
    defaultId: 'blank'
  };
  await assert.rejects(
    readSaarCopyForm(await makeForm(newNames), templates),
    /^Error: This PDF matches more than one DD 2875 template \(Form A, Form B\), and RAPTOR will not guess\. Ask for the copy as returned, or fix the templates\.$/
  );
});

test('confirmations name the template only when the system keeps more than one', async () => {
  const {send} = await launcher();
  const both = await readSaarTemplates(send),
    one: SaarTemplateSet = {templates: [elementAt(both.templates, 1)], defaultId: 'rev2'},
    bytes = await makeForm(newNames, newNames.slice(0, 1), 'jane.doe@example.test');
  const several = await addReturnedSaars(
    send,
    [{name: 'jane.pdf', bytes}],
    [requestFor('req-a', 'jane.doe@example.test')],
    both,
    {now: () => started, actor, saves: {save: async () => {}, auditBatch: async () => {}}}
  );
  assert.match(elementAt(several.outcomes, 0).message, / It was read with template Current form\.$/);
  const audits: string[] = [];
  const single = await addReturnedSaars(
    send,
    [{name: 'jane.pdf', bytes}],
    [requestFor('req-b', 'jane.doe@example.test')],
    one,
    {
      now: () => started,
      actor,
      saves: {
        save: async (_next, audit) => {
          audits.push(audit);
        },
        auditBatch: async () => {}
      }
    }
  );
  assert.doesNotMatch(elementAt(single.outcomes, 0).message, /template/);
  assert.doesNotMatch(elementAt(audits, 0), /template/);
});

test('an account-creation batch names the Part IV field only when every SAAR in it uses the same one', async () => {
  const {send, drafts} = await launcher();
  const templates = await readSaarTemplates(send);
  const ready = async (id: string, email: string, names: readonly string[]) => {
    const request = requestFor(id, email, id);
    const read = await readReturnedSaarCopy(await makeForm(names, names.slice(0, 4), email), templates, request);
    return withReturnedSaarCopy(request, await storeSaarCopy(send, request, read.bytes), read, started, actor);
  };
  const onOld = await ready('Old', 'old.doe@example.test', oldNames),
    onNew = await ready('New', 'new.doe@example.test', newNames),
    alsoNew = await ready('Newer', 'newer.doe@example.test', newNames);
  const field = async (requests: SaarRequest[]) => {
    const maps = [];
    for (const request of requests) maps.push((await requestSaarTemplate(send, request, templates))?.map);
    return sharedAccountCreatedField(maps);
  };
  assert.equal(await field([onNew, alsoNew]), newMap.accountCreated);
  assert.equal(await field([onOld, onNew]), undefined, 'a batch mixing the two forms names no field');
  assert.equal(sharedAccountCreatedField([newMap, undefined]), undefined, 'nor one whose template is unknown');
  await openAccountCreationDraft(send, [onOld, onNew], 'admin@example.test', 'Lab System', await field([onOld, onNew]));
  const body = String(elementAt(drafts, 0).body);
  assert.match(body, /sign Part IV "Created By" on each SAAR/);
  assert.doesNotMatch(body, /field\)/);
});

test('every read path uses the matched template; Read-Only Access sees the template list but no buttons', () => {
  const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
  const setup = read('../app/components/SaarFormSetup.tsx'),
    list = read('../app/components/SaarRequests.tsx'),
    actions = read('../app/components/SaarRequestActions.tsx'),
    routing = read('../app/application/saar-routing.ts');
  assert.match(setup, /\{canWrite&&request&&<>/, 'Add Blank DD 2875 is for Full Access only');
  assert.match(
    setup,
    /\{canWrite&&request&&<span className="directory-actions"><button[\s\S]*?>Replace…<\/button>\{template&&!isDefault&&<button[\s\S]*?>Make Default<\/button>\}<\/span>\}/,
    'Replace and Make Default are for Full Access only'
  );
  assert.ok(
    setup.indexOf('<button') > setup.indexOf('{canWrite&&request&&'),
    'no button is drawn before the Full Access check'
  );
  assert.equal(
    (setup.match(/<button/g) ?? []).length,
    5,
    'Replace, Make Default, Add, Cancel and Save are the only buttons'
  );
  assert.match(setup, />\{busy&&!chosen\?'Reading…':'Add Blank DD 2875…'\}</);
  assert.match(setup, /Use for New Requests/);
  assert.match(list, /readSaarTemplates\(send,\{readSingleBlank:false\}\)/);
  assert.doesNotMatch(list, /\bmap=\{/, 'no single map is passed down any more');
  assert.match(list, /templates=\{templates\}/);
  assert.match(actions, /requestSaarTemplate\(latest\.current\.send,latest\.current\.request,templates\)/);
  assert.match(actions, /\.filter\(key=>!map\|\|!!map\[key\]\)/, "the stage list follows the request's own map");
  assert.match(routing, /signedSaarStages\(read\.map,read\.signedFieldNames,read\.formFieldOrder\)/);
  assert.match(routing, /\{templateTypes:\['saar-form'\]\}/, 'new requests attach the default template');
});
