import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';

// UI batch 7b, keyboard and screen reader: what is announced, where focus goes, and names that match the screen.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  component = (name: string) => read(`../app/components/${name}`),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, ''),
  page = read('../app/page.tsx'),
  header = component('OperatorDashboardHeader.tsx');

test('the processing panel announces its stage and outcome, not its timers', () => {
  const panel = component('ProcessingPanel.tsx'),
    live = component('LiveProcessingStatus.tsx');
  assert.doesNotMatch(panel, /aria-live|role="status"/, 'the timers and file names are outside any live region');
  assert.match(
    panel,
    /return status\.state==='running'\?`\$\{status\.title\}: \$\{status\.phase\}`:`\$\{status\.title\}: \$\{status\.phase\}\. \$\{status\.state==='complete'\?'Complete':'Attention'\}`/
  );
  // Rendered before the panel appears, so the first stage is heard too.
  assert.match(
    live,
    /<p className="visually-hidden" aria-live="polite">\{processingAnnouncement\(status\)\}<\/p>\{status&&<ProcessingPanel/
  );
});

test('a toolbar menu hands focus to its own button before it closes', () => {
  assert.match(
    header,
    /active\?\.closest\('details\.action-menu'\)\?\.querySelector<HTMLElement>\(':scope > summary'\)\?\.focus\(\)/
  );
  assert.match(
    header,
    /runMenuAction=\(action:\(\)=>void\)=>\{[^}]*focusOpenMenuSummary\(\);setOpenMenu\(null\);action\(\)\}/
  );
  assert.match(
    header,
    /if\(menuGroup\.current\?\.contains\(document\.activeElement\)\)focusOpenMenuSummary\(\);setOpenMenu\(null\)/
  );
});

test('save and send confirmations are live lines that are always on the page', () => {
  assert.match(component('StatusLine.tsx'), /<p className=\{className\} aria-live="polite">\{message\|\|''\}<\/p>/);
  const statusLines: [name: string, use: string][] = [
    ['UserModal.tsx', '<StatusLine message={notificationStatus}/>'],
    ['OrganizationStatusModal.tsx', '<StatusLine message={message}/>'],
    ['AllUsersEmail.tsx', '<StatusLine message={status}/>'],
    ['IndividualOutstandingEmails.tsx', '<StatusLine message={status}/>'],
    ['MessageAutomation.tsx', "<StatusLine message={view!=='all'?draftStatus:''}/>"],
    ['EvidenceUnarchiveModal.tsx', '<StatusLine message={message}/>'],
    ['OperationalPanels.tsx', '<StatusLine message={reportStatus}/>']
  ];
  for (const [name, use] of statusLines) {
    const source = component(name);
    assert.ok(source.includes(use), name);
    assert.doesNotMatch(source, /&&<p className="renamer-message" aria-live="polite">/, name);
  }
  // SAAR Requests uses the window result line, which is always on the page; a failure adds an alert beside it.
  assert.ok(
    component('SaarRequests.tsx').includes(
      '<DialogMessage message={windowMessage}/>{error&&<DialogMessage message={windowError}/>}'
    )
  );
  // The window result line keeps its status element too; only a failure adds an alert.
  assert.match(
    component('DialogMessage.tsx'),
    /<p ref=\{error\?undefined:ref\} className="dialog-message ok" role="status">/
  );
  assert.match(
    css,
    /\.renamer-message:empty,\.hint\[aria-live\]:empty,\.dialog-message:empty\{margin:0;padding:0;border:0\}/
  );
});

test('Dark Mode keeps one label and says whether it is on; the Color Scheme hint matches', () => {
  assert.match(
    header,
    /<button type="button" className="hero-link theme" aria-pressed=\{props\.dark\} onClick=\{props\.onToggleTheme\}>Dark Mode<\/button>/
  );
  assert.doesNotMatch(header, /'Light Mode'/);
  const colors = component('ColorSchemeModal.tsx');
  assert.match(colors, /Red and amber keep their meaning \(problems and warnings\) in every scheme\./);
  // One word for the warning colour throughout the window, including the scheme descriptions it shows.
  assert.match(colors, /A red or amber is moved to the nearest other color\./);
  assert.doesNotMatch(colors, /gold/i);
  const schemes = read('../app/color-schemes.ts');
  assert.match(schemes, /moved off red and amber\./);
  assert.doesNotMatch(schemes, /moved off red and gold/);
  assert.match(colors, /Light or dark mode is still set with the Dark Mode button\./);
});

