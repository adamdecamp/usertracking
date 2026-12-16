/**
 * The printed label of a DD 2875 signature field: the words on the page just above its box. Older revisions give their
 * signature fields generic names such as "Signature13", so the label is what says whose signature it is. Everything
 * here works on positions already read from the page (PDF points, origin at the bottom left), so it needs no PDF.
 */

/** One run of text on a page: its baseline start and its width. */
export type PositionedText = {text: string; x: number; y: number; width: number};
/** A signature widget's box: bottom-left corner, width and height. */
export type WidgetRect = {x: number; y: number; width: number; height: number};
/** What is printed above a signature field: the words over its box, and the whole line(s) they sit on. */
export type SignatureFieldLabel = {label: string; row: string};

/** A label's baseline sits this far above the bottom of its box: at least `labelGapMin` and at most `labelGapMax`. */
const labelGapMin = 4,
  labelGapMax = 36,
  /** Runs whose baselines are this close are on the same line. */
  sameLine = 2.5,
  /** A label split over two lines has them about one line apart; anything further is another block. */
  splitLineGap = 13;

type Line = {y: number; items: PositionedText[]};

const tidy = (value: string) => value.replace(/\s+/g, ' ').trim();

/** Groups text runs into lines, top of the page first, each line's runs left to right. */
function textLines(items: readonly PositionedText[]): Line[] {
  const lines: Line[] = [];
  for (const item of [...items].filter(item => tidy(item.text)).sort((left, right) => right.y - left.y)) {
    const line = lines.find(candidate => Math.abs(candidate.y - item.y) <= sameLine);
    if (line) line.items.push(item);
    else lines.push({y: item.y, items: [item]});
  }
  for (const line of lines) line.items.sort((left, right) => left.x - right.x);
  return lines;
}

const overlaps = (item: PositionedText, rect: WidgetRect) =>
  item.x < rect.x + rect.width && item.x + Math.max(item.width, 0) > rect.x;
const lineText = (items: readonly PositionedText[]) => tidy(items.map(item => item.text).join(' '));

/**
 * The label printed above a signature box: the nearest line above it (within a few dozen points) with words over the
 * box, joined with the line right above that when the label is split over two lines. `row` is the full width of those
 * lines, so words at the start of the row (for example "Account Modification") can rule the field out. Undefined when
 * nothing is printed above the box.
 */
export function signatureFieldLabel(
  items: readonly PositionedText[],
  rect: WidgetRect
): SignatureFieldLabel | undefined {
  const above = textLines(items)
    .filter(line => line.y >= rect.y + labelGapMin && line.y <= rect.y + labelGapMax)
    .map(line => ({line, over: line.items.filter(item => overlaps(item, rect))}))
    .filter(entry => entry.over.length > 0)
    // Nearest first.
    .sort((left, right) => left.line.y - right.line.y);
  const [nearest, next] = above;
  if (!nearest) return;
  const used = next && next.line.y - nearest.line.y <= splitLineGap ? [next, nearest] : [nearest],
    label = tidy(used.map(entry => lineText(entry.over)).join(' ')),
    row = tidy(used.map(entry => lineText(entry.line.items)).join(' '));
  return label ? {label: label.slice(0, 300), row: row.slice(0, 500)} : undefined;
}

const normalized = (value: string) =>
  value
    .toUpperCase()
    .replace(/[^A-Z0-9]+/g, ' ')
    .trim();

/** Rows that record a later change to the account, not this request: account modification and annual revalidation. */
const laterChangeRow = /\b(?:MOD|MODIFICATION|MODIFIED|REVALIDATION|REVALIDATED)\b/;

/** True when the printed row is an account-modification or revalidation row. */
export function laterChangeSignatureRow(printed: Partial<SignatureFieldLabel> | undefined): boolean {
  return laterChangeRow.test(normalized(`${printed?.label ?? ''} ${printed?.row ?? ''}`));
}

/**
 * The Part IV column a signature field's printed label names: "created" for Created By or Processed By, "disabled" for
 * Disabled By. Modification and revalidation rows are neither.
 */
export function partIvSignatureColumn(
  printed: Partial<SignatureFieldLabel> | undefined
): 'created' | 'disabled' | undefined {
  if (!printed?.label || laterChangeSignatureRow(printed)) return;
  const label = normalized(printed.label);
  if (/\bDISABLED BY\b/.test(label)) return 'disabled';
  if (/\b(?:CREATED|PROCESSED) BY\b/.test(label)) return 'created';
  return undefined;
}
