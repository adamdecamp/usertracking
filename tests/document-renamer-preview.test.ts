import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {readPageSource} from './page-source.ts';

const page = readPageSource();
const operatorHeader = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8');
const dashboard = `${page}\n${operatorHeader}`;
const styles = readSource(new URL('../app/globals.css', import.meta.url), 'utf8');
const versions = readSource(new URL('../app/version.ts', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const operationalPanels = readSource(new URL('../app/components/OperationalPanels.tsx', import.meta.url), 'utf8');
const statusUtils = readSource(new URL('../app/user-status-utils.ts', import.meta.url), 'utf8');
const csvUtils = readSource(new URL('../app/csv-utils.ts', import.meta.url), 'utf8');
const previewWindow = readSource(new URL('../app/application/pdf-preview-window.ts', import.meta.url), 'utf8');

test('Document Renamer preview reserves a full browser window before asynchronous PDF validation', () => {
  assert.match(
    previewWindow,
    /function reservePdfPreviewWindow\(filename:string\)\{const target=window\.open\('about:blank','_blank'\)/
  );
  assert.match(
    page,
    /async function showPreview\(item:RenamerItem\)\{const sequence=\+\+previewSequence\.current,target=reservePdfPreviewWindow\(item\.filename\)/
  );
  assert.match(page, /target&&openPdfInReservedWindow\(target,url\)/);
  assert.match(
    page,
    /async function showCollisionPreview\(item:ScannedEvidence\)[\s\S]*?target=reservePdfPreviewWindow\(item\.filename\)/
  );
});

test('Document Renamer keeps a full-window in-app fallback when popups are blocked', () => {
  assert.match(page, /if\(!target\)setPreview\(\{loading:true,filename:item\.filename,path:item\.path\}\)/);
  assert.match(page, /import \{AccessibleModal\} from '\.\/components\/AccessibleModal'/);
  assert.match(page, /<AccessibleModal label=\{`\$\{preview\.filename\} Preview`\}/);
  assert.match(page, /backdropClassName="renamer-preview-overlay" contentClassName="renamer-preview-dialog"/);
  assert.match(page, /src=\{`\$\{preview\.url\}#zoom=page-width`\}/);
  assert.match(styles, /\.renamer-preview-overlay\{position:fixed!important;inset:0!important;z-index:60;/);
  assert.match(
    styles,
    /\.renamer-preview-dialog\{position:fixed;inset:0;display:flex;flex-direction:column;width:100vw;max-width:none;height:100vh;height:100dvh/
  );
});

test('Document Renamer preview reports loading failures and exposes full-size access', () => {
  assert.match(page, /Preview Unavailable:/);
  assert.match(page, /Open Full-Size PDF/);
  assert.match(page, /Download Validated PDF Copy/);
});

test('SAAR form identity is fallback-only in Document Renamer', () => {
  assert.match(page, /applySaarFormFallback\(parsedAnalysis,form\.identity,form\.organization\)/);
  assert.doesNotMatch(page, /first:identity\?\.first\?\?parsedAnalysis\.first/);
});

test('browser Sync caches unchanged Rework in Daily Sync and revalidates it in Legacy Import', () => {
  assert.match(
    page,
    /reworkEvidence=insideOrganizationRework\(path\),cached=!\(legacyImport&&reworkEvidence\)&&!!previous/
  );
});

test('Daily Sync normalizes filenames while Legacy Import retains corrected Rework recovery', () => {
  const normalizable = page.match(/const normalizableByPath=[\s\S]*?const filenameRenames=/)?.[0] ?? '';
  const saarPreparation = page.match(/saarPreparations=[\s\S]*?formSaarPreparations=/)?.[0] ?? '';
  assert.ok(normalizable, 'Sync normalization wiring was not found.');
  assert.ok(saarPreparation, 'SAAR preparation wiring was not found.');
  assert.match(normalizable, /for\(const item of scanResult\.evidence\)/);
  assert.match(normalizable, /legacyImport\|\|!rejected\.unchanged/);
  assert.match(saarPreparation, /legacyImport\?/);
  assert.doesNotMatch(normalizable, /!insideOrganizationRework/);
  assert.doesNotMatch(saarPreparation, /!insideOrganizationRework/);
  assert.match(page, /normalizedSourcePaths\.add\(scanPathKey\(previousPath\)\)/);
  assert.match(page, /promotedSourcePaths\.add\(scanPathKey\(source\)\)/);
  assert.match(
    page,
    /if\(!normalizedSourcePaths\.has\(key\)&&!known\.has\(key\)\)scanResult\.rejected\.push\(rejection\)/
  );
  assert.match(
    page,
    /if\(!promotedSourcePaths\.has\(key\)&&!known\.has\(key\)\)scanResult\.rejected\.push\(rejection\)/
  );
});

test('both Sync modes normalize complete noncanonical ZIP names before routing ambiguous ZIPs to Rework', () => {
  const invalidZipGate = page.match(/const invalidZipCorrections:[\s\S]*?invalidZipPaths=/)?.[0] ?? '';
  const normalizable = page.match(/const normalizableByPath=[\s\S]*?const filenameRenames=/)?.[0] ?? '';
  assert.ok(invalidZipGate, 'The invalid ZIP gate was not found.');
  assert.match(
    invalidZipGate,
    /zipFilenameNeedsRework\(item\.filename,folderOrganization\)&&!canonicalEvidenceFilename\(item\.filename,folderOrganization\)/
  );
  assert.ok(normalizable, 'The shared PDF and ZIP normalization collection was not found.');
  assert.match(normalizable, /scanResult\.evidence/);
  assert.match(normalizable, /!invalidZipPaths\.has/);
});

test('disabled users retain supporting-artifact status for reactivation review', () => {
  const directoryRow = readSource(new URL('../app/components/DirectoryRow.tsx', import.meta.url), 'utf8');
  assert.match(page, /<DirectoryRow key=\{u\.id\} user=\{u\}/);
  assert.match(directoryRow, /const status=statusFor\(u,kind,asOf\)/);
  assert.match(directoryRow, /<Status kind=\{kind\} value=\{status\}/);
  assert.match(csvUtils, /const status=directoryStatusFor\(user,kind,asOf\)/);
  assert.doesNotMatch(page, /u\.disabled\?'':statusFor\(u,k\)/);
  assert.doesNotMatch(page, /status not applicable/);
  assert.match(directoryRow, /exception=u\.disabled\?undefined:gapExceptionFor\(u,kind,asOf\)/);
  assert.match(
    readSource(new URL('../app/application/pending-evidence-commit.ts', import.meta.url), 'utf8'),
    /artifacts\.push\(\{\.\.\.artifact,filename:basename\(destination\),path:destination\}\)/,
    'a disabled user keeps references to the archived copies'
  );
  assert.match(statusUtils, /kind!=='SAAR'\|\|user\.disabled\|\|!disabledSaarFilename/);
  assert.doesNotMatch(page, /recoverDisabledEvidenceStatus\(/);
  assert.doesNotMatch(page, /archive-locations\?organization=/);
  assert.doesNotMatch(page, /artifacts:user\.artifacts\.filter\(artifact=>!disabledSaarFilename/);
  assert.doesNotMatch(page, /if\(u\.disabled\)continue/);
  assert.match(page, /if\(u\.disabled&&kind==='SAAR'\)continue/);
  assert.match(page, /reactivationSaarEligibility\(existing,filename\)/);
  assert.match(page, /Re-enable Approval Required/);
  assert.match(page, /Approve Re-enable/);
  // Re-enable rows start unchecked: the review starts from a helper that leaves them out of the preselected list.
  assert.match(
    page,
    /initiallyApprovedCandidateIds\(pending\.candidates,reactivationCandidateIdSet,inProgressUserIds\)/
  );
  assert.match(
    readSource(new URL('../app/application/sync-changed-evidence.ts', import.meta.url), 'utf8'),
    /\.filter\(candidate=>!reactivationCandidateIds\.has\(candidate\.id\)&&!candidate\.contentChanged&&!candidate\.committedNamesake&&!inProgressSaarCandidate\(candidate,inProgressUserIds\)\)/
  );
  assert.match(page, /successfulReactivationIds/);
});

test('DTA Training is an annual DTA requirement throughout the directory workflow', () => {
  assert.match(page, /\['DTA Training','DTA Training'\]/);
  assert.match(statusUtils, /requiredKinds=\(user:UserRecord\)=>requiredKindsForUser\(user\)/);
  assert.match(page, /visible\.some\(u=>requirementAppliesToUser\(u,kind\)\)/);
  assert.match(
    readSource(new URL('../app/components/DirectoryRow.tsx', import.meta.url), 'utf8'),
    /status not-applicable">N\/A/
  );
  assert.match(statusUtils, /return date\?evidenceStatusAt\(kind,date,asOf,zoneFor\(user\)\):'Missing'/);
  assert.match(
    readSource(new URL('../app/application/document-only-users.ts', import.meta.url), 'utf8'),
    /\['8140 Cert Memo','Privileged User Training Cert','DTA Training'\]/
  );
});

test('manual and synchronized evidence use organization-prefixed document folders', () => {
  assert.match(
    page,
    /function evidenceStoragePath[\s\S]*?organizationArtifactStorageFolder\(kind,user\.organization\)/
  );
  assert.match(page, /const documentDir=await organizationDir\.getDirectoryHandle\(folder,\{create:true\}\)/);
  assert.match(page, /canonicalFolder=folder&&organizationArtifactStorageFolder\(folder,folderOrganization\)/);
  assert.match(page, /ensureBrowserOrganizationDocumentFolders/);
});

test('browser operational JSON is stored beneath System', () => {
  assert.match(page, /const browserOperationalFilenames=/);
  assert.match(page, /async function browserOperationalDirectory/);
  assert.match(page, /browserOperationalDirectory\(root\)[\s\S]*?manifestFilename/);
  assert.match(page, /browserOperationalDirectory\(root\)[\s\S]*?syncIndexFilename/);
});

test('incremental Sync uses a validation-only cache version and reports fast-path counts', () => {
  assert.match(versions, /export const evidenceValidationCacheVersion=/);
  assert.match(page, /readSyncIndex\(JSON\.parse\(text\),evidenceValidationCacheVersion\)/);
  assert.match(page, /createSyncIndex\(evidenceValidationCacheVersion,files\)/);
  assert.match(
    page,
    /scan\?rules=\$\{encodeURIComponent\(evidenceValidationCacheVersion\)\}.*&legacy=\$\{legacyImport\?'1':'0'\}/
  );
  assert.match(
    page,
    /\$\{modeLabel\} \(\$\{scopeLabel\}\): \$\{scanResult\.scanned\} file\$\{scanResult\.scanned===1\?'':'s'\} found in \$\{\(scanDurationMs\/1000\)\.toFixed\(1\)\} seconds; \$\{scanResult\.unchanged\}/
  );
  assert.match(page, /The daily Archive check already ran;/);
});

test('dashboard reports user-level compliance and age never removes overdue evidence', () => {
  assert.match(page, /Compliant Users/);
  assert.match(page, /Not Compliant Users/);
  assert.doesNotMatch(page, />Current Records</);
  assert.match(
    readSource(new URL('../app/application/dashboard-stats.ts', import.meta.url), 'utf8'),
    /if\(userIsCompliant\(user,asOf\)\)compliantUsers\+\+/
  );
  assert.match(
    readSource(new URL('../app/application/user-compliance.ts', import.meta.url), 'utf8'),
    /required\.length>0&&required\.every\(kind=>statusFor\(user,kind,asOf\)==='Current'\)/
  );
  assert.match(
    page,
    /archiveCandidates=distinctByPath\(duplicateCandidates\)\.filter\(candidate=>!inUsePaths\.has\(scanPathKey\(candidate\.path\)\)\),reworkCandidates=distinctByPath\(correctionSources\)\.filter\(candidate=>!inUsePaths\.has\(scanPathKey\(candidate\.path\)\)\)/
  );
  assert.doesNotMatch(page, /Recognizable filename date is more than 90 days overdue/);
});

test('Inspection Package is removed while core audit and reporting controls remain', () => {
  assert.doesNotMatch(dashboard, /Inspection Package|generateInspectionPackage|inspection-package/);
  assert.match(dashboard, />Compliance Snapshot \(PDF\)</);
  assert.match(dashboard, />View Audit Log</);
  assert.doesNotMatch(
    dashboard,
    />Release Health</,
    'Release Health was removed; Verify Storage still checks the database, backup, and audit chain'
  );
});

test('location refresh and discovery workflows use metadata without reopening every PDF', () => {
  assert.match(page, /portableRequest\(root,`locations\?full=\$\{fullRescan/);
  assert.match(page, /Refreshing Current Evidence Locations[\s\S]*?refreshEvidenceLocations\(pendingSync\.handle/);
  assert.match(page, /Refreshing Stale Evidence References[\s\S]*?refreshEvidenceLocations\(pendingSync\.handle/);
  assert.match(page, /async function discoverRenamerPdfs[\s\S]*?refreshEvidenceLocations\(root\)/);
  assert.match(page, /async function openReconciliation[\s\S]*?locateEvidenceForCheck\(root/);
  assert.doesNotMatch(page, /Refreshing Current Evidence Locations[\s\S]{0,500}?scan\(pendingSync\.handle/);
  assert.doesNotMatch(page, /Refreshing Stale Evidence References[\s\S]{0,500}?scan\(pendingSync\.handle/);
});

test('Reconciliation scopes findings and hashing to active evidence represented in the database', () => {
  assert.match(
    page,
    /recordedEvidence=result\.evidence\.filter\(item=>reconciliationIncludesEvidence\(systemRecords,item\)\)/
  );
  assert.match(
    page,
    /recordedRejected=result\.rejected\.filter\(item=>reconciliationIncludesEvidence\(systemRecords,item\)\)/
  );
  assert.match(page, /hashTargets=recordedEvidence\.filter/);
  assert.match(page, /Locating Recorded Evidence[\s\S]*?processed,total,undefined/);
});

test('Document Renamer automatically applies unique high-confidence names and verifies by metadata only', () => {
  assert.match(page, /automatic\?item\.confidence==='High':item\.selected/);
  assert.match(page, /const automatic=await renameBatch\(next,true\),verification=await discoverRenamerPdfs/);
  assert.match(page, /reconcileMetadata\(automatic\.remaining,verification\)/);
  assert.match(page, /Unique high-confidence results are renamed automatically/);
  assert.match(page, /Needs Operator Input/);
  assert.match(page, /Archive Folders Skipped/);
  assert.match(styles, /\.renamer-stats\{/);
});

test('Sync applies the shared Document Renamer analysis to changed noncanonical PDFs', () => {
  const shared = page.match(/async function analyzeRenamerPdf[\s\S]*?function DocumentRenamerModal/)?.[0] ?? '';
  const sync = page.match(/const syncRenamerCandidates=[\s\S]*?const saarReads=/)?.[0] ?? '';
  const manual = page.match(/const batch=remaining\.slice[\s\S]*?saveRenamerQueue/)?.[0] ?? '';
  assert.ok(shared, 'The shared Document Renamer PDF analysis routine was not found.');
  assert.ok(sync, 'The Sync Document Renamer stage was not found.');
  assert.match(sync, /shouldReadPdfForFilenameNormalization\(syncMode,item\.unchanged\)/);
  assert.match(sync, /documentNeedsFilenameNormalization/);
  assert.match(sync, /!insideArchiveTree\(item\.path\)/);
  assert.doesNotMatch(sync, /!item\.unchanged\|\|insideOrganizationRework\(item\.path\)/);
  assert.match(sync, /analyzeRenamerPdf\(candidate,sourceUsers,h\.name,recognitionAliases,controller\.signal\)/);
  assert.match(sync, /item\.confidence==='High'/);
  assert.match(sync, /normalizationFailures\.push/);
  assert.match(sync, /renamedDuringSync\+\+/);
  assert.match(manual, /analyzeRenamerPdf\(candidate,users,root\.name,aliases\)/);
});

test('the manual Document Renamer button is removed while both Sync modes retain automatic normalization', () => {
  const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8'),
    toolbarStart = header.indexOf('<section className="toolbar">');
  assert.ok(toolbarStart >= 0, 'the toolbar is rendered by OperatorDashboardHeader');
  const toolbar = header.slice(toolbarStart, header.indexOf('</section>', toolbarStart));
  assert.ok(
    toolbar.length > 500 &&
      /Information System/.test(toolbar) &&
      /User Administration/.test(toolbar) &&
      /System Tools/.test(toolbar),
    'the toolbar section was found, so the checks below are not vacuous'
  );
  assert.doesNotMatch(toolbar, /Document Renamer/);
  assert.doesNotMatch(toolbar, /setModal\('renamer'\)/);
  assert.match(page, /Sync Document Renamer/);
  assert.match(page, /Applying Document Renamer Rules/);
});

test('Reconciliation provides a PDF correction report and the redundant Audit Evidence workflow is absent', () => {
  assert.match(page, /async function generateReconciliationReport/);
  assert.match(operationalPanels, /Generate PDF Report/);
  assert.doesNotMatch(page, />Audit Evidence</);
  assert.doesNotMatch(page, /function EvidenceAuditModal/);
});

test('paperwork draft preparation is recorded in the User Record and cleared by updates', () => {
  assert.match(
    page,
    /onRecordNotices\(batch\.notices\.map\(notice=>notice\.user\.id\),state,selectedKind,batch\.number,batch\.total,batch\.allIssues\?new Map\(batch\.notices\.map\(notice=>\[notice\.user\.id,notice\.issues\?\?\[\]\]\)\):undefined\)/
  );
  assert.match(page, /Drafted Email History/);
  assert.match(page, /notificationHistory=\(draft\.changes\?\?\[\]\)\.filter\(isComplianceNotificationChange\)/);
  assert.match(page, /u=clearComplianceNotificationHistory\(u\)/);
});

test('individual User Record drafts include all actionable requirements and prior-contact count', () => {
  const userModal = page.slice(page.indexOf('function UserModal('), page.indexOf('function MessageAutomation('));
  assert.match(userModal, /Previously Drafted Emails For Current Requirements/);
  assert.match(userModal, /Prepare Outlook Draft/);
  assert.match(userModal, /notificationIssues:NotificationIssue\[\]/);
  assert.match(page, /individualNotificationBody\(issues,attemptNumber\)/);
  assert.match(page, /Contact Attempt \$\{attemptNumber\}/);
  assert.match(page, /templateTypes,auditSystemIds:\[user\.systemId\]/);
  assert.match(launcher, /requestedTemplateValues/);
  assert.match(launcher, /foreach \(string templateType in templateTypes\)/);
  assert.match(
    readSource(new URL('../portable-launcher/OutlookMessageHighlight.cs', import.meta.url), 'utf8'),
    /IMPORTANT — REQUIRED FILE NAMES/
  );
  assert.match(launcher, /OutlookFilenameHeading\(line\)/);
});

test('User Agreement and 8140 notification templates are launcher-attached and excluded from Sync', () => {
  assert.match(page, /getDirectoryHandle\('Template',\{create:true\}\)/);
  assert.match(page, /\['system','template','error reports'/);
  assert.match(page, /notificationTemplateFor\(state,selectedKind\)/);
  assert.match(page, /portableRequest\(draftRoot,'outlook-draft'/);
  assert.match(page, /templateTypes,auditSystemIds:systemIds/);
  assert.match(
    page,
    /subject=outlookDraftSubject\('Action Required',systemName,batch\.allIssues\?'Account Documents':selectedKind,batch\.allIssues\?'Overdue or Missing':state\)/
  );
  assert.match(page, /qualificationMemoTemplatePattern/);
  assert.match(launcher, /StageOutlookTemplateAttachment/);
  assert.match(launcher, /temporaryAttachmentPath = templateLookup\.GetAwaiter\(\)\.GetResult\(\)/);
  assert.match(page, /auditSystemIds:systemIds/);
  assert.match(page, /disabled=\{busyKey!==null\|\|disabled\}/);
  assert.match(page, /<BatchButtons batches=\{batches\} busyKey=\{draftBusyKey\} disabled=\{!!noticeBusy\}/);
  assert.match(page, /Each draft has Template\/\$\{templateFilename\} attached\./);
  assert.match(launcher, /outlookThread\.SetApartmentState\(ApartmentState\.STA\)/);
  assert.match(launcher, /Interlocked\.CompareExchange\(ref outlookDraftActive/);
  assert.match(launcher, /templateLookup\.Wait\(TimeSpan\.FromMinutes\(5\)\)/);
  assert.match(
    page,
    /On a slow network share, saving notification history and its verified backup can take several minutes/
  );
  assert.match(page, /isPortableRoot\(h\)\?portableNetworkWriteTimeoutMs:120000/);
  assert.doesNotMatch(page, /Saving the paperwork notification history exceeded the two-minute safety limit/);
  assert.match(launcher, /OutlookHtmlWithSignature\(htmlBody, signatureHtml\)/);
  assert.match(launcher, /OUTLOOK DRAFT DISPLAYED/);
  assert.match(launcher, /OUTLOOK DRAFT FAILED/);
  assert.match(launcher, /background-color:#fff200/);
  assert.match(launcher, /cyber-awareness-challenge/);
  assert.match(launcher, /cdse\.edu\/Training\/eLearning\/DS-IA112/);
});

test('R.A.P.T.O.R. edits its one system and has no way to add, switch, archive, or delete systems', () => {
  assert.match(page, /async function updateInformationSystem/);
  for (const removed of [
    /async function deleteInformationSystem/,
    /async function selectInformationSystem/,
    /DELETE SYSTEM REGISTRATION/,
    /Delete System/,
    /Archived Systems/,
    /All Active Systems/
  ])
    assert.doesNotMatch(page, removed);
  assert.doesNotMatch(launcher, /action == "forget"/);
});
