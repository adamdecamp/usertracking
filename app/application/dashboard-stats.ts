import type {UserRecord} from '../domain/tracker-models.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {isDueWithin30Days, requiredKinds, statusFor} from '../user-status-utils.ts';
import {userIsCompliant, userIsOnlyUnderException} from './user-compliance.ts';

/** People affected and how many of their required items are in this state. */
export type IssueCount = {users: number; items: number};

export type DashboardStats = {
  /** Enabled users whose account exists: In Progress users are not counted here or in any figure below. */
  activeUsers: number;
  /** Users whose account is still being created through an open SAAR request (manifest v14). */
  inProgressUsers: number;
  compliantUsers: number;
  nonCompliantUsers: number;
  /** Not Compliant users whose every Missing or Overdue item is under an active exception; part of nonCompliantUsers. */
  onlyUnderException: number;
  due: IssueCount;
  overdue: IssueCount;
  missing: IssueCount;
};

/**
 * Dashboard totals for the selected system's enabled users. Every tile counts
 * users, the same unit a tile click filters the directory to; `items` gives
 * the number of affected requirements for the tile's second line. In Progress
 * users have no account yet, so they are counted only in `inProgressUsers` and
 * never lower the Active, Compliant, Not Compliant, Due, Overdue or Missing figures.
 */
export function dashboardStats(enabledUsers: readonly UserRecord[], asOf = new Date()): DashboardStats {
  const activeUsers = enabledUsers.filter(user => !user.disabled && !isInProgressUser(user));
  let compliantUsers = 0,
    onlyUnderException = 0;
  const due = {users: 0, items: 0},
    overdue = {users: 0, items: 0},
    missing = {users: 0, items: 0};
  for (const user of activeUsers) {
    const required = requiredKinds(user);
    let userDue = 0,
      userOverdue = 0,
      userMissing = 0;
    for (const kind of required) {
      const status = statusFor(user, kind, asOf);
      if (status === 'Current' && isDueWithin30Days(user, kind, asOf)) userDue++;
      if (status === 'Overdue') userOverdue++;
      if (status === 'Missing') userMissing++;
    }
    if (userIsCompliant(user, asOf)) compliantUsers++;
    else if (userIsOnlyUnderException(user, asOf)) onlyUnderException++;
    if (userDue) {
      due.users++;
      due.items += userDue;
    }
    if (userOverdue) {
      overdue.users++;
      overdue.items += userOverdue;
    }
    if (userMissing) {
      missing.users++;
      missing.items += userMissing;
    }
  }
  return {
    activeUsers: activeUsers.length,
    inProgressUsers: enabledUsers.filter(isInProgressUser).length,
    compliantUsers,
    nonCompliantUsers: activeUsers.length - compliantUsers,
    onlyUnderException,
    due,
    overdue,
    missing
  };
}

/** Second line of an issue tile, for example "7 missing items". */
export function issueItemsLabel(count: IssueCount, noun: string): string {
  return `${count.items} ${noun} item${count.items === 1 ? '' : 's'}`;
}
