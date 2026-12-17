<#
.SYNOPSIS
    Before the first push to a public repository: lists what git would publish and scans it for anything private.

.DESCRIPTION
    Uses a throw-away git directory outside the project, so no .git folder appears here (a .git folder inside a synced folder is a problem of its own).
    "What would be published" = every file that .gitignore does not exclude.

    The scan looks for
      - the terms in .publish-blocklist.local.txt (one per line; NOT committed): your employer, colleagues, customers, internal product names...
      - private looking patterns: real looking e-mail addresses, API keys, a user profile path, a password assignment.

    Exit code 0 = nothing found, 1 = findings (they are printed with file and line), 2 = git is not available.
    Run it again after every change you intend to publish.
#>
[CmdletBinding()]
param([string]$Root = '')
$ErrorActionPreference = 'Stop'
if (-not $Root) { $Root = Split-Path $PSScriptRoot -Parent }
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Write-Error 'git is not installed or not on the PATH.'; exit 2 }

$gitDir = Join-Path ([IO.Path]::GetTempPath()) "vera-publish-check-$PID"
try {
    git --git-dir=$gitDir init --quiet
    $files = @(git --git-dir=$gitDir --work-tree=$Root -c core.quotepath=off ls-files --others --exclude-standard)
}
finally { Remove-Item $gitDir -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host "$($files.Count) files would be published:"
$files | ForEach-Object { Write-Host "  $_" }

$blocklistFile = Join-Path $Root '.publish-blocklist.local.txt'
$terms = if (Test-Path $blocklistFile) { Get-Content $blocklistFile | Where-Object { $_.Trim() -and -not $_.StartsWith('#') } } else { @() }
if (-not $terms) { Write-Warning "No ${blocklistFile}: only the generic patterns are checked. List your employer, colleagues, customers and internal names there." }

$patterns = [ordered]@{
    'e-mail address (not example.*)' = '[A-Za-z0-9._%+-]+@(?!example\.|contoso|c0ntoso|.*\.example\b)[A-Za-z0-9.-]+\.[A-Za-z]{2,}'
    'API key'                        = 'sk-[A-Za-z0-9_-]{20,}'
    'user profile path'              = '(?i)C:\\Users\\[A-Za-z0-9._ -]+\\'
    'password / secret assignment'   = '(?i)(password|passwd|secret|token)\s*[:=]\s*["''][^"'']{6,}'
}
$textExtensions = '.cs', '.csproj', '.sln', '.json', '.md', '.html', '.js', '.css', '.ps1', '.bat', '.txt', '.config', '.props', '.yml', '.yaml', '.gitignore'
$findings = 0
foreach ($relative in $files) {
    $path = Join-Path $Root $relative
    $extension = [IO.Path]::GetExtension($relative).ToLowerInvariant()
    $fileName = [IO.Path]::GetFileName($relative)
    # files without an extension (LICENSE, README) are text too; only known binary extensions are skipped
    if ($extension -ne '' -and $textExtensions -notcontains $extension -and $fileName -ne '.gitignore') { continue }
    $lines = @(Get-Content $path -ErrorAction SilentlyContinue)   # @(): a one-line file would otherwise come back as a string, not as lines
    # the copyright holder in the license is named on purpose
    if ($fileName -eq 'LICENSE') { $lines = @($lines | Where-Object { $_ -notmatch '^Copyright \(c\)' }) }
    for ($n = 0; $n -lt $lines.Count; $n++) {
        $line = $lines[$n]
        foreach ($term in $terms) {
            if ($line -match [regex]::Escape($term.Trim()) -or $line.IndexOf($term.Trim(), [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                Write-Host ("  BLOCKLIST '{0}'  {1}:{2}  {3}" -f $term.Trim(), $relative, ($n + 1), $line.Trim().Substring(0, [Math]::Min(100, $line.Trim().Length))) -ForegroundColor Red
                $findings++
            }
        }
        foreach ($name in $patterns.Keys) {
            if ($line -match $patterns[$name]) {
                Write-Host ("  {0}  {1}:{2}  {3}" -f $name.ToUpper(), $relative, ($n + 1), $line.Trim().Substring(0, [Math]::Min(100, $line.Trim().Length))) -ForegroundColor Red
                $findings++
            }
        }
    }
}
if ($findings -eq 0) { Write-Host "`nNothing private found in the $($files.Count) files that would be published." -ForegroundColor Green; exit 0 }
Write-Host "`n$findings finding(s). Fix them, then run this check again before you push." -ForegroundColor Red
exit 1
