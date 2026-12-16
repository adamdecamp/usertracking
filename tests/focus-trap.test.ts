import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import {readdirSync} from 'node:fs';
import test from 'node:test';
import {defined} from './support/defined.ts';

// A screen that announces itself as a modal dialog must keep keyboard focus inside it. AccessibleModal does that
// itself; every other such screen must use the shared focus trap. Without it, Tab reaches the page behind a
// screen that is meant to block it, including the session lock.
const directory = new URL('../app/components/', import.meta.url);
const files = readdirSync(directory).filter(name => name.endsWith('.tsx'));
const read = (name: string) => readSource(new URL(name, directory), 'utf8');

test('every modal dialog outside AccessibleModal uses the shared focus trap on the element it announces', () => {
  assert.ok(files.length > 20, 'the component files were read');
  const screens: string[] = [];
  for (const name of files) {
    if (name === 'AccessibleModal.tsx') continue;
    const source = read(name),
      dialogs = [...source.matchAll(/<div([^>]*)role="dialog" aria-modal="true"/g)];
    if (!dialogs.length) continue;
    assert.match(source, /import \{useFocusTrap\} from '\.\/useFocusTrap(?:\.ts)?';/, `${name} imports the focus trap`);
    const refs = new Set<string>();
    for (const dialog of dialogs) {
      const ref = /ref=\{(\w+)\} tabIndex=\{-1\}/.exec(defined(dialog[1], 'the dialog attributes'))?.[1];
      assert.ok(ref, `${name} puts a ref and tabIndex on its modal dialog element`);
      refs.add(ref);
      screens.push(name);
    }
    for (const ref of refs)
      assert.match(source, new RegExp(`useFocusTrap\\(${ref}[,)]`), `${name} traps focus in ${ref}`);
  }
  assert.equal(
    screens.length,
    7,
    'the identity gate, access gate, session lock, logon notice, two recovery panels, and the Sync PDF preview'
  );
  assert.doesNotMatch(
    files.map(read).join('\n'),
    /aria-modal="true"(?![^>]*>)|role="alertdialog"/,
    'no other kind of modal element exists'
  );
});

test('nothing can cover the session lock, and the full-window PDF preview stays above the windows it opens from', () => {
  const css = readSource(new URL('../globals.css', directory), 'utf8');
  // Found by plain text search rather than a pattern built from the selector, so no selector needs escaping.
  const layer = (selector: string) => {
    const start = css.indexOf(`${selector}{`),
      end = start < 0 ? -1 : css.indexOf('}', start),
      match = end < 0 ? null : /z-index:(\d+)/.exec(css.slice(start, end));
    assert.ok(match, `${selector} has a layer`);
    return Number(match[1]);
  };
  const lock = layer('.session-lock'),
    preview = layer('.renamer-preview-overlay');
  // Notifications float above everything so a message is never hidden; every other layer is below the lock.
  for (const below of [
    '.backdrop',
    '.processing-panel.running',
    '.action-menu[open]',
    '.collision-preview-overlay',
    '.skip-link',
    '.access-mode-gate',
    '.last-logon-notice',
    '.renamer-preview-overlay'
  ])
    assert.ok(layer(below) < lock, `${below} (${layer(below)}) is below the session lock (${lock})`);
  assert.ok(lock < layer('.notification-center'));
  for (const below of ['.backdrop', '.collision-preview-overlay', '.action-menu[open]', '.skip-link'])
    assert.ok(layer(below) < preview, `${below} is below the PDF preview`);
  const layers = [...css.matchAll(/z-index:(\d+)/g)].map(match => Number(match[1]));
  assert.ok(Math.max(...layers) <= layer('.notification-center'), 'no layer is set above the notification center');
});

