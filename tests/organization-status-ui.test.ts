import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {organizationStatusTrustNote} from '../app/organization-status-package.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const statusModal = readSource(new URL('../app/components/OrganizationStatusModal.tsx', import.meta.url), 'utf8');
const sessionPanels = readSource(new URL('../app/components/SessionPanels.tsx', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');

test('organization snapshots include disabled users and exclude sensitive storage metadata', () => {
  assert.match(statusModal, /organizationUsers=organizationStatusUsers\(users,organization\)/);
  assert.match(statusModal, /including \$\{disabledCount\} disabled/);
  assert.doesNotMatch(statusModal, /OrganizationStatusPayload[\s\S]{0,600}artifact\.path/);
  assert.match(
    statusModal,
    /It includes active and disabled users and leaves out In Progress users \(accounts still being created through an open SAAR request\), evidence files, file paths, audit logs, and every other organization/
  );
  // The ISSO address is filled in from Organization Contacts when one is recorded, or the group email
  // when the organization turned off Direct User Email.
  assert.match(
    statusModal,
    /organizationRecipients\(system\.organizationContacts\?\?\[\],system\.organizationNoticePolicies,organization,\['ISSO'\]\)\.emails\[0\]/
  );
});

test('the portable launcher prepares a validated ISSO To-line draft with a bounded snapshot attachment', () => {
  assert.match(launcher, /25 \* 1024 \* 1024/);
  assert.match(launcher, /\.raptor-status\.json/);
  assert.match(launcher, /RAPTOR Organization Status/);
  assert.match(launcher, /InvokeMember\("To"/);
});

test('the startup gate can import a damage-checked organization snapshot in read-only mode', () => {
  assert.match(sessionPanels, /Open Organization Status File/);
  assert.match(page, /parseOrganizationStatusPackage/);
  assert.match(page, /setAccessMode\('read-only'\)/);
  assert.match(page, /organizationStatusTrustNote\(requiresPassphrase\)/);
});

test('snapshot wording does not claim an unkeyed checksum proves authenticity', () => {
  assert.doesNotMatch(page, /Integrity-verified organization snapshot/);
  assert.match(organizationStatusTrustNote(false), /file damage/);
  assert.match(organizationStatusTrustNote(false), /does not prove who created it/);
  assert.match(organizationStatusTrustNote(true), /not altered/);
});
