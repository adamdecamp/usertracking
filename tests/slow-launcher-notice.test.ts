import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  isQuickLauncherStep,
  launcherRespondingSlowly,
  slowNoticeClearMs,
  slowNoticeMs
} from '../app/application/slow-launcher-requests.ts';
import {readSource} from './support/read-source.ts';

// When the PC or the shared folder answers slowly, a notice tells the operator to wait for saves instead of trying
// them again. It shows while a quick launcher step has been waiting five seconds or more, and for a minute after one
// finishes slowly.

test('the notice shows for a slow or stuck quick step and clears a minute later', () => {
  const now = 1_000_000;
  assert.equal(slowNoticeMs, 5_000);
  assert.equal(slowNoticeClearMs, 60_000);
  assert.equal(launcherRespondingSlowly(undefined, [], now), false);
  assert.equal(launcherRespondingSlowly(undefined, [now - 4_000], now), false);
  assert.equal(launcherRespondingSlowly(undefined, [now - 1_000, now - 6_000], now), true, 'a step stuck right now');
  assert.equal(launcherRespondingSlowly(now - 59_000, [], now), true);
  assert.equal(launcherRespondingSlowly(now - 60_000, [], now), false);
  assert.equal(isQuickLauncherStep('lease-renew'), true);
  assert.equal(isQuickLauncherStep('sync-pipeline'), false, 'long work never shows the notice');
});

test('every quick launcher request is tracked while it waits', () => {
  const source = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
  assert.match(
    source,
    /waiting=isQuickLauncherStep\(stage\)\?Symbol\(stage\):undefined;if\(waiting\)quickStepsWaiting\.set\(waiting,started\);try\{/
  );
  assert.match(
    source,
    /\}finally\{if\(waiting\)\{quickStepsWaiting\.delete\(waiting\);if\(Date\.now\(\)-started>=slowNoticeMs\)lastSlowQuickStepAt=Date\.now\(\)\}\}\}/
  );
  assert.match(
    source,
    /export const launcherSlow=\(now=Date\.now\(\)\)=>launcherRespondingSlowly\(lastSlowQuickStepAt,Array\.from\(quickStepsWaiting\.values\(\)\),now\);/
  );
});

test('the header shows the notice above the read-only banner', () => {
  const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8'),
    notice = readSource(new URL('../app/components/SlowLauncherNotice.tsx', import.meta.url), 'utf8');
  assert.match(header, /\{!snapshot&&<SlowLauncherNotice\/>\}\{props\.accessMode==='read-only'&&!snapshot&&/);
  assert.match(
    notice,
    /const timer=window\.setInterval\(\(\)=>setSlow\(launcherSlow\(\)\),2000\);return\(\)=>window\.clearInterval\(timer\)\},\[\]\);if\(!slow\)return null;/
  );
  assert.match(notice, /role="status"/);
  assert.match(notice, /Wait for each one to finish instead of trying it again\./);
});

test('the notice stays visible over open windows without blocking clicks', () => {
  const css = readSource(new URL('../app/globals.css', import.meta.url), 'utf8');
  assert.match(
    css,
    /\.read-only-banner\.slow-launcher-notice\{position:fixed;top:auto;bottom:16px;left:50%;z-index:90;width:min\(640px,calc\(100vw-32px\)\);margin:0;transform:translateX\(-50%\);pointer-events:none\}/
  );
});
