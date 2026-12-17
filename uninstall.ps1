<#
.SYNOPSIS
    Removes the installed VERA: stops it, removes the shortcuts and the installed program.

.DESCRIPTION
    Your data is NOT touched: the database, reports, backups, logs and your own config files stay in the data folder
    (%LOCALAPPDATA%\VERA by default). Delete that folder yourself if you want everything gone.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'VERA\app')
)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $InstallDir 'Vera.exe'

Get-Process -Name Vera -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq $exe) } | ForEach-Object {
    Write-Host "Stopping the running copy (process $($_.Id))..."
    $_.Kill(); $_.WaitForExit(15000) | Out-Null
}

foreach ($file in @((Join-Path ([Environment]::GetFolderPath('Startup')) 'VERA.lnk'),
                    (Join-Path ([Environment]::GetFolderPath('Programs')) 'VERA.url'))) {
    if (Test-Path $file) { Remove-Item $file -Force; Write-Host "Removed $file" }
}

if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force; Write-Host "Removed $InstallDir" }
Write-Host 'Done. Your database, reports, backups, logs and config files were left in place.'
