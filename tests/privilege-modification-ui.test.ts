import assert from 'node:assert/strict';
import test from 'node:test';
import {readPageSource} from './page-source.ts';

const page = readPageSource();
const userModal = page.slice(page.indexOf('function UserModal('), page.indexOf('function MessageAutomation('));

test('privilege modification accepts an operator-entered Privileged User Type', () => {
  assert.match(userModal, /\[privilegedTypeText,setPrivilegedTypeText\]/);
  assert.match(
    userModal,
    /Privileged User Type\(s\)<input[^>]*value=\{privilegedTypeText\}[^>]*onChange=\{e=>setDraftPrivilegedTypes\(e\.target\.value\)\}/
  );
  assert.match(userModal, /A leading underscore is optional/);
  assert.doesNotMatch(userModal, /Privileged Username\(s\)/);
  assert.doesNotMatch(userModal, /Derived PRIV User Type\(s\)/);
});

test('the User Record window closes once an update is stored, and stays open when it fails', () => {
  // It closes to the dashboard, or back to SAAR Requests when File on User Record / Add User and File SAAR opened it.
  assert.match(
    page,
    /onSave=\{saveUser\} onSaved=\{\(\)=>\{setCloseAfterFiling\(saarReturn\);setModal\(saarReturn\?'saar-requests':null\)\}\}/
  );
  // Both calls sit after the awaited save inside the try, so a failed save leaves the window and the entries in place.
  assert.match(
    userModal,
    /await onSave\(updated,`MODIFY USER: [^\n]*?setDraft\(updated\);\s*\/\/[^\n]*\n\s*notify\(`\$\{updated\.last\}, \$\{updated\.first\} was updated and saved\.[^\n]*'success','User Record Saved'\);onSaved\(\);?\s*\}catch\(error\)/
  );
  assert.match(
    userModal,
    /const updated=await onEditInfo\(user,[^\n]*setEditingInfo\(false\);if\(!otherEntriesPending\)onSaved\(\)\}catch\(error\)/
  );
  // Saving the name or email leaves the window open while files, an exception, or an access change are still pending in it.
  assert.match(
    userModal,
    /const otherEntriesPending=Object\.keys\(uploads\)\.length>0\|\|!!saar\|\|statusChange\|\|modify\|\|deleteRequested\|\|!!oneLine\(exceptionReason\)\|\|!!oneLine\(exceptionApprover\);/
  );
  // Exceptions and Outlook drafts are steps within a review, so they keep the window open.
  assert.equal(userModal.match(/onSaved\(\)/g)?.length, 2);
});

test('privilege modification records type changes rather than requiring a username suffix', () => {
  assert.match(userModal, /draft\.privilegedTypes\.length>0&&draft\.privilegedTypes\.every\(validPrivilegedType\)/);
  assert.match(
    userModal,
    /actionParts\.push\(privilegedTypeChangeText\(user\.privilegedTypes,draft\.privilegedTypes\)\)/
  );
  assert.doesNotMatch(userModal, /changed privileged usernames from/);
});

test('active compliance exceptions satisfy newly required privilege evidence', () => {
  assert.match(
    userModal,
    /changeKinds=modify\?newRequired\.filter\(kind=>!baseKinds\.includes\(kind\)&&!originalRequired\.includes\(kind\)&&!exceptionFor\(draft,kind\)\):\[\]/
  );
  assert.doesNotMatch(userModal, /changeKinds\.every\(kind=>uploads\[kind\]\)/);
  assert.match(userModal, /missingChangeKinds=changeKinds\.filter\(kind=>!evidenceReady\(kind\)\)/);
  assert.match(userModal, /left newly required evidence Missing/);
  assert.match(userModal, /anything not added stays Missing and does not block this change/);
});

test('multiple compliance exceptions accumulate from the current draft instead of replacing one another', () => {
  assert.match(userModal, /exceptions=\[\.\.\.\(draft\.exceptions\?\?\[\]\),item\]/);
  assert.match(userModal, /const exceptions=\(draft\.exceptions\?\?\[\]\)\.map/);
  assert.doesNotMatch(userModal, /exceptions=\[\.\.\.\(user\.exceptions\?\?\[\]\),item\]/);
});

test('verified SAAR Sync candidates carry detected account roles and privileged types', () => {
  assert.match(page, /roles:detectedAccount\.roles,privilegedTypes:detectedAccount\.privilegedTypes/);
  assert.match(page, /action:'Update account role from verified SAAR'/);
  assert.match(page, /verifiedTouchedArtifactKeys\.has\(`\$\{user\.id\}:SAAR`\)/);
});
