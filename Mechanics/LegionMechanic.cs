using System.Numerics;
using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using AutoExile.Systems;
using Pathfinding = AutoExile.Systems.Pathfinding;

namespace AutoExile.Mechanics
{
    public enum LegionPhase
    {
        Idle,
        NavigateToMonolith,
        ClickMonolith,
        BreakStasis,
        FightReleased,
        OpenChests,
        Looting,
        Complete,
        Abandoned,
        Failed,
    }

    /// <summary>
    /// Legion (Timeless Monolith) encounter mechanic handler.
    ///
    /// Lifecycle (supports multiple monoliths per map via IsRepeatable=true):
    ///   Detect LegionInitiator → Clear nearby threats & navigate → Click Monolith →
    ///   BreakStasis (~15s: prioritize Generals, War Hoards, Rares/Rewarded Legion mobs at safe range) →
    ///   FightReleased (kill all released Legion enemies & Generals while kiting) →
    ///   OpenChests (click War Hoards / Legion chests) → Loot (splinters, emblems, currency, maps) → Complete.
    /// </summary>
    public class LegionMechanic : IMapMechanic
    {
        public string Name => "Legion";
        public string Status { get; private set; } = "";
        public Vector2? AnchorGridPos { get; private set; }
        public bool IsEncounterActive => _phase is LegionPhase.BreakStasis or LegionPhase.FightReleased;
        public bool IsComplete => _phase is LegionPhase.Complete or LegionPhase.Abandoned or LegionPhase.Failed;
        public bool IsRepeatable => true;

        private LegionPhase _phase = LegionPhase.Idle;
        private DateTime _phaseStartTime = DateTime.MinValue;
        private DateTime _encounterStartTime = DateTime.MinValue;
        private DateTime _stasisStartedAt = DateTime.MinValue;

        private uint _lastAreaHash;
        private readonly HashSet<long> _completedMonolithIds = new();
        private readonly List<Vector2> _completedMonolithPositions = new();
        private readonly Dictionary<uint, Vector2> _rememberedMonoliths = new();
        private Dictionary<uint, Vector2> _leftAreaIconGrids = new();
        private readonly Dictionary<uint, Vector2> _currentAreaIconGrids = new();

        public int RememberedMonolithCount => _rememberedMonoliths.Count;
        public bool IsPostCombatPhase => _phase == LegionPhase.OpenChests || _phase == LegionPhase.Looting;

        private Entity? _monolith;
        private long _monolithId;
        private Vector2 _monolithGridPos;

        private DateTime _lastClickTime = DateTime.MinValue;
        private DateTime _lastNavIssuedAt = DateTime.MinValue;
        private DateTime _lastCombatTime = DateTime.MinValue;
        private DateTime _lastLootScan = DateTime.MinValue;
        private DateTime _lootStartTime = DateTime.MinValue;
        private int _clickAttempts;
        private long _pendingLootEntityId;
        private long _pendingChestEntityId;
        private int _stasisSectorIdx;
        private DateTime _stasisSectorStart = DateTime.MinValue;
        private DateTime _stasisFillerShotStart = DateTime.MinValue;
        private DateTime _lastSuccessfulLootAt = DateTime.MinValue;
        private bool _checkedOppositeFlank;
        private Vector2 _flankCheckTarget;

        private readonly HashSet<long> _openedChestIds = new();
        private readonly Dictionary<long, int> _chestAttempts = new();

        private const float ClickCooldownMs = 350f;
        private const float LegionArenaRadius = 195f;
        private const float StasisBreakSearchRadius = 180f;
        private const double MaxTotalEncounterSeconds = 150.0;

        public bool Detect(BotContext ctx)
        {
            if (_phase != LegionPhase.Idle) return true;

            var gc = ctx.Game;
            if (gc?.Player == null || gc.Area?.CurrentArea == null) return false;
            if (gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown) return false;

            SyncAreaHash(gc);

            var playerGrid = gc.Player.GridPosNum;
            Entity? best = null;
            float bestDist = float.MaxValue;

            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (!IsLegionMonolithEntity(entity)) continue;
                if (!entity.IsTargetable) continue;
                if (_completedMonolithIds.Contains(entity.Id)) continue;
                if (IsNearCompletedMonolith(entity.GridPosNum)) continue;

                float dist = Vector2.Distance(playerGrid, entity.GridPosNum);
                if (dist > Pathfinding.NetworkBubbleRadius) continue;

                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = entity;
                }
            }

            if (best == null) return false;

            _monolith = best;
            _monolithId = best.Id;
            _monolithGridPos = best.GridPosNum;
            AnchorGridPos = _monolithGridPos;
            _clickAttempts = 0;
            _pendingLootEntityId = 0;
            _pendingChestEntityId = 0;
            _encounterStartTime = DateTime.Now;
            _openedChestIds.Clear();
            _chestAttempts.Clear();
            SetPhase(LegionPhase.NavigateToMonolith);

