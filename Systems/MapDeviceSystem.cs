using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;
using System.Windows.Forms;

namespace AutoExile.Systems
{
    /// <summary>
    /// Generic map device interaction: open device → find map in stash → insert → activate → enter portal.
    /// Modes provide a filter function to select which map type to run.
    /// </summary>
    public class MapDeviceSystem
    {
        private MapDevicePhase _phase = MapDevicePhase.Idle;
        private DateTime _phaseStartTime;
        private DateTime _lastActionTime;
        private Func<Element, bool>? _mapFilter;
        private string? _inventoryFragmentPath; // fallback: right-click from inventory if stash has none
        private const float ActionCooldownMs = 400;
        private const float BasePhaseTimeoutSeconds = 30f;
        private const float BasePortalWaitTimeoutSeconds = 10f;
        /// <summary>Extra seconds added to all server-response timeouts. Synced from settings.</summary>
        public float ExtraLatencySec { get; set; }
        /// <summary>Max click retry attempts. Synced from settings.</summary>
        public int MaxClickAttempts { get; set; } = 5;

        /// <summary>
        /// Grid distance considered "close enough" to interact with device/portal.
        /// Synced from InteractionSystem.InteractRadius (which comes from LootRadius setting).
        /// </summary>
        public float InteractRadius { get; set; } = 20f;

        /// <summary>InteractionSystem reference for portal clicking. Synced from BotCore.</summary>
        public InteractionSystem? Interaction { get; set; }

        /// <summary>
        /// Target map name to select in the atlas (e.g., "Mausoleum").
        /// When set, the system clicks the correct atlas node before selecting a map from stash.
        /// Strip any "★ " prefix before setting.
        /// </summary>
        public string? TargetMapName { get; set; }

        /// <summary>
        /// Minimum map tier to accept from the stash. 0 = any tier.
        /// </summary>
        public int MinMapTier { get; set; }

        /// <summary>When true, pick the lowest-tier map >= MinMapTier instead of highest (used by Atlas Progression).</summary>
        public bool PreferLowestTier { get; set; }

        /// <summary>When true, accept Unique maps (matching UniqueMapName if set) instead of skipping them.</summary>
        public bool AllowUniqueMap { get; set; }

        /// <summary>Optional exact Unique map name to match when AllowUniqueMap is true.</summary>
        public string? UniqueMapName { get; set; }

        /// <summary>Optional strict entity-level filter (e.g., AtlasProgression ensures only ready non-bricked maps get inserted).</summary>
        public Func<Entity, bool>? MapEntityFilter { get; set; }

        /// <summary>Last failure message when Tick returned MapDeviceResult.Failed.</summary>
        public string LastFailureReason { get; private set; } = "";

        /// <summary>
        /// When true, always use Ctrl+click to insert maps (farming mode).
        /// When false, use right-click for unnamed maps (boss fragment mode).
        /// </summary>
        public bool ForceCtrlClick { get; set; }

        /// <summary>
        /// Item path substrings to insert into the device's scarab slots after the map
        /// is loaded but before activation. Each entry contributes one ctrl+click on a
        /// matching inventory item — the device auto-fills the next empty slot.
        /// Empty/null = skip the scarab insertion phase entirely.
        /// </summary>
        public IReadOnlyList<string>? ScarabPaths { get; set; }

        // Navigation to device — track failed close-approach attempts
        private int _navAttempts;
        private float _bestDistSeen = float.MaxValue;

        // Atlas node selection & panning state
        private bool _nodeSelected;
        private int _nodeClickAttempts;
        private int _panAttempts;
        private Vector2? _lastPanNodePos;
        private int _stalledPanCount;
        private const int MaxPanAttempts = 12;

        // Inventory fragment fallback & anti-loop counters
        private int _invOpenAttempts;
        private int _insertAttempts;
        private int _activateBounceCount;
        private int _activateClicks;
        private const int MaxInvOpenAttempts = 5;
        private const int MaxInsertAttempts = 6;
        private const int MaxActivateBounces = 3;
        private const int MaxActivateClicks = 5;
        private const int ActivateRetryCooldownMs = 700;

        /// <summary>
        /// After a Ctrl+click or right-click on a map/fragment, wait at least this
        /// long before re-evaluating insertion state. Gives the device UI time to
        /// render the loaded item + activate button. Without this, fast tick rates
        /// re-enter the select phase before slot 0 / the activate button updates,
        /// causing the bot to click again and double-load (or close the panel).
        /// </summary>
        private const int InsertSettleMs = 800;

        // Portal spawn settle & post-click loading grace
        private DateTime? _portalFirstSeenAt;
        private bool _portalInteractStarted;
        private DateTime? _portalMissingSince;
        private const float PortalDisappearGraceSeconds = 4.0f;

        private bool CanAct() =>
            BotInput.CanAct && (DateTime.Now - _lastActionTime).TotalMilliseconds >= ActionCooldownMs;

        // UI element indices for atlas panel
        // Map stash: atlas[3][0][1] — children are InventoryItem elements
        // Device slots: atlas[7][0][2] — 6 slots, occupied slot has ChildCount==2, child[1] is the item
        // Activate button: atlas[7][0][3] — child[0].Text == "activate"
        // Map name text: atlas[7][0][1][0][0] — verifies correct node selected
        private static readonly int[] MapStashPath = { 3, 0, 1 };
        private static readonly int[] DeviceSlotsPath = { 7, 0, 2 };
        private static readonly int[] ActivateButtonPath = { 7, 0, 3 };
        private static readonly int[] MapNameTextPath = { 7, 0, 1, 0, 0 };

        public MapDevicePhase Phase => _phase;
        public string Status { get; private set; } = "";
        public bool IsBusy => _phase != MapDevicePhase.Idle;

        /// <summary>
        /// Start the map creation flow with a filter for which map to select.
        /// The filter receives each InventoryItem element from the map stash
        /// and should return true for the desired map type.
        /// </summary>
        public bool Start(Func<Element, bool> mapFilter, string? inventoryFragmentPath = null,
            IReadOnlyList<string>? scarabPaths = null)
        {
            if (_phase != MapDevicePhase.Idle)
                return false;

            _mapFilter = mapFilter;
            _inventoryFragmentPath = inventoryFragmentPath;
            // Reset scarab list every Start() — caller must opt in each run, otherwise
            // a stale wave-farm config could insert scarabs into a Boss/Sim device.
            ScarabPaths = scarabPaths;
            _phase = MapDevicePhase.NavigateToDevice;
            _phaseStartTime = DateTime.Now;
            _lastActionTime = DateTime.MinValue;
            _navAttempts = 0;
            _bestDistSeen = float.MaxValue;
            _nodeSelected = false;
            _nodeClickAttempts = 0;
            _panAttempts = 0;
            _lastPanNodePos = null;
            _stalledPanCount = 0;
            _invOpenAttempts = 0;
            _insertAttempts = 0;
            _activateBounceCount = 0;
            _activateClicks = 0;
            _portalFirstSeenAt = null;
            _portalInteractStarted = false;
            _portalMissingSince = null;
            LastFailureReason = "";
            Status = "Starting map creation";
            return true;
        }

        public void Cancel(GameController gc, NavigationSystem? nav = null)
        {
            nav?.Stop(gc);
            Interaction?.Cancel(gc);
            _phase = MapDevicePhase.Idle;
            _mapFilter = null;
            _inventoryFragmentPath = null;
            ScarabPaths = null;
            TargetMapName = null;
            MinMapTier = 0;
            PreferLowestTier = false;
            AllowUniqueMap = false;
            UniqueMapName = null;
            MapEntityFilter = null;
            _panAttempts = 0;
            _lastPanNodePos = null;
            _stalledPanCount = 0;
            _insertAttempts = 0;
            _activateBounceCount = 0;
            _activateClicks = 0;
            _portalInteractStarted = false;
            _portalMissingSince = null;
            Status = "Cancelled";
        }

        private MapDeviceResult FailDevice(string reason)
        {
            LastFailureReason = reason;
            Status = reason;
            _phase = MapDevicePhase.Idle;
            return MapDeviceResult.Failed;
        }

