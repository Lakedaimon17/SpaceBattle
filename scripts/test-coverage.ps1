#requires -Version 7.0
param([Parameter(Mandatory)][string] $Report)

$ErrorActionPreference = 'Stop'
[xml] $document = Get-Content -Raw -LiteralPath $Report
$coverage = $document.SelectSingleNode('/coverage')
if (!$coverage -or !$coverage.SelectSingleNode("packages/package[@name='SpaceBattle.Lib']/classes/class")) {
    throw 'В отчёте отсутствуют классы SpaceBattle.Lib.'
}

$complete = $true
foreach ($metric in 'lines', 'branches') {
    [long] $covered = 0
    [long] $valid = 0
    if (![long]::TryParse($coverage.GetAttribute("$metric-covered"), [ref] $covered) -or
        ![long]::TryParse($coverage.GetAttribute("$metric-valid"), [ref] $valid) -or
        $valid -le 0 -or $covered -lt 0 -or $covered -gt $valid) {
        throw "Некорректные счётчики $metric в отчёте $Report."
    }
    Write-Host ('{0}: {1}/{2} ({3:P2})' -f $metric, $covered, $valid, ($covered / $valid))
    if ($covered -ne $valid) { $complete = $false }
}
if (!$complete) { throw 'Для приёмки требуется 100% покрытия строк и ветвей.' }
