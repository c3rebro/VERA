<#
.SYNOPSIS
    Port check for the installer (install.bat).

.DESCRIPTION
    -Port N       exit code: 0 = free, 1 = used by an installed VERA (a re-install replaces it), 2 = not a usable port, 3 = used by another program.
    -FindFree N   prints the first usable port from N upwards (free, or used by the installed VERA).
    ASP.NET's own default port 5000 is often taken, so the installer starts at 5085.
#>
param([string]$Port = '', [int]$FindFree = 0)

function Get-PortState([string]$Text) {
    if ($Text -notmatch '^\d{1,5}$') { return 2 }
    $number = [int]$Text
    if ($number -lt 1024 -or $number -gt 65535) { return 2 }
    $listener = Get-NetTCPConnection -State Listen -LocalPort $number -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $listener) { return 0 }
    $process = Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue
    if ($process -and $process.ProcessName -eq 'Vera' -and $process.Path -like '*\app\Vera.exe') { return 1 }
    return 3
}

if ($FindFree -gt 0) {
    for ($candidate = $FindFree; $candidate -lt $FindFree + 200 -and $candidate -le 65535; $candidate++) {
        if ((Get-PortState "$candidate") -in 0, 1) { $candidate; exit 0 }
    }
    exit 3
}
exit (Get-PortState $Port)
