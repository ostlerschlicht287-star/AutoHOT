using ExileCore;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;
using System.Windows.Forms;

namespace AutoExile.Systems
{
    /// <summary>
    /// Handles pathfinding and movement execution.
    /// All positions stored in grid coordinates. Converts to world only at WorldToScreen call sites.
    /// All input goes through BotInput for global action gating.
    /// Supports blink skills to jump across gaps detected via the targeting layer.
    /// </summary>
    public class NavigationSystem
    {
        // Movement keys — read from CombatSystem each tick via BotCore sync
        public Keys MoveKey { get; set; } = Keys.T;

        // Movement skills (dash/blink) — synced from CombatSystem
        public List<MovementSkillInfo> MovementSkills { get; set; } = new();

        // Blink-aware pathfinding settings
        public bool BlinkEnabled => MovementSkills.Any(m => m.CanCrossTerrain);
        public int BlinkRange { get; set; } = 25; // max blink distance in grid cells
        public float BlinkCostPenalty { get; set; } = 30f; // only blink if walking detour > this

        // Post-smooth merge pass — collapse close walk waypoints on stairs/gradients
        public int PathMergeThreshold { get; set; } = 8; // 0 = disabled

        // Relaxed pathing — flat-cost A* and permissive smoothing for tight corridors
        public bool RelaxedPathing { get; set; }

        // Walk only — suppress dash-for-speed and blink gap crossing. Move Only key only.
        public bool WalkOnly { get; set; }

        // Suppress dash-for-speed only (keeps gap-crossing blinks enabled). Used by Ranged builds near monsters
        // so Frostblink / Blink Arrow never dashes blindly forward into enemy packs.
        public bool SuppressDashForSpeed { get; set; }

        // When true (Ranged builds), dash-for-speed never burns instant cooldown blinks (e.g. Frostblink Q) —
        // keeping Q 100% ready for emergency melee escape, Strongbox retreat, and ThreatSystem dodge while
        // still using non-instant dashes (e.g. Blink Arrow W) on clear open ground!
        public bool ReserveInstantBlinkForCombat { get; set; }

        // Optional landing-point safety predicate for speed dashes (e.g. Ranged builds only dash onto
        // already-revealed clear terrain so they never teleport blindly into fog-of-war monster packs!).
        public Func<Vector2, bool>? DashLandingValidator { get; set; }

        // Dash tracking — prevent spamming movement skills mid-animation.
        // Uses live Actor.CurrentAction / AnimationController completion when available so Whirling Blades
        // (~300-450ms real attack time) finishes smoothly without zigzags or cancelled animations.
        private bool _dashActive;
        private DateTime _dashStartTime = DateTime.MinValue;
        private ushort _lastDashSkillId;
        private const int DashAnimationMinMs = 95;   // grace window for PoE to register CurrentAction
        private const int DashAnimationMs = 320;     // safe fallback if Actor animation is unavailable
        private const int DashAnimationMaxMs = 440;  // hard ceiling so a stale animation never locks nav

        // Dash-for-speed: use movement skills on straight/gently-curved path segments
        public int DashMinDistance { get; set; } = 22;       // min straight grid distance ahead (0 = disabled)
        private const float DashPathDeviationMax = 0.72f;    // dot product threshold — allow gentle curves during dash-for-speed

        public bool IsNavigating { get; private set; }
        public bool IsPaused { get; private set; }
        public List<NavWaypoint> CurrentNavPath { get; private set; } = new(); // grid coordinates
        public int CurrentWaypointIndex { get; private set; }
        public Vector2? Destination { get; private set; } // grid coordinates
        public long LastPathfindMs { get; private set; }
        public long MaxPathfindMs { get; private set; }
        public int BlinkCount { get; private set; }

        // Compact per-map movement & stuck telemetry (read-only counters, zero behavior impact)
        public int WalkTickCount { get; private set; }
        public int WhirlingBladesCastCount { get; private set; }
        public int FlameDashCastCount { get; private set; }
        public int OtherDashCastCount { get; private set; }
        public int EscapeProbeCount { get; private set; }
        public int RepathCount { get; private set; }
        private readonly Dictionary<string, int> _dashRejectReasons = new();

        public void ResetTelemetry()
        {
            WalkTickCount = 0;
            WhirlingBladesCastCount = 0;
            FlameDashCastCount = 0;
            OtherDashCastCount = 0;
            EscapeProbeCount = 0;
            RepathCount = 0;
            MaxPathfindMs = 0;
            _dashRejectReasons.Clear();
        }

        public string FormatTopDashRejects(int topN = 3)
        {
            if (_dashRejectReasons.Count == 0) return "none";
            var list = _dashRejectReasons.ToList();
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            return string.Join(", ", list.Take(topN).Select(kv => $"{kv.Key}:{kv.Value}"));
        }

        private void RecordDashReject(string reason)
        {
            _dashRejectReasons[reason] = _dashRejectReasons.TryGetValue(reason, out var c) ? c + 1 : 1;
        }

