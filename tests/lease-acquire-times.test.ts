import assert from 'node:assert/strict';
import {readdirSync} from 'node:fs';
import {test} from 'node:test';
import {auditEntryLimit, auditEntryParts} from '../app/application/audit-entry.ts';
import {startupCheckTimer, startupCheckTimes} from '../app/application/storage-verification.ts';
import {decodeLeaseAcquireResponse, leaseAcquireStages} from '../app/infrastructure/portable-contracts.ts';
import {readSource} from './support/read-source.ts';

// Start-up, step 1: the launcher says how long each stage of taking Full Access took. The times only inform: a missing
// or malformed one never refuses the answer, and the session-start audit line stays one entry with them.
// tests/PortableLeaseTimesTests.cs checks the stages themselves.

const day = 24 * 60 * 60 * 1000,
  hash = 'a'.repeat(64),
  stages = {
    preparation: 400,
    open: 3_000,
    marker: 400,
    readRecord: 2_100,
    write: 1_600,
    replace: 9_800,
    readBack: 2_000,
    tidyUp: 1_200,
    lockDetails: 800
  },
  check = {
    auditVerification: 'verified-checkpoint' as const,
    stageMilliseconds: {records: 19_900, audit: 95_000, backup: 30_400, localCopy: 3_000}
  },
  checkText =
    'system folder check 131.3 s (records 19.9 s; audit log 95.0 s, file sizes and times; backup 30.4 s; local copy 3.0 s)',
  source = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  // The words of the session-start line before its times, of a start that made the complete check.
  opened = {deferred: false, manifestSha256: hash, auditEntries: 1_234},
  sessionStart = `FULL ACCESS SESSION START: startup health verified; manifest SHA-256 ${hash}; selected saved folder mapping restored`,
  timed = async (fullAccessMs: number, checkMs: number, lease: object) => {
    let clock = 0;
    const timer = startupCheckTimer(() => clock),
      after = async <T>(ms: number, value: T) => {
        await Promise.resolve();
        clock += ms;
        return value;
      };
    await timer.fullAccess(after(fullAccessMs, decodeLeaseAcquireResponse({acquired: true, holder: null, ...lease})));
    await timer.check(after(checkMs, check));
    return timer;
  };

test('the answer carries the stages and the two counters', () => {
  assert.deepEqual(
    decodeLeaseAcquireResponse({
      acquired: true,
      holder: null,
      pendingPublication: null,
      takenOver: null,
      stageMilliseconds: stages,
      writeAttempt: 2,
      copyFallback: true
    }),
    {acquired: true, holder: undefined, stageMilliseconds: stages, writeAttempt: 2, copyFallback: true}
  );
  assert.deepEqual(decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: stages}), {
    acquired: true,
    holder: undefined,
    stageMilliseconds: stages
  });
  const longest = Object.fromEntries(leaseAcquireStages.map(key => [key, day]));
  assert.deepEqual(
    decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: longest}).stageMilliseconds,
    longest,
    'one day, the most the launcher answers, is accepted'
  );
});

