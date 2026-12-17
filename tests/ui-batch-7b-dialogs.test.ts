import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';

// UI batch 7b, dialogs: the unsaved-changes question, the status file passphrase, Document Renamer at 768 px, the
// pinned main button, button order, required fields, result lines, titles, focus, Enter and labels.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  component = (name: string) => read(`../app/components/${name}`),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, ''),
  page = read('../app/page.tsx'),
  modal = component('AccessibleModal.tsx');

test('closing with unsaved entries asks in the app’s own window, once, and never about forms already submitted', () => {
  assert.doesNotMatch(modal, /window\.confirm/);
  assert.match(modal, /import \{requestConfirmation\} from '\.\/ConfirmationCenter';/);
  // A field on another page or view (Unarchive, Sync Review) still holds a choice, so off-screen fields are not dropped;
  // each submitted inline form clears its own fields instead.
  assert.doesNotMatch(modal, /isConnected/);
  const saar = component('SaarRequests.tsx');
  assert.match(saar, /const closeDraft=\(\)=>\{markSaved\(startForm\.current\);setDraft\(undefined\);/);
  const panel = component('SaarRequestPanel.tsx');
  assert.match(
    panel,
    /if\(await onCancel\(cancelling,cancelChoice\)\)\{markSaved\(cancelRow\.current\);setCancelling\(undefined\)\}/
  );
  assert.match(
    panel,
    /<div className="saar-cancel" ref=\{cancelRow\} role="group" aria-label="Cancel this request\?">/
  );
  // Another request or the overview takes the panel's place, so its To and reason no longer count as unsaved.
  assert.match(
    saar,
    /const showRequest=\(id:string\|undefined,focus:\(\)=>HTMLElement\|null\|undefined\)=>\{markSaved\(panelArea\.current\?\.querySelector\('\.saar-request-panel'\)\);setSelectedId\(id\);/
  );
  assert.match(
    saar,
    /setReceivedOutcomes\(result\.outcomes\);markSaved\(batchForm\.current\);setReceivedBatch\(undefined\);/
  );
  assert.match(saar, /formRef=\{batchForm\}/);
  assert.match(component('SaarBatchIntake.tsx'), /<form ref=\{formRef\} className="saar-batch-intake"/);
  assert.match(
    component('OutlookSendFromSetting.tsx'),
    /setAddress\(value\.address\);markSaved\(formRef\.current\);setEditing\(false\)/
  );
  assert.match(modal, /if\(asking\.current\)return;/, 'Escape pressed again while the question is open does nothing');
  assert.match(
    modal,
    /title:unsavedChangesTitle,summary:unsavedChangesSummary,confirmLabel:'Discard and Close',cancelLabel:'Keep Editing'/
  );
  // The words of the question stay as they were.
  assert.match(
    modal,
    /unsavedChangesTitle='Close this window\?',unsavedChangesSummary='Anything you entered here that has not been saved will be lost\.'/
  );
  assert.match(
    component('ConfirmationCenter.tsx'),
    /<button type="button" onClick=\{\(\)=>finish\(false\)\}>\{pending\.cancelLabel\?\?'Cancel'\}<\/button>/
  );
});

test('choosing what a window covers is not an unsaved entry, and a finished report leaves nothing unsaved', () => {
  assert.match(
    component('ShareWithOrganizationsModal.tsx'),
    /role="group" aria-label="Organizations to Share" data-ignore-unsaved>/
  );
  const report = component('ComplianceReportModal.tsx');
  assert.match(report, /role="group" aria-label="Organizations to Report" data-ignore-unsaved>/);
  assert.match(report, /<div className="form-grid" data-ignore-unsaved><label>Reporting Date/);
  assert.match(report, /setResult\(\{filename,sha256:reportHash[^;]*\);[^;]*markSaved\(\);/);
  const sync = component('TrackerViewParts.tsx');
  assert.match(sync, /<div className="form-grid" data-ignore-unsaved><label><span>Sync Mode<\/span>/);
  assert.match(sync, /<label className="checkbox" data-ignore-unsaved><input type="checkbox" checked=\{forceFull\}/);
  assert.match(
    component('SaarRequests.tsx'),
    /<label data-ignore-unsaved><input type="checkbox" checked=\{showEnded\}/
  );
});

test('the status file passphrase is asked in a masked in-app window before the session opens', () => {
  assert.doesNotMatch(page, /window\.prompt/);
  assert.match(page, /if\(!parsed\)return;await openLauncherSession\('read-only'\);/);
  assert.match(page, /<AccessModeGate blocked=\{!!passphraseRequest\}/);
  assert.match(component('SessionPanels.tsx'), /useFocusTrap\(screen,!blocked\);/);
  const prompt = component('PassphrasePrompt.tsx');
  assert.match(prompt, /<AccessibleModal label="Enter Passphrase"/);
  assert.match(prompt, /<input ref=\{input\} id=\{inputId\} type="password" autoComplete="off" data-ignore-unsaved/);
  assert.match(
    prompt,
    /const result=await onSubmit\(passphrase\);if\(result===true\)return;setBusy\(false\);setError\(result\|\|'This file could not be opened with that passphrase\. Check it and try again\.'\);\/\/[^\n]*\n?input\.current\?\.focus\(\);input\.current\?\.select\(\)\}/,
    'a wrong one can be retried, another reason is shown as it is, and the keyboard goes back to the field'
  );
  // Only the decrypt failure asks again; a malformed file or a passphrase-length error shows its own message.
  assert.match(
    page,
    /catch\(error\)\{\/\/[^\n]*\n?if\(error instanceof Error&&\/could not be opened\\\. Confirm the passphrase\/\.test\(error\.message\)\)return false;return error instanceof Error\?error\.message:'Organization Status File could not be opened\.'\}/
  );
  // closeDisabled stays fixed, so the window keeps the opener as where focus goes back to.
  assert.doesNotMatch(prompt, /<AccessibleModal[^>]*closeDisabled/);
  assert.match(prompt, /onClose=\{\(\)=>\{if\(!busy\)onCancel\(\)\}\}/);
  assert.match(
    prompt,
    /<button type="button" disabled=\{busy\} onClick=\{onCancel\}>Cancel<\/button><button type="submit"/
  );
  assert.match(css, /\.passphrase-backdrop\{z-index:75\}\.access-mode-gate\{position:fixed;inset:0;z-index:70;/);
});

test('Document Renamer keeps its Rename button on screen at 768 px', () => {
  assert.match(page, /modal==='renamer'\?'evidence-modal renamer-modal'/);
  assert.match(
    css,
    /\.renamer-modal\{display:flex;flex-direction:column;overflow:auto\}\.renamer-modal>\*\{flex:none\}/
  );
  assert.match(css, /\.renamer-modal>\.renamer-list\{flex:1 1 auto;min-height:120px;max-height:none\}/);
  assert.match(
    css,
    /\.evidence-modal\{width:100vw;height:100dvh;max-height:none;overflow:hidden;/,
    'the viewer is unchanged'
  );
});

test('long windows pin their main button in one shared action bar with the window’s own background', () => {
  assert.match(
    css,
    /\.dialog-actions\{position:sticky;bottom:-28px;[^}]*background:var\(--surface\);border-top:1px solid var\(--rule\)\}/
  );
  assert.doesNotMatch(css, /\.record-actions/);
  for (const name of [
    'SyncReview.tsx',
    'AddUser.tsx',
    'ComplianceReportModal.tsx',
    'EvidenceUnarchiveModal.tsx',
    'RecoveryPanel.tsx',
    'UserModal.tsx'
  ])
    assert.match(component(name), /<div className="dialog-actions">/, name);
  assert.match(
    component('AddUser.tsx'),
    /<div className="dialog-actions">\{!saving&&[^]*?className="add-user-blockers"/
  );
  assert.match(component('TrackerViewParts.tsx'), /<\/button>\{outlook\}<\/>/, 'Start comes before the Outlook panel');
});

test('secondary buttons come first and the main one last, at the right', () => {
  assert.match(css, /\.form-actions\{display:flex;flex-wrap:wrap;justify-content:flex-end;gap:8px;margin-top:12px\}/);
  assert.match(
    component('SaarRequests.tsx'),
    /<div className="form-actions"><button type="button" disabled=\{busy\} onClick=\{closeDraft\}>Cancel<\/button><button type="submit" className="primary"/
  );
  assert.match(
    component('SaarFormSetup.tsx'),
    /<div className="form-actions"><button type="button" disabled=\{busy\} onClick=\{\(\)=>setChosen\(undefined\)\}>Cancel<\/button><button type="button" className="primary"/
  );
  assert.match(
    component('SaarBatchIntake.tsx'),
    /<button type="button" disabled=\{busy\} onClick=\{onCancel\}>Cancel<\/button><button type="submit" className="primary"/
  );
  assert.match(
    component('OrganizationContacts.tsx'),
    />Cancel<\/button><button type="submit" className="primary" disabled=\{busy\}>\{busy\?'Saving…':'Save Contact'\}/
  );
  assert.match(
    component('OutlookNeedsAttention.tsx'),
    /onClick=\{\(\)=>setOpen\(''\)\}>Cancel<\/button><button type="button" className="primary"/
  );
  assert.match(
    component('OutlookSendFromSetting.tsx'),
    />Cancel<\/button>\{address&&<button type="button" disabled=\{busy\} onClick=\{\(\)=>void save\(''\)\}>Use My Account<\/button>\}<button type="submit" className="primary" disabled=\{busy\|\|!draft\.trim\(\)\}>Save Mailbox<\/button>/
  );
  assert.match(
    component('UserModal.tsx'),
    /<button type="submit" className="primary" disabled=\{saving\}>Record Exception<\/button>/
  );
});

test('required fields say so, to the eye and to screen readers', () => {
  assert.match(
    css,
    /\.required-marker\{margin-left:4px;font-size:var\(--text-xs\);font-weight:400;color:var\(--ink-muted\)\}/
  );
  const counts: [string, number][] = [
    ['AddUser.tsx', 5],
    ['SaarRequests.tsx', 9],
    ['SystemsModal.tsx', 4],
    ['OrganizationsModal.tsx', 1],
    ['OrganizationContacts.tsx', 4],
    ['OrganizationNoticePolicies.tsx', 1],
    ['UserModal.tsx', 6]
  ];
  for (const [name, count] of counts) {
    const source = component(name);
    assert.equal(source.match(/className="required-marker">\(required\)/g)?.length, count, name);
    assert.ok((source.match(/aria-required=/g)?.length ?? 0) >= count, `${name} also tells screen readers`);
  }
  // First-run set-up has visible labels like Edit System, not placeholders that vanish on typing.
  assert.doesNotMatch(component('SystemsModal.tsx'), /placeholder="System Name"/);
});

test('a result line reads as success or failure, beside the button that caused it', () => {
  assert.match(
    css,
    /\.dialog-message\.error\{border-left-color:var\(--bad-line\);background:var\(--bad-bg\);color:var\(--bad\)\}/
  );
  assert.match(css, /\.dark \.dialog-message\.error\{background:var\(--bad-bg\)\}/);
  const message = component('DialogMessage.tsx');
  assert.match(message, /className="dialog-message ok" role="status">\{error\?'':message\.text\}<\/p>/);
  assert.match(message, /\{error&&<p ref=\{ref\} className="dialog-message error" role="alert">/);
  assert.match(message, /if\(message\.text\)ref\.current\?\.scrollIntoView\?\.\(\{block:'nearest'\}\)/);
  for (const name of [
    'SystemsModal.tsx',
    'OrganizationsModal.tsx',
    'ShareWithOrganizationsModal.tsx',
    'DocumentRenamerModal.tsx'
  ])
    assert.doesNotMatch(component(name), /renamer-message/, name);
  const share = component('ShareWithOrganizationsModal.tsx');
  assert.match(share, /<DialogMessage message=\{messageFor==='csv'\?message:noDialogMessage\}\/><\/section>/);
  assert.match(share, /<DialogMessage message=\{messageFor==='status'\?message:noDialogMessage\}\/><\/section>/);
  assert.match(
    component('SystemsModal.tsx'),
    /fallback:'The information system could not be updated\.'\}\)\)\.message,'error'\)/
  );
});

test('every window has a title, and its name for screen readers is that title', () => {
  assert.match(component('SaarRequests.tsx'), /aria-label="SAAR Requests"><h2>SAAR Requests<\/h2>/);
  assert.match(
    component('SaarFormSetup.tsx'),
    /aria-label="DD 2875 Form"><p className="eyebrow">System Tools<\/p><h2>DD 2875 Form<\/h2>/
  );
  for (const name of ['SaarRequests.tsx', 'SaarFormSetup.tsx']) assert.doesNotMatch(component(name), /<h4>/, name);
  assert.match(modal, /dialog\.setAttribute\('aria-labelledby',heading\.id\)/);
  assert.match(modal, /item\.closest\('\[role="dialog"\]'\)===dialog/, 'a nested window’s title is not borrowed');
  assert.match(page, /modal==='systems'\?system\?'Edit System':'Set Up Your Information System'/);
  assert.match(page, /modal==='reconciliation'\?'Reconciliation Center'/);
  assert.match(page, /<AccessibleModal label="Choose Sync Mode and Scope"/);
  // One eyebrow rule: the menu or place the window opens from, not a tagline.
  for (const tagline of [
    'Operator-Initiated Scan',
    'Manual Verification Required',
    'Local Batch Preparation',
    'Operator-Initiated Correction',
    'Verified Operator Identities',
    'Audit Reporting',
    'New User Record'
  ])
    assert.ok(
      ![
        'TrackerViewParts.tsx',
        'SyncReview.tsx',
        'DocumentRenamerModal.tsx',
        'EvidenceUnarchiveModal.tsx',
        'OperationalPanels.tsx',
        'ComplianceReportModal.tsx',
        'AddUser.tsx'
      ].some(name => component(name).includes(`<p className="eyebrow">${tagline}</p>`)),
      tagline
    );
});

test('keyboard focus follows inline forms in and out, and never escapes to the page behind', () => {
  assert.match(
    modal,
    /if\(!dialog\.contains\(active\)&&!inNotes\)\{const own=visibleControls\(dialog\);event\.preventDefault\(\);\(\(event\.shiftKey\?own\.at\(-1\):own\[0\]\)\?\?dialog\)\.focus\(\);return\}/
  );
  assert.match(component('SystemsModal.tsx'), /\}else if\(focusAfterEdit\.current\)editButton\.current\?\.focus\(\);/);
  assert.match(
    component('SaarRequests.tsx'),
    /\}else if\(formWasOpen\.current\)\(panelHeading\.current\?\?\(opener\.current==='received'\?receivedButton\.current:startButton\.current\)\)\?\.focus\(\);/
  );
  for (const name of ['OrganizationContacts.tsx', 'OrganizationNoticePolicies.tsx'])
    assert.match(
      component(name),
      /\}else if\(draftWasOpen\.current\) ?\(opener\.current\?\.isConnected\?opener\.current:statusRef\.current\)\?\.focus\(\);/,
      name
    );
  assert.match(
    component('OrganizationNoticePolicies.tsx'),
    /formRef\.current\?\.scrollIntoView\?\.\(\{block:'nearest'\}\)/
  );
});

