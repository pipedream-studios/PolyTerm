#Requires -Version 5.1
<#
.SYNOPSIS
    Moves a vcpkg clone to the commit that native/PolyTerm-rdp-shim/vcpkg.json pins (issue #759).

.DESCRIPTION
    The pinned builtin-baseline can be newer than the vcpkg copy on GitHub's Windows runners, which
    then can't find the pinned versions. Checking out the baseline itself also pins vcpkg's own CMake
    scripts, as packaging/macos/build-native-shims.sh does.

    Run it before configuring the shim with CMake. It changes the clone, so point it only at one that
    is there for these builds.

.PARAMETER VcpkgRoot
    The vcpkg clone. Defaults to the one on GitHub's runners.
#>
param(
    [string]$VcpkgRoot = $env:VCPKG_INSTALLATION_ROOT
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($VcpkgRoot) -or -not (Test-Path -LiteralPath (Join-Path $VcpkgRoot ".git"))) {
    throw "No vcpkg clone at '$VcpkgRoot'."
}

$manifest = Join-Path $PSScriptRoot "..\..\native\PolyTerm-rdp-shim\vcpkg.json"
$baseline = (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).'builtin-baseline'
if ($baseline -notmatch '^[0-9a-f]{40}$') { throw "No builtin-baseline commit in $manifest." }

Write-Host "== Checking out vcpkg $baseline in $VcpkgRoot =="
git -C $VcpkgRoot fetch --quiet origin $baseline
if ($LASTEXITCODE -ne 0) { throw "Couldn't fetch vcpkg commit $baseline." }
git -C $VcpkgRoot -c advice.detachedHead=false checkout --quiet --force --detach $baseline
if ($LASTEXITCODE -ne 0) { throw "Couldn't check out vcpkg commit $baseline." }

# Each commit pins its own version of the vcpkg tool.
& (Join-Path $VcpkgRoot "bootstrap-vcpkg.bat") -disableMetrics
if ($LASTEXITCODE -ne 0) { throw "Couldn't bootstrap vcpkg." }
