#Requires -Version 5.1
<#
.SYNOPSIS
    Builds a PolyTerm.msi installer (M5 packaging) using the WiX Toolset v5+ CLI.

.DESCRIPTION
    Publishes PolyTerm.App and PolyTerm.Cli self-contained (win-x64) into a staging folder (same
    App-root / cli-subfolder layout as build-portable-zip.ps1, for the same reason: PolyTerm.exe and
    polyterm.exe collide on Windows' case-insensitive filesystem if published together), then runs
    `wix build` against packaging/windows/msi/PolyTerm.wxs, which harvests every published file via a
    glob (no per-file list to maintain).

    WiX needs no installing: this restores the version pinned in .config/dotnet-tools.json and runs it through
    wix.ps1, so a WiX installed with `--global` isn't used (issue #788). To try another version, change that file.

    WiX Toolset v7's "Open Source Maintenance Fee" EULA (https://wixtoolset.org/osmf/ - $10/month,
    waived for anyone earning under $10,000/year from the software) is accepted here via
    `wix eula accept wix7` - a one-time, persistent acceptance (writes a marker under the invoking
    user's profile), not a per-build flag (`--acceptEula` alone, without a value, is NOT how this
    works despite the name suggesting a switch - confirmed by running it: WIX0251 "expected to be
    followed by a value"; the real mechanism is the `eula accept <eulaId>` subcommand). Deliberate,
    explicit, and reviewed with the user before being added here (2026-07-09); not a default anyone
    should assume is fine to copy into a different project without the same conversation.

.PARAMETER RuntimeIdentifier
    .NET RID to publish for - win-x64 or win-arm64. Default win-x64.

.PARAMETER SmokeTest
    After building the MSI, extracts it with msiexec's /a (administrative install - unpacks the MSI's
    contents to a folder without touching the real system: no registry writes, no Start Menu/Desktop
    shortcuts, no Program Files entry) and confirms PolyTerm.exe is present. Actually launching it to
    confirm it runs is only possible when RuntimeIdentifier matches this machine's own architecture
    (Windows can't run an arm64 binary on x64 hardware, only the reverse via emulation) - a mismatched
    RID confirms the extracted exe exists but skips the launch step, with a clear note. This is also
    deliberately NOT a real install/uninstall cycle, which would modify this machine's actual installed
    state - that's -InstallTest.

.PARAMETER InstallTest
    Also validates the MSI, then really installs, upgrades and uninstalls it, for everyone and for just the
    current user (test-msi.ps1). Only for a throwaway computer, such as a CI runner, and as an administrator.

.EXAMPLE
    ./build-msi.ps1 -SmokeTest
    ./build-msi.ps1 -RuntimeIdentifier win-arm64
#>
param(
    [string]$RuntimeIdentifier = "win-x64",
    [switch]$SmokeTest,
    [switch]$InstallTest
)

$ErrorActionPreference = "Stop"
$wixArch = switch ($RuntimeIdentifier) {
    "win-x64"   { "x64" }
    "win-arm64" { "arm64" }
    default     { throw "Unsupported RuntimeIdentifier '$RuntimeIdentifier' - expected win-x64 or win-arm64." }
}
$repoRoot = Resolve-Path "$PSScriptRoot/../.."
$stageDir = Join-Path $PSScriptRoot "msi-stage-$RuntimeIdentifier"
$cliDir = Join-Path $stageDir "cli"
$mcpDir = Join-Path $stageDir "mcp"
$outDir = Join-Path $PSScriptRoot "publish/msi"

$wix = Join-Path $PSScriptRoot "wix.ps1"
$toolManifest = Join-Path $repoRoot ".config/dotnet-tools.json"
$wixVersion = (Get-Content $toolManifest -Raw | ConvertFrom-Json).tools.wix.version
# Each major version of WiX has its own EULA. This stops an update PR until somebody has decided on the new one.
if ($wixVersion -notlike "7.*") {
    throw "$toolManifest has WiX $wixVersion, but only WiX 7's EULA has been agreed to. Read the new version's terms before changing this check and the 'wix eula accept' below."
}

Write-Host "== Restoring WiX $wixVersion =="
dotnet tool restore --tool-manifest $toolManifest
if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore failed." }

Write-Host "== Accepting the WiX Toolset OSMF EULA (wix7) - see this script's own doc comment =="
& $wix eula accept wix7
if ($LASTEXITCODE -ne 0) { throw "wix eula accept failed." }

Write-Host "== Reading version from Directory.Build.props =="
$version = dotnet msbuild "$repoRoot/src/PolyTerm.App/PolyTerm.App.csproj" -getProperty:Version -nologo
# MSI ProductVersion must be a plain N.N.N(.N) - no prerelease/metadata suffix like InformationalVersion has.
Write-Host "Version: $version"

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
New-Item -ItemType Directory -Path $cliDir -Force | Out-Null
New-Item -ItemType Directory -Path $mcpDir -Force | Out-Null
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

Write-Host "== Publishing PolyTerm.App ($RuntimeIdentifier, self-contained) =="
dotnet publish "$repoRoot/src/PolyTerm.App/PolyTerm.App.csproj" `
    -c Release -r $RuntimeIdentifier --self-contained true `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "PolyTerm.App publish failed." }

