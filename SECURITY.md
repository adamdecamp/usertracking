# Security Policy

## Supported versions

Only the most recent signed GitHub Release is supported. Do not redistribute development or unsigned validation builds as production releases.

## Reporting a vulnerability

Use GitHub's private vulnerability reporting feature for this repository. Do not include real user records, evidence documents, credentials, certificate material, shared-directory contents, or other sensitive operational data in a report.

## Release integrity

Every supported release must include:

- A valid Authenticode signature and RFC 3161 timestamp.
- A matching SHA-256 value in `SHA256SUMS.txt`.
- A passing locked dependency audit, lint check, launcher storage integration test, backup-integrity test suite, and production build.

Evidence validation is enforced in both the browser workflow and the Windows launcher. File extensions alone are not trusted. Direct PDFs must contain PDF header and end markers and be readable by the application. ZIP evidence must contain exactly one PDF and is rejected for unsafe paths, encryption, unsupported compression, excessive size, or suspicious expansion ratios.

New audit records use one UTF-8 JSON Lines text file per UTC day. Each entry contains an ISO 8601 UTC timestamp, Windows actor, continuous sequence, previous-entry SHA-256, and entry SHA-256. The launcher verifies the complete cross-day chain as part of storage verification, for a Full Access start once the last complete verification is 7 days old, when the daily files differ from what that computer last checked, or after an append on that computer continued from entries another computer added or accepted a newest daily file whose modification time had changed, and at least every 30 days before appending. A Full Access start normally verifies only the entries added since that computer's last check, and only while the last complete verification is less than 30 days old, before editing is enabled; the complete verification it owes, the records sections and the newest valid backup are then checked in the background. Until those checks pass, the launcher refuses a Full Rescan and every other request that would change the records or documents in the system folder directly, except a restore, and Session Commit waits for them or makes them itself. The daily Sync, added documents, and file moves that wait for Commit go on in the local copy, and audit entries are still appended. A problem that these checks, a complete check, or the check of the records before a Commit finds is remembered on that computer, and the next Full Access start makes the complete check before editing is enabled. It does so too while a file move or its review waits in the local copy, and while a backup that could not be written waits to be tried again. In between, an append checks the audit filenames and the newest daily file's length and modification time against a Windows-user-protected local checkpoint, and verifies entries another computer added as the continuation of that checkpoint's chain without reading the earlier history again. A newest daily file with the same length and a new modification time is accepted without being read, so a same-length change inside it is found by the next complete verification, not by that append. The launcher refuses to extend a chain that fails verification. Legacy `audit-*.txt` files are retained as historical records but are not part of the cryptographic chain. Hash chaining detects modification but does not replace restrictive share permissions or an external immutable log anchor when the organization requires protection against an administrator rewriting the complete history.

Compliance Snapshot PDFs are validated before launcher storage and receive a matching `.sha256` file. Report generation is itself audited with the report ID, filename, scope, reporting date, and checksum.

The portable Windows launcher holds `tracker-exclusive-session.lock` open with exclusive sharing disabled while an information-system folder is active. A second launcher cannot acquire the write lease until the first releases it, its three-minute renewal window expires, or its process exits. This provides cross-computer exclusion when the mapped SMB or Windows filesystem honors native file locking. Browser-only development mode retains an advisory lease and is not appropriate for concurrent production access.

Every launcher process creates a cryptographically random 256-bit API session token. The token is delivered in the initial URL fragment, transferred to browser session storage, removed from the address, and required on every `/api/` request. The launcher owns the selected access mode; a request cannot grant itself Full Access through a header or query parameter. Protected storage mutations also require the matching exclusive-lease session, and the launcher verifies ownership before invoking storage code.

Full Access uses a per-Windows-user working directory under Local AppData. Its database, state, and publication journal are protected with Windows DPAPI `CurrentUser`; the directory ACL grants access only to that Windows user and LocalSystem. The protected database has a SHA-256 sidecar. Publication copies and verifies staged evidence before committing the shared manifest, records resumable progress in a protected journal, and preserves the local working copy on failure. Backend schema checks enforce record limits, required types, system/user referential integrity, supported roles, bounded strings and arrays, safe relative evidence paths, and valid SHA-256 values before a local or shared database write.

Signing keys and Azure credentials must never be committed to the repository. The release workflow uses short-lived GitHub OpenID Connect credentials.
