#requires -Version 7.0
param([switch] $NoRestore, [switch] $Serial)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    $registrationErrors = 0
    foreach ($project in 'SpaceBattle.Lib', 'SpaceBattle.Server') {
        $findings = @(& "$PSScriptRoot/inspect-registrations.ps1" -SourceRoot (Join-Path $root $project))
        foreach ($item in $findings) {
            Write-Host ('[{0}] {1}/{2}:{3}  {4}' -f $item.Level, $project, $item.File, $item.Line, $item.Message)
        }
        $registrationErrors += @($findings | Where-Object Level -eq 'Error').Count
    }

    $msbuildArgs = @()
    if ($Serial) { $msbuildArgs += '-m:1' }
    if (!$NoRestore) {
        dotnet restore SpaceBattle.sln @msbuildArgs
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить пакеты решения.' }
    }
    dotnet build SpaceBattle.sln --no-restore @msbuildArgs
    if ($LASTEXITCODE -ne 0) { throw 'Сборка завершилась ошибкой.' }

    $run = Join-Path 'artifacts/verification' ([guid]::NewGuid().ToString('N'))
    dotnet test SpaceBattle.sln --no-build --settings tests.runsettings --results-directory $run @msbuildArgs
    $testExit = $LASTEXITCODE
    Write-Host "Результаты прогона: $run"
    $reports = @(Get-ChildItem -LiteralPath $run -Recurse -Filter 'coverage.cobertura.xml' -File)
    if ($reports.Count -ne 1) { throw "Для тестового проекта ожидался один отчёт покрытия, получено $($reports.Count). Код тестов: $testExit." }

    $coverageError = $null
    try { & "$PSScriptRoot/test-coverage.ps1" -Report $reports[0].FullName }
    catch { $coverageError = $_.Exception.Message }

    if ($coverageError) { Write-Warning $coverageError }
    if ($testExit -ne 0 -or $registrationErrors -gt 0 -or $coverageError) {
        throw "Приёмка не пройдена. Код тестов: $testExit. Ошибок регистрации: $registrationErrors."
    }
    Write-Host 'Автоматические проверки пройдены.'
}
finally {
    Pop-Location
}
