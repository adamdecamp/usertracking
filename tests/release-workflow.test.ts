import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import {existsSync, statSync} from 'node:fs';
import test from 'node:test';
import {readPageSource} from './page-source.ts';

const validation = readSource(new URL('../.github/workflows/security-build.yml', import.meta.url), 'utf8');
const release = readSource(new URL('../.github/workflows/signed-release.yml', import.meta.url), 'utf8');
const buildScript = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const portableIndex = readSource(new URL('../portable/index.html', import.meta.url), 'utf8');
const packageData = JSON.parse(readSource(new URL('../package.json', import.meta.url), 'utf8')) as {version: string};
const page = readPageSource();
const operatorHeader = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8');
const dashboard = `${page}\n${operatorHeader}`;
const deletionService = readSource(new URL('../app/application/user-deletion-service.ts', import.meta.url), 'utf8');
const layout = readSource(new URL('../app/layout.tsx', import.meta.url), 'utf8');
const guide = readSource(new URL('../app/user-guide/page.tsx', import.meta.url), 'utf8');
const attestAction = 'actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6';

test('retries transient GitHub attestation service failures without weakening the final gate', () => {
  for (const workflow of [validation, release]) {
    assert.match(workflow, /id: attest_sbom\s+continue-on-error: true/);
    assert.match(workflow, /steps\.attest_sbom\.outcome == 'failure'/);
    assert.match(workflow, /id: attest_release\s+continue-on-error: true/);
    assert.match(workflow, /steps\.attest_release\.outcome == 'failure'/);
    assert.equal(workflow.split(attestAction).length - 1, 4);
  }
  assert.match(validation, /Retry build provenance and SBOM attestation[\s\S]*?sbom-path:/);
  assert.match(validation, /Retry release build provenance attestation[\s\S]*?SHA256SUMS\.txt/);
  assert.match(release, /Retry signed executable and SBOM attestation[\s\S]*?sbom-path:/);
  assert.match(release, /Retry signed release provenance attestation[\s\S]*?SHA256SUMS\.txt/);
});

test('packages the R.A.P.T.O.R. brand and application icons consistently', () => {
  for (const source of [validation, release, buildScript]) {
    assert.match(source, /RAPTOR\.exe/);
    assert.match(source, /RAPTOR-Executive-Capability-Summary\.pdf/);
    assert.doesNotMatch(source, /InformationSystemUserTracker\.exe/);
  }
  assert.match(buildScript, /win32icon:\$icon/);
  assert.match(buildScript, /Tracker\.Favicon/);
  assert.match(buildScript, /Tracker\.BrandLogo/);
  assert.match(layout, /favicon\.ico\?v=\$\{iconVersion\}/);
  assert.ok(portableIndex.includes(`/favicon.ico?v=${packageData.version}`));
  assert.match(launcher, /path == "\/favicon\.ico" \|\| path == "\/raptor-icon\.png"/);
  assert.match(
    launcher,
    /result\.Add\("\/raptor-icon\.png", new WebAsset \{ Bytes = LoadResource\("Tracker\.BrandLogo"\), ContentType = "image\/png" \}\)/
  );
  assert.match(page, /\(isMissingEvidenceError\(error\)\?missingErrors:blockingErrors\)\.push\(message\)/);
  assert.doesNotMatch(page, /Delete user completed with missing evidence files/);
  assert.doesNotMatch(page, /Disable user completed with missing evidence files/);
  assert.match(page, /formatDeleteUserCompletionAudit/);
  assert.match(deletionService, /already-missing evidence reference/);
  assert.match(dashboard, /<h1>R\.A\.P\.T\.O\.R\.<\/h1>/);
  assert.match(dashboard, /Role-Based Access Personnel Tracking &amp; Oversight - RockNet/);
  assert.match(dashboard, /src="\/raptor-icon\.png"/);
  assert.match(layout, /R\.A\.P\.T\.O\.R\. — Role-Based Access Personnel Tracking & Oversight - RockNet/);
  // The portable build serves portable/index.html, so its title must carry the same name as the Next.js layout.
  assert.match(
    portableIndex,
    /<title>R\.A\.P\.T\.O\.R\. — Role-Based Access Personnel Tracking &amp; Oversight - RockNet<\/title>/
  );
  assert.doesNotMatch(portableIndex, /Oversight Registry/);
  assert.match(guide, /R\.A\.P\.T\.O\.R\. User Guide/);
  assert.match(guide, /src="\/raptor-icon\.png"/);
  for (const asset of ['../public/raptor-icon.png', '../public/favicon.ico', '../portable-launcher/RAPTOR.ico']) {
    const url = new URL(asset, import.meta.url);
    assert.equal(existsSync(url), true, asset);
    assert.ok(statSync(url).size > 1000, asset);
  }
});

test('future version tags publish a verified formal GitHub Release', () => {
  assert.match(release, /push:\s+tags: \['v\*'\]/);
  assert.match(release, /pnpm audit --audit-level low --ignore GHSA-fc5q-39xc-vjpf/);
  assert.match(release, /gh release create "\$\{\{ github\.ref_name \}\}"/);
  for (const asset of [
    'release\\RAPTOR.exe',
    'release\\RAPTOR-Executive-Capability-Summary.pdf',
    'release\\SHA256SUMS.txt',
    'artifacts\\raptor-user-tracker.spdx.json'
  ]) {
    assert.ok(release.includes(`"${asset}"`), asset);
  }
  assert.match(release, /--verify-tag/);
  assert.match(release, /--generate-notes/);
});

test('release launcher is x64 and excludes the internal E2E constructor', () => {
  assert.match(buildScript, /\/platform:x64/);
  assert.match(launcher, /#if RAPTOR_E2E[\s\S]*?internal TrackerContext\(string e2eRoot\)[\s\S]*?#endif/);
  assert.doesNotMatch(buildScript, /RAPTOR_E2E/);
});
