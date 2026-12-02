import test from 'node:test';
import assert from 'node:assert/strict';
import {readPageSource} from './page-source.ts';

const page = readPageSource();
const apply = page.slice(page.indexOf('async function applyVerifiedSync'), page.indexOf('function resetFilters'));

test('Verified Sync isolates per-file provenance failures and commits successful work', () => {
  assert.doesNotMatch(apply, /selected evidence file\(s\) could not be verified[\s\S]*?throw new Error/);
  assert.match(apply, /const provenanceFailures=provenanceResult\.failures\.map/);
  assert.match(apply, /eligibleStructuralUsers=structuralUsers\.filter/);
  assert.match(
    apply,
    /remainingCandidates=retryableSyncCandidates\(pendingSync\.candidates,matchedResult\.candidates,approved,failedArtifactKeys\)/
  );
  assert.match(apply, /remainingNewUsers=\[\.\.\.newDiscoveries\.filter/);
  assert.match(apply, /\.\.\.matchedDiscoveryRemaining/);
  assert.match(apply, /current Sync review and Clean Up actions were preserved/);
});

test('a partial verification failure leaves the scan index retryable', () => {
  assert.match(apply, /if\(!provenanceFailures\.length\)try\{await commitSyncRuns/);
  assert.match(apply, /failed evidence update/);
  assert.match(apply, /available for retry without rescanning/);
});

test('Sync reads SAAR designation for every existing record and applies a missing Official Email', () => {
  assert.match(page, /read\?\?=await readSaarOnce\(evidence,controller\.signal,!existing\.email\.trim\(\)\)/);
  assert.match(
    page,
    /read\.designation\?withSaarDesignationAffiliation\(existing\.affiliatedOrganizations,read\.designation\)/
  );
  assert.match(page, /Official Email belongs to another User Directory record/);
  assert.match(page, /\.\.\.\(detectedEmail\?\{email:detectedEmail\}:\{\}\)/);
  assert.match(apply, /email=matches\.find\(match=>match\.email\)\?\.email\?\?user\.email/);
  assert.match(page, /Official Email Detected/);
});

test('post-apply cleanup discovery reapplies active-folder and strict-filename gates', () => {
  assert.match(
    apply,
    /refreshedActiveEvidence=remainingEvidence\.filter\(item=>!insideOrganizationRework\(item\.path\)&&!insideArchiveTree\(item\.path\)&&!insidePermanentSaarArchive\(item\.path\)&&evidenceFilenamePassesStorageGate/
  );
  assert.match(apply, /duplicateArchiveCandidates\(nextUsers,refreshedActiveEvidence/);
  assert.match(apply, /selectLoosePdfCleanupCandidates\(refreshedActiveEvidence,nextUsers/);
  assert.match(apply, /item=>insideActiveOrganizationFolder\(item\.path,pendingSync\.handle\.name\)/);
  assert.doesNotMatch(apply, /duplicateArchiveCandidates\(nextUsers,remainingEvidence/);
  assert.doesNotMatch(apply, /selectLoosePdfCleanupCandidates\(remainingEvidence,nextUsers/);
});

test('Verified Sync automatically compresses only loose PDFs entering the database', () => {
  assert.match(
    apply,
    /automaticZipIds=automaticDatabaseCompressionCandidateIds\(pendingSync\.zipCandidates,pendingSync\.candidates,approved,newDiscoveries\.map\(item=>item\.record\)\)/
  );
  assert.match(apply, /selectedZipIds=new Set\(\[\.\.\.zipIds,\.\.\.automaticZipIds\]\)/);
  assert.match(apply, /Compressing Verified PDF Evidence/);
  assert.match(apply, /compressionResults\.get\(scanPathKey\(match\.path\)\)/);
});

test('successful Sync record updates clear temporary paperwork-notification dates', () => {
  assert.match(apply, /updatedUserIds=new Set/);
  assert.match(apply, /cleanupUpdatedUserIds=new Set/);
  assert.match(apply, /updatedUserIds\.has\(user\.id\)\?clearComplianceNotificationHistory\(user\):user/);
});