test('a missing or malformed time never refuses the answer', () => {
  const plain = {acquired: true, holder: undefined};
  assert.deepEqual(decodeLeaseAcquireResponse({acquired: true, holder: null}), plain);
  for (const bad of [
    null,
    [],
    'fast',
    7,
    {},
    {...stages, open: undefined},
    {...stages, open: -1},
    {...stages, open: 1.5},
    {...stages, open: '3000'},
    {...stages, replace: null},
    {...stages, replace: day + 1},
    {...stages, lockDetails: Number.NaN}
  ])
    assert.deepEqual(
      decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: bad, writeAttempt: 2, copyFallback: true}),
      plain,
      JSON.stringify(bad)
    );
  for (const bad of [null, 0, 1, -2, 2.5, '2', 101])
    assert.deepEqual(
      decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: stages, writeAttempt: bad}),
      {...plain, stageMilliseconds: stages},
      `attempt ${bad}`
    );
  for (const bad of [
    {placedBy: 'moved', renameError: 0},
    {placedBy: null, renameError: '5'},
    {placedBy: 1, renameError: 2.5},
    {placedBy: 'toString', renameError: 100_000}
  ])
    assert.deepEqual(
      decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: stages, ...bad}),
      {...plain, stageMilliseconds: stages},
      JSON.stringify(bad)
    );
  for (const bad of [null, false, 'true', 1])
    assert.deepEqual(
      decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: stages, copyFallback: bad}),
      {...plain, stageMilliseconds: stages},
      `fallback ${bad}`
    );
  assert.deepEqual(
    decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: {...stages, other: 'x'}}).stageMilliseconds,
    stages,
    'a stage this page does not know is ignored'
  );
  assert.deepEqual(
    decodeLeaseAcquireResponse({acquired: false, holder: null, stageMilliseconds: stages}),
    {acquired: false, holder: undefined},
    'a refused answer has no times'
  );
  // Fields that decide something are still refused when malformed.
  assert.throws(() => decodeLeaseAcquireResponse({acquired: 'true', stageMilliseconds: stages}));
});

test('the parts are worded in full, and left out when the launcher sent none', () => {
  assert.equal(
    startupCheckTimes(24_100, 131_300, check, {stageMilliseconds: stages, copyFallback: true}),
    `taking Full Access 24.1 s (local preparation 0.4 s; opening the lock 3.0 s; Commit marker 0.4 s; reading the lock record 2.1 s; writing 1.6 s; replacing 9.8 s; reading back 2.0 s; tidying up 1.2 s; lock details 0.8 s; copy fallback used); ${checkText}`
  );
  assert.equal(
    startupCheckTimes(24_100, undefined, {}, {stageMilliseconds: stages, writeAttempt: 3}),
    'taking Full Access 24.1 s (local preparation 0.4 s; opening the lock 3.0 s; Commit marker 0.4 s; reading the lock record 2.1 s; writing 1.6 s; replacing 9.8 s; reading back 2.0 s; tidying up 1.2 s; lock details 0.8 s; written on attempt 3)'
  );
  for (const none of [undefined, {}, {writeAttempt: 2, copyFallback: true}])
    assert.equal(startupCheckTimes(24_100, 131_300, check, none), `taking Full Access 24.1 s; ${checkText}`);
  assert.equal(
    startupCheckTimes(undefined, 131_300, check, {stageMilliseconds: stages}),
    checkText,
    'no part without the total it belongs to'
  );
});

test('the line says which way put the lock record in place, in full and in the audit form', async () => {
  const last = async (lease: object) => {
    const answer = decodeLeaseAcquireResponse({acquired: true, stageMilliseconds: stages, ...lease}),
      full = startupCheckTimes(24_100, undefined, {}, answer),
      audit = (await timed(24_100, 131_300, {stageMilliseconds: stages, ...lease})).sessionStart({...opened, ...check});
    assert.deepEqual(auditEntryParts(audit), [audit]);
    return [
      full.match(/lock details 0\.8 s(.*)\)$/)?.[1],
      audit.match(/^.*(?:details 0\.8|rest \d+\.\d)(.*?)\);/)?.[1]
    ];
  };
  assert.deepEqual(await last({placedBy: 'rename'}), ['; put in place by rename', ', by rename']);
  assert.deepEqual(await last({placedBy: 'replace', renameError: 5}), [
    '; put in place by Windows file replace; rename failed with Windows error 5',
    ', by replace, rename error 5'
  ]);
  assert.deepEqual(await last({placedBy: 'copy', copyFallback: true, renameError: 5}), [
    '; copy fallback used; rename failed with Windows error 5',
    ', copy fallback, rename error 5'
  ]);
  assert.deepEqual(await last({placedBy: 'replace', copyFallback: true, renameError: 32, writeAttempt: 2}), [
    '; written on attempt 2; copy fallback used; then put in place by Windows file replace; rename failed with Windows error 32',
    ', attempt 2, copy fallback, then by replace, rename error 32'
  ]);
  assert.deepEqual(await last({placedBy: 'move', renameError: 64}), [
    '; put in place by move, as there was no record; rename failed with Windows error 64',
    ', by move, rename error 64'
  ]);
  // The longest answer still leaves one entry that names the lock's longest stage.
  const longest = Object.fromEntries(leaseAcquireStages.map(key => [key, day])),
    line = (
      await timed(1_000 * day, 1_000 * day, {
        stageMilliseconds: longest,
        writeAttempt: 100,
        copyFallback: true,
        placedBy: 'replace',
        renameError: 99_999
      })
    ).sessionStart({...opened, ...check});
  assert.ok(line.length <= auditEntryLimit, `${line.length} characters`);
  assert.match(line, / 86400\.0, .*try 100, copy then replace, rename err 99999\)/);
});

