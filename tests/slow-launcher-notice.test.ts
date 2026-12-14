import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  isQuickLauncherStep,
  pcSlowMs,
  slowLauncherSource,
  slowNoticeClearMs,
  slowNoticeMs,
  slowSourceNotice
} from '../app/application/slow-launcher-requests.ts';
import {readSource} from './support/read-source.ts';

// When this PC, the network share, or both answer slowly, a notice says which and tells the operator to wait for saves
// instead of trying them again. It shows while a quick launcher step has been waiting five seconds or more, and for a
// minute after one finishes slowly. A launcher check-in, which answers from memory, measures the PC on its own.

const now = 1_000_000,
  at = (ago: number, ms: number) => ({at: now - ago, ms});

test('nothing shows unless a quick launcher step is slow', () => {
  assert.equal(slowNoticeMs, 5_000);
  assert.equal(slowNoticeClearMs, 60_000);
  assert.equal(pcSlowMs, 2_000);
  assert.equal(slowLauncherSource([], [], [], now), undefined);
  assert.equal(slowLauncherSource([], [], [now - 4_000], now), undefined);
  assert.equal(
    slowLauncherSource([at(1_000, 9_000)], [], [], now),
    undefined,
    'a pause in the page alone shows nothing'
  );
  assert.equal(slowLauncherSource([], [at(60_000, 20_000)], [], now), undefined, 'cleared a minute later');
  assert.equal(isQuickLauncherStep('lease-renew'), true);
  assert.equal(isQuickLauncherStep('sync-pipeline'), false, 'long work never shows the notice');
});

test('the notice names this PC, the network share, or both', () => {
  assert.equal(slowLauncherSource([at(1_000, 100)], [at(2_000, 12_000)], [], now), 'share', 'PC answers at once');
  assert.equal(slowLauncherSource([], [], [now - 6_000], now), 'share', 'a step stuck right now');
  assert.equal(slowLauncherSource([at(1_000, 7_000)], [at(2_000, 8_000)], [], now), 'pc', 'the PC accounts for it');
  assert.equal(slowLauncherSource([at(1_000, 4_000)], [at(2_000, 20_000)], [], now), 'both');
  assert.equal(slowLauncherSource([at(70_000, 9_000)], [at(2_000, 8_000)], [], now), 'share', 'old PC delays drop off');
  assert.match(slowSourceNotice.pc.title, /^This PC is responding slowly$/);
  assert.match(slowSourceNotice.share.title, /^The network share is responding slowly$/);
  assert.match(slowSourceNotice.both.title, /^This PC and the network share are both responding slowly$/);
  for (const notice of Object.values(slowSourceNotice))
    assert.match(notice.detail, /Wait for each (one|change) to finish instead of trying it again\./);
});

test('every quick launcher request is tracked, and the PC is checked only while one is waiting or was slow', () => {
  const source = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
  assert.match(
    source,
    /waiting=isQuickLauncherStep\(stage\)\?Symbol\(stage\):undefined;if\(waiting\)quickStepsWaiting\.set\(waiting,started\);try\{/
  );
  assert.match(
    source,
    /\}finally\{if\(waiting\)\{quickStepsWaiting\.delete\(waiting\);if\(Date\.now\(\)-started>=slowNoticeMs\)keepRecent\(slowQuickSteps,\{at:Date\.now\(\),ms:Date\.now\(\)-started\}\)\}\}\}/
  );
  assert.match(
    source,
    /if\(pcCheckStarted!==undefined\|\|\(!quickStepsWaiting\.size&&!slowQuickSteps\.some\(step=>now-step\.at<slowNoticeClearMs\)\)\)return;const started=\(pcCheckStarted=now\);try\{await readLauncherControl\(\)\}catch\{\}finally\{pcCheckStarted=undefined;keepRecent\(pcDelays,\{at:Date\.now\(\),ms:Date\.now\(\)-started\}\)\}/
  );
  assert.match(
    source,
    /export const launcherSlowSource=\(now=Date\.now\(\)\)=>slowLauncherSource\(pcCheckStarted===undefined\?pcDelays:\[\.\.\.pcDelays,\{at:now,ms:now-pcCheckStarted\}\],slowQuickSteps,Array\.from\(quickStepsWaiting\.values\(\)\),now\);/
  );
});

test('the notice can be closed until the slowness clears or what is slow changes', () => {
  const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8'),
    notice = readSource(new URL('../app/components/SlowLauncherNotice.tsx', import.meta.url), 'utf8');
  assert.match(header, /\{!snapshot&&<SlowLauncherNotice\/>\}\{props\.accessMode==='read-only'&&!snapshot&&/);
  assert.match(
    notice,
    /if\(document\.visibilityState==='visible'\)void checkLauncherResponse\(\);const current=launcherSlowSource\(\);setSource\(current\);if\(!current\)setClosedFor\(undefined\)/
  );
  assert.match(notice, /if\(!source\|\|source===closedFor\)return null;/);
  assert.match(notice, /aria-label="Close this notice" onClick=\{\(\)=>setClosedFor\(source\)\}>Close<\/button>/);
  assert.match(notice, /role="status"/);
});

test('the notice stays visible over open windows, and only its close button takes clicks', () => {
  const css = readSource(new URL('../app/globals.css', import.meta.url), 'utf8');
  assert.match(
    css,
    /\.read-only-banner\.slow-launcher-notice\{position:fixed;top:auto;bottom:16px;left:50%;z-index:90;width:min\(640px,calc\(100vw-32px\)\);margin:0;transform:translateX\(-50%\);display:flex;flex-wrap:nowrap;align-items:center;gap:14px;pointer-events:none\}\.slow-launcher-notice>div\{flex:1 1 auto;min-width:0\}\.slow-launcher-notice-close\{flex:none;margin-left:auto;pointer-events:auto\}/
  );
});
