# Участие игроков и рейтинг

[SpaceBattle](../../README.md) · [Архитектура](../architecture.md) · [План](../../ROADMAP.md)

Этот маршрут проходит через локальный сервис участия. Сохраните контексты игроков и идентификаторы между вызовами. Для работы по сети перейдите к [HTTP API](network.md#http-api-участия-r542). [Контракт участия](../designs/player-participation.md)

- [Регистрация и вход R4.1](#регистрация-и-вход-r41)
- [Загрузка программ R4.2](#загрузка-программ-r42)
- [Заявки R4.3](#заявки-r43)
- [Подбор и согласие R4.4](#подбор-и-согласие-r44)
- [Назначение и создание боя R4.5](#назначение-и-создание-боя-r45)
- [Приказы участников R4.6](#приказы-участников-r46)
- [Результаты и статистика R4.7](#результаты-и-статистика-r47)
- [Рейтинг и отказ R4.8](#рейтинг-и-отказ-r48)
- [Замена системы рейтинга R4.8.1](#замена-системы-рейтинга-r481)
- [Сквозная приёмка участия R4.9](#сквозная-приёмка-участия-r49)

## Регистрация и вход R4.1

Создайте один экземпляр [LocalParticipation](../../SpaceBattle.Lib/Composition/LocalParticipation.cs) для игроков, которые участвуют в нескольких боях. Встроенное хранилище живёт в памяти этого экземпляра. При перезапуске приложения записи теряются.

```csharp
using SpaceBattle.Lib;

static PlayerContext RegisterAndLogin(LocalParticipation service, string login, string password)
{
    service.Register(login, password);
    return service.Login(login, password);
}
```

При повторном входе достаточно вызвать `service.Login(login, password)`. Полученный контекст принадлежит этому сервису. Вызов `service.RequirePlayer(context)` проверяет его и возвращает ID. Право на действие в конкретной игре проверяется отдельно. При [назначении](#назначение-и-создание-боя-r45) ведущий создаёт флотилии и выдаёт права внутри боя. Для приказа передайте этот контекст через [PlayerOrder](#приказы-участников-r46).

[Контракт и подмена хранилища](../designs/player-participation.md#регистрация-и-вход-r41) · [Проверки](../../SpaceBattle.Tests/Integration/PlayerIdentityTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~PlayerIdentityTests`.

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

Общая проверка текста выполняется и для нового языка. [Контракт и ограничения](../designs/player-participation.md#загрузка-и-версии-программ-r42) · [Тесты загрузки и изоляции](../../SpaceBattle.Tests/Integration/PlayerProgramTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~PlayerProgramTests`.

## Заявки R4.3

С контекстом `player` и версией `v1` из [шага загрузки](#загрузка-программ-r42) можно подать несколько заявок. Каждая заявка хранит отдельный набор вариантов боя.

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

Дополнительное правило регистрируется при создании сервиса. В этой конфигурации условие ничьей по времени заменяет стандартное условие победы в выбранной конфигурации.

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

Подготовка проверяет параметры. Действие `prepared.Configure` предназначено для вызова внутри настройки отдельной игры. Подбор описан в [R4.4](#подбор-и-согласие-r44). Создание игры показано в [R4.5](#назначение-и-создание-боя-r45). [Контракт и встроенные правила](../designs/player-participation.md#заявки-и-прекращение-участия-r43) · [Тесты](../../SpaceBattle.Tests/Integration/ApplicationTests.cs).

## Подбор и согласие R4.4

Ведущий вызывает `Match()` для подбора одного состава. Игроки видят свои предложения через `GetProposals` и подтверждают конкретный ID. Для вызова нужны два контекста одного сервиса и версии программ их владельцев.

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

По умолчанию подбор учитывает каждую пару участников [завершённых и записанных боёв](#результаты-и-статистика-r47). Для своей истории можно заменить источник через `Matchmaking.RegisterHistory`. В переданной истории одна пара встречалась дважды.

```csharp
var history = new MatchHistory();
var withHistory = new LocalParticipation(() =>
    Matchmaking.RegisterHistory(() => history));
var a = withHistory.Register("pilot-a", "demo-a");
var b = withHistory.Register("pilot-b", "demo-b");
history = new MatchHistory((a, b), (b, a));
```

Для своей стратегии реализуйте `IMatchStrategy.Select` и вызовите `Matchmaking.Register(strategy)` в настройке сервиса. [Контракт](../designs/player-participation.md#подбор-и-согласие-r44) · [Тесты](../../SpaceBattle.Tests/Integration/MatchmakingTests.cs).

## Назначение и создание боя R4.5

После согласия обоих участников в [R4.4](#подбор-и-согласие-r44) ведущий выбирает ID назначения и игры. Сохраните эти ID до вызова, чтобы повторить запрос при потере ответа.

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

[Контракт назначения и отката](../designs/player-participation.md#назначение-и-отзыв) · [Интеграционные тесты](../../SpaceBattle.Tests/Integration/AssignmentTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~AssignmentTests`.

## Приказы участников R4.6

Ведущий передаёт в `service.Advance` приказы игроков из одного назначения. В бою из [R4.5](#назначение-и-создание-боя-r45) после первого движения можно запустить длительное действие и выполнить его первый повтор.

```csharp
var start = new PlayerOrder(playerA, "Start", fleet.ShipId, "Move");
var started = service.Advance(battle.GameId, start);
var next = service.Advance(battle.GameId);
```

Участника определяет контекст входа. Для запуска требуется `Start.Move`, для разового движения — `Move`. Если хотя бы у одного игрока нет полномочий, ведущий получает `UnauthorizedAccessException`. Тик не начинается, очередь сохраняется. Прямой вызов `service.Games.Advance` с `LocalOrder` предназначен для доверенного ведущего, который уже подтвердил личности участников.

[Контракт приказа](../designs/player-participation.md#от-назначения-до-приказа) · [Проверки изоляции, очередей и дозаправки](../../SpaceBattle.Tests/Integration/AssignedOrderTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~AssignedOrderTests`.

## Результаты и статистика R4.7

После финального тика назначенного боя сервис автоматически записывает исход, состав и правила. Для стандартной дуэли с начальной расстановкой из R4.5 можно сразу после `Assign` выполнить выстрел первым кораблём. В этой расстановке `playerA` занимает первую флотилию.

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

[Контракт публикации](../designs/player-participation.md#итог-и-повтор-записи) · [Сценарии победы, ничьей и отказа записи](../../SpaceBattle.Tests/Integration/BattleResultTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~BattleResultTests`.

## Рейтинг и отказ R4.8

После регистрации у каждого игрока 1000 очков. В дуэли из [R4.7](#результаты-и-статистика-r47) победитель получит 1020, проигравший — 980. Таблицу можно прочитать из любого контекста этого сервиса.

```csharp
foreach (var entry in service.GetRatingTable(playerA))
    Console.WriteLine($"{entry.PlayerId} — {entry.Rating}");
```

Результат, статистика и рейтинг публикуются вместе. Повтор `RetryResult` после успешной записи сохраняет очки. Если у игрока 1000, а у соперника 500, игрок может подтвердить предложение или отказаться. При 501 очке у единственного соперника вызов `DeclineProposal` даст `UnauthorizedAccessException`, предложение останется открытым.

Чтобы оставить штатный расчёт и разрешить свободный отказ, подключите только `Matchmaking.RegisterDeclinePolicy`. При такой настройке сервис дополнительно начисляет одно очко каждому участнику за сыгранный бой.

```csharp
var custom = new LocalParticipation(() =>
{
    Matchmaking.RegisterDeclinePolicy((_, _) => true);
    Ratings.Register((id, _, previous) => checked(previous[id] + 1));
});
```

[Правила рейтинга и отказа](../designs/player-participation.md#рейтинг-и-право-отказа-r48) · [Проверки](../../SpaceBattle.Tests/Integration/RatingTests.cs). Для отдельного прогона выполните `dotnet test SpaceBattle.sln --filter FullyQualifiedName~RatingTests`.

## Замена системы рейтинга R4.8.1

Выберите уровень замены при создании `LocalParticipation`. Сервис хранит собственное состояние до конца работы.

| Что меняется | Что зарегистрировать |
|---|---|
| Только начисление очков | `Ratings.Register(rule)`. Сохраняются стандартный старт, таблица и проверка порога. |
| Стартовое состояние, расчёт, порядок строк и право отказа | `Ratings.RegisterSystem(factory)`. Фабрика возвращает начальный [IRatingSystem](../../SpaceBattle.Lib/Participation/IRatingSystem.cs). |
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

[Контракт замены](../designs/player-participation.md#замена-системы-рейтинга-r481) · [Интеграционные проверки двух систем](../../SpaceBattle.Tests/Integration/RatingTests.cs)

## Сквозная приёмка участия R4.9

Из каталога с `SpaceBattle.sln` запустите [три проверки](../../SpaceBattle.Tests/Integration/ParticipationAcceptanceTests.cs).

```powershell
dotnet test SpaceBattle.sln --filter FullyQualifiedName~ParticipationAcceptanceTests
```

В двух вариантах [сценария](../designs/player-participation.md#сквозная-приёмка-r49) игрок P подаёт заявки с версией V1, затем загружает V2. В назначениях P–Q и P–R остаётся V1. Один приказ движения с тем же ID корабля проходит в первом бою и отклоняется во втором до начала тика. Выход P из подбора отменяет третье предложение. Действующие игры продолжаются.

P побеждает Q выстрелом. Повторная доставка сохраняет одну запись о победе. В тренировочном бою P поворачивает корабль, а движение R завершает бой ничьей. Для следующего подбора P подаёт новую заявку с V2.

| Конфигурация | Итоговые очки P / Q / R | Следующая пара |
|---|---|---|
| Штатная | 1020 / 980 / 1000 | Q и R ещё не встречались |
| Тестовая с приоритетом реванша | 1012 / 1001 / 1003 | Q и P встречались один раз |

Третья проверка вызывает ошибку после движения и списания топлива. Позиция и запас восстанавливаются до вызова обработчика. Затем отложенный шаг `Start.Move` выполняется на том же корабле. Снимок соседнего боя не меняется.