Write-Host "== Publishing PolyTerm.Cli ($RuntimeIdentifier, self-contained) into cli/ =="
dotnet publish "$repoRoot/src/PolyTerm.Cli/PolyTerm.Cli.csproj" `
    -c Release -r $RuntimeIdentifier --self-contained true `
    -o $cliDir
if ($LASTEXITCODE -ne 0) { throw "PolyTerm.Cli publish failed." }

Write-Host "== Publishing PolyTerm.Mcp ($RuntimeIdentifier, self-contained) into mcp/ =="
dotnet publish "$repoRoot/src/PolyTerm.Mcp/PolyTerm.Mcp.csproj" `
    -c Release -r $RuntimeIdentifier --self-contained true `
    -o $mcpDir
if ($LASTEXITCODE -ne 0) { throw "PolyTerm.Mcp publish failed." }

# .pdb files aren't useful in a shipped installer and just bloat it - strip them from the staged
# copy only (never touch the real publish/bin output the rest of the build relies on).
Get-ChildItem -Path $stageDir -Filter "*.pdb" -Recurse | Remove-Item -Force

# WiX's own screens (issue #715). The extension has to be the same version as the CLI.
Write-Host "== Adding WixToolset.UI.wixext $wixVersion, for WiX $(& $wix --version) =="
& $wix extension add --global "WixToolset.UI.wixext/$wixVersion"
if ($LASTEXITCODE -ne 0) { throw "wix extension add failed." }

Write-Host "== Drawing the installer's artwork from app.ico =="
$iconPath = Join-Path $repoRoot "src/PolyTerm.App/Assets/app.ico"
$workDir = "$stageDir-work"
if (Test-Path $workDir) { Remove-Item $workDir -Recurse -Force }
New-Item -ItemType Directory -Path $workDir -Force | Out-Null
Add-Type -AssemblyName System.Drawing
# The icon's largest image, 256 pixels wide, which its last directory entry points at. Every image in it is a PNG.
# Icon.ToBitmap can't read those in Windows PowerShell.
$icon = [IO.File]::ReadAllBytes($iconPath)
$entry = 6 + 16 * ([BitConverter]::ToUInt16($icon, 4) - 1)
$png = New-Object IO.MemoryStream $icon, ([BitConverter]::ToInt32($icon, $entry + 12)), ([BitConverter]::ToInt32($icon, $entry + 8))
# The sizes are WiX's. The text goes on the white part, in black.
function New-Artwork([string]$Name, [int]$Width, [int]$Height, [int]$BandWidth, [int]$IconX, [int]$IconY, [int]$IconSize) {
    $bitmap = New-Object System.Drawing.Bitmap $Width, $Height, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $image = [System.Drawing.Image]::FromStream($png)
    $band = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0xE9, 0xEC, 0xF0))
    try {
        $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.Clear([System.Drawing.Color]::White)
        $graphics.FillRectangle($band, 0, 0, $BandWidth, $Height)
        $graphics.DrawImage($image, $IconX, $IconY, $IconSize, $IconSize)
        $bitmap.Save((Join-Path $workDir $Name), [System.Drawing.Imaging.ImageFormat]::Bmp)
    }
    finally { $band, $image, $graphics, $bitmap | ForEach-Object { $_.Dispose() } }
}
New-Artwork "banner.bmp" -Width 493 -Height 58 -BandWidth 0 -IconX 440 -IconY 8 -IconSize 42
New-Artwork "dialog.bmp" -Width 493 -Height 312 -BandWidth 164 -IconX 34 -IconY 40 -IconSize 96

