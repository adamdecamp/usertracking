import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {
  decodeOrganizationNoticePolicies,
  describeNoticePolicyChanges,
  normalizeNoticePolicy,
  noticePolicyFor,
  parseGroupEmails,
  withNoticePolicy
} from '../app/domain/organization-notice-policy.ts';
import {describeSystemEdit} from '../app/application/system-edit.ts';
import {currentManifestVersion, migrateManifestPayload, rollbackManifestV12ToV11} from '../app/data-migrations.ts';
import {applicationVersion} from '../app/version.ts';
import {elementAt} from './support/defined.ts';

const policy = {organization: 'Example Org', groupEmails: ['accounts@example.test']};

test('decodes valid policies and refuses malformed ones', () => {
  assert.deepEqual(decodeOrganizationNoticePolicies([policy]), [policy]);
  assert.deepEqual(decodeOrganizationNoticePolicies([]), []);
  for (const bad of [
    'none',
    [{...policy, groupEmails: []}],
    [{...policy, groupEmails: ['nobody']}],
    [{...policy, groupEmails: ['a@example.test', 'A@example.test']}],
    [{...policy, groupEmails: ['a@x.test', 'b@x.test', 'c@x.test', 'd@x.test', 'e@x.test']}],
    [{...policy, organization: ' '}],
    [policy, {...policy, organization: 'EXAMPLE ORG'}]
  ])
    assert.equal(decodeOrganizationNoticePolicies(bad), undefined, JSON.stringify(bad));
});

test('the editor needs a known organization and at least one valid group email', () => {
  assert.deepEqual(parseGroupEmails('a@example.test; b@example.test,c@example.test'), [
    'a@example.test',
    'b@example.test',
    'c@example.test'
  ]);
  assert.deepEqual(
    normalizeNoticePolicy(
      {organization: 'example org', groupEmails: ['Accounts@Example.test', 'accounts@example.test']},
      ['Example Org']
    ),
    policy
  );
  assert.throws(() => normalizeNoticePolicy({organization: 'Other', groupEmails: ['a@example.test']}, ['Example Org']));
  assert.throws(
    () => normalizeNoticePolicy({organization: 'Example Org', groupEmails: []}, ['Example Org']),
    /group email/
  );
  assert.throws(
    () => normalizeNoticePolicy({organization: 'Example Org', groupEmails: ['nobody']}, ['Example Org']),
    /not a valid email/
  );
});

test('policies are found by organization in any case and replaced or removed one at a time', () => {
  assert.deepEqual(noticePolicyFor([policy], 'EXAMPLE ORG'), policy);
  assert.equal(noticePolicyFor([policy], 'Partner Org'), undefined);
  const partner = {organization: 'Partner Org', groupEmails: ['p@partner.example.test']};
  assert.deepEqual(withNoticePolicy([partner], 'Example Org', policy), [policy, partner]);
  assert.deepEqual(withNoticePolicy([policy, partner], 'example org', undefined), [partner]);
});

test('every policy change is described for the system-edit audit', () => {
  const system = {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false};
  assert.match(
    describeSystemEdit(system, {...system, organizationNoticePolicies: [policy]}),
    /TURN OFF DIRECT USER EMAIL: organization Example Org; notices go to group email accounts@example\.test/
  );
  assert.match(
    describeNoticePolicyChanges([policy], [{...policy, groupEmails: ['new@example.test']}]),
    /CHANGE ORGANIZATION GROUP EMAIL: organization Example Org; accounts@example\.test to new@example\.test/
  );
  assert.match(describeNoticePolicyChanges([policy], []), /TURN ON DIRECT USER EMAIL: organization Example Org/);
  assert.equal(describeNoticePolicyChanges([policy], [{...policy}]), '');
});

test('manifest v12 keeps policies, and v11 rollback is refused while any exists', () => {
  assert.equal(currentManifestVersion, 13);
  const system = {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false},
    manifest = (systems: unknown[]) => ({
      version: 12,
      minimumApplicationVersion: applicationVersion,
      lastWriterVersion: applicationVersion,
      systems,
      users: [],
      recognitionAliases: []
    });
  const kept = migrateManifestPayload(manifest([{...system, organizationNoticePolicies: [policy]}]))!;
  assert.deepEqual(elementAt(kept.systems as Record<string, unknown>[], 0).organizationNoticePolicies, [policy]);
  const v11 = migrateManifestPayload({...manifest([system]), version: 11})!;
  assert.equal(v11.version, currentManifestVersion);
  assert.equal('organizationNoticePolicies' in elementAt(v11.systems as Record<string, unknown>[], 0), false);
  const service = readSource(new URL('../app/application/manifest-service.ts', import.meta.url), 'utf8').replace(
    /\s+/g,
    ''
  );
  assert.match(
    service,
    /if\(s\.organizationNoticePolicies!==undefined&&!organizationNoticePolicies\)return;/,
    'a malformed policy list refuses the manifest'
  );
  assert.match(service, /\.\.\.\(organizationNoticePolicies\?\.length\?\{organizationNoticePolicies\}:\{\}\)/);
  assert.equal(rollbackManifestV12ToV11(manifest([{...system, organizationNoticePolicies: [policy]}])), undefined);
  const rolled = rollbackManifestV12ToV11(manifest([{...system, organizationNoticePolicies: []}]))!;
  assert.equal(rolled.version, 11);
  assert.deepEqual(rolled.systems, [system]);
});

test('Organization Contacts shows the Direct User Email setting, read-only for Read-Only Access', () => {
  const modal = readSource(new URL('../app/components/OrganizationsModal.tsx', import.meta.url), 'utf8'),
    page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    editor = readSource(new URL('../app/components/OrganizationNoticePolicies.tsx', import.meta.url), 'utf8');
  assert.equal(modal.match(/<OrganizationNoticePolicies/g)?.length, 2);
  assert.match(
    modal.replace(/\s+/g, ''),
    /policies=\{system\.organizationNoticePolicies\?\?\[\]\}onSave=\{onNoticePolicies\}readOnly=\{!canWrite\}/
  );
  assert.match(
    page.replace(/\s+/g, ''),
    /onNoticePolicies=\{asyncorganizationNoticePolicies=>\{awaitupdateInformationSystem\(\{\.\.\.system,organizationNoticePolicies\}\)/
  );
  assert.match(editor, /requestConfirmation/);
});
