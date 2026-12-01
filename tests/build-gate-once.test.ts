import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';

const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const gate=read('../scripts/Test-BuildGate.ps1'),portable=read('../scripts/build-portable.ps1'),pkg=JSON.parse(read('../package.json')) as {scripts:Record<string,string>};

test('the build gate checks each exact source once and skips only a source that already passed',()=>{
 assert.match(gate,/\[switch\]\$Force/,'-Force always runs every check');
 assert.match(gate,/rev-parse HEAD/);
 assert.match(gate,/diff HEAD --binary/,'uncommitted changes are part of the fingerprint');
 assert.match(gate,/ls-files --others --exclude-standard/,'untracked files are part of the fingerprint');
 assert.match(gate,/if \(-not \$Force -and \$fingerprint -and \(Test-Path -LiteralPath \$stampPath\) -and \(\(Get-Content -LiteralPath \$stampPath -Raw\)\.Trim\(\) -eq \$fingerprint\)\)/);
 const checks=gate.indexOf('Running TypeScript checks'),storage=gate.indexOf('Test-PortableStorage.ps1'),stamp=gate.indexOf('Set-Content -LiteralPath $stampPath');
 assert.ok(checks>0&&storage>checks&&stamp>storage,'the pass is recorded only after every check has run');
 assert.match(gate,/if \(\$fingerprint -and \(Get-SourceFingerprint\) -eq \$fingerprint\)/,'a change made while the gate ran is not recorded as passed');
 for(const check of ['& $tsc --noEmit','& $eslint . --max-warnings 0','./scripts/run-regression.mjs','tests/fuzz.test.ts','Test-PortableStorage.ps1'])assert.ok(gate.includes(check),`the gate still runs ${check}`);
});

test('the builds still run the gate, so a build never skips checks on changed source',()=>{
 assert.match(pkg.scripts.prebuild,/Test-BuildGate\.ps1/);
 assert.match(portable,/& \(Join-Path \$PSScriptRoot "Test-BuildGate\.ps1"\)/);
 for(const name of ['security-build.yml','signed-release.yml']){
  const workflow=read(`../.github/workflows/${name}`);
  const gateStep=workflow.indexOf('run: ./scripts/Test-BuildGate.ps1'),build=workflow.indexOf('run: pnpm build');
  assert.ok(gateStep>0&&gateStep<build,`${name} runs the gate before the builds`);
  assert.doesNotMatch(workflow,/run: pnpm lint|run: pnpm test/,`${name} does not run lint and tests again outside the gate`);
 }
});