test('the focus trap keeps Tab and focus on the newest screen and its notifications, and gives focus back on closing', () => {
  const trap = readSource(new URL('useFocusTrap.ts', directory), 'utf8'),
    modal = read('AccessibleModal.tsx');
  assert.match(modal, /export const focusableSelector=/, 'both use the same definition of a focusable control');
  assert.match(trap, /import \{visibleControls\} from '\.\/AccessibleModal';/);
  // An ordinary window gives Tab the same route: its own controls, then any notifications, then back.
  assert.match(
    modal,
    /export const visibleControls=\(root:HTMLElement\)=>Array\.from\(root\.querySelectorAll<HTMLElement>\(controlSelector\)\)\.filter\(item=>item\.offsetParent!==null\);/
  );
  assert.match(
    modal,
    /const area=document\.querySelector<HTMLElement>\('\.notification-center'\),active=document\.activeElement,inNotes=!!area&&area\.contains\(active\);(?:\/\/[^\n]*\n)?if\(active instanceof HTMLElement&&active!==document\.body&&!dialog\.contains\(active\)&&active\.closest\('\[aria-modal="true"\]'\)\)return;if\(!dialog\.contains\(active\)&&!inNotes\)\{const own=visibleControls\(dialog\);event\.preventDefault\(\);\(\(event\.shiftKey\?own\.at\(-1\):own\[0\]\)\?\?dialog\)\.focus\(\);return\}/
  );
  assert.match(
    modal,
    /const own=visibleControls\(dialog\),notes=area\?visibleControls\(area\):\[\],group=inNotes\?notes:own,next=\(inNotes\?own:notes\)\.length\?\(inNotes\?own:notes\):group;/
  );
  assert.match(
    modal,
    /if\(event\.shiftKey&&\(!group\.length\|\|active===group\[0\]\|\|active===dialog\)\)\{event\.preventDefault\(\);next\.at\(-1\)\?\.focus\(\)\}else if\(!event\.shiftKey&&\(!group\.length\|\|active===group\.at\(-1\)\)\)\{event\.preventDefault\(\);next\[0\]\?\.focus\(\)\}/
  );
  assert.match(trap, /document\.addEventListener\('keydown',onKeyDown,true\)/, 'it runs before the page handlers');
  assert.match(
    trap,
    /const topTrap=\(\)=>\[\.\.\.traps\]\.reverse\(\)\.find\(item=>!!item\.current&&item\.current\.isConnected\);/,
    'only the newest screen on screen acts'
  );
  // Escape belongs to the screen on top: it never reaches a window hidden behind a lock or gate, and it closes
  // only the Sync PDF preview, not the Sync review underneath it.
  assert.match(trap, /if\(event\.key!=='Tab'&&event\.key!=='Escape'\)return;/);
  assert.match(
    trap,
    /event\.preventDefault\(\);event\.stopPropagation\(\);escapeActions\.get\(trap\)\?\.\(\);return;?/
  );
  assert.match(
    read('SyncReview.tsx'),
    /useFocusTrap\(previewScreen,Boolean\(collisionPreview\.loading\|\|collisionPreview\.error\|\|collisionPreview\.url\),\(\)=>closeCollisionPreview\(\)\);/
  );
  for (const name of [
    'SessionPanels.tsx',
    'LastLogonNotice.tsx',
    'LegacyWorkspaceRecoveryPanel.tsx',
    'ReadOnlyRecoveryPanel.tsx'
  ])
    // A screen may pause its trap while a window above it is open (the access gate under the passphrase window), but
    // it never gets an Escape action, the third argument.
    assert.doesNotMatch(
      read(name),
      /useFocusTrap\(\w+,[^,)]*,/,
      `${name} must be answered, so Escape does nothing there`
    );
  assert.match(
    trap,
    /if\(!inScreen&&!inNotes\)\{stay\(event\.shiftKey\?items\[items\.length-1\]:items\[0\]\);return\}/,
    'Tab from outside is pulled in'
  );
  assert.match(
    trap,
    /if\(event\.shiftKey&&\(!group\.length\|\|active===group\[0\]\|\|active===container\)\)stay\(next\[next\.length-1\]\);\s*else if\(!event\.shiftKey&&\(!group\.length\|\|active===group\[group\.length-1\]\)\)stay\(next\[0\]\);?/
  );
  // The trap never steps aside for another window: one that opens behind a lock must not take the keyboard.
  assert.doesNotMatch(trap, /otherDialog|closest\(/, 'no rule lets focus stay in a window behind the screen');
  assert.match(
    trap,
    /document\.addEventListener\('focusin',onFocusIn\)/,
    'focus that lands outside is pulled back at once'
  );
  assert.match(
    trap,
    /if\(!container\|\|!\(target instanceof Node\)\|\|container\.contains\(target\)\|\|notificationArea\(container\)\?\.contains\(target\)\)return;\s*\(visibleItems\(container\)\[0\]\?\?container\)\.focus\(\);?/
  );
  // Notifications float above every screen, so the keyboard must reach them, including "View Details".
  assert.match(trap, /document\.querySelector<HTMLElement>\('\.notification-center'\)/);
  assert.match(modal, /export const controlSelector=`\$\{focusableSelector\}, summary`;/);
  assert.match(
    read('NotificationCenter.tsx'),
    /<aside className="notification-center"/,
    'the notification area still has the name the trap looks for'
  );
  // Tab now passes through notifications on every loop, so one that had the focus must be able to close itself again.
  const notes = read('NotificationCenter.tsx');
  assert.match(
    notes,
    /onFocus=\{\(\)=>hold\(item\.id,true\)\} onBlur=\{event=>\{const article=event\.currentTarget;if\(!article\.contains\(event\.relatedTarget\)&&!article\.querySelector\('details\[open\]'\)&&!article\.matches\(':hover'\)\)hold\(item\.id,false\)\}\}/,
    'the close timer resumes when focus leaves a notification'
  );
  assert.match(
    notes,
    /onMouseLeave=\{event=>\{if\(!event\.currentTarget\.querySelector\('details\[open\]'\)&&!event\.currentTarget\.contains\(document\.activeElement\)\)hold\(item\.id,false\)\}\}/,
    'moving the mouse away does not close a notification that has the focus'
  );
  assert.match(
    trap,
    /if\(opener\?\.isConnected&&\(!document\.activeElement\|\|document\.activeElement===document\.body\)\)opener\.focus\(\)/,
    'closing gives focus back unless something else took it'
  );
  assert.match(
    trap,
    /if\(!traps\.length\)\{document\.removeEventListener\('keydown',onKeyDown,true\);document\.removeEventListener\('focusin',onFocusIn\)\}/
  );
});
