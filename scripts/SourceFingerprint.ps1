# Shared by Test-BuildGate.ps1 and Test-NetworkShareChaos.ps1. Dot-source it, then call the functions.

# Where the build gate records the source fingerprint it passed.
function Get-BuildGateStampPath([string]$ProjectRoot) { Join-Path $ProjectRoot "node_modules\.cache\build-gate-passed.txt" }

# A fingerprint of exactly the source being checked: the commit, every uncommitted change, and every untracked file that
# is not ignored. $null without git, or when git cannot describe the source.
function Get-SourceFingerprint([string]$ProjectRoot) {
    # Windows PowerShell 5.1 turns a native command's stderr into a terminating error under "Stop", and git writes
    # warnings there (such as line-ending notices for a modified file). Run git with "Continue" and with those notices off.
    $ErrorActionPreference = 'Continue'
    try {
        $git = (Get-Command git.exe -ErrorAction Stop).Source
        $head = & $git -C $ProjectRoot rev-parse HEAD 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $head) { return $null }
        $changes = (& $git -C $ProjectRoot -c core.safecrlf=false diff HEAD --binary 2>$null) -join "`n"
        if ($LASTEXITCODE -ne 0) { return $null }
        $untracked = @(& $git -C $ProjectRoot ls-files --others --exclude-standard 2>$null)
        if ($LASTEXITCODE -ne 0) { return $null }
        # Paths go as arguments: Windows PowerShell 5.1 pipes text to a native command with CRLF, which git would read as part of each path.
        $untrackedHashes = if ($untracked.Count) { @(& $git -C $ProjectRoot hash-object -- @untracked 2>$null) } else { @() }
        if ($untrackedHashes.Count -ne $untracked.Count) { return $null }
        $listing = for ($index = 0; $index -lt $untracked.Count; $index++) { "$($untracked[$index]) $($untrackedHashes[$index])" }
        $text = "$head`n$changes`n" + ($listing -join "`n")
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try { return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))) -replace '-', '').ToLowerInvariant() } finally { $sha.Dispose() }
    }
    catch { return $null }
}

# True when the build gate has passed this exact source.
function Test-BuildGatePassed([string]$ProjectRoot) {
    $fingerprint = Get-SourceFingerprint $ProjectRoot
    $stamp = Get-BuildGateStampPath $ProjectRoot
    return [bool]($fingerprint -and (Test-Path -LiteralPath $stamp) -and ((Get-Content -LiteralPath $stamp -Raw).Trim() -eq $fingerprint))
}
