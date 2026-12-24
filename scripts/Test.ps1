[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Filter = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$testProj = Join-Path $repoRoot 'tests/AetherFlow.Tests/AetherFlow.Tests.csproj'

$arguments = @('test', $testProj, '-c', $Configuration)
if ($Filter) {
    $arguments += @('--filter', $Filter)
}

& dotnet @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Tests failed with exit code $LASTEXITCODE."
}

Write-Host 'All tests passed.'
