import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const workflowTypes = readSource(new URL('../app/tracker-workflow-types.ts', import.meta.url), 'utf8');
const identityReview = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8');
const userMatching = readSource(new URL('../app/application/user-match-service.ts', import.meta.url), 'utf8');
const documentOnlyUsersSource = readSource(
  new URL('../app/application/document-only-users.ts', import.meta.url),
  'utf8'
);
const matchApplication = readSource(
  new URL('../app/application/sync-user-match-application.ts', import.meta.url),
  'utf8'
);

test('Sync requires operator review before a similar identity can create or update a profile', () => {
  // The page asks through newUserPossibleMatches, which always starts from possibleExistingUserMatches.
  assert.match(page, /const possibleMatches=newUserPossibleMatches\(item,sourceUsers\)/);
  assert.match(documentOnlyUsersSource, /const matches=possibleExistingUserMatches\(item\.record,existing\)/);
  assert.match(identityReview, /Select an Existing User Record or Confirm a New User/);
  assert.match(identityReview, /None Of These — Create A New User/);
  assert.match(identityReview, /Nothing is matched automatically; an operator must choose/);
  assert.match(workflowTypes, /possibleMatches\?:PossibleExistingUserMatch\[\]/);
  assert.match(workflowTypes, /matchToUserId\?:string/);
});

test('operator-confirmed identity matching relabels evidence and displays the destination profile', () => {
  assert.match(page, /applyConfirmedUserMatches/);
  assert.match(matchApplication, /relabel\(item\.record,\{\.\.\.target,roles:item\.record\.roles/);
  assert.match(identityReview, /Matched User Record:/);
  assert.match(page, /confirmed user record match/);
});

test('Reconciliation includes possible duplicate-user analysis without changing records', () => {
  assert.match(page, /possibleDuplicateUserIssues\(systemRecords\)/);
  assert.match(userMatching, /category:'Possible Duplicate User'/);
  assert.match(userMatching, /Operator confirmation is required; Reconciliation made no changes/);
});
