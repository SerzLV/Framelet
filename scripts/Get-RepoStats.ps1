<#
.SYNOPSIS
Shows how many times Framelet was cloned, viewed and downloaded.

.DESCRIPTION
GitHub keeps clone and view counts for the last 14 days only. Every run adds the days it reports to
.stats\traffic.csv in the repository (the folder is not committed), so running the script at least once every
two weeks keeps the whole history. Release downloads are counted by GitHub for good; SHA256SUMS.txt is left out,
since the update check downloads it too.

Needs the GitHub CLI (gh) signed in with push access to the repository.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Get-RepoStats.ps1
#>
param([string]$Repository = 'SerzLV/Framelet')

$ErrorActionPreference = 'Stop'

function Get-Day($timestamp) {
    # Windows PowerShell keeps the timestamp as text; PowerShell 7 turns it into a date.
    if ($timestamp -is [datetime]) { return $timestamp.ToUniversalTime().ToString('yyyy-MM-dd') }
    return ([string]$timestamp).Substring(0, 10)
}

function Invoke-Gh([string]$Path) {
    $json = gh api $Path
    if ($LASTEXITCODE -ne 0) { throw "gh api $Path failed. Sign in with 'gh auth login' first." }
    return $json | ConvertFrom-Json
}

$folder = Join-Path (Split-Path $PSScriptRoot -Parent) '.stats'
New-Item -ItemType Directory -Force -Path $folder | Out-Null
$file = Join-Path $folder 'traffic.csv'

$days = @{}
if (Test-Path $file) {
    foreach ($row in Import-Csv $file) { $days[$row.Date] = $row }
}
function Get-Row([string]$date) {
    if (-not $days.ContainsKey($date)) {
        $days[$date] = [pscustomobject]@{ Date = $date; Clones = 0; UniqueClones = 0; Views = 0; UniqueViews = 0 }
    }
    return $days[$date]
}

$clones = Invoke-Gh "repos/$Repository/traffic/clones"
$views = Invoke-Gh "repos/$Repository/traffic/views"
# The newest numbers for a day replace the saved ones: GitHub only adds to a day until it is over.
foreach ($day in $clones.clones) {
    $row = Get-Row (Get-Day $day.timestamp)
    $row.Clones = [int]$day.count
    $row.UniqueClones = [int]$day.uniques
}
foreach ($day in $views.views) {
    $row = Get-Row (Get-Day $day.timestamp)
    $row.Views = [int]$day.count
    $row.UniqueViews = [int]$day.uniques
}
$history = $days.Values | Sort-Object Date
$history | Export-Csv -Path $file -NoTypeInformation -Encoding UTF8

# Piped on, so the list is walked release by release in Windows PowerShell too.
$downloads = foreach ($release in (Invoke-Gh "repos/$Repository/releases?per_page=100" | ForEach-Object { $_ })) {
    $count = ($release.assets | Where-Object { $_.name -ne 'SHA256SUMS.txt' } | Measure-Object download_count -Sum).Sum
    [pscustomobject]@{ Release = $release.tag_name; Downloads = [int]$count }
}

$first = ($history | Select-Object -First 1).Date
$clonesTotal = ($history | Measure-Object Clones -Sum).Sum
$viewsTotal = ($history | Measure-Object Views -Sum).Sum
$downloadsTotal = ($downloads | Measure-Object Downloads -Sum).Sum

Write-Host ''
Write-Host "  $Repository" -ForegroundColor Cyan
Write-Host ''
Write-Host ("  Last 14 days   {0,6} clones ({1} unique)   {2,6} views ({3} unique visitors)" -f $clones.count, $clones.uniques, $views.count, $views.uniques)
Write-Host ("  Since {0}  {1,6} clones   {2,6} views" -f $first, $clonesTotal, $viewsTotal)
Write-Host ("  Downloads      {0,6} EXE and ZIP over {1} releases" -f $downloadsTotal, @($downloads).Count)
Write-Host ''
$downloads | Select-Object -First 5 | ForEach-Object { Write-Host ("    {0,-10} {1,5}" -f $_.Release, $_.Downloads) }
Write-Host ''
Write-Host '  Clones include bots and mirrors; unique visitors and downloads are closer to real people.' -ForegroundColor DarkGray
Write-Host "  History: $file" -ForegroundColor DarkGray
