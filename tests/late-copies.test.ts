import assert from 'node:assert/strict';
import test from 'node:test';
import {automaticSaveFailure} from '../app/application/automatic-save.ts';
import {
  commitStatusReadLimit,
  completedCommitResponse,
  decodeCommitJobStatus,
  followCommitJob,
  pollCommitJob,
  type CommitJobStatus
} from '../app/application/background-commit.ts';
import {
  LateCopiesWatch,
  closedWithoutCommitAudit,
  copiesActionText,
  copiesCommitText,
  copiesEndHealth,
  copiesLogOffText,
  copiesPanelText,
  copiesPausedText,
  copiesProblemTitle,
  copiesRunningText,
  logOffAfterCopies
} from '../app/application/late-copies.ts';
import {noHealthYet, shownHealth, storageHealthActions, type HealthState} from '../app/application/storage-health.ts';
import {CommitInProgressError, PortableStorageBusyError} from '../app/portable-request-utils.ts';
import {idleActivityTime, idleClockBusy, sessionIdleExpired} from '../app/session-utils.ts';
import {readSource} from './support/read-source.ts';

// Editing while a background Commit writes its backup and other copies, the page's side (late-copies.ts). The launcher's
// side is tested in PortableCommitEarlyEditingTests.cs. Synthetic ids and texts only.
const noDelay = async () => undefined;
function status(overrides: Record<string, unknown> = {}): CommitJobStatus {
  return decodeCommitJobStatus({
    enabled: true,
    active: true,
    jobId: 'job-1',
    handedOff: true,
    phase: 'marker-clear-pending',
    outcome: 'running',
    error: '',
    nextRetryUtc: '',
    progressPhase: '',
    processed: 0,
    total: 0,
    publishedFiles: 2,
    completedFiles: 2,
    warnings: [],
    finalManifestSha256: 'a'.repeat(64),
    summary: {saved: '2026-12-31T10:00:00Z', backup: ''},
    ...overrides
  });
}
const running = status(),
  released = status({editing: true}),
  paused = status({editing: true, active: false, outcome: 'paused', error: 'network unavailable.'}),
  completed = status({
    active: false,
    outcome: 'completed',
    summary: {saved: '2026-12-31T10:00:00Z', backup: '2026-12-31T10:01:00Z'}
  });

/** Answers the statuses in order; the last one is repeated. */
function launcher(...answers: (CommitJobStatus | Error)[]) {
  const reads = {count: 0};
  return {
    reads,
    read: async () => {
      const answer = answers[Math.min(reads.count++, answers.length - 1)];
      if (!answer || answer instanceof Error) throw answer ?? new Error('no answer');
      return answer;
    }
  };
}
function later() {
  let resolve = () => undefined as void;
  const promise = new Promise<void>(done => {
    resolve = done;
  });
  return {promise, resolve: () => resolve()};
}
/** The health line of one system, with the actions the page uses. */
function healthLine() {
  let state: HealthState = noHealthYet;
  const actions = storageHealthActions(
    update => {
      state = update(state);
    },
    () => undefined
  );
  return {actions, stored: () => state, shown: () => shownHealth(state, 's1', true)};
}

test('editing is read only when the launcher says it, and counts the Commit as completed', () => {
  assert.equal(running.editing, false, 'missing is false');
  assert.equal(released.editing, true);
  assert.throws(() => status({editing: 'yes'}));
  assert.throws(() => completedCommitResponse(running));
  const response = completedCommitResponse(released);
  assert.equal(response.publishedFiles, 2);
  assert.equal(response.manifestSha256, 'a'.repeat(64));
});

test('the page stops following at the release only when it asks for that', async () => {
  const early = launcher(running, released, completed);
  assert.equal(await pollCommitJob('job-1', early.read, {delay: noDelay, untilEditing: true}), released);
  assert.equal(early.reads.count, 2);
  const whole = launcher(running, released, completed);
  assert.equal(await pollCommitJob('job-1', whole.read, {delay: noDelay}), completed);
});

