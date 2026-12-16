import assert from 'node:assert/strict';
import test from 'node:test';
import {manualEvidenceTarget, saarStoredLabelChange} from '../app/filename-utils.ts';
import {privilegedTypesFromUsernames} from '../app/privileged-type-utils.ts';
import {readSource} from './support/read-source.ts';

// Add User and the User Record show "will be stored as" for each chosen file. The name is worked out from the user as
// it stands, so editing the name, organization, Access Roles or privileged usernames after choosing a file updates it,
// and it always matches the name the file is stored under.

const saar = {filename: 'Casey_Morgan_(Example_Org)_PRIV_DOMAIN-ADMIN_SAAR_20OCT2026.pdf'},
  person = {last: 'Morgan', first: 'Casey', organization: 'Example Org'};

test('the stored name follows the user as it is edited', () => {
  const asOpened = {...person, roles: ['Privileged'], privilegedTypes: ['DOMAIN-ADMIN']};
  assert.equal(
    manualEvidenceTarget(asOpened, 'SAAR', saar),
    'Morgan_Casey_(Example_Org)_PRIV_DOMAIN-ADMIN_SAAR_20OCT2026.pdf.zip'
  );
  const afterUsername = {...asOpened, privilegedTypes: privilegedTypesFromUsernames(['casey_admin'])};
  assert.equal(
    manualEvidenceTarget(afterUsername, 'SAAR', saar),
    'Morgan_Casey_(Example_Org)_PRIV_ADMIN_SAAR_20OCT2026.pdf.zip'
  );
  assert.equal(
    manualEvidenceTarget({...asOpened, last: 'Morgan-Lee', organization: 'Other Org'}, 'SAAR', saar),
    'Morgan-Lee_Casey_(Other_Org)_PRIV_DOMAIN-ADMIN_SAAR_20OCT2026.pdf.zip'
  );
  assert.equal(
    manualEvidenceTarget({...asOpened, roles: ['General'], privilegedTypes: []}, 'SAAR', saar),
    'Morgan_Casey_(Example_Org)_GEN_SAAR_20OCT2026.pdf.zip'
  );
  assert.equal(
    manualEvidenceTarget(asOpened, 'SAAR', saar, true),
    'Morgan_Casey_(Example_Org)_PRIV_DOMAIN-ADMIN_SAAR_DISABLED_20OCT2026.pdf.zip'
  );
  assert.equal(manualEvidenceTarget({...asOpened, last: ''}, 'SAAR', saar), undefined, 'no name, no stored name');
  assert.equal(
    manualEvidenceTarget({...asOpened, privilegedTypes: []}, 'SAAR', saar),
    undefined,
    'Privileged needs a type'
  );
  assert.equal(
    manualEvidenceTarget(asOpened, 'DoD Cyber Cert', {filename: 'cert.zip', pdfName: 'Cyber_Awareness_20261001.pdf'}),
    'Morgan_Casey_(Example_Org)_DoD_Cyber_Cert_01OCT2026.pdf.zip',
    'the date can come from the PDF inside a ZIP'
  );
});

test('a SAAR stored with another type than its filename says is called out', () => {
  const admin = 'Morgan_Casey_(Example_Org)_PRIV_ADMIN_SAAR_20OCT2026.pdf.zip',
    general = 'Morgan_Casey_(Example_Org)_GEN_SAAR_20OCT2026.pdf.zip',
    same = 'Morgan_Casey_(Example_Org)_PRIV_DOMAIN-ADMIN_SAAR_20OCT2026.pdf.zip';
  assert.match(
    saarStoredLabelChange(saar.filename, admin) ?? '',
    /filename says PRIV_DOMAIN-ADMIN, but it will be stored as PRIV_ADMIN because the first privileged type listed is ADMIN\. List the SAAR.s type first/
  );
  assert.match(
    saarStoredLabelChange(saar.filename, general) ?? '',
    /filename says PRIV_DOMAIN-ADMIN, but it will be stored as GEN because of the Access Roles/
  );
  assert.match(
    saarStoredLabelChange('Morgan_Casey_(Example_Org)_GEN_SAAR_20OCT2026.pdf', admin) ?? '',
    /filename says GEN, but it will be stored as PRIV_ADMIN/
  );
  assert.equal(saarStoredLabelChange(saar.filename, same), undefined);
  assert.equal(saarStoredLabelChange(saar.filename.replace('DOMAIN-ADMIN', 'domain-admin'), same), undefined);
  assert.equal(saarStoredLabelChange('signed-saar.pdf', admin), undefined, 'a filename with no label says nothing');
  assert.equal(saarStoredLabelChange(saar.filename, undefined), undefined);
});

test('Add User and the User Record work the stored name out from the current user, not once at selection', () => {
  const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
    addUser = read('../app/components/AddUser.tsx'),
    userModal = read('../app/components/UserModal.tsx'),
    storage = read('../app/evidence-storage.ts');
  for (const source of [addUser, userModal]) {
    assert.doesNotMatch(source, /setUploadTargets|setSaarTarget/, 'no stored name is kept in state');
    assert.match(source, /manualEvidenceTarget\(/);
    assert.match(source, /saarStoredLabelChange\(/);
  }
  assert.match(
    addUser,
    /storedUser=\{\.\.\.u,organization:existingOrganizationName\(u\.organization,organizations\)\}/
  );
  assert.match(
    addUser,
    /const source=uploadSources\[kind\];return source\?\[\[kind,manualEvidenceTarget\(storedUser,kind,source\)\]\]:\[\]/,
    'named as Add User stores it'
  );
  assert.match(userModal, /manualEvidenceTarget\(draft,'SAAR',saarSource,statusChange&&!user\.disabled\)/);
  // Store names the file with the same function, so the line and the stored file cannot disagree.
  const store = storage.slice(storage.indexOf('export async function storeEvidence('));
  assert.match(
    store,
    /canonicalZipName=manualEvidenceTarget\(user,kind,\{filename:source\.name,pdfName:inspected\.pdfName\},disabledSaar\)/
  );
});
