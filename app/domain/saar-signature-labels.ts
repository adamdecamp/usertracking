/**
 * The printed label of a DD 2875 signature field: the words printed in the cell beside its box, or else just above it. Older revisions give their
 * signature fields generic names such as "Signature13", so the label is what says whose signature it is. Everything
 * here works on positions already read from the page (PDF points, origin at the bottom left), so it needs no PDF.
 */

/** One run of text on a page: its baseline start and its width. */
export type PositionedText = {text: string; x: number; y: number; width: number};
/** A signature widget's box: bottom-left corner, width and height. */
export type WidgetRect = {x: number; y: number; width: number; height: number};
/** What is printed above a signature field: the words over its box, and the whole line(s) they sit on. */
export type SignatureFieldLabel = {label: string; row: string};

/**
 * A label's baseline sits at least `labelGapMin` above the bottom of its box and at most `labelGapAboveTop` above its
 * top, so a tall box still finds the label printed over it.
 */
const labelGapMin = 4,
  labelGapAboveTop = 24,
  /** Runs whose baselines are this close are on the same line. */
  sameLine = 2.5,
  /** A label split over two lines has them about one line apart; anything further is another block. */
  splitLineGap = 13,
  /** A label in the cell beside a box ends at most this far before the box's left edge (or runs into it). */
  leftLabelGap = 60,
  /** Words in one cell are at most this far apart; a wider gap starts the next cell. */
  cellGap = 15;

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
/**
 * A run that starts well left of the box or runs well past it is a whole row that pdf.js read as one item (cells drawn
 * together often come back that way), not the box's own label, so it cannot say which column the box is in.
 */
const spansPastBox = (item: PositionedText, rect: WidgetRect) =>
  item.x < rect.x - rect.width / 2 || item.x + Math.max(item.width, 0) > rect.x + rect.width * 1.5;
/** Runs that touch are one word that pdf.js split (for example "I" + "SSM/O"), so they join without a space. */
const touching = 1;
const lineText = (items: readonly PositionedText[]) =>
  tidy(
    items
      .map((item, index) => {
        const previous = items[index - 1];
        return previous && item.x <= previous.x + Math.max(previous.width, 0) + touching ? item.text : ` ${item.text}`;
      })
      .join('')
  );

/**
 * The label printed in the cell beside a signature box: on each line within the box's height, the run of words that
 * ends just before the box or runs into it, without the cells further left. Many forms print "23. SIGNATURE OF ...
 * ISSM/O" this way, with the box on the same row, while the line above the box belongs to the block before it.
 */
function besideLabel(lines: readonly Line[], rect: WidgetRect): Line[] {
  const end = (item: PositionedText) => item.x + Math.max(item.width, 0);
  return lines
    .filter(line => line.y >= rect.y - sameLine && line.y <= rect.y + Math.max(rect.height, 0) + sameLine)
    .map(line => {
      const cells: PositionedText[][] = [];
      for (const item of line.items) {
        const cell = cells[cells.length - 1],
          last = cell?.[cell.length - 1];
        if (cell && last && item.x - end(last) <= cellGap) cell.push(item);
        else cells.push([item]);
      }
      const beside = cells.filter(cell => {
        const from = cell[0]?.x ?? rect.x,
          to = Math.max(...cell.map(end));
        return from < rect.x && (to > rect.x || rect.x - to <= leftLabelGap);
      });
      return {y: line.y, items: beside[beside.length - 1] ?? []};
    })
    .filter(line => line.items.length > 0);
}

/**
 * The label of a signature box: the words in the cell beside it when there are any; otherwise the nearest line above it (from just over its bottom to a little over its
 * top) with words over the box, joined with the line right above that when the label is split over two lines. A run
 * that spans far past the box is not its label. `row` is every line from the box up to about one line over the label,
 * at full width, so words beside or between the label's lines (for example an "Account Modification" heading) can rule
 * the field out. Undefined when nothing is printed above the box.
 */
export function signatureFieldLabel(
  items: readonly PositionedText[],
  rect: WidgetRect
): SignatureFieldLabel | undefined {
  // Top of the page first, as textLines returns them.
  const lines = textLines(items),
    left = besideLabel(lines, rect),
    leftText = tidy(left.map(line => lineText(line.items)).join(' '));
  const band = lines.filter(
    line => line.y >= rect.y + labelGapMin && line.y <= rect.y + Math.max(rect.height, 0) + labelGapAboveTop
  );
  const above = band
    .map(line => ({line, over: line.items.filter(item => overlaps(item, rect) && !spansPastBox(item, rect))}))
    .filter(entry => entry.over.length > 0)
    // Nearest first.
    .sort((left, right) => left.line.y - right.line.y);
  const [nearest, next] = above;
  if (leftText) {
    const top = Math.max(...left.map(line => line.y)),
      row = tidy(
        lines
          .filter(line => line.y >= rect.y - sameLine && line.y <= top + splitLineGap)
          .map(line => lineText(line.items))
          .join(' ')
      );
    return {label: leftText.slice(0, 300), row: row.slice(0, 500)};
  }
  if (!nearest) return;
  const used = next && next.line.y - nearest.line.y <= splitLineGap ? [next, nearest] : [nearest],
    labelTop = Math.max(...used.map(entry => entry.line.y)),
    label = tidy(used.map(entry => lineText(entry.over)).join(' ')),
    row = tidy(
      band
        .filter(line => line.y <= labelTop + splitLineGap)
        .map(line => lineText(line.items))
        .join(' ')
    );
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

/** True when a label names both Part IV columns: a whole row read as one, which says neither column. */
export function labelNamesBothPartIvColumns(label: string): boolean {
  const words = normalized(label);
  return /\bDISABLED BY\b/.test(words) && /\b(?:CREATED|PROCESSED) BY\b/.test(words);
}

/**
 * The Part IV column a signature field's printed label names: "created" for Created By or Processed By, "disabled" for
 * Disabled By. Modification and revalidation rows are neither, and so is a label that names both columns.
 */
export function partIvSignatureColumn(
  printed: Partial<SignatureFieldLabel> | undefined
): 'created' | 'disabled' | undefined {
  if (!printed?.label || laterChangeSignatureRow(printed) || labelNamesBothPartIvColumns(printed.label)) return;
  const label = normalized(printed.label);
  if (/\bDISABLED BY\b/.test(label)) return 'disabled';
  if (/\b(?:CREATED|PROCESSED) BY\b/.test(label)) return 'created';
  return undefined;
}
