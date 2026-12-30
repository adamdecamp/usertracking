import assert from 'node:assert/strict';
import test from 'node:test';
import {completedCommitResponse, decodeCommitJobStatus} from '../app/application/background-commit.ts';
import {
  auditLinesWaitText,
  backgroundPublishedMessage,
  committedChanges,
  commitWorkWords,
  nothingCommittedWords,
  nothingToPublishResponse,
  publishedMessage
} from '../app/application/commit-summary.ts';
import {decodePublishResponse} from '../app/infrastructure/portable-contracts.ts';
import {readSource} from './support/read-source.ts';

// What a Commit tells the operator, with audit lines that wait on this computer (waitingAudit of the launcher's
// foreground answer, PortableWaitingAudit.cs). Synthetic data only.
const saved = '2026-12-30T14:05:09.000Z',
  page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  launcher = (file: string) => readSource(new URL(`../portable-launcher/${file}`, import.meta.url), 'utf8');

test('the Commit answer says whether the waiting audit lines were written', () => {
  assert.equal(decodePublishResponse({saved, waitingAudit: 'written'}).waitingAudit, 'written');
  assert.equal(decodePublishResponse({saved, waitingAudit: 'waiting'}).waitingAudit, 'waiting');
  assert.equal('waitingAudit' in decodePublishResponse({saved}), false, 'no line waited, or an older launcher');
  for (const bad of ['later', true, 1]) assert.throws(() => decodePublishResponse({saved, waitingAudit: bad}));
  assert.match(
    launcher('PortableWaitingAudit.cs'),
    /result\["waitingAudit"\] = warning == null \? "written" : "waiting";/
  );
});

test('the change indicator stays pending while audit lines wait', () => {
  const clean = {state: 'clean', databaseChangePending: false, pendingEvidenceCount: 0, lastCommittedAt: saved};
  assert.deepEqual(committedChanges({saved}), clean);
  assert.deepEqual(committedChanges({saved, waitingAudit: 'written'}), clean);
  assert.deepEqual(committedChanges({saved, waitingAudit: 'waiting'}), {
    ...clean,
    state: 'pending',
    message: auditLinesWaitText
  });
  assert.equal(auditLinesWaitText, 'Audit lines wait for the next Commit.');
  // One place sets it for both ends of commitSession, and the check after it uses the same words.
  assert.equal(page.split('setSessionChangeSummary(committedChanges(result));').length - 1, 1);
  assert.match(page, /:recordsClean&&!clean\?auditLinesWaitText:undefined/);
  assert.doesNotMatch(page, /Audit lines of earlier file moves/);
});

test('a Commit without record or document changes says what became of the audit lines', () => {
  assert.deepEqual(nothingCommittedWords({}, false, ''), {
    title: 'No Pending Changes',
    detail: 'There were no changes to commit. The system folder was not opened.'
  });
  assert.deepEqual(nothingCommittedWords({waitingAudit: 'written'}, false, ''), {
    title: 'Commit Complete',
    detail: 'There were no record or document changes to commit. The waiting audit lines were written to the audit log.'
  });
  assert.deepEqual(nothingCommittedWords({waitingAudit: 'waiting'}, false, ' 1 warning needs review: busy'), {
    title: 'Audit Lines Still Waiting',
    detail:
      'There were no record or document changes to commit. Audit lines wait for the next Commit. 1 warning needs review: busy'
  });
  // A background job opens the system folder, and ends only after its last step wrote the lines.
  assert.doesNotMatch(nothingCommittedWords({}, true, '').detail, /was not opened/);
  assert.match(nothingCommittedWords({}, true, '').detail, /Any audit lines that waited are in the audit log\.$/);
  assert.match(
    launcher('PortableCommitJobAudit.cs'),
    /AppendWaitingShareMoveAudit\(job\.SystemId\);[^]*?job\.AuditRecorded = true;/
  );
  assert.match(page, /nothingCommittedWords\(result,handOff\.started,warning\)/);
});

test('a background Commit with only audit lines to write says the same as a foreground one', () => {
  const answer = (auditOnly: boolean | undefined, noChanges = true) =>
      completedCommitResponse(
        decodeCommitJobStatus({
          enabled: true,
          active: false,
          jobId: 'job-1',
          handedOff: true,
          error: '',
          nextRetryUtc: '',
          progressPhase: '',
          finalManifestSha256: '',
          publishedFiles: 0,
          completedFiles: 0,
          warnings: [],
          phase: 'done',
          outcome: 'completed',
          processed: 0,
          total: 0,
          summary: {saved, noChanges, evidenceFastPath: true}
        }),
        auditOnly
      ),
    written = answer(true),
    other = answer(undefined);
  assert.equal(written.waitingAudit, 'written');
  assert.deepEqual(
    nothingCommittedWords(written, true, ''),
    nothingCommittedWords({waitingAudit: 'written'}, false, '')
  );
  assert.equal(
    backgroundPublishedMessage(written),
    'The waiting audit lines were written to the audit log. Records and evidence files were not changed.'
  );
  // More than audit lines waited: a job that took over from one that stopped may have found the records committed.
  assert.equal(other.waitingAudit, undefined);
  assert.equal(nothingCommittedWords(other, true, '').title, 'No Pending Changes');
  assert.equal(backgroundPublishedMessage(other), 'No record or document changes were left to commit.');
  // Records or documents were committed.
  const committed = answer(true, false);
  assert.equal(committed.waitingAudit, undefined);
  assert.equal(backgroundPublishedMessage(committed), 'Session committed to the system folder in the background.');
  assert.match(page, /message:backgroundPublishedMessage\(result\)/);
});

