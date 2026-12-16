import {defineConfig, globalIgnores} from 'eslint/config';
import nextVitals from 'eslint-config-next/core-web-vitals';
import nextTs from 'eslint-config-next/typescript';

const eslintConfig = defineConfig([
  ...nextVitals,
  ...nextTs,
  // eslint-plugin-react's "detect" setting calls context.getFilename(), which ESLint 10 removed.
  // Naming the installed React major avoids that call; keep it in step with package.json.
  {settings: {react: {version: '19.3'}}},
  // Type-aware rules that catch real bugs: an unhandled or misused promise, awaiting something that is not a
  // promise, and a switch that misses a case. They read the TypeScript project, which adds about a minute to lint.
  {
    files: ['**/*.{ts,tsx,mts}'],
    languageOptions: {parserOptions: {projectService: true, tsconfigRootDir: import.meta.dirname}},
    rules: {
      '@typescript-eslint/no-floating-promises': [
        'error',
        {allowForKnownSafeCalls: [{from: 'package', package: 'node:test', name: ['test', 'it', 'describe', 'suite']}]}
      ],
      '@typescript-eslint/no-misused-promises': 'error',
      '@typescript-eslint/await-thenable': 'error',
      '@typescript-eslint/switch-exhaustiveness-check': 'error',
      // An assertion the compiler says changes nothing only hides the real type.
      '@typescript-eslint/no-unnecessary-type-assertion': 'error'
    }
  },
  globalIgnores([
    '.next/**',
    'dist/**',
    'out/**',
    'build/**',
    'portable-launcher/wwwroot/**',
    'AUDIT-Portable/**',
    'InformationSystemUserTracker-Portable/**',
    'next-env.d.ts'
  ])
]);

export default eslintConfig;
