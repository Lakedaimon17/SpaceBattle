# Карта рабочего решения

| Путь в исполнении | Где читать | Что проверить следующим |
|---|---|---|
| Атомарное движение и вращение | [MoveCommand](../SpaceBattle.Lib/Motion/MoveCommand.cs), [RotateCommand](../SpaceBattle.Lib/Rotation/RotateCommand.cs), [интерфейсы способностей](../SpaceBattle.Lib/Interfaces) | Подставить другой способ получения скорости. Проверить полный оборот при разных угловых сетках в двух играх. |
| Сборка движения | [Регистрации Macro.Move и Macro.Rotate](../SpaceBattle.Lib/Command/RegisterIoCDependencyMacroMoveRotate.cs), [Commands.Macro](../SpaceBattle.Lib/Command/RegisterIoCDependencyMacroCommand.cs), [тест регистрации](../SpaceBattle.Tests/CommandTests/RegisterIoCDependencyMacroMoveRotateTests.cs) | Спецификация уже возвращает имена шагов. Сборка вызывает их без аргументов, а [Commands.Move](../SpaceBattle.Lib/Motion/RegisterIoCDependencyMoveCommand.cs) читает объект из первого аргумента. Существующий тест подменяет оба шага. |
| Повтор и остановка | [StartCommand](../SpaceBattle.Lib/Command/StartCommand.cs), [StopCommand](../SpaceBattle.Lib/Command/StopCommand.cs) | При запуске передаются готовая команда и команда отправки. Проверить совместимость этого вызова с контрактом сборки и остановку уже поставленного повторения. |
| Исполнение очереди | [Game](../SpaceBattle.Lib/Command/Game.cs), [GameTests](../SpaceBattle.Tests/CommandTests/GameTests.cs) | Секундомер находится в `Game`. Для этапа планирования проверить выделение кванта независимо от часов и поведение пустой очереди. |
| Выстрел и столкновение | [FireCommand](../SpaceBattle.Lib/Command/FireCommand.cs), [реестр объектов](../SpaceBattle.Lib/Command/RegisterIoCDependencyGameRegistry.cs), [проверка соседей](../SpaceBattle.Lib/Command/CollisionCheckAllCommand.cs) | Проследить созданный снаряд до следующего тика, обработки контакта и изменения результата игры. |
| Разрешение приказа игрока | [AuthCommand](../SpaceBattle.Lib/Command/AuthCommand.cs), [тесты авторизации](../SpaceBattle.Tests/CommandTests/AuthCommandTests.cs) | Проверить отказ на чужой объект и на тот же идентификатор объекта в другой игре через входной канал. |

Для работы с областями начать с [перехода R1](../docs/designs/ioc-migration.md). Различия между модульной подменой и полным вызовом отмечены в строках выше. Ожидаемые владельцы и границы описаны в [архитектуре](../docs/architecture.md).

Тестовый проект использует xUnit, Moq и Coverlet. [Настройки измерения](../tests.runsettings) задают формат Cobertura. [Рабочий план](../ROADMAP.md) хранит статусы сквозных сценариев. Карту следует обновлять вместе с изменением указанного вызова или его контракта.