        /// <summary>
        /// Tick the state machine. Call every frame while IsBusy.
        /// Returns result when complete or failed.
        /// </summary>
        public MapDeviceResult Tick(GameController gc, NavigationSystem nav)
        {
            if (_phase == MapDevicePhase.Idle)
                return MapDeviceResult.None;

            var phaseElapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;

            // Phase timeout
            if (phaseElapsed > BasePhaseTimeoutSeconds + ExtraLatencySec
                && _phase != MapDevicePhase.WaitForPortals)
            {
                nav.Stop(gc);
                Status = $"TIMEOUT after {phaseElapsed:F0}s in {_phase} — last status: {Status}";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            // Action cooldown
            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < ActionCooldownMs)
                return MapDeviceResult.InProgress;

            return _phase switch
            {
                MapDevicePhase.NavigateToDevice => TickNavigateToDevice(gc, nav),
                MapDevicePhase.OpenDevice => TickOpenDevice(gc),
                MapDevicePhase.SelectMap => TickSelectMap(gc),
                MapDevicePhase.InsertScarabs => TickInsertScarabs(gc),
                MapDevicePhase.Activate => TickActivate(gc),
                MapDevicePhase.WaitForPortals => TickWaitForPortals(gc),
                MapDevicePhase.EnterPortal => TickEnterPortal(gc, nav),
                _ => MapDeviceResult.InProgress
            };
        }

        // --- Phase: Navigate to map device ---

        private MapDeviceResult TickNavigateToDevice(GameController gc, NavigationSystem nav)
        {
            // Wait for stash/inventory panels to close before proceeding
            // Never press Escape when Atlas is already open (Escape deselects the active map node!)
            var stashVisible = gc.IngameState.IngameUi.StashElement?.IsVisible == true;
            var invVisible = gc.IngameState.IngameUi.InventoryPanel?.IsVisible == true;
            var atlasOpen = gc.IngameState.IngameUi.Atlas?.IsVisible == true;
            if (!atlasOpen && (stashVisible || invVisible))
            {
                var sent = BotInput.PressKey(Keys.Escape);
                _lastActionTime = DateTime.Now;
                Status = $"[Nav] Closing panels (stash={stashVisible} inv={invVisible} sent={sent} canAct={BotInput.CanAct})";
                return MapDeviceResult.InProgress;
            }

            var device = FindMapDevice(gc);
            if (device == null)
            {
                // Grace period — entity list may not be populated yet on first frames
                if ((DateTime.Now - _phaseStartTime).TotalSeconds < 3)
                {
                    Status = $"[Nav] Searching for map device ({(DateTime.Now - _phaseStartTime).TotalSeconds:F0}s)...";
                    return MapDeviceResult.InProgress;
                }
                Status = "[Nav] Map device entity not found in entity list";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            // Check if atlas is already open
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible == true)
            {
                _phase = MapDevicePhase.SelectMap;
                _phaseStartTime = DateTime.Now;
                Status = "Atlas already open — selecting map";
                return MapDeviceResult.InProgress;
            }

            // Distance check in grid units
            var playerGrid = gc.Player.GridPosNum;
            var deviceGrid = device.GridPosNum;
            var dist = Vector2.Distance(
                new Vector2(playerGrid.X, playerGrid.Y),
                new Vector2(deviceGrid.X, deviceGrid.Y));

            if (dist < _bestDistSeen)
                _bestDistSeen = dist;

            if (dist < InteractRadius)
            {
                // Close enough — switch to clicking the device
                nav.Stop(gc);
                _phase = MapDevicePhase.OpenDevice;
                _phaseStartTime = DateTime.Now;
                Status = "Near device — opening";
                return MapDeviceResult.InProgress;
            }

            if (!nav.IsNavigating)
            {
                _navAttempts++;

                // After first nav attempt completes, the device may be on unwalkable
                // terrain (e.g., hideout decorations). A* snaps to the nearest walkable
                // cell, so we can't get closer. Accept current position if within 2x radius.
                if (_navAttempts > 1 && _bestDistSeen < InteractRadius * 2)
                {
                    nav.Stop(gc);
                    _phase = MapDevicePhase.OpenDevice;
                    _phaseStartTime = DateTime.Now;
                    Status = $"Near device (best dist: {_bestDistSeen:F0}) — opening";
                    return MapDeviceResult.InProgress;
                }

                var gridTarget = new Vector2(deviceGrid.X, deviceGrid.Y);
                var success = nav.NavigateTo(gc, gridTarget);
                if (!success)
                {
                    // A* can't find a path — common in hideouts where decorations create
                    // fake walls on the pathfinding grid. Fall back to direct walk-toward:
                    // just aim cursor at the device and press move key.
                    if (gc.Area.CurrentArea.IsHideout && BotInput.CanAct)
                    {
                        var screenPos = gc.IngameState.Camera.WorldToScreen(device.BoundsCenterPosNum);
                        var windowRect = gc.Window.GetWindowRectangle();
                        var absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
                        if (BotInput.IsMovementActive && !BotInput.IsMovementSuspended)
                            BotInput.UpdateMovementCursor(absPos);
                        else
                            BotInput.StartMovement(absPos, nav.MoveKey);
                        Status = $"[Nav] Direct walk to device — no A* path (dist: {dist:F0})";
                        return MapDeviceResult.InProgress;
                    }

                    Status = "No path to map device";
                    _phase = MapDevicePhase.Idle;
                    return MapDeviceResult.Failed;
                }
            }

            Status = $"[Nav] Walking to device (dist: {dist:F0}, nav={nav.IsNavigating})";
            return MapDeviceResult.InProgress;
        }

        // --- Phase: Click to open the atlas panel ---

        private MapDeviceResult TickOpenDevice(GameController gc)
        {
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible == true)
            {
                _phase = MapDevicePhase.SelectMap;
                _phaseStartTime = DateTime.Now;
                Status = "Atlas opened — selecting map";
                return MapDeviceResult.InProgress;
            }

            var device = FindMapDevice(gc);
            if (device == null)
            {
                Status = "Map device disappeared";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            // Click the device — bounds-based randomization to avoid overlapping entities
            if (!BotInput.ClickEntity(gc, device))
            {
                Status = "[Open] Device off screen or gate blocked";
                return MapDeviceResult.InProgress;
            }
            _lastActionTime = DateTime.Now;
            Status = "[Open] Clicking device";
            return MapDeviceResult.InProgress;
        }

        // --- Phase: Select map node + insert map from stash ---

        private MapDeviceResult TickSelectMap(GameController gc)
        {
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible != true)
            {
                Status = "Atlas closed unexpectedly";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            bool namedMapFlow = !string.IsNullOrEmpty(TargetMapName);

            // In named-map flows (Atlas Progression / regular map farming), verify the
            // open device panel actually matches TargetMapName BEFORE fast-pathing to
            // Activate — otherwise a stale item left in another node's device panel
            // would launch the wrong map.
            bool namedMapConfirmed = !namedMapFlow || _nodeSelected;
            if (namedMapFlow && !namedMapConfirmed)
            {
                var devicePanelCheck = atlas.GetChildAtIndex(7);
                if (devicePanelCheck?.IsVisible == true)
                {
                    var nameElCheck = atlas.GetChildFromIndices(MapNameTextPath);
                    var expectedCheck = StripMapPrefix(TargetMapName);
                    if (nameElCheck?.Text != null &&
                        nameElCheck.Text.Equals(expectedCheck, StringComparison.OrdinalIgnoreCase))
                    {
                        _nodeSelected = true;
                        namedMapConfirmed = true;
                    }
                }
            }

            // PRIMARY check — if the activate button is showing on the confirmed map,
            // something is loaded (auto-inserted on atlas open OR placed by a prior tick).
            // Skip ALL map insertion logic. If scarabs are configured for this run we
            // still need the InsertScarabs phase before activating.
            if (namedMapConfirmed && IsActivateButtonReady(atlas))
            {
                _phase = NextPhaseAfterMapLoaded();
                _phaseStartTime = DateTime.Now;
                _activateClicks = 0;
                Status = "Activate button ready — " + (_phase == MapDevicePhase.InsertScarabs
                    ? "inserting scarabs"
                    : "going straight to activate");
                return MapDeviceResult.InProgress;
            }

            // Secondary check — slot 0 occupied (covers cases where activate button
            // hasn't rendered yet but the slot already shows the item).
            if (namedMapConfirmed && IsMapInDevice(atlas))
            {
                _phase = NextPhaseAfterMapLoaded();
                _phaseStartTime = DateTime.Now;
                _activateClicks = 0;
                Status = _phase == MapDevicePhase.InsertScarabs
                    ? "Map in device — inserting scarabs"
                    : "Map already in device — activating";
                return MapDeviceResult.InProgress;
            }

            // Settle window — if we just clicked a fragment, give the UI time to update
            // before re-checking. Otherwise we re-enter this phase, see no activate
            // button yet (still rendering), and click the same/next fragment again.
            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < InsertSettleMs)
            {
                Status = $"[Select] Waiting {InsertSettleMs}ms for device to update after click";
                return MapDeviceResult.InProgress;
            }

