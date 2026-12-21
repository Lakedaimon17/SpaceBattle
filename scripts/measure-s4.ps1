#requires -Version 7.0
param(
    [string[]] $Profiles = @('control', 'mixed'),
    [ValidateRange(1, 120000)][int] $DurationMs = 60000,
    [ValidateRange(0, 30000)][int] $WarmupMs = 10000,
    [ValidateRange(1, 20)][int] $Runs = 3,
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
$settings = @{}
try {
    $id = [guid]::NewGuid().ToString('N')
    $directory = Join-Path (Get-Location) "artifacts/s4/$id"
    $options = @{
        OUTPUT = $directory
        PROFILES = $Profiles -join ','
        DURATION = $DurationMs
        WARMUP = $WarmupMs
        RUNS = $Runs
    }
    foreach ($pair in $options.GetEnumerator()) {
        $key = "SPACEBATTLE_S4_$($pair.Key)"
        $settings[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, [string]$pair.Value)
    }
    Write-Host "S4 $directory"
    $build = if ($NoBuild) { '--no-build' } else { '--no-restore' }
    dotnet test SpaceBattle.Tests -m:1 -c Release $build --filter 'FullyQualifiedName~ChannelMeasurements.ScheduledLoad' `
        --results-directory $directory --logger 'trx;LogFileName=series.trx'
    if ($LASTEXITCODE) { throw "S4 failed ($LASTEXITCODE). See $directory" }

    $rows = foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.json') {
        $result = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json
        $rate = $result.perSecond
        $t = $result.traffic
        $neighbors = @($result.games | Where-Object { $_.game -gt 0 })
        [pscustomobject]@{
            Profile = $result.profile.Name
            Run = $result.run
            Offered = $rate.offered
            Delivered = $rate.delivered
            Accepted = $rate.accepted
            Executed = $rate.executed
            Skipped = $rate.skipped
            Rejected = $rate.rejected
            TimedOut = $rate.timeouts
            Busy = $rate.busy
            Repeats = $rate.repeats
            ReceiptP95ms = $result.receiptMs.p95
            StateP95ms = $result.publishedMs.p95
            AnswerP95ms = $result.answerMs.p95
            QueueP95ms = $result.queueMs.p95
            MaxNeighborGapMs = ($neighbors | Measure-Object -Property maxGapMs -Maximum).Maximum
            MinNeighborSteps = ($neighbors | Measure-Object -Property inWindow -Minimum).Minimum
            PeakRouter = $t.PeakRouter
            PeakWorker = $t.PeakWorker
            PeakInput = $t.PeakInput
            PeakCommands = $t.PeakCommands
            PeakReady = $t.PeakReady
        }
    }
    $rows | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $directory 'series.csv')
    $rows | Format-Table Profile, Run, Offered, Delivered, Accepted, Executed, Busy, TimedOut, ReceiptP95ms, StateP95ms
}
finally {
    foreach ($pair in $settings.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($pair.Key, $pair.Value)
    }
    Pop-Location
}