function Build-Msi([string]$ProductVersion, [string]$Path, [string]$Compression) {
    Write-Host "== Building $Path with wix =="
    & $wix build "$PSScriptRoot/msi/PolyTerm.wxs" "$PSScriptRoot/msi/ScopeDlg.wxs" `
        -ext "WixToolset.UI.wixext/$wixVersion" `
        -d "ProductVersion=$ProductVersion" `
        -d "PublishDir=$stageDir" `
        -d "IconPath=$iconPath" `
        -d "ArtDir=$workDir" `
        -defaultcompressionlevel $Compression `
        -arch $wixArch `
        -o $Path
    if ($LASTEXITCODE -ne 0) { throw "wix build failed." }
}

$msiPath = Join-Path $outDir "PolyTerm-$version-$RuntimeIdentifier.msi"
Build-Msi $version $msiPath "medium"

if ($InstallTest) {
    # The same files under an older version number, to upgrade from.
    $olderMsi = Join-Path $workDir "older.msi"
    Build-Msi "0.0.1" $olderMsi "none"
    & "$PSScriptRoot/test-msi.ps1" -Msi $msiPath -OlderMsi $olderMsi -Version $version
}

if ($SmokeTest) {
    Write-Host "== Smoke-testing via administrative extract (msiexec /a - no real install) =="
    $extractDir = Join-Path $outDir "extract-test-$RuntimeIdentifier"
    if (Test-Path $extractDir) { Remove-Item $extractDir -Recurse -Force }
    New-Item -ItemType Directory -Path $extractDir -Force | Out-Null

    $msiArgs = @("/a", "`"$msiPath`"", "/qn", "TARGETDIR=`"$extractDir`"")
    $proc = Start-Process -FilePath "msiexec.exe" -ArgumentList $msiArgs -Wait -PassThru
    if ($proc.ExitCode -ne 0) { throw "msiexec /a extraction failed with exit code $($proc.ExitCode)." }

    $extractedExe = Get-ChildItem -Path $extractDir -Filter "PolyTerm.exe" -Recurse | Select-Object -First 1
    if (-not $extractedExe) { throw "PolyTerm.exe not found anywhere under the extracted MSI contents." }
    Write-Host "Found extracted PolyTerm.exe at: $($extractedExe.FullName)"
    $extractedMcp = Get-ChildItem -Path $extractDir -Filter "polyterm-mcp.exe" -Recurse | Select-Object -First 1
    if (-not $extractedMcp) { throw "polyterm-mcp.exe not found anywhere under the extracted MSI contents." }
    Write-Host "Found extracted polyterm-mcp.exe at: $($extractedMcp.FullName)"

    # Actually launching only makes sense when this RID matches this machine's own architecture -
    # Windows can't run an arm64 binary on x64 hardware (only the reverse, via emulation).
    $hostArch = if ([Environment]::Is64BitOperatingSystem) {
        [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    } else { "x86" }
    if ($wixArch -ne $hostArch) {
        Write-Host "== Skipping launch-based verification: this MSI targets '$wixArch' but this machine is '$hostArch' ==" -ForegroundColor Yellow
        Write-Host "Confirmed the extracted PolyTerm.exe exists; cannot confirm it actually runs without matching hardware." -ForegroundColor Yellow
        $sizeMb = [math]::Round((Get-Item $msiPath).Length / 1MB, 1)
        Write-Host "== Done: $msiPath ($sizeMb MB) =="
        return
    }

    $runProc = Start-Process -FilePath $extractedExe.FullName -PassThru
    Start-Sleep -Seconds 4
    if ($runProc.HasExited) {
        throw "Extracted PolyTerm.exe exited early (code $($runProc.ExitCode))."
    }
    Write-Host "Extracted PolyTerm.exe is running (PID $($runProc.Id)) - looks healthy. Stopping it."
    Stop-Process -Id $runProc.Id -Force

    Write-Host "== Smoke-testing the extracted RDP shim's MD4 and RC4 =="
    & "$PSScriptRoot/test-rdp-legacy-crypto.ps1" -AppDir $extractedExe.DirectoryName

    Write-Host "== Smoke-testing the extracted TurboJPEG library =="
    & "$PSScriptRoot/test-turbojpeg.ps1" -AppDir $extractedExe.DirectoryName

    Write-Host "== Checking the extracted native DLLs for Control Flow Guard and CET =="
    & "$PSScriptRoot/test-hardening.ps1" -AppDir $extractedExe.DirectoryName

    if (-not $InstallTest) {
        Write-Host "NOTE: this proves the MSI's files are right and that PolyTerm starts. It didn't install anything:" -ForegroundColor Yellow
        Write-Host "-InstallTest does that, on a throwaway computer." -ForegroundColor Yellow
    }
}

$sizeMb = [math]::Round((Get-Item $msiPath).Length / 1MB, 1)
Write-Host "== Done: $msiPath ($sizeMb MB) =="
