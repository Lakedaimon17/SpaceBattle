# SpaceBattle

Библиотека команд для моделирования боя космических флотилий. В решении есть движение, вращение, составные и повторяемые действия, проверка полномочий, операции реестра, выстрел и проверка коллизий. Эти операции можно вызвать из .NET или проверить тестами. Решение содержит библиотеку и тестовый проект; исполняемый хост, программы игроков и приложения наблюдения запланированы в [дорожной карте](ROADMAP.md).

| Каталог | Назначение |
|---|---|
| [SpaceBattle.Lib](SpaceBattle.Lib) | Прикладной ICommand, способности и операции боя |
| [SpaceBattle.Tests](SpaceBattle.Tests) | xUnit и Moq, проверки команд и регистраций |
| [scripts](scripts) | Проверки регистраций, сборки, тестов и покрытия |
| [docs](docs/architecture.md) | Архитектура и спецификации |
| [.agents](AGENTS.md) | Порядок проектирования, реализации и приёмки |

## Сборка и запуск сценария

Из каталога с `SpaceBattle.sln` нужны .NET 8 SDK, PowerShell 7 и доступ к восстановленным пакетам либо их источнику при первом восстановлении.

```powershell
dotnet restore SpaceBattle.sln
dotnet build SpaceBattle.sln --no-restore
dotnet test SpaceBattle.sln --no-build --filter "FullyQualifiedName~MoveCommandTests"
dotnet test SpaceBattle.sln --no-build
```

Для минимального вызова потребитель предоставляет [IMovingObject](SpaceBattle.Lib/Interfaces/IMovingObject.cs) и вызывает `new MoveCommand(obj).Execute()`. Позиция изменяется на сумму прежней позиции и скорости. Готовый запускаемый сценарий с начальными значениями и утверждением — [MoveCommandTests](SpaceBattle.Tests/MotionTests/MoveCommandTests.cs). Для входа через фабрику см. [регистрацию](SpaceBattle.Lib/Motion/RegisterIoCDependencyMoveCommand.cs) и [её тест](SpaceBattle.Tests/MotionTests/RegisterCDependencyMoveCommandTests.cs).

Две игры через один локальный вход проверяются командой `dotnet test SpaceBattle.sln --filter FullyQualifiedName~LocalGamesTests`. [Сценарий и штатная композиция](docs/designs/ioc-migration.md) описывают создание игры, её правила и выполнение приказа.

Локальную дуэль R2 можно запустить командой `dotnet test SpaceBattle.sln --filter FullyQualifiedName~LocalBattleTests`. [Тесты дуэли](SpaceBattle.Tests/Integration/LocalBattleTests.cs) создают флотилии, выдают права и продвигают тики через `LocalGames.Advance`. [Контракт локального боя](docs/designs/local-battle.md) описывает вход и точки расширения.

## Полная проверка

```powershell
pwsh -NoProfile -File ./scripts/verify.ps1
```

Параметр `-NoRestore` подходит после восстановления пакетов. Скрипт проверяет регистрации, собирает решение, запускает тесты с [настройками Coverlet](tests.runsettings) и выводит каталог результатов. При ошибке регистрации, теста или неполном покрытии проверка завершается ошибкой. Для [библиотеки](SpaceBattle.Lib/SpaceBattle.Lib.csproj) требуется равенство покрытых и доступных строк и ветвей. Для локального просмотра регистраций отдельно доступен `./scripts/inspect-registrations.ps1`.

## Участники

ФИТ-241

- Дядченко Дмитрий Константинович
- Иванов Роман Геннадьевич
- Сеткалиев Дамир Мухамедович
- Кондяков Матвей Дмитриевич
