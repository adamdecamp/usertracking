import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {
  allowedHue,
  allowedHueRange,
  applyColorScheme,
  colorSchemes,
  customColorScheme,
  defaultColorSchemeId,
  legacyColorSchemeStorageKey,
  colorSchemeStorageKey,
  mainBrandColor,
  parseColorSchemeChoice,
  rampColors,
  resolveColorScheme,
  schemeColor,
  schemeVariables,
  storedColorSchemeChoice
} from '../app/color-schemes.ts';
import {defined, elementAt} from './support/defined.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const css = read('../app/globals.css');
const lightness = (hex: string) => {
  const v = [0, 2, 4].map(i => parseInt(hex.replace('#', '').slice(i, i + 2), 16) / 255);
  return (Math.max(...v) + Math.min(...v)) / 2;
};
const hue = (hex: string) => {
  const channel = (i: number) => parseInt(hex.replace('#', '').slice(i, i + 2), 16) / 255;
  const r = channel(0),
    g = channel(2),
    b = channel(4),
    max = Math.max(r, g, b),
    min = Math.min(r, g, b),
    d = max - min;
  if (!d) return 0;
  const h = max === r ? (g - b) / d + (g < b ? 6 : 0) : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return h * 60;
};

test('every color in the stylesheet comes from a ramp, a purpose name, or a fixed status color', () => {
  const ramps = Object.fromEntries([...css.matchAll(/--((?:brand|tone)-\d+):#([0-9a-f]{6})/g)].map(m => [m[1], m[2]]));
  assert.deepEqual(
    ramps,
    Object.fromEntries(rampColors.map(({name, hex}) => [name, hex])),
    'the scheme module lists exactly the ramps the stylesheet defines'
  );
  assert.doesNotMatch(css, /--rc-/, 'the old per-color scheme variables are gone');
  // Outside the token block, a color is white, a black or white shade, or a named variable.
  const rules = css.slice(css.indexOf('.hero{--focus'));
  const literals = [...rules.matchAll(/#([0-9a-fA-F]{3,8})\b/g)].map(m => elementAt(m, 1).toLowerCase());
  for (const hex of literals) assert.match(hex, /^(fff|ffffff[0-9a-f]{0,2}|000[0-9a-f]?)$/, `#${hex} is a named color`);
  for (const used of new Set(
    [...css.matchAll(/var\(--((?:brand|tone)-\d+)\)/g)].map(m => defined(m[1], 'the ramp name'))
  ))
    assert.ok(used in ramps, `--${used} is defined`);
  for (const status of ['ok', 'due', 'bad', 'exc'])
    assert.match(css, new RegExp(`--${status}:#[0-9a-f]{6};`), `status color --${status} is fixed, not on a ramp`);
  assert.match(css, /\.primary\{background:var\(--action\);border-color:var\(--action\);color:var\(--on-action\)\}/);
  assert.match(css, /--action:var\(--brand-700\)/, 'the main action is navy, not gold');
});

test('a scheme moves the ramps to its hue and keeps their lightness; the default navy sets nothing', () => {
  assert.equal(defaultColorSchemeId, 'navy');
  assert.deepEqual(schemeVariables(resolveColorScheme({id: defaultColorSchemeId})), {});
  const green = colorSchemes.find(scheme => scheme.id === 'green')!,
    variables = schemeVariables(green);
  assert.equal(Object.keys(variables).length, rampColors.length);
  for (const brand of [mainBrandColor, '42699a', 'ebedef', '535b65']) {
    const shifted = schemeColor(green, brand);
    assert.ok(Math.abs(lightness(shifted) - lightness(brand)) < 0.01, `${brand} keeps its lightness`);
  }
  assert.ok(Math.abs(hue(schemeColor(green, mainBrandColor)) - 157) < 2, 'the main brand color takes the scheme hue');
  const slate = colorSchemes.find(scheme => scheme.id === 'slate')!;
  assert.ok(Math.abs(lightness(schemeColor(slate, mainBrandColor)) - lightness(mainBrandColor)) < 0.01);
  for (const scheme of colorSchemes) {
    const h = hue(schemeColor(scheme, mainBrandColor));
    assert.ok(h >= 70 && h <= 300, `${scheme.label} avoids the red and gold status hues`);
  }
});

test('a custom color, a saved choice, and applying a scheme are all safe', () => {
  assert.equal(customColorScheme('not a color'), undefined);
  const custom = customColorScheme('#1e40af')!;
  assert.equal(custom.id, 'custom');
  assert.ok(Math.abs(custom.hue - 226) <= 2);
  assert.equal(resolveColorScheme({id: 'custom', custom: '#1e40af'}).id, 'custom');
  assert.deepEqual(
    [0, 20, 45, 69, 70, 157, 300, 301, 330, 345, 360, -10].map(allowedHue),
    [300, 70, 70, 70, 70, 157, 300, 300, 300, 300, 300, 300],
    'a hue outside the allowed range moves to the nearer edge'
  );
  for (const color of ['#cc0000', '#d4a62b', '#ff6600', '#ff0080']) {
    const scheme = customColorScheme(color)!,
      shown = hue(schemeColor(scheme, mainBrandColor));
    assert.ok(
      shown >= allowedHueRange.from - 2 && shown <= allowedHueRange.to + 2,
      `${color} never becomes a red or gold scheme`
    );
    assert.match(scheme.description, /moved off red and amber/);
  }
  assert.doesNotMatch(customColorScheme('#808080')!.description, /moved/, 'a gray has no hue to move');
  assert.doesNotMatch(custom.description, /moved/);
  for (const scheme of colorSchemes)
    assert.equal(allowedHue(scheme.hue), scheme.hue, `${scheme.label} is inside the allowed range`);
  assert.equal(
    resolveColorScheme({id: 'custom', custom: 'bad'}).id,
    defaultColorSchemeId,
    'a damaged custom value falls back to the default navy'
  );
  assert.equal(resolveColorScheme({id: 'unknown'}).id, defaultColorSchemeId);
  assert.deepEqual(parseColorSchemeChoice('{oops'), {id: defaultColorSchemeId});
  assert.deepEqual(parseColorSchemeChoice(null), {id: defaultColorSchemeId});
  assert.deepEqual(parseColorSchemeChoice('{"id":"navy"}'), {id: 'navy'});
  // Version 1 saved the old green default on every start, so only a scheme someone picked is carried over.
  const stored = (values: Record<string, string>) => storedColorSchemeChoice(key => values[key] ?? null);
  assert.deepEqual(stored({}), {id: 'navy'});
  assert.deepEqual(stored({[legacyColorSchemeStorageKey]: '{"id":"raptor"}'}), {id: 'navy'});
  assert.deepEqual(stored({[legacyColorSchemeStorageKey]: '{"id":"teal"}'}), {id: 'teal'});
  assert.deepEqual(
    stored({[legacyColorSchemeStorageKey]: '{"id":"teal"}', [colorSchemeStorageKey]: '{"id":"green"}'}),
    {id: 'green'},
    'a version 2 choice wins'
  );
  const properties = new Map<string, string>(),
    root = {
      style: {
        setProperty: (name: string, value: string) => {
          properties.set(name, value);
        },
        removeProperty: (name: string) => {
          properties.delete(name);
          return '';
        }
      }
    };
  applyColorScheme(
    colorSchemes.find(scheme => scheme.id === 'teal')!,
    root
  );
  assert.equal(properties.size, rampColors.length);
  applyColorScheme(resolveColorScheme({id: defaultColorSchemeId}), root);
  assert.equal(properties.size, 0, 'restoring the original removes every override');
});

test('Color Scheme is in System Tools for everyone and the choice is applied and kept like Dark Mode', () => {
  const header = read('../app/components/OperatorDashboardHeader.tsx'),
    page = read('../app/page.tsx'),
    modal = read('../app/components/ColorSchemeModal.tsx');
  const tools = header.slice(
    header.indexOf('>System Tools</summary>'),
    header.indexOf('</details>', header.indexOf('>System Tools</summary>'))
  );
  assert.match(
    tools,
    /<button onClick=\{\(\)=>runMenuAction\(props\.onColorScheme\)\}>Color Scheme<\/button>/,
    'available in every access mode'
  );
  assert.match(page, /ColorSchemeModal=lazy\(\(\)=>import\('\.\/components\/ColorSchemeModal'\)/);
  assert.match(
    page,
    /\{modal==='colors'&&<Suspense fallback=\{null\}><ColorSchemeModal choice=\{colorScheme\} onChoose=\{setColorScheme\}\/><\/Suspense>\}/
  );
  assert.match(page, /setColorScheme\(storedColorSchemeChoice\(key=>localStorage\.getItem\(key\)\)\)/);
  assert.match(
    page,
    /if\(!hydrated\)return;applyColorScheme\(resolveColorScheme\(colorScheme\),document\.documentElement\);try\{localStorage\.setItem\(colorSchemeStorageKey,JSON\.stringify\(colorScheme\)\)\}catch\{\}/,
    'the default state never overwrites a saved scheme before it is loaded'
  );
  assert.match(
    page,
    /useLayoutEffect\(\(\)=>\{try\{applyColorScheme\(resolveColorScheme\(storedColorSchemeChoice\(key=>localStorage\.getItem\(key\)\)\),document\.documentElement\)\}catch\{\}\},\[\]\);/,
    'a saved scheme is applied before the first paint'
  );
  assert.match(
    page,
    /useLayoutEffect\(\(\)=>\{try\{if\(localStorage\.getItem\('isut-theme'\)==='dark'\)document\.querySelector\('main\.app'\)\?\.classList\.add\('dark'\)\}catch\{\}\},\[\]\);/,
    'saved Dark Mode is applied before the first paint'
  );
  assert.match(
    modal,
    /role="radiogroup" aria-label="Color Scheme" data-ignore-unsaved>/,
    'a choice is saved at once, so closing the window never asks about unsaved changes'
  );
  assert.match(read('../app/components/AccessibleModal.tsx'), /!target\.closest\('\[data-ignore-unsaved\]'\)/);
  assert.match(modal, /Restore Default Colors/);
});

test('dark mode gives plain buttons and N/A badges their own dark colors', () => {
  // Every button without a fill of its own (classed or not) takes the control tokens, which dark mode redefines.
  assert.match(
    css,
    /\}button\{border:1px solid var\(--control-border\);background:var\(--control-bg\);color:var\(--control-ink\);/
  );
  assert.match(
    css,
    /\.dark\{[^}]*--control-bg:var\(--tone-850\);--control-ink:var\(--tone-100\);--control-border:var\(--tone-700\);/
  );
  assert.match(css, /\.status\.not-applicable\{background:var\(--na-bg\);color:var\(--na\)\}/);
  assert.match(css, /\.dark\{--paper:var\(--tone-950\);--ink:var\(--tone-100\);--ink-muted:var\(--tone-300\);/);
  assert.doesNotMatch(css, /^\s*color:var\(--tone-600\)/m, 'muted text uses --ink-muted, which flips in dark mode');
});
