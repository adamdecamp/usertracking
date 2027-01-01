[CmdletBinding()]
param(
    [string]$OutputDirectory = "release"
)

$ErrorActionPreference = "Stop"
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
$portableRoot = Join-Path $projectRoot "portable-launcher"
$webRoot = Join-Path $portableRoot "wwwroot"
$embeddedRoot = Join-Path $portableRoot "embedded"
$outputRoot = Join-Path $projectRoot $OutputDirectory

function Assert-ProjectChild([string]$Path) {
    $fullPath = [System.IO.Path]::GetFullPath($Path)
    if (-not $fullPath.StartsWith($projectRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Build path is outside the project: $fullPath"
    }
    return $fullPath
}

function Compress-Asset([string]$Source, [string]$Destination) {
    $sourceStream = [System.IO.File]::OpenRead($Source)
    try {
        $destinationStream = [System.IO.File]::Create($Destination)
        try {
            $gzipStream = New-Object System.IO.Compression.GZipStream($destinationStream, [System.IO.Compression.CompressionLevel]::Optimal)
            try { $sourceStream.CopyTo($gzipStream) }
            finally { $gzipStream.Dispose() }
        }
        finally { $destinationStream.Dispose() }
    }
    finally { $sourceStream.Dispose() }
}

$embeddedRoot = Assert-ProjectChild $embeddedRoot
$outputRoot = Assert-ProjectChild $outputRoot
& (Join-Path $PSScriptRoot "Test-BuildGate.ps1")
if ($LASTEXITCODE -ne 0) { throw "Regression and fuzz build gate failed." }
if (Test-Path -LiteralPath $embeddedRoot) { Remove-Item -LiteralPath $embeddedRoot -Recurse -Force }
if (Test-Path -LiteralPath $outputRoot) { Remove-Item -LiteralPath $outputRoot -Recurse -Force }
New-Item -ItemType Directory -Path $embeddedRoot, $outputRoot | Out-Null

Push-Location $projectRoot
try {
    $vite = Join-Path $projectRoot "node_modules\.bin\vite.cmd"
    if (-not (Test-Path -LiteralPath $vite)) { throw "Vite is not installed. Run pnpm install first." }
    & $vite build --config vite.portable.config.ts
}
finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw "Portable browser build failed." }

$assetFiles = @(Get-ChildItem -LiteralPath (Join-Path $webRoot "assets") -File | Where-Object { $_.Extension -in ".js", ".css" } | Sort-Object Name)
if ($assetFiles.Count -lt 2 -or -not ($assetFiles.Extension -contains ".js") -or -not ($assetFiles.Extension -contains ".css")) { throw "Expected at least one JavaScript and one CSS asset." }
$assetManifest = Join-Path $embeddedRoot "assets.tsv"
$assetManifestLines = New-Object System.Collections.Generic.List[string]
$assetResourceArgs = New-Object System.Collections.Generic.List[string]
for ($index = 0; $index -lt $assetFiles.Count; $index++) {
    $asset = $assetFiles[$index]
    $compressed = Join-Path $embeddedRoot ("asset-{0}.gz" -f $index)
    $resourceName = "Tracker.Asset$index"
    $contentType = if ($asset.Extension -eq ".js") { "text/javascript; charset=utf-8" } else { "text/css; charset=utf-8" }
    Compress-Asset $asset.FullName $compressed
    $assetManifestLines.Add("/assets/$($asset.Name)`t$resourceName`t$contentType")
    $assetResourceArgs.Add("/resource:$compressed,$resourceName")
}
$compressedAssetBytes = (@(Get-ChildItem -LiteralPath $embeddedRoot -Filter "asset-*.gz" -File | Measure-Object -Property Length -Sum).Sum)
if ($compressedAssetBytes -gt 2MB) { throw "Portable browser assets exceed the 2 MB compressed release budget: $compressedAssetBytes bytes." }
[System.IO.File]::WriteAllLines($assetManifest, $assetManifestLines, (New-Object System.Text.UTF8Encoding($false)))
$faviconSource = Join-Path $projectRoot "public\favicon.ico"
$faviconCompressed = Join-Path $embeddedRoot "favicon.ico.gz"
if (-not (Test-Path -LiteralPath $faviconSource)) { throw "The R.A.P.T.O.R. browser favicon was not found." }
Compress-Asset $faviconSource $faviconCompressed
$brandLogoSource = Join-Path $projectRoot "public\raptor-icon.png"
$brandLogoCompressed = Join-Path $embeddedRoot "raptor-icon.png.gz"
if (-not (Test-Path -LiteralPath $brandLogoSource)) { throw "The R.A.P.T.O.R. page logo was not found." }
Compress-Asset $brandLogoSource $brandLogoCompressed