test('after a fast start the words on the lock record give way before the longest stages do', async () => {
  const kinds = ['full-chain', 'verified-checkpoint', 'new-lines'] as const,
    lockTimes = async (fullAccessMs: number, checkMs: number, lease: object, auditEntries: number, part: number) =>
      Promise.all(
        kinds.map(async auditVerification => {
          const line = (await timed(fullAccessMs, checkMs, lease)).sessionStart({
            deferred: true,
            manifestSha256: hash,
            auditEntries,
            auditVerification,
            stageMilliseconds: {records: part, audit: part, backup: 0, localCopy: Math.min(part, day)}
          });
          assert.ok(line.length <= auditEntryLimit, `${line.length} characters`);
          assert.deepEqual(auditEntryParts(line), [line]);
          return line.match(/taking Full Access \d+\.\d s(?: \((.*?)\))?;/)?.[1];
        })
      ),
    slow = {
      preparation: 200,
      open: 2_800,
      marker: 200,
      readRecord: 700,
      write: 8_400,
      replace: 27_000,
      readBack: 600,
      tidyUp: 600,
      lockDetails: 200
    },
    // Two tries: the first ended in a copy that failed too.
    two = {stageMilliseconds: slow, writeAttempt: 2, copyFallback: true, renameError: 5};
  assert.deepEqual(await lockTimes(41_400, 21_500, {...two, placedBy: 'replace'}, 12_345, 10_000), [
    'open 2.8, write 8.4, replace 27.0, rest 2.5, copy+replace, rename err 5',
    'open 2.8, write 8.4, replace 27.0, rest 2.5, copy+replace, rename err 5',
    'open 2.8, write 8.4, replace 27.0, rest 2.5, copy+replace, rename err 5'
  ]);
  for (const auditEntries of [1_234, 12_345, 1_234_567])
    for (const renameError of [5, 32, 1_231])
      for (const lease of [
        {...two, renameError, placedBy: 'replace'},
        {...two, renameError, placedBy: 'copy'},
        {...two, renameError, placedBy: 'copy', writeAttempt: undefined},
        {...two, renameError, placedBy: 'replace', writeAttempt: undefined, copyFallback: undefined}
      ])
        for (const words of await lockTimes(41_400, 21_500, lease, auditEntries, 10_000)) {
          assert.match(words ?? '', /open 2\.8, .*write 8\.4, replace 27\.0, /);
          assert.match(words ?? '', new RegExp(`rename err(?:or)? ${renameError}$`));
        }
  // The longest numbers both sides accept: the longest stage and the error of the rename are still named.
  const longest = Object.fromEntries(leaseAcquireStages.map(key => [key, day]));
  for (const placedBy of ['replace', 'copy', 'move'])
    for (const words of await lockTimes(
      1_000 * day,
      1_000 * day,
      {stageMilliseconds: longest, writeAttempt: 100, copyFallback: true, placedBy, renameError: 99_999},
      9_999_999,
      day
    ))
      assert.match(words ?? '', / 86400\.0, .*rename err 99999$/);
  // With still less room the words go and the stage stays.
  for (const words of await lockTimes(
    1_000 * day,
    1_000 * day,
    {stageMilliseconds: longest, writeAttempt: 100, copyFallback: true, placedBy: 'replace', renameError: 99_999},
    999_999_999_999,
    day
  ))
    assert.match(words ?? '', / 86400\.0, rest 691200\.0/);
});

