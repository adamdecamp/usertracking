import type {PDFWorker} from 'pdfjs-dist/legacy/build/pdf.mjs';
import type {PositionedText} from './domain/saar-signature-labels.ts';
import {destroyPdfResources} from './pdf-worker-utils.ts';

/** A form's labels are on its first pages; no more than this many pages are read. */
const pageLimit = 12;

/**
 * The text runs on the given pages (1-based) with their positions. It is used only for the few pages of a DD 2875 that
 * hold signature fields. In a browser it parses on a worker from the shared pdf.js pool (pdf-text.ts), so the release
 * ships one pdf.js worker script; where there is no Worker (Node), pdf.js parses in this thread. Pages that cannot be
 * read are left out; the whole read stops at `timeoutMs`.
 */
export async function readPositionedPdfText(
  bytes: Uint8Array,
  pageNumbers: readonly number[],
  timeoutMs = 10000
): Promise<Map<number, PositionedText[]>> {
  const result = new Map<number, PositionedText[]>(),
    wanted = [...new Set(pageNumbers)].filter(page => Number.isInteger(page) && page >= 1).slice(0, pageLimit);
  if (!wanted.length) return result;
  if (typeof Worker === 'undefined') return readPages(bytes, wanted, timeoutMs, result);
  const {withPooledPdfWorker} = await import('./pdf-text.ts');
  return withPooledPdfWorker(worker => readPages(bytes, wanted, timeoutMs, result, worker));
}

async function readPages(
  bytes: Uint8Array,
  wanted: readonly number[],
  timeoutMs: number,
  result: Map<number, PositionedText[]>,
  worker?: PDFWorker
) {
  const {getDocument} = await import('pdfjs-dist/legacy/build/pdf.mjs'),
    task = getDocument(worker ? {data: bytes.slice(), verbosity: 0, worker} : {data: bytes.slice(), verbosity: 0}),
    deadline = Date.now() + Math.max(1000, Math.min(timeoutMs, 60000));
  const bounded = <T>(operation: Promise<T>) =>
    new Promise<T>((resolve, reject) => {
      const timer = globalThis.setTimeout(
        () => reject(new Error('Reading the form labels took too long.')),
        Math.max(1, deadline - Date.now())
      );
      operation.then(
        value => {
          globalThis.clearTimeout(timer);
          resolve(value);
        },
        error => {
          globalThis.clearTimeout(timer);
          reject(error);
        }
      );
    });
  try {
    const document = await bounded(task.promise);
    for (const pageNumber of wanted) {
      if (pageNumber > document.numPages) continue;
      try {
        const page = await bounded(document.getPage(pageNumber)),
          content = await bounded(page.getTextContent()),
          items: PositionedText[] = [];
        for (const item of content.items) {
          if (!('str' in item) || !item.str.trim()) continue;
          const [, , , , x, y] = item.transform;
          if (typeof x === 'number' && typeof y === 'number')
            items.push({text: item.str, x, y, width: typeof item.width === 'number' ? item.width : 0});
        }
        result.set(pageNumber, items);
      } catch (error) {
        if (Date.now() >= deadline) throw error;
      }
    }
  } finally {
    await destroyPdfResources(task);
  }
  return result;
}
