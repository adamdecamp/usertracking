import {
  decodePDFRawStream,
  PDFArray,
  PDFCheckBox,
  PDFDict,
  PDFDocument,
  PDFHexString,
  PDFName,
  PDFNumber,
  PDFRawStream,
  PDFSignature,
  PDFStream,
  PDFString,
  PDFTextField,
  type PDFField,
  type PDFWidgetAnnotation
} from 'pdf-lib';
import {
  partIvSignatureColumn,
  signatureFieldLabel,
  type PositionedText,
  type SignatureFieldLabel,
  type WidgetRect
} from './domain/saar-signature-labels.ts';
import {saarSignatureNameIsGeneric} from './domain/saar-stages.ts';

const clean = (value: string, max = 500) =>
  value
    .replace(/<[^>]*>/g, ' ')
    .replace(/[\r\n\u0000-\u001f\u007f]/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .slice(0, max);
const normalizedName = (value: string) =>
  value
    .toUpperCase()
    .replace(/[^A-Z0-9]+/g, ' ')
    .trim();
const emailPattern =
  /[A-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Z0-9](?:[A-Z0-9-]{0,61}[A-Z0-9])?(?:\.[A-Z0-9](?:[A-Z0-9-]{0,61}[A-Z0-9])?)+/gi;
const spacedEmailPattern =
  /[A-Z0-9.!#$%&'*+/=?^_`{|}~-]+\s*@\s*[A-Z0-9](?:[A-Z0-9-]{0,61}[A-Z0-9])?(?:\s*\.\s*[A-Z0-9](?:[A-Z0-9-]{0,61}[A-Z0-9])?)+/gi;

function emailOccurrences(value: string) {
  const normalized = value.replace(/[\u0000-\u001f\u007f\u00ad\u200b-\u200d\u2060\ufeff]+/g, ' ').replace(/\s+/g, ' '),
    matches = [...normalized.matchAll(emailPattern), ...normalized.matchAll(spacedEmailPattern)];
  const seen = new Set<string>();
  return matches
    .sort((left, right) => (left.index ?? 0) - (right.index ?? 0))
    .map(match => ({
      value: match[0]
        .replace(/\s+/g, '')
        .replace(/^[<([{]+|[>\])},;:]+$/g, '')
        .toLowerCase(),
      index: match.index ?? 0
    }))
    .filter(item => {
      const key = `${item.index}\u0000${item.value}`;
      if (seen.has(key)) return false;
      seen.add(key);
      return true;
    });
}
const emailsIn = (value: string) => Array.from(new Set(emailOccurrences(value).map(item => item.value)));

export type SaarIdentity = {last: string; first: string; middle?: string | undefined};
export type SaarDesignation = 'MIL' | 'CIV' | 'CTR';
export type SaarFormFields = {
  fillable: boolean;
  format?: 'AcroForm' | 'XFA' | undefined;
  identity?: SaarIdentity | undefined;
  organization?: string | undefined;
  email?: string | undefined;
  designation?: SaarDesignation | undefined;
  requestDate?: string | undefined;
  createdDate?: string | undefined;
  disabledDate?: string | undefined;
  createdBySigned?: boolean | undefined;
  disabledBySigned?: boolean | undefined;
  signedFieldNames?: string[] | undefined;
};
export type PdfDigitalSignatureSummary = {
  signedFieldNames: string[];
  createdBySigned: boolean;
  disabledBySigned: boolean;
  createdDate?: string | undefined;
  disabledDate?: string | undefined;
};

const calendarDate = (year: number, month: number, day: number) => {
  const date = new Date(Date.UTC(year, month - 1, day));
  return year >= 1900 &&
    year <= 2099 &&
    date.getUTCFullYear() === year &&
    date.getUTCMonth() === month - 1 &&
    date.getUTCDate() === day
    ? date
    : undefined;
};
const shortYear = (value: string) => (value.length === 2 ? (+value >= 70 ? 1900 + +value : 2000 + +value) : +value);
const monthNames = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'];
/** The three capture groups of a date pattern's match. Every group always takes part, so all three are set. */
function threeGroups(match: RegExpMatchArray | null): [string, string, string] | undefined {
  const [, first, second, third] = match ?? [];
  return first === undefined || second === undefined || third === undefined ? undefined : [first, second, third];
}
export function parseSaarRequestDate(value?: string) {
  const source = clean(value ?? '', 200).toUpperCase();
  if (!source) return;
  const pdf = threeGroups(source.match(/^D:(\d{4})(\d{2})(\d{2})/)),
    iso = threeGroups(source.match(/^(\d{4})[-/.]?(\d{2})[-/.]?(\d{2})$/)),
    us = threeGroups(source.match(/^(\d{1,2})[-/.](\d{1,2})[-/.](\d{2}|\d{4})$/)),
    dayMonth = threeGroups(source.match(/^(\d{1,2})[-_. ]*([A-Z]{3})[-_. ]*(\d{2}|\d{4})$/)),
    monthDay = threeGroups(source.match(/^([A-Z]{3})[-_. ]*(\d{1,2})[-_. ]*(\d{2}|\d{4})$/));
  let parts: [number, number, number] | undefined;
  if (pdf) {
    const [year, month, day] = pdf;
    parts = [+year, +month, +day];
  } else if (iso) {
    const [year, month, day] = iso;
    parts = [+year, +month, +day];
  } else if (us) {
    const [month, day, year] = us;
    parts = [shortYear(year), +month, +day];
  } else if (dayMonth && monthNames.includes(dayMonth[1])) {
    const [day, month, year] = dayMonth;
    parts = [shortYear(year), monthNames.indexOf(month) + 1, +day];
  } else if (monthDay && monthNames.includes(monthDay[0])) {
    const [month, day, year] = monthDay;
    parts = [shortYear(year), monthNames.indexOf(month) + 1, +day];
  }
  if (!parts) return;
  const date = calendarDate(...parts);
  return date?.toISOString().slice(0, 10);
}

export function officialEmailFromText(text: string) {
  const source = text
      .replace(/[\u0000-\u001f\u007f]+/g, ' ')
      .replace(/\u00ad/g, '-')
      .replace(/\s+/g, ' ')
      .slice(0, 500000),
    labels = Array.from(source.matchAll(/\bOFFICIAL(?:\s*\/\s*ORGANIZATION)?\s+E[\s-]*MAIL(?:\s+ADDRESS)?\b/gi));
  for (const label of labels) {
    const start = (label.index ?? 0) + label[0].length,
      window = source.slice(start, start + 400),
      match = emailOccurrences(window)[0];
    if (!match) continue;
    const before = window.slice(0, match.index);
    if (
      /\b(?:SUPERVISORS?|SPONSORS?|SECURITY\s+MANAGERS?|APPROVING\s+OFFICIALS?)\b.{0,60}\bE[\s-]*MAIL\b/i.test(before)
    )
      continue;
    return match.value;
  }
  return undefined;
}

export function firstEmailFromText(text: string) {
  const source = text
    .replace(/[\u0000-\u001f\u007f]+/g, ' ')
    .replace(/\u00ad/g, '-')
    .replace(/\s+/g, ' ')
    .slice(0, 500000);
  return emailsIn(source)[0];
}

export function parseSaarName(value: string): SaarIdentity | undefined {
  const source = clean(value, 300);
  if (!source) return;
  let last = '',
    first = '',
    middle = '';
  if (source.includes(',')) {
    // Everything before the first comma is the last name; the rest, with its commas as spaces, holds the others.
    const comma = source.indexOf(','),
      rawLast = source.slice(0, comma),
      remaining = source
        .slice(comma + 1)
        .split(',')
        .join(' ')
        .trim()
        .split(/\s+/)
        .filter(Boolean);
    last = clean(rawLast, 100);
    first = clean(remaining.shift() ?? '', 100);
    middle = clean(remaining.shift() ?? '', 10).slice(0, 1);
  } else {
    const parts = source.split(/\s+/).filter(Boolean);
    last = clean(parts.shift() ?? '', 100);
    first = clean(parts.shift() ?? '', 100);
    middle = clean(parts.shift() ?? '', 10).slice(0, 1);
  }
  if (!last || !first || last.toUpperCase() === 'LAST' || first.toUpperCase() === 'FIRST') return;
  return {last, first, ...(middle ? {middle} : {})};
}

function fieldKind(name: string): 'name' | 'organization' | 'email' | 'requestDate' | undefined {
  const normalized = normalizedName(name);
  if (normalized === '1 NAME LAST FIRST MIDDLE INITIAL' || normalized === '1 NAME' || normalized === 'NAME1')
    return 'name';
  if (normalized === '2 ORGANIZATION' || normalized === 'ORGANIZATION2') return 'organization';
  if (
    normalized === '4 OFFICIAL EMAIL ADDRESS' ||
    normalized === '5 OFFICIAL E MAIL ADDRESS' ||
    normalized === 'EMAIL ADDRESS5' ||
    /^(?:\d+ )?OFFICIAL(?: ORGANIZATION)? E ?MAIL(?: ADDRESS)?$/.test(normalized)
  )
    return 'email';
  if (
    // Any block number: revisions renumber the requester's block (12 on the current form).
    /^(?:\d{1,2}[A-Z]? )?(?:USER|REQUESTER)(?: SIGNATURE)? (?:SIGNED )?DATE$/.test(normalized) ||
    normalized === 'SIGNEDDATE12' ||
    normalized === 'TYPE REQUEST DATE'
  )
    return 'requestDate';
  return undefined;
}

function emailFieldPriority(name: string) {
  const normalized = normalizedName(name);
  if (/(?:^| )4 OFFICIAL ORGANIZATION E MAIL ADDRESS(?: |$)/.test(normalized)) return 0;
  if (/(?:^| )OFFICIAL ORGANIZATION E MAIL ADDRESS(?: |$)/.test(normalized)) return 1;
  if (
    /(?:^| )(?:4|5)? ?OFFICIAL E MAIL ADDRESS(?: |$)/.test(normalized) ||
    fieldKind(name) === 'email' ||
    /(?:^| )EMAIL ADDRESS5(?: |$)/.test(normalized)
  )
    return 2;
  return 3;
}

function signatureRequestDate(field: PDFSignature) {
  const name = normalizedName(field.getName());
  // Any block number and letter, as in "12 User Signature" or an older "User Signature".
  if (!/^(?:\d{1,2}[A-Z]? )?(?:USER|REQUESTER) SIGNATURE$/.test(name)) return;
  const value = field.acroField.V();
  if (!(value instanceof PDFDict)) return;
  const signed = value.lookup(PDFName.of('M'));
  return signed instanceof PDFString || signed instanceof PDFHexString
    ? parseSaarRequestDate(signed.decodeText())
    : undefined;
}

function signedSignature(field: PDFSignature) {
  const value = field.acroField.V();
  if (!(value instanceof PDFDict)) return;
  const byteRange = value.lookup(PDFName.of('ByteRange')),
    contents = value.lookup(PDFName.of('Contents'));
  if (!(byteRange instanceof PDFArray) || (contents instanceof PDFString || contents instanceof PDFHexString) === false)
    return;
  const ranges = byteRange.asArray().map(item => (item instanceof PDFNumber ? item.asNumber() : 0));
  if (ranges.length < 4 || ranges.slice(1).every(number => number <= 0)) return;
  const modified = value.lookup(PDFName.of('M')),
    date =
      modified instanceof PDFString || modified instanceof PDFHexString
        ? parseSaarRequestDate(modified.decodeText())
        : undefined;
  return {name: clean(field.getName(), 300), date};
}

export type SaarSignatureField = {
  name: string;
  page?: number | undefined;
  signed: boolean;
  /** The words printed just above the field, when they were read (see readSaarSignatureFields). */
  label?: string | undefined;
  /** The whole printed line(s) the label sits on, so a row such as "Account Modification" can rule the field out. */
  labelRow?: string | undefined;
};

type PlacedSignature = {field: PDFSignature; name: string; page?: number | undefined; rect?: WidgetRect | undefined};

/** Rows on a page closer than this are the same row, read left to right. */
const sameRow = 3;

/**
 * A widget's box with its corners in either order (some producers write Rect from top right to bottom left), or
 * undefined when it has no usable box: no /Rect, or one with no area.
 */
function widgetRect(widget: PDFWidgetAnnotation | undefined): WidgetRect | undefined {
  try {
    const box = widget?.getRectangle();
    if (!box || ![box.x, box.y, box.width, box.height].every(Number.isFinite)) return undefined;
    const rect = {
      x: Math.min(box.x, box.x + box.width),
      y: Math.min(box.y, box.y + box.height),
      width: Math.abs(box.width),
      height: Math.abs(box.height)
    };
    return rect.width > 0 && rect.height > 0 ? rect : undefined;
  } catch {
    return undefined;
  }
}

/** The page (1-based) of each annotation on the pages' /Annots lists, for widgets that leave out their optional /P. */
function annotationPages(pdf: PDFDocument): Map<PDFDict, number> {
  const pages = new Map<PDFDict, number>();
  for (const [index, page] of pdf.getPages().entries()) {
    const annotations = page.node.lookup(PDFName.of('Annots'));
    if (!(annotations instanceof PDFArray)) continue;
    for (let item = 0; item < annotations.size(); item++) {
      const annotation = annotations.lookup(item);
      if (annotation instanceof PDFDict && !pages.has(annotation)) pages.set(annotation, index + 1);
    }
  }
  return pages;
}

/**
 * Every signature field with the page (1-based) and box of its first widget. The page comes from the widget's /P or,
 * when it has none, from the page whose /Annots lists it. When every field has both, they come in layout order: page
 * by page, rows top to bottom, left to right on a row. Otherwise they keep the form's own order.
 */
function placedSignatures(pdf: PDFDocument): PlacedSignature[] {
  const pages = pdf.getPages().map(page => page.ref);
  let listed: Map<PDFDict, number> | undefined;
  const placed = pdf
    .getForm()
    .getFields()
    .filter((field): field is PDFSignature => field instanceof PDFSignature)
    .map((field): PlacedSignature => {
      const widget = field.acroField.getWidgets()[0],
        pageRef = widget?.P(),
        index = pageRef ? pages.findIndex(ref => ref === pageRef || ref.toString() === pageRef.toString()) : -1;
      let page = index >= 0 ? index + 1 : undefined;
      if (page === undefined && widget) page = (listed ??= annotationPages(pdf)).get(widget.dict);
      return {
        field,
        name: clean(field.getName(), 300),
        ...(page !== undefined ? {page} : {}),
        rect: widgetRect(widget)
      };
    });
  const located = placed.flatMap((item, order) =>
    item.page !== undefined && item.rect
      ? [{item, order, page: item.page, x: item.rect.x, top: item.rect.y + item.rect.height}]
      : []
  );
  if (located.length !== placed.length) return placed;
  // Rows first, so the order is the same however close the fields sit: each row starts at its highest field and takes
  // every field within `sameRow` below it.
  located.sort((left, right) => left.page - right.page || right.top - left.top || left.order - right.order);
  const rows: (typeof located)[] = [];
  for (const entry of located) {
    const row = rows.at(-1),
      [first] = row ?? [];
    if (row && first && first.page === entry.page && first.top - entry.top <= sameRow) row.push(entry);
    else rows.push([entry]);
  }
  return rows
    .flatMap(row => row.sort((left, right) => left.x - right.x || left.order - right.order))
    .map(({item}) => item);
}

/** The size of a page's content streams, so two forms with the same fields but different printed text differ. */
function pageContentSize(pdf: PDFDocument, page: number): number {
  try {
    const contents = pdf.getPage(page - 1).node.Contents(),
      streams = contents instanceof PDFArray ? contents.asArray().map(item => pdf.context.lookup(item)) : [contents];
    return streams.reduce((total, stream) => total + (stream instanceof PDFStream ? stream.getContentsSize() : 0), 0);
  } catch {
    return 0;
  }
}

/** Labels already read, by form layout, so every SAAR filled from the same blank reads its page text once. */
const labelCache = new Map<string, Promise<(SignatureFieldLabel | undefined)[]>>(),
  labelCacheLimit = 32;

/** A form layout: its page count, each signature field's name, page and rounded box, and its pages' content sizes. */
function layoutKey(pdf: PDFDocument, fields: readonly PlacedSignature[]): string {
  const pageNumbers = [
    ...new Set(fields.map(field => field.page).filter((page): page is number => page !== undefined))
  ];
  return JSON.stringify([
    pdf.getPageCount(),
    pageNumbers.map(page => [page, pageContentSize(pdf, page)]),
    fields.map(field => [
      field.name,
      field.page ?? 0,
      ...(field.rect ? [field.rect.x, field.rect.y, field.rect.width, field.rect.height].map(Math.round) : [])
    ])
  ]);
}

/**
 * The printed label above each field, read from the text of the pages those fields are on. A field with no page or
 * box, or a page whose text cannot be read, gets none; a PDF whose text cannot be read at all gets none for any field.
 * A layout read in full is remembered; one that could not be read in full is read again next time.
 */
function printedLabels(
  bytes: Uint8Array,
  pdf: PDFDocument,
  fields: readonly PlacedSignature[]
): Promise<(SignatureFieldLabel | undefined)[]> {
  const key = layoutKey(pdf, fields),
    cached = labelCache.get(key);
  if (cached) return cached;
  const pageNumbers = fields
      .filter(field => field.rect)
      .map(field => field.page)
      .filter((page): page is number => page !== undefined),
    read = (async () => {
      let text: Map<number, PositionedText[]>;
      try {
        text = await (await import('./pdf-positioned-text.ts')).readPositionedPdfText(bytes, pageNumbers);
      } catch {
        labelCache.delete(key);
        return fields.map(() => undefined);
      }
      if (!pageNumbers.every(page => text.has(page))) labelCache.delete(key);
      return fields.map(field => {
        const items = field.page === undefined ? undefined : text.get(field.page);
        if (!items || !field.rect) return undefined;
        const printed = signatureFieldLabel(items, field.rect);
        return printed ? {label: clean(printed.label, 300), row: clean(printed.row, 500)} : undefined;
      });
    })();
  const oldest = labelCache.keys().next();
  if (labelCache.size >= labelCacheLimit && !oldest.done) labelCache.delete(oldest.value);
  labelCache.set(key, read);
  return read;
}

/**
 * Every signature field in the form, with the page it is on (1-based) when the form records it and whether it holds a
 * completed signature, in layout order when every field's place is known (see placedSignatures). Setup uses it to map
 * stages; returned copies use it to see what is signed.
 */
export function saarSignatureFields(pdf: PDFDocument): SaarSignatureField[] {
  return placedSignatures(pdf).map(item => ({
    name: item.name,
    ...(item.page !== undefined ? {page: item.page} : {}),
    signed: !!signedSignature(item.field)
  }));
}

export type ReadSaarSignatureFieldsOptions = {
  /** Also read the label printed above each field from the page text (for setup; it costs a text read). */
  labels?: boolean | undefined;
};

/** Loads a PDF and lists its signature fields; an encrypted or broken PDF is refused with the reason. */
export async function readSaarSignatureFields(
  pdfBytes: Uint8Array,
  {labels = false}: ReadSaarSignatureFieldsOptions = {}
): Promise<SaarSignatureField[]> {
  let pdf: PDFDocument;
  try {
    pdf = await PDFDocument.load(pdfBytes, {updateMetadata: false});
  } catch (error) {
    throw new Error(`The PDF could not be opened as a form: ${error instanceof Error ? error.message : String(error)}`);
  }
  if (!labels) return saarSignatureFields(pdf);
  const placed = placedSignatures(pdf),
    printed = await printedLabels(pdfBytes, pdf, placed);
  return placed.map((item, index) => {
    const label = printed[index];
    return {
      name: item.name,
      ...(item.page !== undefined ? {page: item.page} : {}),
      signed: !!signedSignature(item.field),
      ...(label ? {label: label.label, labelRow: label.row} : {})
    };
  });
}

/** True when any signature field in the PDF holds a completed digital signature. */
export function pdfHasSignedSignatureField(pdf: PDFDocument): boolean {
  try {
    return pdf
      .getForm()
      .getFields()
      .some(field => field instanceof PDFSignature && !!signedSignature(field));
  } catch {
    return false;
  }
}

function latestDate(values: (string | undefined)[]) {
  return values
    .filter((value): value is string => !!value)
    .sort()
    .at(-1);
}

const createdByName = /\bCREATED\s+BY\b|\bPROCESSED\s+BY\b/i,
  disabledByName = /\bDISABLED\s+BY\b/i;

/**
 * True for a signed field whose name says nothing (for example "Signature4"), so only the label printed above it can
 * tell a Part IV Created By or Disabled By signature. Forms whose names say it never need their page text read.
 */
const signedGenericSignature = (item: PlacedSignature) =>
  !createdByName.test(item.name) &&
  !disabledByName.test(item.name) &&
  saarSignatureNameIsGeneric(item.name) &&
  !!signedSignature(item.field);

export type ReadSaarFormFieldsOptions = {
  /**
   * Read the printed Part IV column of signed fields whose names say nothing, for createdBySigned and disabledBySigned
   * (the default). Callers that need only the person and email pass false, so no page text is read.
   */
  partIvLabels?: boolean | undefined;
};

/**
 * Which signed fields count as Part IV Created By and Disabled By: by name, or, for a field whose name says nothing,
 * by the column its printed label names. Account-modification and revalidation rows count as neither.
 */
function signatureSummary(
  fields: PDFField[],
  labels: ReadonlyMap<string, SignatureFieldLabel> = new Map()
): PdfDigitalSignatureSummary {
  const signed = fields
      .filter((field): field is PDFSignature => field instanceof PDFSignature)
      .map(signedSignature)
      .filter((item): item is NonNullable<ReturnType<typeof signedSignature>> => !!item),
    column = (item: {name: string}) => partIvSignatureColumn(labels.get(item.name)),
    created = signed.filter(item => createdByName.test(item.name) || column(item) === 'created'),
    disabled = signed.filter(item => disabledByName.test(item.name) || column(item) === 'disabled');
  return {
    signedFieldNames: signed.map(item => item.name),
    createdBySigned: created.length > 0,
    disabledBySigned: disabled.length > 0,
    createdDate: latestDate(created.map(item => item.date)),
    disabledDate: latestDate(disabled.map(item => item.date))
  };
}

function decodeXml(value: string) {
  return value
    .replace(/<!\[CDATA\[([\s\S]*?)\]\]>/g, '$1')
    .replace(/&#x([0-9a-f]+);/gi, (_, hex) => String.fromCodePoint(Number.parseInt(hex, 16)))
    .replace(/&#(\d+);/g, (_, decimal) => String.fromCodePoint(Number.parseInt(decimal, 10)))
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&');
}

function xmlValue(xml: string, names: string[]) {
  for (const name of names) {
    const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'),
      pattern = new RegExp(
        `<(?:(?:[A-Za-z_][\\w.-]*):)?${escaped}\\b[^>]*>([\\s\\S]*?)<\\/(?:(?:[A-Za-z_][\\w.-]*):)?${escaped}\\s*>`,
        'gi'
      );
    for (const [, inner] of xml.matchAll(pattern)) {
      // The group always takes part in a match.
      if (inner === undefined) continue;
      const value = clean(decodeXml(inner), 500);
      if (value) return value;
    }
  }
  return undefined;
}
function designationFromValues(values: Partial<Record<SaarDesignation, boolean>>) {
  const selected = (['MIL', 'CIV', 'CTR'] as const).filter(value => values[value]);
  return selected.length === 1 ? selected[0] : undefined;
}
function xfaChecked(xml: string | undefined, names: string[]) {
  if (!xml) return false;
  const value = xmlValue(xml, names)?.trim().toUpperCase();
  return !!value && !['0', 'FALSE', 'OFF', 'NO', 'UNSELECTED'].includes(value);
}
function designationKind(name: string): SaarDesignation | undefined {
  const normalized = normalizedName(name);
  if (normalized === 'MILITARY' || normalized === 'MIL' || normalized === 'MIL9') return 'MIL';
  if (normalized === 'CIVILIAN' || normalized === 'CIV' || normalized === 'CIV9') return 'CIV';
  if (normalized === 'CONTRACTOR' || normalized === 'CTR' || normalized === 'CTR9') return 'CTR';
  return undefined;
}
/** DD2875 email fields that belong to the people who approve the request, not the requester, whatever packet holds them. */
const approverEmailFieldName = (name: string) => /^EMAIL(?:14|17|19)$/i.test(name);
/** The last part of a field name, without its index: form1[0].#subform[0].Email14[0] is Email14. */
const fieldLeafName = (name: string) => (name.split('.').pop() ?? '').replace(/\[\d+\]$/, '');
// An XFA SAAR also carries AcroForm widgets named after its XFA fields, so they skip the same approver fields. Any block
// number: revisions renumber these blocks (an older form has "20a SUPERVISORS EMAIL ADDRESS").
const nonUserEmailField = (name: string) =>
  /\b(?:SUPERVISORS?|SPONSORS?|SECURITY\s+MANAGERS?|APPROV[A-Z]*|SIGNERS?)\b/i.test(normalizedName(name)) ||
  approverEmailFieldName(fieldLeafName(name));

function inheritedWidgetText(widget: PDFDict, key: string) {
  let current: PDFDict | undefined = widget;
  for (let depth = 0; current && depth < 8; depth++) {
    const value = current.lookup(PDFName.of(key));
    if (value instanceof PDFString || value instanceof PDFHexString) return clean(value.decodeText(), 500);
    if (value instanceof PDFName) return clean(value.decodeText(), 500);
    const parent: unknown = current.lookup(PDFName.of('Parent'));
    current = parent instanceof PDFDict ? parent : undefined;
  }
  return '';
}

function streamText(value: unknown) {
  if (!(value instanceof PDFRawStream)) return '';
  try {
    const source = new TextDecoder('latin1').decode(decodePDFRawStream(value).decode()),
      values = [source];
    for (const [, hexText] of source.matchAll(/<([0-9a-f\s]{4,})>/gi)) {
      // The group always takes part in a match.
      if (hexText === undefined) continue;
      const hex = hexText.replace(/\s+/g, '');
      if (hex.length % 2) continue;
      const bytes = new Uint8Array(hex.length / 2);
      for (let index = 0; index < bytes.length; index++)
        bytes[index] = Number.parseInt(hex.slice(index * 2, index * 2 + 2), 16);
      values.push(new TextDecoder('latin1').decode(bytes));
    }
    for (const [, literal] of source.matchAll(/\(((?:\\.|[^\\)])*)\)/g))
      // The group always takes part in a match, if only as an empty string.
      if (literal !== undefined)
        values.push(
          literal
            .replace(/\\([()\\])/g, '$1')
            .replace(/\\([0-7]{1,3})/g, (_, octal) => String.fromCharCode(Number.parseInt(octal, 8)))
        );
    return values.join(' ');
  } catch {
    return '';
  }
}

function appearanceText(widget: PDFDict) {
  const appearance = widget.lookup(PDFName.of('AP'));
  if (!(appearance instanceof PDFDict)) return '';
  const normal = appearance.lookup(PDFName.of('N'));
  if (normal instanceof PDFRawStream) return streamText(normal);
  if (!(normal instanceof PDFDict)) return '';
  const values: string[] = [];
  for (const [, value] of normal.entries()) values.push(streamText(value));
  return values.join(' ');
}

function widgetValues(widget: PDFDict) {
  return ['V', 'DV', 'RV']
    .map(key => inheritedWidgetText(widget, key))
    .concat(appearanceText(widget))
    .filter(Boolean);
}

function widgetTop(widget: PDFDict) {
  const rect = widget.lookup(PDFName.of('Rect'));
  if (!(rect instanceof PDFArray) || rect.size() < 4) return -Infinity;
  const first = rect.lookup(1),
    second = rect.lookup(3);
  return Math.max(
    first instanceof PDFNumber ? first.asNumber() : -Infinity,
    second instanceof PDFNumber ? second.asNumber() : -Infinity
  );
}

function widgetEmailCandidates(pdf: PDFDocument) {
  const candidates: {priority: number; page: number; top: number; order: number; value: string}[] = [];
  let order = 0;
  for (const [pageIndex, page] of pdf.getPages().entries()) {
    const annotations = page.node.lookup(PDFName.of('Annots'));
    if (!(annotations instanceof PDFArray)) continue;
    for (let index = 0; index < annotations.size(); index++) {
      const annotation = annotations.lookup(index);
      if (!(annotation instanceof PDFDict)) continue;
      const name = inheritedWidgetText(annotation, 'T');
      if (nonUserEmailField(name)) continue;
      for (const value of widgetValues(annotation))
        for (const email of emailsIn(value))
          candidates.push({
            priority: emailFieldPriority(name),
            page: pageIndex,
            top: widgetTop(annotation),
            order: order++,
            value: email
          });
    }
  }
  return candidates;
}

/** A copy with the bytes of each pair swapped. An odd last byte has no partner and is left 0. */
function swapBytePairs(bytes: Uint8Array) {
  const swapped = new Uint8Array(bytes.length);
  for (const [index, value] of bytes.entries()) {
    const target = index % 2 ? index - 1 : index + 1;
    if (target < bytes.length) swapped[target] = value;
  }
  return swapped;
}

function decodeXfaBytes(bytes: Uint8Array) {
  if (bytes.length >= 2 && bytes[0] === 0xff && bytes[1] === 0xfe)
    return new TextDecoder('utf-16le', {fatal: true}).decode(bytes);
  if (bytes.length >= 2 && bytes[0] === 0xfe && bytes[1] === 0xff)
    return new TextDecoder('utf-16le', {fatal: true}).decode(swapBytePairs(bytes.subarray(2)));
  const sample = bytes.subarray(0, Math.min(bytes.length, 200)),
    evenZeros = sample.filter((value, index) => index % 2 === 0 && value === 0).length,
    oddZeros = sample.filter((value, index) => index % 2 === 1 && value === 0).length;
  if (oddZeros > sample.length / 8 && oddZeros > evenZeros * 2)
    return new TextDecoder('utf-16le', {fatal: true}).decode(bytes);
  if (evenZeros > sample.length / 8 && evenZeros > oddZeros * 2)
    return new TextDecoder('utf-16le', {fatal: true}).decode(swapBytePairs(bytes));
  return new TextDecoder('utf-8', {fatal: true}).decode(bytes);
}

function xfaEmailFallback(xml: string) {
  for (const match of emailOccurrences(xml)) {
    const prefix = xml.slice(Math.max(0, match.index - 300), match.index),
      tagMatch = prefix.match(/<([A-Za-z_][\w.:-]*)\b[^>]*>\s*[^<>]*$/),
      tag = (tagMatch?.[1] ?? '').split(':').pop() ?? '';
    if (/SUPERVISOR|SPONSOR|SECURITY|MANAGER|APPROV|SIGNER/i.test(tag) || approverEmailFieldName(tag)) continue;
    return match.value;
  }
  return undefined;
}

function xfaDatasets(pdf: PDFDocument) {
  const acro = pdf.catalog.lookup(PDFName.of('AcroForm')),
    xfa = acro instanceof PDFDict ? acro.lookup(PDFName.of('XFA')) : undefined;
  if (!(xfa instanceof PDFArray) && !(xfa instanceof PDFRawStream)) return {present: false as const};
  try {
    if (xfa instanceof PDFArray) {
      const packets: string[] = [];
      let totalBytes = 0;
      for (let index = 0; index + 1 < xfa.size(); index += 2) {
        const label = xfa.lookup(index),
          stream = xfa.lookup(index + 1);
        if (
          !(
            (label instanceof PDFString || label instanceof PDFHexString) &&
            ['datasets', 'form'].includes(label.decodeText().toLowerCase())
          ) ||
          !(stream instanceof PDFRawStream)
        )
          continue;
        const bytes = decodePDFRawStream(stream).decode();
        totalBytes += bytes.length;
        if (bytes.length > 5 * 1024 * 1024 || totalBytes > 8 * 1024 * 1024)
          throw new Error('The XFA data packets exceed the safety limit.');
        packets.push(decodeXfaBytes(bytes));
      }
      return {present: true as const, xml: packets.join('\n') || undefined};
    } else if (xfa instanceof PDFRawStream) {
      const bytes = decodePDFRawStream(xfa).decode();
      if (bytes.length > 5 * 1024 * 1024) throw new Error('The XFA packet exceeds the safety limit.');
      return {present: true as const, xml: decodeXfaBytes(bytes)};
    }
  } catch {
    return {present: true as const};
  }
  return {present: true as const};
}

export async function readSaarFormFields(
  pdfBytes: Uint8Array,
  {partIvLabels = true}: ReadSaarFormFieldsOptions = {}
): Promise<SaarFormFields> {
  const pdf = await PDFDocument.load(pdfBytes, {ignoreEncryption: false, updateMetadata: false});
  const xfa = xfaDatasets(pdf),
    xfaName = xfa.xml ? xmlValue(xfa.xml, ['name1']) : undefined,
    xfaOrganization = xfa.xml ? xmlValue(xfa.xml, ['Organization2']) : undefined,
    xfaEmailRaw = xfa.xml
      ? (xmlValue(xfa.xml, [
          'Email_Address4',
          'Official_Organization_Email_Address',
          'OfficialOrganizationEmailAddress',
          'Email_Address5',
          'Official_Email',
          'OfficialEmail',
          'Official_Email_Address',
          'OfficialEmailAddress'
        ]) ?? xfaEmailFallback(xfa.xml))
      : undefined,
    xfaEmail = xfaEmailRaw ? emailsIn(xfaEmailRaw)[0] : undefined,
    xfaDesignation = designationFromValues({
      MIL: xfaChecked(xfa.xml, ['mil9', 'Military', 'MIL']),
      CIV: xfaChecked(xfa.xml, ['civ9', 'Civilian', 'CIV']),
      CTR: xfaChecked(xfa.xml, ['ctr9', 'Contractor', 'CTR'])
    }),
    xfaRequestDate = xfa.xml
      ? parseSaarRequestDate(xmlValue(xfa.xml, ['signedDate12', 'SignedDate12', 'typeReqDate']))
      : undefined,
    processedBy = xfa.xml ? xmlValue(xfa.xml, ['NameProcessed', 'ProcessedByName', 'CreatedBy']) : undefined,
    xfaCreatedDate = xfa.xml
      ? parseSaarRequestDate(xmlValue(xfa.xml, ['ProcessedsignedDate', 'ProcessedSignedDate', 'CreatedBySignedDate']))
      : undefined,
    disabledBy = xfa.xml ? xmlValue(xfa.xml, ['NameDisabled', 'DisabledByName', 'DisabledBy']) : undefined,
    xfaDisabledDate = xfa.xml
      ? parseSaarRequestDate(xmlValue(xfa.xml, ['DisabledsignedDate', 'DisabledSignedDate', 'DisabledBySignedDate']))
      : undefined;
  const values: Partial<Record<'name' | 'organization' | 'email' | 'requestDate', string | undefined>> = {},
    emailCandidates: {priority: number; page: number; top: number; order: number; value: string}[] =
      widgetEmailCandidates(pdf);
  let signedRequestDate: string | undefined;
  if (xfaEmail) emailCandidates.push({priority: -1, page: 0, top: Infinity, order: -1, value: xfaEmail});
  try {
    const fields = pdf.getForm().getFields(),
      placed = partIvLabels ? placedSignatures(pdf) : [],
      printed = placed.some(signedGenericSignature) ? await printedLabels(pdfBytes, pdf, placed) : [],
      labels = new Map<string, SignatureFieldLabel>(),
      acroDesignationValues: Partial<Record<SaarDesignation, boolean>> = {};
    for (const [index, item] of placed.entries()) {
      const label = printed[index];
      if (label && signedGenericSignature(item)) labels.set(item.name, label);
    }
    const signatures = signatureSummary(fields, labels);
    for (const [order, field] of fields.entries()) {
      if (field instanceof PDFSignature) {
        signedRequestDate = signedRequestDate ?? signatureRequestDate(field);
        continue;
      }
      if (field instanceof PDFCheckBox) {
        const kind = designationKind(field.getName());
        if (kind && field.isChecked()) acroDesignationValues[kind] = true;
        continue;
      }
      if (!(field instanceof PDFTextField)) continue;
      const value = clean(field.getText() ?? '', 500);
      if (!nonUserEmailField(field.getName()))
        for (const email of emailsIn(value))
          emailCandidates.push({
            priority: emailFieldPriority(field.getName()),
            page: Number.MAX_SAFE_INTEGER,
            top: -Infinity,
            order,
            value: email
          });
      const kind = fieldKind(field.getName());
      if (!kind || kind === 'email' || values[kind]) continue;
      if (value) values[kind] = value;
    }
    values.email = emailCandidates.sort(
      (left, right) =>
        left.priority - right.priority || left.page - right.page || right.top - left.top || left.order - right.order
    )[0]?.value;
    const requestDate = xfaRequestDate ?? parseSaarRequestDate(values.requestDate) ?? signedRequestDate,
      identity = xfaName ? parseSaarName(xfaName) : values.name ? parseSaarName(values.name) : undefined,
      organization = xfaOrganization
        ? clean(xfaOrganization, 200)
        : values.organization
          ? clean(values.organization, 200)
          : undefined,
      email = values.email ? clean(values.email, 254) : undefined,
      designation = xfaDesignation ?? designationFromValues(acroDesignationValues),
      createdDate = xfaCreatedDate ?? signatures.createdDate,
      disabledDate = xfaDisabledDate ?? signatures.disabledDate,
      createdBySigned = (!!processedBy && !!xfaCreatedDate) || signatures.createdBySigned,
      disabledBySigned = (!!disabledBy && !!xfaDisabledDate) || signatures.disabledBySigned;
    if (xfa.present || fields.length > 0)
      return {
        fillable: true,
        format: xfa.present ? 'XFA' : 'AcroForm',
        identity,
        organization,
        email,
        ...(designation ? {designation} : {}),
        ...(requestDate ? {requestDate} : {}),
        ...(createdDate ? {createdDate} : {}),
        ...(disabledDate ? {disabledDate} : {}),
        createdBySigned,
        disabledBySigned,
        signedFieldNames: signatures.signedFieldNames
      };
  } catch {}
  return xfa.present
    ? {
        fillable: !!xfa.xml,
        format: xfa.xml ? 'XFA' : undefined,
        identity: xfaName ? parseSaarName(xfaName) : undefined,
        organization: xfaOrganization ? clean(xfaOrganization, 200) : undefined,
        email: xfaEmail ? clean(xfaEmail, 254) : undefined,
        ...(xfaDesignation ? {designation: xfaDesignation} : {}),
        ...(xfaRequestDate ? {requestDate: xfaRequestDate} : {}),
        ...(xfaCreatedDate ? {createdDate: xfaCreatedDate} : {}),
        ...(xfaDisabledDate ? {disabledDate: xfaDisabledDate} : {}),
        createdBySigned: !!processedBy && !!xfaCreatedDate,
        disabledBySigned: !!disabledBy && !!xfaDisabledDate,
        signedFieldNames: []
      }
    : {fillable: false};
}
