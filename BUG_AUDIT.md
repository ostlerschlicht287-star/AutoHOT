# AutoExile — аудит багов и проблем (atlas grind / навигация / бой / детект)

Дата: 2026-11-28. Основание: статический анализ исходников + логи `ExileApi-Compiled-330.9\Logs\*20261128.log`.
Пометки: **[ПОДТВЕРЖДЁН]** — баг виден в коде и/или подтверждён логом; **[ВЕРОЯТНЫЙ]** — логика ошибки есть, но нужен runtime-дамп для 100% уверенности; **[РИСК]** — потенциальная проблема, зависит от поведения ExileApi/игры.

---

## A. Критические / подтверждённые логом

### A1. [ПОДТВЕРЖДЁН] Выход из карты без убийства босса → потерянный атлас-прогон
- **Где**: `Modes/WaveFarm/WaveTick.cs` ~1625–1637 (`safeToExitNow = _bossKilled || ... || coverage >= 0.95f`), `Modes/WaveFarm/WaveFarmMode.cs` ~1005–1012.
- **Суть**: в AtlasBossRush бот выходит по coverage-cap 95%, даже если `_bossKilled == false`. Лог: `Map exiting WITHOUT confirmed boss kill (cov=95 %)` → `[Atlas] 'Mausoleum' (T3) bonus not credited yet (attempt 1/2)`.
- **Последствие**: сожжённая карта, повторный запуск ноды, потеря времени и дропа.
- **Почему босс не найден**: `ScanBossRadar` нашёл только Arena-дверь (TileEntity), `0 boss hints` в TileMap, нет Minimap-иконки босса. Вероятно, босс за Arena-переходом не был активирован/детектирован до выхода. Все три радар-блока (`ScanBossRadar`, `UpdateBossTracking`, `TryGetArenaTriggerPoint`) обёрнуты в `try/catch {}` — возможная ошибка чтения памяти проглатывается без лога.

### A2. [ПОДТВЕРЖДЁН] Настройки не сохраняются между запусками
- **Где**: `BotSettings.cs` — `AllSkillSlots` (SkillSlotConfig[]), `CompanionInteractKey` (Keys), `ModWeights` (Dictionary<string,int>).
- **Доказательство (лог)**: `[WRN] ... is not a supported settings element. This is probably a bug in the plugin.` ×3.
- **Последствие**: конфигурация скиллов, клавиши и весов алтарных модов сбрасываются на дефолт при каждом рестарте ExileApi → «бот не работает» без видимой причины.

### A3. [ПОДТВЕРЖДЁН] Падение Atlas-крафта карты
- **Где**: `Modes/Shared/HideoutFlow.cs:346` — `Inventory map T{tier} did not finish Atlas crafting`.
- **Лог**: `Map device launch failed (Inventory map T8 did not finish Atlas crafting)` при цели Mausoleum T3.
- **Последствие**: `RecordLaunchFailure` → повторный круг hideout; при накоплении `selectFailuresThisTarget` валидная нода может быть заблокирована.
- **Гипотеза**: в инвентаре карта не того тира/редкости или шаг крафта (`AtlasCraftPlanner.Evaluate`) не завершился, а верификация уже фейлит запуск.

### A4. [ПОДТВЕРЖДЁН] `ReconcileAll` помечает живых монстров мёртвыми навсегда
- **Где**: `Systems/ThreatMap.cs` `ReconcileAll` (~250–271) + `OnEntityRemoved` (~128–154) + `OnEntityReAdded` (~161–190); вызывается из `WaveTick.cs:1407` периодически.
- **Суть**: монстр, ушедший за пределы network-bubble (~200–215g), получает `EntityRemoved` → статус `LeftRange`, `AliveCount` сохраняется (комментарий: «probably still alive»). Но `_byId` в EntityCache его уже не содержит → `entities.Get(id) == null` → `ReconcileAll` вызывает `MarkDead`. При возврате игрока `OnEntityReAdded` видит `Status == Dead` и **не воскрешает** сущность.
- **Последствие**: ThreatMap систематически занижает `AliveWeight` в отдалённых чанках → ClearPlan пропускает области с живыми монстрами → ложное «карта зачищена» / преждевременный ExitMap. Прямое противоречие двух комментариев в коде.

### A5. [ПОДТВЕРЖДЁН] «Крутится на месте» — channel-цикл без stuck-detection
- **Где**: `WaveTick.cs:635–643` (channel-ветка делает `Navigation.Stop()` и `return`), `CombatSystem.ScanThreats` ~653–656 (`closeRange = dist <= 28` отключает все LOS-проверки), `NavigationSystem.MoveToward` ~1393 (нет stuck-детекции).
- **Суть**: монстр за стеной в ≤28g → `isWalkable=true` → `HasWalkableThreat=true` → `IsChanneling && InCombat` → бот вечно крутит Cyclone, не двигаясь. Параллельно `MoveToward` — единственный путь движения без stuck/no-progress/escape-recovery (вся логика в `Tick()`, который работает только при `IsNavigating`).
- **Последствие**: бесконечное вращение на месте у стены; на реальной карте — главный источник «зависаний».

