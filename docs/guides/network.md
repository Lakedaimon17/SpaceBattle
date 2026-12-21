# Сервер, протокол и клиенты

[SpaceBattle](../../README.md) · [Архитектура](../architecture.md) · [План](../../ROADMAP.md)

Чтобы увидеть полный обмен без ручной настройки, начните со [сквозной проверки](#сквозная-приёмка-r59). Для собственного запуска создайте хост в приложении .NET, получите назначение через HTTP, подключите наблюдателей и запустите агентов. [Контракт сервера](../designs/server-execution.md)

- [Контрольная дуэль и кодек R5.1](#контрольная-дуэль-и-кодек-r51)
- [Приём ответов R5.2](#приём-ответов-r52)
- [Исполнение и публикация тика R5.3](#исполнение-и-публикация-тика-r53)
- [Запуск хоста R5.4.1](#запуск-хоста-r541)
- [HTTP API участия R5.4.2](#http-api-участия-r542)
- [Игровой канал WebSocket R5.4.3](#игровой-канал-websocket-r543)
- [Независимая замена EndPoint R5.4.4](#независимая-замена-endpoint-r544)
- [Квитанции и восстановление связи R5.5](#квитанции-и-восстановление-связи-r55)
- [Агенты на ПК игроков R5.6](#агенты-на-пк-игроков-r56)
- [Наблюдение за боем R5.7](#наблюдение-за-боем-r57)
- [Ожидание и измерения R5.8](#ожидание-и-измерения-r58)
- [Сквозная приёмка R5.9](#сквозная-приёмка-r59)

## Контрольная дуэль и кодек R5.1

В текущей области IoC подключите [кодек v1](../designs/server-execution.md#ответ-агента-v1) и передайте ему собранное сообщение. Лимит задаётся вторым аргументом `RegisterJson`.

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

[Дуэль](../../SpaceBattle.Tests/Integration/ControlDuelTests.cs) завершается попаданием на тике 5. [Тесты кодека](../../SpaceBattle.Tests/Integration/GameCodecTests.cs) проверяют ответы и подстановку через IoC без сетевого хоста.

## Приём ответов R5.2

Для назначенного боя `battle` ведущий задаёт длительность ожидания. Предполагается, что оба игрока уже вошли в `service`, а `pilot` управляет первой флотилией. Здесь на ответ даётся одна секунда. Ведущий может выбрать другой срок.

```csharp
var step = service.OpenStep(battle.GameId, TimeSpan.FromSeconds(1));
var move = new GameReply(step.GameId, step.Number, "Move", battle.Fleets[0].ShipId, new());
var first = step.Receive(pilot, move);
var second = step.Receive(rival, new GameReply(step.GameId, step.Number, "Skip"));
var answers = step.TakeReady();
```

При своевременных ответах обе квитанции имеют статус `Accepted`. Набор содержит приказ и явный пропуск. Если игрок молчит, ведущий вызывает `step.Poll()` по сроку и забирает набор с автоматическим пропуском. Повторная выдача возвращает `null`. Тик остаётся прежним. [Контракт приёма](../designs/server-execution.md#приём-ответов-r52) · [Проверки с управляемым временем](../../SpaceBattle.Tests/Integration/StepReceiverTests.cs).

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~StepReceiverTests|FullyQualifiedName~GameCodecTests|FullyQualifiedName~ControlDuelTests|FullyQualifiedName~AssignedOrderTests"
```

## Исполнение и публикация тика R5.3

Для нового назначенного боя `battle` получите начальный кадр и передайте оба ответа приёмнику. В этой дуэли `pilot` управляет первой флотилией, `rival` — второй. Ведущий вызывает `AdvanceStep` вместо отдельного `TakeReady`, поскольку исполнение само забирает набор.

```csharp
var id = battle.GameId;
var initial = service.GetAgentState(pilot, id);
var step = service.OpenStep(id, TimeSpan.FromSeconds(1));
var shot = new GameReply(id, initial.Battle.Number, "Fire", battle.Fleets[0].ShipId, new());
var receipt = step.Receive(pilot, shot);
step.Receive(rival, new GameReply(id, step.Number, "Skip"));
var next = service.AdvanceStep(step);
var observer = service.Observe(id);
var agent = service.GetAgentState(pilot, id);
```

При своевременных ответах `next` и `observer` показывают тик 1. Исход выстрела находится в `agent.Outcomes` и содержит исходную квитанцию. Повторный `AdvanceStep(step)` возвращает `null`. Для продолжения ведущий открывает шаг от нового кадра, пока `observer.Outcome.IsFinished` равно `false`. В контрольной дуэли после выстрела достаточно четырёх шагов с пропусками для победы на тике 5.

[Контракт исполнения](../designs/server-execution.md#приём-исполнение-и-публикация) · [Сценарии отказа и восстановления](../../SpaceBattle.Tests/Integration/StepExecutionTests.cs)

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~StepReceiverTests|FullyQualifiedName~StepExecutionTests|FullyQualifiedName~BattleResultTests|FullyQualifiedName~GameCodecTests|FullyQualifiedName~ControlDuelTests|FullyQualifiedName~AssignedOrderTests"
```

## Запуск хоста R5.4.1

В проекте с зависимостью от [SpaceBattle.Server](../../SpaceBattle.Server/SpaceBattle.Server.csproj) вызовите `StartAsync`. После запуска Kestrel слушает два свободных порта на `127.0.0.1`. В штатной конфигурации адреса доступны через свойства адаптеров.

```csharp
using SpaceBattle.Server;

await using var host = await ServerHost.StartAsync();
var game = (WebSocketGameEndpoint)host.Game;
var participation = (HttpParticipationEndpoint)host.Participation;
Console.WriteLine(game.Address);
Console.WriteLine(participation.Address);
await host.StopAsync();
```

Хост владеет обоими адаптерами. Для остановки достаточно выхода из `await using`. Явный `StopAsync()` позволяет дождаться закрытия портов раньше. [Замена одного адаптера и обработка ошибок](../designs/server-execution.md#выбор-endpoint-через-ioc).

[Интеграционные тесты](../../SpaceBattle.Tests/Integration/ServerHostTests.cs) открывают локальные соединения. Переход на WebSocket требует токен, полученный при входе. На корневом адресе доступна только проверка сеанса.

```powershell
dotnet test SpaceBattle.sln -c Release --filter FullyQualifiedName~ServerHostTests
```

## HTTP API участия R5.4.2

[Контракт 18 маршрутов](../designs/server-execution.md#http-api-и-игровой-канал) описывает JSON, коды ошибок, выдачу своей флотилии и повторы. Метод `ApplyAsync` подаёт одну заявку на запущенном хосте. Значения `login` и `password` передаёт вызывающая сторона.

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SpaceBattle.Server;

static async Task ApplyAsync(HttpClient client, string login, string password)
{
    var credentials = new { login, password };
    using var registration = await client.PostAsJsonAsync("/players", credentials);
    registration.EnsureSuccessStatusCode();
    using var session = await client.PostAsJsonAsync("/sessions", credentials);
    var auth = await session.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
    client.DefaultRequestHeaders.Authorization =
        new AuthenticationHeaderValue("Bearer", auth.GetProperty("accessToken").GetString());
    using var upload = await client.PostAsJsonAsync("/programs", new { language = "python", source = "pass" });
    var program = await upload.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
    using var application = await client.PostAsJsonAsync("/applications", new
    {
        programVersionId = program.GetProperty("id").GetGuid(),
        configurations = new[] { new { fleetCount = 2, rules = new[] { new { name = "Victory.LastFleet" } } } }
    });
    application.EnsureSuccessStatusCode();
}
```

Передайте в `ApplyAsync` клиент с `BaseAddress`, равным `participation.Address` из раздела [«Запуск хоста»](#запуск-хоста-r541), до остановки хоста. Для второго игрока используйте отдельный клиент и другую учётную запись. Когда обе заявки совместимы, оба игрока читают `GET /proposals` и вызывают `POST /proposals/{id}/confirm` без тела. После второго подтверждения `GET /proposals/{id}` возвращает общий `assignment.gameId` и собственную `assignment.fleet`.

Каждый вход выдаёт отдельный токен до остановки хоста. Для безопасного повтора защищённого POST отправьте прежний `Idempotency-Key`, путь, параметры запроса и байты тела. Новый запрос с тем же ключом даёт 409. Каталоги, токены и журнал ответов хранятся в памяти.

[Сквозной тест](../../SpaceBattle.Tests/Integration/ParticipationHttpTests.cs) проходит путь от регистрации до двух чтений результата. Тик исполняет локальный ведущий через `ServerHost.Advance`. Сеть не предоставляет клиенту эту операцию.

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~ParticipationHttpTests|FullyQualifiedName~ParticipationHostTests|FullyQualifiedName~ServerHostTests"
```

## Игровой канал WebSocket R5.4.3

После [назначения](#http-api-участия-r542) откройте по соединению для каждого игрока на игровом порту хоста. Здесь `gameAddress` равен `game.Address`, `gameId` взят из назначения, `accessToken` получен при входе. Вызывающая сторона передаёт токен отмены `cancel`.

```csharp
using System.Net.WebSockets;

using var socket = new ClientWebSocket();
socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
await socket.ConnectAsync(new Uri(gameAddress, $"games/{gameId:D}?role=agent"), cancel);
```

Сначала прочитайте `state` и `request` одного шага. Отправьте один [приказ или пропуск](../designs/server-execution.md#ответ-агента-v1) текстовым сообщением. Подставьте ID боя и номер из запроса.

```json
{"version":1,"gameId":"01234567-89ab-cdef-0123-456789abcdef","step":0,"action":"Skip"}
```

`receipt` подтверждает приём. Исход действия приходит в следующем `state.outcomes`. Первый агент запускает отсчёт. Для наблюдения любой вошедший игрок с ID боя может использовать `role=observer`. Он получает только общие состояния. [Протокол и настройка срока и очереди](../designs/server-execution.md#подписка-websocket-v1).

[Тесты канала](../../SpaceBattle.Tests/Integration/GameChannelTests.cs) проверяют два одновременных боя, права на приказы и публикацию по сроку. [Сквозная дуэль](../../SpaceBattle.Tests/Integration/ParticipationHttpTests.cs) проходит от HTTP-регистрации до выстрела через WebSocket, попадания на тике 5 и чтения итога по HTTP.

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~GameChannelTests|FullyQualifiedName~AssignedHttpPlayersFinishTheControlDuelThroughWebSocketsAndReadOneResult"
```

## Независимая замена EndPoint R5.4.4

Чтобы провести бой в одном процессе и сохранить HTTP API участия, замените только игровую фабрику при запуске. [InMemoryGameEndpoint](../../SpaceBattle.Server/InMemoryGameEndpoint.cs) принимает токен того же хоста и возвращает типизированную подписку без игрового порта.

```csharp
using SpaceBattle.Lib;
using SpaceBattle.Server;

await using var host = await ServerHost.StartAsync(() =>
    Endpoints.RegisterGame(exchange => new InMemoryGameEndpoint(exchange)));
var http = (HttpParticipationEndpoint)host.Participation;
var game = (InMemoryGameEndpoint)host.Game;
```

Через `http.Address` выполните [вход и назначение](#http-api-участия-r542). Для свежего боя подставьте полученные `accessToken` и `gameId`. Клиент читает начальное состояние и запрос первого агента, затем отправляет явный пропуск.

```csharp
using var agent = game.Subscribe(accessToken, gameId, GameRole.Agent);
var state = await agent.Messages.ReadAsync();
var request = await agent.Messages.ReadAsync();
agent.Submit(new GameReply(gameId, request.Step, "Skip"));
var receipt = await agent.Messages.ReadAsync();
```

Для наблюдения используйте `GameRole.Observer`. Наблюдатель получает общие состояния без запросов приказа. Чтобы сохранить WebSocket и заменить только участие, вызовите `Endpoints.RegisterParticipation` в настройке другого хоста. [Сквозной тест](../../SpaceBattle.Tests/Integration/EndpointReplacementTests.cs) показывает обе регистрации и сравнивает каждый тик с обычным запуском. [Контракт адаптеров](../designs/server-execution.md#выбор-endpoint-через-ioc).

```powershell
dotnet test SpaceBattle.sln -c Release --filter FullyQualifiedName~EndpointReplacementTests
```

## Квитанции и восстановление связи R5.5

После разрыва откройте новую [подписку WebSocket](#игровой-канал-websocket-r543) с тем же `gameId` и ролью. Используйте действующий токен или войдите снова под той же учётной записью. В `lastSeen` передайте номер последнего полученного `state`. Например, если вы отправили приказ на шаге 3 и потеряли соединение до квитанции, подключитесь так.

```csharp
using System.Net.WebSockets;

using var resumed = new ClientWebSocket();
resumed.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
var uri = new Uri(gameAddress, $"games/{gameId:D}?role=agent&lastSeen=3");
await resumed.ConnectAsync(uri, cancel);
```

Сервер пришлёт актуальный полный `state`. В нём `receipt` относится к шагу 3, если ответ был принят и запись сохранилась. Для открытого шага дождитесь следующего `request`. Его `receipt` относится к текущему шагу, а `remainingMs` показывает остаток исходного срока. Если бой завершён, в `state.battle.outcome` уже есть итог и запроса не будет. Наблюдатель с `role=observer` получает только общий снимок.

| Ситуация | Действие клиента |
|---|---|
| Шаг открыт, своей квитанции нет | Отправьте исходный ответ до срока |
| Квитанция потеряна, шаг уже сменился | Повторите исходный приказ с прежним номером. Пока запись хранится, сервер вернёт ту же квитанцию. Изменённый ответ получит `conflict` |
| Получен `closed` | Шаг завершён и квитанция недоступна. Сверьтесь с актуальным состоянием. После вытеснения записи этот код не позволяет установить, исполнился ли приказ |
| Получен `future` | Ответ не сохранён. Дождитесь запроса нужного шага |

В [локальном канале](#независимая-замена-endpoint-r544) используйте `game.Subscribe(accessToken, gameId, GameRole.Agent, lastSeen: 3)`. По умолчанию хост хранит квитанции открытого шага и 64 завершённых шагов каждого боя. Чтобы изменить окно, передайте при запуске `channel: new GameChannelOptions(receiptSteps: 16)`. Снимок финала и последние квитанции доступны до остановки хоста.

[Контракт и границы хранения](../designs/server-execution.md#квитанции-и-восстановление-r55) · [Проверки восстановления](../../SpaceBattle.Tests/Integration/RecoveryTests.cs) · [Три конфигурации сервера](../../SpaceBattle.Tests/Integration/EndpointReplacementTests.cs).

```powershell
dotnet test SpaceBattle.sln -c Release --filter "FullyQualifiedName~RecoveryTests|FullyQualifiedName~GameChannelTests|FullyQualifiedName~EndpointReplacementTests"
```

## Агенты на ПК игроков R5.6

Чтобы провести контрольную дуэль, выполните из корня решения следующую команду. [Тест](../../SpaceBattle.Tests/Integration/PlayerAgentTests.cs) сам поднимает локальный сервер, регистрирует участников, загружает файлы, подтверждает назначение и запускает два отдельных процесса агента.

```powershell
dotnet test SpaceBattle.sln -c Release --filter FullyQualifiedName~AssignedPythonAndJavaScriptProgramsFinishTheControlDuel
```

[aim.py](../../SpaceBattle.Agent/examples/aim.py) находит ближайший чужой корабль по видимым позициям, сравнивает направление с курсом и выбирает поворот или выстрел. Пока виден снаряд, программа пропускает шаг. [skip.js](../../SpaceBattle.Agent/examples/skip.js) всегда отправляет явный `Skip`. В начальной расстановке стрелок уже наведён. Обе программы получают один и тот же итог с попаданием на тике 5.

### Запуск с собственным назначением

1. Соберите решение командой `dotnet build SpaceBattle.sln -c Release`. Оставьте [хост](#запуск-хоста-r541) запущенным. Возьмите адреса участия и игры из `participation.Address` и `game.Address`.
2. Для каждого игрока выполните [вход, загрузку и подтверждение](#http-api-участия-r542). В поле `source` передайте весь текст своего файла, сохранив переводы строк. Укажите язык `python` для `.py` или `javascript` для `.js`. Сохраните локальный файл выбранной версии.
3. В отдельных терминалах задайте `$httpAddress`, `$gameAddress`, ID подтверждённого предложения `$proposalId` и собственный `$accessToken` из ответа на вход. Запустите агента для своего файла. Второй участник подставляет путь к своей программе.

```powershell
$agent = './SpaceBattle.Agent/bin/Release/net8.0/SpaceBattle.Agent.dll'
$file = './SpaceBattle.Agent/examples/aim.py'
$accessToken | dotnet $agent $httpAddress $gameAddress $proposalId $file
```

Для одновременного участия в двух боях передайте ещё одну пару аргументов в тот же процесс.

```powershell
$accessToken | dotnet $agent $httpAddress $gameAddress $proposalId $file $otherProposalId $otherFile
```

**Запускайте только доверенные файлы.** Интерпретатор имеет права текущего пользователя. Агент получает через HTTP именно версию из назначения и сверяет её с локальным файлом. Если после подачи заявки загружена V2, для ранее выбранной V1 нужен исходный файл V1. Токен передаётся агенту через стандартный ввод. Для локального хоста доступны `http://` и `ws://`, для адресов вне loopback агент требует `https://` и `wss://`.

### Формат программы

На каждый запрос агент запускает программу заново. Она читает из стандартного ввода один JSON-объект с полями `state` и `request`. В стандартный вывод нужно записать один [ответ v1](../designs/server-execution.md#ответ-агента-v1) размером до 16 КиБ. Вход и выход используют UTF-8.

Агент печатает сообщения сервера по одному на строку. Смотрите `gameId`, `step`, `state.outcomes` и `state.battle.outcome`. Локальное сообщение `programError` означает сбой или превышение срока. Без ответа сервер учитывает `timedOut`. У явного пропуска исход `skipped`. При разрыве связи повторите запуск с тем же назначением. Если сервер уже подтвердил ответ на текущий шаг, агент дождётся следующего состояния.

[Контракт агента](../designs/server-execution.md#агент-на-пк-игрока-r56) · [Все проверки R5.6](../../SpaceBattle.Tests/Integration/PlayerAgentTests.cs)

```powershell
dotnet test SpaceBattle.sln -c Release --filter FullyQualifiedName~PlayerAgentTests
```

## Наблюдение за боем R5.7

Соберите решение командой `dotnet build SpaceBattle.sln -c Release`. Оставьте [хост](#запуск-хоста-r541) запущенным. После [входа и назначения](#http-api-участия-r542) задайте в каждом терминале адрес WebSocket `$gameAddress`, идентификатор боя `$gameId` из `assignment.gameId` и токен вошедшего зрителя `$accessToken`. Участвовать в бою зрителю необязательно. Чтобы увидеть все тики, подключите оба клиента до запуска [агентов](#агенты-на-пк-игроков-r56).

В первом терминале запустите консоль. Каждая строка содержит ID боя, тик, число увиденных попаданий, исход, позиции объектов и события текущего тика.

```powershell
$observer = './SpaceBattle.Observer/bin/Release/net8.0/SpaceBattle.Observer.dll'
$accessToken | dotnet $observer console $gameAddress $gameId
```

Во втором терминале запустите просмотр в браузере.

```powershell
$observer = './SpaceBattle.Observer/bin/Release/net8.0/SpaceBattle.Observer.dll'
$accessToken | dotnet $observer browser $gameAddress $gameId
```

Откройте напечатанный локальный адрес на этом ПК. Оставьте процесс запущенным, пока нужна страница. Токен передаётся через стандартный ввод и остаётся у процесса наблюдателя. Каждая вкладка получает отдельную подписку только для чтения. На карте видны позиции в плоскости XY, в списке — полные ID и координаты. В контрольной дуэли на тике 5 оба клиента показывают одно попадание и победу стрелка.

При разрыве клиенты автоматически запрашивают полный снимок. Для ручного возврата можно добавить последний увиденный тик после ID боя, например `$accessToken | dotnet $observer console $gameAddress $gameId 3`. После финала консоль выводит итог и завершает работу. Страница сохраняет итог до закрытия. Остановить процесс можно через Ctrl+C. Счётчик охватывает полученные кадры текущего просмотра. При пропуске тиков промежуточные события недоступны.

[Подписка и восстановление](../designs/server-execution.md#наблюдатели-r57) · [Интеграционные проверки](../../SpaceBattle.Tests/Integration/ObserverTests.cs)

```powershell
dotnet test SpaceBattle.sln -c Release --filter FullyQualifiedName~ObserverTests
```

## Ожидание и измерения R5.8

Задайте лимиты при запуске хоста. `inputCapacity` ограничивает число одновременно обрабатываемых и ожидающих входов в один бой, `capacity` — выход каждого подписчика. Ни одно значение не меняет число мест для уже принятых ответов.

```csharp
var options = new GameChannelOptions(window: TimeSpan.FromSeconds(2), capacity: 16, inputCapacity: 1);
await using var host = await ServerHost.StartAsync(channel: options);
```

Если приходит `error` с кодом `busy`, сервер не записал эту попытку. Повторите тот же ответ до срока. [Агент](../../SpaceBattle.Agent/BattleAgent.cs) делает это автоматически, без нового запуска программы. При отключении действует [восстановление по квитанции](../designs/server-execution.md#квитанции-и-восстановление-r55).

Доверенный ведущий может вызвать `host.Signal(gameId, action)`, где `action` реализует `SpaceBattle.Lib.ICommand`. Во время ожидания событие сохраняется до фазы после приказов. Без открытого сетевого шага оно запускает один тик даже при пустом входе. Сценарий с управляемыми часами и двумя боями проверяется в [ReadinessTests](../../SpaceBattle.Tests/Integration/ReadinessTests.cs).

Для проверки и трёх повторов малого профиля выполните из корня решения после восстановления пакетов.

```powershell
dotnet test SpaceBattle.Tests -c Release --no-restore --filter "FullyQualifiedName~ReadinessTests|FullyQualifiedName~BusyRetries"
foreach ($i in 1..3) {
    dotnet test SpaceBattle.Tests -c Release --no-build --filter "FullyQualifiedName~ChannelMeasurements.Loopback|FullyQualifiedName~ChannelMeasurements.RouteWithoutTick" `
        --results-directory artifacts/r58 --logger "trx;LogFileName=profile-$i.trx"
    if ($LASTEXITCODE) { throw "Не прошёл прогон $i" }
    $results = ([xml](Get-Content -Raw "artifacts/r58/profile-$i.trx")).TestRun.Results.UnitTestResult
    $results.Output.StdOut | Set-Content "artifacts/r58/profile-$i.jsonl"
}
```

[Тест](../../SpaceBattle.Tests/Integration/ChannelMeasurements.cs) сам запускает локальный хост, два боя, по два агента и два наблюдателя на бой. В каждом отчёте три строки JSON. Поле `mixed` различает контроль и нагрузку с повторами, задержкой и одним пропуском по сроку. Поле `roundTripsPerSecond` относится к отдельному обмену повторными квитанциями без тика. В смешанной серии длительность включает ожидание срока 2 с.

Для собственных замеров читайте `host.Traffic` до и после серии. Вычитайте накопительные счётчики `Admitted`, `Busy` и `Accepted`. Максимумы `PeakInput` и `PeakOutput` действуют с запуска хоста. [Порядок измерений и баланс](../designs/server-execution.md#очереди-и-расчёт-нагрузки) · [Обработка событий](../designs/server-execution.md#ожидание-и-перегрузка-r58).

## Сквозная приёмка R5.9

Для [S1–S3](../designs/server-execution.md#очерёдность-и-приёмочные-прогоны) из каталога решения выполните команды ниже. Нужны Python и Node.js в `PATH`. Тесты сами запускают локальные хосты, агентов и наблюдателей.

```powershell
$filter = "FullyQualifiedName~ExchangeAcceptanceTests|FullyQualifiedName~EndpointReplacementTests|FullyQualifiedName~RecoveryTests|FullyQualifiedName~ReadinessTests|FullyQualifiedName~ObserverTests|FullyQualifiedName~ChannelMeasurements"
dotnet test SpaceBattle.sln -c Release --filter $filter --logger "console;verbosity=detailed"
pwsh -NoProfile -File ./scripts/verify.ps1
```

- [S1](../../SpaceBattle.Tests/Integration/ExchangeAcceptanceTests.cs) сравнивает локальную дуэль с боем программ `aim.py` и `skip.js`. Консоль и WebSocket страницы получают тики 0–5, одно попадание и победу стрелка. У каждого игрока одна запись в истории. Рейтинг стрелка равен 1020, соперника — 980. Для просмотра страницы вручную используйте [браузерный режим](#наблюдение-за-боем-r57).
- [S2](../../SpaceBattle.Tests/Integration/EndpointReplacementTests.cs) выводит решения при повторах и отказах для штатной пары и двух подстановок. Каждая дуэль даёт 10 уникальных ответов. [Восстановление](../../SpaceBattle.Tests/Integration/RecoveryTests.cs) проверяет также смену сеанса и вытеснение старой квитанции.
- [S3](../../SpaceBattle.Tests/Integration/ReadinessTests.cs) проверяет срок 100 мс на управляемых часах, событие ведущего, независимый бой и заполненный вход. [Порядок измерений](#ожидание-и-измерения-r58).
