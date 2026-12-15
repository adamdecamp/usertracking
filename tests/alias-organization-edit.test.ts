import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {aliasOrganizationEdit} from '../app/application/recognition-alias-service.ts';

const review = readSource(new URL('../app/components/RenamerReview.tsx', import.meta.url), 'utf8');

test('an alias organization is saved only when it is a real change', () => {
  assert.equal(aliasOrganizationEdit('GOV', 'NAVY'), 'NAVY');
  assert.equal(aliasOrganizationEdit('GOV', '  NAVY \t'), 'NAVY', 'the typed organization is trimmed to one line');
  assert.equal(aliasOrganizationEdit('GOV', 'GOV'), undefined, 'an unchanged organization is not saved again');
  assert.equal(aliasOrganizationEdit('GOV', '  GOV '), undefined);
  assert.equal(aliasOrganizationEdit('GOV', '   '), undefined, 'a blank organization is never saved');
  assert.equal(
    aliasOrganizationEdit('GOV', 'O'.repeat(250))?.length,
    200,
    'a saved alias organization stays within 200 characters'
  );
});

test('the alias Organization box saves on leaving it, not on every keystroke', () => {
  assert.doesNotMatch(
    review,
    /value=\{alias\.organization\} onChange=\{event=>onEdit\(/,
    'typing must not save the alias'
  );
  assert.match(
    review,
    /<AliasOrganizationInput key=\{`\$\{alias\.id\}:\$\{alias\.organization\}`\} alias=\{alias\} onSave=\{organization=>onEdit\(alias,\{organization,artifactKind:alias\.artifactKind,userId:alias\.userId\}\)\}\/>/
  );
  assert.match(review, /onChange=\{event=>setDraft\(event\.target\.value\)\} onBlur=\{commit\}/);
  assert.match(
    review,
    /const commit=\(\)=>\{const organization=aliasOrganizationEdit\(alias\.organization,draft\);if\(organization\)onSave\(organization\);else setDraft\(alias\.organization\)\};/
  );
  assert.match(
    review,
    /if\(event\.key==='Enter'\)event\.currentTarget\.blur\(\);else if\(event\.key==='Escape'\)\{[^}]*event\.stopPropagation\(\);setDraft\(alias\.organization\)\}/
  );
});
