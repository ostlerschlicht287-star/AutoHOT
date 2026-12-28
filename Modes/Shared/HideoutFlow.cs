using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.MemoryObjects;
using AutoExile.Systems;
using System.Numerics;

namespace AutoExile.Modes.Shared
{
    /// <summary>
    /// Shared hideout flow: settle → stash → open map via MapDevice → enter portal.
    /// Used by BlightMode and SimulacrumMode to replace 5 duplicated hideout methods.
    /// </summary>
    public class HideoutFlow
    {
        private HideoutPhase _phase = HideoutPhase.Idle;
        private DateTime _phaseStartTime = DateTime.Now;
        private DateTime _lastActionTime = DateTime.MinValue;
        private DateTime _lastSafetyCursorActionAt = DateTime.MinValue;
        private bool _mapDeviceFailed;

        // Configuration set via Start()
        private Func<Element, bool>? _mapFilter;
        private Func<ServerInventory.InventSlotItem, bool>? _stashItemFilter;
        private string? _targetMapName;
        private string? _inventoryFragmentPath;
        private int _minMapTier;
        private int _stashItemThreshold; // only stash when item count >= this (0 = always stash)
        private string? _dumpTabName;
        private string? _backupDumpTabs;
        private string? _resourceTabName;
        private string? _withdrawFragmentPath;
        private int _fragmentStock; // target number of fragments to maintain in inventory
        private int _minFragments; // minimum fragments needed to open (0 = any amount works)

        // Multi-item withdrawal (Wave Farming uses this for scarabs + portal scrolls
        // + maps in one stash trip). Mutually exclusive with the single _withdrawFragmentPath
        // path — when both are set, the list wins.
        private IReadOnlyList<(string PathSubstring, int Count)>? _withdrawList;

        // Scarab path substrings to insert into the map device after the map is loaded.
        // Set by Wave Farming; null/empty for Boss/Sim (they don't use scarabs).
        private IReadOnlyList<string>? _scarabPaths;

        // Map crafting (Alch / Regal / Scour+Alch / Chaos reroll dangerous mods / IIQ / Chisels / Vaal)
        private bool _craftMaps;
        private string? _dangerousMapMods;
        private int _minMapQuantity;
        private bool _useChisels;
        private bool _useVaalOrbs;
        private bool _allowUnidentifiedCorrupted = true;
        private int _vaalBrickRetries;
        private const int MaxVaalBrickRetriesPerVisit = 4;
        private AtlasCraftConfig? _atlasCraft;

        private const float BasePortalTimeoutSeconds = 55f;
        private const float NoPortalTimeoutSeconds = 10f;
        private const float MapDeviceRetrySeconds = 10f;
        private const float ActionCooldownMs = 200f;
        private const float RestockRetryCooldownSeconds = 45f;
        private const float FaustusLiquidateCooldownSeconds = 180f;
        private const float FaustusFailBackoffSeconds = 600f;
        private DateTime _noPortalSince = DateTime.MinValue;
        private DateTime _portalInteractStartedAt = DateTime.MinValue;
        private DateTime _lastRestockFailedAt = DateTime.MinValue;
        private DateTime _lastFaustusFailedAt = DateTime.MinValue;
        private DateTime _lastFaustusLiquidateAt = DateTime.MinValue;
        private int _mapsSinceFaustusLiquidate;
        private int _missingMapRetries;
        private int _stashFailRetries;
        private int _consecutiveNavTimeouts;
        private int _stashFullFailStreak;
        private DateTime _stashFullPauseUntil = DateTime.MinValue;
        private int _preMapInvRetries;
        private string? _homeHideoutName;
        private DateTime _lastForeignHideoutCmdAt = DateTime.MinValue;
        private bool _visitedForeignHideoutViaTrade;

        // Multi-round MapTrade restock campaign (for accounts without paid Currency tab:
        // withdraw ~200 Chaos Orbs from Stash into inventory -> buy maps -> stash maps & refill 200c -> repeat until batch done)
        private const int TradeCarryChaosTarget = 200;
        private const int MaxRestockChaosRounds = 8;
        private int _restockRemainingMaps;
        private int _restockBuyMinTier = 16;
        private int _restockChaosRounds;
        private int _restockTotalBought;
        private bool _tradeChaosStashRunning;

        public string Status { get; private set; } = "";
        public bool IsActive => _phase != HideoutPhase.Idle;
        public bool IsPortalReentry => _phase == HideoutPhase.EnterPortal;
        public bool IsRestockingMaps => _phase == HideoutPhase.RestockMaps || _phase == HideoutPhase.PrepareTradeChaos;
        public bool IsLiquidatingAtFaustus => _phase == HideoutPhase.FaustusLiquidate;
        public AtlasCraftOutcome LastAtlasCraftOutcome { get; private set; } = AtlasCraftOutcome.None;
        public string LastAtlasCraftReason { get; private set; } = "";
        public string LastMapDeviceFailure { get; private set; } = "";

        /// <summary>
        /// Start a full hideout flow: settle → stash → open map → enter portal.
        /// </summary>
        public void Start(Func<Element, bool> mapFilter,
            Func<ServerInventory.InventSlotItem, bool>? stashItemFilter = null,
            string? targetMapName = null, int minMapTier = 0,
            string? inventoryFragmentPath = null,
            int stashItemThreshold = 0,
            string? dumpTabName = null,
            string? resourceTabName = null,
            string? withdrawFragmentPath = null,
            int fragmentStock = 0,
            int minFragments = 1,
            IReadOnlyList<(string PathSubstring, int Count)>? withdrawList = null,
            IReadOnlyList<string>? scarabPaths = null,
            bool craftMaps = false,
            string? dangerousMapMods = null,
            string? backupDumpTabs = null,
            int minMapQuantity = 0,
            bool useChisels = false,
            bool useVaalOrbs = false,
            bool allowUnidentifiedCorrupted = true,
            AtlasCraftConfig? atlasCraft = null)
        {
            _mapFilter = mapFilter;
            _stashItemFilter = stashItemFilter;
            _targetMapName = targetMapName;
            _inventoryFragmentPath = inventoryFragmentPath;
            _minMapTier = minMapTier;
            _stashItemThreshold = stashItemThreshold;
            _dumpTabName = dumpTabName;
            _backupDumpTabs = backupDumpTabs;
            _resourceTabName = resourceTabName;
            _withdrawFragmentPath = withdrawFragmentPath;
            _fragmentStock = fragmentStock;
            _minFragments = minFragments;
            _withdrawList = withdrawList != null && withdrawList.Count > 0 ? withdrawList : null;
            _scarabPaths = scarabPaths != null && scarabPaths.Count > 0 ? scarabPaths : null;
            _craftMaps = craftMaps;
            _dangerousMapMods = dangerousMapMods;
            _minMapQuantity = minMapQuantity;
            _useChisels = useChisels;
            _useVaalOrbs = useVaalOrbs;
            _allowUnidentifiedCorrupted = allowUnidentifiedCorrupted;
            _vaalBrickRetries = 0;
            _atlasCraft = atlasCraft;
            LastAtlasCraftOutcome = AtlasCraftOutcome.None;
            LastAtlasCraftReason = "";
            LastMapDeviceFailure = "";
            _phase = HideoutPhase.Settle;
            _phaseStartTime = DateTime.Now;
            _mapDeviceFailed = false;
            _stashFailRetries = 0;
            _consecutiveNavTimeouts = 0;
            Status = "Hideout — settling";
        }

        /// <summary>
        /// Start portal re-entry flow (after death): find portal → navigate → click.
        /// </summary>
        public void StartPortalReentry()
        {
            _mapFilter = null;
            _phase = HideoutPhase.EnterPortal;
            _phaseStartTime = DateTime.Now;
            _noPortalSince = DateTime.MinValue;
            _portalInteractStartedAt = DateTime.MinValue;
            Status = "Re-entering map via portal";
        }

