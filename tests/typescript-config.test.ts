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
