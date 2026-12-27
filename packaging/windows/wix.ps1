#Requires -Version 5.1
<#
.SYNOPSIS
    Runs the WiX version pinned in .config/dotnet-tools.json, with the arguments given (issue #788).

.DESCRIPTION
    `dotnet tool run` only finds that file from inside the repository, so this runs WiX in the repository's root,
    whatever folder the caller is in. Give it absolute paths. It ignores a WiX installed with `--global`.

    `dotnet tool restore` has to have run first. build-msi.ps1 does that.

.EXAMPLE
    ./wix.ps1 --version
#>
Push-Location "$PSScriptRoot/../.."
try { dotnet tool run wix '--' @args }
finally { Pop-Location }