        private void RecordDashCast(MovementSkillInfo ms)
        {
            var name = ms.ActorSkill?.InternalName ?? ms.ActorSkill?.Name ?? "";
            if (name.Contains("whirling", StringComparison.OrdinalIgnoreCase))
                WhirlingBladesCastCount++;
            else if (name.Contains("flame_dash", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("flamedash", StringComparison.OrdinalIgnoreCase))
                FlameDashCastCount++;
            else
                OtherDashCastCount++;
        }

        // For rendering compatibility — returns grid positions
        public List<Vector2> CurrentPath => CurrentNavPath.Select(w => w.Position).ToList();

        /// <summary>
        /// Replace the current nav path with a post-processed version (e.g., merge pass).
        /// Only safe to call immediately after NavigateTo() before Tick() runs.
        /// </summary>
        public void ReplaceNavPath(List<NavWaypoint> newPath)
        {
            CurrentNavPath = newPath;
            CurrentWaypointIndex = 0;
        }

        // Stuck detection and recovery (all in grid units)
        private Vector2 _lastPosition; // grid coordinates
        private float _stuckTimer;
        private int _stalledTickCount;
        private DateTime _navStartedAt = DateTime.MinValue;
        private const float StuckThreshold = 0.3f;   // grid units — ~3 world units
        private const float StuckTimeLimit = 0.65f;
        private const float MaxStuckDtSec = 0.15f;   // cap single-frame delta so 500-1000ms lag spikes never trigger false stuck
        private const double NavStartGraceSec = 0.35; // brief grace window after NavigateTo so movement can start
        // Waypoint reach thresholds in grid units
        private const float WaypointReachedGrid = 10f;   // intermediate waypoints
        private const float FinalWaypointGrid = 14f;     // final destination
        private const float BlinkApproachGrid = 4f;      // tight approach before blink

        // Stuck recovery state
        private int _stuckRecoveryCount;
        private int _totalStuckRecoveries; // persists across repaths, only resets on new target
        private const int MaxRecoveriesBeforeRepath = 2;
        private const float InteractSearchRadius = 28f; // grid units to search for interactables
        public int StuckRecoveries => _totalStuckRecoveries;
        public string LastRecoveryAction { get; private set; } = "";
        private static readonly Random _rng = new();

        // Obstacle injection — modes can mark grid positions as blocked (e.g. locked puzzle doors)
        // NavigateTo patches these cells to 0 before running A*, without modifying game memory.
        private readonly List<Vector2> _blockedPositions = new();
        private const int BlockedRadius = 7; // cells around each blocked position to zero out (covers full puzzle door gap including fringe)

        /// <summary>
        /// Set grid positions that A* should treat as impassable.
        /// Cleared automatically — caller should re-set each tick or when positions change.
        /// </summary>
        public void SetBlockedPositions(IEnumerable<Vector2> positions)
        {
            _blockedPositions.Clear();
            _blockedPositions.AddRange(positions);

            // If navigating and there are blocked positions, check if our path crosses any.
            // Must check ALL cells along each path segment (not just waypoints) because
            // path smoothing creates straight lines that skip over blocked areas.
            if (IsNavigating && CurrentNavPath.Count > 0 && _blockedPositions.Count > 0)
            {
                for (int wi = CurrentWaypointIndex; wi < CurrentNavPath.Count - 1; wi++)
                {
                    var from = CurrentNavPath[wi].Position;
                    var to = CurrentNavPath[wi + 1].Position;

                    // Walk the line between waypoints and check each cell
                    foreach (var bp in _blockedPositions)
                    {
                        // Quick bounds check — skip if segment is far from this blocked pos
                        var minX = Math.Min(from.X, to.X) - BlockedRadius;
                        var maxX = Math.Max(from.X, to.X) + BlockedRadius;
                        var minY = Math.Min(from.Y, to.Y) - BlockedRadius;
                        var maxY = Math.Max(from.Y, to.Y) + BlockedRadius;
                        if (bp.X < minX || bp.X > maxX || bp.Y < minY || bp.Y > maxY)
                            continue;

                        // Bresenham line check
                        int ax = (int)from.X, ay = (int)from.Y;
                        int bx = (int)to.X, by = (int)to.Y;
                        int dx = Math.Abs(bx - ax), dy = Math.Abs(by - ay);
                        int sx = ax < bx ? 1 : -1, sy = ay < by ? 1 : -1;
                        int err = dx - dy;
                        int cx = ax, cy = ay;
                        int bpx = (int)bp.X, bpy = (int)bp.Y;

                        while (true)
                        {
                            if (Math.Abs(cx - bpx) <= BlockedRadius && Math.Abs(cy - bpy) <= BlockedRadius)
                            {
                                Stop(null);
                                return;
                            }
                            if (cx == bx && cy == by) break;
                            int e2 = 2 * err;
                            if (e2 > -dy) { err -= dy; cx += sx; }
                            if (e2 < dx) { err += dx; cy += sy; }
                        }
                    }
                }
            }
        }

        /// <summary>Clear all blocked positions.</summary>
        public void ClearBlockedPositions() => _blockedPositions.Clear();

        /// <summary>Current blocked positions for debug rendering.</summary>
        public IReadOnlyList<Vector2> BlockedPositions => _blockedPositions;

        // Dynamic soft-cost ground hazard zones & live monster ThreatMap (synced from BotCore each tick)
        private IReadOnlyList<ThreatSystem.HazardZone>? _hazardZones;
        private ThreatMap? _threatMap;
        public void SetHazardZones(IReadOnlyList<ThreatSystem.HazardZone>? zones) => _hazardZones = zones;
        public void SetThreatMap(ThreatMap? map) => _threatMap = map;

        // Lightweight stuck-avoidance state for direct MoveToward calls
        private Vector2 _moveTowardLastPos;
        private DateTime _moveTowardProgressAt = DateTime.MinValue;
        private DateTime _moveTowardSidestepUntil = DateTime.MinValue;
        private float _moveTowardSidestepSign = 1f;

        // Position history — ring buffer of recent positions for backtrack recovery
        private const int PositionHistorySize = 20;      // ~10 seconds at 0.5s intervals
        private const float PositionHistoryIntervalSec = 0.5f;
        private const float BacktrackMinDistance = 8f;    // grid units — minimum distance from current pos to be a useful backtrack target
        private readonly Vector2[] _positionHistory = new Vector2[PositionHistorySize];
        private int _positionHistoryIndex;
        private int _positionHistoryCount;
        private DateTime _lastPositionHistorySample = DateTime.MinValue;
        private int _stuckAtSameSpotCount;               // how many times stuck at approximately the same position
        private Vector2 _lastStuckPosition;

        // No-progress detection — catches cases where player moves (e.g. shield charge bouncing
        // off wall) but makes no progress toward the current waypoint
        private float _bestDistToWaypoint = float.MaxValue;
        private float _noProgressTimer;
        private const float NoProgressTimeLimit = 1.0f;  // seconds of no progress before repath
        private const float NoProgressThreshold = 2.0f;  // must get at least this much closer to count as progress
        private const int NoProgressEscapeThreshold = 3;  // after this many repaths without progress, escape probe instead

        // Periodic repath — forces path recalculation using live pathfinding grid.
        // Handles terrain changes (doors, traps) and situations where micro-knockback
        // from hazards (lab spikes) fools the stuck timer but blocks real progress.
        private DateTime _lastRepathTime = DateTime.MinValue;
        private int _lastRepathWaypointIndex;
        private const float PeriodicRepathIntervalSec = 3.0f; // repath if waypoint hasn't advanced in this long

        // Blink tracking — geometry for wall-side detection (grid coordinates)
        private bool _blinkPending;           // true after blink fires, waiting to confirm crossing
        private Vector2 _blinkBoundary;       // walk waypoint before blink (origin side of gap)
        private Vector2 _blinkLanding;        // blink waypoint position (far side of gap)
        private Vector2 _blinkDirection;      // normalized boundary→landing (the crossing vector)
        private Vector2 _blinkWallMidpoint;   // midpoint of gap — used as wall reference for side detection
        private DateTime _blinkPendingStart;
        private const int BlinkCooldownMs = 500;
        private const int BaseBlinkPendingTimeoutMs = 2000;
        /// <summary>Extra milliseconds added to server-response timeouts. Synced from settings.</summary>
        public int ExtraLatencyMs { get; set; }
        private DateTime _lastBlinkTime = DateTime.MinValue;

        private DateTime _lastTickAt = DateTime.MinValue;
        private const double MinTickIntervalMs = 3.0;

        // Proactive door opening — clicks closed doors in front of the player BEFORE getting stuck
        private DateTime _lastProactiveDoorScan = DateTime.MinValue;
        private readonly Dictionary<uint, DateTime> _doorClickedAt = new();
        private const double ProactiveDoorScanIntervalMs = 200.0;
        private const double DoorReclickCooldownSec = 1.2;
        private const float ProactiveDoorRangeGrid = 16f;

        /// <summary>
        /// Proactively clicks targetable normal doors directly ahead on our path before we collide
        /// and wait 1+ second for stuck recovery. Skips locked puzzle doors (Door_Closed).
        /// </summary>
        private bool TryOpenDoorAhead(GameController gc, Vector2 playerGrid, Vector2 waypointGrid)
        {
            var now = DateTime.Now;
            if ((now - _lastProactiveDoorScan).TotalMilliseconds < ProactiveDoorScanIntervalMs)
                return false;
            _lastProactiveDoorScan = now;

            if (!BotInput.CanAct)
                return false;

            var toWp = waypointGrid - playerGrid;
            if (toWp.LengthSquared() < 4f)
                return false;
            var dirToWp = Vector2.Normalize(toWp);

            Entity? bestDoor = null;
            float bestDist = float.MaxValue;

            var entities = gc.EntityListWrapper?.OnlyValidEntities;
            if (entities == null) return false;

            foreach (var entity in entities)
            {
                if (entity == null || !entity.IsValid || !entity.IsTargetable) continue;
                var path = entity.Path;
                if (string.IsNullOrEmpty(path)) continue;
                if (!path.Contains("Door", StringComparison.OrdinalIgnoreCase) &&
                    !path.Contains("Blockage", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (path.Contains("Door_Closed", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("Switch_", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (_doorClickedAt.TryGetValue(entity.Id, out var clickedAt) &&
                    (now - clickedAt).TotalSeconds < DoorReclickCooldownSec)
                    continue;

                var entGrid = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                float dist = Vector2.Distance(playerGrid, entGrid);
                if (dist > ProactiveDoorRangeGrid || dist < 1f) continue;

                var dirToEnt = Vector2.Normalize(entGrid - playerGrid);
                if (Vector2.Dot(dirToEnt, dirToWp) < 0.4f) continue;

                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestDoor = entity;
                }
            }

            if (bestDoor == null)
                return false;

            if (BotInput.ClickEntity(gc, bestDoor))
            {
                _doorClickedAt[bestDoor.Id] = now;
                if (_doorClickedAt.Count > 64)
                {
                    var stale = _doorClickedAt.Where(kv => (now - kv.Value).TotalSeconds > 15).Select(kv => kv.Key).ToList();
                    foreach (var id in stale) _doorClickedAt.Remove(id);
                }
                LastRecoveryAction = $"Proactive door: {bestDoor.Path?.Split('/').LastOrDefault() ?? "Door"}";
                return true;
            }

            return false;
        }

        public void Tick(GameController gc)
        {
            if (!IsNavigating || IsPaused || CurrentNavPath.Count == 0)
                return;

            // Guard against accidental double-ticking within the same frame (e.g. Mode + BotCore)
            // which doubles stuck/no-progress timers and spams duplicate walk commands.
            var tickNow = DateTime.Now;
            if ((tickNow - _lastTickAt).TotalMilliseconds < MinTickIntervalMs)
                return;
            _lastTickAt = tickNow;

            // Clear dash state using live Actor animation progress (fallback to DashAnimationMs)
            if (_dashActive && !IsPlayerInDashAnimation(gc, (DateTime.Now - _dashStartTime).TotalMilliseconds))
                _dashActive = false;

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);

            // Sample position history for backtrack recovery
            if ((DateTime.Now - _lastPositionHistorySample).TotalSeconds >= PositionHistoryIntervalSec)
            {
                _positionHistory[_positionHistoryIndex] = playerGrid;
                _positionHistoryIndex = (_positionHistoryIndex + 1) % PositionHistorySize;
                if (_positionHistoryCount < PositionHistorySize) _positionHistoryCount++;
                _lastPositionHistorySample = DateTime.Now;
            }

            // If we fired a blink, check each tick which side of the wall we're on
            if (_blinkPending)
            {
                var side = GetWallSide(playerGrid);
                var elapsed = (DateTime.Now - _blinkPendingStart).TotalMilliseconds;

                if (side > 0)
                {
                    // Player is on the landing side — blink succeeded
                    _blinkPending = false;
                    _dashActive = false;
                    _stuckTimer = 0;
                    LastRecoveryAction = "Blink crossed";
                    if (Destination.HasValue)
                        NavigateTo(gc, Destination.Value);
                }
                else if (elapsed > BaseBlinkPendingTimeoutMs + ExtraLatencyMs)
                {
                    _blinkPending = false;
                    _dashActive = false;
                    _stuckTimer = 0;
                    LastRecoveryAction = side < 0
                        ? "Blink timeout (still on origin side), repath"
                        : "Blink timeout (on wall?), repath";
                    if (Destination.HasValue)
                        NavigateTo(gc, Destination.Value);
                }
            }

            // Don't send more movement input while mid-dash
            if (_dashActive)
                return;

            // Check if we've reached the current waypoint (grid distance)
            var currentWp = CurrentNavPath[CurrentWaypointIndex];
            var distToWaypoint = Vector2.Distance(playerGrid, currentWp.Position);

            var isLastWaypoint = CurrentWaypointIndex >= CurrentNavPath.Count - 1;
            var nextIsBlink = !isLastWaypoint && CurrentNavPath[CurrentWaypointIndex + 1].Action == WaypointAction.Blink;
            var reachDist = isLastWaypoint ? FinalWaypointGrid
                : nextIsBlink ? BlinkApproachGrid
                : WaypointReachedGrid;

            if (distToWaypoint < reachDist)
            {
                if (isLastWaypoint)
                {
                    Stop(gc);
                    return;
                }
                CurrentWaypointIndex++;
                _stuckTimer = 0;
                _stalledTickCount = 0;
                _bestDistToWaypoint = float.MaxValue;
                _noProgressTimer = 0;
                _lastRepathTime = DateTime.Now;
                _lastRepathWaypointIndex = CurrentWaypointIndex;
            }
            else if (!isLastWaypoint)
            {
                // Pass-through detection: if a dash/blink overshot the current waypoint,
                // skip ahead ONLY when player is genuinely near the skipped waypoint AND has clear
                // terrain line-of-sight to the next waypoint (never skip around U-shaped walls!).
                var pfSkip = gc.IngameState?.Data?.RawFramePathfindingData;
                var advanced = false;
                for (var i = CurrentWaypointIndex; i < CurrentNavPath.Count - 1; i++)
                {
                    var wp = CurrentNavPath[i];
                    var nextWp = CurrentNavPath[i + 1];

                    // Don't skip past blink waypoints — they represent gap crossings
                    if (nextWp.Action == WaypointAction.Blink)
                        break;

                    var toNext = nextWp.Position - wp.Position;
                    var toPlayer = playerGrid - wp.Position;
                    float distFromWp = toPlayer.Length();
                    float segLen = toNext.Length();

                    if (Vector2.Dot(toNext, toPlayer) > 0 &&
                        distFromWp <= MathF.Max(22f, segLen + 10f) &&
                        (pfSkip == null || Pathfinding.HasLineOfSight(pfSkip, playerGrid, nextWp.Position)))
                    {
                        CurrentWaypointIndex = i + 1;
                        advanced = true;
                    }
                    else
                        break;
                }
                if (advanced)
                {
                    _stuckTimer = 0;
                    _bestDistToWaypoint = float.MaxValue;
                    _noProgressTimer = 0;
                    _lastRepathTime = DateTime.Now;
                    _lastRepathWaypointIndex = CurrentWaypointIndex;
                }
            }

            // Periodic repath — if waypoint index hasn't advanced in PeriodicRepathIntervalSec,
            // recalculate path using live pathfinding grid. Catches trap/knockback situations
            // where micro-movement fools stuck detection but blocks real progress.
            if (Destination.HasValue && (DateTime.Now - _lastRepathTime).TotalSeconds >= PeriodicRepathIntervalSec)
            {
                if (CurrentWaypointIndex <= _lastRepathWaypointIndex)
                {
                    _totalStuckRecoveries++;
                    _lastRepathTime = DateTime.Now;
                    if (_totalStuckRecoveries >= NoProgressEscapeThreshold && _totalStuckRecoveries % 3 != 0)
                    {
                        _stuckAtSameSpotCount = Math.Max(_stuckAtSameSpotCount, _totalStuckRecoveries - NoProgressEscapeThreshold + 1);
                        LastRecoveryAction = $"Periodic repath failed (×{_totalStuckRecoveries}), escape probe";
                        EscapeProbeCount++;
                        EscapeProbe(gc, playerGrid);
                    }
                    else
                    {
                        LastRecoveryAction = $"Periodic repath (no waypoint advance in {PeriodicRepathIntervalSec:F0}s)";
                        RepathCount++;
                        NavigateTo(gc, Destination.Value);
                    }
                    return;
                }
                _lastRepathTime = DateTime.Now;
                _lastRepathWaypointIndex = CurrentWaypointIndex;
            }

            // Clamp single-frame delta so 500-1000ms FPS stutters never overflow stuck timers in 1 tick
            float dtSec = MathF.Min(MathF.Max((float)gc.DeltaTime / 1000f, 0.005f), MaxStuckDtSec);
            bool inNavGrace = _navStartedAt != DateTime.MinValue &&
                              (DateTime.Now - _navStartedAt).TotalSeconds < NavStartGraceSec;

            // Stuck detection (grid distance)
            var moved = Vector2.Distance(playerGrid, _lastPosition);
            if (moved < StuckThreshold)
            {
                if (!inNavGrace)
                {
                    _stalledTickCount++;
                    _stuckTimer += dtSec;
                }
                // If PoE silently dropped the held move key (e.g. after UI close or Frostblink)
                // while BotInput still thinks movement is active, bounce KeyUp+KeyDown early.
                if (_stuckTimer > 0.45f && BotInput.IsMovementActive && !BotInput.IsMovementSuspended)
                    BotInput.RefreshMovementKey();
                if (_stuckTimer > StuckTimeLimit && _stalledTickCount >= 3)
                {
                    _stuckTimer = 0;
                    _stalledTickCount = 0;
                    _stuckRecoveryCount++;
                    _totalStuckRecoveries++;

                    if (_stuckRecoveryCount >= MaxRecoveriesBeforeRepath && Destination.HasValue)
                    {
                        _stuckRecoveryCount = 0;
                        // After multiple repath cycles at the same spot, escape probe instead.
                        // Repeated repaths produce identical routes when the obstacle (e.g., trap)
                        // isn't in the pathfinding grid.
                        if (_totalStuckRecoveries >= NoProgressEscapeThreshold * MaxRecoveriesBeforeRepath)
                        {
                            LastRecoveryAction = $"Stuck repath failed (×{_totalStuckRecoveries}), escape probe";
                            EscapeProbeCount++;
                            EscapeProbe(gc, playerGrid);
                        }
                        else
                        {
                            LastRecoveryAction = "Repath";
                            RepathCount++;
                            NavigateTo(gc, Destination.Value);
                        }
                        return;
                    }

                    // Track repeated stucks at the same spot
                    if (Vector2.Distance(playerGrid, _lastStuckPosition) < 5f)
                        _stuckAtSameSpotCount++;
                    else
                        _stuckAtSameSpotCount = 1;
                    _lastStuckPosition = playerGrid;

                    // Try to find and interact with a door/breakable
                    if (TryInteractWithObstacle(gc, playerGrid))
                        return;

                    // Try backtracking to a known-good position from history
                    if (TryBacktrack(gc, playerGrid))
                        return;

                    // Fallback: escape probing with escalating distances
                    EscapeProbeCount++;
                    EscapeProbe(gc, playerGrid);
                }
            }
            else
            {
                _stuckTimer = 0;
                _stalledTickCount = 0;
                if (moved > StuckThreshold * 5)
                    _stuckRecoveryCount = 0;
            }
            _lastPosition = playerGrid;

            // No-progress detection: player is moving (not stuck) but not getting closer
            // to the current waypoint — e.g. shield charge bouncing off a wall, or trapped
            // by lab spike trap that blocks movement but causes micro-knockback
            {
                var distToWp = Vector2.Distance(playerGrid, CurrentNavPath[CurrentWaypointIndex].Position);
                if (distToWp < _bestDistToWaypoint - NoProgressThreshold)
                {
                    _bestDistToWaypoint = distToWp;
                    _noProgressTimer = 0;
                }
                else if (!inNavGrace)
                {
                    _noProgressTimer += dtSec;
                    if (_noProgressTimer > NoProgressTimeLimit && Destination.HasValue)
                    {
                        _noProgressTimer = 0;
                        _bestDistToWaypoint = float.MaxValue;
                        _totalStuckRecoveries++;

                        // Check for closed doors / breakables first (micro-movement against a closed door
                        // triggers NoProgress rather than StuckTimer).
                        if (TryInteractWithObstacle(gc, playerGrid))
                            return;

                        // After multiple failed repaths at the same spot, escape probe first.
                        // Plain repath produces the same route when terrain hasn't changed
                        // (e.g., lab traps that block movement but aren't in the pathfinding grid).
                        if (_totalStuckRecoveries >= NoProgressEscapeThreshold)
                        {
                            _stuckAtSameSpotCount = Math.Max(_stuckAtSameSpotCount, _totalStuckRecoveries - NoProgressEscapeThreshold + 1);
                            LastRecoveryAction = $"No progress (×{_totalStuckRecoveries}), escape probe";
                            EscapeProbeCount++;
                            EscapeProbe(gc, playerGrid);
                        }
                        else
                        {
                            LastRecoveryAction = "No waypoint progress, repath";
                            RepathCount++;
                            NavigateTo(gc, Destination.Value);
                        }
                        return;
                    }
                }
            }

            // Get current waypoint and determine action
            var waypoint = CurrentNavPath[CurrentWaypointIndex];
            var windowRect = gc.Window.GetWindowRectangle();
            bool inTown = gc.Area?.CurrentArea?.IsTown == true;

            if (waypoint.Action == WaypointAction.Blink && !inTown)
            {
                // Blinks/dashes still use CursorPressKey (discrete action with gate)
                if (!BotInput.CanAct) return;
                var boundary = CurrentWaypointIndex > 0
                    ? CurrentNavPath[CurrentWaypointIndex - 1].Position
                    : playerGrid;

                var crossDir = waypoint.Position - boundary;
                var crossLen = crossDir.Length();
                if (crossLen < 1f)
                {
                    if (CurrentWaypointIndex < CurrentNavPath.Count - 1)
                        CurrentWaypointIndex++;
                    return;
                }
                var crossDirNorm = crossDir / crossLen;

                // Aim past the landing — overshoot in grid then convert to world for screen
                var aimGridPos = playerGrid + crossDirNorm * BlinkRange;
                var blinkScreen = GridToScreen(gc, aimGridPos);
                ExecuteBlink(blinkScreen, windowRect, playerGrid, boundary, waypoint.Position, crossDirNorm);
            }
            else
            {
                // Proactively open closed doors ahead before colliding and waiting for stuck recovery
                if (!inTown && TryOpenDoorAhead(gc, playerGrid, waypoint.Position))
                    return;

                var screenPos = GridToScreen(gc, waypoint.Position);

                // If waypoint is too close on screen, the character barely moves (clicks near itself).
                // Skip ahead to the next waypoint, or aim at the destination if this is the last one.
                var screenCenter = new Vector2(windowRect.Width / 2f, windowRect.Height / 2f);
                var screenDist = Vector2.Distance(screenPos, screenCenter);
                const float MinScreenDist = 40f; // pixels — below this, PoE move-clicks produce negligible movement

                if (screenDist < MinScreenDist)
                {
                    // Try to find a further waypoint to aim at
                    Vector2? aimPos = null;
                    for (int i = CurrentWaypointIndex + 1; i < CurrentNavPath.Count; i++)
                    {
                        if (CurrentNavPath[i].Action == WaypointAction.Blink)
                            break; // don't skip past blink waypoints
                        var candidateScreen = GridToScreen(gc, CurrentNavPath[i].Position);
                        if (Vector2.Distance(candidateScreen, screenCenter) >= MinScreenDist)
                        {
                            aimPos = candidateScreen;
                            break;
                        }
                    }

                    if (aimPos.HasValue)
                        screenPos = aimPos.Value;
                    else if (Destination.HasValue)
                        screenPos = GridToScreen(gc, Destination.Value);
                    else
                        return; // everything is too close, skip this tick
                }

                // Try dash-for-speed on long straight segments (not in town — skills don't work there)
                if (inTown || WalkOnly || SuppressDashForSpeed || !TryDashForSpeed(gc, playerGrid, windowRect))
                    ExecuteWalk(screenPos, windowRect);
            }
        }

        /// <summary>
        /// Convert a grid position to screen coordinates using terrain height.
        /// Delegates to Pathfinding.GridToScreen which uses ToWorldWithTerrainHeight
        /// for accurate elevation-aware conversion.
        /// </summary>
        private static Vector2 GridToScreen(GameController gc, Vector2 gridPos) =>
            Pathfinding.GridToScreen(gc, gridPos);

        /// <summary>
        /// Determine which side of the wall the player is on (grid coordinates).
        /// Returns: positive = landing side (crossed), negative = origin side, ~0 = on the wall.
        /// </summary>
        private float GetWallSide(Vector2 playerGrid)
        {
            var offset = playerGrid - _blinkWallMidpoint;
            return Vector2.Dot(offset, _blinkDirection);
        }

        /// <summary>Minimum screen distance (pixels) from center for effective move-clicks.</summary>
        internal const float MinScreenDist = 40f;

        /// <summary>
        /// Clamps a walk target client coordinate into the safe playable viewport along the ray from
        /// screen center so walking never accidentally clicks the bottom flask/skill bar, chat, or minimap
        /// (especially important on resized 800x600 windows).
        /// </summary>
        internal static Vector2 ClampWalkScreenPoint(Vector2 screenPos, float winWidth, float winHeight)
        {
            var center = new Vector2(winWidth * 0.5f, winHeight * 0.5f);
            var dir = screenPos - center;
            float len = dir.Length();
            if (len < 1f) return center;

            float minX = winWidth * 0.06f;
            float maxX = winWidth * 0.94f;
            float minY = winHeight * 0.08f;
            float maxY = winHeight * 0.80f;

            // Push too-close targets outward to MinScreenDist so PoE move clicks produce real movement
            if (len < MinScreenDist)
            {
                screenPos = center + (dir / len) * MinScreenDist;
                dir = screenPos - center;
            }

            // Ray-box intersection from center to keep direction exact when clamping to safe HUD margins
            float tMax = 1.0f;
            if (dir.X > 0.001f) tMax = MathF.Min(tMax, (maxX - center.X) / dir.X);
            else if (dir.X < -0.001f) tMax = MathF.Min(tMax, (minX - center.X) / dir.X);

            if (dir.Y > 0.001f) tMax = MathF.Min(tMax, (maxY - center.Y) / dir.Y);
            else if (dir.Y < -0.001f) tMax = MathF.Min(tMax, (minY - center.Y) / dir.Y);

            tMax = Math.Clamp(tMax, 0f, 1f);
            return new Vector2(
                Math.Clamp(center.X + dir.X * tMax, minX, maxX),
                Math.Clamp(center.Y + dir.Y * tMax, minY, maxY));
        }

        private void ExecuteWalk(Vector2 screenPos, SharpDX.RectangleF windowRect)
        {
            if (windowRect.Width < 100f || windowRect.Height < 100f) return;
            var center = new Vector2(windowRect.Width / 2f, windowRect.Height / 2f);
            if (Vector2.DistanceSquared(screenPos, center) < 1f) return;

            var safeClient = ClampWalkScreenPoint(screenPos, windowRect.Width, windowRect.Height);
            var absPos = new Vector2(windowRect.X + safeClient.X, windowRect.Y + safeClient.Y);

            // Continuous movement: hold the move key and update cursor position each tick.
            // First call starts movement (KeyDown), subsequent calls just reposition cursor.
            // This replaces the old pulse model: CursorPressKey → wait → CursorPressKey.
            WalkTickCount++;
            if (BotInput.IsMovementActive && !BotInput.IsMovementSuspended)
                BotInput.UpdateMovementCursor(absPos);
            else
                BotInput.StartMovement(absPos, MoveKey);
        }

        private void ExecuteBlink(Vector2 screenPos, SharpDX.RectangleF windowRect,
            Vector2 playerGrid, Vector2 boundary, Vector2 landing, Vector2 crossDirNorm)
        {
            var now = DateTime.Now;
            if ((now - _lastBlinkTime).TotalMilliseconds < BlinkCooldownMs)
                return;

            var gapCrosser = MovementSkills.FirstOrDefault(m =>
                m.CanCrossTerrain && m.IsReady &&
                (m.MinCastIntervalMs <= 0 || (now - m.LastUsedAt).TotalMilliseconds >= m.MinCastIntervalMs));
            if (gapCrosser == null)
                return;

            if (screenPos.X > 0 && screenPos.X < windowRect.Width &&
                screenPos.Y > 0 && screenPos.Y < windowRect.Height)
            {
                var absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
                if (!BotInput.CursorPressKey(absPos, gapCrosser.Key))
                    return; // gate closed

                gapCrosser.LastUsedAt = now;
                _lastBlinkTime = now;
                _dashActive = true;
                _dashStartTime = now;

                // Store wall geometry for side detection (grid coords)
                _blinkPending = true;
                _blinkPendingStart = DateTime.Now;
                _blinkBoundary = boundary;
                _blinkLanding = landing;
                _blinkDirection = crossDirNorm;
                _blinkWallMidpoint = (boundary + landing) / 2f;
            }
            else
            {
                ExecuteWalk(screenPos, windowRect);
            }
        }

        /// <summary>
        /// Use a movement skill to speed up travel when the path ahead is long and straight.
        /// Measures distance from PLAYER through remaining waypoints (not just waypoint-to-waypoint).
        /// All distance calculations in grid units.
        /// </summary>
        private bool TryDashForSpeed(GameController gc, Vector2 playerGrid,
            SharpDX.RectangleF windowRect)
        {
            if (DashMinDistance <= 0)
            {
                RecordDashReject("disabled");
                return false;
            }

            // Never spam speed-dash while recovering from a stuck obstacle (e.g. Augury Wicker / Cauldron);
            // let ExecuteWalk + EscapeProbe cleanly walk around it instead of suspending movement every 2s.
            if (_stuckRecoveryCount > 0 || _stuckAtSameSpotCount > 0)
            {
                RecordDashReject("stuck");
                return false;
            }

            var idx = CurrentWaypointIndex;
            if (idx >= CurrentNavPath.Count)
                return false;

            var startWp = CurrentNavPath[idx].Position;

            // If the next waypoint is a blink, don't dash — let blink logic handle it
            if (CurrentNavPath[idx].Action == WaypointAction.Blink)
            {
                RecordDashReject("blinkNext");
                return false;
            }

            // Travel direction: player → current waypoint
            var travelDir = startWp - playerGrid;
            if (travelDir.Length() < 1f)
            {
                RecordDashReject("nearWp");
                return false;
            }
            travelDir = Vector2.Normalize(travelDir);

            // Start with distance from player to current waypoint
            var straightDist = Vector2.Distance(playerGrid, startWp);
            var straightMeasured = false;
            var hasUpcomingBlink = false;

            // Continue accumulating through subsequent waypoints while path stays straight.
            // Only reserve cooldown blinks when a Blink waypoint is genuinely close (<= 75g).
            var prev = startWp;
            var distAlongPath = straightDist;
            for (var i = idx + 1; i < CurrentNavPath.Count; i++)
            {
                var wp = CurrentNavPath[i];
                var segDir = wp.Position - prev;
                var segLen = segDir.Length();

                if (wp.Action == WaypointAction.Blink)
                {
                    if (distAlongPath <= 75f)
                        hasUpcomingBlink = true;
                    straightMeasured = true;
                    break;
                }

                distAlongPath += segLen;

                if (!straightMeasured)
                {
                    if (segLen < 1f)
                    {
                        prev = wp.Position;
                        continue;
                    }

                    var dot = Vector2.Dot(Vector2.Normalize(segDir), travelDir);
                    if (dot < DashPathDeviationMax)
                    {
                        straightMeasured = true;
                    }
                    else
                    {
                        straightDist += segLen;
                    }
                }
                else if (distAlongPath > 80f)
                {
                    break;
                }

                prev = wp.Position;
            }

            // Not enough straight distance ahead (grid units)
            if (straightDist < DashMinDistance)
            {
                RecordDashReject("straightDist");
                return false;
            }

            // Find the best ready movement skill for speed travel:
            // ALWAYS prefer zero-cooldown skills (Whirling Blades W, Leap Slam) over cooldown gap-crossers
            // (Flame Dash Q), reserving Q for terrain gaps (ExecuteBlink) and emergency dodges (TryDodge).
            bool hasZeroCooldownSpeedSkill = MovementSkills.Any(m =>
                !m.CanCrossTerrain && SafeSkillHelper.Cooldown(m.ActorSkill) <= 0.05f);

            MovementSkillInfo? dashSkill = null;
            bool sawReadyButCooling = false;
            foreach (var ms in MovementSkills)
            {
                if (!ms.IsReady)
                    continue;
                bool hasCooldown = SafeSkillHelper.Cooldown(ms.ActorSkill) > 0.05f;
                if (hasZeroCooldownSpeedSkill && ms.CanCrossTerrain && hasCooldown)
                    continue;

                // Respect profile MinCastIntervalMs with a safe floor (160ms for zero-CD WB, 900ms for CD skills);
                // combined with live Actor animation tracking in _dashActive so WB never cancels mid-swing.
                int minRetryMs = Math.Max(ms.MinCastIntervalMs, hasCooldown ? 900 : 160);
                if ((DateTime.Now - ms.LastUsedAt).TotalMilliseconds < minRetryMs)
                {
                    sawReadyButCooling = true;
                    continue;
                }

                if (ms.CanCrossTerrain && hasUpcomingBlink && hasCooldown)
                    continue;

                bool msInstant = SafeSkillHelper.IsInstant(ms.ActorSkill);
                if (ReserveInstantBlinkForCombat && msInstant && hasCooldown)
                    continue;

                if (dashSkill == null)
                {
                    dashSkill = ms;
                }
                else
                {
                    bool curHasCd = SafeSkillHelper.Cooldown(dashSkill.ActorSkill) > 0.05f;
                    if (!hasCooldown && curHasCd)
                    {
                        dashSkill = ms;
                    }
                    else if (hasCooldown == curHasCd)
                    {
                        bool curInstant = SafeSkillHelper.IsInstant(dashSkill.ActorSkill);
                        if (msInstant && !curInstant)
                            dashSkill = ms;
                    }
                }
            }
            if (dashSkill == null)
            {
                RecordDashReject(sawReadyButCooling ? "cooldown" : "noReadySkill");
                return false;
            }

            // Stepped distance fallback (46g -> 34g -> 24g -> 16g) so a single rock/ridge on Dunes
            // at 46g shortens the dash smoothly instead of falling all the way back to walking.
            if (windowRect.Width < 100f || windowRect.Height < 100f)
            {
                RecordDashReject("window");
                return false;
            }
            ReadOnlySpan<float> stepDists = stackalloc float[] { 46f, 34f, 24f, 16f };
            Vector2? chosenAim = null;
            bool failedValidator = false;
            float maxAim = MathF.Min(straightDist, MathF.Max(DashMinDistance, 46f));
            float lastTried = -1f;
            for (int si = 0; si < stepDists.Length; si++)
            {
                float d = MathF.Min(maxAim, stepDists[si]);
                if (d < DashMinDistance && si > 0)
                    continue;
                if (MathF.Abs(d - lastTried) < 1f)
                    continue;
                lastTried = d;

                var candidate = playerGrid + travelDir * d;
                if (!IsWalkable(gc, (int)candidate.X, (int)candidate.Y))
                    continue;
                if (DashLandingValidator != null && !DashLandingValidator(candidate))
                {
                    failedValidator = true;
                    continue;
                }
                chosenAim = candidate;
                break;
            }
            if (!chosenAim.HasValue)
            {
                RecordDashReject(failedValidator ? "validator" : "notWalkable");
                return false;
            }

            var rawAimScreen = GridToScreen(gc, chosenAim.Value);
            var safeAimScreen = ClampWalkScreenPoint(rawAimScreen, windowRect.Width, windowRect.Height);

            var absPos = new Vector2(windowRect.X + safeAimScreen.X, windowRect.Y + safeAimScreen.Y);
            bool isInstantDash = SafeSkillHelper.IsInstant(dashSkill.ActorSkill);
            if (!BotInput.DashPressKey(absPos, dashSkill.Key, instantSkill: isInstantDash))
            {
                RecordDashReject("inputGate");
                return false;
            }

            RecordDashCast(dashSkill);
            dashSkill.LastUsedAt = DateTime.Now;
            _lastDashSkillId = dashSkill.ActorSkill?.Id ?? 0;
            _dashActive = !isInstantDash;
            _dashStartTime = DateTime.Now;
            return true;
        }

        /// <summary>
        /// Checks ExileCore's live Player Actor.CurrentAction &amp; AnimationController to determine
        /// whether the active non-instant dash (e.g. Whirling Blades) is still mid-swing.
        /// Falls back to DashAnimationMs if Actor telemetry is unavailable.
        /// </summary>
        private bool IsPlayerInDashAnimation(GameController gc, double elapsedMs)
        {
            if (elapsedMs < DashAnimationMinMs)
                return true;
            if (elapsedMs >= DashAnimationMaxMs)
                return false;

            try
            {
                var pActor = gc.Player?.GetComponent<ExileCore.PoEMemory.Components.Actor>();
                if (pActor != null)
                {
                    var curSkillId = pActor.CurrentAction?.Skill?.Id ?? 0;
                    if (_lastDashSkillId != 0 && curSkillId == _lastDashSkillId)
                    {
                        var ctrl = pActor.AnimationController;
                        if (ctrl != null)
                        {
                            float prog = ctrl.AnimationProgress;
                            double remMs = ctrl.AnimationCompletesIn.TotalMilliseconds;
                            if (prog >= 0.82f || (remMs > 0.0 && remMs <= 55.0))
                                return false;
                            return true;
                        }
                        return elapsedMs < DashAnimationMs;
                    }

                    var animStr = pActor.Animation.ToString();
                    if (pActor.CurrentAction == null ||
                        animStr.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
                        animStr.Equals("Run", StringComparison.OrdinalIgnoreCase) ||
                        animStr.Equals("None", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
            catch { }

            return elapsedMs < DashAnimationMs;
        }

        /// <summary>
        /// Navigate to a grid position using A* pathfinding.
        /// </summary>
        public bool NavigateTo(GameController gc, Vector2 gridTarget, int maxNodes = 0)
        {
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;

            if (pfGrid == null || pfGrid.Length == 0)
                return false;

            // Patch grid with blocked positions (e.g. locked puzzle doors).
            // Create a shallow copy of the row array, then clone+zero only affected rows.
            // This avoids modifying game memory (pfGrid is a reference to RawFramePathfindingData).
            if (_blockedPositions.Count > 0)
            {
                int rows = pfGrid.Length;
                var gridCopy = new int[rows][];
                Array.Copy(pfGrid, gridCopy, rows); // shallow — same row references
                var patchedRows = new HashSet<int>();
                foreach (var bp in _blockedPositions)
                {
                    int cx = (int)bp.X, cy = (int)bp.Y;
                    for (int dy = -BlockedRadius; dy <= BlockedRadius; dy++)
                    {
                        int ry = cy + dy;
                        if (ry < 0 || ry >= rows || pfGrid[ry] == null) continue;
                        if (patchedRows.Add(ry))
                            gridCopy[ry] = (int[])pfGrid[ry].Clone(); // deep-copy this row only
                        int rowCols = gridCopy[ry].Length;
                        for (int dx = -BlockedRadius; dx <= BlockedRadius; dx++)
                        {
                            int rx = cx + dx;
                            if (rx < 0 || rx >= rowCols) continue;
                            gridCopy[ry][rx] = 0;
                        }
                    }
                }
                pfGrid = gridCopy; // A* runs on our patched copy
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();

            var relaxed = RelaxedPathing;
            var minWalkable = relaxed ? 1 : 4;

            // Fast-path: if direct terrain line-of-sight is completely clear (common on open maps like Dunes)
            // and no active hazard zones sit between player and target, skip expensive A* completely (< 0.1ms).
            bool directLosClear = (_hazardZones == null || _hazardZones.Count == 0) &&
                Pathfinding.HasLineOfSight(pfGrid, playerGrid, gridTarget);
            if (directLosClear)
            {
                sw.Stop();
                LastPathfindMs = sw.ElapsedMilliseconds;
                if (LastPathfindMs > MaxPathfindMs) MaxPathfindMs = LastPathfindMs;
                CurrentNavPath = new List<NavWaypoint>
                {
                    new NavWaypoint(gridTarget, WaypointAction.Walk)
                };
                CurrentWaypointIndex = 0;
                Destination = gridTarget;
                BlinkCount = 0;
                IsNavigating = true;
                IsPaused = false;
                _blinkPending = false;
                _lastPosition = playerGrid;
                _stuckTimer = 0;
                _stalledTickCount = 0;
                _navStartedAt = DateTime.Now;
                _bestDistToWaypoint = Vector2.Distance(playerGrid, gridTarget);
                _noProgressTimer = 0;
                _lastRepathTime = DateTime.Now;
                _lastRepathWaypointIndex = 0;
                return true;
            }

            // Cap A* node budgets so an unreachable cliff/corner NEVER freezes the main thread for 1.5-2.0s!
            // Previously 500k x 3 fallbacks = 1.5M nodes (~1,900ms freeze -> 3 FPS -> deaths).
            if (maxNodes <= 0)
            {
                var gridArea = (long)pfGrid.Length * pfGrid[0].Length;
                maxNodes = gridArea > 2_000_000 ? 80_000 : 60_000;
            }
            int blinkMaxNodes = Math.Min(maxNodes, 45_000);
            int fallbackMaxNodes = Math.Min(maxNodes, 65_000);

            List<NavWaypoint> rawPath;
            if (BlinkEnabled && !relaxed)
            {
                var tgtGrid = gc.IngameState.Data.RawTerrainTargetingData;
                rawPath = Pathfinding.FindPathWithBlinks(
                    pfGrid, tgtGrid, playerGrid, gridTarget,
                    BlinkRange, BlinkCostPenalty, blinkMaxNodes, _hazardZones, _threatMap);

                // Fallback 1: blink scanning may hit node cap on open maps — retry plain A* if time budget allows.
                if (rawPath.Count == 0 && sw.ElapsedMilliseconds < 90)
                {
                    var simplePath = Pathfinding.FindPath(pfGrid, playerGrid, gridTarget, fallbackMaxNodes, false, _hazardZones, _threatMap);
                    rawPath = simplePath.Select(p => new NavWaypoint(p, WaypointAction.Walk)).ToList();
                }
            }
            else
            {
                var simplePath = Pathfinding.FindPath(pfGrid, playerGrid, gridTarget, maxNodes,
                    flatCost: relaxed, hazardZones: _hazardZones, threatMap: _threatMap);
                rawPath = simplePath.Select(p => new NavWaypoint(p, WaypointAction.Walk)).ToList();
            }

            // Fallback 2: if cost-weighted A* exhausted budget in narrow corridors/chokepoints,
            // retry once with flatCost=true only when total pathfind time is still well under freeze budget.
            if (rawPath.Count == 0 && !relaxed && sw.ElapsedMilliseconds < 110)
            {
                var flatPath = Pathfinding.FindPath(pfGrid, playerGrid, gridTarget, Math.Min(maxNodes, 50_000), flatCost: true);
                if (flatPath.Count > 0)
                    rawPath = flatPath.Select(p => new NavWaypoint(p, WaypointAction.Walk)).ToList();
            }

            sw.Stop();
            LastPathfindMs = sw.ElapsedMilliseconds;
            if (LastPathfindMs > MaxPathfindMs) MaxPathfindMs = LastPathfindMs;

            if (rawPath.Count == 0)
                return false;

            CurrentNavPath = Pathfinding.SmoothNavPath(pfGrid, rawPath, minWalkable);
            if (PathMergeThreshold > 0)
                CurrentNavPath = Pathfinding.MergeCloseWaypoints(pfGrid, CurrentNavPath,
                    PathMergeThreshold, minWalkable);
            CurrentWaypointIndex = 0;

            // Forward-trim: skip walk waypoints the player has already passed.
            for (int i = 0; i < CurrentNavPath.Count - 1; i++)
            {
                if (CurrentNavPath[i + 1].Action == WaypointAction.Blink)
                    break;

                var toNext = CurrentNavPath[i + 1].Position - CurrentNavPath[i].Position;
                var toPlayer = playerGrid - CurrentNavPath[i].Position;

                if (Vector2.Dot(toNext, toPlayer) > 0)
                    CurrentWaypointIndex = i + 1;
                else
                    break;
            }

            if (!Destination.HasValue || Vector2.Distance(Destination.Value, gridTarget) > 10f)
                _totalStuckRecoveries = 0;
            Destination = gridTarget;
            IsNavigating = true;
            BlinkCount = CurrentNavPath.Count(w => w.Action == WaypointAction.Blink);
            _blinkPending = false;
            _stuckTimer = 0;
            _stalledTickCount = 0;
            _navStartedAt = DateTime.Now;
            _bestDistToWaypoint = float.MaxValue;
            _noProgressTimer = 0;
            _lastPosition = playerGrid;
            _lastRepathTime = DateTime.Now;
            _lastRepathWaypointIndex = CurrentWaypointIndex;

            return true;
        }

        /// <summary>
        /// Look for interactable entities (doors, breakables) between player and next waypoint.
        /// </summary>
        private bool TryInteractWithObstacle(GameController gc, Vector2 playerGrid)
        {
            var waypoint = CurrentNavPath[CurrentWaypointIndex];
            var dirToWaypoint = Vector2.Normalize(waypoint.Position - playerGrid);

            Entity? bestTarget = null;
            float bestScore = float.MaxValue;

            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (!IsInteractableObstacle(entity))
                    continue;

                var entityGrid = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                var dist = Vector2.Distance(playerGrid, entityGrid);

                if (dist > InteractSearchRadius || dist < 1f)
                    continue;

                var dirToEntity = Vector2.Normalize(entityGrid - playerGrid);
                var dot = Vector2.Dot(dirToEntity, dirToWaypoint);

                if (dot < 0f)
                    continue;

                var score = dist * (2f - dot);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestTarget = entity;
                }
            }

            if (bestTarget == null)
                return false;

            if (BotInput.ClickEntity(gc, bestTarget))
            {
                LastRecoveryAction = $"Interact: {bestTarget.Path?.Split('/').LastOrDefault() ?? "?"}";
                return true;
            }

            return false;
        }

        private static bool IsInteractableObstacle(Entity entity)
        {
            if (entity.Path == null)
                return false;

            var path = entity.Path;
            if (path.Contains("Door") || path.Contains("Blockage") ||
                path.Contains("Breakable") || path.Contains("Switch"))
            {
                // Skip locked puzzle doors and switches — doors need levers,
                // switches need pathfinding to reach (handled by lab mode)
                if (path.Contains("Door_Closed") || path.Contains("Switch_")) return false;
                if (entity.IsTargetable)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Try to backtrack to a known-good position from history.
        /// Only picks positions that are CLOSER to the destination than where we are now,
        /// to avoid oscillating away from the goal. Clears history after backtracking
        /// to prevent ping-pong between two stuck positions.
        /// </summary>
        private bool TryBacktrack(GameController gc, Vector2 playerGrid)
        {
            if (_positionHistoryCount == 0 || !Destination.HasValue) return false;

            var dest = Destination.Value;
            var currentDistToDest = Vector2.Distance(playerGrid, dest);

            // Scan history for a position that is:
            //  1) Far enough from current pos to be useful (BacktrackMinDistance)
            //  2) CLOSER to the destination than we are now
            // Among qualifying positions, pick the one closest to the destination.
            Vector2? bestBacktrack = null;
            float bestDistToDest = currentDistToDest;

            for (int i = 1; i <= _positionHistoryCount; i++)
            {
                var idx = (_positionHistoryIndex - i + PositionHistorySize) % PositionHistorySize;
                var histPos = _positionHistory[idx];
                var distFromPlayer = Vector2.Distance(playerGrid, histPos);
                var distToDest = Vector2.Distance(histPos, dest);

                if (distFromPlayer > BacktrackMinDistance && distToDest < bestDistToDest)
                {
                    bestDistToDest = distToDest;
                    bestBacktrack = histPos;
                }
            }

            if (!bestBacktrack.HasValue) return false;

            // Clear history to prevent ping-pong oscillation
            _positionHistoryCount = 0;
            _positionHistoryIndex = 0;

            var screenPos = GridToScreen(gc, bestBacktrack.Value);
            var windowRect = gc.Window.GetWindowRectangle();
            ExecuteWalk(screenPos, windowRect);
            LastRecoveryAction = $"Backtrack ({Vector2.Distance(playerGrid, bestBacktrack.Value):F0}g, {currentDistToDest - bestDistToDest:F0}g closer)";
            return true;
        }

        /// <summary>
        /// Samples 9 candidate escape directions against the live pathfinding grid and picks an
        /// open walkable ray while actively rotating preferred directions across attemptIndex so
        /// repeated stuck recoveries explore left, right, diagonals, and 180° instead of slamming
        /// into the exact same obstacle forever.
        /// </summary>
        public static Vector2 PickBestEscapeTarget(
            int[][]? pfGrid,
            Vector2 playerGrid,
            Vector2 dirToWaypoint,
            float probeDistance,
            int attemptIndex)
        {
            if (dirToWaypoint.LengthSquared() < 0.001f)
                dirToWaypoint = new Vector2(1f, 0f);
            else
                dirToWaypoint = Vector2.Normalize(dirToWaypoint);

            // Candidate angles relative to blocked waypoint direction:
            // side steps first (±65°, ±95°, ±130°), then diagonal forward/back (±35°, 180°)
            ReadOnlySpan<float> baseAnglesDeg = stackalloc float[]
            {
                65f, -65f, 95f, -95f, 130f, -130f, 35f, -35f, 180f
            };

            int sliceStart = Math.Abs(attemptIndex) % baseAnglesDeg.Length;

            if (pfGrid == null || pfGrid.Length == 0 || pfGrid[0].Length == 0)
            {
                float fallbackRad = baseAnglesDeg[sliceStart] * (MathF.PI / 180f);
                float fc = MathF.Cos(fallbackRad), fs = MathF.Sin(fallbackRad);
                var fallbackDir = new Vector2(dirToWaypoint.X * fc - dirToWaypoint.Y * fs, dirToWaypoint.X * fs + dirToWaypoint.Y * fc);
                return playerGrid + fallbackDir * probeDistance;
            }

            int rows = pfGrid.Length;
            int cols = pfGrid[0].Length;
            int maxSteps = Math.Max(6, (int)MathF.Ceiling(probeDistance));
            int cappedWalkRef = Math.Min(maxSteps, 18);

            Vector2 bestTarget = playerGrid + dirToWaypoint * probeDistance;
            float bestScore = float.MinValue;

            for (int k = 0; k < baseAnglesDeg.Length; k++)
            {
                int idx = (sliceStart + k) % baseAnglesDeg.Length;
                float deg = baseAnglesDeg[idx];
                float rad = deg * (MathF.PI / 180f);
                float c = MathF.Cos(rad);
                float s = MathF.Sin(rad);
                var dir = new Vector2(
                    dirToWaypoint.X * c - dirToWaypoint.Y * s,
                    dirToWaypoint.X * s + dirToWaypoint.Y * c);

                int solidSteps = 0;
                int anySteps = 0;
                Vector2 furthestSafe = playerGrid;

                for (int step = 2; step <= maxSteps; step++)
                {
                    int gx = (int)MathF.Round(playerGrid.X + dir.X * step);
                    int gy = (int)MathF.Round(playerGrid.Y + dir.Y * step);
                    if ((uint)gx >= (uint)cols || (uint)gy >= (uint)rows) break;
                    int val = pfGrid[gy][gx];
                    if (val == 0) break;

                    anySteps = step;
                    if (val >= 3)
                    {
                        solidSteps = step;
                        furthestSafe = new Vector2(gx, gy);
                    }
                    else if (solidSteps == 0)
                    {
                        furthestSafe = new Vector2(gx, gy);
                    }
                }

                if (anySteps < 3) continue;

                // Cap walk-length bonus at 18g so any genuinely open corridor qualifies, then apply
                // a strong rotation bonus so consecutive attempts actively sweep different escape angles.
                float walkScore = Math.Min(solidSteps, cappedWalkRef) * 2.0f + Math.Min(anySteps, cappedWalkRef) * 0.4f;
                float rotationBonus = (baseAnglesDeg.Length - k) * 3.5f;
                float score = walkScore + rotationBonus;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestTarget = furthestSafe;
                }
            }

            return bestTarget;
        }

        /// <summary>
        /// Terrain-aware escape probing — checks live pathfinding rays to step into genuinely
        /// open walkable space instead of bouncing into walls, alternating movement skill and
        /// direct walk / backtrack so a blocked movement skill never loops forever.
        /// </summary>
        private void EscapeProbe(GameController gc, Vector2 playerGrid)
        {
            var waypoint = CurrentNavPath[CurrentWaypointIndex];
            var dirToWaypoint = waypoint.Position - playerGrid;
            if (dirToWaypoint.Length() > 0)
                dirToWaypoint = Vector2.Normalize(dirToWaypoint);

            // On repeated odd attempts (>= 5), try backtracking to a known-good position first
            if (_stuckAtSameSpotCount >= 5 && (_stuckAtSameSpotCount & 1) == 1 && TryBacktrack(gc, playerGrid))
                return;

            // Escalating probe distances based on how many times stuck at same spot
            float probeDistance = _stuckAtSameSpotCount switch
            {
                <= 1 => 18f,
                2 => 30f,
                3 => 45f,
                _ => 60f,
            };

            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
            var nudgeTarget = PickBestEscapeTarget(pfGrid, playerGrid, dirToWaypoint, probeDistance, _stuckAtSameSpotCount + _totalStuckRecoveries);
            var screenPos = GridToScreen(gc, nudgeTarget);
            var windowRect = gc.Window.GetWindowRectangle();
            bool inTown = gc.Area?.CurrentArea?.IsTown == true;

            // Only use movement skill on even stuck attempts (2, 4, 6) — odd attempts and 7+ ALWAYS
            // fall through to ExecuteWalk so spamming a blocked movement skill can never trap the bot!
            bool allowEscapeSkill = !inTown && !WalkOnly &&
                _stuckAtSameSpotCount >= 2 && _stuckAtSameSpotCount <= 6 &&
                (_stuckAtSameSpotCount % 2 == 0) && BotInput.CanAct;

            if (allowEscapeSkill)
            {
                var escapeSkill = MovementSkills.FirstOrDefault(m =>
                    m.IsReady && (m.MinCastIntervalMs <= 0 || (DateTime.Now - m.LastUsedAt).TotalMilliseconds >= m.MinCastIntervalMs));
                if (escapeSkill != null)
                {
                    var safeClient = ClampWalkScreenPoint(screenPos, windowRect.Width, windowRect.Height);
                    var absPos = new Vector2(windowRect.X + safeClient.X, windowRect.Y + safeClient.Y);
                    if (BotInput.CursorPressKey(absPos, escapeSkill.Key))
                    {
                        escapeSkill.LastUsedAt = DateTime.Now;
                        _dashActive = true;
                        _dashStartTime = DateTime.Now;
                        LastRecoveryAction = $"Escape skill ({escapeSkill.Key}, {Vector2.Distance(playerGrid, nudgeTarget):F0}g, attempt #{_stuckAtSameSpotCount})";
                        return;
                    }
                }
            }

            ExecuteWalk(screenPos, windowRect);
            BotInput.RefreshMovementKey();
            LastRecoveryAction = $"Terrain escape ({Vector2.Distance(playerGrid, nudgeTarget):F0}g, attempt #{_stuckAtSameSpotCount})";
        }

        // ═══════════════════════════════════════════════════
        // Terrain queries — used by CombatSystem for position validation
        // ═══════════════════════════════════════════════════

        /// <summary>
        /// Check if a grid cell is walkable (pathfinding value >= 3).
        /// Returns false if terrain data is unavailable.
        /// </summary>
        public bool IsWalkable(GameController gc, int gx, int gy)
        {
            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;
            if (pfGrid == null) return false;
            return Pathfinding.IsWalkableCell(pfGrid, gx, gy);
        }

        /// <summary>
        /// Check walkable LOS between two grid positions using the pathfinding grid.
        /// Returns true if a straight walk is safe (no walls, no fringe cells).
        /// Returns true on degraded data (graceful fallback — assume open).
        /// </summary>
        public bool HasWalkableLOS(GameController gc, Vector2 gridA, Vector2 gridB)
        {
            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;
            if (pfGrid == null) return true;
            return Pathfinding.HasLineOfSight(pfGrid, gridA, gridB);
        }

        public bool HasTargetingLOS(GameController gc, Vector2 gridA, Vector2 gridB)
        {
            var tgtGrid = gc.IngameState.Data.RawTerrainTargetingData;
            if (tgtGrid == null) return true; // graceful degradation
            return Pathfinding.HasTargetingLOS(tgtGrid,
                (int)gridA.X, (int)gridA.Y, (int)gridB.X, (int)gridB.Y);
        }

        /// <summary>
        /// Find the nearest walkable cell to a grid position within searchRadius.
        /// Returns null if nothing walkable found or terrain data unavailable.
        /// </summary>
        public Vector2? FindNearestWalkable(GameController gc, Vector2 gridPos, int searchRadius = 10)
        {
            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;
            if (pfGrid == null) return null;
            var result = Pathfinding.FindNearestWalkableCell(pfGrid, (int)gridPos.X, (int)gridPos.Y, searchRadius);
            if (result == null) return null;
            return new Vector2(result.Value.x, result.Value.y);
        }

        /// <summary>
        /// Find the nearest walkable cell that also has targeting LOS to a target grid position.
        /// Used by CombatSystem to find valid attack positions.
        /// </summary>
        public Vector2? FindWalkableWithLOS(GameController gc, Vector2 gridPos, Vector2 losTarget, int searchRadius = 10)
        {
            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;
            var tgtGrid = gc.IngameState.Data.RawTerrainTargetingData;
            if (pfGrid == null) return null;

            int gx = (int)gridPos.X, gy = (int)gridPos.Y;
            int tx = (int)losTarget.X, ty = (int)losTarget.Y;

            // Check the position itself first
            if (Pathfinding.IsWalkableCell(pfGrid, gx, gy) &&
                (tgtGrid == null || Pathfinding.HasTargetingLOS(tgtGrid, gx, gy, tx, ty)))
                return gridPos;

            // Search expanding rings
            float bestDist = float.MaxValue;
            Vector2? best = null;
            for (int r = 1; r <= searchRadius; r++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                        int cx = gx + dx, cy = gy + dy;
                        if (!Pathfinding.IsWalkableCell(pfGrid, cx, cy)) continue;
                        if (tgtGrid != null && !Pathfinding.HasTargetingLOS(tgtGrid, cx, cy, tx, ty)) continue;
                        float dist = dx * dx + dy * dy;
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            best = new Vector2(cx, cy);
                        }
                    }
                }
                if (best.HasValue) return best; // found on this ring, closest possible
            }
            return best;
        }

        public bool NavigateToTile(GameController gc, TileMap tileMap, string searchString)
        {
            var playerGridPos = gc.Player.GridPosNum;
            var tileGridPos = tileMap.FindTilePosition(searchString, playerGridPos);
            if (tileGridPos == null)
                return false;

            return NavigateTo(gc, tileGridPos.Value, maxNodes: 500000);
        }

        /// <summary>
        /// Temporarily pause navigation — path is preserved but Tick does nothing.
        /// Used by combat to take over movement without losing the nav path.
        /// </summary>
        public void Pause()
        {
            if (IsNavigating)
            {
                IsPaused = true;
                BotInput.StopMovement(); // Release movement key while paused
            }
        }

        /// <summary>
        /// Resume paused navigation. Resets stuck timer to avoid false stuck detection.
        /// </summary>
        public void Resume(GameController gc)
        {
            if (IsPaused)
            {
                IsPaused = false;
                // Reset stuck timer — we moved during combat
                _lastPosition = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                _stuckTimer = 0;
                _stuckRecoveryCount = 0;
            }
        }

        /// <summary>
        /// Clears active pathfinding state WITHOUT releasing held movement input.
        /// Used when CombatSystem already issued a direct ExecuteMove (e.g. Ranged backward kite)
        /// so BotCore._navigation.Tick() does not overwrite the retreat on the same frame!
        /// </summary>
        public void ClearPath()
        {
            IsNavigating = false;
            IsPaused = false;
            CurrentNavPath.Clear();
            CurrentWaypointIndex = 0;
            Destination = null;
            BlinkCount = 0;
            _blinkPending = false;
            _dashActive = false;
            _blinkDirection = Vector2.Zero;
            _blinkWallMidpoint = Vector2.Zero;
            _stuckRecoveryCount = 0;
            _totalStuckRecoveries = 0;
            LastRecoveryAction = "";
            _positionHistoryCount = 0;
            _positionHistoryIndex = 0;
            _stuckAtSameSpotCount = 0;
            _bestDistToWaypoint = float.MaxValue;
            _noProgressTimer = 0;
        }

        public void Stop(GameController? gc)
        {
            ClearPath();
            BotInput.StopMovement();
        }

        /// <summary>
        /// Direct movement toward a grid position — no pathfinding, no waypoints.
        /// Use when LOS is clear and the caller is managing movement each tick.
        /// Clears any active navigation. Returns false if BotInput gate is blocked.
        /// </summary>
        public bool MoveToward(GameController gc, Vector2 gridTarget)
        {
            // Clear any active path — caller is driving movement directly
            if (IsNavigating)
            {
                IsNavigating = false;
                IsPaused = false;
                CurrentNavPath.Clear();
                CurrentWaypointIndex = 0;
                Destination = null;
                BlinkCount = 0;
                _blinkPending = false;
                _dashActive = false;
            }

            // Don't send input while mid-dash animation (checked via live Actor progress)
            if (_dashActive)
            {
                if (!IsPlayerInDashAnimation(gc, (DateTime.Now - _dashStartTime).TotalMilliseconds))
                    _dashActive = false;
                else
                    return false;
            }

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var windowRect = gc.Window.GetWindowRectangle();
            var now = DateTime.Now;

            // Lightweight stuck detection for direct MoveToward (prevents permanently snagging on rock corners)
            if (_moveTowardProgressAt == DateTime.MinValue || Vector2.Distance(playerGrid, _moveTowardLastPos) >= 0.6f)
            {
                _moveTowardLastPos = playerGrid;
                _moveTowardProgressAt = now;
            }
            else if ((now - _moveTowardProgressAt).TotalMilliseconds >= 750 && now >= _moveTowardSidestepUntil)
            {
                _moveTowardSidestepSign = -_moveTowardSidestepSign;
                _moveTowardSidestepUntil = now.AddMilliseconds(420);
                _moveTowardProgressAt = now;
            }

            var effectiveTarget = gridTarget;
            if (now < _moveTowardSidestepUntil)
            {
                var toGoal = gridTarget - playerGrid;
                if (toGoal.LengthSquared() > 1f)
                {
                    var dir = Vector2.Normalize(toGoal);
                    float ang = _moveTowardSidestepSign * 1.22f; // ±70° around obstacle corner
                    float c = MathF.Cos(ang), s = MathF.Sin(ang);
                    var side = new Vector2(dir.X * c - dir.Y * s, dir.X * s + dir.Y * c);
                    effectiveTarget = playerGrid + side * 16f;
                }
            }

            // Try movement skills for speed if distance is long enough (needs action gate)
            if (!WalkOnly && !SuppressDashForSpeed && BotInput.CanAct && TryDirectDash(gc, playerGrid, effectiveTarget, windowRect))
                return true;

            // Continuous movement doesn't need the action gate
            var screenPos = GridToScreen(gc, effectiveTarget);
            ExecuteWalk(screenPos, windowRect);
            return true;
        }

        /// <summary>
        /// Try to use a movement skill for direct LOS movement (no path waypoints).
        /// Uses fast DashPressKey (no center-snap SuspendMovement) and stepped distance fallback.
        /// </summary>
        private bool TryDirectDash(GameController gc, Vector2 playerGrid, Vector2 gridTarget,
            SharpDX.RectangleF windowRect)
        {
            if (DashMinDistance <= 0)
                return false;

            var dist = Vector2.Distance(playerGrid, gridTarget);
            if (dist < DashMinDistance)
                return false;
            if (windowRect.Width < 100f || windowRect.Height < 100f)
                return false;

            bool hasZeroCooldownSpeedSkill = MovementSkills.Any(m =>
                !m.CanCrossTerrain && SafeSkillHelper.Cooldown(m.ActorSkill) <= 0.05f);

            // Prefer zero-cooldown Whirling Blades over cooldown Flame Dash
            MovementSkillInfo? dashSkill = null;
            foreach (var ms in MovementSkills)
            {
                if (!ms.IsReady)
                    continue;
                bool hasCooldown = SafeSkillHelper.Cooldown(ms.ActorSkill) > 0.05f;
                if (hasZeroCooldownSpeedSkill && ms.CanCrossTerrain && hasCooldown)
                    continue;

                int minRetryMs = Math.Max(ms.MinCastIntervalMs, hasCooldown ? 900 : 160);
                if ((DateTime.Now - ms.LastUsedAt).TotalMilliseconds < minRetryMs)
                    continue;
                if (ReserveInstantBlinkForCombat &&
                    SafeSkillHelper.IsInstant(ms.ActorSkill) &&
                    hasCooldown)
                    continue;

                if (dashSkill == null || (!hasCooldown && SafeSkillHelper.Cooldown(dashSkill.ActorSkill) > 0.05f) ||
                    (dashSkill.CanCrossTerrain && !ms.CanCrossTerrain))
                    dashSkill = ms;

                if (!ms.CanCrossTerrain && !hasCooldown)
                    break;
            }
            if (dashSkill == null)
                return false;

            // Aim along travel direction with stepped walkable fallback (34g -> 24g -> 16g)
            var travelDir = Vector2.Normalize(gridTarget - playerGrid);
            ReadOnlySpan<float> stepDists = stackalloc float[] { 34f, 24f, 16f };
            Vector2? chosenAim = null;
            float maxAim = MathF.Min(dist, 34f);
            float lastTried = -1f;
            for (int si = 0; si < stepDists.Length; si++)
            {
                float d = MathF.Min(maxAim, stepDists[si]);
                if (d < DashMinDistance && si > 0) continue;
                if (MathF.Abs(d - lastTried) < 1f) continue;
                lastTried = d;

                var candidate = playerGrid + travelDir * d;
                if (!IsWalkable(gc, (int)candidate.X, (int)candidate.Y))
                    continue;
                if (DashLandingValidator != null && !DashLandingValidator(candidate))
                    continue;
                chosenAim = candidate;
                break;
            }
            if (!chosenAim.HasValue)
                return false;

            var safeAimScreen = ClampWalkScreenPoint(GridToScreen(gc, chosenAim.Value), windowRect.Width, windowRect.Height);
            var absPos = new Vector2(windowRect.X + safeAimScreen.X, windowRect.Y + safeAimScreen.Y);
            bool isInstantDash = SafeSkillHelper.IsInstant(dashSkill.ActorSkill);
            if (!BotInput.DashPressKey(absPos, dashSkill.Key, instantSkill: isInstantDash))
                return false;

            RecordDashCast(dashSkill);
            dashSkill.LastUsedAt = DateTime.Now;
            _lastDashSkillId = dashSkill.ActorSkill?.Id ?? 0;
            _dashActive = !isInstantDash;
            _dashStartTime = DateTime.Now;
            return true;
        }

        /// <summary>
        /// Update the destination of an active navigation for a moving target.
        /// All positions in grid coordinates.
        /// </summary>
        public bool UpdateDestination(GameController gc, Vector2 gridTarget, float driftThreshold = 14f)
        {
            if (!IsNavigating || CurrentNavPath.Count == 0)
                return false;

            var currentDest = Destination ?? Vector2.Zero;
            if (Vector2.Distance(currentDest, gridTarget) < driftThreshold)
                return false;

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;

            if (pfGrid == null || pfGrid.Length == 0)
                return false;

            if (Pathfinding.HasLineOfSight(pfGrid, playerGrid, gridTarget))
            {
                // LOS clear — truncate path at current waypoint, append direct waypoint
                var truncated = new List<NavWaypoint>();

                if (CurrentWaypointIndex < CurrentNavPath.Count)
                    truncated.Add(CurrentNavPath[CurrentWaypointIndex]);

                truncated.Add(new NavWaypoint(gridTarget, WaypointAction.Walk));

                CurrentNavPath = truncated;
                CurrentWaypointIndex = 0;
                Destination = gridTarget;
                BlinkCount = 0;
                return true;
            }

            // No LOS — full repath
            return NavigateTo(gc, gridTarget);
        }
    }
}