test('the records are loaded once at the release; Log Off and a launcher without early editing follow to the end', async () => {
  let loads = 0;
  const load = async () => void loads++;
  const early = await followCommitJob('job-1', launcher(running, released, completed).read, {delay: noDelay}, load);
  assert.equal(early.editing, true);
  assert.equal(loads, 1);
  const logOff = await followCommitJob('job-1', launcher(running, released, completed).read, {delay: noDelay});
  assert.equal(logOff.outcome, 'completed');
  const off = await followCommitJob('job-1', launcher(running, running, completed).read, {delay: noDelay}, load);
  assert.equal(off.outcome, 'completed');
  assert.equal(off.editing, false);
  assert.equal(loads, 1, 'the caller loads them after the end, as before');
});

test('when the records cannot be loaded at the release, the page stays closed until the job has ended', async () => {
  const job = launcher(released, released, completed),
    shown: string[] = [];
  const final = await followCommitJob(
    'job-1',
    job.read,
    {delay: noDelay, onStatus: item => shown.push(item.outcome)},
    async () => {
      throw new Error('The local copy could not be read.');
    }
  );
  assert.equal(final.outcome, 'completed');
  assert.equal(final.editing, false);
  assert.deepEqual(shown, ['running', 'running', 'completed']);
  // A job that stops after the records stays a failure then.
  const stopped = await followCommitJob(
    'job-1',
    launcher(released, status({active: false, outcome: 'stopped'})).read,
    {delay: noDelay},
    async () => Promise.reject(new Error('unreadable'))
  );
  assert.throws(() => completedCommitResponse(stopped));
});

test('the watch tells how the copies go, outlives a silent launcher and ends with the time of the backup', async () => {
  const line = healthLine(),
    notices: string[] = [],
    copies = new LateCopiesWatch(message => notices.push(message));
  line.actions.updateHealth('s1', {status: 'healthy', lastBackup: '2026-12-30T08:00:00Z', message: ''});
  const silent = Array.from({length: 30}, () => new Error('no answer'));
  const shown: string[] = [];
  copies.follow('s1', released, {
    read: launcher(released, ...silent, paused, released, completed).read,
    delay: noDelay,
    changes: () => 0,
    copiesShown: (systemId, text) => {
      shown.push(text);
      line.actions.copiesShown(systemId, text);
    },
    copiesEnded: line.actions.copiesEnded
  });
  assert.equal(copies.running('s1'), true);
  assert.equal(copies.running('s2'), false);
  assert.equal(line.shown()?.message, copiesRunningText);
  assert.equal(copies.note('s1'), copiesPanelText);
  while (copies.running('s1')) await new Promise(resolve => setImmediate(resolve));
  assert.equal(copies.running('s1'), false);
  assert.equal(copies.note('s1'), '');
  assert.deepEqual(shown, [copiesRunningText, copiesPausedText, copiesRunningText]);
  assert.deepEqual(line.shown(), {
    status: 'healthy',
    lastBackup: '2026-12-31T10:01:00Z',
    message: 'The Commit has finished. The backup is in the system folder.'
  });
  assert.deepEqual(notices, []);
  await copies.ended('s1');
});

test('a problem with the copies, a job that stopped and another job are told', async () => {
  const followed = async (...answers: CommitJobStatus[]) => {
    const line = healthLine(),
      notices: string[] = [],
      copies = new LateCopiesWatch((message, kind, title) => notices.push(`${kind} ${title}: ${message}`));
    line.actions.updateHealth('s1', {status: 'healthy', message: ''});
    copies.follow('s1', status({editing: true, warnings: ['One file was left in place.']}), {
      read: launcher(...answers).read,
      delay: noDelay,
      changes: () => 0,
      copiesShown: line.actions.copiesShown,
      copiesEnded: line.actions.copiesEnded
    });
    await copies.ended('s1');
    assert.equal(copies.running('s1'), false);
    assert.equal(line.shown()?.status, 'error');
    // An error notice stays until it is dismissed.
    assert.deepEqual(notices, [`error ${copiesProblemTitle}: ${line.shown()?.message}`]);
    return line.shown()?.message;
  };
  assert.equal(
    await followed(
      status({active: false, outcome: 'completed', warnings: ['One file was left in place.', 'The backup failed.']})
    ),
    'The Commit has finished. The backup failed.',
    'a warning the operator has read already is not told again'
  );
  const unsure = 'The records are committed, but R.A.P.T.O.R. could not confirm the backup and other copies.';
  assert.equal(
    await followed(status({active: false, outcome: 'stopped', error: 'It stopped.'})),
    `${unsure} It stopped.`
  );
  assert.equal(await followed(status({jobId: 'job-2'})), unsure);
});