test('the User Directory names its rows and columns for screen readers', () => {
  assert.match(
    page,
    /<caption className="visually-hidden">User Directory<\/caption>\{visible\.length>0&&<thead><tr><SortableHeading column="user" label="User"/
  );
  assert.match(component('SortableHeading.tsx'), /<th scope="col" aria-sort=/);
  assert.match(component('DirectoryRow.tsx'), /<tr>\{[^}]*\}<th scope="row"><button className="user-link"/);
  assert.match(
    css,
    /\.directory \.table-wrap tbody th\[scope='row'\]\{padding:15px 12px;border-bottom:1px solid var\(--tone-100\);vertical-align:top;text-align:left;text-transform:none;letter-spacing:normal;font-size:inherit;font-weight:inherit;color:inherit\}/
  );
  // The email line under the name keeps the td look (own line, muted) in light and dark mode.
  assert.match(
    css,
    /td small,\.directory \.table-wrap tbody th\[scope='row'\] small,\.system-list small,[^{]*\{display:block;color:var\(--ink-muted\);margin-top:4px\}/
  );
  assert.match(
    css,
    /td small,\.directory \.table-wrap tbody th\[scope='row'\] small,\.directory-pagination span\)\{color:var\(--tone-300\)\}/
  );
});

test('paging keeps focus, is announced once, and a dashboard tile moves to the list it changed', () => {
  const pager = component('TrackerViewParts.tsx');
  // Focus moves once the new page is on screen: with two pages, the other button is still disabled when Next is pressed.
  assert.match(
    pager,
    /const go=\(target:number,step:PageStep\)=>\{paged\.current=\{step,focus:target===0\?'next':target>=pageCount-1\?'previous':undefined\};onPage\(target\)\};/
  );
  assert.match(
    pager,
    /useEffect\(\(\)=>\{const done=paged\.current;paged\.current=undefined;if\(!done\)return;if\(done\.focus==='previous'\)previous\.current\?\.focus\(\);else if\(done\.focus==='next'\)next\.current\?\.focus\(\);onPagedRef\.current\?\.\(done\.step\)\},\[page\]\);/
  );
  assert.doesNotMatch(
    pager,
    /next\.current\?\.focus\(\);else if\(target>=pageCount-1\)/,
    'never before the page changes'
  );
  // The announcing pager's live line stays on the page when nothing is listed, and reads the empty line out.
  assert.match(pager, /if\(total===0&&!announce\)return null;/);
  assert.match(
    pager,
    /<div className=\{total===0\?'visually-hidden':'cleanup-pagination directory-pagination'\}><span aria-live=\{announce\?'polite':undefined\} aria-atomic=\{announce\?true:undefined\}>\{total===0\?emptyMessage:`Users \$\{start\+1\}–\$\{end\} of \$\{total\} · Page \$\{page\+1\} of \$\{pageCount\}`\}<\/span>\{total>0&&<div>/
  );
  assert.equal(
    (page.match(/onPageSize=\{changeDirectoryPageSize\} announce emptyMessage=\{directoryEmptyMessage\}\/>/g) ?? [])
      .length,
    1
  );
  assert.match(page, /<div className="empty"><p>\{directoryEmptyMessage\}<\/p>/);
  // The table scrolls inside its own box, so the bottom pager resets that box too and hands the keyboard to the top pager.
  assert.match(
    page,
    /const wrap=directoryTable\.current,top=directoryTopPager\.current;if\(!wrap\)return;top\?\.scrollIntoView\?\.\(\{block:'start'\}\);wrap\.scrollTop=0;\(top\?\.querySelector<HTMLButtonElement>\(`\[data-page-step="\$\{step\}"\]:not\(\[disabled\]\)`\)\?\?top\?\.querySelector<HTMLButtonElement>\('\[data-page-step\]:not\(\[disabled\]\)'\)\)\?\.focus\(\)/
  );
  assert.match(page, /setComplianceFilter\(value\);revealDirectory\(\)\}/);
  assert.match(
    page,
    /document\.getElementById\('user-directory'\);[^\n]*\ndirectory\?\.focus\(\{preventScroll:true\}\)/
  );
});

