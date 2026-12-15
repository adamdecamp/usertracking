import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';

const options = JSON.parse(readFileSync(new URL('../tsconfig.json', import.meta.url), 'utf8')).compilerOptions;

test('the TypeScript compiler keeps strict mode and the stricter checks turned on', () => {
  for (const flag of [
    'strict',
    'noImplicitReturns',
    'noImplicitOverride',
    'noFallthroughCasesInSwitch',
    'noUnusedLocals',
    'noUnusedParameters',
    'verbatimModuleSyntax'
  ])
    assert.equal(options[flag], true, `${flag} must stay on`);
});

test('lint keeps the type-aware rules that catch promise and switch mistakes', () => {
  const config = readFileSync(new URL('../eslint.config.mjs', import.meta.url), 'utf8');
  assert.match(config, /projectService: true/);
  for (const rule of ['no-floating-promises', 'no-misused-promises', 'await-thenable', 'switch-exhaustiveness-check'])
    assert.match(config, new RegExp(`'@typescript-eslint/${rule}': \\[?\\s*'error'`), `${rule} must stay an error`);
  // Only node:test's own calls are exempt from no-floating-promises.
  assert.match(config, /allowForKnownSafeCalls: \[\{from: 'package', package: 'node:test'/);
});
