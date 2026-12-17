[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
$compiler = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $compiler)) { throw "The Windows C# compiler was not found." }

$temporaryBase = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
$testRoot = Join-Path $temporaryBase ("isut-portable-storage-test-" + [Guid]::NewGuid().ToString("N"))
$resolvedTestRoot = [System.IO.Path]::GetFullPath($testRoot)
if (-not $resolvedTestRoot.StartsWith($temporaryBase, [System.StringComparison]::OrdinalIgnoreCase) -or -not ([System.IO.Path]::GetFileName($resolvedTestRoot)).StartsWith("isut-portable-storage-test-", [System.StringComparison]::Ordinal)) {
    throw "The portable-storage test directory is outside the approved temporary location."
}

New-Item -ItemType Directory -Path $resolvedTestRoot | Out-Null
try {
    $testExecutable = Join-Path $resolvedTestRoot "PortableStorageTests.exe"
    & $compiler /nologo /warn:4 /warnaserror+ /define:RAPTOR_E2E /platform:x64 /target:exe /main:PortableStorageTests "/out:$testExecutable" "/win32manifest:$(Join-Path $projectRoot 'portable-launcher\app.manifest')" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll /reference:System.Security.dll (Join-Path $projectRoot "portable-launcher\LauncherPolicy.cs") (Join-Path $projectRoot "portable-launcher\Program.cs") (Join-Path $projectRoot "portable-launcher\OperatorProfile.cs") (Join-Path $projectRoot "portable-launcher\OutlookDraftFallback.cs") (Join-Path $projectRoot "portable-launcher\OutlookIntake.cs") (Join-Path $projectRoot "portable-launcher\OutlookSendFrom.cs") (Join-Path $projectRoot "portable-launcher\OutlookMessageHighlight.cs") (Join-Path $projectRoot "portable-launcher\PortableSpeedHelpers.cs") (Join-Path $projectRoot "portable-launcher\OutlookIntakeHold.cs") (Join-Path $projectRoot "portable-launcher\OutlookIntakeRecorded.cs") (Join-Path $projectRoot "portable-launcher\OutlookIntakeDuplicates.cs") (Join-Path $projectRoot "portable-launcher\OutlookReportAttachment.cs") (Join-Path $projectRoot "portable-launcher\PortableStorage.cs") (Join-Path $projectRoot "portable-launcher\PortableOperatorDirectory.cs") (Join-Path $projectRoot "portable-launcher\PortablePublicationReceiptRecovery.cs") (Join-Path $projectRoot "portable-launcher\PortableEvidenceRelabelRecovery.cs") (Join-Path $projectRoot "portable-launcher\PortableLastLogon.cs") (Join-Path $projectRoot "portable-launcher\PortableAuditAnchors.cs") (Join-Path $projectRoot "portable-launcher\PortableSaarForm.cs") (Join-Path $projectRoot "portable-launcher\PortableSaarCopies.cs") (Join-Path $projectRoot "portable-launcher\PortableSaarCopiesLocal.cs") (Join-Path $projectRoot "portable-launcher\PortableSaarCopiesCommit.cs") (Join-Path $projectRoot "portable-launcher\PortableSaarTemplates.cs") (Join-Path $projectRoot "portable-launcher\PortableSaarTemplateCache.cs") (Join-Path $projectRoot "portable-launcher\PortableWorkspaceStatus.cs") (Join-Path $projectRoot "portable-launcher\PortableSyncJob.cs") (Join-Path $projectRoot "portable-launcher\PortableReworkMarker.cs") (Join-Path $projectRoot "portable-launcher\PortableBatchMoves.cs") (Join-Path $projectRoot "portable-launcher\PortableLastResults.cs") (Join-Path $projectRoot "portable-launcher\PortableManifestValidation.cs") (Join-Path $projectRoot "portable-launcher\PortableNoticePolicyValidation.cs") (Join-Path $projectRoot "portable-launcher\PortableTrainingCompletionValidation.cs") (Join-Path $projectRoot "portable-launcher\PortableClientCompatibility.cs") (Join-Path $projectRoot "portable-launcher\PortableOperationReceipts.cs") (Join-Path $projectRoot "portable-launcher\PortableCompressionSource.cs") (Join-Path $projectRoot "portable-launcher\PortableLeaseFencing.cs") (Join-Path $projectRoot "portable-launcher\PortableShareTouch.cs") (Join-Path $projectRoot "portable-launcher\PortableScratchFiles.cs") (Join-Path $projectRoot "portable-launcher\PortableCommitFiles.cs") (Join-Path $projectRoot "portable-launcher\PortableRecovery.cs") (Join-Path $projectRoot "portable-launcher\PortableCatalogRecovery.cs") (Join-Path $projectRoot "portable-launcher\PortableWorkspaceReconciliation.cs") (Join-Path $projectRoot "portable-launcher\PortableWorkspacePublicationProgress.cs") (Join-Path $projectRoot "portable-launcher\PortableLegacyWorkspaceRecovery.cs") (Join-Path $projectRoot "portable-launcher\PublicationRecovery.cs") (Join-Path $projectRoot "tests\PortableStorageTests.cs")
    if ($LASTEXITCODE -ne 0) { throw "Portable storage test compilation failed." }
    & $testExecutable (Join-Path $resolvedTestRoot "data")
    if ($LASTEXITCODE -ne 0) { throw "Portable storage integration tests failed." }
}
finally {
    if (Test-Path -LiteralPath $resolvedTestRoot) { Remove-Item -LiteralPath $resolvedTestRoot -Recurse -Force }
}
