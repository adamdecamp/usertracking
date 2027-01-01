import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync, readdirSync} from 'node:fs';
import {dirname, extname, join, relative, resolve, sep} from 'node:path';
import {fileURLToPath} from 'node:url';
import {readSource} from './support/read-source.ts';
import {defined} from './support/defined.ts';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const appRoot = join(root, 'app');

function sourceFiles(directory: string): string[] {
  return readdirSync(directory, {withFileTypes: true}).flatMap(entry => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return sourceFiles(path);
    return ['.ts', '.tsx'].includes(extname(entry.name)) ? [path] : [];
  });
}

function importsOf(path: string): string[] {
  const source = readFileSync(path, 'utf8');
  return [...source.matchAll(/(?:import|export)\s+(?:type\s+)?(?:[^'";]+?\s+from\s+)?['"]([^'"]+)['"]/g)].map(match =>
    defined(match[1], 'the import specifier')
  );
}

function resolvedLocalImport(from: string, specifier: string): string | undefined {
  if (!specifier.startsWith('.')) return;
  return resolve(dirname(from), specifier).split(sep).join('/');
}

test('domain, application, and infrastructure layers cannot depend on React presentation code', () => {
  const violations: string[] = [];
  for (const path of sourceFiles(appRoot)) {
    const normalized = path.split(sep).join('/');
    const layer = normalized.includes('/app/domain/')
      ? 'domain'
      : normalized.includes('/app/application/')
        ? 'application'
        : normalized.includes('/app/infrastructure/')
          ? 'infrastructure'
          : undefined;
    if (!layer) continue;
    for (const specifier of importsOf(path)) {
      const target = resolvedLocalImport(path, specifier);
      if (!target) continue;
      const presentation =
        target.includes('/app/components/') || /\/app\/page$/.test(target) || target.includes('/app/user-guide/');
      const inwardViolation =
        layer === 'domain' && (target.includes('/app/application/') || target.includes('/app/infrastructure/'));
      const infrastructureToApplication = layer === 'infrastructure' && target.includes('/app/application/');
      if (presentation || inwardViolation || infrastructureToApplication)
        violations.push(`${relative(root, path)} -> ${specifier}`);
    }
  }
  assert.deepEqual(violations, [], `Layer violations:\n${violations.join('\n')}`);
});

test('no reusable module imports the monolithic route component', () => {
  const violations = sourceFiles(appRoot)
    .filter(path => !path.endsWith(`${sep}page.tsx`))
    .flatMap(path =>
      importsOf(path)
        .filter(specifier => /(?:^|\/)page$/.test(specifier))
        .map(specifier => `${relative(root, path)} -> ${specifier}`)
    );
  assert.deepEqual(violations, []);
});

// Budgets are measured on the compact form (see support/read-source.ts), so formatting changes do not move them.
const compactBytes = (path: string) => Buffer.byteLength(readSource(path, 'utf8'));

test('architectural size budgets prevent silent monolith growth', () => {
  const pageBytes = compactBytes(join(appRoot, 'page.tsx'));
  const storageLines = readFileSync(join(root, 'portable-launcher', 'PortableStorage.cs'), 'utf8').split(
    /\r?\n/
  ).length;
  const launcherLines = readFileSync(join(root, 'portable-launcher', 'Program.cs'), 'utf8').split(/\r?\n/).length;
  assert.ok(pageBytes <= 300_000, `app/page.tsx is ${pageBytes} bytes; extract behavior before exceeding 300,000.`);
  for (const [file, limit] of [
    ['storage-session.ts', 30_000],
    ['system-storage.ts', 40_000],
    ['evidence-storage.ts', 90_000]
  ] as const) {
    const bytes = compactBytes(join(appRoot, file));
    assert.ok(bytes <= limit, `app/${file} is ${bytes} bytes; split it by responsibility before exceeding ${limit}.`);
  }
  assert.ok(
    storageLines <= 12_850,
    `PortableStorage.cs is ${storageLines} lines; extract a storage service before exceeding 12,850.`
  );
  assert.ok(
    launcherLines <= 3_135,
    `Program.cs is ${launcherLines} lines; extract endpoint policy before exceeding 3,135.`
  );
  for (const file of [
    'OperatorProfile.cs',
    'PortableOperatorDirectory.cs',
    'PortablePublicationReceiptRecovery.cs',
    'PortableReceiptList.cs',
    'PortableEvidenceRelabelRecovery.cs',
    'PortableLastLogon.cs',
    'PortableLeaseTimes.cs',
    'PortableCommitTimes.cs',
    'PortableCommitBeside.cs',
    'PortableCommitLate.cs',
    'PortableCommitLateNote.cs',
    'PortableCommitEarlyEditing.cs',
    'PortableLeaseFenceRename.cs',
    'PortableAuditContinue.cs',
    'PortableAuditAnchors.cs',
    'PortableAuditCheckpoint.cs',
    'PortableAuditAppend.cs',
    'PortableStartChecksGate.cs',
    'PortableStartChecks.cs',
    'PortableStartChecksRun.cs',
    'PortableStartChecksStages.cs',
    'PortableStartChecksAudit.cs',
    'PortableStartChecksCommit.cs',
    'PortableStartChecksGuard.cs',
    'PortableStartQuick.cs',
    'PortableRecordsRepair.cs',
    'PortableRecordsJournals.cs',
    'PortableSaarForm.cs',
    'PortableSaarCopies.cs',
    'PortableSaarCopiesLocal.cs',
    'PortableSaarCopiesCommit.cs',
    'PortableSaarTemplates.cs',
    'PortableSaarTemplateCache.cs',
    'PortableBatchMoves.cs',
    'PortableSyncJob.cs',
    'PortableManifestValidation.cs',
    'PortableNoticePolicyValidation.cs',
    'PortableTrainingCompletionValidation.cs',
    'OutlookMessageHighlight.cs',
    'PortableSpeedHelpers.cs',
    'PortableWorkspaceReconciliation.cs',
    'PortableLegacyWorkspaceRecovery.cs',
    'PortableOperationReceipts.cs',
    'PortableCompressionSource.cs',
    'PortableCommittedEvidenceReads.cs',
    'PortablePathLength.cs',
    'PortableLongNames.cs',
    'PortableLocalCopyPlace.cs',
    'PortableShareMoves.cs',
    'PortableShareMoveRoutes.cs',
    'PortableShareMoveValidation.cs',
    'PortableShareMoveSource.cs',
    'PortableShareMovesCommit.cs',
    'PortableShareMovesStage.cs',
    'PortableShareMovesRetire.cs',
    'PortableShareMovesRecords.cs',
    'PortableShareMovesSettle.cs',
    'PortableShareMovesStopped.cs',
    'PortableShareMovesRework.cs',
    'PortableShareMovesZipNames.cs',
    'PortableShareMovesPlanRules.cs',
    'PortableSyncRun.cs',
    'PortableShareMovesRun.cs',
    'PortableShareMovesListing.cs',
    'PortableShareMovesListingCopies.cs',
    'PortableShareMovesAudit.cs',
    'PortableWaitingAudit.cs',
    'PortableWaitingAuditShown.cs',
    'PortableShareMovesNameOwner.cs',
    'PortableShareMovesNames.cs',
    'PortableShareMovesArchive.cs',
    'PortableShareMovesRelabel.cs',
    'PortableShareMovesOrganize.cs',
    'PortableUnarchiveLocal.cs',
    'PortableUnarchiveCommit.cs',
    'PortableUnarchiveReview.cs',
    'PortableUnarchivePlace.cs',
    'PortableCsvBackup.cs',
    'PortableReworkLocal.cs',
    'PortableRetentionQueue.cs',
    'PortableRestoreActiveQueue.cs',
    'PortableRestoreActiveNames.cs',
    'PortableRecordReferences.cs',
    'PortableRecordedNames.cs',
    'PortableWrittenRecords.cs',
    'PortableRecordLocalFiles.cs',
    'PortableMergedRecordHashes.cs',
    'PortableClientCompatibility.cs',
    'PortableShareTouch.cs',
    'PortableScratchFiles.cs',
    'PortableCommitFiles.cs',
    'PortableCommitJob.cs',
    'PortableCommitJobFile.cs',
    'PortableCommitJobHandOver.cs',
    'PortableCommitJobLeftFile.cs',
    'PortableCommitJobLease.cs',
    'PortableCommitJobWorker.cs',
    'PortableCommitJobAudit.cs',
    'PortableCommitJobMarker.cs',
    'PortableCommitJobMarkerLease.cs',
    'PortableCommitJobMarkerNotice.cs',
    'PortableCommitJobMarkerClear.cs',
    'PortableStorageQueue.cs',
    'PortableCommitJobRunner.cs',
    'PortableCommitJobStatus.cs',
    'PortableCommitJobTray.cs',
    'PortableCommitJobShare.cs',
    'PortableCommitJobOfflineFiles.cs',
    'PortableCommitJobStartup.cs',
    'PortableCommitJobSession.cs',
    'LauncherInstance.cs',
    'PortableNewSaars.cs',
    'PortableNewSaarFiles.cs',
    'PortableNewSaarHandled.cs',
    'OutlookIntakeSaarRequests.cs'
  ]) {
    const lines = readFileSync(join(root, 'portable-launcher', file), 'utf8').split(/\r?\n/).length;
    assert.ok(lines <= 450, `${file} is ${lines} lines; keep the launcher capability focused.`);
  }
});
