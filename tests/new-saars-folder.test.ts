import {readFileSync} from 'node:fs';
import assert from 'node:assert/strict';

import test from 'node:test';
import {newSaarsDirectory} from '../app/domain/new-saars-folder.ts';
import {organizationFromFolderPath, validOrganizationFolderName} from '../app/document-renamer-utils.ts';

// Whitespace is collapsed so the checks survive reformatting. readSource is not used because it also drops the
// spaces around operators in C#.
const read = (path: string) => readFileSync(new URL(path, import.meta.url), 'utf8').replace(/\s+/g, ' ');
const between = (text: string, start: string, end: string) => {
  const from = text.indexOf(start);
  assert.ok(from >= 0, `${start} must exist`);
  const to = text.indexOf(end, from + start.length);
  assert.ok(to > from, `${end} must follow ${start}`);
  return text.slice(from, to);
};

test('"<ORG> New SAARs" is the New SAARs folder, and a SAAR document folder is not', () => {
  for (const name of ['GOV New SAARs', 'New SAARs', ' gov new saars ']) assert.equal(newSaarsDirectory(name), true);
  for (const name of ['ABC SAAR', 'SAAR', 'ABC New SAAR', 'Fort New SAAR', 'GOV SAAR Archive', 'GOV'])
    assert.equal(newSaarsDirectory(name), false, name);
});

test('an organization folder may not be named like a managed folder, Incoming included', () => {
  // The same names are reserved by ReservedNewSaarsOrganizationName in the launcher, hyphenated and compact forms too.
  for (const name of [
    'GOV New SAARs',
    'New SAARs',
    'NewSAARs',
    'New-SAARs',
    'GOV-New-SAARs',
    'GOV Incoming',
    'Incoming',
    'GOV Rework',
    'GOV Archive'
  ])
    assert.equal(validOrganizationFolderName(name), false, name);
  for (const name of ['GOV', 'Fort New', 'SAARS Group', 'Incoming Team'])
    assert.equal(validOrganizationFolderName(name), true, name);
});

test('the renamer never takes a New SAARs or Incoming folder as the organization', () => {
  assert.equal(organizationFromFolderPath('GOV New SAARs/Doe_Jane_SAAR.pdf', 'Fallback'), 'Fallback');
  assert.equal(organizationFromFolderPath('Incoming/Doe_Jane_SAAR.pdf', 'Fallback'), 'Fallback');
  assert.equal(organizationFromFolderPath('Organizations/GOV/GOV New SAARs/Doe_Jane_SAAR.pdf'), 'GOV');
  assert.equal(organizationFromFolderPath('GOV/GOV New SAARs/Doe_Jane_SAAR.pdf'), 'GOV');
});

test('the browser storage rules treat New SAARs as managed and never as a document folder', () => {
  const evidence = read('../app/evidence-storage.ts'),
    system = read('../app/system-storage.ts'),
    page = read('../app/page.tsx');
  assert.match(
    between(evidence, 'export function managedEvidenceDirectory', 'export function insideOrganizationRework'),
    /newSaarsDirectory\(value\)/
  );
  const artifact = between(system, 'export function organizationArtifactDirectory', 'export async function');
  assert.ok(
    artifact.indexOf('newSaarsDirectory(value)') >= 0 &&
      artifact.indexOf('newSaarsDirectory(value)') < artifact.indexOf('artifactKinds.some'),
    'organizationArtifactDirectory must rule out New SAARs before the document-type suffix check'
  );
  // The browser fallback Sync walk and the archive preflight skip managed folders, so they skip New SAARs.
  assert.match(page, /managedEvidenceDirectory\(name\) && \(!permanentSaarArchiveDirectory\(name\)/);
  assert.match(evidence, /else if \(!managedEvidenceDirectory\(name\) && !isArtifact\)/);
  // Nothing in the app creates the folder; only the launcher does, on demand.
  for (const [name, text] of [
    ['evidence-storage.ts', evidence],
    ['system-storage.ts', system],
    ['page.tsx', page]
  ] as const)
    assert.doesNotMatch(text, /New SAARs['`]/, `${name} must not create a New SAARs folder`);
});

test('the launcher keeps New SAARs local, unscanned, unpublished and quiet', () => {
  const storage = read('../portable-launcher/PortableStorage.cs'),
    newSaars = read('../portable-launcher/PortableNewSaars.cs'),
    publication = read('../portable-launcher/PublicationRecovery.cs'),
    status = read('../portable-launcher/PortableWorkspaceStatus.cs');
  assert.match(
    between(storage, 'private static bool IsManagedStorageDirectory', 'private static bool IsArtifactStorageDirectory'),
    /IsNewSaarsDirectory\(value\)/
  );
  assert.match(
    between(
      storage,
      'private static bool IsArtifactStorageDirectory',
      'private static bool IsIncomingStorageDirectory'
    ),
    /!IsNewSaarsDirectory\(value\) && ArtifactDirectoryNames/
  );
  assert.match(
    between(storage, 'private static bool ReservedOrganizationName', 'private static string ValidOrganizationName'),
    /ReservedNewSaarsOrganizationName\(comparable, upper\)/
  );
  assert.match(publication, /IsCompleteStorageDirectory\(name\) \|\| IsNewSaarsDirectory\(name\)/);
  // The recorded path and the map entry never make a New SAARs file a Commit source, on any search path.
  const mapped = between(
    publication,
    'private string MappedPublicationSource(',
    'private string TryMappedPublicationSource('
  );
  assert.equal(
    mapped.match(/OutsideNewSaars\(root, /g)?.length,
    2,
    'both MappedPublicationSource returns must be guarded'
  );
  // A refused New SAARs name gets a message that names it.
  assert.match(
    between(storage, 'private static string ValidOrganizationName', 'public string RestoreActiveEvidence'),
    /throw OrganizationNameError\(raw\)/
  );
  assert.match(status, /IgnoredLocalWorkspaceEvent\(/);
  // The path helper attaches the watcher without exposing the workspace and never calls LocalWorkspacePath.
  const helper = between(
    newSaars,
    'public string LocalNewSaarsDirectory',
    'internal string LocalNewSaarsHandledDirectory'
  );
  assert.match(helper, /WatchLocalWorkspace\(systemId, workspace, false\)/);
  assert.doesNotMatch(helper, /LocalWorkspacePath|ExposeLocalWorkspace|(?<![A-Za-z])Root\(systemId\)/);
  // Map, the Organizations list and the intake folder never create it.
  for (const [start, end] of [
    ['public void Map(', 'public bool MapForFullSession('],
    ['public string ListOrganizations(', 'public string CreateOrganization('],
    ['public string CreateOrganization(', 'public string StoreErrorReport('],
    ['private string LocalIntakeDirectory(', 'private string StageLocalArchive(']
  ] as const)
    assert.doesNotMatch(between(storage, start, end), /New SAARs|NewSaarsSuffix/, start);
});
