param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputDirectory
)

# Code coverage of the default R3Test run with the pinned local dotnet-coverage
# tool (.config/dotnet-tools.json). Settings: Script/Coverage.xml (R3Core and
# R3Config only; generated code excluded). Build R3Test first. The run touches
# %LOCALAPPDATA%\R3Config like any R3Test run, so it is snapshotted and restored.
# Reports line coverage and branch (condition) coverage per area; there is no
# threshold until a baseline is agreed.

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot 'artifacts\coverage'
}

$testExe = Join-Path $repoRoot "Tst\bin\$Configuration\net8.0-windows\R3Test.exe"
if (-not (Test-Path -LiteralPath $testExe)) {
    throw "Build R3Test first: $testExe was not found."
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$report = Join-Path $OutputDirectory 'r3test.cobertura.xml'
$settings = Join-Path $PSScriptRoot 'Coverage.xml'

$localState = Join-Path $env:LOCALAPPDATA 'R3Config'
$snapshot = Join-Path $OutputDirectory ('localappdata-' + [Guid]::NewGuid().ToString('N'))
$hadState = Test-Path -LiteralPath $localState
if ($hadState) {
    Copy-Item -LiteralPath $localState -Destination $snapshot -Recurse
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Push-Location $repoRoot
try {
    & dotnet tool restore | Out-Null
    & dotnet tool run dotnet-coverage collect --nologo -s $settings -f cobertura -o $report -- $testExe
    $testExit = $LASTEXITCODE
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $localState) {
        Remove-Item -LiteralPath $localState -Recurse -Force
    }
    if ($hadState) {
        Copy-Item -LiteralPath $snapshot -Destination $localState -Recurse
        Remove-Item -LiteralPath $snapshot -Recurse -Force
    }
}

if ($testExit -ne 0) {
    throw "R3Test failed under coverage (exit $testExit)."
}

# Areas are matched on the repository-relative source path, first match wins.
$areas = [ordered]@{
    'NCL Parser'      = '^Core/Svc/Ncl/NclParser\.cs$'
    'NCL (all)'       = '^Core/Svc/Ncl/'
    'Patch Engine'    = '^Core/Svc/Patch/'
    'RecSync'         = '^Core/Svc/Sync/'
    'Mutation'        = '^Core/Svc/Mutation/'
    'Backup'          = '^Core/Svc/Bkp/'
    'Log Diagnostics' = '^Core/Svc/Log/'
    'Core (all)'      = '^Core/'
    'App/Application' = '^App/Application/'
    'App/Vm'          = '^App/Vm/'
    'App (all)'       = '^App/'
}

[xml]$cobertura = Get-Content -LiteralPath $report -Raw
$rootPattern = '^' + [regex]::Escape(($repoRoot -replace '\\', '/') + '/')
$files = @{}
foreach ($class in $cobertura.SelectNodes('//class')) {
    $path = ($class.filename -replace '\\', '/') -replace $rootPattern, ''
    if (-not $files.ContainsKey($path)) {
        $files[$path] = @{ Lines = @{}; Branches = @{} }
    }
    foreach ($line in $class.SelectNodes('lines/line')) {
        $number = [int]$line.number
        $hit = [int64]$line.hits -gt 0
        $files[$path].Lines[$number] = $files[$path].Lines[$number] -or $hit
        if ($line.branch -eq 'true' -and $line.'condition-coverage' -match '\((\d+)/(\d+)\)') {
            $previous = $files[$path].Branches[$number]
            $covered = [int]$Matches[1]
            $total = [int]$Matches[2]
            if ($null -eq $previous -or $covered -gt $previous[0]) {
                $files[$path].Branches[$number] = @($covered, $total)
            }
        }
    }
}

$rows = foreach ($area in $areas.Keys) {
    $lines = 0; $linesHit = 0; $branches = 0; $branchesHit = 0; $fileCount = 0
    foreach ($path in $files.Keys) {
        if ($path -notmatch $areas[$area]) { continue }
        $fileCount++
        $lines += $files[$path].Lines.Count
        $linesHit += @($files[$path].Lines.Values | Where-Object { $_ }).Count
        foreach ($branch in $files[$path].Branches.Values) {
            $branchesHit += $branch[0]
            $branches += $branch[1]
        }
    }
    [pscustomobject]@{
        Area = $area
        Files = $fileCount
        Lines = "$linesHit/$lines"
        LinePct = if ($lines) { [math]::Round(100.0 * $linesHit / $lines, 1) } else { $null }
        Branches = "$branchesHit/$branches"
        BranchPct = if ($branches) { [math]::Round(100.0 * $branchesHit / $branches, 1) } else { $null }
    }
}

$summary = Join-Path $OutputDirectory 'coverage-summary.csv'
$rows | Export-Csv -LiteralPath $summary -NoTypeInformation -Encoding UTF8
$rows | Format-Table -AutoSize | Out-String -Width 160 | Write-Host
Write-Host "Coverage report: $report"
Write-Host "Area summary:    $summary"
