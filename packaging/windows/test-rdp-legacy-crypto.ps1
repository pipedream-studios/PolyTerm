#Requires -Version 5.1
<#
.SYNOPSIS
    Packaging smoke test: the packaged RDP shim can use MD4 and RC4, from the packaged legacy.dll
    (issue #425).

.DESCRIPTION
    Loads polyterm_rdp_shim.dll from a staged or extracted app folder in a process of its own, asks it
    whether FreeRDP can use MD4 and RC4, then checks that the legacy.dll OpenSSL loaded is that
    folder's. The second check matters: a machine with its own OpenSSL (GitHub's Windows runners have
    one) can supply a legacy.dll from elsewhere and hide a broken package.

    Skips, with a warning, a folder with no RDP shim: the shim is optional in a local build.

.PARAMETER AppDir
    The folder holding PolyTerm.exe.
#>
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    # Set by the script itself for the second process, which is the one that loads the DLLs.
    [switch]$InProcess
)

$ErrorActionPreference = "Stop"
$appDirPath = (Get-Item -LiteralPath $AppDir).FullName
$shim = Join-Path $appDirPath "polyterm_rdp_shim.dll"

if (-not (Test-Path -LiteralPath $shim)) {
    Write-Host "== Skipping the RDP crypto check: no polyterm_rdp_shim.dll in $appDirPath ==" -ForegroundColor Yellow
    return
}

if (-not $InProcess) {
    # A separate process, so that nothing here is left holding the package's DLLs open.
    $hostExe = (Get-Process -Id $PID).Path
    & $hostExe -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -AppDir $appDirPath -InProcess
    if ($LASTEXITCODE -ne 0) { throw "RDP crypto check failed for $appDirPath." }
    return
}

# Only what the package itself does may decide the result.
Remove-Item Env:OPENSSL_MODULES -ErrorAction SilentlyContinue

Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;

public static class PolyTermRdpShim
{
    [DllImport(@"$shim", CallingConvention = CallingConvention.Cdecl)]
    public static extern int prdp_legacy_crypto_available();
}
"@

if ([PolyTermRdpShim]::prdp_legacy_crypto_available() -ne 1) {
    Write-Host "FreeRDP can't use MD4 and RC4 from the package in $appDirPath."
    exit 1
}

$expected = Join-Path $appDirPath "legacy.dll"
$loaded = @((Get-Process -Id $PID).Modules | Where-Object { $_.ModuleName -eq "legacy.dll" } |
    ForEach-Object { $_.FileName })
# Compared in short (8.3) form: that's what OpenSSL is given, and so what Windows reports, when the
# folder's name doesn't fit the ANSI code page.
$files = New-Object -ComObject Scripting.FileSystemObject
if ($loaded.Count -ne 1 -or
    $files.GetFile($loaded[0]).ShortPath -ne $files.GetFile($expected).ShortPath) {
    Write-Host "Expected OpenSSL to load $expected, but it loaded: $($loaded -join ', ')"
    exit 1
}

Write-Host "RDP crypto check passed: MD4 and RC4 work, from $($loaded[0])."
exit 0
