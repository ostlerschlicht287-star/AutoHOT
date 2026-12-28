using ExileCore;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared;
using ExileCore.Shared.Helpers;
using GameOffsets;
using GameOffsets.Native;
using Hexa.NET.ImGui;
using AutoExile.Mechanics;
using AutoExile.Modes;
using AutoExile.Modes.BossEncounters;
using AutoExile.Systems;
using AutoExile.WebServer;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Numerics;

namespace AutoExile
{
    public class BotCore : BaseSettingsPlugin<BotSettings>
    {
        /// <summary>
        /// Static accessor for external tools (POEMCP /eval) to reach live AutoExile systems.
        /// Set in Initialise(), cleared in Dispose/OnClose.
        /// </summary>
        public static BotCore? Instance { get; private set; }

        private BotContext _ctx = null!;
        private IBotMode _mode = new IdleMode();
        private readonly Dictionary<string, IBotMode> _modes = new();

        // Systems
        private NavigationSystem _navigation = new();
        private InteractionSystem _interaction = new();
        private TileMap _tileMap = new();
        private CombatSystem _combat = new();
        private LootSystem _loot = new();
        private MapDeviceSystem _mapDevice = new();
        private StashSystem _stash = new();
        private StashIndexer _stashIndex = new();
        private FaustusSystem _faustus = new();
        private AsyncMapTradeSystem _mapTrade = new();

        // Gem level-up
        private DateTime _lastGemLevelAt = DateTime.MinValue;
        private const int GemLevelCooldownMs = 10000;
        private ExplorationMap _exploration = new();
        private LootTracker _lootTracker = new();
        private MapMechanicManager _mechanics = new();
        private ThreatSystem _threat = new();
        private EldritchAltarHandler _altarHandler = new();
        private NinjaPriceService _ninjaPrice = new();
        private RuntimeTracker _runtime = new();
        private EntityCache _entityCache = new();
        private ThreatMap _threatMap = new();
        private DateTime _lastEntityPrune = DateTime.MinValue;
        private BotRecorder _recorder = new();
        private BossFightRecorder _mavenRecorder = new();
        private HumanGameplayRecorder _humanRecorder = new();
        private BotWebServer? _webServer;
        private readonly ConcurrentQueue<Action> _tickWorkQueue = new();
        private readonly ConcurrentQueue<Action> _settingsWorkQueue = new();
        private volatile object? _cachedDebugState;
        private long _cachedDebugStateTicks;
        private DataStore? _dataStore;
        private int _activeRunId;
        private string _activeRunArea = "";
        private double _activeRunStartChaos;
        private double _activeRunStartExpenseChaos;
        private int _activeRunStartItems;
        private ProfileManager? _profileManager;
        private StrategyManager? _strategyManager;
        private MapDatabase _mapDatabase = null!;
        private readonly PerformanceTracker _perf = new();

        // Public accessors for external tools (POEMCP /eval)
        public NavigationSystem Navigation => _navigation;
        public CombatSystem Combat => _combat;
        public LootSystem Loot => _loot;
        public InteractionSystem Interaction => _interaction;
        public ExplorationMap Exploration => _exploration;
        public LootTracker LootTrackerInstance => _lootTracker;
        public MapMechanicManager Mechanics => _mechanics;
        public ThreatSystem Threat => _threat;
        public NinjaPriceService NinjaPrice => _ninjaPrice;
        public BotRecorder Recorder => _recorder;
        public IBotMode ActiveMode => _mode;
        public BotContext Context => _ctx;

        // Mode references
        private BossMode? _bossMode;

        // Area change tracking for tile map reload
        private string _lastAreaName = "";
        private long _lastAreaHash;
        private DateTime _areaChangedAt = DateTime.MinValue;
        private float AreaSettleSeconds => Settings.AreaSettleSeconds.Value;

        // Cross-zone state cache (death portal re-entry & sub-zone round-trip).
        // Keyed by exact AreaHash so consecutive instances of the same map name (e.g. Marshes #1 vs #2)
        // never collide and death re-entry always saves/restores the latest exploration coverage.
        private readonly Dictionary<long, AreaStateCache> _areaStateCache = new();
        private const int MaxCachedAreas = 4;

        // Debug range circle — shows adjusted range values for 5 seconds
        private string _debugCircleLabel = "";
        private int _debugCircleRadius;
        private DateTime _debugCircleExpiry = DateTime.MinValue;
        private readonly Dictionary<string, int> _lastRangeValues = new();

        // Tile signature scanner (F8)
        private List<TileSignature> _tileSignatures = new();
        private string _tileSignatureArea = "";
        private Vector2 _tileSignaturePlayerPos;
        private DateTime _tileSignatureScanTime;

        // Map list population (deferred to first tick when Files are available)
        private bool _mapListPopulated;
        private DateTime _lastMapListAttempt = DateTime.MinValue;

        // Periodic config save — persists ImGui changes that would otherwise be lost on reload
        private DateTime _lastConfigSave = DateTime.Now;
        private const double ConfigSaveIntervalSec = 30.0;

        // Foreground focus tracking — immediately release held keys & movement on Alt+Tab
        private bool _wasForeground = true;
        private bool _autoFocusedOnStart;

        // Auto-relog & town -> /hideout state
        private DateTime _relogStateEnteredAt = DateTime.MinValue;
        private string _relogLastScreen = "";
        private DateTime _relogLastActionAt = DateTime.MinValue;
        private int _relogAttempts;
        private DateTime _relogBackoffUntil = DateTime.MinValue;
        private DateTime _townEnteredAt = DateTime.MinValue;
        private DateTime _lastHideoutCmdAt = DateTime.MinValue;
        private DateTime _lastCombatZoneTickAt = DateTime.MinValue;
        private double _prevCombatTickMs;
        private int _townHideoutAttempts;
        private string _autoRelogStatus = "";

        // --- Buff scanner ---
        private bool _buffScanActive;
        private int _buffScanSlotIndex = -1; // which skill slot (0-based) we're scanning for
        private HashSet<string> _buffScanBaseline = new(); // buff names on monsters before cast
        private List<string> _buffScanResults = new(); // new buffs detected after cast
        private string _buffScanStatus = "";
        private DateTime _buffScanStartTime;
        private bool _buffScanWaitingForCast;
        private const float BuffScanTimeoutSeconds = 8f;

        public override bool Initialise()
        {
            Name = "AutoExile";
            Force = true; // Keep ticking when PoE window is unfocused (BackgroundMode)
            Instance = this;
            _recorder.SetOutputDir(Path.Combine(DirectoryFullName, "Recordings"));
            _mavenRecorder.Initialize(DirectoryFullName);
            _humanRecorder.Initialize(DirectoryFullName, msg => LogMessage($"[AutoExile] {msg}"));
            _ninjaPrice.Initialize(DirectoryFullName, msg => LogMessage($"[AutoExile] NinjaPrice: {msg}"));
            _mapDatabase = new MapDatabase(msg => LogMessage($"[AutoExile] {msg}"));
            _mapDatabase.Initialize(DirectoryFullName);

            _ctx = new BotContext
            {
                Game = GameController,
                Navigation = _navigation,
                Interaction = _interaction,
                TileMap = _tileMap,
                Combat = _combat,
                Loot = _loot,
                MapDevice = _mapDevice,
                Stash = _stash,
                StashIndex = _stashIndex,
                Faustus = _faustus,
                MapTrade = _mapTrade,
                Exploration = _exploration,
                LootTracker = _lootTracker,
                Mechanics = _mechanics,
                Threat = _threat,
                AltarHandler = _altarHandler,
                NinjaPrice = _ninjaPrice,
                Runtime = _runtime,
                Entities = _entityCache,
                ThreatMap = _threatMap,
                MapDatabase = _mapDatabase,
                Settings = Settings,
                Perf = _perf,
                Log = msg => LogMessage($"[AutoExile] {msg}")
            };

            RegisterMode(new IdleMode());
            _bossMode = new BossMode();
            _bossMode.Register(new KingEncounter());
            _bossMode.Register(new OshabiEncounter());
            _bossMode.Register(new FearEncounter());
            _bossMode.Register(new MavenEncounter());
            _bossMode.Register(new SareshEncounter());
            RegisterMode(_bossMode);

            // Wave farming mode (recording-driven, forward-momentum model)
            var waveFarm = new Modes.WaveFarm.WaveFarmMode();
            waveFarm.Register(new Modes.WaveFarm.FarmPlans.AlchAndGoPlan());
            waveFarm.Register(new Modes.WaveFarm.FarmPlans.StackedDeckPlan());
            RegisterMode(waveFarm);

            // Picking a farm strategy in the web UI auto-applies that plan's defaults
            // (scarab slots, altar mod weights). Fires regardless of current bot mode
            // so the user can configure ahead of starting Wave Farming. Saved profiles
            // override these defaults — apply just gives a clean starting point.
            Settings.Farming.FarmStrategy.OnValueSelected += name =>
            {
                waveFarm.ApplyPlanDefaults(name, Settings, msg => LogMessage($"[AutoExile] {msg}"));
                _profileManager?.SaveActive(Settings);
            };

            // Register in-map mechanics
            _mechanics.Register(new DeliriumMechanic());
            _mechanics.Register(new UltimatumMechanic());
            _mechanics.Register(new HarvestMechanic());
            _mechanics.Register(new WishesMechanic());
            _mechanics.Register(new AbyssMechanic());
            _mechanics.Register(new EssenceMechanic());
            _mechanics.Register(new LegionMechanic());
            _mechanics.Register(new RitualMechanic());
            _mechanics.Register(new AuguryMechanic());

            // Read in-game keybindings (skill slots, flasks)
            _combat.RefreshKeybindings(GameController);

            // Populate boss type dropdown — save/restore value since SetListValues resets it
            var savedBossType = Settings.Boss.BossType.Value;
            Settings.Boss.BossType.SetListValues(_bossMode.EncounterNames.ToList());
            if (!string.IsNullOrEmpty(savedBossType) && _bossMode.EncounterNames.Contains(savedBossType))
                Settings.Boss.BossType.Value = savedBossType;

            // Populate mode dropdown values before loading profile so ListNode values apply cleanly
            var fallbackMode = Settings.ActiveMode?.Value;
            Settings.ActiveMode?.SetListValues(_modes.Keys.ToList());

            // Load the active profile BEFORE entering the initial mode so OnEnter()
            // receives the saved MapName, DumpTabName, MappingSuppliesTabName, and FarmStrategy.
            _profileManager = new ProfileManager(msg => LogMessage($"[AutoExile] {msg}"));
            _profileManager.Initialize(DirectoryFullName);
            _profileManager.OnProfileSwitched += _ => _runtime.Reset();
            _profileManager.LoadActive(Settings);

            _strategyManager = new StrategyManager(msg => LogMessage($"[AutoExile] {msg}"));
            _strategyManager.Initialize(DirectoryFullName);
            _strategyManager.EnsureInitialPreset(Settings, "Harvest");

            if (Settings.ActiveMode != null)
            {
                var savedMode = !string.IsNullOrEmpty(Settings.ActiveMode.Value)
                    ? Settings.ActiveMode.Value
                    : fallbackMode;
                if (!string.IsNullOrEmpty(savedMode) && _modes.ContainsKey(savedMode))
                    SetMode(savedMode);
                else
                    SetMode("Idle");

                // React to dropdown changes
                Settings.ActiveMode.OnValueSelected += (name) =>
                {
                    if (_modes.ContainsKey(name) && _mode.Name != name)
                        SetMode(name);
                };
            }
            else
            {
                SetMode("Idle");
            }

            // Initialize data store
            _dataStore = new DataStore(msg => LogMessage($"[AutoExile] {msg}"));
            _dataStore.Initialize(DirectoryFullName);

            // Wire loot recording callback → data store + optional Discord webhook
            _lootTracker.OnItemRecorded = (name, value, slots) =>
            {
                var area = GameController?.Area?.CurrentArea?.Name ?? "";
                _dataStore.RecordLoot(name, value, slots, area, _mode.Name);

                // Discord notification — opt-in, value threshold + optional keyword filter
                var notif = Settings.Notifications;
                if (notif.EnableDiscordNotifications.Value
                    && !string.IsNullOrWhiteSpace(notif.DiscordWebhookUrl.Value)
                    && value >= notif.MinChaosValueNotification.Value)
                {
                    var keywords = notif.NotificationKeywords.Value ?? "";
                    bool keywordMatch = string.IsNullOrWhiteSpace(keywords) ||
                        Array.Exists(
                            keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                            kw => name.Contains(kw, StringComparison.OrdinalIgnoreCase));
                    if (keywordMatch)
                        DiscordNotifier.Notify(notif.DiscordWebhookUrl.Value, name, area, value);
                }
            };

            _lootTracker.OnExpenseRecorded = (name, qty, chaosVal) =>
            {
                var area = GameController?.Area?.CurrentArea?.Name ?? "";
                _dataStore.RecordExpense(name, qty, chaosVal, area, _mode.Name, _activeRunId > 0 ? _activeRunId : null);
            };

            _mapTrade.OnMapPurchased = (count, chaosSpent) =>
            {
                if (chaosSpent > 0)
                    _lootTracker.RecordMapPurchase(count, chaosSpent);
            };

            _stash.OnCurrencySpent = (orbName, qty) =>
            {
                double unitC = _ninjaPrice.GetPrice(orbName, NinjaPriceCategory.Currency).MinChaosValue;
                if (unitC <= 0 && orbName.Equals("Exalted Orb", StringComparison.OrdinalIgnoreCase)) unitC = 1.0;
                if (unitC > 0)
                    _lootTracker.RecordExpense(orbName, qty, unitC * qty);
            };

            _mapDevice.OnMapOpened = (mapName, tier, threadName, threadCount) =>
            {
                double mapUnitC = Settings.MapRolling.RequireDeliriumMirror.Value
                    ? _lootTracker.LastMapUnitChaos
                    : Math.Max(1.0, _ninjaPrice.GetPrice("Map (Tier 16)", NinjaPriceCategory.Map).MinChaosValue);
                _lootTracker.RecordExpense(
                    Settings.MapRolling.RequireDeliriumMirror.Value ? "Map (T16 Mirror)" : $"Map (T{tier})",
                    1,
                    mapUnitC);

                if (!string.IsNullOrWhiteSpace(threadName) && threadCount > 0)
                {
                    double threadUnitC = _ninjaPrice.GetPrice(threadName, NinjaPriceCategory.Thread).MinChaosValue;
                    if (threadUnitC <= 0)
                        threadUnitC = _ninjaPrice.GetPrice(threadName, NinjaPriceCategory.Currency).MinChaosValue;
                    if (threadUnitC <= 0 && threadName.Contains("Abyss", StringComparison.OrdinalIgnoreCase))
                        threadUnitC = 4.0;
                    if (threadUnitC > 0)
                        _lootTracker.RecordExpense(threadName, threadCount, threadUnitC * threadCount);
                }
            };

            // Wire map completion callback → data store runs.jsonl
            _lootTracker.OnMapCompleted = deaths =>
            {
                if (_dataStore == null) return;
                var area = !string.IsNullOrEmpty(_activeRunArea)
                    ? _activeRunArea
                    : (GameController?.Area?.CurrentArea?.Name ?? "Unknown");
                if (_activeRunId == 0)
                    _activeRunId = _dataStore.StartRun(_mode.Name, area);

                double runChaos = Math.Max(0, _lootTracker.TotalChaosValue - _activeRunStartChaos);
                double runExpense = Math.Max(0, _lootTracker.TotalExpenseChaos - _activeRunStartExpenseChaos);
                int runItems = Math.Max(0, _lootTracker.TotalItemsLooted - _activeRunStartItems);
                _dataStore.EndRun(_activeRunId, highestWave: 0, deaths: deaths,
                    totalChaos: runChaos, itemsLooted: runItems, completed: true, expenseChaos: runExpense);
                _activeRunId = 0;
                _activeRunArea = "";
            };

            _lootTracker.OnMapAbandoned = deaths =>
            {
                if (_dataStore == null || _activeRunId == 0) return;
                double runChaos = Math.Max(0, _lootTracker.TotalChaosValue - _activeRunStartChaos);
                double runExpense = Math.Max(0, _lootTracker.TotalExpenseChaos - _activeRunStartExpenseChaos);
                int runItems = Math.Max(0, _lootTracker.TotalItemsLooted - _activeRunStartItems);
                _dataStore.EndRun(_activeRunId, highestWave: 0, deaths: deaths,
                    totalChaos: runChaos, itemsLooted: runItems, completed: false, expenseChaos: runExpense);
                _activeRunId = 0;
                _activeRunArea = "";
            };

            // Wire loot skip/fail events → data store (for web UI logs tab)
            _loot.OnItemSkipped = (itemName, reason, chaosValue) =>
            {
                var area = GameController?.Area?.CurrentArea?.Name ?? "";
                var valueStr = chaosValue > 0 ? $" ({chaosValue:F0}c)" : "";
                _dataStore.RecordEvent("loot_skip", $"{itemName}{valueStr}: {reason}", area);
                _perf.RecordFailure("lootSkip", reason ?? "(unknown)");
            };

            // Populate map name list from atlas nodes (when in-game)
            // Deferred to first tick since Files may not be ready at init time
            _mapListPopulated = false;

            // Start embedded web server
            if (Settings.WebUiEnabled.Value)
            {
                _webServer = new BotWebServer(Settings.WebUiPort.Value, Settings.WebUiNetworkAccess.Value, msg => LogMessage($"[AutoExile] {msg}"));
                _webServer.Settings = Settings;
                _webServer.DataStore = _dataStore;
                _webServer.ProfileManager = _profileManager;
                _webServer.StrategyManager = _strategyManager;
                _webServer.Runtime = _runtime;
                _webServer.MapDatabase = _mapDatabase;
                _webServer.NinjaPrice = _ninjaPrice;
                _webServer.LootTracker = _lootTracker;
                _webServer.ScanNearbyMonsters = () => RunOnTickThread(ScanNearbyMonstersForWebUI, new List<(string, string, float)>());
                _webServer.GetPlayerBuffs = () => RunOnTickThread(GetPlayerBuffsForWebUI, new List<string>());
                _webServer.GetDebugState = GetDebugStateSafeForWebUI;
                _webServer.RunOnTick = RunSettingsOnTickAsync;
                _webServer.Start();
            }

            return base.Initialise();
        }

        private async Task<object> RunSettingsOnTickAsync(Func<object> func)
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            _settingsWorkQueue.Enqueue(() =>
            {
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }

        private T RunOnTickThread<T>(Func<T> func, T fallback, int timeoutMs = 1500)
        {
            if (_tickWorkQueue.Count >= 4) return fallback;
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _tickWorkQueue.Enqueue(() =>
            {
                try { tcs.TrySetResult(func()); }
                catch { tcs.TrySetResult(fallback); }
            });
            return tcs.Task.Wait(timeoutMs) ? tcs.Task.Result : fallback;
        }

        private object GetDebugStateSafeForWebUI()
        {
            var nowTicks = Environment.TickCount64;
            var cached = _cachedDebugState;
            if (cached != null && nowTicks - Volatile.Read(ref _cachedDebugStateTicks) < 50)
                return cached;

            var fresh = RunOnTickThread(GetDebugStateForWebUI, cached ?? new { inGame = false, stale = true });
            _cachedDebugState = fresh;
            Volatile.Write(ref _cachedDebugStateTicks, Environment.TickCount64);
            return fresh;
        }

        /// <summary>
        /// Scan nearby hostile monsters for the web UI enemy blacklist feature.
        /// Called from a web request thread — reads entity list snapshot.
        /// </summary>
        private List<(string Name, string Rarity, float Distance)> ScanNearbyMonstersForWebUI()
        {
            var result = new List<(string Name, string Rarity, float Distance)>();
            try
            {
                var gc = GameController;
                if (gc?.Player == null || !gc.InGame) return result;
                var playerPos = gc.Player.GridPosNum;

                foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (entity.Type != ExileCore.Shared.Enums.EntityType.Monster) continue;
                    if (!entity.IsHostile || !entity.IsAlive) continue;

                    var name = entity.RenderName;
                    if (string.IsNullOrEmpty(name)) continue;

                    var dist = System.Numerics.Vector2.Distance(entity.GridPosNum, playerPos);
                    var rarity = entity.Rarity switch
                    {
                        ExileCore.Shared.Enums.MonsterRarity.Magic => "Magic",
                        ExileCore.Shared.Enums.MonsterRarity.Rare => "Rare",
                        ExileCore.Shared.Enums.MonsterRarity.Unique => "Unique",
                        _ => "Normal"
                    };
                    result.Add((name, rarity, dist));
                }
            }
            catch { }
            return result;
        }