        /// <summary>
        /// Tick the hideout flow. Returns a signal for the mode to act on.
        /// </summary>
        public HideoutSignal Tick(BotContext ctx)
        {
            // Global hideout safety: ALWAYS dismiss "You cannot drop that item here. Destroy it instead?" via KEEP
            // (never DESTROY) and return any physical item stuck on the cursor back to inventory before acting.
            if (ctx.Game?.IngameState?.IngameUi != null &&
                (DateTime.Now - _lastSafetyCursorActionAt).TotalMilliseconds >= 450)
            {
                if (StashSystem.TryDismissCannotDropPopup(ctx.Game, ctx.Log))
                {
                    _lastSafetyCursorActionAt = DateTime.Now;
                    Status = "Dismissed 'cannot drop' popup (KEEP)";
                    return HideoutSignal.InProgress;
                }
                // During Stash phase, StashSystem intentionally holds UseItem currency for crafting/incubators;
                // outside Stash (or before closing stash), any held cursor item or stray cursor mode must be cleared.
                if (_phase != HideoutPhase.Stash &&
                    StashSystem.TryReleaseHeldCursorItem(ctx.Game, ctx.Log, allowUseItemCancel: true))
                {
                    _lastSafetyCursorActionAt = DateTime.Now;
                    Status = "Returning held item from cursor to inventory";
                    return HideoutSignal.InProgress;
                }
            }

            switch (_phase)
            {
                case HideoutPhase.Settle:
                    return TickSettle(ctx);
                case HideoutPhase.Stash:
                    return TickStash(ctx);
                case HideoutPhase.FaustusLiquidate:
                    return TickFaustusLiquidate(ctx);
                case HideoutPhase.PrepareTradeChaos:
                    return TickPrepareTradeChaos(ctx);
                case HideoutPhase.RestockMaps:
                    return TickRestockMaps(ctx);
                case HideoutPhase.OpenMap:
                    return TickOpenMap(ctx);
                case HideoutPhase.EnterPortal:
                    return TickEnterPortal(ctx);
                default:
                    return HideoutSignal.InProgress;
            }
        }

        public void Cancel()
        {
            _phase = HideoutPhase.Idle;
            _mapFilter = null;
            _stashItemFilter = null;
            _targetMapName = null;
            _inventoryFragmentPath = null;
            _minMapTier = 0;
            _stashItemThreshold = 0;
            _dumpTabName = null;
            _backupDumpTabs = null;
            _resourceTabName = null;
            _withdrawFragmentPath = null;
            _fragmentStock = 0;
            _minFragments = 1;
            _withdrawList = null;
            _scarabPaths = null;
            _craftMaps = false;
            _dangerousMapMods = null;
            _minMapQuantity = 0;
            _useChisels = false;
            _atlasCraft = null;
            LastAtlasCraftOutcome = AtlasCraftOutcome.None;
            LastAtlasCraftReason = "";
            LastMapDeviceFailure = "";
            _mapDeviceFailed = false;
            _missingMapRetries = 0;
            _stashFailRetries = 0;
            _consecutiveNavTimeouts = 0;
            _preMapInvRetries = 0;
            _noPortalSince = DateTime.MinValue;
            _portalInteractStartedAt = DateTime.MinValue;
            Status = "";
        }

        // ── Phases ──

        private static bool IsInventoryMapQualifying(
            ExileCore.PoEMemory.MemoryObjects.Entity entity,
            int tier,
            int minTier,
            string dangerousModsCsv,
            bool allowUnidCorrupted,
            bool requireDeliriumMirror,
            bool requireMirrorPreRolled = true)
        {
            if (tier < minTier || tier > 16) return false;
            if (requireDeliriumMirror)
            {
                if (StashSystem.IsCorruptedItem(entity)) return false;
                if (MapModChecker.IsMirroredMap(entity) || MapModChecker.HasMapInfluence(entity) || MapModChecker.IsDeliriousMap(entity)) return false;
                if (requireMirrorPreRolled)
                {
                    if (!entity.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var m) ||
                        !m.Identified || m.ItemRarity != ExileCore.Shared.Enums.ItemRarity.Rare)
                        return false;
                    if (!MapModChecker.HasDeliriumMirrorMod(entity)) return false;
                    return new MapModChecker(dangerousModsCsv).IsSafe(entity);
                }
                return true;
            }
            return !StashSystem.IsCorruptedItem(entity) ||
                   StashSystem.IsReadyCorruptedMap(entity, tier, dangerousModsCsv, allowUnidCorrupted);
        }