$compiler = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $compiler)) { throw "The Windows C# compiler was not found." }
$executable = Join-Path $outputRoot "RAPTOR.exe"
$executiveSummary = Join-Path $outputRoot "RAPTOR-Executive-Capability-Summary.pdf"
$manifest = Join-Path $portableRoot "app.manifest"
$icon = Join-Path $portableRoot "RAPTOR.ico"
if (-not (Test-Path -LiteralPath $manifest)) { throw "The Windows application manifest was not found." }
if (-not (Test-Path -LiteralPath $icon)) { throw "The R.A.P.T.O.R. Windows application icon was not found." }
$compilerArgs = New-Object System.Collections.Generic.List[string]
@('/nologo', '/target:winexe', '/platform:x64', "/out:$executable", "/win32manifest:$manifest", "/win32icon:$icon", '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Web.Extensions.dll', '/reference:System.IO.Compression.dll', '/reference:System.IO.Compression.FileSystem.dll', '/reference:System.Security.dll', "/resource:$webRoot\index.html,Tracker.Index", "/resource:$assetManifest,Tracker.AssetManifest", "/resource:$faviconCompressed,Tracker.Favicon", "/resource:$brandLogoCompressed,Tracker.BrandLogo") | ForEach-Object { $compilerArgs.Add($_) }
$assetResourceArgs | ForEach-Object { $compilerArgs.Add($_) }
$compilerArgs.Add((Join-Path $portableRoot "Program.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OperatorProfile.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookDraftFallback.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookIntake.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookSendFrom.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookMessageHighlight.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSpeedHelpers.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookIntakeHold.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookIntakeRecorded.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookIntakeDuplicates.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookIntakeSaarRequests.cs"))
$compilerArgs.Add((Join-Path $portableRoot "OutlookReportAttachment.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStorage.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableOperatorDirectory.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortablePublicationReceiptRecovery.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableReceiptList.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableEvidenceRelabelRecovery.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLastLogon.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLeaseTimes.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitTimes.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitBeside.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitLate.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitLateNote.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitEarlyEditing.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLeaseFenceRename.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableAuditContinue.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableAuditAnchors.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableAuditCheckpoint.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableAuditAppend.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecksGate.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecks.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecksRun.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecksStages.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecksAudit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecksCommit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartChecksGuard.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStartQuick.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRecordsRepair.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRecordsJournals.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSaarForm.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSaarCopies.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSaarCopiesLocal.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSaarCopiesCommit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSaarTemplates.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSaarTemplateCache.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableWorkspaceStatus.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSyncJob.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLastResults.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableReworkMarker.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableBatchMoves.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableManifestValidation.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableNoticePolicyValidation.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableTrainingCompletionValidation.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableClientCompatibility.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableOperationReceipts.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCompressionSource.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommittedEvidenceReads.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMoves.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMoveRoutes.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMoveValidation.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMoveSource.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesCommit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesStage.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesRetire.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesRecords.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesSettle.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesStopped.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesRework.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesZipNames.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesPlanRules.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableSyncRun.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesRun.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesListing.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesListingCopies.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesAudit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableWaitingAudit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableWaitingAuditShown.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesNameOwner.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesNames.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesArchive.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesRelabel.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareMovesOrganize.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableUnarchiveLocal.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableUnarchiveCommit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableUnarchiveReview.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableUnarchivePlace.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCsvBackup.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortablePathLength.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLongNames.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLocalCopyPlace.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableReworkLocal.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRetentionQueue.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRestoreActiveQueue.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRestoreActiveNames.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRecordReferences.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRecordedNames.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableWrittenRecords.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRecordLocalFiles.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLeaseFencing.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableShareTouch.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableScratchFiles.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitFiles.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJob.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobFile.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobHandOver.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobLeftFile.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobLease.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobWorker.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobAudit.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobMarker.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobMarkerLease.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobMarkerNotice.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobMarkerClear.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableStorageQueue.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobRunner.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobStatus.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobTray.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobShare.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobOfflineFiles.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobStartup.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCommitJobSession.cs"))
$compilerArgs.Add((Join-Path $portableRoot "LauncherInstance.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableNewSaars.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableNewSaarFiles.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableNewSaarHandled.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableRecovery.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableCatalogRecovery.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableWorkspaceReconciliation.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableMergedRecordHashes.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableWorkspacePublicationProgress.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PortableLegacyWorkspaceRecovery.cs"))
$compilerArgs.Add((Join-Path $portableRoot "PublicationRecovery.cs"))
$compilerArgs.Add((Join-Path $portableRoot "LauncherPolicy.cs"))
$compilerArgs.Add('/warn:4')
$compilerArgs.Add('/warnaserror+')
& $compiler $compilerArgs
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $executable)) { throw "Standalone launcher compilation failed." }
if ((Get-Item -LiteralPath $executable).Length -gt 3MB) { throw "RAPTOR.exe exceeds the 3 MB lightweight release budget." }

& (Get-Command node.exe -ErrorAction Stop).Source --experimental-strip-types (Join-Path $projectRoot "scripts\New-ExecutiveSummaryPdf.ts") --output $executiveSummary
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $executiveSummary)) { throw "Executive summary PDF generation failed." }
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $executable).Hash.ToLowerInvariant()
$summaryHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $executiveSummary).Hash.ToLowerInvariant()
Set-Content -LiteralPath (Join-Path $outputRoot "SHA256SUMS.txt") -Encoding ascii -Value @("$hash  RAPTOR.exe", "$summaryHash  RAPTOR-Executive-Capability-Summary.pdf")
Write-Host "Built $executable ($((Get-Item -LiteralPath $executable).Length) bytes)"
