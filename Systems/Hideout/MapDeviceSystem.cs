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
        private DateTime _lastClosePanelAt;
        private Func<Element, bool>? _mapFilter;
        private string? _inventoryFragmentPath; // fallback: right-click from inventory if stash has none
        private const float ActionCooldownMs = 60;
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
        /// Session-level blacklist of map item addresses that the Map Device refused to accept
        /// into slot 0 (e.g., Vaal Temple, special fixed-layout maps, or incompatible keys).
        /// Prevents infinite retry loops in hideout and lets StashSystem dump the rejected map.
        /// </summary>
        private static readonly HashSet<long> _rejectedMapAddresses = new();

        public static bool IsRejectedMap(long address) => address != 0 && _rejectedMapAddresses.Contains(address);

        public static void MarkRejectedMap(long address)
        {
            if (address != 0)
                _rejectedMapAddresses.Add(address);
        }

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

        /// <summary>
        /// PoE 3.30 circular Thread slot configuration (e.g. "Legion Thread", count 3).
        /// When non-empty and TargetThreadCount > 0, ConfigureThreads verifies the slot
        /// before Activate — if already set to the target thread &amp; count, zero clicks are spent!
        /// </summary>
        public string TargetThreadName { get; set; } = "";
        public int TargetThreadCount { get; set; }
        public Action<string>? Log { get; set; }

        /// <summary>Optional callback fired when a map activates &amp; Atlas closes: (mapName, minTier, threadName, threadCount).</summary>
        public Action<string, int, string, int>? OnMapOpened { get; set; }

        /// <summary>Last known remaining stock per Thread type (updated from Map Device picker / decremented on map open).</summary>
        private readonly Dictionary<string, int> _knownThreadStocks = new(StringComparer.OrdinalIgnoreCase);

        public int GetKnownThreadStock(string? threadName)
        {
            if (string.IsNullOrWhiteSpace(threadName)) return -1;
            return _knownThreadStocks.TryGetValue(threadName.Trim(), out var v) ? v : -1;
        }

        public void SetKnownThreadStock(string threadName, int count)
        {
            if (string.IsNullOrWhiteSpace(threadName) || count < 0) return;
            _knownThreadStocks[threadName.Trim()] = count;
        }

        // Thread slot configuration state
        private int _threadConfigActions;
        private int _threadLastSeenCount = -1;
        private int _threadNoChangeClicks;
        private bool _threadPickerOpened;
        private int _threadPickerMissTicks;
        private bool _threadPickerClicked;
        private int _threadPickerPostClickTicks;
        private int _threadHoverSlotIndex = -1;
        private int _threadHoverTicks;
        private int _threadVerifiedSlotIndex = -1;
        private int _threadStraySlotIndex = -1;
        private int _consecutiveThreadVerifyFailures;
        private bool _threadVerifyFallbackBypass;
        private const int MaxConsecutiveThreadVerifyFailures = 2;
        private readonly HashSet<int> _threadOccupiedBeforePicker = new();
        private const int MaxThreadConfigActions = 14;
        private const int ThreadActionSettleMs = 260;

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

        // Scarab insertion per-type cap detection (prevents 30s timeout when a scarab has map limit < 5)
        private readonly HashSet<string> _cappedScarabPaths = new(StringComparer.OrdinalIgnoreCase);
        private string? _lastScarabPathAttempted;
        private int _lastScarabEmptyCount = -1;
        private int _scarabSameEmptyAttempts;

        // Inventory fragment fallback & anti-loop counters
        private int _invOpenAttempts;
        private int _insertAttempts;
        private int _activateBounceCount;
        private int _activateClicks;
        private int _minRequiredSlotTier;
        private string? _minRequiredTierTargetName;
        public int MinRequiredSlotTier =>
            string.IsNullOrEmpty(TargetMapName)
            || string.IsNullOrEmpty(_minRequiredTierTargetName)
            || string.Equals(_minRequiredTierTargetName, TargetMapName, StringComparison.OrdinalIgnoreCase)
                ? _minRequiredSlotTier
                : 0;
        private const int MaxInvOpenAttempts = 5;
        private const int MaxInsertAttempts = 6;
        private const int MaxActivateBounces = 3;
        private const int MaxActivateClicks = 5;
        private const int ActivateRetryCooldownMs = 150;

        /// <summary>
        /// After a Ctrl+click or right-click on a map/fragment, wait at least this
        /// long before re-evaluating insertion state. Gives the device UI time to
        /// render the loaded item + activate button. Without this, fast tick rates
        /// re-enter the select phase before slot 0 / the activate button updates,
        /// causing the bot to click again and double-load (or close the panel).
        /// </summary>
        private const int InsertSettleMs = 140;

        // Portal spawn settle & post-click loading grace
        private DateTime? _portalFirstSeenAt;
        private bool _portalInteractStarted;
        private DateTime? _portalMissingSince;
        private int _panelCloseAttempts;
        private const float PortalDisappearGraceSeconds = 4.0f;
        private DateTime _lastNavProgressAt = DateTime.MinValue;
        private float _lastNavProgressDist = float.MaxValue;
        private DateTime _atlasMissingSince = DateTime.MinValue;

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
            _threadConfigActions = 0;
            _threadLastSeenCount = -1;
            _threadNoChangeClicks = 0;
            _threadPickerOpened = false;
            _threadVerifyFallbackBypass = false;
            _threadPickerMissTicks = 0;
            _threadPickerClicked = false;
            _threadPickerPostClickTicks = 0;
            _threadHoverSlotIndex = -1;
            _threadHoverTicks = 0;
            _threadVerifiedSlotIndex = -1;
            _threadOccupiedBeforePicker.Clear();
            _cappedScarabPaths.Clear();
            _lastScarabPathAttempted = null;
            _lastScarabEmptyCount = -1;
            _scarabSameEmptyAttempts = 0;
            _portalFirstSeenAt = null;
            _portalInteractStarted = false;
            _portalMissingSince = null;
            if (!string.Equals(_minRequiredTierTargetName, TargetMapName, StringComparison.OrdinalIgnoreCase))
            {
                _minRequiredSlotTier = 0;
                _minRequiredTierTargetName = TargetMapName;
            }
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

            // Phase timeout — keep NavigateToDevice / OpenDevice snappy (12s) to avoid 30s hideout stalls
            float phaseTimeout = (_phase == MapDevicePhase.NavigateToDevice || _phase == MapDevicePhase.OpenDevice)
                ? 12f
                : BasePhaseTimeoutSeconds;
            if (phaseElapsed > phaseTimeout + ExtraLatencySec
                && _phase != MapDevicePhase.WaitForPortals)
            {
                nav.Stop(gc);
                Interaction?.Cancel(gc);
                Status = $"TIMEOUT after {phaseElapsed:F0}s in {_phase} — last status: {Status}";
                LastFailureReason = Status;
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
                MapDevicePhase.ConfigureThreads => TickConfigureThreads(gc),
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
            var ui = gc.IngameState.IngameUi;
            var stashVisible = ui.StashElement?.IsVisible == true;
            var invVisible = ui.InventoryPanel?.IsVisible == true;
            // NOTE: Do NOT check MarketSearchResultsPanel?.IsVisible alone — its IsVisible flag stays
            // stale-true in ExileCore even after Market is closed, which causes an Escape-menu loop!
            var marketVisible = ui.MarketSearchPanel?.IsVisible == true
                || ui.PurchaseWindow?.IsVisible == true;
            var atlasOpen = ui.Atlas?.IsVisible == true;
            if (!atlasOpen && (stashVisible || invVisible || marketVisible))
            {
                if ((DateTime.Now - _lastActionTime).TotalMilliseconds >= 500)
                {
                    var sent = BotInput.PressKey(Keys.Escape);
                    if (sent) _lastActionTime = DateTime.Now;
                    Status = $"[Nav] Closing panels (stash={stashVisible} inv={invVisible} market={marketVisible} sent={sent})";
                }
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

            // Reset progress watchdog whenever moving closer by >= 2g
            if (dist < _lastNavProgressDist - 2f || _lastNavProgressAt == DateTime.MinValue)
            {
                _lastNavProgressDist = dist;
                _lastNavProgressAt = DateTime.Now;
            }
            else if (nav.IsNavigating && (DateTime.Now - _lastNavProgressAt).TotalSeconds >= 4.5)
            {
                // Stuck behind hideout decoration with nav=True — cancel A* path and walk directly
                nav.Stop(gc);
                _lastNavProgressAt = DateTime.Now;
                _lastNavProgressDist = dist;
                if (gc.Area.CurrentArea.IsHideout && BotInput.CanAct)
                {
                    var sp = gc.IngameState.Camera.WorldToScreen(device.BoundsCenterPosNum);
                    var wr = gc.Window.GetWindowRectangle();
                    BotInput.StartMovement(new Vector2(wr.X + sp.X, wr.Y + sp.Y), nav.MoveKey);
                    Status = $"[Nav] Unsticking direct walk to device (dist: {dist:F0})";
                    return MapDeviceResult.InProgress;
                }
            }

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
            var ui = gc.IngameState.IngameUi;
            var atlas = ui.Atlas;
            if (atlas?.IsVisible == true)
            {
                _phase = MapDevicePhase.SelectMap;
                _phaseStartTime = DateTime.Now;
                Status = "Atlas opened — selecting map";
                return MapDeviceResult.InProgress;
            }

            // Close any lingering blocking panel (Stash, Faustus, NPC dialog, Market/Trade, Escape menu)
            // before clicking the Map Device so clicks don't land on an open overlay.
            // Never press Escape blindly when no panel is open (that opens PoE's ESC Pause Menu!).
            bool blockingUiOpen =
                ui.StashElement?.IsVisible == true ||
                ui.NpcDialog?.IsVisible == true ||
                ui.CurrencyExchangePanel?.IsVisible == true ||
                ui.OpenLeftPanel?.IsVisible == true ||
                ui.OpenRightPanel?.IsVisible == true ||
                gc.Game.IsEscapeState;
            if (blockingUiOpen && (DateTime.Now - _lastClosePanelAt).TotalMilliseconds >= 900)
            {
                if (BotInput.PressKey(System.Windows.Forms.Keys.Escape))
                {
                    _lastClosePanelAt = DateTime.Now;
                    _lastActionTime = DateTime.Now;
                    Status = "[Open] Closing blocking panel before clicking device";
                }
                return MapDeviceResult.InProgress;
            }

            var device = FindMapDevice(gc);
            if (device == null)
            {
                // During zone/hideout load transitions, entities can be temporarily null — grant 3s grace.
                if ((DateTime.Now - _phaseStartTime).TotalSeconds < 3.0)
                {
                    Status = "[Open] Waiting for map device entity...";
                    return MapDeviceResult.InProgress;
                }
                Status = "Map device disappeared";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }

            // Click the device safely — avoid accidentally clicking an open hideout portal
            // overlapping the Map Device (which re-enters the already completed map!).
            if (!TryClickMapDeviceAvoidingPortals(gc, device))
            {
                Status = "[Open] Device off screen, obscured by portal, or gate blocked";
                return MapDeviceResult.InProgress;
            }
            _lastActionTime = DateTime.Now;
            Status = "[Open] Clicking device";
            return MapDeviceResult.InProgress;
        }

        private bool TryClickMapDeviceAvoidingPortals(GameController gc, Entity device)
        {
            var windowRect = gc.Window.GetWindowRectangle();
            if (!BotInput.GetEntityScreenBounds(gc, device, out var devScreen, out var halfW, out var halfH))
                return false;

            // Gather screen positions AND label rects of nearby targetable portals (TownPortal / Portal)
            var portalScreens = new List<Vector2>();
            var portalLabelRects = new List<SharpDX.RectangleF>();
            try
            {
                foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (e == null || !e.IsValid || !e.IsTargetable || e.Id == device.Id) continue;
                    bool isPortal = e.Type == EntityType.TownPortal ||
                                    (e.Path != null && e.Path.Contains("Portal", StringComparison.OrdinalIgnoreCase) &&
                                     !e.Path.Contains("MappingDevice", StringComparison.OrdinalIgnoreCase));
                    if (!isPortal) continue;
                    if (BotInput.GetEntityScreenBounds(gc, e, out var pScreen, out _, out _))
                    {
                        if (Vector2.Distance(pScreen, devScreen) < 220f)
                            portalScreens.Add(pScreen);
                    }
                }
                var allLabels = gc.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
                if (allLabels != null)
                {
                    foreach (var lbl in allLabels)
                    {
                        var item = lbl?.ItemOnGround;
                        var el = lbl?.Label;
                        if (item == null || el == null || !el.IsVisible || item.Id == device.Id) continue;
                        bool isPortalLbl = item.Type == EntityType.TownPortal ||
                                           (item.Path != null && item.Path.Contains("Portal", StringComparison.OrdinalIgnoreCase) &&
                                            !item.Path.Contains("MappingDevice", StringComparison.OrdinalIgnoreCase));
                        if (!isPortalLbl) continue;
                        var pr = el.GetClientRect();
                        if (pr.Width >= 8f && pr.Height >= 6f)
                            portalLabelRects.Add(pr);
                    }
                }
            }
            catch (IndexOutOfRangeException) { }

            bool HitsPortalLabel(Vector2 pt, float pad)
            {
                foreach (var pr in portalLabelRects)
                {
                    if (pt.X >= pr.Left - pad && pt.X <= pr.Right + pad &&
                        pt.Y >= pr.Top - pad && pt.Y <= pr.Bottom + pad)
                        return true;
                }
                return false;
            }

            // Scale portal clearance proportionally to window height (e.g. 600p vs 1080p)
            // Keep a sensible low-res floor so 800x600 windows don't stall on 20-29px gaps.
            float uiScale = Math.Clamp(windowRect.Height / 1080f, 0.55f, 1.5f);
            float centerClearDist = 115f * uiScale;
            float offsetClearDist = MathF.Max(40f * uiScale, 18f);

            // Fast path: no portal near the Map Device center
            bool centerClear = portalScreens.Count == 0 ||
                               (portalScreens.All(p => Vector2.Distance(p, devScreen) >= centerClearDist) &&
                                !HitsPortalLabel(devScreen, 8f));
            if (centerClear)
                return BotInput.ClickEntity(gc, device);

            // 1) Prefer clicking the clearest point on the "Map Device" 2D world label (sampling left..right).
            //    In PoE, a 2D ground label always wins click priority over 3D portals behind it as long as
            //    no 2D portal label overlaps the clicked pixel.
            try
            {
                var labels = gc.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
                if (labels != null)
                {
                    foreach (var lbl in labels)
                    {
                        var item = lbl?.ItemOnGround;
                        var el = lbl?.Label;
                        if (item == null || el == null || !el.IsVisible) continue;
                        bool isDeviceLabel = item.Id == device.Id ||
                                             string.Equals(item.RenderName, "Map Device", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(el.Text?.Trim(), "Map Device", StringComparison.OrdinalIgnoreCase) ||
                                             (el.ChildCount > 0 && string.Equals(el.GetChildAtIndex(0)?.Text?.Trim(), "Map Device", StringComparison.OrdinalIgnoreCase));
                        if (!isDeviceLabel) continue;
                        var r = el.GetClientRect();
                        if (r.Width < 12f || r.Height < 6f) continue;

                        Vector2 bestLblPt = Vector2.Zero;
                        float bestLblClear = -1f;
                        float[] fracs = { 0.15f, 0.32f, 0.50f, 0.68f, 0.85f };
                        foreach (var f in fracs)
                        {
                            var cand = new Vector2(r.Left + r.Width * f, r.Center.Y);
                            if (HitsPortalLabel(cand, 5f)) continue;
                            float minD = portalScreens.Count > 0 ? portalScreens.Min(p => Vector2.Distance(p, cand)) : 999f;
                            if (minD > bestLblClear)
                            {
                                bestLblClear = minD;
                                bestLblPt = cand;
                            }
                        }
                        if (bestLblClear >= 0f)
                        {
                            BotInput.StopMovement();
                            var absLabel = new Vector2(windowRect.X + bestLblPt.X, windowRect.Y + bestLblPt.Y);
                            return BotInput.Click(absLabel);
                        }
                    }
                }
            }
            catch { }

            // 2) Otherwise choose a point on the Map Device hitbox farthest from all nearby portals
            //    and strictly outside every portal label rect (never click within <36px of a portal!)
            float rx = Math.Clamp(halfW * 0.72f, 18f, 56f);
            float ry = Math.Clamp(halfH * 0.72f, 18f, 56f);
            Vector2 bestPt = devScreen;
            float bestMinDist = -1f;
            float[] offsetsX = { 0f, -rx, rx, -rx * 0.6f, rx * 0.6f, -rx, rx, 0f };
            float[] offsetsY = { -ry, -ry * 0.6f, -ry * 0.6f, ry * 0.8f, ry * 0.8f, 0f, 0f, -ry * 1.15f };
            for (int i = 0; i < offsetsX.Length; i++)
            {
                var cand = new Vector2(devScreen.X + offsetsX[i], devScreen.Y + offsetsY[i]);
                if (HitsPortalLabel(cand, 8f)) continue;
                float minDist = portalScreens.Min(p => Vector2.Distance(p, cand));
                if (minDist > bestMinDist)
                {
                    bestMinDist = minDist;
                    bestPt = cand;
                }
            }

            if (bestMinDist >= offsetClearDist)
            {
                var abs = new Vector2(windowRect.X + bestPt.X, windowRect.Y + bestPt.Y);
                return BotInput.Click(abs);
            }

            // All offsets covered by portals — skip this tick to avoid re-entering completed map
            Log?.Invoke($"[MapDevice] Skipping click — all offsets covered by portals (bestClear={bestMinDist:F0}px < {offsetClearDist:F0}px, winH={windowRect.Height:F0})");
            return false;
        }

        // --- Phase: Select map node + insert map from stash ---

        private MapDeviceResult TickSelectMap(GameController gc)
        {
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible != true)
            {
                if (_atlasMissingSince == DateTime.MinValue)
                    _atlasMissingSince = DateTime.Now;
                if ((DateTime.Now - _atlasMissingSince).TotalMilliseconds < 650)
                    return MapDeviceResult.InProgress;
                _atlasMissingSince = DateTime.MinValue;
                Status = "Atlas closed unexpectedly";
                _phase = MapDevicePhase.Idle;
                return MapDeviceResult.Failed;
            }
            _atlasMissingSince = DateTime.MinValue;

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
                        // Device panel may still be loading after a click — brief wait before retrying
                        if ((DateTime.Now - _lastActionTime).TotalSeconds < 0.9)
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
                    if (isUnique || IsRejectedMap(ent.Address) || IsSpecialNonAtlasMapEntity(ent)) continue;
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
                int bestInvRarityScore = -1;
                int effectiveMinTier = Math.Max(MinMapTier, _minRequiredSlotTier);
                var invPlayers = gc.IngameState.ServerData?.PlayerInventories;
                var invItems = (invPlayers != null && invPlayers.Count > 0)
                    ? invPlayers[0]?.Inventory?.InventorySlotItems
                    : null;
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

                        int rarityScore = 0;
                        if (isMapPath)
                        {
                            bool isUnique = item.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var mapMods) &&
                                            mapMods.ItemRarity == ExileCore.Shared.Enums.ItemRarity.Unique;
                            rarityScore = mapMods?.ItemRarity switch
                            {
                                ExileCore.Shared.Enums.ItemRarity.Rare => 3,
                                ExileCore.Shared.Enums.ItemRarity.Magic => 2,
                                _ => 1,
                            };
                            if (AllowUniqueMap)
                            {
                                if (!isUnique) continue;
                                if (!string.IsNullOrEmpty(UniqueMapName) &&
                                    !string.Equals(AtlasProgressionSystem.GetUniqueMapName(item), UniqueMapName, StringComparison.OrdinalIgnoreCase))
                                    continue;
                            }
                            else
                            {
                                if (isUnique || IsRejectedMap(item.Address) || IsSpecialNonAtlasMapEntity(item)) continue;
                            }

                            if (MapEntityFilter != null && !MapEntityFilter(item))
                                continue;
                        }

                        int tier = isMapPath ? StashSystem.GetMapTier(item) : 0;
                        if (isMapPath && !AllowUniqueMap && (tier < 1 || tier > 16 || (effectiveMinTier > 0 && tier < effectiveMinTier)))
                            continue;

                        bool better = bestSlot == null
                            || (PreferLowestTier ? tier < bestInvTier : tier > bestInvTier)
                            || (tier == bestInvTier && rarityScore > bestInvRarityScore);
                        if (better)
                        {
                            bestSlot = slotItem;
                            bestInvTier = tier;
                            bestInvRarityScore = rarityScore;
                        }
                    }
                }

                if (bestSlot != null)
                {
                    if (_insertAttempts >= MaxInsertAttempts)
                    {
                        bool isMapInsert = _inventoryFragmentPath.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase);
                        if (isMapInsert && bestSlot.Item != null)
                        {
                            MarkRejectedMap(bestSlot.Item.Address);
                            string rejBase = bestSlot.Item.TryGetComponent<Base>(out var rb) ? (rb?.Name ?? "") : "";
                            Log?.Invoke($"[MapDevice] Blacklisted rejected map item (addr=0x{bestSlot.Item.Address:X}, base='{rejBase}', path='{bestSlot.Item.Path}', T{bestInvTier}, target='{TargetMapName}')");
                        }
                        if (namedMapFlow && isMapInsert && !AllowUniqueMap && bestInvTier > 0 && bestInvTier < 16)
                        {
                            _minRequiredSlotTier = Math.Max(_minRequiredSlotTier, bestInvTier + 1);
                            _minRequiredTierTargetName = TargetMapName;
                            Log?.Invoke($"[MapDevice] T{bestInvTier} rejected by '{TargetMapName}' slot — raising minimum required tier to T{_minRequiredSlotTier}+");
                        }
                        return FailDevice($"[Select] Map failed to enter device slot 0 after {_insertAttempts} attempts (T{bestInvTier}, target='{TargetMapName}')");
                    }

                    var windowRect2 = gc.Window.GetWindowRectangle();
                    var slotRect = bestSlot.GetClientRect();
                    var absPos2 = new Vector2(windowRect2.X + slotRect.Center.X,
                        windowRect2.Y + slotRect.Center.Y);

                    bool inserted;
                    // Use Ctrl+Click in foreground mode (never mouse drag); PickAndPlace only in BackgroundMode
                    bool usePickAndPlace = namedMapFlow && BotInput.BackgroundMode;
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
                            ? BotInput.CtrlClickUiFast(absPos2, rightClick: false)
                            : BotInput.ClickUiFast(absPos2, rightClick: true);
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
                    ? BotInput.CtrlClickUiFast(absPos, rightClick: false)
                    : BotInput.ClickUiFast(absPos, rightClick: true);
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
                if (!BotInput.ClickUiFast(absPos))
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
                if (BotInput.ClickUiFast(absPos2, rightClick: true))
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
                // Atlas closed — ONLY bill consumed Threads when the target Thread slot was ACTUALLY verified!
                bool threadVerified = WantsThreads && _threadVerifiedSlotIndex >= 0;
                int usedThreads = threadVerified
                    ? (_threadLastSeenCount > 0 ? Math.Min(_threadLastSeenCount, TargetThreadCount) : TargetThreadCount)
                    : 0;
                if (threadVerified && usedThreads > 0 && _knownThreadStocks.TryGetValue(TargetThreadName.Trim(), out int known))
                    _knownThreadStocks[TargetThreadName.Trim()] = Math.Max(0, known - usedThreads);
                if (_activateClicks > 0)
                    OnMapOpened?.Invoke(TargetMapName ?? "", MinMapTier, threadVerified ? (TargetThreadName ?? "") : "", usedThreads);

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

            // Hard verification gate: NEVER launch a map with 0 Threads when Threads are configured and in stock,
            // unless we explicitly hit the consecutive fallback cap to prevent permanent hideout deadlock.
            if (WantsThreads && TargetThreadCount > 0 && !_threadVerifyFallbackBypass)
            {
                int desiredThread = Math.Clamp(TargetThreadCount, 1, 8);
                int knownStock = GetKnownThreadStock(TargetThreadName);
                int minRequired = knownStock > 0 ? Math.Min(desiredThread, knownStock) : desiredThread;
                if (knownStock != 0 && (_threadVerifiedSlotIndex < 0 || _threadLastSeenCount < minRequired))
                {
                    return FailDevice($"[Threads][VERIFY FAILED] Refusing to Activate without verified '{TargetThreadName}' x{minRequired} (verifiedSlot={_threadVerifiedSlotIndex}, count={_threadLastSeenCount}, stock={knownStock})");
                }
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
            bool usedFallbackBtn = false;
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
                    usedFallbackBtn = rectValid;
                }
            }

            if (activateBtn == null || !activateBtn.IsVisible || !rectValid)
            {
                Status = "Activate button not found or off-screen";
                return MapDeviceResult.InProgress;
            }

            // Don't click a greyed-out button — it'll register a fake "click" with
            // no effect and leave us spinning in WaitForPortals forever.
            // Only check Parent.IsActive when FindButtonByText returned the inner text label;
            // on the real ActivateButton, Parent.IsActive is true even while ActivateButton itself is disabled!
            bool activateEnabled = usedFallbackBtn
                ? (activateBtn.IsActive || (activateBtn.Parent?.IsActive == true))
                : activateBtn.IsActive;
            if (!activateEnabled)
            {
                _activateBounceCount++;
                // If a map/item is sitting in slot 0 yet Activate is disabled (e.g. low-tier T2 map on a higher-tier node),
                // eject it immediately using the exact Atlas.MapDeviceWindow.MapSlot element and raise _minRequiredSlotTier!
                if (IsMapInDevice(atlas) && BotInput.CanAct)
                {
                    if (gc.IngameState.IngameUi.InventoryPanel?.IsVisible != true)
                    {
                        BotInput.PressKey(Keys.I);
                        _lastActionTime = DateTime.Now;
                        Status = "Activate disabled — opening inventory to eject wrong-tier map";
                        return MapDeviceResult.InProgress;
                    }

                    var slot0 = atlas.MapDeviceWindow?.MapSlot ?? atlas.GetChildFromIndices(DeviceSlotsPath)?.GetChildAtIndex(0);
                    if (slot0 != null && slot0.IsVisible)
                    {
                        try
                        {
                            var slotEnt = slot0.ChildCount >= 2
                                ? slot0.GetChildAtIndex(1)?.AsObject<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>()?.Entity
                                : null;
                            int slotTier = slotEnt != null ? StashSystem.GetMapTier(slotEnt) : 0;
                            if (slotTier > 0 && slotTier < 16)
                            {
                                _minRequiredSlotTier = Math.Max(_minRequiredSlotTier, slotTier + 1);
                                _minRequiredTierTargetName = TargetMapName;
                            }
                        }
                        catch { }

                        var sRect = slot0.GetClientRect();
                        var sAbs = new Vector2(windowRect.X + sRect.Center.X, windowRect.Y + sRect.Center.Y);
                        if (BotInput.CtrlClickUiFast(sAbs, rightClick: false))
                        {
                            _lastActionTime = DateTime.Now.AddMilliseconds(220);
                            _phase = MapDevicePhase.SelectMap;
                            _phaseStartTime = DateTime.Now;
                            Status = $"Ejected incompatible map from slot 0 (requiring T{_minRequiredSlotTier}+) — re-selecting";
                        }
                        return MapDeviceResult.InProgress;
                    }
                }
                if (_activateBounceCount >= MaxActivateBounces)
                    return FailDevice($"[Activate] Activate button stayed disabled after {_activateBounceCount} checks (mapInSlot={IsMapInDevice(atlas)}, target='{TargetMapName}')");

                // Bounce back to SelectMap so the map-insertion path runs again.
                Status = $"Activate button greyed out ({_activateBounceCount}/{MaxActivateBounces}) — returning to map selection";
                _phase = MapDevicePhase.SelectMap;
                _phaseStartTime = DateTime.Now;
                return MapDeviceResult.InProgress;
            }

            var activateAbs = new Vector2(windowRect.X + activateRect.Center.X, windowRect.Y + activateRect.Center.Y);
            if (!BotInput.ClickUiFast(activateAbs))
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
                if ((DateTime.Now - _portalFirstSeenAt.Value).TotalMilliseconds < 350)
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

            // Close UI panels that block portal clicks (throttled so Escape doesn't toggle pause menu every frame)
            var stashBlocking = gc.IngameState.IngameUi.StashElement?.IsVisible == true;
            var invBlocking = gc.IngameState.IngameUi.InventoryPanel?.IsVisible == true;
            if (stashBlocking || invBlocking)
            {
                if (!BotInput.CanAct || (DateTime.Now - _lastActionTime).TotalMilliseconds < 220)
                {
                    Status = $"[Enter] Waiting for panels to close (stash={stashBlocking} inv={invBlocking})";
                    return MapDeviceResult.InProgress;
                }
                _panelCloseAttempts++;
                var closeKey = (!stashBlocking && invBlocking && _panelCloseAttempts % 3 == 1)
                    ? Keys.I
                    : (_panelCloseAttempts % 3 == 2 ? Keys.Space : Keys.Escape);
                BotInput.PressKey(closeKey);
                _lastActionTime = DateTime.Now;
                Status = $"[Enter] Closing panels via {closeKey} (stash={stashBlocking} inv={invBlocking}, try {_panelCloseAttempts})";
                return MapDeviceResult.InProgress;
            }
            _panelCloseAttempts = 0;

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
                   path.Contains("Uber", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Guardian", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Conqueror", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Synthesis", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Originator", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Valdo", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Citadel", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Vaal", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Temple", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Elder", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Shaper", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Ziggurat", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Abomination", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Fortress", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Sanctuary", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Unique", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Checks path, Base.Name, and ImplicitMods to reject fixed-layout or special maps
        /// (e.g., Vaal Temple Map, Nightmare/T17, Blighted, Guardian, Synthesised) that cannot
        /// open a normal Atlas layout such as Dunes.
        /// </summary>
        public static bool IsSpecialNonAtlasMapEntity(Entity? entity)
        {
            if (entity == null) return true;
            if (IsSpecialNonAtlasMapPath(entity.Path)) return true;

            try
            {
                if (entity.TryGetComponent<Base>(out var baseComp) && !string.IsNullOrEmpty(baseComp?.Name))
                {
                    var bn = baseComp.Name;
                    if (bn.Contains("Vaal Temple", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Кошмар", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Sanctuary", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Citadel", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Fortress", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Abomination", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Ziggurat", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Blighted", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Blight-ravaged", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Synthesised", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Valdo", StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // Also reject by RenderName or T17+ tier (reworked T17 Nightmare maps)
                var rn = entity.RenderName;
                if (!string.IsNullOrEmpty(rn) &&
                    (rn.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                     rn.Contains("Кошмар", StringComparison.OrdinalIgnoreCase) ||
                     rn.Contains("Sanctuary", StringComparison.OrdinalIgnoreCase) ||
                     rn.Contains("Citadel", StringComparison.OrdinalIgnoreCase) ||
                     rn.Contains("Fortress", StringComparison.OrdinalIgnoreCase) ||
                     rn.Contains("Abomination", StringComparison.OrdinalIgnoreCase) ||
                     rn.Contains("Ziggurat", StringComparison.OrdinalIgnoreCase)))
                    return true;

                if (StashSystem.GetMapTier(entity) >= 17)
                    return true;

                if (entity.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var mods))
                {
                    if (mods?.ImplicitMods != null)
                    {
                        foreach (var imp in mods.ImplicitMods)
                        {
                            var text = $"{imp?.Translation} {imp?.RawName} {imp?.Name}";
                            if (text.Contains("Vaal Vessel", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("VaalTemple", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Кошмар", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Uber", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Tier17", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Occupied by", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Elder's Guardian", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Shaper's Guardian", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }

                    if (mods?.ExplicitMods != null)
                    {
                        foreach (var exp in mods.ExplicitMods)
                        {
                            var text = $"{exp?.RawName} {exp?.Name} {exp?.Translation}";
                            if (text.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("MapUber", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("UberMap", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Tier17", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }
                }
            }
            catch { }

            return false;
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
        private bool WantsThreads => !string.IsNullOrWhiteSpace(TargetThreadName) && TargetThreadCount > 0;

        private MapDevicePhase NextPhaseAfterMapLoaded()
        {
            if (ScarabPaths != null && ScarabPaths.Count > 0)
                return MapDevicePhase.InsertScarabs;
            return WantsThreads ? MapDevicePhase.ConfigureThreads : MapDevicePhase.Activate;
        }

        // --- Phase: Configure PoE 3.30 circular Thread slots (e.g. Legion Thread x3) ---
        // Verified live UI tree under atlas.MapDeviceWindow:
        //   mdw[8][0]          -> 3 circular Thread slots (indices 0, 1, 2)
        //   slot[0]            -> active widget:
        //     slot[0][1]       -> selected Thread icon + count label ("1".."8")
        //     slot[0][2]       -> clickable circle (tip: "Select a [Thread] type" when empty)
        //     slot[0][3]       -> "-" minus button (bottom-left corner)
        //     slot[0][4]       -> "+" plus button (bottom-right corner)
        //   slot[1]            -> lock overlay (IsVisible == true when slot is locked)
        private MapDeviceResult TickConfigureThreads(GameController gc)
        {
            var atlas = gc.IngameState.IngameUi.Atlas;
            if (atlas?.IsVisible != true || !WantsThreads)
            {
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                return MapDeviceResult.InProgress;
            }

            if ((DateTime.Now - _phaseStartTime).TotalSeconds > 10.5 || _threadConfigActions >= MaxThreadConfigActions)
            {
                int stockCheck = GetKnownThreadStock(TargetThreadName);
                int reqCheck = stockCheck > 0 ? Math.Min(Math.Clamp(TargetThreadCount, 1, 8), stockCheck) : Math.Clamp(TargetThreadCount, 1, 8);
                if (stockCheck == 0)
                {
                    Status = $"[Threads] 0x {TargetThreadName} in storage — activating without threads";
                    Log?.Invoke(Status);
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                if (_threadVerifiedSlotIndex >= 0 && _threadLastSeenCount >= reqCheck)
                {
                    Status = $"[Threads] Verified {TargetThreadName} x{_threadLastSeenCount} — activating";
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                return FailDevice($"[Threads][VERIFY FAILED] Timed out configuring '{TargetThreadName}' x{reqCheck} (verifiedSlot={_threadVerifiedSlotIndex}, count={_threadLastSeenCount}, stock={stockCheck}) — blocking Activate");
            }

            if ((DateTime.Now - _lastActionTime).TotalMilliseconds < ThreadActionSettleMs)
                return MapDeviceResult.InProgress;

            var mdw = atlas.MapDeviceWindow;
            var slotsRoot = FindThreadSlotsRoot(mdw);
            if (slotsRoot == null || !slotsRoot.IsVisible)
            {
                // Thread container not visible (e.g. special/non-atlas device) — proceed directly
                Status = "[Threads] Thread slots container not visible — activating";
                Log?.Invoke(Status);
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                return MapDeviceResult.InProgress;
            }

            // Sync live Thread stocks directly from Map Device Storage (a.3.0.1) — 0 clicks needed!
            SyncThreadStocksFromStorage(atlas);

            var windowRect = gc.Window.GetWindowRectangle();
            int desiredCount = Math.Clamp(TargetThreadCount, 1, 8);
            string targetNeedle = TargetThreadName.Trim();
            string shortNeedle = targetNeedle.Replace(" Thread", "", StringComparison.OrdinalIgnoreCase).Trim();

            // 1. Inspect ALL circular slots (indices 0..5) so we can BOTH verify TargetThreadName
            //    AND clear any stray non-target/duplicate Thread sitting in another circular slot!
            Element? matchedWidget = null;
            int matchedCount = 0;
            int matchedSlotIdx = -1;
            Element? strayFilledWidget = null;
            int straySlotIdx = -1;
            int straySlotCount = 0;
            Element? firstEmptyCircle = null;
            float bestEmptyCircleX = -1f;
            Element? firstUnlockedCircle = null;
            float bestUnlockedCircleX = -1f;
            Element? unverifiedFilledWidget = null;
            Element? unverifiedFilledCircle = null;
            int unverifiedFilledIdx = -1;
            int unverifiedFilledCount = 0;

            string globalHoverTip = SafeElementAllText(gc.IngameState.UIHoverTooltip);

            // Inspect ALL children of slotsRoot (PoE 3.30 uses indices 0, 2, 3 with index 1 as spacer/lock!)
            int slotLimit = Math.Min(6, (int)slotsRoot.ChildCount);
            for (int i = 0; i < slotLimit; i++)
            {
                var slotRoot = slotsRoot.GetChildAtIndex(i);
                if (slotRoot == null || !slotRoot.IsVisible) continue;

                // Skip locked slots (lock overlay child[1] visible with red unlock text)
                var lockOverlay = slotRoot.GetChildAtIndex(1);
                if (lockOverlay != null && lockOverlay.IsVisible)
                {
                    var lockTip = SafeTooltipText(lockOverlay);
                    if (!string.IsNullOrEmpty(lockTip)) continue;
                }

                var widget = slotRoot.GetChildAtIndex(0);
                if (widget == null || !widget.IsVisible) continue;

                var circle = widget.GetChildAtIndex(2);
                if (circle == null || !circle.IsVisible) continue;
                float circleX = circle.GetClientRect().Center.X;
                if (firstUnlockedCircle == null || circleX > bestUnlockedCircleX)
                {
                    firstUnlockedCircle = circle;
                    bestUnlockedCircleX = circleX;
                }

                var (isMatch, isEmpty, count) = InspectThreadSlot(widget, targetNeedle, shortNeedle);

                // If we already verified this slot earlier in this phase (before cursor moved to '+' / '-'), keep it matched!
                if (!isMatch && !isEmpty && _threadVerifiedSlotIndex == i)
                {
                    isMatch = true;
                }
                // If we are currently hovering this filled slot, check PoE's global UIHoverTooltip too!
                if (!isMatch && !isEmpty && _threadHoverSlotIndex == i &&
                    MatchesThreadName(globalHoverTip, targetNeedle, shortNeedle))
                {
                    isMatch = true;
                }
                // If we JUST selected targetNeedle from the picker, only match a slot that was EMPTY before clicking the picker
                if (!isMatch && !isEmpty && _threadPickerClicked && !_threadOccupiedBeforePicker.Contains(i))
                {
                    isMatch = true;
                }

                if (isMatch && matchedWidget == null)
                {
                    _threadVerifiedSlotIndex = i;
                    matchedSlotIdx = i;
                    matchedWidget = widget;
                    matchedCount = count > 0 ? count : 1;
                    continue;
                }
                if (matchedWidget != null && _threadStraySlotIndex == i)
                    continue;
                if (!isEmpty && !isMatch && strayFilledWidget == null &&
                    (_threadStraySlotIndex == i ||
                     (matchedWidget != null) ||
                     (!string.IsNullOrEmpty(SafeTooltipText(circle)) && SafeTooltipText(circle).Contains("Thread", StringComparison.OrdinalIgnoreCase) &&
                      !SafeTooltipText(circle).Contains("Select a", StringComparison.OrdinalIgnoreCase))))
                {
                    // Another circular slot holds a non-target Thread (e.g. Expedition Thread) — mark to clear!
                    strayFilledWidget = widget;
                    straySlotIdx = i;
                    straySlotCount = count > 0 ? count : 1;
                    _threadStraySlotIndex = i;
                    continue;
                }
                // Prefer the RIGHTMOST empty circle so it stays completely clear of Map Device Storage (a.3) at 800x600!
                if (isEmpty && (firstEmptyCircle == null || circleX > bestEmptyCircleX))
                {
                    firstEmptyCircle = circle;
                    bestEmptyCircleX = circleX;
                }
                else if (!isEmpty && unverifiedFilledWidget == null &&
                         (i > _threadHoverSlotIndex || (i == _threadHoverSlotIndex && _threadHoverTicks < 2)))
                {
                    unverifiedFilledWidget = widget;
                    unverifiedFilledCircle = circle;
                    unverifiedFilledIdx = i;
                    unverifiedFilledCount = count > 0 ? count : 1;
                }
            }

            // 1c. Clear ANY stray/non-target Thread (e.g. Expedition Thread) so ONLY TargetThreadName x DesiredCount runs!
            if (strayFilledWidget != null)
            {
                var minusBtn = strayFilledWidget.GetChildAtIndex(3);
                if (minusBtn != null && minusBtn.IsVisible && minusBtn.IsActive && CanAct())
                {
                    var br = minusBtn.GetClientRect();
                    if (br.Width >= 6f && br.Height >= 6f)
                    {
                        BotInput.ClickUiFast(new Vector2(windowRect.X + br.Center.X + 1f, windowRect.Y + br.Center.Y + 1f),
                            instantRestoreCursor: true);
                        _lastActionTime = DateTime.Now;
                        _threadConfigActions++;
                        Status = $"[Threads] Clearing stray Thread slot #{straySlotIdx + 1} (count={straySlotCount}) so only {targetNeedle} x{desiredCount} runs";
                        Log?.Invoke(Status);
                        return MapDeviceResult.InProgress;
                    }
                }
            }

            // 1b. If there is a filled circular slot whose Thread type isn't known yet (unhovered),
            // hover it once so PoE populates UIHoverTooltip — avoids ever clicking/opening the picker
            // when Legion Thread x3 is ALREADY persisted from the previous run!
            if (matchedWidget == null && unverifiedFilledCircle != null && !_threadPickerOpened)
            {
                if (_threadHoverSlotIndex != unverifiedFilledIdx)
                {
                    var hr = unverifiedFilledCircle.GetClientRect();
                    if (hr.Width >= 16f && hr.Height >= 16f && BotInput.CanAct)
                    {
                        BotInput.MoveMouse(new Vector2(windowRect.X + hr.Center.X, windowRect.Y + hr.Center.Y));
                        _threadHoverSlotIndex = unverifiedFilledIdx;
                        _threadHoverTicks = 0;
                        _lastActionTime = DateTime.Now;
                        Status = $"[Threads] Hovering slot #{unverifiedFilledIdx + 1} (count={unverifiedFilledCount}) to verify '{targetNeedle}'";
                        return MapDeviceResult.InProgress;
                    }
                }
                else if (_threadHoverTicks < 2)
                {
                    _threadHoverTicks++;
                    _lastActionTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
            }

            // 2. If TargetThreadName is ALREADY slotted in one of the circular slots:
            if (matchedWidget != null)
            {
                if (matchedCount == desiredCount)
                {
                    _threadLastSeenCount = matchedCount;
                    _threadNoChangeClicks = 0;
                    _consecutiveThreadVerifyFailures = 0;
                    _threadVerifyFallbackBypass = false;
                    Status = $"[Threads] {targetNeedle} x{matchedCount} ready — activating";
                    Log?.Invoke(Status);
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }

                if (!CanAct()) return MapDeviceResult.InProgress;

                // Detect stash exhaustion (clicking '+' didn't increase count 5 times after full settle)
                if (_threadLastSeenCount > 0 && matchedCount == _threadLastSeenCount)
                {
                    _threadNoChangeClicks++;
                    if (_threadNoChangeClicks >= 5)
                    {
                        Status = $"[Threads] {targetNeedle} capped at x{matchedCount}/{desiredCount} (stash stock limit) — activating";
                        Log?.Invoke(Status);
                        _phase = MapDevicePhase.Activate;
                        _phaseStartTime = DateTime.Now;
                        return MapDeviceResult.InProgress;
                    }
                }
                else
                {
                    _threadLastSeenCount = matchedCount;
                    _threadNoChangeClicks = 0;
                }

                // child[4] = '+' button, child[3] = '-' button
                bool needMore = matchedCount < desiredCount;
                var btn = matchedWidget.GetChildAtIndex(needMore ? 4 : 3);
                if (btn != null && btn.IsVisible && btn.IsActive)
                {
                    var br = btn.GetClientRect();
                    if (br.Width >= 6f && br.Height >= 6f)
                    {
                        // Small 4-point subpixel pattern inside the 13x12 button (starting with +1,+1 which hits reliably)
                        var (ox, oy) = _threadNoChangeClicks switch
                        {
                            0 => (1f, 1f),
                            1 => (0f, 0f),
                            2 => (2f, 1f),
                            _ => (1f, 2f),
                        };
                        BotInput.ClickUiFast(new Vector2(windowRect.X + br.Center.X + ox, windowRect.Y + br.Center.Y + oy),
                            instantRestoreCursor: true);
                        _lastActionTime = DateTime.Now;
                        _threadConfigActions++;
                        Status = $"[Threads] Clicking {(needMore ? "+" : "-")} on {targetNeedle} ({matchedCount} -> {desiredCount}, act#{_threadConfigActions})";
                        Log?.Invoke(Status);
                        return MapDeviceResult.InProgress;
                    }
                }

                // Button disabled (e.g. out of threads in stash) — proceed with current count
                Status = $"[Threads] {targetNeedle} at x{matchedCount} (button disabled) — activating";
                Log?.Invoke(Status);
                _phase = MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                return MapDeviceResult.InProgress;
            }

            // 3. TargetThreadName is NOT in any circular slot yet — check if the Thread Picker popup is open
            var pickerOption = FindThreadPickerOption(atlas, gc.IngameState.IngameUi, slotsRoot, targetNeedle, shortNeedle, windowRect, out int availableStack, gc.IngameState.UIHoverTooltip);
            if (pickerOption != null)
            {
                if (availableStack == 0)
                {
                    SetKnownThreadStock(targetNeedle, 0);
                    Status = $"[Threads] 0x {targetNeedle} in stash — activating without threads";
                    Log?.Invoke(Status);
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                if (availableStack > 0)
                    SetKnownThreadStock(targetNeedle, availableStack);

                if (!CanAct()) return MapDeviceResult.InProgress;
                _threadOccupiedBeforePicker.Clear();
                for (int si = 0; si < slotLimit; si++)
                {
                    var sw = slotsRoot.GetChildAtIndex(si)?.GetChildAtIndex(0);
                    if (sw == null || !sw.IsVisible) continue;
                    var (_, slotEmpty, _) = InspectThreadSlot(sw, targetNeedle, shortNeedle);
                    if (!slotEmpty)
                        _threadOccupiedBeforePicker.Add(si);
                }
                var pr = pickerOption.GetClientRect();
                BotInput.ClickRealHold(new Vector2(windowRect.X + pr.Center.X, windowRect.Y + pr.Center.Y),
                    hoverMs: 90, holdMs: 65);
                _lastActionTime = DateTime.Now;
                _threadConfigActions++;
                _threadPickerClicked = true;
                Status = $"[Threads] Selecting '{targetNeedle}' from picker (stock={availableStack})";
                Log?.Invoke(Status);
                return MapDeviceResult.InProgress;
            }

            // 4. Picker popup not open — click the first empty unlocked circular slot to open it
            if (_threadPickerOpened && !_threadPickerClicked)
            {
                _threadPickerMissTicks++;
                if (_threadPickerMissTicks < 4)
                {
                    _lastActionTime = DateTime.Now;
                    Status = $"[Threads] Waiting for Thread picker popup ({_threadPickerMissTicks}/3)";
                    return MapDeviceResult.InProgress;
                }
                // Retry clicking openCircle once with a real extended hover+hold click (no instant cursor restore)
                var retryCircle = firstEmptyCircle ?? firstUnlockedCircle;
                if (_threadPickerMissTicks == 4 && retryCircle != null && CanAct())
                {
                    var rcr = retryCircle.GetClientRect();
                    if (rcr.Width >= 12f && rcr.Height >= 12f)
                    {
                        var rAbs = new Vector2(windowRect.X + rcr.Center.X, windowRect.Y + rcr.Center.Y);
                        BotInput.ClickRealHold(rAbs, hoverMs: 160, holdMs: 90);
                        _lastActionTime = DateTime.Now;
                        _threadConfigActions++;
                        Status = $"[Threads] Retrying Thread picker click for '{targetNeedle}'";
                        Log?.Invoke($"[Threads] Retrying Thread picker open (real hold) at ({rcr.Center.X:F0},{rcr.Center.Y:F0} {rcr.Width:F0}x{rcr.Height:F0}, bg={BotInput.BackgroundMode}, fg={BotInput.IsRealForeground})");
                        return MapDeviceResult.InProgress;
                    }
                }
                if (_threadPickerMissTicks < 7)
                {
                    _lastActionTime = DateTime.Now;
                    Status = $"[Threads] Waiting for Thread picker popup after retry ({_threadPickerMissTicks}/7)";
                    return MapDeviceResult.InProgress;
                }
                // Compact diagnostic summary (skip Atlas canvas [0] so we never stall walking 150+ nodes)
                var diag = new System.Text.StringBuilder();
                var diagCanvas = atlas.GetChildAtIndex(0);
                var diagMapStash = atlas.GetChildFromIndices(MapStashPath);
                float diagMaxIcon = MathF.Max(80f, windowRect.Height * 0.12f);
                void DiagWalk(Element? el, string p, int d)
                {
                    if (el == null || !el.IsVisible || d > 8 || diag.Length > 1200) return;
                    if (diagCanvas != null && el.Address == diagCanvas.Address) return;
                    if (diagMapStash != null && el.Address == diagMapStash.Address) return;
                    var rr = el.GetClientRect();
                    if (rr.Width >= 14f && rr.Width <= diagMaxIcon && rr.Height >= 14f && rr.Height <= diagMaxIcon)
                    {
                        var entPath = "";
                        try { entPath = el.Entity?.Path ?? ""; } catch { }
                        var txt = (el.Text?.Trim() ?? "").Replace("\r", "").Replace("\n", " ");
                        var tip = SafeTooltipText(el).Replace("\r", "").Replace("\n", " ");
                        if (tip.Length > 36) tip = tip[..36];
                        if (!string.IsNullOrEmpty(entPath) || !string.IsNullOrEmpty(txt) || !string.IsNullOrEmpty(tip))
                            diag.Append($"[{p} {rr.Width:F0}x{rr.Height:F0} txt='{txt}' ent='{entPath}' tip='{tip}'] ");
                    }
                    var kids = el.Children;
                    if (kids == null) return;
                    for (int k = 0; k < kids.Count; k++)
                        DiagWalk(kids[k], $"{p}.{k}", d + 1);
                }
                DiagWalk(atlas, "a", 0);
                // Also summarize visible top-level IngameUi panels + MapDeviceStorage (a.3) in case picker lives outside Atlas
                var uiDiag = new System.Text.StringBuilder();
                var uiKidsDiag = gc.IngameState.IngameUi?.Children;
                if (uiKidsDiag != null)
                {
                    for (int k = 0; k < uiKidsDiag.Count && uiDiag.Length < 450; k++)
                    {
                        var uk = uiKidsDiag[k];
                        if (uk == null || !uk.IsVisible || uk.Address == atlas.Address) continue;
                        var ur = uk.GetClientRect();
                        if (ur.Width < 20f || ur.Height < 20f) continue;
                        uiDiag.Append($"[ui.{k} {ur.X:F0},{ur.Y:F0} {ur.Width:F0}x{ur.Height:F0} cc={uk.ChildCount}] ");
                    }
                }
                Log?.Invoke($"[Threads] Picker opened but '{targetNeedle}' not found (slots={slotLimit}, empty={firstEmptyCircle != null}, bg={BotInput.BackgroundMode}, fg={BotInput.IsRealForeground}). Visible icons: {diag} | UI: {uiDiag}");
                // Dump full visible subtree of key Atlas/MapDevice/IngameUi nodes ONCE per 60s to pinpoint picker/storage path
                try
                {
                    var dumpPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins", "Temp", "AutoExile", "thread_picker_diag.txt");
                    if (!System.IO.File.Exists(dumpPath) || (DateTime.Now - System.IO.File.GetLastWriteTime(dumpPath)).TotalSeconds > 60)
                    {
                        var sb = new System.Text.StringBuilder();
                        sb.AppendLine($"TIME={DateTime.Now:HH:mm:ss.fff} win=({windowRect.X:F0},{windowRect.Y:F0} {windowRect.Width:F0}x{windowRect.Height:F0}) bg={BotInput.BackgroundMode} fg={BotInput.IsRealForeground} noPhysMouse={BotInput.NoPhysicalMouseNavigation} target='{targetNeedle}' x{desiredCount}");
                        void DumpTree(Element? el, string p, int d, int maxD)
                        {
                            if (el == null || !el.IsVisible || d > maxD || sb.Length > 32000) return;
                            var rr = el.GetClientRect();
                            var entPath = "";
                            try { entPath = el.Entity?.Path ?? ""; } catch { }
                            var txt = (el.Text?.Trim() ?? "").Replace("\r", "").Replace("\n", " ");
                            if (txt.Length > 48) txt = txt[..48];
                            var tip = SafeTooltipText(el).Replace("\r", "").Replace("\n", " ");
                            if (tip.Length > 64) tip = tip[..64];
                            sb.AppendLine($"{new string(' ', d)}{p} ({rr.X:F0},{rr.Y:F0} {rr.Width:F0}x{rr.Height:F0}) act={el.IsActive} cc={el.ChildCount} txt='{txt}' ent='{entPath}' tip='{tip}'");
                            var kids = el.Children;
                            if (kids == null) return;
                            for (int k = 0; k < Math.Min(kids.Count, 30); k++)
                                DumpTree(kids[k], $"{p}.{k}", d + 1, maxD);
                        }
                        sb.AppendLine("=== ATLAS a.3 (Storage) ===");
                        DumpTree(atlas.GetChildAtIndex(3), "a.3", 0, 8);
                        sb.AppendLine("=== ATLAS a.7.0.9 (ThreadSlots) ===");
                        DumpTree(atlas.GetChildFromIndices(7, 0, 9), "a.7.0.9", 0, 6);
                        sb.AppendLine("=== INGAME UI OVERLAPPING/LARGE ===");
                        if (uiKidsDiag != null)
                        {
                            for (int k = 0; k < uiKidsDiag.Count; k++)
                            {
                                var uk = uiKidsDiag[k];
                                if (uk == null || !uk.IsVisible || uk.Address == atlas.Address) continue;
                                var ur = uk.GetClientRect();
                                if (ur.Width < 20f || ur.Height < 20f) continue;
                                if (k == 3 || k == 5 || k == 48 || (ur.X <= 220f && ur.Right >= 120f && ur.Y <= 280f && ur.Bottom >= 180f))
                                    DumpTree(uk, $"ui.{k}", 0, 5);
                            }
                        }
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dumpPath)!);
                        System.IO.File.WriteAllText(dumpPath, sb.ToString());
                        // Also capture PoE window screenshot with red crosshair on the clicked Thread circle
                        var pngPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dumpPath)!, "thread_picker_after_click.png");
                        try
                        {
                            int ww = Math.Max(100, (int)windowRect.Width);
                            int wh = Math.Max(100, (int)windowRect.Height);
                            using var bmp = new System.Drawing.Bitmap(ww, wh);
                            using var g = System.Drawing.Graphics.FromImage(bmp);
                            g.CopyFromScreen((int)windowRect.X, (int)windowRect.Y, 0, 0, new System.Drawing.Size(ww, wh));
                            var drawCircle = firstEmptyCircle ?? firstUnlockedCircle;
                            if (drawCircle != null)
                            {
                                var dr = drawCircle.GetClientRect();
                                using var pen = new System.Drawing.Pen(System.Drawing.Color.Red, 2f);
                                g.DrawRectangle(pen, dr.X, dr.Y, dr.Width, dr.Height);
                                g.DrawLine(pen, dr.Center.X - 10, dr.Center.Y, dr.Center.X + 10, dr.Center.Y);
                                g.DrawLine(pen, dr.Center.X, dr.Center.Y - 10, dr.Center.X, dr.Center.Y + 10);
                            }
                            bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                        catch { }
                        Log?.Invoke($"[Threads] Wrote UI diagnostic dump + screenshot to {dumpPath}");
                    }
                }
                catch { }
                int stockOnMiss = GetKnownThreadStock(targetNeedle);
                if (stockOnMiss == 0)
                {
                    _consecutiveThreadVerifyFailures = 0;
                    Status = $"[Threads] 0x '{targetNeedle}' in storage — activating without threads";
                    Log?.Invoke(Status);
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                _consecutiveThreadVerifyFailures++;
                if (_consecutiveThreadVerifyFailures > MaxConsecutiveThreadVerifyFailures)
                {
                    Log?.Invoke($"[Threads][FALLBACK] '{targetNeedle}' picker failed {_consecutiveThreadVerifyFailures}x in a row (stock={stockOnMiss}) — activating without threads to avoid hideout deadlock");
                    _consecutiveThreadVerifyFailures = 0;
                    _threadVerifyFallbackBypass = true;
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                return FailDevice($"[Threads][VERIFY FAILED] '{targetNeedle}' picker not found (stock={stockOnMiss}, fail {_consecutiveThreadVerifyFailures}/{MaxConsecutiveThreadVerifyFailures}) — blocking Activate!");
            }

            // After clicking an option inside the Thread picker, give the game client up to 4 settle ticks
            // to close the popup and populate the circular slot before declaring the Thread unavailable
            // (previously 1 tick was enough to prematurely abort even with stock=12).
            if (_threadPickerClicked)
            {
                _threadPickerPostClickTicks++;
                if (_threadPickerPostClickTicks <= 4)
                {
                    _lastActionTime = DateTime.Now;
                    Status = $"[Threads] Waiting for '{targetNeedle}' slot update ({_threadPickerPostClickTicks}/4)";
                    return MapDeviceResult.InProgress;
                }
                int stockPostClick = GetKnownThreadStock(targetNeedle);
                if (stockPostClick == 0)
                {
                    _consecutiveThreadVerifyFailures = 0;
                    Status = $"[Threads] 0x '{targetNeedle}' remaining — activating";
                    Log?.Invoke(Status);
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                _consecutiveThreadVerifyFailures++;
                if (_consecutiveThreadVerifyFailures > MaxConsecutiveThreadVerifyFailures)
                {
                    Log?.Invoke($"[Threads][FALLBACK] '{targetNeedle}' did not populate slot {_consecutiveThreadVerifyFailures}x (stock={stockPostClick}) — activating without threads to avoid deadlock");
                    _consecutiveThreadVerifyFailures = 0;
                    _threadVerifyFallbackBypass = true;
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                return FailDevice($"[Threads][VERIFY FAILED] '{targetNeedle}' did not populate slot after click (stock={stockPostClick}, fail {_consecutiveThreadVerifyFailures}/{MaxConsecutiveThreadVerifyFailures}) — blocking Activate!");
            }

            var openCircle = firstEmptyCircle ?? firstUnlockedCircle;
            if (openCircle == null)
            {
                // No unlocked slots available — block Activate if stock exists so user knows Threads aren't running!
                int stockNoSlot = GetKnownThreadStock(targetNeedle);
                if (stockNoSlot == 0)
                {
                    Status = $"[Threads] '{targetNeedle}' unavailable (0 stock) — activating";
                    Log?.Invoke(Status);
                    _phase = MapDevicePhase.Activate;
                    _phaseStartTime = DateTime.Now;
                    return MapDeviceResult.InProgress;
                }
                return FailDevice($"[Threads][VERIFY FAILED] No unlocked Thread slot available for '{targetNeedle}' x{desiredCount} (stock={stockNoSlot}) — blocking Activate!");
            }

            if (!CanAct()) return MapDeviceResult.InProgress;
            var cr = openCircle.GetClientRect();
            if (cr.Width >= 12f && cr.Height >= 12f)
            {
                BotInput.ClickRealHold(new Vector2(windowRect.X + cr.Center.X, windowRect.Y + cr.Center.Y), hoverMs: 130, holdMs: 75);
                _lastActionTime = DateTime.Now;
                _threadConfigActions++;
                _threadPickerOpened = true;
                Status = $"[Threads] Opening Thread picker for '{targetNeedle}'";
                Log?.Invoke($"[Threads] Opening Thread picker (real hold) for '{targetNeedle}' at ({cr.Center.X:F0},{cr.Center.Y:F0} {cr.Width:F0}x{cr.Height:F0}, empty={firstEmptyCircle != null}, bg={BotInput.BackgroundMode}, fg={BotInput.IsRealForeground})");
                return MapDeviceResult.InProgress;
            }

            _phase = MapDevicePhase.Activate;
            _phaseStartTime = DateTime.Now;
            return MapDeviceResult.InProgress;
        }

        /// <summary>
        /// Reads live Thread stack totals directly from the PoE 3.30 Map Device Storage grid (a.3.0.1).
        /// </summary>
        private void SyncThreadStocksFromStorage(Element atlas)
        {
            try
            {
                var storage = atlas.GetChildFromIndices(MapStashPath);
                if (storage == null || !storage.IsVisible) return;
                var kids = storage.Children;
                if (kids == null) return;
                var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < kids.Count; i++)
                {
                    var el = kids[i];
                    if (el == null || !el.IsVisible) continue;
                    string path = "";
                    try { path = el.Entity?.Path ?? ""; } catch { }
                    if (!path.Contains("Metadata/Items/Threads/Thread", StringComparison.OrdinalIgnoreCase)) continue;
                    string baseName = "";
                    try
                    {
                        if (el.Entity != null && el.Entity.TryGetComponent<Base>(out var b) && !string.IsNullOrWhiteSpace(b?.Name))
                            baseName = b.Name.Trim();
                    }
                    catch { }
                    if (string.IsNullOrEmpty(baseName))
                    {
                        int idx = path.LastIndexOf("Thread", StringComparison.OrdinalIgnoreCase);
                        var rawType = idx >= 0 ? path[(idx + 6)..] : "";
                        if (!string.IsNullOrEmpty(rawType))
                            baseName = $"{rawType} Thread";
                    }
                    if (string.IsNullOrEmpty(baseName)) continue;
                    int qty = 0;
                    try
                    {
                        if (el.Entity != null && el.Entity.TryGetComponent<Stack>(out var st) && st.Size > 0)
                            qty = st.Size;
                    }
                    catch { }
                    if (qty <= 0 && el.ChildCount > 0)
                    {
                        var txt = el.GetChildAtIndex(0)?.Text?.Trim();
                        if (int.TryParse(txt, out int parsed) && parsed > 0)
                            qty = parsed;
                    }
                    if (qty <= 0) qty = 1;
                    totals[baseName] = totals.GetValueOrDefault(baseName) + qty;
                }
                foreach (var kv in totals)
                    SetKnownThreadStock(kv.Key, kv.Value);
            }
            catch { }
        }

        private static (bool IsMatch, bool IsEmpty, int Count) InspectThreadSlot(Element widget, string targetNeedle, string shortNeedle)
        {
            int count = 0;
            bool isMatch = false;
            bool sawSelectPrompt = false;
            bool hasAnyThread = false;

            // Filled PoE 3.30 Thread slots place the selected Thread item as child[0] of widget[2]
            // (empty slot: widget[2].ChildCount == 0 with tip="Select a [Thread] type").
            var circle = widget.GetChildAtIndex(2);
            if (circle != null && circle.ChildCount >= 1)
                hasAnyThread = true;

            void CheckEntity(Entity? ent)
            {
                if (ent == null || !ent.IsValid) return;
                var path = ent.Path ?? "";
                if (path.Contains("Thread", StringComparison.OrdinalIgnoreCase))
                    hasAnyThread = true;
                if (MatchesThreadName(path, targetNeedle, shortNeedle))
                    isMatch = true;
                if (ent.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b))
                {
                    if (b?.Name?.Contains("Thread", StringComparison.OrdinalIgnoreCase) == true)
                        hasAnyThread = true;
                    if (MatchesThreadName(b?.Name, targetNeedle, shortNeedle))
                        isMatch = true;
                }
                if (count == 0 && ent.TryGetComponent<ExileCore.PoEMemory.Components.Stack>(out var st) &&
                    st.Size >= 1 && st.Size <= 8)
                {
                    count = st.Size;
                }
            }

            void Scan(Element? el, int depth)
            {
                if (el == null || !el.IsVisible || depth > 7) return;
                var txt = el.Text?.Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    if (TryParseThreadCount(txt, out int parsed))
                        count = parsed;
                    if (MatchesThreadName(txt, targetNeedle, shortNeedle))
                        isMatch = true;
                }

                var tip = SafeTooltipText(el);
                if (!string.IsNullOrEmpty(tip))
                {
                    if (tip.Contains("Select a", StringComparison.OrdinalIgnoreCase) &&
                        tip.Contains("Thread", StringComparison.OrdinalIgnoreCase))
                        sawSelectPrompt = true;
                    else if (tip.Contains("Thread", StringComparison.OrdinalIgnoreCase))
                        hasAnyThread = true;

                    if (MatchesThreadName(tip, targetNeedle, shortNeedle))
                        isMatch = true;
                }

                try
                {
                    CheckEntity(el.Entity);
                    var invItem = el.AsObject<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>();
                    if (invItem != null && invItem.Address != 0)
                        CheckEntity(invItem.Item ?? invItem.Entity);
                }
                catch { }

                var kids = el.Children;
                if (kids == null) return;
                for (int k = 0; k < kids.Count; k++)
                    Scan(kids[k], depth + 1);
            }

            Scan(widget, 0);
            if (isMatch && count == 0) count = 1;
            bool isEmpty = !isMatch && !hasAnyThread && (sawSelectPrompt || count == 0);
            return (isMatch, isEmpty, count);
        }

        private static bool TryParseThreadCount(string txt, out int count)
        {
            count = 0;
            if (string.IsNullOrWhiteSpace(txt)) return false;
            var s = txt.Trim();
            // Handle "3", "x3", "3x", "×3", "3/3"
            int slash = s.IndexOf('/');
            if (slash > 0)
                s = s[..slash].Trim();
            s = s.TrimStart('x', 'X', '×').TrimEnd('x', 'X', '×').Trim();
            if (int.TryParse(s, out int val) && val >= 1 && val <= 8)
            {
                count = val;
                return true;
            }
            return false;
        }

        private static string FormatThreadWidgetDiag(int slotIdx, int parsedCount, Element widget)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"[Threads][DIAG] slot#{slotIdx + 1} parsedCount={parsedCount} cc={widget.ChildCount} ");
            int n = Math.Min(6, (int)widget.ChildCount);
            for (int k = 0; k < n; k++)
            {
                var c = widget.GetChildAtIndex(k);
                if (c == null) continue;
                var r = c.GetClientRect();
                var t = (c.Text ?? "").Replace("\r", "").Replace("\n", "|").Trim();
                string subTxt = "";
                if (string.IsNullOrEmpty(t) && c.ChildCount > 0)
                {
                    for (int j = 0; j < Math.Min(4, (int)c.ChildCount); j++)
                    {
                        var sc = c.GetChildAtIndex(j);
                        var st = (sc?.Text ?? "").Replace("\r", "").Replace("\n", "|").Trim();
                        if (!string.IsNullOrEmpty(st)) { subTxt = $"[{j}]='{st}'"; break; }
                    }
                }
                sb.Append($"c{k}(vis={c.IsVisible},act={c.IsActive},cc={c.ChildCount},rect={r.X:F0},{r.Y:F0} {r.Width:F0}x{r.Height:F0},t='{t}'{subTxt}) ");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Dynamically locates the PoE 3.30 circular Thread slots container under atlas.MapDeviceWindow
        /// (shifts between mdw[8][0] when closed and mdw[9][0] once a map node is opened).
        /// Matches any child holding >= 3 slot containers whose child[0] has 5 elements (ring, icon, circle, '-', '+').
        /// </summary>
        private static Element? FindThreadSlotsRoot(Element? mdw)
        {
            if (mdw == null) return null;
            var kids = mdw.Children;
            if (kids == null) return null;
            for (int i = kids.Count - 1; i >= 0; i--)
            {
                var holder = kids[i];
                if (holder == null || holder.ChildCount < 1) continue;
                var candidate = holder.GetChildAtIndex(0);
                if (candidate == null || candidate.ChildCount < 3) continue;
                int matchedSlots = 0;
                int check = Math.Min(3, (int)candidate.ChildCount);
                for (int s = 0; s < check; s++)
                {
                    var slot = candidate.GetChildAtIndex(s);
                    var widget = slot?.GetChildAtIndex(0);
                    if (slot != null && slot.ChildCount >= 2 && widget != null && widget.ChildCount >= 5)
                        matchedSlots++;
                }
                if (matchedSlots >= 3)
                    return candidate;
            }
            return null;
        }

        private static Element? FindThreadPickerOption(
            Element atlas,
            ExileCore.PoEMemory.MemoryObjects.IngameUIElements ui,
            Element slotsRoot,
            string targetNeedle,
            string shortNeedle,
            SharpDX.RectangleF windowRect,
            out int stackSize,
            Element? hoverTooltip = null)
        {
            stackSize = -1;
            Element? found = null;
            int foundStack = -1;
            var atlasCanvas = atlas.GetChildAtIndex(0);
            var mapStorageRoot = atlas.GetChildAtIndex(3);
            var mapStash = atlas.GetChildFromIndices(MapStashPath);
            var mapSlot = ui.Atlas?.MapDeviceWindow?.MapSlot;
            float maxIconSize = MathF.Max(80f, windowRect.Height * 0.12f);

            void Walk(Element? el, int depth, bool requireEntityMatch = false)
            {
                if (el == null || !el.IsVisible || depth > 16 || found != null) return;
                if (atlasCanvas != null && el.Address == atlasCanvas.Address) return;
                if (mapStorageRoot != null && el.Address == mapStorageRoot.Address) return;
                if (mapStash != null && el.Address == mapStash.Address) return;
                if (mapSlot != null && el.Address == mapSlot.Address) return;
                // NOTE: Do NOT skip slotsRoot itself — PoE 3.30 may mount the Thread picker popup under slotsRoot!
                // Empty slots say "Select a [Thread] type" (never match targetNeedle) and filled matching slots
                // are already handled in step 1 before FindThreadPickerOption is called.

                var r = el.GetClientRect();
                bool isIconSized = r.Width >= 14f && r.Width <= maxIconSize && r.Height >= 14f && r.Height <= maxIconSize &&
                                   r.Center.X > 4f && r.Center.X < windowRect.Width - 4f &&
                                   r.Center.Y > 4f && r.Center.Y < windowRect.Height - 4f;

                if (isIconSized)
                {
                    bool matched = false;
                    int localStack = -1;

                    void CheckCandidateEntity(Entity? ent)
                    {
                        if (ent == null || !ent.IsValid) return;
                        var path = ent.Path ?? "";
                        if (!matched && MatchesThreadName(path, targetNeedle, shortNeedle))
                            matched = true;
                        if (!matched && ent.TryGetComponent<ExileCore.PoEMemory.Components.Base>(out var b) &&
                            MatchesThreadName(b?.Name, targetNeedle, shortNeedle))
                            matched = true;
                        if (matched && localStack < 0 && ent.TryGetComponent<ExileCore.PoEMemory.Components.Stack>(out var st))
                            localStack = st.Size;
                    }

                    try
                    {
                        CheckCandidateEntity(el.Entity);
                        if (!matched || localStack < 0)
                        {
                            var invItem = el.AsObject<ExileCore.PoEMemory.Elements.InventoryElements.NormalInventoryItem>();
                            if (invItem != null && invItem.Address != 0)
                                CheckCandidateEntity(invItem.Item ?? invItem.Entity);
                        }
                    }
                    catch { }

                    if (!matched && !requireEntityMatch)
                    {
                        var tip = SafeTooltipText(el);
                        if (MatchesThreadName(tip, targetNeedle, shortNeedle))
                            matched = true;
                    }

                    if (matched)
                    {
                        // Also check child stack text if Stack component wasn't available
                        if (localStack < 0)
                        {
                            var kids0 = el.Children;
                            if (kids0 != null)
                            {
                                foreach (var k in kids0)
                                {
                                    if (k != null && int.TryParse(k.Text?.Trim(), out int s) && s >= 0)
                                    {
                                        localStack = s;
                                        break;
                                    }
                                }
                            }
                        }
                        found = el;
                        foundStack = localStack;
                        return;
                    }
                }

                var kids = el.Children;
                if (kids == null) return;
                for (int i = 0; i < kids.Count && found == null; i++)
                    Walk(kids[i], depth + 1, requireEntityMatch);
            }

            Walk(atlas, 0);
            if (found == null)
            {
                // PoE 3.30 mounts the Thread picker popup directly under IngameUi (e.g. ui.190.0.2.x.0).
                // Do NOT filter out hoverTooltip here (overlay root can collide with hoverTooltip),
                // and require an actual Thread Entity/NormalInventoryItem match so plain text tooltips never false-match!
                var uiKids = ui.Children;
                if (uiKids != null)
                {
                    for (int i = uiKids.Count - 1; i >= 0 && found == null; i--)
                    {
                        var c = uiKids[i];
                        if (c == null || !c.IsVisible || c.Address == atlas.Address) continue;
                        if (ui.InventoryPanel != null && c.Address == ui.InventoryPanel.Address) continue;
                        if (ui.StashElement != null && c.Address == ui.StashElement.Address) continue;
                        Walk(c, 1, requireEntityMatch: true);
                    }
                }
            }

            stackSize = foundStack;
            return found;
        }

        private static bool MatchesThreadName(string? candidate, string targetNeedle, string shortNeedle)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return false;
            if (candidate.Contains(targetNeedle, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(shortNeedle) &&
                candidate.Contains("Thread", StringComparison.OrdinalIgnoreCase) &&
                candidate.Contains(shortNeedle, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static string SafeTooltipText(Element? el)
        {
            if (el == null) return "";
            try { return SafeElementAllText(el.Tooltip); }
            catch { return ""; }
        }

        private static string SafeElementAllText(Element? root)
        {
            if (root == null) return "";
            try
            {
                var sb = new System.Text.StringBuilder();
                void Collect(Element? n, int d)
                {
                    if (n == null || d > 4 || sb.Length > 260) return;
                    var t = n.Text?.Trim();
                    if (!string.IsNullOrEmpty(t))
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(t);
                    }
                    var kids = n.Children;
                    if (kids == null) return;
                    for (int i = 0; i < kids.Count; i++)
                        Collect(kids[i], d + 1);
                }
                Collect(root, 0);
                return sb.ToString();
            }
            catch { return ""; }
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
                _phase = WantsThreads ? MapDevicePhase.ConfigureThreads : MapDevicePhase.Activate;
                _phaseStartTime = DateTime.Now;
                Status = "[Scarabs] All slots full — proceeding";
                return MapDeviceResult.InProgress;
            }

            // Detect scarab per-map limit: if empty slot count did not decrease after 2 attempts
            // on the same scarab type, mark it capped and move to the next scarab instead of hanging 30s.
            if (!string.IsNullOrEmpty(_lastScarabPathAttempted))
            {
                if (empty < _lastScarabEmptyCount)
                {
                    _scarabSameEmptyAttempts = 0;
                    _lastScarabEmptyCount = empty;
                }
                else if (_scarabSameEmptyAttempts >= 2)
                {
                    _cappedScarabPaths.Add(_lastScarabPathAttempted);
                    Status = $"[Scarabs] Limit reached for '{_lastScarabPathAttempted}' (empty: {empty}) — skipping";
                    _lastScarabPathAttempted = null;
                    _scarabSameEmptyAttempts = 0;
                    _lastScarabEmptyCount = -1;
                }
            }

            // Find the first matching inventory item.
            var invPlayers = gc.IngameState.ServerData?.PlayerInventories;
            var invItems = (invPlayers != null && invPlayers.Count > 0)
                ? invPlayers[0]?.Inventory?.InventorySlotItems
                : null;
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
                    if (string.IsNullOrWhiteSpace(sp) || ScarabDatabase.IsLegacyRemovedScarab(sp) || _cappedScarabPaths.Contains(sp))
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
                    scarabInserted = BotInput.CtrlClickUiFast(absPos, rightClick: false);
                }
            }
            else
            {
                scarabInserted = BotInput.CtrlClickUiFast(absPos, rightClick: false);
            }

            if (scarabInserted)
            {
                _lastActionTime = DateTime.Now;
                if (string.Equals(_lastScarabPathAttempted, matchedPath, StringComparison.OrdinalIgnoreCase))
                    _scarabSameEmptyAttempts++;
                else
                {
                    _lastScarabPathAttempted = matchedPath;
                    _lastScarabEmptyCount = empty;
                    _scarabSameEmptyAttempts = 1;
                }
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
        ConfigureThreads,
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