test('Enter saves in every inline form, through its last, main button', () => {
  const forms: [name: string, form: string][] = [
    ['SystemsModal.tsx', 'className="form-grid system-edit" ref={editRef} onSubmit='],
    ['SystemsModal.tsx', 'className="form-grid add-system" ref={addRef} onSubmit='],
    ['OrganizationsModal.tsx', 'className="form-grid add-system" ref={addRef} onSubmit='],
    ['OrganizationContacts.tsx', 'className="organization-contact-form" ref={formRef} onSubmit='],
    ['OrganizationNoticePolicies.tsx', 'className="organization-contact-form" ref={formRef} onSubmit='],
    ['UserModal.tsx', 'className="change-box identity-edit" ref={identityRef} onSubmit='],
    ['UserModal.tsx', 'className="change-box exception-form" ref={exceptionRef} onSubmit='],
    ['OutlookSendFromSetting.tsx', 'ref={formRef} className="directory-actions" onSubmit='],
    ['TimeZonePrompt.tsx', ''],
    ['PassphrasePrompt.tsx', '']
  ];
  for (const [name, form] of forms)
    // noValidate: the app's own checks and messages decide, not a browser bubble (an expiration date past its max).
    assert.ok(component(name).includes(`<form noValidate ${form}`), `${name}: ${form}`);
  assert.doesNotMatch(component('OrganizationsModal.tsx'), /event\.key==='Enter'/, 'one way to submit, not two');
  assert.match(component('TimeZonePrompt.tsx'), /<button type="submit" className="primary" disabled=\{busy\}>/);
});

