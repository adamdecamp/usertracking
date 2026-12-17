/**
 * Stable domain records used by every R.A.P.T.O.R. layer.
 *
 * Keep browser handles, HTTP response shapes, and storage paths out of this
 * module. Those concerns belong to the presentation and infrastructure layers.
 */
import type {OrganizationContact} from './organization-contacts.ts';
import type {PendingEvidenceMove} from './pending-evidence-moves.ts';
import type {ComplianceLogEntry} from './compliance-log.ts';
import type {SaarRequest} from './saar-requests.ts';
import type {OrganizationNoticePolicy} from './organization-notice-policy.ts';
import type {TrainingCompletion} from './training-completions.ts';
import type {UserAccountStatus} from './user-account-status.ts';

export type ComplianceException = {
  id: string;
  artifact: string;
  reason: string;
  approvedBy: string;
  createdAt: string;
  createdBy: string;
  expiresOn: string;
  revokedAt?: string | undefined;
  revokedBy?: string | undefined;
};

export type SystemRecord = {
  id: string;
  name: string;
  type: string;
  organization: string;
  archived: boolean;
  /** IANA time zone (for example America/Denver) that decides when evidence becomes Due or Overdue. */
  timeZone?: string | undefined;
  /** Manifest v8: points of contact for each organization in this system. */
  organizationContacts?: OrganizationContact[] | undefined;
  /** Manifest v9: file moves recorded by record changes, run at the next Session Commit. */
  pendingEvidenceMoves?: PendingEvidenceMove[] | undefined;
  /** Manifest v11: DD 2875 (SAAR) requests started in RAPTOR, open and ended. */
  saarRequests?: SaarRequest[] | undefined;
  /** Manifest v12: organizations whose users are not emailed directly; notices go to their group email. */
  organizationNoticePolicies?: OrganizationNoticePolicy[] | undefined;
};

export type ArtifactSource = 'Manual Add' | 'Manual Update' | 'Sync';
export type ExtractionSource =
  'Filename' | 'Organization Folder' | 'SAAR AcroForm' | 'DD2875 XFA' | 'Selectable PDF Text' | 'Operator';
export type FieldProvenance = {
  source: ExtractionSource;
  detail: string;
  verifiedAtUtc: string;
  filename?: string | undefined;
};
export type UserExtractionProvenance = Partial<
  Record<'identity' | 'organization' | 'officialEmail' | 'designation' | 'accountType', FieldProvenance>
>;

export type Artifact = {
  kind: string;
  filename: string;
  sha256?: string | undefined;
  path?: string | undefined;
  storedAt?: string | undefined;
  storedBy?: string | undefined;
  source?: ArtifactSource | undefined;
  /** Operator-approved recognition alias used for this match, if any. */
  recognitionAliasId?: string | undefined;
  /** Revoked aliases never silently reroute evidence; affected records require review. */
  recognitionReviewRequired?: boolean | undefined;
};

export type RecognitionAlias = {
  id: string;
  systemId: string;
  normalizedPattern: string;
  organization: string;
  userId?: string | undefined;
  artifactKind?: string | undefined;
  operator: string;
  createdAtUtc: string;
  originalFilename: string;
  /** Canonical evidence names produced by this approval; revocation flags them for review. */
  affectedFilenames: string[];
  revokedAtUtc?: string | undefined;
  revokedBy?: string | undefined;
};

export type ChangeRecord = {
  timestamp: string;
  actor: string;
  action: string;
  description: string;
  rolesBefore: string[];
  rolesAfter: string[];
  files: string[];
};

export type UserRecord = {
  id: string;
  systemId: string;
  /** Authoritative evidence-folder organization. */
  organization: string;
  /** Searchable agencies, divisions, contractors, or subcontractors. */
  affiliatedOrganizations: string[];
  last: string;
  first: string;
  middle: string;
  email: string;
  disabled: boolean;
  roles: string[];
  privilegedUsernames: string[];
  privilegedTypes: string[];
  artifacts: Artifact[];
  extractionProvenance?: UserExtractionProvenance | undefined;
  changes?: ChangeRecord[] | undefined;
  exceptions?: ComplianceException[] | undefined;
  /** Manifest v10: the dates this user became compliant or stopped being compliant. */
  complianceLog?: ComplianceLogEntry[] | undefined;
  /** Manifest v13: training the operator recorded by completion date (DTA Training). */
  trainingCompletions?: TrainingCompletion[] | undefined;
  /** Manifest v14: the account is being created through the open SAAR request for this user (never with `disabled`). */
  accountStatus?: UserAccountStatus | undefined;
};

export type TrackerDatabase = {systems: SystemRecord[]; users: UserRecord[]; recognitionAliases: RecognitionAlias[]};
