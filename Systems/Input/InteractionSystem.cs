using ExileCore;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Handles clicking on world entities and ground item labels.
    /// Two modes:
    ///   - Range interaction: click immediately if on screen (tower building, etc.)
    ///   - Proximity interaction: navigate to entity first, then click when close enough
    /// Aware of UI overlaps — avoids clicking through labels onto wrong targets,
    /// and avoids clicking in regions blocked by game HUD panels.
    /// </summary>
    public class InteractionSystem
    {
        // Minimum time between any interaction clicks (ultra-snappy instant loot chaining)
        private const int ClickCooldownMs = 10;
        // After clicking a world entity, gate ALL bot actions for this long.
        // Gives transitions/waypoints/doors time to open UI or load screens
        // before anything else fires. Prevents rapid re-click toggling.
        private const int EntityClickGateMs = 550;
        private DateTime _lastClickTime = DateTime.MinValue;

        // Track current interaction
        private InteractionTarget? _currentTarget;
        private DateTime _interactionStartTime;
        private float _currentTimeout;
        private int _clickAttempts;
        private float _goldBestDist = float.MaxValue;
        private DateTime _goldProgressAt = DateTime.MinValue;
        private float _navBestDist = float.MaxValue;
        private DateTime _navProgressAt = DateTime.MinValue;
        private bool _navIssuedForTarget;
        private int _uiNudgeAttempts;
        private DateTime _uiNudgeUntil = DateTime.MinValue;
        private DateTime _lastGroundClickAt = DateTime.MinValue;
        private DateTime _lastGroundClickProgressAt = DateTime.MinValue;
        private float _lastGroundClickDist = float.MaxValue;
        private Vector2 _lastGroundClickPlayerPos;
        private bool _lastGroundClickUsedPostMsg;
        private bool _postMsgCheckedForClick;
        private bool _directClickFailedProgress;
        private bool _justStoppedNavForGround;
        private uint _targetAreaHash;
        private int _initialInvItemCount = -1;
        private int _initialInvStackSum = -1;
        private DateTime _worldGoneAt = DateTime.MinValue;
        /// <summary>True only when the last ground-item pickup was confirmed by an actual inventory increase.</summary>
        public bool LastPickupVerifiedInInventory { get; private set; }
        /// <summary>Max click retry attempts. Synced from settings.</summary>
        public int MaxClickAttempts { get; set; } = 5;
        /// <summary>Optional logger for auto-fallback diagnostics.</summary>
        public Action<string>? LogCallback { get; set; }
        /// <summary>
        /// Minimum distance to click entities/items (grid units). Synced from InteractRadius setting.
        /// Navigation gets as close as possible; if within this range, clicks directly.
        /// </summary>
        public float InteractRadius { get; set; } = 20f;
        /// <summary>Extra seconds added to all server-response timeouts. Synced from settings.</summary>
        public float ExtraLatencySec { get; set; }
        private const float TimeoutDirect = 6f; // seconds — short timeout for range clicks
        private const float TimeoutClickBuffer = 9f; // seconds added on top of travel estimate (wall detour & FPS-drop resilient)
        private const float MinTimeoutNavigate = 18f; // minimum navigate timeout
        private const float MaxTimeoutNavigate = 60f; // hard cap
        private const float EstGridUnitsPerSecond = 25f; // conservative walk speed estimate

        // Entity cache for O(1) lookups (set by BotCore, optional fallback to linear scan)
        public EntityCache? Cache { get; set; }

        // State
        public bool IsBusy => _currentTarget != null;
        public int ClickAttempts => _clickAttempts;
        public DateTime LastClickTime => _lastClickTime;
        public string Status { get; private set; } = "";

        /// <summary>
        /// Reason for the last failure. Set when returning InteractionResult.Failed.
        /// Read by LootPickupTracker to pass to MarkFailed.
        /// </summary>
        public string LastFailReason { get; private set; } = "";

        /// <summary>
        /// Request to interact with a world entity (chest, shrine, transition, NPC, etc.).
        /// If requireProximity is true, will navigate to the entity first.
        /// Uses InteractRadius to determine when close enough to click.
        /// </summary>
        public bool InteractWithEntity(Entity entity, NavigationSystem? nav = null,
            bool requireProximity = true)
        {
            if (_currentTarget != null)
                return false;

            // Strongboxes: walk right up to 12g BEFORE clicking (rock fallback still applies if obstructed)
            // so the click triggers immediately and pre-stutter Q escape fires 45ms later BEFORE PoE freezes!
            float entityInteractRange = entity.Type == EntityType.Chest
                ? 12f
                : Math.Max(InteractRadius, 30f);

            _currentTarget = new InteractionTarget
            {
                EntityId = entity.Id,
                TargetType = InteractionTargetType.WorldEntity,
                InitialState = CaptureEntityState(entity),
                RequireProximity = requireProximity,
                InteractRange = entityInteractRange,
                Nav = nav,
                Phase = requireProximity ? InteractionPhase.Navigating : InteractionPhase.Clicking,
                EntityGridPos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y),
            };
            _clickAttempts = 0;
            _navStoppedAt = DateTime.MinValue;
            _navBestDist = entity.DistancePlayer;
            _navProgressAt = DateTime.Now;
            _navIssuedForTarget = false;
            _uiNudgeAttempts = 0;
            _uiNudgeUntil = DateTime.MinValue;
            _worldGoneAt = DateTime.MinValue;
            _targetAreaHash = 0;
            _interactionStartTime = DateTime.Now;
            _currentTimeout = ComputeTimeout(requireProximity, entity.DistancePlayer);
            Status = $"Interacting: {entity.RenderName ?? entity.Path}";
            return true;
        }

        /// <summary>
        /// Request to pick up a ground item.
        /// If requireProximity is true, will navigate to the item first.
        /// </summary>
        public bool PickupGroundItem(Entity itemEntity, NavigationSystem? nav = null,
            bool requireProximity = true)
        {
            if (_currentTarget != null)
                return false;

            _currentTarget = new InteractionTarget
            {
                EntityId = itemEntity.Id,
                TargetType = InteractionTargetType.GroundItem,
                RequireProximity = requireProximity,
                InteractRange = Math.Max(InteractRadius, 30f),
                Nav = nav,
                Phase = requireProximity ? InteractionPhase.Navigating : InteractionPhase.Clicking,
                EntityGridPos = new Vector2(itemEntity.GridPosNum.X, itemEntity.GridPosNum.Y),
            };
            _clickAttempts = 0;
            _navStoppedAt = DateTime.MinValue;
            _labelMissingAt = DateTime.MinValue;
            _navBestDist = itemEntity.DistancePlayer;
            _navProgressAt = DateTime.Now;
            _navIssuedForTarget = false;
            _uiNudgeAttempts = 0;
            _uiNudgeUntil = DateTime.MinValue;
            _lastGroundClickAt = DateTime.MinValue;
            _lastGroundClickProgressAt = DateTime.MinValue;
            _lastGroundClickDist = itemEntity.DistancePlayer;
            _lastGroundClickPlayerPos = Vector2.Zero;
            _lastGroundClickUsedPostMsg = false;
            _postMsgCheckedForClick = false;
            _directClickFailedProgress = false;
            _justStoppedNavForGround = false;
            _targetAreaHash = 0;
            _initialInvItemCount = -1;
            _initialInvStackSum = -1;
            LastPickupVerifiedInInventory = false;
            _interactionStartTime = DateTime.Now;
            _currentTimeout = ComputeTimeout(requireProximity, itemEntity.DistancePlayer);
            Status = $"Picking up item (id={itemEntity.Id})";
            return true;
        }

        /// <summary>
        /// Walk over a Gold pile to auto-collect it (PoE vacuums Gold automatically within ~10g;
        /// no click is ever sent). Never aborts early on label flicker — waits until the WorldItem
        /// entity actually disappears or player reaches the pile center.
        /// </summary>
        public bool PickupGold(Entity goldEntity, NavigationSystem? nav = null)
        {
            if (_currentTarget != null)
                return false;

            float dist = goldEntity.DistancePlayer;
            _currentTarget = new InteractionTarget
            {
                EntityId = goldEntity.Id,
                TargetType = InteractionTargetType.GoldWalkOver,
                RequireProximity = true,
                InteractRange = 5.5f,
                Nav = nav,
                Phase = InteractionPhase.Navigating,
                EntityGridPos = new Vector2(goldEntity.GridPosNum.X, goldEntity.GridPosNum.Y),
            };
            _clickAttempts = 0;
            _navStoppedAt = DateTime.MinValue;
            _labelMissingAt = DateTime.MinValue;
            _interactionStartTime = DateTime.Now;
            _goldBestDist = dist;
            _goldProgressAt = DateTime.Now;
            _navIssuedForTarget = false;
            _currentTimeout = Math.Clamp(dist / 24f + 2.2f, 4.0f, 6.5f);
            Status = "Collecting gold";
            return true;
        }

        /// <summary>
        /// Cancel any pending interaction. Stops navigation if we were pathing.
        /// </summary>
        public void Cancel(GameController? gc = null)
        {
            if (_currentTarget?.Nav != null && gc != null)
                _currentTarget.Nav.Stop(gc);
            _currentTarget = null;
            _labelMissingAt = DateTime.MinValue;
            _goldBestDist = float.MaxValue;
            _goldProgressAt = DateTime.MinValue;
            _navBestDist = float.MaxValue;
            _navProgressAt = DateTime.MinValue;
            _navIssuedForTarget = false;
            _lastGroundClickAt = DateTime.MinValue;
            _lastGroundClickProgressAt = DateTime.MinValue;
            _lastGroundClickDist = float.MaxValue;
            _lastGroundClickUsedPostMsg = false;
            _postMsgCheckedForClick = false;
            _directClickFailedProgress = false;
            _justStoppedNavForGround = false;
            _targetAreaHash = 0;
            _initialInvItemCount = -1;
            _initialInvStackSum = -1;
            _worldGoneAt = DateTime.MinValue;
            BotInput.Cancel();
            Status = "";
        }

        /// <summary>
        /// Process the current interaction. Call every tick.
        /// </summary>
        public InteractionResult Tick(GameController gc, bool combatPaused = false)
        {
            if (_currentTarget == null)
                return InteractionResult.None;

            if (_currentTarget.TargetType == InteractionTargetType.GoldWalkOver)
                return TickGoldWalkOver(gc);

            double effectiveTimeout = _currentTarget.TargetType == InteractionTargetType.GroundItem
                ? Math.Min(_currentTimeout, 12.0)
                : _currentTimeout;
            if ((DateTime.Now - _interactionStartTime).TotalSeconds > effectiveTimeout)
            {
                Status = $"Interaction timed out ({effectiveTimeout:F0}s)";
                LastFailReason = $"timeout ({effectiveTimeout:F0}s, {_clickAttempts} clicks)";
                Cancel(gc);
                return InteractionResult.Failed;
            }

            // Snapshot area hash & inventory item/stack totals on the first tick after starting
            if (_targetAreaHash == 0 && gc.Area?.CurrentArea != null)
            {
                _targetAreaHash = gc.Area.CurrentArea.Hash;
                if (_currentTarget.TargetType == InteractionTargetType.GroundItem)
                    (_initialInvItemCount, _initialInvStackSum) = ReadInventoryTotals(gc);
            }

            // Respect click cooldown (only matters during clicking phase)
            if (_currentTarget.Phase == InteractionPhase.Clicking &&
                (DateTime.Now - _lastClickTime).TotalMilliseconds < ClickCooldownMs)
                return InteractionResult.InProgress;

            return _currentTarget.Phase switch
            {
                InteractionPhase.Navigating => TickNavigating(gc, combatPaused),
                InteractionPhase.Clicking => _currentTarget.TargetType == InteractionTargetType.GroundItem
                    ? TickGroundItem(gc)
                    : TickWorldEntity(gc),
                _ => InteractionResult.InProgress
            };
        }

        // --- Gold walk-over (auto-vacuum, zero clicks) ---

        private InteractionResult TickGoldWalkOver(GameController gc)
        {
            var target = _currentTarget!;
            if ((DateTime.Now - _interactionStartTime).TotalSeconds > _currentTimeout)
            {
                target.Nav?.Stop(gc);
                LastFailReason = "gold timeout";
                Status = "Gold walk-over timed out";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            // ONLY consider Gold collected when the actual WorldItem entity disappears!
            // Do NOT abort on !labelFound — ground labels flicker off-screen/occluded while walking.
            var entity = FindEntity(gc, target.EntityId);
            if (entity == null || !entity.IsValid)
            {
                target.Nav?.Stop(gc);
                Status = "Gold collected";
                _currentTarget = null;
                return InteractionResult.Succeeded;
            }

            var playerGridPos = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            target.EntityGridPos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
            float dist = Vector2.Distance(playerGridPos, target.EntityGridPos);

            // Track forward progress toward gold — fail fast as "gold unreachable" if stuck behind walls/obstacles
            if (dist < _goldBestDist - 2.5f)
            {
                _goldBestDist = dist;
                _goldProgressAt = DateTime.Now;
            }
            else if (dist > target.InteractRange + 3f &&
                ((target.Nav != null && target.Nav.StuckRecoveries >= 3) ||
                 (_goldProgressAt != DateTime.MinValue && (DateTime.Now - _goldProgressAt).TotalSeconds >= 2.8)))
            {
                target.Nav?.Stop(gc);
                LastFailReason = "gold unreachable";
                Status = $"Gold unreachable ({dist:F0}g, stuck)";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            // Walk right onto the Gold pile so PoE's auto-pickup radius reliably vacuums it
            if (dist <= target.InteractRange)
            {
                if (_navStoppedAt == DateTime.MinValue)
                    _navStoppedAt = DateTime.Now;
                else if ((DateTime.Now - _navStoppedAt).TotalMilliseconds > 800)
                {
                    target.Nav?.Stop(gc);
                    Status = "Gold collected (in range)";
                    _currentTarget = null;
                    return InteractionResult.Succeeded;
                }
                target.Nav?.MoveToward(gc, target.EntityGridPos);
                Status = $"Walking over gold ({dist:F0}g)";
                return InteractionResult.InProgress;
            }

            // Within close straight-line sight: walk straight over the Gold (avoids FinalWaypointGrid=14g stopping short!)
            if (dist <= 18f)
            {
                if (target.Nav?.IsNavigating == true)
                    target.Nav.Stop(gc);
                target.Nav?.MoveToward(gc, target.EntityGridPos);
                Status = $"Stepping onto gold ({dist:F0}g)";
                return InteractionResult.InProgress;
            }

            if (target.Nav != null)
            {
                var navDest = target.Nav.Destination ?? Vector2.Zero;
                bool needFreshGoldPath = !_navIssuedForTarget ||
                                         !target.Nav.IsNavigating ||
                                         Vector2.Distance(navDest, target.EntityGridPos) > 6f;
                if (needFreshGoldPath)
                {
                    if (!target.Nav.NavigateTo(gc, target.EntityGridPos))
                    {
                        LastFailReason = "gold unreachable";
                        Status = "No path to gold";
                        _currentTarget = null;
                        return InteractionResult.Failed;
                    }
                    _navIssuedForTarget = true;
                }
                // NavigationSystem.Tick() is driven once per frame by BotCore — do not double-tick here.
                Status = $"Walking to gold ({dist:F0}g)";
                return InteractionResult.InProgress;
            }

            LastFailReason = "no nav for gold";
            _currentTarget = null;
            return InteractionResult.Failed;
        }

        // --- Navigation phase ---

        private InteractionResult TickNavigating(GameController gc, bool combatPaused = false)
        {
            var target = _currentTarget!;
            var playerGridPos = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);

            // Re-find entity to get fresh position
            var entity = FindEntity(gc, target.EntityId);
            if (entity != null)
                target.EntityGridPos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);

            var dist = Vector2.Distance(playerGridPos, target.EntityGridPos);

            // Direct on-screen reach for ground items: if the label is visible, on-screen, and unblocked
            // within 48g, click it immediately and let PoE walk the last steps cleanly around pebbles/trees.
            if (target.TargetType == InteractionTargetType.GroundItem &&
                !_directClickFailedProgress &&
                dist <= 48f &&
                IsLabelDirectlyClickable(gc, target.EntityId, out _, out _))
            {
                if (target.Nav?.IsNavigating == true)
                {
                    target.Nav.Stop(gc);
                    _justStoppedNavForGround = true;
                    _navStoppedAt = DateTime.Now;
                }
                target.Phase = InteractionPhase.Clicking;
                Status = $"On-screen label ({dist:F0}g) — clicking directly";
                return InteractionResult.InProgress;
            }

            // Close enough — switch to clicking.
            // Also switch to Clicking if Navigation already finished its path as close as terrain allows
            // (e.g. Shrine/item next to a rock where FinalWaypointGrid=14g + rock offset leaves dist=28-40g):
            // PoE walks the final steps automatically on click, avoiding false "nav stuck / unreachable"!
            bool navArrivedNear = _navIssuedForTarget && target.Nav != null && !target.Nav.IsNavigating &&
                                  dist <= target.InteractRange + 14f;
            if (dist <= target.InteractRange || navArrivedNear)
            {
                if (target.Nav?.IsNavigating == true)
                {
                    target.Nav.Stop(gc);
                    if (target.TargetType == InteractionTargetType.GroundItem)
                    {
                        _justStoppedNavForGround = true;
                        _navStoppedAt = DateTime.Now;
                    }
                }
                target.Phase = InteractionPhase.Clicking;
                Status = "In range — clicking";
                return InteractionResult.InProgress;
            }

            // Fast stuck/no-progress detection so unreachable items never stall until the 30-60s cap.
            // Pause no-progress timer while the character is actively shooting/kiting a pack (e.g. Shrine guards)
            // or yielding mouse to the user — otherwise Ranged builds falsely abort Shrines in 3.5s while clearing!
            bool pausedByCombatOrInput = combatPaused || BotInput.HasHeldKeys || BotInput.IsUserMouseYielding;
            bool worldActivelyDetouring = target.TargetType == InteractionTargetType.WorldEntity &&
                                          target.Nav != null && target.Nav.IsNavigating && target.Nav.StuckRecoveries == 0;
            double noProgressLimitSec = target.TargetType == InteractionTargetType.WorldEntity
                ? (worldActivelyDetouring ? 8.5 : 6.5)
                : 4.0;
            int stuckLimit = target.TargetType == InteractionTargetType.WorldEntity ? 4 : 3;
            double minStuckElapsedSec = target.TargetType == InteractionTargetType.WorldEntity ? 4.5 : 3.0;
            if (pausedByCombatOrInput)
            {
                _navProgressAt = DateTime.Now;
            }
            else if (dist < _navBestDist - 2.5f)
            {
                _navBestDist = dist;
                _navProgressAt = DateTime.Now;
            }
            else if (dist > target.InteractRange + 3f &&
                ((target.Nav != null && target.Nav.IsNavigating && target.Nav.StuckRecoveries >= stuckLimit &&
                  (DateTime.Now - _interactionStartTime).TotalSeconds >= minStuckElapsedSec) ||
                 (_navProgressAt != DateTime.MinValue && (DateTime.Now - _navProgressAt).TotalSeconds >= noProgressLimitSec)))
            {
                target.Nav?.Stop(gc);
                LastFailReason = "nav stuck / unreachable";
                Status = $"Target unreachable ({dist:F0}g, no progress)";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            // Entity gone while navigating — could mean picked up, or transiently unloaded from
            // OnlyValidEntities while still > 45g away or during an FPS stutter.
            // We ALREADY know target.EntityGridPos: if we are still far (> 45g) OR the visible ground
            // label still exists, keep walking to target.EntityGridPos so the WorldItem reloads into
            // OnlyValidEntities instead of falsely failing with "entity gone before click" (120s ban)!
            if (entity == null && target.TargetType == InteractionTargetType.GroundItem)
            {
                // Never treat a bubble/area unload with 0 clicks or far distance as "picked up"!
                uint curHash = gc.Area?.CurrentArea?.Hash ?? 0;
                bool areaChanged = _targetAreaHash != 0 && curHash != 0 && curHash != _targetAreaHash;
                if (_clickAttempts > 0 && !areaChanged && dist <= 45f)
                {
                    var outcome = EvaluateGroundItemGone(gc, target, dist);
                    if (outcome == InteractionResult.InProgress) return InteractionResult.InProgress;
                    target.Nav?.Stop(gc);
                    _currentTarget = null;
                    return outcome;
                }
                if (areaChanged || dist > 55f)
                {
                    target.Nav?.Stop(gc);
                    LastFailReason = "left bubble / transient unload";
                    Status = $"Item left bubble ({dist:F0}g) — not marking picked";
                    _currentTarget = null;
                    return InteractionResult.Failed;
                }

                var (labelStillVisible, _) = FindGroundItemLabel(gc, target.EntityId);
                if (!labelStillVisible && dist <= 45f)
                {
                    if (_labelMissingAt == DateTime.MinValue)
                        _labelMissingAt = DateTime.Now;
                    if ((DateTime.Now - _labelMissingAt).TotalMilliseconds >= 450)
                    {
                        target.Nav?.Stop(gc);
                        Status = "Item not in entity list — skipping";
                        LastFailReason = "entity gone before click";
                        _currentTarget = null;
                        return InteractionResult.Failed;
                    }
                }
                else
                {
                    _labelMissingAt = DateTime.MinValue;
                }
            }
            else
            {
                _labelMissingAt = DateTime.MinValue;
            }

            // Start or update navigation — ALWAYS issue fresh path for this target on first tick
            // or if the active nav destination differs from the target by > 6g (prevents walking
            // past a Shrine/Chest/Item along an old explore path that happened to be within 50g!).
            if (target.Nav != null)
            {
                var navDest = target.Nav.Destination ?? Vector2.Zero;
                bool needFreshPath = !_navIssuedForTarget ||
                                     !target.Nav.IsNavigating ||
                                     Vector2.Distance(navDest, target.EntityGridPos) > 6f;
                if (needFreshPath)
                {
                    var success = target.Nav.NavigateTo(gc, target.EntityGridPos);
                    if (!success)
                    {
                        Status = "No path to target";
                        LastFailReason = "no path";
                        _currentTarget = null;
                        return InteractionResult.Failed;
                    }
                    _navIssuedForTarget = true;
                    Status = $"Navigating to target (dist: {dist:F0})";
                }
                else
                {
                    Status = $"Navigating (dist: {dist:F0})";
                }
            }
            else
            {
                // No nav system — can't navigate, just fail if too far
                Status = "Too far and no navigation available";
                LastFailReason = "too far, no nav";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            return InteractionResult.InProgress;
        }

        // --- Clicking phase ---

        // Settle time after stopping navigation before clicking — character has movement
        // inertia and needs a few frames to fully stop, otherwise label positions shift mid-click.
        private DateTime _navStoppedAt = DateTime.MinValue;
        private DateTime _labelMissingAt = DateTime.MinValue;
        private const int NavSettleMs = 5;

        private InteractionResult TickGroundItem(GameController gc)
        {
            var target = _currentTarget!;

            // Stop navigation only if we are actively running — chaining adjacent pickups skips settle wait.
            if (target.Nav != null && target.Nav.IsNavigating)
            {
                target.Nav.Stop(gc);
                _justStoppedNavForGround = true;
                if (_navStoppedAt == DateTime.MinValue)
                    _navStoppedAt = DateTime.Now;
            }

            if (_justStoppedNavForGround && _navStoppedAt != DateTime.MinValue)
            {
                if ((DateTime.Now - _navStoppedAt).TotalMilliseconds < NavSettleMs)
                {
                    Status = "Stopping to pick up item...";
                    return InteractionResult.InProgress;
                }
                _justStoppedNavForGround = false;
            }

            var (found, labelDesc) = FindGroundItemLabel(gc, target.EntityId);
            if (!found)
            {
                var entity = FindEntity(gc, target.EntityId);
                if (entity == null || !entity.IsValid)
                {
                    float goneDist = gc.Player != null
                        ? Vector2.Distance(gc.Player.GridPosNum, target.EntityGridPos)
                        : float.MaxValue;
                    var outcome = EvaluateGroundItemGone(gc, target, goneDist);
                    if (outcome == InteractionResult.InProgress)
                        return InteractionResult.InProgress;
                    _labelMissingAt = DateTime.MinValue;
                    _currentTarget = null;
                    return outcome;
                }

                // If the label flickered/vanished while still >14g away, walk closer instead of failing!
                float missDist = Vector2.Distance(gc.Player.GridPosNum, entity.GridPosNum);
                if (missDist > 14f && target.Nav != null && _clickAttempts < MaxClickAttempts)
                {
                    _directClickFailedProgress = true;
                    target.InteractRange = 10f;
                    target.Phase = InteractionPhase.Navigating;
                    _labelMissingAt = DateTime.MinValue;
                    Status = $"Label hidden at {missDist:F0}g — walking closer";
                    return InteractionResult.InProgress;
                }

                if (_labelMissingAt == DateTime.MinValue)
                    _labelMissingAt = DateTime.Now;

                var missingMs = (DateTime.Now - _labelMissingAt).TotalMilliseconds;
                if (missingMs > 900)
                {
                    _labelMissingAt = DateTime.MinValue;
                    Status = "Label vanished while item still on ground";
                    LastFailReason = "label vanished after click";
                    _currentTarget = null;
                    return InteractionResult.Failed;
                }

                Status = $"Label flickered ({missingMs:F0}ms) — waiting for item confirmation";
                return InteractionResult.InProgress;
            }

            _labelMissingAt = DateTime.MinValue;

            if (labelDesc?.Label == null || !labelDesc.Label.IsVisible)
            {
                if (target.RequireProximity && target.Nav != null && _clickAttempts < MaxClickAttempts)
                {
                    _clickAttempts++;
                    _directClickFailedProgress = true;
                    target.InteractRange = Math.Max(8f, target.InteractRange - 6f);
                    target.Phase = InteractionPhase.Navigating;
                    Status = $"Label not visible — moving closer (r={target.InteractRange:F0})";
                    return InteractionResult.InProgress;
                }
                Status = "Item label not visible";
                LastFailReason = "label not visible";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            var worldEntity = FindEntity(gc, target.EntityId);
            if (worldEntity == null || !worldEntity.IsValid)
            {
                float goneDist = gc.Player != null
                    ? Vector2.Distance(gc.Player.GridPosNum, target.EntityGridPos)
                    : float.MaxValue;
                var outcome = EvaluateGroundItemGone(gc, target, goneDist);
                if (outcome == InteractionResult.InProgress)
                    return InteractionResult.InProgress;
                _currentTarget = null;
                return outcome;
            }

            // Walk-in-flight grace & live PostMessage effectiveness probe
            if (_clickAttempts > 0 && _lastGroundClickAt != DateTime.MinValue)
            {
                double elapsedSinceClickMs = (DateTime.Now - _lastGroundClickAt).TotalMilliseconds;
                var playerGridPos = gc.Player.GridPosNum;
                float distNow = Vector2.Distance(playerGridPos, worldEntity.GridPosNum);
                float playerMoved = Vector2.Distance(playerGridPos, _lastGroundClickPlayerPos);

                if (distNow < _lastGroundClickDist - 1.5f)
                {
                    _lastGroundClickDist = distNow;
                    _lastGroundClickProgressAt = DateTime.Now;
                    if (_lastGroundClickUsedPostMsg && !_postMsgCheckedForClick)
                    {
                        _postMsgCheckedForClick = true;
                        BotInput.ReportPostMessageLootOutcome(true);
                    }
                    if (elapsedSinceClickMs < 1800)
                    {
                        Status = $"Walking to clicked item ({distNow:F0}g)";
                        return InteractionResult.InProgress;
                    }
                }
                else if (_lastGroundClickProgressAt != DateTime.MinValue &&
                         (DateTime.Now - _lastGroundClickProgressAt).TotalMilliseconds < 200 &&
                         elapsedSinceClickMs < 1500)
                {
                    Status = $"Walking to clicked item ({distNow:F0}g)";
                    return InteractionResult.InProgress;
                }
                else
                {
                    double retryWaitMs = distNow <= 12f ? 30.0 : 75.0;
                    if (elapsedSinceClickMs < retryWaitMs)
                        return InteractionResult.InProgress;

                    if (playerMoved < 1.5f && elapsedSinceClickMs >= 320.0)
                    {
                        if (_lastGroundClickUsedPostMsg && !_postMsgCheckedForClick)
                        {
                            _postMsgCheckedForClick = true;
                            BotInput.ReportPostMessageLootOutcome(false, LogCallback);
                        }
                    }

                    if (_clickAttempts >= 2 && distNow > 22f && target.Nav != null && !_directClickFailedProgress)
                    {
                        _directClickFailedProgress = true;
                        target.InteractRange = 16f;
                        target.Phase = InteractionPhase.Navigating;
                        _lastGroundClickAt = DateTime.MinValue;
                        Status = $"Direct click stalled ({distNow:F0}g) — pathing closer";
                        return InteractionResult.InProgress;
                    }
                }
            }

            if (_clickAttempts >= MaxClickAttempts)
            {
                Status = "Failed to pick up item";
                LastFailReason = $"max clicks ({MaxClickAttempts})";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            var labelRect = labelDesc.ClientRect;
            if (_uiNudgeUntil > DateTime.Now)
            {
                Status = "Shifting camera for UI-blocked label...";
                return InteractionResult.InProgress;
            }

            // Pick an unblocked point inside the label (avoids BOTH overlapping labels and HUD panels!)
            var clearLabelPt = BotInput.FindUnblockedLabelPoint(gc, labelRect, (uint)target.EntityId, pt => IsBlockedByUI(gc, pt));
            if (IsBlockedByUI(gc, clearLabelPt))
            {
                float distToItem = Vector2.Distance(gc.Player.GridPosNum, worldEntity.GridPosNum);
                // Walking straight onto the item brings its label to screen center, clear of all edge HUD.
                if (distToItem > 10f && target.Nav != null && !_directClickFailedProgress)
                {
                    _directClickFailedProgress = true;
                    target.InteractRange = 8f;
                    target.Phase = InteractionPhase.Navigating;
                    Status = $"Label under HUD at {distToItem:F0}g — walking onto item";
                    return InteractionResult.InProgress;
                }

                if (_uiNudgeAttempts < 4 && target.Nav != null && gc.Player != null)
                {
                    _uiNudgeAttempts++;
                    var winRect = gc.Window.GetWindowRectangle();
                    var screenCenter = new Vector2(winRect.Width * 0.5f, winRect.Height * 0.5f);
                    var clickCenter = new Vector2(labelRect.X + labelRect.Width / 2, labelRect.Y + labelRect.Height / 2);
                    var dirScreen = clickCenter - screenCenter;
                    if (dirScreen.LengthSquared() < 1f) dirScreen = new Vector2(1f, 0f);
                    dirScreen = Vector2.Normalize(dirScreen);
                    if (_uiNudgeAttempts == 2)
                        dirScreen = new Vector2(-dirScreen.Y, dirScreen.X);
                    else if (_uiNudgeAttempts == 3)
                        dirScreen = new Vector2(dirScreen.Y, -dirScreen.X);
                    else if (_uiNudgeAttempts == 4)
                        dirScreen = -dirScreen;
                    var isoGridDir = new Vector2(dirScreen.X - dirScreen.Y, -dirScreen.X - dirScreen.Y);
                    if (isoGridDir.LengthSquared() > 0.001f)
                        isoGridDir = Vector2.Normalize(isoGridDir);
                    var pGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                    var nudgeGrid = pGrid + isoGridDir * 28f;
                    target.Nav.MoveToward(gc, nudgeGrid);
                    _uiNudgeUntil = DateTime.Now.AddMilliseconds(420);
                    Status = $"Label blocked by UI — nudging camera ({_uiNudgeAttempts}/4)";
                    return InteractionResult.InProgress;
                }

                Status = "Label blocked by UI";
                LastFailReason = "blocked by UI";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            // Never click loot sitting directly on a portal/exit or Labyrinth Trial banner
            if (IsNearPortal(worldEntity) || OverlapsTrialBanner(gc, labelRect))
            {
                Status = "Item near portal/Trial — skipping";
                LastFailReason = "near portal";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            var entityId = target.EntityId;
            Func<SharpDX.RectangleF?> rectProvider = () =>
            {
                var (f, desc) = FindGroundItemLabel(gc, entityId);
                return f && desc?.Label?.IsVisible == true ? desc?.ClientRect : null;
            };
            bool usedPostMsgNow = BotInput.IsFastLootEnabled && (BotInput.IsFastLootUsingPostMessage || BotInput.BackgroundMode);
            bool sent;
            // On attempt >= 2, escalate from rapid PostMessage to real hover+hold click so valuable items
            // (like Valdo's Puzzle Box) never miss at low FPS or under overlapping labels!
            if (_clickAttempts >= 1)
            {
                var winRectClick = gc.Window.GetWindowRectangle();
                var absClick = new Vector2(winRectClick.X + clearLabelPt.X, winRectClick.Y + clearLabelPt.Y);
                sent = BotInput.ClickRealHold(absClick, hoverMs: 90, holdMs: 60);
                usedPostMsgNow = false;
            }
            else
            {
                sent = BotInput.ClickGroundLootFast(gc, labelRect, worldEntity, rectProvider, pt => IsBlockedByUI(gc, pt));
            }
            if (!sent)
            {
                if (BotInput.CanAct && target.RequireProximity && target.Nav != null && _clickAttempts < MaxClickAttempts)
                {
                    _clickAttempts++;
                    _directClickFailedProgress = true;
                    target.InteractRange = Math.Max(8f, target.InteractRange - 6f);
                    target.Phase = InteractionPhase.Navigating;
                    Status = $"Label off-screen — moving closer (r={target.InteractRange:F0})";
                    return InteractionResult.InProgress;
                }
                Status = "Gate blocked";
                return InteractionResult.InProgress;
            }

            var now = DateTime.Now;
            _lastClickTime = now;
            _lastGroundClickAt = now;
            _lastGroundClickProgressAt = DateTime.MinValue;
            _lastGroundClickPlayerPos = gc.Player.GridPosNum;
            _lastGroundClickDist = Vector2.Distance(_lastGroundClickPlayerPos, worldEntity.GridPosNum);
            _lastGroundClickUsedPostMsg = usedPostMsgNow;
            _postMsgCheckedForClick = false;
            _clickAttempts++;
            Status = $"Fast-looting [{BotInput.ActiveFastLootEngine}] (attempt {_clickAttempts})";

            return InteractionResult.InProgress;
        }

        private InteractionResult TickWorldEntity(GameController gc)
        {
            var target = _currentTarget!;

            // Stop navigation and let camera slide inertia settle briefly before clicking portals/doors/altars.
            // Shrines & Strongboxes use a snappy 15ms settle for click-on-the-run responsiveness.
            if (target.Nav != null && target.Nav.IsNavigating)
            {
                target.Nav.Stop(gc);
                if (_navStoppedAt == DateTime.MinValue)
                    _navStoppedAt = DateTime.Now;
            }
            var entity = FindEntity(gc, target.EntityId);
            if (entity == null)
            {
                uint curHash = gc.Area?.CurrentArea?.Hash ?? 0;
                bool areaChanged = _targetAreaHash != 0 && curHash != 0 && curHash != _targetAreaHash;
                float goneDist = gc.Player != null
                    ? Vector2.Distance(gc.Player.GridPosNum, target.EntityGridPos)
                    : float.MaxValue;
                // Only count as succeeded if we ACTUALLY clicked it while still nearby in the same area!
                if (_clickAttempts > 0 && !areaChanged && goneDist <= 50f)
                {
                    if (_worldGoneAt == DateTime.MinValue)
                        _worldGoneAt = DateTime.Now;
                    if ((DateTime.Now - _worldGoneAt).TotalMilliseconds < 250)
                    {
                        Status = "Verifying world entity interaction...";
                        return InteractionResult.InProgress;
                    }
                    _worldGoneAt = DateTime.MinValue;
                    Status = "Entity gone after click (interaction succeeded)";
                    _currentTarget = null;
                    return InteractionResult.Succeeded;
                }
                _worldGoneAt = DateTime.MinValue;
                LastFailReason = "entity left bubble";
                Status = $"Entity left bubble ({goneDist:F0}g, clicks={_clickAttempts}) — not marking done";
                _currentTarget = null;
                return InteractionResult.Failed;
            }
            _worldGoneAt = DateTime.MinValue;
            int settleMs = (entity.Type == EntityType.Shrine || entity.Type == EntityType.Chest) ? 15 : 40;
            if (_navStoppedAt != DateTime.MinValue &&
                (DateTime.Now - _navStoppedAt).TotalMilliseconds < settleMs)
            {
                Status = "Settling before clicking entity...";
                return InteractionResult.InProgress;
            }

            if (HasEntityStateChanged(entity, target.InitialState))
            {
                // Release post-click gate immediately when a Chest/Strongbox opens/locks so post-open escape fires with 0ms delay!
                if (entity.Type == EntityType.Chest && BotInput.NextActionAt > DateTime.Now)
                    BotInput.NextActionAt = DateTime.Now;
                Status = "Interaction succeeded";
                _currentTarget = null;
                return InteractionResult.Succeeded;
            }

            if (_clickAttempts >= MaxClickAttempts)
            {
                Status = "Failed to interact";
                _currentTarget = null;
                return InteractionResult.Failed;
            }

            // For portals, AreaTransitions (Stairs, Boss Arena doors), Shrines, and Strongboxes,
            // the 3D mesh is often recessed behind pillars/monsters while the floating nameplate
            // label is cleanly clickable. Alternate clicking the visible nameplate label and 3D entity!
            bool preferLabelClick =
                entity.Type == EntityType.AreaTransition ||
                entity.Type == EntityType.TownPortal ||
                entity.Type == EntityType.Shrine ||
                entity.Type == EntityType.Chest ||
                (entity.Path?.Contains("AreaTransition", StringComparison.OrdinalIgnoreCase) == true) ||
                (entity.Path?.Contains("Portal", StringComparison.OrdinalIgnoreCase) == true);

            bool sent = false;
            bool tryLabelNow = preferLabelClick &&
                ((entity.Type == EntityType.Shrine || entity.Type == EntityType.Chest)
                    ? _clickAttempts < 2 || _clickAttempts % 2 == 0
                    : _clickAttempts % 2 == 0);
            if (tryLabelNow)
            {
                var labelRect = FindWorldEntityLabelRect(gc, entity.Id);
                if (labelRect.HasValue)
                {
                    if (entity.Type == EntityType.Shrine && _clickAttempts >= 1)
                    {
                        var wrS = gc.Window.GetWindowRectangle();
                        sent = BotInput.ClickRealHold(
                            new Vector2(wrS.X + labelRect.Value.Center.X, wrS.Y + labelRect.Value.Center.Y),
                            hoverMs: 95, holdMs: 65);
                    }
                    else
                    {
                        var targetEntityId = entity.Id;
                        Func<SharpDX.RectangleF?> rectProvider = () => FindWorldEntityLabelRect(gc, targetEntityId);
                        int hoverBudget = entity.Type == EntityType.Shrine ? 1 : 0;
                        sent = BotInput.ClickLabelVerified(gc, labelRect.Value, entity, rectProvider,
                            fallbackClickIfUnverified: true, maxHoverAttempts: hoverBudget);
                    }
                }
            }
            if (!sent)
            {
                if (entity.Type == EntityType.Shrine && _clickAttempts >= 1 &&
                    BotInput.GetEntityScreenBounds(gc, entity, out var es, out _, out _))
                {
                    var wrS = gc.Window.GetWindowRectangle();
                    sent = BotInput.ClickRealHold(new Vector2(wrS.X + es.X, wrS.Y + es.Y), hoverMs: 95, holdMs: 65);
                }
                else
                {
                    sent = BotInput.ClickEntity(gc, entity);
                }
            }
            if (!sent)
            {
                if (!BotInput.CanAct)
                {
                    // Gate blocked — stay in Clicking phase and wait for gate to clear.
                    // Bouncing to Navigating causes a flicker loop (Nav→close→Click→gated→Nav→...)
                    Status = "Waiting for input gate";
                    return InteractionResult.InProgress;
                }

                // Entity genuinely off-screen — go back to navigating to get closer
                if (target.RequireProximity && target.Nav != null)
                {
                    target.Phase = InteractionPhase.Navigating;
                    Status = "Entity off screen — moving closer";
                    return InteractionResult.InProgress;
                }
                Status = "Entity not on screen";
                return InteractionResult.InProgress;
            }

            _lastClickTime = DateTime.Now;
            _clickAttempts++;
            Status = $"Clicking entity (attempt {_clickAttempts})";

            // Gate the entire bot after clicking a world entity.
            // Transitions (waypoints, doors, portals) need 550ms for UI/loading screens to appear.
            // Strongboxes (60ms) need near-zero lock so instant Q-retreat fires BEFORE Ice Nova / Corpse Detonate!
            int gateMs = entity.Type == EntityType.Chest ? 45
                       : entity.Type == EntityType.Shrine ? 60
                       : EntityClickGateMs;
            var gateUntil = DateTime.Now.AddMilliseconds(gateMs);
            if (gateUntil > BotInput.NextActionAt)
                BotInput.NextActionAt = gateUntil;

            return InteractionResult.InProgress;
        }

        private static (int ItemCount, int StackSum) ReadInventoryTotals(GameController gc)
        {
            try
            {
                var invs = gc.IngameState?.ServerData?.PlayerInventories;
                var items = invs != null && invs.Count > 0 ? invs[0]?.Inventory?.InventorySlotItems : null;
                if (items == null) return (-1, -1);
                int count = 0;
                int stackSum = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i]?.Item;
                    if (it == null) continue;
                    count++;
                    int sz = 1;
                    if (it.TryGetComponent<ExileCore.PoEMemory.Components.Stack>(out var st) && st.Size > 0)
                        sz = st.Size;
                    stackSum += sz;
                }
                return (count, stackSum);
            }
            catch { return (-1, -1); }
        }

        private InteractionResult EvaluateGroundItemGone(GameController gc, InteractionTarget target, float distNow)
        {
            uint curHash = gc.Area?.CurrentArea?.Hash ?? 0;
            bool areaChanged = _targetAreaHash != 0 && curHash != 0 && curHash != _targetAreaHash;
            if (areaChanged || _clickAttempts == 0 || distNow > 55f)
            {
                LastPickupVerifiedInInventory = false;
                LastFailReason = "left bubble / transient unload";
                Status = $"Item left bubble ({distNow:F0}g, clicks={_clickAttempts}) — not counting loot";
                return InteractionResult.Failed;
            }

            // 1. Best proof: inventory item count OR stack sum actually increased!
            var (curCount, curStackSum) = ReadInventoryTotals(gc);
            bool invIncreased = (_initialInvItemCount >= 0 && curCount > _initialInvItemCount) ||
                                (_initialInvStackSum >= 0 && curStackSum > _initialInvStackSum);
            if (invIncreased)
            {
                if (_lastGroundClickUsedPostMsg && !_postMsgCheckedForClick)
                {
                    _postMsgCheckedForClick = true;
                    BotInput.ReportPostMessageLootOutcome(true);
                }
                LastPickupVerifiedInInventory = true;
                Status = "Item pickup verified in inventory";
                return InteractionResult.Succeeded;
            }

            // 2. Wait briefly for server/inventory sync or label flicker (at least 450ms)
            if (_labelMissingAt == DateTime.MinValue)
                _labelMissingAt = DateTime.Now;
            double missingMs = (DateTime.Now - _labelMissingAt).TotalMilliseconds;
            if (missingMs < 450)
            {
                Status = $"Verifying pickup ({missingMs:F0}ms)...";
                return InteractionResult.InProgress;
            }

            // 3. Entity & label genuinely gone for >=450ms while close, but inventory count did NOT rise:
            //    do NOT falsely record high-value loot or block it for 30s!
            LastPickupVerifiedInInventory = false;
            LastFailReason = "unverified gone";
            Status = $"Item vanished without inventory increase ({distNow:F0}g) — will recheck";
            return InteractionResult.Failed;
        }

        private static SharpDX.RectangleF? FindWorldEntityLabelRect(GameController gc, uint entityId)
        {
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels == null) return null;
                foreach (var lbl in labels)
                {
                    if (lbl?.ItemOnGround != null &&
                        lbl.ItemOnGround.Id == entityId &&
                        lbl.Label?.IsVisible == true)
                    {
                        var r = lbl.Label.GetClientRect();
                        if (r.Width <= 8f || r.Height <= 8f)
                            r = lbl.Label.GetClientRectCache;
                        if (r.Width > 8f && r.Height > 8f)
                            return r;
                    }
                }
            }
            catch { }
            return null;
        }

        // --- Timeout calculation ---

        /// <summary>
        /// Compute timeout based on distance. For navigation: travel time estimate + click buffer.
        /// For direct clicks: flat short timeout.
        /// </summary>
        private float ComputeTimeout(bool requireProximity, float gridDistance)
        {
            if (!requireProximity)
                return TimeoutDirect + ExtraLatencySec;

            // Travel time: distance / speed + buffer for clicking + stuck recovery
            var travelEstimate = gridDistance / EstGridUnitsPerSecond;
            var timeout = travelEstimate + TimeoutClickBuffer + ExtraLatencySec;
            return Math.Clamp(timeout, MinTimeoutNavigate, MaxTimeoutNavigate + ExtraLatencySec);
        }

        // --- Overlap / UI helpers ---

        private bool IsGroundLabelOverlapping(GameController gc, Vector2 screenPos)
        {
            try
            {
                var labels = gc.IngameState.IngameUi.ItemsOnGroundLabelElement.VisibleGroundItemLabels;
                foreach (var label in labels)
                {
                    if (label.Label == null || !label.Label.IsVisible)
                        continue;
                    var rect = label.ClientRect;
                    if (screenPos.X >= rect.X && screenPos.X <= rect.X + rect.Width &&
                        screenPos.Y >= rect.Y && screenPos.Y <= rect.Y + rect.Height)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private Vector2? FindClearClickPosition(GameController gc, Entity entity, Vector2 screenPos)
        {
            var offsets = new Vector2[]
            {
                new(0, -30), new(0, 30), new(-40, 0), new(40, 0),
                new(0, -50), new(0, 50),
            };

            var windowRect = gc.Window.GetWindowRectangle();
            foreach (var offset in offsets)
            {
                var testPos = screenPos + offset;
                if (testPos.X < 10 || testPos.X > windowRect.Width - 10 ||
                    testPos.Y < 10 || testPos.Y > windowRect.Height - 10)
                    continue;

                if (!IsGroundLabelOverlapping(gc, testPos) && !IsBlockedByUI(gc, testPos))
                    return testPos;
            }

            return null;
        }

        private bool IsLabelDirectlyClickable(
            GameController gc, long entityId, out SharpDX.RectangleF rect, out Vector2 clearPoint)
        {
            rect = default;
            clearPoint = default;
            var (found, desc) = FindGroundItemLabel(gc, entityId);
            if (!found || desc?.Label?.IsVisible != true) return false;
            rect = desc.ClientRect;
            if (!BotInput.IsRectOnScreen(rect)) return false;
            clearPoint = BotInput.FindUnblockedLabelPoint(gc, rect, (uint)entityId, pt => IsBlockedByUI(gc, pt));
            return !IsBlockedByUI(gc, clearPoint);
        }

        private bool IsBlockedByUI(GameController gc, Vector2 screenPos)
        {
            var windowRect = gc.Window.GetWindowRectangle();
            var w = windowRect.Width;
            var h = windowRect.Height;

            if (screenPos.Y > h * 0.90f && screenPos.X > w * 0.20f && screenPos.X < w * 0.80f)
                return true;
            if (screenPos.Y > h * 0.81f && (screenPos.X < w * 0.11f || screenPos.X > w * 0.89f))
                return true;

            try
            {
                var ui = gc.IngameState.IngameUi;
                var miniMap = ui.Map?.SmallMiniMap;
                if (miniMap?.IsVisible == true)
                {
                    var mr = miniMap.GetClientRect();
                    if (mr.Width > 30f && mr.Height > 30f)
                    {
                        if (IsPointInRect(screenPos, mr))
                            return true;
                    }
                    else if (screenPos.Y < h * 0.22f && screenPos.X > w * 0.78f)
                    {
                        return true;
                    }
                }
                else if (screenPos.Y < h * 0.22f && screenPos.X > w * 0.78f)
                {
                    return true;
                }

                if (ui.InventoryPanel.IsVisible && IsPointInRect(screenPos, ui.InventoryPanel.GetClientRect()))
                    return true;
                if (ui.StashElement.IsVisible && IsPointInRect(screenPos, ui.StashElement.GetClientRect()))
                    return true;
                if (ui.RitualWindow?.IsVisible == true)
                    return true;
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Grid positions that are dangerous to click near (portals, exit entities).
        /// Modes populate this to prevent accidental portal activation when clicking loot.
        /// Checked during ground item pickup — items near these positions are skipped.
        /// </summary>
        public List<Vector2> DangerZones { get; } = new(4);

        /// <summary>
        /// Global map-farming blacklist for Labyrinth Ascendancy Trials (portals &amp; plaques)
        /// so the bot NEVER clicks, approaches, or accidentally enters a Trial of Ascendancy.
        /// </summary>
        public static bool IsBlacklistedTrialEntity(Entity? entity)
        {
            if (entity == null) return false;
            var path = entity.Path ?? "";
            if (path.Contains("LabyrinthTrial", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Ascendancy", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Labyrinth/Plaque", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("TrialPlaque", StringComparison.OrdinalIgnoreCase) ||
                Mechanics.AbyssMechanic.IsAbyssalDepthsEntity(entity))
                return true;

            var name = entity.RenderName ?? "";
            if (name.StartsWith("Trial of ", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Ascendancy Plaque", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Offering to the Goddess", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        /// <summary>
        /// Checks whether a screen label rectangle overlaps a visible Labyrinth Trial portal banner
        /// or Ascendancy Plaque label (which are huge and swallow loot clicks in PoE).
        /// </summary>
        public static bool OverlapsTrialBanner(GameController gc, SharpDX.RectangleF targetRect, float marginPx = 12f)
        {
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels == null) return false;
                for (int i = 0; i < labels.Count; i++)
                {
                    var lbl = labels[i];
                    if (lbl?.Label?.IsVisible != true) continue;
                    if (!IsBlacklistedTrialEntity(lbl.ItemOnGround)) continue;
                    var r = lbl.Label.GetClientRect();
                    if (r.Width < 2f || r.Height < 2f) continue;
                    bool overlaps = targetRect.X < r.X + r.Width + marginPx &&
                                    targetRect.X + targetRect.Width > r.X - marginPx &&
                                    targetRect.Y < r.Y + r.Height + marginPx &&
                                    targetRect.Y + targetRect.Height > r.Y - marginPx;
                    if (overlaps) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Check if a loot entity is physically close to a portal, area-transition,
        /// Labyrinth Trial portal, or mode-specified danger zone. Prevents accidental portal activation.
        /// </summary>
        public bool IsNearPortal(Entity lootEntity, float radius = 15f)
        {
            var lootPos = lootEntity.GridPosNum;
            float radiusSq = radius * radius;
            const float trialRadiusSq = 34f * 34f; // Trial statue + huge banner needs a wider exclusion ring

            // Check mode-specified danger zones (e.g., SekhemaPortal or LabyrinthTrialPortal position)
            foreach (var dz in DangerZones)
            {
                if (Vector2.DistanceSquared(lootPos, dz) < trialRadiusSq)
                    return true;
            }

            // Check cached portals and area transitions
            if (Cache == null) return false;

            foreach (var portal in Cache.Portals)
            {
                if (Vector2.DistanceSquared(lootPos, portal.GridPosNum) < radiusSq)
                    return true;
            }
            foreach (var transition in Cache.AreaTransitions)
            {
                float limitSq = IsBlacklistedTrialEntity(transition) ? trialRadiusSq : radiusSq;
                if (Vector2.DistanceSquared(lootPos, transition.GridPosNum) < limitSq)
                    return true;
            }

            return false;
        }

        private static bool IsPointInRect(Vector2 point, SharpDX.RectangleF rect)
        {
            return point.X >= rect.X && point.X <= rect.X + rect.Width &&
                   point.Y >= rect.Y && point.Y <= rect.Y + rect.Height;
        }

        /// <summary>
        /// Check if another visible ground label's rect overlaps the target label.
        /// Returns the overlapping entity if found, null if clear.
        /// Only checks labels from different entities (not the target itself).
        /// </summary>
        private Entity? FindOverlappingLabel(GameController gc, long targetEntityId, SharpDX.RectangleF targetRect)
        {
            try
            {
                foreach (var label in gc.IngameState.IngameUi.ItemsOnGroundLabelElement.VisibleGroundItemLabels)
                {
                    if (label.Label == null || !label.Label.IsVisible) continue;
                    if (label.Entity?.Id == targetEntityId) continue; // skip self

                    var otherRect = label.ClientRect;

                    // Rect intersection test
                    bool overlaps = targetRect.X < otherRect.X + otherRect.Width &&
                                    targetRect.X + targetRect.Width > otherRect.X &&
                                    targetRect.Y < otherRect.Y + otherRect.Height &&
                                    targetRect.Y + targetRect.Height > otherRect.Y;

                    if (overlaps && label.Entity != null)
                        return label.Entity;
                }
            }
            catch { }

            return null;
        }

        // --- Entity lookup helpers ---

        private (bool Found, ItemsOnGroundLabelElement.VisibleGroundItemDescription? Label) FindGroundItemLabel(
            GameController gc, long entityId)
        {
            try
            {
                foreach (var label in gc.IngameState.IngameUi.ItemsOnGroundLabelElement.VisibleGroundItemLabels)
                {
                    if (label.Entity?.Id == entityId)
                        return (true, label);
                }
            }
            catch { }
            return (false, default);
        }

        private Entity? FindEntity(GameController gc, long entityId)
        {
            // O(1) lookup via entity cache, fall through to linear scan on miss.
            // Cache misses happen for entities that spawn after EntityCache.Rebuild()
            // (e.g., portals loading late after area transitions).
            if (Cache != null)
            {
                var cached = Cache.Get(entityId);
                if (cached != null)
                    return cached;
            }

            // Fallback: linear scan of OnlyValidEntities
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Id == entityId)
                    return entity;
            }
            return null;
        }

        private static bool TryGetChestLocked(Entity entity)
        {
            if (entity.Type != EntityType.Chest) return false;
            try
            {
                if (entity.TryGetComponent<ExileCore.PoEMemory.Components.Chest>(out var chest) && chest != null)
                    return chest.IsLocked;
            }
            catch { }
            return false;
        }

        private EntityState CaptureEntityState(Entity entity)
        {
            return new EntityState
            {
                IsTargetable = entity.IsTargetable,
                IsOpened = entity.IsOpened,
                IsLocked = TryGetChestLocked(entity),
            };
        }

        private bool HasEntityStateChanged(Entity entity, EntityState initialState)
        {
            if (!initialState.IsOpened && entity.IsOpened)
                return true;
            if (!initialState.IsLocked && TryGetChestLocked(entity))
                return true;
            if (initialState.IsTargetable && !entity.IsTargetable)
                return true;
            return false;
        }
    }

    public enum InteractionResult
    {
        None,
        InProgress,
        Succeeded,
        Failed,
    }

    internal enum InteractionTargetType
    {
        WorldEntity,
        GroundItem,
        GoldWalkOver,
    }

    internal enum InteractionPhase
    {
        Navigating, // Moving to entity
        Clicking,   // Close enough, trying to click
    }

    internal class InteractionTarget
    {
        public long EntityId;
        public InteractionTargetType TargetType;
        public EntityState InitialState;
        public bool RequireProximity;
        public float InteractRange;
        public NavigationSystem? Nav;
        public InteractionPhase Phase;
        public Vector2 EntityGridPos;
    }

    internal struct EntityState
    {
        public bool IsTargetable;
        public bool IsOpened;
        public bool IsLocked;
    }
}