### A6. [ПОДТВЕРЖДЁН] AtlasBossRush чистит лишних монстров и долго идёт к боссу
- **Где**: `WaveTick.cs:487–491` (`pauseDensity` форсится ≥10), `:588–598` (`closeThreat`), `:603–614` (`_engagedInCombat`, timeout 15с при closeThreat), `:497–575` (`rareDetour` к **любому** Unique ≤160g), `:472–479` (`bossNearPlayer` ≤95g отключает BossRushMode).
- **Суть**: паки с weighted density ≥10, редкости рядом, HP<90% с мобом ≤46g — всё это останавливает движение ради боя. Timeout 15с на каждую пачку. Любой Unique (не обязательно босс) — detour-цель.
- **Последствие**: вместо «пробежать к боссу» бот дерётся с каждой второй пачкой — главный источник «долго идёт, чистит ненужных».

---

## B. Вероятные баги (нужен F6-дамп для 100% подтверждения)

### B1. [ВЕРОЯТНЫЙ] `IsMapBossCandidate` не исключает Covens-лигу 3.30
- **Где**: `WaveTick.cs:1745–1803`.
- **Суть**: blocklist путей покрывает Breach/Essence/многие `League*`, но **нет `Covens`/`LeagueCovens`** (лига по логу NinjaPrice — «Covens»). Путь должен начинаться с `Metadata/Monsters/`.
- **Последствие**: уникалы Ковенов могут считаться map-boss кандидатами → `FindNearestAliveUnique`/`P4c`/`UpdateBossTracking` тянутся не к боссу; `allTrackedDead` ждёт смерти всех кандидатов → `_bossKilled` откладывается. **Проверить реальные path-имена мобов Ковенов.**

### B2. [ВЕРОЯТНЫЙ] `ExecuteBlink` не проверяет `MinCastIntervalMs`
- **Где**: `NavigationSystem.cs:675` — `FirstOrDefault(m => m.CanCrossTerrain && m.IsReady)`; `IsReady = ActorSkill.CanBeUsed` (игровой кулдаун учитывается), но ботский `MinCastIntervalMs`/`LastUsedAt` — нет (в отличие от `TryDashForSpeed`, `EscapeProbe`, `TryDodge`).
- **Последствие**: бл-инк может спамиться до предела игрового кулдауна вместо заданного интервала → лишние кД, мелкий DPS-loss. Серьёзность ниже, чем казалось — не «бесполезные касты», а «касты чаще настроенного».

### B3. [ВЕРОЯТНЫЙ] Blink-ландинг без перепроверки targeting-слоя
- **Где**: `Pathfinding.cs:321–343` (`ScanBlinkLandings`): буферный сдвиг `landingBuffer=3` проверяет только `pfGrid >= 3`, `tgtGrid > 0` для сдвинутых клеток не проверяется.
- **Последствие**: Blink-waypoint на клетке с targeting=0 → скилл не долетает → `_blinkPending` таймаут 2с → repath. На картах с «визуально проходимой, но не таргетируемой» геометрией.

### B4. [ВЕРОЯТНЫЙ] Два независимых area-кэша могут рассинхронизироваться
- **Где**: `BotCore` (`[Cache] Saved/Restored area state`, по area-hash) vs `WaveFarm.ZoneStateCache` (по zone-hash, MaxEntries=3).
- **Суть**: лог показывает оба механизма (`[Cache]` и `[WaveFarm] Saved zone state`). Критерии сохранения/восстановления и LRU-размеры разные.
- **Последствие**: при sub-zone цепочках >3 или смешанных hash/area переходах — частичный restore, re-explore, повтор механик. Низкая вероятность, средний импакт.

### B5. [ВЕРОЯТНЫЙ] `UpdateBossTracking`/`ScanBossRadar` глотают исключения
- **Где**: `WaveTick.cs:1807–1876` (весь метод в try/catch), `2052–2294` (три try/catch).
- **Суть**: любая ошибка чтения памяти/парсинга → тихий пропуск → босс/дверь/beacon не замечены, в логе пусто. Может быть корнем A1.
- **Последствие**: именно такой «тихий» провал нельзя диагностировать без инструментирования.

---

## C. Подтверждённые кодом баги/несоответствия (минорные, но реальные)

