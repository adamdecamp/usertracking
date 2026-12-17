import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {saarCopyAttachmentName} from '../app/application/saar-routing.ts';
import {
  matchesSaarCopyName,
  matchesSaarTemplateName,
  saarCopyNamePrefix,
  saarRequestReturnMatch
} from '../app/domain/saar-request-returns.ts';
import type {SaarRequest, SaarRequestPerson} from '../app/domain/saar-requests.ts';

type Vectors = {
  names: {person: Pick<SaarRequestPerson, 'last' | 'first' | 'organization'>; copy: string; name: string}[];
  matches: {
    person: Pick<SaarRequestPerson, 'last' | 'first' | 'organization'>;
    recognized: string[];
    notRecognized: string[];
  };
};
const vectors: Vectors = JSON.parse(
  readFileSync(new URL('./fixtures/saar/copy-name-vectors.json', import.meta.url), 'utf8')
);

const sha = (digit: string) => digit.repeat(64);
function request(
  id: string,
  person: Partial<SaarRequestPerson> = {},
  extra: Partial<Pick<SaarRequest, 'status' | 'copies'>> = {}
): SaarRequest {
  return {
    id,
    created: '2026-12-01T15:00:00.000Z',
    createdBy: 'Synthetic Operator',
    person: {
      last: 'Doe',
      first: 'Jane',
      middle: '',
      organization: 'ABC',
      email: 'jane.doe@example.test',
      designation: 'CIV',
      ...person
    },
    accountType: 'General',
    privilegedTypes: [],
    justification: 'Synthetic access.',
    stage: 'accountCreated',
    stageSince: '2026-12-02T15:00:00.000Z',
    copies: [],
    drafts: [],
    status: 'open',
    ...extra
  };
}
const copy = (filename: string, sha256: string) => ({
  filename,
  sha256,
  received: '2026-12-02T15:00:00.000Z',
  receivedBy: 'Synthetic Operator',
  signedStages: []
});

test('shared vectors: the copy attachment name is rebuilt the same way for every person', () => {
  for (const vector of vectors.names) {
    const item = request('r', vector.person);
    assert.equal(saarCopyAttachmentName(item, copy(vector.copy, sha('a'))), vector.name, vector.name);
    assert.equal(`${saarCopyNamePrefix(item.person)}${vector.copy}`, vector.name);
    assert.ok(matchesSaarCopyName(vector.name, item), `${vector.name} is recognized for its own request`);
  }
});

test('shared vectors: suffixes, case and REWORK_ are allowed; other names are not copy names', () => {
  const item = request('r', vectors.matches.person);
  for (const name of vectors.matches.recognized) assert.ok(matchesSaarCopyName(name, item), name);
  for (const name of vectors.matches.notRecognized) assert.equal(matchesSaarCopyName(name, item), false, name);
});

test('a copy name of one open request matches it; closed and cancelled requests are ignored', () => {
  const open = request('open-1');
  assert.deepEqual(saarRequestReturnMatch('Doe_Jane_(ABC)_SAAR_copy_02.pdf', [open]), {
    requestIds: ['open-1'],
    how: 'copy-name',
    form: 'not-read',
    addable: false
  });
  for (const status of ['closed', 'cancelled'] as const)
    assert.equal(
      saarRequestReturnMatch('Doe_Jane_(ABC)_SAAR_copy_02.pdf', [request('ended', {}, {status})]),
      undefined,
      status
    );
});

test('a copy name shared by two open requests is ambiguous but still a match, and never addable', () => {
  const match = saarRequestReturnMatch(
    'Doe_Jane_(ABC)_SAAR_copy_02.pdf',
    [request('a'), request('b', {email: 'jane.doe2@example.test', middle: 'Q'})],
    [],
    {formRead: true, email: 'jane.doe@example.test'}
  );
  assert.deepEqual(match?.requestIds, ['a', 'b']);
  assert.equal(match?.addable, false);
});

test('a name-only match with a readable form needs that form to carry the request email', () => {
  // The ambiguous case: the email belongs to one of the matched requests, so the file still matches both.
  const both = [request('a'), request('b', {email: 'jane.doe2@example.test', middle: 'Q'})];
  assert.deepEqual(
    saarRequestReturnMatch('Doe_Jane_(ABC)_SAAR_copy_02.pdf', both, [], {
      formRead: true,
      email: 'jane.doe2@example.test'
    })?.requestIds,
    ['a', 'b']
  );
});

