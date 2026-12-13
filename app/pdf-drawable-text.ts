/**
 * Text the reports' standard PDF fonts (Helvetica, WinAnsi encoding) can draw. Printable Latin-1, which covers
 * accented names and the middle dot the reports use between fields, and WinAnsi's typographic punctuation are
 * kept. Any other character, including control characters, becomes one "?", because pdf-lib refuses to draw a
 * character its standard fonts cannot encode.
 */
const winAnsiExtras = '€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ';
const notDrawable = new RegExp(`[^\\u0020-\\u007e\\u00a0-\\u00ff${winAnsiExtras}]`, 'gu');

export function drawableText(value: string) {
  return String(value).normalize('NFC').replace(notDrawable, '?');
}