test('the audit line has the short words, stays one entry, and always names the longest stages', async () => {
  assert.equal(startupCheckTimer().sessionStart(opened), sessionStart, 'without times: the line as before');
  const line = async (fullAccessMs: number, checkMs: number, lease: object) => {
    const text = (await timed(fullAccessMs, checkMs, lease)).sessionStart({...opened, ...check});
    assert.ok(text.startsWith(sessionStart));
    assert.ok(text.length <= auditEntryLimit, `${text.length} characters`);
    assert.deepEqual(auditEntryParts(text), [text], 'a second entry would count as an action of the session');
    return text.slice(sessionStart.length);
  };
  assert.equal(
    await line(24_100, 131_300, {stageMilliseconds: stages, copyFallback: true}),
    `; STARTUP CHECK TIMES: taking Full Access 24.1 s (preparation 0.4, open 3.0, marker 0.4, read 2.1, write 1.6, replace 9.8, read back 2.0, tidy up 1.2, details 0.8, copy fallback); ${checkText}`
  );
  assert.equal(
    await line(24_100, 131_300, {stageMilliseconds: stages, writeAttempt: 2, copyFallback: true}),
    `; STARTUP CHECK TIMES: taking Full Access 24.1 s (open 3.0, marker 0.4, read 2.1, write 1.6, replace 9.8, read back 2.0, tidy up 1.2, details 0.8, rest 0.4, attempt 2, copy fallback); ${checkText}`,
    'the shortest stages are added up when the line is full'
  );
  assert.equal(
    await line(24_100, 131_300, {}),
    `; STARTUP CHECK TIMES: taking Full Access 24.1 s; ${checkText}`,
    'without the parts the line is as before'
  );
  // The longest stage the launcher answers, and a wait of years, still leave one entry.
  const longest = Object.fromEntries(leaseAcquireStages.map(key => [key, day])),
    full = await line(1_000 * day, 1_000 * day, {stageMilliseconds: longest, writeAttempt: 100, copyFallback: true});
  assert.match(
    full,
    /taking Full Access 86400000\.0 s \([a-z ]+ 86400\.0, .*rest \d+\.0, attempt 100, copy fallback\)/
  );
  // At every length of the numbers the longest stage is named.
  for (let factor = 1; factor <= 4_000; factor *= 3) {
    const scaled = Object.fromEntries(leaseAcquireStages.map(key => [key, stages[key] * factor]));
    assert.match(
      await line(24_100 * factor, 131_300, {stageMilliseconds: scaled, writeAttempt: 7, copyFallback: true}),
      new RegExp(`replace ${((9_800 * factor) / 1000).toFixed(1).replace('.', '\\.')}[,)]`)
    );
  }
});

test('a fast start says in the audit log what was checked and what still runs, in one entry', async () => {
  const quick = {deferred: true, manifestSha256: hash, auditEntries: 1_234},
    words = `FULL ACCESS SESSION START: lock held; records checksum ${hash} and audit entries to 1234 checked; records sections, backup and audit history checks running; selected saved folder mapping restored`;
  assert.equal(startupCheckTimer().sessionStart(quick), words);
  const result = {
    auditVerification: 'new-lines' as const,
    stageMilliseconds: {records: 900, audit: 1_200, backup: 0, localCopy: 100}
  };
  assert.equal(
    (await timed(24_100, 2_300, {stageMilliseconds: stages})).sessionStart({...quick, ...result}),
    `${words}; STARTUP CHECK TIMES: taking Full Access 24.1 s (open 3.0, read 2.1, write 1.6, replace 9.8, read back 2.0, tidy up 1.2, rest 1.6); system folder check 2.3 s (records 0.9 s; audit log 1.2 s, added entries; local copy 0.1 s)`,
    'the longest stages of the lock are still named'
  );
  // The longest numbers both sides accept, and more entries than any audit log holds.
  const longest = Object.fromEntries(leaseAcquireStages.map(key => [key, day])),
    full = (
      await timed(1_000 * day, 1_000 * day, {stageMilliseconds: longest, writeAttempt: 100, copyFallback: true})
    ).sessionStart({
      deferred: true,
      manifestSha256: hash,
      auditEntries: 999_999_999,
      auditVerification: 'verified-checkpoint',
      stageMilliseconds: {records: day, audit: day, backup: day, localCopy: day}
    });
  assert.ok(full.length <= auditEntryLimit, `${full.length} characters`);
  assert.deepEqual(auditEntryParts(full), [full]);
});

