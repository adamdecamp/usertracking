import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {defined} from './support/defined.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const gate = read('../scripts/Test-BuildGate.ps1'),
  fingerprint = read('../scripts/SourceFingerprint.ps1'),
  chaos = read('../scripts/Test-NetworkShareChaos.ps1'),
  portable = read('../scripts/build-portable.ps1'),
  pkg = JSON.parse(read('../package.json')) as {scripts: Record<string, string>};

test('the source fingerprint covers every change and survives git warnings in Windows PowerShell 5.1', () => {
  assert.match(fingerprint, /rev-parse HEAD/);
  assert.match(
    fingerprint,
    /-c core\.safecrlf=false diff HEAD --binary/,
    'uncommitted changes are part of the fingerprint, without line-ending notices'
  );
  assert.match(fingerprint, /ls-files --others --exclude-standard/, 'untracked files are part of the fingerprint');
  // Under "Stop", Windows PowerShell 5.1 turns git's stderr into an error, which emptied the fingerprint in CI.
  const body = fingerprint.slice(fingerprint.indexOf('function Get-SourceFingerprint'));
  assert.ok(
    body.indexOf("$ErrorActionPreference = 'Continue'") > 0 &&
      body.indexOf("$ErrorActionPreference = 'Continue'") < body.indexOf('rev-parse HEAD'),
    'git runs with Continue in the fingerprint'
  );
  assert.match(fingerprint, /if \(\$untrackedHashes\.Count -ne \$untracked\.Count\) \{ return \$null \}/);
});

test('the build gate checks each exact source once and skips only a source that already passed', () => {
  assert.match(gate, /\[switch\]\$Force/, '-Force always runs every check');
  assert.match(gate, /\. \(Join-Path \$PSScriptRoot "SourceFingerprint\.ps1"\)/);
  assert.match(
    gate,
    /if \(-not \$Force -and \$fingerprint -and \(Test-Path -LiteralPath \$stampPath\) -and \(\(Get-Content -LiteralPath \$stampPath -Raw\)\.Trim\(\) -eq \$fingerprint\)\)/
  );
  const checks = gate.indexOf('Running TypeScript checks'),
    storage = gate.indexOf('Test-PortableStorage.ps1'),
    stamp = gate.indexOf('Set-Content -LiteralPath $stampPath');
  assert.ok(checks > 0 && storage > checks && stamp > storage, 'the pass is recorded only after every check has run');
  assert.match(
    gate,
    /if \(\$fingerprint -and \(Get-SourceFingerprint \$projectRoot\) -eq \$fingerprint\)/,
    'a change made while the gate ran is not recorded as passed'
  );
  assert.match(
    gate,
    /The source fingerprint is unavailable, so every check runs and the pass is not recorded\./,
    'the log says why the gate ran'
  );
  for (const check of [
    '& $tsc --noEmit',
    '& $eslint . --max-warnings 0',
    './scripts/run-regression.mjs',
    'tests/fuzz.test.ts',
    'Test-PortableStorage.ps1'
  ])
    assert.ok(gate.includes(check), `the gate still runs ${check}`);
});

test('the network fault step does not repeat the launcher storage tests the gate already passed', () => {
  assert.match(chaos, /if \(-not \$Force -and \(Test-BuildGatePassed \$projectRoot\)\) \{/);
  assert.match(
    chaos,
    /else \{\s*\n[^\n]*\n\s*& \(Join-Path \$PSScriptRoot "Test-PortableStorage\.ps1"\)/,
    'changed source still runs them'
  );
  assert.ok(
    chaos.indexOf('Test-BuildGatePassed') < chaos.indexOf('if ($Roots.Count -eq 0)'),
    'live share probes still run when shares are supplied'
  );
});

test('the builds still run the gate, so a build never skips checks on changed source', () => {
  assert.match(defined(pkg.scripts.prebuild, 'the prebuild script'), /Test-BuildGate\.ps1/);
  assert.match(portable, /& \(Join-Path \$PSScriptRoot "Test-BuildGate\.ps1"\)/);
  for (const name of ['security-build.yml', 'signed-release.yml']) {
    const workflow = read(`../.github/workflows/${name}`);
    const gateStep = workflow.indexOf('run: ./scripts/Test-BuildGate.ps1'),
      chaosStep = workflow.indexOf('run: ./scripts/Test-NetworkShareChaos.ps1'),
      build = workflow.indexOf('run: pnpm build');
    assert.ok(gateStep > 0 && gateStep < build, `${name} runs the gate before the builds`);
    assert.ok(chaosStep > 0, `${name} still runs the network fault step`);
    assert.doesNotMatch(
      workflow,
      /run: pnpm lint|run: pnpm test/,
      `${name} does not run lint and tests again outside the gate`
    );
  }
});
