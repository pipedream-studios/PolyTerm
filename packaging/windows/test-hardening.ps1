#Requires -Version 5.1
<#
.SYNOPSIS
    Packaging check: the native DLLs we build ourselves have Control Flow Guard and CET (issue #791).

.DESCRIPTION
    Reads the DLLs in a staged or extracted app folder, without loading them. Each one must have:

    - The Control Flow Guard header flag, and a table of the functions that indirect calls may go to. The
      header flag alone protects nothing.
    - Code that uses it. The C runtime brings about 7 checked calls into every DLL, so one whose own code was
      compiled without /guard:cf has only those. The fewest in a protected one was 18 (2026-12-27).
    - The CET flag, which allows shadow stacks.

    OpenSSL's DLLs must have CET but not Control Flow Guard, which ends the process when OpenSSL uses Poly1305.
    The triplet says why.

    A DLL loses these when it isn't built with native/PolyTerm-rdp-shim/triplets/x64-windows.cmake, or when a
    library stops using vcpkg's flags.

    Skips, with a warning, a folder with no RDP shim: native builds are optional for plain local runs.

.PARAMETER AppDir
    The folder holding PolyTerm.exe.
#>
param(
    [Parameter(Mandatory = $true)][string]$AppDir
)

$ErrorActionPreference = "Stop"
$appDirPath = (Get-Item -LiteralPath $AppDir).FullName

if (-not (Test-Path -LiteralPath (Join-Path $appDirPath "polyterm_rdp_shim.dll"))) {
    Write-Host "== Skipping the native hardening check: no polyterm_rdp_shim.dll in $appDirPath ==" -ForegroundColor Yellow
    return
}

# Our shim, and everything vcpkg builds for it.
$dlls = @(
    "polyterm_rdp_shim.dll"
    "freerdp3.dll"
    "freerdp-client3.dll"
    "winpr3.dll"
    "turbojpeg.dll"
    "spng.dll"
    "libz.dll"
    "cjson.dll"
)
$openSslDlls = @(
    "libcrypto-3-x64.dll"
    "libssl-3-x64.dll"
    "legacy.dll"
)

Add-Type -TypeDefinition @"
using System;
using System.IO;

// Just enough of the 64-bit PE format: https://learn.microsoft.com/windows/win32/debug/pe-format
public sealed class PolyTermPeHardening
{
    public bool GuardFlag, Cet;
    public ulong GuardFunctions;
    public int GuardedCalls;

    private readonly byte[] _d;
    private readonly int _sections, _sectionCount;

    public PolyTermPeHardening(string path)
    {
        _d = File.ReadAllBytes(path);
        int pe = (int)U32(0x3C), optional = pe + 24, directories = optional + 112;
        if (U32(pe) != 0x4550 || U16(optional) != 0x20B) throw new InvalidDataException(path + " isn't a 64-bit PE file.");
        _sectionCount = U16(pe + 6);
        _sections = optional + U16(pe + 20);
        ulong imageBase = U64(optional + 24);

        GuardFlag = (U16(optional + 70) & 0x4000) != 0; // IMAGE_DLLCHARACTERISTICS_GUARD_CF

        uint loadConfig = U32(directories + 10 * 8);
        if (loadConfig != 0)
        {
            int c = Offset(loadConfig);
            // IMAGE_GUARD_CF_INSTRUMENTED and IMAGE_GUARD_CF_FUNCTION_TABLE_PRESENT.
            if (U32(c) >= 0x94 && (U32(c + 0x90) & 0x500) == 0x500 && U64(c + 0x80) != 0) GuardFunctions = U64(c + 0x88);
            ulong dispatch = U64(c + 0x78);
            if (dispatch != 0) GuardedCalls = CountCalls((uint)(dispatch - imageBase));
        }

        uint debug = U32(directories + 6 * 8), debugSize = U32(directories + 6 * 8 + 4);
        for (uint i = 0; i < debugSize / 28; i++)
        {
            int e = Offset(debug) + (int)(i * 28);
            // IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS, IMAGE_DLLCHARACTERISTICS_EX_CET_COMPAT.
            if (U32(e + 12) == 20) Cet = (U32((int)U32(e + 24)) & 1) != 0;
        }
    }

    // call [rip+x], where x is the pointer to Windows' function that checks an indirect call and makes it.
    private int CountCalls(uint target)
    {
        int count = 0;
        for (int s = 0; s < _sectionCount; s++)
        {
            int h = _sections + 40 * s;
            if ((U32(h + 36) & 0x20000000) == 0) continue; // IMAGE_SCN_MEM_EXECUTE
            uint rva = U32(h + 12);
            int start = (int)U32(h + 20), end = start + (int)Math.Min(U32(h + 8), U32(h + 16));
            for (int i = start; i + 6 <= end; i++)
                if (_d[i] == 0xFF && _d[i + 1] == 0x15 && rva + (uint)(i - start) + 6 + U32(i + 2) == target) count++;
        }
        return count;
    }

    private int Offset(uint rva)
    {
        for (int s = 0; s < _sectionCount; s++)
        {
            int h = _sections + 40 * s;
            uint va = U32(h + 12);
            if (rva >= va && rva < va + U32(h + 16)) return (int)(rva - va + U32(h + 20));
        }
        throw new InvalidDataException("No section holds the address 0x" + rva.ToString("x"));
    }

    private ushort U16(int o) { return BitConverter.ToUInt16(_d, o); }
    private uint U32(int o) { return BitConverter.ToUInt32(_d, o); }
    private ulong U64(int o) { return BitConverter.ToUInt64(_d, o); }
}
"@

$failed = @()
foreach ($name in $dlls + $openSslDlls) {
    $path = Join-Path $appDirPath $name
    if (-not (Test-Path -LiteralPath $path)) { $failed += "${name}: missing"; continue }

    $dll = New-Object PolyTermPeHardening $path
    Write-Host ("{0,-24} guard flag={1} functions={2} guarded calls={3} CET={4}" -f
        $name, $dll.GuardFlag, $dll.GuardFunctions, $dll.GuardedCalls, $dll.Cet)

    if ($openSslDlls -contains $name) {
        if ($dll.GuardFlag) { $failed += "${name}: linked with /guard:cf, which OpenSSL's assembly doesn't support" }
    } else {
        if (-not $dll.GuardFlag -or $dll.GuardFunctions -eq 0) { $failed += "${name}: not linked with /guard:cf" }
        if ($dll.GuardedCalls -lt 10) { $failed += "${name}: not compiled with /guard:cf" }
    }
    if (-not $dll.Cet) { $failed += "${name}: not linked with /CETCOMPAT" }
}

if ($failed) { throw "Native hardening check failed for ${appDirPath}:`n  $($failed -join "`n  ")" }
Write-Host "Native hardening check passed: $($dlls.Count + $openSslDlls.Count) DLLs."
