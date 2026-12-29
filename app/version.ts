export const applicationVersion = '1.9.13';
// Manifest v14 (In Progress account status). The shared catalog is always stored as catalog v7, so the manifest
// version alone does not stop a release that predates v14 from opening the share and dropping the status. A commit
// that holds an In Progress user therefore requires at least this version, the first release after 1.9.7.
// applicationVersion must reach it before anything creates the status (tests/user-account-status.test.ts checks this).
// portable-launcher/PortableClientCompatibility.cs holds the same value.
export const minimumApplicationVersionForAccountStatus = '1.9.8';
// 2026.11.22-1: due dates use the system's local calendar day (Due Today on the due date),
// exceptions expire at the end of their local date, and future-dated evidence never counts.
export const complianceRuleSetVersion = '2026.11.22-1';
// Bump only when evidence validation semantics change. UI and reporting releases
// must not force every previously validated file through content validation again.
export const evidenceValidationCacheVersion = '2026.10.21-69';
