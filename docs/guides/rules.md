# Настройка боя и проверка коллизий

[SpaceBattle](../../README.md) · [Архитектура](../architecture.md) · [План](../../ROADMAP.md)

Сначала [соберите решение](../verification.md). Передайте настройки при создании конкретной игры. Два боя могут использовать разные правила. [Спецификация правил](../designs/game-rules.md) · [Модель коллизий](../designs/collisions.md)

- [Игровые правила R3.3](#игровые-правила-r33)
- [Подготовленная геометрия R3.4](#подготовленная-геометрия-r34)
- [Поиск и обработка контактов R3.5](#поиск-и-обработка-контактов-r35)
- [Реакции на контакт R3.6](#реакции-на-контакт-r36)
- [Сквозная приёмка R3.7](#сквозная-приёмка-r37)

## Игровые правила R3.3

Внутри настройки `LocalGames.Create` подключите нужные модули. При такой настройке корабль тратит две единицы топлива за шаг. Эффект `DoubleTurn` удваивает поворот в течение трёх тиков после активации.

```csharp
FuelMovement.Register(2);
Ammunition.Register();
Refueling.Register(maxDistance: 2, capacity: 6, maxAmount: 2);
Meteorites.Register(firstTick: 2, period: 3, limit: 2,
    origin: new Vector(-4, 4), velocity: new Vector(1, 0),
    outside: p => p.Coordinates[0] > 4);
ActionEffects.Register(new ActionEffect("DoubleTurn", "Rotate", 3,
    (_, turn) => new MacroCommand(new[] { turn, turn })));
```

У кораблей задайте целый `Fuel`, у стрелка также целый `Ammo`. Для передачи двух единиц используйте `new LocalOrder(player, "Refuel", sourceId, recipientId, 2)`. Игроку нужны право `Refuel` на заправщик и `ReceiveFuel` на получателя. Для активации используйте `new LocalOrder(player, "ActivateEffect", shipId, "DoubleTurn")` с правом `ActivateEffect`.

[Контракты модулей](../designs/game-rules.md#подключение-правил-r33) · [Проверка двух игр](../../SpaceBattle.Tests/Integration/GameRulesTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~GameRulesTests`. Контакты метеоритов входят в [R3.6](../../ROADMAP.md#r36-сменные-реакции-и-декораторы).

## Подготовленная геометрия R3.4

[Профиль и формат файла](../designs/collisions.md#подключение-r34) задают предел движения и каталог форм. Подготовьте файл один раз при выпуске версии профиля. Загрузите его до создания игр.

```csharp
var profile = CollisionProfile.First();
using (var output = File.Create("first.sbc"))
    CollisionTable.Generate(output, profile);

using var input = File.OpenRead("first.sbc");
var table = CollisionTable.Load(input, profile);
var games = new LocalGames(table.Register);
var id = Guid.NewGuid();
games.Create(id, () =>
{
    Meteorites.Register(1, 1, 1, new Vector(-4, 0), new Vector(1, 0),
        _ => false, radius: 1);
});
var first = games.Advance(id);
var second = games.Advance(id);
```

Чтобы подключить таблицу только к одной игре, вызовите `table.Register()` внутри `Create`. Без регистрации сохраняется дуэль по радиусам. [Тесты таблицы](../../SpaceBattle.Tests/Geometry/CollisionTableTests.cs) воспроизводят подготовку, загрузку, совместное использование и сравнение с эталоном. [Тесты боя](../../SpaceBattle.Tests/Geometry/PreparedBattleTests.cs) показывают выбор формы, поворот и отказ с откатом.

## Поиск и обработка контактов R3.5

После `games.Advance(id)` поле `TickResult.Collisions` показывает результат штатного поиска. `OccupiedCells` даёт число занятых ячеек, `CandidateCount` — число уникальных пар после проверки границ. В `Contacts` попадают геометрические контакты до применения правил игры. Время указано в миллионных долях тика. По результату `TickResult.Outcome` можно отличить взаимное уничтожение последних кораблей от победы одной стороны.

[Правила поиска и группировки](../designs/collisions.md#поиск-в-кадре-r35) · [Сцены из 300 объектов](../../SpaceBattle.Tests/Geometry/SweptGridTests.cs) · [Проверки отката и исхода](../../SpaceBattle.Tests/Geometry/ContactGroupTests.cs)

## Реакции на контакт R3.6

Внутри `LocalGames.Create` подключите [таблицу с нормалями](#подготовленная-геометрия-r34) и правила игры. Если таблицу уже зарегистрировали в `new LocalGames(table.Register)`, достаточно добавить правила.

```csharp
ContactReactions.Destroy("Ship", "Ship");
ContactReactions.Bounce("Ship", "Ship", effect: "Shield", duration: 3);
ContactReactions.Ghost("Pass", duration: 3);
```

Приказ `new LocalOrder(player, "ActivateEffect", shipId, "Shield")` в тике 10 заменяет уничтожение двух кораблей отскоком в тиках 10–12. С тика 13 снова действует уничтожение. Позиции завершённого кадра сохраняются. Следующий шаг читает новую скорость. Для корабля с вычисляемой скоростью меняются только `Speed` и `Angle`.

Эффект `Pass` пропускает реакцию до выбора цели. В отчёте контакт остаётся. Модуль `Meteorites.Register` по умолчанию удаляет корабль и метеорит при столкновении. Чтобы изменить это правило, зарегистрируйте реакцию для пары `"Ship", "Meteorite"`.

[Контракт и порядок выбора](../designs/game-rules.md#подключение-реакций-r36) · [Проверка двух игр и отката](../../SpaceBattle.Tests/Geometry/ReactionTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~ReactionTests`.

## Сквозная приёмка R3.7

[Сценарий двух игр](../designs/game-rules.md#сквозной-бой-r37) объединяет движение с топливом, дозаправку, ограниченный боезапас, метеорит и временные эффекты. Отдельно проверяются дополнительное ограничение движения и сбой восстановления. Из корня решения запустите следующие проверки в PowerShell.

```powershell
dotnet test SpaceBattle.sln --filter 'FullyQualifiedName~GameRulesTests'
dotnet test SpaceBattle.sln -c Release --filter 'FullyQualifiedName~FirstProfileFitsBudgetAndFindsSimultaneousCrossings' --logger 'console;verbosity=detailed'
```

Второй запуск выводит [измерения первого профиля](../designs/collisions.md#измерения-r37). Чтобы воспроизвести [замеры](../designs/collisions.md#результаты-замеров-r37), запустите вторую команду трижды в отдельной сессии PowerShell с `$env:DOTNET_TieredCompilation = '0'`. Время зависит от компьютера и нагрузки. Тесты проверяют результаты запросов и бюджет памяти.