            ctx.Log($"[Legion] Detected Timeless Monolith id={_monolithId} at ({_monolithGridPos.X:F0},{_monolithGridPos.Y:F0}), dist={bestDist:F0}g");
            return true;
        }

        public MechanicResult Tick(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Player == null) return MechanicResult.InProgress;

            SyncAreaHash(gc);

            // Global hard safety cap across all Legion phases — never allow an infinite stall
            if (_phase != LegionPhase.Idle && !IsComplete &&
                _encounterStartTime != DateTime.MinValue &&
                (DateTime.Now - _encounterStartTime).TotalSeconds >= MaxTotalEncounterSeconds)
            {
                if (ctx.Interaction.IsBusy)
                    ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                _pendingLootEntityId = 0;
                _pendingChestEntityId = 0;
                MarkMonolithDone();
                SetPhase(LegionPhase.Complete);
                ctx.Log($"[Legion] Encounter safety cap reached ({MaxTotalEncounterSeconds:F0}s) in phase {_phase} — forcing completion");
                Status = "Legion timeout — completed";
                return MechanicResult.Complete;
            }

            var playerPos = gc.Player.GridPosNum;
            var settings = ctx.Settings.Mechanics.Legion;

            // Keep combat alive during non-loot phases (never walk blindly into packs on Ranged builds)
            bool isRanged = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;

            switch (_phase)
            {
                case LegionPhase.NavigateToMonolith:
                {
                    if ((DateTime.Now - _phaseStartTime).TotalSeconds > 45.0)
                    {
                        MarkMonolithDone();
                        SetPhase(LegionPhase.Abandoned);
                        Status = "Legion monolith unreachable — skipping";
                        return MechanicResult.Abandoned;
                    }

                    RefreshMonolithRef(gc);
                    float dist = Vector2.Distance(playerPos, _monolithGridPos);
                    // Only treat monolith as already-activated if we actually see it untargetable,
                    // OR we are right beside it (<= 65g) and its entity disappeared.
                    // Never falsely enter BreakStasis just because kiting took us >150g out of entity bubble!
                    bool confirmedActivated =
                        (_monolith != null && _monolith.IsValid && !_monolith.IsTargetable) ||
                        (_monolith == null && dist <= 65f);
                    if (confirmedActivated)
                    {
                        EnterBreakStasis();
                        ctx.Log($"[Legion] Monolith already triggered at ({_monolithGridPos.X:F0},{_monolithGridPos.Y:F0}) — breaking stasis!");
                        Status = "Legion already triggered — breaking stasis!";
                        return MechanicResult.InProgress;
                    }

                    if (dist <= ctx.Settings.InteractRadius.Value + 8f && _monolith != null && _monolith.IsValid)
                    {
                        ctx.Combat.ForceReleaseChannel();
                        ctx.Navigation.Stop(gc);
                        SetPhase(LegionPhase.ClickMonolith);
                        Status = "Activating Legion monolith...";
                        return MechanicResult.InProgress;
                    }

                    ctx.Combat.SuppressTargetedSkills = false;
                    ctx.Combat.SuppressPositioning = false;
                    ctx.Combat.Tick(ctx);

                    // Clear only close/dense threats near player so we don't stall 20+ seconds on a single mob 100g away
                    float bestTargetDist = ctx.Combat.BestTarget != null
                        ? Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum)
                        : float.MaxValue;
                    bool immediateThreat = ctx.Combat.InCombat && ctx.Combat.BestTarget != null &&
                        (bestTargetDist <= 52f ||
                         (ctx.Combat.NearbyMonsterCount >= 3 && bestTargetDist <= 75f && ctx.Combat.BestTargetHasLOS) ||
                         ctx.Combat.EffectiveHpPercent < 0.78f);

                    if (immediateThreat)
                    {
                        if (isRanged && ctx.Navigation.IsNavigating)
                        {
                            if (ctx.Combat.WantsToMove)
                                ctx.Navigation.ClearPath();
                            else
                                ctx.Navigation.Stop(gc);
                        }
                        if (ctx.Combat.NearestMonsterPos.HasValue &&
                            Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value) <= 22f)
                        {
                            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                        }
                        Status = $"Clearing around Legion monolith ({ctx.Combat.NearbyMonsterCount} mobs)";
                        return MechanicResult.InProgress;
                    }

                    // Release hold-to-shoot channel (R) so BotCore's Navigation.Tick actually moves us toward monolith!
                    ctx.Combat.ForceReleaseChannel();
                    if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 750)
                    {
                        ctx.Navigation.SuppressDashForSpeed = isRanged;
                        ctx.Navigation.NavigateTo(gc, _monolithGridPos);
                        _lastNavIssuedAt = DateTime.Now;
                    }
                    Status = $"Approaching Legion monolith ({dist:F0}g)";
                    return MechanicResult.InProgress;
                }

                case LegionPhase.ClickMonolith:
                {
                    RefreshMonolithRef(gc);
                    if (_monolith == null || !_monolith.IsValid || !_monolith.IsTargetable)
                    {
                        EnterBreakStasis();
                        ctx.Log($"[Legion] Monolith activated at ({_monolithGridPos.X:F0},{_monolithGridPos.Y:F0}) — breaking stasis!");
                        Status = "Legion activated — breaking stasis!";
                        return MechanicResult.InProgress;
                    }

                    if (_clickAttempts >= 8 || (DateTime.Now - _phaseStartTime).TotalSeconds > 10.0)
                    {
                        MarkMonolithDone();
                        SetPhase(LegionPhase.Failed);
                        Status = "Failed to click Legion monolith";
                        return MechanicResult.Failed;
                    }

                    // If a dodge or kite pushed us far from the monolith, walk back into interact range first
                    if (Vector2.Distance(playerPos, _monolithGridPos) > ctx.Settings.InteractRadius.Value + 18f)
                    {
                        SetPhase(LegionPhase.NavigateToMonolith);
                        Status = "Re-approaching Legion monolith...";
                        return MechanicResult.InProgress;
                    }

                    // Keep flasks up, release channel & suppress targeted skills so cursor clicks cleanly on monolith
                    ctx.Combat.ForceReleaseChannel();
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);

                    if ((DateTime.Now - _lastClickTime).TotalMilliseconds >= ClickCooldownMs && BotInput.CanAct)
                    {
                        ctx.Navigation.Stop(gc);
                        BotInput.StopMovement();
                        if (BotInput.ClickEntity(gc, _monolith))
                        {
                            _clickAttempts++;
                            _lastClickTime = DateTime.Now;
                        }
                    }
                    Status = $"Clicking Legion monolith ({_clickAttempts}/8)";
                    return MechanicResult.InProgress;
                }

                case LegionPhase.BreakStasis:
                {
                    double stasisElapsed = (DateTime.Now - _stasisStartedAt).TotalSeconds;
                    double stasisLimit = Math.Clamp(settings.StasisDurationSeconds.Value, 8f, 25f);

                    // Real-time stasis-end detection: if Legion monsters start moving or attacking early
                    // (after >= 7.5s so an adjacent x6 Legion's live mobs don't falsely cut stasis short),
                    // immediately transition to FightReleased so ranged kiting kicks in before melee ambush!
                    int awakeLegionCount = stasisElapsed >= 7.5
                        ? CountAwakeLegionMonsters(gc, _monolithGridPos, 120f)
                        : 0;

                    if (stasisElapsed >= stasisLimit || awakeLegionCount >= 2)
                    {
                        _lastCombatTime = DateTime.Now;
                        _checkedOppositeFlank = false;
                        _flankCheckTarget = Vector2.Zero;
                        ctx.Combat.IgnoreBrokenLegionStasis = false;
                        ctx.Combat.PriorityTargetOverride = null;
                        SetPhase(LegionPhase.FightReleased);
                        if (awakeLegionCount >= 2 && stasisElapsed < stasisLimit)
                            ctx.Log($"[Legion] Army awakened early ({stasisElapsed:F1}s, {awakeLegionCount} active) — switching to FightReleased!");
                        else
                            ctx.Log($"[Legion] Stasis timer elapsed ({stasisElapsed:F1}s) — fighting released Legion army");
                        Status = "Legion released — fighting!";
                        return MechanicResult.InProgress;
                    }

                    // Pick highest-value UNBROKEN stasis target: Generals > War Hoards > Reward Icons > Rares > others
                    var (stasisTarget, targetIsHighValue) = FindBestLegionTarget(
                        gc, playerPos, _monolithGridPos, StasisBreakSearchRadius, stasisMode: true);

                    var tgtGrid = gc.IngameState?.Data?.RawTerrainTargetingData;
                    float maxRange = isRanged ? Math.Max(52f, ctx.Settings.Build.FightRange.Value * 1.15f) : 24f;
                    float targetDist = stasisTarget != null ? Vector2.Distance(playerPos, stasisTarget.GridPosNum) : float.MaxValue;
                    bool hasLos = stasisTarget != null && (tgtGrid == null || Pathfinding.HasTargetingLOS(
                        tgtGrid, (int)playerPos.X, (int)playerPos.Y, (int)stasisTarget.GridPosNum.X, (int)stasisTarget.GridPosNum.Y));

                    // If we only see low-value white/magic mobs nearby and haven't finished sweeping the 4 flanks,
                    // fire a quick 0.65s burst to pop the cluster, then immediately sweep to the next sector to find
                    // Generals, War Hoards, and reward sergeants across BOTH armies!
                    bool shouldSweepForHighValue = false;
                    if (stasisTarget != null && !targetIsHighValue && _stasisSectorIdx < 4)
                    {
                        if (_stasisFillerShotStart == DateTime.MinValue)
                            _stasisFillerShotStart = DateTime.Now;
                        else if ((DateTime.Now - _stasisFillerShotStart).TotalSeconds >= 0.65)
                            shouldSweepForHighValue = true;
                    }
                    else
                    {
                        _stasisFillerShotStart = DateTime.MinValue;
                    }

                    bool canShootTargetNow = stasisTarget != null && !shouldSweepForHighValue && targetDist <= maxRange && hasLos;

                    // CRITICAL FOR RANGED CHANNEL BUILDS (e.g. EleHit hold-R):
                    // 1) Never suppress kiting when LIVE hostile monsters (non-Legion OR already-awakened Legion!)
                    //    are chewing on us during BreakStasis, OR during the final 2.5s before release!
                    // 2) NEVER re-enable SuppressDashForSpeed = false for ranged builds.
                    bool liveCloseThreatDuringStasis = false;
                    if (isRanged)
                    {
                        if (stasisLimit - stasisElapsed <= 2.5)
                        {
                            liveCloseThreatDuringStasis = true;
                        }
                        else
                        {
                            foreach (var m in gc.EntityListWrapper.OnlyValidEntities)
                            {
                                if (m == null || !m.IsValid || m.Type != ExileCore.Shared.Enums.EntityType.Monster) continue;
                                if (!m.IsAlive || !m.IsHostile || !m.IsTargetable) continue;
                                bool isLegionMob = (m.Path ?? "").Contains("Legion", StringComparison.OrdinalIgnoreCase);
                                if (isLegionMob && !IsLegionMonsterAwake(m)) continue;
                                if (Vector2.Distance(playerPos, m.GridPosNum) <= 38f)
                                {
                                    liveCloseThreatDuringStasis = true;
                                    break;
                                }
                            }
                        }
                    }

                    var prevAnchorS = ctx.Combat.Profile.LeashAnchor;
                    var prevRadiusS = ctx.Combat.Profile.LeashRadius;
                    ctx.Combat.Profile.LeashAnchor = liveCloseThreatDuringStasis ? null : _monolithGridPos;
                    ctx.Combat.Profile.LeashRadius = liveCloseThreatDuringStasis ? 0f : StasisBreakSearchRadius;
                    ctx.Combat.IgnoreBrokenLegionStasis = true;
                    ctx.Combat.PriorityTargetOverride = (canShootTargetNow && !liveCloseThreatDuringStasis) ? stasisTarget : null;
                    ctx.Combat.SuppressTargetedSkills = !canShootTargetNow && !liveCloseThreatDuringStasis;
                    ctx.Combat.SuppressPositioning = !liveCloseThreatDuringStasis;
                    try
                    {
                        if (!canShootTargetNow && !liveCloseThreatDuringStasis)
                            ctx.Combat.ForceReleaseChannel();
                        ctx.Combat.Tick(ctx);
                    }
                    finally
                    {
                        ctx.Combat.Profile.LeashAnchor = prevAnchorS;
                        ctx.Combat.Profile.LeashRadius = prevRadiusS;
                        ctx.Combat.IgnoreBrokenLegionStasis = false;
                        ctx.Combat.PriorityTargetOverride = null;
                        ctx.Combat.SuppressTargetedSkills = false;
                        ctx.Combat.SuppressPositioning = false;
                    }

                    if (liveCloseThreatDuringStasis && ctx.Combat.WantsToMove)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.ClearPath();
                        Status = $"[Legion Stasis {stasisLimit - stasisElapsed:F0}s] Kiting live threat";
                    }
                    else if (canShootTargetNow && stasisTarget != null)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        Status = $"[Legion Stasis {stasisLimit - stasisElapsed:F0}s] Breaking {stasisTarget.RenderName} ({targetDist:F0}g)";
                    }
                    else if (stasisTarget != null && !shouldSweepForHighValue)
                    {
                        ctx.Combat.ForceReleaseChannel();
                        if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 550)
                        {
                            ctx.Navigation.SuppressDashForSpeed = isRanged;
                            ctx.Navigation.NavigateTo(gc, stasisTarget.GridPosNum);
                            _lastNavIssuedAt = DateTime.Now;
                        }
                        Status = $"[Legion Stasis {stasisLimit - stasisElapsed:F0}s] Rushing {stasisTarget.RenderName} ({targetDist:F0}g)";
                    }
                    else
                    {
                        // Visit 4 diagonal sectors around the monolith at 52g radius (for ranged builds with
                        // ~68g bow range this covers ~120g across BOTH armies without wandering into unrevealed
                        // map packs far away from the monolith!).
                        ReadOnlySpan<Vector2> sectorDirs = stackalloc Vector2[]
                        {
                            new(0.71f, 0.71f),
                            new(-0.71f, -0.71f),
                            new(-0.71f, 0.71f),
                            new(0.71f, -0.71f),
                        };
                        if (_stasisSectorStart == DateTime.MinValue)
                            _stasisSectorStart = DateTime.Now;
                        float flankRadius = isRanged ? 52f : 78f;
                        var dir = sectorDirs[_stasisSectorIdx % sectorDirs.Length];
                        var rawSector = _monolithGridPos + dir * flankRadius;
                        var sectorPos = ctx.Exploration.SnapToActiveBlob(rawSector, 40f) ?? _monolithGridPos;
                        float distSector = Vector2.Distance(playerPos, sectorPos);
                        if (distSector <= 22f || (DateTime.Now - _stasisSectorStart).TotalSeconds >= 2.0)
                        {
                            _stasisSectorIdx++;
                            _stasisSectorStart = DateTime.Now;
                            _stasisFillerShotStart = DateTime.MinValue;
                            dir = sectorDirs[_stasisSectorIdx % sectorDirs.Length];
                            sectorPos = ctx.Exploration.SnapToActiveBlob(_monolithGridPos + dir * flankRadius, 40f) ?? _monolithGridPos;
                        }
                        ctx.Combat.ForceReleaseChannel();
                        if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 650)
                        {
                            ctx.Navigation.SuppressDashForSpeed = isRanged;
                            ctx.Navigation.NavigateTo(gc, sectorPos);
                            _lastNavIssuedAt = DateTime.Now;
                        }
                        Status = $"[Legion Stasis {stasisLimit - stasisElapsed:F0}s] Sweeping flank {(_stasisSectorIdx % 4) + 1}/4 ({distSector:F0}g)";
                    }

                    return MechanicResult.InProgress;
                }

                case LegionPhase.FightReleased:
                {
                    double fightElapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;
                    var (enemy, _) = FindBestLegionTarget(gc, playerPos, _monolithGridPos, LegionArenaRadius, stasisMode: false, includeNonLegionNearby: true);

                    float maxRange = isRanged ? Math.Max(52f, ctx.Settings.Build.FightRange.Value * 1.15f) : 22f;
                    var tgtGrid = gc.IngameState?.Data?.RawTerrainTargetingData;
                    float enemyDist = enemy != null ? Vector2.Distance(playerPos, enemy.GridPosNum) : float.MaxValue;
                    bool hasLos = enemy != null && (tgtGrid == null || Pathfinding.HasTargetingLOS(
                        tgtGrid, (int)playerPos.X, (int)playerPos.Y, (int)enemy.GridPosNum.X, (int)enemy.GridPosNum.Y));

                    bool needToMoveForEnemy = enemy != null && (enemyDist > maxRange || !hasLos);
                    bool safeToSuppressShot = ctx.Combat.EffectiveHpPercent >= 0.72f && ctx.Combat.NearestWalkableThreatDist > 42f;
                    bool suppressForMove = needToMoveForEnemy && safeToSuppressShot;

                    var prevAnchorF = ctx.Combat.Profile.LeashAnchor;
                    var prevRadiusF = ctx.Combat.Profile.LeashRadius;
                    ctx.Combat.Profile.LeashAnchor = _monolithGridPos;
                    ctx.Combat.Profile.LeashRadius = LegionArenaRadius;
                    ctx.Combat.PriorityTargetOverride = enemy;
                    ctx.Combat.SuppressTargetedSkills = suppressForMove;
                    ctx.Combat.SuppressPositioning = false;
                    try
                    {
                        if (suppressForMove)
                            ctx.Combat.ForceReleaseChannel();
                        ctx.Combat.Tick(ctx);
                    }
                    finally
                    {
                        ctx.Combat.Profile.LeashAnchor = prevAnchorF;
                        ctx.Combat.Profile.LeashRadius = prevRadiusF;
                        ctx.Combat.PriorityTargetOverride = null;
                        ctx.Combat.SuppressTargetedSkills = false;
                    }

                    if (enemy != null || ctx.Combat.InCombat)
                    {
                        _lastCombatTime = DateTime.Now;
                        if (enemy != null)
                        {
                            if (enemyDist <= maxRange && hasLos)
                            {
                                if (ctx.Navigation.IsNavigating && !ctx.Combat.WantsToMove)
                                    ctx.Navigation.Stop(gc);
                            }
                            else if (!ctx.Combat.WantsToMove)
                            {
                                if (safeToSuppressShot)
                                    ctx.Combat.ForceReleaseChannel();
                                if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 650)
                                {
                                    ctx.Navigation.SuppressDashForSpeed = isRanged;
                                    ctx.Navigation.NavigateTo(gc, enemy.GridPosNum);
                                    _lastNavIssuedAt = DateTime.Now;
                                }
                            }
                        }
                        Status = $"[Legion Fight] Clearing released army ({ctx.Combat.NearbyMonsterCount} nearby)";
                    }
                    else
                    {
                        // Before declaring Legion cleared, sweep across the monolith to the opposite flank once
                        // so enemies/Generals released on the far side (120-180g away) are never left alive!
                        if (!_checkedOppositeFlank && fightElapsed < 45.0)
                        {
                            if (_flankCheckTarget == Vector2.Zero)
                            {
                                var toCenter = _monolithGridPos - playerPos;
                                var dirOpp = toCenter.Length() > 10f
                                    ? Vector2.Normalize(toCenter)
                                    : new Vector2(1f, 0f);
                                var rawOpp = _monolithGridPos + dirOpp * 75f;
                                _flankCheckTarget = ctx.Exploration.SnapToActiveBlob(rawOpp, 45f) ?? _monolithGridPos;
                            }

                            float distFlank = Vector2.Distance(playerPos, _flankCheckTarget);
                            if (distFlank <= 26f || (DateTime.Now - _lastCombatTime).TotalSeconds >= 5.5)
                            {
                                _checkedOppositeFlank = true;
                                _lastCombatTime = DateTime.Now;
                            }
                            else
                            {
                                ctx.Combat.ForceReleaseChannel();
                                if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 750)
                                {
                                    ctx.Navigation.SuppressDashForSpeed = false;
                                    ctx.Navigation.NavigateTo(gc, _flankCheckTarget);
                                    _lastNavIssuedAt = DateTime.Now;
                                }
                                Status = $"[Legion Fight] Checking opposite flank ({distFlank:F0}g)";
                                return MechanicResult.InProgress;
                            }
                        }

                        double quietSec = (DateTime.Now - _lastCombatTime).TotalSeconds;
                        if (quietSec >= 1.6 || fightElapsed >= 55.0)
                        {
                            ctx.Navigation.SuppressDashForSpeed = false;
                            ctx.Navigation.Stop(gc);
                            SetPhase(LegionPhase.OpenChests);
                            Status = "Legion cleared — checking chests & War Hoards";
                            return MechanicResult.InProgress;
                        }
                        Status = $"[Legion Fight] Verifying clear ({quietSec:F1}/1.6s)";
                    }

                    if (fightElapsed >= 65.0)
                    {
                        ctx.Navigation.SuppressDashForSpeed = false;
                        ctx.Navigation.Stop(gc);
                        SetPhase(LegionPhase.OpenChests);
                    }
                    return MechanicResult.InProgress;
                }

                case LegionPhase.OpenChests:
                {
                    // Stay able to clear stray mobs while walking to chests; release channel when moving/clicking chests
                    bool chestBusy = ctx.Interaction.IsBusy;
                    bool immediateDanger = ctx.Combat.InCombat && (ctx.Combat.EffectiveHpPercent < 0.75f || ctx.Combat.NearestWalkableThreatDist <= 38f);
                    ctx.Combat.SuppressTargetedSkills = chestBusy && !immediateDanger;
                    ctx.Combat.SuppressPositioning = chestBusy && !immediateDanger;
                    if (chestBusy && !immediateDanger)
                        ctx.Combat.ForceReleaseChannel();
                    ctx.Combat.Tick(ctx);

                    if ((DateTime.Now - _phaseStartTime).TotalSeconds > 35.0)
                    {
                        if (ctx.Interaction.IsBusy)
                            ctx.Interaction.Cancel(gc);
                        _pendingChestEntityId = 0;
                        StartLootPhase(ctx, gc);
                        return MechanicResult.InProgress;
                    }

                    if (ctx.Interaction.IsBusy)
                    {
                        bool combatPaused = immediateDanger && (ctx.Combat.IsChanneling || ctx.Combat.WantsToMove);
                        var chestRes = ctx.Interaction.Tick(gc, combatPaused);
                        if (chestRes == InteractionResult.Succeeded)
                        {
                            if (_pendingChestEntityId != 0)
                            {
                                _openedChestIds.Add(_pendingChestEntityId);
                                ctx.Log($"[Legion] Opened chest id={_pendingChestEntityId} (total opened: {_openedChestIds.Count})");
                            }
                            _pendingChestEntityId = 0;
                        }
                        else if (chestRes == InteractionResult.Failed)
                        {
                            if (_pendingChestEntityId != 0)
                            {
                                int fails = _chestAttempts.GetValueOrDefault(_pendingChestEntityId) + 1;
                                _chestAttempts[_pendingChestEntityId] = fails;
                                if (fails >= 2)
                                {
                                    _openedChestIds.Add(_pendingChestEntityId);
                                    ctx.Log($"[Legion] Chest id={_pendingChestEntityId} failed #{fails} ({ctx.Interaction.LastFailReason}) — skipping");
                                }
                            }
                            _pendingChestEntityId = 0;
                        }
                        Status = "[Legion] Opening War Hoard / chest...";
                        return MechanicResult.InProgress;
                    }

                    var chest = FindNextLegionChest(gc, playerPos, _monolithGridPos);
                    if (chest == null)
                    {
                        StartLootPhase(ctx, gc);
                        return MechanicResult.InProgress;
                    }

                    // Delegate navigation + clicking directly to InteractionSystem (NEVER increment _chestAttempts per frame!)
                    ctx.Combat.ForceReleaseChannel();
                    ctx.Navigation.SuppressDashForSpeed = false;
                    float dist = Vector2.Distance(playerPos, chest.GridPosNum);
                    if (ctx.Interaction.InteractWithEntity(chest, ctx.Navigation))
                    {
                        _pendingChestEntityId = chest.Id;
                        ctx.Log($"[Legion] Targeting chest '{chest.RenderName ?? chest.Path}' (id={chest.Id}, dist={dist:F0}g)");
                    }
                    Status = $"[Legion] Opening chest ({dist:F0}g)";
                    return MechanicResult.InProgress;
                }

                case LegionPhase.Looting:
                {
                    float sweepSec = Math.Clamp(settings.LootSweepSeconds.Value, 1.5f, 10f);
                    double phaseElapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;

                    // ALWAYS enforce hard phase timeout FIRST (25s cap so a stuck label never stalls a fast Dunes map)
                    if (phaseElapsed >= 25.0)
                    {
                        if (ctx.Interaction.IsBusy)
                            ctx.Interaction.Cancel(gc);
                        ctx.Navigation.Stop(gc);
                        _pendingLootEntityId = 0;
                        MarkMonolithDone();
                        SetPhase(LegionPhase.Complete);
                        ctx.Log($"[Legion] Looting phase cap reached ({phaseElapsed:F1}s) — completing encounter at ({_monolithGridPos.X:F0},{_monolithGridPos.Y:F0})");
                        Status = "Legion complete!";
                        return MechanicResult.Complete;
                    }

                    bool lootDanger = ctx.Combat.InCombat && (ctx.Combat.EffectiveHpPercent < 0.75f || (ctx.Combat.NearbyMonsterCount >= 2 && ctx.Combat.NearestWalkableThreatDist <= 38f));
                    ctx.Combat.SuppressTargetedSkills = !lootDanger;
                    ctx.Combat.SuppressPositioning = !lootDanger;
                    if (!lootDanger)
                        ctx.Combat.ForceReleaseChannel();
                    ctx.Combat.Tick(ctx);

                    if (lootDanger)
                    {
                        if (ctx.Interaction.IsBusy)
                        {
                            ctx.Interaction.Cancel(gc);
                            _pendingLootEntityId = 0;
                        }
                        Status = "[Legion Loot] Defending against stray monsters";
                        return MechanicResult.InProgress;
                    }

                    // If label toggle (Z-Z) is running after a Legion loot explosion, let it finish
                    if (ctx.Loot.TogglePhase != LootSystem.LabelTogglePhase.Idle)
                    {
                        ctx.Loot.TickLabelToggle(gc);
                        Status = $"[Legion] Refreshing loot labels ({ctx.Loot.ToggleStatus})";
                        return MechanicResult.InProgress;
                    }

                    if (ctx.Interaction.IsBusy)
                    {
                        var iRes = ctx.Interaction.Tick(gc, combatPaused: false);
                        if (iRes == InteractionResult.Succeeded)
                        {
                            _lootStartTime = DateTime.Now;
                            _lastSuccessfulLootAt = DateTime.Now;
                            _pendingLootEntityId = 0;
                            ctx.Loot.Scan(gc);
                            _lastLootScan = DateTime.Now;
                        }
                        else if (iRes == InteractionResult.Failed)
                        {
                            if (_pendingLootEntityId != 0)
                            {
                                ctx.Loot.MarkFailed(_pendingLootEntityId, ctx.Interaction.LastFailReason ?? "legion loot failed");
                                _pendingLootEntityId = 0;
                            }
                            ctx.Loot.Scan(gc);
                            _lastLootScan = DateTime.Now;
                        }
                        Status = $"[Legion] Picking up rewards... ({phaseElapsed:F0}/25s)";
                        return MechanicResult.InProgress;
                    }

                    if ((DateTime.Now - _lastLootScan).TotalMilliseconds >= 70)
                    {
                        ctx.Loot.Scan(gc);
                        _lastLootScan = DateTime.Now;
                    }

                    if (ctx.Loot.HasLootNearby)
                    {
                        ctx.Combat.ForceReleaseChannel();
                        var (_, cand) = ctx.Loot.PickupNext(ctx.Interaction, ctx.Navigation);
                        if (cand != null && ctx.Interaction.IsBusy)
                        {
                            _pendingLootEntityId = cand.Entity.Id;
                            _lootStartTime = DateTime.Now;
                            Status = $"[Legion] Looting: {cand.ItemName}";
                            return MechanicResult.InProgress;
                        }
                    }
                    else if (ctx.Loot.ShouldToggleLabels(gc))
                    {
                        ctx.Loot.StartLabelToggle(gc);
                        Status = "[Legion] Unsticking stacked loot labels...";
                        return MechanicResult.InProgress;
                    }

                    double noLootSec = (DateTime.Now - _lootStartTime).TotalSeconds;
                    if (!ctx.Loot.HasLootNearby &&
                        (noLootSec >= sweepSec || (_lastSuccessfulLootAt != DateTime.MinValue && (DateTime.Now - _lastSuccessfulLootAt).TotalSeconds >= 8.0)))
                    {
                        ctx.Navigation.Stop(gc);
                        _pendingLootEntityId = 0;
                        MarkMonolithDone();
                        SetPhase(LegionPhase.Complete);
                        ctx.Log($"[Legion] Encounter completed at ({_monolithGridPos.X:F0},{_monolithGridPos.Y:F0})");
                        Status = "Legion complete!";
                        return MechanicResult.Complete;
                    }

                    Status = $"[Legion] Checking remaining drops ({noLootSec:F1}/{sweepSec:F0}s)";
                    return MechanicResult.InProgress;
                }

                default:
                    return MechanicResult.Complete;
            }
        }

        public void Reset()
        {
            _phase = LegionPhase.Idle;
            _encounterStartTime = DateTime.MinValue;
            _monolith = null;
            _monolithId = 0;
            AnchorGridPos = null;
            _clickAttempts = 0;
            _pendingLootEntityId = 0;
            _pendingChestEntityId = 0;
            _stasisSectorIdx = 0;
            _stasisSectorStart = DateTime.MinValue;
            _checkedOppositeFlank = false;
            _flankCheckTarget = Vector2.Zero;
            _openedChestIds.Clear();
            _chestAttempts.Clear();
            Status = "";
        }

        private void SyncAreaHash(GameController gc)
        {
            uint hash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
            if (hash != 0 && hash != _lastAreaHash)
            {
                _leftAreaIconGrids = new Dictionary<uint, Vector2>(_currentAreaIconGrids);
                _currentAreaIconGrids.Clear();
                _lastAreaHash = hash;
                _completedMonolithIds.Clear();
                _completedMonolithPositions.Clear();
                _rememberedMonoliths.Clear();
                Reset();
            }
        }

        private bool IsLeftOverServerIcon(uint id, Vector2 grid)
        {
            if (_leftAreaIconGrids.TryGetValue(id, out var oldGrid) && Vector2.Distance(oldGrid, grid) < 15f)
                return true;
            foreach (var old in _leftAreaIconGrids.Values)
                if (Vector2.Distance(old, grid) < 8f)
                    return true;
            return false;
        }

        /// <summary>
        /// Map-wide Legion Monolith radar (mirrors Augury Cauldron & Harvest radar).
        /// Runs continuously even while fighting or completing another mechanic so a 2nd/3rd
        /// Timeless Monolith spotted anywhere in the map is never forgotten or skipped.
        /// Combines live entities, Data.TileEntities (~360-400g), and ServerData.MinimapIcons (~250g+).
        /// </summary>
        public void ScanAndRememberMonoliths(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Player == null || gc.Area?.CurrentArea == null) return;
            if (gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown) return;
            if (string.Equals(ctx.Settings.Mechanics.Legion.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                return;

            SyncAreaHash(gc);

            var seenLiveIds = new HashSet<uint>();
            var playerPos = gc.Player.GridPosNum;

            // 1. Live entities (~180g bubble)
            var entities = gc.EntityListWrapper?.OnlyValidEntities;
            if (entities != null)
            {
                foreach (var entity in entities)
                {
                    if (!IsLegionMonolithEntity(entity)) continue;
                    seenLiveIds.Add(entity.Id);

                    if (!entity.IsTargetable || _completedMonolithIds.Contains(entity.Id) || IsNearCompletedMonolith(entity.GridPosNum))
                    {
                        _completedMonolithIds.Add(entity.Id);
                        _rememberedMonoliths.Remove(entity.Id);
                        continue;
                    }

                    var pos = entity.GridPosNum;
                    if (!_rememberedMonoliths.ContainsKey(entity.Id) && !IsNearRememberedMonolith(pos, entity.Id))
                    {
                        _rememberedMonoliths[entity.Id] = pos;
                        ctx.Log($"[Legion] Remembered Timeless Monolith id={entity.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedMonoliths.Count}]");
                    }
                    else if (_rememberedMonoliths.ContainsKey(entity.Id))
                    {
                        _rememberedMonoliths[entity.Id] = pos;
                    }
                }
            }

            // 2. Long-range radar #1: Data.TileEntities (shared 2.5s snapshot cache)
            try
            {
                var tileEntities = AutoExile.Modes.WaveFarm.Tasks.PassiveRadarService.GetCachedTileEntities(gc);
                foreach (var te in tileEntities)
                {
                    if (!IsLegionMonolithPath(te.Path)) continue;
                    var pos = te.GridPosNum;
                    if (_completedMonolithIds.Contains(te.Id) || IsNearCompletedMonolith(pos))
                    {
                        _rememberedMonoliths.Remove(te.Id);
                        continue;
                    }
                    var entity = te.Entity;
                    if (entity != null && entity.IsValid && !entity.IsTargetable && Vector2.Distance(playerPos, pos) <= 120f)
                    {
                        _rememberedMonoliths.Remove(te.Id);
                        continue;
                    }
                    if (!_rememberedMonoliths.ContainsKey(te.Id) && !IsNearRememberedMonolith(pos, te.Id))
                    {
                        _rememberedMonoliths[te.Id] = pos;
                        ctx.Log($"[Legion] TileRadar spotted Timeless Monolith id={te.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedMonoliths.Count}]");
                    }
                }
            }
            catch { }

            // 3. Long-range radar #2: ServerData.MinimapIcons (~250g+ range with ghost guard)
            try
            {
                var icons = gc.IngameState?.ServerData?.MinimapIcons;
                if (icons != null)
                {
                    foreach (var icon in icons)
                    {
                        if (icon == null) continue;
                        uint id = icon.EntityId;
                        if (id == 0u) continue;
                        string iconId = icon.MinimapIcon?.Id ?? "";
                        bool isLegionIcon = iconId.Contains("Legion", StringComparison.OrdinalIgnoreCase) &&
                                            !iconId.Contains("Chest", StringComparison.OrdinalIgnoreCase) &&
                                            !iconId.Contains("Reward", StringComparison.OrdinalIgnoreCase) &&
                                            !iconId.Contains("General", StringComparison.OrdinalIgnoreCase);
                        if (!isLegionIcon) continue;

                        var grid = new Vector2(icon.GridPosition.X, icon.GridPosition.Y);
                        if (grid.X <= 0f && grid.Y <= 0f) continue;
                        if (!seenLiveIds.Contains(id) && IsLeftOverServerIcon(id, grid)) continue;

                        _currentAreaIconGrids[id] = grid;
                        if (_completedMonolithIds.Contains(id) || IsNearCompletedMonolith(grid))
                        {
                            _rememberedMonoliths.Remove(id);
                            continue;
                        }
                        if (!_rememberedMonoliths.ContainsKey(id) && !IsNearRememberedMonolith(grid, id))
                        {
                            _rememberedMonoliths[id] = grid;
                            ctx.Log($"[Legion] Radar spotted Timeless Monolith id={id} via ServerMinimapIcons at ({grid.X:F0},{grid.Y:F0}) [total remembered: {_rememberedMonoliths.Count}]");
                        }
                    }
                }
            }
            catch { }

            // Prune remembered monoliths if we are right next to them and no live targetable monolith exists
            if (_rememberedMonoliths.Count > 0)
            {
                List<uint>? stale = null;
                foreach (var kv in _rememberedMonoliths)
                {
                    if (_completedMonolithIds.Contains(kv.Key) || IsNearCompletedMonolith(kv.Value))
                    {
                        (stale ??= new()).Add(kv.Key);
                        continue;
                    }
                    if (Vector2.Distance(playerPos, kv.Value) <= 45f && !seenLiveIds.Contains(kv.Key))
                    {
                        bool anyLiveNear = false;
                        if (entities != null)
                        {
                            foreach (var e in entities)
                            {
                                if (IsLegionMonolithEntity(e) && e.IsTargetable && Vector2.Distance(e.GridPosNum, kv.Value) <= 30f)
                                {
                                    anyLiveNear = true;
                                    break;
                                }
                            }
                        }
                        if (!anyLiveNear)
                        {
                            _completedMonolithIds.Add(kv.Key);
                            (stale ??= new()).Add(kv.Key);
                        }
                    }
                }
                if (stale != null)
                    foreach (var id in stale)
                        _rememberedMonoliths.Remove(id);
            }
        }

        public Vector2? GetNextRememberedMonolith(BotContext ctx, Vector2 playerPos)
        {
            if (_rememberedMonoliths.Count == 0) return null;
            Vector2? best = null;
            float bestDist = float.MaxValue;
            foreach (var kv in _rememberedMonoliths)
            {
                if (_completedMonolithIds.Contains(kv.Key) || IsNearCompletedMonolith(kv.Value))
                    continue;
                var snapped = ctx.Exploration.SnapToActiveBlob(kv.Value, 40f) ?? kv.Value;
                float d = Vector2.Distance(playerPos, snapped);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = snapped;
                }
            }
            return best;
        }

        private bool IsNearRememberedMonolith(Vector2 pos, uint excludeId)
        {
            foreach (var kv in _rememberedMonoliths)
                if (kv.Key != excludeId && Vector2.Distance(kv.Value, pos) <= 25f)
                    return true;
            return false;
        }

        private void SetPhase(LegionPhase next)
        {
            _phase = next;
            _phaseStartTime = DateTime.Now;
        }

        private void EnterBreakStasis()
        {
            _stasisStartedAt = DateTime.Now;
            _lastCombatTime = DateTime.Now;
            _stasisSectorIdx = 0;
            _stasisSectorStart = DateTime.MinValue;
            _stasisFillerShotStart = DateTime.MinValue;
            SetPhase(LegionPhase.BreakStasis);
        }

        private void StartLootPhase(BotContext ctx, GameController gc)
        {
            if (ctx.Interaction.IsBusy)
                ctx.Interaction.Cancel(gc);
            ctx.Combat.ForceReleaseChannel();
            ctx.Navigation.Stop(gc);
            _pendingLootEntityId = 0;
            _pendingChestEntityId = 0;
            ctx.Loot.Scan(gc);
            _lastLootScan = DateTime.Now;
            _lootStartTime = DateTime.Now;
            _lastSuccessfulLootAt = DateTime.Now;
            SetPhase(LegionPhase.Looting);
            Status = "[Legion] Looting rewards...";
        }

        private void MarkMonolithDone()
        {
            if (_monolithId != 0)
            {
                _completedMonolithIds.Add(_monolithId);
                _rememberedMonoliths.Remove((uint)_monolithId);
            }
            if (_monolithGridPos != Vector2.Zero && !IsNearCompletedMonolith(_monolithGridPos))
                _completedMonolithPositions.Add(_monolithGridPos);

            if (_rememberedMonoliths.Count > 0 && _monolithGridPos != Vector2.Zero)
            {
                var toRemove = new List<uint>();
                foreach (var kv in _rememberedMonoliths)
                    if (Vector2.Distance(kv.Value, _monolithGridPos) <= 30f)
                        toRemove.Add(kv.Key);
                foreach (var id in toRemove)
                    _rememberedMonoliths.Remove(id);
            }
        }

        private bool IsNearCompletedMonolith(Vector2 pos)
        {
            foreach (var p in _completedMonolithPositions)
                if (Vector2.Distance(p, pos) <= 25f)
                    return true;
            return false;
        }

        private void RefreshMonolithRef(GameController gc)
        {
            if (_monolith != null && _monolith.IsValid && _monolith.Id == _monolithId)
                return;
            _monolith = null;
            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (e.Id == _monolithId)
                {
                    _monolith = e;
                    _monolithGridPos = e.GridPosNum;
                    return;
                }
            }
        }

        private static bool IsLegionMonolithEntity(Entity? e)
        {
            if (e == null || !e.IsValid) return false;
            return IsLegionMonolithPath(e.Path);
        }

        private static bool IsLegionMonolithPath(string? p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            return p.Contains("LegionInitiator", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLegionMonsterAwake(Entity m)
        {
            try
            {
                var actor = m.GetComponent<Actor>();
                if (actor == null) return false;
                if (actor.isMoving) return true;
                var skill = actor.CurrentAction?.Skill;
                if (skill != null && (!string.IsNullOrEmpty(skill.Name) || !string.IsNullOrEmpty(skill.InternalName)))
                    return true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static int CountAwakeLegionMonsters(GameController gc, Vector2 anchor, float maxRadius)
        {
            int count = 0;
            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (e == null || !e.IsValid || !e.IsAlive || !e.IsHostile || !e.IsTargetable) continue;
                if (e.Type != EntityType.Monster) continue;
                var p = e.Path ?? "";
                if (!p.Contains("Legion", StringComparison.OrdinalIgnoreCase)) continue;
                if (Vector2.Distance(e.GridPosNum, anchor) > maxRadius) continue;
                if (IsLegionMonsterAwake(e))
                {
                    count++;
                    if (count >= 3) break;
                }
            }
            return count;
        }

        private static (Entity? Target, bool IsHighValue) FindBestLegionTarget(
            GameController gc, Vector2 playerPos, Vector2 anchor, float maxRadius,
            bool stasisMode = false, bool includeNonLegionNearby = false)
        {
            Entity? best = null;
            float bestScore = float.MinValue;
            bool bestHighValue = false;

            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (e == null || !e.IsValid || !e.IsAlive || !e.IsHostile || !e.IsTargetable) continue;
                if (e.Type != EntityType.Monster) continue;
                if (CombatSystem.IsMonsterInvulnerable(e)) continue;
                if (stasisMode && CombatSystem.IsLegionStasisBroken(e)) continue;

                float distToAnchor = Vector2.Distance(e.GridPosNum, anchor);
                if (distToAnchor > maxRadius) continue;

                var p = e.Path ?? "";
                bool isLegion = p.Contains("Legion", StringComparison.OrdinalIgnoreCase);
                if (!isLegion && !includeNonLegionNearby) continue;

                var life = e.GetComponent<Life>();
                if (life != null && life.CurHP <= 0) continue;

                float distPlayer = Vector2.Distance(playerPos, e.GridPosNum);
                float score = 0f;
                bool isHighValue = false;

                if (e.Rarity == MonsterRarity.Unique)
                {
                    score += 550f;
                    isHighValue = true;
                }
                else if (e.Rarity == MonsterRarity.Rare)
                {
                    score += 120f;
                    isHighValue = true;
                }
                else if (e.Rarity == MonsterRarity.Magic) score += 25f;
                else score += 5f;

                if (p.Contains("General", StringComparison.OrdinalIgnoreCase) ||
                    p.Contains("Boss", StringComparison.OrdinalIgnoreCase))
                {
                    score += 400f;
                    isHighValue = true;
                }
                if (p.Contains("Chest", StringComparison.OrdinalIgnoreCase) ||
                    p.Contains("Hoard", StringComparison.OrdinalIgnoreCase))
                {
                    score += 380f;
                    isHighValue = true;
                }

                // Reward icon buffs on Legion sergeants / War Hoards (Currency, Divination, Scarab, Fragment, Incubator, Legion, etc.)
                float rewardBonus = GetLegionRewardBuffBonus(e);
                if (rewardBonus > 0f)
                {
                    score += rewardBonus;
                    isHighValue = true;
                }

                score -= distPlayer * 0.65f;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = e;
                    bestHighValue = isHighValue;
                }
            }

            return (best, bestHighValue);
        }

        private static float GetLegionRewardBuffBonus(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Buffs>(out var buffsComp) || buffsComp?.BuffsList == null)
                    return 0f;
                float best = 0f;
                foreach (var b in buffsComp.BuffsList)
                {
                    var n = b?.Name;
                    if (string.IsNullOrEmpty(n)) continue;
                    if (n.Contains("legion_reward", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("timeless_reward", StringComparison.OrdinalIgnoreCase) ||
                        (n.Contains("reward", StringComparison.OrdinalIgnoreCase) && n.Contains("legion", StringComparison.OrdinalIgnoreCase)))
                    {
                        float val = 240f;
                        if (n.Contains("currency", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("divination", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("scarab", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("fragment", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("incubator", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("splinter", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("emblem", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("unique", StringComparison.OrdinalIgnoreCase))
                            val = 340f;
                        if (val > best) best = val;
                    }
                }
                return best;
            }
            catch
            {
                return 0f;
            }
        }

        private Entity? FindNextLegionChest(GameController gc, Vector2 playerPos, Vector2 anchor)
        {
            Entity? best = null;
            float bestDist = float.MaxValue;

            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (e == null || !e.IsValid || !e.IsTargetable) continue;
                if (e.Type != EntityType.Chest) continue;
                if (_openedChestIds.Contains(e.Id)) continue;

                var p = e.Path ?? "";
                bool isLegionChest = p.Contains("Legion", StringComparison.OrdinalIgnoreCase) ||
                                     p.Contains("WarHoard", StringComparison.OrdinalIgnoreCase) ||
                                     p.Contains("Timeless", StringComparison.OrdinalIgnoreCase);
                if (!isLegionChest) continue;

                if (e.TryGetComponent<Chest>(out var chestComp) && chestComp.IsOpened)
                {
                    _openedChestIds.Add(e.Id);
                    continue;
                }

                if (Vector2.Distance(e.GridPosNum, anchor) > LegionArenaRadius) continue;

                float d = Vector2.Distance(playerPos, e.GridPosNum);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = e;
                }
            }

            return best;
        }
    }
}