            // Two distinct flows:
            // A) Named map (farming/mapping): must select atlas node first → device panel opens → Ctrl+click map key
            // B) Auto-match (blight/simulacrum/boss): right-click fragment in stash → game handles node selection + insertion
            // ForceCtrlClick prevents accidental right-click on map keys (farming mode without map name selected)
            if (!namedMapFlow && ForceCtrlClick)
            {
                Status = "[Select] No map name configured — select a map in farming settings";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            if (namedMapFlow)
            {
                // Device panel must be visible before we can Ctrl+click insert
                var devicePanel = atlas.GetChildAtIndex(7);
                bool devicePanelVisible = devicePanel?.IsVisible == true;

                if (!devicePanelVisible)
                {
                    // Click the atlas node to open the device panel for this map
                    return TickSelectAtlasNode(gc, atlas);
                }

                // Device panel is open — verify correct map is selected
                if (!_nodeSelected)
                {
                    var nameEl = atlas.GetChildFromIndices(MapNameTextPath);
                    var expectedName = StripMapPrefix(TargetMapName);
                    if (nameEl?.Text != null &&
                        nameEl.Text.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                    {
                        _nodeSelected = true;
                        Status = $"[Select] {TargetMapName} confirmed selected";
                    }
                    else
                    {
                        // Device panel may still be loading after a right-click — wait before retrying
                        if ((DateTime.Now - _lastActionTime).TotalSeconds < 2.0)
                        {
                            Status = $"[Select] Device panel open, waiting for name to update (got: {nameEl?.Text ?? "null"})";
                            return MapDeviceResult.InProgress;
                        }
                        // Wrong map selected — click the correct node
                        return TickSelectAtlasNode(gc, atlas);
                    }
                }
            }

            // Find a matching map from the stash and insert it
            var mapStash = atlas.GetChildFromIndices(MapStashPath);
            if (mapStash == null)
            {
                Status = "[Select] Map stash panel not found";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            Element? targetMap = null;
            int bestStashMapTier = PreferLowestTier ? int.MaxValue : -1;
            int checkedCount = 0;
            for (int i = 0; i < mapStash.ChildCount; i++)
            {
                var item = mapStash.GetChildAtIndex(i);
                if (item == null || item.Type != ElementType.InventoryItem)
                    continue;
                checkedCount++;

                if (_mapFilter != null && !_mapFilter(item))
                    continue;
                var ent = item.Entity;
                if (ent == null) continue;

                bool isUnique = ent.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var stashMapMods) &&
                                stashMapMods.ItemRarity == ExileCore.Shared.Enums.ItemRarity.Unique;
                if (AllowUniqueMap)
                {
                    if (!isUnique) continue;
                    if (!string.IsNullOrEmpty(UniqueMapName) &&
                        !string.Equals(AtlasProgressionSystem.GetUniqueMapName(ent), UniqueMapName, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else
                {
                    if (isUnique || IsSpecialNonAtlasMapPath(ent.Path)) continue;
                }

                if (MapEntityFilter != null && !MapEntityFilter(ent))
                    continue;

                int tier = StashSystem.GetMapTier(ent);
                if (!AllowUniqueMap && (tier < 1 || tier > 16 || (MinMapTier > 0 && tier < MinMapTier)))
                    continue;

                bool better = targetMap == null || (PreferLowestTier ? tier < bestStashMapTier : tier > bestStashMapTier);
                if (better)
                {
                    targetMap = item;
                    bestStashMapTier = tier;
                }
            }

            // Fallback: check player inventory for the map / fragment.
            //
            // Click type depends on flow:
            //   • Named-map flow (TargetMapName set, e.g. "City Square"): the atlas
            //     node is already selected, so a Ctrl+click on the inventory map
            //     drops it into the selected slot.
            //   • Auto-match flow (boss fragment with no TargetMapName): right-click
            //     auto-selects the correct atlas node AND inserts in one action.
            if (targetMap == null && _inventoryFragmentPath != null)
            {
                if (!CanAct()) return MapDeviceResult.InProgress;

                // Ensure inventory panel is open
                var invPanel = gc.IngameState.IngameUi.InventoryPanel;
                if (invPanel == null || !invPanel.IsVisible)
                {
                    if (_invOpenAttempts > MaxInvOpenAttempts)
                        return FailDevice("[Select] Failed to open inventory panel");
                    // Only count attempt if the key press actually went through
                    if (!CanAct()) return MapDeviceResult.InProgress;
                    if (BotInput.PressKey(System.Windows.Forms.Keys.I))
                    {
                        _invOpenAttempts++;
                        _lastActionTime = DateTime.Now;
                        Status = $"[Select] Opening inventory (attempt {_invOpenAttempts})...";
                    }
                    return MapDeviceResult.InProgress;
                }

                // Inventory is open — find and click the matching item (lowest tier >= MinMapTier for Atlas, else highest)
                ServerInventory.InventSlotItem? bestSlot = null;
                int bestInvTier = PreferLowestTier ? int.MaxValue : -1;
                var invItems = gc.IngameState.ServerData?.PlayerInventories?[0]?.Inventory?.InventorySlotItems;
                if (invItems != null)
                {
                    bool isMapPath = _inventoryFragmentPath.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase);
                    foreach (var slotItem in invItems)
                    {
                        var item = slotItem.Item;
                        if (item?.Path == null) continue;
                        bool pathMatch = item.Path.Contains(_inventoryFragmentPath, StringComparison.OrdinalIgnoreCase)
                                         || (isMapPath && item.TryGetComponent<MapKey>(out _));
                        if (!pathMatch)
                            continue;

                        if (isMapPath)
                        {
                            bool isUnique = item.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var mapMods) &&
                                            mapMods.ItemRarity == ExileCore.Shared.Enums.ItemRarity.Unique;
                            if (AllowUniqueMap)
                            {
                                if (!isUnique) continue;
                                if (!string.IsNullOrEmpty(UniqueMapName) &&
                                    !string.Equals(AtlasProgressionSystem.GetUniqueMapName(item), UniqueMapName, StringComparison.OrdinalIgnoreCase))
                                    continue;
                            }
                            else
                            {
                                if (isUnique || IsSpecialNonAtlasMapPath(item.Path)) continue;
                            }

                            if (MapEntityFilter != null && !MapEntityFilter(item))
                                continue;
                        }

                        int tier = isMapPath ? StashSystem.GetMapTier(item) : 0;
                        if (isMapPath && !AllowUniqueMap && (tier < 1 || tier > 16 || (MinMapTier > 0 && tier < MinMapTier)))
                            continue;

                        bool better = bestSlot == null || (PreferLowestTier ? tier < bestInvTier : tier > bestInvTier);
                        if (better)
                        {
                            bestSlot = slotItem;
                            bestInvTier = tier;
                        }
                    }
                }

                if (bestSlot != null)
                {
                    if (_insertAttempts >= MaxInsertAttempts)
                        return FailDevice($"[Select] Map failed to enter device slot 0 after {_insertAttempts} attempts (T{bestInvTier}, target='{TargetMapName}')");

                    var windowRect2 = gc.Window.GetWindowRectangle();
                    var slotRect = bestSlot.GetClientRect();
                    var absPos2 = new Vector2(windowRect2.X + slotRect.Center.X,
                        windowRect2.Y + slotRect.Center.Y);

                    bool inserted;
                    // Use direct PickAndPlace into device slot 0 in BackgroundMode OR as automatic
                    // fallback after 2 Ctrl+Clicks didn't move the map (e.g. 800x600 or sidebar focus).
                    bool usePickAndPlace = namedMapFlow && (BotInput.BackgroundMode || _insertAttempts >= 2);
                    if (usePickAndPlace)
                    {
                        var deviceSlot0 = atlas.GetChildFromIndices(DeviceSlotsPath)?.GetChildAtIndex(0);
                        if (deviceSlot0 != null && deviceSlot0.IsVisible)
                        {
                            var dstRect = deviceSlot0.GetClientRect();
                            var dstAbs = new Vector2(windowRect2.X + dstRect.Center.X, windowRect2.Y + dstRect.Center.Y);
                            inserted = BotInput.PickAndPlace(absPos2, dstAbs);
                        }
                        else
                        {
                            inserted = BotInput.CtrlClick(absPos2);
                        }
                    }
                    else
                    {
                        inserted = namedMapFlow
                            ? BotInput.CtrlClick(absPos2)
                            : BotInput.RightClick(absPos2);
                    }
                    if (inserted)
                    {
                        _insertAttempts++;
                        _lastActionTime = DateTime.Now;
                        Status = namedMapFlow
                            ? $"[Select] Placing T{bestInvTier} inventory map into {TargetMapName} slot (#{_insertAttempts}, {(usePickAndPlace ? "drag" : "ctrl+click")})"
                            : $"[Select] Right-clicking fragment from inventory (#{_insertAttempts})";
                    }
                    return MapDeviceResult.InProgress;
                }

                return FailDevice($"[Select] No matching '{_inventoryFragmentPath}' (minTier={MinMapTier}) in stash or inventory");
            }

            if (targetMap == null)
                return FailDevice($"[Select] No matching maps in stash ({checkedCount} items checked)");

            // Named map: Ctrl+click inserts into the already-selected node's device slot.
            // Auto-match: Right-click auto-selects the correct atlas node AND inserts.
            var rect = targetMap.GetClientRect();
            var windowRect = gc.Window.GetWindowRectangle();
            var clickPos = BotInput.RandomizeWithinRect(rect);
            var absPos = new Vector2(windowRect.X + clickPos.X, windowRect.Y + clickPos.Y);

            // Named map or ForceCtrlClick (farming): insert into device slot (PickAndPlace in BackgroundMode).
            // Auto-match (boss fragments only): Right-click to auto-select node + insert.
            bool useCtrlClick = namedMapFlow || ForceCtrlClick;
            bool clicked;
            if (useCtrlClick && BotInput.BackgroundMode)
            {
                var deviceSlot0 = atlas.GetChildFromIndices(DeviceSlotsPath)?.GetChildAtIndex(0);
                if (deviceSlot0 != null)
                {
                    var dstRect = deviceSlot0.GetClientRect();
                    var dstAbs = new Vector2(windowRect.X + dstRect.Center.X, windowRect.Y + dstRect.Center.Y);
                    clicked = BotInput.PickAndPlace(absPos, dstAbs);
                }
                else
                {
                    clicked = BotInput.CtrlClick(absPos);
                }
            }
            else
            {
                clicked = useCtrlClick
                    ? BotInput.CtrlClick(absPos)
                    : BotInput.RightClick(absPos);
            }
            if (!clicked)
                return MapDeviceResult.InProgress; // gate blocked, retry next tick

            _lastActionTime = DateTime.Now;
            Status = useCtrlClick
                ? $"[Select] Placing map into device"
                : "[Select] Right-clicking fragment into device";

            // Re-enter this phase — IsMapInDevice check will advance us
            return MapDeviceResult.InProgress;
        }

        /// <summary>
        /// Find and click the atlas node for the target map name.
        /// Resolves the dynamic canvas node offset (skipping full-canvas region/background layers)
        /// and verifies scaled coordinates against AtlasNodes.PosX/PosY so patch changes to
        /// background layer count never shift node selection.
        /// For special maps not in AtlasNodes (e.g., Simulacrum), falls back to
        /// right-clicking a matching fragment from the stash to auto-select the node.
        /// </summary>
        private MapDeviceResult TickSelectAtlasNode(GameController gc, Element atlas)
        {
            if (_nodeClickAttempts >= MaxClickAttempts)
                return FailDevice($"[Select] Failed to select {TargetMapName} after {MaxClickAttempts} attempts");

            // Close Inventory while panning/clicking Atlas nodes — on small windows (e.g. 800x600)
            // an open Inventory panel covers the right half of the Atlas canvas.
            if (gc.IngameState.IngameUi.InventoryPanel?.IsVisible == true)
            {
                if (BotInput.PressKey(Keys.I))
                {
                    _lastActionTime = DateTime.Now;
                    Status = "[Select] Closing inventory to uncover Atlas canvas";
                }
                return MapDeviceResult.InProgress;
            }

            // Try standard AtlasNodes name lookup. The web UI prefixes "supported"
            // map names with "★ " as a visual marker — the game files return the
            // bare name, so we strip the marker before comparing.
            var lookupName = StripMapPrefix(TargetMapName);
            var nodes = gc.Files?.AtlasNodes?.EntriesList;
            int nodeIndex = -1;
            if (nodes != null)
            {
                int limit = AllowUniqueMap ? nodes.Count : Math.Min(nodes.Count, 110);
                for (int i = 0; i < limit; i++)
                {
                    var node = nodes[i];
                    if (node == null) continue;
                    var name = node.Area?.Name;
                    if (name != null && name.Equals(lookupName, StringComparison.OrdinalIgnoreCase))
                    {
                        nodeIndex = i;
                        bool nodeIsUnique =
                            (node.Area?.Id?.Contains("Unique", StringComparison.OrdinalIgnoreCase) == true) ||
                            (i >= 110 && node.IsUniqueMap);
                        if (AllowUniqueMap == nodeIsUnique)
                            break;
                    }
                }
            }

            if (nodeIndex >= 0 && nodes != null)
            {
                // Found in AtlasNodes — resolve canvas element dynamically
                var canvas = atlas.GetChildAtIndex(0);
                if (canvas == null)
                {
                    Status = "[Select] Atlas canvas not found";
                    return MapDeviceResult.InProgress;
                }

                var nodeElement = FindAtlasNodeElement(gc, canvas, nodeIndex, out int resolvedUiIndex);
                if (nodeElement == null)
                    return FailDevice($"[Select] Atlas node element not found for '{TargetMapName}' (nodeIndex={nodeIndex}, canvasChildren={canvas.ChildCount})");

                // Check if node is on screen and not covered by sidebars/wrong device panel.
                // If off-screen or obstructed, drag-pan the Atlas canvas toward the safe center.
                var nodeRect = nodeElement.GetClientRect();
                var nodeCenter = new Vector2(nodeRect.Center.X, nodeRect.Center.Y);
                var windowRect = gc.Window.GetWindowRectangle();

                SharpDX.RectangleF? mapStashRect = null;
                var mapSidebar = atlas.GetChildAtIndex(3);
                if (mapSidebar?.IsVisible == true)
                {
                    var r = mapSidebar.GetClientRect();
                    if (r.Width > 20f && r.Width < windowRect.Width * 0.55f && r.Height > 40f)
                        mapStashRect = r;
                }

                SharpDX.RectangleF? invRect = null;
                var invPanel = gc.IngameState.IngameUi.InventoryPanel;
                if (invPanel?.IsVisible == true)
                {
                    var r = invPanel.GetClientRect();
                    if (r.Width > 20f && r.Width < windowRect.Width * 0.6f && r.Height > 40f)
                        invRect = r;
                }

                SharpDX.RectangleF? blockingDeviceRect = null;
                var devicePanel = atlas.GetChildAtIndex(7);
                if (devicePanel?.IsVisible == true)
                {
                    var r = devicePanel.GetClientRect();
                    if (r.Width > 20f && r.Height > 20f)
                        blockingDeviceRect = r;
                }

                bool canPan = TryComputeAtlasPanDrag(
                    nodeCenter,
                    windowRect.Width,
                    windowRect.Height,
                    mapStashRect,
                    invRect,
                    blockingDeviceRect,
                    out _,
                    out var dragFrom,
                    out var dragTo);

                if (canPan)
                {
                    // On 800x600 windows, an open Inventory panel hides the right ~40% of the Atlas.
                    // Close it while selecting the Atlas node to widen the drag & click area.
                    if (invRect.HasValue && _stalledPanCount >= 1)
                    {
                        if (BotInput.PressKey(System.Windows.Forms.Keys.I))
                        {
                            _lastActionTime = DateTime.Now;
                            Status = $"[Select] Closing inventory to clear Atlas view for {TargetMapName}";
                            return MapDeviceResult.InProgress;
                        }
                    }

                    // If Atlas hit its scroll boundary (_stalledPanCount >= 2) and the node is
                    // actually visible inside the window and not covered by sidebars, click it directly!
                    static bool OverlapsRect(Vector2 p, SharpDX.RectangleF? r) =>
                        r.HasValue && p.X >= r.Value.Left && p.X <= r.Value.Right &&
                        p.Y >= r.Value.Top && p.Y <= r.Value.Bottom;

                    bool directlyClickableAtEdge =
                        _stalledPanCount >= 2 &&
                        nodeCenter.X >= 10f && nodeCenter.X <= windowRect.Width - 10f &&
                        nodeCenter.Y >= 10f && nodeCenter.Y <= windowRect.Height - 10f &&
                        !OverlapsRect(nodeCenter, mapStashRect) &&
                        !OverlapsRect(nodeCenter, invRect) &&
                        !OverlapsRect(nodeCenter, blockingDeviceRect);

                    if (!directlyClickableAtEdge)
                    {
                        if (_lastPanNodePos.HasValue)
                        {
                            float moved = Vector2.Distance(nodeCenter, _lastPanNodePos.Value);
                            if (moved < 8f)
                                _stalledPanCount++;
                            else
                            {
                                _stalledPanCount = 0;
                                // Real pan progress — refresh phase timer so multi-step pans on 800x600 never time out
                                _phaseStartTime = DateTime.Now;
                            }
                        }

                        if (_panAttempts >= MaxPanAttempts || _stalledPanCount >= 4)
                            return FailDevice($"[Select] Could not pan Atlas to {TargetMapName} (pos={nodeCenter.X:F0},{nodeCenter.Y:F0}, pans={_panAttempts}, stalled={_stalledPanCount})");

                        // If previous drag stalled (cursor likely pressed on an Atlas node icon instead of empty canvas),
                        // shift the drag anchor to an alternate clear region of the canvas.
                        Vector2 anchorOffset = _stalledPanCount switch
                        {
                            1 => new Vector2(0f, -55f),
                            2 => new Vector2(60f, 0f),
                            3 => new Vector2(-60f, 45f),
                            _ => Vector2.Zero
                        };
                        var adjFrom = new Vector2(
                            Math.Clamp(dragFrom.X + anchorOffset.X, 40f, Math.Max(80f, windowRect.Width - 40f)),
                            Math.Clamp(dragFrom.Y + anchorOffset.Y, 60f, Math.Max(100f, windowRect.Height - 60f)));
                        var adjTo = new Vector2(
                            Math.Clamp(dragTo.X + anchorOffset.X, 40f, Math.Max(80f, windowRect.Width - 40f)),
                            Math.Clamp(dragTo.Y + anchorOffset.Y, 60f, Math.Max(100f, windowRect.Height - 60f)));

                        var absFrom = new Vector2(windowRect.X + adjFrom.X, windowRect.Y + adjFrom.Y);
                        var absTo = new Vector2(windowRect.X + adjTo.X, windowRect.Y + adjTo.Y);
                        if (!BotInput.Drag(absFrom, absTo))
                            return MapDeviceResult.InProgress;

                        _lastPanNodePos = nodeCenter;
                        _panAttempts++;
                        _lastActionTime = DateTime.Now;
                        Status = $"[Select] Panning Atlas toward {TargetMapName} ({nodeCenter.X:F0},{nodeCenter.Y:F0}, pan {_panAttempts}/{MaxPanAttempts})";
                        return MapDeviceResult.InProgress;
                    }
                }

                var absPos = new Vector2(windowRect.X + nodeCenter.X, windowRect.Y + nodeCenter.Y);
                if (!BotInput.Click(absPos))
                    return MapDeviceResult.InProgress;

                _panAttempts = 0;
                _lastPanNodePos = null;
                _stalledPanCount = 0;
                _lastActionTime = DateTime.Now;
                _nodeClickAttempts++;
                Status = $"[Select] Clicking {TargetMapName} node (idx {resolvedUiIndex}, attempt {_nodeClickAttempts})";
                return MapDeviceResult.InProgress;
            }

            // Not in AtlasNodes (special map like Simulacrum) — right-click a matching
            // fragment from the stash to auto-select the correct atlas node.
            if (_mapFilter == null)
            {
                Status = $"[Select] Map '{TargetMapName}' not found in AtlasNodes and no map filter set";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            // Longer cooldown for right-click selection — game needs time to open the device panel
            const float RightClickSelectCooldownMs = 1500;
            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < RightClickSelectCooldownMs)
            {
                Status = $"[Select] Waiting for device panel after right-click ({_nodeClickAttempts}/{MaxClickAttempts})";
                return MapDeviceResult.InProgress;
            }

            var mapStash = atlas.GetChildFromIndices(MapStashPath);
            if (mapStash == null)
            {
                Status = "[Select] Map stash not found for right-click select";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            for (int i = 0; i < mapStash.ChildCount; i++)
            {
                var item = mapStash.GetChildAtIndex(i);
                if (item == null || item.Type != ElementType.InventoryItem)
                    continue;
                if (!_mapFilter(item))
                    continue;

                var rect = item.GetClientRect();
                var windowRect2 = gc.Window.GetWindowRectangle();
                var clickPos = BotInput.RandomizeWithinRect(rect);
                var absPos2 = new Vector2(windowRect2.X + clickPos.X, windowRect2.Y + clickPos.Y);
                if (BotInput.RightClick(absPos2))
                {
                    _lastActionTime = DateTime.Now;
                    _nodeClickAttempts++;
                    Status = $"[Select] Right-clicking fragment to select {TargetMapName} (attempt {_nodeClickAttempts})";
                }
                return MapDeviceResult.InProgress;
            }

            Status = $"[Select] No matching fragments in stash to select {TargetMapName}";
            _phase = MapDevicePhase.Idle;
            return MapDeviceResult.Failed;
        }

        /// <summary>
        /// Dynamically locates the UI element on the Atlas canvas for <paramref name="nodeIndex"/>.
        /// Skips full-canvas background/region layers to detect <c>nodeStartOffset</c>, then verifies
        /// that local canvas coordinates (<c>ch.X, ch.Y</c>) match scaled <c>AtlasNodes.PosX/PosY</c>.
        /// Falls back to scanning node-sized elements near the expected coordinates if indices shifted.
        /// </summary>
        private static Element? FindAtlasNodeElement(GameController gc, Element canvas, int nodeIndex, out int resolvedUiIndex)
        {
            resolvedUiIndex = -1;
            var nodes = gc.Files?.AtlasNodes?.EntriesList;
            if (nodes == null || nodeIndex < 0 || nodeIndex >= nodes.Count)
                return null;

            int childCount = (int)canvas.ChildCount;
            if (childCount <= 0)
                return null;

            // 1. Dynamically detect where node icons start on canvas (skip background/region layers)
            int nodeStartOffset = -1;
            int scanLimit = Math.Min(childCount, 40);
            for (int j = 0; j < scanLimit; j++)
            {
                var ch = canvas.GetChildAtIndex(j);
                if (ch == null) continue;
                var r = ch.GetClientRect();
                if (r.Width > 5 && r.Width < 100 && r.Height > 5 && r.Height < 100 && (ch.X != 0 || ch.Y != 0))
                {
                    nodeStartOffset = j;
                    break;
                }
            }

            if (nodeStartOffset < 0)
                nodeStartOffset = 12;

            // 2. Calibrate local-canvas scale factor from node 0 (PoE 3.30 ≈ 5.64x)
            float scaleX = 5.64f;
            float scaleY = 5.64f;
            if (nodes.Count > 0 && nodeStartOffset < childCount)
            {
                var n0 = nodes[0];
                var c0 = canvas.GetChildAtIndex(nodeStartOffset);
                if (n0.PosX > 1f && n0.PosY > 1f && c0 != null && c0.X > 10f && c0.Y > 10f)
                {
                    scaleX = c0.X / n0.PosX;
                    scaleY = c0.Y / n0.PosY;
                }
            }

            var targetNode = nodes[nodeIndex];
            float expectedX = targetNode.PosX * scaleX;
            float expectedY = targetNode.PosY * scaleY;
            bool hasExpectedPos = targetNode.PosX > 1f && targetNode.PosY > 1f;

            // 3. Direct offset check (fast path)
            int directIdx = nodeStartOffset + nodeIndex;
            if (directIdx >= 0 && directIdx < childCount)
            {
                var cand = canvas.GetChildAtIndex(directIdx);
                if (cand != null)
                {
                    var r = cand.GetClientRect();
                    if (r.Width > 5 && r.Width < 100 && r.Height > 5 && r.Height < 100)
                    {
                        if (!hasExpectedPos)
                        {
                            resolvedUiIndex = directIdx;
                            return cand;
                        }
                        float dx = Math.Abs(cand.X - expectedX);
                        float dy = Math.Abs(cand.Y - expectedY);
                        if (dx <= Math.Max(40f, expectedX * 0.15f) && dy <= Math.Max(40f, expectedY * 0.15f))
                        {
                            resolvedUiIndex = directIdx;
                            return cand;
                        }
                    }
                }
            }

            // 4. Fallback scan by scaled local coordinates if index shifted
            if (hasExpectedPos)
            {
                Element? best = null;
                int bestIdx = -1;
                float bestDist = float.MaxValue;
                int endIdx = Math.Min(childCount, nodeStartOffset + Math.Max(nodes.Count, 140));
                for (int j = nodeStartOffset; j < endIdx; j++)
                {
                    var ch = canvas.GetChildAtIndex(j);
                    if (ch == null) continue;
                    var r = ch.GetClientRect();
                    if (r.Width <= 5 || r.Width >= 100 || r.Height <= 5 || r.Height >= 100)
                        continue;

                    float dx = ch.X - expectedX;
                    float dy = ch.Y - expectedY;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = ch;
                        bestIdx = j;
                    }
                }

                if (best != null && bestDist <= 35f)
                {
                    resolvedUiIndex = bestIdx;
                    return best;
                }
            }

            return null;
        }

        // --- Phase: Click activate ---

        private MapDeviceResult TickActivate(GameController gc)
        {
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible != true)
            {
                // Atlas closed — portals may have spawned
                _phase = MapDevicePhase.WaitForPortals;
                _phaseStartTime = DateTime.Now;
                _activateClicks = 0;
                Status = "Atlas closed — waiting for portals";
                return MapDeviceResult.InProgress;
            }

            if (_activateClicks > 0 &&
                (DateTime.Now - _lastActionTime).TotalMilliseconds < ActivateRetryCooldownMs)
            {
                Status = $"Waiting for atlas to close after activate ({_activateClicks}/{MaxActivateClicks})";
                return MapDeviceResult.InProgress;
            }

            if (_activateClicks >= MaxActivateClicks)
                return FailDevice($"[Activate] Atlas did not close after {_activateClicks} Activate clicks for '{TargetMapName}' — node may be locked or map invalid");

            var activateBtn = atlas.GetChildFromIndices(ActivateButtonPath);
            var windowRect = gc.Window.GetWindowRectangle();
            SharpDX.RectangleF activateRect = (activateBtn != null && activateBtn.IsVisible)
                ? activateBtn.GetClientRect()
                : default;

            bool rectValid = activateRect.Width >= 20f && activateRect.Height >= 10f &&
                             activateRect.Center.X > 4f && activateRect.Center.X < windowRect.Width - 4f &&
                             activateRect.Center.Y > 4f && activateRect.Center.Y < windowRect.Height - 4f;

            // Fallback: locate the visible Activate button by text if child index shifted or resized
            if (!rectValid)
            {
                var fallbackBtn = FindButtonByText(atlas, windowRect, "Activate");
                if (fallbackBtn != null)
                {
                    activateBtn = fallbackBtn;
                    activateRect = fallbackBtn.GetClientRect();
                    rectValid = activateRect.Width >= 20f && activateRect.Height >= 10f &&
                                activateRect.Center.X > 4f && activateRect.Center.X < windowRect.Width - 4f &&
                                activateRect.Center.Y > 4f && activateRect.Center.Y < windowRect.Height - 4f;
                }
            }

            if (activateBtn == null || !activateBtn.IsVisible || !rectValid)
            {
                Status = "Activate button not found or off-screen";
                return MapDeviceResult.InProgress;
            }

            // Don't click a greyed-out button — it'll register a fake "click" with
            // no effect and leave us spinning in WaitForPortals forever. The button
            // becomes IsActive==true only after a map is loaded into slot 0.
            // Check parent too in case FindButtonByText returned the inner text label.
            bool activateEnabled = activateBtn.IsActive || (activateBtn.Parent?.IsActive == true);
            if (!activateEnabled)
            {
                _activateBounceCount++;
                if (_activateBounceCount >= MaxActivateBounces)
                    return FailDevice($"[Activate] Activate button stayed disabled after {_activateBounceCount} checks (mapInSlot={IsMapInDevice(atlas)}, target='{TargetMapName}')");

                // Bounce back to SelectMap so the map-insertion path runs again.
                Status = $"Activate button greyed out ({_activateBounceCount}/{MaxActivateBounces}) — returning to map selection";
                _phase = MapDevicePhase.SelectMap;
                _phaseStartTime = DateTime.Now;
                return MapDeviceResult.InProgress;
            }

            if (!BotInput.ClickLabel(gc, activateRect))
            {
                Status = "[Activate] Waiting for input gate";
                return MapDeviceResult.InProgress;
            }
            _activateClicks++;
            _lastActionTime = DateTime.Now;

            // Stay in Activate phase — next tick will detect atlas closing (lines above)
            // and transition to WaitForPortals only after verification
            Status = $"Clicked activate ({_activateClicks}/{MaxActivateClicks}) — waiting for atlas to close";
            return MapDeviceResult.InProgress;
        }

        private static Element? FindButtonByText(Element root, SharpDX.RectangleF windowRect, string textMatch)
        {
            Element? found = null;
            void Walk(Element el, int depth)
            {
                if (el == null || !el.IsVisible || depth > 7 || found != null) return;
                var txt = el.Text?.Trim();
                if (!string.IsNullOrEmpty(txt) && txt.Equals(textMatch, StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = el;
                    var r = candidate.GetClientRect();
                    if ((r.Width < 35f || r.Height < 14f) && el.Parent != null && el.Parent.IsVisible)
                    {
                        var pr = el.Parent.GetClientRect();
                        if (pr.Width >= 35f && pr.Width <= 420f && pr.Height >= 14f && pr.Height <= 110f)
                        {
                            candidate = el.Parent;
                            r = pr;
                        }
                    }
                    if (r.Width >= 20f && r.Height >= 10f &&
                        r.Center.X > 4f && r.Center.X < windowRect.Width - 4f &&
                        r.Center.Y > 4f && r.Center.Y < windowRect.Height - 4f)
                    {
                        found = candidate;
                        return;
                    }
                }
                var kids = el.Children;
                if (kids == null) return;
                for (int i = 0; i < kids.Count; i++)
                    Walk(kids[i], depth + 1);
            }
            Walk(root, 0);
            return found;
        }

        // --- Phase: Wait for portals to appear ---

        private MapDeviceResult TickWaitForPortals(GameController gc)
        {
            if ((DateTime.Now - _phaseStartTime).TotalSeconds > BasePortalWaitTimeoutSeconds + ExtraLatencySec)
            {
                Status = "Timed out waiting for portals";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            var portal = FindNearestPortal(gc);
            if (portal != null)
            {
                // Wait 1s after first portal appears for all 6 to spawn,
                // so we can pick the best (southmost) one
                if (!_portalFirstSeenAt.HasValue)
                {
                    _portalFirstSeenAt = DateTime.Now;
                    Status = "Portals appearing — waiting for all to spawn...";
                    return MapDeviceResult.InProgress;
                }
                if ((DateTime.Now - _portalFirstSeenAt.Value).TotalMilliseconds < 1000)
                {
                    Status = "Portals appearing — waiting for all to spawn...";
                    return MapDeviceResult.InProgress;
                }

                _phase = MapDevicePhase.EnterPortal;
                _phaseStartTime = DateTime.Now;
                _portalFirstSeenAt = null;
                _portalInteractStarted = false;
                _portalMissingSince = null;
                Status = "Portals found — entering";
                return MapDeviceResult.InProgress;
            }

            Status = "Waiting for portals...";
            return MapDeviceResult.InProgress;
        }

        // --- Phase: Click a portal to enter the map ---

        private MapDeviceResult TickEnterPortal(GameController gc, NavigationSystem nav)
        {
            // Check if we're loading (means we entered)
            if (gc.IsLoading)
            {
                Interaction?.Cancel(gc);
                _phase = MapDevicePhase.Idle;
                _mapFilter = null;
                TargetMapName = null;
                MinMapTier = 0;
                _portalInteractStarted = false;
                _portalMissingSince = null;
                Status = "Entering map";
                return MapDeviceResult.Succeeded;
            }

            // Check if we left hideout
            if (!gc.Area.CurrentArea.IsHideout)
            {
                Interaction?.Cancel(gc);
                _phase = MapDevicePhase.Idle;
                _mapFilter = null;
                TargetMapName = null;
                MinMapTier = 0;
                _portalInteractStarted = false;
                _portalMissingSince = null;
                Status = "Entered map";
                return MapDeviceResult.Succeeded;
            }

            // Close UI panels that block portal clicks
            var stashBlocking = gc.IngameState.IngameUi.StashElement?.IsVisible == true;
            var invBlocking = gc.IngameState.IngameUi.InventoryPanel?.IsVisible == true;
            if (stashBlocking || invBlocking)
            {
                BotInput.PressKey(Keys.Escape);
                _lastActionTime = DateTime.Now;
                Status = $"[Enter] Closing panels before portal click (stash={stashBlocking} inv={invBlocking})";
                return MapDeviceResult.InProgress;
            }

            // Delegate to InteractionSystem — handles navigate, proximity, click, verify.
            // InteractionSystem is already ticked by the mode each frame; we just
            // start the interaction and monitor IsBusy / status.
            if (Interaction != null)
            {
                if (Interaction.IsBusy)
                {
                    Status = $"[Enter] {Interaction.Status}";
                    // Area change / loading detection above handles success
                    return MapDeviceResult.InProgress;
                }

                // Interaction finished without area change — it either failed or
                // succeeded and PoE is taking 1-3s before IsLoading turns true while
                // the consumed portal entity has already disappeared. Give a short
                // loading grace period before declaring failure so we don't falsely
                // blacklist an Atlas node right as the map finishes loading.
                var portal = FindNearestPortal(gc);
                if (portal == null)
                {
                    if (_portalInteractStarted)
                    {
                        _portalMissingSince ??= DateTime.Now;
                        double missingSec = (DateTime.Now - _portalMissingSince.Value).TotalSeconds;
                        if (missingSec < PortalDisappearGraceSeconds + ExtraLatencySec)
                        {
                            Status = $"[Enter] Waiting for map load after portal click ({missingSec:F1}s)...";
                            return MapDeviceResult.InProgress;
                        }
                    }

                    return FailDevice("Portal disappeared");
                }

                _portalMissingSince = null;
                _portalInteractStarted = true;
                Interaction.InteractWithEntity(portal, nav, requireProximity: true);
                Status = "[Enter] Interacting with portal";
                return MapDeviceResult.InProgress;
            }

            // Fallback if Interaction not wired (shouldn't happen)
            return FailDevice("[Enter] No InteractionSystem available");
        }

        // --- Helpers ---

        private static bool IsSpecialNonAtlasMapPath(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.Contains("Tier17", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Blight", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Uber", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Pure geometry helper for Atlas canvas panning. Returns <c>true</c> if
        /// <paramref name="nodeCenter"/> is outside the safe clickable region of the
        /// Atlas window or covered by a visible sidebar / inventory / device panel, and
        /// outputs a clamped drag segment (<paramref name="dragFrom"/> → <paramref name="dragTo"/>)
        /// inside the open canvas to pull the node toward <paramref name="safeCenter"/>.
        /// Returns <c>false</c> when the node is already safely clickable.
        /// </summary>
        public static bool TryComputeAtlasPanDrag(
            Vector2 nodeCenter,
            float windowW,
            float windowH,
            SharpDX.RectangleF? mapStashRect,
            SharpDX.RectangleF? invRect,
            SharpDX.RectangleF? blockingDeviceRect,
            out Vector2 safeCenter,
            out Vector2 dragFrom,
            out Vector2 dragTo)
        {
            float safeLeft = 24f;
            float safeTop = 48f;
            float safeRight = windowW - 24f;
            float safeBottom = windowH - 32f;

            if (mapStashRect.HasValue)
            {
                var r = mapStashRect.Value;
                if (r.Width > 20f && r.Width < windowW * 0.6f && r.Left < windowW * 0.35f)
                    safeLeft = Math.Max(safeLeft, r.Right + 16f);
            }

            if (invRect.HasValue)
            {
                var r = invRect.Value;
                if (r.Width > 20f && r.Width < windowW * 0.6f && r.Right > windowW * 0.65f)
                    safeRight = Math.Min(safeRight, r.Left - 16f);
            }

            if (blockingDeviceRect.HasValue)
            {
                var r = blockingDeviceRect.Value;
                if (r.Top > windowH * 0.35f && r.Top - safeTop >= 120f)
                    safeBottom = Math.Min(safeBottom, r.Top - 16f);
            }

            if (safeRight - safeLeft < 80f)
            {
                safeLeft = windowW * 0.25f;
                safeRight = windowW * 0.75f;
            }
            if (safeBottom - safeTop < 80f)
            {
                safeTop = windowH * 0.2f;
                safeBottom = windowH * 0.8f;
            }

            safeCenter = new Vector2((safeLeft + safeRight) * 0.5f, (safeTop + safeBottom) * 0.5f);

            static bool OverlapsPadded(Vector2 p, SharpDX.RectangleF? rect, float pad)
            {
                if (!rect.HasValue) return false;
                var r = rect.Value;
                return p.X >= r.Left - pad && p.X <= r.Right + pad &&
                       p.Y >= r.Top - pad && p.Y <= r.Bottom + pad;
            }

            bool insideSafe =
                nodeCenter.X >= safeLeft && nodeCenter.X <= safeRight &&
                nodeCenter.Y >= safeTop && nodeCenter.Y <= safeBottom &&
                !OverlapsPadded(nodeCenter, mapStashRect, 8f) &&
                !OverlapsPadded(nodeCenter, invRect, 8f) &&
                !OverlapsPadded(nodeCenter, blockingDeviceRect, 8f);

            if (insideSafe)
            {
                dragFrom = default;
                dragTo = default;
                return false;
            }

            var needed = safeCenter - nodeCenter;
            float maxDx = Math.Max(40f, (safeRight - safeLeft) * 0.65f);
            float maxDy = Math.Max(40f, (safeBottom - safeTop) * 0.65f);

            float scale = 1f;
            if (Math.Abs(needed.X) > maxDx)
                scale = Math.Min(scale, maxDx / Math.Abs(needed.X));
            if (Math.Abs(needed.Y) > maxDy)
                scale = Math.Min(scale, maxDy / Math.Abs(needed.Y));

            var step = needed * scale;
            float stepLen = step.Length();
            if (stepLen > 0.1f && stepLen < 35f)
            {
                float maxBoostX = Math.Abs(step.X) > 0.01f ? maxDx / Math.Abs(step.X) : float.MaxValue;
                float maxBoostY = Math.Abs(step.Y) > 0.01f ? maxDy / Math.Abs(step.Y) : float.MaxValue;
                float boost = Math.Min(35f / stepLen, Math.Min(maxBoostX, maxBoostY));
                if (boost > 1f)
                    step *= boost;
            }

            dragFrom = safeCenter - step * 0.5f;
            dragTo = safeCenter + step * 0.5f;
            return true;
        }

        private Entity? FindMapDevice(GameController gc)
        {
            Entity? fallback = null;

            try
            {
                foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (!entity.IsTargetable)
                        continue;

                    // Primary: RenderName exactly "Map Device" — works for standard and variant devices
                    // (variant decorative piece is "Map Device 1", so exact match avoids it)
                    if (entity.RenderName == "Map Device")
                        return entity;

                    // Fallback: standard map device by path (legacy detection)
                    if (fallback == null && entity.Type == EntityType.IngameIcon &&
                        entity.Path != null && entity.Path.Contains("MappingDevice"))
                        fallback = entity;
                }
            }
            catch (IndexOutOfRangeException)
            {
                // ExileCore entity component dictionary can race during entity load/unload — retry next tick
                return null;
            }

            return fallback;
        }

        private Entity? FindNearestPortal(GameController gc) =>
            Modes.Shared.ModeHelpers.FindNearestPortal(gc);

        private bool IsMapInDevice(Element atlas)
        {
            var slots = atlas.GetChildFromIndices(DeviceSlotsPath);
            if (slots == null) return false;

            // Slot 0 has ChildCount==2 when occupied (child[1] is the InventoryItem)
            var slot0 = slots.GetChildAtIndex(0);
            return slot0 != null && slot0.ChildCount >= 2;
        }

        /// <summary>
        /// Activate button is READY (clickable, not greyed-out) iff its
        /// <c>IsActive</c> flag is true. The element's <c>IsVisible</c> stays
        /// true the entire time the device panel is open — the disabled button
        /// is rendered, just unclickable. Using IsVisible as the readiness check
        /// makes the bot think activation succeeded (button "visible") and skip
        /// map insertion + spin in WaitForPortals forever.
        /// </summary>
        private bool IsActivateButtonReady(Element atlas)
        {
            var btn = atlas.GetChildFromIndices(ActivateButtonPath);
            return btn != null && btn.IsVisible && btn.IsActive;
        }

        /// <summary>
        /// Strip the web UI's "★ " supported-map marker (and any leading whitespace)
        /// from a map name so it matches the bare names that the game's AtlasNodes
        /// and device panel return.
        /// </summary>
        private static string? StripMapPrefix(string? name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            return name.TrimStart('★', ' ', '\u00a0').Trim();
        }

        /// <summary>
        /// After the map is loaded into the device, decide the next phase. If the
        /// caller supplied scarab paths, route through <see cref="MapDevicePhase.InsertScarabs"/>
        /// first; otherwise jump straight to <see cref="MapDevicePhase.Activate"/>.
        /// </summary>
        private MapDevicePhase NextPhaseAfterMapLoaded()
        {
            return ScarabPaths != null && ScarabPaths.Count > 0
                ? MapDevicePhase.InsertScarabs
                : MapDevicePhase.Activate;
        }

        /// <summary>
        /// Count empty scarab slots (device slots 1-5; slot 0 is the map). Returns 0
        /// when the slots panel is missing — caller should fall through to activate
        /// rather than spinning.
        /// </summary>
        private int CountEmptyScarabSlots(Element atlas)
        {
            var slots = atlas.GetChildFromIndices(DeviceSlotsPath);
            if (slots == null) return 0;
            int empty = 0;
            for (int i = 1; i <= 5; i++)
            {
                var s = slots.GetChildAtIndex(i);
                if (s != null && s.IsVisible && s.ChildCount < 2) empty++;
            }
            return empty;
        }

        // --- Phase: Insert scarabs from inventory into device slots ---

        /// <summary>
        /// Insert scarabs from inventory by ctrl+clicking each one. The game auto-fills
        /// the next empty device slot per click — no per-slot targeting needed. Loops
        /// until either every configured-path inventory item has been clicked, or all
        /// 5 device scarab slots are full, or no matching inventory item remains.
        /// </summary>
        private MapDeviceResult TickInsertScarabs(GameController gc)
        {
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible != true)
            {
                // Atlas closed — UI race, fall through. WaitForPortals will pick up.
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                Status = "[Scarabs] Atlas closed — proceeding to activate";
                return MapDeviceResult.InProgress;
            }

            // No scarabs configured — shouldn't happen since we only enter this phase
            // when ScarabPaths is non-empty, but defend anyway.
            if (ScarabPaths == null || ScarabPaths.Count == 0)
            {
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                return MapDeviceResult.InProgress;
            }

            // Settle window after each ctrl+click — same reason as map insertion: the
            // device UI takes time to re-render slot occupancy. Without this we'd
            // double-click and over-stuff slots.
            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < InsertSettleMs)
            {
                Status = $"[Scarabs] Waiting {InsertSettleMs}ms for slot to update";
                return MapDeviceResult.InProgress;
            }

            // All 5 scarab slots full → done.
            int empty = CountEmptyScarabSlots(atlas);
            if (empty <= 0)
            {
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                Status = "[Scarabs] All slots full — activating";
                return MapDeviceResult.InProgress;
            }

            // Find the first matching inventory item.
            var invItems = gc.IngameState.ServerData?.PlayerInventories?[0]?.Inventory?.InventorySlotItems;
            if (invItems == null)
            {
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                Status = "[Scarabs] Inventory not readable — activating";
                return MapDeviceResult.InProgress;
            }

            ExileCore.PoEMemory.MemoryObjects.ServerInventory.InventSlotItem? targetSlot = null;
            string? matchedPath = null;
            foreach (var slotItem in invItems)
            {
                var item = slotItem?.Item;
                var path = item?.Path;
                if (string.IsNullOrEmpty(path)) continue;
                string? baseName = null;
                if (item != null && item.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var baseComp))
                    baseName = baseComp?.Name;

                foreach (var sp in ScarabPaths)
                {
                    if (string.IsNullOrWhiteSpace(sp) || ScarabDatabase.IsLegacyRemovedScarab(sp))
                        continue;

                    if (path.Contains(sp, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrEmpty(baseName) && baseName.Contains(sp, StringComparison.OrdinalIgnoreCase)))
                    {
                        targetSlot = slotItem;
                        matchedPath = sp;
                        break;
                    }
                }
                if (targetSlot != null) break;
            }

            if (targetSlot == null)
            {
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                Status = $"[Scarabs] No more matching scarabs in inventory ({empty} slots empty) — activating";
                return MapDeviceResult.InProgress;
            }

            if (!CanAct()) return MapDeviceResult.InProgress;

            var rect = targetSlot.GetClientRect();
            var windowRect = gc.Window.GetWindowRectangle();
            var absPos = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);

            bool scarabInserted = false;
            if (BotInput.BackgroundMode)
            {
                var slotsEl = atlas.GetChildFromIndices(DeviceSlotsPath);
                Element? emptySlotEl = null;
                if (slotsEl != null)
                {
                    for (int i = 1; i <= 5; i++)
                    {
                        var s = slotsEl.GetChildAtIndex(i);
                        if (s != null && s.IsVisible && s.ChildCount < 2) { emptySlotEl = s; break; }
                    }
                }
                if (emptySlotEl != null)
                {
                    var dstRect = emptySlotEl.GetClientRect();
                    var dstAbs = new Vector2(windowRect.X + dstRect.Center.X, windowRect.Y + dstRect.Center.Y);
                    scarabInserted = BotInput.PickAndPlace(absPos, dstAbs);
                }
                else
                {
                    scarabInserted = BotInput.CtrlClick(absPos);
                }
            }
            else
            {
                scarabInserted = BotInput.CtrlClick(absPos);
            }

            if (scarabInserted)
            {
                _lastActionTime = DateTime.Now;
                Status = $"[Scarabs] Inserting '{matchedPath}' (empty slots: {empty})";
            }
            return MapDeviceResult.InProgress;
        }