        private List<string> GetPlayerBuffsForWebUI()
        {
            var result = new List<string>();
            try
            {
                var gc = GameController;
                if (gc?.Player == null || !gc.InGame) return result;
                var buffs = gc.Player.Buffs;
                if (buffs == null) return result;
                foreach (var buff in buffs)
                {
                    if (!string.IsNullOrEmpty(buff.Name) && !result.Contains(buff.Name))
                        result.Add(buff.Name);
                }
            }
            catch { }
            return result;
        }

        private object GetDebugStateForWebUI()
        {
            var gc = GameController;
            if (gc?.Player == null || !gc.InGame)
                return new { inGame = false };

            var invItems = new List<object>();
            var flasks = new List<object>();
            var equipped = new List<object>();
            try
            {
                var inventories = gc.IngameState?.ServerData?.PlayerInventories;
                if (inventories != null)
                {
                    foreach (var holder in inventories)
                    {
                        var inv = holder?.Inventory;
                        if (inv == null) continue;
                        if (inv.InventSlot == ExileCore.Shared.Enums.InventorySlotE.MainInventory1)
                        {
                            foreach (var slot in inv.InventorySlotItems)
                            {
                                var item = slot?.Item;
                                if (item == null) continue;
                                item.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b);
                                item.TryGetComponent<ExileCore.PoEMemory.Components.Stack>(out var s);
                                item.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var m);
                                invItems.Add(new
                                {
                                    path = item.Path ?? "",
                                    baseName = b?.Name ?? "",
                                    stack = s?.Size ?? 1,
                                    identified = m?.Identified ?? true,
                                    rarity = m?.ItemRarity.ToString() ?? "",
                                    x = slot!.PosX,
                                    y = slot.PosY,
                                });
                            }
                        }
                        else if (inv.InventSlot == ExileCore.Shared.Enums.InventorySlotE.Flask1)
                        {
                            foreach (var slot in inv.InventorySlotItems)
                            {
                                var item = slot?.Item;
                                if (slot == null || item == null) continue;
                                item.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b);
                                flasks.Add(new
                                {
                                    slot = slot.PosX + 1,
                                    path = item.Path ?? "",
                                    baseName = b?.Name ?? "",
                                });
                            }
                        }
                        else if (inv.InventSlot != ExileCore.Shared.Enums.InventorySlotE.StashInventoryId &&
                                 inv.InventorySlotItems != null && inv.InventorySlotItems.Count > 0)
                        {
                            foreach (var slot in inv.InventorySlotItems)
                            {
                                var item = slot?.Item;
                                if (slot == null || item == null) continue;
                                item.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b);
                                equipped.Add(new
                                {
                                    slot = inv.InventSlot.ToString(),
                                    baseName = b?.Name ?? "",
                                    path = item.Path ?? "",
                                });
                            }
                        }
                    }
                }
            }
            catch { }

            var shortcuts = new List<object>();
            try
            {
                var scs = gc.IngameState?.ShortcutSettings?.Shortcuts;
                if (scs != null)
                {
                    for (int i = 0; i < scs.Count; i++)
                    {
                        if ((int)scs[i].MainKey != 0)
                            shortcuts.Add(new { index = i, key = scs[i].MainKey.ToString(), raw = (int)scs[i].MainKey, mod = scs[i].Modifier.ToString() });
                    }
                }
            }
            catch { }

            var ui = gc.IngameState?.IngameUi;
            var uiState = new
            {
                stashVisible = ui?.StashElement?.IsVisible == true,
                inventoryVisible = ui?.InventoryPanel?.IsVisible == true,
                atlasVisible = ui?.Atlas?.IsVisible == true,
                mapDeviceWindowVisible = ui?.MapDeviceWindow?.IsVisible == true,
                atlasMapDeviceVisible = ui?.Atlas?.MapDeviceWindow?.IsVisible == true,
                atlasMapDeviceActivateVisible = ui?.Atlas?.MapDeviceWindow?.ActivateButton?.IsVisible == true,
                mapDeviceActivateVisible = ui?.MapDeviceWindow?.ActivateButton?.IsVisible == true,
                auguryVisible = ui?.AuguryFateWindow?.IsVisible == true,
                isEscapeState = gc.Game?.IsEscapeState == true,
                groundLabelsCount = ui?.ItemsOnGroundLabelsVisible?.Count ?? 0,
                stashTabCount = ui?.StashElement?.TotalStashes ?? 0,
                stashActiveIndex = ui?.StashElement?.IndexVisibleStash ?? -1,
            };

            var stashItems = new List<object>();
            try
            {
                var wr = gc.Window.GetWindowRectangle();
                var visStash = ui?.StashElement?.VisibleStash;
                if (ui?.StashElement?.IsVisible == true && visStash?.VisibleInventoryItems != null)
                {
                    foreach (var el in visStash.VisibleInventoryItems.Take(80))
                    {
                        var item = el?.Item;
                        if (item == null) continue;
                        item.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b);
                        item.TryGetComponent<ExileCore.PoEMemory.Components.Stack>(out var s);
                        item.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var m);
                        var r = el!.GetClientRect();
                        stashItems.Add(new
                        {
                            path = item.Path ?? "",
                            baseName = b?.Name ?? "",
                            stack = s?.Size ?? 1,
                            identified = m?.Identified ?? true,
                            absX = (int)(wr.X + r.Center.X),
                            absY = (int)(wr.Y + r.Center.Y),
                        });
                    }
                }
            }
            catch { }

            var objects = new List<object>();
            try
            {
                var pPos = gc.Player.GridPosNum;
                foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (e.Type == ExileCore.Shared.Enums.EntityType.Monster ||
                        e.Type == ExileCore.Shared.Enums.EntityType.Player ||
                        e.Type == ExileCore.Shared.Enums.EntityType.Effect)
                        continue;
                    var path = e.Path ?? "";
                    if (path.Contains("Stash") || path.Contains("MappingDevice") || path.Contains("MapDevice") ||
                        path.Contains("Portal") || path.Contains("Augury") || path.Contains("Cauldron") ||
                        path.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("Sacred", StringComparison.OrdinalIgnoreCase) ||
                        (e.RenderName != null && (e.RenderName.Contains("Roots", StringComparison.OrdinalIgnoreCase) ||
                                                  e.RenderName.Contains("Specimen", StringComparison.OrdinalIgnoreCase) ||
                                                  e.RenderName.Contains("Sacred", StringComparison.OrdinalIgnoreCase))) ||
                        e.Type == ExileCore.Shared.Enums.EntityType.AreaTransition ||
                        e.Type == ExileCore.Shared.Enums.EntityType.TownPortal ||
                        e.Type == ExileCore.Shared.Enums.EntityType.Stash)
                    {
                        objects.Add(new
                        {
                            id = e.Id,
                            type = e.Type.ToString(),
                            path,
                            name = e.RenderName ?? "",
                            x = (int)e.GridPosNum.X,
                            y = (int)e.GridPosNum.Y,
                            dist = Math.Round(System.Numerics.Vector2.Distance(pPos, e.GridPosNum), 1),
                            targetable = e.IsTargetable,
                        });
                    }
                }
            }
            catch { }

            var atlasDebug = new Dictionary<string, object>();
            try
            {
                var atlas = ui?.Atlas;
                if (atlas != null)
                {
                    var winRect = gc.Window.GetWindowRectangle();
                    atlasDebug["isVisible"] = atlas.IsVisible;
                    atlasDebug["childCount"] = atlas.ChildCount;
                    atlasDebug["mapDeviceStorageVis"] = atlas.MapDeviceStorage?.IsVisible == true;
                    atlasDebug["mapDeviceStorageCc"] = atlas.MapDeviceStorage?.ChildCount ?? -1;
                    atlasDebug["mapDeviceWinVis"] = atlas.MapDeviceWindow?.IsVisible == true;
                    atlasDebug["mapDeviceWinTitle"] = atlas.MapDeviceWindow?.Title?.Text ?? "";
                    atlasDebug["mapDeviceWinActVis"] = atlas.MapDeviceWindow?.ActivateButton?.IsVisible == true;
                    atlasDebug["mapDeviceWinActActive"] = atlas.MapDeviceWindow?.ActivateButton?.IsActive == true;
                    atlasDebug["mapDeviceWinMapSlotCc"] = atlas.MapDeviceWindow?.MapSlot?.ChildCount ?? -1;
                    try
                    {
                        var texts = new List<string>();
                        void CollectTexts(ExileCore.PoEMemory.Element? el, int depth)
                        {
                            if (el == null || !el.IsVisible || depth > 7 || texts.Count >= 35) return;
                            var t = el.Text?.Trim();
                            if (!string.IsNullOrEmpty(t)) texts.Add($"[d{depth}] {t}");
                            var kids = el.Children;
                            if (kids == null) return;
                            for (int k = 0; k < kids.Count && texts.Count < 35; k++)
                                CollectTexts(kids[k], depth + 1);
                        }
                        CollectTexts(atlas.MapDeviceWindow, 0);
                        atlasDebug["mapDeviceWinTexts"] = texts;

                        // Compact UI tree of atlas.MapDeviceWindow for PoE 3.30 Thread slot discovery
                        var winTree = new List<string>();
                        void DumpTree(ExileCore.PoEMemory.Element? el, string path, int depth)
                        {
                            if (el == null || depth > 7 || winTree.Count >= 180) return;
                            var r = el.GetClientRect();
                            var t = el.Text?.Trim();
                            var tex = el.TextureName;
                            if (!string.IsNullOrEmpty(tex))
                            {
                                var slash = tex.LastIndexOf('/');
                                if (slash >= 0 && slash + 1 < tex.Length) tex = tex.Substring(slash + 1);
                            }
                            var tip = "";
                            try { tip = el.Tooltip?.Text?.Trim() ?? ""; } catch { }
                            var entPath = "";
                            try
                            {
                                var ent = el.Entity ?? el.AsObject<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>()?.Item;
                                if (ent != null && ent.IsValid) entPath = ent.Path ?? "";
                            }
                            catch { }
                            var info = $"{path} v={(el.IsVisible ? 1 : 0)} a={(el.IsActive ? 1 : 0)} cc={el.ChildCount} r=({r.X:F0},{r.Y:F0},{r.Width:F0}x{r.Height:F0})";
                            if (!string.IsNullOrEmpty(t)) info += $" txt='{t}'";
                            if (!string.IsNullOrEmpty(entPath)) info += $" ent='{entPath}'";
                            if (!string.IsNullOrEmpty(tex)) info += $" tex='{tex}'";
                            if (!string.IsNullOrEmpty(tip)) info += $" tip='{tip.Replace("\n", " ")}'";
                            winTree.Add(info);
                            var kids = el.Children;
                            if (kids == null) return;
                            for (int k = 0; k < kids.Count && winTree.Count < 180; k++)
                                DumpTree(kids[k], $"{path}.{k}", depth + 1);
                        }
                        DumpTree(atlas.MapDeviceWindow, "mdw", 0);
                        atlasDebug["mapDeviceWinTree"] = winTree;

                        var slot = atlas.MapDeviceWindow?.MapSlot;
                        if (slot != null && slot.ChildCount >= 2)
                        {
                            var itemEl = slot.GetChildAtIndex(1)?.AsObject<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>();
                            var ent = itemEl?.Entity;
                            atlasDebug["mapDeviceSlotItem"] = new
                            {
                                path = ent?.Path ?? "",
                                tier = ent != null ? Systems.StashSystem.GetMapTier(ent) : 0,
                                rarity = ent != null && ent.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var sm) ? sm.ItemRarity.ToString() : "",
                                baseName = ent != null && ent.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var sb) ? sb.Name : "",
                            };
                        }
                    }
                    catch { }
                    atlasDebug["stashTabNames"] = gc.IngameState?.IngameUi?.StashElement?.Inventories?.Select(inv => inv?.TabName ?? "").ToList() ?? new List<string>();
                    atlasDebug["winSize"] = new { x = (int)winRect.X, y = (int)winRect.Y, w = (int)winRect.Width, h = (int)winRect.Height };
                }
            }
            catch (Exception ex)
            {
                atlasDebug["error"] = ex.Message;
            }

            // Read-only Trade Market / Offline Merchant / Gold UI diagnostics (for PoE 3.30 async map buying)
            var tradeDebug = new Dictionary<string, object>();
            try
            {
                tradeDebug["gold"] = gc.IngameState?.ServerData?.Gold ?? 0;
                tradeDebug["marketSearchVis"] = ui?.MarketSearchPanel?.IsVisible == true;
                tradeDebug["marketResultsVis"] = ui?.MarketSearchResultsPanel?.IsVisible == true;
                tradeDebug["offlineMerchantVis"] = ui?.OfflineMerchantPanel?.IsVisible == true;
                tradeDebug["purchaseWindowVis"] = ui?.PurchaseWindow?.IsVisible == true;
                tradeDebug["currencyExchangeVis"] = ui?.CurrencyExchangePanel?.IsVisible == true;
                tradeDebug["npcDialogVis"] = ui?.NpcDialog?.IsVisible == true;

                var npcs = new List<object>();
                var pPos = gc.Player.GridPosNum;
                foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (e.Type != ExileCore.Shared.Enums.EntityType.Npc) continue;
                    var ep = e.Path ?? "";
                    var en = e.RenderName ?? "";
                    if (ep.Contains("Faustus", StringComparison.OrdinalIgnoreCase) ||
                        en.Contains("Faustus", StringComparison.OrdinalIgnoreCase) ||
                        ep.Contains("Kirac", StringComparison.OrdinalIgnoreCase) ||
                        en.Contains("Kirac", StringComparison.OrdinalIgnoreCase))
                    {
                        npcs.Add(new
                        {
                            id = e.Id,
                            name = en,
                            path = ep,
                            x = (int)e.GridPosNum.X,
                            y = (int)e.GridPosNum.Y,
                            dist = Math.Round(System.Numerics.Vector2.Distance(pPos, e.GridPosNum), 1),
                        });
                    }
                }
                tradeDebug["npcs"] = npcs;

                static List<string> DumpVisibleTree(ExileCore.PoEMemory.Element? root, string prefix, int maxNodes = 280)
                {
                    var list = new List<string>();
                    if (root == null || !root.IsVisible) return list;
                    void Walk(ExileCore.PoEMemory.Element? el, string path, int depth)
                    {
                        if (el == null || !el.IsVisible || depth > 14 || list.Count >= maxNodes) return;
                        var r = el.GetClientRect();
                        var t = el.TextNoTags?.Trim();
                        var entName = "";
                        try
                        {
                            var ent = el.Entity ?? el.AsObject<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>()?.Item;
                            if (ent != null && ent.IsValid)
                            {
                                ent.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b);
                                int tier = Systems.StashSystem.GetMapTier(ent);
                                entName = $"{b?.Name ?? ent.Path}{(tier > 0 ? $"(T{tier})" : "")}";
                            }
                        }
                        catch { }
                        if (!string.IsNullOrEmpty(t) || !string.IsNullOrEmpty(entName) || depth <= 4 || el.ChildCount == 0)
                        {
                            var line = $"{path} cc={el.ChildCount} r=({r.X:F0},{r.Y:F0},{r.Width:F0}x{r.Height:F0})";
                            if (!string.IsNullOrEmpty(t)) line += $" txt='{t.Replace("\n", " | ")}'";
                            if (!string.IsNullOrEmpty(entName)) line += $" ent='{entName}'";
                            list.Add(line);
                        }
                        var kids = el.Children;
                        if (kids == null) return;
                        for (int i = 0; i < kids.Count && list.Count < maxNodes; i++)
                            Walk(kids[i], $"{path}.{i}", depth + 1);
                    }
                    Walk(root, prefix, 0);
                    return list;
                }

                if (ui?.MarketSearchPanel?.IsVisible == true)
                    tradeDebug["marketSearchTree"] = DumpVisibleTree(ui.MarketSearchPanel, "ms");
                if (ui?.MarketSearchResultsPanel?.IsVisible == true)
                {
                    tradeDebug["marketResultsTree"] = DumpVisibleTree(ui.MarketSearchResultsPanel, "mr");
                    try
                    {
                        var btnContainer = ui.MarketSearchResultsPanel.GetChildFromIndices(1, 3, 1, 0, 0, 0, 1, 2, 0, 4);
                        if (btnContainer?.Children != null)
                        {
                            var btns = new List<string>();
                            for (int bi = 0; bi < btnContainer.Children.Count; bi++)
                            {
                                var b = btnContainer.Children[bi];
                                if (b == null) continue;
                                var br = b.GetClientRect();
                                var tip = b.Tooltip?.TextNoTags ?? "";
                                if (string.IsNullOrEmpty(tip) && b.Tooltip?.Children != null)
                                    tip = string.Join(" | ", b.Tooltip.Children.Select(c => c?.TextNoTags ?? "").Where(s => !string.IsNullOrWhiteSpace(s)));
                                btns.Add($"btn[{bi}] vis={b.IsVisible} r=({br.X:F0},{br.Y:F0},{br.Width:F0}x{br.Height:F0}) tex='{b.TextureName}' tip='{tip}'");
                            }
                            tradeDebug["row0Buttons"] = btns;
                        }
                    }
                    catch { }
                }
                if (ui?.OfflineMerchantPanel?.IsVisible == true)
                    tradeDebug["offlineMerchantTree"] = DumpVisibleTree(ui.OfflineMerchantPanel, "om", maxNodes: 350);
                if (ui?.PurchaseWindow?.IsVisible == true)
                    tradeDebug["purchaseWindowTree"] = DumpVisibleTree(ui.PurchaseWindow, "pw");
                try
                {
                    var hov = gc.IngameState?.UIHoverElement;
                    if (hov != null)
                    {
                        var hr = hov.GetClientRect();
                        tradeDebug["hover"] = new
                        {
                            r = $"{hr.X:F0},{hr.Y:F0},{hr.Width:F0}x{hr.Height:F0}",
                            txt = hov.TextNoTags ?? "",
                            tex = hov.TextureName ?? "",
                            tip = hov.Tooltip?.TextNoTags ?? "",
                            tipKids = hov.Tooltip?.Children?.Select(c => c?.TextNoTags ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
                        };
                    }
                }
                catch { }
            }
            catch (Exception ex)
            {
                tradeDebug["error"] = ex.Message;
            }

            object? playerDiag = null;
            object? resurrectDiag = null;
            var skillsDetailed = new List<object>();
            var actorSkillsAll = new List<object>();
            try
            {
                var p = gc.Player;
                p.TryGetComponent<ExileCore.PoEMemory.Components.Life>(out var pLife);
                p.TryGetComponent<ExileCore.PoEMemory.Components.Actor>(out var pActor);
                var act = pActor?.CurrentAction;
                playerDiag = new
                {
                    isAlive = p.IsAlive,
                    hp = pLife?.CurHP ?? 0,
                    maxHp = pLife?.MaxHP ?? 0,
                    mana = pLife?.CurMana ?? 0,
                    maxMana = pLife?.MaxMana ?? 0,
                    gridX = Math.Round(p.GridPosNum.X, 1),
                    gridY = Math.Round(p.GridPosNum.Y, 1),
                    animation = pActor?.Animation.ToString() ?? "",
                    currentActionId = act?.Skill?.Id ?? 0,
                    currentActionSkill = act?.Skill?.Name ?? "",
                    currentActionDestX = act?.DestinationX ?? 0,
                    currentActionDestY = act?.DestinationY ?? 0,
                };

                var revivePanel = ui?.ResurrectPanel;
                var atCp = revivePanel?.ResurrectAtCheckpoint;
                var cpRect = atCp?.IsVisible == true ? atCp.GetClientRect() : default;
                resurrectDiag = new
                {
                    panelVisible = revivePanel?.IsVisible == true,
                    checkpointVisible = atCp?.IsVisible == true,
                    checkpointRect = atCp?.IsVisible == true
                        ? new { x = (int)cpRect.X, y = (int)cpRect.Y, w = (int)cpRect.Width, h = (int)cpRect.Height }
                        : null,
                };

                var barIds = gc.IngameState?.ServerData?.SkillBarIds;
                if (pActor?.ActorSkills != null)
                {
                    foreach (var s in pActor.ActorSkills)
                    {
                        actorSkillsAll.Add(new
                        {
                            id = (int)s.Id,
                            idU16 = (ushort)s.Id,
                            name = s.Name ?? "",
                            internalName = s.InternalName ?? "",
                            slotIdx = s.SkillSlotIndex,
                            onBar = s.IsOnSkillBar,
                            canBeUsed = s.CanBeUsed,
                        });
                    }
                }
                if (barIds != null && pActor?.ActorSkills != null)
                {
                    var map = new Dictionary<int, ExileCore.PoEMemory.MemoryObjects.ActorSkill>();
                    foreach (var s in pActor.ActorSkills)
                        map.TryAdd((int)s.Id, s);
                    for (int i = 0; i < Math.Min(barIds.Count, 8); i++)
                    {
                        var id = barIds[i];
                        map.TryGetValue(id, out var sk);
                        skillsDetailed.Add(new
                        {
                            slot = i,
                            key = _combat.KeyForSlot(i).ToString(),
                            id,
                            name = sk?.Name ?? "",
                            internalName = sk?.InternalName ?? "",
                            canBeUsed = sk?.CanBeUsed ?? false,
                            isChanneling = sk?.IsChanneling ?? false,
                            cost = sk?.Cost ?? 0,
                        });
                    }
                }
            }
            catch { }

            return new
            {
                inGame = true,
                area = gc.Area?.CurrentArea?.Name ?? "",
                isHideout = gc.Area?.CurrentArea?.IsHideout == true,
                player = playerDiag,
                resurrect = resurrectDiag,
                skillsDetailed,
                actorSkillsAll,
                equipped,
                botInput = new
                {
                    backgroundMode = BotInput.BackgroundMode,
                    gameIsForeground = BotInput.GameIsForeground,
                    hwnd = BotInput.ResolvedHwnd,
                    fgHwnd = BotInput.CurrentForegroundHwnd,
                    isRealForeground = BotInput.IsRealForeground,
                    heldKeys = BotInput.GetHeldKeysSnapshot(),
                    isMovementActive = BotInput.IsMovementActive,
                    isMovementSuspended = BotInput.IsMovementSuspended,
                    virtualClientX = BotInput.VirtualClientX,
                    virtualClientY = BotInput.VirtualClientY,
                    rawEventsPerSec = BotInput.RawInputEventsPerSecond,
                    canAct = BotInput.CanAct,
                    lootClickMode = BotInput.LootClickMode,
                    fastLootActiveEngine = BotInput.ActiveFastLootEngine,
                    fastLootPostMsgClicks = BotInput.FastLootPostMsgClicks,
                    fastLootRestoreClicks = BotInput.FastLootRestoreClicks,
                    fastLootPostMsgAutoFallback = BotInput.FastLootPostMsgAutoFallback,
                    recentActions = BotInput.GetRecentActions(15).Select(a => new
                    {
                        t = a.Timestamp.ToString("HH:mm:ss.fff"),
                        type = a.Type,
                        key = a.Key?.ToString(),
                        x = a.Position?.X,
                        y = a.Position?.Y,
                        ok = a.Accepted,
                    }),
                },
                tileMap = new { isLoaded = _tileMap.IsLoaded, tileCount = _tileMap.TileCount, loadedArea = _tileMap.LoadedArea },
                ui = uiState,
                pinnedPopups = FindVisiblePinnedKeywordPopups(gc).Select(p => new
                {
                    title = p.Title,
                    panel = $"{p.PanelRect.X:F0},{p.PanelRect.Y:F0},{p.PanelRect.Width:F0}x{p.PanelRect.Height:F0}",
                    closeBtn = $"{p.CloseBtnRect.X:F0},{p.CloseBtnRect.Y:F0},{p.CloseBtnRect.Width:F0}x{p.CloseBtnRect.Height:F0}",
                }).ToList(),
                atlasDebug,
                tradeDebug,
                inventoryCount = invItems.Count,
                inventory = invItems,
                flasks,
                shortcuts,
                stashItemsCount = stashItems.Count,
                stashItems,
                objects,
                combat = new
                {
                    inCombat = _combat.InCombat,
                    nearbyMonsters = _combat.NearbyMonsterCount,
                    cachedMonsters = _combat.CachedMonsterCount,
                    unreachableCount = _combat.UnreachableClusterCount,
                    hasBlocked = _combat.NearestBlockedPos.HasValue,
                    hasDormant = _combat.NearestDormantPos.HasValue,
                    dormantPath = _combat.NearestDormantPath ?? "",
                    lastAction = _combat.LastAction,
                    lastSkillAction = _combat.LastSkillAction,
                    isChanneling = _combat.IsChanneling,
                },
                loot = new
                {
                    hasLootNearby = _loot.HasLootNearby,
                    candidates = _loot.Candidates.Count,
                    failed = _loot.FailedCount,
                    lastSkipReason = _loot.LastSkipReason,
                },
                mapDevice = new { phase = _mapDevice.Phase.ToString(), status = _mapDevice.Status },
                stash = new { status = _stash.Status, itemsStored = _stash.ItemsStored },
                interaction = new { isBusy = _interaction.IsBusy, status = _interaction.Status },
            };
        }

        /// <summary>
        /// ExileCore callback — fires once per area transition, before Tick() resumes.
        /// Replaces manual CurrentAreaHash polling in the tick loop.
        /// </summary>
        public override void AreaChange(AreaInstance area)
        {
            var currentArea = area?.Name ?? "";
            var currentHash = GameController.IngameState?.Data?.CurrentAreaHash ?? 0;
            if (currentHash == 0) return; // Not loaded yet

            // Skip if same hash (ExileCore may fire AreaChange on reload without actual transition)
            if (currentHash == _lastAreaHash) return;

            var previousAreaName = _lastAreaName;
            LogMessage($"[BotCore] Area changed: '{previousAreaName}' -> '{currentArea}' (hash {_lastAreaHash} -> {currentHash})");

            // Cache current area state before switching (death portal re-entry & sub-zone round-trip).
            // Keyed by exact AreaHash so each map instance always updates its latest coverage snapshot
            // and never collides with a previous map or a same-named sub-zone.
            if (_lastAreaHash != 0 && !string.IsNullOrEmpty(previousAreaName) && _exploration.IsInitialized)
            {
                // Only force-complete active mechanic on non-hideout transitions (e.g., sub-zone portals).
                // On death return to hideout, preserve the active mechanic so Harvest/etc. can be finished on re-entry.
                bool goingToHideout = currentArea.Contains("Hideout", StringComparison.OrdinalIgnoreCase);
                if (!goingToHideout)
                    _mechanics.ForceCompleteActive();

                _areaStateCache[_lastAreaHash] = new AreaStateCache
                {
                    Exploration = _exploration.CreateSnapshot(),
                    Mechanics = _mechanics.CreateSnapshot(),
                    AreaHash = _lastAreaHash,
                    CachedAt = DateTime.Now,
                };

                // Evict oldest if cache is full
                while (_areaStateCache.Count > MaxCachedAreas)
                {
                    long oldestKey = 0;
                    var oldestTime = DateTime.MaxValue;
                    foreach (var kv in _areaStateCache)
                    {
                        if (kv.Value.CachedAt < oldestTime)
                        {
                            oldestTime = kv.Value.CachedAt;
                            oldestKey = kv.Key;
                        }
                    }
                    if (oldestKey != 0) _areaStateCache.Remove(oldestKey);
                    else break;
                }

                _ctx.Log($"[Cache] Saved area state for '{previousAreaName}' hash={_lastAreaHash} (cov={_exploration.ActiveBlobCoverage:P0}, {_areaStateCache.Count} cached)");
            }

            _lastAreaName = currentArea;
            _lastAreaHash = currentHash;
            _areaChangedAt = DateTime.Now;

            // Start a DataStore run record whenever we enter a new combat map zone
            if (_dataStore != null && area != null && !area.IsHideout && !area.IsTown && _activeRunId == 0)
            {
                _activeRunId = _dataStore.StartRun(_mode.Name, currentArea);
                _activeRunArea = currentArea;
                _activeRunStartChaos = _lootTracker.TotalChaosValue;
                _activeRunStartExpenseChaos = _lootTracker.TotalExpenseChaos;
                _activeRunStartItems = _lootTracker.TotalItemsLooted;
            }
            _tileMap.Clear();
            _tileMap.Load(GameController);
            _ctx.TileScan = _tileMap.IsLoaded
                ? TileScanner.ScanMapWide(_tileMap)
                : null;
            if (_ctx.TileScan != null)
                LogMessage($"[TileScan] {currentArea}: {_ctx.TileScan.DetectedMechanics.Count} mechanics detected (map-wide)");
            _loot.ClearFailed();
            _entityCache.Rebuild(GameController.EntityListWrapper.OnlyValidEntities);
            // Initialize ThreatMap from pathfinding grid, then populate from existing entities
            var pfGridForThreat = GameController.IngameState?.Data?.RawPathfindingData;
            if (pfGridForThreat != null)
            {
                _threatMap.Initialize(pfGridForThreat);
                _threatMap.RebuildFromEntities(_entityCache.Monsters);
            }
            _combat.ClearUnreachable();
            _combat.RefreshKeybindings(GameController);
            _altarHandler.Reset();
            _lootTracker.OnAreaChanged(currentHash);
            ClearMinimapIcons();
            ScanMinimapIcons();

            // Check if we have cached state for this exact AreaHash
            // (returning via portal after death or returning from a sub-zone to the original map instance)
            if (_areaStateCache.TryGetValue(currentHash, out var cached))
            {
                _exploration.RestoreSnapshot(cached.Exploration);
                _mechanics.RestoreSnapshot(cached.Mechanics);
                _areaStateCache.Remove(currentHash);
                var restoreTerrain = GameController.IngameState?.Data?.RawPathfindingData;
                var restoreTarget = GameController.IngameState?.Data?.RawTerrainTargetingData;
                if (restoreTerrain != null && GameController.Player != null)
                {
                    var pGrid = new Vector2(GameController.Player.GridPosNum.X, GameController.Player.GridPosNum.Y);
                    int beforeBlob = _exploration.ActiveBlobIndex;
                    int syncedBlob = _exploration.EnterNewBlob(restoreTerrain, restoreTarget, pGrid,
                        Settings.Build.BlinkRange.Value);
                    if (syncedBlob >= 0 && syncedBlob != beforeBlob)
                        _ctx.Log($"[Cache] Synced active blob after restore: #{beforeBlob} -> #{syncedBlob} at ({pGrid.X:F0},{pGrid.Y:F0})");
                }
                _ctx.Log($"[Cache] Restored area state for '{currentArea}' hash={currentHash} (blob #{_exploration.ActiveBlobIndex}, cov={_exploration.ActiveBlobCoverage:P0})");
            }
            else
            {
                // Fresh area or different instance — reset mechanics and initialize exploration
                // Do NOT remove cache entry — sub-zones (wish zones) share the same area name
                // and we need the original map's cache intact for when the player returns
                _mechanics.Reset();

                var terrainData = GameController.IngameState?.Data?.RawPathfindingData;
                var targetingData = GameController.IngameState?.Data?.RawTerrainTargetingData;
                if (terrainData != null && GameController.Player != null)
                {
                    var playerGrid = new Vector2(
                        GameController.Player.GridPosNum.X,
                        GameController.Player.GridPosNum.Y);
                    _exploration.Initialize(terrainData, targetingData, playerGrid,
                        Settings.Build.BlinkRange.Value);
                }
            }
        }

        private DateTime _lastTickErrorLog = DateTime.MinValue;
        private DateTime _lastRenderErrorLog = DateTime.MinValue;

        public override Job Tick()
        {
            if (Settings?.Enable?.Value != true || GameController == null)
                return base.Tick();

            if (!GameController.InGame)
            {
                try { TickWebServer(); } catch { }
                try { TickOutOfGameRelog(); } catch { }
                return base.Tick();
            }

            try
            {
                long tickStart = System.Diagnostics.Stopwatch.GetTimestamp();
                TickSafe();
                if (Settings.Running.Value)
                {
                    double tickMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tickStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    double deltaMs = GameController.DeltaTime;
                    if (double.IsFinite(tickMs) && tickMs >= 0.0)
                        _perf.RecordValue("bot.tickMs", tickMs);
                    if (double.IsFinite(deltaMs) && deltaMs > 0.0 && deltaMs < 5000.0)
                        _perf.RecordValue("game.deltaMs", deltaMs);
                }
            }
            catch (Exception ex)
            {
                // Safety: never leave movement or channeling keys stuck down after an unhandled tick error
                try
                {
                    Systems.BotInput.CancelPendingInputs();
                    if (Systems.BotInput.IsMovementActive)
                        Systems.BotInput.StopMovement();
                    if (Systems.BotInput.HasHeldKeys)
                        Systems.BotInput.ReleaseAllKeys();
                }
                catch { }

                if ((DateTime.Now - _lastTickErrorLog).TotalSeconds >= 5)
                {
                    _lastTickErrorLog = DateTime.Now;
                    var frames = ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Take(4)
                        .Select(f => f.Trim()) ?? Array.Empty<string>();
                    LogError($"[AutoExile] Tick error: {ex.Message} | {string.Join(" <= ", frames)}");
                }
            }

            return base.Tick();
        }

        private void TickSafe()
        {

            // Web server: push status snapshot + process commands
            // Runs before all early returns so the dashboard stays live even when
            // POE is unfocused or an async action is in flight.
            TickWebServer();

            // Update active-runtime accounting on every tick (even when POE is
            // unfocused) so the timer reflects real elapsed wall time accurately.
            // Pause edges are based on Settings.Running.Value.
            _runtime.Tick(Settings.Running.Value);

            // Hard stop on max runtime — flips Running off; user must reset the
            // timer (or bump MaxRuntimeMinutes) to resume.
            if (Settings.Running.Value && _runtime.IsExpired(Settings.Run.MaxRuntimeMinutes.Value))
            {
                Settings.Running.Value = false;
                Systems.BotInput.CancelPendingInputs();
                Systems.BotInput.StopMovement();
                Systems.BotInput.ReleaseAllKeys();
                LogMessage($"[AutoExile] Max runtime ({Settings.Run.MaxRuntimeMinutes.Value} min) reached — bot stopped");
            }

            // Periodic config save — persists ImGui setting changes to config.json
            // so they survive plugin reloads (web UI changes save immediately, but
            // ImGui changes only live in memory without this).
            if ((DateTime.Now - _lastConfigSave).TotalSeconds >= ConfigSaveIntervalSec)
            {
                _lastConfigSave = DateTime.Now;
                _profileManager?.SaveActive(Settings);
            }

            // Sync foreground & background-input mode + polite mouse yield.
            // In BackgroundMode, all input is sent directly to the PoE window HWND via Win32 PostMessage
            // without touching the physical mouse cursor or requiring PoE to be the foreground window.
            bool bgMode = Settings.BackgroundMode.Value;
            Systems.BotInput.BackgroundMode = bgMode;
            Systems.BotInput.NoPhysicalMouseNavigation = Settings.NoPhysicalMouseNavigation.Value;
            Systems.BotInput.YieldMouseToUser = Settings.YieldMouseToUser.Value;
            Systems.BotInput.UserMouseYieldSeconds = Settings.UserMouseYieldSeconds.Value;
            Systems.BotInput.SmoothMouseMovement = Settings.SmoothMouseMovement.Value;
            Systems.BotInput.MouseMoveSpeed = Settings.MouseMoveSpeed.Value;
            var configuredLootMode = Settings.Loot.LootClickMode.Value ?? "Auto (No Mouse Steal)";
            if (Systems.BotInput.LootClickMode != configuredLootMode)
            {
                Systems.BotInput.LootClickMode = configuredLootMode;
                if (configuredLootMode == "Auto (No Mouse Steal)")
                    Systems.BotInput.ResetFastLootAutoProbe();
            }

            // Live Win32 emergency stop hotkey (Insert / Pause / F10) — stops immediately on first press
            if (Systems.BotInput.ConsumeToggleRunningHotkey(Settings.ToggleRunning.Value.Key))
                ToggleBotRunning("hotkey");

            try
            {
                var hwnd = GameController.Window.Process?.MainWindowHandle ?? IntPtr.Zero;
                if (hwnd != IntPtr.Zero)
                    Systems.BotInput.GameWindowHandle = hwnd;
            }
            catch { }

            // Check live Win32 GetForegroundWindow() in addition to ExileCore's cached flag so
            // physical mouse/key input stops immediately on the very frame PoE loses focus.
            bool isForeground = GameController.IsForeGroundCache && Systems.BotInput.IsRealForeground;
            if (Settings.Running.Value && !bgMode && !_autoFocusedOnStart && !isForeground &&
                Systems.BotInput.GameWindowHandle != IntPtr.Zero)
            {
                _autoFocusedOnStart = true;
                if (Systems.BotInput.TryFocusGameWindow())
                    LogMessage("[AutoExile] Restored focus to Path of Exile window after startup");
                isForeground = GameController.IsForeGroundCache && Systems.BotInput.IsRealForeground;
            }
            Systems.BotInput.GameIsForeground = isForeground || (bgMode && Systems.BotInput.GameWindowHandle != IntPtr.Zero);
            if (!isForeground && !bgMode)
            {
                if (_wasForeground || Systems.BotInput.IsMovementActive || Systems.BotInput.HasHeldKeys)
                {
                    Systems.BotInput.CancelPendingInputs();
                    Systems.BotInput.ReleaseAllKeys();
                    Systems.BotInput.StopMovement();
                    Systems.BotInput.ResetUserMouseTracking();
                    _wasForeground = false;
                }
                return;
            }
            if (!_wasForeground && isForeground)
                Systems.BotInput.ResetUserMouseTracking();
            _wasForeground = isForeground;

            // Polite mouse: if the user physically moved their mouse, immediately yield cursor & movement
            // so the bot never fights the user's hand while they click Pause, UI, or switch windows.
            if (Settings.Running.Value && Systems.BotInput.CheckUserMouseActivity())
            {
                if (_navigation.IsNavigating)
                    _navigation.Stop(GameController);
                return;
            }

            _ctx.DeltaTime = (float)GameController.DeltaTime;
            _ctx.MinimapIcons = _knownMinimapIcons;

            // Populate map name list from atlas data (once, when Files are ready)
            if (!_mapListPopulated)
                PopulateMapList();

            // Sync stash tab names into settings dropdowns when stash is visible
            SyncStashTabNames();

            // Toggle running hotkey is now in Render() so it's never blocked by early returns.

            // An async action is in flight (cursor settle, key hold).
            // Still tick combat for self-cast skills (RF, guards, etc.) and mode for state updates,
            // but skip navigation which would queue conflicting cursor movements.
            var canAct = Systems.BotInput.CanAct;

            // Retry exploration init if it was missed (terrain data not ready when AreaChange fired)
            if (!_exploration.IsInitialized && GameController.Player != null)
            {
                var terrainData = GameController.IngameState?.Data?.RawPathfindingData;
                var targetingData = GameController.IngameState?.Data?.RawTerrainTargetingData;
                if (terrainData != null)
                {
                    var playerGrid = new Vector2(
                        GameController.Player.GridPosNum.X,
                        GameController.Player.GridPosNum.Y);
                    _exploration.Initialize(terrainData, targetingData, playerGrid,
                        Settings.Build.BlinkRange.Value);
                }
            }

            // Update exploration coverage each tick
            if (_exploration.IsInitialized && GameController.Player != null)
            {
                var playerGrid = new Vector2(
                    GameController.Player.GridPosNum.X,
                    GameController.Player.GridPosNum.Y);
                _exploration.Update(playerGrid);

                // Scan for area transition entities and record them
                ScanAreaTransitions();

                // Periodic minimap icon scan — tiles load at ~2x network bubble as player moves
                ScanMinimapIcons();
            }

            // Sync settings → systems
            _navigation.BlinkRange = Settings.Build.BlinkRange.Value;
            _navigation.DashMinDistance = Settings.Build.DashMinDistance.Value;
            _navigation.PathMergeThreshold = Settings.Build.PathMergeThreshold.Value;
            BotInput.ActionCooldownMs = Settings.ActionCooldownMs.Value;
            BotInput.WindowRect = GameController.Window.GetWindowRectangleTimeCache;
            BotInput.SafetyLog = msg => LogMessage(msg);
            // Update Equipment Paperdoll click-protection rectangle every tick while InventoryPanel is open
            try
            {
                var invPanel = GameController.IngameState?.IngameUi?.InventoryPanel;
                if (invPanel?.IsVisible == true)
                {
                    var wr = BotInput.WindowRect;
                    var pr = invPanel.GetClientRect();
                    var bag = invPanel[ExileCore.Shared.Enums.InventoryIndex.PlayerInventory];
                    var br = bag?.GetClientRect() ?? SharpDX.RectangleF.Empty;
                    float topY = wr.Y + pr.Y - 6f;
                    float botY = (br.Height > 40f && br.Y > pr.Y + 40f)
                        ? (wr.Y + br.Y - 4f)
                        : (wr.Y + pr.Y + pr.Height * 0.54f);
                    BotInput.ProtectedEquipmentAbsRect = new SharpDX.RectangleF(
                        wr.X + pr.X - 6f, topY, pr.Width + 12f, Math.Max(0f, botY - topY));
                }
                else
                {
                    BotInput.ProtectedEquipmentAbsRect = SharpDX.RectangleF.Empty;
                }
            }
            catch { BotInput.ProtectedEquipmentAbsRect = SharpDX.RectangleF.Empty; }
            BotInput.TickHeldKeys(); // Safety watchdog — auto-release stale held keys
            BotInput.TickMovementLayer(); // Auto-resume movement after discrete actions

            // Sync primary movement key from skill config → NavigationSystem + CombatSystem
            var primaryMove = Settings.Build.GetPrimaryMovement();
            _navigation.MoveKey = primaryMove?.Key.Value.Key ?? Keys.T;

            // Ensure skill bar is always up to date — NavigationSystem needs MovementSkills
            // for dash-for-speed even when combat is disabled by the active mode
            _combat.RefreshSkillBar(GameController, Settings.Build);

            // Sync movement skills (dash/blink) from CombatSystem → NavigationSystem
            _navigation.MovementSkills = _combat.MovementSkills;

            // Sync threat settings
            var threatSettings = Settings.Threat;
            _threat.Enabled = threatSettings.Enabled.Value;
            _threat.ThreatRadius = threatSettings.ThreatRadius.Value;
            _threat.DodgeTriggerDistance = threatSettings.DodgeTriggerDistance.Value;
            _threat.DodgeMinProgress = threatSettings.DodgeMinProgress.Value;
            _threat.DodgeMaxProgress = threatSettings.DodgeMaxProgress.Value;
            _threat.MonitorRares = threatSettings.MonitorRares.Value;

            // F5 — removed (was Mapping mode toggle, caused accidental mode switches)

            // Debug dump hotkey — F6: dumps game state + recording snapshot + tile signatures
            if (Settings.DumpGameState.PressedOnce())
            {
                LogMessage("[AutoExile] Dumping all debug data...");
                TriggerGameStateDump();
                _recorder.ForceDump("hotkey");
                LogMessage($"[AutoExile] Recording: {_recorder.LastDumpStatus}");
                if (_tileSignatures.Count == 0)
                    ScanTileSignatures();
                LogMessage($"[AutoExile] Tile signatures: {_tileSignatures.Count}");
            }

            // Gameplay recorder hotkey — F9 (toggle on/off, works for both human and bot play)
            if (Settings.RecordGameplay.PressedOnce())
            {
                _humanRecorder.Toggle(GameController, Settings.Running.Value);
                var mode = Settings.Running.Value ? "BOT" : "HUMAN";
                LogMessage($"[AutoExile] Recorder ({mode}): {(_humanRecorder.IsRecording ? "RECORDING" : "stopped")}");
            }

            // Tick human recorder (captures game state each tick while recording)
            if (_humanRecorder.IsRecording)
                _humanRecorder.RecordTick(GameController, _ctx);

            // F7/F8 — removed (folded into F6 dump-all)

            // Clear tile signatures on area change
            if (_tileSignatures.Count > 0 && _lastAreaName != _tileSignatureArea)
                _tileSignatures.Clear();

            // Sync loot settings
            _loot.SkipLowValueUniques = Settings.Loot.SkipLowValueUniques.Value;
            _loot.MinUniqueChaosValue = Settings.Loot.MinUniqueChaosValue.Value;
            _loot.MinUniqueDivineValue = Settings.Loot.MinUniqueDivineValue.Value;
            _loot.SkipUnpricedUniques = Settings.Loot.SkipUnpricedUniques.Value;
            _loot.MinChaosPerSlot = Settings.Loot.MinChaosPerSlot.Value;
            _loot.IgnoreQuestItems = Settings.Loot.IgnoreQuestItems.Value;
            _loot.FilterClusterJewels = Settings.Loot.FilterClusterJewels.Value;
            _loot.MinClusterJewelChaosValue = Settings.Loot.MinClusterJewelChaosValue.Value;
            _loot.MinClusterJewelItemLevel = Settings.Loot.MinClusterJewelItemLevel.Value;
            var clusterWlRaw = Settings.Loot.ClusterJewelWhitelist.Value ?? "";
            _loot.ClusterJewelWhitelist = clusterWlRaw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => s.Length > 0)
                .ToList();
            _loot.FilterSkillGems = Settings.Loot.FilterSkillGems.Value;
            _loot.MinGemChaosValue = Settings.Loot.MinGemChaosValue.Value;
            _loot.AlwaysLoot20QualityGems = Settings.Loot.AlwaysLoot20QualityGems.Value;
            _loot.FilterSynthesisedItems = Settings.Loot.FilterSynthesisedItems.Value;
            // Parse comma-separated whitelist into trimmed entries
            var whitelistRaw = Settings.Loot.SynthesisedWhitelist.Value ?? "";
            _loot.SynthesisedWhitelist = whitelistRaw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => s.Length > 0)
                .ToList();
            // Parse must-loot uniques list
            var mustLootRaw = Settings.Loot.MustLootUniques.Value ?? "";
            _loot.MustLootUniques = new HashSet<string>(
                mustLootRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(s => s.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            _loot.LabelToggleUnstick = Settings.Loot.LabelToggleUnstick.Value;
            _loot.LabelToggleCooldownSeconds = Settings.Loot.LabelToggleCooldownSeconds.Value;
            _loot.PriceService = _ninjaPrice;
            _lootTracker.PriceService = _ninjaPrice;

            // Entity cache — prune stale entries every ~1s
            _interaction.Cache = _entityCache;
            if ((DateTime.Now - _lastEntityPrune).TotalMilliseconds > 1000)
            {
                _entityCache.Prune();
                _lastEntityPrune = DateTime.Now;
            }

            // ThreatMap reconciliation — checks nearby chunks for monster deaths.
            // Internal timer gates to 250ms. Uses EntityCache for O(1) lookups.
            if (GameController.Player != null)
                _threatMap.Reconcile(GameController.Player.GridPosNum, _entityCache);

            // Sync interact radius (global setting used by all systems)
            _interaction.InteractRadius = Settings.InteractRadius.Value;
            _interaction.LogCallback ??= msg => LogMessage($"[AutoExile] {msg}");
            _mapDevice.InteractRadius = Settings.InteractRadius.Value;
            _mapDevice.Interaction = _interaction;
            _stash.InteractRadius = Settings.InteractRadius.Value;

            // Sync latency + click attempts — used by systems for server-response timeouts
            // If user set ExtraLatencyMs to 0, auto-detect from game's ServerData.Latency
            var extraLatency = Settings.ExtraLatencyMs.Value;
            if (extraLatency == 0)
            {
                var serverLatency = GameController.IngameState?.ServerData?.Latency ?? 0;
                extraLatency = serverLatency > 0 ? serverLatency : 0;
            }
            float extraLatencySec = extraLatency / 1000f;
            _interaction.ExtraLatencySec = extraLatencySec;
            _interaction.MaxClickAttempts = Settings.MaxClickAttempts.Value;
            _mapDevice.ExtraLatencySec = extraLatencySec;
            _mapDevice.MaxClickAttempts = Settings.MaxClickAttempts.Value;
            _stash.ExtraLatencySec = extraLatencySec;
            _combat.ExtraLatencySec = extraLatencySec;
            // Parse enemy blacklist
            var blacklistRaw = Settings.Build.BlacklistedEnemies.Value ?? "";
            _combat.BlacklistedEnemies = new HashSet<string>(
                blacklistRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(s => s.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            _navigation.ExtraLatencyMs = extraLatency;

            // Tick ninja price service (league detection, refresh timer)
            _ninjaPrice.Tick(GameController);

            // Sync stash/map device settings
            _stash.ActionCooldownMs = Settings.Loot.StashItemCooldownMs.Value;
            _stash.ApplyIncubators = Settings.AutoApplyIncubators.Value;

            // Record tick state BEFORE early returns so recordings capture paused/loading/settle state
            _recorder.RecordTick(GameController, _mode.Name,
                (_mode as Modes.WaveFarm.WaveFarmMode)?.Status
                ?? (_mode as BossMode)?.Phase.ToString()
                ?? "",
                (_mode as Modes.WaveFarm.WaveFarmMode)?.Decision
                ?? (_mode as BossMode)?.Decision
                ?? "",
                (_mode as Modes.WaveFarm.WaveFarmMode)?.Status
                ?? (_mode as BossMode)?.Status
                ?? "",
                _navigation, _interaction, _loot, _threat);

            // Only run full mode logic when running
            if (!Settings.Running)
            {
                BotInput.ReleaseAllKeys();
                BotInput.StopMovement();
                return;
            }

            // Global interrupts — handle before mode gets control
            if (!HandleInterrupts())
                return;

            // Area change settle — entity list and game state aren't reliable for
            // a few seconds after zone transition. Skip mode logic to prevent
            // stale entity reads (e.g., mechanic re-detection from old zone data).
            if ((DateTime.Now - _areaChangedAt).TotalSeconds < AreaSettleSeconds)
                return;

            // Reset out-of-game relog counters once safely back in-game
            _relogLastScreen = "";
            _relogAttempts = 0;
            _relogBackoffUntil = DateTime.MinValue;
            _autoRelogStatus = "";

            // Auto-return from Town to Hideout via /hideout (e.g. after disconnect + auto-relog).
            // Never interfere with modes that intentionally operate in town/Rogue Harbour.
            var curArea = GameController.Area?.CurrentArea;
            if (Settings.AutoRelogOnDisconnect.Value &&
                curArea != null && curArea.IsTown && !curArea.IsHideout)
            {
                if (_townEnteredAt == DateTime.MinValue)
                {
                    _townEnteredAt = DateTime.Now;
                    _townHideoutAttempts = 0;
                }
                if ((DateTime.Now - _townEnteredAt).TotalSeconds >= 2.0 &&
                    (DateTime.Now - _lastHideoutCmdAt).TotalSeconds >= (_townHideoutAttempts >= 5 ? 20.0 : 7.5) &&
                    BotInput.CanAct && !BotInput.IsBatchRunning)
                {
                    // Close any open town UI first so Enter opens chat reliably
                    var townUi = GameController.IngameState?.IngameUi;
                    if (townUi?.StashElement?.IsVisible == true ||
                        townUi?.InventoryPanel?.IsVisible == true ||
                        townUi?.NpcDialog?.IsVisible == true)
                    {
                        BotInput.PressKey(System.Windows.Forms.Keys.Space);
                    }
                    else if (BotInput.SendChatCommand("/hideout"))
                    {
                        _lastHideoutCmdAt = DateTime.Now;
                        _townHideoutAttempts++;
                        LogMessage($"[AutoExile] In town ('{curArea.Name}') — sent /hideout via chat (attempt #{_townHideoutAttempts})");
                    }
                }
                _autoRelogStatus = $"In town ({curArea.Name}) — teleporting to hideout (/hideout)";
                return;
            }
            else
            {
                _townEnteredAt = DateTime.MinValue;
                _townHideoutAttempts = 0;
            }

            // Emergency Life/Mana flasks ALWAYS run in combat zones, even during the 50ms CanTick floor
            // or post-action cooldown, so survival flasks are never delayed by recent input events.
            // emergencyOnly=true ensures utility flasks never steal CanAct before mode/mechanic clicks.
            if (GameController.Player?.IsAlive == true && curArea != null && !curArea.IsHideout && !curArea.IsTown)
            {
                _combat.TickFlasks(GameController, Settings.Build, emergencyOnly: true);

                // Anti-lag momentum brake for Ranged builds: always refresh threat scan after a slow tick
                // (>=110ms), but only kill Move-Only (T) when threats are present or on a sudden lag spike
                // after normal frames — never continuously during sustained low FPS with zero monsters.
                var nowTick = DateTime.Now;
                if (_combat.Profile.Positioning == CombatPositioning.Ranged &&
                    _lastCombatZoneTickAt != DateTime.MinValue)
                {
                    double tickGapMs = (nowTick - _lastCombatZoneTickAt).TotalMilliseconds;
                    if (tickGapMs >= 110.0)
                    {
                        _combat.InvalidateThreatScan();
                        bool hasThreat = _combat.InCombat || _combat.NearbyMonsterCount > 0 || _threat.DodgeUrgent;
                        bool suddenLagSpike = tickGapMs >= 250.0 && _prevCombatTickMs > 0.0 && _prevCombatTickMs < 90.0;
                        if (hasThreat || suddenLagSpike)
                            BotInput.StopMovement();
                    }
                    _prevCombatTickMs = tickGapMs;
                }
                _lastCombatZoneTickAt = nowTick;
            }
            else
            {
                _lastCombatZoneTickAt = DateTime.MinValue;
                _prevCombatTickMs = 0.0;
            }

            // ALWAYS tick threat detection BEFORE the HardFloorMs gate so volatile daemons,
            // slams, and explosions are detected with zero 50ms input-blackout delay!
            _threat.IsRangedBuild = _combat.Profile.Positioning == CombatPositioning.Ranged;
            _threat.Tick(GameController);
            _combat.Threats = _threat;
            _navigation.SetHazardZones(_threat.ActiveHazardZones);
            _navigation.SetThreatMap(_threatMap);

            // Hard floor — if raw input was sent very recently (async completion,
            // movement layer resume, etc.), skip routine tick logic.
            // Survival exception: NEVER skip a tick when ThreatSystem signals an urgent dodge
            // or a Ranged build has a melee emergency (< 26g) requiring instant blink/kite!
            bool urgentSurvivalBypass = _threat.DodgeUrgent;
            if (!urgentSurvivalBypass &&
                _combat.Profile.Positioning == CombatPositioning.Ranged &&
                _combat.NearestMonsterPos.HasValue && GameController.Player != null)
            {
                var pGridNow = new System.Numerics.Vector2(GameController.Player.GridPosNum.X, GameController.Player.GridPosNum.Y);
                if (System.Numerics.Vector2.Distance(pGridNow, _combat.NearestMonsterPos.Value) < 26f)
                    urgentSurvivalBypass = true;
            }
            if (!BotInput.CanTick && !urgentSurvivalBypass)
                return;

            // Maven fight recorder — always runs, independent of bot mode
            _mavenRecorder.Tick(GameController);

            // Auto-dismiss PoE 3.30 pinned keyword tooltip popups (e.g. "RANDOM BREACH THREAD MODIFIERS")
            // which persist across zones, ignore Escape/Space, and physically block Stash/Loot/Portals!
            if (canAct && !BotInput.IsBatchRunning && TryDismissPinnedKeywordPopups(GameController))
                return;

            // Let the active mode decide what to do (may set up navigation paths)
            _mode.Tick(_ctx);

            // Record dodge action (set during mode tick, after recorder snapshot)
            if (_mode is BossMode bm && !string.IsNullOrEmpty(bm.LastDodgeAction))
                _recorder.SetDodgeAction(bm.LastDodgeAction);

            // Navigation ticks AFTER mode — mode sets up/updates paths, then nav executes movement.
            // This prevents stale walk commands: the walk command always targets the current path,
            // not a path that's about to be replaced.
            // Only tick nav when no async action is in flight AND no channel skill (e.g. Cyclone)
            // is actively steering the character — otherwise Navigation presses Move-Only (T) and
            // immediately cancels the channel!
            if (canAct && !_combat.IsChanneling)
                _navigation.Tick(GameController);

            // Auto level gems (global, runs across all modes)
            TickGemLevelUp();
        }

        public override void Render()
        {
            if (Settings?.Enable?.Value != true || GameController == null || !GameController.InGame || Graphics == null)
                return;

            try
            {
                RenderSafe();
            }
            catch (Exception ex)
            {
                if ((DateTime.Now - _lastRenderErrorLog).TotalSeconds >= 5)
                {
                    _lastRenderErrorLog = DateTime.Now;
                    LogError($"[AutoExile] Render error: {ex.Message}");
                }
            }
            finally
            {
                if (_ctx != null)
                    _ctx.Graphics = null;
            }
        }

        private void ToggleBotRunning(string source)
        {
            Settings.Running.Value = !Settings.Running.Value;
            if (Settings.Running.Value)
            {
                BotInput.ResetUserMouseTracking();
                if (!_lootTracker.IsActive)
                    _lootTracker.StartSession();
                LogMessage($"[AutoExile] Bot RESUMED ({source})");
            }
            else
            {
                BotInput.CancelPendingInputs();
                BotInput.StopMovement();
                BotInput.ReleaseAllKeys();
                BotInput.ResetUserMouseTracking();
                if (GameController != null)
                {
                    _navigation.Stop(GameController);
                    _interaction.Cancel(GameController);
                }
                if (_lootTracker.IsActive)
                    _lootTracker.StopSession();
                LogMessage($"[AutoExile] Bot STOPPED ({source})");
            }
        }

        /// <summary>
        /// Handles automatic reconnection when disconnected to PoE's Login or Character Select screen
        /// while the bot is running. Never stores passwords — uses PoE's Saved Login Details and
        /// the pre-selected active character (LOG IN -> PLAY).
        /// </summary>
        private void TickOutOfGameRelog()
        {
            // Release any lingering movement/held keys immediately upon leaving game
            if (BotInput.IsMovementActive) BotInput.StopMovement();
            if (BotInput.HasHeldKeys) BotInput.ReleaseAllKeys();

            // Always allow emergency stop hotkey (Insert / Pause / F10) even on Login / CharSelect
            if (BotInput.ConsumeToggleRunningHotkey(Settings.ToggleRunning.Value.Key))
                ToggleBotRunning("hotkey");

            // Keep Web UI responsive when out of game
            try
            {
                _webServer?.UpdateStatus(new BotStatusSnapshot
                {
                    Running = Settings.Running.Value,
                    InGame = false,
                    Mode = _mode?.Name ?? "Idle",
                    Phase = "AutoRelog",
                    Status = string.IsNullOrEmpty(_autoRelogStatus) ? "Not in game" : _autoRelogStatus,
                    Area = _relogLastScreen,
                });
            }
            catch { }

            if (!Settings.Running.Value || !Settings.AutoRelogOnDisconnect.Value)
                return;

            var game = GameController?.Game;
            if (game == null) return;

            bool isLoading = game.IsLoadingState || GameController!.IsLoading;
            bool isLogin = game.IsLoginState;
            bool isCharSelect = game.IsSelectCharacterState;

            string screen = isLoading ? "Loading"
                : isLogin ? "Login"
                : isCharSelect ? "CharacterSelect"
                : "PreGame";

            if (screen != _relogLastScreen)
            {
                _relogLastScreen = screen;
                _relogStateEnteredAt = DateTime.Now;
                _relogAttempts = 0;
                LogMessage($"[AutoExile] AutoRelog: detected screen '{screen}'");
            }

            if (isLoading || (!isLogin && !isCharSelect))
            {
                _autoRelogStatus = $"Auto-Relog: {screen}...";
                return;
            }

            if (DateTime.Now < _relogBackoffUntil)
            {
                var rem = (_relogBackoffUntil - DateTime.Now).TotalSeconds;
                _autoRelogStatus = $"Auto-Relog ({screen}): waiting {rem:F0}s before retry";
                return;
            }

            // Ensure PoE window handle and foreground focus
            try
            {
                var hwnd = GameController?.Window?.Process?.MainWindowHandle ?? IntPtr.Zero;
                if (hwnd != IntPtr.Zero) BotInput.GameWindowHandle = hwnd;
            }
            catch { }

            bool bgMode = Settings.BackgroundMode.Value;
            BotInput.BackgroundMode = bgMode;
            if (!bgMode && !BotInput.IsRealForeground && BotInput.GameWindowHandle != IntPtr.Zero)
                BotInput.TryFocusGameWindow();
            BotInput.GameIsForeground = bgMode
                ? BotInput.GameWindowHandle != IntPtr.Zero
                : BotInput.IsRealForeground;

            if (!BotInput.GameIsForeground || !BotInput.CanAct || BotInput.IsBatchRunning)
                return;

            var now = DateTime.Now;
            double inScreenSec = (now - _relogStateEnteredAt).TotalSeconds;
            double sinceActionSec = (now - _relogLastActionAt).TotalSeconds;

            SharpDX.RectangleF winRect = default;
            try { winRect = GameController?.Window?.GetWindowRectangle() ?? default; } catch { }
            if (winRect.Width < 100f || winRect.Height < 100f)
                BotInput.TryGetClientScreenRect(out winRect);
            if (winRect.Width < 100f || winRect.Height < 100f)
                return;

            if (isLogin)
            {
                if (inScreenSec < 3.0 || sinceActionSec < 4.5)
                {
                    _autoRelogStatus = "Auto-Relog: Login screen — waiting...";
                    return;
                }

                if (_relogAttempts >= 12)
                {
                    _relogAttempts = 0;
                    _relogBackoffUntil = now.AddSeconds(45);
                    LogMessage("[AutoExile] AutoRelog: Login did not advance after 12 attempts — pausing 45s");
                    return;
                }

                // Alternate clicking LOG IN (right column of login box) and pressing Enter/Space
                // so any "An unexpected disconnection occurred [OK]" popup is dismissed first.
                int step = _relogAttempts % 4;
                if (step == 0 || step == 2)
                {
                    var loginPos = new Vector2(
                        winRect.X + winRect.Width * 0.698f,
                        winRect.Y + winRect.Height * 0.664f);
                    if (BotInput.Click(loginPos))
                    {
                        _relogLastActionAt = now;
                        _relogAttempts++;
                        _autoRelogStatus = $"Auto-Relog: Clicking LOG IN (#{_relogAttempts})";
                        LogMessage($"[AutoExile] AutoRelog: Clicking LOG IN at ({loginPos.X:F0},{loginPos.Y:F0}) (attempt #{_relogAttempts})");
                    }
                }
                else
                {
                    var key = step == 1 ? System.Windows.Forms.Keys.Enter : System.Windows.Forms.Keys.Space;
                    if (BotInput.PressKey(key))
                    {
                        _relogLastActionAt = now;
                        _relogAttempts++;
                        _autoRelogStatus = $"Auto-Relog: Pressing {key} on Login (#{_relogAttempts})";
                        LogMessage($"[AutoExile] AutoRelog: Pressing {key} on Login screen (attempt #{_relogAttempts})");
                    }
                }
                return;
            }

            if (isCharSelect)
            {
                if (inScreenSec < 2.5 || sinceActionSec < 4.0)
                {
                    _autoRelogStatus = "Auto-Relog: Character Select — waiting...";
                    return;
                }

                if (_relogAttempts >= 10)
                {
                    _relogAttempts = 0;
                    _relogBackoffUntil = now.AddSeconds(30);
                    LogMessage("[AutoExile] AutoRelog: Character Select did not advance after 10 attempts — pausing 30s");
                    return;
                }

                // Alternate clicking PLAY (bottom-right) and pressing Enter (resolution-independent)
                if (_relogAttempts % 2 == 0)
                {
                    var playPos = new Vector2(
                        winRect.X + winRect.Width * 0.920f,
                        winRect.Y + winRect.Height * 0.854f);
                    if (BotInput.Click(playPos))
                    {
                        _relogLastActionAt = now;
                        _relogAttempts++;
                        _autoRelogStatus = $"Auto-Relog: Clicking PLAY (#{_relogAttempts})";
                        LogMessage($"[AutoExile] AutoRelog: Clicking PLAY at ({playPos.X:F0},{playPos.Y:F0}) (attempt #{_relogAttempts})");
                    }
                }
                else
                {
                    if (BotInput.PressKey(System.Windows.Forms.Keys.Enter))
                    {
                        _relogLastActionAt = now;
                        _relogAttempts++;
                        _autoRelogStatus = $"Auto-Relog: Pressing Enter on Character Select (#{_relogAttempts})";
                        LogMessage($"[AutoExile] AutoRelog: Pressing Enter on Character Select (attempt #{_relogAttempts})");
                    }
                }
            }
        }

        private void RenderSafe()
        {
            // Toggle running hotkey — live Win32 rising-edge check (Insert / Pause / F10)
            // Checked here too so stopping works even if Tick() returned early
            if (BotInput.ConsumeToggleRunningHotkey(Settings.ToggleRunning.Value.Key))
            {
                ToggleBotRunning("hotkey");
            }

            // Minimal HUD: ONLY compact Divine/h & Chaos/h counter (no clutter overlays)
            var winWidth = GameController.Window.GetWindowRectangle().Width;
            _lootTracker.Render(Graphics, new Vector2(Math.Max(20f, winWidth - 190f), 80f));
        }

        private void UpdateDebugRangeCircle()
        {
            var b = Settings.Build;
            var l = Settings.Loot;

            CheckRange("Blink Range", b.BlinkRange.Value);
            CheckRange("Dash Min Distance", b.DashMinDistance.Value);
            CheckRange("Fight Range", b.FightRange.Value);
            CheckRange("Combat Range", b.CombatRange.Value);
            CheckRange("Interact Radius", Settings.InteractRadius.Value);

            // Per-skill MaxTargetRange
            int i = 1;
            foreach (var slot in b.AllSkillSlots)
            {
                CheckRange($"Skill {i} Range", slot.MaxTargetRange.Value);
                i++;
            }
        }

        private void CheckRange(string label, int currentValue)
        {
            if (_lastRangeValues.TryGetValue(label, out var prev) && prev != currentValue)
            {
                _debugCircleLabel = $"{label}: {currentValue}";
                _debugCircleRadius = currentValue;
                _debugCircleExpiry = DateTime.Now.AddSeconds(5);
            }
            _lastRangeValues[label] = currentValue;
        }

        public override void DrawSettings()
        {
            // Only show Enable toggle and web config here.
            // All other settings are managed via the web dashboard.
            var enable = Settings.Enable.Value;
            if (ImGui.Checkbox("Enable", ref enable))
                Settings.Enable.Value = enable;

            ImGui.Separator();
            ImGui.TextColored(new Vector4(0.7f, 0.7f, 0.7f, 1f), "All settings are managed via the web dashboard.");

            // Web server config (these require plugin restart to change)
            var webEnabled = Settings.WebUiEnabled.Value;
            if (ImGui.Checkbox("Web UI Enabled", ref webEnabled))
                Settings.WebUiEnabled.Value = webEnabled;
            if (Settings.WebUiEnabled.Value)
            {
                var netAccess = Settings.WebUiNetworkAccess.Value;
                if (ImGui.Checkbox("Network Access", ref netAccess))
                    Settings.WebUiNetworkAccess.Value = netAccess;
            }

            // Web UI link
            if (_webServer != null && _webServer.IsRunning)
            {
                ImGui.Separator();
                ImGui.TextColored(new Vector4(0.42f, 0.55f, 1f, 1f), $"Web Dashboard: {_webServer.Url}");
                if (ImGui.SmallButton("Copy URL"))
                    ImGui.SetClipboardText(_webServer.Url);
            }
            else if (Settings.WebUiEnabled.Value)
            {
                var errorDetail = _webServer?.LastError;
                if (!string.IsNullOrEmpty(errorDetail))
                    ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), $"Web server failed: {errorDetail}");
                else if (_webServer == null)
                    ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), "Web server not created — check WebUiEnabled setting, restart plugin");
                else
                    ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), "Web server not running — restart plugin");
            }

            ImGui.Separator();
            ImGui.Text($"Mode: {_mode.Name} | Running: {Settings.Running.Value}");
        }

        // =================================================================
        // Web Server
        // =================================================================

        private void TickWebServer()
        {
            if (_webServer == null || !_webServer.IsRunning) return;

            // Drain all queued web UI settings/profile mutations on the main thread (unbounded)
            while (_settingsWorkQueue.TryDequeue(out var settingsWork))
            {
                try { settingsWork(); } catch { }
            }

            // Drain any web UI requests that need safe main-thread access to GameController
            int workProcessed = 0;
            while (workProcessed++ < 4 && _tickWorkQueue.TryDequeue(out var work))
            {
                try { work(); } catch { }
            }

            var currentHash = GameController.IngameState?.Data?.CurrentAreaHash ?? 0;

            // Process commands from web UI
            while (_webServer.TryDequeueCommand(out var cmd))
            {
                switch (cmd.Action)
                {
                    case "start":
                        Settings.Running.Value = true;
                        Systems.BotInput.TryFocusGameWindow();
                        if (!_lootTracker.IsActive) _lootTracker.StartSession();
                        break;
                    case "stop":
                        Settings.Running.Value = false;
                        Systems.BotInput.CancelPendingInputs();
                        Systems.BotInput.StopMovement();
                        Systems.BotInput.ReleaseAllKeys();
                        if (_lootTracker.IsActive) _lootTracker.StopSession();
                        break;
                    case "setMode":
                        if (!string.IsNullOrEmpty(cmd.Value) && _modes.ContainsKey(cmd.Value))
                            SetMode(cmd.Value);
                        break;
                }
            }

            // Throttle heavy status snapshot rebuilds to 250ms so web polling never spikes frame time
            // while queued settings mutations and commands above still run every tick.
            var snapNow = DateTime.Now;
            if ((snapNow - _lastWebSnapshotAt).TotalMilliseconds < 250)
                return;
            _lastWebSnapshotAt = snapNow;

            // Build status snapshot for web UI — wrapped in try/catch so a single
            // bad entity or stale pointer doesn't kill all dashboard updates.
            try
            {
                var phase = "";
                var decision = "";
                var status = "";

                if (_mode is Modes.WaveFarm.WaveFarmMode waveFarm)
                { status = waveFarm.Status; decision = waveFarm.Decision; }
                else if (_mode is BossMode boss)
                { phase = boss.Phase.ToString(); decision = boss.Decision; status = boss.Status; }

                // Player position
                var playerGridPos = GameController.Player?.GridPosNum ?? Vector2.Zero;
                var playerGrid = new Vector2(playerGridPos.X, playerGridPos.Y);

                // Detect skill bar from game
                List<DetectedSkillSlot>? detectedSkills = null;
                try
                {
                    var barIds = GameController.IngameState?.ServerData?.SkillBarIds;
                    var actor = GameController.Player?.GetComponent<ExileCore.PoEMemory.Components.Actor>();
                    if (barIds != null && actor?.ActorSkills != null)
                    {
                        var idToSkill = new Dictionary<int, ExileCore.PoEMemory.MemoryObjects.ActorSkill>();
                        foreach (var skill in actor.ActorSkills)
                        {
                            var id = (int)skill.Id;
                            if (!idToSkill.ContainsKey(id))
                                idToSkill[id] = skill;
                        }

                        detectedSkills = new();

                        var limit = Math.Min(barIds.Count, 8);
                        for (int i = 0; i < limit; i++)
                        {
                            var key = _combat.KeyForSlot(i);
                            // Skip mouse-only slots — we don't support click-based skill usage
                            if (key == Keys.None || key == Keys.RButton || key == Keys.MButton)
                                continue;

                            var skillId = barIds[i];
                            if (skillId == 0) continue;
                            if (!idToSkill.TryGetValue(skillId, out var actorSkill)) continue;
                            var skillName = actorSkill.Name ?? "";
                            if (string.IsNullOrEmpty(skillName)) continue;

                            detectedSkills.Add(new DetectedSkillSlot
                            {
                                SlotIndex = i,
                                Key = key.ToString(),
                                SkillName = skillName,
                                InternalName = actorSkill.InternalName ?? "",
                                IsSpell = actorSkill?.IsSpell ?? false,
                                IsAttack = actorSkill?.IsAttack ?? false,
                                IsVaalSkill = actorSkill?.IsVaalSkill ?? false,
                                IsInstant = actorSkill?.IsInstant ?? false,
                                IsCry = actorSkill?.IsCry ?? false,
                                IsChanneling = actorSkill?.IsChanneling ?? false,
                                IsTotem = actorSkill?.IsTotem ?? false,
                                IsTrap = actorSkill?.IsTrap ?? false,
                                IsMine = actorSkill?.IsMine ?? false,
                                SoulsPerUse = actorSkill?.SoulsPerUse ?? 0,
                                DeployedCount = actorSkill?.DeployedObjects?.Count ?? 0,
                            });
                        }
                    }
                }
                catch { }

                // Read vitals directly from player — CombatSystem only updates when combat is ticking
                var life = GameController.Player?.GetComponent<ExileCore.PoEMemory.Components.Life>();
                var hpPct = Sanitize(life?.HPPercentage ?? 0f);
                var esPct = Sanitize(life?.ESPercentage ?? 0f);
                var manaPct = Sanitize(life?.MPPercentage ?? 0f);

                _webServer.UpdateStatus(new BotStatusSnapshot
                {
                    Running = Settings.Running.Value,
                    InGame = GameController.InGame,
                    Mode = _mode?.Name ?? "Unknown",
                    Phase = phase,
                    Decision = decision,
                    Status = status,
                    Area = GameController.Area?.CurrentArea?.Name ?? "",
                    HpPercent = hpPct,
                    EsPercent = esPct,
                    ManaPercent = manaPct,
                    InCombat = _combat.InCombat,
                    NearbyMonsters = _combat.NearbyMonsterCount,
                    CombatTarget = _combat.BestTarget?.RenderName,
                    IsChanneling = _combat.IsChanneling,
                    LastCombatAction = _combat.LastAction,
                    LastSkillAction = _combat.LastSkillAction,
                    IsNavigating = _navigation.IsNavigating,
                    WaypointIndex = _navigation.CurrentWaypointIndex,
                    WaypointTotal = _navigation.CurrentNavPath?.Count ?? 0,
                    ExplorationCoverage = Sanitize(_exploration.IsInitialized && _exploration.ActiveBlob != null
                        ? _exploration.ActiveBlob.Coverage : 0f),
                    ExplorationRegions = _exploration.IsInitialized && _exploration.ActiveBlob != null
                        ? _exploration.ActiveBlob.Regions.Count : 0,
                    LootCandidates = _loot.Candidates.Count,
                    SessionChaos = Sanitize((float)_lootTracker.TotalChaosValue),
                    ChaosPerHour = Sanitize((float)_lootTracker.ChaosPerHour),
                    ChaosPerDivine = Sanitize((float)(_ninjaPrice.ChaosPerDivine)),
                    ItemsLooted = _lootTracker.TotalItemsLooted,
                    MapsCompleted = _lootTracker.MapsCompleted,
                    SessionDuration = _lootTracker.SessionDuration.TotalSeconds > 0
                        ? _lootTracker.SessionDuration.ToString(@"hh\:mm\:ss") : "",
                    RuntimeActiveSeconds    = (int)_runtime.ActiveDuration.TotalSeconds,
                    RuntimeRemainingSeconds = Settings.Run.MaxRuntimeMinutes.Value > 0
                        ? (int)_runtime.Remaining(Settings.Run.MaxRuntimeMinutes.Value).TotalSeconds
                        : 0,
                    RuntimeMaxMinutes       = Settings.Run.MaxRuntimeMinutes.Value,

                    // Boss stats
                    BossRuns = _bossMode?.RunsCompleted ?? 0,
                    BossDeaths = _bossMode?.Deaths ?? 0,
                    BossDrops = _bossMode?.TargetItemsLooted ?? 0,
                    BossAvgRunTime = Sanitize((float)(_bossMode?.AvgRunTimeSeconds ?? 0)),
                    BossRunsPerDrop = Sanitize((float)(_bossMode?.RunsPerDrop ?? 0)),
                    BossChaosPerHour = Sanitize((float)(_bossMode?.ChaosPerHour(Settings.Boss.KeyDropChaosValue.Value) ?? 0)),
                    BossRunTime = _bossMode != null && _mode == _bossMode
                        && _bossMode.Phase >= BossMode.BossPhase.InBossZone && _bossMode.Phase <= BossMode.BossPhase.ExitMap
                        ? (DateTime.Now - _bossMode.RunStartTime).ToString(@"m\:ss") : "",

                    // Farming stats
                    FarmStrategy = _mode is Modes.WaveFarm.WaveFarmMode ? "Wave Farm" : "",
                    FarmRuns = (_mode as Modes.WaveFarm.WaveFarmMode)?.RunsCompleted ?? 0,
                    FarmPhase = (_mode as Modes.WaveFarm.WaveFarmMode)?.Status ?? "",

                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    PlayerGridX = Sanitize(playerGrid.X),
                    PlayerGridY = Sanitize(playerGrid.Y),
                    AreaHash = currentHash,
                    SkillBar = detectedSkills,
                });
            }
            catch (Exception ex)
            {
                // Log the crash so we can diagnose — don't let it kill future updates
                LogMessage($"[AutoExile] Web snapshot error: {ex.Message}");
            }
        }

        /// <summary>Clamp NaN/Infinity to 0 — System.Text.Json can't serialize them.</summary>
        private static float Sanitize(float v) => float.IsFinite(v) ? v : 0f;

        private void ShutdownPluginState(string reason)
        {
            BotInput.CancelPendingInputs();

            try
            {
                if (_dataStore != null && _activeRunId > 0)
                {
                    double runChaos = Math.Max(0, _lootTracker.TotalChaosValue - _activeRunStartChaos);
                    int runItems = Math.Max(0, _lootTracker.TotalItemsLooted - _activeRunStartItems);
                    int shutdownDeaths = (_mode as Modes.WaveFarm.WaveFarmMode)?.DeathsThisMap ?? 0;
                    _dataStore.EndRun(_activeRunId, highestWave: 0, deaths: shutdownDeaths,
                        totalChaos: runChaos, itemsLooted: runItems, completed: false);
                    _dataStore.RecordEvent("shutdown", $"Closed active run {_activeRunId} on {reason}", _activeRunArea);
                    _activeRunId = 0;
                    _activeRunArea = "";
                }
            }
            catch { }

            try
            {
                if (GameController != null)
                {
                    _stash.Cancel(GameController, _navigation);
                    _mapDevice.Cancel(GameController, _navigation);
                    _faustus.Cancel(GameController, _navigation);
                    _interaction.Cancel(GameController);
                    _navigation.Stop(GameController);
                }
                else
                {
                    _interaction.Cancel();
                    _faustus.Cancel();
                }
                BotInput.StopMovement();
                BotInput.ReleaseAllKeys();
                _mode?.OnExit();
            }
            catch { }

            _webServer?.Stop();
            _webServer = null;
            BotInput.SafetyLog = null;
            Instance = null;
        }

        /// <summary>Called by ExileCore when plugin is being unloaded.</summary>
        public override void OnClose()
        {
            ShutdownPluginState("OnClose");
            base.OnClose();
        }

        public override void OnPluginDestroyForHotReload()
        {
            ShutdownPluginState("HotReload");
            base.OnPluginDestroyForHotReload();
        }

        public override void OnUnload()
        {
            ShutdownPluginState("OnUnload");
            base.OnUnload();
        }

        // =================================================================
        // Exploration — area transition scanning
        // =================================================================

        private void ScanAreaTransitions()
        {
            if (!_exploration.IsInitialized) return;

            int beforeCount = _exploration.KnownTransitions.Count;
            foreach (var entity in GameController.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Type != ExileCore.Shared.Enums.EntityType.AreaTransition) continue;
                if (InteractionSystem.IsBlacklistedTrialEntity(entity)) continue;
                var gridPos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                var label = string.IsNullOrEmpty(entity.RenderName)
                    ? (entity.Path ?? "")
                    : $"{entity.RenderName} | {entity.Path}";
                _exploration.RecordTransition(gridPos, label);
            }

            // Also scan cached TileEntities (~360-400g range, 2x network bubble!) so Boss Arena doors
            // tucked in outer corners are discovered early — gated by SnapToActiveBlob(25g) so
            // transitions inside disconnected Boss Arena blobs are never misattributed to blob #0.
            var tileEntities = Modes.WaveFarm.Tasks.PassiveRadarService.GetCachedTileEntities(GameController);
            foreach (var te in tileEntities)
            {
                var entity = te.Entity;
                if (entity == null || string.IsNullOrEmpty(te.Path)) continue;
                if (te.Type != ExileCore.Shared.Enums.EntityType.AreaTransition &&
                    !te.Path.Contains("AreaTransition", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (InteractionSystem.IsBlacklistedTrialEntity(entity)) continue;
                var gridPos = te.GridPosNum;
                if (gridPos.X <= 0 && gridPos.Y <= 0) continue;
                if (_exploration.SnapToActiveBlob(gridPos, 45f) == null) continue;
                var label = string.IsNullOrEmpty(te.RenderName)
                    ? te.Path
                    : $"{te.RenderName} | {te.Path}";
                _exploration.RecordTransition(gridPos, label);
            }

            if (_exploration.KnownTransitions.Count > beforeCount)
            {
                for (int i = beforeCount; i < _exploration.KnownTransitions.Count; i++)
                {
                    var t = _exploration.KnownTransitions[i];
                    LogMessage($"[AutoExile] [Explore] Discovered transition '{t.Name}' at ({t.GridPos.X:F0},{t.GridPos.Y:F0}) in blob #{t.SourceBlobIndex}");
                }
            }
        }

        // =================================================================
        // Minimap Icon Scanner
        // =================================================================

        // Known minimap icon entities — keyed by entity ID to avoid re-logging
        private readonly Dictionary<long, MinimapIconEntry> _knownMinimapIcons = new();
        private DateTime _lastMinimapIconScan = DateTime.MinValue;
        private const int MinimapIconScanIntervalMs = 2000;

        /// <summary>
        /// Periodic scan of TileEntities for minimap icons. Runs every 2s during mapping.
        /// Tiles load at ~2x network bubble range (~360-400 grid units) as the player moves,
        /// so periodic scanning discovers mechanics well before the entity list does.
        /// </summary>
        private void ScanMinimapIcons()
        {
            var gc = GameController;
            if (gc?.Player == null) return;

            if ((DateTime.Now - _lastMinimapIconScan).TotalMilliseconds < MinimapIconScanIntervalMs)
                return;
            _lastMinimapIconScan = DateTime.Now;

            var tileEntities = Modes.WaveFarm.Tasks.PassiveRadarService.GetCachedTileEntities(gc);
            foreach (var te in tileEntities)
            {
                var entity = te.Entity;
                if (entity == null || string.IsNullOrEmpty(te.Path)) continue;
                if (_knownMinimapIcons.ContainsKey(te.Id)) continue;
                try
                {
                    var mic = entity.GetComponent<ExileCore.PoEMemory.Components.MinimapIcon>();
                    if (mic?.Name == null) continue;

                    _knownMinimapIcons[te.Id] = new MinimapIconEntry
                    {
                        EntityId = te.Id,
                        IconName = mic.Name,
                        Path = te.Path,
                        GridPos = te.GridPosNum,
                        EntityType = te.Type.ToString(),
                    };
                }
                catch { }
            }
        }

        private void ClearMinimapIcons()
        {
            _knownMinimapIcons.Clear();
            _lastMinimapIconScan = DateTime.MinValue;
        }

        public class MinimapIconEntry
        {
            public long EntityId;
            public string IconName = "";
            public string Path = "";
            public Vector2 GridPos;
            public string EntityType = "";
        }

        // =================================================================
        // Game State Dump
        // =================================================================

        private string _dumpStatus = "";

        private void TriggerGameStateDump()
        {
            var gc = GameController;
            var pfGrid = gc.IngameState?.Data?.RawPathfindingData;
            var tgtGrid = gc.IngameState?.Data?.RawTerrainTargetingData;
            var heightGrid = gc.IngameState?.Data?.RawTerrainHeightData;

            if (pfGrid == null || gc.Player == null)
            {
                _dumpStatus = "Dump failed: no terrain data or player";
                LogMessage($"[AutoExile] {_dumpStatus}");
                return;
            }

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var areaName = gc.Area?.CurrentArea?.Name ?? "Unknown";
            var outputDir = Path.Combine(DirectoryFullName, "Dumps");

            // Capture live game state on the main thread (entity refs aren't safe on thread pool)
            var snapshot = BuildGameStateSnapshot(gc, playerGrid);

            _dumpStatus = "Dumping...";
            LogMessage("[AutoExile] Starting game state dump...");

            // Run on thread pool to avoid blocking the tick loop (pathfinding can be slow)
            Task.Run(() =>
            {
                var result = GameStateDump.Dump(
                    pfGrid, tgtGrid, heightGrid,
                    playerGrid, Settings.Build.BlinkRange.Value,
                    _exploration, _navigation, snapshot,
                    areaName, outputDir);

                _dumpStatus = result;
                LogMessage($"[AutoExile] {result}");
            });
        }

        private GameStateSnapshot BuildGameStateSnapshot(GameController gc, Vector2 playerGrid)
        {
            var snapshot = new GameStateSnapshot();

            // Capture entities — only those within 2x network bubble (includes stale cached ones)
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                var gridPos = entity.GridPosNum;
                var dist = Vector2.Distance(gridPos, playerGrid);
                if (dist > Pathfinding.NetworkBubbleRadius * 2) continue;

                var category = CategorizeEntity(entity);

                var ent = new EntitySnapshot
                {
                    Id = entity.Id,
                    Metadata = entity.Metadata ?? "",
                    Path = entity.Path ?? "",
                    EntityType = entity.Type.ToString(),
                    GridPos = gridPos,
                    DistanceToPlayer = dist,
                    Category = category,
                    IsAlive = entity.IsAlive,
                    IsTargetable = entity.IsTargetable,
                    IsHostile = entity.IsHostile,
                    Rarity = entity.Type == ExileCore.Shared.Enums.EntityType.Monster
                        ? entity.Rarity.ToString() : null,
                    ShortName = ExtractShortName(entity.Metadata ?? entity.Path ?? ""),
                    RenderName = entity.Type == ExileCore.Shared.Enums.EntityType.Player
                        ? (entity.GetComponent<ExileCore.PoEMemory.Components.Player>()?.PlayerName ?? entity.RenderName ?? "")
                        : (entity.RenderName ?? ""),
                };

                // Capture MinimapIcon name
                try
                {
                    var mic = entity.GetComponent<ExileCore.PoEMemory.Components.MinimapIcon>();
                    if (mic?.Name != null)
                        ent.MinimapIconName = mic.Name;
                }
                catch { }

                // Capture StateMachine states for entities that have them (pump, monolith, etc.)
                if (entity.TryGetComponent<ExileCore.PoEMemory.Components.StateMachine>(out var sm) && sm.States != null)
                {
                    var states = new Dictionary<string, long>();
                    try
                    {
                        foreach (var s in sm.States)
                        {
                            if (!string.IsNullOrEmpty(s.Name))
                                states[s.Name] = s.Value;
                        }
                    }
                    catch { }
                    if (states.Count > 0)
                        ent.States = states;
                }

                snapshot.Entities.Add(ent);
            }

            // Scan TileEntities for map-wide minimap icons (beyond network bubble)
            var existingIds = new HashSet<long>(snapshot.Entities.Select(e => e.Id));
            var tileEntities = gc.IngameState?.Data?.TileEntities;
            if (tileEntities != null)
            {
                foreach (var entity in tileEntities)
                {
                    if (entity?.Path == null) continue;
                    if (existingIds.Contains(entity.Id)) continue; // already captured above
                    try
                    {
                        var mic = entity.GetComponent<ExileCore.PoEMemory.Components.MinimapIcon>();
                        if (mic?.Name == null) continue;

                        snapshot.Entities.Add(new EntitySnapshot
                        {
                            Id = entity.Id,
                            Path = entity.Path,
                            EntityType = entity.Type.ToString(),
                            GridPos = entity.GridPosNum,
                            DistanceToPlayer = Vector2.Distance(entity.GridPosNum, playerGrid),
                            Category = CategorizeEntity(entity),
                            ShortName = ExtractShortName(entity.Path),
                            MinimapIconName = mic.Name,
                        });
                    }
                    catch { }
                }
            }

            // Combat state
            snapshot.Combat = new CombatSnapshot
            {
                InCombat = _combat.InCombat,
                NearbyMonsterCount = _combat.NearbyMonsterCount,
                CachedMonsterCount = _combat.CachedMonsterCount,
                PackCenter = _combat.PackCenter,
                DenseClusterCenter = _combat.DenseClusterCenter,
                NearestMonsterPos = _combat.NearestMonsterPos,
                LastAction = _combat.LastAction,
                LastSkillAction = _combat.LastSkillAction,
                BestTargetId = _combat.BestTarget?.Id,
                WantsToMove = _combat.WantsToMove,
                NearestDormantPos = _combat.NearestDormantPos,
                NearestDormantDistance = _combat.NearestDormantDistance,
                NearestDormantPath = _combat.NearestDormantPath,
            };

            // Active mode state
            snapshot.Mode = new ModeSnapshot
            {
                Name = _mode.Name,
            };
            if (_mode is Modes.WaveFarm.WaveFarmMode wf)
            {
                snapshot.Mode.Status = wf.Status;
                snapshot.Mode.Decision = wf.Decision;
                snapshot.Mode.Extra["runsCompleted"] = wf.RunsCompleted;
            }
            else if (_mode is BossMode boss)
            {
                snapshot.Mode.Phase = boss.Phase.ToString();
                snapshot.Mode.Status = boss.Status;
                snapshot.Mode.Decision = boss.Decision;
            }

            // Interaction state
            snapshot.Interaction = new InteractionSnapshot
            {
                IsBusy = _interaction.IsBusy,
                Status = _interaction.Status,
            };

            // Loot state — force a fresh scan so dump always has current data
            _loot.Scan(gc);
            var visibleLabels = 0;
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelElement?.VisibleGroundItemLabels;
                if (labels != null)
                    visibleLabels = labels.Count();
            }
            catch { }

            snapshot.Loot = new LootSnapshot
            {
                HasLootNearby = _loot.HasLootNearby,
                CandidateCount = _loot.Candidates.Count,
                FailedCount = _loot.FailedCount,
                LastSkipReason = _loot.LastSkipReason,
                NinjaBridgeStatus = _loot.NinjaBridgeStatus,
                LootRadius = _interaction.InteractRadius,
                VisibleGroundLabelCount = visibleLabels,
                Candidates = _loot.Candidates.Select(c => new LootCandidateSnapshot
                {
                    EntityId = c.Entity.Id,
                    ItemName = c.ItemName,
                    Distance = c.Distance,
                    ChaosValue = c.ChaosValue,
                    InventorySlots = c.InventorySlots,
                    ChaosPerSlot = c.ChaosPerSlot,
                    GridPos = c.Entity.GridPosNum,
                }).ToList(),
            };

            return snapshot;
        }

        private static EntityCategory CategorizeEntity(Entity entity)
        {
            var type = entity.Type;
            var path = entity.Path ?? "";

            if (type == ExileCore.Shared.Enums.EntityType.Player)
                return EntityCategory.Player;
            if (type == ExileCore.Shared.Enums.EntityType.Monster)
                return EntityCategory.Monster;
            if (type == ExileCore.Shared.Enums.EntityType.Chest)
                return EntityCategory.Chest;
            if (type == ExileCore.Shared.Enums.EntityType.AreaTransition)
                return EntityCategory.AreaTransition;
            if (type == ExileCore.Shared.Enums.EntityType.TownPortal || type == ExileCore.Shared.Enums.EntityType.Portal)
                return EntityCategory.Portal;
            if (type == ExileCore.Shared.Enums.EntityType.Stash)
                return EntityCategory.Stash;
            if (path.Contains("Afflictionator"))
                return EntityCategory.Monolith;
            if (path.Contains("MiscellaneousObjects/Stash"))
                return EntityCategory.Stash;
            return EntityCategory.Other;
        }

        private static string ExtractShortName(string metadata)
        {
            if (string.IsNullOrEmpty(metadata)) return "";
            var lastSlash = metadata.LastIndexOf('/');
            return lastSlash >= 0 && lastSlash < metadata.Length - 1
                ? metadata[(lastSlash + 1)..]
                : metadata;
        }

        private DateTime _lastPinnedPopupDismissAt = DateTime.MinValue;
        private DateTime _lastPinnedPopupScanAt = DateTime.MinValue;
        private DateTime _lastWebSnapshotAt = DateTime.MinValue;
        private readonly record struct PinnedPopupInfo(string Title, SharpDX.RectangleF PanelRect, SharpDX.RectangleF CloseBtnRect);

        private bool TryDismissPinnedKeywordPopups(GameController gc)
        {
            var now = DateTime.Now;
            if ((now - _lastPinnedPopupDismissAt).TotalMilliseconds < 320)
                return false;
            if ((now - _lastPinnedPopupScanAt).TotalMilliseconds < 2500)
                return false;
            _lastPinnedPopupScanAt = now;

            var popups = FindVisiblePinnedKeywordPopups(gc);
            if (popups.Count == 0) return false;

            // Dismiss top-most popup first (last in z-order)
            var top = popups[0];
            var wr = gc.Window.GetWindowRectangle();
            var clickAbs = new System.Numerics.Vector2(
                wr.X + top.CloseBtnRect.Center.X,
                wr.Y + top.CloseBtnRect.Center.Y);
            if (BotInput.ClickUiFast(clickAbs, instantRestoreCursor: true))
            {
                _lastPinnedPopupDismissAt = DateTime.Now;
                LogMessage($"[AutoExile] [UI] Closing pinned keyword popup '{top.Title}' via X at ({top.CloseBtnRect.Center.X:F0},{top.CloseBtnRect.Center.Y:F0}) (remaining={popups.Count})");
                return true;
            }
            return false;
        }

        private static List<PinnedPopupInfo> FindVisiblePinnedKeywordPopups(GameController gc)
        {
            var results = new List<PinnedPopupInfo>();
            try
            {
                var ui = gc.IngameState?.IngameUi;
                var uiRoot = gc.IngameState?.UIRoot;
                var skipAddrs = new HashSet<long>();
                void AddSkip(ExileCore.PoEMemory.Element? e) { if (e != null && e.Address != 0) skipAddrs.Add(e.Address); }
                if (ui != null)
                {
                    AddSkip(ui.Atlas);
                    AddSkip(ui.StashElement);
                    AddSkip(ui.InventoryPanel);
                    AddSkip(ui.Map);
                    AddSkip(ui.ItemsOnGroundLabelElement);
                    AddSkip(ui.ChatTitlePanel);
                    AddSkip(ui.CurrencyExchangePanel);
                    AddSkip(ui.TradeWindow);
                    AddSkip(ui.OfflineMerchantPanel);
                    AddSkip(ui.NpcDialog);
                    AddSkip(ui.PurchaseWindow);
                    AddSkip(ui.SellWindow);
                    AddSkip(ui.TreePanel);
                    AddSkip(ui.OpenLeftPanel);
                    AddSkip(ui.OpenRightPanel);
                    AddSkip(ui.GemLvlUpPanel);
                }

                var seenAddrs = new HashSet<long>();
                var wr = gc.Window.GetWindowRectangle();

                static bool LooksLikePinnedPopupText(string t)
                {
                    if (string.IsNullOrWhiteSpace(t)) return false;
                    return (t.Contains("THREAD MODIFIERS", StringComparison.OrdinalIgnoreCase)) ||
                           (t.Contains("At least one Modifier will always apply", StringComparison.OrdinalIgnoreCase)) ||
                           (t.Contains("Modifiers which can be applied by Threads", StringComparison.OrdinalIgnoreCase)) ||
                           (t.Contains("RANDOM ", StringComparison.OrdinalIgnoreCase) && t.Contains("MODIFIERS", StringComparison.OrdinalIgnoreCase)) ||
                           (t.Equals("THREADS", StringComparison.OrdinalIgnoreCase));
                }

                static string? FindMatchingPopupTitle(ExileCore.PoEMemory.Element el, int depth)
                {
                    if (el == null || !el.IsVisible || depth > 3) return null;
                    var txt = el.TextNoTags?.Trim();
                    if (!string.IsNullOrEmpty(txt) && LooksLikePinnedPopupText(txt))
                        return txt.Length > 48 ? txt[..48] : txt;
                    var kids = el.Children;
                    if (kids == null) return null;
                    int lim = Math.Min(kids.Count, 24);
                    for (int i = 0; i < lim; i++)
                    {
                        var found = FindMatchingPopupTitle(kids[i], depth + 1);
                        if (found != null) return found;
                    }
                    return null;
                }

                static SharpDX.RectangleF? FindTopRightCloseButton(ExileCore.PoEMemory.Element panel, SharpDX.RectangleF panelRect, int depth)
                {
                    if (panel == null || !panel.IsVisible || depth > 3) return null;
                    var kids = panel.Children;
                    if (kids == null) return null;
                    int lim = Math.Min(kids.Count, 30);
                    for (int i = lim - 1; i >= 0; i--)
                    {
                        var c = kids[i];
                        if (c == null || !c.IsVisible) continue;
                        var cr = c.GetClientRect();
                        if (cr.Width >= 8f && cr.Width <= 36f && cr.Height >= 8f && cr.Height <= 36f &&
                            cr.Right >= panelRect.Right - 38f && cr.Right <= panelRect.Right + 10f &&
                            cr.Top >= panelRect.Top - 10f && cr.Top <= panelRect.Top + 36f)
                        {
                            return cr;
                        }
                        var nested = FindTopRightCloseButton(c, panelRect, depth + 1);
                        if (nested.HasValue) return nested;
                    }
                    return null;
                }

                void Scan(ExileCore.PoEMemory.Element? node, int depth)
                {
                    if (node == null || !node.IsVisible || depth > 4 || results.Count >= 8) return;
                    if (node.Address != 0 && skipAddrs.Contains(node.Address)) return;

                    var r = node.GetClientRect();
                    bool sizeMatch = r.Width >= 110f && r.Width <= MathF.Max(520f, wr.Width * 0.65f) &&
                                     r.Height >= 55f && r.Height <= MathF.Max(600f, wr.Height * 0.92f) &&
                                     r.X >= -20f && r.Y >= -20f && r.X < wr.Width && r.Y < wr.Height;
                    if (depth >= 1 && sizeMatch && !seenAddrs.Contains(node.Address))
                    {
                        var closeBtn = FindTopRightCloseButton(node, r, 0);
                        if (closeBtn.HasValue)
                        {
                            var title = FindMatchingPopupTitle(node, 0);
                            if (title != null)
                            {
                                seenAddrs.Add(node.Address);
                                results.Add(new PinnedPopupInfo(title, r, closeBtn.Value));
                                return; // don't descend into the same popup
                            }
                        }
                    }

                    var kids = node.Children;
                    if (kids == null) return;
                    int lim = Math.Min(kids.Count, 80);
                    for (int i = lim - 1; i >= 0; i--)
                        Scan(kids[i], depth + 1);
                }

                // Scan UIRoot first (pinned keyword tooltips sit at top z-order), then IngameUi
                if (uiRoot != null) Scan(uiRoot, 0);
                if (ui != null && results.Count == 0) Scan(ui, 0);
            }
            catch { }
            return results;
        }

        private void TickGemLevelUp()
        {
            if (!Settings.AutoLevelGems.Value) return;
            if (!BotInput.CanAct) return;
            if ((DateTime.Now - _lastGemLevelAt).TotalMilliseconds < GemLevelCooldownMs) return;

            try
            {
                var panel = GameController.IngameState.IngameUi.GemLvlUpPanel;
                if (panel == null || !panel.IsVisible) return;

                // GemsToLvlUp returns the list of gems ready to level.
                // Each GemLevelUpElement is a UI row — click it to level that gem.
                // The panel may also have a "Level All" child — try clicking it first.
                var gems = panel.GemsToLvlUp;
                if (gems == null || gems.Count == 0) return;

                var windowRect = GameController.Window.GetWindowRectangle();

                // Use the dedicated "Level Up All Gems" button if visible.
                // Property exists at runtime but not in bundled ExileCore DLL — use dynamic.
                try
                {
                    dynamic dynPanel = panel;
                    var levelAllBtn = (ExileCore.PoEMemory.Element)dynPanel.LevelUpAllGemsButton;
                    if (levelAllBtn?.IsVisible == true)
                    {
                        var rect = levelAllBtn.GetClientRect();
                        var absPos = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                        BotInput.Click(absPos);
                        _lastGemLevelAt = DateTime.Now;
                        return;
                    }
                }
                catch { /* Property not available in this ExileCore version — fall through to per-gem */ }

                // Click the level-up "+" button for the first levelable gem.
                // Layout: [0]=dismiss(X) [1]=level(+) [2]=bar(hidden) [3]=text
                // The "+" button is the second visible small square child.
                // Skip gems where the button is greyed out (insufficient stats) —
                // detected via the button's highlight state (IsHighlighted).
                foreach (var gemEl in gems)
                {
                    if (gemEl?.IsVisible != true) continue;

                    // Check if this gem can actually be leveled by examining child button state.
                    // When stats are insufficient, the level-up row still appears but the
                    // "+" button's highlight is disabled — use this as a proxy for "enabled".
                    dynamic? levelButton = null;
                    int smallSquareCount = 0;
                    for (int i = 0; i < gemEl.ChildCount; i++)
                    {
                        var child = gemEl.GetChildAtIndex(i);
                        if (child?.IsVisible != true) continue;
                        var cr = child.GetClientRect();
                        if (cr.Width > 5 && cr.Width < 60 && cr.Height > 5 && cr.Height < 60)
                        {
                            smallSquareCount++;
                            if (smallSquareCount == 2) // Second square = "+" button
                            {
                                levelButton = child;
                                break;
                            }
                        }
                    }

                    if (levelButton == null) continue;

                    // Try to check IsEnabled if the property exists on this Element type.
                    // ExileCore Element may expose it — if not, fall through and click anyway.
                    try
                    {
                        bool enabled = levelButton.IsEnabled;
                        if (!enabled) continue;
                    }
                    catch { /* Property doesn't exist on this type — skip check */ }

                    SharpDX.RectangleF rect = levelButton.GetClientRect();
                    var absPos = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                    BotInput.Click(absPos);
                    _lastGemLevelAt = DateTime.Now;
                    return;
                }
            }
            catch { }
        }

        // Death tracking for revive
        private bool _wasDead;
        private DateTime _deathTime;
        private string _lastAliveVitalsInfo = "?";
        private DateTime _lastAliveVitalsAt;
        private int _reviveDelayMs;
        private DateTime _lastReviveClickAt = DateTime.MinValue;
        private DateTime _lastDismissAt = DateTime.MinValue;
        private DateTime _orphanedAugurySeenAt = DateTime.MinValue;
        private int _orphanedAuguryDismissTries = 0;
        private readonly Random _rng = new();

        private string ReadVitalsDiagString(GameController gc)
        {
            try
            {
                bool lfOn = false;
                float lfTimer = -1f;
                bool graceOn = false;
                bool pbOn = false;
                bool msOn = false;
                string stance = "OFF";
                if (gc.Player?.Buffs != null)
                {
                    foreach (var b in gc.Player.Buffs)
                    {
                        var bn = b?.Name;
                        if (string.IsNullOrEmpty(bn)) continue;
                        if (bn.Contains("flask_effect_life", StringComparison.OrdinalIgnoreCase))
                        {
                            lfOn = true;
                            if (bn.Contains("not_removed_when_full", StringComparison.OrdinalIgnoreCase))
                                msOn = true;
                            if (b!.Timer > lfTimer) lfTimer = b.Timer;
                        }
                        else if (bn.Equals("player_aura_evasion", StringComparison.OrdinalIgnoreCase))
                            graceOn = true;
                        else if (bn.Equals("petrified_blood", StringComparison.OrdinalIgnoreCase))
                            pbOn = true;
                        else if (bn.Contains("stance", StringComparison.OrdinalIgnoreCase) ||
                                 bn.Contains("blood_and_sand", StringComparison.OrdinalIgnoreCase))
                            stance = bn;
                    }
                }
                string chgInfo = "?";
                int lfIdx = Math.Clamp(Settings.Build.LifeFlaskSlot.Value - 1, 0, 4);
                var invs = gc.IngameState?.ServerData?.PlayerInventories;
                if (invs != null)
                {
                    foreach (var h in invs)
                    {
                        var inv = h?.Inventory;
                        if (inv == null || inv.InventSlot != ExileCore.Shared.Enums.InventorySlotE.Flask1) continue;
                        foreach (var slot in inv.InventorySlotItems)
                        {
                            if (slot.PosX != lfIdx) continue;
                            var c = slot.Item?.GetComponent<ExileCore.PoEMemory.Components.Charges>();
                            if (c != null) chgInfo = $"{c.NumCharges}/{c.ChargesMax}(u{c.ChargesPerUse})";
                            break;
                        }
                        break;
                    }
                }
                return $"lf={(lfOn ? $"ON({lfTimer:F1}s)" : "OFF")} ms={(msOn ? "ON" : "OFF")} chg={chgInfo} grace={(graceOn ? "ON" : "OFF")} pb={(pbOn ? "ON" : "OFF")} bs={stance}";
            }
            catch { return "lf=?"; }
        }

        private bool HandleInterrupts()
        {
            var gc = GameController;

            if (gc.IsLoading)
                return false;

            // PoE 3.30 ESC Pause Menu (EscapeState) pauses the entire instance and blocks all inputs.
            // If anything accidentally opened it while the bot is active, immediately unpause it.
            if (gc.Game?.IsEscapeState == true)
            {
                if (BotInput.CanAct && (DateTime.Now - _lastDismissAt).TotalMilliseconds > 1200)
                {
                    BotInput.PressKey(System.Windows.Forms.Keys.Escape);
                    _lastDismissAt = DateTime.Now;
                    LogMessage("[AutoExile] Dismissing PoE ESC Pause Menu (IsEscapeState)");
                }
                return false;
            }

            if (!gc.Player.IsAlive)
            {
                // Track death for mode re-entry logic and live session stats
                if (!_wasDead) _lootTracker.RecordDeath();
                if (!_wasDead && _bossMode != null)
                    _bossMode.IncrementDeathCount();
                if (!_wasDead)
                {
                    _deathTime = DateTime.Now;
                    try
                    {
                        var pPos = gc.Player.GridPosNum;
                        var nearbyMobs = new System.Collections.Generic.List<(float Dist, string Info)>();
                        var nearbyFx = new System.Collections.Generic.List<(float Dist, string Info)>();
                        var nearbyProj = new System.Collections.Generic.List<(float Dist, string Info)>();
                        foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                        {
                            if (e == null || !e.IsValid) continue;
                            float d = Vector2.Distance(pPos, e.GridPosNum);
                            if (d > 55f) continue;
                            if (e.Type == ExileCore.Shared.Enums.EntityType.Monster && e.IsAlive && e.IsHostile)
                            {
                                var anim = "";
                                try
                                {
                                    var act = e.GetComponent<ExileCore.PoEMemory.Components.Actor>();
                                    anim = act?.CurrentAction?.Skill?.Name ?? act?.Animation.ToString() ?? "";
                                }
                                catch { }
                                var tgtTag = e.IsTargetable ? "" : ",untarget";
                                nearbyMobs.Add((d, $"{e.RenderName}({e.Rarity}{tgtTag})@{d:F0}g[{anim}]"));
                            }
                            else if ((e.Type == ExileCore.Shared.Enums.EntityType.Effect || e.Type == ExileCore.Shared.Enums.EntityType.Daemon) && d <= 28f && !string.IsNullOrEmpty(e.Path))
                            {
                                var shortP = e.Path.Contains('/') ? e.Path[(e.Path.LastIndexOf('/') + 1)..] : e.Path;
                                if (!shortP.Equals("Empty", StringComparison.OrdinalIgnoreCase))
                                    nearbyFx.Add((d, $"{shortP}@{d:F0}g"));
                            }
                            else if (e.IsHostile && d <= 45f && !string.IsNullOrEmpty(e.Path) && e.Path.Contains("/Projectiles/", StringComparison.OrdinalIgnoreCase))
                            {
                                var shortP = e.Path.Contains('/') ? e.Path[(e.Path.LastIndexOf('/') + 1)..] : e.Path;
                                if (!shortP.Equals("Empty", StringComparison.OrdinalIgnoreCase))
                                    nearbyProj.Add((d, $"{shortP}@{d:F0}g"));
                            }
                        }
                        var debuffs = new System.Collections.Generic.List<string>();
                        try
                        {
                            if (gc.Player.Buffs != null)
                            {
                                foreach (var b in gc.Player.Buffs)
                                {
                                    var bn = b?.Name;
                                    if (string.IsNullOrEmpty(bn)) continue;
                                    if (bn.Contains("ground", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("burn", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("ignite", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("bleed", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("corrupted_blood", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("poison", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("frozen", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("shock", StringComparison.OrdinalIgnoreCase) ||
                                        bn.Contains("degen", StringComparison.OrdinalIgnoreCase))
                                    {
                                        debuffs.Add(bn);
                                        if (debuffs.Count >= 5) break;
                                    }
                                }
                            }
                        }
                        catch { }
                        nearbyMobs.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                        nearbyFx.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                        nearbyProj.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                        var mobsStr = string.Join(", ", nearbyMobs.Take(4).Select(x => x.Info));
                        var fxStr = string.Join(", ", nearbyFx.Take(4).Select(x => x.Info));
                        var projStr = string.Join(", ", nearbyProj.Take(4).Select(x => x.Info));
                        var debuffStr = string.Join(", ", debuffs);
                        string lfInfo = ReadVitalsDiagString(gc);
                        var areaName = gc.Area?.CurrentArea?.Name ?? "?";
                        var mechName = _mechanics?.ActiveMechanic?.Name ?? "none";
                        var wf = _mode as AutoExile.Modes.WaveFarm.WaveFarmMode;
                        var modeStat = wf != null ? $"{wf.Status} | {wf.Decision}" : (_mode?.Name ?? "");
                        LogMessage($"[AutoExile] [DeathDiag] area={areaName} mech={mechName} status='{modeStat}' pre=({_lastAliveVitalsInfo}) dead=({lfInfo}) lastDodge='{_threat?.LastAction}' mobs=[{mobsStr}] fx=[{fxStr}] proj=[{projStr}] debuffs=[{debuffStr}]");
                    }
                    catch { }
                }
                _wasDead = true;

                // Click resurrect button (brief delay after death to avoid instant clicks)
                var reviveDelayMs = _reviveDelayMs == 0
                    ? _reviveDelayMs = 500 + _rng.Next(500) // randomize 500-1000ms on first death
                    : _reviveDelayMs;
                if ((DateTime.Now - _deathTime).TotalMilliseconds < reviveDelayMs)
                    return false;
                // Unstick input gate if dead > 3.5s so a stale cursor lock never traps us on the death screen
                if ((DateTime.Now - _deathTime).TotalSeconds >= 3.5 && !BotInput.CanAct)
                {
                    BotInput.Cancel();
                    if (BotInput.NextActionAt > DateTime.Now)
                        BotInput.NextActionAt = DateTime.MinValue;
                }
                if (BotInput.CanAct && (DateTime.Now - _lastReviveClickAt).TotalMilliseconds > 1000)
                {
                    try
                    {
                        var revivePanel = gc.IngameState.IngameUi.ResurrectPanel;
                        if (revivePanel?.IsVisible == true)
                        {
                            var reviveBtn = revivePanel.ResurrectAtCheckpoint;
                            if (reviveBtn?.IsVisible != true && revivePanel.Children != null)
                            {
                                // Fallback when 0 portals remain (only Resurrect in Town / Hideout button is visible)
                                foreach (var ch in revivePanel.Children)
                                {
                                    if (ch?.IsVisible != true) continue;
                                    var r = ch.GetClientRect();
                                    if (r.Width >= 80 && r.Height >= 20 && r.Height <= 80)
                                    {
                                        reviveBtn = ch;
                                        break;
                                    }
                                }
                            }
                            if (reviveBtn?.IsVisible == true)
                            {
                                var rect = reviveBtn.GetClientRect();
                                var center = new Vector2(rect.Center.X, rect.Center.Y);
                                var windowRect = gc.Window.GetWindowRectangle();
                                BotInput.Click(new Vector2(windowRect.X + center.X, windowRect.Y + center.Y));
                                _lastReviveClickAt = DateTime.Now;
                            }
                        }
                    }
                    catch { }
                }
                return false;
            }

            _wasDead = false;
            _reviveDelayMs = 0; // re-randomize on next death
            if ((DateTime.Now - _lastAliveVitalsAt).TotalMilliseconds >= 250)
            {
                _lastAliveVitalsAt = DateTime.Now;
                _lastAliveVitalsInfo = ReadVitalsDiagString(gc);
            }

            // Dismiss unexpected UI panels that block gameplay.
            // Ritual shop, vendor windows, etc. can open from misclicks on overlapping entities.
            try
            {
                var ui = gc.IngameState.IngameUi;

                // Ritual shop — opened by clicking completed ritual altar (common misclick).
                // Must click the X button (child [9]) — ritual shop does NOT close from world clicks.
                if (ui.RitualWindow?.IsVisible == true)
                {
                    // Dismiss unexpected RitualWindow unless Ritual mechanic is actively enabled.
                    bool ritualEnabled = !string.Equals(Settings.Mechanics.Ritual.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase);
                    bool intentional = ritualEnabled && _mechanics.ActiveMechanic is RitualMechanic;

                    if (!intentional && BotInput.CanAct &&
                        (DateTime.Now - _lastDismissAt).TotalMilliseconds > 500)
                    {
                        var closeBtn = ui.RitualWindow.GetChildAtIndex(9);
                        if (closeBtn?.IsVisible == true)
                        {
                            var rect = closeBtn.GetClientRect();
                            if (rect.Width > 5)
                            {
                                var windowRect = gc.Window.GetWindowRectangleTimeCache;
                                var center = new Vector2(
                                    rect.X + rect.Width / 2 + windowRect.X,
                                    rect.Y + rect.Height / 2 + windowRect.Y);
                                BotInput.Click(center);
                                _lastDismissAt = DateTime.Now;
                                LogMessage("[AutoExile] Dismissing unexpected RitualShop (clicking X button)");
                                return false;
                            }
                        }
                    }
                }

                // Orphaned Augury Fates window — if left open after a timeout/skip/death while no
                // AuguryMechanic is active, dismiss with Space (CloseAllUI) — NEVER Escape (which
                // opens PoE's ESC Pause Menu if the panel already closed!).
                if (ui.AuguryFateWindow?.IsVisible == true &&
                    _mechanics.ActiveMechanic is not AuguryMechanic &&
                    _mechanics.ActiveMechanic is not WishesMechanic &&
                    gc.Area?.CurrentArea?.IsHideout != true &&
                    ui.CurrencyExchangePanel?.IsVisible != true &&
                    !_faustus.IsBusy)
                {
                    if (_orphanedAugurySeenAt == DateTime.MinValue)
                        _orphanedAugurySeenAt = DateTime.Now;
                    bool augurySkipped = string.Equals(Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase);
                    if ((augurySkipped || (DateTime.Now - _orphanedAugurySeenAt).TotalSeconds >= 2.0) &&
                        BotInput.CanAct && (DateTime.Now - _lastDismissAt).TotalMilliseconds > 500)
                    {
                        _orphanedAuguryDismissTries++;
                        BotInput.PressKey(System.Windows.Forms.Keys.Space);
                        _lastDismissAt = DateTime.Now;
                        LogMessage("[AutoExile] Dismissing orphaned AuguryFateWindow (Space)");
                        return false;
                    }
                }
                else
                {
                    _orphanedAugurySeenAt = DateTime.MinValue;
                    _orphanedAuguryDismissTries = 0;
                }

                // Vendor/trade windows — close by clicking game world
                if (ui.SellWindow?.IsVisible == true && BotInput.CanAct &&
                    (DateTime.Now - _lastDismissAt).TotalMilliseconds > 500)
                {
                    var windowRect = gc.Window.GetWindowRectangle();
                    var worldClickPos = new Vector2(
                        windowRect.X + windowRect.Width * 0.5f,
                        windowRect.Y + windowRect.Height * 0.4f);
                    BotInput.Click(worldClickPos);
                    _lastDismissAt = DateTime.Now;
                    LogMessage("[AutoExile] Dismissing unexpected VendorWindow (clicking world)");
                    return false;
                }
            }
            catch { }

            return true;
        }

        public override void EntityAdded(Entity entity)
        {
            _entityCache.OnEntityAdded(entity);
            _threatMap.OnEntityAdded(entity);
        }

        public override void EntityRemoved(Entity entity)
        {
            _entityCache.OnEntityRemoved(entity);
            _threatMap.OnEntityRemoved(entity);
        }

        public void RegisterMode(IBotMode mode)
        {
            _modes[mode.Name] = mode;
        }

        public void SetMode(string name)
        {
            if (!_modes.TryGetValue(name, out var newMode))
            {
                _ctx.Log($"Unknown mode: {name}");
                return;
            }

            if (newMode == _mode)
                return;

            _ctx.Log($"Switching mode: {_mode.Name} -> {newMode.Name}");
            _mode.OnExit();
            _mode = newMode;
            _mode.OnEnter(_ctx);

            // Persist to settings so it survives reloads
            if (Settings.ActiveMode != null)
                Settings.ActiveMode.Value = name;
            _profileManager?.SaveActive(Settings);
        }

        // =================================================================
        // Buff Scanner
        // =================================================================

        private void StartBuffScan(int slotIndex)
        {
            var gc = GameController;
            if (gc?.Player == null || !gc.InGame)
            {
                _buffScanStatus = "Not in game";
                return;
            }

            _buffScanSlotIndex = slotIndex;
            _buffScanResults.Clear();
            _buffScanStatus = "Snapshotting nearby monster buffs...";

            // Snapshot all buff names on nearby alive hostile monsters
            _buffScanBaseline.Clear();
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Type != ExileCore.Shared.Enums.EntityType.Monster) continue;
                if (!entity.IsHostile || !entity.IsAlive) continue;
                if (Vector2.Distance(entity.GridPosNum, gc.Player.GridPosNum) > 80) continue;

                try
                {
                    var buffs = entity.Buffs;
                    if (buffs == null) continue;
                    foreach (var buff in buffs)
                    {
                        if (!string.IsNullOrEmpty(buff.Name))
                            _buffScanBaseline.Add(buff.Name);
                    }
                }
                catch { }
            }

            _buffScanActive = true;
            _buffScanWaitingForCast = true;
            _buffScanStartTime = DateTime.Now;
            _buffScanStatus = $"Baseline: {_buffScanBaseline.Count} buff names. Cast your skill on nearby monsters now!";
            LogMessage($"[AutoExile] Buff scan started for slot {slotIndex + 1} — {_buffScanBaseline.Count} baseline buffs");
        }

        private void TickBuffScan()
        {
            if (!_buffScanActive) return;

            var gc = GameController;
            if (gc?.Player == null)
            {
                _buffScanActive = false;
                _buffScanStatus = "Lost game state";
                return;
            }

            // Timeout
            if ((DateTime.Now - _buffScanStartTime).TotalSeconds > BuffScanTimeoutSeconds)
            {
                _buffScanActive = false;
                _buffScanWaitingForCast = false;
                if (_buffScanResults.Count == 0)
                    _buffScanStatus = "Timed out — no new buffs detected. Cast the skill on enemies and try again.";
                return;
            }

            // Continuously scan for new buff names not in baseline
            var newBuffs = new HashSet<string>();
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Type != ExileCore.Shared.Enums.EntityType.Monster) continue;
                if (!entity.IsHostile || !entity.IsAlive) continue;
                if (Vector2.Distance(entity.GridPosNum, gc.Player.GridPosNum) > 80) continue;

                try
                {
                    var buffs = entity.Buffs;
                    if (buffs == null) continue;
                    foreach (var buff in buffs)
                    {
                        if (string.IsNullOrEmpty(buff.Name)) continue;
                        if (!_buffScanBaseline.Contains(buff.Name))
                            newBuffs.Add(buff.Name);
                    }
                }
                catch { }
            }

            if (newBuffs.Count > 0)
            {
                _buffScanResults = newBuffs.OrderBy(n => n).ToList();
                _buffScanWaitingForCast = false;
                _buffScanActive = false;
                _buffScanStatus = $"Found {_buffScanResults.Count} new buff(s). Pick one:";
                LogMessage($"[AutoExile] Buff scan found: {string.Join(", ", _buffScanResults)}");
            }
        }

        private void DrawBuffScannerUI()
        {
            // Tick the scanner each frame during Render
            TickBuffScan();

            if (_buffScanSlotIndex < 0) return;

            // Show status
            if (!string.IsNullOrEmpty(_buffScanStatus))
            {
                var color = _buffScanWaitingForCast
                    ? new Vector4(1, 1, 0, 1)    // yellow while waiting
                    : _buffScanResults.Count > 0
                        ? new Vector4(0, 1, 0, 1)  // green with results
                        : new Vector4(1, 0.5f, 0, 1); // orange otherwise
                ImGui.TextColored(color, _buffScanStatus);
            }

            // Show results as clickable buttons
            if (_buffScanResults.Count > 0)
            {
                var slots = Settings.Build.AllSkillSlots.ToArray();
                if (_buffScanSlotIndex < slots.Length)
                {
                    var targetSlot = slots[_buffScanSlotIndex];
                    foreach (var buffName in _buffScanResults)
                    {
                        if (ImGui.Button(buffName))
                        {
                            targetSlot.BuffDebuffName.Value = buffName;
                            _buffScanStatus = $"Set Slot{_buffScanSlotIndex + 1} buff name to \"{buffName}\"";
                            _buffScanResults.Clear();
                            LogMessage($"[AutoExile] Set slot {_buffScanSlotIndex + 1} BuffDebuffName = \"{buffName}\"");
                        }
                        ImGui.SameLine();
                    }
                    ImGui.NewLine();
                }

                if (ImGui.SmallButton("Cancel##buffscan"))
                {
                    _buffScanResults.Clear();
                    _buffScanSlotIndex = -1;
                    _buffScanStatus = "";
                }
            }
            else if (_buffScanActive)
            {
                if (ImGui.SmallButton("Cancel Scan"))
                {
                    _buffScanActive = false;
                    _buffScanStatus = "Cancelled";
                }
            }
        }

        // =================================================================
        // Map List Population
        // =================================================================

        private void PopulateMapList()
        {
            if ((DateTime.Now - _lastMapListAttempt).TotalSeconds < 2.0)
                return;
            _lastMapListAttempt = DateTime.Now;

            try
            {
                var uniqueNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var nodes = GameController.Files?.AtlasNodes?.EntriesList;
                bool loadedFromAtlas = false;

                if (nodes != null && nodes.Count > 0)
                {
                    foreach (var node in nodes)
                    {
                        var area = node?.Area;
                        var name = area?.Name?.Trim();
                        var areaId = area?.Id ?? "";
                        if (string.IsNullOrEmpty(name)) continue;
                        if (node!.IsUniqueMap || areaId.Contains("Unique", StringComparison.OrdinalIgnoreCase)) continue;
                        if (AtlasProgressionSystem.IsSpecialNonStandardAtlasArea(areaId, name)) continue;
                        uniqueNames.Add(name);
                    }
                    loadedFromAtlas = uniqueNames.Count >= 10;
                }

                // Always merge known maps from MapDatabase so dropdown is usable even before AtlasNodes load
                foreach (var dbName in _mapDatabase.SupportedMaps)
                {
                    if (!string.IsNullOrWhiteSpace(dbName))
                        uniqueNames.Add(dbName.Trim());
                }

                // Preserve currently saved map name (strip legacy ★ prefix if present)
                var savedFarmMap = (Settings.Farming.MapName.Value ?? "").TrimStart('\u2605', ' ').Trim();
                if (!string.IsNullOrEmpty(savedFarmMap))
                    uniqueNames.Add(savedFarmMap);

                var mapNames = uniqueNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                // Always include "" first for "(Any map)"
                mapNames.Insert(0, "");

                Settings.Farming.MapName.SetListValues(mapNames);
                Settings.Farming.MapName.Value = !string.IsNullOrEmpty(savedFarmMap) && mapNames.Contains(savedFarmMap)
                    ? savedFarmMap
                    : "";

                if (loadedFromAtlas)
                {
                    _mapListPopulated = true;
                    LogMessage($"[AutoExile] Map list populated: {mapNames.Count - 1} atlas maps ({_mapDatabase.SupportedMaps.Count()} in DB)");
                }
            }
            catch (Exception ex)
            {
                LogMessage($"[AutoExile] Map list population failed: {ex.Message}");
            }
        }

        // =================================================================
        // Stash Tab Name Sync
        // =================================================================

        private IList<string>? _lastStashTabNames;

        /// <summary>
        /// Return <paramref name="options"/> with <paramref name="saved"/> appended if
        /// it's non-empty and not already present. Used so a user-saved tab name
        /// survives auto-populate even when the live tab list doesn't include it
        /// (tab not currently visible, premium tab name not enumerated, etc.).
        /// </summary>
        private static List<string> WithSavedOption(List<string> options, string? saved)
        {
            if (string.IsNullOrWhiteSpace(saved) || options.Contains(saved))
                return options;
            var copy = new List<string>(options) { saved };
            return copy;
        }

        private void SyncStashTabNames()
        {
            try
            {
                var stashEl = GameController.IngameState?.IngameUi?.StashElement;
                if (stashEl?.IsVisible != true) return;

                var names = stashEl.Inventories?.Select(inv => inv?.TabName ?? "").ToList();
                if (names == null || names.Count == 0) return;

                // Only update when the list actually changes
                if (_lastStashTabNames != null && _lastStashTabNames.Count == names.Count)
                {
                    bool same = true;
                    for (int i = 0; i < names.Count; i++)
                    {
                        if (names[i] != _lastStashTabNames[i]) { same = false; break; }
                    }
                    if (same) return;
                }
                _lastStashTabNames = names.ToList();

                // Build option list: empty string first (= "use current tab" / "disabled")
                var options = new List<string> { "" };
                options.AddRange(names);

                // Update central stash dropdowns — save/restore current values.
                // Preserve user-saved names even when not in the current live list:
                // include them as extra options instead of clearing them. Without
                // this, opening a stash that doesn't have your supplies tab visible
                // (premium tabs, scrolled offscreen) would silently wipe the setting.
                var savedDump     = Settings.Stash.DumpTabName.Value;
                var savedFragment = Settings.Stash.FragmentTabName.Value;
                var savedSupplies = Settings.Stash.MappingSuppliesTabName.Value;

                var dumpOptions     = WithSavedOption(options, savedDump);
                var fragmentOptions = WithSavedOption(options, savedFragment);
                var suppliesOptions = WithSavedOption(options, savedSupplies);

                Settings.Stash.DumpTabName.SetListValues(dumpOptions);
                Settings.Stash.FragmentTabName.SetListValues(fragmentOptions);
                Settings.Stash.MappingSuppliesTabName.SetListValues(suppliesOptions);
                Settings.Stash.DumpTabName.Value            = savedDump;
                Settings.Stash.FragmentTabName.Value        = savedFragment;
                Settings.Stash.MappingSuppliesTabName.Value = savedSupplies;
            }
            catch { /* stash API can throw during zone transitions */ }
        }

        // =================================================================
        // Tile Signature Scanner (F8)
        // =================================================================

        private void ScanTileSignatures()
        {
            var gc = GameController;
            if (gc?.Player == null || !_tileMap.IsLoaded)
            {
                LogMessage("[AutoExile] Tile scan failed: no player or tile map not loaded");
                return;
            }

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var areaName = gc.Area?.CurrentArea?.Name ?? "Unknown";
            const float scanRadius = 100f;

            var signatures = new List<TileSignature>();

            foreach (var key in _tileMap.GetAllKeys())
            {
                var allPositions = _tileMap.GetPositions(key);
                if (allPositions == null) continue;

                int total = allPositions.Count;
                if (total >= 20) continue; // Skip common tiles

                var nearPositions = new List<Vector2>();
                foreach (var pos in allPositions)
                {
                    if (Vector2.Distance(playerGrid, pos) <= scanRadius)
                        nearPositions.Add(pos);
                }

                if (nearPositions.Count == 0) continue;

                float concentration = (float)nearPositions.Count / total;
                SignatureTier? tier = null;

                if (total == 1)
                    tier = SignatureTier.Unique;
                else if (total <= 3)
                    tier = SignatureTier.VeryRare;
                else if (total <= 9 && concentration >= 0.5f)
                    tier = SignatureTier.Rare;
                else if (total <= 19 && concentration >= 0.8f)
                    tier = SignatureTier.Clustered;

                if (tier == null) continue;

                float score = (1f / total) * concentration * nearPositions.Count;

                signatures.Add(new TileSignature
                {
                    Key = key,
                    Tier = tier.Value,
                    TotalCount = total,
                    NearCount = nearPositions.Count,
                    Concentration = concentration,
                    Score = score,
                    NearPositions = nearPositions,
                });
            }

            // Sort by tier (Unique first) then score descending
            signatures.Sort((a, b) =>
            {
                int tierCmp = a.Tier.CompareTo(b.Tier);
                return tierCmp != 0 ? tierCmp : b.Score.CompareTo(a.Score);
            });

            _tileSignatures = signatures;
            _tileSignatureArea = areaName;
            _tileSignaturePlayerPos = playerGrid;
            _tileSignatureScanTime = DateTime.Now;

            LogMessage($"[AutoExile] Tile scan: {signatures.Count} signatures found in {areaName}");
            WriteTileSignatureLog();
            WriteTileDump(areaName);

            // Save Unique + VeryRare signatures as boss tiles in the map database
            var bossTiles = signatures
                .Where(s => s.Tier == SignatureTier.Unique || s.Tier == SignatureTier.VeryRare)
                .Select(s => s.Key)
                .ToList();
            if (bossTiles.Count > 0)
            {
                _mapDatabase.SaveBossTiles(areaName, bossTiles);
                // Refresh the map list so ★ markers update
                _mapListPopulated = false;
            }

        }

        /// <summary>
        /// Detect area transition tile clusters near the player.
        /// Looks for detail names with 20-50 total occurrences where >=40% are near the player.
        /// These concentrated medium-rarity tiles mark area transitions (e.g., "beachtownnorth").
        /// </summary>
        private void WriteTileSignatureLog()
        {
            if (_tileSignatures.Count == 0) return;

            var outputDir = Path.Combine(DirectoryFullName, "Dumps");
            Directory.CreateDirectory(outputDir);
            var logPath = Path.Combine(outputDir, "TileSignatures.log");

            var lines = new List<string>();
            lines.Add($"=== {_tileSignatureScanTime:yyyy-MM-dd HH:mm:ss} | {_tileSignatureArea} | Player: ({_tileSignaturePlayerPos.X:F0},{_tileSignaturePlayerPos.Y:F0}) | {_tileSignatures.Count} signatures ===");

            foreach (var sig in _tileSignatures)
            {
                var positions = string.Join("; ", sig.NearPositions.Select(p => $"({p.X:F0},{p.Y:F0})"));
                lines.Add($"  [{sig.Tier}] {sig.Key} | total={sig.TotalCount} near={sig.NearCount} conc={sig.Concentration:P0} score={sig.Score:F3} | {positions}");
            }

            lines.Add("");
            File.AppendAllLines(logPath, lines);
            LogMessage($"[AutoExile] Tile signatures written to {logPath}");
        }

        /// <summary>
        /// Dump complete tile grid data to JSON for offline analysis.
        /// Runs on thread pool to avoid blocking the game tick.
        /// Includes: every tile (position, detail name, path), tile name counts,
        /// area transitions, player position, map dimensions.
        /// </summary>
        private void WriteTileDump(string areaName)
        {
            var gc = GameController;
            if (gc?.Player == null || gc.IngameState?.Data == null || gc.Memory == null || !_tileMap.IsLoaded) return;

            var terrain = gc.IngameState.Data.Terrain;
            var numCols = (int)terrain.NumCols;
            var numRows = (int)terrain.NumRows;

            List<ExileCore.PoEMemory.MemoryObjects.IngameData.Tile>? tilesList;
            try { tilesList = gc.IngameState.Data.Tiles; }
            catch { LogMessage("[AutoExile] TileDump: failed to read tile data"); return; }
            if (tilesList == null || tilesList.Count == 0) return;

            var playerGrid = new System.Numerics.Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);

            int maxCoordX = 0, maxCoordY = 0;
            for (int i = 0; i < tilesList.Count; i++)
            {
                var tile = tilesList[i];
                if (tile == null) continue;
                if (tile.Coordinate.X > maxCoordX) maxCoordX = tile.Coordinate.X;
                if (tile.Coordinate.Y > maxCoordY) maxCoordY = tile.Coordinate.Y;
            }
            int coordScale = (numCols > 0 && numRows > 0 && maxCoordX <= numCols && maxCoordY <= numRows) ? 23 : 1;

            // Read all tile names on the main thread (memory access required)
            var tileEntries = new (int GridX, int GridY, string Detail, string Path)[tilesList.Count];
            for (int i = 0; i < tilesList.Count; i++)
            {
                var tile = tilesList[i];
                tileEntries[i] = tile != null
                    ? (tile.Coordinate.X * coordScale, tile.Coordinate.Y * coordScale, tile.Name ?? "", tile.Path ?? "")
                    : (0, 0, "", "");
            }

            // Collect area transitions currently visible
            var transitions = new List<(long Id, string Path, string Name, int X, int Y, bool Targetable)>();
            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (e.Type != ExileCore.Shared.Enums.EntityType.AreaTransition) continue;
                transitions.Add((e.Id, e.Path ?? "", e.RenderName ?? "", (int)e.GridPosNum.X, (int)e.GridPosNum.Y, e.IsTargetable));
            }

            // Collect pathfinding walkable bounds (scan edges only for speed)
            int pfMinX = int.MaxValue, pfMaxX = 0, pfMinY = int.MaxValue, pfMaxY = 0;
            var pfGrid = gc.IngameState.Data.RawPathfindingData;
            if (pfGrid != null)
            {
                for (int y = 0; y < pfGrid.Length; y++)
                {
                    var row = pfGrid[y];
                    for (int x = 0; x < row.Length; x++)
                    {
                        if (row[x] > 0)
                        {
                            if (x < pfMinX) pfMinX = x;
                            if (x > pfMaxX) pfMaxX = x;
                            if (y < pfMinY) pfMinY = y;
                            if (y > pfMaxY) pfMaxY = y;
                        }
                    }
                }
            }

            var outputDir = Path.Combine(DirectoryFullName, "Dumps");
            var scanTime = DateTime.Now;

            // Write JSON on background thread
            Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(outputDir);
                    var filePath = Path.Combine(outputDir, $"TileDump_{areaName.Replace(" ", "_")}_{scanTime:yyyyMMdd_HHmmss}.json");

                    using var stream = File.Create(filePath);
                    using var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = false });

                    writer.WriteStartObject();

                    // Header
                    writer.WriteString("area", areaName);
                    writer.WriteString("scanTime", scanTime.ToString("o"));
                    writer.WriteNumber("playerX", (int)playerGrid.X);
                    writer.WriteNumber("playerY", (int)playerGrid.Y);
                    writer.WriteNumber("tileCols", numCols);
                    writer.WriteNumber("tileRows", numRows);
                    writer.WriteNumber("gridWidth", numCols * 23);
                    writer.WriteNumber("gridHeight", numRows * 23);

                    // Walkable bounds
                    writer.WritePropertyName("walkableBounds");
                    writer.WriteStartObject();
                    writer.WriteNumber("minX", pfMinX == int.MaxValue ? 0 : pfMinX);
                    writer.WriteNumber("maxX", pfMaxX);
                    writer.WriteNumber("minY", pfMinY == int.MaxValue ? 0 : pfMinY);
                    writer.WriteNumber("maxY", pfMaxY);
                    writer.WriteEndObject();

                    // Area transitions
                    writer.WritePropertyName("areaTransitions");
                    writer.WriteStartArray();
                    foreach (var t in transitions)
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("id", t.Id);
                        writer.WriteString("path", t.Path);
                        writer.WriteString("name", t.Name);
                        writer.WriteNumber("gridX", t.X);
                        writer.WriteNumber("gridY", t.Y);
                        writer.WriteBoolean("targetable", t.Targetable);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();

                    // Tile name counts (detail names → count)
                    var detailCounts = new Dictionary<string, int>();
                    var pathCounts = new Dictionary<string, int>();
                    foreach (var (_, _, detail, path) in tileEntries)
                    {
                        if (!string.IsNullOrEmpty(detail))
                            detailCounts[detail] = detailCounts.GetValueOrDefault(detail) + 1;
                        if (!string.IsNullOrEmpty(path))
                            pathCounts[path] = pathCounts.GetValueOrDefault(path) + 1;
                    }

                    writer.WritePropertyName("detailCounts");
                    writer.WriteStartObject();
                    foreach (var kv in detailCounts.OrderBy(kv => kv.Value))
                    {
                        writer.WriteNumber(kv.Key, kv.Value);
                    }
                    writer.WriteEndObject();

                    writer.WritePropertyName("pathCounts");
                    writer.WriteStartObject();
                    foreach (var kv in pathCounts.OrderBy(kv => kv.Value))
                    {
                        writer.WriteNumber(kv.Key, kv.Value);
                    }
                    writer.WriteEndObject();

                    // Full tile grid: compact array [gridX, gridY, detailName, pathName]
                    // Only include tiles with non-empty names
                    writer.WritePropertyName("tiles");
                    writer.WriteStartArray();
                    for (int i = 0; i < tileEntries.Length; i++)
                    {
                        var (gridX, gridY, detail, path) = tileEntries[i];
                        if (string.IsNullOrEmpty(detail) && string.IsNullOrEmpty(path)) continue;

                        writer.WriteStartArray();
                        writer.WriteNumberValue(gridX); // gridX
                        writer.WriteNumberValue(gridY); // gridY
                        writer.WriteStringValue(detail);
                        writer.WriteStringValue(path);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();

                    writer.WriteEndObject();
                    writer.Flush();

                    LogMessage($"[AutoExile] Tile dump written: {filePath} ({new FileInfo(filePath).Length / 1024}KB)");
                }
                catch (Exception ex)
                {
                    LogMessage($"[AutoExile] TileDump write error: {ex.Message}");
                }
            });
        }

        private void RenderBossMarker() { }

        private void RenderTileSignatures()
        {
            if (_tileSignatures.Count == 0) return;

            var gc = GameController;
            if (gc?.Player == null) return;

            var camera = gc.IngameState.Camera;

            // HUD summary
            Graphics.DrawText(
                $"Tile Signatures: {_tileSignatures.Count} in {_tileSignatureArea} (F8 to clear)",
                new Vector2(100, 110), SharpDX.Color.Gold);

            // World overlay for each signature
            foreach (var sig in _tileSignatures)
            {
                var color = sig.Tier switch
                {
                    SignatureTier.Unique => SharpDX.Color.Gold,
                    SignatureTier.VeryRare => SharpDX.Color.OrangeRed,
                    SignatureTier.Rare => SharpDX.Color.Cyan,
                    SignatureTier.Clustered => SharpDX.Color.LimeGreen,
                    _ => SharpDX.Color.White,
                };

                foreach (var gridPos in sig.NearPositions)
                {
                    // Tile center = gridPos + half tile size (23/2 ≈ 11.5)
                    var centerGrid = gridPos + new Vector2(11.5f, 11.5f);
                    var worldPos = Systems.Pathfinding.GridToWorld3D(gc, centerGrid);

                    // Circle
                    Graphics.DrawCircleInWorld(worldPos, 80f, color, 2f);

                    // Label
                    var screenPos = camera.WorldToScreen(worldPos);
                    if (screenPos.X > 0 && screenPos.Y > 0)
                    {
                        // Short key: last path segment
                        var shortKey = sig.Key;
                        var lastSlash = shortKey.LastIndexOf('/');
                        if (lastSlash >= 0 && lastSlash < shortKey.Length - 1)
                            shortKey = shortKey[(lastSlash + 1)..];

                        var label = $"[{sig.Tier}] {shortKey} ({sig.TotalCount})";
                        Graphics.DrawText(label, new Vector2(screenPos.X - 60, screenPos.Y - 20), color);
                    }
                }
            }
        }
    }

    internal enum SignatureTier { Unique, VeryRare, Rare, Clustered }

    internal class TileSignature
    {
        public string Key = "";
        public SignatureTier Tier;
        public int TotalCount;
        public int NearCount;
        public float Concentration;
        public float Score;
        public List<Vector2> NearPositions = new();
    }

    /// <summary>Cached exploration + mechanics state for a map area, used for round-trip zone support.</summary>
    internal class AreaStateCache
    {
        public ExplorationSnapshot Exploration = null!;
        public MechanicsSnapshot Mechanics = null!;
        public long AreaHash;
        public DateTime CachedAt;
    }
}
