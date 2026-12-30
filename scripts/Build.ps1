[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repoRoot 'AetherFlow.sln'
$defaultLib = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AetherFlow/dalamud-lib'
$nativeLib = if ($IsWindows) {
    Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'XIVLauncher/addon/Hooks/dev'
} elseif ($IsMacOS) {
    Join-Path $HOME 'Library/Application Support/XIV on Mac/dalamud/Hooks/dev'
} else {
    Join-Path $HOME '.xlcore/dalamud/Hooks/dev'
}

$buildArgs = @('build', $solution, '-c', $Configuration)
$dalamudHome = [Environment]::GetEnvironmentVariable('DALAMUD_HOME')

if (-not [string]::IsNullOrWhiteSpace($dalamudHome)) {
    if (-not (Test-Path -LiteralPath (Join-Path $dalamudHome 'Dalamud.dll') -PathType Leaf)) {
        throw "DALAMUD_HOME is set to '$dalamudHome', but Dalamud.dll was not found there. Run 'pwsh -File scripts/Get-DalamudLib.ps1' or fix DALAMUD_HOME."
    }
    Write-Host "Using DALAMUD_HOME: $dalamudHome"
}
elseif (Test-Path -LiteralPath (Join-Path $defaultLib 'Dalamud.dll') -PathType Leaf) {
    Write-Host "DALAMUD_HOME not set; using default libraries at $defaultLib"
    $buildArgs += "-p:DALAMUD_HOME=$defaultLib"
}
elseif (Test-Path -LiteralPath (Join-Path $nativeLib 'Dalamud.dll') -PathType Leaf) {
    Write-Host "DALAMUD_HOME not set; using local Dalamud installation at $nativeLib"
}
else {
    throw "Dalamud libraries not found. Checked DALAMUD_HOME, '$defaultLib', and '$nativeLib'. Run 'pwsh -File scripts/Get-DalamudLib.ps1' or set `$env:DALAMUD_HOME."
}

Write-Host "Building $solution ($Configuration)..."
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE."
}

Write-Host 'Build finished.'