test('buttons say what they do', () => {
  const share = component('ShareWithOrganizationsModal.tsx');
  for (const label of [
    'Email PDF to Each Organization',
    'Email CSV to Each Organization',
    'Email Status File to Each Organization'
  ])
    assert.ok(share.includes(`>${label}</button>`), label);
  assert.doesNotMatch(share, />Email Each Organization</);
  const saar = component('SaarRequestPanel.tsx');
  assert.match(
    saar,
    />Keep Request<\/button><button type="button" className="danger-button" disabled=\{off\|\|!cancelling\.trim\(\)\} onClick=\{\(\)=>void confirmCancel\(\)\}>\{cancelChoice==='delete'&&cancelUser\?\.documents&&!cancelUser\.adopted\?'Cancel Request and Delete User':'Cancel Request'\}<\/button>/
  );
  assert.match(saar, />Cancel Request…<\/button>/);
  // Turning direct email back on still asks with the danger style.
  assert.match(component('OrganizationNoticePolicies.tsx'), /confirmLabel:'Email Users Directly',danger:true/);
});

test('Tab pulls focus back from the page behind a window, never out of a blocking screen opened over it', () => {
  // SessionLock, LastLogonNotice and ReadOnlyRecoveryPanel are aria-modal screens outside the window; their own focus trap
  // handles Tab, so the window leaves focus there.
  assert.match(
    modal,
    /if\(active instanceof HTMLElement&&active!==document\.body&&!dialog\.contains\(active\)&&active\.closest\('\[aria-modal="true"\]'\)\)return;if\(!dialog\.contains\(active\)&&!inNotes\)\{const own=visibleControls\(dialog\);event\.preventDefault\(\);/
  );
});

test('batch 7b review: cancelling an inline form clears its unsaved entries', () => {
  const src = (path: string) => readFileSync(new URL(path, import.meta.url), 'utf8').replace(/\s+/g, ' ');
  assert.match(
    src('../app/components/UserModal.tsx'),
    /markSaved\(identityRef\.current\); setEditingInfo\(false\); \}\} >/
  );
  assert.match(
    src('../app/components/OrganizationNoticePolicies.tsx'),
    /markSaved\(formRef\.current\); setDraft\(undefined\); \}\} >/
  );
  assert.match(
    src('../app/components/OutlookSendFromSetting.tsx'),
    /markSaved\(formRef\.current\); setEditing\(false\); \}\} >/
  );
  const saar = src('../app/components/SaarRequests.tsx'),
    panel = src('../app/components/SaarRequestPanel.tsx');
  assert.match(saar, /onCancel=\{\(\) => \{ markSaved\(batchForm\.current\); setReceivedBatch\(undefined\); \}\}/);
  assert.match(panel, /markSaved\(cancelRow\.current\); setCancelling\(undefined\);/);
  assert.match(panel, /markSaved\(cancelRow\.current\); setCancelling\(''\); setCancelChoice\('disable'\);/);
});
