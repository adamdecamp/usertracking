import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';
import {elementAt} from './support/defined.ts';

// UI audit batch 4: the dashboard reads as one ruled page, with one corner size.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, ''),
  guide = read('../app/user-guide/user-guide.css');

test('one corner size; only progress bars and round marks are round', () => {
  assert.match(css, /--radius:6px[;}]/);
  const radii = [...(css + guide).matchAll(/([^{}]+)\{[^{}]*border-radius:([^;}]+)/g)].map(m => ({
    selector: elementAt(m, 1).trim(),
    value: m[2]
  }));
  for (const {selector, value} of radii)
    assert.ok(
      (value !== undefined && ['var(--radius)', '0', '50%', 'inherit'].includes(value)) ||
        /processing-track/.test(selector),
      `${selector}: border-radius ${value}`
    );
});

test('dashboard sections sit on the page, divided by rules, in light and dark', () => {
  assert.match(
    css,
    /:is\(\.toolbar,\.directory,\.compliance-trend,\.stats\),\.storage-health:not\(\.snapshot\)\{background:transparent;border:0;border-radius:0;box-shadow:none\}/
  );
  assert.doesNotMatch(
    css,
    /:is\([^)]*\.storage-health:not\(/,
    "a :not() inside the reset would outrank each section's own rule"
  );
  assert.match(css, /\.toolbar\{margin-top:22px;padding:0 0 14px;border-bottom:1px solid var\(--rule\)\}/);
  assert.match(css, /\.app\{background:var\(--paper\);color:var\(--ink\)\}/);
  // Dark mode sets only the rule color, so a section's own border-bottom still draws.
  assert.match(
    css,
    /\.dark :is\(\.toolbar,\.directory,\.compliance-trend,\.stats\),\.dark \.storage-health:not\(\.snapshot\)\{background:transparent;border-color:var\(--rule\)\}/
  );
  assert.doesNotMatch(css, /\.dark :is\([^)]*\.toolbar[^{]*\{[^}]*border:0/);
  assert.match(css, /\.storage-health\.snapshot\{margin-bottom:14px\}/, 'the status file warning keeps its box');
});

test('local changes and storage share one status line', () => {
  const card = read('../app/components/StorageHealthCard.tsx');
  assert.match(
    card,
    /className=\{`storage-health status-line \$\{health\.status\}`\} aria-label="Status"><SessionChangeIndicator summary=\{changes\}\/>/
  );
  assert.doesNotMatch(read('../app/components/OperatorDashboardHeader.tsx'), /<SessionChangeIndicator/);
  assert.match(css, /\.storage-health\.status-line\{[^}]*grid-template-columns:auto minmax\(220px,1fr\) auto auto;/);
  assert.match(css, /@media \(max-width:1300px\)\{\.storage-health\.status-line\{grid-template-columns:1fr 1fr auto\}/);
  assert.match(
    css,
    /@media \(max-width:760px\)\{[^@]*\.status-line \.health-times\{grid-template-columns:1fr;/,
    'times stack on narrow windows'
  );
});

test('the figures are one ruled row with status colors along the top', () => {
  assert.match(css, /\.stats\{margin-top:0;gap:0;border-bottom:1px solid var\(--rule\)\}/);
  assert.match(
    css,
    /\.dark \.stats \.stat-card\{[^}]*border-top:3px solid transparent;border-left:1px solid var\(--rule\);/
  );
  assert.match(css, /\.stats \.ok,\.dark \.stats \.ok\{border-top-color:var\(--ok-line\)\}/);
  assert.match(css, /\.stats \.due-soon,\.dark \.stats \.due-soon\{border-top-color:var\(--due-line\)\}/);
  assert.match(css, /\.stats \.stat-card:hover\{transform:none;box-shadow:none;/);
  assert.doesNotMatch(
    css,
    /\.stat-card:focus-visible\{outline-offset:-/,
    'the focus ring stays outside the figure text'
  );
  assert.match(
    css,
    /@media \(max-width:999px\)\{\.stats\{column-gap:24px\}\.stats>\*,\.stats \.stat-card,\.dark \.stats>\*,\.dark \.stats \.stat-card\{border-left:0;/
  );
});