        private HideoutSignal TickSettle(BotContext ctx)
        {
            var elapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;
            if (elapsed < ctx.Settings.AreaSettleSeconds.Value)
            {
                Status = $"Hideout — waiting for game state ({elapsed:F1}s)";
                return HideoutSignal.InProgress;
            }

            // Detect being stranded in another player's hideout (e.g. seller's Undercity Hideout after MapTrade)
            // and immediately type /hideout instead of wasting 85s timing out at their stash/map device!
            var curHideout = ctx.Game.Area?.CurrentArea;
            if (curHideout != null && curHideout.IsHideout && !string.IsNullOrWhiteSpace(curHideout.Name))
            {
                if (string.IsNullOrEmpty(_homeHideoutName) && !_visitedForeignHideoutViaTrade)
                {
                    _homeHideoutName = curHideout.Name;
                }
                else if (!string.IsNullOrEmpty(_homeHideoutName) &&
                         !string.Equals(curHideout.Name, _homeHideoutName, StringComparison.OrdinalIgnoreCase))
                {
                    if ((DateTime.Now - _lastForeignHideoutCmdAt).TotalSeconds >= 5.0 &&
                        BotInput.CanAct && !BotInput.IsBatchRunning)
                    {
                        if (BotInput.SendChatCommand("/hideout"))
                        {
                            _lastForeignHideoutCmdAt = DateTime.Now;
                            ctx.Log($"[Hideout] In foreign hideout '{curHideout.Name}' (home='{_homeHideoutName}') — returning via /hideout");
                        }
                    }
                    Status = $"Returning from foreign hideout '{curHideout.Name}' (/hideout)";
                    return HideoutSignal.InProgress;
                }
                else if (string.Equals(curHideout.Name, _homeHideoutName, StringComparison.OrdinalIgnoreCase))
                {
                    _visitedForeignHideoutViaTrade = false;
                }
            }

            // ── Multi-item path (Wave Farming / Atlas Progression) ─────────
            bool hasAtlasMapInInv = _atlasCraft != null &&
                StashSystem.FindBestAtlasInventoryMap(ctx.Game, _atlasCraft, requireNotBricked: true) != null;

            double liveExaltChaos = ctx.NinjaPrice.GetPrice("Exalted Orb", NinjaPriceCategory.Currency).MinChaosValue;
            int maxExaltPrice = ctx.Settings.MapRolling.MaxExaltPriceChaos.Value;
            bool effectiveUseExalt = _atlasCraft == null && ctx.Settings.MapRolling.UseExaltedOrbs.Value
                && StashSystem.IsExaltAllowedByPrice(maxExaltPrice, liveExaltChaos);
            bool preserveExistingModsCheck = _atlasCraft == null && ctx.Settings.MapRolling.PreserveExistingMapMods.Value;

            bool reqMirrorForCraft = _atlasCraft == null && ctx.Settings.MapRolling.RequireDeliriumMirror.Value;
            bool needCraft = _craftMaps && (_atlasCraft != null
                ? StashSystem.NeedsAtlasMapCrafting(ctx.Game, _atlasCraft)
                : StashSystem.NeedsMapCrafting(ctx.Game, _dangerousMapMods ?? "", _minMapQuantity, _useChisels, _useVaalOrbs, _allowUnidentifiedCorrupted,
                    useExaltedOrbs: effectiveUseExalt, preserveExistingMods: preserveExistingModsCheck,
                    requireDeliriumMirror: reqMirrorForCraft));

            bool needStore = false;
            int lootItems = StashSystem.CountNonMatchingItems(ctx.Game, _withdrawFragmentPath);
            if (StashSystem.HasStashableItems(ctx.Game, _stashItemFilter))
                needStore = _stashItemThreshold <= 0 || lootItems >= _stashItemThreshold;

            var effectiveWithdrawTab = !string.IsNullOrWhiteSpace(_resourceTabName)
                ? _resourceTabName
                : _atlasCraft?.MapStashTabName;

            int effectiveMinMapTier = Math.Max(_minMapTier, ctx.MapDevice.MinRequiredSlotTier);

            List<(string PathSubstring, int Count)>? activeWithdrawList = null;
            int totalNeededFromList = 0;
            if (_withdrawList != null && (!string.IsNullOrWhiteSpace(effectiveWithdrawTab) || _atlasCraft != null))
            {
                activeWithdrawList = new List<(string, int)>();
                foreach (var (path, target) in _withdrawList)
                {
                    bool isMapEntry = path.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase);
                    if (_atlasCraft != null && isMapEntry)
                    {
                        if (!hasAtlasMapInInv)
                        {
                            activeWithdrawList.Add((path, 1));
                            totalNeededFromList += 1;
                        }
                        continue;
                    }

                    // Skip non-map withdrawals if no resource tab is configured
                    if (string.IsNullOrWhiteSpace(effectiveWithdrawTab) &&
                        !path.Contains("Currency", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var have = isMapEntry && effectiveMinMapTier > 0
                        ? StashSystem.GetUsableInventoryMaps(ctx.Game).Count(m =>
                            IsInventoryMapQualifying(m.Entity, m.Tier, effectiveMinMapTier, _dangerousMapMods ?? "",
                                _allowUnidentifiedCorrupted, _atlasCraft == null && ctx.Settings.MapRolling.RequireDeliriumMirror.Value,
                                ctx.Settings.MapRolling.PreserveExistingMapMods.Value))
                        : StashSystem.CountInventoryItems(ctx.Game, path);
                    var need = target - have;
                    if (need > 0)
                    {
                        activeWithdrawList.Add((path, target));
                        totalNeededFromList += need;
                    }
                    else if (isMapEntry && target == 1 && (needStore || needCraft))
                    {
                        // Visit supplies tab too so we can swap up if a higher-tier map is available
                        activeWithdrawList.Add((path, target));
                    }
                }
                if (activeWithdrawList.Count == 0) activeWithdrawList = null; // fully stocked
            }

            // Count fragments and non-fragment loot in inventory (single-item path)
            int fragmentsInInventory = StashSystem.CountInventoryItems(ctx.Game, _withdrawFragmentPath);

            // Only withdraw when below minimum needed — don't top up each run
            bool usesFragments = !string.IsNullOrEmpty(_withdrawFragmentPath);
            int minNeeded = _minFragments > 0 ? _minFragments : 1;
            bool canWithdraw = usesFragments
                && !string.IsNullOrEmpty(_resourceTabName)
                && _fragmentStock > 0;
            bool needSingleWithdraw = canWithdraw && fragmentsInInventory < minNeeded;
            int withdrawNeeded = needSingleWithdraw ? _fragmentStock : 0;
            bool needMultiWithdraw = activeWithdrawList != null;
            bool needWithdraw = needSingleWithdraw || needMultiWithdraw;

            // Not enough fragments and no way to get more — signal stop (only for modes that use fragments)
            if (usesFragments && fragmentsInInventory < minNeeded && !canWithdraw)
            {
                Status = "No fragments in inventory";
                _phase = HideoutPhase.Idle;
                return HideoutSignal.NoFragments;
            }

            if (needWithdraw || needStore || needCraft)
            {
                _phase = HideoutPhase.Stash;
                _phaseStartTime = DateTime.Now;
                // Always supply dumpTab + stashItemFilter when crafting with Vaal (or Atlas Progression)
                // so a Vaal-bricked map is immediately stashed out of inventory in Store phase.
                bool requireDeliriumMirror = _atlasCraft == null && ctx.Settings.MapRolling.RequireDeliriumMirror.Value;
                bool preserveExistingMods = _atlasCraft == null && ctx.Settings.MapRolling.PreserveExistingMapMods.Value;
                bool allowStore = needStore || _atlasCraft != null || (_craftMaps && (_useVaalOrbs || preserveExistingMods))
                    || (ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value && effectiveMinMapTier >= 14);
                bool allowMapTierFallback = !(ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value && effectiveMinMapTier >= 14);
                ctx.Stash.FallbackMinMapTier = ctx.MapDevice.MinRequiredSlotTier;
                ctx.Stash.UseExaltedOrbs = _atlasCraft == null && ctx.Settings.MapRolling.UseExaltedOrbs.Value;
                ctx.Stash.MaxExaltPriceChaos = maxExaltPrice;
                ctx.Stash.CurrentExaltPriceChaos = liveExaltChaos;
                ctx.Stash.RequireDeliriumMirror = requireDeliriumMirror;
                ctx.Stash.PreserveExistingMapMods = preserveExistingMods;
                ctx.Stash.Start(
                    storeTabName:         allowStore   ? _dumpTabName          : null,
                    withdrawTabName:      needWithdraw ? effectiveWithdrawTab  : null,
                    // Single-item fields only used when there's no multi-item list.
                    withdrawFragmentPath: needMultiWithdraw ? null : (needSingleWithdraw ? _withdrawFragmentPath : null),
                    withdrawCount:        needMultiWithdraw ? 0    : withdrawNeeded,
                    itemFilter:           allowStore ? _stashItemFilter : (_ => false),
                    withdrawList:         activeWithdrawList,
                    minMapTier:           effectiveMinMapTier,
                    craftMaps:            _craftMaps,
                    dangerousMapModsCsv:  _dangerousMapMods,
                    log:                  ctx.Log,
                    backupStoreTabsCsv:   allowStore   ? _backupDumpTabs       : null,
                    minMapQuantity:       _minMapQuantity,
                    useChisels:           _useChisels,
                    useVaalOrbs:          _useVaalOrbs,
                    allowUnidentifiedCorrupted: _allowUnidentifiedCorrupted,
                    allowMapTierFallback: allowMapTierFallback,
                    atlasCraft:           _atlasCraft);
                var parts = new List<string>();
                if (needSingleWithdraw) parts.Add($"withdraw {withdrawNeeded} fragments");
                if (needMultiWithdraw)  parts.Add($"withdraw {totalNeededFromList} items ({activeWithdrawList!.Count} types)");
                if (needCraft) parts.Add(_atlasCraft != null ? $"atlas-craft {_atlasCraft.TargetMapName}" : "craft map");
                if (needStore) parts.Add($"stash {lootItems} loot items");
                Status = string.Join(" & ", parts);
                return HideoutSignal.InProgress;
            }

            // No items — open map
            _phase = HideoutPhase.OpenMap;
            _phaseStartTime = DateTime.Now;
            StartMapDevice(ctx);
            return HideoutSignal.InProgress;
        }

        private HideoutSignal TickStash(BotContext ctx)
        {
            var result = ctx.Stash.Tick(ctx.Game, ctx.Navigation);

            switch (result)
            {
                case StashResult.Succeeded:
                case StashResult.Failed:
                {
                    if (_atlasCraft != null)
                    {
                        LastAtlasCraftOutcome = ctx.Stash.LastAtlasCraftOutcome;
                        LastAtlasCraftReason = ctx.Stash.LastAtlasCraftReason;

                        if (LastAtlasCraftOutcome == AtlasCraftOutcome.Bricked)
                        {
                            Status = $"[Atlas] Map bricked ({LastAtlasCraftReason}) — retrying";
                            _phase = HideoutPhase.Idle;
                            return HideoutSignal.AtlasMapBricked;
                        }

                        if (LastAtlasCraftOutcome == AtlasCraftOutcome.MissingCurrency)
                        {
                            Status = $"[Atlas] Missing crafting currency ({LastAtlasCraftReason})";
                            _phase = HideoutPhase.Idle;
                            return HideoutSignal.AtlasMissingCurrency;
                        }

                        var invReadyMap = StashSystem.FindBestAtlasInventoryMap(ctx.Game, _atlasCraft, requireNotBricked: true);
                        if (LastAtlasCraftOutcome == AtlasCraftOutcome.NoSuitableMap && invReadyMap == null)
                        {
                            Status = $"[Atlas] No suitable map ({LastAtlasCraftReason})";
                            _phase = HideoutPhase.Idle;
                            return HideoutSignal.AtlasNoSuitableMap;
                        }

                        if (invReadyMap != null &&
                            !AtlasCraftPlanner.IsMapReadyForAtlasBonus(
                                invReadyMap.Value.Entity, _atlasCraft.TargetNodeBaseTier, _atlasCraft.Rules, _atlasCraft.DangerousModsCsv))
                        {
                            LastMapDeviceFailure = $"Inventory map T{invReadyMap.Value.Tier} did not finish Atlas crafting";
                            Status = $"[Atlas] {LastMapDeviceFailure}";
                            _phase = HideoutPhase.Idle;
                            return HideoutSignal.AtlasMapDeviceFailed;
                        }
                    }

                    // Verify we have enough fragments before proceeding to map device
                    if (!string.IsNullOrEmpty(_withdrawFragmentPath) && !string.IsNullOrEmpty(_resourceTabName))
                    {
                        int frags = StashSystem.CountInventoryItems(ctx.Game, _withdrawFragmentPath);
                        int needed = _minFragments > 0 ? _minFragments : 1;
                        if (frags < needed)
                        {
                            Status = $"Not enough fragments ({frags}/{needed}) — stopping";
                            _phase = HideoutPhase.Idle;
                            return HideoutSignal.NoFragments;
                        }
                    }

                    // If Vaal Orb bricked the map during Wave Farming crafting, it was just stashed
                    // into the dump tab during Store phase — loop back to Settle to pull the next T16!
                    int effectiveMinTier = Math.Max(_minMapTier, ctx.MapDevice.MinRequiredSlotTier);
                    if (_atlasCraft == null && ctx.Stash.LastMapCraftBricked)
                    {
                        _vaalBrickRetries++;
                        if (_vaalBrickRetries <= MaxVaalBrickRetriesPerVisit)
                        {
                            ctx.Log($"[Hideout] Bricked map stashed ({_vaalBrickRetries}/{MaxVaalBrickRetriesPerVisit}) — pulling next T{effectiveMinTier} map");
                            _phase = HideoutPhase.Settle;
                            _phaseStartTime = DateTime.Now;
                            Status = $"Vaal brick stashed — pulling next map ({_vaalBrickRetries}/{MaxVaalBrickRetriesPerVisit})";
                            break;
                        }
                        ctx.Log($"[Hideout] Reached max Vaal brick retries ({MaxVaalBrickRetriesPerVisit}) — checking restock/proceeding");
                    }

                    // Auto-buy T16 maps via PoE's in-game Market when stash has 0 maps >= MinMapTier
                    if (_atlasCraft == null
                        && effectiveMinTier > 0
                        && ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value)
                    {
                        bool reqMirror = ctx.Settings.MapRolling.RequireDeliriumMirror.Value;
                        int qualifiedInvMaps = StashSystem.GetUsableInventoryMaps(ctx.Game, _allowUnidentifiedCorrupted)
                            .Count(m => !ctx.Stash.IsBrickedMap(m.Entity.Address) &&
                                        IsInventoryMapQualifying(m.Entity, m.Tier, effectiveMinTier, _dangerousMapMods ?? "", _allowUnidentifiedCorrupted, reqMirror,
                                ctx.Settings.MapRolling.PreserveExistingMapMods.Value));
                        long gold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;
                        int minGold = ctx.Settings.MapRolling.AutoBuyMinGoldReserve.Value;
                        if (qualifiedInvMaps == 0 && (ctx.Stash.UsedMapTierFallback || ctx.Stash.LastMapCraftBricked) && gold >= minGold)
                        {
                            double sinceRestockFail = (DateTime.Now - _lastRestockFailedAt).TotalSeconds;
                            if (sinceRestockFail >= RestockRetryCooldownSeconds)
                            {
                                int batch = ctx.Settings.MapRolling.AutoBuyBatchCount.Value;
                                int buyMinTier = Math.Max(16, effectiveMinTier);
                                BeginMapRestockCampaign(ctx, buyMinTier, batch);
                                break;
                            }
                            else
                            {
                                // Avoid spamming MapDevice every 9s when 0 T16 maps exist and Market auto-buy is on cooldown
                                if (TryStartFaustusLiquidation(ctx, countMap: false))
                                    break;
                                double remain = Math.Max(1.0, RestockRetryCooldownSeconds - sinceRestockFail);
                                Status = $"0 T{effectiveMinTier}+ maps — Market auto-buy retry in {remain:F0}s";
                                _phase = HideoutPhase.Settle;
                                _phaseStartTime = DateTime.Now.AddSeconds(Math.Min(10.0, remain));
                                break;
                            }
                        }
                    }

                    int invReadyCheck = _atlasCraft == null && effectiveMinTier > 0
                        ? StashSystem.GetUsableInventoryMaps(ctx.Game, _allowUnidentifiedCorrupted).Count(m =>
                            !ctx.Stash.IsBrickedMap(m.Entity.Address) &&
                            IsInventoryMapQualifying(m.Entity, m.Tier, effectiveMinTier, _dangerousMapMods ?? "",
                                _allowUnidentifiedCorrupted, ctx.Settings.MapRolling.RequireDeliriumMirror.Value,
                                ctx.Settings.MapRolling.PreserveExistingMapMods.Value))
                        : 1;

                    if (invReadyCheck == 0 && _stashFailRetries < 2)
                    {
                        _stashFailRetries++;
                        ctx.Log($"[Hideout] 0 ready T{effectiveMinTier}+ maps in inventory after stash ({result}) — retrying stash ({_stashFailRetries}/2) before MapDevice");
                        _phase = HideoutPhase.Settle;
                        _phaseStartTime = DateTime.Now;
                        Status = $"No T{effectiveMinTier}+ map in inventory — retrying stash ({_stashFailRetries}/2)";
                        break;
                    }
                    if (result == StashResult.Failed)
                    {
                        ctx.Log($"[Hideout] Stash failed: {ctx.Stash.Status}");
                        if (ctx.Stash.Status.Contains("TIMEOUT after", StringComparison.OrdinalIgnoreCase))
                        {
                            _consecutiveNavTimeouts++;
                            if (_consecutiveNavTimeouts >= 2)
                            {
                                var pPos = ctx.Game.Player?.GridPosNum ?? Vector2.Zero;
                                var nudge = pPos + new Vector2((_consecutiveNavTimeouts % 2 == 0) ? 14f : -14f, 10f);
                                ctx.Navigation.MoveToward(ctx.Game, nudge);
                                ctx.Log($"[Hideout] Stash timeout streak ({_consecutiveNavTimeouts}) — issuing unstuck move");
                                if (_consecutiveNavTimeouts >= 3 && BotInput.SendChatCommand("/hideout"))
                                {
                                    ctx.Log("[Hideout] Stash timeout streak >= 3 — resetting instance via /hideout");
                                    _consecutiveNavTimeouts = 0;
                                }
                            }
                        }
                    }
                    else if (invReadyCheck > 0)
                    {
                        _stashFailRetries = 0;
                        _consecutiveNavTimeouts = 0;
                        _stashFullFailStreak = 0;
                    }

                    // P0-2 safety net: if every dump tab is full and Faustus couldn't free space,
                    // pause hideout loop for 120s instead of hammering WithdrawItems <-> MapDevice for 90 minutes!
                    if (ctx.Stash.AllDumpTabsFull && invReadyCheck == 0)
                    {
                        _stashFullFailStreak++;
                        if (_stashFullFailStreak >= 2 && DateTime.Now < _stashFullPauseUntil)
                        {
                            double waitLeft = (_stashFullPauseUntil - DateTime.Now).TotalSeconds;
                            Status = $"ALL dump tabs full — clear stash (retry in {waitLeft:F0}s)";
                            return HideoutSignal.InProgress;
                        }
                        if (_stashFullFailStreak >= 3)
                        {
                            _stashFullPauseUntil = DateTime.Now.AddSeconds(120);
                            _stashFullFailStreak = 1;
                            ctx.Log("[Hideout] ALL dump tabs full and Faustus freed 0 slots — pausing hideout loop 120s (clear stash manually)");
                            Status = "ALL dump tabs full — clear stash (paused 120s)";
                            return HideoutSignal.InProgress;
                        }
                    }
                    else
                    {
                        _stashFullFailStreak = 0;
                    }

                    if (TryStartFaustusLiquidation(ctx, countMap: true))
                        break;

                    Status = result == StashResult.Succeeded
                        ? $"Stash done ({ctx.Stash.ItemsStored} stored) — opening map"
                        : $"Stash issue: {ctx.Stash.Status} — opening map anyway";
                    _phase = HideoutPhase.OpenMap;
                    _phaseStartTime = DateTime.Now;
                    StartMapDevice(ctx);
                    break;
                }
                default:
                    Status = $"Stashing: {ctx.Stash.Status}";
                    break;
            }
            return HideoutSignal.InProgress;
        }

        private bool TryStartFaustusLiquidation(BotContext ctx, bool countMap, bool needChaos = false)
        {
            var faustusCfg = ctx.Settings.Faustus;
            if (countMap)
                _mapsSinceFaustusLiquidate++;

            bool overflowTrigger = ctx.Stash.AllDumpTabsFull;
            var externalMissingOrbs = ctx.Stash.GetExternalMissingCraftingOrbsSnapshot();
            string externalMissingOrb = externalMissingOrbs.FirstOrDefault() ?? "";
            bool hasExternalCraftNeed = externalMissingOrbs.Count > 0;
            bool craftTrigger = (ctx.Stash.OutOfCraftingCurrency || hasExternalCraftNeed) && faustusCfg.AutoRestockCraftingCurrency.Value;
            bool periodicTrigger = faustusCfg.LiquidateEveryNMaps.Value > 0 &&
                                   _mapsSinceFaustusLiquidate >= faustusCfg.LiquidateEveryNMaps.Value;
            string cfgThread = (ctx.Settings.MapDevice.ThreadName.Value ?? "").Trim();
            int cfgThreadCnt = ctx.Settings.MapDevice.ThreadCount.Value;
            int knownThreadStock = !string.IsNullOrEmpty(cfgThread) && cfgThreadCnt > 0
                ? ctx.MapDevice.GetKnownThreadStock(cfgThread) : -1;
            bool lowThreadTrigger = !string.IsNullOrEmpty(cfgThread) && cfgThreadCnt > 0 &&
                                    knownThreadStock >= 0 && knownThreadStock < Math.Max(30, cfgThreadCnt * 10);
            string rawMissingOrb = !string.IsNullOrWhiteSpace(ctx.Stash.MissingCraftingOrbName)
                ? ctx.Stash.MissingCraftingOrbName
                : externalMissingOrb;
            string missingOrb = externalMissingOrbs.Count > 1
                ? string.Join(", ", externalMissingOrbs)
                : (string.IsNullOrWhiteSpace(rawMissingOrb) ? "crafting currency" : rawMissingOrb);
            bool urgentCraftOrb = craftTrigger &&
                (hasExternalCraftNeed ||
                 string.Equals(rawMissingOrb, "Scroll of Wisdom", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Portal Scroll", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Orb of Alchemy", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Orb of Scouring", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Exalted Orb", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Vaal Orb", StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrWhiteSpace(rawMissingOrb));
            float effectiveCooldown = needChaos || urgentCraftOrb || lowThreadTrigger
                ? 25f
                : FaustusLiquidateCooldownSeconds;
            float effectiveFailBackoff = needChaos || urgentCraftOrb || lowThreadTrigger ? 90f : FaustusFailBackoffSeconds;
            bool faustusCooldownOk = (DateTime.Now - _lastFaustusLiquidateAt).TotalSeconds >= effectiveCooldown;
            bool faustusFailBackoffOk = (DateTime.Now - _lastFaustusFailedAt).TotalSeconds >= effectiveFailBackoff;
            long curGold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;

            if (_atlasCraft == null &&
                faustusCfg.EnableAutoLiquidate.Value &&
                faustusCooldownOk &&
                faustusFailBackoffOk &&
                curGold >= faustusCfg.MinGoldReserve.Value &&
                (needChaos || overflowTrigger || craftTrigger || lowThreadTrigger || periodicTrigger))
            {
                string reason = needChaos ? "out of Chaos Orbs for maps"
                              : overflowTrigger ? "stash full"
                              : lowThreadTrigger ? $"low {cfgThread} ({knownThreadStock} left)"
                              : craftTrigger ? $"out of {missingOrb}"
                              : $"periodic ({_mapsSinceFaustusLiquidate} maps)";
                ctx.Log($"[Hideout] Starting Faustus auto-liquidation (reason={reason}, gold={curGold})");
                _lastFaustusLiquidateAt = DateTime.Now;
                _mapsSinceFaustusLiquidate = 0;
                ctx.Faustus.StartLiquidation(restockCraft: craftTrigger || lowThreadTrigger, missingCraftOrb: lowThreadTrigger ? cfgThread : rawMissingOrb, needChaos: needChaos);
                _phase = HideoutPhase.FaustusLiquidate;
                _phaseStartTime = DateTime.Now;
                Status = ctx.Faustus.Status;
                return true;
            }
            return false;
        }

        private HideoutSignal TickFaustusLiquidate(BotContext ctx)
        {
            var res = ctx.Faustus.Tick(ctx);
            Status = ctx.Faustus.Status;

            switch (res)
            {
                case FaustusResult.Succeeded:
                    ctx.Stash.ClearExternalCraftingOrbNeeded();
                    if (_restockRemainingMaps > 0 && _restockChaosRounds < MaxRestockChaosRounds)
                    {
                        ctx.Log($"[Hideout] Faustus complete (trades={ctx.Faustus.TradesExecutedLastRun}, claimed={ctx.Faustus.OrdersClaimedLastRun}) — resuming MapTrade restock ({_restockRemainingMaps} maps left)");
                        _tradeChaosStashRunning = false;
                        _phase = HideoutPhase.PrepareTradeChaos;
                        _phaseStartTime = DateTime.Now;
                    }
                    else if (ctx.Faustus.TradesExecutedLastRun > 0 || ctx.Faustus.OrdersClaimedLastRun > 0)
                    {
                        ctx.Log($"[Hideout] Faustus complete (trades={ctx.Faustus.TradesExecutedLastRun}, claimed={ctx.Faustus.OrdersClaimedLastRun}) — stashing received currency & topping up Harvest orbs");
                        _phase = HideoutPhase.Settle;
                        _phaseStartTime = DateTime.Now;
                    }
                    else
                    {
                        _phase = HideoutPhase.OpenMap;
                        _phaseStartTime = DateTime.Now;
                        StartMapDevice(ctx);
                    }
                    break;
                case FaustusResult.Failed:
                    _lastFaustusFailedAt = DateTime.Now;
                    _restockRemainingMaps = 0;
                    _tradeChaosStashRunning = false;
                    bool wasUrgent = ctx.Stash.OutOfCraftingCurrency || ctx.Stash.GetExternalMissingCraftingOrbsSnapshot().Count > 0;
                    float loggedBackoff = wasUrgent ? 90f : FaustusFailBackoffSeconds;
                    ctx.Log($"[Hideout] Faustus liquidation skipped/failed ({ctx.Faustus.Status}) — backing off {loggedBackoff:F0}s, continuing to OpenMap");
                    _phase = HideoutPhase.OpenMap;
                    _phaseStartTime = DateTime.Now;
                    StartMapDevice(ctx);
                    break;
            }
            return HideoutSignal.InProgress;
        }

        private void BeginMapRestockCampaign(BotContext ctx, int buyMinTier, int batchCount)
        {
            _restockBuyMinTier = Math.Clamp(buyMinTier, 1, 16);
            _restockRemainingMaps = Math.Clamp(batchCount, 1, 30);
            _restockChaosRounds = 0;
            _restockTotalBought = 0;
            _tradeChaosStashRunning = false;
            _phase = HideoutPhase.PrepareTradeChaos;
            _phaseStartTime = DateTime.Now;
            Status = $"Preparing Chaos Orbs for Market restock ({_restockRemainingMaps} maps)";
        }

        private HideoutSignal TickPrepareTradeChaos(BotContext ctx)
        {
            int maxChaos = ctx.Settings.MapRolling.AutoBuyMaxChaosPerMap.Value;
            int minGold = ctx.Settings.MapRolling.AutoBuyMinGoldReserve.Value;
            long curGold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;

            if (_restockRemainingMaps <= 0 || _restockChaosRounds >= MaxRestockChaosRounds || curGold < minGold + 1500L)
            {
                ctx.Log($"[Hideout] Map restock campaign finished (bought={_restockTotalBought}, remaining={_restockRemainingMaps}, rounds={_restockChaosRounds}, gold={curGold}) — returning to settle");
                _restockRemainingMaps = 0;
                _tradeChaosStashRunning = false;
                _phase = HideoutPhase.Settle;
                _phaseStartTime = DateTime.Now;
                return HideoutSignal.InProgress;
            }

            // Target ~200 Chaos Orbs in inventory (10 stacks) so purchases in another player's hideout
            // work even without paid Currency Stash Tabs (regular tabs are not counted cross-instance!).
            int targetCarryChaos = Math.Min(TradeCarryChaosTarget, Math.Max(_restockRemainingMaps * maxChaos, maxChaos));

            if (!_tradeChaosStashRunning)
            {
                int invChaos = StashSystem.CountInventoryItems(ctx.Game, "CurrencyRerollRare");
                int invMaps = StashSystem.GetUsableInventoryMaps(ctx.Game, _allowUnidentifiedCorrupted).Count;
                int freeCells = StashSystem.CountFreeInventoryCells(ctx.Game);
                bool needStoreMaps = invMaps > 0;
                // After Faustus sells Divines -> Chaos (e.g. 1120c = 56 stacks), dump excess Chaos back to stash
                // keeping ONLY columns 0..1 (<= 10 stacks = 200c) so 45+ inventory slots stay free for maps!
                bool tooMuchChaos = invChaos > TradeCarryChaosTarget + 40 || freeCells < 24;
                bool needTopUpChaos = !tooMuchChaos && invChaos < Math.Min(targetCarryChaos - 20, targetCarryChaos);

                if (tooMuchChaos || needStoreMaps || needTopUpChaos)
                {
                    var effectiveWithdrawTab = !string.IsNullOrWhiteSpace(_resourceTabName)
                        ? _resourceTabName
                        : (!string.IsNullOrWhiteSpace(_dumpTabName) ? _dumpTabName : "1");
                    var withdrawChaosList = needTopUpChaos
                        ? new List<(string, int)> { ("CurrencyRerollRare", targetCarryChaos) }
                        : null;

                    ctx.Log($"[Hideout] Trade prep (round {_restockChaosRounds + 1}/{MaxRestockChaosRounds}): invChaos={invChaos}c -> target {targetCarryChaos}c, invMaps={invMaps}, free={freeCells} -> {(tooMuchChaos ? "trimming excess Chaos to ~200c" : "stashing & withdrawing Chaos")}");
                    ctx.Stash.Start(
                        storeTabName: _dumpTabName,
                        withdrawTabName: needTopUpChaos ? effectiveWithdrawTab : null,
                        withdrawList: withdrawChaosList,
                        itemFilter: si =>
                        {
                            var p = si.Item?.Path;
                            if (string.IsNullOrEmpty(p)) return true;
                            if (p.Contains("CurrencyPortal", StringComparison.OrdinalIgnoreCase)) return false;
                            if (p.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase))
                            {
                                // When trimming excess Faustus Chaos (e.g. 1120c), keep ONLY columns 0..1 (10 stacks = 200c)!
                                if (tooMuchChaos)
                                    return si.PosX >= 2;
                                return false;
                            }
                            return true;
                        },
                        craftMaps: false,
                        log: ctx.Log,
                        backupStoreTabsCsv: _backupDumpTabs);
                    _tradeChaosStashRunning = true;
                    Status = tooMuchChaos
                        ? $"Trade prep: stashing excess Chaos ({invChaos}c -> 200c)"
                        : $"Trade prep: withdrawing {targetCarryChaos}c ({invChaos}c in inv)";
                    return HideoutSignal.InProgress;
                }

                // Already have ~200c & plenty of free space — launch Market immediately!
                LaunchNextRestockRound(ctx, invChaos, maxChaos, minGold, curGold);
                return HideoutSignal.InProgress;
            }

            var stashRes = ctx.Stash.Tick(ctx.Game, ctx.Navigation);
            Status = $"Trade prep: {ctx.Stash.Status}";
            if (stashRes == StashResult.InProgress)
                return HideoutSignal.InProgress;

            _tradeChaosStashRunning = false;
            int readyChaos = StashSystem.CountInventoryItems(ctx.Game, "CurrencyRerollRare");
            if (readyChaos < maxChaos)
            {
                ctx.Log($"[Hideout] Only {readyChaos}c available across inventory + all stash tabs (< {maxChaos}c/map) — trying Faustus Divine->Chaos!");
                if (TryStartFaustusLiquidation(ctx, countMap: false, needChaos: true))
                    return HideoutSignal.InProgress;

                ctx.Log($"[Hideout] Cannot obtain Chaos via Faustus (bought {_restockTotalBought} maps so far) — ending restock campaign");
                _restockRemainingMaps = 0;
                _lastRestockFailedAt = DateTime.Now;
                _phase = _restockTotalBought > 0 ? HideoutPhase.Settle : HideoutPhase.OpenMap;
                _phaseStartTime = DateTime.Now;
                if (_phase == HideoutPhase.OpenMap)
                    StartMapDevice(ctx);
                return HideoutSignal.InProgress;
            }

            LaunchNextRestockRound(ctx, readyChaos, maxChaos, minGold, curGold);
            return HideoutSignal.InProgress;
        }

        private void LaunchNextRestockRound(BotContext ctx, int invChaos, int maxChaos, int minGold, long curGold)
        {
            _restockChaosRounds++;
            bool reqDeli = ctx.Settings.MapRolling.RequireDeliriumMirror.Value;
            int minPack = reqDeli ? ctx.Settings.MapRolling.MinPackSize.Value : 0;
            ctx.Log($"[Hideout] Starting Market auto-buy round #{_restockChaosRounds}: T{_restockBuyMinTier} (remaining={_restockRemainingMaps}, invChaos={invChaos}c, max={maxChaos}c, deliMirror={reqDeli}, minPack={minPack}%, gold={curGold})");
            ctx.MapTrade.Start(ctx.Game, _restockBuyMinTier, 16, _restockRemainingMaps, maxChaos, minGold, ctx.Log,
                requireDeliriumMirror: reqDeli, dangerousMapModsCsv: _dangerousMapMods ?? "", minPackSize: minPack);
            _visitedForeignHideoutViaTrade = true;
            _phase = HideoutPhase.RestockMaps;
            _phaseStartTime = DateTime.Now;
            Status = ctx.MapTrade.Status;
        }

        private HideoutSignal TickRestockMaps(BotContext ctx)
        {
            var res = ctx.MapTrade.Tick(ctx);
            Status = ctx.MapTrade.Status;

            switch (res)
            {
                case MapTradeResult.Succeeded:
                    int boughtNow = ctx.MapTrade.MapsBoughtThisSession;
                    _restockTotalBought += boughtNow;
                    _restockRemainingMaps = Math.Max(0, _restockRemainingMaps - boughtNow);
                    if (_restockRemainingMaps > 0 && _restockChaosRounds < MaxRestockChaosRounds && (ctx.MapTrade.NeedsChaosRefill || boughtNow > 0))
                    {
                        ctx.Log($"[Hideout] Map restock round #{_restockChaosRounds} bought {boughtNow} maps ({_restockTotalBought} total, {_restockRemainingMaps} left, refill={ctx.MapTrade.NeedsChaosRefill}) — stashing maps & refilling Chaos");
                        _tradeChaosStashRunning = false;
                        _phase = HideoutPhase.PrepareTradeChaos;
                        _phaseStartTime = DateTime.Now;
                        break;
                    }
                    ctx.Log($"[Hideout] Map restock complete ({_restockTotalBought} maps bought total) — returning to settle & craft");
                    _restockRemainingMaps = 0;
                    _phase = HideoutPhase.Settle;
                    _phaseStartTime = DateTime.Now;
                    break;
                case MapTradeResult.Failed:
                    _lastRestockFailedAt = DateTime.Now;
                    ctx.Log($"[Hideout] Map restock failed ({ctx.MapTrade.Status}, ranOutOfChaos={ctx.MapTrade.RanOutOfChaos}, boughtSoFar={_restockTotalBought}) — checking Faustus / falling back");
                    if (ctx.MapTrade.RanOutOfChaos && TryStartFaustusLiquidation(ctx, countMap: false, needChaos: true))
                        break;
                    _restockRemainingMaps = 0;
                    if (_restockTotalBought > 0)
                    {
                        _phase = HideoutPhase.Settle;
                        _phaseStartTime = DateTime.Now;
                        break;
                    }
                    if (TryStartFaustusLiquidation(ctx, countMap: false, needChaos: ctx.MapTrade.RanOutOfChaos))
                        break;
                    _phase = HideoutPhase.OpenMap;
                    _phaseStartTime = DateTime.Now;
                    StartMapDevice(ctx);
                    break;
            }
            return HideoutSignal.InProgress;
        }

        private void StartMapDevice(BotContext ctx)
        {
            if (ctx.MapDevice.IsBusy)
                ctx.MapDevice.Cancel(ctx.Game, ctx.Navigation);

            // Mandatory pre-map inventory checklist (non-Atlas farming modes):
            // Never open the Map Device when missing a usable map or essential consumables;
            // bounce back to Stash/Faustus (with a retry cap so we never infinite-loop).
            if (_atlasCraft == null && _preMapInvRetries < 2)
            {
                int effMinTier = Math.Max(_minMapTier, ctx.MapDevice.MinRequiredSlotTier);
                bool needMapCheck = !string.IsNullOrEmpty(_inventoryFragmentPath) &&
                                    _inventoryFragmentPath.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase);
                bool hasReadyMap = !needMapCheck || StashSystem.GetUsableInventoryMaps(ctx.Game)
                    .Any(m => m.Tier >= effMinTier && m.Tier <= 16 && !ctx.Stash.IsBrickedMap(m.Entity.Address));
                int portalScrolls = StashSystem.CountInventoryItems(ctx.Game, "CurrencyPortal");
                string? missingPreMapOrb = null;
                if (portalScrolls == 0)
                    missingPreMapOrb = "Portal Scroll";
                else if (ctx.Settings.Mechanics.Harvest.CraftSacredFlora.Value &&
                         ctx.Settings.Mechanics.Harvest.AutoWithdrawCurrency.Value &&
                         !string.Equals(ctx.Settings.Mechanics.Harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                {
                    var hCfg = ctx.Settings.Mechanics.Harvest;
                    if (hCfg.AlchemyStock.Value > 0 && StashSystem.CountInventoryItems(ctx.Game, "CurrencyUpgradeToRare") < Math.Min(6, hCfg.AlchemyStock.Value))
                        missingPreMapOrb = "Orb of Alchemy";
                    else if (hCfg.ScouringStock.Value > 0 && StashSystem.CountInventoryItems(ctx.Game, "CurrencyConvertToNormal") < Math.Min(6, hCfg.ScouringStock.Value))
                        missingPreMapOrb = "Orb of Scouring";
                    else if (hCfg.WisdomStock.Value > 0 && StashSystem.CountInventoryItems(ctx.Game, "CurrencyIdentification") < Math.Min(10, hCfg.WisdomStock.Value))
                        missingPreMapOrb = "Scroll of Wisdom";
                }
                if (!hasReadyMap || (missingPreMapOrb != null && ctx.Settings.Faustus.AutoRestockCraftingCurrency.Value))
                {
                    _preMapInvRetries++;
                    if (!hasReadyMap)
                    {
                        ctx.Log($"[Hideout] Pre-map check: missing ready T{effMinTier}+ map in inventory (retry {_preMapInvRetries}/2) — returning to Stash");
                        _phase = HideoutPhase.Settle;
                        _phaseStartTime = DateTime.Now;
                        Status = $"Pre-map check: fetching T{effMinTier}+ map ({_preMapInvRetries}/2)";
                        return;
                    }
                    ctx.Stash.MarkExternalCraftingOrbNeeded(missingPreMapOrb!);
                    if (TryStartFaustusLiquidation(ctx, countMap: false))
                        return;
                }
            }
            _preMapInvRetries = 0;

            // Hard safety check: NEVER open a map and burn maps/threads if Weapon1 is missing!
            bool hasWeapon1 = false;
            try
            {
                var invs = ctx.Game.IngameState?.ServerData?.PlayerInventories;
                if (invs != null)
                {
                    foreach (var h in invs)
                    {
                        var inv = h?.Inventory;
                        if (inv != null && inv.InventSlot == ExileCore.Shared.Enums.InventorySlotE.Weapon1 &&
                            inv.InventorySlotItems != null && inv.InventorySlotItems.Count > 0)
                        {
                            hasWeapon1 = true;
                            break;
                        }
                    }
                }
            }
            catch { hasWeapon1 = true; }

            if (!hasWeapon1 && ctx.Combat.Profile.Positioning == CombatPositioning.Ranged)
            {
                ctx.Log("[SAFETY] BLOCKED MapDevice: Weapon1 is empty (no Bow equipped!) — refusing to open map!");
                Status = "SAFETY STOP: Weapon1 is empty (equip Bow!)";
                _mapDeviceFailed = true;
                _phaseStartTime = DateTime.Now;
                return;
            }

            _mapDeviceFailed = false;
            ctx.MapDevice.Log = ctx.Log;
            if (_atlasCraft != null)
            {
                var craftSnap = _atlasCraft;
                ctx.MapDevice.TargetMapName = craftSnap.TargetMapName;
                ctx.MapDevice.MinMapTier = craftSnap.TargetNodeBaseTier;
                ctx.MapDevice.PreferLowestTier = true;
                ctx.MapDevice.AllowUniqueMap = craftSnap.IsUniqueTarget;
                ctx.MapDevice.UniqueMapName = craftSnap.IsUniqueTarget ? craftSnap.TargetMapName : null;
                ctx.MapDevice.TargetThreadName = "";
                ctx.MapDevice.TargetThreadCount = 0;
                ctx.MapDevice.MapEntityFilter = ent =>
                    !craftSnap.BrickedMapAddresses.Contains(ent.Address) &&
                    AtlasCraftPlanner.IsMapReadyForAtlasBonus(
                        ent, craftSnap.TargetNodeBaseTier, craftSnap.Rules, craftSnap.DangerousModsCsv);
            }
            else
            {
                ctx.MapDevice.TargetMapName = _targetMapName;
                ctx.MapDevice.MinMapTier = (ctx.Stash.UsedMapTierFallback && ctx.Stash.AllowMapTierFallback)
                    ? Math.Max(1, ctx.MapDevice.MinRequiredSlotTier)
                    : _minMapTier;
                ctx.MapDevice.PreferLowestTier = false;
                ctx.MapDevice.AllowUniqueMap = false;
                ctx.MapDevice.UniqueMapName = null;
                ctx.MapDevice.TargetThreadName = ctx.Settings.MapDevice.ThreadName.Value ?? "";
                ctx.MapDevice.TargetThreadCount = ctx.Settings.MapDevice.ThreadCount.Value;
                if (_craftMaps && !string.IsNullOrWhiteSpace(_dangerousMapMods))
                {
                    var safeChecker = new MapModChecker(_dangerousMapMods);
                    bool allowUnid = _allowUnidentifiedCorrupted;
                    ctx.MapDevice.MapEntityFilter = ent =>
                    {
                        int t = StashSystem.GetMapTier(ent);
                        if (t > 16) return false;
                        bool corr = StashSystem.IsCorruptedItem(ent);
                        if (ent.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var m))
                        {
                            if (!m.Identified)
                                return corr && allowUnid;
                            if (corr && m.ItemRarity != ExileCore.Shared.Enums.ItemRarity.Rare)
                                return false;
                            return safeChecker.IsSafe(ent);
                        }
                        return true;
                    };
                }
                else
                {
                    ctx.MapDevice.MapEntityFilter = null;
                }
            }

            if (_mapFilter != null && !ctx.MapDevice.Start(_mapFilter, _inventoryFragmentPath, _scarabPaths))
                Status = $"MapDevice.Start failed (phase={ctx.MapDevice.Phase})";
        }

        private HideoutSignal TickOpenMap(BotContext ctx)
        {
            var result = ctx.MapDevice.Tick(ctx.Game, ctx.Navigation);

            switch (result)
            {
                case MapDeviceResult.Succeeded:
                    _mapDeviceFailed = false;
                    _missingMapRetries = 0;
                    _consecutiveNavTimeouts = 0;
                    Status = "Map opened — entering";
                    // Area change will fire when player enters the portal
                    break;
                case MapDeviceResult.Failed:
                    LastMapDeviceFailure = !string.IsNullOrWhiteSpace(ctx.MapDevice.LastFailureReason)
                        ? ctx.MapDevice.LastFailureReason
                        : ctx.MapDevice.Status;
                    ctx.Log($"[Hideout] MapDevice failed: {LastMapDeviceFailure}");
                    if (LastMapDeviceFailure.Contains("TIMEOUT after", StringComparison.OrdinalIgnoreCase)
                        && (LastMapDeviceFailure.Contains("NavigateToDevice", StringComparison.OrdinalIgnoreCase)
                            || LastMapDeviceFailure.Contains("OpenDevice", StringComparison.OrdinalIgnoreCase)))
                    {
                        _consecutiveNavTimeouts++;
                        if (_consecutiveNavTimeouts >= 2)
                        {
                            var pPos = ctx.Game.Player?.GridPosNum ?? Vector2.Zero;
                            var nudge = pPos + new Vector2((_consecutiveNavTimeouts % 2 == 0) ? -14f : 14f, -10f);
                            ctx.Navigation.MoveToward(ctx.Game, nudge);
                            ctx.Log($"[Hideout] MapDevice timeout streak ({_consecutiveNavTimeouts}) — issuing unstuck move");
                            if (_consecutiveNavTimeouts >= 3 && BotInput.SendChatCommand("/hideout"))
                            {
                                ctx.Log("[Hideout] MapDevice timeout streak >= 3 — resetting instance via /hideout");
                                _consecutiveNavTimeouts = 0;
                            }
                        }
                    }
                    if (_atlasCraft != null)
                    {
                        _phase = HideoutPhase.Idle;
                        Status = $"[Atlas] Map device failed: {LastMapDeviceFailure}";
                        return HideoutSignal.AtlasMapDeviceFailed;
                    }
                    // Close wedged Atlas/Inventory UI cleanly so the next retry starts fresh
                    if (ctx.Game.IngameState?.IngameUi?.Atlas?.IsVisible == true ||
                        ctx.Game.IngameState?.IngameUi?.InventoryPanel?.IsVisible == true)
                    {
                        BotInput.PressKey(System.Windows.Forms.Keys.Escape);
                    }
                    // MapDevice resets itself to Idle on the tick it returns Failed, so the
                    // next tick returns MapDeviceResult.None. Remember the failure so the
                    // retry timer actually fires instead of getting stuck forever in None.
                    _mapDeviceFailed = true;
                    _phaseStartTime = DateTime.Now;
                    Status = $"Map device failed: {LastMapDeviceFailure}";
                    break;
                case MapDeviceResult.None:
                {
                    bool missingMap = ctx.MapDevice.Status.Contains("No 'Maps/MapKey'", StringComparison.OrdinalIgnoreCase)
                                      || ctx.MapDevice.Status.Contains("No matching 'Maps/MapKey'", StringComparison.OrdinalIgnoreCase)
                                      || ctx.MapDevice.Status.Contains("failed to enter device slot 0", StringComparison.OrdinalIgnoreCase);
                    var retryDelay = missingMap ? 3.0 : MapDeviceRetrySeconds;
                    var elapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;
                    Status = _mapDeviceFailed
                        ? $"Map device retry in {Math.Max(0, retryDelay - elapsed):F0}s ({ctx.MapDevice.Status})"
                        : $"Map device idle — restarting ({ctx.MapDevice.Status})";
                    if (elapsed >= retryDelay)
                    {
                        _mapDeviceFailed = false;
                        if (missingMap)
                        {
                            _missingMapRetries++;
                            int effMinTier = Math.Max(_minMapTier, ctx.MapDevice.MinRequiredSlotTier);
                            long curGold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;
                            int minGold = ctx.Settings.MapRolling.AutoBuyMinGoldReserve.Value;
                            if (_atlasCraft == null
                                && _missingMapRetries >= 2
                                && ctx.Stash.UsedMapTierFallback
                                && effMinTier > 0
                                && ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value
                                && curGold >= minGold
                                && (DateTime.Now - _lastRestockFailedAt).TotalSeconds >= RestockRetryCooldownSeconds)
                            {
                                _missingMapRetries = 0;
                                int batch = ctx.Settings.MapRolling.AutoBuyBatchCount.Value;
                                int buyMinTier = Math.Max(16, effMinTier);
                                BeginMapRestockCampaign(ctx, buyMinTier, batch);
                                break;
                            }
                            if (_missingMapRetries >= 2 && !ctx.Stash.UsedMapTierFallback)
                            {
                                ctx.Log($"[Hideout] Skipping Market auto-buy — stash has NOT confirmed 0 T{effMinTier}+ maps; re-checking stash");
                                _missingMapRetries = 0;
                            }

                            // Re-check stash so maps are withdrawn cleanly (e.g. after transient stash timeout)
                            _phase = HideoutPhase.Settle;
                            _phaseStartTime = DateTime.Now;
                            break;
                        }
                        _phaseStartTime = DateTime.Now;
                        StartMapDevice(ctx);
                    }
                    break;
                }
                default:
                    Status = $"Map device: {ctx.MapDevice.Status}";
                    break;
            }
            return HideoutSignal.InProgress;
        }

        private HideoutSignal TickEnterPortal(BotContext ctx)
        {
            var gc = ctx.Game;

            if (!gc.Area.CurrentArea.IsHideout)
                return HideoutSignal.InProgress;

            var now = DateTime.Now;
            double totalElapsed = (now - _phaseStartTime).TotalSeconds;
            double hardTimeout = BasePortalTimeoutSeconds + ctx.Settings.ExtraLatencyMs.Value / 1000f;
            if (totalElapsed > hardTimeout)
            {
                Status = "Portal re-entry timed out";
                ctx.Interaction.Cancel(gc);
                _phase = HideoutPhase.Idle;
                return HideoutSignal.PortalTimeout;
            }

            // Close any open panels (stash/inventory/atlas) before clicking portal
            if (gc.IngameState.IngameUi.StashElement?.IsVisible == true ||
                gc.IngameState.IngameUi.InventoryPanel?.IsVisible == true ||
                gc.IngameState.IngameUi.Atlas?.IsVisible == true)
            {
                if (ModeHelpers.CanAct(_lastActionTime, ActionCooldownMs))
                {
                    BotInput.PressKey(System.Windows.Forms.Keys.Escape);
                    _lastActionTime = now;
                    Status = "Closing panels before portal";
                }
                return HideoutSignal.InProgress;
            }

            var portal = ModeHelpers.FindNearestPortal(gc);
            if (portal == null)
            {
                if (_noPortalSince == DateTime.MinValue)
                    _noPortalSince = now;

                // Only give up early if NO portals exist in hideout for NoPortalTimeoutSeconds
                if ((now - _noPortalSince).TotalSeconds > NoPortalTimeoutSeconds + ctx.Settings.ExtraLatencyMs.Value / 1000f)
                {
                    Status = "No remaining portals in hideout";
                    ctx.Interaction.Cancel(gc);
                    _phase = HideoutPhase.Idle;
                    return HideoutSignal.PortalTimeout;
                }

                if (ctx.Interaction.IsBusy)
                    ctx.Interaction.Cancel(gc);
                Status = "Looking for remaining portal to re-enter...";
                return HideoutSignal.InProgress;
            }

            _noPortalSince = DateTime.MinValue;

            // Use InteractionSystem for portal clicking — handles navigation,
            // screen bounds, click verification, and retries automatically.
            // If a single interaction attempt stalls > 18s without entering, cancel and retry cleanly.
            if (ctx.Interaction.IsBusy)
            {
                if (_portalInteractStartedAt != DateTime.MinValue &&
                    (now - _portalInteractStartedAt).TotalSeconds > 18.0)
                {
                    ctx.Interaction.Cancel(gc);
                    _portalInteractStartedAt = DateTime.MinValue;
                    Status = "Retrying portal entry...";
                }
                else
                {
                    Status = $"Entering portal: {ctx.Interaction.Status}";
                    return HideoutSignal.InProgress;
                }
            }

            ctx.Interaction.InteractWithEntity(portal, ctx.Navigation, requireProximity: true);
            _portalInteractStartedAt = now;
            Status = $"Re-entering portal (dist {portal.DistancePlayer:F0}g)";
            return HideoutSignal.InProgress;
        }

        private enum HideoutPhase
        {
            Idle,
            Settle,
            Stash,
            FaustusLiquidate,
            PrepareTradeChaos,
            RestockMaps,
            OpenMap,
            EnterPortal,
        }
    }

    public enum HideoutSignal
    {
        InProgress,
        PortalTimeout,
        NoFragments,
        AtlasMapBricked,
        AtlasMissingCurrency,
        AtlasNoSuitableMap,
        AtlasMapDeviceFailed,
    }
}