        // --- Static map filter helpers ---

        /// <summary>
        /// Filter for blighted maps (has InfectedMap mod, NOT UberInfectedMap).
        /// </summary>
        public static bool IsBlightedMap(Element item)
        {
            var entity = item.Entity;
            if (entity == null) return false;
            if (!entity.Path?.Contains("Maps/") == true) return false;
            if (!entity.TryGetComponent<Mods>(out var mods)) return false;
            return mods.ItemMods?.Any(m => m.RawName == "InfectedMap") == true;
        }

        /// <summary>
        /// Filter for blight-ravaged maps (has UberInfectedMap mod).
        /// </summary>
        public static bool IsBlightRavagedMap(Element item)
        {
            var entity = item.Entity;
            if (entity == null) return false;
            if (!entity.Path?.Contains("Maps/") == true) return false;
            if (!entity.TryGetComponent<Mods>(out var mods)) return false;
            return mods.ItemMods?.Any(m => m.RawName.StartsWith("UberInfectedMap")) == true;
        }

        /// <summary>
        /// Filter for any blighted or blight-ravaged map.
        /// </summary>
        public static bool IsAnyBlightMap(Element item)
        {
            return IsBlightedMap(item) || IsBlightRavagedMap(item);
        }

        /// <summary>
        /// Filter for simulacrum fragments.
        /// </summary>
        public static bool IsSimulacrum(Element item)
        {
            var entity = item.Entity;
            if (entity == null) return false;
            return entity.Path?.EndsWith("CurrencyAfflictionFragment") == true;
        }

        /// <summary>
        /// Filter for any standard map (not blighted, not simulacrum).
        /// </summary>
        public static bool IsStandardMap(Element item)
        {
            var entity = item.Entity;
            if (entity == null) return false;
            if (!entity.Path?.Contains("Maps/MapKey") == true) return false;
            if (!entity.TryGetComponent<Mods>(out var mods)) return true; // no mods = normal map
            var modNames = mods.ItemMods;
            if (modNames == null) return true;
            return !modNames.Any(m => m.RawName == "InfectedMap" || m.RawName.StartsWith("UberInfectedMap"));
        }
    }

    public enum MapDevicePhase
    {
        Idle,
        NavigateToDevice,
        OpenDevice,
        SelectMap,
        InsertScarabs,
        Activate,
        WaitForPortals,
        EnterPortal,
    }

    public enum MapDeviceResult
    {
        None,
        InProgress,
        Succeeded,
        Failed,
    }
}
