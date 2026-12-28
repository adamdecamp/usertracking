import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// The Possible Existing User chooser used the three-column row made for a checkbox line. Its hint landed in the last
// column, which shrank to one character wide because the hint may break anywhere, and the box grew many screens tall.
const css = readSource(new URL('../app/globals.css', import.meta.url), 'utf8'),
  review = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8'),
  rule = (selector: string) => {
    const start = css.indexOf(`${selector}{`);
    assert.ok(start >= 0, `${selector} has a rule`);
    return css.slice(start, css.indexOf('}', start));
  };

test('the Possible Existing User chooser stacks its label, list and hint in one column', () => {
  assert.match(review, /<label className="sync-possible-match">Possible Existing User<select/);
  const chooser = rule('.sync-new-user>label.sync-possible-match');
  assert.match(chooser, /grid-template-columns:minmax\(0,1fr\)/);
  assert.match(chooser, /align-items:stretch/);
});

test('a long name in the list cannot widen the chooser past the review window', () => {
  assert.match(rule('.sync-new-user>label.sync-possible-match select'), /width:100%;min-width:0/);
});
