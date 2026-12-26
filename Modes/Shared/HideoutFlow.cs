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
        private DateTime _noPortalSince = DateTime.MinValue;
        private DateTime _portalInteractStartedAt = DateTime.MinValue;
        private DateTime _lastRestockFailedAt = DateTime.MinValue;
        private DateTime _lastFaustusLiquidateAt = DateTime.MinValue;
        private int _mapsSinceFaustusLiquidate;
        private int _missingMapRetries;
        private int _stashFailRetries;
        private int _stashFullFailStreak;
        private DateTime _stashFullPauseUntil = DateTime.MinValue;
        private int _preMapInvRetries;
        private string? _homeHideoutName;
        private DateTime _lastForeignHideoutCmdAt = DateTime.MinValue;
        private bool _visitedForeignHideoutViaTrade;

        public string Status { get; private set; } = "";
        public bool IsActive => _phase != HideoutPhase.Idle;
        public bool IsPortalReentry => _phase == HideoutPhase.EnterPortal;
        public bool IsRestockingMaps => _phase == HideoutPhase.RestockMaps;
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
            switch (_phase)
            {
                case HideoutPhase.Settle:
                    return TickSettle(ctx);
                case HideoutPhase.Stash:
                    return TickStash(ctx);
                case HideoutPhase.FaustusLiquidate:
                    return TickFaustusLiquidate(ctx);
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
            _preMapInvRetries = 0;
            _noPortalSince = DateTime.MinValue;
            _portalInteractStartedAt = DateTime.MinValue;
            Status = "";
        }

        // ── Phases ──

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

            bool needCraft = _craftMaps && (_atlasCraft != null
                ? StashSystem.NeedsAtlasMapCrafting(ctx.Game, _atlasCraft)
                : StashSystem.NeedsMapCrafting(ctx.Game, _dangerousMapMods ?? "", _minMapQuantity, _useChisels, _useVaalOrbs, _allowUnidentifiedCorrupted));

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
                            m.Tier >= effectiveMinMapTier &&
                            m.Tier <= 16 &&
                            (!StashSystem.IsCorruptedItem(m.Entity) ||
                             StashSystem.IsReadyCorruptedMap(m.Entity, m.Tier, _dangerousMapMods ?? "", _allowUnidentifiedCorrupted)))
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
                bool allowStore = needStore || _atlasCraft != null || (_craftMaps && _useVaalOrbs)
                    || (ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value && effectiveMinMapTier >= 14);
                bool allowMapTierFallback = !(ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value && effectiveMinMapTier >= 14);
                ctx.Stash.FallbackMinMapTier = ctx.MapDevice.MinRequiredSlotTier;
                ctx.Stash.UseExaltedOrbs = _atlasCraft == null && ctx.Settings.MapRolling.UseExaltedOrbs.Value;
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
                            ctx.Log($"[Hideout] Vaal bricked map stashed ({_vaalBrickRetries}/{MaxVaalBrickRetriesPerVisit}) — pulling next T{effectiveMinTier} map");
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
                        int qualifiedInvMaps = StashSystem.GetUsableInventoryMaps(ctx.Game, _allowUnidentifiedCorrupted)
                            .Count(m => m.Tier >= effectiveMinTier && !ctx.Stash.IsBrickedMap(m.Entity.Address));
                        long gold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;
                        int minGold = ctx.Settings.MapRolling.AutoBuyMinGoldReserve.Value;
                        if (qualifiedInvMaps == 0 && (ctx.Stash.UsedMapTierFallback || ctx.Stash.LastMapCraftBricked) && gold >= minGold)
                        {
                            double sinceRestockFail = (DateTime.Now - _lastRestockFailedAt).TotalSeconds;
                            if (sinceRestockFail >= RestockRetryCooldownSeconds)
                            {
                                int batch = ctx.Settings.MapRolling.AutoBuyBatchCount.Value;
                                int maxChaos = ctx.Settings.MapRolling.AutoBuyMaxChaosPerMap.Value;
                                int buyMinTier = Math.Max(16, effectiveMinTier);
                                ctx.Log($"[Hideout] 0 usable T{effectiveMinTier}+ maps in stash — starting Market auto-buy T{buyMinTier} (batch={batch}, max={maxChaos}c, gold={gold})");
                                ctx.MapTrade.Start(ctx.Game, buyMinTier, 16, batch, maxChaos, minGold, ctx.Log);
                                _visitedForeignHideoutViaTrade = true;
                                _phase = HideoutPhase.RestockMaps;
                                _phaseStartTime = DateTime.Now;
                                Status = ctx.MapTrade.Status;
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
                            m.Tier >= effectiveMinTier && m.Tier <= 16 &&
                            !ctx.Stash.IsBrickedMap(m.Entity.Address) &&
                            (!StashSystem.IsCorruptedItem(m.Entity) ||
                             StashSystem.IsReadyCorruptedMap(m.Entity, m.Tier, _dangerousMapMods ?? "", _allowUnidentifiedCorrupted)))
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
                        ctx.Log($"[Hideout] Stash failed: {ctx.Stash.Status}");
                    else if (invReadyCheck > 0)
                    {
                        _stashFailRetries = 0;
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
            string externalMissingOrb = ctx.Stash.ExternalMissingCraftingOrbName;
            bool hasExternalCraftNeed = !string.IsNullOrWhiteSpace(externalMissingOrb);
            bool craftTrigger = (ctx.Stash.OutOfCraftingCurrency || hasExternalCraftNeed) && faustusCfg.AutoRestockCraftingCurrency.Value;
            bool periodicTrigger = faustusCfg.LiquidateEveryNMaps.Value > 0 &&
                                   _mapsSinceFaustusLiquidate >= faustusCfg.LiquidateEveryNMaps.Value;
            string rawMissingOrb = !string.IsNullOrWhiteSpace(ctx.Stash.MissingCraftingOrbName)
                ? ctx.Stash.MissingCraftingOrbName
                : externalMissingOrb;
            string missingOrb = string.IsNullOrWhiteSpace(rawMissingOrb)
                ? "crafting currency"
                : rawMissingOrb;
            bool urgentCraftOrb = craftTrigger &&
                (string.Equals(rawMissingOrb, "Scroll of Wisdom", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Portal Scroll", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Orb of Alchemy", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Orb of Scouring", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Exalted Orb", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawMissingOrb, "Vaal Orb", StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrWhiteSpace(rawMissingOrb));
            float effectiveCooldown = needChaos || urgentCraftOrb
                ? 30f
                : FaustusLiquidateCooldownSeconds;
            bool faustusCooldownOk = (DateTime.Now - _lastFaustusLiquidateAt).TotalSeconds >= effectiveCooldown;
            long curGold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;

            if (_atlasCraft == null &&
                faustusCfg.EnableAutoLiquidate.Value &&
                faustusCooldownOk &&
                curGold >= faustusCfg.MinGoldReserve.Value &&
                (needChaos || overflowTrigger || craftTrigger || periodicTrigger))
            {
                string reason = needChaos ? "out of Chaos Orbs for maps"
                              : overflowTrigger ? "stash full"
                              : craftTrigger ? $"out of {missingOrb}"
                              : $"periodic ({_mapsSinceFaustusLiquidate} maps)";
                ctx.Log($"[Hideout] Starting Faustus auto-liquidation (reason={reason}, gold={curGold})");
                _lastFaustusLiquidateAt = DateTime.Now;
                _mapsSinceFaustusLiquidate = 0;
                ctx.Stash.ClearExternalCraftingOrbNeeded();
                ctx.Faustus.StartLiquidation(restockCraft: craftTrigger, missingCraftOrb: rawMissingOrb, needChaos: needChaos);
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
                    if (ctx.Faustus.TradesExecutedLastRun > 0 || ctx.Faustus.OrdersClaimedLastRun > 0)
                    {
                        ctx.Log($"[Hideout] Faustus complete (trades={ctx.Faustus.TradesExecutedLastRun}, claimed={ctx.Faustus.OrdersClaimedLastRun}) — stashing received currency");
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
                    ctx.Log($"[Hideout] Faustus liquidation skipped/failed ({ctx.Faustus.Status}) — continuing to OpenMap");
                    _phase = HideoutPhase.OpenMap;
                    _phaseStartTime = DateTime.Now;
                    StartMapDevice(ctx);
                    break;
            }
            return HideoutSignal.InProgress;
        }

        private HideoutSignal TickRestockMaps(BotContext ctx)
        {
            var res = ctx.MapTrade.Tick(ctx);
            Status = ctx.MapTrade.Status;

            switch (res)
            {
                case MapTradeResult.Succeeded:
                    ctx.Log($"[Hideout] Map restock complete ({ctx.MapTrade.MapsBoughtThisSession} maps bought) — returning to settle & craft");
                    _phase = HideoutPhase.Settle;
                    _phaseStartTime = DateTime.Now;
                    break;
                case MapTradeResult.Failed:
                    _lastRestockFailedAt = DateTime.Now;
                    ctx.Log($"[Hideout] Map restock failed ({ctx.MapTrade.Status}) — checking Faustus / falling back to OpenMap (retry in {RestockRetryCooldownSeconds:F0}s)");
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
                if (!hasReadyMap || (portalScrolls == 0 && ctx.Settings.Faustus.AutoRestockCraftingCurrency.Value))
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
                    ctx.Stash.MarkExternalCraftingOrbNeeded("Portal Scroll");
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
                    Status = "Map opened — entering";
                    // Area change will fire when player enters the portal
                    break;
                case MapDeviceResult.Failed:
                    LastMapDeviceFailure = !string.IsNullOrWhiteSpace(ctx.MapDevice.LastFailureReason)
                        ? ctx.MapDevice.LastFailureReason
                        : ctx.MapDevice.Status;
                    ctx.Log($"[Hideout] MapDevice failed: {LastMapDeviceFailure}");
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
                                int maxChaos = ctx.Settings.MapRolling.AutoBuyMaxChaosPerMap.Value;
                                int buyMinTier = Math.Max(16, effMinTier);
                                ctx.Log($"[Hideout] Stash & MapDevice confirmed 0 T{effMinTier}+ maps — starting Market auto-buy T{buyMinTier} (batch={batch}, max={maxChaos}c, gold={curGold})");
                                ctx.MapTrade.Start(ctx.Game, buyMinTier, 16, batch, maxChaos, minGold, ctx.Log);
                                _phase = HideoutPhase.RestockMaps;
                                _phaseStartTime = DateTime.Now;
                                Status = ctx.MapTrade.Status;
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
