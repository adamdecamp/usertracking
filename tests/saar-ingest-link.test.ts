import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {zipSync} from 'fflate';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {sha256Bytes} from '../app/backup-utils.ts';
import {
  ingestedSaarCandidates,
  linkIngestedSaar,
  linkIngestedSaars,
  saarRequestUser
} from '../app/application/saar-ingest-link.ts';
import {createSaarRequest, decodeSaarRequests, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import type {Artifact, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';
import {oneSaarTemplate} from './support/saar-templates.ts';

const started = '2026-12-01T15:00:00.000Z',
  actor = 'Synthetic Operator';
const newPerson = createSaarRequest(
  {
    person: {
      last: 'Rivera',
      first: 'Ana',
      middle: '',
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      designation: 'CIV'
    },
    accountType: 'General',
    privilegedTypes: [],
    justification: 'Lab access.'
  },
  {id: 'req-new', now: started, actor}
);
const existing = createSaarRequest(
  {
    userId: 'u-2',
    person: {
      last: 'Chen',
      first: 'Li',
      middle: '',
      organization: 'Example Org',
      email: 'li.chen@example.test',
      designation: 'CTR'
    },
    accountType: 'Privileged',
    privilegedTypes: ['Admin'],
    justification: 'Admin access.'
  },
  {id: 'req-existing', now: started, actor}
);
const saar = (filename: string, storedAt: string, sha256 = 'a'.repeat(64)): Artifact => ({
  kind: 'SAAR',
  filename,
  sha256,
  path: `Organizations/Example Org/SAAR/${filename}`,
  storedAt,
  source: 'Sync'
});
const user = (id: string, email: string, artifacts: Artifact[], extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 'sys',
  organization: 'Example Org',
  affiliatedOrganizations: [],
  last: 'X',
  first: 'Y',
  middle: '',
  email,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts,
  changes: [],
  exceptions: [],
  extractionProvenance: {},
  ...extra
});

const signatureNames = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const map: SaarFieldMap = {
  requester: signatureNames[0],
  securityManager: signatureNames[1],
  supervisor: signatureNames[2],
  isso: signatureNames[3],
  accountCreated: signatureNames[4]
};
const templates = oneSaarTemplate(map);
async function makeSaar(signed: readonly string[], email: string) {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage(),
    form = pdf.getForm();
  form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(email);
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
  return pdf.save({useObjectStreams: false});
}

test('a request finds its person by user ID, or a new person by the one active user with that official email', () => {
  const users = [
    user('u-1', 'Ana.Rivera@example.test', []),
    user('u-2', 'li.chen@example.test', []),
    user('u-3', 'dup@example.test', []),
    user('u-4', 'dup@example.test', [])
  ];
  assert.equal(saarRequestUser(newPerson, users, 'sys')?.id, 'u-1');
  assert.equal(saarRequestUser(existing, users, 'sys')?.id, 'u-2');
  assert.equal(
    saarRequestUser({...newPerson, person: {...newPerson.person, email: 'dup@example.test'}}, users, 'sys'),
    undefined,
    'two users with the same email are never guessed between'
  );
  assert.equal(
    saarRequestUser(newPerson, [user('u-1', 'ana.rivera@example.test', [], {disabled: true})], 'sys'),
    undefined
  );
  assert.equal(saarRequestUser(existing, users, 'other-system'), undefined);
});

test('only SAARs filed after the request started and not yet recorded are candidates', () => {
  const users = [
    user('u-1', 'ana.rivera@example.test', [
      saar('old.pdf', '2026-11-01T00:00:00.000Z'),
      saar('new.pdf', '2026-12-02T00:00:00.000Z', 'b'.repeat(64)),
      {
        kind: 'User Agreement',
        filename: 'ua.pdf',
        sha256: 'c'.repeat(64),
        path: 'x/ua.pdf',
        storedAt: '2026-12-02T00:00:00.000Z'
      },
      {...saar('nopath.pdf', '2026-12-02T00:00:00.000Z', 'd'.repeat(64)), path: undefined}
    ]),
    user('u-2', 'li.chen@example.test', [
      saar('chen.pdf', '2026-12-03T00:00:00.000Z', 'e'.repeat(64)),
      saar('chen2.pdf', '2026-12-02T12:00:00.000Z', 'f'.repeat(64))
    ])
  ];
  assert.deepEqual(
    ingestedSaarCandidates([newPerson, existing], users, 'sys').map(item => [item.requestId, item.artifact.filename]),
    [
      ['req-new', 'new.pdf'],
      ['req-existing', 'chen2.pdf'],
      ['req-existing', 'chen.pdf']
    ],
    'oldest first; an earlier SAAR, other kinds, and files without a path are ignored'
  );
  const recorded: SaarRequest = {
    ...existing,
    copies: [
      {filename: '01.pdf', sha256: 'f'.repeat(64), received: started, receivedBy: actor, signedStages: []},
      {
        filename: '02.pdf',
        sha256: '0'.repeat(64),
        received: started,
        receivedBy: actor,
        signedStages: [],
        evidence: 'CHEN.pdf'
      }
    ]
  };
  assert.deepEqual(
    ingestedSaarCandidates([recorded], users, 'sys'),
    [],
    'a SAAR already recorded by hash or by evidence name is not linked again'
  );
  assert.deepEqual(
    ingestedSaarCandidates(
      [{...newPerson, status: 'cancelled', ended: started, endedBy: actor, endReason: 'x'}],
      users,
      'sys'
    ),
    []
  );
});

test('linking reads the filed SAAR, keeps a copy, records where it came from, and moves the request on', async () => {
  const bytes = await makeSaar(signatureNames, 'ana.rivera@example.test'),
    hash = await sha256Bytes(bytes),
    users = [
      user('u-1', 'ana.rivera@example.test', [
        saar('Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf', '2026-12-02T00:00:00.000Z', hash)
      ])
    ];
  const sent: string[] = [],
    send = async (action: string) => {
      sent.push(action);
      return new Response(JSON.stringify({filename: '01.pdf', sha256: hash, size: bytes.length}), {
        headers: {'Content-Type': 'application/json'}
      });
    };
  const read: string[] = [],
    readEvidence = async (path: string) => {
      read.push(path);
      return bytes;
    };
  const candidate = elementAt(ingestedSaarCandidates([newPerson], users, 'sys'), 0);
  const result = await linkIngestedSaar(
    send,
    newPerson,
    candidate,
    templates,
    readEvidence,
    '2026-12-03T00:00:00.000Z',
    actor
  );
  assert.equal(read[0], 'Organizations/Example Org/SAAR/Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf');
  assert.match(elementAt(sent, 0), /^saar-copy\?request=req-new&sha256=/);
  assert.equal(result.request.userId, 'u-1', "a new person's request now names the user the SAAR created");
  assert.equal(result.request.stage, 'complete');
  assert.deepEqual(result.request.copies.at(-1), {
    filename: '01.pdf',
    sha256: hash,
    received: '2026-12-03T00:00:00.000Z',
    receivedBy: actor,
    signedStages: ['requester', 'securityManager', 'supervisor', 'isso', 'accountCreated'],
    evidence: 'Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf',
    size: result.request.copies.at(-1)?.size,
    matchedTemplateId: 'blank',
    matchedTemplateSha256: elementAt(templates.templates, 0).sha256
  });
  assert.ok((result.request.copies.at(-1)?.size ?? 0) > 0, 'the copy records how large it is');
  assert.match(
    result.audit,
    /^SAAR INGESTED LINKED: Rivera, Ana \(Example Org\); Rivera_Ana_.*stored as 01\.pdf; .*now ready to close out$/
  );
  assert.deepEqual(decodeSaarRequests([result.request]), [result.request], 'the linked request still decodes');
  await assert.rejects(
    linkIngestedSaar(
      send,
      newPerson,
      {...candidate, artifact: {...candidate.artifact, sha256: '0'.repeat(64)}},
      templates,
      readEvidence,
      started,
      actor
    ),
    /no longer matches the SHA-256 recorded when it was filed/
  );
});

test('linking every candidate saves each request once and reports SAARs it could not use', async () => {
  const good = await makeSaar([elementAt(signatureNames, 0)], 'li.chen@example.test'),
    other = await makeSaar([], 'someone@example.test'),
    goodHash = await sha256Bytes(good),
    otherHash = await sha256Bytes(other);
  const users = [
    user('u-2', 'li.chen@example.test', [
      saar('chen-good.pdf', '2026-12-02T00:00:00.000Z', goodHash),
      saar('chen-other.pdf', '2026-12-02T06:00:00.000Z', otherHash)
    ])
  ];
  const saves: {requests: SaarRequest[]; audit: string}[] = [],
    batches: string[][] = [],
    files = new Map([
      ['chen-good.pdf', good],
      ['chen-other.pdf', other]
    ]);
  const result = await linkIngestedSaars({
    send: async () =>
      new Response(JSON.stringify({filename: '01.pdf', sha256: goodHash, size: good.length}), {
        headers: {'Content-Type': 'application/json'}
      }),
    requests: [existing],
    users,
    systemId: 'sys',
    templates,
    readEvidence: async (_path, name) => files.get(name)!,
    now: () => new Date('2026-12-03T00:00:00.000Z'),
    actor,
    saves: {
      save: async (requests, audit, deferred) => {
        saves.push({requests, audit});
        deferred.push(audit);
      },
      auditBatch: async lines => {
        batches.push(lines);
      }
    }
  });
  assert.deepEqual(batches, [[elementAt(saves, 0).audit]], 'the linked SAAR is audited in one batch at the end');
  assert.equal(saves.length, 1);
  assert.equal(elementAt(result.requests, 0).stage, 'securityManager');
  assert.equal(result.linked.length, 1);
  assert.match(
    result.skipped.join(' '),
    /chen-other\.pdf: This SAAR is for someone@example\.test, not li\.chen@example\.test/
  );
});

test('Full Access links ingested SAARs when SAAR Requests opens and on request; copies record their evidence in the launcher too', () => {
  const component = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8'),
    validation = readSource(new URL('../portable-launcher/PortableManifestValidation.cs', import.meta.url), 'utf8');
  assert.match(
    component,
    /useEffect\(\(\)=>\{if\(!templates\|\|linkedOnOpen\.current\)return;linkedOnOpen\.current=true;[\s\S]*?else void linkIngested\(false\);?\s*\}\);/
  );
  assert.match(
    component,
    /if\(!send\|\|!readEvidence\|\|!templates\|\|!canWrite\)return;/,
    'Read-Only Access never links'
  );
  // Check Filed SAARs is in the overview, beside the requests it can move.
  assert.match(
    component,
    /\{readEvidence&&<div className="saar-panel-section"><button type="button" disabled=\{busy\|\|!templates\}[^>]*onClick=\{\(\)=>void linkIngested\(true\)\}>Check Filed SAARs<\/button><\/div>\}/
  );
  assert.match(validation, /OptionalBoundedString\(copy, "evidence", 260, "SAAR request copy"\);/);
});

test('a SAAR filed as a .pdf.zip is checked against the hash of the ZIP and linked from the PDF inside it', async () => {
  const pdf = await makeSaar([elementAt(signatureNames, 0)], 'ana.rivera@example.test'),
    zip = zipSync({'Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf': pdf}),
    zipHash = await sha256Bytes(zip),
    pdfHash = await sha256Bytes(pdf);
  const users = [
      user('u-1', 'ana.rivera@example.test', [
        saar('Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf.zip', '2026-12-02T00:00:00.000Z', zipHash)
      ])
    ],
    stored: Uint8Array[] = [];
  const send = async (_action: string, init?: RequestInit) => {
    stored.push(new Uint8Array(await new Response(init?.body).arrayBuffer()));
    return new Response(JSON.stringify({filename: '01.pdf', sha256: pdfHash, size: pdf.length}), {
      headers: {'Content-Type': 'application/json'}
    });
  };
  const candidate = elementAt(ingestedSaarCandidates([newPerson], users, 'sys'), 0);
  const result = await linkIngestedSaar(
    send,
    newPerson,
    candidate,
    templates,
    async () => zip,
    '2026-12-03T00:00:00.000Z',
    actor
  );
  assert.deepEqual(stored[0], pdf, 'the request keeps the SAAR PDF, not the ZIP');
  assert.equal(elementAt(result.request.copies, 0).evidence, 'Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf.zip');
  assert.equal(result.request.stage, 'securityManager');
  await assert.rejects(
    linkIngestedSaar(
      send,
      newPerson,
      {...candidate, artifact: {...candidate.artifact, sha256: pdfHash}},
      templates,
      async () => zip,
      started,
      actor
    ),
    /no longer matches the SHA-256 recorded/,
    "the recorded hash is the stored ZIP's"
  );
});

test('a request that is already complete is left to Close Out', () => {
  const users = [user('u-1', 'ana.rivera@example.test', [saar('new.pdf', '2026-12-02T00:00:00.000Z')])];
  assert.equal(ingestedSaarCandidates([newPerson], users, 'sys').length, 1);
  assert.deepEqual(ingestedSaarCandidates([{...newPerson, stage: 'complete'}], users, 'sys'), []);
});
