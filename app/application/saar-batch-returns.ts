import {sha256Bytes} from '../backup-utils.ts';
import {mapWithConcurrency} from '../concurrency-utils.ts';
import {openSaarRequestFor, saarRequestLabel, type SaarRequest} from '../domain/saar-requests.ts';
import {saarStageLabels} from '../domain/saar-stages.ts';
import type {SaarTemplateSet} from '../domain/saar-templates.ts';
import {withSaarAuditBatch, type SaarBatchSaves} from './saar-batch-audit.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';
import {
  assertNotOlderCopy,
  readSaarCopyForm,
  saarTemplateAudit,
  type ReturnedSaarCopy,
  saarTemplateMessage,
  storeSaarCopy,
  withReturnedSaarCopy
} from './saar-routing.ts';

export type ReturnedSaarFile = {name: string; bytes: Uint8Array};
export type ReturnedSaarOutcome = {file: string; added: boolean; message: string};

/** Most files a batch takes at once; they are read in the background, then checked and stored one after another. */
export const maxReturnedSaarBatch = 50;
/** Files read at the same time; the PDF reader runs up to three background workers. */
const returnedSaarReads = 3;
type ReturnedSaarRead = {copy: ReturnedSaarCopy} | {error: unknown};
const notAdded = (caught: unknown) =>
  `could not be added: ${caught instanceof Error ? caught.message : 'it could not be read.'}`;

/**
 * Adds a batch of returned SAARs: each file is matched by the official email on the form to that person's open
 * request, stored with the request's copies, and moves it on. A file with no email, no open request, another
 * form that is none of the system's DD 2875 templates, or a copy already added is reported and skipped; the rest still go through. Each added copy is
 * saved locally before the next file is stored, so a later failure never loses an earlier copy; the audit lines of the
 * batch are written in chunks of ten and when the run ends (see saar-batch-audit.ts).
 */
export async function addReturnedSaars(
  send: SaarFormRequest,
  files: readonly ReturnedSaarFile[],
  requests: readonly SaarRequest[],
  templates: SaarTemplateSet,
  context: {now: () => string; actor: string; saves: SaarBatchSaves}
): Promise<{requests: SaarRequest[]; outcomes: ReturnedSaarOutcome[]}> {
  if (files.length > maxReturnedSaarBatch) throw new Error(`Choose up to ${maxReturnedSaarBatch} SAARs at a time.`);
  // Reading a PDF does not depend on the rows before it, so the files are read in parallel off the page thread.
  const reads = await mapWithConcurrency(files, returnedSaarReads, (file): Promise<ReturnedSaarRead> =>
    readSaarCopyForm(file.bytes, templates).then(
      read => ({copy: read.copy}),
      (error: unknown) => ({error})
    )
  );
  return withSaarAuditBatch(context.saves, apply => applyReturnedSaars(send, files, reads, requests, context, apply));
}

async function applyReturnedSaars(
  send: SaarFormRequest,
  files: readonly ReturnedSaarFile[],
  reads: readonly ReturnedSaarRead[],
  requests: readonly SaarRequest[],
  context: {now: () => string; actor: string},
  apply: (requests: SaarRequest[], audit: string) => Promise<void>
): Promise<{requests: SaarRequest[]; outcomes: ReturnedSaarOutcome[]}> {
  let current = [...requests];
  const outcomes: ReturnedSaarOutcome[] = [];
  for (const [index, file] of files.entries()) {
    const name = file.name.slice(0, 120),
      read = reads[index];
    if (!read || 'error' in read) {
      outcomes.push({file: name, added: false, message: notAdded(read?.error)});
      continue;
    }
    try {
      const {copy} = read;
      if (!copy.email) {
        outcomes.push({
          file: name,
          added: false,
          message:
            'has no official email on the form, so it cannot be matched. Add it from the request with Add Signed Copy.'
        });
        continue;
      }
      const request = openSaarRequestFor(current, copy.email);
      if (!request) {
        outcomes.push({
          file: name,
          added: false,
          message: `is for ${copy.email}, who has no open SAAR request. Use Start from Signed SAARs for it.`
        });
        continue;
      }
      const sha256 = await sha256Bytes(file.bytes);
      if (request.copies.some(item => item.sha256 === sha256)) {
        outcomes.push({
          file: name,
          added: false,
          message: `is already a copy on the request for ${saarRequestLabel(request)}.`
        });
        continue;
      }
      assertNotOlderCopy(request, copy);
      const stored = await storeSaarCopy(send, request, copy.bytes),
        next = withReturnedSaarCopy(request, stored, copy, context.now(), context.actor);
      const signed =
          next.copies
            .at(-1)!
            .signedStages.map(item => saarStageLabels[item])
            .join(', ') || 'no mapped signature',
        waiting = next.stage === 'complete' ? 'ready to close out' : `waiting on ${saarStageLabels[next.stage]}`;
      const updated = current.map(item => (item.id === next.id ? next : item));
      await apply(
        updated,
        `SAAR COPY ADDED: ${saarRequestLabel(next)}; ${name} stored as ${stored.filename}; SHA-256 ${stored.sha256}; signed: ${signed}; now ${waiting}; added in a batch of ${files.length}${saarTemplateAudit(copy)}`
      );
      current = updated;
      outcomes.push({
        file: name,
        added: true,
        message: `added to ${saarRequestLabel(next)}: ${waiting}.${saarTemplateMessage(copy)}`
      });
    } catch (caught) {
      outcomes.push({file: name, added: false, message: notAdded(caught)});
    }
  }
  return {requests: current, outcomes};
}