### C1. [ПОДТВЕРЖДЁН] `HasLineOfSight`/`HasTargetingLOS` не проверяют конечную клетку
- **Где**: `Pathfinding.cs:582–610`, `629–655`. Цикл `while (cx != bx || cy != by)` завершается на цели без валидации `(bx,by)`.
- **Последствие**: мелкий, систематический пропуск проверки конца сегмента.

### C2. [ПОДТВЕРЖДЁН] Рассинхрон порогов walkability
- **Где**: `ThreatSystem.cs:611–617` — `pfGrid >= 2`; `Pathfinding.IsWalkableCell` — `>= 3` (1–2 = fringe, клиппинг).
- **Последствие**: dodge-направление может целиться в fringe-клетку у стены.

### C3. [ПОДТВЕРЖДЁН] Рассинхрон констант перевода grid↔world
- **Где**: `ThreatSystem.cs:~214` — `TravelTarget / 10.869565f`; `Pathfinding.GridToWorld = 10.88f`.
- **Последствие**: ~0.1% ошибка оценки траектории снарядов; признак дублирования констант.

### C4. [ПОДТВЕРЖДЁН] SpatialGrid: целочисленное деление для отрицательных координат
- **Где**: `SpatialGrid.cs:57–59, 126–129, 155–158, 185–188` — `(pos - offset) / CellSize` усекает к нулю, не floor.
- **Последствие**: сущности на границе радиуса попадают не в ту ячейку → неточные density-запросы по краям.

### C5. [ПОДТВЕРЖДЁН] NavigateTo: патч blocked-позиций предполагает прямоугольный грид
- **Где**: `NavigationSystem.cs:851–876` — `cols = pfGrid[0].Length` для всех строк; `gridCopy[ry][rx] = 0` без проверки длины строки.
- **Последствие**: при «рваном» `RawFramePathfindingData` → `IndexOutOfRangeException` → тик навигации падает. Редко, но критично когда случается.

### C6. [ПОДТВЕРЖДЁН] EntityCache.OnEntityAdded без дедупликации
- **Где**: `EntityCache.cs:47–52` — `_byId[id]=entity` перезаписывает, но типизированный список получает дубль при повторном событии.
- **Последствие**: дубли монстров в `Entities.Monsters` → двойной вес в rare-detour циклах `WaveTick` (~525–575).

### C7. [ПОДТВЕРЖДЁН] EntityCache._byId никогда не чистится
- **Где**: `EntityCache.cs:98–106` — `Prune()` намеренно не трогает `_byId`.
- **Последствие**: `Get()` возвращает зомби-сущности; `ThreatMap.Reconcile`/`FindEntity` в WaveTick могут работать с мёртвыми объектами (усиливает A4/B5).

### C8. [ПОДТВЕРЖДЁН] ThreatSystem — полный проход по OnlyValidEntities каждый тик
- **Где**: `ThreatSystem.cs:146–479` — нет rate-limit (в отличие от CombatSystem.ScanThreats 50ms), `GetComponent` на кандидатов.
- **Последствие**: CPU-нагрузка каждый кадр на картах с сотнями сущностей → просадки FPS (ExileApi-плагины в render-потоке).

### C9. [ПОДТВЕРЖДЁН] RefreshKeybindings — фиксированные индексы шорткатов
- **Где**: `CombatSystem.cs:1140–1160` — flask=0–4, skills=7–14, guard `Count<15`; mouse mapping `ConsoleKey 1/2/4`.
- **Последствие**: изменение раскладки/шорткатов в патчах 3.30 → тихая mis-binding; `catch{}` глотает ошибки.

### C10. [ПОДТВЕРЖДЁН] IsBossArenaTransition — «Arena» подстрокой
- **Где**: `WaveTick.cs:2004–2044` — `n.Contains("Arena")` → любая арена = босс-арена; blocklist исключений по именам/путям может не покрывать новые механики 3.30 (Threads/Covens).
- **Последствие**: ложные заходы в не-босс арены или пропуск реальной.

### C11. [ПОДТВЕРЖДЁН] MapDatabase пустая
- **Где**: лог `MapDatabase: no existing data file` + `Map list populated: 110 maps (0 supported)`.
- **Последствие**: `IsSupportedInDb=false` у всех нод → per-map конфиги/фильтры не применяются.

### C12. [ПОДТВЕРЖДЁН] Ritual shop не реализован
- **Где**: `WaveFarmMode.cs:~979` TODO; `WAVE_FARM_BEHAVIOR.md` подтверждает.
- **Последствие**: Tribute не тратится — упущенная прибыль.

### C13. [ПОДТВЕРЖДЁН] TryDodge — dodgeTarget без walkability-проверки на полную дистанцию
- **Где**: `WaveTick.cs:2914–2963` — `dodgeDist = max(18, DodgeDistance)` может превышать проверенные 16–24g; `MoveToward`-фоллбэк без pathfinding.
- **Последствие**: уклонение в стену/недостижимую точку.

