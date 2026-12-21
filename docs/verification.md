# Сборка и проверка

[SpaceBattle](../README.md) · [Архитектура](architecture.md) · [План](../ROADMAP.md)

Все команды выполняются в корне решения. Для первого знакомства запустите [локальную дуэль](../SpaceBattle.Tests/Integration/LocalBattleTests.cs). Для проверки всего пути от входа игрока до результата откройте [сетевую дуэль](guides/network.md#сквозная-приёмка-r59).

[Сборка и запуск сценария](#сборка-и-запуск-сценария) · [Полная проверка](#полная-проверка) · [Проверки по подсистемам](#проверки-по-подсистемам)

## Сборка и запуск сценария

Из каталога с `SpaceBattle.sln` нужны .NET 8 SDK, PowerShell 7 и доступ к восстановленным пакетам либо их источнику при первом восстановлении.

Для полного набора тестов нужны также Python 3 и Node.js в `PATH`. Сценарии проверены на Python 3.11 и Node.js 24. В Windows агент вызывает `python`, в других системах — `python3`. Для JavaScript используется `node`. Сторонние модули для этих сценариев не нужны.

```powershell
dotnet restore SpaceBattle.sln
dotnet build SpaceBattle.sln --no-restore
dotnet test SpaceBattle.sln --no-build --filter "FullyQualifiedName~MoveCommandTests"
dotnet test SpaceBattle.sln --no-build
```

Для минимального вызова потребитель предоставляет [IMovingObject](../SpaceBattle.Lib/Interfaces/IMovingObject.cs) и вызывает `new MoveCommand(obj).Execute()`. Позиция изменяется на сумму прежней позиции и скорости. Готовый запускаемый сценарий с начальными значениями и утверждением — [MoveCommandTests](../SpaceBattle.Tests/MotionTests/MoveCommandTests.cs). Для входа через фабрику см. [регистрацию](../SpaceBattle.Lib/Motion/RegisterIoCDependencyMoveCommand.cs) и [её тест](../SpaceBattle.Tests/MotionTests/RegisterCDependencyMoveCommandTests.cs).

Две игры через один локальный вход проверяются командой `dotnet test SpaceBattle.sln --filter FullyQualifiedName~LocalGamesTests`. [Сценарий и штатная композиция](designs/ioc-migration.md) описывают создание игры, её правила и выполнение приказа.

Локальную дуэль R2 можно запустить командой `dotnet test SpaceBattle.sln --filter FullyQualifiedName~LocalBattleTests`. [Тесты дуэли](../SpaceBattle.Tests/Integration/LocalBattleTests.cs) создают флотилии, выдают права и продвигают тики через `LocalGames.Advance`. [Контракт локального боя](designs/local-battle.md) описывает вход и точки расширения.

Движение с топливом подключается вызовом `FuelMovement.Register(2)` в настройке одной игры. [Контракт движения](designs/movement-rules.md) описывает поля корабля и тариф. Команда `dotnet test SpaceBattle.sln --filter FullyQualifiedName~Fuel` запускает [проверки команд](../SpaceBattle.Tests/CommandTests/FuelCommandTests.cs) и [сценарии двух игр](../SpaceBattle.Tests/Integration/FuelMovementTests.cs), включая сбои списания и отправки повтора.

Для корабля с `Speed` каждое чтение `Velocity` заново вычисляет вектор из текущих `Speed` и `Angle`. Снаряд и корабль без `Speed` используют заданный вектор. Вызов `ComputedVelocity.Register()` при настройке `LocalGames.Create` делает `Speed` обязательным для всех кораблей этой игры. Команда `dotnet test SpaceBattle.sln --filter FullyQualifiedName~CodeGeneration` проверяет [фабрики и кеш](../SpaceBattle.Tests/CommandTests/CodeGenerationFactoryTests.cs), [движение двух игр и подключение новой способности](../SpaceBattle.Tests/Integration/CodeGenerationTests.cs). [Контракт модуля](designs/code-generation.md) описывает ключи и область регистраций.

## Полная проверка

[Скрипт проверки](../scripts/verify.ps1) запускайте из корня решения. [GitHub Actions](../.github/workflows/ci.yml) вызывает его для запросов на слияние. Проверка форматирования выполняется отдельно, её ошибка не останавливает сборку.

```powershell
pwsh -NoProfile -File ./scripts/verify.ps1
```

Параметр `-NoRestore` подходит после восстановления пакетов. Если MSBuild прерывает параллельную сборку, запустите `pwsh -NoProfile -File ./scripts/verify.ps1 -Serial`. Этот режим передаёт `-m:1` при восстановлении, сборке и запуске тестов. Оба параметра можно сочетать.

Скрипт проверяет регистрации библиотеки и хоста, собирает решение, запускает тесты с [настройками Coverlet](../tests.runsettings) и выводит каталог результатов. При ошибке регистрации, теста или неполном покрытии проверка завершается ошибкой. Тесты запускают агента и наблюдателей отдельными процессами. Их код и страница браузера в счётчики Coverlet не входят. Для локального просмотра регистраций отдельно доступен `./scripts/inspect-registrations.ps1`.

[Проверка покрытия](../scripts/test-coverage.ps1) ищет в `coverage.cobertura.xml` строки кода обоих пакетов — [SpaceBattle.Lib](../SpaceBattle.Lib/SpaceBattle.Lib.csproj) и [SpaceBattle.Server](../SpaceBattle.Server/SpaceBattle.Server.csproj). Если хотя бы один пакет отсутствует или пуст, проверка завершается ошибкой. Для всего отчёта число покрытых строк и ветвей должно точно совпадать с их общим числом по каждой метрике.

## Проверки по подсистемам

| Сценарий | Что проверить |
|---|---|
| [Настройка игры](guides/rules.md) | Независимость правил двух игр, обнаружение контакта и откат при отказе |
| [Участие игроков](guides/players.md#сквозная-приёмка-участия-r49) | Назначение, полномочия, результаты и рейтинг при двух одновременных боях |
| [Сетевой обмен](guides/network.md#сквозная-приёмка-r59) | Дуэль с агентами и наблюдателями, восстановление и прогресс соседнего боя |
| [Потоки и нагрузка](guides/scheduling.md) | Изоляция, заполнение очередей и измерения S4 |

[Критерии приёмки](acceptance.md) · [Диагностика ошибок](../GOTCHAS.md)
