import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';

// UI batch 7a: dark mode is right by construction (control, surface and danger tokens), and gold means a warning.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, ''),
  guide = read('../app/user-guide/user-guide.css');

test('buttons, windows and the danger button take tokens that dark mode redefines', () => {
  assert.match(
    css,
    /--control-bg:#fff;--control-ink:var\(--brand-800\);--control-border:var\(--tone-300\);--surface:#fff;--danger-fill:#a8322a;/
  );
  assert.match(css, /\.dark\{[^}]*--surface:var\(--tone-900\);/);
  for (const surface of ['.modal{', '.session-lock>div{', '.access-mode-card{', '.last-logon-card{'])
    assert.match(css.slice(css.indexOf(surface)), /^[^}]*background:var\(--surface\);color:var\(--ink\)/, surface);
  assert.match(
    css,
    /\.danger-button\{justify-self:start;background:var\(--danger-fill\);border-color:var\(--danger-fill\);color:#fff\}/
  );
  assert.doesNotMatch(css, /\.dark button:not\(\[class\]\)/, 'no patch for unclassed buttons only');
});

test('pressed chips and the hovered main button keep white text at 4.5:1 or better in dark mode', () => {
  assert.match(css, /\.dark \.quick-views button\[aria-pressed='true'\]\{[^}]*color:#fff\}/);
  assert.match(css, /\.dark \.column-chips button\[aria-pressed='true'\]\{[^}]*color:#fff\}/);
  assert.match(css, /--action-hover:color-mix\(in srgb,var\(--brand-500\) 60%,var\(--brand-600\)\)/);
});

test('gold is kept for warnings: neutral forms, the active filter and the header focus are not gold', () => {
  assert.match(css, /\.change-box\{[^}]*border:1px solid var\(--rule\)/);
  assert.match(css, /\.directory-head \.filters \.active\{border-color:var\(--action\);background:var\(--brand-50\)/);
  assert.match(css, /\.hero\{--focus:var\(--brand-200\)/);
  assert.doesNotMatch(css, /\.workflow\{|\.dark \.identity-edit\{/);
});

test('checkboxes follow the scheme, disabled fields look disabled, and text is never tone-400 or tone-500', () => {
  assert.match(
    css,
    /:root\{font-family:var\(--font-ui\);color:var\(--ink\);background:var\(--paper\);accent-color:var\(--action\)\}/
  );
  assert.match(css, /\.app\{accent-color:var\(--action\);/);
  assert.match(
    css,
    /input:disabled,select:disabled,textarea:disabled\{background:var\(--tone-100\);color:var\(--ink-muted\)/
  );
  assert.doesNotMatch(css + guide, /[{;]color:var\(--tone-[45]00\)/);
});

test('Recent Activity and a finished processing result are ruled sections, not cards', () => {
  assert.match(
    css,
    /\.operation-history,\.processing-panel:not\(\.running\)\{background:transparent;border:0;border-bottom:1px solid var\(--rule\);border-radius:0;box-shadow:none\}/
  );
});

test('batch 7a review: Add User text, opaque dark filter fill and processing values follow the scheme', () => {
  const css = readFileSync(new URL('../app/globals.css', import.meta.url), 'utf8');
  assert.match(
    css,
    /\.directory-actions \.add-user-button,\s*\.toolbar-menus \.contact-users-button \{\s*color: var\(--control-ink\);/
  );
  assert.doesNotMatch(css, /brand-500\) 22%, transparent\)/);
  assert.match(css, /\.operation-history-list article\.running > span \{\s*color: var\(--link\);/);
});