### C14. [ПОДТВЕРЖДЁН] `closeRange` bypass в ScanThreats
- **Где**: `CombatSystem.cs:653–656` — `dist <= 28` отключает pf/tgt LOS.
- **Последствие**: монстр за стеной ≤28g считается reachable → melee/Cyclone-позиционирование в стену; ловится постфактум через `TickAttackConnectivity` (2–10с потерь). Связано с A5.

### C15. [ПОДТВЕРЖДЁН] `_engagedInCombat` release зависит от 50ms-устаревшего InCombat
- **Где**: `WaveTick.cs:609–614` vs `CombatSystem` `ThreatScanIntervalMs=50`.
- **Последствие**: churn engage/release на границах пачек.

### C16. [РИСК] A1/A4: семантика `RawPathfindingData` vs `RawFramePathfindingData`
- **Где**: WaveFarm/Exploration/ThreatMap используют `RawPathfindingData`; `NavigateTo` — `RawFramePathfindingData`.
- **Статус**: не верифицировано, отличаются ли сетки по покрытию. Если да — рассинхрон exploration vs навигация.

### C17. [РИСК] Хрупкие UI-константы MapDeviceSystem
- **Где**: `MapDeviceSystem.cs:1012–1073` — `scaleX=scaleY=5.64f`, childCount-эвристики 40/140, pan-drag.
- **Последствие**: изменение Atlas UI в патчах → промахи по нодам/ложные «bricked». Аналогично `AtlasProgressionSystem.IsSpecialNonStandardAtlasArea` — name-based blocklist.

### C18. [РИСК] `ReadProgressSnapshot` глотает все исключения
- **Где**: `AtlasProgressionSystem.cs:589–592` — `catch { return stale snapshot }`.
- **Последствие**: при API-drift (ExileApi уже на v330.10, проект на 330.9) — молчаливый выбор неверной ноды.

### C19. [РИСК] `UpdateDestination` усечение пути без повторной валидации
- **Где**: `NavigationSystem.cs:1485–1519`.
- **Последствие**: редкие срезы углов стен на moving-целях.

### C20. [РИСК] Два map-шага в одном action-gate
- **Где**: `CombatSystem.Tick` — `TickFlasks` → `CanAct` → `TickSelfSkills` → `TickSkills`; один «выстрел» гейта съедается flask'ом.
- **Последствие**: при contention ввода targeted-скиллы голодают (~16–100мс задержки).

---

## D. Подтверждено работающим (из лога — НЕ баги)

- Zone hash стабилен между hideout↔map (`Mausoleum` = 2208668354) → ZoneStateCache работает.
- Death → hideout → portal re-entry (`death 1/5`) — восстановление корректно.
- `ClearPlan` stall-recovery (`Observer stalled → reselecting`) работает.
- DODGE-события (Rare casts, Hazard) срабатывают.
- Atlas node-фильтрация: `Nodes=123 (normal=105, unique=18, skippedSpecial=13)` — спец-ноды отсекаются.

## E. Приоритет исправлений

1. **A2** — settings persistence (критично для UX).
2. **A1 + B1 + B5** — босс-детект: убрать try/catch глушение, добавить Covens-исключения, F6-дамп при `WITHOUT confirmed boss kill`, не выходить по coverage-cap без проверки boss-state.
3. **A4** — ThreatMap: различать «ушёл за bubble» (LeftRange → не MarkDead) и «подтверждённо мёртв»; `OnEntityReAdded` должен воскрешать Dead→Alive при повторном входе, если это не «настоящая» смерть.
4. **A5 + C14** — channel-orbit: не считать closeRange-only (без LOS) монстров в `HasWalkableThreat`; добавить stuck-detection в `MoveToward`.
5. **A6** — AtlasBossRush hard-rush: игнорировать closeThreat/pauseDensity пока HP>порога; фильтр «настоящего» босса (MapBoss icon / arena blob / имя из MapDatabase); жёсткий engage-timeout 4–6с.
6. **B3, C1–C5, C6–C7** — точечные фиксы pathfinding/кэшей.
7. **C8, C9, C11, C12, C17, C18** — производительность, персистентность, данные механик, Ritual shop, API-drift мониторинг.

## F. Оговорки

- Не проверял runtime: все выводы — статический анализ + логи.
- `BotCore.cs`, `StashSystem.cs`, `HideoutFlow.cs`, `InteractionSystem.cs`, `ExplorationMap.cs`, mechanics — просмотрены точечно (~30% объёма); возможны ещё баги.
- B1/B3/B4/C16–C20 требуют F6-дампов/живой игры для подтверждения.
- ExileApi уже на v330.10 — часть проблем может быть API-drift при обновлении.