test('the end names the backup only when it was written', () => {
  assert.equal(
    copiesEndHealth(released, completed, false).message,
    'The Commit has finished. The backup is in the system folder.'
  );
  // The launcher tells no warning when it left the catalog copies to the next save.
  const without = status({active: false, outcome: 'completed'});
  assert.deepEqual(copiesEndHealth(released, without, false), {
    problem: false,
    lastBackup: undefined,
    message: 'The Commit has finished.'
  });
});

test('Log Off that joined the Commit before the release gets the answer of the ended job', async () => {
  const first = completedCommitResponse(released),
    follow = (...answers: CommitJobStatus[]) => {
      const copies = new LateCopiesWatch(() => undefined);
      copies.follow('s1', released, {
        read: launcher(...answers).read,
        delay: noDelay,
        changes: () => 0,
        copiesShown: () => undefined,
        copiesEnded: () => undefined
      });
      return copies;
    };
  const failed = status({active: false, outcome: 'completed', warnings: ['The backup failed.']}),
    joined = await follow(released, failed).joined('s1', {...first, waitingAudit: 'written'});
  assert.deepEqual(joined.completionErrors, ['The backup failed.']);
  assert.equal(joined.waitingAudit, 'written');
  assert.equal((await follow(completed).joined('s1', first)).backup, '2026-12-31T10:01:00Z');
  await assert.rejects(follow(status({active: false, outcome: 'stopped'})).joined('s1', first), {
    name: 'BackgroundCommitFailedError'
  });
  await assert.rejects(follow(status({jobId: 'job-2'})).joined('s1', first), /different background Commit/);
  // A Commit in the foreground, or one without early editing, answers as it did.
  assert.equal(await new LateCopiesWatch(() => undefined).joined('s1', first), first);
});

test('the end says that later changes wait for the next Commit', () => {
  assert.match(copiesEndHealth(released, completed, true).message, /go with the next Commit\.$/);
  assert.doesNotMatch(copiesEndHealth(released, completed, false).message, /next Commit/);
  assert.match(copiesEndHealth(released, undefined, true).message, /go with the next Commit\.$/);
});

test('a save during the copies keeps their line and never sets the time of the last backup', () => {
  const line = healthLine();
  line.actions.updateHealth('s1', {status: 'healthy', lastBackup: 'before', message: ''});
  line.actions.copiesShown('s1', copiesRunningText);
  line.actions.updateHealth('s1', {status: 'saving', message: 'Saving…'});
  assert.equal(line.shown()?.message, 'Saving…');
  line.actions.updateHealth('s1', {status: 'healthy', lastSaved: 'now', lastBackup: 'now', message: 'Saved.'});
  assert.deepEqual(line.shown(), {
    status: 'healthy',
    lastSaved: 'now',
    lastBackup: 'before',
    message: `${copiesRunningText} Saved.`
  });
  // Another system is not affected.
  line.actions.updateHealth('s2', {status: 'healthy', lastBackup: 'now', message: 'Saved.'});
  assert.equal(line.stored().health.s2?.lastBackup, 'now');
  // A save that failed keeps its words when the Commit ends.
  line.actions.updateHealth('s1', {status: 'error', message: 'The save failed.'});
  line.actions.copiesEnded('s1', {problem: false, lastBackup: 'later', message: 'Done.'});
  assert.deepEqual(line.shown(), {status: 'error', lastSaved: 'now', lastBackup: 'later', message: 'The save failed.'});
  line.actions.updateHealth('s1', {status: 'healthy', lastBackup: 'last', message: 'Saved.'});
  assert.equal(line.shown()?.lastBackup, 'last');
});

