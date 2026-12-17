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

Движение с топливом подключается вызовом `FuelMovement.Register(2)` в настройке одной игры. [Контракт движения](docs/designs/movement-rules.md) описывает поля корабля и тариф. Команда `dotnet test SpaceBattle.sln --filter FullyQualifiedName~Fuel` запускает [проверки команд](SpaceBattle.Tests/CommandTests/FuelCommandTests.cs) и [сценарии двух игр](SpaceBattle.Tests/Integration/FuelMovementTests.cs), включая сбои списания и отправки повтора.

Для корабля с `Speed` каждое чтение `Velocity` заново вычисляет вектор из текущих `Speed` и `Angle`. Снаряд и корабль без `Speed` используют заданный вектор. Вызов `ComputedVelocity.Register()` при настройке `LocalGames.Create` делает `Speed` обязательным для всех кораблей этой игры. Команда `dotnet test SpaceBattle.sln --filter FullyQualifiedName~CodeGeneration` проверяет [фабрики и кеш](SpaceBattle.Tests/CommandTests/CodeGenerationFactoryTests.cs), [движение двух игр и подключение новой способности](SpaceBattle.Tests/Integration/CodeGenerationTests.cs). [Контракт модуля](docs/designs/code-generation.md) описывает ключи и область регистраций.

## Игровые правила R3.3

Внутри настройки `LocalGames.Create` подключите нужные модули. В этом примере корабль тратит две единицы топлива за шаг. Эффект `DoubleTurn` удваивает поворот в течение трёх тиков после активации.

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

