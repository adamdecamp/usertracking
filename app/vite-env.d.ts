/// <reference types="vite/client" />

/** The pdf.js worker module, loaded for its side effect: it registers its message handler so pdf.js can parse in-thread. */
declare module 'pdfjs-dist/legacy/build/pdf.worker.min.mjs' {
  export const WorkerMessageHandler: unknown;
}
