<#
.SYNOPSIS
    Builds AetherFlow and links the output into a Dalamud dev plugin folder.
.DESCRIPTION
    Creates a directory junction (Windows) or symlink (Linux/macOS) inside the Dalamud
    dev plugin folder (/xlsettings -> Experimental -> Dev Plugin Locations). Idempotent.
.EXAMPLE
    pwsh -File scripts/Deploy-DevPlugin.ps1 -DevPluginPath "$env:APPDATA\XIVLauncher\devPlugins"
.EXAMPLE
    pwsh -File scripts/Deploy-DevPlugin.ps1 -DevPluginPath "$HOME/.xlcore/devPlugins" -WhatIf
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string]$DevPluginPath,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-NormalizedPath {
    param([string]$Path, [string]$BaseDir)
    if ([string]::IsNullOrWhiteSpace($Path)) { return '' }
    $p = $Path
    if ($p.StartsWith('\\?\UNC\', [StringComparison]::OrdinalIgnoreCase) -or
        $p.StartsWith('\??\UNC\', [StringComparison]::OrdinalIgnoreCase)) {
        $p = '\\' + $p.Substring(8)
    } elseif ($p.StartsWith('\\?\') -or $p.StartsWith('\??\')) {
        $p = $p.Substring(4)
    }
    if (-not [System.IO.Path]::IsPathRooted($p) -and -not [string]::IsNullOrWhiteSpace($BaseDir)) {
        $p = [System.IO.Path]::Combine($BaseDir, $p)
    }
    return [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($p))
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$pluginDir = Join-Path $repoRoot 'src/AetherFlow.Plugin'
$linkPath = Join-Path $DevPluginPath 'AetherFlow'
$expectedOutDir = Join-Path $pluginDir "bin/x64/$Configuration/win-x64"

if (-not (Test-Path -LiteralPath $DevPluginPath -PathType Container)) {
    throw "Dev plugin folder not found: $DevPluginPath. Add it in Dalamud settings under Experimental -> Dev Plugin Locations, or pass the correct path."
}

$shouldBuild = -not $NoBuild
if ($shouldBuild -and -not $PSCmdlet.ShouldProcess($repoRoot, "Build AetherFlow ($Configuration)")) {
    $shouldBuild = $false
}

if ($shouldBuild) {
    $buildScript = Join-Path $PSScriptRoot 'Build.ps1'
    try {
        & $buildScript -Configuration $Configuration
    }
    catch {
        $running = Get-Process -Name 'ffxiv_dx11', 'ffxiv' -ErrorAction SilentlyContinue
        if ($running) {
            Write-Warning 'FFXIV is running and may lock AetherFlow.dll. Unload the plugin or close the game, then run again (or pass -NoBuild to link an existing build).'
        }
        throw
    }
}

$target = $null
$expectedDll = Join-Path $expectedOutDir 'AetherFlow.dll'
if (Test-Path -LiteralPath $expectedDll -PathType Leaf) {
    $target = (Resolve-Path -LiteralPath $expectedOutDir).Path
}
else {
    $binDir = Join-Path $pluginDir 'bin'
    if (Test-Path -LiteralPath $binDir -PathType Container) {
        $dll = Get-ChildItem -LiteralPath $binDir -Recurse -Filter 'AetherFlow.dll' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*$Configuration*" } |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1
        if ($dll) {
            $target = $dll.Directory.FullName
        }
    }
}

if (-not $target) {
    if ($WhatIfPreference) {
        Write-Host "What if: link $linkPath -> $expectedOutDir"
        return
    }
    throw "AetherFlow.dll was not found under $expectedOutDir. Build first or check -Configuration."
}

Write-Host "Plugin output: $target"

$linkParent = (Resolve-Path -LiteralPath $DevPluginPath).Path
$normalizedTarget = Resolve-NormalizedPath -Path $target -BaseDir ''
$linkKind = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
$existing = Get-Item -LiteralPath $linkPath -Force -ErrorAction SilentlyContinue

if ($null -ne $existing) {
    if ($existing.LinkType -notin @('Junction', 'SymbolicLink')) {
        throw "$linkPath already exists and is not a link. Move or remove it, then run this script again."
    }
    $targets = @($existing.Target)
    $rawExisting = if ($targets.Count -gt 0) { [string]$targets[0] } else { '' }
    $normalizedExisting = Resolve-NormalizedPath -Path $rawExisting -BaseDir $linkParent
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (-not [string]::Equals($normalizedExisting, $normalizedTarget, $comparison)) {
        throw "$linkPath points to $rawExisting instead of $target. Remove the existing link and run this script again."
    }
    Write-Host "Dev plugin already linked: $linkPath -> $target"
}
elseif ($PSCmdlet.ShouldProcess($linkPath, "Create $linkKind to $target")) {
    New-Item -ItemType $linkKind -Path $linkPath -Target $target | Out-Null
    Write-Host "Linked $linkPath -> $target ($linkKind)"
}

Write-Host ''
Write-Host 'Reload AetherFlow in Dalamud, then run /af.'