test('the status line names every part in full', async () => {
  const timer = await timed(24_100, 131_300, {stageMilliseconds: stages, writeAttempt: 2, copyFallback: true});
  assert.equal(
    timer.statusNote(check),
    ` Start-up times: taking Full Access 24.1 s (local preparation 0.4 s; opening the lock 3.0 s; Commit marker 0.4 s; reading the lock record 2.1 s; writing 1.6 s; replacing 9.8 s; reading back 2.0 s; tidying up 1.2 s; lock details 0.8 s; written on attempt 2; copy fallback used); ${checkText}.`
  );
});

test('AtomicWrite does what it did, only the lock record and the files of the records try a rename, and the timing calls are inert for every write but the fence', () => {
  const storage = source('../portable-launcher/PortableStorage.cs'),
    times = source('../portable-launcher/PortableLeaseTimes.cs'),
    fencing = source('../portable-launcher/PortableLeaseFencing.cs'),
    program = source('../portable-launcher/Program.cs'),
    write = storage.slice(
      storage.indexOf('private static void AtomicWrite('),
      storage.indexOf('private static void ProbeMappedFolder(')
    ),
    timing = /Fence(?:WriteStage|WriteAttempt|CopyFallback|Placed)\((?:"[A-Za-z]+"|null|attempt \+ 1)?\);\s*/g;
  assert.equal(write.match(timing)?.length, 10);
  // The way is named only after the step that put the record in place has worked.
  assert.equal(write.split('FencePlaced(').length - 1, 3);
  assert.match(write, /File\.Replace\(temporary, path, previous, true\);\s*FencePlaced\("replace"\);/);
  assert.match(write, /File\.Move\(temporary, path\);\s*FencePlaced\("move"\);/);
  assert.match(write, /failed its SHA-256 verification\."\);\s*TryDelete\(temporary\);\s*FencePlaced\("copy"\);/);
  // Every other write enters by AtomicWrite, which never asks for the rename.
  // Around it only the times of a Commit are kept (PortableCommitTimes.cs).
  assert.match(
    write,
    /AtomicWrite\(string path, byte\[\] bytes\) \{\s*CommitFileBegins\(path\);\s*try \{\s*WriteAndVerify\(path, bytes, RenameFirst\.No\);\s*\} finally \{\s*CommitFileEnds\(\);\s*\}\s*\}/
  );
  const launcher = new URL('../portable-launcher/', import.meta.url),
    all = readdirSync(launcher)
      .filter(name => name.endsWith('.cs'))
      .map(name => source(`../portable-launcher/${name}`))
      .join('\n');
  assert.equal(
    all.split('WriteAndVerify(').length - 1,
    4,
    'its definition, AtomicWrite, AtomicReplace and the lock record'
  );
  assert.equal(all.split('WriteAndVerify(path, bytes, RenameFirst.Once)').length - 1, 1);
  assert.equal(all.split('WriteAndVerify(path, bytes, RenameFirst.EachTry, journal)').length - 1, 1);
  // The records file (a save, two restores and the one put back), its checksum, the catalog copies' list and the list
  // of added files.
  assert.deepEqual([...all.matchAll(/(?<!void )AtomicReplace\(([^,]+),/g)].map(call => call[1]).sort(), [
    'headsPath',
    'manifest',
    'manifest',
    'manifestPath',
    'manifestPath',
    'manifestPath + ".sha256"',
    'path'
  ]);
  assert.match(storage, /byte\[\] WritePublishedEvidenceCatalog\([^]*?AtomicReplace\(path, bytes\);\s*return bytes;/);
  assert.equal(all.split('RenamedOver(').length - 1, 2, 'its definition and the one place that tries');
  assert.equal(all.split(' RenameOver(').length - 1, 2, 'its definition and RenamedOver');
  assert.equal(all.split('MoveFileExW(').length - 1, 2, 'its declaration and RenameOver');
  const plain = write.replace(timing, '');
  let from = 0;
  for (const step of [
    'ShareTouchProbe.Record("write", path);',
    'string expectedHash = Sha256Bytes(bytes);',
    'for (int attempt = 0; ; attempt++)',
    'Directory.CreateDirectory(directory);',
    'FileMode.CreateNew',
    'stream.Write(bytes, 0, bytes.Length);',
    'FlushCompatible(stream);',
    'if (attempt > 0) RequireWriteUnsettled(journal, path, bytes);',
    'MayRenameOver(renameFirst, attempt, path) && RenamedOver(temporary, path, expectedHash);',
    'if (!renamed && File.Exists(path))',
    'TryDelete(previous);',
    'File.Replace(temporary, path, previous, true);',
    'catch (PlatformNotSupportedException)',
    'VerifiedCopyReplace(temporary, path, previous, bytes, journal);',
    'catch (IOException)',
    'VerifiedCopyReplace(temporary, path, previous, bytes, journal);',
    'else if (!renamed) { File.Move(temporary, path);',
    'ReadAllBytesWithRetry(path, Math.Max(ManifestLimit, bytes.LongLength))',
    'renameFirst = RenameFirst.No;',
    'throw new IOException("The write completed but failed its SHA-256 verification.");',
    'TryDelete(previous);',
    'return;',
    'catch (WriteSettledException)',
    'catch (IOException error)',
    'if (attempt + 1 >= NetworkWriteAttempts)',
    'Thread.Sleep(NetworkRetryDelay(attempt));',
    'finally',
    'TryDelete(temporary);',
    'private static void VerifiedCopyReplace(',
    'RequireWriteUnsettled(journal, path, expected);',
    'File.Copy(path, previous, true);',
    'File.Copy(temporary, path, true);',
    'throw new IOException("The fallback write failed its SHA-256 verification.");',
    'TryDelete(temporary);',
    'RequireWriteUnsettled(journal);',
    'if (File.Exists(previous)) File.Copy(previous, path, true);',
    'throw;'
  ]) {
    const at = plain.indexOf(step, from);
    assert.ok(at >= from, `${step} comes in order`);
    from = at + step.length;
  }
  assert.match(times, /\[ThreadStatic\]\s*private static LeaseTimes leaseTimes;/);
  assert.match(times, /\[ThreadStatic\]\s*private static LeaseTimes fenceWriteTimes;/);
  // The recorder is on for the fence write alone, and off again however that write ends.
  assert.match(
    times,
    /fenceWriteTimes = leaseTimes;\s*try \{\s*WriteAndVerify\(path, bytes, RenameFirst\.Once\);\s*\} finally \{\s*fenceWriteTimes = null;\s*\}/
  );
  assert.equal(`${storage}${fencing}`.split('WriteLeaseFence(').length - 1, 1, 'one caller, the acquire');
  // The stages touch nothing: the only file operation in the timing file is the fence write it wraps.
  assert.doesNotMatch(times, /\b(?:File|Directory|FileInfo|DirectoryInfo)\.|FileStream|Thread\.Sleep/);
  // Local preparation starts when the launcher begins the request, before the check for an earlier answer.
  const start = program.indexOf('long requestStart = System.Diagnostics.Stopwatch.GetTimestamp();'),
    replay = program.indexOf('storage.TryReplayOperation('),
    handler = program.indexOf('storage.LeaseAcquireJson(');
  assert.ok(start > 0 && replay > start && handler > replay);
});
