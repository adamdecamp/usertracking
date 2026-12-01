# CLAUDE.md

Claude is responsible for all builds of this repository: keeping CI green, fixing build and test failures, and handling dependency updates.

## Toolchain

Use the versions pinned in `.github/workflows/security-build.yml`:

- Node.js 22.23.3 (`package.json` requires `>=22.13.0`)
- pnpm 11.19.0 (`packageManager` in `package.json`)
- PowerShell 7 (`pwsh`) for the scripts CI runs with `shell: pwsh`

## Checks to run before pushing

These are the same checks CI runs, in the same order:

```powershell
./scripts/Test-ReleaseClean.ps1 -SourceOnly
pnpm install --frozen-lockfile
pnpm audit --audit-level low --ignore GHSA-fc5q-39xc-vjpf
./scripts/Test-BuildGate.ps1
./scripts/Test-NetworkShareChaos.ps1
./scripts/Test-NetworkPerformance.ps1
pnpm build
pnpm exec playwright install chromium
pnpm exec playwright test
./scripts/build-portable.ps1
./scripts/Test-ReleaseClean.ps1
```

- `Test-BuildGate.ps1` runs the type checks, lint (`--max-warnings 0`, so any warning fails the build), the regression suite, the fuzz tests, and the launcher storage tests.
- `pnpm build` (as its prebuild step) and `build-portable.ps1` run the gate too. The gate records the exact source it passed (commit, uncommitted changes, and untracked files) in `node_modules/.cache`, so those runs skip it when nothing changed. Any change runs it again, and `-Force` always runs it. `Test-NetworkShareChaos.ps1` likewise skips its repeat of the launcher storage tests when the gate has passed the same source; its live share probes still run when `-Roots` is given.
- `pnpm audit` ignores only GHSA-fc5q-39xc-vjpf, which has no patched picomatch release and is reachable only through build tooling. Don't add more ignores without the owner's approval. Fix or upgrade instead. pnpm 11 saves `--ignore` into `pnpm-workspace.yaml` as `auditConfig.ignoreGhsas`, so run `git restore pnpm-workspace.yaml` after a local audit and never commit that change.

## Release-clean rules (enforced by `scripts/Test-ReleaseClean.ps1`)

- `starterSystems` and `starterUsers` in `app/page.tsx` must stay empty arrays.
- System and user records must never be persisted to `localStorage`.
- Never commit runtime data or synthetic test packages: `information-system-user-tracker.json`, `tracker-active-session.json`, `tracker-exclusive-session.lock`, or anything under `Organizations/`, `User Evidence/`, `System/`, `Error Reports/`, `Audit Logs/`, `backup/`, `Reports/`, `Archive Review/`, `test-data/`, or `test-evidence-package/`.
- The release package may contain only `RAPTOR.exe`, `RAPTOR-Executive-Capability-Summary.pdf`, and `SHA256SUMS.txt`.

## Workflow

- Work on a branch and open a pull request against `main`. `Security and build` runs on pull requests, so CI has to pass before merging.
- Attestation steps run only on pushes to `main`, not on pull requests, and only while the repository is public. It is private on GitHub Free, where attestations, code scanning and branch protection are unavailable, so required checks are not enforced: confirm CI is green before merging.
- Get the owner's explicit approval before running `signed-release.yml` or doing anything else that produces, signs, or attests a public release.
- Don't weaken or remove CI gates, audit settings, or release-clean checks to make a build pass.
