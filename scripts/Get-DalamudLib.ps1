[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Destination = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AetherFlow/dalamud-lib'),
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$url = 'https://goatcorp.github.io/dalamud-distrib/latest.zip'

if ((Test-Path -LiteralPath $Destination) -and -not $Force) {
    Write-Host "Libraries already exist at $Destination"
    Write-Host "Set `$env:DALAMUD_HOME = '$Destination'"
    return
}

if (-not $PSCmdlet.ShouldProcess($Destination, "Download Dalamud libraries from $url")) {
    return
}

$temp = Join-Path ([System.IO.Path]::GetTempPath()) "dalamud-lib-$([guid]::NewGuid().ToString('N')).zip"

try {
    Write-Host "Downloading Dalamud libraries..."
    Invoke-WebRequest -Uri $url -OutFile $temp -UseBasicParsing

    if (Test-Path -LiteralPath $Destination) {
        Remove-Item -LiteralPath $Destination -Recurse -Force
    }

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Expand-Archive -LiteralPath $temp -DestinationPath $Destination -Force

    if (-not (Test-Path -LiteralPath (Join-Path $Destination 'Dalamud.dll'))) {
        throw "Dalamud.dll was not found after extracting to $Destination."
    }

    Write-Host "Extracted to $Destination"
    Write-Host "Set `$env:DALAMUD_HOME = '$Destination'"
}
finally {
    if (Test-Path -LiteralPath $temp) {
        Remove-Item -LiteralPath $temp -Force
    }
}
