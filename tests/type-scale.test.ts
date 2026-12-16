import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';
import {elementAt} from './support/defined.ts';

// UI audit batch 3: Windows' own fonts, a six-step size scale, three weights, and plain-case labels.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  // Comments are dropped so their wording is never mistaken for a rule.
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, ''),
  guide = read('../app/user-guide/user-guide.css');

test('the fonts are Segoe UI, Georgia and Consolas, all installed with Windows', () => {
  assert.match(css, /--font-ui:'Segoe UI',Arial,Helvetica,sans-serif;/);
  assert.match(css, /--font-display:Georgia,'Times New Roman',serif;/);
  assert.match(css, /--font-mono:Consolas,'Cascadia Mono','Courier New',monospace;/);
  assert.match(css, /:root\{font-family:var\(--font-ui\);/);
  const rules = css.slice(css.indexOf('--text-2xl'));
  assert.doesNotMatch(rules, /Georgia|Arial|Consolas/, 'outside the tokens, fonts are named only through the tokens');
  assert.doesNotMatch(css + guide, /@font-face|url\([^)]*\.(woff2?|ttf|otf)/, 'no font is downloaded or bundled');
});

test('text sizes come from the six-step scale, except the wordmark and symbol buttons', () => {
  for (const [name, px] of Object.entries({xs: 12, sm: 14, md: 16, lg: 20, xl: 26, '2xl': 34}))
    assert.match(css, new RegExp(`--text-${name}:${px}px[;}]`));
  const fixed = [...(css + guide).matchAll(/([^{}]+)\{[^{}]*font-size:(\d+)px/g)].map(m => elementAt(m, 1).trim());
  for (const selector of fixed)
    assert.match(selector, /\.close$|\.processing-value button$|\.notification>div button$|\.hero h1$/, selector);
  assert.match(css, /\.stats article strong\{font:700 var\(--text-xl\) var\(--font-ui\);/);
});

test('three weights: 400, 600 and 700', () => {
  const weights = new Set([...(css + guide).matchAll(/font-weight:(\d+)/g)].map(m => m[1]));
  for (const weight of weights)
    assert.ok(weight !== undefined && ['400', '600', '700'].includes(weight), `font-weight ${weight}`);
});

test('section labels are plain case; column headings and the access badge keep small capitals', () => {
  assert.match(
    css,
    /:is\(\.eyebrow,\.system-select label,\.operator-identity-field span,\.last-logon-card dt,\.health-times span,\.operation-history-list article>span,\.column-chips>span,\.quick-views>span\)\{text-transform:none;letter-spacing:0;font-size:var\(--text-xs\);font-weight:600\}/
  );
  assert.match(css, /th\{text-align:left;text-transform:uppercase;/);
});

test('timestamps and file names are set in Consolas', () => {
  assert.match(css, /\.health-times b,\.file-name\{font-family:var\(--font-mono\)\}/);
  assert.match(
    read('../app/components/EvidenceFilePicker.tsx'),
    /<span className="file-name">\{canonicalName\}<\/span>/
  );
  assert.match(read('../app/components/UserModal.tsx'), /<span className="file-name">\{a\.filename\}<\/span>/);
});