test('a name-only match is addable only with a present, equal email whose open request is the matched one', () => {
  const doe = request('doe'),
    other = request('other', {last: 'Roe', first: 'Rick', email: 'rick.roe@example.test'}),
    name = 'Doe_Jane_(ABC)_SAAR_copy_03.pdf',
    matchWith = (evidence: Parameters<typeof saarRequestReturnMatch>[3]) =>
      saarRequestReturnMatch(name, [doe, other], [], evidence);
  assert.deepEqual(matchWith({formRead: true, email: 'Jane.Doe@Example.test'}), {
    requestIds: ['doe'],
    how: 'copy-name',
    form: 'email-matches',
    addable: true
  });
  // A form that was read with no email, or with someone else's, is not a match: the file stays REWORK.
  assert.equal(matchWith({formRead: true}), undefined, 'no email');
  assert.equal(matchWith({formRead: true, email: 'rick.roe@example.test'}), undefined, 'another request owns it');
  assert.equal(matchWith({formRead: true, email: 'someone@example.test'}), undefined, 'no open request');
  // A form that could not be read keeps the match, never addable.
  assert.equal(matchWith({})?.form, 'not-read');
  assert.equal(matchWith({})?.addable, false);
  assert.equal(matchWith({unreadable: true})?.form, 'unreadable');
  assert.equal(matchWith({unreadable: true, formRead: true})?.form, 'unreadable');
  assert.deepEqual(
    matchWith({unreadable: true})?.requestIds,
    ['doe'],
    'an unreadable copy name still belongs to the request'
  );
});

test('identical bytes match the request that stored them, whatever the name', () => {
  const stored = request('stored', {}, {copies: [copy('02.pdf', sha('b'))]});
  assert.deepEqual(saarRequestReturnMatch('scan0001.pdf', [stored], [], {pdfSha256: sha('B')}), {
    requestIds: ['stored'],
    how: 'hash',
    form: 'stored-copy',
    addable: true
  });
  assert.equal(saarRequestReturnMatch('scan0001.pdf', [stored], [], {pdfSha256: sha('c')}), undefined);
  const ended = request('ended', {}, {status: 'closed', copies: [copy('02.pdf', sha('b'))]});
  assert.equal(saarRequestReturnMatch('scan0001.pdf', [ended], [], {pdfSha256: sha('b')}), undefined);
});

test('a returned blank form matches by its file name and a form email that owns an open request', () => {
  const doe = request('doe'),
    templates = ['DD2875_blank.pdf'];
  assert.deepEqual(
    saarRequestReturnMatch('DD2875_blank.pdf', [doe], templates, {formRead: true, email: 'jane.doe@example.test'}),
    {requestIds: ['doe'], how: 'blank-form', form: 'email-matches', addable: true}
  );
  assert.equal(
    saarRequestReturnMatch('dd2875_blank (1).pdf', [doe], templates, {formRead: true, email: 'jane.doe@example.test'})
      ?.how,
    'blank-form'
  );
  assert.equal(saarRequestReturnMatch('DD2875_blank.pdf', [doe], templates, {formRead: true}), undefined, 'no email');
  assert.equal(
    saarRequestReturnMatch('DD2875_blank.pdf', [doe], templates, {formRead: true, email: 'x@example.test'}),
    undefined,
    'an email with no open request'
  );
  assert.equal(saarRequestReturnMatch('DD2875_blank.pdf', [doe], templates, {}), undefined, 'form not read');
  assert.equal(
    saarRequestReturnMatch('DD2875_blank.pdf', [doe], [], {formRead: true, email: 'jane.doe@example.test'}),
    undefined,
    'no template names held means no blank-form match'
  );
  assert.equal(matchesSaarTemplateName('REWORK_DD2875_blank.pdf', templates), true);
  assert.equal(matchesSaarTemplateName('DD2875_blank_final.pdf', templates), false);
});

test('no open request means no match', () => {
  assert.equal(saarRequestReturnMatch('Doe_Jane_(ABC)_SAAR_copy_02.pdf', []), undefined);
});
