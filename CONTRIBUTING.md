# Contributing to R.A.P.T.O.R.

## Toolchain

| Tool | Version | Where it is pinned |
| --- | --- | --- |
| Node.js | 22.23.3 | `.nvmrc` (`package.json` requires `>=22.13.0`) |
| pnpm | 11.19.0 | `packageManager` in `package.json`; `corepack enable` provides it |
| PowerShell | 7 (`pwsh`) | the build, test and packaging scripts in `scripts/` |
| C# compiler | .NET Framework 4.x `csc.exe` | ships with Windows; builds the launcher in `portable-launcher/` |
| .NET SDK | 8 | only for formatting C# with CSharpier 1.3.0 (`.config/dotnet-tools.json`) |

Development and every check run on Windows: the launcher, its storage tests and the network-share tests are Windows-only.

## Repository layout

| Path | Contents |
| --- | --- |
| `app/` | React client. `domain/`, `application/` and `infrastructure/` are the inner layers; `components/` and route files are the interface. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). |
| `portable-launcher/` | The Windows launcher (C#): loopback HTTP, Windows identity, storage, audit and recovery. |
| `portable/` | Entry point for the client bundle embedded in the launcher. |
| `scripts/` | Build gate, packaging, release-clean and network test scripts. |
| `tests/` | Regression, fuzz and launcher storage tests (`scripts/regression-tests.txt` lists the regression suite), plus Playwright workflows. |
| `vendor/` | Patched copies of third-party packages wired in through `pnpm-workspace.yaml` overrides. Do not edit them by hand. |
| `public/` | Icons. |

## Checks to run before opening a merge request

These are the checks CI runs (`.gitlab-ci.yml`), in the same order. Also run `dotnet csharpier check .` when you change C#; the CI runner does not need the .NET SDK, so it does not run it.

```powershell
./scripts/Test-ReleaseClean.ps1 -SourceOnly
pnpm install --frozen-lockfile
pnpm format:check
pnpm audit --audit-level low --ignore GHSA-fc5q-39xc-vjpf
git restore pnpm-workspace.yaml
./scripts/Test-BuildGate.ps1
./scripts/Test-NetworkShareChaos.ps1
./scripts/Test-NetworkPerformance.ps1
pnpm build
pnpm exec playwright install chromium
pnpm exec playwright test
./scripts/build-portable.ps1
./scripts/Test-ReleaseClean.ps1
```

- `Test-BuildGate.ps1` runs the type checks, lint (`--max-warnings 0`), the regression suite, the fuzz tests and the launcher storage tests. It records the exact source it passed, so later steps skip it when nothing changed; `-Force` always runs it.
- `pnpm audit` ignores only GHSA-fc5q-39xc-vjpf, which has no patched picomatch release and is reachable only through build tooling. Do not add ignores without the owner's approval. pnpm saves `--ignore` into `pnpm-workspace.yaml`, so restore that file after a local audit and never commit the change.
- Do not weaken or remove a CI gate, audit setting or release-clean check to make a build pass.

## Formatting

TypeScript, TSX, JavaScript, CSS, JSON and YAML are formatted with Prettier (`.prettierrc.json`, `.prettierignore`). C# is formatted with CSharpier (`.csharpierrc.json`), installed as a local .NET tool. `.editorconfig` sets the same indentation and line endings for editors.

```powershell
pnpm format                  # rewrite TypeScript, CSS, JSON and YAML
pnpm format:check            # CI runs this
dotnet tool restore          # once, installs CSharpier from .config/dotnet-tools.json
dotnet csharpier format .    # rewrite C#
dotnet csharpier check .     # check C# without changing it
```

Many regression tests check that a guard, label or wiring is still in the source by matching its text. They read source through `tests/support/read-source.ts`, which returns TypeScript, TSX, CSS and C# in a compact, formatting-independent form (no line breaks or optional spaces), so write those patterns against the compact form, for example `/if\(!root\)return;/`. The size budgets in `tests/architecture-boundaries.test.ts` measure TypeScript in the same compact form.

## Release-clean rules

`scripts/Test-ReleaseClean.ps1` enforces these:

- `starterSystems` and `starterUsers` in `app/page.tsx` stay empty arrays.
- System and user records are never persisted to `localStorage`.
- Runtime data and synthetic test packages never enter the repository: `information-system-user-tracker.json`, `tracker-active-session.json`, `tracker-exclusive-session.lock`, or anything under `Organizations/`, `User Evidence/`, `System/`, `Error Reports/`, `Audit Logs/`, `backup/`, `Reports/`, `Archive Review/`, `test-data/` or `test-evidence-package/`.
- The release package contains only `RAPTOR.exe`, `RAPTOR-Executive-Capability-Summary.pdf` and `SHA256SUMS.txt`.
- Test data is synthetic only (for example `example.test` addresses). Never use a real person's name, account or email.

## Releases and signing

CI produces an unsigned validation build as a pipeline artifact. A signed release needs the organization's code-signing service and the owner's explicit approval; it is not part of the GitLab pipeline. The former GitHub signing workflow is kept in `.github/workflows/signed-release.yml` for reference, and `tests/release-workflow.test.ts` still checks it.

## Dependency updates

Dependencies are pinned exactly in `package.json` and locked in `pnpm-lock.yaml`. Update them in a merge request that passes every check above. GitLab Dependency Scanning or Renovate can propose updates in place of the former GitHub Dependabot configuration (`.github/dependabot.yml`).