[Контракты модулей](docs/designs/game-rules.md#подключение-правил-r33) · [Пример двух игр](SpaceBattle.Tests/Integration/GameRulesTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~GameRulesTests`. Контакты метеоритов входят в [R3.6](ROADMAP.md#r36-сменные-реакции-и-декораторы).

## Подготовленная геометрия R3.4

[Профиль и формат файла](docs/designs/collisions.md#подключение-r34) задают предел движения и каталог форм. Подготовьте файл один раз при выпуске версии профиля. Загрузите его до создания игр.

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

Чтобы подключить таблицу только к одной игре, вызовите `table.Register()` внутри `Create`. Без регистрации сохраняется дуэль по радиусам. [Тесты таблицы](SpaceBattle.Tests/Geometry/CollisionTableTests.cs) воспроизводят подготовку, загрузку, совместное использование и сравнение с эталоном. [Тесты боя](SpaceBattle.Tests/Geometry/PreparedBattleTests.cs) показывают выбор формы, поворот и отказ с откатом.

## Поиск и обработка контактов R3.5

После `games.Advance(id)` поле `TickResult.Collisions` показывает результат штатного поиска. `OccupiedCells` даёт число занятых ячеек, `CandidateCount` — число уникальных пар после проверки границ. В `Contacts` попадают геометрические контакты до применения правил игры. Время указано в миллионных долях тика. По результату `TickResult.Outcome` можно отличить взаимное уничтожение последних кораблей от победы одной стороны.

[Правила поиска и группировки](docs/designs/collisions.md#поиск-в-кадре-r35) · [Сцены из 300 объектов](SpaceBattle.Tests/Geometry/SweptGridTests.cs) · [Проверки отката и исхода](SpaceBattle.Tests/Geometry/ContactGroupTests.cs)

## Реакции на контакт R3.6

Внутри `LocalGames.Create` подключите [таблицу с нормалями](#подготовленная-геометрия-r34) и правила игры. Если таблицу уже зарегистрировали в `new LocalGames(table.Register)`, достаточно добавить правила.

```csharp
ContactReactions.Destroy("Ship", "Ship");
ContactReactions.Bounce("Ship", "Ship", effect: "Shield", duration: 3);
ContactReactions.Ghost("Pass", duration: 3);
```

Приказ `new LocalOrder(player, "ActivateEffect", shipId, "Shield")` в тике 10 заменяет уничтожение двух кораблей отскоком в тиках 10–12. С тика 13 снова действует уничтожение. Позиции завершённого кадра сохраняются. Следующий шаг читает новую скорость. Для корабля с вычисляемой скоростью меняются только `Speed` и `Angle`.

Эффект `Pass` пропускает реакцию до выбора цели. В отчёте контакт остаётся. Модуль `Meteorites.Register` по умолчанию удаляет корабль и метеорит при столкновении. Чтобы изменить это правило, зарегистрируйте реакцию для пары `"Ship", "Meteorite"`.

[Контракт и порядок выбора](docs/designs/game-rules.md#подключение-реакций-r36) · [Примеры двух игр и отката](SpaceBattle.Tests/Geometry/ReactionTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~ReactionTests`.

## Сквозная приёмка R3.7

[Сценарий двух игр](docs/designs/game-rules.md#сквозной-бой-r37) объединяет движение с топливом, дозаправку, ограниченный боезапас, метеорит и временные эффекты. Отдельно проверяются дополнительное ограничение движения и сбой восстановления. Из корня решения запустите следующие проверки в PowerShell.

```powershell
dotnet test SpaceBattle.sln --filter 'FullyQualifiedName~GameRulesTests'
dotnet test SpaceBattle.sln -c Release --filter 'FullyQualifiedName~FirstProfileFitsBudgetAndFindsSimultaneousCrossings' --logger 'console;verbosity=detailed'
```

Второй запуск выводит [измерения первого профиля](docs/designs/collisions.md#измерения-r37). Для повторения [серии замеров](docs/designs/collisions.md#результаты-замеров-r37) запустите вторую команду трижды в отдельной сессии PowerShell с `$env:DOTNET_TieredCompilation = '0'`. Время зависит от компьютера и нагрузки. Тесты проверяют результаты запросов и бюджет памяти.

## Регистрация и вход R4.1

Создайте один экземпляр [LocalParticipation](SpaceBattle.Lib/Composition/LocalParticipation.cs) для игроков, которые участвуют в нескольких боях. Встроенное хранилище живёт в памяти этого экземпляра. При перезапуске приложения записи теряются.

```csharp
using SpaceBattle.Lib;

static PlayerContext RegisterAndLogin(LocalParticipation service, string login, string password)
{
    service.Register(login, password);
    return service.Login(login, password);
}
```

При повторном входе достаточно вызвать `service.Login(login, password)`. Полученный контекст принадлежит этому сервису. Вызов `service.RequirePlayer(context)` проверяет его и возвращает ID. Право на действие в конкретной игре проверяется отдельно. При [назначении](#назначение-и-создание-боя-r45) ведущий создаёт флотилии и выдаёт права внутри боя. Для приказа передайте этот контекст через [PlayerOrder](#приказы-участников-r46).

[Контракт и подмена хранилища](docs/designs/player-participation.md#регистрация-и-вход-r41) · [Проверки](SpaceBattle.Tests/Integration/PlayerIdentityTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~PlayerIdentityTests`.

## Загрузка программ R4.2

Используйте контекст, который вернул `service.Login`. По умолчанию принимаются исходные тексты Python и JavaScript размером до 65 536 байт UTF-8 включительно. Сервис проверяет текстовый формат, сохраняет отступы и переводы строк. Загрузка не проверяет синтаксис языка и не запускает программу.

```csharp
var v1 = service.UploadProgram(player, "python", "print(1)");
var v2 = service.UploadProgram(player, "python", "print(2)");
var original = service.GetProgram(player, v1.Id); // print(1)
var latest = service.GetLatestProgram(player);   // v2
```

До первой загрузки `GetLatestProgram` возвращает `null`. При отказе предыдущие версии и их номера сохраняются. Версии доступны владельцу до освобождения сервиса. Для своего формата подключите проверку при создании экземпляра.

```csharp
var custom = new LocalParticipation(() =>
    ProgramValidators.Register("route", source =>
    {
        if (source != "WAIT") throw new FormatException("Expected WAIT.");
    }));
```

Общая проверка текста выполняется и для нового языка. [Контракт и ограничения](docs/designs/player-participation.md#загрузка-и-версии-программ-r42) · [Тесты загрузки и изоляции](SpaceBattle.Tests/Integration/PlayerProgramTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~PlayerProgramTests`.

## Заявки R4.3

С контекстом `player` и версией `v1` из предыдущего примера можно подать несколько заявок. Каждая заявка хранит отдельный набор вариантов боя.

```csharp
var victory = new RuleDescriptor("Victory.LastFleet");
var standard = new BattleConfiguration(2, [victory]);
var fuel = new BattleConfiguration(2, [victory, new("FuelMovement", ("Cost", "2"))]);

var first = service.SubmitApplication(player, v1.Id, standard, fuel);
var second = service.SubmitApplication(player, v1.Id, fuel);
service.WithdrawApplication(player, first.Id);
var active = service.GetApplication(player, second.Id); // Active
service.StopParticipation(player);
var history = service.GetApplications(player); // обе заявки отозваны
```

Полученные ранее снимки сохраняют своё состояние. Для повторного участия подайте новую заявку. Запущенные игры продолжаются.

Дополнительное правило регистрируется при создании сервиса. В примере условие ничьей по времени заменяет стандартное условие победы в выбранной конфигурации.

```csharp
var timed = new LocalParticipation(() =>
    BattleRules.Register("Victory.TimeLimit", parameters =>
    {
        var ticks = parameters.Integer("Ticks", 1);
        Func<object[], object> evaluate = _ =>
            Ioc.Resolve<long>("Battle.Time") >= ticks ? BattleOutcome.Draw : BattleOutcome.InProgress;
        return () => Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.Evaluate", evaluate).Execute();
    }));
var limit = new BattleConfiguration(2, [new("Victory.TimeLimit", ("Ticks", "10"))]);
var prepared = timed.PrepareConfiguration(limit);
```

Подготовка проверяет параметры. Действие `prepared.Configure` предназначено для вызова внутри настройки отдельной игры. Подбор описан в [R4.4](#подбор-и-согласие-r44). Создание игры показано в [R4.5](#назначение-и-создание-боя-r45). [Контракт и встроенные правила](docs/designs/player-participation.md#заявки-и-прекращение-участия-r43) · [Тесты](SpaceBattle.Tests/Integration/ApplicationTests.cs).

## Подбор и согласие R4.4

Ведущий вызывает `Match()` для подбора одного состава. Игроки видят свои предложения через `GetProposals` и подтверждают конкретный ID. Пример использует два контекста одного сервиса и версии программ их владельцев.

```csharp
var duel = new BattleConfiguration(2, [new("Victory.LastFleet")]);
service.SubmitApplication(playerA, programA.Id, duel);
service.SubmitApplication(playerB, programB.Id, duel);

var proposal = service.Match();
if (proposal is not null)
{
    service.ConfirmProposal(playerA, proposal.Id);
    service.ConfirmProposal(playerB, proposal.Id);
    var agreed = service.GetProposal(playerA, proposal.Id); // Confirmed
}
```

При отсутствии подходящего состава `Match()` возвращает `null`. Ведущий может повторить вызов после изменения очереди. Сервис выбирает наименьшую сумму прошлых встреч по всем парам. При равенстве преимущество у более ранних заявок.

До назначения участник с [правом отказа](#рейтинг-и-отказ-r48) может вызвать `service.DeclineProposal(playerA, proposal.Id)` со своим контекстом. Заявки остаются активными. Тот же набор ID больше не предлагается. Чтобы снять заявку, вызовите `WithdrawApplication`. Чтобы прекратить подбор по всем своим заявкам, вызовите `StopParticipation`.

По умолчанию подбор учитывает каждую пару участников [завершённых и записанных боёв](#результаты-и-статистика-r47). Для своей истории можно заменить источник через `Matchmaking.RegisterHistory`. В примере одна пара встречалась дважды.

```csharp
var history = new MatchHistory();
var withHistory = new LocalParticipation(() =>
    Matchmaking.RegisterHistory(() => history));
var a = withHistory.Register("pilot-a", "demo-a");
var b = withHistory.Register("pilot-b", "demo-b");
history = new MatchHistory((a, b), (b, a));
```

Для своей стратегии реализуйте `IMatchStrategy.Select` и вызовите `Matchmaking.Register(strategy)` в настройке сервиса. [Контракт](docs/designs/player-participation.md#подбор-и-согласие-r44) · [Тесты](SpaceBattle.Tests/Integration/MatchmakingTests.cs).

## Назначение и создание боя R4.5

После согласия обоих участников из примера R4.4 ведущий выбирает ID назначения и игры. Сохраните эти ID до вызова, чтобы повторить запрос при потере ответа.

```csharp
if (proposal is not null)
{
    var assignmentId = Guid.NewGuid();
    var gameId = Guid.NewGuid();
    var battle = service.Assign(assignmentId, proposal.Id, gameId);
    var initial = service.Games.State(battle.GameId);
    var fleet = battle.Fleets.Single(f => f.PlayerId == playerA.PlayerId);
    var move = new PlayerOrder(playerA, "Move", fleet.ShipId);
    var tick = service.Advance(battle.GameId, move);

    var sameBattle = service.Assign(assignmentId, proposal.Id, gameId);
    var forPlayer = service.GetProposal(playerA, proposal.Id).Assignment;
}
```

Повтор возвращает прежнее назначение и сохраняет номер тика. Игрок видит назначение в своём предложении. После выхода из подбора начатый бой продолжается. Каждый участник получает корабль, а при правиле `Refueling` ещё и заправщик.

[Контракт назначения и отката](docs/designs/player-participation.md#назначение-и-отзыв) · [Интеграционные тесты](SpaceBattle.Tests/Integration/AssignmentTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~AssignmentTests`.

## Приказы участников R4.6

Ведущий передаёт в `service.Advance` приказы игроков из одного назначения. В примере R4.5 после первого движения можно запустить длительное действие и выполнить его первый повтор.

```csharp
var start = new PlayerOrder(playerA, "Start", fleet.ShipId, "Move");
var started = service.Advance(battle.GameId, start);
var next = service.Advance(battle.GameId);
```

Участника определяет контекст входа. Для запуска требуется `Start.Move`, для разового движения — `Move`. Если хотя бы у одного игрока нет полномочий, ведущий получает `UnauthorizedAccessException`. Тик не начинается, очередь сохраняется. Прямой вызов `service.Games.Advance` с `LocalOrder` предназначен для доверенного ведущего, который уже подтвердил личности участников.

[Контракт приказа](docs/designs/player-participation.md#от-назначения-до-приказа) · [Проверки изоляции, очередей и дозаправки](SpaceBattle.Tests/Integration/AssignedOrderTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~AssignedOrderTests`.

## Результаты и статистика R4.7

После финального тика назначенного боя сервис автоматически записывает исход, состав и правила. Для стандартной дуэли с начальной расстановкой из R4.5 можно сразу после `Assign` выполнить выстрел первым кораблём. В этом примере `playerA` занимает первую флотилию.

```csharp
var ship = battle.Fleets[0].ShipId;
var final = service.Advance(battle.GameId, new PlayerOrder(playerA, "Fire", ship));
while (!final.Outcome.IsFinished)
    final = service.Advance(battle.GameId);

var result = service.GetResult(playerA, battle.GameId);
var games = service.GetHistory(playerA);
var stats = service.GetStatistics(playerA);
Console.WriteLine($"{result.Outcome.Status}, сыграно {stats.Played}, побед {stats.Wins}");
```

Если запись статистики завершилась исключением, после устранения причины вызовите `service.RetryResult(battle.GameId)`. Ведущий использует сохранённый итог уже освобождённой игры. При повторной доставке `service.RecordResult(battle.GameId, final)` возвращает прежнюю запись без повторного начисления. История, статистика и ожидающие записи хранятся в памяти экземпляра `LocalParticipation`.

[Контракт публикации](docs/designs/player-participation.md#итог-и-повтор-записи) · [Сценарии победы, ничьей и отказа записи](SpaceBattle.Tests/Integration/BattleResultTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~BattleResultTests`.

## Рейтинг и отказ R4.8

После регистрации у каждого игрока 1000 очков. В дуэли из примера R4.7 победитель получит 1020, проигравший — 980. Таблицу можно прочитать из любого контекста этого сервиса.

```csharp
foreach (var entry in service.GetRatingTable(playerA))
    Console.WriteLine($"{entry.PlayerId} — {entry.Rating}");
```

Результат, статистика и рейтинг публикуются вместе. Повтор `RetryResult` после успешной записи сохраняет очки. Если у игрока 1000, а у соперника 500, игрок может подтвердить предложение или отказаться. При 501 очке у единственного соперника вызов `DeclineProposal` даст `UnauthorizedAccessException`, предложение останется открытым.

Чтобы оставить штатный расчёт и разрешить свободный отказ, подключите только `Matchmaking.RegisterDeclinePolicy`. В следующем примере сервис дополнительно начисляет одно очко каждому участнику за сыгранный бой.

```csharp
var custom = new LocalParticipation(() =>
{
    Matchmaking.RegisterDeclinePolicy((_, _) => true);
    Ratings.Register((id, _, previous) => checked(previous[id] + 1));
});
```

[Правила рейтинга и отказа](docs/designs/player-participation.md#рейтинг-и-право-отказа-r48) · [Проверки](SpaceBattle.Tests/Integration/RatingTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~RatingTests`.

## Замена системы рейтинга R4.8.1

Выберите уровень замены при создании `LocalParticipation`. Сервис хранит собственное состояние до конца работы.

| Что меняется | Что зарегистрировать |
|---|---|
| Только начисление очков | `Ratings.Register(rule)`. Сохраняются стандартный старт, таблица и проверка порога. |
| Стартовое состояние, расчёт, порядок строк и право отказа | `Ratings.RegisterSystem(factory)`. Фабрика возвращает начальный [IRatingSystem](SpaceBattle.Lib/Participation/IRatingSystem.cs). |
| Только разрешение на отказ | `Matchmaking.RegisterDeclinePolicy(policy)`. Явная политика имеет приоритет над выбранной системой. |

Например, можно учитывать лиги вместо очков. Участник начинает в бронзовой лиге и после победы попадает в золотую. Право отказа возникает при встрече разных лиг.

```csharp
using System.Collections.Immutable;
using SpaceBattle.Lib;

var service = new LocalParticipation(() =>
    Ratings.RegisterSystem(() => new Leagues(ImmutableDictionary<string, string>.Empty)));

sealed record Leagues(ImmutableDictionary<string, string> Members) : IRatingSystem
{
    public IRatingSystem Enroll(string id) => Members.ContainsKey(id)
        ? this : this with { Members = Members.Add(id, "Bronze") };

    public IRatingSystem After(BattleResult result) => result.Outcome.Winner is string winner
        ? this with { Members = Members.SetItem(winner, "Gold") } : this;

    public IEnumerable<RatingEntry> Table() => Members
        .Select(p => new RatingEntry(p.Key, p.Value == "Gold" ? 1 : 2) { Label = p.Value })
        .OrderBy(row => row.Rating).ThenBy(row => row.PlayerId, StringComparer.Ordinal);

    public bool CanDecline(string id, MatchProposal proposal) =>
        proposal.Applications.Any(a => Members[a.PlayerId] != Members[id]);
}
```

Чтение остаётся прежним через `service.GetRatingTable(playerA)`. Здесь `Rating` задаёт номер лиги, а `Label` — её название. Система сама определяет, нужна ли ей числовая формула. Возвращайте новые неизменяемые снимки из `Enroll` и `After`. При ошибке статистики или повторной доставке сервис сохраняет согласованность результата и таблицы.

[Контракт замены](docs/designs/player-participation.md#замена-системы-рейтинга-r481) · [Интеграционные проверки двух систем](SpaceBattle.Tests/Integration/RatingTests.cs)

## Сквозная приёмка участия R4.9

Из каталога с `SpaceBattle.sln` запустите [три проверки](SpaceBattle.Tests/Integration/ParticipationAcceptanceTests.cs).

```powershell
dotnet test SpaceBattle.sln --filter FullyQualifiedName~ParticipationAcceptanceTests
```

В двух вариантах [сценария](docs/designs/player-participation.md#сквозная-приёмка-r49) игрок P подаёт заявки с версией V1, затем загружает V2. В назначениях P–Q и P–R остаётся V1. Один приказ движения с тем же ID корабля проходит в первом бою и отклоняется во втором до начала тика. Выход P из подбора отменяет третье предложение. Действующие игры продолжаются.

P побеждает Q выстрелом. Повторная доставка сохраняет одну запись о победе. В тренировочном бою P поворачивает корабль, а движение R завершает бой ничьей. Для следующего подбора P подаёт новую заявку с V2.

| Конфигурация | Итоговые очки P / Q / R | Следующая пара |
|---|---|---|
| Штатная | 1020 / 980 / 1000 | Q и R ещё не встречались |
| Тестовая с приоритетом реванша | 1012 / 1001 / 1003 | Q и P встречались один раз |

Третья проверка вызывает ошибку после движения и списания топлива. Позиция и запас восстанавливаются до вызова обработчика. Затем отложенный шаг `Start.Move` выполняется на том же корабле. Снимок соседнего боя не меняется.

## Контрольная дуэль и кодек R5.1

В текущей области IoC подключите [кодек v1](docs/designs/server-execution.md#ответ-агента-v1) и передайте ему собранное сообщение. Лимит задаётся вторым аргументом `RegisterJson`.

```csharp
var schema = new GameReplySchema();
GameCodecs.RegisterJson(schema);
var codec = Ioc.Resolve<IGameCodec>("Endpoint.Codec");
var bytes = codec.Encode(new GameReply(Guid.NewGuid(), 0, "Skip"));
var reply = codec.Decode(new System.Buffers.ReadOnlySequence<byte>(bytes));
```

Для проверки из корня решения выполните

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~ControlDuelTests|FullyQualifiedName~GameCodecTests"
```

[Дуэль](SpaceBattle.Tests/Integration/ControlDuelTests.cs) завершается попаданием на тике 5. [Тесты кодека](SpaceBattle.Tests/Integration/GameCodecTests.cs) проверяют ответы и подстановку через IoC без сетевого хоста.

## Приём ответов R5.2

Для назначенного боя `battle` ведущий задаёт длительность ожидания. В примере оба игрока уже вошли в `service`, а `pilot` управляет первой флотилией. Значение в одну секунду выбрано для примера.

```csharp
var step = service.OpenStep(battle.GameId, TimeSpan.FromSeconds(1));
var move = new GameReply(step.GameId, step.Number, "Move", battle.Fleets[0].ShipId, new());
var first = step.Receive(pilot, move);
var second = step.Receive(rival, new GameReply(step.GameId, step.Number, "Skip"));
var answers = step.TakeReady();
```

При своевременных ответах обе квитанции имеют статус `Accepted`. Набор содержит приказ и явный пропуск. Если игрок молчит, ведущий вызывает `step.Poll()` по сроку и забирает набор с автоматическим пропуском. Повторная выдача возвращает `null`. Тик остаётся прежним. [Контракт приёма](docs/designs/server-execution.md#приём-ответов-r52) · [Проверки с управляемым временем](SpaceBattle.Tests/Integration/StepReceiverTests.cs).

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~StepReceiverTests|FullyQualifiedName~GameCodecTests|FullyQualifiedName~ControlDuelTests|FullyQualifiedName~AssignedOrderTests"
```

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