test('a problem with the copies stands until a later Commit or a complete check, whatever is saved', () => {
  const line = healthLine(),
    problem = 'The Commit has finished. The backup failed.',
    saved = 'No new changes to save.';
  line.actions.updateHealth('s1', {status: 'healthy', message: ''});
  line.actions.copiesShown('s1', copiesRunningText);
  line.actions.copiesEnded('s1', {problem: true, lastBackup: undefined, message: problem});
  assert.deepEqual([line.shown()?.status, line.shown()?.message], ['error', problem]);
  line.actions.updateHealth('s1', {status: 'healthy', message: saved});
  assert.deepEqual([line.shown()?.status, line.shown()?.message], ['error', `${problem} ${saved}`]);
  line.actions.updateHealth('s1', {status: 'error', message: 'The save failed.'});
  assert.equal(line.shown()?.message, `The save failed. ${problem}`);
  line.actions.updateHealth('s1', {status: 'healthy', message: saved});
  line.actions.updateHealth('s2', {status: 'healthy', message: saved});
  assert.equal(shownHealth(line.stored(), 's2', true)?.message, saved, 'another system is not affected');
  // The copies of the next Commit start; a check that is not complete ends nothing.
  line.actions.startChecksOpened('s1', true);
  assert.match(line.shown()?.message ?? '', /The backup failed\./);
  line.actions.startChecksOpened('s1');
  assert.deepEqual([line.shown()?.status, line.shown()?.message], ['healthy', saved]);
});

test('a problem told while a save runs is shown after it', () => {
  const line = healthLine();
  line.actions.updateHealth('s1', {status: 'saving', message: 'Saving.'});
  line.actions.copiesShown('s1', copiesRunningText);
  line.actions.copiesEnded('s1', {problem: true, lastBackup: undefined, message: 'The backup failed.'});
  assert.equal(line.shown()?.message, 'Saving.');
  line.actions.updateHealth('s1', {status: 'healthy', message: 'Saved.'});
  assert.deepEqual([line.shown()?.status, line.shown()?.message], ['error', 'The backup failed. Saved.']);
});

test('what Commit Complete says of the copies holds also after they have ended', () => {
  assert.doesNotMatch(copiesPanelText, /still|being written|finished yet/);
});

test('Log Off gives up when the launcher never answers again, and the page goes on asking', async () => {
  let answer = false,
    reads = 0;
  const holds: string[] = [],
    copies = new LateCopiesWatch(() => undefined);
  copies.follow('s1', released, {
    read: async () => {
      reads++;
      if (!answer) throw new Error('no answer');
      return completed;
    },
    delay: () => new Promise(resolve => setImmediate(resolve)),
    changes: () => 0,
    copiesShown: () => undefined,
    copiesEnded: () => undefined
  });
  const joined = assert.rejects(copies.joined('s1', completedCommitResponse(released)), {
    name: 'CommitJobUnreachableError'
  });
  await assert.rejects(
    logOffAfterCopies(
      copies,
      's1',
      {},
      {
        committing: false,
        hold: async () => () => void holds.push('release'),
        save: async () => Promise.reject(new Error('no answer')),
        say: () => undefined
      }
    ),
    {name: 'CommitJobUnreachableError'}
  );
  await joined;
  assert.deepEqual(holds, ['release'], 'the launcher is not held any longer');
  assert.ok(reads >= commitStatusReadLimit);
  // Still silent: what starts to wait now is told at once. The page itself still follows the job.
  await assert.rejects(copies.ended('s1'), {name: 'CommitJobUnreachableError'});
  assert.equal(copies.running('s1'), true);
  answer = true;
  while (copies.running('s1')) await new Promise(resolve => setImmediate(resolve));
  await copies.ended('s1');
});

/** A watch whose job ends when the test says so. */
function openWatch() {
  const end = later(),
    notices: string[] = [],
    copies = new LateCopiesWatch(message => notices.push(message));
  copies.follow('s1', released, {
    read: async () => {
      await end.promise;
      return completed;
    },
    delay: noDelay,
    changes: () => 0,
    copiesShown: () => undefined,
    copiesEnded: () => undefined
  });
  return {copies, notices, end};
}