test('text for screen readers only uses visually-hidden, and SAAR subsections are h3 under the window title', () => {
  for (const name of ['SaarRequests.tsx', 'UserModal.tsx']) assert.doesNotMatch(component(name), /sr-only/, name);
  assert.match(component('SaarBatchIntake.tsx'), /<h3>Start from Signed SAARs<\/h3>/);
  assert.match(component('SaarAccountCreationDrafts.tsx'), /<h3>Ready for Account Creation<\/h3>/);
  assert.match(component('SaarAccountCreationDrafts.tsx'), /<h3>Account Creation Follow-ups<\/h3>/);
});

test('why a button is disabled is on screen, not only in a tooltip', () => {
  const filters = component('DirectoryHeader.tsx');
  assert.match(filters, /aria-describedby=\{moreActive>0\?'more-filters-reason':undefined\}/);
  assert.match(
    filters,
    /\{moreActive>0&&<p className="hint more-filters-reason" id="more-filters-reason">Clear these filters or choose Reset Filters to hide them\.<\/p>\}/
  );
  const share = component('ShareWithOrganizationsModal.tsx');
  assert.match(share, /aria-describedby=\{chosen\.length!==1\?'status-file-one-organization':undefined\}/);
  assert.match(share, /id="status-file-one-organization">Create Status File: Select exactly one organization\.<\/p>/);
  const saar = component('SaarRequests.tsx');
  // The line is on screen while the form is read, when it is missing, and when it could not be read.
  assert.match(saar, /\{canWrite&&send&&!templates&&<p className="hint" id="saar-form-problem">\{formNote\}<\/p>\}/);
  assert.match(saar, /const formNote=formProblem\|\|'Reading the DD 2875 form…';/);
  // Start from Signed SAARs, Add Signed Copies and Check Filed SAARs all wait for the form.
  assert.equal((saar.match(/aria-describedby=\{templates\?undefined:'saar-form-problem'\}/g) ?? []).length, 3);
  // The request panel's draft buttons and Add Signed Copy point to the same line.
  assert.equal(
    (component('SaarRequestPanel.tsx').match(/aria-describedby=\{formMissing\?'saar-form-problem':undefined\}/g) ?? [])
      .length,
    4,
    'the next step draft, the account creation draft, the different-signature draft and Add Signed Copy'
  );
});

test('Escape in a recognition alias field undoes the field and leaves the Document Renamer open', () => {
  assert.match(
    component('RenamerReview.tsx'),
    /else if\(event\.key==='Escape'\)\{[^}]*event\.stopPropagation\(\);setDraft\(alias\.organization\)\}/
  );
});

test('decorative arrows are not read aloud and the User Guide says it opens a new window', () => {
  assert.match(
    header,
    /Open the User Guide <span aria-hidden="true">→<\/span><span className="visually-hidden"> \(opens in a new window\)<\/span><\/a>/
  );
  assert.match(component('SidewaysScrollHint.tsx'), /Show More Columns <span aria-hidden="true">→<\/span>/);
  assert.doesNotMatch(page, /(Directory|Users) →</);
});

test('the Contacts and Group Email status lines are on the page before their text', () => {
  for (const name of ['OrganizationContacts.tsx', 'OrganizationNoticePolicies.tsx']) {
    const source = component(name);
    assert.doesNotMatch(source, /\{status&&<p className="dialog-message ok" role="status"/, name);
    assert.match(
      source,
      /<p className="dialog-message ok" role="status" ref=\{statusRef\} tabIndex=\{-1\}>\{status\}/,
      name
    );
  }
  assert.match(
    component('OrganizationContacts.tsx'),
    /\{status\}\{status&&removed&&!readOnly&&<> <button type="button" ref=\{undoRef\}/
  );
  assert.match(css, /\.dialog-message:empty\{/);
});
