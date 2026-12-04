<#
.SYNOPSIS
Enforces the minimum line coverage for every shipped library.

.DESCRIPTION
Reads every Cobertura report under ResultsDirectory, one per test host, and merges
line hits per package, source file and line number. A line counts as covered when
any test host executed it. Every project under src/ is a shipped library and must
appear in the merged data with at least the minimum line coverage. A missing
report, a missing package or a package with no measurable lines fails the gate.
#>
param(
    [Parameter(Mandatory = $true)][string] $ResultsDirectory,
    [Parameter(Mandatory = $true)][int] $ExpectedReports,
    [int] $Minimum = 90
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$expected = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Recurse -Filter '*.csproj' |
    ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Name) } | Sort-Object -Unique)
if ($expected.Count -eq 0) {
    throw 'No shipped projects were found under src/.'
}

$reports = @(Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -File -Filter 'coverage.cobertura*.xml')
if ($reports.Count -ne $ExpectedReports) {
    throw "Expected $ExpectedReports Cobertura reports, found $($reports.Count)."
}

$lines = @{}
foreach ($report in $reports) {
    [xml]$xml = Get-Content -LiteralPath $report.FullName -Raw
    foreach ($package in $xml.SelectNodes('/coverage/packages/package')) {
        foreach ($class in $package.SelectNodes('classes/class')) {
            foreach ($line in $class.SelectNodes('lines/line')) {
                $key = "$($package.name)|$($class.filename)|$($line.number)"
                $hits = [long]$line.hits
                if (-not $lines.ContainsKey($key) -or $lines[$key] -lt $hits) {
                    $lines[$key] = $hits
                }
            }
        }
    }
}

$failures = @()
foreach ($name in $expected) {
    $prefix = "$name|"
    $total = 0
    $covered = 0
    foreach ($entry in $lines.GetEnumerator()) {
        if ($entry.Key.StartsWith($prefix, [StringComparison]::Ordinal)) {
            $total++
            if ($entry.Value -gt 0) {
                $covered++
            }
        }
    }
    if ($total -le 0) {
        $failures += "$name has no measured lines."
        continue
    }
    $percent = [Math]::Round(100.0 * $covered / $total, 2)
    Write-Output "$name line coverage: $covered of $total lines ($percent%)."
    if (100L * $covered -lt [long]$Minimum * $total) {
        $failures += "$name line coverage $percent% is below $Minimum%."
    }
}

if ($failures.Count -ne 0) {
    throw ($failures -join [Environment]::NewLine)
}
Write-Output "Every shipped library meets the $Minimum% line coverage minimum."