test('a second Commit and what writes the system folder wait, with a notice, until the copies are written', async () => {
  const {copies, notices, end} = openWatch();
  assert.equal(copies.waits('s2'), false);
  assert.equal(copies.waits('s1', copiesCommitText), true);
  assert.equal(copies.waits('s1'), true);
  assert.deepEqual(notices, [copiesCommitText, copiesActionText]);
  end.resolve();
  await copies.ended('s1');
  assert.equal(copies.waits('s1'), false);
  assert.equal(notices.length, 2);
});

test('a save or renewal refused because the Commit still runs waits while the copies are written', async () => {
  const {copies, end} = openWatch(),
    refused = new CommitInProgressError('Commit in progress.');
  assert.equal(copies.holdsUp('s1', refused), true);
  assert.equal(copies.holdsUp('s1', new Error('lost')), false);
  assert.deepEqual(automaticSaveFailure(refused, 11, false, true), {
    kind: 'wait',
    nextAttempt: 11,
    session: 'Automatic save is waiting for the Commit in progress. Your changes are still on the screen.',
    health: 'Automatic save is waiting for the Commit in progress.'
  });
  // As before when no copies are written, and for any other error.
  assert.equal(automaticSaveFailure(refused, 0, false).kind, 'blocked');
  assert.equal(automaticSaveFailure(new Error('lost'), 0, false, true).kind, 'blocked');
  assert.equal(automaticSaveFailure(new PortableStorageBusyError('busy'), 12, false, true).kind, 'stopped');
  end.resolve();
  await copies.ended('s1');
  assert.equal(copies.holdsUp('s1', refused), false);
});

test('the idle clock stands while the copies are written and starts at their end', () => {
  const minutes = 60_000,
    busy = idleClockBusy(false || true, false, 0);
  assert.equal(sessionIdleExpired(40 * minutes, 0, busy, 15 * minutes), false);
  const last = idleActivityTime(0, busy, 40 * minutes);
  assert.equal(sessionIdleExpired(54 * minutes, last, false, 15 * minutes), false);
  assert.equal(sessionIdleExpired(56 * minutes, last, false, 15 * minutes), true);
});

test('Log Off saves the last edits, waits for the copies and holds the launcher until the final Commit is taken', async () => {
  const {copies, end} = openWatch(),
    events: string[] = [],
    request = {onHandedOff: () => void events.push('handed off')},
    options = {
      committing: false,
      hold: async () => {
        events.push('hold');
        return () => void events.push('release');
      },
      save: async () => void events.push('save'),
      say: (text: string) => void events.push(text)
    };
  const waiting = logOffAfterCopies(copies, 's1', request, options);
  await new Promise(resolve => setTimeout(resolve, 5));
  assert.deepEqual(events, ['hold', 'save', copiesLogOffText]);
  end.resolve();
  const done = await waiting;
  request.onHandedOff();
  done();
  assert.deepEqual(events.slice(3), ['release', 'handed off'], 'released once');
  // Without copies it does nothing at all, and the request stays as it is.
  const before = request.onHandedOff;
  (await logOffAfterCopies(copies, 's1', request, options))();
  assert.equal(request.onHandedOff, before);
  assert.equal(events.length, 5);
});

test('Log Off selected before the release only holds the launcher, also when the copies begin meanwhile', async () => {
  const {copies, end} = openWatch(),
    later = new LateCopiesWatch(() => undefined),
    events: string[] = [],
    request = {onHandedOff: () => void events.push('handed off')};
  const done = await logOffAfterCopies(later, 's1', request, {
    committing: true,
    hold: async () => {
      // The Commit gives Full Access back now, and the page loads newer records than Log Off has.
      later.follow('s1', released, {
        read: async () => {
          await copies.ended('s1');
          return completed;
        },
        delay: noDelay,
        changes: () => 0,
        copiesShown: () => undefined,
        copiesEnded: () => undefined
      });
      return () => void events.push('release');
    },
    save: async () => void events.push('save'),
    say: text => void events.push(text)
  });
  assert.equal(later.running('s1'), true);
  assert.deepEqual(events, [], 'the final Commit waits by itself');
  request.onHandedOff();
  done();
  assert.deepEqual(events, ['release', 'handed off']);
  end.resolve();
  await later.ended('s1');
});

