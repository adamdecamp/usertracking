import type {UserRecord} from '../domain/tracker-models.ts';

/**
 * `record` with the access fields (roles, Privileged User Types, privileged usernames and their provenance) of
 * `access`. The User Record window keeps a privilege change pending until Submit stores it with its confirmation:
 * its other saves store the record with the access fields as stored, and the form keeps its pending ones on top.
 */
export function withAccessOf(record: UserRecord, access: UserRecord): UserRecord {
  const accountType = access.extractionProvenance?.accountType,
    provenance = record.extractionProvenance ? {...record.extractionProvenance} : undefined;
  if (provenance) delete provenance.accountType;
  return {
    ...record,
    roles: access.roles,
    privilegedTypes: access.privilegedTypes,
    privilegedUsernames: access.privilegedUsernames,
    extractionProvenance: provenance || accountType ? {...provenance, ...(accountType ? {accountType} : {})} : undefined
  };
}

/** The Privileged User Type(s) field's text for a record, such as "_SA, _DTA". */
export const privilegedTypeTextFor = (user: Pick<UserRecord, 'privilegedTypes'>) =>
  user.privilegedTypes.map(value => `_${value.replace(/^_+/, '')}`).join(', ');
