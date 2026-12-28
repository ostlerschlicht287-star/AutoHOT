using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using Input = ExileCore.Input;
using SharpDX;
using System.Numerics;
using System.Windows.Forms;
using RectangleF = SharpDX.RectangleF;
using Vector2 = System.Numerics.Vector2;

namespace AutoExile.Systems
{
    /// <summary>
    /// Handles stashing inventory items in hideout.
    /// Flow: navigate to stash → click stash → Ctrl+click each item to transfer.
    /// Uses InventorySlotItems (same approach as AutoPOE) for reliable item detection and clicking.
    /// </summary>
    public class StashSystem
    {
        private StashPhase _phase = StashPhase.Idle;
        private DateTime _phaseStartTime;
        private DateTime _tripStartTime;
        private DateTime _lastActionTime;
        private int _itemsStored;
        private const float BasePhaseTimeoutSeconds = 30f;
        /// <summary>Extra seconds added to all server-response timeouts. Synced from settings.</summary>
        public float ExtraLatencySec { get; set; }
        /// <summary>
        /// Grid distance to consider "close enough" to interact with stash.
        /// Synced from InteractionSystem.InteractRadius (which comes from LootRadius setting).
        /// </summary>
        public float InteractRadius { get; set; } = 20f;

        // Configurable cooldown — set from settings before ticking
        public int ActionCooldownMs { get; set; } = 450;

        /// <summary>Whether to apply incubators from stash to equipment after storing items.</summary>
        public bool ApplyIncubators { get; set; }

        /// <summary>
        /// Optional filter: return true to stash the item, false to keep it in inventory.
        /// When null, all items are stashed.
        /// </summary>
        public Func<ServerInventory.InventSlotItem, bool>? ItemFilter { get; set; }

        /// <summary>Tab name to switch to before storing items. Null = use current tab. May also contain comma-separated tab names.</summary>
        public string? StoreTabName { get; set; }

        /// <summary>Optional comma-separated backup tab names used in order when the primary dump tab is full.</summary>
        public string? BackupStoreTabsCsv { get; set; }

        /// <summary>Tab name to switch to for withdrawing fragments. Null = skip withdraw.</summary>
        public string? WithdrawTabName { get; set; }

        /// <summary>Entity path substring of fragment to withdraw from stash.</summary>
        public string? WithdrawFragmentPath { get; set; }

        /// <summary>How many fragments to withdraw (ctrl+clicks). Each click withdraws one stack unit.</summary>
        public int WithdrawCount { get; set; }

        /// <summary>
        /// Multi-item withdrawal queue. Processed sequentially within the same stash
        /// session: switch to <see cref="WithdrawTabName"/> once, then for each entry
        /// find the matching item and ctrl+click <c>Count</c> times.
        ///
        /// When non-empty, this REPLACES the single-item <see cref="WithdrawFragmentPath"/>
        /// + <see cref="WithdrawCount"/> path. The single-item fields stay supported for
        /// existing Boss/Simulacrum callers; multi-item is for Wave Farming where one
        /// stash trip pulls scarabs + portal scrolls + maybe maps in one go.
        /// </summary>
        public List<(string PathSubstring, int Count)> WithdrawList { get; set; } = new();

        /// <summary>Minimum map tier to prefer when withdrawing maps (0 = any).</summary>
        public int MinMapTier { get; set; }

        /// <summary>Hard tier floor (e.g. Atlas node requirement) that tier fallback must never drop below.</summary>
        public int FallbackMinMapTier { get; set; }

        /// <summary>When false (e.g. strict T16 farming with Market auto-buy), never step down to lower-tier maps.</summary>
        public bool AllowMapTierFallback { get; set; } = true;

        /// <summary>True when all stash tabs had 0 maps &gt;= MinMapTier and StashSystem gracefully stepped down (or deferred to Market auto-buy).</summary>
        public bool UsedMapTierFallback { get; private set; }
        private bool _mapTierFallbackActive;

        /// <summary>True when all configured dump tabs were full and items remained in inventory.</summary>
        public bool AllDumpTabsFull { get; private set; }

        /// <summary>True when map crafting ran out of crafting currency (e.g. Alchemy / Scouring).</summary>
        public bool OutOfCraftingCurrency { get; private set; }

        /// <summary>Name of the missing crafting orb reported by CraftMap (if any).</summary>
        public string MissingCraftingOrbName { get; private set; } = "";

        /// <summary>
        /// Persistent set of crafting/Harvest orbs requested by in-map mechanics or stash withdrawal
        /// when stock ran dry or fell short of target. Survives StashSystem.Start() resets and is
        /// cleared only when Faustus liquidation runs.
        /// </summary>
        private readonly HashSet<string> _externalMissingCraftingOrbs = new(StringComparer.OrdinalIgnoreCase);

        public string ExternalMissingCraftingOrbName =>
            _externalMissingCraftingOrbs.Count > 0 ? _externalMissingCraftingOrbs.First() : "";

        public IReadOnlyCollection<string> GetExternalMissingCraftingOrbsSnapshot() =>
            _externalMissingCraftingOrbs.ToList();

        public void MarkExternalCraftingOrbNeeded(string orbName)
        {
            if (!string.IsNullOrWhiteSpace(orbName))
                _externalMissingCraftingOrbs.Add(orbName.Trim());
        }

        public void ClearExternalCraftingOrbNeeded()
        {
            _externalMissingCraftingOrbs.Clear();
        }

        /// <summary>When true, upgrade Normal/Magic maps to Rare and Chaos-reroll dangerous mods while stash is open.</summary>
        public bool CraftMaps { get; set; }

        /// <summary>Comma-separated dangerous map mod groups (from MapRollingSettings.DangerousMapMods).</summary>
        public string DangerousMapModsCsv { get; set; } = "";

        /// <summary>Minimum map item quantity % before running (0 = disabled).</summary>
        public int MinMapQuantity { get; set; }

        /// <summary>When true, apply standard Cartographer's Chisels to non-corrupted maps below 20% quality.</summary>
        public bool UseChisels { get; set; }

        /// <summary>When true, apply Vaal Orb to safe chiselled Rare maps (with automatic brick stashing).</summary>
        public bool UseVaalOrbs { get; set; }

        /// <summary>When true, apply Exalted Orb to safe Rare maps with &lt; 6 explicit mods before Vaal Orb.</summary>
        public bool UseExaltedOrbs { get; set; } = true;

        /// <summary>Skip Exalt slamming if live Exalted Orb price exceeds this chaos threshold (0 = no cap).</summary>
        public int MaxExaltPriceChaos { get; set; } = 10;

        /// <summary>Current live poe.ninja Exalted Orb price in Chaos (set by HideoutFlow before Stash.Start).</summary>
        public double CurrentExaltPriceChaos { get; set; } = 0;

        private bool _loggedExaltPriceSkip;

        public static bool IsExaltAllowedByPrice(int maxExaltPriceChaos, double currentExaltPriceChaos) =>
            maxExaltPriceChaos <= 0 || currentExaltPriceChaos <= 0 || currentExaltPriceChaos <= maxExaltPriceChaos;

        /// <summary>When true, only pick Rare non-corrupted maps that already have 'Area contains a Mirror of Delirium' (rejects Delirious/corrupted).</summary>
        public bool RequireDeliriumMirror { get; set; } = false;

        /// <summary>When true, NEVER apply Scour/Alch/Chaos/Chisel/Vaal — only Exalt 4-5 mod maps to 6 mods, stashing dangerous Exalt rolls for resale.</summary>
        public bool PreserveExistingMapMods { get; set; } = false;

        /// <summary>When true, allow running corrupted unidentified maps produced by Vaal Orb (+30% IIQ).</summary>
        public bool AllowUnidentifiedCorrupted { get; set; } = false;

        /// <summary>True if CraftMap detected a Vaal-bricked map during this stash visit (stashed into dump tab).</summary>
        public bool LastMapCraftBricked { get; private set; }

        /// <summary>True if a map entity address was flagged as Vaal-bricked in this session.</summary>
        public bool IsBrickedMap(long address) => _vaaledBrickedMapAddrs.Contains(address);

        /// <summary>Optional log sink for map crafting / tier selection events.</summary>
        public Action<string>? Log { get; set; }

        /// <summary>Optional callback fired when a crafting orb is actually consumed (orbBaseName, qty).</summary>
        public Action<string, int>? OnCurrencySpent { get; set; }

        private string? _pendingSpentOrbName;
        private int _pendingSpentOrbBefore;

        /// <summary>When set, StashSystem uses PoE 3.30 Atlas Progression map withdrawal &amp; tier-based crafting rules.</summary>
        public AtlasCraftConfig? AtlasCraft { get; set; }

        /// <summary>Result of the Atlas map withdrawal/crafting step in the current stash session.</summary>
        public AtlasCraftOutcome LastAtlasCraftOutcome { get; private set; } = AtlasCraftOutcome.None;

        /// <summary>Diagnostic reason for <see cref="LastAtlasCraftOutcome"/> (brick/missing currency/no map).</summary>
        public string LastAtlasCraftReason { get; private set; } = "";

        // Tab switching state
        private string? _pendingTabSwitch;
        private StashPhase _afterTabSwitch;
        private int _withdrawsRemaining;
        private int _withdrawListIndex; // which entry of WithdrawList we're processing

        // Multi-tab dump fallback state (primary StoreTabName + BackupStoreTabsCsv)
        private readonly List<string> _storeTabQueue = new();
        private int _storeTabIndex;
        private int _storeTabBatchCount;
        private int _storePrevRemaining = -1;
        private DateTime _storeBatchFinishedAt = DateTime.MinValue;
        private bool _storeBeforeWithdrawDone;
        private bool _returnToWithdrawAfterStore;
        private const float StorePostBatchSettleMs = 150f;

        private string? CurrentStoreTabName =>
            _storeTabIndex >= 0 && _storeTabIndex < _storeTabQueue.Count
                ? _storeTabQueue[_storeTabIndex]
                : StoreTabName;

        /// <summary>
        /// Build an ordered, case-insensitively deduplicated queue of dump tab names from
        /// the primary tab and optional comma/semicolon-separated backup tab list.
        /// </summary>
        internal static List<string> BuildStoreTabQueue(string? primaryTab, string? backupTabsCsv)
        {
            var queue = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddRaw(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                foreach (var part in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var name = part.Trim();
                    if (name.Length > 0 && seen.Add(name))
                        queue.Add(name);
                }
            }

            AddRaw(primaryTab);
            AddRaw(backupTabsCsv);
            return queue;
        }

        // Map crafting state (per stash session)
        private bool _craftStepRunning;
        private Task? _craftTask;
        private Task? _incubatorTask;
        private bool IsAsyncStashStepRunning =>
            _craftStepRunning || _incubatorBatchRunning ||
            (_craftTask is { IsCompleted: false }) ||
            (_incubatorTask is { IsCompleted: false });
        private bool _craftCompleted;
        private int _craftStepsTaken;
        private bool _chiselUnavailable;
        private bool _vaalUnavailable;
        private bool _loggedZeroIiqDiag;
        private readonly HashSet<long> _vaaledBrickedMapAddrs = new();
        private readonly HashSet<string> _craftSearchedTabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _portalWithdrawTriedTabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _mapWithdrawTriedTabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _regularTriedMapSubTabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loggedMapScanTabs = new(StringComparer.OrdinalIgnoreCase);
        private string? _bestMapTabSeen;
        private string _bestMapSubTabSeen = "";
        private int _bestMapTierSeen;
        private string _activeMapSubTabKey = "";
        private readonly HashSet<string> _atlasMapWithdrawTriedTabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _atlasTriedMapSubTabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> _atlasScannedMapTiers = new();
        private readonly HashSet<string> _atlasScannedUniqueMaps = new(StringComparer.OrdinalIgnoreCase);
        private int _mapStashSubTabClickAttempts;
        private int _atlasWithdrawClickAttempts;
        private int _atlasCloseAttempts;
        private int _mapWithdrawAttempts;
        private int _mapReturnToBestCount;
        private int _mapUpgradeReturnAttempts;
        private int _lowMapReturnAttempts;
        private DateTime _stashClosedSince = DateTime.MinValue;
        private long _atlasCraftTargetAddr;
        private int _atlasCraftSlotX = -1;
        private int _atlasCraftSlotY = -1;
        private const int MaxCraftStepsPerMap = 12;

        // Incubator state
        private int _incubatorsApplied;

        public StashPhase Phase => _phase;
        public string Status { get; private set; } = "";
        public bool IsBusy => _phase != StashPhase.Idle;
        public int ItemsStored => _itemsStored;

        /// <summary>
        /// Begin a stash interaction. All configurable fields (store tab, withdraw tab,
        /// fragment path, count, filter) reset to the supplied arguments — they do NOT
        /// inherit from a previous Start(). This prevents callers (e.g. between-wave
        /// stashing) from accidentally re-running fragment withdrawal that was set up
        /// for a prior hideout flow.
        /// </summary>
        public bool Start(
            string? storeTabName = null,
            string? withdrawTabName = null,
            string? withdrawFragmentPath = null,
            int withdrawCount = 0,
            Func<ServerInventory.InventSlotItem, bool>? itemFilter = null,
            IReadOnlyList<(string PathSubstring, int Count)>? withdrawList = null,
            int minMapTier = 0,
            bool craftMaps = false,
            string? dangerousMapModsCsv = null,
            Action<string>? log = null,
            string? backupStoreTabsCsv = null,
            int minMapQuantity = 0,
            bool useChisels = false,
            bool useVaalOrbs = false,
            bool allowUnidentifiedCorrupted = false,
            bool allowMapTierFallback = true,
            AtlasCraftConfig? atlasCraft = null)
        {
            if (_phase != StashPhase.Idle)
                return false;

            // Reset config — every Start() is a clean slate.
            StoreTabName         = storeTabName;
            BackupStoreTabsCsv   = backupStoreTabsCsv;
            WithdrawTabName      = withdrawTabName;
            WithdrawFragmentPath = withdrawFragmentPath;
            WithdrawCount        = withdrawCount;
            ItemFilter           = itemFilter;
            MinMapTier           = minMapTier;
            AllowMapTierFallback = allowMapTierFallback;
            UsedMapTierFallback  = false;
            _mapTierFallbackActive = false;
            AllDumpTabsFull      = false;
            _mapReturnToBestCount = 0;
            _mapUpgradeReturnAttempts = 0;
            _lowMapReturnAttempts = 0;
            OutOfCraftingCurrency = false;
            MissingCraftingOrbName = "";
            CraftMaps            = craftMaps;
            DangerousMapModsCsv  = dangerousMapModsCsv ?? "";
            MinMapQuantity       = Math.Max(0, minMapQuantity);
            UseChisels           = useChisels;
            UseVaalOrbs          = useVaalOrbs;
            _exaltedUnavailable  = false;
            AllowUnidentifiedCorrupted = allowUnidentifiedCorrupted;
            LastMapCraftBricked  = false;
            _stashClosedSince    = DateTime.MinValue;
            Log                  = log;
            AtlasCraft           = atlasCraft;
            LastAtlasCraftOutcome = AtlasCraftOutcome.None;
            LastAtlasCraftReason  = "";

            _storeTabQueue.Clear();
            _storeTabQueue.AddRange(BuildStoreTabQueue(storeTabName, backupStoreTabsCsv));
            _storeTabIndex = 0;
            _storeTabBatchCount = 0;
            _storePrevRemaining = -1;
            _storeBatchFinishedAt = DateTime.MinValue;
            _storeBeforeWithdrawDone = false;
            _returnToWithdrawAfterStore = false;

            // Multi-item path: if a list is supplied, that wins over the single-item
            // fields. The single-item API is kept for Boss/Sim where fragmentPath/count
            // is the entire withdrawal — no need to construct a list for one item.
            WithdrawList.Clear();
            if (withdrawList != null && withdrawList.Count > 0)
                foreach (var w in withdrawList)
                    if (w.Count > 0 && !string.IsNullOrWhiteSpace(w.PathSubstring))
                        WithdrawList.Add((w.PathSubstring, w.Count));
            _withdrawListIndex = 0;

            _phase = StashPhase.NavigateToStash;
            _phaseStartTime = DateTime.Now;
            _tripStartTime = DateTime.Now;
            _lastActionTime = DateTime.MinValue;
            _itemsStored = 0;
            if (IsAsyncStashStepRunning)
                BotInput.CancelPendingInputs();
            _incubatorsApplied = 0;
            _craftCompleted = false;
            _craftStepsTaken = 0;
            _chiselUnavailable = false;
            _vaalUnavailable = false;
            _loggedZeroIiqDiag = false;
            _craftSearchedTabs.Clear();
            _craftLastSearchCategory = "";
            _portalWithdrawTriedTabs.Clear();
            _mapWithdrawTriedTabs.Clear();
            _regularTriedMapSubTabs.Clear();
            _loggedMapScanTabs.Clear();
            _bestMapTabSeen = null;
            _bestMapSubTabSeen = "";
            _bestMapTierSeen = 0;
            _activeMapSubTabKey = "";
            _atlasMapWithdrawTriedTabs.Clear();
            _atlasTriedMapSubTabs.Clear();
            _atlasScannedMapTiers.Clear();
            _atlasScannedUniqueMaps.Clear();
            _mapStashSubTabClickAttempts = 0;
            _atlasWithdrawClickAttempts = 0;
            _atlasCraftTargetAddr = 0;
            _atlasCraftSlotX = -1;
            _atlasCraftSlotY = -1;
            _pendingTabSwitch = null;
            _afterTabSwitch = StashPhase.Idle;

            _withdrawsRemaining = 0;
            Status = "Starting stash interaction";
            return true;
        }

        public void Cancel(GameController gc, NavigationSystem? nav = null)
        {
            nav?.Stop(gc);
            _phase = StashPhase.Idle;
            ItemFilter = null;
            StoreTabName = null;
            BackupStoreTabsCsv = null;
            WithdrawTabName = null;
            WithdrawFragmentPath = null;
            WithdrawCount = 0;
            MinMapTier = 0;
            FallbackMinMapTier = 0;
            UsedMapTierFallback = false;
            _mapTierFallbackActive = false;
            CraftMaps = false;
            DangerousMapModsCsv = "";
            MinMapQuantity = 0;
            UseChisels = false;
            UseVaalOrbs = false;
            RequireDeliriumMirror = false;
            PreserveExistingMapMods = false;
            LastMapCraftBricked = false;
            AtlasCraft = null;
            LastAtlasCraftOutcome = AtlasCraftOutcome.None;
            LastAtlasCraftReason = "";
            WithdrawList.Clear();
            _withdrawListIndex = 0;
            _storeTabQueue.Clear();
            _storeTabIndex = 0;
            _storeTabBatchCount = 0;
            _storePrevRemaining = -1;
            _storeBatchFinishedAt = DateTime.MinValue;
            _pendingTabSwitch = null;
            BotInput.CancelPendingInputs();
            _craftCompleted = false;
            _craftStepsTaken = 0;
            _chiselUnavailable = false;
            _loggedZeroIiqDiag = false;
            _loggedExaltPriceSkip = false;
            _craftSearchedTabs.Clear();
            _craftLastSearchCategory = "";
            _portalWithdrawTriedTabs.Clear();
            _mapWithdrawTriedTabs.Clear();
            _regularTriedMapSubTabs.Clear();
            _loggedMapScanTabs.Clear();
            _bestMapTabSeen = null;
            _bestMapSubTabSeen = "";
            _bestMapTierSeen = 0;
            _activeMapSubTabKey = "";
            _atlasMapWithdrawTriedTabs.Clear();
            _atlasTriedMapSubTabs.Clear();
            _atlasScannedMapTiers.Clear();
            _atlasScannedUniqueMaps.Clear();
            _mapStashSubTabClickAttempts = 0;
            _atlasWithdrawClickAttempts = 0;
            _atlasCraftTargetAddr = 0;
            _atlasCraftSlotX = -1;
            _atlasCraftSlotY = -1;
            Status = "Cancelled";
        }

        /// <summary>
        /// Navigate to stash and open it — but don't deposit or withdraw anything.
        /// Returns Succeeded once the stash panel is open, Failed if unable to open.
        /// Used by StashIndexer to get the stash open before scanning.
        /// </summary>
        public StashResult TickOpenOnly(GameController gc, NavigationSystem nav)
        {
            if (gc.IngameState.IngameUi.StashElement?.IsVisible == true)
            {
                _phase = StashPhase.Idle;
                return StashResult.Succeeded;
            }

            if (_phase == StashPhase.Idle)
            {
                _phase = StashPhase.NavigateToStash;
                _phaseStartTime = DateTime.Now;
                _lastActionTime = DateTime.MinValue;
                // Clear all store/withdraw settings so nothing is deposited
                ItemFilter = _ => false;
                StoreTabName = null;
                WithdrawTabName = null;
                WithdrawFragmentPath = null;
                WithdrawCount = 0;
                WithdrawList.Clear();
                _withdrawListIndex = 0;
            }

            if (BotInput.IsBatchRunning || IsAsyncStashStepRunning)
                return StashResult.InProgress;

            if ((DateTime.Now - _phaseStartTime).TotalSeconds > BasePhaseTimeoutSeconds + ExtraLatencySec)
            {
                BotInput.CancelPendingInputs();
                _phase = StashPhase.Idle;
                return StashResult.Failed;
            }

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < ActionCooldownMs)
                return StashResult.InProgress;

            return _phase switch
            {
                StashPhase.NavigateToStash => TickNavigate(gc, nav),
                StashPhase.OpenStash => TickOpenStash(gc),
                _ => StashResult.InProgress,
            };
        }

        public StashResult Tick(GameController gc, NavigationSystem nav)
        {
            if (_phase == StashPhase.Idle)
                return StashResult.None;

            if (BotInput.IsBatchRunning || IsAsyncStashStepRunning)
            {
                // Actively transferring a large batch (e.g. 50+ Faustus chaos stacks) — don't false-timeout on 30s phase limit
                _phaseStartTime = DateTime.Now;
                bool activeTripTimedOut = _tripStartTime != DateTime.MinValue &&
                    (DateTime.Now - _tripStartTime).TotalSeconds > 120.0 + ExtraLatencySec;
                if (!activeTripTimedOut)
                    return StashResult.InProgress;
            }

            bool phaseTimedOut = (DateTime.Now - _phaseStartTime).TotalSeconds > BasePhaseTimeoutSeconds + ExtraLatencySec;
            bool tripTimedOut = _tripStartTime != DateTime.MinValue &&
                (DateTime.Now - _tripStartTime).TotalSeconds > 120.0 + ExtraLatencySec;
            if (phaseTimedOut || tripTimedOut)
            {
                nav.Stop(gc);
                BotInput.CancelPendingInputs();
                _craftStepRunning = false;
                _incubatorBatchRunning = false;
                _craftTask = null;
                _incubatorTask = null;
                Status = tripTimedOut
                    ? $"Stash trip hard timeout (120s) in phase: {_phase}"
                    : $"Timed out in phase: {_phase}";
                Log?.Invoke($"[Stash] {Status}");
                _phase = StashPhase.Idle;
                return StashResult.Failed;
            }

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < ActionCooldownMs)
                return StashResult.InProgress;

