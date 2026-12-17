import type {UserRecord} from '../domain/tracker-models.ts';
import {daysOverdueFor, daysUntilDueFor, statusFor} from '../user-status-utils.ts';
import {requirementAppliesToUser} from '../user-requirements.ts';
import {complianceLabels, userComplianceLabel} from './user-compliance.ts';
import {saarInProgressFor} from './in-progress-users.ts';

/** The User Directory column a sort uses: User, Compliance, Organization, or a document kind such as 'SAAR'. */
export type DirectorySort = {column: string; direction: 'ascending' | 'descending'};

/** A-Z by last, then first, then middle name: the order the directory opens in. */
export const defaultDirectorySort: DirectorySort = {column: 'user', direction: 'ascending'};

const text = (a: string, b: string) => (a ?? '').localeCompare(b ?? '', undefined, {sensitivity: 'base'});

export function compareUsersByName(a: UserRecord, b: UserRecord) {
  return text(a.last, b.last) || text(a.first, b.first) || text(a.middle, b.middle);
}

/**
 * Problems first, the same way the document columns read: Not Compliant, then In Progress (an account still being
 * created), then Compliant, then Disabled.
 */
const complianceRanks: Readonly<Record<string, number>> = {
  [complianceLabels.notCompliant]: 0,
  [complianceLabels.inProgress]: 1,
  [complianceLabels.compliant]: 2,
  [complianceLabels.disabled]: 3
};
const complianceRank = (user: UserRecord, asOf: Date) => complianceRanks[userComplianceLabel(user, asOf)] ?? 3;

/**
 * A document column's order: Overdue (most days first), then Missing, then an In Progress SAAR (the open request of
 * an In Progress user), then Due, then Current. Anything else, such as a document the user does not need, comes last
 * whichever way the column is sorted.
 */
export function documentSortRank(user: UserRecord, kind: string, asOf: Date): readonly [group: number, within: number] {
  if (!requirementAppliesToUser(user, kind)) return [4, 0];
  if (kind === 'SAAR' && saarInProgressFor(user, asOf)) return [1, 1];
  const status = statusFor(user, kind, asOf);
  if (status === 'Overdue') return [0, -daysOverdueFor(user, kind, asOf)];
  if (status === 'Missing') return [1, 0];
  if (status === 'Current') {
    const dueDays = daysUntilDueFor(user, kind, asOf);
    return dueDays === undefined ? [3, 0] : [2, dueDays];
  }
  return [4, 0];
}

/** Returns a sorted copy; ties always fall back to A-Z by name. */
export function sortDirectoryUsers(users: readonly UserRecord[], sort: DirectorySort, asOf: Date): UserRecord[] {
  const flip = sort.direction === 'descending' ? -1 : 1;
  if (sort.column === 'user') return [...users].sort((a, b) => flip * compareUsersByName(a, b));
  if (sort.column === 'organization')
    return [...users].sort((a, b) => flip * text(a.organization, b.organization) || compareUsersByName(a, b));
  if (sort.column === 'compliance') {
    const ranks = new Map(users.map(user => [user.id, complianceRank(user, asOf)]));
    return [...users].sort((a, b) => flip * (ranks.get(a.id)! - ranks.get(b.id)!) || compareUsersByName(a, b));
  }
  const ranks = new Map(users.map(user => [user.id, documentSortRank(user, sort.column, asOf)]));
  return [...users].sort((a, b) => {
    const [groupA, withinA] = ranks.get(a.id)!,
      [groupB, withinB] = ranks.get(b.id)!;
    // Users the document does not apply to stay at the bottom in both directions.
    if ((groupA === 4) !== (groupB === 4)) return groupA === 4 ? 1 : -1;
    return flip * (groupA - groupB || withinA - withinB) || compareUsersByName(a, b);
  });
}

/** The next sort after a heading is pressed: the same heading reverses, a new heading starts ascending. */
export function nextDirectorySort(current: DirectorySort, column: string): DirectorySort {
  return current.column === column
    ? {column, direction: current.direction === 'ascending' ? 'descending' : 'ascending'}
    : {column, direction: 'ascending'};
}
