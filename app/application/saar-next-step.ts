import {firstSaarDraftForStage, saarFollowUpDue, type SaarRequest} from '../domain/saar-requests.ts';
import type {SaarStageKey} from '../domain/saar-stages.ts';
import type {AccountCreationBatch} from './saar-batch-send.ts';

/**
 * The one main action a request's panel offers next. Account creation goes through the batch that holds the request,
 * so no request is emailed by two routes; a request in no batch (it has no stored copy yet) is drafted on its own.
 */
export type SaarNextStep =
  | {kind: 'ended'}
  | {kind: 'closeOut'}
  | {kind: 'file'; userRecord: boolean}
  | {kind: 'noCompletedCopy'}
  | {kind: 'accountCreationBatch'; batch: AccountCreationBatch; followUp: boolean}
  | {kind: 'draft'; stage: SaarStageKey; followUp: boolean}
  /** Waiting on a reply: adding the signed copy is next. followUpStage offers an early follow-up beside it. */
  | {kind: 'addCopy'; followUpStage?: SaarStageKey};

export type SaarNextStepContext = {
  /** The completed SAAR is filed on the person's user record (saarCloseOutEvidence). */
  filed: boolean;
  /** A stored copy carries the Part IV "Created By" signature (completedSaarCopy). */
  completedCopy: boolean;
  /** The person has a user record to file it on (saarRequestUser). */
  userRecord: boolean;
  /** Ready for Account Creation and Account Creation Follow-ups, as the overview lists them. */
  batches: readonly AccountCreationBatch[];
  followUps: readonly AccountCreationBatch[];
  now: Date;
};

const holding = (batches: readonly AccountCreationBatch[], request: SaarRequest) =>
  batches.find(batch => batch.requests.some(item => item.id === request.id));

export function saarNextStep(request: SaarRequest, context: SaarNextStepContext): SaarNextStep {
  if (request.status !== 'open') return {kind: 'ended'};
  if (request.stage === 'complete') {
    if (context.filed) return {kind: 'closeOut'};
    if (context.completedCopy) return {kind: 'file', userRecord: context.userRecord};
    return {kind: 'noCompletedCopy'};
  }
  const stage = request.stage,
    emailed = !!firstSaarDraftForStage(request, stage),
    // A follow-up is due only once an email has gone out; a request nobody has emailed needs its first email.
    due = emailed && saarFollowUpDue(request, context.now);
  if (stage === 'accountCreated') {
    if (!emailed) {
      const batch = holding(context.batches, request);
      return batch ? {kind: 'accountCreationBatch', batch, followUp: false} : {kind: 'draft', stage, followUp: false};
    }
    if (due) {
      const batch = holding(context.followUps, request);
      return batch ? {kind: 'accountCreationBatch', batch, followUp: true} : {kind: 'draft', stage, followUp: true};
    }
    return {kind: 'addCopy'};
  }
  if (!emailed) return {kind: 'draft', stage, followUp: false};
  if (due) return {kind: 'draft', stage, followUp: true};
  return {kind: 'addCopy', followUpStage: stage};
}