            return _phase switch
            {
                StashPhase.NavigateToStash => TickNavigate(gc, nav),
                StashPhase.OpenStash => TickOpenStash(gc),
                StashPhase.SwitchToWithdrawTab => TickSwitchTab(gc),
                StashPhase.WithdrawItems => TickWithdrawItems(gc),
                StashPhase.SwitchToCraftTab => TickSwitchTab(gc),
                StashPhase.CraftMap => TickCraftMap(gc),
                StashPhase.SwitchToStoreTab => TickSwitchTab(gc),
                StashPhase.StoreItems => TickStoreItems(gc),
                StashPhase.ApplyIncubators => TickApplyIncubators(gc),
                StashPhase.CloseStash => TickCloseStash(gc),
                _ => StashResult.InProgress
            };
        }

        private StashResult TickNavigate(GameController gc, NavigationSystem nav)
        {
            // Check if stash is already open
            if (gc.IngameState.IngameUi.StashElement?.IsVisible == true)
            {
                EnterFirstStashPhase(gc);
                Status = "Stash already open";
                return StashResult.InProgress;
            }

            // Close Atlas/Map Device panel if open so navigation isn't blocked by UI.
            // Try X close button (child 4) first (up to 2 attempts) so the selected map node isn't deselected;
            // if it doesn't close (e.g. G-Atlas or 800x600 layout shift), fall back to Escape / Space!
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible == true)
            {
                _atlasCloseAttempts++;
                var xButton = atlas.GetChildAtIndex(4);
                if (_atlasCloseAttempts <= 2 && xButton != null && xButton.IsVisible)
                {
                    BotInput.ClickLabel(gc, xButton.GetClientRect());
                    Status = $"Closing Atlas via X button ({_atlasCloseAttempts}/2)";
                }
                else if (_atlasCloseAttempts <= 4)
                {
                    BotInput.PressKey(Keys.Escape);
                    Status = $"Closing Atlas via Escape ({_atlasCloseAttempts})";
                }
                else
                {
                    BotInput.PressKey(Keys.Space);
                    Status = $"Closing Atlas via Space ({_atlasCloseAttempts})";
                }
                _lastActionTime = DateTime.Now;
                return StashResult.InProgress;
            }
            _atlasCloseAttempts = 0;

            var stash = FindStashEntity(gc);
            if (stash == null)
            {
                Status = "Stash not found";
                _phase = StashPhase.Idle;
                return StashResult.Failed;
            }

            // Distance check in grid units
            var playerGrid = gc.Player.GridPosNum;
            var stashGrid = stash.GridPosNum;
            var dist = Vector2.Distance(
                new Vector2(playerGrid.X, playerGrid.Y),
                new Vector2(stashGrid.X, stashGrid.Y));

            if (dist <= InteractRadius)
            {
                nav.Stop(gc);
                _phase = StashPhase.OpenStash;
                _phaseStartTime = DateTime.Now;
                Status = "Near stash — opening";
                return StashResult.InProgress;
            }

            if (!nav.IsNavigating)
            {
                var gridTarget = new Vector2(stashGrid.X, stashGrid.Y);
                if (!nav.NavigateTo(gc, gridTarget))
                {
                    // Hideout decorations create fake walls — direct walk toward stash
                    if (gc.Area.CurrentArea.IsHideout && BotInput.CanAct)
                    {
                        var screenPos = gc.IngameState.Camera.WorldToScreen(stash.BoundsCenterPosNum);
                        var windowRect = gc.Window.GetWindowRectangle();
                        var absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
                        if (BotInput.IsMovementActive && !BotInput.IsMovementSuspended)
                            BotInput.UpdateMovementCursor(absPos);
                        else
                            BotInput.StartMovement(absPos, nav.MoveKey);
                        Status = $"Direct walk to stash — no A* path (dist: {dist:F0})";
                        return StashResult.InProgress;
                    }

                    Status = "No path to stash";
                    _phase = StashPhase.Idle;
                    return StashResult.Failed;
                }
            }

            Status = $"Navigating to stash (dist: {dist:F0})";
            return StashResult.InProgress;
        }

        /// <summary>Decide what to do first once stash is open.</summary>
        private void EnterFirstStashPhase(GameController gc)
        {
            bool hasWithdrawWork = (WithdrawList.Count > 0 && (!string.IsNullOrEmpty(WithdrawTabName) || AtlasCraft != null))
                || (!string.IsNullOrEmpty(WithdrawTabName) && !string.IsNullOrEmpty(WithdrawFragmentPath) && WithdrawCount > 0);

            // If inventory is full (or nearly full) after a map, or before withdrawing 200 Chaos (10 slots),
            // dump loot/bought maps to the store tab FIRST so WithdrawItems never deadlocks on free slots.
            if (hasWithdrawWork && !_storeBeforeWithdrawDone && !string.IsNullOrEmpty(CurrentStoreTabName))
            {
                int freeCells = CountFreeInventoryCells(gc);
                bool withdrawingChaos = WithdrawList.Any(w =>
                    w.PathSubstring.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase));
                int minFreeNeeded = withdrawingChaos ? 18 : 6;
                if (freeCells < minFreeNeeded)
                {
                    _storeBeforeWithdrawDone = true;
                    _returnToWithdrawAfterStore = true;
                    Log?.Invoke($"[Stash] Inventory nearly full ({freeCells} free cells < {minFreeNeeded}) — storing loot to '{CurrentStoreTabName}' before withdrawing");
                    EnterStorePhase(gc);
                    return;
                }
            }

            // Multi-item path takes precedence — wave farming withdraws scarabs +
            // portal scrolls + maybe maps in one stash trip.
            if (WithdrawList.Count > 0 && (!string.IsNullOrEmpty(WithdrawTabName) || AtlasCraft != null))
            {
                if (!string.IsNullOrEmpty(WithdrawTabName))
                {
                    _pendingTabSwitch = WithdrawTabName;
                    _afterTabSwitch = StashPhase.WithdrawItems;
                    _phase = StashPhase.SwitchToWithdrawTab;
                    _phaseStartTime = DateTime.Now;
                    _withdrawListIndex = 0;
                    _withdrawsRemaining = WithdrawList[0].Count;
                    Status = $"Switching to {WithdrawTabName} tab for {WithdrawList.Count} items";
                    return;
                }
                else
                {
                    _phase = StashPhase.WithdrawItems;
                    _phaseStartTime = DateTime.Now;
                    _withdrawListIndex = 0;
                    _withdrawsRemaining = WithdrawList[0].Count;
                    Status = $"Checking stash tabs for {WithdrawList.Count} items";
                    return;
                }
            }

            // Single-item path — Boss/Sim fragment withdrawal.
            if (!string.IsNullOrEmpty(WithdrawTabName) && !string.IsNullOrEmpty(WithdrawFragmentPath) && WithdrawCount > 0)
            {
                _pendingTabSwitch = WithdrawTabName;
                _afterTabSwitch = StashPhase.WithdrawItems;

                _phase = StashPhase.SwitchToWithdrawTab;
                _phaseStartTime = DateTime.Now;
                _withdrawsRemaining = WithdrawCount;
                Status = $"Switching to {WithdrawTabName} tab for fragments";
                return;
            }

            EnterCraftOrStorePhase(gc);
        }

        private void EnterCraftOrStorePhase(GameController gc)
        {
            if (CraftMaps && !_craftCompleted)
            {
                bool needsCraft = AtlasCraft != null
                    ? NeedsAtlasMapCrafting(gc, AtlasCraft)
                    : NeedsMapCrafting(gc, DangerousMapModsCsv, MinMapQuantity, UseChisels, UseVaalOrbs, AllowUnidentifiedCorrupted,
                        useExaltedOrbs: UseExaltedOrbs && IsExaltAllowedByPrice(MaxExaltPriceChaos, CurrentExaltPriceChaos),
                        preserveExistingMods: PreserveExistingMapMods,
                        requireDeliriumMirror: RequireDeliriumMirror);
                if (needsCraft)
                {
                    _phase = StashPhase.CraftMap;
                    _phaseStartTime = DateTime.Now;
                    _lastActionTime = DateTime.MinValue;
                    Status = AtlasCraft != null
                        ? $"Atlas craft: {AtlasCraft.TargetMapName} (T{AtlasCraft.TargetNodeBaseTier})"
                        : "Checking/crafting map before run";
                    return;
                }
                if (AtlasCraft != null && LastAtlasCraftOutcome == AtlasCraftOutcome.None)
                {
                    var existing = FindBestAtlasInventoryMap(gc, AtlasCraft, requireNotBricked: true);
                    if (existing != null)
                    {
                        LastAtlasCraftOutcome = AtlasCraftOutcome.Ready;
                        LastAtlasCraftReason = "Inventory map already meets Atlas bonus";
                    }
                    else
                    {
                        LastAtlasCraftOutcome = AtlasCraftOutcome.NoSuitableMap;
                        LastAtlasCraftReason = $"No suitable inventory map for {AtlasCraft.TargetMapName}";
                    }
                }
            }
            EnterStorePhase(gc);
        }

        private void EnterStorePhase(GameController gc)
        {
            _storeTabBatchCount = 0;
            _storePrevRemaining = -1;
            _storeBatchFinishedAt = DateTime.MinValue;

            // Switch to current store tab in queue if configured and not already on it
            var targetStoreTab = CurrentStoreTabName;
            if (!string.IsNullOrEmpty(targetStoreTab))
            {
                var stash = gc.IngameState?.IngameUi?.StashElement;
                var names = stash?.Inventories?.Select(inv => inv?.TabName ?? "").ToList();
                var currentIdx = stash?.IndexVisibleStash ?? -1;

                // If primary tab doesn't exist, try advancing to a valid backup tab
                if (names != null && !names.Any(n => n.Equals(targetStoreTab, StringComparison.OrdinalIgnoreCase)))
                {
                    if (TryAdvanceStoreTab(gc, $"Dump tab '{targetStoreTab}' not found"))
                        return;
                }
                else if (names != null && currentIdx >= 0 && currentIdx < names.Count
                    && !names[currentIdx].Equals(targetStoreTab, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingTabSwitch = targetStoreTab;
                    _afterTabSwitch = StashPhase.StoreItems;
                    _phase = StashPhase.SwitchToStoreTab;
                    _phaseStartTime = DateTime.Now;
                    Status = $"Switching to {targetStoreTab} tab for storing";
                    return;
                }
            }

            _phase = StashPhase.StoreItems;
            _phaseStartTime = DateTime.Now;
            Status = "Storing items";
        }

        /// <summary>
        /// Advance to the next existing tab in _storeTabQueue when the current dump tab
        /// fills up or is missing. Returns true if a tab switch was queued.
        /// </summary>
        private bool TryAdvanceStoreTab(GameController gc, string reason)
        {
            var stash = gc.IngameState?.IngameUi?.StashElement;
            var names = stash?.Inventories?.Select(inv => inv?.TabName ?? "").ToList();

            while (_storeTabIndex + 1 < _storeTabQueue.Count)
            {
                _storeTabIndex++;
                var nextTab = _storeTabQueue[_storeTabIndex];
                if (names != null && !names.Any(n => n.Equals(nextTab, StringComparison.OrdinalIgnoreCase)))
                {
                    Log?.Invoke($"[Stash] Skipping missing backup dump tab '{nextTab}'");
                    continue;
                }

                _storeTabBatchCount = 0;
                _storePrevRemaining = -1;
                _storeBatchFinishedAt = DateTime.MinValue;
                _pendingTabSwitch = nextTab;
                _afterTabSwitch = StashPhase.StoreItems;
                _phase = StashPhase.SwitchToStoreTab;
                _phaseStartTime = DateTime.Now;
                Log?.Invoke($"[Stash] {reason} — switching to backup dump tab '{nextTab}'");
                Status = $"Dump tab full — switching to '{nextTab}'";
                return true;
            }

            return false;
        }

        private StashResult TickOpenStash(GameController gc)
        {
            if (gc.IngameState.IngameUi.StashElement?.IsVisible == true)
            {
                EnterFirstStashPhase(gc);
                return StashResult.InProgress;
            }

            // Close any stray open UI panel (e.g. Inventory or Map Device) that could
            // block clicks on the Stash entity in Hideout.
            var ui = gc.IngameState.IngameUi;
            if (ui.MarketSearchPanel?.IsVisible == true
                || ui.PurchaseWindow?.IsVisible == true
                || ui.CurrencyExchangePanel?.IsVisible == true
                || ui.NpcDialog?.IsVisible == true)
            {
                if (BotInput.PressKey(Keys.Escape))
                {
                    _lastActionTime = DateTime.Now;
                    Status = "Closing Market/Faustus panel before opening stash";
                }
                return StashResult.InProgress;
            }
            if (ui.InventoryPanel?.IsVisible == true || ui.MapDeviceWindow?.IsVisible == true)
            {
                if (BotInput.PressKey(Keys.Space))
                {
                    _lastActionTime = DateTime.Now;
                    Status = "Closing panels before opening stash";
                }
                return StashResult.InProgress;
            }

            var stash = FindStashEntity(gc);
            if (stash == null)
            {
                Status = "Stash entity gone";
                _phase = StashPhase.Idle;
                return StashResult.Failed;
            }

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < 650)
                return StashResult.InProgress;

            if (!BotInput.ClickEntity(gc, stash))
            {
                Status = "Stash off screen or gate blocked";
                return StashResult.InProgress;
            }
            _lastActionTime = DateTime.Now;
            Status = "Clicking stash";
            return StashResult.InProgress;
        }

        private const float TabSwitchSettleMs = 280f;

        /// <summary>
        /// Tolerate brief 1-5 frame StashElement.IsVisible flickers right after opening stash
        /// or switching tabs in PoE 3.30 before concluding the stash was actually closed.
        /// </summary>
        private bool IsStashPersistentlyClosed(GameController gc, float graceSeconds = 0.9f)
        {
            if (gc.IngameState.IngameUi.StashElement?.IsVisible == true)
            {
                _stashClosedSince = DateTime.MinValue;
                return false;
            }
            if (_stashClosedSince == DateTime.MinValue)
                _stashClosedSince = DateTime.Now;
            return (DateTime.Now - _stashClosedSince).TotalSeconds >= graceSeconds;
        }

        private StashResult TickSwitchTab(GameController gc)
        {
            var stashEl = gc.IngameState.IngameUi.StashElement;
            if (stashEl?.IsVisible != true)
            {
                if (IsStashPersistentlyClosed(gc))
                {
                    Log?.Invoke($"[Stash] Stash closed during tab switch (pending='{_pendingTabSwitch}')");
                    Status = "Stash closed during tab switch";
                    _phase = StashPhase.Idle;
                    return StashResult.Failed;
                }
                Status = $"Waiting for stash UI settle ({_pendingTabSwitch})";
                return StashResult.InProgress;
            }
            _stashClosedSince = DateTime.MinValue;

            if (string.IsNullOrEmpty(_pendingTabSwitch))
            {
                _phase = _afterTabSwitch;
                _phaseStartTime = DateTime.Now;
                return StashResult.InProgress;
            }

            // Find target tab index by name
            var names = stashEl.Inventories?.Select(inv => inv?.TabName ?? "").ToList();
            int targetIdx = -1;
            if (names != null)
            {
                for (int i = 0; i < names.Count; i++)
                {
                    if (names[i].Equals(_pendingTabSwitch, StringComparison.OrdinalIgnoreCase))
                    {
                        targetIdx = i;
                        break;
                    }
                }
            }

            if (names == null || targetIdx < 0)
            {
                if (_phase == StashPhase.SwitchToStoreTab &&
                    TryAdvanceStoreTab(gc, $"Dump tab '{_pendingTabSwitch}' not found"))
                {
                    return StashResult.InProgress;
                }

                Status = $"Tab '{_pendingTabSwitch}' not found";
                _phase = StashPhase.Idle;
                return StashResult.Failed;
            }

            var currentIdx = stashEl.IndexVisibleStash;

            // Already on the right tab? Wait brief settle after last arrow key so buffered keypresses cannot overshoot!
            if (currentIdx == targetIdx)
            {
                if ((DateTime.Now - _lastActionTime).TotalMilliseconds < 220)
                {
                    Status = $"Settling on tab '{names[targetIdx]}'";
                    return StashResult.InProgress;
                }
                _pendingTabSwitch = null;
                _phase = _afterTabSwitch;
                _phaseStartTime = DateTime.Now;
                Status = $"On tab '{names[targetIdx]}'";
                return StashResult.InProgress;
            }

            // Tab switch timeout
            if ((DateTime.Now - _phaseStartTime).TotalSeconds > 15)
            {
                Status = $"Tab switch timeout — wanted '{_pendingTabSwitch}' (on {currentIdx})";
                _phase = StashPhase.Idle;
                return StashResult.Failed;
            }

            // Settle delay after each arrow press
            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < TabSwitchSettleMs)
                return StashResult.InProgress;

            // Press left or right arrow to move toward target tab — guarantee OS Ctrl is NOT held so we never jump to first/last tab!
            if (!BotInput.CanAct) return StashResult.InProgress;
            BotInput.ReleaseStuckOsModifiers();

            var key = currentIdx < targetIdx ? Keys.Right : Keys.Left;
            BotInput.PressKey(key);
            _lastActionTime = DateTime.Now;
            var delta = targetIdx - currentIdx;
            Status = $"Switching tab → '{_pendingTabSwitch}' ({Math.Abs(delta)} away)";
            return StashResult.InProgress;
        }

        private StashResult TickWithdrawItems(GameController gc)
        {
            var stashEl = gc.IngameState.IngameUi.StashElement;
            if (stashEl?.IsVisible != true)
            {
                if (IsStashPersistentlyClosed(gc))
                {
                    Log?.Invoke("[Stash] Stash closed during withdraw");
                    Status = "Stash closed during withdraw";
                    _phase = StashPhase.Idle;
                    return StashResult.Failed;
                }
                return StashResult.InProgress;
            }
            _stashClosedSince = DateTime.MinValue;

            // Wait for any in-flight batch to complete before evaluating again.
            // The batch holds Ctrl down across all clicks; we don't want to start a
            // second batch while one is mid-flight or it'll race with Ctrl release.
            if (BotInput.IsBatchRunning)
                return StashResult.InProgress;

            // Resolve the current target — either WithdrawList[index] (multi-item)
            // or the legacy single-item path. The two are mutually exclusive at Start().
            string? currentPath;
            int wantTotal;
            if (WithdrawList.Count > 0)
            {
                if (_withdrawListIndex >= WithdrawList.Count)
                {
                    EnterCraftOrStorePhase(gc);
                    return StashResult.InProgress;
                }
                currentPath = WithdrawList[_withdrawListIndex].PathSubstring;
                wantTotal   = WithdrawList[_withdrawListIndex].Count;
            }
            else
            {
                currentPath = WithdrawFragmentPath;
                wantTotal   = WithdrawCount;
            }

            if (wantTotal <= 0 || string.IsNullOrEmpty(currentPath))
            {
                AdvanceOrFinishWithdraw(gc);
                return StashResult.InProgress;
            }

            // Inventory-aware stopping — bail when we have enough. Handles BOTH
            // stackable items (one ctrl+click transfers the whole stack) and
            // non-stackable items (one ctrl+click per slot).
            bool isMapWithdraw = currentPath.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase);
            int haveInInv = CountInventoryItems(gc, currentPath);

            // Settle window after each batch — gives the UI time to update so
            // CountInventoryItems reflects the just-transferred items before we
            // launch another batch.
            if (BotInput.IsBatchRunning || IsAsyncStashStepRunning)
                return StashResult.InProgress;

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < ActionCooldownMs)
                return StashResult.InProgress;

            var windowRect = gc.Window.GetWindowRectangle();

            if (isMapWithdraw && AtlasCraft != null)
                return TickWithdrawAtlasMap(gc, stashEl, AtlasCraft, windowRect);

            var items = stashEl.VisibleStash?.VisibleInventoryItems;
            if (items == null)
            {
                // When already on the target tab, PoE may take a few frames after opening the stash
                // to populate VisibleInventoryItems — wait up to 1.0s before skipping this withdraw entry.
                if ((DateTime.Now - _phaseStartTime).TotalMilliseconds < 1000)
                {
                    Status = "Waiting for withdraw tab items to load...";
                    return StashResult.InProgress;
                }
                Status = "No items visible in withdraw tab";
                AdvanceOrFinishWithdraw(gc);
                return StashResult.InProgress;
            }

            if (isMapWithdraw)
            {
                int activeMinTier = _mapTierFallbackActive ? Math.Max(1, FallbackMinMapTier) : MinMapTier;
                var visibleStash = stashEl.VisibleStash;
                bool isNestedMapStash = visibleStash != null &&
                    (visibleStash.InvType == InventoryType.MapStash || visibleStash.IsNestedInventory);
                string? curMapTab = GetCurrentStashTabName(gc);
                if (!string.IsNullOrEmpty(curMapTab))
                    _mapWithdrawTriedTabs.Add(curMapTab);

                // Collect all usable maps in stash with their tier and rarity so we ALWAYS
                // pick the HIGHEST-TIER map first (T16 > T15 > T14), NEVER withdrawing bricked corrupted maps
                // (e.g., T17, dangerous mods like Elemental Reflect, non-Rare corrupted, or disallowed unid).
                var modChecker = new MapModChecker(DangerousMapModsCsv);
                var candidates = new List<(ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem Item, int Tier, int RarityScore, bool Safe)>();
                int rawMaps = 0, skippedLow = 0, skippedHigh = 0, skippedUnusable = 0, skippedCorrupted = 0, skippedUnsafe = 0;
                foreach (var item in items)
                {
                    var entity = item.Entity;
                    if (entity?.Path?.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) != true) continue;
                    rawMaps++;
                    if (!IsUsableMap(entity, AllowUnidentifiedCorrupted)) { skippedUnusable++; continue; }
                    int tier = GetMapTier(entity);
                    if (activeMinTier > 0 && tier < activeMinTier) { skippedLow++; continue; }
                    if (tier > 16) { skippedHigh++; continue; }

                    bool corrupted = IsCorruptedItem(entity);
                    bool hasMods = entity!.TryGetComponent<Mods>(out var m);
                    bool identified = hasMods && m!.Identified;
                    var rarity = hasMods ? m!.ItemRarity : ItemRarity.Normal;
                    bool safe = !identified || modChecker.IsSafe(entity);

                    bool hasMirror = MapModChecker.HasDeliriumMirrorMod(entity);
                    if (RequireDeliriumMirror)
                    {
                        if (corrupted || MapModChecker.IsMirroredMap(entity) || MapModChecker.HasMapInfluence(entity) || MapModChecker.IsDeliriousMap(entity))
                        { skippedUnusable++; continue; }

                        if (PreserveExistingMapMods)
                        {
                            if (!identified || rarity != ItemRarity.Rare) { skippedCorrupted++; continue; }
                            if (!safe) { skippedUnsafe++; continue; }
                            if (!hasMirror) { skippedUnusable++; continue; }
                        }
                    }

                    if (corrupted)
                    {
                        if (!identified)
                        {
                            if (!AllowUnidentifiedCorrupted) { skippedCorrupted++; continue; }
                        }
                        else if (rarity != ItemRarity.Rare)
                        {
                            skippedCorrupted++;
                            continue;
                        }
                        else if (!safe)
                        {
                            skippedUnsafe++;
                            continue;
                        }
                    }

                    int rarityScore = (corrupted, rarity) switch
                    {
                        (true, _) => 4, // Ready safe corrupted map (no Vaal/Chaos needed!)
                        (false, ItemRarity.Rare) => (RequireDeliriumMirror && hasMirror && safe) ? 5 : (safe ? 3 : 1),
                        (false, ItemRarity.Magic) => 2,
                        _ => 0,
                    };
                    candidates.Add((item, tier, rarityScore, safe));
                }

                // Highest tier first, then already-ready safe corrupted > safe Rare > Magic > Normal
                candidates.Sort((a, b) =>
                {
                    int cmp = b.Tier.CompareTo(a.Tier);
                    if (cmp != 0) return cmp;
                    return b.RarityScore.CompareTo(a.RarityScore);
                });

                int bestStashTier = candidates.Count > 0 ? candidates[0].Tier : 0;
                string scanKey = $"{curMapTab}|{(_activeMapSubTabKey.Length > 0 ? _activeMapSubTabKey : "main")}";
                if (rawMaps > 0 && _loggedMapScanTabs.Add(scanKey))
                {
                    Log?.Invoke($"[Stash] MapScan '{scanKey}' (T{activeMinTier}+): raw={rawMaps}, ok={candidates.Count}(best=T{bestStashTier}), low={skippedLow}, high={skippedHigh}, unusable={skippedUnusable}, corr={skippedCorrupted}, unsafe={skippedUnsafe}");
                }

                if (bestStashTier > _bestMapTierSeen && !string.IsNullOrEmpty(curMapTab))
                {
                    _bestMapTierSeen = bestStashTier;
                    _bestMapTabSeen = curMapTab;
                    _bestMapSubTabSeen = isNestedMapStash ? _activeMapSubTabKey : "";
                }

                var invMapsNow = GetUsableInventoryMaps(gc);
                var usableInvMaps = invMapsNow.Where(x =>
                {
                    if (activeMinTier > 0 && x.Tier < activeMinTier) return false;
                    if (x.Tier > 16) return false;
                    if (IsCorruptedItem(x.Entity))
                        return !RequireDeliriumMirror && IsReadyCorruptedMap(x.Entity, x.Tier, DangerousMapModsCsv, AllowUnidentifiedCorrupted);
                    if (RequireDeliriumMirror)
                    {
                        if (MapModChecker.IsMirroredMap(x.Entity) || MapModChecker.HasMapInfluence(x.Entity) || MapModChecker.IsDeliriousMap(x.Entity))
                            return false;
                        if (PreserveExistingMapMods)
                        {
                            if (!x.Entity.TryGetComponent<Mods>(out var im) || !im.Identified || im.ItemRarity != ItemRarity.Rare)
                                return false;
                            if (!modChecker.IsSafe(x.Entity) || !MapModChecker.HasDeliriumMirrorMod(x.Entity))
                                return false;
                        }
                    }
                    return true;
                }).ToList();
                int haveQualifiedMaps = usableInvMaps.Count;
                int bestInvTier = usableInvMaps.Count > 0 ? usableInvMaps.Max(x => x.Tier) : 0;

                // If we don't yet have a T16 candidate and need a map, check Map Stash sub-tabs (T16 -> T15 -> T14)
                // and ALL remaining stash tabs so T16 always wins over T15/T14 across every tab.
                bool needBetterMap = haveQualifiedMaps < wantTotal || (wantTotal == 1 && bestInvTier <= 5);
                if (needBetterMap && bestStashTier < 16)
                {
                    // First, if this is a Map Stash tab (nested sub-tabs), click the highest untried tier sub-tab (16 -> 15 -> 14)
                    if (isNestedMapStash && visibleStash != null &&
                        TryClickRegularMapStashSubTab(gc, visibleStash, activeMinTier, windowRect))
                    {
                        return StashResult.InProgress;
                    }

                    string? nextMapTab = null;
                    var allTabs = gc.IngameState?.ServerData?.PlayerStashTabs;
                    if (allTabs != null)
                    {
                        // 1. Prefer StoreTabName (dump tab) where looted maps land
                        if (!string.IsNullOrEmpty(StoreTabName) && !_mapWithdrawTriedTabs.Contains(StoreTabName) &&
                            allTabs.Any(t => string.Equals(t?.Name, StoreTabName, StringComparison.OrdinalIgnoreCase)))
                        {
                            nextMapTab = StoreTabName;
                        }
                        // 2. Otherwise check every remaining stash tab (Map tab, numbered tabs, etc.)
                        if (nextMapTab == null)
                        {
                            foreach (var t in allTabs)
                            {
                                var tn = t?.Name;
                                if (string.IsNullOrEmpty(tn) || _mapWithdrawTriedTabs.Contains(tn)) continue;
                                nextMapTab = tn;
                                break;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(nextMapTab))
                    {
                        _mapWithdrawTriedTabs.Add(nextMapTab);
                        _regularTriedMapSubTabs.Clear();
                        _activeMapSubTabKey = "";
                        _mapStashSubTabClickAttempts = 0;
                        _mapWithdrawAttempts = 0;
                        _pendingTabSwitch = nextMapTab;
                        _afterTabSwitch = StashPhase.WithdrawItems;
                        _phase = StashPhase.SwitchToWithdrawTab;
                        _phaseStartTime = DateTime.Now;
                        string why = bestStashTier > 0 ? $"only T{bestStashTier}" : $"no T{activeMinTier}+";
                        Log?.Invoke($"[Stash] MapScan '{curMapTab}': {why} — checking tab '{nextMapTab}' (priority T16)");
                        Status = $"Checking tab '{nextMapTab}' for T16 maps";
                        return StashResult.InProgress;
                    }

                    // All stash tabs exhausted! If we saw a usable T15/T14/T16 in another tab earlier, switch back to it (capped at 3 tries!).
                    if (candidates.Count == 0 && _bestMapTierSeen >= activeMinTier && !string.IsNullOrEmpty(_bestMapTabSeen) && _mapReturnToBestCount < 3)
                    {
                        if (!string.Equals(curMapTab, _bestMapTabSeen, StringComparison.OrdinalIgnoreCase))
                        {
                            _mapReturnToBestCount++;
                            _regularTriedMapSubTabs.Clear();
                            _activeMapSubTabKey = "";
                            _mapStashSubTabClickAttempts = 0;
                            _pendingTabSwitch = _bestMapTabSeen;
                            _afterTabSwitch = StashPhase.WithdrawItems;
                            _phase = StashPhase.SwitchToWithdrawTab;
                            _phaseStartTime = DateTime.Now;
                            Log?.Invoke($"[Stash] Returning to '{_bestMapTabSeen}' for T{_bestMapTierSeen} ({_mapReturnToBestCount}/3, cur='{curMapTab}')");
                            Status = $"Returning to '{_bestMapTabSeen}' for T{_bestMapTierSeen} map";
                            return StashResult.InProgress;
                        }
                        if (isNestedMapStash && !string.IsNullOrEmpty(_bestMapSubTabSeen) &&
                            !string.Equals(_activeMapSubTabKey, _bestMapSubTabSeen, StringComparison.OrdinalIgnoreCase) &&
                            visibleStash != null &&
                            TryClickSpecificMapStashSubTab(visibleStash, _bestMapSubTabSeen, windowRect))
                        {
                            return StashResult.InProgress;
                        }
                    }

                    // All stash tabs exhausted with 0 usable maps >= MinMapTier:
                    if (candidates.Count == 0 && _bestMapTierSeen == 0)
                    {
                        int floorTier = Math.Max(1, FallbackMinMapTier);
                        if (!_mapTierFallbackActive && MinMapTier > floorTier && haveQualifiedMaps < wantTotal)
                        {
                            UsedMapTierFallback = true;
                            if (!AllowMapTierFallback)
                            {
                                _mapWithdrawAttempts = 0;
                                Log?.Invoke($"[Stash] 0 usable T{MinMapTier}+ maps across all tabs — skipping tier fallback (Market auto-buy T16)");
                                Status = $"No T{MinMapTier}+ maps left — deferring to Market auto-buy";
                                AdvanceOrFinishWithdraw(gc);
                                return StashResult.InProgress;
                            }
                            _mapTierFallbackActive = true;
                            _mapWithdrawTriedTabs.Clear();
                            _regularTriedMapSubTabs.Clear();
                            _loggedMapScanTabs.Clear();
                            _bestMapTabSeen = null;
                            _bestMapSubTabSeen = "";
                            _bestMapTierSeen = 0;
                            _activeMapSubTabKey = "";
                            _mapWithdrawAttempts = 0;
                            Log?.Invoke($"[Stash] 0 usable T{MinMapTier}+ maps across all tabs — falling back to highest available tier (T{floorTier}+) to sustain maps");
                            Status = $"No T{MinMapTier}+ maps left — checking for highest available tier";
                            return StashResult.InProgress;
                        }
                    }
                }

                // If we already hold a qualifying map in inventory, check if stash has a STRICTLY HIGHER tier map.
                // Guard against deadlock when dump/stash tabs are full: never loop returning a T14 into a full tab!
                if (haveQualifiedMaps >= wantTotal)
                {
                    if (wantTotal == 1 && bestStashTier > 0 && !AllDumpTabsFull && _mapUpgradeReturnAttempts < 1)
                    {
                        if (bestStashTier > bestInvTier && usableInvMaps.Count > 0)
                        {
                            _mapUpgradeReturnAttempts++;
                            var returnItems = new List<(Vector2 FromAbs, int SizeX, int SizeY)>();
                            foreach (var invMap in invMapsNow)
                            {
                                var r = invMap.Slot.GetClientRect();
                                returnItems.Add((new Vector2(windowRect.X + r.Center.X, windowRect.Y + r.Center.Y),
                                    Math.Max(1, invMap.Slot.SizeX), Math.Max(1, invMap.Slot.SizeY)));
                            }
                            Log?.Invoke($"[Stash] Upgrading map in inventory: returning T{bestInvTier} to tab for T{bestStashTier}");
                            Status = $"Swapping T{bestInvTier} map for higher-tier T{bestStashTier}";
                            DispatchStoreItems(gc, windowRect, returnItems, null);
                            _lastActionTime = DateTime.Now.AddMilliseconds(450);
                            return StashResult.InProgress;
                        }
                    }

                    _mapWithdrawAttempts = 0;
                    _mapUpgradeReturnAttempts = 0;
                    AdvanceOrFinishWithdraw(gc);
                    return StashResult.InProgress;
                }

                // If inventory holds rejected low-tier maps (< activeMinTier), store them once (skip if stash is full)
                if (activeMinTier > 0 && invMapsNow.Count > haveQualifiedMaps && !AllDumpTabsFull && _lowMapReturnAttempts < 1)
                {
                    var lowMaps = invMapsNow.Where(m => m.Tier < activeMinTier).ToList();
                    if (lowMaps.Count > 0)
                    {
                        _lowMapReturnAttempts++;
                        var returnLow = lowMaps.Select(m =>
                        {
                            var r = m.Slot.GetClientRect();
                            return (new Vector2(windowRect.X + r.Center.X, windowRect.Y + r.Center.Y),
                                Math.Max(1, m.Slot.SizeX), Math.Max(1, m.Slot.SizeY));
                        }).ToList();
                        Log?.Invoke($"[Stash] Returning {lowMaps.Count} low-tier map(s) (< T{activeMinTier}) to stash");
                        Status = $"Storing low-tier maps (< T{activeMinTier})";
                        DispatchStoreItems(gc, windowRect, returnLow, null);
                        _lastActionTime = DateTime.Now.AddMilliseconds(450);
                        return StashResult.InProgress;
                    }
                }

                // Guard against a stray held item or active UseItem cursor blocking Ctrl-Click withdrawal
                try
                {
                    var cur = gc.IngameState?.IngameUi?.Cursor;
                    if (cur != null && (cur.ChildCount > 0 || cur.Action != MouseActionType.Free))
                    {
                        if (cur.ChildCount == 0)
                        {
                            Log?.Invoke($"[Stash] Canceling stray cursor mode ({cur.Action}) before withdrawing map");
                            BotInput.RightClick(new Vector2(windowRect.X + windowRect.Width * 0.5f, windowRect.Y + windowRect.Height * 0.5f));
                        }
                        else if (TryBuildInventoryDropMoves(gc, windowRect,
                            new List<(Vector2, int, int)> { (Vector2.Zero, 1, 1) }, out var freeSlot) && freeSlot.Count > 0)
                        {
                            Log?.Invoke($"[Stash] Releasing held cursor item ({cur.ChildCount}) into free inventory cell before withdrawing map");
                            BotInput.Click(freeSlot[0].To);
                        }
                        else
                        {
                            Log?.Invoke($"[Stash] Cursor holding item ({cur.ChildCount}) with 0 free inventory cells — clicking stash center to release");
                            var stashRect = gc.IngameState?.IngameUi?.StashElement?.GetClientRect() ?? SharpDX.RectangleF.Empty;
                            if (stashRect.Width > 50 && stashRect.Height > 50)
                                BotInput.Click(new Vector2(windowRect.X + stashRect.Center.X, windowRect.Y + stashRect.Center.Y));
                        }
                        _lastActionTime = DateTime.Now.AddMilliseconds(350);
                        return StashResult.InProgress;
                    }
                }
                catch { }

                // If map withdrawal is stuck after 3 tries and we haven't dumped loot yet, store loot FIRST
                if (_mapWithdrawAttempts >= 3 && !_storeBeforeWithdrawDone && !string.IsNullOrEmpty(CurrentStoreTabName))
                {
                    int freeCells = CountFreeInventoryCells(gc);
                    Log?.Invoke($"[Stash] Map withdraw stuck after {_mapWithdrawAttempts} tries (freeCells={freeCells}) — storing loot to '{CurrentStoreTabName}' first");
                    _mapWithdrawAttempts = 0;
                    _storeBeforeWithdrawDone = true;
                    _returnToWithdrawAfterStore = true;
                    EnterStorePhase(gc);
                    return StashResult.InProgress;
                }

                // Cap retries so we never hammer one slot 39 times until the 30s phase timeout
                if (_mapWithdrawAttempts >= 6)
                {
                    int freeCells = CountFreeInventoryCells(gc);
                    var cur = gc.IngameState?.IngameUi?.Cursor;
                    Log?.Invoke($"[Stash] Map withdraw stalled after {_mapWithdrawAttempts} tries (freeCells={freeCells}, cursor={cur?.Action}/{cur?.ChildCount}, usable={candidates.Count}) — advancing");
                    _mapWithdrawAttempts = 0;
                    AdvanceOrFinishWithdraw(gc);
                    return StashResult.InProgress;
                }

                int mapDeficit = Math.Max(0, wantTotal - haveQualifiedMaps);
                var mapItems = new List<(Vector2 FromAbs, int SizeX, int SizeY)>();
                var pickedTiers = new List<int>();
                int startIdx = (_mapWithdrawAttempts > 0 && candidates.Count > 1)
                    ? (_mapWithdrawAttempts % candidates.Count)
                    : 0;
                for (int offset = 0; offset < candidates.Count && mapItems.Count < mapDeficit; offset++)
                {
                    int idx = (startIdx + offset) % candidates.Count;
                    var rect = candidates[idx].Item.GetClientRect();
                    if (rect.Width < 2f || rect.Height < 2f) continue;
                    mapItems.Add((new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y), 1, 1));
                    pickedTiers.Add(candidates[idx].Tier);
                }

                if (mapItems.Count == 0)
                {
                    Status = $"No usable maps in tab ({haveInInv}/{wantTotal} have) — skipping";
                    _mapWithdrawAttempts = 0;
                    AdvanceOrFinishWithdraw(gc);
                    return StashResult.InProgress;
                }

                _mapWithdrawAttempts++;
                Log?.Invoke($"[Stash] Withdrawing highest-tier map (#{_mapWithdrawAttempts}): T{string.Join(",T", pickedTiers)} (of {candidates.Count} usable in tab, freeCells={CountFreeInventoryCells(gc)}, pos={mapItems[0].FromAbs.X:F0},{mapItems[0].FromAbs.Y:F0})");
                Status = $"Withdrawing highest-tier map (T{pickedTiers[0]})";
                DispatchWithdrawItems(gc, windowRect, mapItems);
                // Give PoE server extra time (~1s total) to move the map into inventory before retrying
                _lastActionTime = DateTime.Now.AddMilliseconds(550);
                return StashResult.InProgress;
            }

            if (haveInInv >= wantTotal)
            {
                AdvanceOrFinishWithdraw(gc);
                return StashResult.InProgress;
            }

            int deficit = Math.Max(0, wantTotal - haveInInv);
            var withdrawItems = new List<(Vector2 FromAbs, int SizeX, int SizeY)>();
            int pickedUnits = 0;
            bool isCurrencyWithdraw = currentPath.Contains("Currency", StringComparison.OrdinalIgnoreCase);
            bool isCurrencyTab = stashEl.VisibleStash?.InvType == InventoryType.CurrencyStash;
            int maxStackPerClick = currentPath.Contains("CurrencyIdentification", StringComparison.OrdinalIgnoreCase) ||
                                   currentPath.Contains("CurrencyPortal", StringComparison.OrdinalIgnoreCase) ? 40
                                 : currentPath.Contains("CurrencyConvertToNormal", StringComparison.OrdinalIgnoreCase) ? 30
                                 : currentPath.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase) ? 20
                                 : 10;
            foreach (var item in items)
            {
                if (pickedUnits >= deficit)
                    break;
                var entity = item.Entity;
                if (entity?.Path == null) continue;
                // CRITICAL: never match currency Shards (Alchemy Shard, Scroll Fragment) when withdrawing whole orbs!
                if (isCurrencyWithdraw &&
                    !currentPath.Contains("Shard", StringComparison.OrdinalIgnoreCase) &&
                    entity.Path.Contains("Shard", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!entity.Path.Contains(currentPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                int sx = 1, sy = 1;
                if (entity.TryGetComponent<Base>(out var b))
                {
                    sx = Math.Max(1, (int)b.ItemCellsSizeX);
                    sy = Math.Max(1, (int)b.ItemCellsSizeY);
                }
                int slotUnits = 1;
                if (entity.TryGetComponent<Stack>(out var st) && st.Size > 0)
                    slotUnits = st.Size;
                var rect = item.GetClientRect();
                var slotAbs = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                // In a Currency Stash Tab, one slot can hold e.g. 500 Alchemy Orbs, but each Ctrl+Click
                // only moves one stack (10 Alchemy / 30 Scouring / 40 Scrolls / 20 Chaos). Queue enough
                // clicks on the slot to cover the full deficit in one batch!
                int clicksNeeded = (isCurrencyTab && slotUnits > maxStackPerClick)
                    ? Math.Clamp((int)Math.Ceiling((double)Math.Min(deficit - pickedUnits, slotUnits) / maxStackPerClick), 1, 4)
                    : 1;
                for (int c = 0; c < clicksNeeded && pickedUnits < deficit; c++)
                {
                    withdrawItems.Add((slotAbs, sx, sy));
                    pickedUnits += isCurrencyTab ? Math.Min(slotUnits, maxStackPerClick) : slotUnits;
                }
            }

            if (withdrawItems.Count == 0)
            {
                if (isCurrencyWithdraw && gc.IngameState?.ServerData?.PlayerStashTabs != null)
                {
                    string? currentName = GetCurrentStashTabName(gc);
                    if (!string.IsNullOrEmpty(currentName))
                        _portalWithdrawTriedTabs.Add(currentName);

                    string? nextTab = null;
                    var allTabs = gc.IngameState.ServerData.PlayerStashTabs;
                    // 1. Prefer Currency tab first
                    foreach (var t in allTabs)
                    {
                        var tn = t?.Name;
                        if (string.IsNullOrEmpty(tn) || _portalWithdrawTriedTabs.Contains(tn)) continue;
                        if (t!.TabType.ToString().Contains("Currency", StringComparison.OrdinalIgnoreCase) ||
                            tn.Contains("Currency", StringComparison.OrdinalIgnoreCase))
                        {
                            nextTab = tn;
                            break;
                        }
                    }
                    // 2. Then Dump tab (where Faustus-bought currency gets stashed if no Currency tab)
                    if (nextTab == null && !string.IsNullOrEmpty(StoreTabName) && !_portalWithdrawTriedTabs.Contains(StoreTabName) &&
                        allTabs.Any(t => string.Equals(t?.Name, StoreTabName, StringComparison.OrdinalIgnoreCase)))
                    {
                        nextTab = StoreTabName;
                    }
                    // 3. Then any remaining tab (up to 8 tabs so we never miss a renamed tab)
                    if (nextTab == null && _portalWithdrawTriedTabs.Count < 8)
                    {
                        foreach (var t in allTabs)
                        {
                            var tn = t?.Name;
                            if (string.IsNullOrEmpty(tn) || _portalWithdrawTriedTabs.Contains(tn)) continue;
                            nextTab = tn;
                            break;
                        }
                    }
                    if (!string.IsNullOrEmpty(nextTab))
                    {
                        _portalWithdrawTriedTabs.Add(nextTab);
                        _pendingTabSwitch = nextTab;
                        _afterTabSwitch = StashPhase.WithdrawItems;
                        _phase = StashPhase.SwitchToWithdrawTab;
                        _phaseStartTime = DateTime.Now;
                        Status = $"Checking '{nextTab}' tab for '{currentPath}'";
                        return StashResult.InProgress;
                    }
                }
                if (isCurrencyWithdraw)
                {
                    // For Chaos Orb trade carry withdrawals (e.g. pulling 200c for MapTrade),
                    // don't spam Faustus craft restock when we still pulled usable Chaos into inventory;
                    // HideoutFlow decides whether to call Faustus Divine->Chaos based on actual invChaos.
                    bool isTradeChaosCarry = currentPath.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase) && wantTotal >= 40;
                    if (!isTradeChaosCarry)
                    {
                        string friendlyMissing = MapCurrencyPathToFriendlyName(currentPath);
                        if (!string.IsNullOrEmpty(friendlyMissing))
                        {
                            MarkExternalCraftingOrbNeeded(friendlyMissing);
                            Log?.Invoke($"[Stash] Short on '{friendlyMissing}' ({haveInInv}/{wantTotal} in inv, 0 left across stash tabs) — queued Faustus restock");
                        }
                    }
                    else
                    {
                        Log?.Invoke($"[Stash] Finished Chaos trade withdrawal ({haveInInv}/{wantTotal}c in inventory across stash tabs)");
                    }
                }
                Status = $"'{currentPath}' not found in tab ({haveInInv}/{wantTotal} have) — skipping";
                AdvanceOrFinishWithdraw(gc);
                return StashResult.InProgress;
            }

            // Even if we found partial stock in stash (e.g. 5 Scouring when we wanted 30), queue Faustus restock proactively
            if (isCurrencyWithdraw && haveInInv + pickedUnits < wantTotal)
            {
                bool isTradeChaosCarry = currentPath.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase) && wantTotal >= 40;
                if (!isTradeChaosCarry)
                {
                    string friendlyMissing = MapCurrencyPathToFriendlyName(currentPath);
                    if (!string.IsNullOrEmpty(friendlyMissing))
                        MarkExternalCraftingOrbNeeded(friendlyMissing);
                }
            }

            Status = $"Withdrawing '{currentPath}' ({haveInInv}/{wantTotal}, taking {withdrawItems.Count} slot(s))";
            DispatchWithdrawItems(gc, windowRect, withdrawItems);
            _lastActionTime = DateTime.Now;
            return StashResult.InProgress;
        }

        /// <summary>
        /// After a withdrawal batch completes (or the item wasn't found), move to
        /// the next entry in <see cref="WithdrawList"/>, or transition to crafting/storing
        /// items if we've exhausted the list.
        /// </summary>
        private void AdvanceOrFinishWithdraw(GameController gc)
        {
            _portalWithdrawTriedTabs.Clear();
            _mapWithdrawTriedTabs.Clear();
            if (WithdrawList.Count > 0)
            {
                _withdrawListIndex++;
                if (_withdrawListIndex < WithdrawList.Count)
                {
                    _withdrawsRemaining = WithdrawList[_withdrawListIndex].Count;
                    Status = $"Next withdrawal: {WithdrawList[_withdrawListIndex].PathSubstring}";
                    return; // stay in WithdrawItems phase, next tick processes the next item
                }
            }
            EnterCraftOrStorePhase(gc);
        }

        // =================================================================
        // Atlas Progression Map Withdrawal (Regular Tabs + Map Stash Tab)
        // =================================================================

        private StashResult TickWithdrawAtlasMap(
            GameController gc,
            ExileCore.PoEMemory.Elements.StashElement stashEl,
            AtlasCraftConfig cfg,
            RectangleF windowRect)
        {
            var visibleStash = stashEl.VisibleStash;
            if (visibleStash != null)
                ScanStashInventoryForAtlas(visibleStash, cfg);

            // Already have a suitable, non-bricked map for this Atlas target in player inventory?
            var existingInv = FindBestAtlasInventoryMap(gc, cfg, requireNotBricked: true);
            if (existingInv != null)
            {
                _atlasWithdrawClickAttempts = 0;
                if (_atlasScannedMapTiers.Count > 0 || _atlasScannedUniqueMaps.Count > 0)
                    cfg.OnStashMapsScanned?.Invoke(_atlasScannedMapTiers, _atlasScannedUniqueMaps);
                AdvanceOrFinishWithdraw(gc);
                return StashResult.InProgress;
            }

            string? curTab = GetCurrentStashTabName(gc);

            // If user configured a dedicated MapStashTabName and we haven't checked it yet, go there first
            if (!string.IsNullOrWhiteSpace(cfg.MapStashTabName) &&
                !_atlasMapWithdrawTriedTabs.Contains(cfg.MapStashTabName) &&
                !string.Equals(curTab, cfg.MapStashTabName, StringComparison.OrdinalIgnoreCase) &&
                StashTabExists(gc, cfg.MapStashTabName))
            {
                _atlasMapWithdrawTriedTabs.Add(cfg.MapStashTabName);
                _atlasTriedMapSubTabs.Clear();
                _mapStashSubTabClickAttempts = 0;
                _atlasWithdrawClickAttempts = 0;
                _pendingTabSwitch = cfg.MapStashTabName;
                _afterTabSwitch = StashPhase.WithdrawItems;
                _phase = StashPhase.SwitchToWithdrawTab;
                _phaseStartTime = DateTime.Now;
                Status = $"[Atlas] Switching to Map tab '{cfg.MapStashTabName}'";
                return StashResult.InProgress;
            }

            if (!string.IsNullOrEmpty(curTab))
                _atlasMapWithdrawTriedTabs.Add(curTab);

            // Search currently visible stash items for the best matching map for this Atlas node
            var visibleItems = visibleStash?.VisibleInventoryItems;
            if (visibleItems != null)
            {
                var matches = new List<(ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem Item, int Tier, bool Ready, bool NonCorrupted, int RarityScore)>();
                foreach (var item in visibleItems)
                {
                    var ent = item?.Entity;
                    if (!IsAtlasCandidateMap(ent, cfg, requireNotBricked: true, out int tier))
                        continue;

                    bool ready = AtlasCraftPlanner.IsMapReadyForAtlasBonus(ent, cfg.TargetNodeBaseTier, cfg.Rules, cfg.DangerousModsCsv);
                    bool corrupted = IsCorruptedItem(ent);
                    var rarity = ent!.TryGetComponent<Mods>(out var m) ? m.ItemRarity : ItemRarity.Normal;
                    int rScore = rarity switch
                    {
                        ItemRarity.Rare => 3,
                        ItemRarity.Magic => 2,
                        ItemRarity.Unique => 4,
                        _ => 1,
                    };
                    matches.Add((item!, tier, ready, !corrupted, rScore));
                }

                if (matches.Count > 0)
                {
                    if (_atlasWithdrawClickAttempts >= 4)
                    {
                        cfg.OnStashMapsScanned?.Invoke(_atlasScannedMapTiers, _atlasScannedUniqueMaps);
                        LastAtlasCraftOutcome = AtlasCraftOutcome.NoSuitableMap;
                        LastAtlasCraftReason = $"Failed to withdraw map for '{cfg.TargetMapName}' after {_atlasWithdrawClickAttempts} attempts (inventory may be full)";
                        Log?.Invoke($"[Atlas][Stash] {LastAtlasCraftReason}");
                        Status = $"[Atlas] {LastAtlasCraftReason}";
                        _atlasWithdrawClickAttempts = 0;
                        AdvanceOrFinishWithdraw(gc);
                        return StashResult.InProgress;
                    }

                    // Atlas priority:
                    //   1. Already meets Atlas bonus (saves crafting currency)
                    //   2. Lowest tier >= TargetNodeBaseTier (never waste a T15 MapKey on a T2 node)
                    //   3. Non-corrupted before corrupted when crafting is still needed
                    //   4. Higher rarity (saves orbs)
                    matches.Sort((a, b) =>
                    {
                        int cmp = b.Ready.CompareTo(a.Ready);
                        if (cmp != 0) return cmp;
                        cmp = a.Tier.CompareTo(b.Tier);
                        if (cmp != 0) return cmp;
                        cmp = b.NonCorrupted.CompareTo(a.NonCorrupted);
                        if (cmp != 0) return cmp;
                        return b.RarityScore.CompareTo(a.RarityScore);
                    });

                    var best = matches[0];
                    var rect = best.Item.GetClientRect();
                    if (rect.Width > 0 && rect.Height > 0)
                    {
                        if (_atlasScannedMapTiers.Count > 0 || _atlasScannedUniqueMaps.Count > 0)
                            cfg.OnStashMapsScanned?.Invoke(_atlasScannedMapTiers, _atlasScannedUniqueMaps);

                        var withdrawBatch = new List<(Vector2 FromAbs, int SizeX, int SizeY)>
                        {
                            (new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y), 1, 1)
                        };
                        _atlasWithdrawClickAttempts++;
                        Log?.Invoke($"[Atlas][Stash] Withdrawing {(cfg.IsUniqueTarget ? $"Unique '{cfg.TargetMapName}'" : $"T{best.Tier} MapKey")} for '{cfg.TargetMapName}' (node T{cfg.TargetNodeBaseTier}, ready={best.Ready}, attempt {_atlasWithdrawClickAttempts})");
                        Status = $"[Atlas] Withdrawing {(cfg.IsUniqueTarget ? cfg.TargetMapName : $"T{best.Tier}")} map";
                        DispatchWithdrawItems(gc, windowRect, withdrawBatch);
                        _lastActionTime = DateTime.Now;
                        return StashResult.InProgress;
                    }
                }
            }

            // If this is a Map Stash Tab (nested inventory), switch to the next matching tier/Unique sub-tab
            if (visibleStash != null &&
                (visibleStash.InvType == InventoryType.MapStash || visibleStash.IsNestedInventory) &&
                TryClickMapStashSubTab(gc, visibleStash, cfg, windowRect))
            {
                return StashResult.InProgress;
            }

            // Try switching to another unsearched map-holding stash tab (Map tab -> Supplies -> Dump -> compact tabs)
            if (TrySwitchToNextAtlasMapTab(gc, cfg))
                return StashResult.InProgress;

            // Exhausted all candidate tabs — push full scan results to AtlasProgressionSystem
            cfg.OnStashMapsScanned?.Invoke(_atlasScannedMapTiers, _atlasScannedUniqueMaps);
            LastAtlasCraftOutcome = AtlasCraftOutcome.NoSuitableMap;
            LastAtlasCraftReason = cfg.IsUniqueTarget
                ? $"Unique map '{cfg.TargetMapName}' not found in stash"
                : $"No suitable T{cfg.TargetNodeBaseTier}-T{cfg.MaxTier} map found in stash for '{cfg.TargetMapName}'";
            Log?.Invoke($"[Atlas][Stash] {LastAtlasCraftReason} (seen tiers=[{string.Join(",", _atlasScannedMapTiers.OrderBy(t => t))}])");
            Status = $"[Atlas] {LastAtlasCraftReason}";
            AdvanceOrFinishWithdraw(gc);
            return StashResult.InProgress;
        }

        private void ScanStashInventoryForAtlas(Inventory inv, AtlasCraftConfig cfg)
        {
            void ScanItemList(IList<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>? list)
            {
                if (list == null) return;
                foreach (var it in list)
                {
                    var ent = it?.Entity;
                    if (ent == null || cfg.BrickedMapAddresses.Contains(ent.Address)) continue;
                    var path = ent.Path;
                    if (path?.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) != true &&
                        !ent.TryGetComponent<MapKey>(out _))
                        continue;

                    int tier = GetMapTier(ent);
                    bool isUnique = ent.TryGetComponent<Mods>(out var mods) && mods?.ItemRarity == ItemRarity.Unique;
                    if (isUnique)
                    {
                        if (!AtlasCraftPlanner.IsMapBrickedForAtlas(ent, Math.Max(1, tier), cfg.Rules, cfg.DangerousModsCsv))
                        {
                            var uName = AtlasProgressionSystem.GetUniqueMapName(ent);
                            if (!string.IsNullOrWhiteSpace(uName))
                                _atlasScannedUniqueMaps.Add(uName);
                        }
                    }
                    else if (tier >= 1 && tier <= 16)
                    {
                        if (path != null &&
                            (path.Contains("Tier17", StringComparison.OrdinalIgnoreCase) ||
                             path.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                             path.Contains("Blight", StringComparison.OrdinalIgnoreCase) ||
                             path.Contains("Uber", StringComparison.OrdinalIgnoreCase)))
                            continue;

                        if (!AtlasCraftPlanner.IsMapBrickedForAtlas(ent, tier, cfg.Rules, cfg.DangerousModsCsv))
                            _atlasScannedMapTiers.Add(tier);
                    }
                }
            }

            try
            {
                ScanItemList(inv.VisibleInventoryItems);
                if (inv.SubInventories != null)
                {
                    foreach (var sub in inv.SubInventories)
                    {
                        if (sub == null) continue;
                        ScanItemList(sub.VisibleInventoryItems);
                    }
                }
            }
            catch { }
        }

        private bool TryClickMapStashSubTab(
            GameController gc,
            Inventory mapStash,
            AtlasCraftConfig cfg,
            RectangleF windowRect)
        {
            if (_mapStashSubTabClickAttempts >= 10)
                return false;

            try
            {
                var switchBar = mapStash.NestedTabSwitchBar;
                if (switchBar == null || !switchBar.IsVisible || switchBar.Children == null)
                    return false;

                var candidates = new List<(Element Button, string Key, int SortTier)>();
                foreach (var child in switchBar.Children)
                {
                    if (child == null || !child.IsVisible) continue;
                    var rect = child.GetClientRect();
                    if (rect.Width < 8 || rect.Height < 8) continue;

                    string label = ExtractButtonText(child).Trim();
                    if (string.IsNullOrEmpty(label)) continue;

                    if (cfg.IsUniqueTarget)
                    {
                        if (label.Equals("U", StringComparison.OrdinalIgnoreCase) ||
                            label.Contains("Unique", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!_atlasTriedMapSubTabs.Contains("UNIQUE"))
                                candidates.Add((child, "UNIQUE", 0));
                        }
                    }
                    else
                    {
                        // Tier buttons typically read "1".."16" or "T1".."T16"
                        var digits = label.StartsWith("T", StringComparison.OrdinalIgnoreCase) ? label[1..] : label;
                        if (int.TryParse(digits, out int tabTier) &&
                            tabTier >= cfg.TargetNodeBaseTier && tabTier <= cfg.MaxTier)
                        {
                            string key = $"T{tabTier}";
                            if (!_atlasTriedMapSubTabs.Contains(key))
                                candidates.Add((child, key, tabTier));
                        }
                    }
                }

                if (candidates.Count == 0)
                    return false;

                // Prefer lowest matching tier sub-tab first (and if we already know a tier exists from SubInventories, prioritize it)
                candidates.Sort((a, b) =>
                {
                    bool aKnown = _atlasScannedMapTiers.Contains(a.SortTier);
                    bool bKnown = _atlasScannedMapTiers.Contains(b.SortTier);
                    int cmp = bKnown.CompareTo(aKnown);
                    return cmp != 0 ? cmp : a.SortTier.CompareTo(b.SortTier);
                });

                var pick = candidates[0];
                var r = pick.Button.GetClientRect();
                var absPos = new Vector2(windowRect.X + r.Center.X, windowRect.Y + r.Center.Y);
                if (!BotInput.Click(absPos))
                    return true; // wait for cooldown

                _atlasTriedMapSubTabs.Add(pick.Key);
                _mapStashSubTabClickAttempts++;
                _atlasWithdrawClickAttempts = 0;
                _lastActionTime = DateTime.Now;
                Status = $"[Atlas] Clicking Map Stash sub-tab {pick.Key}";
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryClickRegularMapStashSubTab(
            GameController gc,
            Inventory mapStash,
            int minTier,
            RectangleF windowRect)
        {
            if (_mapStashSubTabClickAttempts >= 10)
                return false;

            try
            {
                var switchBar = mapStash.NestedTabSwitchBar;
                if (switchBar == null || !switchBar.IsVisible || switchBar.Children == null)
                    return false;

                var candidates = new List<(Element Button, string Key, int Tier)>();
                foreach (var child in switchBar.Children)
                {
                    if (child == null || !child.IsVisible) continue;
                    var rect = child.GetClientRect();
                    if (rect.Width < 8 || rect.Height < 8) continue;

                    string label = ExtractButtonText(child).Trim();
                    if (string.IsNullOrEmpty(label)) continue;
                    var digits = label.StartsWith("T", StringComparison.OrdinalIgnoreCase) ? label[1..] : label;
                    if (int.TryParse(digits, out int tabTier) && tabTier >= minTier && tabTier <= 16)
                    {
                        string key = $"T{tabTier}";
                        if (!_regularTriedMapSubTabs.Contains(key))
                            candidates.Add((child, key, tabTier));
                    }
                }

                if (candidates.Count == 0)
                    return false;

                // Highest tier sub-tab first (T16 -> T15 -> T14)
                candidates.Sort((a, b) => b.Tier.CompareTo(a.Tier));
                var pick = candidates[0];
                var r = pick.Button.GetClientRect();
                var absPos = new Vector2(windowRect.X + r.Center.X, windowRect.Y + r.Center.Y);
                if (!BotInput.Click(absPos))
                    return true;

                _regularTriedMapSubTabs.Add(pick.Key);
                _activeMapSubTabKey = pick.Key;
                _mapStashSubTabClickAttempts++;
                _lastActionTime = DateTime.Now;
                Status = $"Checking Map Stash sub-tab {pick.Key}";
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryClickSpecificMapStashSubTab(
            Inventory mapStash,
            string targetSubTabKey,
            RectangleF windowRect)
        {
            if (_mapStashSubTabClickAttempts >= 12)
                return false;

            try
            {
                var switchBar = mapStash.NestedTabSwitchBar;
                if (switchBar == null || !switchBar.IsVisible || switchBar.Children == null)
                    return false;

                foreach (var child in switchBar.Children)
                {
                    if (child == null || !child.IsVisible) continue;
                    var rect = child.GetClientRect();
                    if (rect.Width < 8 || rect.Height < 8) continue;

                    string label = ExtractButtonText(child).Trim();
                    var digits = label.StartsWith("T", StringComparison.OrdinalIgnoreCase) ? label[1..] : label;
                    if (!int.TryParse(digits, out int tabTier)) continue;
                    if (!string.Equals($"T{tabTier}", targetSubTabKey, StringComparison.OrdinalIgnoreCase)) continue;

                    var absPos = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                    if (!BotInput.Click(absPos))
                        return true;

                    _activeMapSubTabKey = targetSubTabKey;
                    _mapStashSubTabClickAttempts++;
                    _lastActionTime = DateTime.Now;
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractButtonText(Element el)
        {
            if (!string.IsNullOrWhiteSpace(el.Text))
                return el.Text;
            if (el.Children != null)
            {
                foreach (var c in el.Children)
                {
                    if (c == null) continue;
                    if (!string.IsNullOrWhiteSpace(c.Text))
                        return c.Text;
                }
            }
            return "";
        }

        private bool TrySwitchToNextAtlasMapTab(GameController gc, AtlasCraftConfig cfg)
        {
            if (_atlasMapWithdrawTriedTabs.Count >= 6)
                return false;

            try
            {
                var stashEl = gc.IngameState?.IngameUi?.StashElement;
                var allNames = stashEl?.Inventories?.Select(i => i?.TabName ?? "").Where(n => !string.IsNullOrEmpty(n)).ToList();
                if (allNames == null || allNames.Count == 0)
                    return false;

                var priority = new List<string>();
                void AddIfValid(string? name)
                {
                    if (!string.IsNullOrWhiteSpace(name) &&
                        allNames.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                        !priority.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        priority.Add(name);
                    }
                }

                // 1. Explicit Atlas Map Stash tab setting
                AddIfValid(cfg.MapStashTabName);

                // 2. Auto-detect official Map Stash Tab from ServerData & StashElement
                var serverTabs = gc.IngameState?.ServerData?.PlayerStashTabs;
                if (serverTabs != null)
                {
                    foreach (var t in serverTabs)
                    {
                        if (t != null && !string.IsNullOrEmpty(t.Name) &&
                            (t.TabType.ToString().Contains("Map", StringComparison.OrdinalIgnoreCase) ||
                             t.Name.Contains("Map", StringComparison.OrdinalIgnoreCase)))
                        {
                            AddIfValid(t.Name);
                        }
                    }
                }
                if (stashEl?.Inventories != null)
                {
                    foreach (var inv in stashEl.Inventories)
                    {
                        if (inv?.Inventory?.InvType == InventoryType.MapStash)
                            AddIfValid(inv.TabName);
                    }
                }

                // 3. Configured MappingSuppliesTabName & primary DumpTabName (looted maps often land in Dump)
                AddIfValid(WithdrawTabName);
                AddIfValid(_storeTabQueue.Count > 0 ? _storeTabQueue[0] : StoreTabName);

                // 4. Compact stash fallback (<= 10 tabs): check remaining non-currency tabs
                if (allNames.Count <= 10)
                {
                    foreach (var n in allNames)
                        AddIfValid(n);
                }

                foreach (var tabName in priority)
                {
                    if (_atlasMapWithdrawTriedTabs.Contains(tabName)) continue;
                    _atlasMapWithdrawTriedTabs.Add(tabName);
                    _atlasTriedMapSubTabs.Clear();
                    _mapStashSubTabClickAttempts = 0;
                    _atlasWithdrawClickAttempts = 0;
                    _pendingTabSwitch = tabName;
                    _afterTabSwitch = StashPhase.WithdrawItems;
                    _phase = StashPhase.SwitchToWithdrawTab;
                    _phaseStartTime = DateTime.Now;
                    Status = $"[Atlas] Checking tab '{tabName}' for maps";
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool StashTabExists(GameController gc, string tabName)
        {
            var invs = gc.IngameState?.IngameUi?.StashElement?.Inventories;
            return invs != null && invs.Any(i => string.Equals(i?.TabName, tabName, StringComparison.OrdinalIgnoreCase));
        }

        private StashResult TickStoreItems(GameController gc)
        {
            // Check stash is still open
            if (gc.IngameState.IngameUi.StashElement?.IsVisible != true)
            {
                if (IsStashPersistentlyClosed(gc))
                {
                    Log?.Invoke("[Stash] Stash closed unexpectedly during store");
                    Status = "Stash closed unexpectedly";
                    _phase = StashPhase.Idle;
                    return _itemsStored > 0 ? StashResult.Succeeded : StashResult.Failed;
                }
                return StashResult.InProgress;
            }
            _stashClosedSince = DateTime.MinValue;

            // If a batch is running, wait for it to complete
            if (BotInput.IsBatchRunning)
                return StashResult.InProgress;

            // Brief settle after a store batch so server inventory reflects moved items
            // before we check whether anything remained (e.g. because the dump tab filled up).
            if (_storeBatchFinishedAt != DateTime.MinValue &&
                (DateTime.Now - _storeBatchFinishedAt).TotalMilliseconds < StorePostBatchSettleMs)
                return StashResult.InProgress;

            // Get inventory slot items — same API as AutoPOE
            var slotItems = GetInventorySlotItems(gc);
            if (slotItems == null || slotItems.Count == 0)
            {
                if (_returnToWithdrawAfterStore)
                {
                    _returnToWithdrawAfterStore = false;
                    _phaseStartTime = DateTime.Now;
                    EnterFirstStashPhase(gc);
                    return StashResult.InProgress;
                }
                Status = _itemsStored > 0
                    ? $"Done — stored {_itemsStored} items — closing stash"
                    : "Done — nothing to store — closing stash";
                return EnterCloseStash();
            }

            // Build list of all stashable item positions + sizes
            var windowRect = gc.Window.GetWindowRectangle();
            var itemsToStore = new List<(Vector2 FromAbs, int SizeX, int SizeY)>();
            foreach (var si in slotItems)
            {
                if (IsQuestItem(si))
                    continue; // quest items cannot be stashed
                // SAFETY: NEVER dump gear containing socketed skill gems into stash!
                // (Un-socketed 5L/6L drops picked up to sell are safe to stash.)
                if (si.Item != null && si.Item.TryGetComponent<Sockets>(out var itemSocks))
                {
                    if (itemSocks.SocketedGems != null && itemSocks.SocketedGems.Count > 0)
                    {
                        continue;
                    }
                }
                bool forceStoreBricked = si.Item != null && _vaaledBrickedMapAddrs.Contains(si.Item.Address);
                bool forceStoreLowTierMap = !AllowMapTierFallback && MinMapTier > 0
                    && si.Item?.Path != null
                    && si.Item.Path.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase)
                    && GetMapTier(si.Item) is int mt && mt > 0 && mt < MinMapTier;
                if (!forceStoreBricked && !forceStoreLowTierMap && ItemFilter != null && !ItemFilter(si))
                    continue; // keep this item
                var rect = si.GetClientRect();
                var center = new Vector2(rect.Center.X, rect.Center.Y);
                itemsToStore.Add((new Vector2(windowRect.X + center.X, windowRect.Y + center.Y),
                    Math.Max(1, si.SizeX), Math.Max(1, si.SizeY)));
            }

            if (itemsToStore.Count == 0)
            {
                if (_returnToWithdrawAfterStore)
                {
                    _returnToWithdrawAfterStore = false;
                    _phaseStartTime = DateTime.Now;
                    EnterFirstStashPhase(gc);
                    return StashResult.InProgress;
                }
                Status = $"Done — stored {_itemsStored} items (kept {slotItems.Count} filtered) — closing stash";
                return EnterCloseStash();
            }

            // Check if a previous batch on this tab failed to clear remaining items (tab full!)
            if (_storeTabBatchCount > 0)
            {
                bool madeProgress = _storePrevRemaining > 0 && itemsToStore.Count < _storePrevRemaining;
                if (!madeProgress || _storeTabBatchCount >= 2)
                {
                    var curTab = CurrentStoreTabName ?? GetCurrentStashTabName(gc) ?? "current";
                    if (TryAdvanceStoreTab(gc, $"Dump tab '{curTab}' full ({itemsToStore.Count} items left)"))
                        return StashResult.InProgress;

                    AllDumpTabsFull = true;
                    int freeAfterFull = CountFreeInventoryCells(gc);
                    if (_returnToWithdrawAfterStore && freeAfterFull >= 6)
                    {
                        Log?.Invoke($"[Stash] Dump tab '{curTab}' full and no backup tabs left ({itemsToStore.Count} left, {freeAfterFull} free) — returning to withdraw");
                        _returnToWithdrawAfterStore = false;
                        _phaseStartTime = DateTime.Now;
                        EnterFirstStashPhase(gc);
                        return StashResult.InProgress;
                    }
                    Log?.Invoke($"[Stash] Dump tab '{curTab}' full and no backup tabs left ({itemsToStore.Count} items left, {freeAfterFull} free) — closing stash");
                    _returnToWithdrawAfterStore = false;
                    Status = $"Dump tab full ({itemsToStore.Count} left) — closing stash";
                    return EnterCloseStash();
                }
            }

            // In BackgroundMode on a grid tab (Normal/Quad), pre-check capacity before clicking:
            // if zero cells fit any remaining item, switch to the next backup dump tab immediately.
            if (BotInput.BackgroundMode &&
                TryBuildStashDropMoves(gc, windowRect, itemsToStore, out var bgMoves, out bool isGridTab) &&
                isGridTab)
            {
                if (bgMoves.Count == 0)
                {
                    var curTab = CurrentStoreTabName ?? GetCurrentStashTabName(gc) ?? "current";
                    if (TryAdvanceStoreTab(gc, $"Dump tab '{curTab}' has no free slots ({itemsToStore.Count} items left)"))
                        return StashResult.InProgress;

                    AllDumpTabsFull = true;
                    int freeAfterNoSlots = CountFreeInventoryCells(gc);
                    if (_returnToWithdrawAfterStore && freeAfterNoSlots >= 6)
                    {
                        Log?.Invoke($"[Stash] Dump tab '{curTab}' has no free slots and no backup tabs left ({itemsToStore.Count} left, {freeAfterNoSlots} free) — returning to withdraw");
                        _returnToWithdrawAfterStore = false;
                        _phaseStartTime = DateTime.Now;
                        EnterFirstStashPhase(gc);
                        return StashResult.InProgress;
                    }
                    Log?.Invoke($"[Stash] Dump tab '{curTab}' has no free slots and no backup tabs left ({itemsToStore.Count} items left, {freeAfterNoSlots} free) — closing stash");
                    _returnToWithdrawAfterStore = false;
                    Status = $"Dump tab full ({itemsToStore.Count} left) — closing stash";
                    return EnterCloseStash();
                }

                _storePrevRemaining = itemsToStore.Count;
                _storeTabBatchCount++;
                _storeBatchFinishedAt = DateTime.MinValue;
                Status = $"Storing {bgMoves.Count}/{itemsToStore.Count} items...";
                BotInput.PickAndPlaceBatch(bgMoves, count =>
                {
                    _itemsStored += count;
                    _storeBatchFinishedAt = DateTime.Now;
                });
                return StashResult.InProgress;
            }

            _storePrevRemaining = itemsToStore.Count;
            _storeTabBatchCount++;
            _storeBatchFinishedAt = DateTime.MinValue;
            Status = $"Storing {itemsToStore.Count} items...";
            DispatchStoreItems(gc, windowRect, itemsToStore, count =>
            {
                _itemsStored += count;
                _storeBatchFinishedAt = DateTime.Now;
            });
            return StashResult.InProgress;
        }

        /// <summary>
        /// Transfer items from Stash -> Player Inventory. In BackgroundMode, uses pure
        /// PostMessage PickAndPlace into free 12x5 inventory cells (no Ctrl/SendInput needed).
        /// </summary>
        private static void DispatchWithdrawItems(GameController gc, SharpDX.RectangleF windowRect,
            List<(Vector2 FromAbs, int SizeX, int SizeY)> items)
        {
            if (!BotInput.BackgroundMode)
            {
                // When NoPhysicalMouseNavigation is active in foreground mode, use fast save->snap->Ctrl+Click->restore
                // so PoE's Stash UI always registers item transfers without stealing the user's mouse!
                BotInput.CtrlClickBatch(items.Select(x => x.FromAbs).ToList(),
                    instantRestoreCursor: BotInput.NoPhysicalMouseNavigation);
                return;
            }

            if (TryBuildInventoryDropMoves(gc, windowRect, items, out var moves) && moves.Count > 0)
            {
                BotInput.PickAndPlaceBatch(moves);
                return;
            }

            BotInput.CtrlClickBatch(items.Select(x => x.FromAbs).ToList());
        }

        /// <summary>
        /// Transfer items from Player Inventory -> Stash. In BackgroundMode, uses pure
        /// PostMessage PickAndPlace into free cells on Normal (12x12) or Quad (24x24) tabs.
        /// </summary>
        private static void DispatchStoreItems(GameController gc, SharpDX.RectangleF windowRect,
            List<(Vector2 FromAbs, int SizeX, int SizeY)> items, Action<int>? onComplete)
        {
            if (!BotInput.BackgroundMode)
            {
                BotInput.CtrlClickBatch(items.Select(x => x.FromAbs).ToList(), onComplete,
                    instantRestoreCursor: BotInput.NoPhysicalMouseNavigation);
                return;
            }

            if (TryBuildStashDropMoves(gc, windowRect, items, out var moves, out _) && moves.Count > 0)
            {
                BotInput.PickAndPlaceBatch(moves, onComplete);
                return;
            }

            BotInput.CtrlClickBatch(items.Select(x => x.FromAbs).ToList(), onComplete);
        }

        internal static int CountFreeInventoryCells(GameController gc)
        {
            const int cols = 12, rows = 5;
            var occupied = new bool[cols, rows];
            var invItems = GetInventorySlotItems(gc);
            if (invItems != null)
            {
                foreach (var si in invItems)
                {
                    int w = Math.Max(1, si.SizeX);
                    int h = Math.Max(1, si.SizeY);
                    for (int dx = 0; dx < w; dx++)
                        for (int dy = 0; dy < h; dy++)
                        {
                            int cx = si.PosX + dx, cy = si.PosY + dy;
                            if (cx >= 0 && cx < cols && cy >= 0 && cy < rows)
                                occupied[cx, cy] = true;
                        }
                }
            }
            int free = 0;
            for (int x = 0; x < cols; x++)
                for (int y = 0; y < rows; y++)
                    if (!occupied[x, y]) free++;
            return free;
        }

        internal static bool TryBuildInventoryDropMoves(GameController gc, SharpDX.RectangleF windowRect,
            List<(Vector2 FromAbs, int SizeX, int SizeY)> items,
            out List<(Vector2 From, Vector2 To)> moves)
        {
            moves = new List<(Vector2, Vector2)>();
            const int cols = 12, rows = 5;
            var occupied = new bool[cols, rows];
            float originX = 0, originY = 0, cellW = 0, cellH = 0;
            bool hasGrid = false;

            var invItems = GetInventorySlotItems(gc);
            if (invItems != null)
            {
                foreach (var si in invItems)
                {
                    int w = Math.Max(1, si.SizeX);
                    int h = Math.Max(1, si.SizeY);
                    for (int dx = 0; dx < w; dx++)
                        for (int dy = 0; dy < h; dy++)
                        {
                            int cx = si.PosX + dx, cy = si.PosY + dy;
                            if (cx >= 0 && cx < cols && cy >= 0 && cy < rows)
                                occupied[cx, cy] = true;
                        }
                    if (!hasGrid)
                    {
                        var r = si.GetClientRect();
                        if (r.Width > 10 && r.Height > 10)
                        {
                            cellW = r.Width / w;
                            cellH = r.Height / h;
                            originX = r.X - si.PosX * cellW;
                            originY = r.Y - si.PosY * cellH;
                            hasGrid = true;
                        }
                    }
                }
            }

            if (!hasGrid)
            {
                var panel = gc.IngameState?.IngameUi?.InventoryPanel;
                var invEl = panel?[InventoryIndex.PlayerInventory];
                var r = invEl?.GetClientRect() ?? SharpDX.RectangleF.Empty;
                if (r.Width < 100 || r.Height < 50) return false;
                originX = r.X;
                originY = r.Y;
                cellW = r.Width / cols;
                cellH = r.Height / rows;
                hasGrid = true;
            }

            foreach (var it in items)
            {
                if (!TryAllocateGridCells(occupied, cols, rows, it.SizeX, it.SizeY, out int fx, out int fy))
                    break;
                float dstX = windowRect.X + originX + (fx + it.SizeX * 0.5f) * cellW;
                float dstY = windowRect.Y + originY + (fy + it.SizeY * 0.5f) * cellH;
                moves.Add((it.FromAbs, new Vector2(dstX, dstY)));
            }
            return moves.Count > 0;
        }

        private static bool TryBuildStashDropMoves(GameController gc, SharpDX.RectangleF windowRect,
            List<(Vector2 FromAbs, int SizeX, int SizeY)> items,
            out List<(Vector2 From, Vector2 To)> moves,
            out bool isGridTab)
        {
            moves = new List<(Vector2, Vector2)>();
            isGridTab = false;
            var visStash = gc.IngameState?.IngameUi?.StashElement?.VisibleStash;
            if (visStash == null) return false;

            int cols, rows;
            if (visStash.InvType == InventoryType.NormalStash) { cols = 12; rows = 12; }
            else if (visStash.InvType == InventoryType.QuadStash) { cols = 24; rows = 24; }
            else return false; // specialty tab

            var stashRect = visStash.GetClientRect();
            if (stashRect.Width < 100 || stashRect.Height < 100) return false;
            isGridTab = true;

            float cellW = stashRect.Width / cols;
            float cellH = stashRect.Height / rows;
            var occupied = new bool[cols, rows];

            var visItems = visStash.VisibleInventoryItems;
            if (visItems != null)
            {
                foreach (var el in visItems)
                {
                    var r = el.GetClientRect();
                    if (r.Width < 4 || r.Height < 4) continue;
                    int x0 = Math.Clamp((int)MathF.Floor((r.X - stashRect.X + cellW * 0.25f) / cellW), 0, cols - 1);
                    int x1 = Math.Clamp((int)MathF.Floor((r.Right - stashRect.X - cellW * 0.25f) / cellW), x0, cols - 1);
                    int y0 = Math.Clamp((int)MathF.Floor((r.Y - stashRect.Y + cellH * 0.25f) / cellH), 0, rows - 1);
                    int y1 = Math.Clamp((int)MathF.Floor((r.Bottom - stashRect.Y - cellH * 0.25f) / cellH), y0, rows - 1);
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                            occupied[x, y] = true;
                }
            }

            foreach (var it in items)
            {
                if (!TryAllocateGridCells(occupied, cols, rows, it.SizeX, it.SizeY, out int fx, out int fy))
                    continue; // try smaller remaining items that might still fit
                float dstX = windowRect.X + stashRect.X + (fx + it.SizeX * 0.5f) * cellW;
                float dstY = windowRect.Y + stashRect.Y + (fy + it.SizeY * 0.5f) * cellH;
                moves.Add((it.FromAbs, new Vector2(dstX, dstY)));
            }
            return true;
        }

        private static bool TryAllocateGridCells(bool[,] occupied, int cols, int rows, int w, int h,
            out int foundX, out int foundY)
        {
            for (int x = 0; x <= cols - w; x++)
            {
                for (int y = 0; y <= rows - h; y++)
                {
                    bool free = true;
                    for (int dx = 0; dx < w && free; dx++)
                        for (int dy = 0; dy < h; dy++)
                            if (occupied[x + dx, y + dy]) { free = false; break; }
                    if (free)
                    {
                        for (int dx = 0; dx < w; dx++)
                            for (int dy = 0; dy < h; dy++)
                                occupied[x + dx, y + dy] = true;
                        foundX = x;
                        foundY = y;
                        return true;
                    }
                }
            }
            foundX = -1;
            foundY = -1;
            return false;
        }

        /// <summary>
        /// Get player inventory slot items via server data — same approach as AutoPOE.
        /// Returns items with clickable GetClientRect() positions.
        /// </summary>
        public static IList<ServerInventory.InventSlotItem>? GetInventorySlotItems(GameController gc)
        {
            try
            {
                var playerInv = gc.IngameState.ServerData?.PlayerInventories;
                if (playerInv == null || playerInv.Count == 0) return null;
                var inv = playerInv[0].Inventory;
                return inv?.InventorySlotItems;
            }
            catch { return null; }
        }

        /// <summary>
        /// Check if player has any inventory items (static helper for use by modes).
        /// </summary>
        public static bool HasInventoryItems(GameController gc)
        {
            var items = GetInventorySlotItems(gc);
            return items != null && items.Count > 0;
        }

        /// <summary>
        /// Extract map tier from PoE 3.30 path ("MapKeyTierX") or fallback Map component.
        /// Returns 0 if unknown.
        /// </summary>
        public static int GetMapTier(Entity? entity)
        {
            if (entity == null) return 0;
            try
            {
                var path = entity.Path;
                if (!string.IsNullOrEmpty(path))
                {
                    const string marker = "MapKeyTier";
                    int idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int start = idx + marker.Length;
                        int len = 0;
                        while (start + len < path.Length && char.IsDigit(path[start + len]))
                            len++;
                        if (len > 0 && int.TryParse(path.AsSpan(start, len), out int parsedTier))
                            return parsedTier;
                    }
                }

                // Direct ExileCore 330.9 MapKey component (PoE 3.30 replaced legacy Components.Map with MapKey)
                if (entity.TryGetComponent<MapKey>(out var mapKey) && mapKey != null)
                {
                    if (mapKey.Tier > 0) return mapKey.Tier;
                    if (mapKey.Info != null && mapKey.Info.Tier > 0) return mapKey.Info.Tier;
                }

                var mapType = Type.GetType("ExileCore.PoEMemory.Components.Map, ExileCore", throwOnError: false);
                if (mapType != null)
                {
                    var getComp = typeof(Entity).GetMethod("GetComponent", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                        ?.MakeGenericMethod(mapType);
                    var comp = getComp?.Invoke(entity, null);
                    var tierVal = comp != null ? mapType.GetProperty("Tier")?.GetValue(comp) : null;
                    if (tierVal is byte b) return b;
                    if (tierVal is int i) return i;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>True if the item has the Corrupted flag on its Base component.</summary>
        public static bool IsCorruptedItem(Entity? entity)
        {
            if (entity == null) return false;
            try
            {
                return entity.TryGetComponent<Base>(out var b) && b.isCorrupted;
            }
            catch { return false; }
        }

        /// <summary>Return all usable (non-Unique, optionally corrupted unidentified) maps in player inventory with their tiers.</summary>
        public static List<(ServerInventory.InventSlotItem Slot, Entity Entity, int Tier)> GetUsableInventoryMaps(
            GameController gc, bool allowUnidentifiedCorrupted = false)
        {
            var result = new List<(ServerInventory.InventSlotItem, Entity, int)>();
            var items = GetInventorySlotItems(gc);
            if (items == null) return result;
            foreach (var item in items)
            {
                if (IsUsableMap(item.Item, allowUnidentifiedCorrupted))
                    result.Add((item, item.Item!, GetMapTier(item.Item)));
            }
            return result;
        }

        /// <summary>Read Quality.ItemQuality (0..20+) on a map item entity.</summary>
        public static int GetMapQuality(Entity? entity)
        {
            if (entity == null) return 0;
            try
            {
                return entity.TryGetComponent<Quality>(out var q) ? q.ItemQuality : 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// True if the highest-tier usable map in player inventory needs chiseling,
        /// upgrading (Normal/Magic -> Rare), or rerolling (dangerous mods / low IIQ)
        /// and is NOT corrupted.
        /// </summary>
        public static bool IsReadyCorruptedMap(Entity entity, int tier, string dangerousModsCsv, bool allowUnidentifiedCorrupted)
        {
            if (!IsCorruptedItem(entity) || tier > 16) return false;
            if (!entity.TryGetComponent<Mods>(out var cMods)) return false;
            if (!cMods.Identified) return allowUnidentifiedCorrupted;
            if (cMods.ItemRarity != ItemRarity.Rare) return false;
            return new MapModChecker(dangerousModsCsv).IsSafe(entity);
        }

        private static void SortInventoryMapsForCrafting(
            List<(ServerInventory.InventSlotItem SlotItem, Entity Entity, int Tier)> maps,
            string dangerousModsCsv,
            bool allowUnidentifiedCorrupted,
            bool requireDeliriumMirror = false)
        {
            // Deterministic ordering:
            // 1. When RequireDeliriumMirror is ON, ALWAYS prefer Mirror-suffix safe Rare maps first!
            // 2. Prefer an ALREADY READY corrupted safe T16 map (so we never waste Vaal Orbs crafting a 2nd map!).
            // 3. Highest Tier first.
            // 4. Stable grid order (PosX, PosY, Address) so the exact same map stays at index [0] across craft steps!
            var mirrorChecker = requireDeliriumMirror ? new MapModChecker(dangerousModsCsv) : null;
            maps.Sort((a, b) =>
            {
                if (requireDeliriumMirror && mirrorChecker != null)
                {
                    bool aMirror = !IsCorruptedItem(a.Entity) && a.Entity.TryGetComponent<Mods>(out var am) && am.Identified &&
                                   am.ItemRarity == ItemRarity.Rare && mirrorChecker.IsSafe(a.Entity) &&
                                   !MapModChecker.IsDeliriousMap(a.Entity) && MapModChecker.HasDeliriumMirrorMod(a.Entity);
                    bool bMirror = !IsCorruptedItem(b.Entity) && b.Entity.TryGetComponent<Mods>(out var bm) && bm.Identified &&
                                   bm.ItemRarity == ItemRarity.Rare && mirrorChecker.IsSafe(b.Entity) &&
                                   !MapModChecker.IsDeliriousMap(b.Entity) && MapModChecker.HasDeliriumMirrorMod(b.Entity);
                    int mirrorCmp = bMirror.CompareTo(aMirror);
                    if (mirrorCmp != 0) return mirrorCmp;
                }

                bool aReady = IsReadyCorruptedMap(a.Entity, a.Tier, dangerousModsCsv, allowUnidentifiedCorrupted);
                bool bReady = IsReadyCorruptedMap(b.Entity, b.Tier, dangerousModsCsv, allowUnidentifiedCorrupted);
                int readyCmp = bReady.CompareTo(aReady);
                if (readyCmp != 0) return readyCmp;

                int tierCmp = b.Tier.CompareTo(a.Tier);
                if (tierCmp != 0) return tierCmp;

                int xCmp = a.SlotItem.PosX.CompareTo(b.SlotItem.PosX);
                if (xCmp != 0) return xCmp;

                int yCmp = a.SlotItem.PosY.CompareTo(b.SlotItem.PosY);
                if (yCmp != 0) return yCmp;

                return a.Entity.Address.CompareTo(b.Entity.Address);
            });
        }

        public static bool NeedsMapCrafting(GameController gc, string dangerousModsCsv,
            int minMapQuantity = 0, bool useChisels = false, bool useVaalOrbs = false, bool allowUnidentifiedCorrupted = true,
            bool useExaltedOrbs = false, bool preserveExistingMods = false, bool requireDeliriumMirror = false)
        {
            var maps = GetUsableInventoryMaps(gc);
            if (maps.Count == 0) return false;
            SortInventoryMapsForCrafting(maps, dangerousModsCsv, allowUnidentifiedCorrupted, requireDeliriumMirror);
            var top = maps[0];
            var entity = top.Entity;
            if (IsCorruptedItem(entity))
            {
                // Even corrupted maps must enter CraftMap if they are bricked (T17, dangerous mods, non-Rare, or disallowed unid)
                if (top.Tier > 16) return true;
                if (!entity.TryGetComponent<Mods>(out var cMods)) return false;
                if (!cMods.Identified) return !allowUnidentifiedCorrupted;
                if (cMods.ItemRarity != ItemRarity.Rare) return true;
                var cChecker = new MapModChecker(dangerousModsCsv);
                return !cChecker.IsSafe(entity);
            }

            if (preserveExistingMods)
            {
                if (!entity.TryGetComponent<Mods>(out var pMods) || !pMods.Identified || pMods.ItemRarity != ItemRarity.Rare)
                    return true; // will be stashed safely without rerolling
                var pChecker = new MapModChecker(dangerousModsCsv);
                if (!pChecker.IsSafe(entity))
                    return true; // will be stashed for resale
                if (useExaltedOrbs && (pMods.ExplicitMods?.Count ?? 0) < 6)
                    return true;
                return false;
            }

            if (useVaalOrbs)
                return true;

            if (useChisels && GetMapQuality(entity) < 20)
                return true;

            if (!entity.TryGetComponent<Mods>(out var mods))
                return true; // Normal map with no Mods component
            if (!mods.Identified)
                return true;
            if (mods.ItemRarity == ItemRarity.Normal || mods.ItemRarity == ItemRarity.Magic)
                return true;

            if (requireDeliriumMirror && (MapModChecker.IsDeliriousMap(entity) || !MapModChecker.HasDeliriumMirrorMod(entity)))
                return true;

            var checker = new MapModChecker(dangerousModsCsv);
            if (!checker.IsSafe(entity))
                return true;

            if (useExaltedOrbs && (mods.ExplicitMods?.Count ?? 0) < 6)
                return true;

            if (minMapQuantity > 0)
            {
                int iiq = MapModChecker.GetItemQuantity(entity);
                if (iiq > 0 && iiq < minMapQuantity)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True if an entity is a valid map item matching the active Atlas Progression target.
        /// </summary>
        public static bool IsAtlasCandidateMap(
            Entity? entity,
            AtlasCraftConfig cfg,
            bool requireNotBricked,
            out int tier)
        {
            tier = 0;
            if (entity == null || cfg.BrickedMapAddresses.Contains(entity.Address))
                return false;

            if (entity.Path?.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) != true &&
                !entity.TryGetComponent<MapKey>(out _))
                return false;

            tier = GetMapTier(entity);
            bool isUnique = entity.TryGetComponent<Mods>(out var mods) && mods?.ItemRarity == ItemRarity.Unique;

            if (cfg.IsUniqueTarget)
            {
                if (!isUnique) return false;
                if (!string.Equals(AtlasProgressionSystem.GetUniqueMapName(entity), cfg.TargetMapName, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (requireNotBricked && AtlasCraftPlanner.IsMapBrickedForAtlas(entity, Math.Max(1, tier), cfg.Rules, cfg.DangerousModsCsv))
                    return false;
                return true;
            }

            if (isUnique) return false;
            var path = entity.Path;
            if (path != null &&
                (path.Contains("Tier17", StringComparison.OrdinalIgnoreCase) ||
                 path.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                 path.Contains("Blight", StringComparison.OrdinalIgnoreCase) ||
                 path.Contains("Uber", StringComparison.OrdinalIgnoreCase)))
                return false;
            if (tier < cfg.TargetNodeBaseTier || tier > cfg.MaxTier)
                return false;

            if (requireNotBricked && AtlasCraftPlanner.IsMapBrickedForAtlas(entity, cfg.TargetNodeBaseTier, cfg.Rules, cfg.DangerousModsCsv))
                return false;

            return true;
        }

        /// <summary>
        /// Find the best matching map in player inventory for an Atlas Progression target.
        /// Prefers already-ready maps first, then lowest tier >= TargetNodeBaseTier.
        /// </summary>
        public static (ServerInventory.InventSlotItem Slot, Entity Entity, int Tier)? FindBestAtlasInventoryMap(
            GameController gc,
            AtlasCraftConfig cfg,
            bool requireNotBricked = true)
        {
            var items = GetInventorySlotItems(gc);
            if (items == null) return null;

            (ServerInventory.InventSlotItem Slot, Entity Entity, int Tier, bool Ready)? best = null;
            foreach (var slot in items)
            {
                var ent = slot?.Item;
                if (!IsAtlasCandidateMap(ent, cfg, requireNotBricked, out int tier))
                    continue;

                bool ready = AtlasCraftPlanner.IsMapReadyForAtlasBonus(ent, cfg.TargetNodeBaseTier, cfg.Rules, cfg.DangerousModsCsv);
                if (!best.HasValue ||
                    (ready && !best.Value.Ready) ||
                    (ready == best.Value.Ready && tier < best.Value.Tier))
                {
                    best = (slot!, ent!, tier, ready);
                }
            }

            return best.HasValue ? (best.Value.Slot, best.Value.Entity, best.Value.Tier) : null;
        }

        /// <summary>
        /// True if player inventory holds a map for <paramref name="cfg"/> that still needs
        /// crafting (or Vaal-brick verification) before launching.
        /// </summary>
        public static bool NeedsAtlasMapCrafting(GameController gc, AtlasCraftConfig cfg)
        {
            var candidate = FindBestAtlasInventoryMap(gc, cfg, requireNotBricked: false);
            if (candidate == null) return false;
            return !AtlasCraftPlanner.IsMapReadyForAtlasBonus(
                candidate.Value.Entity, cfg.TargetNodeBaseTier, cfg.Rules, cfg.DangerousModsCsv);
        }

        /// <summary>
        /// True if the entity is a standard T1-T16 non-Unique map key that can be crafted and run
        /// on normal Atlas nodes. Always skips Unique maps, T17/special maps (which trigger
        /// "Wrong type of map item" on normal Atlas nodes), and corrupted unidentified maps.
        /// </summary>
        public static bool IsUsableMap(Entity? entity, bool allowUnidentifiedCorrupted = false)
        {
            var path = entity?.Path;
            if (path?.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) != true)
                return false;
            if (entity == null || MapDeviceSystem.IsRejectedMap(entity.Address) || MapDeviceSystem.IsSpecialNonAtlasMapEntity(entity))
                return false;
            int tier = GetMapTier(entity);
            if (tier < 1 || tier > 16)
                return false;
            if (!entity.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var mods))
                return true; // normal map without Mods component
            if (mods.ItemRarity == ExileCore.Shared.Enums.ItemRarity.Unique)
                return false;
            if (!mods.Identified && IsCorruptedItem(entity) && !allowUnidentifiedCorrupted)
                return false;
            return true;
        }

        /// <summary>
        /// Count inventory items matching a path substring.
        /// For maps ("Maps/MapKey"), only counts usable (identified, non-Unique) maps.
        /// For stackable items (currency, scrolls, scarabs), sums real Stack.Size instead of slots.
        /// </summary>
        public static int CountInventoryItems(GameController gc, string? pathSubstring)
        {
            var items = GetInventorySlotItems(gc);
            if (items == null || string.IsNullOrEmpty(pathSubstring)) return 0;
            bool isMapQuery = pathSubstring.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase);
            int count = 0;
            foreach (var item in items)
            {
                if (isMapQuery)
                {
                    if (IsUsableMap(item.Item))
                        count++;
                }
                else if (item.Item?.Path?.Contains(pathSubstring, StringComparison.OrdinalIgnoreCase) == true &&
                         (pathSubstring.Contains("Shard", StringComparison.OrdinalIgnoreCase) ||
                          !item.Item.Path.Contains("Shard", StringComparison.OrdinalIgnoreCase)))
                {
                    int stackSize = 1;
                    if (item.Item.TryGetComponent<Stack>(out var stack) && stack.Size > 0)
                        stackSize = stack.Size;
                    count += stackSize;
                }
            }
            return count;
        }

        /// <summary>
        /// Count inventory items that do NOT match a path substring (i.e., non-fragment loot items).
        /// </summary>
        public static int CountNonMatchingItems(GameController gc, string? pathSubstring)
        {
            var items = GetInventorySlotItems(gc);
            if (items == null) return 0;
            if (string.IsNullOrEmpty(pathSubstring)) return items.Count;
            int count = 0;
            foreach (var item in items)
            {
                if (item.Item?.Path?.Contains(pathSubstring, StringComparison.OrdinalIgnoreCase) != true)
                    count++;
            }
            return count;
        }

        public static bool IsQuestItem(ServerInventory.InventSlotItem? item)
        {
            var path = item?.Item?.Path;
            return path != null && (
                path.Contains("QuestItems", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("QuestTangle", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("QuestCleansing", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("QuestBossKey", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Check if player has any stashable inventory items (respecting a filter).
        /// Returns true only if at least one item passes the filter (should be stashed).
        /// </summary>
        public static bool HasStashableItems(GameController gc, Func<ServerInventory.InventSlotItem, bool>? filter)
        {
            var items = GetInventorySlotItems(gc);
            if (items == null || items.Count == 0) return false;
            foreach (var item in items)
            {
                if (IsQuestItem(item)) continue;
                if (filter == null || filter(item)) return true;
            }
            return false;
        }

        private StashResult EnterCloseStash()
        {
            // Try incubator phase first if enabled and stash is still open
            if (ApplyIncubators && _incubatorsApplied == 0)
            {
                _phase = StashPhase.ApplyIncubators;
                _phaseStartTime = DateTime.Now;
                _lastActionTime = DateTime.MinValue;
                return StashResult.InProgress;
            }

            _phase = StashPhase.CloseStash;
            _phaseStartTime = DateTime.Now;
            _lastActionTime = DateTime.MinValue;
            return StashResult.InProgress;
        }

        private StashResult TickCloseStash(GameController gc)
        {
            // Never close stash with a modal "Destroy it instead?" popup or a held item stuck on the cursor!
            if (TryDismissCannotDropPopup(gc, Log))
            {
                _lastActionTime = DateTime.Now.AddMilliseconds(350);
                Status = "Dismissed 'cannot drop' popup (KEEP)";
                return StashResult.InProgress;
            }
            if (TryReleaseHeldCursorItem(gc, Log, allowUseItemCancel: true))
            {
                _lastActionTime = DateTime.Now.AddMilliseconds(350);
                Status = "Returning held item from cursor before closing stash";
                return StashResult.InProgress;
            }

            // Already closed?
            if (gc.IngameState.IngameUi.StashElement?.IsVisible != true)
            {
                Status = $"Stash closed — stored {_itemsStored} items";
                _phase = StashPhase.Idle;
                return StashResult.Succeeded;
            }

            // Press Escape to close
            BotInput.PressKey(Keys.Escape);
            _lastActionTime = DateTime.Now;
            Status = "Closing stash";
            return StashResult.InProgress;
        }

        /// <summary>
        /// Safely detects PoE's "You cannot drop that item here. Destroy it instead?" modal popup
        /// and ALWAYS clicks KEEP (never DESTROY!). Returns true if an action was taken.
        /// </summary>
        public static bool TryDismissCannotDropPopup(GameController gc, Action<string>? log = null)
        {
            try
            {
                var ui = gc.IngameState?.IngameUi;
                if (ui == null) return false;
                var windowRect = gc.Window.GetWindowRectangle();

                var candidates = new List<Element>();
                if (ui.PopUpWindow?.IsVisible == true)
                    candidates.Add(ui.PopUpWindow);
                if (ui.Children != null)
                {
                    foreach (var ch in ui.Children)
                    {
                        if (ch == null || !ch.IsVisible) continue;
                        if (candidates.Any(c => c.Address == ch.Address)) continue;
                        var r = ch.GetClientRect();
                        if (r.Width >= 160 && r.Height >= 55 && r.Width <= windowRect.Width * 0.85f && r.Height <= windowRect.Height * 0.6f)
                            candidates.Add(ch);
                    }
                }

                foreach (var root in candidates)
                {
                    var texts = new List<string>();
                    Element? keepBtn = null;
                    void Walk(Element? el, int depth)
                    {
                        if (el == null || !el.IsVisible || depth > 7) return;
                        string t = "";
                        try { t = el.Text?.Trim() ?? ""; } catch { }
                        if (!string.IsNullOrEmpty(t))
                        {
                            texts.Add(t);
                            // SAFETY: match exact "KEEP" only, never anything containing "DESTROY"
                            if (keepBtn == null &&
                                string.Equals(t, "KEEP", StringComparison.OrdinalIgnoreCase))
                            {
                                keepBtn = el;
                            }
                        }
                        var kids = el.Children;
                        if (kids == null) return;
                        for (int i = 0; i < kids.Count; i++)
                            Walk(kids[i], depth + 1);
                    }
                    Walk(root, 0);

                    bool isCannotDropModal = texts.Any(t =>
                        t.Contains("cannot drop", StringComparison.OrdinalIgnoreCase) ||
                        t.Contains("destroy it instead", StringComparison.OrdinalIgnoreCase));
                    if (!isCannotDropModal || keepBtn == null) continue;

                    // Prefer clickable parent rect if text leaf is tiny
                    var btnRect = keepBtn.GetClientRect();
                    if ((btnRect.Width < 25 || btnRect.Height < 12) && keepBtn.Parent != null && keepBtn.Parent.IsVisible)
                    {
                        var pr = keepBtn.Parent.GetClientRect();
                        if (pr.Width >= 25 && pr.Height >= 12) btnRect = pr;
                    }
                    if (btnRect.Width < 10 || btnRect.Height < 10) continue;

                    // Double-check safety: text of clicked element must NEVER mention DESTROY
                    string verifyTxt = "";
                    try { verifyTxt = keepBtn.Text?.Trim() ?? ""; } catch { }
                    if (verifyTxt.Contains("destroy", StringComparison.OrdinalIgnoreCase)) continue;

                    var clickAbs = new Vector2(windowRect.X + btnRect.Center.X, windowRect.Y + btnRect.Center.Y);
                    BotInput.ClickRealHold(clickAbs, hoverMs: 60, holdMs: 50);
                    log?.Invoke($"[SAFETY] Dismissed 'cannot drop / destroy' popup via KEEP at ({btnRect.Center.X:F0},{btnRect.Center.Y:F0})");
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Safely returns an item stuck on the player's cursor back into an empty inventory slot
        /// (opening inventory with 'I' if needed) or stash center if inventory is full.
        /// Never drops items onto the ground. Returns true if an action was taken.
        /// </summary>
        public static bool TryReleaseHeldCursorItem(GameController gc, Action<string>? log = null, bool allowUseItemCancel = false)
        {
            try
            {
                var ui = gc.IngameState?.IngameUi;
                var cur = ui?.Cursor;
                if (ui == null || cur == null) return false;
                bool holdingPhysical = cur.ChildCount > 0;
                bool strayAction = cur.Action != MouseActionType.Free;
                if (!holdingPhysical && (!allowUseItemCancel || !strayAction)) return false;

                var windowRect = gc.Window.GetWindowRectangle();
                if (!holdingPhysical)
                {
                    log?.Invoke($"[SAFETY] Canceling stray cursor mode ({cur.Action})");
                    BotInput.RightClick(new Vector2(windowRect.X + windowRect.Width * 0.5f, windowRect.Y + windowRect.Height * 0.35f));
                    return true;
                }

                // Physical item held on cursor — make sure Inventory is open so we can place it safely
                if (ui.InventoryPanel?.IsVisible != true)
                {
                    log?.Invoke($"[SAFETY] Opening inventory (I) to safely release held cursor item (cc={cur.ChildCount})");
                    BotInput.PressKey(Keys.I);
                    return true;
                }

                // Try larger footprints first so even 2x4 gear doesn't fail on an edge cell; maps fall through safely
                foreach (var (sx, sy) in new[] { (2, 4), (2, 3), (2, 2), (1, 1) })
                {
                    if (TryBuildInventoryDropMoves(gc, windowRect,
                        new List<(Vector2, int, int)> { (Vector2.Zero, sx, sy) }, out var freeSlot) && freeSlot.Count > 0)
                    {
                        var dest = freeSlot[0].To;
                        BotInput.ClickRealHold(dest, hoverMs: 60, holdMs: 50);
                        log?.Invoke($"[SAFETY] Released held cursor item (cc={cur.ChildCount}) into free inventory cell ({dest.X - windowRect.X:F0},{dest.Y - windowRect.Y:F0}, fit={sx}x{sy})");
                        return true;
                    }
                }

                // Inventory completely full — if stash is visible, click stash center to drop item there
                if (ui.StashElement?.IsVisible == true)
                {
                    var stashRect = ui.StashElement.GetClientRect();
                    if (stashRect.Width > 50 && stashRect.Height > 50)
                    {
                        var sAbs = new Vector2(windowRect.X + stashRect.Center.X, windowRect.Y + stashRect.Center.Y);
                        BotInput.ClickRealHold(sAbs, hoverMs: 60, holdMs: 50);
                        log?.Invoke($"[SAFETY] Inventory full — released held cursor item (cc={cur.ChildCount}) into stash center");
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // =================================================================
        // Map Crafting (Alch / Regal / Scour+Alch / Chaos Reroll)
        // =================================================================

        private const string PathWisdom            = "CurrencyIdentification";
        private const string PathAlchemy           = "CurrencyUpgradeToRare";
        private const string PathRegal             = "CurrencyUpgradeMagicToRare";
        private const string PathScouring          = "CurrencyConvertToNormal";
        private const string PathChaos             = "CurrencyRerollRare";
        private const string PathTransmutation     = "CurrencyUpgradeToMagic";
        private const string PathAlteration        = "CurrencyRerollMagic";
        private const string PathExalted           = "CurrencyAddModToRare";
        private const string PathVaal              = "CurrencyCorrupt";
        // Exact path suffix for standard Cartographer's Chisel ONLY — avoids matching Maven's Chisels
        // (e.g. CurrencyMapQualityCurrency, CurrencyMapQualityScarabs).
        private const string PathChiselExactSuffix = "/CurrencyMapQuality";
        private bool _exaltedUnavailable;
        private bool _chiselMissingLogged;

        private static string MapCurrencyPathToFriendlyName(string path)
        {
            if (path.Contains("CurrencyUpgradeToRare", StringComparison.OrdinalIgnoreCase)) return "Orb of Alchemy";
            if (path.Contains("CurrencyConvertToNormal", StringComparison.OrdinalIgnoreCase)) return "Orb of Scouring";
            if (path.Contains("CurrencyIdentification", StringComparison.OrdinalIgnoreCase)) return "Scroll of Wisdom";
            if (path.Contains("CurrencyPortal", StringComparison.OrdinalIgnoreCase)) return "Portal Scroll";
            if (path.Contains("CurrencyAddModToRare", StringComparison.OrdinalIgnoreCase)) return "Exalted Orb";
            if (path.Contains("CurrencyCorrupt", StringComparison.OrdinalIgnoreCase)) return "Vaal Orb";
            if (path.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase)) return "Chaos Orb";
            return "";
        }

        private StashResult TickCraftMap(GameController gc)
        {
            if (AtlasCraft != null)
                return TickCraftAtlasMap(gc, AtlasCraft);

            var stashEl = gc.IngameState.IngameUi.StashElement;
            if (stashEl?.IsVisible != true)
            {
                Status = "Stash closed during map craft";
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            if (IsAsyncStashStepRunning || BotInput.IsBatchRunning)
                return StashResult.InProgress;

            // Confirm actual currency consumption after the previous craft step finished
            if (!string.IsNullOrEmpty(_pendingSpentOrbName))
            {
                int afterCount = CountInventoryItems(gc, PathExalted);
                if (_pendingSpentOrbName == "Exalted Orb" && afterCount < _pendingSpentOrbBefore)
                    OnCurrencySpent?.Invoke("Exalted Orb", Math.Max(1, _pendingSpentOrbBefore - afterCount));
                _pendingSpentOrbName = null;
                _pendingSpentOrbBefore = 0;
            }

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < Math.Max(ActionCooldownMs, 300))
                return StashResult.InProgress;

            // Find the highest-tier map in player inventory (include corrupted unidentified so Vaal brick detection runs)
            var invMaps = GetUsableInventoryMaps(gc, allowUnidentifiedCorrupted: true);
            if (invMaps.Count == 0)
            {
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }
            SortInventoryMapsForCrafting(invMaps, DangerousMapModsCsv, AllowUnidentifiedCorrupted, RequireDeliriumMirror);
            var target = invMaps[0];
            if (!AllowMapTierFallback && MinMapTier > 0 && target.Tier < MinMapTier)
            {
                Log?.Invoke($"[CraftMap] Skipping low-tier T{target.Tier} map (strict T{MinMapTier}+ mode) — stashing it");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }
            var mapEntity = target.Entity;

            var hasMods = mapEntity.TryGetComponent<Mods>(out var mods);
            var rarity = hasMods ? mods.ItemRarity : ItemRarity.Normal;
            var identified = !hasMods || mods.Identified;
            var checker = new MapModChecker(DangerousMapModsCsv);
            var (isSafe, badMods) = checker.CheckMap(mapEntity);

            // Corrupted maps cannot be modified — verify Vaal did not brick it!
            if (IsCorruptedItem(mapEntity))
            {
                string? brickReason = null;
                if (target.Tier > 16)
                    brickReason = $"upgraded to T{target.Tier} Nightmare";
                else if (identified && !isSafe)
                    brickReason = $"dangerous mod(s): {string.Join(", ", badMods)}";
                else if (!identified && !AllowUnidentifiedCorrupted)
                    brickReason = "corrupted unidentified (disallowed)";
                else if (identified && rarity != ItemRarity.Rare)
                    brickReason = $"corrupted {rarity} (not Rare)";

                if (brickReason != null)
                {
                    _vaaledBrickedMapAddrs.Add(mapEntity.Address);
                    LastMapCraftBricked = true;
                    Log?.Invoke($"[CraftMap] Vaal BRICKED T{target.Tier} ({brickReason}) — stashing bricked map to dump tab!");
                    Status = $"Bricked T{target.Tier} ({brickReason}) — stashing";
                    _craftCompleted = true;
                    EnterStorePhase(gc);
                    return StashResult.InProgress;
                }

                string okNote = !identified ? "corrupted unid (+30% IIQ)" : $"corrupted Rare ({mods?.ExplicitMods?.Count ?? 0} mods, safe)";
                Log?.Invoke($"[CraftMap] T{target.Tier} map READY ({okNote})");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            bool selfRollDelirium = RequireDeliriumMirror && !PreserveExistingMapMods;
            int maxSteps = selfRollDelirium ? 400 : MaxCraftStepsPerMap;
            if (_craftStepsTaken >= maxSteps)
            {
                Log?.Invoke($"[CraftMap] Reached max craft steps ({maxSteps}) on T{target.Tier} map — proceeding");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            int mapQuality = GetMapQuality(mapEntity);
            bool needsChisel = !PreserveExistingMapMods && UseChisels && !_chiselUnavailable && identified && mapQuality < 20;

            // PreserveExistingMapMods (e.g. Delirium Mirror T16): NEVER Scour/Alch/Chaos/Chisel/Vaal!
            // Only Exalt 4-5 mod safe Rare maps to 6 mods; if an Exalt hits a dangerous mod, stash for resale.
            if (PreserveExistingMapMods)
            {
                if (!identified || rarity != ItemRarity.Rare || !isSafe ||
                    (RequireDeliriumMirror && (MapModChecker.IsDeliriousMap(mapEntity) || !MapModChecker.HasDeliriumMirrorMod(mapEntity))))
                {
                    string reason = !isSafe
                        ? $"dangerous mod after Exalt ({string.Join(", ", badMods)})"
                        : "does not match Delirium Mirror requirements";
                    Log?.Invoke($"[CraftMap] PreserveMods: stashing T{target.Tier} map for resale ({reason}) — NEVER rerolling!");
                    _vaaledBrickedMapAddrs.Add(mapEntity.Address);
                    LastMapCraftBricked = true;
                    _craftCompleted = true;
                    EnterStorePhase(gc);
                    return StashResult.InProgress;
                }
            }

            int mapIiq = 0;
            bool lowQuantity = false;
            if (!PreserveExistingMapMods && identified && rarity == ItemRarity.Rare && isSafe && MinMapQuantity > 0)
            {
                mapIiq = MapModChecker.GetItemQuantity(mapEntity);
                if (mapIiq == 0 && (mods?.ExplicitMods?.Count ?? 0) >= 3)
                {
                    if (!_loggedZeroIiqDiag)
                    {
                        _loggedZeroIiqDiag = true;
                        Log?.Invoke($"[CraftMap][DIAG] Map IIQ read as 0% on {mods!.ExplicitMods.Count}-mod Rare T{target.Tier} — skipping MinMapQuantity ({MinMapQuantity}%) to protect Chaos Orbs. Sources: {MapModChecker.DescribeQuantitySources(mapEntity)}");
                    }
                }
                else if (mapIiq < MinMapQuantity)
                {
                    lowQuantity = true;
                }
            }

            bool missingDeliriumMirror = selfRollDelirium &&
                (MapModChecker.IsDeliriousMap(mapEntity) || !MapModChecker.HasDeliriumMirrorMod(mapEntity));
            int explicitModCount = mods?.ExplicitMods?.Count ?? 0;
            bool exaltAllowedByPrice = IsExaltAllowedByPrice(MaxExaltPriceChaos, CurrentExaltPriceChaos);
            if (UseExaltedOrbs && explicitModCount < 6 && !exaltAllowedByPrice && !_loggedExaltPriceSkip)
            {
                _loggedExaltPriceSkip = true;
                Log?.Invoke($"[CraftMap] Skipping Exalted Orb slam: live price {CurrentExaltPriceChaos:F1}c > MaxExaltPriceChaos ({MaxExaltPriceChaos}c)");
            }
            bool needsExalted = UseExaltedOrbs && exaltAllowedByPrice && !_exaltedUnavailable && !missingDeliriumMirror && explicitModCount < 6;
            bool needsVaal = !PreserveExistingMapMods && UseVaalOrbs && !_vaalUnavailable;

            // Goal: Rare, Safe, Delirium Mirror (when required), Chiselled (if enabled & available), meets MinMapQuantity, Exalted (to 6 mods), and Vaaled (if enabled & available)!
            if (identified && rarity == ItemRarity.Rare && isSafe && !missingDeliriumMirror && !needsChisel && !lowQuantity && !needsExalted && !needsVaal)
            {
                if (_craftStepsTaken > 0)
                {
                    var iiqNote = mapIiq > 0 ? $", IIQ={mapIiq}%" : "";
                    var qNote = mapQuality > 0 ? $", Q={mapQuality}%" : "";
                    var mirNote = selfRollDelirium ? ", Mirror=OK" : "";
                    Log?.Invoke($"[CraftMap] T{target.Tier} Rare map ready (safe{mirNote}{iiqNote}{qNote} after {_craftStepsTaken} step(s))");
                }
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            // Record current visible tab as searched
            string? currentTabName = GetCurrentStashTabName(gc);
            if (!string.IsNullOrEmpty(currentTabName))
                _craftSearchedTabs.Add(currentTabName);

            // Pick the best available currency orb for the current map state
            string? orbPath = null;
            string orbLabel = "";
            Vector2? orbPos = null;

            if (!identified)
            {
                orbPos = FindCurrencyPos(gc, PathWisdom);
                orbPath = PathWisdom;
                orbLabel = "Scroll of Wisdom";
            }
            else if (needsChisel)
            {
                orbPos = FindCurrencyPos(gc, PathChiselExactSuffix, exactEnd: true);
                if (orbPos.HasValue)
                {
                    orbPath = PathChiselExactSuffix;
                    orbLabel = $"Cartographer's Chisel (Q={mapQuality}%)";
                }
                else if (TrySwitchToNextCraftTab(gc, "Cartographer's Chisel"))
                {
                    return StashResult.InProgress;
                }
                else
                {
                    // No standard Chisels found — disable chiseling for this map and log once per session
                    _chiselUnavailable = true;
                    if (!_chiselMissingLogged)
                    {
                        _chiselMissingLogged = true;
                        Log?.Invoke($"[CraftMap] No standard Cartographer's Chisels found — continuing T{target.Tier} without chisels (logged once)");
                    }
                    return StashResult.InProgress;
                }
            }
            else if (rarity == ItemRarity.Normal)
            {
                orbPos = FindCurrencyPos(gc, PathAlchemy);
                if (orbPos.HasValue) { orbPath = PathAlchemy; orbLabel = "Orb of Alchemy"; }
                else
                {
                    // Only fall back to Transmutation after checking other currency tabs for Alchemy
                    if (TrySwitchToNextCraftTab(gc, "Orb of Alchemy"))
                        return StashResult.InProgress;
                    orbPos = FindCurrencyPos(gc, PathTransmutation);
                    if (orbPos.HasValue) { orbPath = PathTransmutation; orbLabel = "Orb of Transmutation"; }
                }
            }
            else if (rarity == ItemRarity.Magic)
            {
                if (selfRollDelirium)
                {
                    // Self-rolling Delirium Mirror: Scour -> Alchemy (never waste a Regal Orb)
                    if (FindCurrencyPos(gc, PathScouring).HasValue && FindCurrencyPos(gc, PathAlchemy).HasValue)
                    {
                        orbPos = FindCurrencyPos(gc, PathScouring);
                        orbPath = PathScouring;
                        orbLabel = "Orb of Scouring (for Alch -> Mirror)";
                    }
                    else if (TrySwitchToNextCraftTab(gc, "Orb of Scouring / Alchemy"))
                    {
                        return StashResult.InProgress;
                    }
                    else
                    {
                        OutOfCraftingCurrency = true;
                        MissingCraftingOrbName = FindCurrencyPos(gc, PathScouring).HasValue ? "Orb of Alchemy" : "Orb of Scouring";
                        MarkExternalCraftingOrbNeeded(MissingCraftingOrbName);
                        Log?.Invoke($"[CraftMap] Missing {MissingCraftingOrbName} for Scour+Alch Delirium roll — deferring to Faustus");
                        _craftCompleted = true;
                        EnterStorePhase(gc);
                        return StashResult.InProgress;
                    }
                }
                else
                {
                    // Prefer Regal Orb; fallback Scouring (if Alchemy exists); fallback Alteration if dangerous
                    orbPos = FindCurrencyPos(gc, PathRegal);
                    if (orbPos.HasValue) { orbPath = PathRegal; orbLabel = "Regal Orb"; }
                    else if (FindCurrencyPos(gc, PathScouring).HasValue && FindCurrencyPos(gc, PathAlchemy).HasValue)
                    {
                        orbPos = FindCurrencyPos(gc, PathScouring);
                        orbPath = PathScouring;
                        orbLabel = "Orb of Scouring (for Alch)";
                    }
                    else if (TrySwitchToNextCraftTab(gc, "Regal/Alchemy Orb"))
                    {
                        return StashResult.InProgress;
                    }
                    else if (!isSafe)
                    {
                        orbPos = FindCurrencyPos(gc, PathAlteration);
                        if (orbPos.HasValue) { orbPath = PathAlteration; orbLabel = "Orb of Alteration"; }
                    }
                    else
                    {
                        Log?.Invoke($"[CraftMap] No Regal/Scour+Alch available for T{target.Tier} Magic map — running Magic as-is");
                        _craftCompleted = true;
                        EnterStorePhase(gc);
                        return StashResult.InProgress;
                    }
                }
            }
            else if (rarity == ItemRarity.Rare && (!isSafe || lowQuantity || missingDeliriumMirror))
            {
                string rerollReason = !isSafe
                    ? string.Join(", ", badMods)
                    : missingDeliriumMirror
                        ? "no Delirium Mirror"
                        : $"IIQ {mapIiq}% < {MinMapQuantity}%";

                if (selfRollDelirium)
                {
                    // Self-rolling Delirium Mirror: strictly Scour + Alchemy loop (user request)
                    if (FindCurrencyPos(gc, PathScouring).HasValue && FindCurrencyPos(gc, PathAlchemy).HasValue)
                    {
                        orbPos = FindCurrencyPos(gc, PathScouring);
                        orbPath = PathScouring;
                        orbLabel = $"Orb of Scouring (reroll: {rerollReason})";
                    }
                    else if (TrySwitchToNextCraftTab(gc, "Orb of Scouring / Alchemy"))
                    {
                        return StashResult.InProgress;
                    }
                    else
                    {
                        OutOfCraftingCurrency = true;
                        MissingCraftingOrbName = FindCurrencyPos(gc, PathScouring).HasValue ? "Orb of Alchemy" : "Orb of Scouring";
                        MarkExternalCraftingOrbNeeded(MissingCraftingOrbName);
                        Log?.Invoke($"[CraftMap] Missing {MissingCraftingOrbName} for Scour+Alch Delirium roll — deferring to Faustus");
                        _craftCompleted = true;
                        EnterStorePhase(gc);
                        return StashResult.InProgress;
                    }
                }
                else
                {
                    // Dangerous mods or low IIQ: prefer Chaos Orb, fallback Scouring + Alchemy
                    orbPos = FindCurrencyPos(gc, PathChaos);
                    if (orbPos.HasValue) { orbPath = PathChaos; orbLabel = $"Chaos Orb (reroll: {rerollReason})"; }
                    else if (FindCurrencyPos(gc, PathScouring).HasValue && FindCurrencyPos(gc, PathAlchemy).HasValue)
                    {
                        orbPos = FindCurrencyPos(gc, PathScouring);
                        orbPath = PathScouring;
                        orbLabel = $"Orb of Scouring (reroll: {rerollReason})";
                    }
                    else if (TrySwitchToNextCraftTab(gc, "Chaos Orb"))
                    {
                        return StashResult.InProgress;
                    }
                }
            }
            else if (rarity == ItemRarity.Rare && isSafe && !needsChisel && !lowQuantity && needsExalted)
            {
                orbPos = FindCurrencyPos(gc, PathExalted);
                if (orbPos.HasValue)
                {
                    orbPath = PathExalted;
                    orbLabel = $"Exalted Orb ({explicitModCount}->6 mods)";
                }
                else if (TrySwitchToNextCraftTab(gc, "Exalted Orb"))
                {
                    return StashResult.InProgress;
                }
                else
                {
                    _exaltedUnavailable = true;
                    OutOfCraftingCurrency = true;
                    MissingCraftingOrbName = "Exalted Orb";
                    MarkExternalCraftingOrbNeeded("Exalted Orb");
                    Log?.Invoke($"[CraftMap] No Exalted Orbs found — proceeding on T{target.Tier} Rare map (Faustus will restock)");
                    return StashResult.InProgress;
                }
            }
            else if (rarity == ItemRarity.Rare && isSafe && !needsChisel && !lowQuantity && !needsExalted && needsVaal)
            {
                orbPos = FindCurrencyPos(gc, PathVaal);
                if (orbPos.HasValue)
                {
                    orbPath = PathVaal;
                    orbLabel = "Vaal Orb";
                }
                else if (TrySwitchToNextCraftTab(gc, "Vaal Orb"))
                {
                    return StashResult.InProgress;
                }
                else
                {
                    _vaalUnavailable = true;
                    OutOfCraftingCurrency = true;
                    MissingCraftingOrbName = "Vaal Orb";
                    MarkExternalCraftingOrbNeeded("Vaal Orb");
                    Log?.Invoke($"[CraftMap] No Vaal Orbs found — running safe T{target.Tier} Rare map as-is (Faustus will restock)");
                    return StashResult.InProgress;
                }
            }

            if (!orbPos.HasValue || orbPath == null)
            {
                if (!string.IsNullOrEmpty(orbLabel) && TrySwitchToNextCraftTab(gc, orbLabel))
                    return StashResult.InProgress;

                OutOfCraftingCurrency = true;
                MissingCraftingOrbName = orbLabel ?? "";
                Log?.Invoke($"[CraftMap] Out of crafting currency ({(badMods.Count > 0 ? "bad mods: " + string.Join(",", badMods) : rarity.ToString())}, missing={orbLabel}) — proceeding");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            var windowRect = gc.Window.GetWindowRectangle();
            var mapRect = target.Slot.GetClientRect();
            var mapAbsPos = new Vector2(windowRect.X + mapRect.Center.X, windowRect.Y + mapRect.Center.Y);

            _craftStepRunning = true;
            _craftStepsTaken++;
            _phaseStartTime = DateTime.Now;
            if (orbPath == PathExalted)
            {
                _pendingSpentOrbName = "Exalted Orb";
                _pendingSpentOrbBefore = CountInventoryItems(gc, PathExalted);
            }
            Log?.Invoke($"[CraftMap] Step {_craftStepsTaken}: applying {orbLabel} to T{target.Tier} ({rarity})");
            Status = $"Crafting T{target.Tier} map: {orbLabel}";
            _craftTask = DoCraftStepAsync(gc, orbPos.Value, mapAbsPos);
            return StashResult.InProgress;
        }

        /// <summary>
        /// PoE 3.30 Atlas Progression crafting state machine:
        ///   - White  (T1-T5)  : Transmute (or Alch if UseAlchemyForWhiteMaps) + safe mod check
        ///   - Yellow (T6-T10) : Rare (Alch / Regal / Scour+Alch / Chaos) + safe mod check
        ///   - Red    (T11-T16): Safe Rare -> Vaal Orb (Corrupted Rare) + strict Vaal-brick check
        ///   - Unique          : Identify + safe mod check
        /// Never hangs on missing currency; always stashes Vaal-bricked maps for retry.
        /// </summary>
        private StashResult TickCraftAtlasMap(GameController gc, AtlasCraftConfig cfg)
        {
            var stashEl = gc.IngameState.IngameUi.StashElement;
            if (stashEl?.IsVisible != true)
            {
                Status = "[Atlas] Stash closed during map craft";
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            if (IsAsyncStashStepRunning || BotInput.IsBatchRunning)
                return StashResult.InProgress;

            // Confirm actual currency consumption after the previous craft step finished
            if (!string.IsNullOrEmpty(_pendingSpentOrbName))
            {
                int afterCount = CountInventoryItems(gc, PathExalted);
                if (_pendingSpentOrbName == "Exalted Orb" && afterCount < _pendingSpentOrbBefore)
                    OnCurrencySpent?.Invoke("Exalted Orb", Math.Max(1, _pendingSpentOrbBefore - afterCount));
                _pendingSpentOrbName = null;
                _pendingSpentOrbBefore = 0;
            }

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < Math.Max(ActionCooldownMs, 320))
                return StashResult.InProgress;

            // Locate the map we are actively crafting (prefer tracked address/slot so a Vaal-mutated map is always caught!)
            (ServerInventory.InventSlotItem Slot, Entity Entity, int Tier)? target = null;
            var invItems = GetInventorySlotItems(gc);
            if (invItems != null && (_atlasCraftTargetAddr != 0 || _atlasCraftSlotX >= 0))
            {
                foreach (var slot in invItems)
                {
                    var ent = slot?.Item;
                    if (ent == null || cfg.BrickedMapAddresses.Contains(ent.Address)) continue;
                    bool isMap = ent.Path?.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) == true ||
                                 ent.TryGetComponent<MapKey>(out _);
                    if (!isMap) continue;

                    if ((_atlasCraftTargetAddr != 0 && ent.Address == _atlasCraftTargetAddr) ||
                        (_atlasCraftSlotX >= 0 && slot!.PosX == _atlasCraftSlotX && slot.PosY == _atlasCraftSlotY))
                    {
                        target = (slot!, ent, GetMapTier(ent));
                        break;
                    }
                }
            }

            target ??= FindBestAtlasInventoryMap(gc, cfg, requireNotBricked: false);
            if (target == null)
            {
                LastAtlasCraftOutcome = AtlasCraftOutcome.NoSuitableMap;
                LastAtlasCraftReason = $"No map in inventory to craft for '{cfg.TargetMapName}'";
                Log?.Invoke($"[Atlas][Craft] {LastAtlasCraftReason}");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            var mapSlot = target.Value.Slot;
            var mapEntity = target.Value.Entity;
            _atlasCraftTargetAddr = mapEntity.Address;
            _atlasCraftSlotX = mapSlot.PosX;
            _atlasCraftSlotY = mapSlot.PosY;

            // Record current visible tab as searched for crafting currency
            string? currentTabName = GetCurrentStashTabName(gc);
            if (!string.IsNullOrEmpty(currentTabName))
                _craftSearchedTabs.Add(currentTabName);

            // Scan currency availability in currently visible stash tab + player inventory
            var posWisdom    = FindCurrencyPos(gc, PathWisdom);
            var posTransmute = FindCurrencyPos(gc, PathTransmutation);
            var posAlt       = FindCurrencyPos(gc, PathAlteration);
            var posAlch      = FindCurrencyPos(gc, PathAlchemy);
            var posRegal     = FindCurrencyPos(gc, PathRegal);
            var posScour     = FindCurrencyPos(gc, PathScouring);
            var posChaos     = FindCurrencyPos(gc, PathChaos);
            var posVaal      = FindCurrencyPos(gc, PathVaal);

            var avail = new AtlasCurrencyAvailability(
                HasWisdom: posWisdom.HasValue,
                HasTransmute: posTransmute.HasValue,
                HasAlteration: posAlt.HasValue,
                HasAlchemy: posAlch.HasValue,
                HasRegal: posRegal.HasValue,
                HasScouring: posScour.HasValue,
                HasChaos: posChaos.HasValue,
                HasVaal: posVaal.HasValue);

            var state = AtlasCraftPlanner.ReadMapState(mapEntity, cfg.TargetNodeBaseTier, cfg.DangerousModsCsv);
            var (action, reason) = AtlasCraftPlanner.Evaluate(state, cfg.Rules, avail, cfg.TargetNodeBaseTier);

            if (action == AtlasCraftAction.Ready)
            {
                LastAtlasCraftOutcome = AtlasCraftOutcome.Ready;
                LastAtlasCraftReason = reason;
                Log?.Invoke($"[Atlas][Craft] Ready for '{cfg.TargetMapName}' (T{state.EffectiveTier}, {state.Rarity}, corrupted={state.IsCorrupted}, steps={_craftStepsTaken}): {reason}");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            if (action == AtlasCraftAction.BrickDiscard)
            {
                cfg.BrickedMapAddresses.Add(mapEntity.Address);
                LastAtlasCraftOutcome = AtlasCraftOutcome.Bricked;
                LastAtlasCraftReason = reason;
                Log?.Invoke($"[Atlas][Craft] VAAL/MOD BRICK on '{cfg.TargetMapName}': {reason} — stashing bricked map");
                Status = $"[Atlas] Bricked map ({reason}) — stashing";
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            if (action == AtlasCraftAction.MissingCurrency)
            {
                if (TrySwitchToNextCraftTab(gc, reason))
                    return StashResult.InProgress;

                LastAtlasCraftOutcome = AtlasCraftOutcome.MissingCurrency;
                LastAtlasCraftReason = reason;
                Log?.Invoke($"[Atlas][Craft] Out of currency for '{cfg.TargetMapName}' (T{cfg.TargetNodeBaseTier}): {reason}");
                Status = $"[Atlas] {reason}";
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            if (_craftStepsTaken >= MaxCraftStepsPerMap)
            {
                cfg.BrickedMapAddresses.Add(mapEntity.Address);
                LastAtlasCraftOutcome = AtlasCraftOutcome.Bricked;
                LastAtlasCraftReason = $"Reached max craft steps ({MaxCraftStepsPerMap}) without safe Atlas roll";
                Log?.Invoke($"[Atlas][Craft] {LastAtlasCraftReason} on '{cfg.TargetMapName}' — stashing map to protect orbs");
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            Vector2? orbPos = action switch
            {
                AtlasCraftAction.Identify        => posWisdom,
                AtlasCraftAction.ApplyTransmute  => posTransmute,
                AtlasCraftAction.ApplyAlteration => posAlt,
                AtlasCraftAction.ApplyAlchemy    => posAlch,
                AtlasCraftAction.ApplyRegal      => posRegal,
                AtlasCraftAction.ApplyScouring   => posScour,
                AtlasCraftAction.ApplyChaos      => posChaos,
                AtlasCraftAction.ApplyVaal       => posVaal,
                _ => null,
            };

            if (!orbPos.HasValue)
            {
                if (TrySwitchToNextCraftTab(gc, reason))
                    return StashResult.InProgress;

                LastAtlasCraftOutcome = AtlasCraftOutcome.MissingCurrency;
                LastAtlasCraftReason = reason;
                _craftCompleted = true;
                EnterStorePhase(gc);
                return StashResult.InProgress;
            }

            var windowRect = gc.Window.GetWindowRectangle();
            var mapRect = mapSlot.GetClientRect();
            var mapAbsPos = new Vector2(windowRect.X + mapRect.Center.X, windowRect.Y + mapRect.Center.Y);

            _craftStepRunning = true;
            _craftStepsTaken++;
            _phaseStartTime = DateTime.Now;
            Log?.Invoke($"[Atlas][Craft] Step {_craftStepsTaken}: {action} on '{cfg.TargetMapName}' (T{state.EffectiveTier}, {state.Rarity}) — {reason}");
            Status = $"[Atlas] Crafting T{state.EffectiveTier}: {action}";
            _craftTask = DoCraftStepAsync(gc, orbPos.Value, mapAbsPos);
            return StashResult.InProgress;
        }

        private async Task DoCraftStepAsync(GameController gc, Vector2 orbAbsPos, Vector2 mapAbsPos)
        {
            var ct = BotInput.InputToken;
            bool leftDown = false;
            bool rightDown = false;
            try
            {
                // Right-click currency orb
                await BotInput.MoveCursorToPublic(orbAbsPos, ct);
                await Task.Delay(BotInput.RandSettle(), ct);
                if (ct.IsCancellationRequested) return;
                BotInput.RawRightDown("craft-orb");
                rightDown = true;
                await Task.Delay(BotInput.RandHold(), ct);
                BotInput.RawRightUp("craft-orb");
                rightDown = false;

                await Task.Delay(160, ct);
                // Note: in PoE 3.30, right-clicking a Scroll of Wisdom / Orb enters UseItem cursor
                // mode without necessarily incrementing Cursor.ChildCount — ALWAYS proceed to
                // left-click the target map instead of aborting early!
                await BotInput.MoveCursorToPublic(mapAbsPos, ct);
                await Task.Delay(BotInput.RandSettle(), ct);
                if (ct.IsCancellationRequested) return;
                BotInput.RawLeftDown("craft-apply");
                leftDown = true;
                await Task.Delay(BotInput.RandHold(), ct);
                BotInput.RawLeftUp("craft-apply");
                leftDown = false;

                await Task.Delay(200, ct);
                bool cleared = true;
                try
                {
                    var cur = gc.IngameState.IngameUi.Cursor;
                    cleared = cur == null || (cur.ChildCount == 0 && cur.Action == MouseActionType.Free);
                }
                catch { }

                if (!cleared)
                {
                    var curCheck = gc.IngameState.IngameUi.Cursor;
                    // If an item (e.g., the map itself!) was accidentally picked up onto the cursor,
                    // left-click back onto its slot so we NEVER close Stash holding the map on cursor!
                    if (curCheck != null && curCheck.ChildCount > 0)
                    {
                        await BotInput.MoveCursorToPublic(mapAbsPos, ct);
                        await Task.Delay(BotInput.RandSettle(), ct);
                        if (ct.IsCancellationRequested) return;
                        BotInput.RawLeftDown("craft-return-map");
                        leftDown = true;
                        await Task.Delay(BotInput.RandHold(), ct);
                        BotInput.RawLeftUp("craft-return-map");
                        leftDown = false;
                        await Task.Delay(150, ct);
                    }
                    else
                    {
                        // Right-click to cancel UseItem currency cursor cleanly (without closing stash via Escape)
                        if (ct.IsCancellationRequested) return;
                        BotInput.RawRightDown("craft-cancel");
                        rightDown = true;
                        await Task.Delay(BotInput.RandHold(), ct);
                        BotInput.RawRightUp("craft-cancel");
                        rightDown = false;
                        await Task.Delay(120, ct);
                    }
                }

                // Wait briefly for server mod update to arrive
                await Task.Delay(250, ct);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (rightDown)
                    try { BotInput.RawRightUp("craft-cancel-up"); } catch { }
                if (leftDown)
                    try { BotInput.RawLeftUp("craft-cancel-up"); } catch { }
                _lastActionTime = DateTime.Now;
                _craftStepRunning = false;
                BotInput.NextActionAt = DateTime.Now.AddMilliseconds(BotInput.ActionCooldownMs);
            }
        }

        internal static bool MatchesCurrencyPath(string? path, string pattern, bool exactEnd)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(pattern)) return false;
            // Never match currency Shards (e.g. CurrencyUpgradeToRareShard / CurrencyIdentificationShard)
            // when looking for a whole currency orb (CurrencyUpgradeToRare / CurrencyIdentification)!
            if (!pattern.Contains("Shard", StringComparison.OrdinalIgnoreCase) &&
                path.Contains("Shard", StringComparison.OrdinalIgnoreCase))
                return false;
            return exactEnd
                ? path.EndsWith(pattern, StringComparison.OrdinalIgnoreCase)
                : path.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Search current visible stash tab first, then player inventory, for a currency orb.
        /// When exactEnd is true, requires the metadata path to end with currencyPathSubstring
        /// (e.g. "/CurrencyMapQuality" for standard Cartographer's Chisel, excluding Maven's Chisels).
        /// </summary>
        private static Vector2? FindCurrencyPos(GameController gc, string currencyPathSubstring, bool exactEnd = false)
        {
            try
            {
                var windowRect = gc.Window.GetWindowRectangle();

                // 1. Visible stash tab
                var stashItems = gc.IngameState.IngameUi.StashElement?.VisibleStash?.VisibleInventoryItems;
                if (stashItems != null)
                {
                    foreach (var item in stashItems)
                    {
                        var path = item.Entity?.Path;
                        if (MatchesCurrencyPath(path, currencyPathSubstring, exactEnd))
                        {
                            var rect = item.GetClientRect();
                            if (rect.Width > 0 && rect.Height > 0)
                                return new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                        }
                    }
                }

                // 2. Player inventory
                var invItems = GetInventorySlotItems(gc);
                if (invItems != null)
                {
                    foreach (var item in invItems)
                    {
                        var path = item.Item?.Path;
                        if (MatchesCurrencyPath(path, currencyPathSubstring, exactEnd))
                        {
                            var rect = item.GetClientRect();
                            if (rect.Width > 0 && rect.Height > 0)
                                return new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string? GetCurrentStashTabName(GameController gc)
        {
            try
            {
                var stash = gc.IngameState?.IngameUi?.StashElement;
                if (stash?.Inventories == null) return null;
                int idx = stash.IndexVisibleStash;
                if (idx >= 0 && idx < stash.Inventories.Count)
                    return stash.Inventories[idx]?.TabName;
            }
            catch { }
            return null;
        }

        private string _craftLastSearchCategory = "";

        /// <summary>
        /// Switch to the next unsearched stash tab likely to hold crafting currency
        /// (Currency stash tab -> tab "1" -> DumpTab -> SuppliesTab -> remaining tabs if <= 8).
        /// Returns true if a tab switch was initiated.
        /// </summary>
        private bool TrySwitchToNextCraftTab(GameController gc, string neededLabel)
        {
            try
            {
                if (!string.Equals(_craftLastSearchCategory, neededLabel, StringComparison.OrdinalIgnoreCase))
                {
                    _craftLastSearchCategory = neededLabel;
                    _craftSearchedTabs.Clear();
                    var cur = GetCurrentStashTabName(gc);
                    if (!string.IsNullOrEmpty(cur))
                        _craftSearchedTabs.Add(cur);
                }

                var stashEl = gc.IngameState?.IngameUi?.StashElement;
                var allNames = stashEl?.Inventories?.Select(i => i?.TabName ?? "").Where(n => !string.IsNullOrEmpty(n)).ToList();
                if (allNames == null || allNames.Count == 0) return false;

                var priority = new List<string>();

                // 1. Official Currency Stash Tab from ServerData
                var serverTabs = gc.IngameState?.ServerData?.PlayerStashTabs;
                if (serverTabs != null)
                {
                    foreach (var t in serverTabs)
                    {
                        if (t != null && !string.IsNullOrEmpty(t.Name) &&
                            (t.TabType.ToString().Contains("Currency", StringComparison.OrdinalIgnoreCase) ||
                             t.Name.Contains("Currency", StringComparison.OrdinalIgnoreCase)))
                        {
                            if (!priority.Contains(t.Name, StringComparer.OrdinalIgnoreCase))
                                priority.Add(t.Name);
                        }
                    }
                }

                // 2. Common tabs: "1", primary StoreTabName ("2"), WithdrawTabName ("3")
                var primaryStoreTab = _storeTabQueue.Count > 0 ? _storeTabQueue[0] : StoreTabName;
                foreach (var fallback in new[] { "1", primaryStoreTab, WithdrawTabName })
                {
                    if (!string.IsNullOrWhiteSpace(fallback) &&
                        allNames.Contains(fallback, StringComparer.OrdinalIgnoreCase) &&
                        !priority.Contains(fallback, StringComparer.OrdinalIgnoreCase))
                    {
                        priority.Add(fallback);
                    }
                }

                // 3. If the player has a compact stash (<= 8 tabs), check any remaining tabs too
                if (allNames.Count <= 8)
                {
                    foreach (var n in allNames)
                    {
                        if (!priority.Contains(n, StringComparer.OrdinalIgnoreCase))
                            priority.Add(n);
                    }
                }

                foreach (var tabName in priority)
                {
                    if (_craftSearchedTabs.Contains(tabName)) continue;
                    _craftSearchedTabs.Add(tabName);
                    _pendingTabSwitch = tabName;
                    _afterTabSwitch = StashPhase.CraftMap;
                    _phase = StashPhase.SwitchToCraftTab;
                    _phaseStartTime = DateTime.Now;
                    Status = $"Checking tab '{tabName}' for {neededLabel}";
                    return true;
                }
            }
            catch { }
            return false;
        }

        // =================================================================
        // Incubator Application
        // =================================================================

        /// <summary>Whether the incubator batch is currently running.</summary>
        private bool _incubatorBatchRunning;

        private StashResult TickApplyIncubators(GameController gc)
        {
            // Stash must stay open for incubator right-click
            if (gc.IngameState.IngameUi.StashElement?.IsVisible != true)
            {
                Status = "Stash closed — skipping incubators";
                _phase = StashPhase.CloseStash;
                _phaseStartTime = DateTime.Now;
                return StashResult.InProgress;
            }

            // Wait for batch to finish
            if (IsAsyncStashStepRunning || BotInput.IsBatchRunning)
                return StashResult.InProgress;

            // Confirm actual currency consumption after the previous craft step finished
            if (!string.IsNullOrEmpty(_pendingSpentOrbName))
            {
                int afterCount = CountInventoryItems(gc, PathExalted);
                if (_pendingSpentOrbName == "Exalted Orb" && afterCount < _pendingSpentOrbBefore)
                    OnCurrencySpent?.Invoke("Exalted Orb", Math.Max(1, _pendingSpentOrbBefore - afterCount));
                _pendingSpentOrbName = null;
                _pendingSpentOrbBefore = 0;
            }

            // If batch already ran, move to close
            if (_incubatorsApplied > 0)
            {
                Status = $"Applied {_incubatorsApplied} incubators — closing stash";
                _phase = StashPhase.CloseStash;
                _phaseStartTime = DateTime.Now;
                return StashResult.InProgress;
            }

            // Check we have both incubators and empty equipment slots
            if (FindEquipmentSlotToApply(gc) == null)
            {
                Status = "All equipment has incubators — skipping";
                _phase = StashPhase.CloseStash;
                _phaseStartTime = DateTime.Now;
                return StashResult.InProgress;
            }

            if (FindIncubatorInStash(gc) == null)
            {
                Status = "No incubators in stash";
                _phase = StashPhase.CloseStash;
                _phaseStartTime = DateTime.Now;
                return StashResult.InProgress;
            }

            // Launch the async batch
            _incubatorBatchRunning = true;
            Status = "Applying incubators...";
            _incubatorTask = DoIncubatorBatch(gc);
            return StashResult.InProgress;
        }

        private async Task DoIncubatorBatch(GameController gc)
        {
            var ct = BotInput.InputToken;
            const int maxRetries = 3;
            const int maxIncubators = 10; // safety limit
            int applied = 0;
            bool leftDown = false;
            bool rightDown = false;
            bool escDown = false;

            try
            {
                for (int i = 0; i < maxIncubators; i++)
                {
                    if (ct.IsCancellationRequested) break;

                    // Find an incubator in stash
                    var incubatorPos = FindIncubatorInStash(gc);
                    if (incubatorPos == null) break;

                    // Find an equipment slot without incubator
                    var slotPos = FindEquipmentSlotToApply(gc);
                    if (slotPos == null) break;

                    // Right-click the incubator to pick it up
                    await BotInput.MoveCursorToPublic(incubatorPos.Value, ct);
                    await Task.Delay(BotInput.RandSettle(), ct);
                    if (ct.IsCancellationRequested) break;
                    BotInput.RawRightDown("incubator-pickup");
                    rightDown = true;
                    await Task.Delay(BotInput.RandHold(), ct);
                    BotInput.RawRightUp("incubator-pickup");
                    rightDown = false;

                    // Wait and verify cursor entered UseItem mode (NEVER left-click equipment unless UseItem is active!)
                    await Task.Delay(150, ct);
                    bool picked = false;
                    for (int retry = 0; retry < maxRetries; retry++)
                    {
                        try
                        {
                            var cur = gc.IngameState.IngameUi.Cursor;
                            picked = cur != null && cur.Action == MouseActionType.UseItem;
                        }
                        catch { }
                        if (picked) break;
                        await Task.Delay(100, ct);
                    }
                    if (!picked) break; // failed to enter UseItem mode — abort to protect equipped gear!

                    // Click the equipment slot to apply
                    await BotInput.MoveCursorToPublic(slotPos.Value, ct);
                    await Task.Delay(BotInput.RandSettle(), ct);
                    if (ct.IsCancellationRequested) break;
                    BotInput.RawLeftDown("incubator-apply");
                    leftDown = true;
                    await Task.Delay(BotInput.RandHold(), ct);
                    BotInput.RawLeftUp("incubator-apply");
                    leftDown = false;

                    // Wait and verify cursor is free (incubator applied; if an equipped item was accidentally picked up, put it right back!)
                    await Task.Delay(150, ct);
                    bool cleared = false;
                    for (int retry = 0; retry < maxRetries; retry++)
                    {
                        try
                        {
                            var cur = gc.IngameState.IngameUi.Cursor;
                            cleared = cur == null || (cur.ChildCount == 0 && cur.Action == MouseActionType.Free);
                        }
                        catch { }
                        if (cleared) break;
                        await Task.Delay(100, ct);
                    }

                    if (cleared)
                    {
                        applied++;
                        Status = $"Applied incubator {applied}";
                    }
                    else
                    {
                        var curAfter = gc.IngameState.IngameUi.Cursor;
                        if (curAfter != null && curAfter.ChildCount > 0)
                        {
                            // Put item right back into the same equipment slot — NEVER drop equipped gear!
                            await BotInput.MoveCursorToPublic(slotPos.Value, ct);
                            await Task.Delay(BotInput.RandSettle(), ct);
                            if (ct.IsCancellationRequested) break;
                            BotInput.RawLeftDown("incubator-return-gear");
                            leftDown = true;
                            await Task.Delay(BotInput.RandHold(), ct);
                            BotInput.RawLeftUp("incubator-return-gear");
                            leftDown = false;
                            await Task.Delay(150, ct);
                        }
                        else
                        {
                            BotInput.RawRightDown("incubator-cancel");
                            rightDown = true;
                            await Task.Delay(BotInput.RandHold(), ct);
                            BotInput.RawRightUp("incubator-cancel");
                            rightDown = false;
                            await Task.Delay(100, ct);
                        }
                        break;
                    }

                    // Short delay between incubators
                    await Task.Delay(BotInput.ActionCooldownMs, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (rightDown)
                    try { BotInput.RawRightUp("incubator-cancel-up"); } catch { }
                if (leftDown)
                    try { BotInput.RawLeftUp("incubator-cancel-up"); } catch { }
                if (escDown)
                    try { BotInput.RawKeyUp(Keys.Escape, "Escape incubator-cancel-up"); } catch { }
                _incubatorsApplied = applied;
                _incubatorBatchRunning = false;
                BotInput.NextActionAt = DateTime.Now.AddMilliseconds(BotInput.ActionCooldownMs);
            }
        }

        /// <summary>
        /// Find an incubator item in the currently visible stash tab.
        /// Returns absolute screen position for clicking, or null if none found.
        /// </summary>
        private Vector2? FindIncubatorInStash(GameController gc)
        {
            try
            {
                var items = gc.IngameState.IngameUi.StashElement.VisibleStash?.VisibleInventoryItems;
                if (items == null) return null;

                foreach (var item in items)
                {
                    if (item.Entity?.Path != null && item.Entity.Path.Contains("/CurrencyIncubation"))
                    {
                        var rect = item.GetClientRect();
                        var windowRect = gc.Window.GetWindowRectangle();
                        return new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Equipment slot positions as fractions of the InventoryPanel rect.
        /// Weapon1 and Offhand1 are intentionally excluded to guarantee weapons/quivers can never be unequipped.
        /// </summary>
        private static readonly Dictionary<InventorySlotE, (float X, float Y)> SlotRelativePos = new()
        {
            { InventorySlotE.Helm1,       (0.5000f, 0.1486f) },
            { InventorySlotE.Amulet1,     (0.6541f, 0.2213f) },
            { InventorySlotE.BodyArmour1, (0.5000f, 0.2819f) },
            { InventorySlotE.Ring1,       (0.3444f, 0.2824f) },
            { InventorySlotE.Ring2,       (0.6541f, 0.2824f) },
            { InventorySlotE.Gloves1,     (0.3045f, 0.3671f) },
            { InventorySlotE.Belt1,       (0.5000f, 0.3917f) },
            { InventorySlotE.Boots1,      (0.6940f, 0.3671f) },
        };

        /// <summary>
        /// Find an equipped item that doesn't have an incubator applied.
        /// Uses ServerData to identify which slots need incubators, then computes
        /// click position from panel-relative coordinates (no UI element index lookup).
        /// </summary>
        private Vector2? FindEquipmentSlotToApply(GameController gc)
        {
            try
            {
                var inventories = gc.IngameState.ServerData?.PlayerInventories;
                if (inventories == null) return null;

                var panel = gc.IngameState.IngameUi.InventoryPanel;
                if (panel == null || !panel.IsVisible) return null;

                var panelRect = panel.GetClientRect();
                var windowRect = gc.Window.GetWindowRectangle();

                foreach (var invHolder in inventories)
                {
                    var inv = invHolder.Inventory;
                    if (inv == null || !SlotRelativePos.TryGetValue(inv.InventSlot, out var relPos)) continue;
                    if (inv.Items.Count != 1) continue;

                    var equippedItem = inv.Items.FirstOrDefault();
                    if (equippedItem == null) continue;

                    if (equippedItem.TryGetComponent<Mods>(out var mods))
                    {
#pragma warning disable CS0612 // ExileCore 330.11 has no replacement property for Mods.IncubatorName yet
                        if (!string.IsNullOrEmpty(mods.IncubatorName))
                            continue; // already has incubator
#pragma warning restore CS0612
                    }

                    // Compute absolute click position from panel-relative coordinates
                    var screenX = panelRect.X + panelRect.Width * relPos.X;
                    var screenY = panelRect.Y + panelRect.Height * relPos.Y;
                    return new Vector2(windowRect.X + screenX, windowRect.Y + screenY);
                }
            }
            catch { }
            return null;
        }

        private Entity? FindStashEntity(GameController gc)
        {
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Type == EntityType.Stash && entity.IsTargetable)
                    return entity;
            }
            return null;
        }

        /// <summary>
        /// Debug overlay: draws rects around stash items and equipment slots with index IDs.
        /// Call from BotCore.Render() when stash is open to diagnose incubator click targets.
        /// </summary>
        public void RenderDebugIncubators(ExileCore.Graphics g, GameController gc)
        {
            try
            {
                var windowRect = gc.Window.GetWindowRectangle();
                float yOffset = 200f;

                // === Stash items ===
                var stashItems = gc.IngameState.IngameUi.StashElement?.VisibleStash?.VisibleInventoryItems;
                if (stashItems != null)
                {
                    g.DrawText("=== STASH ITEMS ===", new Vector2(10, yOffset), SharpDX.Color.Cyan);
                    yOffset += 18;

                    int idx = 0;
                    foreach (var item in stashItems)
                    {
                        var rect = item.GetClientRect();
                        var path = item.Entity?.Path ?? "null";
                        bool isIncubator = path.Contains("/CurrencyIncubation");

                        // Draw rect outline on-screen (client-relative, no window offset needed for DrawBox)
                        var drawRect = new RectangleF(rect.X, rect.Y, rect.Width, rect.Height);
                        var color = isIncubator ? SharpDX.Color.LimeGreen : new SharpDX.Color(255, 255, 255, 60);
                        g.DrawBox(drawRect, new SharpDX.Color(color.R, color.G, color.B, (byte)40));
                        // Border
                        g.DrawBox(new RectangleF(rect.X, rect.Y, rect.Width, 1), color);
                        g.DrawBox(new RectangleF(rect.X, rect.Y + rect.Height - 1, rect.Width, 1), color);
                        g.DrawBox(new RectangleF(rect.X, rect.Y, 1, rect.Height), color);
                        g.DrawBox(new RectangleF(rect.X + rect.Width - 1, rect.Y, 1, rect.Height), color);

                        // Index label on the item
                        g.DrawText($"{idx}", new Vector2(rect.X + 2, rect.Y + 2), SharpDX.Color.Yellow);

                        // Absolute click position (what we'd actually click)
                        var absX = windowRect.X + rect.Center.X;
                        var absY = windowRect.Y + rect.Center.Y;

                        // Short path name
                        var shortPath = path.Length > 40 ? "..." + path.Substring(path.Length - 37) : path;

                        // Side panel text
                        var label = isIncubator ? "[INCUB] " : "";
                        g.DrawText($"#{idx} {label}{shortPath}  rect=({rect.X:F0},{rect.Y:F0},{rect.Width:F0},{rect.Height:F0})  abs=({absX:F0},{absY:F0})",
                            new Vector2(10, yOffset), isIncubator ? SharpDX.Color.LimeGreen : SharpDX.Color.White);
                        yOffset += 15;
                        idx++;
                    }
                }

                // === Equipment slots (panel-relative positions) ===
                yOffset += 10;
                g.DrawText("=== EQUIPMENT SLOTS (panel-relative) ===", new Vector2(10, yOffset), SharpDX.Color.Cyan);
                yOffset += 18;

                var inventories = gc.IngameState.ServerData?.PlayerInventories;
                var panel = gc.IngameState.IngameUi.InventoryPanel;

                if (inventories != null && panel != null)
                {
                    var panelRect = panel.GetClientRect();
                    g.DrawText($"Panel rect=({panelRect.X:F0},{panelRect.Y:F0},{panelRect.Width:F0},{panelRect.Height:F0})", new Vector2(10, yOffset), SharpDX.Color.Gray);
                    yOffset += 15;

                    foreach (var kvp in SlotRelativePos)
                    {
                        var slotEnum = kvp.Key;
                        var relPos = kvp.Value;

                        // Find the inventory for this slot
                        string incubName = "?";
                        bool hasItem = false;
                        foreach (var invHolder in inventories)
                        {
                            var inv = invHolder.Inventory;
                            if (inv?.InventSlot != slotEnum) continue;
                            hasItem = inv.Items.Count > 0;
                            if (hasItem)
                            {
                                var equippedItem = inv.Items.FirstOrDefault();
                                if (equippedItem?.TryGetComponent<Mods>(out var mods) == true)
                                {
#pragma warning disable CS0612 // ExileCore 330.11 has no replacement property for Mods.IncubatorName yet
                                    incubName = string.IsNullOrEmpty(mods.IncubatorName) ? "NONE" : mods.IncubatorName;
#pragma warning restore CS0612
                                }
                                else
                                    incubName = "no-mods";
                            }
                            else
                            {
                                incubName = "empty";
                            }
                            break;
                        }

                        // Compute screen position from panel-relative coords
                        var screenX = panelRect.X + panelRect.Width * relPos.X;
                        var screenY = panelRect.Y + panelRect.Height * relPos.Y;
                        var hasIncub = incubName != "NONE" && incubName != "empty" && incubName != "no-mods" && incubName != "?";
                        var slotColor = !hasItem ? SharpDX.Color.Gray
                            : hasIncub ? SharpDX.Color.Orange
                            : SharpDX.Color.LimeGreen;

                        // Draw crosshair at computed click position
                        const float crossSize = 8f;
                        g.DrawBox(new RectangleF(screenX - crossSize, screenY, crossSize * 2, 1), slotColor);
                        g.DrawBox(new RectangleF(screenX, screenY - crossSize, 1, crossSize * 2), slotColor);

                        // Label at position
                        g.DrawText(slotEnum.ToString().Replace("1", ""), new Vector2(screenX + 4, screenY - 8), SharpDX.Color.Yellow);

                        var absPos = new Vector2(windowRect.X + screenX, windowRect.Y + screenY);
                        g.DrawText($"{slotEnum} rel=({relPos.X:F3},{relPos.Y:F3}) incub={incubName}  abs=({absPos.X:F0},{absPos.Y:F0})",
                            new Vector2(10, yOffset), slotColor);
                        yOffset += 15;
                    }
                }
                else
                {
                    g.DrawText("InventoryPanel or ServerData not available", new Vector2(10, yOffset), SharpDX.Color.Red);
                    yOffset += 15;
                }
            }
            catch (Exception ex)
            {
                g.DrawText($"IncubatorDebug error: {ex.Message}", new Vector2(10, 200), SharpDX.Color.Red);
            }
        }
    }

    public enum StashPhase
    {
        Idle,
        NavigateToStash,
        OpenStash,
        SwitchToStoreTab,
        StoreItems,
        SwitchToWithdrawTab,
        WithdrawItems,
        SwitchToCraftTab,
        CraftMap,
        ApplyIncubators,
        CloseStash,
    }

    public enum StashResult
    {
        None,
        InProgress,
        Succeeded,
        Failed,
    }
}
