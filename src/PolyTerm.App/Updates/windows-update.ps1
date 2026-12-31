# Installs an update once PolyTerm has closed, then starts PolyTerm again (issue #691). WindowsUpdateInstaller runs
# this in a hidden Windows PowerShell 5.1, with its values in POLYTERM_UPDATE_ environment variables:
#   PID           the PolyTerm to wait for
#   APP           the PolyTerm.exe to start afterwards
#   DOWNLOAD      the download's folder, which is deleted
#   MSIEXEC, MSIARGUMENTS   for an MSI install
#   CLOSEFIRST    for an MSI install, 1 to close the programs in its folder instead of leaving it to the MSI
#   NEW, OLDNAME  for a portable one: the new version's folder, and what to call the old one meanwhile. Both are
#                 beside PolyTerm's own folder.
# Only cmdlets and PowerShell's own types, no other .NET calls: some managed computers don't allow those.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$app = $env:POLYTERM_UPDATE_APP
$download = $env:POLYTERM_UPDATE_DOWNLOAD
$msiexec = $env:POLYTERM_UPDATE_MSIEXEC
$msiArguments = $env:POLYTERM_UPDATE_MSIARGUMENTS
$closeFirst = $env:POLYTERM_UPDATE_CLOSEFIRST
$new = $env:POLYTERM_UPDATE_NEW
$oldName = $env:POLYTERM_UPDATE_OLDNAME
$polyterm = Get-Process -Id $env:POLYTERM_UPDATE_PID
# The new PolyTerm would pass them on to every shell opened in it.
Remove-Item env:POLYTERM_UPDATE_*
$folder = Split-Path $app
$parent = Split-Path $folder

# PolyTerm closes when it reads this, so nothing may be written after it.
'ready'

# A virus scanner can hold a file for a moment, and a program that was just stopped can take one to go.
function Rename-Folder($path, $name) {
  for ($try = 1; ; $try++) {
    try { Rename-Item -LiteralPath $path -NewName $name; return }
    catch { if ($try -eq 10) { throw } }
    Start-Sleep -Milliseconds 500
  }
}

function Remove-Folder($path) {
  for ($try = 1; $try -le 10 -and (Test-Path -LiteralPath $path); $try++) {
    if ($try -gt 1) { Start-Sleep -Milliseconds 500 }
    Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue
  }
}

try { Wait-Process -InputObject $polyterm -Timeout 120 }
catch {
  # It can also fail because PolyTerm closed just as the wait began (issue #773).
  if (-not $polyterm.HasExited) {
    $waitError = $_
    Remove-Folder $download
    if ($new) { Remove-Folder $new }
    throw $waitError
  }
}

# The user was told about the first; the second is the X server for the sessions that have just ended, and the third runs
# their local shells, and stays while a program in one won't close (issue #884). They'd stop a portable folder being
# renamed or deleted. An MSI closes them itself, but takes half a minute over it (issue #705). One for everyone is left
# to, because the user can still say no to it.
if ($closeFirst -or -not $msiexec) {
  Get-Process -Name polyterm-mcp, vcxsrv, OpenConsole -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith("$folder\", 'OrdinalIgnoreCase') } |
    Stop-Process -Force -ErrorAction SilentlyContinue
}

# What went wrong. FailedUpdate has the words for it.
$failure = $null
if ($msiexec) {
  try {
    $code = (Start-Process -FilePath $msiexec -ArgumentList $msiArguments -Wait -PassThru).ExitCode
    # 1641 and 3010: installed, and some old files go when Windows next restarts.
    if ($code -eq 1602) { $failure = 'declined' }
    elseif ($code -notin 0, 1641, 3010) { $failure = "msi-$code" }
  }
  catch { $failure = 'failed' }
}
else {
  $name = Split-Path $folder -Leaf
  $old = Join-Path $parent $oldName
  try {
    Rename-Folder $folder $oldName
    try { Rename-Folder $new $name }
    catch {
      Rename-Folder $old $name
      $failure = 'failed'
    }
  }
  catch { $failure = 'in-use' }
  # If the old version couldn't be put back either, both are left, so there's still a PolyTerm on the computer.
  if (Test-Path -LiteralPath $folder) { Remove-Folder $(if ($failure) { $new } else { $old }) }
}
Remove-Folder $download

# In its own folder, as from its shortcuts. Start-Process takes brackets in this one for a wildcard, though not in FilePath.
$start = @{ FilePath = $app; WorkingDirectory = [WildcardPattern]::Escape($folder) }
if ($failure) { $start.ArgumentList = "--update-failed=$failure" }
Start-Process @start
