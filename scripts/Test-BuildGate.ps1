[CmdletBinding()]
param(
    # Run every check even when this exact source already passed.
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
$node = (Get-Command node.exe -ErrorAction Stop).Source
$tsc = Join-Path $projectRoot "node_modules\.bin\tsc.cmd"
$eslint = Join-Path $projectRoot "node_modules\.bin\eslint.cmd"

if (-not (Test-Path -LiteralPath $tsc) -or -not (Test-Path -LiteralPath $eslint)) {
    throw "Build dependencies are missing. Run pnpm install --frozen-lockfile first."
}

# The gate runs before the browser build (as its prebuild step) and again before the Windows build. When this exact
# source has already passed, running it again checks nothing new, so the second run is skipped. The fingerprint covers
# the commit, every uncommitted change, and every untracked file that is not ignored, so any change at all runs the
# gate again. Without git, or with -Force, the gate always runs.
. (Join-Path $PSScriptRoot "SourceFingerprint.ps1")
$stampPath = Get-BuildGateStampPath $projectRoot

$fingerprint = Get-SourceFingerprint $projectRoot
if (-not $Force -and $fingerprint -and (Test-Path -LiteralPath $stampPath) -and ((Get-Content -LiteralPath $stampPath -Raw).Trim() -eq $fingerprint)) {
    Write-Host "Build gate already passed for this exact source ($($fingerprint.Substring(0, 12))); not running it again."
    exit 0
}
# Say why the gate runs, so a skip that should have happened can be traced.
if ($Force) { Write-Host "Running every check (-Force)." }
elseif (-not $fingerprint) { Write-Host "The source fingerprint is unavailable, so every check runs and the pass is not recorded." }
elseif (Test-Path -LiteralPath $stampPath) { Write-Host "The source changed since the last pass ($($fingerprint.Substring(0, 12))); running every check." }

Push-Location $projectRoot
try {
    Write-Host "Running TypeScript checks..."
    & $tsc --noEmit
    if ($LASTEXITCODE -ne 0) { throw "TypeScript checks failed." }

    Write-Host "Running lint checks..."
    & $eslint . --max-warnings 0 --ignore-pattern dist --ignore-pattern .next --ignore-pattern vendor
    if ($LASTEXITCODE -ne 0) { throw "Lint checks failed." }

    # Single source of truth: scripts/regression-tests.txt via scripts/run-regression.mjs
    Write-Host "Running the full regression suite..."
    & $node ./scripts/run-regression.mjs
    if ($LASTEXITCODE -ne 0) { throw "Regression tests failed." }

    Write-Host "Running deterministic fuzz tests..."
    & $node --experimental-strip-types --test "tests/fuzz.test.ts"
    if ($LASTEXITCODE -ne 0) { throw "Fuzz tests failed." }

    Write-Host "Running Windows launcher storage integration tests..."
    & (Join-Path $PSScriptRoot "Test-PortableStorage.ps1")
    if ($LASTEXITCODE -ne 0) { throw "Portable storage integration tests failed." }
}
finally {
    Pop-Location
}

# Record the pass only for the source that was checked. A change made while the gate ran gives another fingerprint.
if ($fingerprint -and (Get-SourceFingerprint $projectRoot) -eq $fingerprint) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $stampPath) | Out-Null
    Set-Content -LiteralPath $stampPath -Value $fingerprint -Encoding ascii
    Write-Host "Recorded the pass for source $($fingerprint.Substring(0, 12))."
}
elseif ($fingerprint) { Write-Host "The source changed while the gate ran, so the pass is not recorded." }

Write-Host "Build gate passed: types, lint, regression, fuzz, and portable storage."
