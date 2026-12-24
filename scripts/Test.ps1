[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Filter = '',

    [switch]$SkipJs
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$testProj = Join-Path $repoRoot 'tests/AetherFlow.Tests/AetherFlow.Tests.csproj'
$webDir = Join-Path $repoRoot 'src/AetherFlow.Plugin/Resources/Web'
$webTestsDir = Join-Path $repoRoot 'tests/web'

$arguments = @('test', $testProj, '-c', $Configuration)
if ($Filter) {
    $arguments += @('--filter', $Filter)
}

Write-Host "Running .NET tests ($Configuration)..."
& dotnet @arguments
if ($LASTEXITCODE -ne 0) {
    throw ".NET tests failed with exit code $LASTEXITCODE."
}

if (-not $SkipJs) {
    $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
    if (-not $nodeCmd) {
        throw 'Node.js is required for web editor checks. Install Node.js or pass -SkipJs.'
    }

    $jsFiles = @(Get-ChildItem -LiteralPath $webDir -Filter '*.js' -File | Sort-Object Name)
    if ($jsFiles.Count -eq 0) {
        throw "No JavaScript files found under $webDir."
    }

    Write-Host "Checking JavaScript syntax ($($jsFiles.Count) file(s))..."
    foreach ($file in $jsFiles) {
        & node --check $file.FullName
        if ($LASTEXITCODE -ne 0) {
            throw "JavaScript syntax check failed for $($file.Name)."
        }
    }

    if (Test-Path -LiteralPath $webTestsDir -PathType Container) {
        $webTests = @(Get-ChildItem -LiteralPath $webTestsDir -Filter '*.test.mjs' -File | Sort-Object Name)
        if ($webTests.Count -gt 0) {
            Write-Host "Running JavaScript tests ($($webTests.Count) suite(s))..."
            $testPaths = @($webTests | ForEach-Object { $_.FullName })
            & node --test @testPaths
            if ($LASTEXITCODE -ne 0) {
                throw "JavaScript tests failed with exit code $LASTEXITCODE."
            }
        }
        else {
            Write-Host "No *.test.mjs files found under $webTestsDir; skipped node --test."
        }
    }
    else {
        Write-Host "Directory $webTestsDir not present; skipped node --test."
    }
}

Write-Host 'All tests passed.'
