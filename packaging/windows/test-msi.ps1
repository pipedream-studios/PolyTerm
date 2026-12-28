#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Validates the MSI, then really installs, upgrades and uninstalls it, for everyone and for just the current user
    (issue #715).

.DESCRIPTION
    For a throwaway computer, such as a CI runner: it changes what's installed. It refuses to run where PolyTerm is
    installed already.

    It runs as an administrator, so it can't show that "just me" does without one, and it doesn't see the screens.
    Check those by hand (docs/releasing.md).

.PARAMETER Msi
    The MSI to test.

.PARAMETER OlderMsi
    One with a lower version number, to upgrade from.

.PARAMETER Version
    The version that Msi installs.
#>
param(
    [Parameter(Mandatory = $true)][string]$Msi,
    [Parameter(Mandatory = $true)][string]$OlderMsi,
    [Parameter(Mandatory = $true)][string]$Version
)

$ErrorActionPreference = "Stop"

$kinds = @(
    @{
        Name = "everyone"; Hive = "HKLM"; Products = "HKLM:\Software\Classes\Installer\Products"; Options = ""
        Folder = "$env:ProgramFiles\PolyTerm"
        Shortcuts = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\PolyTerm\PolyTerm.lnk", "$env:PUBLIC\Desktop\PolyTerm.lnk"
    },
    @{
        Name = "just me"; Hive = "HKCU"; Products = "HKCU:\Software\Microsoft\Installer\Products"; Options = " MSIINSTALLPERUSER=1"
        Folder = "$env:LOCALAPPDATA\Programs\PolyTerm"
        Shortcuts = "$([Environment]::GetFolderPath('Programs'))\PolyTerm\PolyTerm.lnk", "$([Environment]::GetFolderPath('Desktop'))\PolyTerm.lnk"
    }
)

# The versions of PolyTerm installed for these people. From Windows Installer's own records, because the list of
# installed apps has both kinds under HKLM.
function Get-Installed([hashtable]$Kind) {
    Get-ItemProperty "$($Kind.Products)\*" -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties["ProductName"] -and $_.ProductName -eq "PolyTerm" } |
        ForEach-Object { "$($_.Version -shr 24).$(($_.Version -shr 16) -band 0xFF).$($_.Version -band 0xFFFF)" }
}

function Invoke-Msiexec([string]$Arguments) {
    $log = Join-Path ([IO.Path]::GetTempPath()) "polyterm-test-msi.log"
    Write-Host "   msiexec $Arguments"
    $process = Start-Process msiexec.exe -ArgumentList "$Arguments /l*v `"$log`"" -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        Get-Content $log -Tail 60 | Write-Host
        throw "msiexec exited with $($process.ExitCode)."
    }
}

function Assert-Installed([hashtable]$Kind, [string]$ExpectedVersion) {
    $installed = @(Get-Installed $Kind)
    if ($installed.Count -ne 1 -or $installed[0] -ne $ExpectedVersion) {
        throw "Expected one PolyTerm $ExpectedVersion for $($Kind.Name), found: $($installed -join ', ')"
    }
    $record = (Get-ItemProperty "$($Kind.Hive):\Software\PolyTerm" -ErrorAction SilentlyContinue).InstallFolder
    if ($record -ne "$($Kind.Folder)\") { throw "The recorded folder for $($Kind.Name) is '$record'." }
    foreach ($file in @("$($Kind.Folder)\PolyTerm.exe", "$($Kind.Folder)\mcp\polyterm-mcp.exe") + $Kind.Shortcuts) {
        if (-not (Test-Path -LiteralPath $file)) { throw "Missing for $($Kind.Name): $file" }
    }
    Write-Host "   $ExpectedVersion is installed for $($Kind.Name)" -ForegroundColor Green
}

function Assert-NotInstalled([hashtable]$Kind) {
    if (@(Get-Installed $Kind).Count -ne 0) { throw "PolyTerm is still installed for $($Kind.Name)." }
    $record = Get-ItemProperty "$($Kind.Hive):\Software\PolyTerm" -ErrorAction SilentlyContinue
    if ($record -and $record.PSObject.Properties["InstallFolder"]) { throw "The record for $($Kind.Name) is still there." }
    foreach ($path in @($Kind.Folder) + $Kind.Shortcuts) {
        if (Test-Path -LiteralPath $path) { throw "Left behind for $($Kind.Name): $path" }
    }
    Write-Host "   not installed for $($Kind.Name)" -ForegroundColor Green
}

# The updater's own options (WindowsUpdateInstaller.MsiValues), with nothing on the screen.
function Update([hashtable]$Kind) {
    Invoke-Msiexec "/i `"$Msi`" /quiet MSIRMSHUTDOWN=1 REBOOT=ReallySuppress INSTALLFOLDER=`"$($Kind.Folder)`"$($Kind.Options)"
}

foreach ($kind in $kinds) { Assert-NotInstalled $kind }

Write-Host "== Validating the MSI =="
& "$PSScriptRoot/wix.ps1" msi validate (Resolve-Path -LiteralPath $Msi).ProviderPath
if ($LASTEXITCODE -ne 0) { throw "wix msi validate failed." }

foreach ($i in 0, 1) {
    $kind = $kinds[$i]; $other = $kinds[1 - $i]
    Write-Host "== Installing, upgrading and uninstalling for $($kind.Name) =="
    Invoke-Msiexec "/i `"$OlderMsi`" /quiet /norestart$($kind.Options)"
    Assert-Installed $kind "0.0.1"
    Update $kind
    Assert-Installed $kind $Version
    Assert-NotInstalled $other
    Invoke-Msiexec "/x `"$Msi`" /quiet /norestart"
    Assert-NotInstalled $kind
}

Write-Host "== Both kinds side by side, then without the one for everyone =="
$everyone, $me = $kinds
Invoke-Msiexec "/i `"$OlderMsi`" /quiet /norestart"
Update $me
Assert-Installed $everyone "0.0.1"
Assert-Installed $me $Version
Invoke-Msiexec "/x `"$OlderMsi`" /quiet /norestart"
Assert-NotInstalled $everyone
Assert-Installed $me $Version
Invoke-Msiexec "/x `"$Msi`" /quiet /norestart"
Assert-NotInstalled $me
Write-Host "== The MSI installs, upgrades and uninstalls =="
