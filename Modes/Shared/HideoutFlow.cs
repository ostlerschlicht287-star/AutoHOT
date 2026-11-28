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

        // Map crafting (Alch / Regal / Scour+Alch / Chaos reroll dangerous mods / IIQ / Chisels)
        private bool _craftMaps;
        private string? _dangerousMapMods;
        private int _minMapQuantity;
        private bool _useChisels;
        private AtlasCraftConfig? _atlasCraft;

        private const float BasePortalTimeoutSeconds = 55f;
        private const float NoPortalTimeoutSeconds = 10f;
        private const float MapDeviceRetrySeconds = 10f;
        private const float ActionCooldownMs = 500f;
        private DateTime _noPortalSince = DateTime.MinValue;
        private DateTime _portalInteractStartedAt = DateTime.MinValue;

        public string Status { get; private set; } = "";
        public bool IsActive => _phase != HideoutPhase.Idle;
        public bool IsPortalReentry => _phase == HideoutPhase.EnterPortal;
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
            _atlasCraft = atlasCraft;
            LastAtlasCraftOutcome = AtlasCraftOutcome.None;
            LastAtlasCraftReason = "";
            LastMapDeviceFailure = "";
            _phase = HideoutPhase.Settle;
            _phaseStartTime = DateTime.Now;
            _mapDeviceFailed = false;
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

            // ── Multi-item path (Wave Farming / Atlas Progression) ─────────
            bool hasAtlasMapInInv = _atlasCraft != null &&
                StashSystem.FindBestAtlasInventoryMap(ctx.Game, _atlasCraft, requireNotBricked: true) != null;

            bool needCraft = _craftMaps && (_atlasCraft != null
                ? StashSystem.NeedsAtlasMapCrafting(ctx.Game, _atlasCraft)
                : StashSystem.NeedsMapCrafting(ctx.Game, _dangerousMapMods ?? "", _minMapQuantity, _useChisels));

            bool needStore = false;
            int lootItems = StashSystem.CountNonMatchingItems(ctx.Game, _withdrawFragmentPath);
            if (StashSystem.HasStashableItems(ctx.Game, _stashItemFilter))
                needStore = _stashItemThreshold <= 0 || lootItems >= _stashItemThreshold;

            var effectiveWithdrawTab = !string.IsNullOrWhiteSpace(_resourceTabName)
                ? _resourceTabName
                : _atlasCraft?.MapStashTabName;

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

                    var have = StashSystem.CountInventoryItems(ctx.Game, path);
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
                // In Atlas Progression mode, always supply dumpTab + stashItemFilter so a Vaal-bricked
                // map discovered during CraftMap is immediately stashed out of inventory in Store phase.
                bool allowStore = needStore || _atlasCraft != null;
                ctx.Stash.Start(
                    storeTabName:         allowStore   ? _dumpTabName          : null,
                    withdrawTabName:      needWithdraw ? effectiveWithdrawTab  : null,
                    // Single-item fields only used when there's no multi-item list.
                    withdrawFragmentPath: needMultiWithdraw ? null : (needSingleWithdraw ? _withdrawFragmentPath : null),
                    withdrawCount:        needMultiWithdraw ? 0    : withdrawNeeded,
                    itemFilter:           allowStore ? _stashItemFilter : (_ => false),
                    withdrawList:         activeWithdrawList,
                    minMapTier:           _minMapTier,
                    craftMaps:            _craftMaps,
                    dangerousMapModsCsv:  _dangerousMapMods,
                    log:                  ctx.Log,
                    backupStoreTabsCsv:   allowStore   ? _backupDumpTabs       : null,
                    minMapQuantity:       _minMapQuantity,
                    useChisels:           _useChisels,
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

        private void StartMapDevice(BotContext ctx)
        {
            if (ctx.MapDevice.IsBusy)
                ctx.MapDevice.Cancel(ctx.Game, ctx.Navigation);

            _mapDeviceFailed = false;
            if (_atlasCraft != null)
            {
                var craftSnap = _atlasCraft;
                ctx.MapDevice.TargetMapName = craftSnap.TargetMapName;
                ctx.MapDevice.MinMapTier = craftSnap.TargetNodeBaseTier;
                ctx.MapDevice.PreferLowestTier = true;
                ctx.MapDevice.AllowUniqueMap = craftSnap.IsUniqueTarget;
                ctx.MapDevice.UniqueMapName = craftSnap.IsUniqueTarget ? craftSnap.TargetMapName : null;
                ctx.MapDevice.MapEntityFilter = ent =>
                    !craftSnap.BrickedMapAddresses.Contains(ent.Address) &&
                    AtlasCraftPlanner.IsMapReadyForAtlasBonus(
                        ent, craftSnap.TargetNodeBaseTier, craftSnap.Rules, craftSnap.DangerousModsCsv);
            }
            else
            {
                ctx.MapDevice.TargetMapName = _targetMapName;
                ctx.MapDevice.MinMapTier = _minMapTier;
                ctx.MapDevice.PreferLowestTier = false;
                ctx.MapDevice.AllowUniqueMap = false;
                ctx.MapDevice.UniqueMapName = null;
                ctx.MapDevice.MapEntityFilter = null;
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
                    var retryDelay = ctx.MapDevice.Status.Contains("No 'Maps/MapKey'", StringComparison.OrdinalIgnoreCase)
                        ? 3.0
                        : MapDeviceRetrySeconds;
                    var elapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;
                    Status = _mapDeviceFailed
                        ? $"Map device retry in {Math.Max(0, retryDelay - elapsed):F0}s ({ctx.MapDevice.Status})"
                        : $"Map device idle — restarting ({ctx.MapDevice.Status})";
                    if (elapsed >= retryDelay)
                    {
                        _mapDeviceFailed = false;
                        if (ctx.MapDevice.Status.Contains("No 'Maps/MapKey'", StringComparison.OrdinalIgnoreCase))
                        {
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
