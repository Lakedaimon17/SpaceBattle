# Грабли SpaceBattle

Перед изменением найди симптом или имя компонента. В каждой записи есть способ воспроизвести ошибку и проверить исправление. Результаты приёмки и следующие задачи приведены в [плане](ROADMAP.md).

[IoC и изоляция](#ioc-и-изоляция) · [Действия и откат](#действия-и-откат) · [Движение и контакты](#движение-и-контакты) · [Сборка тестов](#сборка-тестов) · [Программы игроков](#программы-игроков) · [Правила заявок](#правила-заявок) · [Подбор и согласие](#подбор-и-согласие) · [Как обновлять](#как-обновлять)

## IoC и изоляция

### G01. Зависимость не найдена или фабрика не приводится к ожидаемому типу

**Причина.** `IoC.Register` возвращает команду регистрации. Без её исполнения ключ не появится. Для значимых типов, включая `double` и `BattleOutcome`, компилятор может вывести делегат с конкретным типом результата. IoC не может привести его к `Func<object[], object>`.

**Решение.** Явно задай `Func<object[], object>` и выполни команду в нужной области.

```csharp
Func<object[], object> factory = _ => 2.0;
Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.CellSize", factory).Execute();
```

**Проверка.** [SweptGridTests.cs](SpaceBattle.Tests/Geometry/SweptGridTests.cs) · `InvalidCellSizeCannotStartSearch`. При нулевом размере должна сработать проверка размера ячейки. Ошибка приведения делегата означает, что до неё выполнение не дошло. [ApplicationTests.cs](SpaceBattle.Tests/Integration/ApplicationTests.cs) · `NewVictoryConditionAffectsOnlyTheConfiguredGame`. Фабрика `Battle.Evaluate` должна вернуть ничью на втором тике только в игре с ограничением времени.

В [RatingTests.cs](SpaceBattle.Tests/Integration/RatingTests.cs) · `OnlyThePlayerDecidesWhetherToDecline` проверь также фабрику с выбором между победой и ничьей. Оба варианта имеют тип `BattleOutcome`. Явный тип переменной `evaluate` обеспечивает упаковку результата и позволяет дойти до проверки порога.

### G02. После регистрации игрока другой компонент видит пустой каталог

**Причина.** Фабрика `Participation.Identity` создаёт новое хранилище при каждом разрешении ключа.

**Решение.** Создай хранилище один раз при настройке [LocalParticipation](SpaceBattle.Lib/Composition/LocalParticipation.cs). Замкни этот экземпляр в фабрике. У другого сервиса должен быть свой каталог.

**Проверка.** [PlayerIdentityTests.cs](SpaceBattle.Tests/Integration/PlayerIdentityTests.cs) · `TheDefaultRegistrationSharesOneStoreWithinTheServiceScope`. Дважды разреши ключ, сравни экземпляры и проверь вход через каталог, полученный до регистрации.

### G03. После вложенного вызова команда выполняется в чужой игре

**Причина.** При исключении из команды или обработчика управление минует ручное восстановление области IoC.

**Решение.** Входи в область через `using var entered = GameScopes.Enter(scope)`. Сверяй восстановление именно с областью вызывающей стороны, которая сама может принадлежать игре.

**Проверка.** [LocalGamesTests.cs](SpaceBattle.Tests/Integration/LocalGamesTests.cs) · `NestedOrderRestoresBWhenActionOrItsHandlerThrows`. Из B вызови A и по очереди вызови сбой действия и обработчика.

### G04. Обе игры читают одну скорость после замены геттера только в B

**Причина.** Общая фабрика захватила стратегию свойства из области, где создавался адаптер.

**Решение.** В каталоге переиспользуй фабрику. Адаптер привязывай к конкретному объекту, стратегию чтения разрешай в активной области при обращении к свойству.

**Проверка.** [CodeGenerationFactoryTests.cs](SpaceBattle.Tests/CommandTests/CodeGenerationFactoryTests.cs) · `AdapterCreatedInCommonScopeReadsEachGamesStrategy`. Прочитай свойство одного адаптера в обеих играх.

## Действия и откат

### G05. Новый модуль ломает действие из-за отсутствующего поля

**Причина.** При подготовке команды запрашиваются все свойства объекта. Например, повтор выстрела начинает требовать скорость корабля, хотя выстрел использует только позицию и курс.

**Решение.** При сборке проверь данные, которые читает конкретный шаг. Для обязательного отсутствующего поля отклони запуск до постановки в очередь. Текущие значения читай при исполнении.

**Проверка.** [CodeGenerationTests.cs](SpaceBattle.Tests/Integration/CodeGenerationTests.cs) · `RepeatedFireOnlyNeedsPoseFromGeneratedAdapters`. Убери скорость и передай позицию или курс через собственный геттер. Разовый выстрел и повтор должны сработать.

### G06. После ошибки продолжения корабль уже сдвинулся или потерял топливо

**Причина.** Граница отката закончилась до отправки продолжения либо обратная операция записана после вызова сеттера, который успел изменить данные и выбросить исключение.

**Решение.** Сохрани прежние значения через действующий адаптер. Зарегистрируй восстановление до изменения. Включи позицию, списание и отправку продолжения в один [журнал операции](SpaceBattle.Lib/Composition/ActionJournal.cs).

**Проверка.** [FuelMovementTests.cs](SpaceBattle.Tests/Integration/FuelMovementTests.cs) · `FailedContinuationCancelsOnlyThisRepeatAndRefundsItsStep`. Вызови отказ до и после добавления продолжения в очередь. Проверь позицию, запас и соседние повторы.

### G07. После отката один словарь принадлежит двум играм

**Причина.** При удалении объекта его привязка освобождается до фиксации операции. Вложенный вызов успевает передать словарь другой игре.

**Решение.** В [DeleteObjectFromRegistryCommand](SpaceBattle.Lib/Command/DeleteObjectFromRegistryCommand.cs) сохраняй привязку до `OnCommit`. При отказе восстанови запись реестра и прежние повторы.

**Проверка.** [FuelMovementTests.cs](SpaceBattle.Tests/Integration/FuelMovementTests.cs) · `PendingDeletionKeepsExclusiveOwnershipUntilCommit`. Между удалением и откатом попробуй добавить тот же экземпляр в соседний бой.

### G08. Ошибка восстановления скрывает исходный сбой

**Причина.** Первое исключение в обратной операции прерывает оставшийся откат. Например, при дозаправке топливо уже списано у источника.

**Решение.** Продолжи откат остальных изменений от последнего к первому. Сохрани обе причины, останови затронутую игру и оставь доступным последний опубликованный снимок.

**Проверка.** [GameRulesTests.cs](SpaceBattle.Tests/Integration/GameRulesTests.cs) · `FailedRefuelingUndoStillRestoresSourceAndStopsOnlyTheDamagedBattle`. Вызови сбой записи получателю и её отмены. Проверь баланс источника и следующий ход другой игры.

## Движение и контакты

### G09. После поворота повтор идёт по старому курсу или ошибается на единицу

**Причина.** Вычисляемый вектор сохранили между шагами либо тригонометрия сдвинула точную половину перед округлением.

**Решение.** Для корабля с `Speed` при каждом чтении заново вычисляй `Velocity` из текущих `Speed` и `Angle` через [ComputedVelocity](SpaceBattle.Lib/Composition/ComputedVelocity.cs). На точных направлениях сетки учитывай компоненты ±½ и округляй половины от нуля. Снаряд сохраняет собственный вектор.

**Проверка.** [CodeGenerationTests.cs](SpaceBattle.Tests/Integration/CodeGenerationTests.cs) · `RepeatedMacroReadsTheNewCourseAndProjectileKeepsItsOwnVector` и `ExactHalfComponentsRoundAwayFromZero`. При скорости 3 и угле 1/12 ожидается (3, 2), при 4/12 — (−2, 3).

### G10. Быстрые объекты пересеклись между тиками, но контакта нет

**Причина.** Поиск кандидатов учитывает только конечные клетки. Другая причина — удаление метеорита за границей поля до проверки его последнего участка.

**Решение.** Покрой сеткой весь пройденный участок с учётом формы. Проверяй каждую пару один раз. Удаляй вышедшие за границу метеориты в `Battle.AfterContacts`.

**Проверка.** [SweptGridTests.cs](SpaceBattle.Tests/Geometry/SweptGridTests.cs) · `ThreeHundredObjectsMatchAllPairsInBothOrders`. Для выхода за границу проверь [ReactionTests.cs](SpaceBattle.Tests/Geometry/ReactionTests.cs) · `MeteorCrossingShipOnExitIsProcessedBeforeRetirement` в обоих режимах геометрии.

### G11. При одновременных контактах победитель зависит от порядка ID

**Причина.** Удаление участника первой пары отменяет вторую реакцию того же момента. Случайные GUID могут скрыть ошибку в одиночном прогоне.

**Решение.** В [ContactGroups](SpaceBattle.Lib/Composition/ContactGroups.cs) определи допуск по состоянию до группы. Удали общего участника один раз и оцени итог после фиксации всей группы. Для разных моментов задай в тесте явно различающиеся времена контакта.

**Проверка.** [ReactionTests.cs](SpaceBattle.Tests/Geometry/ReactionTests.cs) · `SimultaneousMeteorContactsApplyToBothFleets`. Один метеорит касается двух последних кораблей одновременно. Оба порядка ID должны давать ничью.

### G12. Замена реакции работает только при одном порядке подключения модулей

**Причина.** Модуль метеоритов и игра регистрируют обычную реакцию для одной пары типов с одинаковым приоритетом.

**Решение.** Стандартное удаление участников подключай через `Fallback`. В [ContactReactions](SpaceBattle.Lib/Composition/ContactReactions.cs) явное правило игры имеет приоритет над правилом источника.

**Проверка.** [ReactionTests.cs](SpaceBattle.Tests/Geometry/ReactionTests.cs) · `MeteorSourceAllowsIndependentReplacementInEitherOrder`. Подключи отскок до и после источника. В обоих случаях следующий шаг использует изменённую скорость.

### G20. На пустом тике правило победы получает пустого участника

**Причина.** [BattleTick](SpaceBattle.Lib/Composition/BattleTick.cs) вызывает `Battle.Evaluate` и для фазы `Contacts`. Если правило передаёт `BattleChange.Participant` прямо в `BattleOutcome.Victory`, пустой тик приводит к `ArgumentNullException`.

**Решение.** Для победы по первому движению проверь вид события `Order`, действие `Move` и наличие участника. Для прочих событий верни `BattleOutcome.InProgress`.

**Проверка.** [BattleResultTests.cs](SpaceBattle.Tests/Integration/BattleResultTests.cs) · `ConflictingOutcomeOrTickAndUnknownGameDoNotChangePublishedResults`. Пустой тик оставляет бой активным, последующее движение даёт победу на втором тике.

## Сборка тестов

### G13. Первый прогон завершается с CS1513 до запуска тестов

**Причина.** При добавлении нового тестового класса закрыли последний метод и пропустили завершающую скобку класса. Ошибка синтаксиса скрыла отсутствие проверяемого API.

**Решение.** Проверь границы последнего метода и класса. После исправления повтори исходный прогон и убедись, что причина отказа относится к проверяемому поведению.

**Проверка.** Для [PlayerProgramTests.cs](SpaceBattle.Tests/Integration/PlayerProgramTests.cs) выполни `dotnet test SpaceBattle.sln --filter FullyQualifiedName~PlayerProgramTests`. Сборка должна завершиться и запустить тесты класса.

### G18. Все тесты прошли, но Coverlet показывает три пропуска в RotatingAdapter

**Причина.** В сборку снова попал внутренний `Rotation/RotatingAdapter.cs`. [Штатная регистрация](SpaceBattle.Lib/Command/AdapterRegistration.cs) генерирует адаптер для `IRotatingObject`. У прежнего класса отсутствуют потребители.

**Решение.** Сверь список исходников с последней принятой сборкой и найди все обращения к типу. Удаление дубликата восстановило состав модуля вращения R3.2.

**Проверка.** Запусти `pwsh -NoProfile -File ./scripts/verify.ps1`. [Сценарий назначения](SpaceBattle.Tests/Integration/AssignmentTests.cs) · `AgreedModulesConfigureBothShipsAndEnforceTheFuelAndAmmunitionLimits` проверяет поворот и следующее движение с вычисляемой скоростью. Обе метрики покрытия должны составлять 100%.

## Программы игроков

### G14. Подключение валидатора языка снимает лимит загрузки

**Причина.** Проверка размера была частью встроенного валидатора. Регистрация своей проверки заголовка в другой области заменяла и проверку размера.

**Решение.** В [ProgramValidators](SpaceBattle.Lib/Composition/ProgramValidators.cs) собирай общий валидатор текста для каждого языка через `RegisterText`. Вызывай дополнительную проверку только после проверки UTF-8, непустого содержимого, отсутствия NUL и лимита байт. Публикуй версию после всех проверок.

**Проверка.** [PlayerProgramTests.cs](SpaceBattle.Tests/Integration/PlayerProgramTests.cs) · `ReplacingOneLanguageKeepsTheCommonTextLimitsAndOtherCatalogsUnchanged`. Подключи дополнительную проверку Python только в B. Текст с нужным заголовком и размером больше 65 536 байт должен быть отклонён до вызова этой проверки. Номер первой принятой версии остаётся равным 1.

## Правила заявок

### G15. Равные расстояния дают разные конфигурации

**Причина.** При форматировании `double` с форматом `R` сохраняется знак отрицательного нуля. Дальность `-0.0` после разбора и записи отличается от `0` при сравнении строк.

**Решение.** В [RuleParameters.Number](SpaceBattle.Lib/Participation/RuleParameters.cs) приводи оба нуля к положительному нулю перед записью и возвратом числа.

**Проверка.** [ApplicationTests.cs](SpaceBattle.Tests/Integration/ApplicationTests.cs) · `EquivalentZeroDistancesProduceOneConfiguration`. Подготовленные варианты заправки с дальностью `-0.0` и `0` должны быть равны.

### G16. Повторное чтение параметра возвращает исходную запись числа

**Причина.** Индексатор повторно копировал исходный текст поверх уже проверенного значения. После разбора `02` как целого числа следующее чтение возвращало строку `02`.

**Решение.** В [RuleParameters](SpaceBattle.Lib/Participation/RuleParameters.cs) сначала ищи значение среди уже прочитанных параметров. Обращайся к исходному описанию только при первом чтении.

**Проверка.** [ApplicationTests.cs](SpaceBattle.Tests/Integration/ApplicationTests.cs) · `ReadingAValidatedParameterAgainPreservesItsCanonicalValue`. После вызова `Integer` строковое чтение и сохранённая конфигурация должны содержать `2`.

## Подбор и согласие

### G17. Повторное подтверждение меняет снимок предложения

**Причина.** При каждом подтверждении создавалось новое множество голосов. Повторный голос не менял состав множества, но сгенерированное сравнение `record` учитывало ссылку на коллекцию. Снимки сравнивались как разные.

**Решение.** В [MatchProposal.Confirm](SpaceBattle.Lib/Participation/MatchProposal.cs) сначала проверяй наличие участника в множестве голосов. При повторе возвращай текущий снимок. При новом голосе используй `ImmutableHashSet.Add`, чтобы ранее выданные снимки сохранили свои значения.

**Проверка.** [MatchmakingTests.cs](SpaceBattle.Tests/Integration/MatchmakingTests.cs) · `RealPlayersConfirmOneVersionAndOneSharedConfigurationExactlyOnce`. После двух подтверждений первого игрока снимки равны, в предложении один голос. После подтверждения второго игрока предложение получает статус `Confirmed`.

### G19. Назначенное предложение показывает активные заявки

**Причина.** При публикации изменялись записи каталога и статус предложения. Вложенный список заявок продолжал ссылаться на снимки до назначения.

**Решение.** [MatchProposal.Assign](SpaceBattle.Lib/Participation/MatchProposal.cs) формирует новый снимок со статусом `Assigned` у предложения и каждой заявки. [Каталог](SpaceBattle.Lib/Participation/ApplicationCatalog.cs) публикует те же экземпляры под блокировкой.

**Проверка.** [AssignmentTests.cs](SpaceBattle.Tests/Integration/AssignmentTests.cs) · `ConfirmedPlayersGetOneGameWithTheirOriginalVersions`. Прочитай предложение после назначения и сравни статусы с каталогом. У старого снимка заявки остаются `Active`.

## Рейтинг

### G21. Чтение истории во время настройки сервиса

**Причина.** При выборе системы рейтинга после `configure` каталог результатов ещё не создан внутри этого вызова. Прямое обращение к его истории приводило к `NullReferenceException`.

**Решение.** [LocalParticipation.ReadMeetings](SpaceBattle.Lib/Composition/LocalParticipation.cs) до создания каталога возвращает пустую историю, затем читает опубликованный снимок.

**Проверка.** [RatingTests](SpaceBattle.Tests/Integration/RatingTests.cs) · `ConfigurationCanReadHistoryAndRejectsAnInvalidSystemBeforeReturning` разрешает `Participation.History` во время настройки. Число встреч равно нулю.

### G22. Вложенный вход игрока во время расчёта

**Причина.** Блокировка допускает повторный вход того же потока. Если расчёт вызывает вход нового участника, публикация по старому снимку могла затереть его строку.

**Решение.** [ResultCatalog.Commit](SpaceBattle.Lib/Participation/ResultCatalog.cs) сверяет ссылку на исходный снимок перед публикацией. Если он сменился, результат остаётся доступен для повтора.

**Проверка.** [RatingTests](SpaceBattle.Tests/Integration/RatingTests.cs) · `ReentrantLoginCannotBeOverwrittenByAnOlderRatingSnapshot`. После отказа у всех троих прежняя лига, после повтора победитель повышен один раз и все строки сохранены.

## Сборка и обмен R5

### G23. Команда dotnet test завершается успешно без запуска xUnit

**Причина.** При `--no-restore` файлы `obj` из другого окружения могут указывать на недоступный каталог NuGet. MSBuild пропускает условный импорт тестового SDK.

**Решение.** Восстанови пакеты до тестирования. Чтобы сохранить исходные метаданные, задай `$env:UseArtifactsOutput='true'` и `$env:ArtifactsPath=Join-Path (Get-Location) 'artifacts/r51'` из корня решения до восстановления и проверки.

**Проверка.** [Целевой запуск](README.md#контрольная-дуэль-и-кодек-r51) выводит число запущенных тестов и итог. При приёмке R5.1 в Release выполнено 64 теста.

### G24. Повреждённое имя поля JSON даёт InvalidOperationException

**Причина.** `JsonDocument` откладывает декодирование имени до чтения `JsonProperty.Name`. Неверный UTF-8 или незавершённая суррогатная пара в имени вызывают исключение за пределами обработки `JsonException`.

**Решение.** [JsonGameCodec.FieldName](SpaceBattle.Lib/Endpoint/JsonGameCodec.cs) преобразует исключение при чтении имени в ошибку формата. Исключения подключаемых правил не перехватываются этим обработчиком.

**Проверка.** [GameCodecTests](SpaceBattle.Tests/Integration/GameCodecTests.cs) · `InvalidUtf8IsAFormatError` и `RejectsMalformedOrAmbiguousInput` получают `FormatException`.

### G25. Параметры выданного приказа меняют сохранённый ответ

**Причина.** У `PlayerOrder` поле `Parameters` содержит массив. Если выдать исходный приказ, присваивание `answer.Order.Parameters[0] = "Fire"` меняет и сохранённый `Start.Move`. Обёртка только для чтения защищает список ответов, но оставляет массив доступным.

**Решение.** [StepAnswer](SpaceBattle.Lib/Endpoint/StepReceiver.cs) копирует массив при сохранении приказа и при выдаче. В параметрах v1 используются строки, идентификаторы и числа.

**Проверка.** [StepReceiverTests](SpaceBattle.Tests/Integration/StepReceiverTests.cs) · `TwoDecodedOrdersKeepThePublishedStateAndAreClaimedOnceInAssignmentOrder`. После правки выданного массива повторное чтение возвращает `Move`.

### G26. Подключаемое действие получает аргументы другой команды

**Причина.** Правило `Scan` может использовать `parameters.action` как обычное значение. Выбор преобразователя по этому полю для всех приказов приводил к вызову преобразователя `Move` и потере параметра дальности.

**Решение.** [StepActions](SpaceBattle.Lib/Composition/StepActions.cs) читает имя вложенного действия только для `Start` и `Stop`. Остальные приказы используют своё имя.

**Проверка.** [StepReceiverTests](SpaceBattle.Tests/Integration/StepReceiverTests.cs) · `AnIndependentActionInOneBattleDoesNotConstructCommandsOrWakeTheOther`. В игре с модулем радара приказ `Scan` получает аргумент 4. В соседней игре такое действие отклоняется.

## Как обновлять

При обнаружении подтверждённой ошибки агент обновляет этот файл в той же задаче. Для повторного случая дополни существующую запись новым условием или проверкой. Для новой причины возьми следующий свободный номер `GNN`. Сохраняй номера при перестановке записей.

- **Заголовок** описывает наблюдаемый симптом и называет компонент.
- **Причина** указывает условие воспроизведения. Если причина ещё неизвестна, так и напиши.
- **Решение** описывает проверенное исправление. Пока его нет, укажи «Открыто» и ссылку на разбор или шаги воспроизведения. После исправления обнови эту же запись.
- **Проверка** содержит ссылку на тест и имя метода либо команду с ожидаемым результатом. Для подтверждённого дефекта можно добавить его ID.

Перед завершением задачи проверь ссылки и соответствие записи текущему поведению. Не сохраняй пароли, токены, персональные данные и полные журналы запусков.