test('Log Off does not say that the changes are saved when the save failed, and still waits', async () => {
  const {copies, end} = openWatch(),
    events: string[] = [];
  end.resolve();
  const done = await logOffAfterCopies(
    copies,
    's1',
    {},
    {
      committing: false,
      hold: async () => () => void events.push('release'),
      save: async () => Promise.reject(new Error('The disk is full.')),
      say: text => void events.push(text)
    }
  );
  assert.equal(copies.running('s1'), false);
  done();
  done();
  assert.deepEqual(events, ['release']);
});

test('closing the window says in the audit log what the last Commit still had to do', () => {
  assert.match(
    closedWithoutCommitAudit(true, 'browser window closed'),
    /^FULL ACCESS APPLICATION SHUTDOWN: the records of the last Commit are in the system folder and its remaining copies were still being written; changes made since stay in the local copy for the next Commit; reason browser window closed$/
  );
  assert.equal(
    closedWithoutCommitAudit(false, 'browser window closed'),
    'FULL ACCESS APPLICATION SHUTDOWN: no Commit was started; local changes stay in the local copy for the next Commit; reason browser window closed'
  );
});

test('the page asks before everything that the launcher refuses during the copies', () => {
  const page = readSource('app/page.tsx', 'utf8'),
    body = (name: string) => {
      const from = page.indexOf(`async function ${name}(`);
      assert.ok(from > 0, name);
      return page.slice(from, page.indexOf('async function ', from + 20));
    };
  for (const name of [
    'switchAccessMode',
    'mapFolder',
    'syncMapped',
    'openSyncScope',
    'applyVerifiedSync',
    'reconnect',
    'openRestore',
    'restoreBackup',
    'verifyStorage',
    'openReconciliation',
    'openLocalWorkspace'
  ])
    assert.match(body(name), /lateCopies\.waits\(/, name);
  const commit = body('commitSession');
  assert.ok(commit.indexOf('lateCopies.waits(systemId,copiesCommitText)') < commit.indexOf('startProcessing('));
  assert.match(
    page,
    /onUnarchive=\{\(\)=>\{if\(!lateCopies\.waits\(effectiveSelected\)\)setModal\('unarchive'\);?\}\}/
  );
  assert.match(page, /onSaarForm=\{\(\)=>\{if\(!lateCopies\.waits\(effectiveSelected\)\)setModal\('saar-form'\);?\}\}/);
  // Saves ask nothing: they go to the local copy.
  for (const name of ['writeSystemManifest', 'saveUser', 'editUserInformation', 'deleteUserRecord'])
    assert.doesNotMatch(body(name), /lateCopies/, name);
  // The idle clock stands while they run, and the lease is still renewed.
  assert.match(page, /idleBusy=idleClockBusy\(protectedWork\|\|copiesRunning,/);
  assert.doesNotMatch(page, /if\([^)]*copiesRunning[^)]*\)return/);
  // Every publish waits for the copies of the Commit before, also one that joined it (Log Off before the release).
  const publish = body('publishRecords');
  assert.match(
    publish,
    /if\(inFlight\.stateHash===stateHash\)return lateCopies\.joined\(systemId,await inFlight\.promise\)/
  );
  assert.equal(publish.match(/await lateCopies\.ended\(systemId\)/g)?.length, 1);
  assert.ok(publish.lastIndexOf('lateCopies.ended') < publish.indexOf('auditLinesSettled'));
  const logOff = body('logOff');
  assert.ok(
    logOff.indexOf('logOffAfterCopies(lateCopies,systemId,logOffRequest') < logOff.indexOf('publishForShutdown(')
  );
  // The watch starts before the Commit is reported, and the lease is not asked for again.
  const follow = body('followBackgroundCommit');
  assert.ok(follow.indexOf('lateCopies.follow(') < follow.indexOf('acquireLease('));
});
