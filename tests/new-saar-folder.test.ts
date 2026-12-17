import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {zipSync} from 'fflate';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {sha256Bytes} from '../app/backup-utils.ts';
import {classifyNewSaar, startNewSaarRequestsLabel, type NewSaarContext} from '../app/application/new-saar-folder.ts';
import {addReturnedSaars} from '../app/application/saar-batch-returns.ts';
import {closeSaarRequest, saarCloseOutEvidence} from '../app/application/saar-closeout.ts';
import {ingestedSaarCandidates, linkIngestedSaars, withCopyEvidence} from '../app/application/saar-ingest-link.ts';
import {assertNotOlderCopy, newerSaarCopy, readSaarCopyForm} from '../app/application/saar-routing.ts';
import {
  createSaarRequest,
  decodeSaarRequests,
  type SaarRequest,
  type SaarRequestCopy
} from '../app/domain/saar-requests.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import type {Artifact, UserRecord} from '../app/domain/tracker-models.ts';
import {disabledSaarFilename} from '../app/filename-utils.ts';
import {elementAt} from './support/defined.ts';
import {oneSaarTemplate, saarTemplate} from './support/saar-templates.ts';

const actor = 'Synthetic Operator',
  started = '2026-12-01T15:00:00.000Z';
const names = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const disabledField = 'Part IV Row 1 Disabled By Digital Signature';
const map: SaarFieldMap = {
  requester: names[0],
  securityManager: names[1],
  supervisor: names[2],
  isso: names[3],
  accountCreated: names[4]
};
const templates = oneSaarTemplate(map);
const [requesterField = '', securityField = '', sponsorField = ''] = names;

const person = (last: string, first: string, email: string) => ({
  last,
  first,
  middle: '',
  organization: 'Example Org',
  email,
  designation: 'CIV' as const
});
const request = (id: string, last: string, first: string, email: string, copies: SaarRequestCopy[] = []) => ({
  ...createSaarRequest(
    {person: person(last, first, email), accountType: 'General', privilegedTypes: [], justification: 'Lab access.'},
    {id, now: started, actor}
  ),
  copies
});
const copy = (filename: string, sha256: string, signed: SaarRequestCopy['signedStages']): SaarRequestCopy => ({
  filename,
  sha256,
  received: started,
  receivedBy: actor,
  signedStages: signed
});
const user = (id: string, last: string, first: string, email: string, artifacts: Artifact[] = []): UserRecord => ({
  id,
  systemId: 'sys',
  organization: 'Example Org',
  affiliatedOrganizations: [],
  last,
  first,
  middle: '',
  email,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts,
  changes: [],
  exceptions: [],
  extractionProvenance: {}
});

