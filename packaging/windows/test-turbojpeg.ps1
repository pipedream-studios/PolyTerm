#Requires -Version 5.1
<#
.SYNOPSIS
    Packaging smoke test: the packaged turbojpeg.dll loads from the app folder and initializes a
    decompressor instance (issue #371).

.DESCRIPTION
    Loads turbojpeg.dll from a staged or extracted app folder in a process of its own, calls
    tjInitDecompress() and tjDestroy(), and verifies that the module loaded in-process is that
    folder's copy rather than one found elsewhere on PATH. Also confirms the libjpeg-turbo licence
    notice shipped under licenses\.

    Skips, with a warning, a folder with neither turbojpeg.dll nor the RDP shim: native builds are
    optional for plain local runs. Both come from the same vcpkg manifest, so a folder with the shim
    but no turbojpeg.dll fails.

.PARAMETER AppDir
    The folder holding PolyTerm.exe.
#>
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    # Set by the script itself for the second process, which is the one that loads the DLL.
    [switch]$InProcess
)

$ErrorActionPreference = "Stop"
$appDirPath = (Get-Item -LiteralPath $AppDir).FullName
$dll = Join-Path $appDirPath "turbojpeg.dll"

$license = Join-Path $appDirPath "licenses\libjpeg-turbo-LICENSE.txt"
if (-not (Test-Path -LiteralPath $license)) {
    throw "libjpeg-turbo licence notice not found at $license."
}

if (-not (Test-Path -LiteralPath $dll)) {
    if (Test-Path -LiteralPath (Join-Path $appDirPath "polyterm_rdp_shim.dll")) {
        throw "The RDP shim is in $appDirPath, but turbojpeg.dll is missing."
    }
    Write-Host "== Skipping the TurboJPEG check: no turbojpeg.dll in $appDirPath ==" -ForegroundColor Yellow
    return
}

if (-not $InProcess) {
    # A separate process, so that nothing here is left holding the package's DLL open.
    $hostExe = (Get-Process -Id $PID).Path
    & $hostExe -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -AppDir $appDirPath -InProcess
    if ($LASTEXITCODE -ne 0) { throw "TurboJPEG check failed for $appDirPath." }
    return
}

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class PolyTermTurboJpeg
{
    [DllImport(@"$dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjInitDecompress")]
    public static extern IntPtr InitDecompress();

    [DllImport(@"$dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjDestroy")]
    public static extern int Destroy(IntPtr handle);
}
"@

$handle = [PolyTermTurboJpeg]::InitDecompress()
if ($handle -eq [IntPtr]::Zero) {
    Write-Host "tjInitDecompress() returned NULL from $dll."
    exit 1
}

$rc = [PolyTermTurboJpeg]::Destroy($handle)
if ($rc -ne 0) {
    Write-Host "tjDestroy() returned $rc from $dll."
    exit 1
}

$loaded = @((Get-Process -Id $PID).Modules | Where-Object { $_.ModuleName -eq "turbojpeg.dll" } |
    ForEach-Object { $_.FileName })
$files = New-Object -ComObject Scripting.FileSystemObject
if ($loaded.Count -ne 1 -or
    $files.GetFile($loaded[0]).ShortPath -ne $files.GetFile($dll).ShortPath) {
    Write-Host "Expected TurboJPEG to load $dll, but it loaded: $($loaded -join ', ')"
    exit 1
}

Write-Host "TurboJPEG check passed: tjInitDecompress/tjDestroy succeeded from $($loaded[0])."
exit 0
