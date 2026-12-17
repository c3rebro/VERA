<#
.SYNOPSIS
    Installs VERA for the current Windows user and makes it start with Windows.

.DESCRIPTION
    Usually started through install.bat, which asks for the port first.

    - Publishes the program to a folder next to your data (default: %LOCALAPPDATA%\VERA\app).
    - Writes the settings of the installed copy: the "Outlook" settings (appsettings.Outlook.json, or its template) merged into appsettings.json,
      plus its own port, so it never collides with a Visual Studio session. Both use the same database; only one of them does the scheduled work.
    - Seeds your own profile and category files into the data folder if you have them next to the code and the data folder has none yet.
    - Puts a shortcut into your Startup folder (starts hidden when you log in) and a "VERA" entry into the Start menu.
    - Starts it now.

    Why not a Windows service? A service runs in a separate session and cannot reach the Outlook that you are logged on with, which VERA needs.
    This starts a normal hidden program in YOUR session instead. No administrator rights are needed.
    Run it again after a code change: it stops the running copy, publishes, and starts the new one.
    Needs the .NET SDK. Remove with uninstall.ps1 (or uninstall.bat).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\install.ps1 -Port 5085
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'VERA\app'),
    [ValidateRange(1024, 65535)][int]$Port = 5085,
    [switch]$NoAutostart,   # no Startup shortcut
    [switch]$NoShortcuts,   # neither Startup nor Start menu entries (used for tests)
    [switch]$NoStart        # install, but do not start it now
)
$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'Vera\Vera.csproj'
if (-not (Test-Path $project)) { throw "Cannot find $project. Run this script from the folder it lives in." }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The .NET SDK is needed to publish the program (it comes with Visual Studio).' }
$exe = Join-Path $InstallDir 'Vera.exe'

# 1. stop the installed copy if it is running (only the one that lives in $InstallDir; a Visual Studio session is left alone)
Get-Process -Name Vera -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq $exe) } | ForEach-Object {
    Write-Host "Stopping the running copy (process $($_.Id))..."
    $_.Kill(); $_.WaitForExit(15000) | Out-Null
}

# 2. publish. WinExe = no console window: the program runs hidden and writes a log file instead.
#    The old settings files go first: publishing only replaces a file that is older than its source, and step 3 rewrites appsettings.json.
if (Test-Path $InstallDir) { Get-ChildItem $InstallDir -Filter 'appsettings*.json' | Remove-Item -Force }
Write-Host "Publishing to $InstallDir ..."
dotnet publish $project -c Release -o $InstallDir -p:OutputType=WinExe --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit code $LASTEXITCODE)." }

# 3. the settings of the installed copy: the Outlook settings merged INTO appsettings.json, plus its own address and the "installed" flag.
#    Not into appsettings.Production.json: which settings file is read depends on the environment name, and many machines have
#    ASPNETCORE_ENVIRONMENT set (for example to "Development"); the installed copy would then silently run on the sample data instead.
function Merge-Settings($Base, $Overlay) {
    foreach ($property in $Overlay.PSObject.Properties) {
        $existing = $Base.PSObject.Properties[$property.Name]
        if ($existing -and $existing.Value -is [pscustomobject] -and $property.Value -is [pscustomobject]) { Merge-Settings $existing.Value $property.Value }
        else { $Base | Add-Member -NotePropertyName $property.Name -NotePropertyValue $property.Value -Force }
    }
}
$outlookSettings = Join-Path $InstallDir 'appsettings.Outlook.json'
if (-not (Test-Path $outlookSettings)) {
    $outlookSettings = Join-Path $InstallDir 'appsettings.Outlook.template.json'
    Write-Warning 'There is no appsettings.Outlook.json next to the code: the template is used (copy it to appsettings.Outlook.json and adapt it, then install again).'
}
if (-not (Test-Path $outlookSettings)) { throw 'Neither appsettings.Outlook.json nor appsettings.Outlook.template.json was published.' }
$settings = Get-Content (Join-Path $InstallDir 'appsettings.json') -Raw | ConvertFrom-Json
Merge-Settings $settings (Get-Content $outlookSettings -Raw | ConvertFrom-Json)
$settings | Add-Member -NotePropertyName 'Urls' -NotePropertyValue "http://127.0.0.1:$Port" -Force
$settings.Assistant | Add-Member -NotePropertyName 'Installed' -NotePropertyValue $true -Force
if ($settings.Assistant.MailSource -ne 'Outlook') { throw 'The installed settings do not read the Outlook mailbox - something went wrong while merging.' }
$settings | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $InstallDir 'appsettings.json') -Encoding UTF8

# 4. the port chosen here wins over an older choice made on the Settings page; and the user's own config goes into the data folder
Start-Process -FilePath $exe -ArgumentList '--reset-server-settings=true' -WorkingDirectory $InstallDir -Wait
$dataFolderFile = Join-Path ([IO.Path]::GetTempPath()) "vera-data-folder-$PID.txt"
Start-Process -FilePath $exe -ArgumentList "--print-data-folder=`"$dataFolderFile`"" -WorkingDirectory $InstallDir -Wait
$dataFolder = if (Test-Path $dataFolderFile) { (Get-Content $dataFolderFile -Raw).Trim() } else { $null }
Remove-Item $dataFolderFile -ErrorAction SilentlyContinue
if ($dataFolder) {
    foreach ($name in 'owner-profile.md', 'topics.json') {
        $mine = Join-Path $PSScriptRoot "Vera\config\$name"
        $target = Join-Path $dataFolder "config\$name"
        if ((Test-Path $mine) -and -not (Test-Path $target)) {
            New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
            Copy-Item $mine $target
            Write-Host "Copied your $name to $target (the installed copy reads it from there; edit it there)."
        }
        elseif (-not (Test-Path $target) -and -not (Test-Path $mine)) {
            Write-Warning "No $name yet: VERA uses its neutral template. Copy Vera\config\$([IO.Path]::GetFileNameWithoutExtension($name)).template$([IO.Path]::GetExtension($name)) to $target and adapt it."
        }
    }
}

# 5. shortcuts
if (-not $NoShortcuts) {
    if (-not $NoAutostart) {
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Startup')) 'VERA.lnk'))
        $link.TargetPath = $exe
        $link.WorkingDirectory = $InstallDir
        $link.Description = 'VERA: starts hidden when you log in'
        $link.Save()
        Write-Host 'It will start with Windows (shortcut "VERA" in your Startup folder).'
    }
    Set-Content -Path (Join-Path ([Environment]::GetFolderPath('Programs')) 'VERA.url') `
        -Value "[InternetShortcut]`r`nURL=http://127.0.0.1:$Port/`r`n" -Encoding ASCII
    Write-Host 'Start menu entry "VERA" opens the page.'
}

# 6. start it now
if ($NoStart) { Write-Host "Installed. Start it with: $exe"; return }
Write-Host 'Starting...'
Start-Process -FilePath $exe -WorkingDirectory $InstallDir
$ready = $false
for ($i = 0; $i -lt 40 -and -not $ready; $i++) {
    Start-Sleep -Milliseconds 750
    try { Invoke-RestMethod "http://127.0.0.1:$Port/api/meta" -TimeoutSec 3 | Out-Null; $ready = $true } catch { }
}
if (-not $ready) { Write-Warning "It did not answer on port $Port within 30 seconds. Look at the log in the 'logs' folder of your data folder." }
else { Write-Host "Running: http://127.0.0.1:$Port/" }
Write-Host 'A Visual Studio session can run at the same time: the installed copy does the scheduled work (automatic checks, morning run, backups).'
