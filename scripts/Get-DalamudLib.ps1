[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Destination = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AetherFlow/dalamud-lib'),
    [string]$Url = 'https://goatcorp.github.io/dalamud-distrib/latest.zip',
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$fullDest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination).TrimEnd(
    [System.IO.Path]::DirectorySeparatorChar,
    [System.IO.Path]::AltDirectorySeparatorChar
)
$destDll = Join-Path $fullDest 'Dalamud.dll'

if ((Test-Path -LiteralPath $destDll -PathType Leaf) -and -not $Force) {
    $existingVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($destDll).FileVersion
    if ([string]::IsNullOrWhiteSpace($existingVer)) { $existingVer = 'unknown' }
    Write-Host "Libraries already exist at $fullDest (Dalamud.dll $existingVer)"
    Write-Host "Set `$env:DALAMUD_HOME = '$fullDest'"
    return
}

if (-not $PSCmdlet.ShouldProcess($fullDest, "Download Dalamud libraries from $Url")) {
    return
}

$parentDir = Split-Path -Parent $fullDest
if (-not [string]::IsNullOrWhiteSpace($parentDir) -and -not (Test-Path -LiteralPath $parentDir -PathType Container)) {
    New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
}

$nonce = [guid]::NewGuid().ToString('N')
$tempZip = Join-Path ([System.IO.Path]::GetTempPath()) "dalamud-lib-$nonce.zip"
$stagingDir = Join-Path $parentDir ".dalamud-lib-staging-$nonce"
$backupDir = Join-Path $parentDir ".dalamud-lib-backup-$nonce"

try {
    $maxAttempts = 3
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        try {
            Write-Host "Downloading Dalamud libraries (attempt $attempt/$maxAttempts) from $Url..."
            Invoke-WebRequest -Uri $Url -OutFile $tempZip -UseBasicParsing
            break
        }
        catch {
            if ($attempt -ge $maxAttempts) {
                throw "Failed to download Dalamud libraries after $maxAttempts attempts: $($_.Exception.Message)"
            }
            $delaySec = $attempt * 2
            Write-Warning "Download attempt $attempt failed ($($_.Exception.Message)). Retrying in ${delaySec}s..."
            Start-Sleep -Seconds $delaySec
        }
    }

    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
    Expand-Archive -LiteralPath $tempZip -DestinationPath $stagingDir -Force

    $stagedDll = Join-Path $stagingDir 'Dalamud.dll'
    if (-not (Test-Path -LiteralPath $stagedDll -PathType Leaf)) {
        throw "Dalamud.dll was not found after extracting archive from $Url."
    }

    $movedPrior = $false
    if (Test-Path -LiteralPath $fullDest) {
        Move-Item -LiteralPath $fullDest -Destination $backupDir
        $movedPrior = $true
    }
    try {
        Move-Item -LiteralPath $stagingDir -Destination $fullDest
    }
    catch {
        if ($movedPrior -and (Test-Path -LiteralPath $backupDir) -and -not (Test-Path -LiteralPath $fullDest)) {
            Move-Item -LiteralPath $backupDir -Destination $fullDest -ErrorAction SilentlyContinue
        }
        throw
    }

    if ($movedPrior -and (Test-Path -LiteralPath $backupDir)) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    $extractedVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($destDll).FileVersion
    if ([string]::IsNullOrWhiteSpace($extractedVer)) { $extractedVer = 'unknown' }
    Write-Host "Extracted to $fullDest (Dalamud.dll $extractedVer)"
    Write-Host "Set `$env:DALAMUD_HOME = '$fullDest'"
}
finally {
    if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue }
    if (Test-Path -LiteralPath $stagingDir) { Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue }
}
