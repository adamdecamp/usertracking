import type {RecognitionAlias, UserRecord} from '../domain/tracker-models.ts';
import {oneLineText} from '../error-utils.ts';

export function approveRecognitionAlias(aliases: RecognitionAlias[], alias: RecognitionAlias) {
  return [
    ...aliases.filter(
      item =>
        item.id !== alias.id &&
        !(
          item.systemId === alias.systemId &&
          item.normalizedPattern === alias.normalizedPattern &&
          item.organization.toUpperCase() === alias.organization.toUpperCase() &&
          !item.revokedAtUtc
        )
    ),
    alias
  ];
}

export type ReviewedAliasItem = {
  decisionSource?: 'automatic' | 'alias' | 'review' | undefined;
  normalizedPattern?: string | undefined;
  candidates?: Array<{userId: string; last: string; first: string; organization: string}> | undefined;
  last: string;
  first: string;
  organization: string;
  kind: string;
  filename: string;
  targetFilename?: string | undefined;
};
type AliasUser = {id: string; systemId: string; last: string; first: string; organization: string};
const sameText = (left: string, right: string) => left.localeCompare(right, undefined, {sensitivity: 'accent'}) === 0;

/**
 * The user an approved correction names: the one user in the system with exactly that name and organization, or else the
 * matching candidate. Undefined when no one matches or two users share the name, because an alias's user renames every
 * later file with its pattern, so it must never be a user the operator did not choose.
 */
export function approvedAliasUserId(
  item: Pick<ReviewedAliasItem, 'last' | 'first' | 'organization' | 'candidates'>,
  systemId: string,
  users: readonly AliasUser[] = []
) {
  const named = (value: {last: string; first: string; organization: string}) =>
    sameText(value.last, item.last) &&
    sameText(value.first, item.first) &&
    sameText(value.organization, item.organization);
  const inSystem = users.filter(user => user.systemId === systemId && named(user));
  if (inSystem.length) return inSystem.length === 1 ? inSystem[0]?.id : undefined;
  return item.candidates?.find(named)?.userId;
}

export function aliasesFromReviewedItems(
  aliases: RecognitionAlias[],
  items: ReviewedAliasItem[],
  context: {systemId: string; operator: string; atUtc: string; id: () => string; users?: readonly AliasUser[]}
) {
  let next = aliases,
    approved = 0;
  for (const item of items) {
    if (item.decisionSource === 'automatic' || item.decisionSource === 'alias' || !item.normalizedPattern) continue;
    next = approveRecognitionAlias(next, {
      id: context.id(),
      systemId: context.systemId,
      normalizedPattern: item.normalizedPattern,
      organization: item.organization,
      userId: approvedAliasUserId(item, context.systemId, context.users),
      artifactKind: item.kind,
      operator: context.operator,
      createdAtUtc: context.atUtc,
      originalFilename: item.filename,
      affectedFilenames: item.targetFilename ? [item.targetFilename] : []
    });
    approved++;
  }
  return {aliases: next, approved};
}

/**
 * The organization to save when an alias's Organization box is left, or undefined when nothing should be
 * saved: a blank entry, or one that matches the saved organization. Kept to one line and 200 characters.
 */
export function aliasOrganizationEdit(current: string, typed: string): string | undefined {
  const value = oneLineText(typed).slice(0, 200).trim();
  return value && value !== current ? value : undefined;
}

export function editRecognitionAlias(
  aliases: RecognitionAlias[],
  id: string,
  change: Pick<RecognitionAlias, 'organization' | 'artifactKind' | 'userId'>
) {
  return aliases.map(alias => (alias.id === id && !alias.revokedAtUtc ? {...alias, ...change} : alias));
}

export function revokeRecognitionAlias(
  aliases: RecognitionAlias[],
  users: UserRecord[],
  id: string,
  operator: string,
  atUtc: string
) {
  const alias = aliases.find(item => item.id === id);
  if (!alias || alias.revokedAtUtc) return {aliases, users, affected: 0};
  let affected = 0;
  return {
    aliases: aliases.map(item => (item.id === id ? {...item, revokedAtUtc: atUtc, revokedBy: operator} : item)),
    users: users.map(user => ({
      ...user,
      artifacts: user.artifacts.map(artifact => {
        if (
          artifact.recognitionAliasId !== id &&
          !alias.affectedFilenames.some(
            filename => filename.localeCompare(artifact.filename, undefined, {sensitivity: 'accent'}) === 0
          )
        )
          return artifact;
        affected++;
        return {...artifact, recognitionReviewRequired: true};
      })
    })),
    affected
  };
}
