import {
  newSaarRequestProblems,
  openSaarRequestFor,
  saarRequestLabel,
  type NewSaarRequest,
  type SaarRequest
} from '../domain/saar-requests.ts';
import type {SaarTemplateSet} from '../domain/saar-templates.ts';
import type {UserRecord} from '../domain/tracker-models.ts';
import {withSaarAuditBatch, type SaarBatchSaves} from './saar-batch-audit.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';
import {readReceivedSaar, startFromReceivedSaar, type ReceivedSaar} from './saar-received.ts';

/** Most received SAARs one pick takes. */
export const maxReceivedSaarBatch = 50;

/** One received SAAR in a batch: what RAPTOR read, the request the operator is building from it, or why it cannot start. */
export type ReceivedSaarRow = {
  file: string;
  received?: ReceivedSaar;
  input?: NewSaarRequest;
  include: boolean;
  problem?: string;
};

export const receivedSaarJustification = 'As stated in Block 13 of the received SAAR.';

/**
 * Reads a batch of received SAARs for review. Each row holds what the form says and a request ready to edit. A file
 * RAPTOR cannot read, one for someone who already has an open request, or a second file for the same email is shown
 * with the reason and left out.
 */
export async function readReceivedSaarBatch(
  files: readonly {name: string; bytes: Uint8Array}[],
  templates: SaarTemplateSet,
  context: {
    users: readonly UserRecord[];
    systemId: string;
    organizations: readonly string[];
    requests: readonly SaarRequest[];
  }
): Promise<ReceivedSaarRow[]> {
  if (files.length > maxReceivedSaarBatch) throw new Error(`Choose up to ${maxReceivedSaarBatch} SAARs at a time.`);
  const rows: ReceivedSaarRow[] = [],
    seen = new Map<string, string>();
  for (const file of files) {
    const name = file.name.slice(0, 200);
    try {
      const received = await readReceivedSaar(file.bytes, templates, context),
        email = received.copy.email!,
        open = openSaarRequestFor(context.requests, email),
        earlier = seen.get(email);
      if (open) {
        rows.push({
          file: name,
          received,
          include: false,
          problem: `${saarRequestLabel(open)} already has an open SAAR request. Use Add Returned SAARs for this file.`
        });
        continue;
      }
      if (earlier) {
        rows.push({file: name, received, include: false, problem: `${earlier} in this batch is already for ${email}.`});
        continue;
      }
      seen.set(email, name);
      rows.push({
        file: name,
        received,
        include: true,
        input: {
          ...(received.userId ? {userId: received.userId} : {}),
          person: received.person,
          accountType: 'General',
          privilegedTypes: [],
          justification: receivedSaarJustification
        }
      });
    } catch (caught) {
      rows.push({
        file: name,
        include: false,
        problem: caught instanceof Error ? caught.message : 'It could not be read.'
      });
    }
  }
  return rows;
}

export type ReceivedSaarOutcome = {file: string; started: boolean; message: string};

/**
 * Starts a request for each included row, one after another. Each start stores the PDF as the request's first copy and
 * is saved locally before the next, so a later failure never loses an earlier request. The audit lines of the batch are
 * written in chunks of ten and when the run finishes or stops on an error (see saar-batch-audit.ts).
 */
export async function startReceivedSaarBatch(
  send: SaarFormRequest,
  rows: readonly ReceivedSaarRow[],
  requests: readonly SaarRequest[],
  context: {
    newId: () => string;
    now: () => string;
    actor: string;
    saves: SaarBatchSaves;
  }
): Promise<{requests: SaarRequest[]; outcomes: ReceivedSaarOutcome[]}> {
  return withSaarAuditBatch(context.saves, apply => startRows(send, rows, requests, context, apply));
}

async function startRows(
  send: SaarFormRequest,
  rows: readonly ReceivedSaarRow[],
  requests: readonly SaarRequest[],
  context: {newId: () => string; now: () => string; actor: string},
  apply: (requests: SaarRequest[], audit: string) => Promise<void>
): Promise<{requests: SaarRequest[]; outcomes: ReceivedSaarOutcome[]}> {
  const chosen = rows.filter(row => row.include && row.received && row.input);
  let current = [...requests];
  const outcomes: ReceivedSaarOutcome[] = [];
  for (const row of chosen) {
    const problems = newSaarRequestProblems(row.input!);
    if (problems.length) {
      outcomes.push({file: row.file, started: false, message: problems.join(' ')});
      continue;
    }
    try {
      const result = await startFromReceivedSaar(send, row.input!, row.received!, current, {
          id: context.newId(),
          now: context.now(),
          actor: context.actor,
          filename: row.file
        }),
        updated = [...current, result.request];
      await apply(updated, `${result.audit}; started in a batch of ${chosen.length}`);
      current = updated;
      outcomes.push({file: row.file, started: true, message: result.message});
    } catch (caught) {
      outcomes.push({
        file: row.file,
        started: false,
        message: `could not be started: ${caught instanceof Error ? caught.message : 'it could not be saved.'}`
      });
    }
  }
  return {requests: current, outcomes};
}