async function makeSaar(
  signed: readonly string[],
  fields: {name?: string; organization?: string; email?: string} = {},
  signatureNames: readonly string[] = names,
  trailer = ''
) {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage(),
    form = pdf.getForm();
  if (fields.name) form.createTextField('1 NAME').setText(fields.name);
  if (fields.organization) form.createTextField('2 ORGANIZATION').setText(fields.organization);
  if (fields.email) form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(fields.email);
  for (const name of signatureNames) {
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
  const bytes = await pdf.save({useObjectStreams: false});
  if (!trailer) return bytes;
  const extra = new TextEncoder().encode(`\n${trailer}\n%%EOF\n`),
    joined = new Uint8Array(bytes.length + extra.length);
  joined.set(bytes);
  joined.set(extra, bytes.length);
  return joined;
}

const ana = {name: 'Rivera, Ana', organization: 'Example Org', email: 'ana.rivera@example.test'};
const context = (change: Partial<NewSaarContext> = {}): NewSaarContext => ({
  requests: [],
  users: [],
  systemId: 'sys',
  organizations: ['Example Org'],
  templates,
  templateNames: ['DD2875_Blank.pdf'],
  filedSaars: [],
  ...change
});
const file = (bytes: Uint8Array, filename = 'returned.pdf', folderOrganization = 'Example Org') => ({
  filename,
  bytes,
  folderOrganization
});

test('class 1: a PDF already stored as a request copy, or filed on a user, is offered for clearing', async () => {
  const bytes = await makeSaar([requesterField], ana),
    sha = await sha256Bytes(bytes),
    closed: SaarRequest = {
      ...request('req-1', 'Rivera', 'Ana', ana.email, [copy('01.pdf', '0'.repeat(64), []), copy('02.pdf', sha, [])]),
      status: 'closed',
      ended: started,
      endedBy: actor
    };
  const stored = await classifyNewSaar(file(bytes), context({requests: [closed]}));
  assert.equal(stored.class, '1');
  assert.equal(stored.text, "Already stored as copy 02 of Rivera, Ana's request");
  assert.deepEqual(stored.primary, {id: 'clear-from-folder', label: 'Clear from folder'});
  assert.equal(stored.requestId, 'req-1');
  const filed = await classifyNewSaar(
    file(bytes),
    context({
      users: [user('u-1', 'Rivera', 'Ana', ana.email)],
      filedSaars: [{pdfSha256: sha.toUpperCase(), userId: 'u-1', filename: 'Rivera_Ana_SAAR.pdf.zip'}]
    })
  );
  assert.equal(filed.class, '1');
  assert.equal(filed.text, "Already filed on Rivera, Ana's user record as Rivera_Ana_SAAR.pdf.zip");
  assert.equal(filed.primary.id, 'clear-from-folder');
});

test('class 2: a returned copy for one open request offers Add to the request, by email or by copy name', async () => {
  const open = request('req-1', 'Rivera', 'Ana', ana.email, [copy('01.pdf', '1'.repeat(64), ['requester'])]);
  const bytes = await makeSaar([requesterField, securityField, sponsorField], ana);
  const byEmail = await classifyNewSaar(file(bytes, 'scan from sponsor.pdf'), context({requests: [open]}));
  assert.equal(byEmail.class, '2');
  assert.equal(byEmail.text, 'Signed by: Requester, Security Manager, Supervisor / Sponsor. Next: ISSO / ISSM / IAO.');
  assert.deepEqual(byEmail.primary, {id: 'add-to-request', label: "Add to Ana Rivera's request"});
  assert.equal(byEmail.requestId, 'req-1');
  const byName = await classifyNewSaar(
    file(bytes, 'REWORK_Rivera_Ana_(Example_Org)_SAAR_copy_01.pdf'),
    context({requests: [open]})
  );
  assert.equal(byName.class, '2');
  assert.equal(byName.requestId, 'req-1');
  const complete = await classifyNewSaar(file(await makeSaar(names, ana)), context({requests: [open]}));
  assert.equal(complete.class, '2');
  assert.match(complete.text, /Account created\.$/);
});

test('class 2a: an older copy is offered for clearing and is never stored on any add path', async () => {
  const latest = copy('02.pdf', '2'.repeat(64), ['requester', 'securityManager', 'supervisor']),
    open = request('req-1', 'Rivera', 'Ana', ana.email, [copy('01.pdf', '1'.repeat(64), ['requester']), latest]),
    older = await makeSaar([requesterField], ana);
  const classified = await classifyNewSaar(file(older), context({requests: [open]}));
  assert.equal(classified.class, '2a');
  assert.equal(classified.text, 'Older than copy 02 (missing Security Manager, Supervisor / Sponsor)');
  assert.equal(classified.primary.id, 'clear-from-folder');

  const {copy: read} = await readSaarCopyForm(older, templates);
  assert.throws(() => assertNotOlderCopy(open, read), /older than copy 02 on the request .*It was not added\./);
  const sent: string[] = [];
  const batch = await addReturnedSaars(
    async action => {
      sent.push(action);
      return new Response('{}');
    },
    [{name: 'old.pdf', bytes: older}],
    [open],
    templates,
    {now: () => started, actor, saves: {save: async () => undefined, auditBatch: async () => undefined}}
  );
  assert.deepEqual(sent, [], 'the batch path never stores the older copy');
  assert.match(elementAt(batch.outcomes, 0).message, /older than copy 02/);
  assert.equal(elementAt(batch.requests, 0).copies.length, 2);

  const zip = zipSync({'Rivera_Ana_SAAR.pdf': older}),
    filedUser = user('u-1', 'Rivera', 'Ana', ana.email, [
      {
        kind: 'SAAR',
        filename: 'Rivera_Ana_SAAR.pdf.zip',
        sha256: await sha256Bytes(zip),
        path: 'x/Rivera_Ana_SAAR.pdf.zip',
        storedAt: '2026-12-02T00:00:00.000Z'
      }
    ]);
  // A fresh list: the assertion above narrows `sent` to an empty array.
  const ingestSent: string[] = [];
  const linked = await linkIngestedSaars({
    send: async action => {
      ingestSent.push(action);
      return new Response('{}');
    },
    requests: [open],
    users: [filedUser],
    systemId: 'sys',
    templates,
    readEvidence: async () => zip,
    now: () => new Date(started),
    actor,
    saves: {save: async () => undefined, auditBatch: async () => undefined}
  });
  assert.deepEqual(ingestSent, [], 'the ingest path never stores the older copy either');
  assert.match(linked.skipped.join(' '), /older than copy 02/);
});

test('every add path checks for an older copy before it stores one, and withReturnedSaarCopy never throws for it', () => {
  // saar-received.ts checks a request it has just created, which has no copies yet, so it is covered by construction
  // and kept for symmetry. A received SAAR for a person with an open request is refused there and goes through Add
  // Signed Copy (SaarRequestPanel.tsx), which is checked here too.
  const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
  for (const path of [
    '../app/application/saar-batch-returns.ts',
    '../app/application/saar-ingest-link.ts',
    '../app/application/saar-received.ts',
    '../app/components/SaarRequestPanel.tsx'
  ]) {
    const source = read(path),
      check = source.indexOf('assertNotOlderCopy(request,'),
      store = source.indexOf('await storeSaarCopy(send,');
    assert.ok(check > 0 && store > check, `${path} checks before it stores`);
  }
  const routing = read('../app/application/saar-routing.ts'),
    body = routing.slice(
      routing.indexOf('export function withReturnedSaarCopy'),
      routing.indexOf('export async function readSaarCopy')
    );
  assert.doesNotMatch(body, /assertNotOlderCopy|newerSaarCopy/, 'no orphan copy: the stored copy is always recorded');
});

test('class 2b: a copy name of several requests, or a form email that differs, asks which request', async () => {
  const first = request('req-1', 'Rivera', 'Ana', ana.email),
    second = request('req-2', 'Rivera', 'Ana', 'ana.rivera2@example.test');
  const several = await classifyNewSaar(
    file(await makeSaar([requesterField], ana), 'Rivera_Ana_(Example_Org)_SAAR_copy_02.pdf'),
    context({requests: [first, second]})
  );
  assert.equal(several.class, '2b');
  assert.equal(several.text, 'Matches more than one request');
  assert.deepEqual(several.primary, {id: 'choose-request', label: 'Choose Request…'});
  assert.deepEqual(several.requestIds, ['req-1', 'req-2']);
  const otherEmail = {...ana, email: 'someone.else@example.test'};
  const differs = await classifyNewSaar(
    file(await makeSaar([requesterField], otherEmail), 'Rivera_Ana_(Example_Org)_SAAR_copy_02.pdf'),
    context({requests: [first]})
  );
  assert.equal(differs.class, '2b');
  assert.equal(differs.text, 'Email differs from the request');
  const samePerson = await classifyNewSaar(
    file(await makeSaar([requesterField], otherEmail)),
    context({requests: [first]})
  );
  assert.equal(samePerson.class, '2b', 'the same person and organization under another email');
  assert.equal(samePerson.text, 'Email differs from the request');
  assert.deepEqual(samePerson.requestIds, ['req-1']);
});

test('class 3: a fully signed SAAR with no open request files on the user, or adds the user', async () => {
  const bytes = await makeSaar(names, ana);
  const known = await classifyNewSaar(file(bytes), context({users: [user('u-1', 'Rivera', 'Ana', ana.email)]}));
  assert.equal(known.class, '3');
  assert.equal(known.text, 'Completed SAAR for Rivera, Ana');
  assert.deepEqual(known.primary, {id: 'file-on-user-record', label: 'File on User Record…'});
  assert.equal(known.userId, 'u-1');
  const unknown = await classifyNewSaar(file(bytes), context());
  assert.equal(unknown.class, '3');
  assert.equal(unknown.text, 'Completed SAAR, no user record yet');
  assert.deepEqual(unknown.primary, {id: 'add-user-with-saar', label: 'Add User with this SAAR'});
  assert.equal(unknown.person?.last, 'Rivera');
});

test('class 4: a disable SAAR disables the matching user, or says no active user matches', async () => {
  const bytes = await makeSaar([...names, disabledField], ana, [...names, disabledField]);
  const known = await classifyNewSaar(file(bytes), context({users: [user('u-1', 'Rivera', 'Ana', ana.email)]}));
  assert.equal(known.class, '4');
  assert.equal(known.text, 'Disable SAAR for Rivera, Ana');
  assert.deepEqual(known.primary, {id: 'disable-user', label: 'Disable User…'});
  const unknown = await classifyNewSaar(file(bytes), context());
  assert.equal(unknown.class, '4');
  assert.equal(unknown.text, 'Disable SAAR; no active user matches this email');
  assert.deepEqual(unknown.primary, {id: 'open-pdf', label: 'Open PDF'});
  const marked = 'Rivera_Ana_(Example Org)_GEN_SAAR_DISABLED_01DEC2026.pdf';
  assert.ok(disabledSaarFilename(marked));
  const byName = await classifyNewSaar(file(await makeSaar(names, ana), marked), context());
  assert.equal(byName.class, '4', 'the DISABLED filename marker also counts');
});

test("class 5: a new request starts prefilled, with the folder's organization when the form's is unknown", async () => {
  const bytes = await makeSaar([requesterField], {...ana, organization: 'Partner Division'});
  const fresh = await classifyNewSaar(file(bytes), context());
  assert.equal(fresh.class, '5');
  assert.equal(fresh.text, 'New request. Signed by: Requester. Next: Security Manager.');
  assert.deepEqual(fresh.primary, {id: 'start-request', label: 'Start Request'});
  assert.equal(fresh.organization, 'Example Org');
  assert.equal(fresh.person?.organization, 'Example Org');
  assert.equal(fresh.formOrganization, 'Partner Division');
  const existing = await classifyNewSaar(
    file(await makeSaar([requesterField], ana)),
    context({users: [user('u-1', 'Rivera', 'Ana', ana.email)]})
  );
  assert.equal(
    existing.text,
    'New request. Signed by: Requester. Next: Security Manager. This person already has an account; if this is a modification, file it on the user record.'
  );
  assert.equal(elementAt(existing.secondary, 0).id, 'file-on-user-record');
  assert.equal(startNewSaarRequestsLabel([fresh]), 'Start Request');
  assert.equal(startNewSaarRequestsLabel([fresh, existing]), 'Start 2 Requests');
});

test('class 6: a file RAPTOR cannot read says why, and offers Open PDF', async () => {
  const reason = async (bytes: Uint8Array, filename = 'x.pdf', change: Partial<NewSaarContext> = {}) => {
    const result = await classifyNewSaar(file(bytes, filename), context(change));
    assert.equal(result.class, '6');
    assert.equal(result.organization, 'Example Org', "the folder's organization, for Move to organization folder");
    assert.deepEqual(result.primary, {id: 'open-pdf', label: 'Open PDF'});
    assert.deepEqual(
      result.secondary.map(item => item.id),
      ['clear-from-folder', 'move-to-organization-folder']
    );
    return [result.reason, result.text];
  };
  const plain = await makeSaar([], ana, []);
  assert.deepEqual(await reason(plain, 'x.txt'), ['not-pdf', 'Not a PDF']);
  assert.deepEqual(await reason(new TextEncoder().encode('not a pdf')), ['not-pdf', 'Not a PDF']);
  assert.deepEqual(await reason(new Uint8Array(25 * 1024 * 1024 + 1)), [
    'too-large',
    'Larger than 25 MB, the most a SAAR copy may be'
  ]);
  assert.deepEqual(await reason(await makeSaar([], ana, [], '%/Encrypt')), [
    'encrypted',
    'Password-protected; ask for an unlocked copy'
  ]);
  assert.deepEqual(await reason(plain), [
    'flattened',
    'RAPTOR cannot read signatures; ask for the digitally signed fillable PDF'
  ]);
  assert.deepEqual(await reason(await makeSaar([], ana, ['Signature1', 'Signature2'])), [
    'unknown-form',
    'Add its blank form in System Tools > DD 2875 Form'
  ]);
  const ambiguous = {
    templates: [
      saarTemplate(map, {id: 'a'}),
      saarTemplate({...map, supervisor: names[3], isso: names[2]}, {id: 'b', filename: 'Other.pdf'})
    ],
    defaultId: 'a'
  };
  assert.deepEqual(await reason(await makeSaar([], ana), 'x.pdf', {templates: ambiguous}), [
    'ambiguous-form',
    'Matches more than one DD 2875 template; RAPTOR will not guess'
  ]);
  assert.deepEqual(await reason(await makeSaar([], ana), 'x.pdf', {templates: {templates: [], defaultId: null}}), [
    'no-templates',
    "Set up this system's DD 2875 form in System Tools > DD 2875 Form first"
  ]);
  assert.deepEqual(await reason(await makeSaar([requesterField], {name: ana.name})), [
    'no-email',
    'No official email on the form'
  ]);
  assert.deepEqual(await reason(new TextEncoder().encode('%PDF-1.7\nbroken\n%%EOF\n')), [
    'damaged',
    'The PDF could not be opened'
  ]);
  const caseless = await classifyNewSaar(file(plain, 'x.txt', ' example org '), context());
  assert.equal(caseless.organization, 'Example Org', 'the folder matches a known organization regardless of case');
  const unknownFolder = await classifyNewSaar(file(plain, 'x.txt', ' Partner Division '), context());
  assert.equal(unknownFolder.organization, 'Partner Division', 'else the folder name, trimmed');
});

test('no double link: a copy added from New SAARs and then filed on the user record is not stored again', async () => {
  const pdf = await makeSaar([requesterField, securityField, sponsorField], ana),
    pdfSha = await sha256Bytes(pdf),
    zip = zipSync({'Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf': pdf}),
    filedName = 'Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf.zip';
  const open: SaarRequest = {
    ...request('req-1', 'Rivera', 'Ana', ana.email, [
      copy('01.pdf', pdfSha, ['requester', 'securityManager', 'supervisor'])
    ]),
    stage: 'isso'
  };
  const users = [
    user('u-1', 'Rivera', 'Ana', ana.email, [
      {
        kind: 'SAAR',
        filename: filedName,
        sha256: await sha256Bytes(zip),
        path: `x/${filedName}`,
        storedAt: '2026-12-02T00:00:00.000Z'
      }
    ])
  ];
  assert.deepEqual(
    ingestedSaarCandidates([open], users, 'sys', artifact => (artifact.filename === filedName ? pdfSha : undefined)),
    [],
    "the receipt's PDF hash equals the copy, so the filed SAAR is not a candidate"
  );
  assert.equal(
    ingestedSaarCandidates([open], users, 'sys').length,
    1,
    'without the receipt hash it is checked by its bytes'
  );
  const sent: string[] = [],
    audits: string[] = [];
  const result = await linkIngestedSaars({
    send: async action => {
      sent.push(action);
      return new Response('{}');
    },
    requests: [open],
    users,
    systemId: 'sys',
    templates,
    readEvidence: async () => zip,
    now: () => new Date(started),
    actor,
    saves: {
      save: async (_requests, audit) => {
        audits.push(audit);
      },
      auditBatch: async () => undefined
    }
  });
  assert.deepEqual(sent, [], 'no second copy is stored');
  const linked = elementAt(result.requests, 0);
  assert.equal(linked.copies.length, 1);
  assert.equal(elementAt(linked.copies, 0).evidence, filedName, 'the copy now names the filed SAAR');
  assert.equal(linked.userId, 'u-1', 'and the request is tied to its user, not only by the email lookup');
  assert.match(
    elementAt(audits, 0),
    /^SAAR INGESTED ALREADY STORED: Rivera, Ana \(Example Org\); .* is copy 01\.pdf; .*no new copy stored$/
  );
  assert.deepEqual(ingestedSaarCandidates(result.requests, users, 'sys'), [], 'and is not offered again');
  assert.deepEqual(decodeSaarRequests([linked]), [linked]);
});

test('filing records the evidence name on the completed copy when the request closes', () => {
  const complete: SaarRequest = {
    ...request('req-1', 'Rivera', 'Ana', ana.email, [
      copy('01.pdf', '1'.repeat(64), ['requester']),
      copy('02.pdf', '2'.repeat(64), ['requester', 'securityManager', 'supervisor', 'isso', 'accountCreated'])
    ]),
    stage: 'complete'
  };
  const filedName = 'Rivera_Ana_(Example Org)_GEN_SAAR_05DEC2026.pdf.zip',
    users = [
      user('u-1', 'Rivera', 'Ana', ana.email, [
        {
          kind: 'SAAR',
          filename: filedName,
          sha256: 'b'.repeat(64),
          path: `x/${filedName}`,
          storedAt: '2026-12-05T00:00:00.000Z'
        }
      ])
    ];
  const evidence = saarCloseOutEvidence(complete, users, 'sys');
  assert.ok(evidence);
  const closed = closeSaarRequest(complete, evidence, {now: '2026-12-06T00:00:00.000Z', actor}).request;
  assert.equal(elementAt(closed.copies, 1).evidence, filedName);
  assert.equal(elementAt(closed.copies, 0).evidence, undefined, 'only the completed copy is linked');
  assert.deepEqual(decodeSaarRequests([closed]), [closed]);
  const named = withCopyEvidence(complete, '02.pdf', 'First.pdf');
  assert.equal(withCopyEvidence(named, '02.pdf', 'Second.pdf'), named, 'a copy keeps the evidence it already names');
  assert.equal(withCopyEvidence(complete, '09.pdf', 'X.pdf'), complete);
});

test('a disable SAAR that matches an open request is class 4 and never offered as the request copy', async () => {
  const open = request('req-1', 'Rivera', 'Ana', ana.email, [copy('01.pdf', '1'.repeat(64), ['requester'])]),
    users = [user('u-1', 'Rivera', 'Ana', ana.email)],
    bytes = await makeSaar([...names, disabledField], ana, [...names, disabledField]);
  for (const filename of ['returned.pdf', 'Rivera_Ana_(Example_Org)_SAAR_copy_02.pdf']) {
    const result = await classifyNewSaar(file(bytes, filename), context({requests: [open], users}));
    assert.equal(result.class, '4', filename);
    assert.equal(result.text, 'Disable SAAR; it matches an open SAAR request');
    assert.deepEqual(result.primary, {id: 'open-pdf', label: 'Open PDF'});
    assert.deepEqual(
      result.secondary.map(item => item.id),
      ['clear-from-folder']
    );
    assert.deepEqual(result.requestIds, ['req-1']);
    assert.equal(result.requestId, undefined);
  }
  const byName = await classifyNewSaar(
    file(await makeSaar(names, ana), 'Rivera_Ana_(Example Org)_GEN_SAAR_DISABLED_01DEC2026.pdf'),
    context({requests: [open], users})
  );
  assert.equal(byName.class, '4', 'the DISABLED name marker counts before class 2 too');
  const otherEmail = await classifyNewSaar(
    file(
      await makeSaar([...names, disabledField], {...ana, email: 'ana.other@example.test'}, [...names, disabledField])
    ),
    context({requests: [open], users})
  );
  assert.equal(otherEmail.class, '4', 'the same person under another email is not a Choose Request either');
  assert.deepEqual(otherEmail.requestIds, ['req-1']);
});

test('two active users with the email: RAPTOR never picks one, and never offers Add User', async () => {
  const users = [user('u-1', 'Rivera', 'Ana', ana.email), user('u-2', 'Rivera', 'Ana', ana.email.toUpperCase())];
  const completed = await classifyNewSaar(file(await makeSaar(names, ana)), context({users}));
  assert.equal(completed.class, '3');
  assert.equal(completed.text, 'Completed SAAR; more than one active user has this email');
  assert.deepEqual(completed.primary, {id: 'open-pdf', label: 'Open PDF'});
  assert.deepEqual(
    completed.secondary.map(item => item.id),
    ['file-on-user-record', 'clear-from-folder']
  );
  assert.deepEqual(completed.userIds, ['u-1', 'u-2']);
  assert.equal(completed.userId, undefined);
  const disable = await classifyNewSaar(
    file(await makeSaar([...names, disabledField], ana, [...names, disabledField])),
    context({users})
  );
  assert.equal(disable.class, '4');
  assert.equal(disable.text, 'Disable SAAR; more than one active user has this email');
  assert.equal(disable.primary.id, 'open-pdf');
  assert.deepEqual(disable.userIds, ['u-1', 'u-2']);
  const fresh = await classifyNewSaar(file(await makeSaar([requesterField], ana)), context({users}));
  assert.equal(fresh.class, '5');
  assert.equal(
    fresh.text,
    'New request. Signed by: Requester. Next: Security Manager. More than one active user has this email; if this is a modification, file it on the right user record.'
  );
  assert.equal(elementAt(fresh.secondary, 0).id, 'file-on-user-record');
  assert.deepEqual(fresh.userIds, ['u-1', 'u-2']);
});

test('a disabled user record with the email: no Add User, and no claim that no record exists', async () => {
  const users = [{...user('u-1', 'Rivera', 'Ana', ana.email), disabled: true}];
  const completed = await classifyNewSaar(file(await makeSaar(names, ana)), context({users}));
  assert.equal(completed.class, '3');
  assert.equal(completed.text, 'Completed SAAR; the user record for Rivera, Ana is disabled');
  assert.deepEqual(completed.primary, {id: 'open-pdf', label: 'Open PDF'});
  assert.ok(!completed.secondary.some(item => item.id === 'add-user-with-saar'));
  assert.equal(completed.userId, undefined);
  const disable = await classifyNewSaar(
    file(await makeSaar([...names, disabledField], ana, [...names, disabledField])),
    context({users})
  );
  assert.equal(disable.class, '4');
  assert.equal(disable.text, 'Disable SAAR; the user record for Rivera, Ana is disabled');
  assert.equal(disable.primary.id, 'open-pdf');
  const fresh = await classifyNewSaar(file(await makeSaar([requesterField], ana)), context({users}));
  assert.equal(fresh.class, '5');
  assert.equal(
    fresh.text,
    'New request. Signed by: Requester. Next: Security Manager. The user record for Rivera, Ana is disabled. Re-enable the user first.'
  );
  // Starting refuses a disabled record with this email, so Start Request is not offered or counted.
  assert.deepEqual(fresh.primary, {id: 'open-pdf', label: 'Open PDF'});
  assert.deepEqual(
    fresh.secondary.map(item => item.id),
    ['clear-from-folder']
  );
  assert.equal(startNewSaarRequestsLabel([fresh, fresh]), 'Start Request');
  const twoDisabled = await classifyNewSaar(
    file(await makeSaar(names, ana)),
    context({users: [...users, {...user('u-2', 'Rivera', 'Ana', ana.email), disabled: true}]})
  );
  assert.equal(twoDisabled.text, 'Completed SAAR; every user record with this email is disabled');
});

test('an In Progress user record with the email is not an account holder: nothing is filed on it or disables it', async () => {
  const users: UserRecord[] = [{...user('u-1', 'Rivera', 'Ana', ana.email), accountStatus: 'inProgress'}];
  const completed = await classifyNewSaar(file(await makeSaar(names, ana)), context({users}));
  assert.equal(completed.class, '3');
  assert.equal(completed.text, 'Completed SAAR; the user record for Rivera, Ana is In Progress');
  assert.deepEqual(completed.primary, {id: 'open-pdf', label: 'Open PDF'});
  assert.ok(!completed.secondary.some(item => item.id === 'add-user-with-saar' || item.id === 'file-on-user-record'));
  assert.equal(completed.userId, undefined);
  const disable = await classifyNewSaar(
    file(await makeSaar([...names, disabledField], ana, [...names, disabledField])),
    context({users})
  );
  assert.equal(disable.class, '4');
  assert.equal(disable.text, 'Disable SAAR; the user record for Rivera, Ana is In Progress');
  assert.equal(disable.primary.id, 'open-pdf', 'never Disable User');
  const fresh = await classifyNewSaar(file(await makeSaar([requesterField], ana)), context({users}));
  assert.equal(fresh.class, '5');
  assert.equal(
    fresh.text,
    'New request. Signed by: Requester. Next: Security Manager. The user record for Rivera, Ana is In Progress. Continue the open request for that record instead.'
  );
  // Starting refuses an In Progress record with this email, so Start Request is not offered.
  assert.deepEqual(fresh.primary, {id: 'open-pdf', label: 'Open PDF'});
  assert.ok(!fresh.secondary.some(item => item.id === 'file-on-user-record' || item.id === 'start-request'));
  assert.equal(fresh.userId, undefined);
  // An Active user with the same email is still the account holder.
  const withActive = await classifyNewSaar(
    file(await makeSaar(names, ana)),
    context({users: [...users, user('u-2', 'Rivera', 'Ana', ana.email)]})
  );
  assert.equal(withActive.text, 'Completed SAAR for Rivera, Ana');
  assert.equal(withActive.userId, 'u-2');
  const withDisabled = await classifyNewSaar(
    file(await makeSaar(names, ana)),
    context({users: [...users, {...user('u-2', 'Rivera', 'Ana', ana.email), disabled: true}]})
  );
  assert.equal(withDisabled.text, 'Completed SAAR; every user record with this email is In Progress or disabled');
});

test('an older copy is refused against every copy on the request, not only the last one', async () => {
  const legacy = request('req-1', 'Rivera', 'Ana', ana.email, [
      copy('01.pdf', '1'.repeat(64), ['requester', 'securityManager', 'supervisor']),
      copy('02.pdf', '2'.repeat(64), ['requester'])
    ]),
    {copy: read} = await readSaarCopyForm(await makeSaar([requesterField, securityField], ana), templates);
  assert.deepEqual(newerSaarCopy(legacy, read), {copy: elementAt(legacy.copies, 0), missing: ['supervisor']});
  assert.throws(() => assertNotOlderCopy(legacy, read), /older than copy 01 .*missing Supervisor \/ Sponsor/);
  const {copy: full} = await readSaarCopyForm(await makeSaar(names, ana), templates);
  assert.equal(newerSaarCopy(legacy, full), undefined);
});

test('a refused filed SAAR is reported again each time with how the message stops', async () => {
  const pdf = await makeSaar([requesterField], ana),
    pdfSha = await sha256Bytes(pdf),
    zip = zipSync({'Rivera_Ana_SAAR.pdf': pdf}),
    artifact = (filename: string): Artifact => ({
      kind: 'SAAR',
      filename,
      sha256: '',
      path: `x/${filename}`,
      storedAt: '2026-12-02T00:00:00.000Z'
    });
  const zipSha = await sha256Bytes(zip);
  const older: SaarRequest = {
      ...request('req-1', 'Rivera', 'Ana', ana.email, [
        copy('01.pdf', '1'.repeat(64), ['requester', 'securityManager', 'supervisor'])
      ]),
      stage: 'isso'
    },
    alreadyFiled: SaarRequest = {
      ...request('req-2', 'Rivera', 'Ana', ana.email, [
        {...copy('01.pdf', pdfSha, ['requester']), evidence: 'First.pdf.zip'}
      ]),
      stage: 'securityManager'
    };
  for (const [open, hint] of [
    [
      older,
      /older than copy 01 .*It was not added\. RAPTOR checks it again each time SAAR Requests opens; this message stops once the request is complete or closed\.$/
    ],
    [
      alreadyFiled,
      /already copy 01\.pdf of the request, filed as First\.pdf\.zip\. RAPTOR checks it again each time SAAR Requests opens; this message stops once the request is complete or closed\.$/
    ]
  ] as const) {
    const users = [user('u-1', 'Rivera', 'Ana', ana.email, [{...artifact('Rivera_Ana_SAAR.pdf.zip'), sha256: zipSha}])];
    let requests: readonly SaarRequest[] = [open];
    for (const run of [1, 2]) {
      const sent: string[] = [];
      const result = await linkIngestedSaars({
        send: async action => {
          sent.push(action);
          return new Response('{}');
        },
        requests,
        users,
        systemId: 'sys',
        templates,
        readEvidence: async () => zip,
        now: () => new Date(started),
        actor,
        saves: {save: async () => undefined, auditBatch: async () => undefined}
      });
      assert.deepEqual(sent, [], `run ${run}: nothing is stored`);
      assert.deepEqual(result.linked, []);
      assert.equal(result.skipped.length, 1, `run ${run}`);
      assert.match(elementAt(result.skipped, 0), hint);
      assert.deepEqual(result.requests, [open], 'the request is unchanged');
      requests = result.requests;
    }
    const complete = {...open, stage: 'complete' as const};
    assert.deepEqual(ingestedSaarCandidates([complete], users, 'sys'), [], 'and it stops once the request is complete');
  }
});
