import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';
import {fileURLToPath} from 'node:url';
import {ESLint} from 'eslint';

const options = JSON.parse(readFileSync(new URL('../tsconfig.json', import.meta.url), 'utf8')).compilerOptions;

test('the TypeScript compiler keeps strict mode and the stricter checks turned on', () => {
  for (const flag of [
    'strict',
    'noImplicitReturns',
    'noImplicitOverride',
    'noFallthroughCasesInSwitch',
    'noUnusedLocals',
    'noUnusedParameters',
    'verbatimModuleSyntax',
    'exactOptionalPropertyTypes',
    'noUncheckedIndexedAccess'
  ])
    assert.equal(options[flag], true, `${flag} must stay on`);
});

test('lint applies the type-aware rules that catch promise and switch mistakes', async () => {
  // Ask ESLint for the config it really uses, so a later block that turns a rule off is caught too.
  const eslint = new ESLint({cwd: fileURLToPath(new URL('..', import.meta.url))});
  for (const file of ['app/page.tsx', 'tests/example.test.ts', 'scripts/example.mts']) {
    const config = await eslint.calculateConfigForFile(file);
    assert.equal(config.languageOptions.parserOptions.projectService, true, `${file}: projectService`);
    for (const rule of [
      'no-floating-promises',
      'no-misused-promises',
      'await-thenable',
      'switch-exhaustiveness-check',
      'no-unnecessary-type-assertion'
    ])
      assert.equal(config.rules[`@typescript-eslint/${rule}`]?.[0], 2, `${file}: ${rule} must stay an error`);
    // Only node:test's own calls are exempt from no-floating-promises.
    assert.deepEqual(config.rules['@typescript-eslint/no-floating-promises'][1].allowForKnownSafeCalls, [
      {from: 'package', package: 'node:test', name: ['test', 'it', 'describe', 'suite']}
    ]);
  }
});