test('the page puts the words of a Commit in their places', () => {
  assert.match(page, /onPhase\?\.\('Preparing Evidence',work\.preparing\)/);
  assert.match(page, /onPhase\?\.\('Committing to System Folder',work\.committing\)/);
  assert.match(page, /updateHealth\(systemId,\{status:'saving',message:work\.saving\}\)/);
  assert.match(page, /message:publishedMessage\(result\)/);
  assert.match(page, /finishProcessing\(words\.title,1,1,words\.detail,'checks'\)/);
});

test('the status line after a Commit', () => {
  const none = {saved, noChanges: true, evidenceFastPath: true};
  assert.equal(publishedMessage(none), 'No changes to commit. Records and evidence files were not changed.');
  assert.equal(
    publishedMessage({...none, waitingAudit: 'written'}),
    'The waiting audit lines were written to the audit log. Records and evidence files were not changed.'
  );
  assert.equal(
    publishedMessage({...none, waitingAudit: 'waiting'}),
    'Audit lines wait for the next Commit. Records and evidence files were not changed.'
  );
  assert.equal(
    publishedMessage({saved, evidenceFastPath: true}),
    'Record changes were committed. No evidence files needed processing.'
  );
  for (const reports of [{publishedReports: 1}, {publishedErrorReports: 1}])
    assert.equal(
      publishedMessage({saved, evidenceFastPath: true, unchanged: true, ...reports}),
      'Waiting reports were copied to the system folder. No record or evidence changes needed committing.'
    );
  assert.equal(
    publishedMessage({saved}),
    'Session committed to the system folder. 0 verified evidence files copied to the system folder; 0 local copies were moved to Complete.'
  );
  // The text page.tsx built before it moved here.
  assert.equal(
    publishedMessage({
      saved,
      publishedFiles: 1,
      completedFiles: 1,
      compressedForPublication: 1,
      reusedFiles: 1,
      archivedConflicts: 1,
      completionErrors: ['one'],
      deferredLocalPdfs: 1
    }),
    'Session committed to the system folder. 1 verified evidence file copied to the system folder; 1 local copy was moved to Complete. 1 associated PDF was validated and zipped locally before upload. 1 existing shared ZIP was reused. 1 routed or conflicting file copy was preserved with a review filename. 1 local warning needs review. The Commit to the system folder succeeded. 1 unfinished local PDF remains available for Sync review.'
  );
  assert.equal(
    publishedMessage({
      saved,
      publishedFiles: 2,
      completedFiles: 2,
      compressedForPublication: 2,
      reusedFiles: 2,
      archivedConflicts: 2,
      completionErrors: ['one', 'two'],
      deferredLocalPdfs: 2
    }),
    'Session committed to the system folder. 2 verified evidence files copied to the system folder; 2 local copies were moved to Complete. 2 associated PDFs were validated and zipped locally before upload. 2 existing shared ZIPs were reused. 2 routed or conflicting file copies were preserved with a review filename. 2 local warnings need review. The Commit to the system folder succeeded. 2 unfinished local PDFs remain available for Sync review.'
  );
});

test('a Commit under way names only audit lines when nothing else waits', () => {
  const status = {
      dirty: false,
      metadataCurrent: true,
      evidenceWorkPending: false,
      pendingEvidenceCount: 0,
      pendingFileCount: 0,
      moveAuditPending: true
    },
    records = {
      preparing: 'Only records changed; evidence files are not processed.',
      committing: 'Committing the changed records and backup without scanning evidence.',
      saving: 'Committing record changes to the system folder…'
    };
  assert.deepEqual(commitWorkWords(status, true), {
    preparing: 'Only audit lines wait for Commit; evidence files are not processed.',
    committing: 'Writing the waiting audit lines to the audit log.',
    saving: 'Writing the waiting audit lines to the audit log…',
    auditOnly: true
  });
  assert.deepEqual(commitWorkWords(status, false), records, 'the records on screen are not saved locally yet');
  assert.deepEqual(commitWorkWords({...status, dirty: true}, true), records);
  assert.deepEqual(commitWorkWords({...status, metadataCurrent: false}, true), records);
  assert.deepEqual(commitWorkWords({...status, dirty: undefined}, true), records, 'an older launcher');
  assert.deepEqual(commitWorkWords({...status, moveAuditPending: undefined}, true), records);
  assert.equal(
    commitWorkWords({...status, pendingFileCount: 3, pendingSaarCopyCount: 1}, true).preparing,
    'Waiting in the local copy: 2 reports and 1 SAAR copy; evidence files are not processed.'
  );
  const evidence = {...status, evidenceWorkPending: true};
  assert.deepEqual(commitWorkWords({...evidence, pendingEvidenceCount: 1}, true), {
    preparing: '1 indexed evidence file is pending or recovery work is required.',
    committing: 'Copying and verifying pending evidence before committing the records.',
    saving: 'Committing pending evidence and record changes to the system folder…'
  });
  assert.match(
    commitWorkWords({...evidence, pendingEvidenceCount: 2}, true).preparing,
    /^2 indexed evidence files are/
  );
  assert.match(page, /commitWorkWords\(status,committedStateHashes\.current\.get\(systemId\)===stateHash\)/);
});

test('a Commit that the page ends itself reports no work', () => {
  const answer = nothingToPublishResponse({saved, backup: ''}, 'a'.repeat(64));
  assert.equal(answer.noChanges, true);
  assert.equal(answer.waitingAudit, undefined);
  assert.deepEqual(answer.completionErrors, []);
  assert.match(page, /return nothingToPublishResponse\(status,stateHash\)/);
});

test('the warning of a Commit does not say that only file move lines wait', () => {
  assert.match(
    launcher('PortableShareMovesAudit.cs'),
    /return "Some audit lines were not confirmed in the audit log; the next Commit tries again: "/
  );
});
