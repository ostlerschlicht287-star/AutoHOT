using System.Numerics;
using AutoExile.Mechanics;
using AutoExile.Modes.Shared;
using AutoExile.Modes.WaveFarm.Tasks;
using AutoExile.Systems;
using ExileCore.PoEMemory.MemoryObjects;

namespace AutoExile.Modes.WaveFarm
{
    /// <summary>
    /// Core tick logic for wave farming. Every tick answers one question:
    /// "What is the single best thing to do right now?"
    ///
    /// Combat is NOT a state — skills fire continuously while the priority list
    /// decides where to move and what to click.
    /// </summary>
    public class WaveTick
    {
        private readonly DirectionTracker _direction = new();
        private readonly DeferredMechanicLog _deferred = new();
        private readonly ClearPlan _clearPlan = new();
        private readonly WaveTaskPipeline _pipeline = new();
        private readonly PassiveRadarService _passiveRadar = new();
        private readonly WorldActivationTask _worldActivation;
        private readonly LootPickupTask _lootPickup;
        private WorldThreatSnapshot _lastSafety;
        public ClearPlan ClearPlan => _clearPlan;
        public string LastPipelineTask => _pipeline.LastHandledTask;

        public WaveTick()
        {
            _worldActivation = new WorldActivationTask(
                _passiveRadar,
                () => _inBossArena,
                () => _sawUniqueBoss,
                () => _clearPlan.IsInitialized && _clearPlan.IsComplete,
                IsFailedExploreTarget,
                () => _clearPlan.TouchProgress(),
                (st, dec) => { Status = st; Decision = dec; },
                () => _forceReEval = true,
                TriggerStrongboxRetreat);

            _lootPickup = new LootPickupTask(
                _direction,
                () => _bossKilled,
                () => _clearPlan.TouchProgress(),
                (st, dec) => { Status = st; Decision = dec; },
                () => _forceReEval = true);

            _pipeline.Register(new DelegateWaveTask(WaveTaskPriority.Survival, "P0:Survival", TickSurvivalTask));
            _pipeline.Register(new DelegateWaveTask(WaveTaskPriority.ModalMechanic, "P1:ModalMechanic", TickModalMechanicTask));
            _pipeline.Register(new DelegateWaveTask(WaveTaskPriority.ActiveMechanic, "P2:ActiveMechanic", TickActiveMechanicTask));
            _pipeline.Register(new DelegateWaveTask(WaveTaskPriority.Combat, "P3:Combat", TickCombatTask));
            _pipeline.Register(_worldActivation);
            _pipeline.Register(_lootPickup);
            _pipeline.Register(new DelegateWaveTask(WaveTaskPriority.ExploreAndBoss, "P6:ExploreAndBoss", TickExploreAndBossTask));
        }

        private IFarmPlan _plan = null!;
        private DateTime _lastMechanicScan = DateTime.MinValue;
        // Stuck-in-combat pack watchdog (catches unreachable/immortal multi-mob packs where single-target check never fires)
        private DateTime _packStallStart = DateTime.MinValue;
        private Vector2 _packStallAnchorPos;
        private int _packStallBestCount = int.MaxValue;
        private int _packStallRescues;
        // Compact per-map telemetry (60s periodic + MapEnd summary)
        private readonly Dictionary<string, double> _phaseSeconds = new();
        private DateTime _lastPhaseTickAt = DateTime.MinValue;
        private DateTime _lastTelemetryLogAt = DateTime.MinValue;
        private const double TelemetryLogIntervalSec = 60.0;
        private const int MechanicScanIntervalMs = 180;
        private IMapMechanic? _lastActiveMechanic;

        // Boss Arena transition & Boss Kill tracking (True Map Complete)
        private readonly List<Vector2> _visitedBossTransitions = new();
        private readonly List<Vector2> _blobLandingPositions = new();
        private readonly Dictionary<long, int> _bossTransitionAttempts = new();
        private long _pendingBossTransitionId;
        private Vector2 _pendingBossTransitionPos;
        private DateTime _bossTransitionTeleportGraceUntil = DateTime.MinValue;
        private bool _inBossArena;
        private DateTime _enteredNewBlobAt = DateTime.MinValue;
        private Vector2 _newBlobLandingPos;
        private bool _arenaWalkedIntoCenter;
        private DateTime _invulnBossSince = DateTime.MinValue;
        private bool _sawUniqueBoss;
        private bool _bossKilled;
        private DateTime _lastBossKillAt = DateTime.MinValue;
        private bool _safetyPortalDropped;
        private int _safetyPortalAttempts;
        private DateTime _safetyPortalLastAttempt = DateTime.MinValue;
        private DateTime _safetyPortalHoldUntil = DateTime.MinValue;
        private readonly Dictionary<long, string> _trackedBosses = new();
        private readonly Dictionary<long, Vector2> _trackedBossPositions = new();
        private readonly HashSet<long> _killedBossIds = new();
        private readonly List<string> _killedBossNames = new();
        private DateTime _lastBossTrackErrorLog = DateTime.MinValue;
        private DateTime _lastBossRadarErrorLog = DateTime.MinValue;
        private Vector2 _channelOrbitLastPos;
        private DateTime _channelOrbitStuckSince = DateTime.MinValue;
        private DateTime _lastCloseKiteStepAt = DateTime.MinValue;
        private DateTime _closeKiteShootUntil = DateTime.MinValue;
        private Vector2 _pendingCloseBlinkStartPos;
        private DateTime _pendingCloseBlinkAt = DateTime.MinValue;
        private DateTime _graceEnteredAt = DateTime.MinValue;
        private bool _graceExitedActionPending;

        // Map-wide Boss & Boss-Room Radar (mirrors Augury Cauldron & Harvest radar:
        // TileMap on load + Data.TileEntities ~400g + ServerData.MinimapIcons ~250g+ with ghost guard)
        private uint _bossRadarAreaHash;
        private DateTime _lastBossRadarScan = DateTime.MinValue;
        private bool _tileBossHintsScanned;
        private Dictionary<uint, Vector2> _leftAreaBossIcons = new();
        private readonly Dictionary<uint, Vector2> _currentAreaBossIcons = new();
        private readonly Dictionary<uint, Vector2> _rememberedBossDoors = new();
        private bool _retriedFailedBossDoors;
        private readonly Dictionary<uint, Vector2> _rememberedBossBeacons = new();
        private readonly List<(Vector2 Pos, string Label, int Priority)> _tileBossHints = new();
        // Persisted across death re-entries on the SAME map instance hash so we sprint straight back to the boss!
        private uint _persistedRadarHash;
        private bool _bossRadarRestoredThisRun;
        private readonly Dictionary<long, Vector2> _persistedBossPositions = new();
        private readonly Dictionary<uint, Vector2> _persistedBossDoors = new();
        private readonly Dictionary<uint, Vector2> _persistedBossBeacons = new();
        private readonly List<Vector2> _visitedBossHints = new();
        private Vector2 _bossRadarNavTarget;
        private float _bossRadarNavBestDist = float.MaxValue;
        private DateTime _bossRadarNavProgressAt = DateTime.MinValue;
        private Vector2 _bossRadarLastPlayerPos;

        private DateTime _bossClearSettleStart = DateTime.MinValue;
        private DateTime _bossPhaseWaitStart = DateTime.MinValue;
        private DateTime _bossPhaseLastDamageableAt = DateTime.MinValue;
        // Unkillable boss / mutant single-target exit watchdog (fixes 5+ min spinning around invincible Blacksmith)
        private uint _singleTargetId;
        private DateTime _singleTargetStart = DateTime.MinValue;
        private DateTime _singleTargetProgressAt = DateTime.MinValue;
        private float _singleTargetBestHp = 1f;
        private DateTime _mapStartTime = DateTime.MinValue;
        private const float BossLootSettleSeconds = 1.2f;
        private const double ArenaMinDwellSeconds = 12.0;
        private const double MapBossHuntMaxSeconds = 420.0; // 7 min safety cap if map has unreachable boss
        private const int MaxBossTransitionAttempts = 3;

        public bool BossKilled => _bossKilled;
        public string KilledBossSummary => _killedBossNames.Count > 0 ? string.Join(", ", _killedBossNames) : "none";

        // Combat engagement lock — once we commit to a pack, finish it
        private bool _engagedInCombat;
        private DateTime _lastBlinkDodgeAt = DateTime.MinValue;
        private Vector2 _lastBlinkDodgeFromPos = Vector2.Zero;
        private DateTime _engageStartTime;

        // Top-priority dodge state (interrupts combat & looting on big attacks/explosions/AoE)
        private DateTime _lastDodgeTime = DateTime.MinValue;
        private DateTime _dodgeWalkUntil = DateTime.MinValue;
        private Vector2 _dodgeWalkTarget;
        private Vector2 _strongboxRetreatCenter;
        private Vector2 _strongboxBlinkFromPos;
        private Vector2 _strongboxBlinkTarget;
        private DateTime _strongboxBlinkAt = DateTime.MinValue;
        private DateTime _strongboxBlinkLastTryAt = DateTime.MinValue;
        private int _strongboxBlinkRetryCount;
        private System.Windows.Forms.Keys _strongboxLastBlinkKey = System.Windows.Forms.Keys.None;
        public string LastDodgeAction { get; private set; } = "";

        // Dormant approach timeout — if we're close to a dormant entity for too long
        // and it never becomes targetable, tell CombatSystem to ignore that path.
        private DateTime _dormantApproachStart = DateTime.MinValue;
        private DateTime _dormantTotalStart = DateTime.MinValue;
        private string? _dormantApproachPath;
        private const float DormantCloseRange = 10f; // grid — "close enough" threshold
        private const double DormantTimeoutSeconds = 8.0; // seconds close before giving up
        private const double DormantTotalTimeoutSeconds = 12.0; // total seconds chasing same dormant path before giving up

        // Repath throttle — prevents rapid stop/start of movement key
        private DateTime _lastExplorePath = DateTime.MinValue;
        // Watchdog for stalled Explore targets (e.g. unreachable remembered Cauldron/Monolith)
        private Vector2 _exploreWatchTarget = Vector2.Zero;
        private float _exploreWatchBestDist = float.MaxValue;
        private DateTime _exploreWatchProgressAt = DateTime.MinValue;
        private DateTime _exploreWatchLastTick = DateTime.MinValue;
        private Vector2 _exploreLastPlayerPos = Vector2.Zero;
        private DateTime _explorePlayerMovedAt = DateTime.MinValue;
        // Non-resettable global map progress watchdog (never cleared by Combat/Dodge/task-switches)
        private DateTime _exploreGlobalProgressAt = DateTime.MinValue;
        private float _exploreGlobalProgressCov = -1f;
        private Vector2 _exploreGlobalProgressPos = Vector2.Zero;
        private int _exploreGlobalProgressKills;
        // Global P6 progress watchdog: catches ANY deadlock in P6:ExploreAndBoss (including WaveAction.None / HpDegen dodging)
        private DateTime _p6StallProgressAt = DateTime.MinValue;
        private float _p6StallCov = -1f;
        private int _p6StallKills;
        private int _p6StallAttacks;
        // Global non-resettable unreachable-target watchdog (never cleared by Combat/Dodge/Task switches)
        private int _exploreUnreachableStreak;
        private DateTime _exploreGlobalUnreachableSince = DateTime.MinValue;
        private Vector2 _exploreUnreachableAnchor = Vector2.Zero;

        // Failed explore targets — positions where NavigateTo failed (unreachable).
        // Prevents the bot from repeatedly pathing to the same unreachable position
        // (e.g., stale monsters from wish zones, entities across walls).
        private readonly List<FailedExploreTarget> _failedExploreTargets = new();
        private const float FailedTargetRadius = 30f; // grid — consider nearby targets as "same"
        private const float FailedTargetExpirySeconds = 300f; // keep unreachable spots banned for the rest of the map run

        // Action evaluation throttle — re-running the P1..P5 priority list every
        // frame rescans loot candidates and queries ThreatMap twice per tick.
        // We cache the last decision and only re-evaluate at a bounded rate
        // (ActionCooldownMs) or when state materially changes (interaction
        // transition, fresh loot scan, new mechanic). Execute(action) still runs
        // every tick so navigation keeps ticking.
        private WaveAction _cachedAction = WaveAction.None;
        private DateTime _lastEvalTime = DateTime.MinValue;
        private bool _forceReEval = true;

        // Background ThreatMap cleanup — the local Reconcile() only checks chunks within
        // 200g of the player, so distant LeftRange entities can accumulate. A periodic
        // global pass prunes them. ClearPlan's per-chunk stall also handles stale residuals,
        // but this keeps the bot from triggering that path unnecessarily.
        private DateTime _lastFullReconcile = DateTime.MinValue;
        private const double FullReconcileIntervalSeconds = 3.0;

        // Loot decision logging — delegated to LootPickupTask
        public string LootDebug => _lootPickup.LootDebug;

        // Status for overlay
        public string Status { get; private set; } = "";
        public string Decision { get; private set; } = "";
        /// <summary>When true (Atlas Progression run), strictly forbids exiting before killing the Map Boss.</summary>
        public bool ForceBossCompletion { get; set; }
        /// <summary>
        /// When true (Atlas Progression run), rushes straight to the Map Boss as fast as possible:
        /// skips all league mechanics &amp; altars, ignores side detours, kills monsters along the path,
        /// engages Boss / Boss Arena immediately on sight, and portals out right after Boss kill.
        /// </summary>
        public bool AtlasBossRush { get; set; }
        /// <summary>Synced by WaveFarmMode so safety portal before Boss is never cast inside Mirage/Wish sub-zones.</summary>
        public bool IsInSubZone { get; set; }
        public bool InBossArena => _inBossArena;
        public DirectionTracker Direction => _direction;
        public DeferredMechanicLog Deferred => _deferred;
        public LootFilter LootMetrics => _lootPickup.LootMetrics;
        public LootPickupTracker LootTracker => _lootPickup.LootTracker;

        public void Initialize(IFarmPlan plan, bool preserveBossTracking = false)
        {
            _plan = plan;
            Reset(preserveBossTracking);
        }

        public void Reset(bool preserveBossTracking = false)
        {
            _direction.Reset();
            _deferred.Reset();
            _clearPlan.Reset();
            _passiveRadar.Reset();
            _worldActivation.Reset();
            _lootPickup.Reset();
            _lastSafety = default;
            _lastActiveMechanic = null;
            _visitedBossTransitions.Clear();
            _blobLandingPositions.Clear();
            _bossTransitionAttempts.Clear();
            _pendingBossTransitionId = 0;
            _pendingBossTransitionPos = Vector2.Zero;
            _bossTransitionTeleportGraceUntil = DateTime.MinValue;
            _inBossArena = false;
            _enteredNewBlobAt = DateTime.MinValue;
            _newBlobLandingPos = Vector2.Zero;
            _arenaWalkedIntoCenter = false;
            _invulnBossSince = DateTime.MinValue;
            if (!preserveBossTracking)
            {
                _sawUniqueBoss = false;
                _bossKilled = false;
                _lastBossKillAt = DateTime.MinValue;
                _trackedBosses.Clear();
                _trackedBossPositions.Clear();
                _killedBossIds.Clear();
                _killedBossNames.Clear();
            }
            _safetyPortalDropped = false;
            _safetyPortalAttempts = 0;
            _safetyPortalLastAttempt = DateTime.MinValue;
            _safetyPortalHoldUntil = DateTime.MinValue;
            _lastBossRadarScan = DateTime.MinValue;
            _tileBossHintsScanned = false;
            if (!preserveBossTracking)
            {
                _phaseSeconds.Clear();
            _packStallStart = DateTime.MinValue;
            _packStallBestCount = int.MaxValue;
            _packStallRescues = 0;
                _lastPhaseTickAt = DateTime.MinValue;
                _lastTelemetryLogAt = DateTime.MinValue;
            }
            else
            {
                _lastPhaseTickAt = DateTime.MinValue;
            }
            _bossRadarRestoredThisRun = false;
            _rememberedBossDoors.Clear();
            _retriedFailedBossDoors = false;
            _rememberedBossBeacons.Clear();
            _tileBossHints.Clear();
            _visitedBossHints.Clear();
            _bossRadarNavTarget = Vector2.Zero;
            _bossRadarNavBestDist = float.MaxValue;
            _bossRadarNavProgressAt = DateTime.MinValue;
            _bossClearSettleStart = DateTime.MinValue;
            _bossPhaseWaitStart = DateTime.MinValue;
            ForceBossCompletion = false;
            AtlasBossRush = false;
            _mapStartTime = DateTime.Now;
            _engagedInCombat = false;
            _lastDodgeTime = DateTime.MinValue;
            _dodgeWalkUntil = DateTime.MinValue;
            _dodgeWalkTarget = Vector2.Zero;
            _lastCloseKiteStepAt = DateTime.MinValue;
            _closeKiteShootUntil = DateTime.MinValue;
            _pendingCloseBlinkStartPos = Vector2.Zero;
            _pendingCloseBlinkAt = DateTime.MinValue;
            _graceEnteredAt = DateTime.MinValue;
            _graceExitedActionPending = false;
            _strongboxRetreatCenter = Vector2.Zero;
            _strongboxBlinkFromPos = Vector2.Zero;
            _strongboxBlinkTarget = Vector2.Zero;
            _strongboxBlinkAt = DateTime.MinValue;
            _strongboxBlinkLastTryAt = DateTime.MinValue;
            _strongboxBlinkRetryCount = 0;
            LastDodgeAction = "";
            _dormantApproachStart = DateTime.MinValue;
            _dormantTotalStart = DateTime.MinValue;
            _dormantApproachPath = null;
            _failedExploreTargets.Clear();
            _lastExplorePath = DateTime.MinValue;
            _exploreWatchTarget = Vector2.Zero;
            _exploreWatchBestDist = float.MaxValue;
            _exploreWatchProgressAt = DateTime.MinValue;
            _exploreWatchLastTick = DateTime.MinValue;
            _exploreLastPlayerPos = Vector2.Zero;
            _explorePlayerMovedAt = DateTime.MinValue;
            _exploreGlobalProgressAt = DateTime.MinValue;
            _exploreGlobalProgressCov = -1f;
            _exploreGlobalProgressPos = Vector2.Zero;
            _exploreGlobalProgressKills = 0;
            _p6StallProgressAt = DateTime.MinValue;
            _p6StallCov = -1f;
            _p6StallKills = 0;
            _p6StallAttacks = 0;
            _exploreUnreachableStreak = 0;
            _exploreGlobalUnreachableSince = DateTime.MinValue;
            _exploreUnreachableAnchor = Vector2.Zero;
            _bossPhaseWaitStart = DateTime.MinValue;
            _bossPhaseLastDamageableAt = DateTime.MinValue;
            _singleTargetId = 0;
            _singleTargetStart = DateTime.MinValue;
            _singleTargetProgressAt = DateTime.MinValue;
            _singleTargetBestHp = 1f;
            _lastFullReconcile = DateTime.MinValue;
            _lastMechanicScan = DateTime.MinValue;
            _cachedAction = WaveAction.None;
            _lastEvalTime = DateTime.MinValue;
            _forceReEval = true;
            Status = "";
            Decision = "";
        }

        /// <summary>
        /// Called by WaveFarmMode when player teleports across an AreaTransition into a
        /// disconnected terrain blob on the same zone hash (e.g., entering Boss Arena).
        /// Resets ClearPlan for the new blob and marks both the entry and return transitions
        /// visited so we never walk back out of the Boss Arena.
        /// </summary>
        public void OnEnteredNewBlob(BotContext ctx, Vector2 landingPos, int newBlobIndex)
        {
            bool hadPendingBossDoor = _pendingBossTransitionPos != Vector2.Zero;
            if (hadPendingBossDoor)
                MarkBossTransitionVisited(_pendingBossTransitionPos);
            // Also mark the landing spot and any return transition right next to where we landed
            _blobLandingPositions.Add(landingPos);
            MarkBossTransitionVisited(landingPos);
            bool hasBossReturnDoor = false;
            foreach (var t in ctx.Entities.AreaTransitions)
            {
                if (t != null && t.IsValid && Vector2.Distance(t.GridPosNum, landingPos) <= 65f)
                {
                    MarkBossTransitionVisited(t.GridPosNum);
                    var tPath = t.Path ?? "";
                    if (!tPath.Contains("Azmeri", StringComparison.OrdinalIgnoreCase) &&
                        !tPath.Contains("Syndicate", StringComparison.OrdinalIgnoreCase) &&
                        !tPath.Contains("Abyss", StringComparison.OrdinalIgnoreCase))
                        hasBossReturnDoor = true;
                }
            }

            _pendingBossTransitionId = 0;
            _pendingBossTransitionPos = Vector2.Zero;
            _bossTransitionTeleportGraceUntil = DateTime.MinValue;
            bool hasBossNearby = FindNearestAliveUnique(ctx, landingPos) != null;
            _inBossArena = newBlobIndex > 0 && (hadPendingBossDoor || hasBossReturnDoor || hasBossNearby);
            _enteredNewBlobAt = DateTime.Now;
            _newBlobLandingPos = landingPos;
            _arenaWalkedIntoCenter = false;
            _bossClearSettleStart = DateTime.MinValue;
            _tileBossHintsScanned = false;
            _tileBossHints.Clear();
            _visitedBossHints.Clear();
            _bossRadarNavTarget = Vector2.Zero;
            _bossRadarNavBestDist = float.MaxValue;
            _bossRadarNavProgressAt = DateTime.MinValue;
            _failedExploreTargets.Clear();
            _clearPlan.Reset();
            _clearPlan.Initialize(ctx, landingPos, AtlasBossRush || ctx.Settings.Farming.PrioritizeBossCompletion.Value);
            _lastMechanicScan = DateTime.MinValue; // immediately detect boss Augury / Invoke Fates
            _lootPickup.ForceRescan();
            _forceReEval = true;
        }

        private void MarkBossTransitionVisited(Vector2 pos)
        {
            foreach (var v in _visitedBossTransitions)
                if (Vector2.Distance(v, pos) <= 20f)
                    return;
            _visitedBossTransitions.Add(pos);
        }

        private bool IsBossTransitionVisited(Vector2 pos)
        {
            foreach (var v in _visitedBossTransitions)
                if (Vector2.Distance(v, pos) <= 20f)
                    return true;
            foreach (var landing in _blobLandingPositions)
                if (Vector2.Distance(landing, pos) <= 40f)
                    return true;
            return false;
        }

        /// <summary>
        /// Called every tick while in-map. Returns true if the map is complete (should exit).
        /// </summary>
        public bool Tick(BotContext ctx)
        {
            using var _tickScope = ctx.Perf.SectionScope("tick.total");
            var gc = ctx.Game;
            var playerPos = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            _direction.Update(playerPos);
            var config = _plan.Config;

            if (_mapStartTime == DateTime.MinValue)
                _mapStartTime = DateTime.Now;

            // Continuously track map boss spawns & deaths (runs even during mechanics/combat!)
            UpdateBossTracking(ctx);

            // Map-wide Boss & Boss-Room radar (TileMap + Data.TileEntities + ServerData.MinimapIcons).
            // Runs in ALL Wave Farming modes (not just AtlasBossRush) so boss coordinates & Arena doors
            // are spotted early AND restored from _persistedBossPositions on death re-entry!
            if (!_bossKilled &&
                (DateTime.Now - _lastBossRadarScan).TotalMilliseconds >= 250)
            {
                ScanBossRadar(ctx, playerPos);
                _lastBossRadarScan = DateTime.Now;
            }

            // Sync live build positioning & ranged fog-of-war dash suppression before safety capture & pipeline
            if (Enum.TryParse<CombatPositioning>(ctx.Settings.Build.DefaultPositioning.Value, out var livePos) &&
                ctx.Combat.Profile.Positioning != livePos)
            {
                ctx.Combat.Profile.Positioning = livePos;
            }
            bool isRanged = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;

            // Single shared per-tick safety & live-hostile snapshot (zero duplicate entity loops across tasks,
            // plus immediate CombatSystem.InvalidateThreatScan() when a mob emerges within 52g of a Ranged build).
            WorldThreatSnapshot safety;
            using (ctx.Perf.SectionScope("safety.capture"))
                safety = InteractionSafetyGuard.Capture(ctx, playerPos, isRanged, _lastDodgeTime);
            _lastSafety = safety;

            // Portal re-entry Grace Period protection: NEVER press flasks while grace_period is active —
            // in PoE 1 ANY flask use breaks invulnerability immediately and causes portal domino deaths!
            bool hasGrace = false;
            var pBuffs = gc.Player?.Buffs;
            if (pBuffs != null)
            {
                foreach (var b in pBuffs)
                {
                    if (b?.Name != null && b.Name.Contains("grace_period", StringComparison.OrdinalIgnoreCase))
                    { hasGrace = true; break; }
                }
            }
            if (hasGrace)
            {
                if (_graceEnteredAt == DateTime.MinValue) _graceEnteredAt = DateTime.Now;
                double graceSec = (DateTime.Now - _graceEnteredAt).TotalSeconds;
                float graceDangerDist = isRanged ? 45f : 28f;
                if ((safety.NearestLiveMobDist <= graceDangerDist || ctx.Threat.ActiveHazardCount > 0) && graceSec < 5.0)
                {
                    _graceExitedActionPending = true;
                    Status = $"Portal grace ({graceSec:F1}s) — holding invuln";
                    Decision = "PortalGrace";
                    return false;
                }
                // Ready to step out: mark pending so the very first tick after grace ends pops flasks + blinks safely
                _graceExitedActionPending = true;
            }
            else
            {
                if (_graceExitedActionPending)
                {
                    _graceExitedActionPending = false;
                    _graceEnteredAt = DateTime.MinValue;
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                    bool portalSwarmed = isRanged
                        ? safety.NearestLiveMobDist <= 38f
                        : (safety.LiveHostileCount >= 8 && safety.NearestLiveMobDist <= 22f);
                    if (portalSwarmed && !BotInput.IsCursorLocked)
                    {
                        var exitBlink = ctx.Navigation.MovementSkills.FirstOrDefault(ms =>
                            SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false) &&
                            !SafeSkillHelper.IsOnCooldown(ms.ActorSkill));
                        if (exitBlink != null)
                        {
                            var away = playerPos - safety.NearestLiveMobPos;
                            var dir = away.LengthSquared() > 0.5f ? Vector2.Normalize(away) : new Vector2(1f, 0f);
                            var target = playerPos + dir * 36f;
                            var winRect = gc.Window.GetWindowRectangle();
                            var scr = NavigationSystem.ClampWalkScreenPoint(
                                Pathfinding.GridToScreen(gc, target), winRect.Width, winRect.Height);
                            var absPos = new Vector2(winRect.X + scr.X, winRect.Y + scr.Y);
                            if (BotInput.ForceCursorPressKey(absPos, exitBlink.Key, instantSkill: SafeSkillHelper.IsInstant(exitBlink.ActorSkill)))
                            {
                                exitBlink.LastUsedAt = DateTime.Now;
                                _pendingCloseBlinkStartPos = playerPos;
                                _pendingCloseBlinkAt = DateTime.Now;
                                Status = $"Portal exit blink ({safety.NearestLiveMobDist:F0}g, {safety.LiveHostileCount} mobs)";
                                Decision = "PortalExitBlink";
                                return false;
                            }
                        }
                    }
                }
                _graceEnteredAt = DateTime.MinValue;
            }

            // Safe high-speed dashing for Ranged builds:
            // - ALWAYS reserve instant Frostblink (Q) 100% for combat survival (TryDodge, CloseHostileBlink, StrongboxEscape)!
            //   Speed traversal uses Blink Arrow (W) on already-revealed, mob-free terrain with a 24g forward lookahead
            //   so we NEVER dash onto the very edge of fog-of-war into unrevealed packs or Shrines.
            ctx.Navigation.ReserveInstantBlinkForCombat = isRanged;
            ctx.Navigation.SuppressDashForSpeed = isRanged && (
                safety.NearestLiveMobDist <= 75f ||
                ctx.Combat.InCombat ||
                safety.EffectiveHpPercent < 0.88f ||
                _worldActivation.HasPending ||
                _strongboxRetreatCenter != Vector2.Zero ||
                _passiveRadar.OpeningStrongboxes.Count > 0);
            ctx.Navigation.DashLandingValidator = isRanged
                ? landing =>
                {
                    // NEVER blink/dash blindly into unrevealed fog-of-war OR right onto its edge!
                    if (!ctx.Exploration.IsRevealed(landing))
                        return false;
                    var delta = landing - playerPos;
                    if (delta.LengthSquared() > 4f)
                    {
                        var forwardLookahead = landing + Vector2.Normalize(delta) * 38f;
                        if (!ctx.Exploration.IsRevealed(forwardLookahead))
                            return false;
                    }
                    if (ctx.Threat.IsPointInHazard(landing, 24f))
                        return false;
                    // NEVER blink onto an unclaimed Shrine's guard pack!
                    foreach (var shr in _passiveRadar.RememberedShrines.Values)
                    {
                        if (Vector2.DistanceSquared(landing, shr) < 70f * 70f)
                            return false;
                    }
                    var mobs = ctx.Threat.NearbyMobPositions;
                    for (int i = 0; i < mobs.Count; i++)
                    {
                        if (Vector2.DistanceSquared(landing, mobs[i]) < 68f * 68f)
                            return false;
                    }
                    return true;
                }
                : null;
            ctx.Combat.KiteSpotPenalty = isRanged
                ? spot => EvaluateRangedLandingPenalty(ctx, spot)
                : null;

            // If Wishes / Mirage modal opened accidentally while mode is Skip, close it immediately
            if (string.Equals(ctx.Settings.Mechanics.Wishes.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var mech in ctx.Mechanics.AllMechanics)
                {
                    if (mech is WishesMechanic wishes && wishes.TryDismissIfOpen(gc))
                    {
                        ctx.Log("[Wave] Dismissed accidental Wishes/Mirage panel (mode=Skip)");
                        return false;
                    }
                }
            }

            // Decoupled map-wide passive radar (Shrines, Altars, Cauldrons, Harvest, Legion) —
            // automatically paused during heavy combat (12+ mobs / urgent dodge) to protect FPS!
            _passiveRadar.Tick(ctx, playerPos, AtlasBossRush, safety, _worldActivation.FailedInteractables);

            // Advance the chunk plan — pops cleared/stalled chunks, updates status.
            if (ctx.Mechanics.ActiveMechanic != null || ctx.Combat.InCombat || _engagedInCombat || ctx.Interaction.IsBusy)
                _clearPlan.TouchProgress();
            using (ctx.Perf.SectionScope("clearPlan.update"))
                _clearPlan.Update(ctx, playerPos);

            var frame = new WaveTickFrame
            {
                Ctx = ctx,
                PlayerPos = playerPos,
                IsRanged = isRanged,
                AtlasBossRush = AtlasBossRush,
                Config = config,
                Safety = safety,
            };

            var result = _pipeline.Run(frame);

            // Compact phase timing + periodic 60s telemetry snapshot
            var telNow = DateTime.Now;
            if (_lastPhaseTickAt != DateTime.MinValue)
            {
                double dt = Math.Clamp((telNow - _lastPhaseTickAt).TotalSeconds, 0.0, 1.0);
                var phaseKey = string.IsNullOrEmpty(_pipeline.LastHandledTask) ? "None" : _pipeline.LastHandledTask;
                _phaseSeconds[phaseKey] = _phaseSeconds.TryGetValue(phaseKey, out var cur) ? cur + dt : dt;
            }
            _lastPhaseTickAt = telNow;

            if (_lastTelemetryLogAt == DateTime.MinValue)
                _lastTelemetryLogAt = telNow;
            else if ((telNow - _lastTelemetryLogAt).TotalSeconds >= TelemetryLogIntervalSec)
            {
                _lastTelemetryLogAt = telNow;
                LogMapTelemetry(ctx, "60s");
            }

            // Global P6 stall watchdog: catches ANY P6:ExploreAndBoss deadlock (e.g. WaveAction.None,
            // unreachable Strand boss door after death re-entry, or HpDegen->Q dodging in place)
            // even when P0 Survival briefly preempts ticks.
            var lastHandled = _pipeline.LastHandledTask ?? "";
            if (result == WaveTaskResult.Handled && lastHandled.StartsWith("P6:", StringComparison.OrdinalIgnoreCase))
            {
                float curCovP6 = ctx.Exploration.ActiveBlobCoverage;
                int curAttacksP6 = ctx.Combat.PrimaryAttackCastCount;
                bool madeP6Progress = _p6StallProgressAt == DateTime.MinValue
                    || curCovP6 >= _p6StallCov + 0.015f
                    || _killedBossIds.Count > _p6StallKills
                    || curAttacksP6 > _p6StallAttacks
                    || ctx.Mechanics.ActiveMechanic != null;
                if (madeP6Progress)
                {
                    _p6StallProgressAt = telNow;
                    _p6StallCov = curCovP6;
                    _p6StallKills = _killedBossIds.Count;
                    _p6StallAttacks = curAttacksP6;
                }
                else if ((telNow - _p6StallProgressAt).TotalSeconds >= 55.0)
                {
                    double stalledP6 = (telNow - _p6StallProgressAt).TotalSeconds;
                    ctx.Navigation.Stop(gc);
                    _p6StallProgressAt = telNow;
                    ctx.Log($"[Wave] P6 global stall watchdog ({stalledP6:F0}s no progress: decision={Decision}, status='{Status}', cov={curCovP6:P0}, pos=({playerPos.X:F0},{playerPos.Y:F0}), failed={_failedExploreTargets.Count}, doors={_rememberedBossDoors.Count}, attacks={curAttacksP6}) — exiting map cleanly");
                    Status = $"P6 stall >55s ({curCovP6:P0}) — exiting map";
                    return true;
                }
            }

            // Unkillable boss / heavy single-target watchdog: never spin for 5+ minutes around a
            // tanky/over-buffed/immune boss (e.g. Run #956 Blacksmith 324s / 1080 attacks).
            if (ctx.Combat.InCombat && ctx.Combat.BestTarget != null && ctx.Combat.BestTarget.IsValid && ctx.Combat.BestTarget.IsAlive)
            {
                var bt = ctx.Combat.BestTarget;
                bool isBossOrHeavySingle = bt.Rarity == ExileCore.Shared.Enums.MonsterRarity.Unique ||
                                           (ctx.Combat.NearbyMonsterCount <= 1 && ctx.Combat.WeightedDensity >= 7f);
                if (isBossOrHeavySingle)
                {
                    float curHp = bt.GetComponent<ExileCore.PoEMemory.Components.Life>()?.HPPercentage ?? 1f;
                    var btNow = DateTime.Now;
                    if (bt.Id != _singleTargetId)
                    {
                        _singleTargetId = bt.Id;
                        _singleTargetStart = btNow;
                        _singleTargetProgressAt = btNow;
                        _singleTargetBestHp = curHp;
                    }
                    else
                    {
                        if (curHp < _singleTargetBestHp - 0.05f)
                        {
                            _singleTargetBestHp = curHp;
                            _singleTargetProgressAt = btNow;
                        }
                        double elapsedSec = (btNow - _singleTargetStart).TotalSeconds;
                        double stalledSec = (btNow - _singleTargetProgressAt).TotalSeconds;
                        if (elapsedSec >= 45.0 || stalledSec >= 22.0)
                        {
                            ctx.Log($"[Wave] Unkillable boss/target '{bt.RenderName}' (id={bt.Id}, elapsed={elapsedSec:F0}s, stalled={stalledSec:F0}s, hp={curHp:P0}) — exiting map cleanly");
                            _singleTargetId = 0;
                            _singleTargetStart = DateTime.MinValue;
                            _singleTargetProgressAt = DateTime.MinValue;
                            Status = $"Unkillable boss ({elapsedSec:F0}s, {curHp:P0} HP) — exiting map";
                            return true;
                        }
                    }
                }
                else
                {
                    _singleTargetId = 0;
                }
            }
            else if (_singleTargetId != 0 && (DateTime.Now - _singleTargetProgressAt).TotalSeconds > 6.0)
            {
                _singleTargetId = 0;
            }

            // General stuck-in-combat pack watchdog: never spend 15+ minutes attacking an
            // unreachable/walled/immortal multi-monster pack (e.g. 5 monsters oscillating target priority).
            if (ctx.Combat.InCombat && ctx.Combat.NearbyMonsterCount > 0 && ctx.Mechanics.ActiveMechanic == null)
            {
                var pNow = DateTime.Now;
                int curCount = ctx.Combat.NearbyMonsterCount;
                bool movedFar = _packStallStart != DateTime.MinValue && Vector2.Distance(playerPos, _packStallAnchorPos) > 28f;
                if (_packStallStart == DateTime.MinValue || movedFar || curCount < _packStallBestCount)
                {
                    _packStallStart = pNow;
                    _packStallAnchorPos = playerPos;
                    _packStallBestCount = curCount;
                    if (movedFar) _packStallRescues = 0;
                }
                else
                {
                    double stalledSec = (pNow - _packStallStart).TotalSeconds;
                    if (_packStallRescues == 0 && stalledSec >= 35.0)
                    {
                        var bt = ctx.Combat.BestTarget;
                        Vector2 blCenter = bt != null && bt.IsValid ? bt.GridPosNum : playerPos;
                        float btDist = bt != null && bt.IsValid ? Vector2.Distance(playerPos, bt.GridPosNum) : -1f;
                        float btHp = bt != null && bt.IsValid ? (bt.GetComponent<ExileCore.PoEMemory.Components.Life>()?.HPPercentage ?? -1f) : -1f;
                        int blCount = ctx.Combat.BlacklistUnreachableNear(gc, blCenter, 45f, includeUnique: false);
                        ctx.Log($"[Wave] Combat pack stall ({stalledSec:F0}s at ({playerPos.X:F0},{playerPos.Y:F0}), count={curCount}, " +
                                $"target='{bt?.RenderName ?? "?"}' id={bt?.Id ?? 0} rarity={bt?.Rarity} dist={btDist:F0}g hp={btHp:P0}) — blacklisted {blCount} unreachable mob(s) & moving on");
                        _packStallRescues = 1;
                        _packStallStart = pNow;
                        ctx.Combat.InvalidateThreatScan();
                        ctx.Navigation.Stop(gc);
                        _forceReEval = true;
                    }
                    else if (_packStallRescues >= 1 && stalledSec >= 25.0)
                    {
                        var bt = ctx.Combat.BestTarget;
                        ctx.Log($"[Wave] Hard combat pack stall after rescue (count={curCount}, target='{bt?.RenderName ?? "?"}' id={bt?.Id ?? 0} path='{bt?.Path ?? ""}') — exiting map cleanly");
                        _packStallStart = DateTime.MinValue;
                        _packStallBestCount = int.MaxValue;
                        _packStallRescues = 0;
                        Status = "Stuck in combat pack — exiting map";
                        return true;
                    }
                }
            }
            else
            {
                _packStallStart = DateTime.MinValue;
                _packStallBestCount = int.MaxValue;
                _packStallRescues = 0;
            }

            return result == WaveTaskResult.ExitMap;
        }

        public void ResetMapTelemetry(BotContext ctx)
        {
            _phaseSeconds.Clear();
            _packStallStart = DateTime.MinValue;
            _packStallBestCount = int.MaxValue;
            _packStallRescues = 0;
            _lastPhaseTickAt = DateTime.MinValue;
            _lastTelemetryLogAt = DateTime.Now;
            ctx.Navigation.ResetTelemetry();
            ctx.Combat.ResetAttackTelemetry();
            BotInput.ResetUserMouseTelemetry();
            BotInput.ResetFastLootTelemetry();
            ctx.Perf.Reset();
        }

        public void LogMapTelemetry(BotContext ctx, string tag)
        {
            double Sec(string prefix)
            {
                double sum = 0;
                foreach (var kv in _phaseSeconds)
                {
                    if (kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        sum += kv.Value;
                }
                return sum;
            }

            double pSurv = Sec("P0:");
            double pModal = Sec("P1:");
            double pMech = Sec("P2:");
            double pComb = Sec("P3:");
            double pWorld = Sec("P4:");
            double pLoot = Sec("P5:");
            double pExpl = Sec("P6:");
            var tickStats = ctx.Perf.GetStats("bot.tickMs");
            var frameStats = ctx.Perf.GetStats("game.deltaMs");
            double estFps = frameStats.AvgMs > 0.1 ? 1000.0 / frameStats.AvgMs : 0.0;

            ctx.Log($"[Telemetry][{tag}] Phases(s): Surv={pSurv:F1} Modal={pModal:F1} Mech={pMech:F1} Combat={pComb:F1} World={pWorld:F1} Loot={pLoot:F1} Explore={pExpl:F1} | " +
                    $"Attacks={ctx.Combat.PrimaryAttackCastCount} Escape={ctx.Navigation.EscapeProbeCount} Repath={ctx.Navigation.RepathCount} | " +
                    $"MouseYield={BotInput.UserMouseYieldCount}x({BotInput.UserMouseYieldTotalSec:F1}s)");
            var topPerf = string.Join(", ", ctx.Perf.TopSections(3)
                .Where(s => s.Name != "bot.tickMs" && s.Name != "game.deltaMs")
                .Select(s => $"{s.Name}:{s.Stats.AvgMs:F1}/{s.Stats.P95Ms:F0}ms"));
            ctx.Log($"[Telemetry][{tag}] Move: walk={ctx.Navigation.WalkTickCount} wb={ctx.Navigation.WhirlingBladesCastCount} fd={ctx.Navigation.FlameDashCastCount} other={ctx.Navigation.OtherDashCastCount} | " +
                    $"DashRejectTop3=[{ctx.Navigation.FormatTopDashRejects(3)}] | MaxPath={ctx.Navigation.MaxPathfindMs}ms | " +
                    $"Tick={tickStats.AvgMs:F1}ms(p95={tickStats.P95Ms:F1}ms) Frame={frameStats.AvgMs:F1}ms(p95={frameStats.P95Ms:F1}ms,~{estFps:F0}fps) Top=[{topPerf}]");
            ctx.Log($"[Telemetry][{tag}] FastLoot: engine={BotInput.ActiveFastLootEngine} postMsg={BotInput.FastLootPostMsgClicks} restore={BotInput.FastLootRestoreClicks} fallback={BotInput.FastLootPostMsgAutoFallback} bgNav={BotInput.NoPhysicalMouseNavigation}");
            var abyssStats = ctx.Mechanics.GetMechanic<Mechanics.AbyssMechanic>();
            if (abyssStats != null && (abyssStats.MapEncountersDetected > 0 || abyssStats.MapChestsOpened > 0))
                ctx.Log($"[Abyss][MapStats][{tag}] {abyssStats.FormatMapStats()}");
        }

        // ── P0: Survival (TryDodge + urgent Strongbox escape always preempt combat, looting, and mechanics) ──
        private WaveTaskResult TickSurvivalTask(WaveTickFrame f)
        {
            if (TryDodge(f.Ctx, f.PlayerPos))
            {
                // P0 short-circuits P3:Combat — MUST still tick life/mana/utility flasks so the
                // character heals and refreshes defensive flasks during dodge walks & Strongbox retreat!
                f.Ctx.Combat.TickFlasks(f.Ctx.Game, f.Ctx.Settings.Build);
                return WaveTaskResult.Handled;
            }
            if (_worldActivation.CheckUrgentStrongboxEscape(f))
            {
                f.Ctx.Combat.TickFlasks(f.Ctx.Game, f.Ctx.Settings.Build, forceUtility: true);
                return WaveTaskResult.Handled;
            }
            return WaveTaskResult.Continue;
        }

        // ── P1: Modal Mechanic UI (Augury Fates panel / Harvest craft UI while HP is safe) ──
        private WaveTaskResult TickModalMechanicTask(WaveTickFrame f)
        {
            var active = f.Ctx.Mechanics.ActiveMechanic;
            if (active == null) return WaveTaskResult.Continue;

            bool isModal = (active is AuguryMechanic aug && aug.IsPanelOpenPhase) ||
                           (active is HarvestMechanic harv && harv.IsModalCraftPhase);
            if (!isModal) return WaveTaskResult.Continue;

            // Even a modal UI panel yields to combat if HP drops sharply!
            if (f.Ctx.Combat.EffectiveHpPercent < 0.68f)
                return WaveTaskResult.Continue;

            return RunActiveMechanicTick(f.Ctx);
        }

        // ── P2: Active Mechanic execution (with safe cooperative en-route activation/loot on distant walks) ──
        private WaveTaskResult TickActiveMechanicTask(WaveTickFrame f)
        {
            var ctx = f.Ctx;
            var active = ctx.Mechanics.ActiveMechanic;
            if (active == null)
            {
                _lastActiveMechanic = null;
                return WaveTaskResult.Continue;
            }

            // While walking to a distant Augury Cauldron or Harvest Chest, opportunistically grab safe
            // Altars, Shrines, or valuable loot (>= 2c) using the dedicated modules and shared SafetyGuard.
            if (!f.AtlasBossRush)
            {
                var augWalk = active as AuguryMechanic;
                var harvWalk = active as HarvestMechanic;
                bool isWalkingToObj = (augWalk != null && augWalk.IsWalkingToCauldron) ||
                                      (harvWalk != null && harvWalk.IsWalkingToChest);
                if (isWalkingToObj)
                {
                    float distToFarObj = augWalk != null
                        ? augWalk.CurrentTargetDistance(f.PlayerPos)
                        : harvWalk!.CurrentTargetDistance(f.PlayerPos);

                    void TouchObjTimer()
                    {
                        augWalk?.TouchPhaseTimer();
                        _clearPlan.TouchProgress();
                    }

                    void YieldFarWalk()
                    {
                        augWalk?.RememberCurrentCauldron();
                        ctx.Mechanics.YieldActive();
                        _lastActiveMechanic = null;
                        _forceReEval = true;
                    }

                    var routeWorld = _worldActivation.TryCooperativeActivation(
                        f, _lootPickup.HasPending, distToFarObj, active.Name, TouchObjTimer, YieldFarWalk);
                    if (routeWorld != WaveTaskResult.Continue)
                        return routeWorld;

                    var routeLoot = _lootPickup.TryCooperativeRouteLoot(f, active.Name, TouchObjTimer);
                    if (routeLoot != WaveTaskResult.Continue)
                        return routeLoot;

                    // Do not blindly sprint through melee/close packs while walking to a distant Cauldron/Chest:
                    // yield this tick to Combat/CloseHostileKite while keeping the mechanic active and timer fresh.
                    if (distToFarObj > 24f &&
                        !ctx.Interaction.IsBusy &&
                        (f.Safety.HasMeleeAmbush || (f.Safety.LiveHostileCount > 0 && f.Safety.NearestLiveMobDist <= 32f)))
                    {
                        TouchObjTimer();
                        return WaveTaskResult.Continue;
                    }
                }

                // Also never stand still trying to click a Cauldron, loot a Legion, or walk through melee mobs
                // while hostiles are hitting us at <= 19g — yield to P3 Combat + CloseHostileBlink (Q)!
                var legActive = active as LegionMechanic;
                if ((augWalk != null && !augWalk.IsPanelOpenPhase ||
                     (f.IsRanged && legActive != null && legActive.IsPostCombatPhase) ||
                     (f.IsRanged && active.Name == "Harvest" &&
                      !string.Equals(ctx.Game.Area?.CurrentArea?.Name, "The Sacred Grove", StringComparison.OrdinalIgnoreCase))) &&
                    !ctx.Interaction.IsBusy && f.Safety.HasMeleeAmbush)
                {
                    augWalk?.TouchPhaseTimer();
                    _clearPlan.TouchProgress();
                    return WaveTaskResult.Continue;
                }
            }

            return RunActiveMechanicTick(ctx);
        }

        private WaveTaskResult RunActiveMechanicTick(BotContext ctx)
        {
            var gc = ctx.Game;
            _clearPlan.TouchProgress();
            if (!ReferenceEquals(_lastActiveMechanic, ctx.Mechanics.ActiveMechanic))
            {
                _lastActiveMechanic = ctx.Mechanics.ActiveMechanic;
                if (ctx.Interaction.IsBusy)
                {
                    ctx.Interaction.Cancel(gc);
                    _lootPickup.ClearPendingState();
                    _worldActivation.ClearPendingId();
                }
                ctx.Combat.SuppressTargetedSkills = false;
                ctx.Combat.SuppressPositioning = false;
            }

            using var _s = ctx.Perf.SectionScope("mechanic.tickActive");
            var mechResult = ctx.Mechanics.TickActive(ctx);
            if (mechResult == MechanicResult.InProgress)
            {
                Status = $"Mechanic: {ctx.Mechanics.ActiveMechanic!.Name} — {ctx.Mechanics.ActiveMechanic.Status}";
                Decision = "Mechanic";
                return WaveTaskResult.Handled;
            }
            _lastActiveMechanic = null;
            // Mechanic just ended/yielded — force immediate fresh combat scan & brake walk before Explore
            ctx.Combat.InvalidateThreatScan();
            if (ctx.Navigation.IsNavigating)
                ctx.Navigation.Stop(gc);
            return WaveTaskResult.Continue;
        }

        // ── P3: Unified Combat, Density Engagement & Ranged Kiting (ALWAYS BEFORE WorldActivation & LootPickup!) ──
        private WaveTaskResult TickCombatTask(WaveTickFrame f)
        {
            var ctx = f.Ctx;
            var gc = ctx.Game;
            var playerPos = f.PlayerPos;
            var config = f.Config;
            var safety = f.Safety;
            bool isRangedBuild = f.IsRanged;

            // Unified pre-combat safety abort: immediately cancel any in-progress Loot, Gold, OR Shrine/Strongbox
            // interaction using the shared InteractionSafetyGuard so CombatSystem fires Frostblink (Q) & attacks
            // on THIS VERY TICK instead of dying mid-click!
            if (ctx.Interaction.IsBusy)
            {
                bool lootAbortNeeded = safety.EffectiveHpPercent < 0.65f ||
                    (safety.DodgeUrgent &&
                     (safety.IsGroundUnsafe || safety.EffectiveHpPercent < 0.90f || safety.NearestLiveMobDist <= 60f));
                if (_lootPickup.HasPending && lootAbortNeeded)
                {
                    string mobDistStr = safety.NearestLiveMobDist < 10000f ? $"{safety.NearestLiveMobDist:F0}g" : "none";
                    _lootPickup.CancelPending(ctx,
                        $"[Combat] Aborted pending loot/gold (mobDist={mobDistStr}, groundUnsafe={safety.IsGroundUnsafe}, hp={safety.EffectiveHpPercent:P0})");
                }
                else if (_worldActivation.HasPending &&
                         (_worldActivation.PendingIsStrongbox ? safety.ShouldAbortWorldClick : safety.ShouldAbortQuickClick))
                {
                    string mobDistStr = safety.NearestLiveMobDist < 10000f ? $"{safety.NearestLiveMobDist:F0}g" : "none";
                    bool retreatedFromBox = _worldActivation.CancelPending(ctx);
                    ctx.Log($"[Combat] Aborted pending world activation (mobDist={mobDistStr}, hp={safety.EffectiveHpPercent:P0})");
                    if (retreatedFromBox)
                        return WaveTaskResult.Handled;
                }
            }

            // Priority Shrine preemption over normal combat (especially Divine Shrine making packs invulnerable!):
            // Only yields to P0:Survival dodge or critical HP (< 62%).
            if (!ctx.Interaction.IsBusy && _worldActivation.TryPreemptCombatForShrine(f) == WaveTaskResult.Handled)
                return WaveTaskResult.Handled;

            // ── 2. Combat fires continuously ──
            // Skipped above when mechanic is active — mechanics call combat.Tick() themselves
            // with their own SuppressPositioning logic (e.g., Ultimatum uses LeashAnchor).
            // When PauseDensity is active, allow combat positioning so close-range builds
            // (RF, melee) can reposition into packs. Otherwise suppress as before.
            // Interaction in flight always wins: combat must not move the character while
            // InteractionSystem is navigating/clicking an item or world entity.
            var hasDensityEngagement = config.PauseDensity > 0 ||
                ctx.Settings.Farming.MinPackDensity.Value > 0;
            if (ctx.Interaction.IsBusy)
                ctx.Combat.SuppressPositioning = true;
            else if (hasDensityEngagement)
                ctx.Combat.SuppressPositioning = false;
            else
                ctx.Combat.SuppressPositioning = config.SuppressCombatPositioning;
            ctx.Combat.SuppressTargetedSkills = ctx.Interaction.IsBusy;
            // In AtlasBossRush transit (outside Boss Arena and not within 95g of a live Map Boss),
            // let CombatSystem skip Cyclone on 1-6 scattered trash mobs at high HP so Leap Slam /
            // Frostblink / Move rocket straight to the boss room (~1 min maps).
            bool bossNearPlayer = false;
            if (AtlasBossRush && !_inBossArena)
            {
                var nearBoss = FindNearestAliveUnique(ctx, playerPos);
                if (nearBoss != null && Vector2.Distance(playerPos, nearBoss.GridPosNum) <= 95f)
                    bossNearPlayer = true;
            }
            ctx.Combat.BossRushMode = AtlasBossRush && !_inBossArena && !bossNearPlayer;
            using (ctx.Perf.SectionScope("combat.tick"))
                ctx.Combat.Tick(ctx);

            // ── 2b. Density-gated pack engagement ──
            // In AtlasBossRush, blast straight through small packs with Leap Slam / Frostblink,
            // only pausing to spin Cyclone on genuinely dense blocking packs (>= 7 mobs / w >= 10),
            // HP drops (< 80% -> instant Overleech & Fortify), Boss Arena, or the Map Boss itself.
            var pauseDensity = config.PauseDensity > 0
                ? config.PauseDensity
                : ctx.Settings.Farming.MinPackDensity.Value;
            if (AtlasBossRush && !_inBossArena)
                pauseDensity = ctx.Combat.EffectiveHpPercent < 0.80f ? Math.Min(Math.Max(pauseDensity, 5), 6) : Math.Max(pauseDensity, 10);
            else if (ctx.Settings.Farming.PrioritizeBossCompletion.Value && pauseDensity > 0 && !_inBossArena)
                pauseDensity = Math.Max(pauseDensity, 10);

            bool rareDetour = false;
            Vector2? rareDetourTarget = null;
            if (ctx.Settings.Farming.DetourForRares.Value || AtlasBossRush)
            {
                var maxDetour = AtlasBossRush ? 160f : ctx.Settings.Farming.MaxDetourDistance.Value;

                // (a) in-combat fast path
                if (ctx.Combat.BestTarget != null && ctx.Combat.InCombat)
                {
                    var rarity = ctx.Combat.BestTarget.Rarity;
                    bool wantRarity = AtlasBossRush
                        ? rarity == ExileCore.Shared.Enums.MonsterRarity.Unique
                        : (rarity == ExileCore.Shared.Enums.MonsterRarity.Rare ||
                           rarity == ExileCore.Shared.Enums.MonsterRarity.Unique);
                    if (wantRarity)
                    {
                        var distToTarget = Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum);
                        if (distToTarget <= maxDetour)
                        {
                            rareDetour = true;
                            rareDetourTarget = ctx.Combat.BestTarget.GridPosNum;
                        }
                    }
                }

                // (b) awareness path — in AtlasBossRush, ONLY pull toward Unique bosses (never sideways Rares!)
                if (!rareDetour)
                {
                    Entity? bestAnchor = null;
                    float bestScore = 0f;
                    foreach (var m in ctx.Entities.Monsters)
                    {
                        if (!m.IsAlive || !m.IsHostile || !m.IsTargetable) continue;
                        if (CombatSystem.IsMonsterInvulnerable(m)) continue;
                        var r = m.Rarity;
                        if (AtlasBossRush)
                        {
                            if (!IsMapBossCandidate(m)) continue;
                        }
                        else if (r != ExileCore.Shared.Enums.MonsterRarity.Rare &&
                                 r != ExileCore.Shared.Enums.MonsterRarity.Unique)
                        {
                            continue;
                        }
                        var mg = new Vector2(m.GridPosNum.X, m.GridPosNum.Y);
                        var d = Vector2.Distance(playerPos, mg);
                        if (d > maxDetour) continue;
                        float w = r == ExileCore.Shared.Enums.MonsterRarity.Unique ? 25f : 10f;
                        w -= d * 0.05f;
                        if (w > bestScore) { bestScore = w; bestAnchor = m; }
                    }
                    if (bestAnchor != null)
                    {
                        var anchorPos = new Vector2(bestAnchor.GridPosNum.X, bestAnchor.GridPosNum.Y);
                        if (AtlasBossRush)
                        {
                            rareDetour = true;
                            rareDetourTarget = anchorPos;
                        }
                        else
                        {
                            Vector2 sum = Vector2.Zero;
                            float wSum = 0f;
                            foreach (var m in ctx.Entities.Monsters)
                            {
                                if (!m.IsAlive || !m.IsHostile || !m.IsTargetable) continue;
                                if (CombatSystem.IsMonsterInvulnerable(m)) continue;
                                var r = m.Rarity;
                                if (r != ExileCore.Shared.Enums.MonsterRarity.Rare &&
                                    r != ExileCore.Shared.Enums.MonsterRarity.Unique) continue;
                                var mg = new Vector2(m.GridPosNum.X, m.GridPosNum.Y);
                                if (Vector2.Distance(mg, anchorPos) > 25f) continue;
                                float w = r == ExileCore.Shared.Enums.MonsterRarity.Unique ? 25f : 10f;
                                sum += mg * w;
                                wSum += w;
                            }
                            rareDetour = true;
                            rareDetourTarget = wSum > 0 ? sum / wSum : anchorPos;
                        }
                    }
                }
            }

            // In AtlasBossRush, keep 100% Fortify + Overleech uptime against Rares, packs >= 4 mobs,
            // or any HP dip (< 90%), while skipping 1-3 scattered white stragglers at full HP!
            bool closeThreat;

            if (isRangedBuild && !AtlasBossRush)
            {
                // True long-range bow clearing: STOP walking forward the moment ANY hostile pack
                // enters bow range (<= 66g) so Elemental Hit deletes screens from 45-66g away
                // instead of running into 1-3 mob packs and pulling melee trains onto ourselves!
                float nearestDist = ctx.Combat.NearestMonsterPos.HasValue
                    ? Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value)
                    : float.MaxValue;
                bool importantTarget = ctx.Combat.BestTarget != null &&
                    (ctx.Combat.BestTarget.Rarity == ExileCore.Shared.Enums.MonsterRarity.Rare ||
                     ctx.Combat.BestTarget.Rarity == ExileCore.Shared.Enums.MonsterRarity.Unique) &&
                    Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum) <= 75f;
                bool realPack = ctx.Combat.NearbyMonsterCount >= 3 ||
                    (pauseDensity > 0 && ctx.Combat.WeightedDensity >= pauseDensity);
                closeThreat = ctx.Combat.InCombat && (
                    importantTarget ||
                    realPack ||
                    nearestDist <= 66f ||
                    ctx.Combat.EffectiveHpPercent < 0.88f);
            }
            else if (AtlasBossRush && !_inBossArena && !rareDetour && !bossNearPlayer)
            {
                float nearestDist = ctx.Combat.NearestMonsterPos.HasValue
                    ? Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value)
                    : float.MaxValue;
                bool nearbyRare = ctx.Combat.BestTarget?.Rarity == ExileCore.Shared.Enums.MonsterRarity.Rare &&
                    Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum) <= (isRangedBuild ? 58f : 32f);
                closeThreat = ctx.Combat.InCombat && (
                    nearbyRare ||
                    (ctx.Combat.EffectiveHpPercent < 0.90f && nearestDist <= (isRangedBuild ? 66f : 46f)) ||
                    ((ctx.Combat.NearbyMonsterCount >= 4 || ctx.Combat.WeightedDensity >= 5) && nearestDist <= (isRangedBuild ? 54f : 28f)));
            }
            else
            {
                closeThreat = ctx.Combat.InCombat &&
                    ctx.Combat.NearestMonsterPos.HasValue &&
                    Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value) <= (isRangedBuild ? 64f : 34f);
            }

            bool lootGuardEngage = false;
            if (safety.HasNearbyHostile && ctx.Loot.HasLootNearby)
            {
                foreach (var c in ctx.Loot.Candidates)
                {
                    if (!c.IsGold && c.Distance <= 75f)
                    {
                        lootGuardEngage = true;
                        break;
                    }
                }
            }

            bool denseEnough = closeThreat || lootGuardEngage || (pauseDensity > 0 && ctx.Combat.InCombat &&
                ctx.Combat.WeightedDensity >= pauseDensity);

            if (denseEnough || rareDetour)
            {
                if (!_engagedInCombat)
                    _engageStartTime = DateTime.Now;
                _engagedInCombat = true;
            }
            if (_engagedInCombat && !ctx.Combat.InCombat)
                _engagedInCombat = false; // Pack cleared — release

            // For Ranged run-and-gun: once the real pack/rare is gone (!closeThreat), release _engagedInCombat
            // after 0.7s instead of stalling chasing 1 stray white skeleton at 95g!
            double maxEngageSec = (AtlasBossRush && !_inBossArena && !rareDetour && ctx.Combat.EffectiveHpPercent >= 0.88f)
                ? 3.5
                : (isRangedBuild && !rareDetour ? 0.7 : 15.0);
            if (_engagedInCombat && !closeThreat && (DateTime.Now - _engageStartTime).TotalSeconds > maxEngageSec)
                _engagedInCombat = false;

            // ── 2b-portal. Drop a safety portal once per map right before Boss / Boss Arena ──
            if (TryDropSafetyPortalBeforeBoss(ctx, playerPos))
                return WaveTaskResult.Handled;

            // Awareness-range detour: rare/unique visible but we're NOT yet InCombat.
            if (rareDetour && !ctx.Combat.InCombat && rareDetourTarget.HasValue && !ctx.Interaction.IsBusy)
            {
                float distToRare = Vector2.Distance(playerPos, rareDetourTarget.Value);
                float nearestMobForRare = ctx.Combat.NearestMonsterPos.HasValue
                    ? Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value)
                    : float.MaxValue;
                if (!isRangedBuild || (distToRare > 62f && nearestMobForRare > 62f))
                {
                    ctx.Combat.ForceReleaseChannel();
                    ctx.Navigation.MoveToward(gc, rareDetourTarget.Value);
                    Status = $"Approaching rare/unique cluster ({distToRare:F0}g)";
                    Decision = $"RareDetour @ ({rareDetourTarget.Value.X:F0},{rareDetourTarget.Value.Y:F0})";
                    return WaveTaskResult.Handled;
                }
            }

            if (!isRangedBuild && ctx.Combat.IsChanneling && ctx.Combat.InCombat && ctx.Combat.HasWalkableThreat && !ctx.Interaction.IsBusy)
            {
                var combatTarget = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                if (Vector2.Distance(playerPos, _channelOrbitLastPos) > 1.5f)
                {
                    _channelOrbitLastPos = playerPos;
                    _channelOrbitStuckSince = DateTime.Now;
                }
                else if (_channelOrbitStuckSince == DateTime.MinValue)
                {
                    _channelOrbitStuckSince = DateTime.Now;
                }
                else if ((DateTime.Now - _channelOrbitStuckSince).TotalSeconds >= 2.5 &&
                         Vector2.Distance(playerPos, combatTarget) > 12f)
                {
                    ctx.Combat.ForceReleaseChannel();
                    _channelOrbitStuckSince = DateTime.Now;
                    ctx.Navigation.NavigateTo(gc, combatTarget);
                    Status = "Channel stuck at wall — repathing around obstacle";
                    Decision = $"ChannelUnstick @ ({combatTarget.X:F0},{combatTarget.Y:F0})";
                    return WaveTaskResult.Handled;
                }

                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                Status = $"Engaging [ChannelOrbit]: ({ctx.Combat.NearbyMonsterCount} monsters)";
                Decision = $"ChannelOrbit @ ({combatTarget.X:F0},{combatTarget.Y:F0})";
                return WaveTaskResult.Handled;
            }
            _channelOrbitStuckSince = DateTime.MinValue;

            // Instant on-sight Shrine (<= 36g) & visible Eldritch Altar (<= 48g) grab even during ranged combat
            // (only when no melee ambush < 19g, ground is safe, and HP >= 72%).
            if (!ctx.Interaction.IsBusy && _worldActivation.TryInstantQuickActivationDuringCombat(f) == WaveTaskResult.Handled)
                return WaveTaskResult.Handled;

            if (_engagedInCombat && ctx.Combat.InCombat)
            {
                if (ctx.Interaction.IsBusy)
                {
                    if (_lootPickup.HasPending && safety.ShouldAbortLootOrGold)
                        _lootPickup.CancelPending(ctx);
                    else if (_worldActivation.HasPending &&
                             (_worldActivation.PendingIsStrongbox ? safety.ShouldAbortWorldClick : safety.ShouldAbortQuickClick))
                    {
                        if (_worldActivation.CancelPending(ctx))
                            return WaveTaskResult.Handled;
                    }
                }

                // Melee-only opportunistic pack loot while fighting a lone trash mob (skipped completely for Ranged
                // to save CPU on loot scans during combat!)
                if (!isRangedBuild &&
                    ctx.Combat.EffectiveHpPercent >= 0.85f &&
                    ctx.Combat.NearbyMonsterCount <= 1 &&
                    !ctx.Combat.IsChanneling &&
                    !ctx.Interaction.IsBusy)
                {
                    _lootPickup.ScanIfDue(ctx);
                    if (ctx.Loot.HasLootNearby)
                    {
                        var (_, candidate) = ctx.Loot.PickupNext(ctx.Interaction, ctx.Navigation);
                        if (candidate != null && ctx.Interaction.IsBusy)
                        {
                            _lootPickup.LootTracker.SetPending(candidate.Entity.Id, candidate.ItemName, candidate.ChaosValue);
                            Status = $"Pack loot: {candidate.ItemName}";
                        }
                    }
                }

                if (!ctx.Interaction.IsBusy)
                {
                    var combatTarget = ctx.Combat.DenseClusterCenter;
                    if (ctx.Combat.BestTarget != null &&
                        Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum) < Vector2.Distance(playerPos, combatTarget))
                    {
                        combatTarget = ctx.Combat.BestTarget.GridPosNum;
                    }

                    if (isRangedBuild)
                    {
                        // CRITICAL (3.30 Glass-Cannon Dunes Guide): balanced kite/blink breakout so bow keeps
                        // shooting & leeching at mid-range (30-68g) instead of panic-blinking at 38g with 0 DPS!
                        bool rangedMeleeDanger = !AtlasBossRush &&
                            (safety.HasMeleeAmbush ||
                             safety.NearestLiveMobDist <= 28f ||
                             (safety.LiveHostileCount >= 3 && safety.NearestLiveMobDist <= 34f) ||
                             (_trackedBossPositions.Count > 0 && safety.NearestLiveMobDist <= 44f) ||
                             (safety.HasCloseHostile && safety.EffectiveHpPercent < 0.78f));
                        if (!rangedMeleeDanger)
                        {
                            float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.15f);
                            float distToBest = ctx.Combat.BestTarget != null
                                ? Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum)
                                : float.MaxValue;
                            bool canShootFromHere = ctx.Combat.BestTarget != null &&
                                ctx.Combat.BestTargetHasLOS && distToBest <= maxShootRange;

                            if (canShootFromHere)
                            {
                                if (ctx.Navigation.IsNavigating)
                                {
                                    if (ctx.Combat.WantsToMove)
                                        ctx.Navigation.ClearPath();
                                    else
                                        ctx.Navigation.Stop(gc);
                                }
                            }
                            else if (ctx.Combat.WantsToMove && ctx.Combat.BestTargetHasLOS)
                            {
                                if (ctx.Navigation.IsNavigating)
                                    ctx.Navigation.ClearPath();
                            }
                            else
                            {
                                ctx.Combat.ForceReleaseChannel();
                                float nearestMobDistNow = ctx.Combat.NearestMonsterPos.HasValue
                                    ? Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value)
                                    : float.MaxValue;
                                bool moveIsRetreatOrStrafe = ctx.Combat.WantsToMove;
                                // Never force Stop() when mobs are approaching inside 54g unless we actively have a shot
                                // and the nearest mob is still outside safe kite range (> 38g).
                                if (!moveIsRetreatOrStrafe && nearestMobDistNow > 38f && nearestMobDistNow <= 54f && canShootFromHere)
                                {
                                    if (ctx.Navigation.IsNavigating)
                                        ctx.Navigation.Stop(gc);
                                }
                                else
                                {
                                    var moveTarget = moveIsRetreatOrStrafe ? ctx.Combat.MoveTargetGrid : combatTarget;
                                    var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
                                    bool clearWalk = pfGrid == null || Pathfinding.HasLineOfSight(pfGrid, playerPos, moveTarget);
                                    if (clearWalk && ctx.Combat.BestTargetHasLOS && Vector2.Distance(playerPos, moveTarget) > maxShootRange * 0.88f)
                                    {
                                        if (ctx.Navigation.IsNavigating)
                                            ctx.Navigation.Stop(gc);
                                        ctx.Navigation.MoveToward(gc, moveTarget);
                                    }
                                    else if (!ctx.Navigation.IsNavigating ||
                                             (DateTime.Now - _lastExplorePath).TotalMilliseconds >= 600)
                                    {
                                        ctx.Navigation.NavigateTo(gc, moveTarget);
                                        _lastExplorePath = DateTime.Now;
                                    }
                                }
                            }

                            var reason = rareDetour ? "rare/unique detour" : $"pack (w={ctx.Combat.WeightedDensity})";
                            Status = $"Engaging [RangedKite]: {reason} ({ctx.Combat.NearbyMonsterCount} monsters)";
                            Decision = $"RangedKite @ ({combatTarget.X:F0},{combatTarget.Y:F0})";
                            return WaveTaskResult.Handled;
                        }
                    }
                    else
                    {
                        if (!ctx.Combat.IsChanneling)
                        {
                            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
                            bool clearWalk = pfGrid == null || Pathfinding.HasLineOfSight(pfGrid, playerPos, combatTarget);
                            if (clearWalk)
                            {
                                ctx.Navigation.MoveToward(gc, combatTarget);
                            }
                            else if (!ctx.Navigation.IsNavigating ||
                                     (DateTime.Now - _lastExplorePath).TotalMilliseconds >= 700)
                            {
                                ctx.Navigation.NavigateTo(gc, combatTarget);
                                _lastExplorePath = DateTime.Now;
                            }
                        }

                        var reason = rareDetour ? "rare/unique detour" : $"pack (w={ctx.Combat.WeightedDensity})";
                        var modeTag = ctx.Combat.IsChanneling ? " [ChannelOrbit]" : "";
                        Status = $"Engaging{modeTag}: {reason} ({ctx.Combat.NearbyMonsterCount} monsters)";
                        Decision = $"PackEngage{modeTag} @ ({combatTarget.X:F0},{combatTarget.Y:F0})";
                        return WaveTaskResult.Handled;
                    }
                }
                else
                {
                    Status = $"In pack, looting ({ctx.Combat.NearbyMonsterCount} monsters)";
                    Decision = "InPack+Loot";
                }
            }

            // Ranged Close-Hostile Emergency Guard: since Explore now stops at 66g to shoot from afar,
            // only break out of shooting to blink/retreat when fast mobs actually breach close range
            // (<= 20g, 4+ mobs <= 24g, or HP < 76% with close hostile). Always honor a 750ms shot window
            // after blinking (when > 15g and HP >= 74%) so Elemental Hit deletes & leeches chasers instead
            // of looping CloseHostileBlink with 0 attacks!
            // Ranged Close-Hostile Emergency Guard (3.30 Stutter-Stepping):
            // NEVER lock out shooting when mobs are <= 20g or HP dips — walking silently without
            // firing loses 100% of Life Leech & Freeze/Shatter and dies even to 1 chaser!
            // Instead: instant Frostblink -> 550ms guaranteed shot window; when blink is on CD,
            // strictly alternate 220ms kite step <-> 380ms Elemental Hit volley!
            var nowKite = DateTime.Now;
            // Verify whether the previous instant Frostblink (Q) actually displaced the player.
            // If Q failed (wall/stun/input drop), cancel the 550ms post-blink shot window immediately and log it.
            if (_pendingCloseBlinkAt != DateTime.MinValue &&
                (nowKite - _pendingCloseBlinkAt).TotalMilliseconds >= 90)
            {
                float displaced = Vector2.Distance(playerPos, _pendingCloseBlinkStartPos);
                bool blinkOk = displaced >= 8f;
                if (!blinkOk)
                    _closeKiteShootUntil = DateTime.MinValue;
                ctx.Log($"[CloseBlink] displaced={displaced:F1}g (ok={blinkOk}) from=({_pendingCloseBlinkStartPos.X:F0},{_pendingCloseBlinkStartPos.Y:F0}) now=({playerPos.X:F0},{playerPos.Y:F0}) mobDist={safety.NearestLiveMobDist:F0}g hp={safety.EffectiveHpPercent:P0}");
                _pendingCloseBlinkAt = DateTime.MinValue;
            }

            // Only cut short the post-blink shot window when an instant blink (Q) IS ACTUALLY READY
            // and danger is lethal (<= 20g or HP < 72% with mob <= 32g) — never interrupt DPS/Leech
            // just to walk blindly while blink is on cooldown!
            bool instantBlinkReadyNow = ctx.Navigation.MovementSkills.Any(ms =>
                SafeSkillHelper.IsInstant(ms.ActorSkill) &&
                SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false) &&
                !SafeSkillHelper.IsOnCooldown(ms.ActorSkill));
            bool lethalShotInterrupt = instantBlinkReadyNow &&
                (safety.NearestLiveMobDist <= 20f ||
                 (safety.EffectiveHpPercent < 0.72f && safety.NearestLiveMobDist <= 32f));
            bool inPostBlinkShotWindow = nowKite < _closeKiteShootUntil && !lethalShotInterrupt;
            if (isRangedBuild && !AtlasBossRush && !ctx.Interaction.IsBusy && !inPostBlinkShotWindow &&
                (safety.NearestLiveMobDist <= 32f ||
                 (safety.LiveHostileCount >= 3 && safety.NearestLiveMobDist <= 40f) ||
                 (safety.HasCloseHostile && safety.EffectiveHpPercent < 0.82f)))
            {
                // Always pop flasks early when mobs breach close range or HP dips
                if (safety.EffectiveHpPercent < 0.88f || safety.NearestLiveMobDist <= 40f)
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);

                // First priority when mobs close in: STRICTLY instant Frostblink (Q) only!
                // NEVER use slow non-instant Blink Arrow (W) in emergency close-hostile evade —
                // standing still for 0.5-0.7s during W cast animation kills ranged builds.
                bool needInstantBlink = safety.NearestLiveMobDist <= 32f ||
                    (safety.LiveHostileCount >= 3 && safety.NearestLiveMobDist <= 40f) ||
                    safety.EffectiveHpPercent < 0.82f;
                MovementSkillInfo? kiteBlink = null;
                if (needInstantBlink)
                {
                    foreach (var ms in ctx.Navigation.MovementSkills)
                    {
                        if (!SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false)) continue;
                        if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                        if (SafeSkillHelper.IsInstant(ms.ActorSkill)) { kiteBlink = ms; break; }
                    }
                }

                // SINGLE MOTION OWNER FIX: when instant blink (Q) is on cooldown, ONLY stop to fire
                // if the nearest mob is STILL beyond 22g (never stand still at 5-7g getting melee-shot!).
                if (kiteBlink == null && ctx.Combat.InCombat && safety.NearestLiveMobDist > 22f)
                {
                    if (!ctx.Combat.WantsToMove && ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    _lastCloseKiteStepAt = nowKite;
                    _closeKiteShootUntil = nowKite.AddMilliseconds(380);
                    Status = $"Ranged stutter-step volley ({safety.NearestLiveMobDist:F0}g, {safety.LiveHostileCount} mobs)";
                    Decision = "CloseHostileFight";
                    return WaveTaskResult.Handled;
                }

                ctx.Combat.InvalidateThreatScan();
                // Flee away from the CENTROID of all nearby hostiles (<= 42g), not just the single
                // closest mob — prevents blinking straight into the rest of a 20+ mob Harvest/Dunes swarm!
                var mobCentroid = safety.NearestLiveMobPos;
                var sumPos = Vector2.Zero;
                int sumCount = 0;
                foreach (var mp in ctx.Threat.NearbyMobPositions)
                {
                    if (Vector2.DistanceSquared(playerPos, mp) <= 42f * 42f)
                    {
                        sumPos += mp;
                        sumCount++;
                    }
                }
                if (sumCount > 0)
                    mobCentroid = sumPos / sumCount;

                var awayVec = playerPos - mobCentroid;
                var awayDir = awayVec.LengthSquared() > 0.5f ? Vector2.Normalize(awayVec) : new Vector2(1f, 0f);
                var retreatSpot = playerPos + awayDir * 36f;
                var pfGuard = gc.IngameState?.Data?.RawFramePathfindingData;
                if (pfGuard != null && pfGuard.Length > 0 && pfGuard[0].Length > 0)
                {
                    var opt = new TacticalSafety.EvalOptions
                    {
                        PlayerPos = playerPos,
                        PreferredDir = awayDir,
                        HazardCenter = mobCentroid,
                        MobAvoidanceWeight = 2.6f,
                        HazardWeight = 3.0f,
                        RequireWalkLos = kiteBlink == null,
                        MinWalkCell = 2,
                        ExtraPenalty = spot => EvaluateRangedLandingPenalty(ctx, spot),
                    };
                    var safeSpot = TacticalSafety.FindSafestSpot(
                        pfGuard, ctx.Threat, ctx.Threat.NearbyMobPositions, 36f, in opt);
                    if (safeSpot.HasValue)
                        retreatSpot = safeSpot.Value;
                }

                bool blinkedOut = false;
                if (kiteBlink != null)
                {
                    ctx.Combat.ForceReleaseChannel();
                    var winRect = gc.Window.GetWindowRectangle();
                    var scr = NavigationSystem.ClampWalkScreenPoint(
                        Pathfinding.GridToScreen(gc, retreatSpot), winRect.Width, winRect.Height);
                    var absPos = new Vector2(winRect.X + scr.X, winRect.Y + scr.Y);
                    bool isInst = SafeSkillHelper.IsInstant(kiteBlink.ActorSkill);
                    if (BotInput.ForceCursorPressKey(absPos, kiteBlink.Key, instantSkill: isInst))
                    {
                        kiteBlink.LastUsedAt = nowKite;
                        _lastCloseKiteStepAt = nowKite;
                        _closeKiteShootUntil = nowKite.AddMilliseconds(550);
                        _pendingCloseBlinkStartPos = playerPos;
                        _pendingCloseBlinkAt = nowKite;
                        blinkedOut = true;
                    }
                }
                if (!blinkedOut && !BotInput.IsCursorLocked)
                {
                    if (safety.HasMeleeAmbush && BotInput.NextActionAt > nowKite)
                        BotInput.NextActionAt = DateTime.MinValue;
                    if (BotInput.CanAct)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        ctx.Navigation.MoveToward(gc, retreatSpot);
                        _lastCloseKiteStepAt = nowKite;
                    }
                }
                Status = $"Ranged close-hostile evade ({safety.NearestLiveMobDist:F0}g, {safety.LiveHostileCount} mobs)";
                Decision = blinkedOut ? "CloseHostileBlink" : "CloseHostileKite";
                return WaveTaskResult.Handled;
            }
            if (inPostBlinkShotWindow && isRangedBuild && !AtlasBossRush && ctx.Combat.InCombat)
            {
                // Keep pipeline ownership inside Combat during the post-blink shot window
                // so LootPickup / Explore never hijack the bow mid-volley!
                return WaveTaskResult.Handled;
            }
            if (!inPostBlinkShotWindow)
            {
                _lastCloseKiteStepAt = DateTime.MinValue;
                _closeKiteShootUntil = DateTime.MinValue;
            }

            return WaveTaskResult.Continue;
        }

        // ── P6: Dormant Waking, Boss Transition Clicks, Mechanic Detection & Exploration/Boss ──
        private WaveTaskResult TickExploreAndBossTask(WaveTickFrame f)
        {
            var ctx = f.Ctx;
            var gc = ctx.Game;
            var playerPos = f.PlayerPos;
            bool isRangedBuild = f.IsRanged;

            // ── 2c. Approach dormant monsters (alive but not yet targetable) ──
            // Skipped during AtlasBossRush (we never waste 12s waking white dormant Rhoas/skeletons —
            // burrowed Map Bosses like Tunneltrap are woken directly by the AtlasBossRush fast path!).
            // Also skip when the dormant monster is right next to an uninvoked Augury Boss Altar
            // (it's a stasis-frozen map boss that CANNOT wake from walking next to it!).
            bool dormantIsStasisBoss = false;
            if (ctx.Combat.NearestDormantPos.HasValue)
            {
                var dPos = ctx.Combat.NearestDormantPos.Value;
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic aug && aug.RememberedBossInvokePos.HasValue &&
                        Vector2.Distance(dPos, aug.RememberedBossInvokePos.Value) <= 55f)
                    {
                        dormantIsStasisBoss = true;
                        break;
                    }
                }
            }
            var dormantCandidatePath = ctx.Combat.NearestDormantPath;
            bool dormantIsPlayerApparition = !string.IsNullOrEmpty(dormantCandidatePath) &&
                (dormantCandidatePath.Contains("AtlasExiles/Player/", StringComparison.OrdinalIgnoreCase) ||
                 dormantCandidatePath.Contains("Apparition", StringComparison.OrdinalIgnoreCase));
            if (!AtlasBossRush && !dormantIsStasisBoss && !dormantIsPlayerApparition && !ctx.Combat.InCombat && !_engagedInCombat &&
                ctx.Combat.NearestDormantPos.HasValue &&
                ctx.Combat.NearestDormantRarity == ExileCore.Shared.Enums.MonsterRarity.Unique &&
                ctx.Combat.NearestDormantDistance < 60f &&
                !ctx.Interaction.IsBusy)
            {
                var dormantPath = ctx.Combat.NearestDormantPath;

                // Log when we first start approaching a new dormant entity
                if (dormantPath != _dormantApproachPath)
                {
                    _dormantApproachPath = dormantPath;
                    _dormantApproachStart = DateTime.MinValue;
                    _dormantTotalStart = DateTime.Now;
                    ctx.Log($"[Wave] Dormant detected: '{dormantPath}' at {ctx.Combat.NearestDormantDistance:F1}g, pos=({ctx.Combat.NearestDormantPos.Value.X:F0},{ctx.Combat.NearestDormantPos.Value.Y:F0})");
                }
                else if (_dormantTotalStart == DateTime.MinValue)
                {
                    _dormantTotalStart = DateTime.Now;
                }

                // Total approach cap prevents oscillating/unactivatable dormant entities from stalling forever
                double totalElapsed = (DateTime.Now - _dormantTotalStart).TotalSeconds;
                if (totalElapsed > DormantTotalTimeoutSeconds)
                {
                    if (!string.IsNullOrEmpty(dormantPath))
                    {
                        var pathKey = dormantPath.Contains("/Monsters/")
                            ? dormantPath.Substring(dormantPath.IndexOf("/Monsters/") + 10)
                            : dormantPath.Contains("Metadata/")
                                ? dormantPath.Substring("Metadata/".Length)
                                : dormantPath;
                        ctx.Combat.IgnoreDormantPath(pathKey);
                        ctx.Log($"[Wave] Dormant total timeout: ignoring '{pathKey}' (chased {totalElapsed:F1}s, dist={ctx.Combat.NearestDormantDistance:F0}g)");
                    }
                    _dormantApproachStart = DateTime.MinValue;
                    _dormantTotalStart = DateTime.MinValue;
                    _dormantApproachPath = null;
                }
                else if (ctx.Combat.NearestDormantDistance < DormantCloseRange)
                {
                    // Ensure timer is always set when close
                    if (_dormantApproachStart == DateTime.MinValue)
                        _dormantApproachStart = DateTime.Now;

                    var elapsed = (DateTime.Now - _dormantApproachStart).TotalSeconds;
                    if (elapsed > DormantTimeoutSeconds)
                    {
                        // Timed out — this entity never activated. Learn to ignore its path.
                        if (!string.IsNullOrEmpty(dormantPath))
                        {
                            var pathKey = dormantPath.Contains("/Monsters/")
                                ? dormantPath.Substring(dormantPath.IndexOf("/Monsters/") + 10)
                                : dormantPath.Contains("Metadata/")
                                    ? dormantPath.Substring("Metadata/".Length)
                                    : dormantPath;
                            ctx.Combat.IgnoreDormantPath(pathKey);
                            ctx.Log($"[Wave] Dormant timeout: ignoring '{pathKey}' (was at {ctx.Combat.NearestDormantDistance:F0}g for {DormantTimeoutSeconds}s)");
                        }
                        _dormantApproachStart = DateTime.MinValue;
                        _dormantTotalStart = DateTime.MinValue;
                        _dormantApproachPath = null;
                        // Fall through to EvaluateBestAction — don't approach anymore
                    }
                    else
                    {
                        // Still within timeout — Ranged holds safe 35g stand-off distance while boss phases
                        // (e.g. Dunes Hillock ZombieBossExtract) instead of walking into melee range.
                        if (isRangedBuild && ctx.Combat.NearestDormantDistance <= 35f)
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                            Status = $"Waiting for dormant boss ({ctx.Combat.NearestDormantDistance:F0}g, {elapsed:F0}s/{DormantTimeoutSeconds:F0}s)";
                        }
                        else
                        {
                            ctx.Navigation.MoveToward(gc, ctx.Combat.NearestDormantPos.Value);
                            Status = $"Approaching dormant monster ({ctx.Combat.NearestDormantDistance:F0}g, {elapsed:F0}s/{DormantTimeoutSeconds:F0}s)";
                        }
                        Decision = "ApproachDormant";
                        return WaveTaskResult.Handled;
                    }
                }
                else
                {
                    // Not close yet — Ranged stops at 35g stand-off; melee walks closer
                    if (isRangedBuild && ctx.Combat.NearestDormantDistance <= 35f)
                    {
                        if (_dormantApproachStart == DateTime.MinValue)
                            _dormantApproachStart = DateTime.Now;
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        Status = $"Waiting for dormant boss ({ctx.Combat.NearestDormantDistance:F0}g)";
                    }
                    else
                    {
                        _dormantApproachStart = DateTime.MinValue;
                        ctx.Navigation.MoveToward(gc, ctx.Combat.NearestDormantPos.Value);
                        Status = $"Approaching dormant monster ({ctx.Combat.NearestDormantDistance:F0}g)";
                    }
                    Decision = "ApproachDormant";
                    return WaveTaskResult.Handled;
                }
            }
            else
            {
                // No dormant nearby — reset tracking
                _dormantApproachStart = DateTime.MinValue;
                _dormantTotalStart = DateTime.MinValue;
                _dormantApproachPath = null;
            }

            // ── 3. Pending Boss Arena transition click (WorldActivation & LootPickup own their own interactions) ──
            if (ctx.Interaction.IsBusy)
            {
                ctx.Combat.ForceReleaseChannel();
                InteractionResult result;
                bool combatPaused = ctx.Combat.InCombat && (ctx.Combat.IsChanneling || ctx.Combat.WantsToMove);
                using (ctx.Perf.SectionScope("interaction.tick"))
                    result = ctx.Interaction.Tick(gc, combatPaused);

                if (result == InteractionResult.Failed)
                {
                    var reason = ctx.Interaction.LastFailReason;
                    ctx.Perf.RecordFailure("interact", string.IsNullOrEmpty(reason) ? "(unknown)" : reason);
                }

                if (result != InteractionResult.InProgress && result != InteractionResult.None
                    && _pendingBossTransitionId != 0)
                {
                    int attempts = _bossTransitionAttempts.GetValueOrDefault(_pendingBossTransitionId) + 1;
                    _bossTransitionAttempts[_pendingBossTransitionId] = attempts;
                    if (result == InteractionResult.Failed || attempts >= MaxBossTransitionAttempts)
                    {
                        if (attempts >= MaxBossTransitionAttempts)
                        {
                            ctx.Log($"[Wave] Boss transition id={_pendingBossTransitionId} did not teleport after {attempts} attempts — marking visited");
                            MarkBossTransitionVisited(_pendingBossTransitionPos);
                        }
                    }
                    _pendingBossTransitionId = 0;
                    if (result == InteractionResult.Succeeded)
                    {
                        // PoE takes ~400-1200ms after clicking the Arena door before player GridPos jumps into blob #1.
                        // Hold off ExitMap/Explore until OnEnteredNewBlob fires (or 2.5s grace expires) so we never
                        // trigger MapEnd mid-teleport into the Boss Arena!
                        _bossTransitionTeleportGraceUntil = DateTime.Now.AddSeconds(2.5);
                        Status = "Entering Boss Arena — waiting for teleport...";
                        return WaveTaskResult.Handled;
                    }
                }

                if (ctx.Interaction.IsBusy)
                {
                    Status = _pendingBossTransitionId != 0 ? "Entering Boss Arena" : "Interacting";
                    return WaveTaskResult.Handled;
                }

                _forceReEval = true;
            }

            if (DateTime.Now < _bossTransitionTeleportGraceUntil)
            {
                Status = "Entering Boss Arena — waiting for teleport...";
                return WaveTaskResult.Handled;
            }

            // ── 4. Periodic mechanic detection (strict priority: Shrines -> Altars -> Legion -> Augury -> Boss) ──
            if (!AtlasBossRush && (DateTime.Now - _lastMechanicScan).TotalMilliseconds >= MechanicScanIntervalMs)
            {
                using var _s = ctx.Perf.SectionScope("mechanic.detect");
                bool hasNearbyAltar = ctx.AltarHandler.HasNearbyAltar(ctx, playerPos, 110f);
                bool hasRememberedShrineNearby = _worldActivation.TryGetRememberedShrineTarget(ctx, playerPos, out float remShrD) != null && remShrD <= 140f;
                bool unsafeToEngageMechanic = f.Safety.HasMeleeAmbush ||
                    (f.IsRanged && f.Safety.LiveHostileCount > 0 && f.Safety.NearestLiveMobDist <= 38f);
                if (!unsafeToEngageMechanic)
                    _lootPickup.ScanIfDue(ctx);
                bool hasImmediatePriorityLoot = _lootPickup.HasImmediatePriorityLoot(ctx);
                if (!unsafeToEngageMechanic &&
                    !hasImmediatePriorityLoot &&
                    !_worldActivation.HasGuardedShrineNearby &&
                    !_worldActivation.HasGuardedStrongboxNearby &&
                    !hasRememberedShrineNearby &&
                    !hasNearbyAltar)
                {
                    var detected = ctx.Mechanics.DetectAndPrioritize(ctx);
                    // Strict priority: 1. Shrines -> 2. Altars -> 3. Legion -> 4. Augury Cauldrons -> 5. Boss.
                    // Never start a Cauldron while ANY remembered Shrine, Altar, or Legion monolith is waiting!
                    bool deferCauldronForHigherPriority = false;
                    if (detected is AuguryMechanic)
                    {
                        float cauldronDist = detected.AnchorGridPos.HasValue
                            ? Vector2.Distance(playerPos, detected.AnchorGridPos.Value)
                            : float.MaxValue;
                        bool cauldronRightHere = cauldronDist <= 45f;
                        if (!cauldronRightHere)
                        {
                            bool closeShrineWaiting =
                                _worldActivation.TryGetRememberedShrineTarget(ctx, playerPos, out float shDist) != null &&
                                shDist <= 140f;
                            bool closeAltarWaiting =
                                ctx.AltarHandler.GetNextRememberedAltar(ctx, playerPos, 140f).HasValue;
                            if (closeShrineWaiting || closeAltarWaiting)
                            {
                                deferCauldronForHigherPriority = true;
                            }
                            else if (!string.Equals(ctx.Settings.Mechanics.Legion.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                            {
                                foreach (var m in ctx.Mechanics.AllMechanics)
                                {
                                    if (m is LegionMechanic legM && legM.GetNextRememberedMonolith(ctx, playerPos).HasValue)
                                    {
                                        deferCauldronForHigherPriority = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (detected != null && deferCauldronForHigherPriority)
                    {
                        ctx.Mechanics.DismissDetected(detected);
                    }
                    else if (detected != null && detected.AnchorGridPos.HasValue)
                    {
                        bool engageImmediately = detected is HarvestMechanic || detected is AuguryMechanic || detected is LegionMechanic;
                        var coverage = ctx.Exploration.ActiveBlobCoverage;
                        if (!engageImmediately && _deferred.ShouldDefer(detected, detected.AnchorGridPos.Value,
                                playerPos, _direction, _plan, coverage))
                        {
                            ctx.Mechanics.ForceCompleteActive();
                            _forceReEval = true;
                            ctx.Log($"[Wave] Deferred {detected.Name} at {detected.AnchorGridPos.Value}");
                        }
                        else
                        {
                            ctx.Mechanics.SetActive(detected);
                            Status = $"Engaging {detected.Name}";
                            Decision = $"Mechanic: {detected.Name}";
                            return WaveTaskResult.Handled;
                        }
                    }
                    _lastMechanicScan = DateTime.Now;
                }
            }

            // ── 5. Evaluate best navigation/boss/explore action ──
            var evalIntervalMs = ctx.Settings.ActionCooldownMs.Value;
            var sinceEval = (DateTime.Now - _lastEvalTime).TotalMilliseconds;
            if (_forceReEval || sinceEval >= evalIntervalMs)
            {
                using (ctx.Perf.SectionScope("evaluate"))
                    _cachedAction = EvaluateBestAction(ctx, playerPos);
                _lastEvalTime = DateTime.Now;
                _forceReEval = false;
                Decision = _cachedAction.Type.ToString();
            }
            using (ctx.Perf.SectionScope("execute"))
                return Execute(_cachedAction, ctx, gc, playerPos) ? WaveTaskResult.ExitMap : WaveTaskResult.Handled;
        }

        private WaveAction EvaluateBestAction(BotContext ctx, Vector2 playerPos)
        {
            var config = _plan.Config;
            var coverage = ctx.Exploration.ActiveBlobCoverage;

            // Prune expired failed explore targets
            PruneFailedExploreTargets();

            // ── ATLAS BOSS RUSH FAST PATH ──
            // When running Atlas Progression, skip ALL league mechanics, skip gold/junk detours,
            // rush straight to Boss / Boss Arena / Boss minimap beacon, and portal out IMMEDIATELY on Boss kill!
            if (AtlasBossRush)
            {
                var rushBoss = FindNearestAliveUnique(ctx, playerPos);
                bool rushBossDamageable = rushBoss != null && rushBoss.IsTargetable && !CombatSystem.IsMonsterInvulnerable(rushBoss);

                // If Map Complete is already confirmed and no damageable boss remains
                // (e.g. unactivated decorative statues like Corrupted Guardian of Eternity), exit immediately!
                if (_bossKilled && !rushBossDamageable)
                {
                    // Grab all visible currency, maps, scarabs, cards, threads, and valuable boss drops before exiting
                    if (ctx.Loot.HasLootNearby)
                    {
                        foreach (var c in ctx.Loot.Candidates)
                        {
                            if (!c.IsGold && (c.AlwaysBacktrack || c.ChaosValue >= LootSystem.UniversalMinChaosValue) && c.Distance <= 75f)
                            {
                                Status = $"[AtlasRush] Boss drop: {c.ItemName} ({c.ChaosValue:F1}c)";
                                return WaveAction.PickupLoot(c.Entity.Id, c.Entity.GridPosNum);
                            }
                        }
                    }

                    if (_bossClearSettleStart == DateTime.MinValue)
                    {
                        _bossClearSettleStart = DateTime.Now;
                        _lootPickup.ForceRescan();
                    }
                    if ((DateTime.Now - _bossClearSettleStart).TotalSeconds < 0.8)
                    {
                        Status = $"[AtlasRush] Boss killed ({KilledBossSummary}) — finishing drops...";
                        return WaveAction.None;
                    }
                    Status = $"[AtlasRush] Boss killed ({KilledBossSummary}) — exiting for Atlas point!";
                    return WaveAction.ExitMap;
                }

                if (rushBoss != null)
                {
                    _sawUniqueBoss = true;
                    _bossClearSettleStart = DateTime.MinValue;

                    if (!rushBossDamageable)
                    {
                        if (_invulnBossSince == DateTime.MinValue)
                            _invulnBossSince = DateTime.Now;

                        // 1) Kill any damageable adds near the boss (<= 45g) or inside a compact Boss Arena
                        var phaseAdd = FindNearestArenaMonster(ctx, playerPos);
                        bool isCompactArenaForAdds = _inBossArena &&
                            (ctx.Exploration.ActiveBlob == null || ctx.Exploration.ActiveBlob.Regions.Count <= 14);
                        if (phaseAdd != null && !IsFailedExploreTarget(phaseAdd.GridPosNum) &&
                            (isCompactArenaForAdds || Vector2.Distance(phaseAdd.GridPosNum, rushBoss.GridPosNum) <= 45f))
                        {
                            Status = $"[AtlasRush] Boss invulnerable — killing nearby add: {phaseAdd.RenderName}";
                            return WaveAction.Explore(phaseAdd.GridPosNum);
                        }

                        double invulnSec = (DateTime.Now - _invulnBossSince).TotalSeconds;

                        // 2) If boss stays invulnerable for >= 3s and an AuguryBossObject altar is present, activate it
                        //    even if normal Augury Cauldrons are set to Skip (required to unfreeze PoE 3.30 stasis bosses)!
                        if (invulnSec >= 3.0)
                        {
                            foreach (var m in ctx.Mechanics.AllMechanics)
                                if (m is AuguryMechanic augSync)
                                    augSync.AllowBossInvocation = true;
                            var urgentBossAltar = ctx.Mechanics.DetectUrgentBossAugury(ctx, bypassSkip: true);
                            if (urgentBossAltar != null)
                            {
                                if (ctx.Navigation.IsNavigating)
                                    ctx.Navigation.Stop(ctx.Game);
                                if (ctx.Combat.IsChanneling)
                                    BotInput.ReleaseAllKeys();
                                ctx.Mechanics.SetActive(urgentBossAltar);
                                Status = "[AtlasRush] Activating Boss Altar to unfreeze boss";
                                return WaveAction.None;
                            }
                        }

                        // 3) Step right up to burrowed/dormant bosses (e.g. Tunneltrap needs <= 8g to emerge!)
                        // and wait up to 15s for emergence / invulnerability phase to end.
                        if (invulnSec < 15.0)
                        {
                            float dBoss = Vector2.Distance(playerPos, rushBoss.GridPosNum);
                            if (dBoss > 20f && !IsFailedExploreTarget(rushBoss.GridPosNum))
                            {
                                Status = $"[AtlasRush] Approaching dormant/phasing boss: {rushBoss.RenderName} ({dBoss:F0}g)";
                                return WaveAction.Explore(rushBoss.GridPosNum);
                            }
                            if (!rushBoss.IsTargetable && dBoss > 6f)
                            {
                                ctx.Navigation.MoveToward(ctx.Game, rushBoss.GridPosNum);
                                Status = $"[AtlasRush] Waking burrowed boss: {rushBoss.RenderName} ({dBoss:F0}g)";
                                return WaveAction.None;
                            }
                            Status = $"[AtlasRush] Waiting for boss phase: {rushBoss.RenderName} ({invulnSec:F0}s)";
                            return WaveAction.None;
                        }
                        if (ctx.Mechanics.ActiveMechanic is not AuguryMechanic)
                        {
                            ctx.Log($"[Wave] Boss '{rushBoss.RenderName}' remained invulnerable for {invulnSec:F0}s with no active Augury — exiting map cleanly");
                            Status = $"Boss invulnerable {invulnSec:F0}s — exiting map";
                            return WaveAction.ExitMap;
                        }
                    }
                    else
                    {
                        _invulnBossSince = DateTime.MinValue;
                        if (ctx.Combat.Profile.Positioning == CombatPositioning.Ranged)
                        {
                            float dBoss = Vector2.Distance(playerPos, rushBoss.GridPosNum);
                            float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.15f);
                            var tgtBoss = ctx.Game.IngameState?.Data?.RawTerrainTargetingData;
                            bool bossHasLos = tgtBoss == null || Pathfinding.HasTargetingLOS(
                                tgtBoss, (int)playerPos.X, (int)playerPos.Y, (int)rushBoss.GridPosNum.X, (int)rushBoss.GridPosNum.Y);
                            if (dBoss <= maxShootRange && bossHasLos)
                            {
                                if (ctx.Navigation.IsNavigating)
                                    ctx.Navigation.Stop(ctx.Game);
                                Status = $"[AtlasRush] Shooting map boss at range ({dBoss:F0}g): {rushBoss.RenderName}";
                                return WaveAction.None;
                            }
                        }
                        if (!IsFailedExploreTarget(rushBoss.GridPosNum))
                        {
                            Status = $"[AtlasRush] Killing map boss: {rushBoss.RenderName}";
                            return WaveAction.Explore(rushBoss.GridPosNum);
                        }
                    }
                }
                else
                {
                    _invulnBossSince = DateTime.MinValue;
                }

                // ── MAP-WIDE BOSS & BOSS-ROOM RADAR FAST PATH ──
                if (!_bossKilled)
                {
                    // 1) If we previously spotted an alive Map Boss and it drifted out of network bubble
                    //    (e.g. burrowed Tunneltrap while dodging/clearing), sprint straight back to it!
                    var rememberedBoss = TryGetRememberedBossPos(ctx, playerPos);
                    if (rememberedBoss.HasValue && !IsFailedExploreTarget(rememberedBoss.Value))
                    {
                        float dRem = Vector2.Distance(playerPos, rememberedBoss.Value);
                        Status = $"[AtlasRush] Returning to spotted Boss ({dRem:F0}g)";
                        return WaveAction.Explore(rememberedBoss.Value);
                    }

                    // 2) Enter Boss Arena (or next multi-stage Stairs / Arena room!) immediately on sight
                    //    — covers live AreaTransitions, Exploration KnownTransitions, AND TileEntities/Minimap radar doors!
                    var rushBossTrans = TryGetBossArenaTransitionAction(ctx, playerPos);
                    if (rushBossTrans.HasValue)
                    {
                        Status = _inBossArena ? "[AtlasRush] Taking next Arena/Stairs transition!" : "[AtlasRush] Entering Boss Arena!";
                        return rushBossTrans.Value;
                    }

                    // 3) Map-wide Boss Radar target (TileEntities AuguryBossObject / ServerData.MinimapIcons MapBoss
                    //    / sealed-arena approach / TileMap boss/arena tile hints).
                    //    NOTE: On long cross-map A* routes (d > 120g) around U-shaped corridors, Euclidean distance
                    //    can briefly increase while following a valid path — never blacklist while player is moving!
                    var radarTarget = TryGetBossRadarTarget(ctx, playerPos, out var radarLabel, out bool isBossAltarBeacon);
                    if (radarTarget.HasValue && !IsFailedExploreTarget(radarTarget.Value))
                    {
                        float dRadar = Vector2.Distance(playerPos, radarTarget.Value);
                        if (Vector2.Distance(radarTarget.Value, _bossRadarNavTarget) > 30f)
                        {
                            _bossRadarNavTarget = radarTarget.Value;
                            _bossRadarNavBestDist = dRadar;
                            _bossRadarLastPlayerPos = playerPos;
                            _bossRadarNavProgressAt = DateTime.Now;
                        }
                        else if (dRadar < _bossRadarNavBestDist - 6f)
                        {
                            _bossRadarNavBestDist = dRadar;
                            _bossRadarLastPlayerPos = playerPos;
                            _bossRadarNavProgressAt = DateTime.Now;
                        }
                        else if (ctx.Combat.InCombat || ctx.Combat.IsChanneling)
                        {
                            // Never penalize radar progress timer while fighting a pack on the way
                            _bossRadarNavProgressAt = DateTime.Now;
                        }
                        else if (dRadar > 120f && Vector2.Distance(playerPos, _bossRadarLastPlayerPos) >= 28f)
                        {
                            // Long A* corridor detour: player is genuinely advancing along the path
                            _bossRadarLastPlayerPos = playerPos;
                            _bossRadarNavProgressAt = DateTime.Now;
                        }

                        double radarStallSec = (DateTime.Now - _bossRadarNavProgressAt).TotalSeconds;
                        double stallThreshold = dRadar <= 120f ? 7.5 : 15.0;
                        if (dRadar <= 32f || radarStallSec >= stallThreshold)
                        {
                            // If we arrived at an AuguryBossObject altar and no boss has spawned yet,
                            // try activating the Boss Altar once in case it releases a stasis boss.
                            if (isBossAltarBeacon && dRadar <= 45f)
                            {
                                foreach (var m in ctx.Mechanics.AllMechanics)
                                    if (m is AuguryMechanic augSync)
                                        augSync.AllowBossInvocation = true;
                                var urgentBossAltar = ctx.Mechanics.DetectUrgentBossAugury(ctx, bypassSkip: true);
                                if (urgentBossAltar != null)
                                {
                                    if (ctx.Navigation.IsNavigating)
                                        ctx.Navigation.Stop(ctx.Game);
                                    ctx.Mechanics.SetActive(urgentBossAltar);
                                    Status = "[AtlasRush] Activating Boss Altar near beacon";
                                    return WaveAction.None;
                                }
                            }
                            MarkBossHintVisited(radarTarget.Value);
                            if (radarStallSec >= stallThreshold)
                                AddFailedExploreTarget(radarTarget.Value);
                            _bossRadarNavTarget = Vector2.Zero;
                        }
                        else
                        {
                            Status = $"[AtlasRush] {radarLabel} ({dRadar:F0}g)";
                            return WaveAction.Explore(radarTarget.Value);
                        }
                    }

                    // Inside a compact Boss Arena (<= 14 regions, NOT a huge multi-floor dungeon blob)
                    // without a confirmed Boss kill yet:
                    // 1) Clear arena waves / gladiators (e.g. Colosseum, Caldera, Malachai hearts) that unlock the Boss or next gate.
                    // 2) Walk off the entrance into the center/far side of the arena to trigger dormant bosses.
                    bool isCompactBossArena = _inBossArena &&
                        (ctx.Exploration.ActiveBlob == null || ctx.Exploration.ActiveBlob.Regions.Count <= 14);
                    if (isCompactBossArena)
                    {
                        var arenaMob = FindNearestArenaMonster(ctx, playerPos);
                        if (arenaMob != null && !IsFailedExploreTarget(arenaMob.GridPosNum))
                        {
                            if (ctx.Combat.Profile.Positioning == CombatPositioning.Ranged)
                            {
                                float dMob = Vector2.Distance(playerPos, arenaMob.GridPosNum);
                                float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.15f);
                                var tgtMob = ctx.Game.IngameState?.Data?.RawTerrainTargetingData;
                                bool mobHasLos = tgtMob == null || Pathfinding.HasTargetingLOS(
                                    tgtMob, (int)playerPos.X, (int)playerPos.Y, (int)arenaMob.GridPosNum.X, (int)arenaMob.GridPosNum.Y);
                                if (dMob <= maxShootRange && mobHasLos)
                                {
                                    if (ctx.Navigation.IsNavigating)
                                        ctx.Navigation.Stop(ctx.Game);
                                    Status = $"[AtlasRush] Shooting arena wave at range: {arenaMob.RenderName}";
                                    return WaveAction.None;
                                }
                            }
                            Status = $"[AtlasRush] Clearing arena wave: {arenaMob.RenderName}";
                            return WaveAction.Explore(arenaMob.GridPosNum);
                        }

                        if (!_arenaWalkedIntoCenter)
                        {
                            var centerTarget = TryGetArenaTriggerPoint(ctx, _newBlobLandingPos);
                            if (centerTarget.HasValue && !IsFailedExploreTarget(centerTarget.Value))
                            {
                                float dCenter = Vector2.Distance(playerPos, centerTarget.Value);
                                if (dCenter > 22f)
                                {
                                    Status = $"[AtlasRush] Stepping into Boss Arena ({dCenter:F0}g)";
                                    return WaveAction.Explore(centerTarget.Value);
                                }
                            }
                            _arenaWalkedIntoCenter = true;
                        }
                    }
                }

                // While rushing to the boss, pick up all nearby visible currency, maps, scarabs,
                // divination cards, threads (AlwaysBacktrack), and valuable drops (>= 3c) without big detours!
                if (ctx.Loot.HasLootNearby)
                {
                    LootCandidate? bestRushLoot = null;
                    foreach (var c in ctx.Loot.Candidates)
                    {
                        if (c.IsGold) continue;
                        bool wanted = c.AlwaysBacktrack || c.ChaosValue >= 3.0;
                        float maxDist = c.AlwaysBacktrack || c.ChaosValue >= 10.0 ? 50f : 38f;
                        if (!wanted || c.Distance > maxDist) continue;
                        if (bestRushLoot == null || c.Distance < bestRushLoot.Distance)
                            bestRushLoot = c;
                    }
                    if (bestRushLoot != null)
                    {
                        _lootPickup.SetLootDebug($"AtlasRush Loot: {bestRushLoot.ItemName} ({bestRushLoot.ChaosValue:F1}c, {bestRushLoot.Distance:F0}g)");
                        return WaveAction.PickupLoot(bestRushLoot.Entity.Id, bestRushLoot.Entity.GridPosNum);
                    }
                }

                // Never wander ClearPlan chunks at 95%+ coverage when no boss/door/radar target remains
                if (!_inBossArena && coverage >= 0.95f)
                {
                    Status = $"[AtlasRush] Safety cap reached ({coverage:P0}, no boss found) — exiting";
                    return WaveAction.ExitMap;
                }

                // Push outward via ClearPlan (boss-priority) or Exploration fallback to find the boss!
                if (_clearPlan.IsInitialized && _clearPlan.CurrentTarget.HasValue)
                {
                    var chunkTarget = _clearPlan.CurrentTarget.Value;
                    if (!IsFailedExploreTarget(chunkTarget))
                    {
                        Status = $"[AtlasRush] Seeking boss ({coverage:P0})";
                        return WaveAction.Explore(chunkTarget);
                    }
                    _clearPlan.SkipCurrent(ctx);
                }

                var rushExplore = ctx.Exploration.GetNextExplorationTarget(playerPos);
                if (rushExplore.HasValue && !IsFailedExploreTarget(rushExplore.Value))
                {
                    Status = $"[AtlasRush] Searching for boss ({coverage:P0})";
                    return WaveAction.Explore(rushExplore.Value);
                }

                // Never exit immediately after entering a small Boss Arena blob (cov hits 100% instantly at 0.1s!)
                // Wait for boss spawn / gladiator waves / next gate to become targetable.
                if (_inBossArena && !_bossKilled && _enteredNewBlobAt != DateTime.MinValue)
                {
                    double arenaElapsed = (DateTime.Now - _enteredNewBlobAt).TotalSeconds;
                    if (arenaElapsed < ArenaMinDwellSeconds)
                    {
                        Status = $"[AtlasRush] Waiting for Boss Arena spawn ({arenaElapsed:F0}/{ArenaMinDwellSeconds:F0}s)";
                        return WaveAction.None;
                    }
                }

                if (coverage >= 0.95f)
                {
                    Status = $"[AtlasRush] Safety cap reached ({coverage:P0}, no boss found) — exiting";
                    return WaveAction.ExitMap;
                }
                return WaveAction.None;
            }

            // P1 (STRICT TIERED PRIORITY ROUTING):
            // 1. Shrines -> 2. Eldritch Altars -> 3. Legion -> 4. Augury Cauldrons / Strongboxes / Harvest -> 5. Boss
            // Within the same priority tier, always pick the nearest remembered target.
            Vector2? bestRememberedPos = null;
            string bestRememberedLabel = "";
            int bestRememberedTier = int.MaxValue;
            float bestRememberedDist = float.MaxValue;
            bool hasRememberedMechanic = false;

            void ConsiderObjective(int tier, float dist, Vector2 pos, string label, bool isMechanic = false)
            {
                if (isMechanic) hasRememberedMechanic = true;
                if (tier < bestRememberedTier || (tier == bestRememberedTier && dist < bestRememberedDist))
                {
                    bestRememberedTier = tier;
                    bestRememberedDist = dist;
                    bestRememberedPos = pos;
                    bestRememberedLabel = label;
                }
            }

            // Tier 1: Shrines (highest priority — grab buffs first!)
            var rememberedShrinePos = _worldActivation.TryGetRememberedShrineTarget(ctx, playerPos, out float remShrineDist);
            if (rememberedShrinePos.HasValue)
            {
                ConsiderObjective(1, remShrineDist, rememberedShrinePos.Value,
                    $"Priority #1 Shrine ({remShrineDist:F0}g)");
            }

            bool tempoBossPush = (ForceBossCompletion || ctx.Settings.Farming.PrioritizeBossCompletion.Value) &&
                !_bossKilled && _mapStartTime != DateTime.MinValue &&
                (DateTime.Now - _mapStartTime).TotalSeconds >= 70.0;

            // Tier 2: Eldritch Altars (right after Shrines)
            if (!AtlasBossRush)
            {
                float altarRadius = tempoBossPush ? 90f : 180f;
                var rememberedAltarPos = ctx.AltarHandler.GetNextRememberedAltar(ctx, playerPos, altarRadius);
                if (rememberedAltarPos.HasValue && !IsFailedExploreTarget(rememberedAltarPos.Value))
                {
                    float dAltar = Vector2.Distance(playerPos, rememberedAltarPos.Value);
                    ConsiderObjective(2, dAltar, rememberedAltarPos.Value,
                        $"Priority #2 Eldritch Altar ({dAltar:F0}g)");
                }
            }

            float maxRemMechDist = tempoBossPush
                ? 75f
                : ((ForceBossCompletion || ctx.Settings.Farming.PrioritizeBossCompletion.Value) && coverage >= 0.42f
                    ? 160f
                    : float.MaxValue);

            if (!_inBossArena)
            {
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    // Tier 3: Legion Monoliths (after Shrines & Altars, before Cauldrons & Boss)
                    if (m is LegionMechanic legM &&
                        !string.Equals(ctx.Settings.Mechanics.Legion.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        var pos = legM.GetNextRememberedMonolith(ctx, playerPos);
                        if (pos.HasValue && !IsFailedExploreTarget(pos.Value))
                        {
                            float d = Vector2.Distance(playerPos, pos.Value);
                            if (d <= maxRemMechDist)
                                ConsiderObjective(3, d, pos.Value, $"Priority #3 Legion ({d:F0}g)", isMechanic: true);
                        }
                    }
                    // Tier 4: Augury Cauldrons (after Legion, before Boss)
                    else if (m is AuguryMechanic augM &&
                             !string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        var pos = augM.GetNextRememberedCauldron(ctx, playerPos);
                        if (pos.HasValue && !IsFailedExploreTarget(pos.Value))
                        {
                            float d = Vector2.Distance(playerPos, pos.Value);
                            if (d <= maxRemMechDist)
                                ConsiderObjective(4, d, pos.Value, $"Priority #4 Augury Cauldron ({d:F0}g)", isMechanic: true);
                        }
                    }
                    else if (m is HarvestMechanic harvM &&
                             !string.Equals(ctx.Settings.Mechanics.Harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        var pos = harvM.GetNextRememberedChest(ctx, playerPos);
                        if (pos.HasValue && !IsFailedExploreTarget(pos.Value))
                        {
                            float d = Vector2.Distance(playerPos, pos.Value);
                            if (d <= maxRemMechDist)
                                ConsiderObjective(4, d, pos.Value, $"Returning to remembered Harvest ({d:F0}g)", isMechanic: true);
                        }
                    }
                }
            }

            // Tier 4: Strongboxes (alongside Cauldrons, after Shrines/Altars/Legion)
            var rememberedStrongboxPos = _worldActivation.TryGetRememberedStrongboxTarget(
                ctx, playerPos, out float remBoxDist, out bool boxOpeningWait);
            if (rememberedStrongboxPos.HasValue)
            {
                ConsiderObjective(4, remBoxDist - (boxOpeningWait ? 15f : 0f), rememberedStrongboxPos.Value,
                    boxOpeningWait
                        ? $"Returning to opening Strongbox ({remBoxDist:F0}g)"
                        : $"Returning to remembered Strongbox ({remBoxDist:F0}g)");
            }

            if (bestRememberedPos.HasValue)
            {
                Status = bestRememberedLabel;
                return WaveAction.Explore(bestRememberedPos.Value);
            }

            // P2: Deferred mechanic ready (live loot & gold are owned by P5:LootPickup)
            var deferredReady = _deferred.GetReadyMechanic(ctx, playerPos, _plan);
            if (deferredReady.HasValue)
                return WaveAction.EngageMechanic(deferredReady.Value);

            // Periodic ThreatMap cleanup — local Reconcile() only sweeps within 200g of the
            // player, so distant LeftRange entities can accumulate. A periodic global pass
            // keeps alive counts honest, which matters for ClearPlan's per-chunk clearing check.
            if (ctx.ThreatMap.IsInitialized &&
                (DateTime.Now - _lastFullReconcile).TotalSeconds > FullReconcileIntervalSeconds)
            {
                int beforeAlive = ctx.ThreatMap.TotalAlive;
                using (ctx.Perf.SectionScope("threatmap.reconcileAll"))
                    ctx.ThreatMap.ReconcileAll(ctx.Entities, playerPos);
                int afterAlive = ctx.ThreatMap.TotalAlive;
                if (beforeAlive != afterAlive)
                    ctx.Log($"[Wave] Background reconcile: alive {beforeAlive} -> {afterAlive}");
                _lastFullReconcile = DateTime.Now;
            }

            bool bossPriority = ForceBossCompletion || ctx.Settings.Farming.PrioritizeBossCompletion.Value;
            float effectiveMinCoverage = config.MinCoverage > 0f
                ? config.MinCoverage
                : ctx.Settings.Farming.MinCoverage.Value;

            Vector2? rememberedMechanicPos = hasRememberedMechanic ? bestRememberedPos : null;

            bool hasPendingMapObjectives = ctx.Mechanics.HasPendingMechanics();
            bool hasUncollectedAreaCauldrons = false;
            if (!string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic augCnt && augCnt.HasUncollectedAreaCauldrons)
                    {
                        hasUncollectedAreaCauldrons = true;
                        break;
                    }
                }
            }
            // At 50% coverage on open maps (270g radar), en-route Cauldrons are collected —
            // head straight to Boss Altar + Boss instead of grinding empty corners!
            float requiredCovForBoss = hasUncollectedAreaCauldrons
                ? MathF.Max(effectiveMinCoverage, 0.50f)
                : effectiveMinCoverage;

            // PoE 3.30 Dunes Harvest Early Exit: once >= 3 Sacred Flora are completed on this map
            // and no other pending/remembered mechanics remain, immediately push to the Map Boss!
            bool harvestQuotaDone = false;
            if (ctx.Mechanics.CompletionCounts.TryGetValue("Harvest", out int hDone) && hDone >= 3)
                harvestQuotaDone = true;

            // Strict map order: explore to effectiveMinCoverage (or 50% when Fate counter says
            // Cauldrons are still uncollected) + clear en-route Augury Cauldrons & Harvest chests
            // BEFORE waking/fighting the Map Boss!
            bool readyForBossEncounter = _inBossArena ||
                tempoBossPush ||
                (!hasPendingMapObjectives &&
                 !rememberedMechanicPos.HasValue &&
                 (harvestQuotaDone || coverage >= requiredCovForBoss || (_clearPlan.IsInitialized && _clearPlan.IsComplete)) &&
                 !AuguryMechanic.HasNearbyUnfinishedCauldron(ctx, 140f));

            // P3b: Once ready for boss, if we spotted an un-invoked Boss Altar (AuguryBossObject)
            // earlier on an open map (e.g. Dunes), walk straight back to it to invoke all collected Fates
            // and release the Map Boss from stasis!
            if (readyForBossEncounter && !_bossKilled)
            {
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic augBoss &&
                        !string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        var altarPos = augBoss.GetRememberedBossInvokePos(ctx, playerPos);
                        if (altarPos.HasValue && !IsFailedExploreTarget(altarPos.Value))
                        {
                            float dAltar = Vector2.Distance(playerPos, altarPos.Value);
                            if (dAltar <= 42f)
                            {
                                augBoss.AllowBossInvocation = true;
                                var urgentAltar = ctx.Mechanics.DetectUrgentBossAugury(ctx, bypassSkip: false);
                                if (urgentAltar != null)
                                {
                                    if (ctx.Navigation.IsNavigating)
                                        ctx.Navigation.Stop(ctx.Game);
                                    if (ctx.Combat.IsChanneling)
                                        BotInput.ReleaseAllKeys();
                                    ctx.Mechanics.SetActive(urgentAltar);
                                    Status = $"Activating Boss Altar to invoke Fates ({dAltar:F0}g)";
                                    return WaveAction.None;
                                }
                                // Standing right on top of the remembered altar coordinate with no usable
                                // AuguryBossObject detected — do NOT stall at dist=6g; fall through to boss kill!
                                if (dAltar <= 24f)
                                    break;
                            }
                            Status = $"Map ready ({coverage:P0}) — going to Boss Altar to invoke Fates ({dAltar:F0}g)";
                            return WaveAction.Explore(altarPos.Value);
                        }
                    }
                }
            }

            // P3c: Engage Unique Map Boss ONLY when readyForBossEncounter is true (never prematurely
            // pull onto a frozen stasis boss while Cauldrons/Harvests still remain on the map!).
            var aliveBoss = FindNearestAliveUnique(ctx, playerPos);
            if (aliveBoss != null)
            {
                _sawUniqueBoss = true;
                _bossClearSettleStart = DateTime.MinValue;
                if (readyForBossEncounter && !IsFailedExploreTarget(aliveBoss.GridPosNum))
                {
                    float dAliveBoss = Vector2.Distance(playerPos, aliveBoss.GridPosNum);
                    bool aliveBossDamageable = aliveBoss.IsTargetable && !CombatSystem.IsMonsterInvulnerable(aliveBoss);
                    if (!aliveBossDamageable && dAliveBoss <= 45f)
                    {
                        // Unactivated / stasis / dormant boss right in front of us!
                        // 1) Immediately try to activate any nearby AuguryBossObject altar first.
                        foreach (var m in ctx.Mechanics.AllMechanics)
                            if (m is AuguryMechanic augSync)
                                augSync.AllowBossInvocation = true;
                        var wakeAltar = ctx.Mechanics.DetectUrgentBossAugury(ctx, bypassSkip: false);
                        if (wakeAltar != null)
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(ctx.Game);
                            if (ctx.Combat.IsChanneling)
                                BotInput.ReleaseAllKeys();
                            ctx.Mechanics.SetActive(wakeAltar);
                            Status = $"Activating Boss Altar to wake {aliveBoss.RenderName}";
                            return WaveAction.None;
                        }

                        // 2) Step directly within 8g (bypassing FinalWaypointGrid=14f so the bot doesn't
                        //    dance at 14-15g from a proximity-triggered boss like Dunes Blacksmith/Tunneltrap!).
                        _bossPhaseLastDamageableAt = DateTime.MinValue;
                        if (_bossPhaseWaitStart == DateTime.MinValue)
                            _bossPhaseWaitStart = DateTime.Now;
                        double waitSec = (DateTime.Now - _bossPhaseWaitStart).TotalSeconds;
                        if (waitSec < 8.0)
                        {
                            if (dAliveBoss > 8f)
                            {
                                ctx.Navigation.MoveToward(ctx.Game, aliveBoss.GridPosNum);
                                Status = $"Waking unactivated boss: {aliveBoss.RenderName} ({dAliveBoss:F0}g, {waitSec:F0}s/8s)";
                            }
                            else
                            {
                                Status = $"Waiting for boss activation: {aliveBoss.RenderName} ({waitSec:F0}s/8s)";
                            }
                            return WaveAction.None;
                        }
                        // Stuck invulnerable for >8s — log diagnostic & blacklist coordinate so we never dance forever
                        ctx.Log($"[Wave] Boss '{aliveBoss.RenderName}' stayed invulnerable >8s at ({aliveBoss.GridPosNum.X:F0},{aliveBoss.GridPosNum.Y:F0}) (targetable={aliveBoss.IsTargetable}, dist={dAliveBoss:F0}g) — stopping dance");
                        AddFailedExploreTarget(aliveBoss.GridPosNum);
                    }
                    else
                    {
                        if (_bossPhaseLastDamageableAt == DateTime.MinValue)
                            _bossPhaseLastDamageableAt = DateTime.Now;
                        else if ((DateTime.Now - _bossPhaseLastDamageableAt).TotalSeconds >= 1.5)
                            _bossPhaseWaitStart = DateTime.MinValue;
                        Status = $"Engaging map boss: {aliveBoss.RenderName}";
                        return WaveAction.Explore(aliveBoss.GridPosNum);
                    }
                }
            }
            else if (readyForBossEncounter && !_bossKilled)
            {
                // If we already spotted an alive Map Boss earlier (e.g. died fighting The Blacksmith
                // and re-entered at map entrance with cov=100%), walk straight back and finish it!
                var rememberedBossPos = TryGetRememberedBossPos(ctx, playerPos);
                if (rememberedBossPos.HasValue && !IsFailedExploreTarget(rememberedBossPos.Value))
                {
                    float dRemBoss = Vector2.Distance(playerPos, rememberedBossPos.Value);
                    Status = $"Returning to finish remembered map boss ({dRemBoss:F0}g)";
                    return WaveAction.Explore(rememberedBossPos.Value);
                }
            }

            // P3d (STRICT ORDER): Only enter a separate Boss Arena AFTER target map coverage (~80-85%)
            // is reached and ALL spotted Augury Cauldrons & Harvest chests are finished, so we invoke
            // maximum collected Fates on the boss without skipping any mechanics!
            // Also handle multi-part transition blobs (e.g. Tropical Island Cave -> Island 2): once inside
            // blob > 0 without seeing a boss yet, take the far forward transition as soon as >= 45% cleared.
            bool readyForNextPartInSubBlob = _inBossArena && ctx.Exploration.ActiveBlobIndex > 0
                && !_bossKilled && !_sawUniqueBoss && coverage >= 0.45f;
            bool readyForBossArena = (!_inBossArena && !_bossKilled && readyForBossEncounter) || readyForNextPartInSubBlob;

            if (readyForBossArena)
            {
                var bossTrans = TryGetBossArenaTransitionAction(ctx, playerPos);
                if (bossTrans.HasValue)
                {
                    Status = $"Map ready ({coverage:P0}) — entering Boss Arena (Fates + Boss)";
                    return bossTrans.Value;
                }
            }

            // P3e (BOSS KILLED): Exit ONLY if:
            //   - we are inside Boss Arena (which we only entered after coverage + all cauldrons/Harvest), OR
            //   - map coverage >= effectiveMinCoverage AND no pending/remembered mechanics remain.
            // Never exit early just because a boss died at 30% map coverage!
            bool mapCoverageSatisfied = _inBossArena ||
                coverage >= effectiveMinCoverage ||
                (harvestQuotaDone && !rememberedMechanicPos.HasValue) ||
                (_clearPlan.IsInitialized && _clearPlan.IsComplete);
            if (_bossKilled && aliveBoss == null && mapCoverageSatisfied && !hasPendingMapObjectives && !rememberedMechanicPos.HasValue)
            {
                if (!ctx.Combat.InCombat && ctx.Combat.NearbyMonsterCount == 0)
                {
                    // Pick up any remaining close drops (e.g. boss loot behind the player) before exiting,
                    // but never deadlock on skipped far/behind low-value items or distant gold piles.
                    var closeBossLoot = ctx.Loot.Candidates
                        .FirstOrDefault(c => !c.IsGold && c.Entity != null && c.Entity.IsValid && c.Distance <= 45f);
                    if (closeBossLoot != null &&
                        (_bossClearSettleStart == DateTime.MinValue || (DateTime.Now - _bossClearSettleStart).TotalSeconds < 8.0))
                    {
                        if (_bossClearSettleStart == DateTime.MinValue)
                            _bossClearSettleStart = DateTime.Now;
                        _lootPickup.SetLootDebug($"P3e: {closeBossLoot.ItemName} ({closeBossLoot.ChaosValue:F0}c, {closeBossLoot.Distance:F0}g)");
                        return WaveAction.PickupLoot(closeBossLoot.Entity.Id, closeBossLoot.Entity.GridPosNum);
                    }

                    if (_bossClearSettleStart == DateTime.MinValue)
                    {
                        _bossClearSettleStart = DateTime.Now;
                        _lootPickup.ForceRescan();
                        _lastMechanicScan = DateTime.MinValue;
                    }
                    if ((DateTime.Now - _bossClearSettleStart).TotalSeconds < BossLootSettleSeconds)
                    {
                        Status = $"Map Complete ({KilledBossSummary}) — collecting boss drops...";
                        return WaveAction.None;
                    }
                    return WaveAction.ExitMap;
                }
            }

            // P3f (COVERAGE REACHED, BOSS NOT YET KILLED):
            // NEVER exit early without killing the boss when bossPriority is enabled!
            // If coverage >= effectiveMinCoverage and boss is not killed yet, actively route to
            // boss / Boss Arena / remaining unexplored map up to 95% safety cap.
            bool coverageTargetMet = !_inBossArena &&
                !ctx.Combat.InCombat &&
                effectiveMinCoverage > 0f && effectiveMinCoverage <= 1.0f &&
                coverage >= effectiveMinCoverage &&
                !hasPendingMapObjectives;

            if (coverageTargetMet)
            {
                // NEVER abandon an alive or phasing Map Boss (e.g. Dunes Hillock pulling sword out
                // during ZombieBossExtract) even in full-clear mode after Fates have been invoked!
                bool bossPhaseTimedOut = false;
                if (!_bossKilled && aliveBoss != null)
                {
                    float bossDist = Vector2.Distance(playerPos, aliveBoss.GridPosNum);
                    bool bossDamageable = aliveBoss.IsTargetable && !CombatSystem.IsMonsterInvulnerable(aliveBoss);
                    if (!bossDamageable && bossDist <= 60f)
                    {
                        if (_bossPhaseWaitStart == DateTime.MinValue)
                            _bossPhaseWaitStart = DateTime.Now;
                        double phaseWaitSec = (DateTime.Now - _bossPhaseWaitStart).TotalSeconds;
                        if (phaseWaitSec < 20.0)
                        {
                            if (bossDist > 42f && !IsFailedExploreTarget(aliveBoss.GridPosNum))
                            {
                                Status = $"Boss phasing ({aliveBoss.RenderName}, {bossDist:F0}g) — positioning";
                                return WaveAction.Explore(aliveBoss.GridPosNum);
                            }
                            Status = $"Boss phasing ({aliveBoss.RenderName}, {phaseWaitSec:F1}s/20s) — waiting...";
                            return WaveAction.None;
                        }
                        bossPhaseTimedOut = true;
                    }
                    else if (!IsFailedExploreTarget(aliveBoss.GridPosNum))
                    {
                        _bossPhaseWaitStart = DateTime.MinValue;
                        Status = $"Coverage {coverage:P0} reached — killing map boss ({aliveBoss.RenderName})";
                        return WaveAction.Explore(aliveBoss.GridPosNum);
                    }
                }
                else if (!_bossKilled && _trackedBossPositions.Count > 0)
                {
                    Vector2? trackedBossPos = null;
                    float bestTrackedDist = float.MaxValue;
                    foreach (var kv in _trackedBossPositions)
                    {
                        if (_killedBossIds.Contains(kv.Key)) continue;
                        if (IsFailedExploreTarget(kv.Value)) continue;
                        float d = Vector2.Distance(playerPos, kv.Value);
                        if (d < bestTrackedDist)
                        {
                            bestTrackedDist = d;
                            trackedBossPos = kv.Value;
                        }
                    }
                    if (trackedBossPos.HasValue)
                    {
                        if (bestTrackedDist > 42f)
                        {
                            _bossPhaseWaitStart = DateTime.MinValue;
                            Status = $"Coverage {coverage:P0} reached — returning to tracked boss ({bestTrackedDist:F0}g)";
                            return WaveAction.Explore(trackedBossPos.Value);
                        }
                        if (_bossPhaseWaitStart == DateTime.MinValue)
                            _bossPhaseWaitStart = DateTime.Now;
                        double waitSec = (DateTime.Now - _bossPhaseWaitStart).TotalSeconds;
                        if (waitSec < 15.0)
                        {
                            Status = $"Waiting for tracked boss to reappear ({waitSec:F1}s/15s)...";
                            return WaveAction.None;
                        }
                        bossPhaseTimedOut = true;
                    }
                }
                else
                {
                    _bossPhaseWaitStart = DateTime.MinValue;
                }

                // Even when PrioritizeBossCompletion is false (so Shrines/Altars/Legion/Cauldrons
                // run BEFORE the boss), ALWAYS finish the Map Boss at the end of the map instead of
                // portaling out early at 70% coverage without a boss kill!
                // NEVER leave Island 1 of Tropical Island (or active Delirium map) before finding Cave / killing boss!
                bool inDeliriumFogForExit = ctx.Mechanics.GetMechanic<Mechanics.DeliriumMechanic>()?.IsFogCurrentlyActive ?? false;
                // NEVER exit at 96% while the Map Boss is still unkilled — on linear maps like Strand,
                // the Boss Arena door sits in the final 3-4% at the tip of the map!
                float exitCovThreshold = 0.995f;

                bool huntBossBeforeExit = !_bossKilled &&
                    (_mapStartTime == DateTime.MinValue ||
                     (DateTime.Now - _mapStartTime).TotalSeconds < MapBossHuntMaxSeconds);
                if (huntBossBeforeExit)
                {
                    var bossTransForCompletion = TryGetBossArenaTransitionAction(ctx, playerPos);
                    if (bossTransForCompletion.HasValue)
                    {
                        Status = $"Coverage {coverage:P0} reached — entering Boss Arena";
                        return bossTransForCompletion.Value;
                    }
                    else if (_rememberedBossDoors.Count > 0 && coverage >= 0.94f)
                    {
                        if (!_retriedFailedBossDoors)
                        {
                            _retriedFailedBossDoors = true;
                            _failedExploreTargets.Clear();
                            ctx.Log($"[BossRadar] Retrying {_rememberedBossDoors.Count} remembered Boss Arena door(s) at cov={coverage:P0} after clearing failed targets");
                            var retryBeforeExit = TryGetBossArenaTransitionAction(ctx, playerPos);
                            if (retryBeforeExit.HasValue)
                            {
                                Status = $"Retrying Boss Arena door ({coverage:P0})";
                                return retryBeforeExit.Value;
                            }
                        }
                        ctx.Log($"[BossRadar][DIAG] At cov={coverage:P0} with {_rememberedBossDoors.Count} remembered door(s) but TryGetBossArenaTransitionAction=null (blob={ctx.Exploration.ActiveBlobIndex})");
                    }

                    // If BossRadar already spotted the Map Boss / AuguryBossObject altar (up to 400g away!),
                    // sprint straight to it instead of wandering ClearPlan chunks!
                    var bossRadarPos = TryGetBossRadarTarget(ctx, playerPos, out var bossRadarLbl, out _);
                    if (bossRadarPos.HasValue && !IsFailedExploreTarget(bossRadarPos.Value))
                    {
                        float dBr = Vector2.Distance(playerPos, bossRadarPos.Value);
                        if (dBr > 28f)
                        {
                            Status = $"Coverage {coverage:P0} — {bossRadarLbl} ({dBr:F0}g)";
                            return WaveAction.Explore(bossRadarPos.Value);
                        }
                    }

                    // Boss/Arena not found yet: keep exploring up to safety cap so we never abandon
                    // the Map Boss / Cave transition / remaining Shrines in the last corner!
                    if (coverage < exitCovThreshold)
                    {
                        var bossSearchTarget = _clearPlan.IsInitialized && _clearPlan.CurrentTarget.HasValue
                            ? _clearPlan.CurrentTarget
                            : ctx.Exploration.GetNextExplorationTarget(playerPos);
                        if (bossSearchTarget.HasValue && !IsFailedExploreTarget(bossSearchTarget.Value))
                        {
                            Status = $"Coverage {coverage:P0} — searching for Boss / Boss Arena";
                            return WaveAction.Explore(bossSearchTarget.Value);
                        }
                    }
                }

                // Only exit if boss was killed, OR no live/tracked boss remains (or phase timed out)
                // and boss hunt time cap or safety cap was reached.
                bool noLiveTrackedBoss = aliveBoss == null && _trackedBossPositions.Count == 0;
                bool safeToExitNow = _bossKilled ||
                                     ((noLiveTrackedBoss || bossPhaseTimedOut) &&
                                      (!huntBossBeforeExit || coverage >= exitCovThreshold));
                if (safeToExitNow)
                {
                    // Never exit on the exact millisecond a boss dies — PoE spawns boss & Augury Fate
                    // loot explosions over 1–2.5s after death, so always let loot settle and scan first!
                    if (_lastBossKillAt != DateTime.MinValue &&
                        (DateTime.Now - _lastBossKillAt).TotalSeconds < BossLootSettleSeconds)
                    {
                        ctx.Loot.Scan(ctx.Game);
                        var bossLoot = ctx.Loot.Candidates
                            .FirstOrDefault(c => c.Entity != null && c.Entity.IsValid && c.Distance <= 65f);
                        if (bossLoot != null)
                            return WaveAction.PickupLoot(bossLoot.Entity.Id, bossLoot.Entity.GridPosNum);
                        Status = $"Boss killed ({KilledBossSummary}) — waiting for boss drops...";
                        return WaveAction.None;
                    }

                    var closeLoot = ctx.Loot.Candidates
                        .FirstOrDefault(c => c.Entity != null && c.Entity.IsValid && c.Distance <= 45f);
                    if (closeLoot != null)
                        return WaveAction.PickupLoot(closeLoot.Entity.Id, closeLoot.Entity.GridPosNum);

                    var earlyPlanAction = _plan.GetPostClearAction(ctx, _deferred);
                    if (earlyPlanAction.HasValue)
                        return earlyPlanAction.Value;

                    Status = _bossKilled
                        ? $"All objectives complete ({coverage:P0}, boss killed) — exiting map"
                        : $"Safety cap reached ({coverage:P0}, no boss found) — exiting map";
                    return WaveAction.ExitMap;
                }
            }

            // P4 — Chunk-queue exploration. In boss-priority mode, ClearPlan pushes outward from
            // spawn toward the boss end of the map.
            if (_clearPlan.IsInitialized && _clearPlan.CurrentTarget.HasValue)
            {
                var chunkTarget = _clearPlan.CurrentTarget.Value;
                if (!IsFailedExploreTarget(chunkTarget))
                    return WaveAction.Explore(chunkTarget);
                // Nav refused this chunk — mark blocked and fall through immediately to terrain/boss fallback
                // instead of spinning on WaveAction.None!
                _clearPlan.SkipCurrent(ctx);
            }

            // Dormant map-boss approach. ThreatMap doesn't track non-hostile-alive entities,
            // so the ClearPlan won't route us to a dormant boss — handle it explicitly (Unique bosses only).
            if (ctx.Combat.NearestDormantPos.HasValue &&
                ctx.Combat.NearestDormantRarity == ExileCore.Shared.Enums.MonsterRarity.Unique &&
                !IsFailedExploreTarget(ctx.Combat.NearestDormantPos.Value))
                return WaveAction.Explore(ctx.Combat.NearestDormantPos.Value);

            // Terrain fallback — fires if ClearPlan failed to initialize OR if boss-priority
            // mode finished ClearPlan without finding the boss yet (sweep any missed corners!).
            if (!_clearPlan.IsInitialized || (bossPriority && !_bossKilled))
            {
                var terrainTarget = ctx.Exploration.GetNextExplorationTarget(playerPos);
                if (terrainTarget.HasValue && !IsFailedExploreTarget(terrainTarget.Value))
                    return WaveAction.Explore(terrainTarget.Value);
            }

            // P4b: Post-observation straggler hunt — ONLY when user explicitly asks for full 95%+ clear
            // and NOT while racing Delirium fog (forward-only pushing keeps fog deep!).
            bool inDeliriumFogForward = ctx.Settings.Mechanics.Delirium.DisableBacktrackingInFog.Value &&
                (ctx.Mechanics.GetMechanic<Mechanics.DeliriumMechanic>()?.IsFogCurrentlyActive ?? false);
            bool allowStragglerHunt = !bossPriority && !inDeliriumFogForward && (effectiveMinCoverage <= 0f || effectiveMinCoverage >= 0.95f);
            if (allowStragglerHunt && _clearPlan.IsInitialized && _clearPlan.IsComplete && ctx.ThreatMap.IsInitialized)
            {
                var dense = ctx.ThreatMap.GetDensestAliveChunk(playerPos);
                if (dense.HasValue && !IsFailedExploreTarget(dense.Value))
                    return WaveAction.Explore(dense.Value);
            }

            // P4c: Final Map Boss / alive Unique hunt. Never exit a map while a Unique
            // boss is still alive anywhere in entity range (including inside Boss Arena).
            if (aliveBoss != null && !IsFailedExploreTarget(aliveBoss.GridPosNum))
            {
                Status = $"Hunting map boss: {aliveBoss.RenderName}";
                return WaveAction.Explore(aliveBoss.GridPosNum);
            }

            // P5: Post-clear plan actions (ritual shop, wish collection, etc.)
            var planAction = _plan.GetPostClearAction(ctx, _deferred);
            if (planAction.HasValue)
                return planAction.Value;

            // P5b: Enter unvisited Boss Arena AreaTransition (e.g. Marshes "Arena" or Colosseum Stairs) before exiting map!
            if (!_bossKilled)
            {
                var bossTransitionAction = TryGetBossArenaTransitionAction(ctx, playerPos);
                if (bossTransitionAction.HasValue)
                    return bossTransitionAction.Value;

                // Last-chance rescue: if a Boss Arena door was spotted earlier in this map but its approach
                // point got blacklisted into _failedExploreTargets during combat, clear failed targets once
                // and re-attempt entering the Boss Arena before ever abandoning the boss!
                if (!_retriedFailedBossDoors && _rememberedBossDoors.Count > 0)
                {
                    _retriedFailedBossDoors = true;
                    _failedExploreTargets.Clear();
                    ctx.Log($"[BossRadar] Retrying {_rememberedBossDoors.Count} remembered Boss Arena door(s) after clearing failed targets before ExitMap");
                    var retryDoorAction = TryGetBossArenaTransitionAction(ctx, playerPos);
                    if (retryDoorAction.HasValue)
                        return retryDoorAction.Value;
                }
            }

            // P5c: Post-boss loot & Augury settle — wait briefly in Boss Arena (or after seeing
            // a Unique boss) so boss drops and Augury invocation rewards finish spawning.
            if ((_inBossArena || _sawUniqueBoss || _bossKilled) && !ctx.Combat.InCombat && ctx.Combat.NearbyMonsterCount == 0)
            {
                if (_bossClearSettleStart == DateTime.MinValue)
                {
                    _bossClearSettleStart = DateTime.Now;
                    _lootPickup.ForceRescan();
                    _lastMechanicScan = DateTime.MinValue;
                }
                if ((DateTime.Now - _bossClearSettleStart).TotalSeconds < BossLootSettleSeconds)
                {
                    Status = _inBossArena ? "Boss arena cleared — checking drops..." : "Boss cleared — checking drops...";
                    return WaveAction.None;
                }
            }

            // P6: Label toggle for hidden items
            if (!ctx.Loot.HasLootNearby && ctx.Loot.ShouldToggleLabels(ctx.Game))
            {
                ctx.Loot.StartLabelToggle(ctx.Game);
                return WaveAction.None;
            }

            // P7: Safety guard — if Boss Priority mode reached here without killing the boss,
            // double check if time cap was hit or all terrain & transitions are genuinely exhausted.
            if (bossPriority && !_bossKilled && _mapStartTime != DateTime.MinValue)
            {
                double elapsedSec = (DateTime.Now - _mapStartTime).TotalSeconds;
                if (elapsedSec < MapBossHuntMaxSeconds)
                {
                    var leftoverTerrain = ctx.Exploration.GetNextExplorationTarget(playerPos);
                    if (leftoverTerrain.HasValue && !IsFailedExploreTarget(leftoverTerrain.Value))
                    {
                        Status = $"Searching for map boss ({ctx.Exploration.ActiveBlobCoverage:P0})";
                        return WaveAction.Explore(leftoverTerrain.Value);
                    }
                    // If Strand/linear tip regions got prematurely marked unreachable from far away,
                    // clear failed targets ONCE before ever abandoning the Map Boss!
                    if (!_retriedFailedBossDoors && ctx.Exploration.ActiveBlobCoverage < 0.99f && _failedExploreTargets.Count > 0)
                    {
                        _retriedFailedBossDoors = true;
                        int clearedCount = _failedExploreTargets.Count;
                        _failedExploreTargets.Clear();
                        var retryTerrain = ctx.Exploration.GetNextExplorationTarget(playerPos);
                        if (retryTerrain.HasValue)
                        {
                            ctx.Log($"[Wave] Retrying boss search at cov={ctx.Exploration.ActiveBlobCoverage:P0} after clearing {clearedCount} failed explore target(s)");
                            Status = $"Retrying boss search ({ctx.Exploration.ActiveBlobCoverage:P0})";
                            return WaveAction.Explore(retryTerrain.Value);
                        }
                    }
                }
            }

            // Done
            return WaveAction.ExitMap;
        }

        /// <summary>True if the entity looks like a genuine Map Boss (Unique hostile monster,
        /// excluding Strongboxes, Chests, Rogue Exiles, Spirits, Harbingers, Daemons, and league uniques).</summary>
        private static bool IsMapBossCandidate(ExileCore.PoEMemory.MemoryObjects.Entity? m)
        {
            if (m == null || !m.IsValid || !m.IsHostile) return false;
            if (m.Type != ExileCore.Shared.Enums.EntityType.Monster) return false;
            if (m.Rarity != ExileCore.Shared.Enums.MonsterRarity.Unique) return false;
            var p = m.Path ?? "";
            if (!p.StartsWith("Metadata/Monsters/", StringComparison.OrdinalIgnoreCase)) return false;
            var life = m.GetComponent<ExileCore.PoEMemory.Components.Life>();
            if (life == null || life.MaxHP <= 0) return false;
            if (p.Contains("Daemon", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Strongbox", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Chest", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Totem", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Trap", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Mine", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Proxy", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Exiles/", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Torment", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Harbinger", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Beyond", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Breach", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Abyss", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Legion", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Blight", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Delirium", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Metamorph", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Betrayal", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Syndicate", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Incursion", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Ultimatum", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Ritual", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Essence", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Archnemesis", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Allflame", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Mercenary", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LivingCrystal", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueKalguur", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueAffliction", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueAzmeri", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueNecropolis", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueSentinel", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueAncestor", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueCrucible", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueSanctum", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueExpedition", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueHeist", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueSettlers", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Bestiary", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Anarchy", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Invasion", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Mirage", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Clone", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Summoned", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Minion", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Companion", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Spirit", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Covens", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueCovens", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Augury", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("RogueExile", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("ConsumingPhantasm", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("ConsumePhantasm", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("SummonedPhantasm", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Leagues/Augury/Monsters", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Faridun", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Fardiun", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Afarud", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("MiniBoss", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Phantasm", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("NullPortal", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("TentaclePortal", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("AfflictionBoss", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("DeliriumBoss", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Kosis", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("Omniphobia", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("LeagueWishes", StringComparison.OrdinalIgnoreCase))
                return false;
            var rn = m.RenderName ?? "";
            if (rn.Equals("Daemon", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Phantasm", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Null Portal", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Tentacle Portal", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Kosis", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Omniphobia", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Afarud", StringComparison.OrdinalIgnoreCase) ||
                rn.Contains("Ridan", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        /// <summary>Continuously detect Map Boss spawns and confirm Map Boss kills (Map Complete).</summary>
        private void UpdateBossTracking(BotContext ctx)
        {
            try
            {
                var gc = ctx.Game;
                if (gc?.EntityListWrapper?.OnlyValidEntities == null) return;

                bool anyTrackedAlive = false;
                bool anyTrackedDamageableAlive = false;
                Vector2? killedBossPos = null;

                foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (!IsMapBossCandidate(e)) continue;
                    if (ctx.Combat.BlacklistedEnemies.Count > 0 && !string.IsNullOrEmpty(e.RenderName) &&
                        ctx.Combat.BlacklistedEnemies.Contains(e.RenderName))
                        continue;

                    var name = string.IsNullOrWhiteSpace(e.RenderName) ? e.Metadata : e.RenderName;
                    var life = e.GetComponent<ExileCore.PoEMemory.Components.Life>();
                    bool alive = e.IsAlive && (life == null || life.CurHP > 0);

                    if (!_trackedBosses.ContainsKey(e.Id))
                    {
                        _trackedBosses[e.Id] = name;
                        _sawUniqueBoss = true;
                        ctx.Log($"[Wave] Map Boss detected: '{name}' (id={e.Id}, alive={alive}, targetable={e.IsTargetable}, inArena={_inBossArena})");
                    }

                    if (alive)
                    {
                        anyTrackedAlive = true;
                        if (e.IsTargetable && !CombatSystem.IsMonsterInvulnerable(e))
                            anyTrackedDamageableAlive = true;
                        if (e.GridPosNum.X > 0f || e.GridPosNum.Y > 0f)
                        {
                            _trackedBossPositions[e.Id] = e.GridPosNum;
                            _persistedBossPositions[e.Id] = e.GridPosNum;
                        }
                    }
                    else if (_killedBossIds.Add(e.Id))
                    {
                        if (_trackedBossPositions.TryGetValue(e.Id, out var prevBossPos))
                            killedBossPos = prevBossPos;
                        else if (e.GridPosNum.X > 0f || e.GridPosNum.Y > 0f)
                            killedBossPos = e.GridPosNum;
                        _trackedBossPositions.Remove(e.Id);
                        _persistedBossPositions.Remove(e.Id);
                        _killedBossNames.Add(name);
                        _lastBossKillAt = DateTime.Now;
                        ctx.Log($"[Wave] Map Boss KILLED: '{name}' (id={e.Id}, killed={_killedBossIds.Count}/{_trackedBosses.Count})");
                    }
                }

                bool allTrackedDead = _killedBossIds.Count >= _trackedBosses.Count && !anyTrackedAlive;
                // Multi-statue arenas (e.g. Defiled Cathedral with Corrupted Guardian of Eternity statues):
                // once a real Map Boss dies and NO damageable boss remains for 14s, confirm Map Complete
                // (14s avoids cutting off multi-phase boss transitions that stay invulnerable for 6-12s).
                bool postKillOnlyDormantLeft = _killedBossIds.Count > 0 &&
                    !anyTrackedDamageableAlive &&
                    _lastBossKillAt != DateTime.MinValue &&
                    (DateTime.Now - _lastBossKillAt).TotalSeconds >= 14.0;

                if (!_bossKilled && _trackedBosses.Count > 0 && (allTrackedDead || postKillOnlyDormantLeft))
                {
                    _bossKilled = true;
                    _trackedBossPositions.Clear();
                    _bossClearSettleStart = DateTime.MinValue;
                    _lootPickup.ForceRescan();
                    var area = gc.Area?.CurrentArea?.Name ?? "Unknown";
                    ctx.Log($"[Wave] MAP COMPLETE CONFIRMED! Boss killed: {KilledBossSummary} (area={area}, coverage={ctx.Exploration.ActiveBlobCoverage:P0})");

                    // Post-boss on-death explosion safety step-back for Ranged builds:
                    // Step 28g away from the boss corpse for 1.3s so after-death detonations whiff safely before looting!
                    if (ctx.Combat.Profile.Positioning == CombatPositioning.Ranged &&
                        killedBossPos.HasValue && gc.Player != null)
                    {
                        var pPos = gc.Player.GridPosNum;
                        float distToCorpse = Vector2.Distance(pPos, killedBossPos.Value);
                        if (distToCorpse < 34f)
                        {
                            var away = pPos - killedBossPos.Value;
                            away = away.LengthSquared() > 1f ? Vector2.Normalize(away) : new Vector2(1f, 0f);
                            var stepTarget = pPos + away * 28f;
                            var pf = gc.IngameState?.Data?.RawFramePathfindingData;
                            if (pf != null && pf.Length > 0 && pf[0].Length > 0)
                            {
                                var opt = new TacticalSafety.EvalOptions
                                {
                                    PlayerPos = pPos,
                                    PreferredDir = away,
                                    HazardCenter = killedBossPos.Value,
                                    MobAvoidanceWeight = 1.4f,
                                    HazardWeight = 2.5f,
                                    RequireWalkLos = true,
                                    MinWalkCell = 2,
                                };
                                var safe = TacticalSafety.FindSafestSpot(pf, ctx.Threat, ctx.Threat.NearbyMobPositions, 28f, in opt);
                                if (safe.HasValue)
                                    stepTarget = safe.Value;
                            }
                            _dodgeWalkTarget = stepTarget;
                            _dodgeWalkUntil = DateTime.Now.AddMilliseconds(1300);
                            LastDodgeAction = "Post-boss safety step-back";
                            ctx.Log($"[Wave] Post-boss safety step-back ({distToCorpse:F0}g -> 28g away from corpse)");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if ((DateTime.Now - _lastBossTrackErrorLog).TotalSeconds >= 10.0)
                {
                    _lastBossTrackErrorLog = DateTime.Now;
                    ctx.Log($"[Wave] UpdateBossTracking error: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        /// <summary>Find the nearest alive hostile Map Boss (Unique) in the current zone.
        /// ALWAYS prefers targetable &amp; damageable Uniques over untargetable/invulnerable ones
        /// (e.g. Woad over frozen Corrupted Guardian of Eternity statues), falling back to dormant/burrowed
        /// Uniques (e.g. Tunneltrap) only when no active targetable boss is present.</summary>
        private static ExileCore.PoEMemory.MemoryObjects.Entity? FindNearestAliveUnique(BotContext ctx, Vector2 playerPos)
        {
            ExileCore.PoEMemory.MemoryObjects.Entity? bestTargetable = null;
            float bestTargetableDist = float.MaxValue;
            ExileCore.PoEMemory.MemoryObjects.Entity? bestDormant = null;
            float bestDormantDist = float.MaxValue;
            try
            {
                void Consider(ExileCore.PoEMemory.MemoryObjects.Entity m)
                {
                    if (!IsMapBossCandidate(m) || !m.IsAlive) return;
                    if (ctx.Combat.BlacklistedEnemies.Count > 0 && !string.IsNullOrEmpty(m.RenderName) &&
                        ctx.Combat.BlacklistedEnemies.Contains(m.RenderName)) return;
                    var life = m.GetComponent<ExileCore.PoEMemory.Components.Life>();
                    if (life != null && life.CurHP <= 0) return;

                    float d = Vector2.Distance(playerPos, m.GridPosNum);
                    bool canDamage = m.IsTargetable && !CombatSystem.IsMonsterInvulnerable(m);
                    if (canDamage)
                    {
                        if (d < bestTargetableDist)
                        {
                            bestTargetableDist = d;
                            bestTargetable = m;
                        }
                    }
                    else if (d < bestDormantDist)
                    {
                        bestDormantDist = d;
                        bestDormant = m;
                    }
                }

                foreach (var m in ctx.Entities.Monsters)
                    Consider(m);

                // Always also check OnlyValidEntities if no targetable boss was found in Monsters cache
                // (catches both burrowed bosses like Tunneltrap and any unique excluded from Monsters cache)
                if (bestTargetable == null && ctx.Game?.EntityListWrapper?.OnlyValidEntities != null)
                {
                    foreach (var m in ctx.Game.EntityListWrapper.OnlyValidEntities)
                        Consider(m);
                }
            }
            catch { }
            return bestTargetable ?? bestDormant;
        }

        /// <summary>Find the nearest alive hostile targetable monster reachable on the current arena blob
        /// (for phased Boss Arenas like Colosseum where gladiator waves must be killed to trigger the Boss / open gates).</summary>
        private static ExileCore.PoEMemory.MemoryObjects.Entity? FindNearestArenaMonster(BotContext ctx, Vector2 playerPos)
        {
            ExileCore.PoEMemory.MemoryObjects.Entity? best = null;
            float bestDist = float.MaxValue;
            try
            {
                foreach (var m in ctx.Entities.Monsters)
                {
                    if (m == null || !m.IsValid || !m.IsAlive || !m.IsHostile || !m.IsTargetable) continue;
                    if (CombatSystem.IsMonsterInvulnerable(m)) continue;
                    var life = m.GetComponent<ExileCore.PoEMemory.Components.Life>();
                    if (life != null && life.CurHP <= 0) continue;
                    var snapped = ctx.Exploration.SnapToActiveBlob(m.GridPosNum, 20f);
                    if (!snapped.HasValue) continue;
                    float d = Vector2.Distance(playerPos, m.GridPosNum);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = m;
                    }
                }
            }
            catch { }
            return best;
        }

        /// <summary>Pick a walkable trigger point inside the current Boss Arena blob away from the doorway
        /// (farthest region center on large sub-floors, or 70% toward the farthest walkable cell inside
        /// small Boss Arenas where region count is 0–1) so dormant bosses / waves activate.</summary>
        private static Vector2? TryGetArenaTriggerPoint(BotContext ctx, Vector2 landingPos)
        {
            var blob = ctx.Exploration.ActiveBlob;
            if (blob == null) return null;

            Vector2? best = null;
            float bestDist = 0f;
            foreach (var r in blob.Regions)
            {
                if (r.CellCount < 20) continue;
                float d = Vector2.Distance(landingPos, r.Center);
                if (d > bestDist)
                {
                    bestDist = d;
                    best = r.Center;
                }
            }
            if (best.HasValue && bestDist >= 20f)
                return ctx.Navigation.FindNearestWalkable(ctx.Game, best.Value, searchRadius: 20) ?? best.Value;

            // Small circular/compact Boss Arena fallback: sample WalkableCells to step deep into the arena center
            if (blob.WalkableCells.Count == 0) return null;
            Vector2 farthestCell = landingPos;
            float maxCellDistSq = 0f;
            int step = Math.Max(1, blob.WalkableCells.Count / 400);
            int idx = 0;
            foreach (var cell in blob.WalkableCells)
            {
                if (idx++ % step != 0) continue;
                float dx = cell.X - landingPos.X;
                float dy = cell.Y - landingPos.Y;
                float dSq = dx * dx + dy * dy;
                if (dSq > maxCellDistSq)
                {
                    maxCellDistSq = dSq;
                    farthestCell = new Vector2(cell.X, cell.Y);
                }
            }
            if (maxCellDistSq < 144f) return null; // < 12g tiny pocket
            var arenaTarget = Vector2.Lerp(landingPos, farthestCell, 0.70f);
            return ctx.Navigation.FindNearestWalkable(ctx.Game, arenaTarget, searchRadius: 20) ?? arenaTarget;
        }

        private static bool IsBossArenaTransition(string? name, string? path, string? currentAreaName = null, bool allowSameAreaForwardTransition = false)
        {
            var rawName = name ?? "";
            // Strip " | path" suffix added by BotCore.ScanAreaTransitions when checking RenderName
            var sepIdx = rawName.IndexOf('|');
            var n = (sepIdx >= 0 ? rawName[..sepIdx] : rawName).Trim();
            var p = path ?? "";

            // Explicit "Arena" label is ALWAYS a map boss arena entrance
            if (n.Contains("Arena", StringComparison.OrdinalIgnoreCase))
                return true;

            // An AreaTransition whose RenderName matches the current map name (e.g. "Marshes" inside
            // Marshes) is normally the Boss Arena EXIT door back to the main map — EXCEPT in multi-part
            // maps like Tropical Island (Island 1 -> Cave -> Island 2), where the Cave's FAR exit door
            // is ALSO named "Tropical Island" (> 85g away from the Cave landing/return door).
            if (!string.IsNullOrEmpty(currentAreaName) &&
                !string.IsNullOrEmpty(n) &&
                string.Equals(n, currentAreaName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                if (!allowSameAreaForwardTransition)
                    return false;
            }

            // Exclude side-mechanics / exits / portals / league sub-areas
            string combined = rawName + " " + p;
            if (combined.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Vaal", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Abyss", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Sekhema", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Betrayal", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Syndicate", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Incursion", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Temple", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Delve", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Heist", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Portal", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Mirage", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Wish", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Hideout", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Labyrinth", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Trial of ", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Ascendancy", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Offering", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Plaque", StringComparison.OrdinalIgnoreCase))
                return false;

            // Generic map area transition (e.g. "Metadata/MiscellaneousObjects/AreaTransition")
            return p.Contains("AreaTransition", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Map-wide Boss &amp; Boss-Room Radar (mirrors AuguryMechanic Cauldron radar &amp; HarvestMechanic radar):
        ///   1. TileMap scan (entire map on load — finds unique Boss/Arena/Chamber tile clusters!)
        ///   2. Data.TileEntities (~360-400g — spots Boss Arena AreaTransitions &amp; AuguryBossObject &amp; Bosses!)
        ///   3. ServerData.MinimapIcons (~250g+ with previous-map ghost guard — spots MapBoss, AuguryBossObject, AreaTransition!)
        /// </summary>
        private void ScanBossRadar(BotContext ctx, Vector2 playerPos)
        {
            var gc = ctx.Game;
            var area = gc?.Area?.CurrentArea;
            if (area == null || area.IsHideout || area.IsTown) return;

            var hash = area.Hash;
            if (hash != 0u && hash != _bossRadarAreaHash)
            {
                _leftAreaBossIcons = new Dictionary<uint, Vector2>(_currentAreaBossIcons);
                _currentAreaBossIcons.Clear();
                _bossRadarAreaHash = hash;
                _rememberedBossDoors.Clear();
                _rememberedBossBeacons.Clear();
                _tileBossHints.Clear();
                _visitedBossHints.Clear();
                _tileBossHintsScanned = false;
            }

            // Same map instance re-entry (after death): restore previously spotted boss/door/beacon coords immediately!
            if (hash != 0u && hash != _persistedRadarHash)
            {
                _persistedRadarHash = hash;
                _persistedBossPositions.Clear();
                _persistedBossDoors.Clear();
                _persistedBossBeacons.Clear();
            }
            else if (hash != 0u && hash == _persistedRadarHash && !_bossRadarRestoredThisRun)
            {
                _bossRadarRestoredThisRun = true;
                int restored = 0;
                foreach (var kv in _persistedBossPositions)
                    if (!_killedBossIds.Contains(kv.Key) && _trackedBossPositions.TryAdd(kv.Key, kv.Value))
                        restored++;
                foreach (var kv in _persistedBossDoors)
                    if (!IsBossTransitionVisited(kv.Value) && _rememberedBossDoors.TryAdd(kv.Key, kv.Value))
                        restored++;
                foreach (var kv in _persistedBossBeacons)
                    if (_rememberedBossBeacons.TryAdd(kv.Key, kv.Value))
                        restored++;
                if (restored > 0)
                    ctx.Log($"[BossRadar][Restore] Restored {restored} spotted boss/door coordinate(s) after re-entry into '{area.Name}'!");
            }

            var currentAreaName = area.Name;

            // 1. TileMap one-shot scan across the ENTIRE map for Boss / Arena / Stairs landmark tiles
            if (!_tileBossHintsScanned && ctx.TileMap.IsLoaded && ctx.Exploration.ActiveBlob != null)
            {
                _tileBossHintsScanned = true;
                try
                {
                    var rawHints = new List<(Vector2 Pos, string Label, int Priority)>();
                    var rareDiag = new List<(int Count, string Label, Vector2 Pos)>();
                    foreach (var key in ctx.TileMap.GetAllKeys())
                    {
                        if (string.IsNullOrWhiteSpace(key)) continue;
                        var shortLower = (key.Contains('/') ? key[(key.LastIndexOf('/') + 1)..] : key).ToLowerInvariant();
                        if (shortLower.Contains("forcedblank") || shortLower.Contains("filler") ||
                            shortLower.Contains("floor_") || shortLower.Contains("wall_") ||
                            shortLower.Contains("corner"))
                            continue;

                        var positions = ctx.TileMap.GetPositions(key);
                        if (positions == null || positions.Count == 0) continue;

                        int prio = 0;
                        if (shortLower.Contains("boss") || shortLower.Contains("warband") ||
                            shortLower.Contains("spidergroveentrance"))
                            prio = 3;
                        else if (shortLower.Contains("arena") && !shortLower.Contains("pvparena"))
                            prio = 2;
                        else if (shortLower.Contains("sanctum") || shortLower.Contains("throne") ||
                                 shortLower.Contains("stairs_to_") || shortLower.Contains("stairs_down") ||
                                 shortLower.Contains("stairs_up") || shortLower.Contains("cave") ||
                                 shortLower.Contains("tunnel") || shortLower.Contains("passage"))
                            prio = 1;

                        if (prio == 0)
                        {
                            if (positions.Count <= 3 &&
                                !shortLower.Contains("cliff") && !shortLower.Contains("edge") &&
                                !shortLower.Contains("border") && !shortLower.Contains("water") &&
                                !shortLower.Contains("ground") && !shortLower.Contains("straight"))
                            {
                                var dSum = Vector2.Zero;
                                foreach (var p in positions) dSum += p;
                                var dCent = dSum / positions.Count + new Vector2(11.5f, 11.5f);
                                var dLbl = key.Contains('/') ? key[(key.LastIndexOf('/') + 1)..] : key;
                                rareDiag.Add((positions.Count, dLbl, dCent));
                            }
                            continue;
                        }

                        if (positions.Count > 24) continue;

                        var sum = Vector2.Zero;
                        foreach (var p in positions) sum += p;
                        var centroid = sum / positions.Count + new Vector2(11.5f, 11.5f);

                        // Skip spawn area itself (within 85g of player on initial map load)
                        if (!_inBossArena && Vector2.Distance(playerPos, centroid) < 85f) continue;

                        var snapped = ctx.Exploration.SnapToActiveBlob(centroid, 50f);
                        if (!snapped.HasValue) continue;

                        var shortLabel = key.Contains('/') ? key[(key.LastIndexOf('/') + 1)..] : key;
                        rawHints.Add((snapped.Value, shortLabel, prio));
                    }

                    rawHints.Sort((a, b) => b.Priority.CompareTo(a.Priority));
                    foreach (var h in rawHints)
                    {
                        bool dup = false;
                        foreach (var existing in _tileBossHints)
                        {
                            if (Vector2.Distance(existing.Pos, h.Pos) <= 55f)
                            {
                                dup = true;
                                break;
                            }
                        }
                        if (!dup)
                            _tileBossHints.Add(h);
                    }

                    if (_tileBossHints.Count > 0)
                    {
                        var summary = string.Join(", ", _tileBossHints.Take(4).Select(h => $"{h.Label}@({h.Pos.X:F0},{h.Pos.Y:F0})[p{h.Priority}]"));
                        ctx.Log($"[BossRadar][TileMap] Spotted {_tileBossHints.Count} boss/arena tile hint(s) in '{currentAreaName}': {summary}");
                    }
                    else if (rareDiag.Count > 0)
                    {
                        rareDiag.Sort((a, b) => a.Count.CompareTo(b.Count));
                        var diagSummary = string.Join(", ", rareDiag.Take(8).Select(d => $"{d.Label}[{d.Count}]@({d.Pos.X:F0},{d.Pos.Y:F0})"));
                        ctx.Log($"[BossRadar][TileMap] 0 boss hints in '{currentAreaName}'; rarest tiles: {diagSummary}");
                    }
                }
                catch { }
            }

            // 2. Data.TileEntities long-range radar (shared 2.5s snapshot cache)
            try
            {
                var tileEntities = Tasks.PassiveRadarService.GetCachedTileEntities(gc);
                foreach (var te in tileEntities)
                {
                    var pos = te.GridPosNum;
                    var e = te.Entity;

                    if (IsBossArenaTransition(te.RenderName, te.Path, currentAreaName))
                    {
                        if (!IsBossTransitionVisited(pos) && !_rememberedBossDoors.ContainsKey(te.Id))
                        {
                            _rememberedBossDoors[te.Id] = pos;
                            _persistedBossDoors[te.Id] = pos;
                            var doorName = string.IsNullOrWhiteSpace(te.RenderName) ? "AreaTransition" : te.RenderName;
                            ctx.Log($"[BossRadar][TileEntity] Spotted Boss Arena door '{doorName}' id={te.Id} at ({pos.X:F0},{pos.Y:F0})");
                        }
                        continue;
                    }

                    if (te.Path.Contains("AuguryBossObject", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!_rememberedBossBeacons.ContainsKey(te.Id))
                            ctx.Log($"[BossRadar][TileEntity] Spotted Boss Altar (AuguryBossObject) id={te.Id} at ({pos.X:F0},{pos.Y:F0})");
                        _rememberedBossBeacons[te.Id] = pos;
                        _persistedBossBeacons[te.Id] = pos;
                        continue;
                    }

                    if (e != null && IsMapBossCandidate(e) && e.IsAlive && !_killedBossIds.Contains(te.Id))
                    {
                        if (!_trackedBossPositions.ContainsKey(te.Id))
                            ctx.Log($"[BossRadar][TileEntity] Spotted Map Boss '{te.RenderName}' id={te.Id} at ({pos.X:F0},{pos.Y:F0})");
                        _trackedBossPositions[te.Id] = pos;
                        _persistedBossPositions[te.Id] = pos;
                    }
                }
            }
            catch { }

            // 3. ServerData.MinimapIcons long-range radar (~250g+, with previous-map ghost guard)
            try
            {
                var icons = gc?.IngameState?.ServerData?.MinimapIcons;
                if (icons != null)
                {
                    foreach (var icon in icons)
                    {
                        if (icon == null) continue;
                        uint id = icon.EntityId;
                        if (id == 0u) continue;
                        var grid = new Vector2(icon.GridPosition.X, icon.GridPosition.Y);
                        if (grid.X <= 0f && grid.Y <= 0f) continue;

                        if (_leftAreaBossIcons.TryGetValue(id, out var prevGrid) &&
                            Vector2.DistanceSquared(prevGrid, grid) < 1f)
                            continue;

                        _currentAreaBossIcons[id] = grid;
                        var idStr = icon.MinimapIcon?.Id ?? "";

                        bool isBossBeacon =
                            string.Equals(idStr, "MapBoss", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(idStr, "AuguryBossObject", StringComparison.OrdinalIgnoreCase) ||
                            (idStr.Contains("MapBoss", StringComparison.OrdinalIgnoreCase) && !idStr.Contains("Harvest", StringComparison.OrdinalIgnoreCase)) ||
                            icon.MinimapIconIndex == ExileCore.Shared.Enums.MapIconsIndex.AuguryBossObject;

                        if (isBossBeacon)
                        {
                            if (!_rememberedBossBeacons.ContainsKey(id))
                                ctx.Log($"[BossRadar][Minimap] Spotted Boss beacon '{(string.IsNullOrEmpty(idStr) ? icon.MinimapIconIndex.ToString() : idStr)}' id={id} at ({grid.X:F0},{grid.Y:F0})");
                            _rememberedBossBeacons[id] = grid;
                            _persistedBossBeacons[id] = grid;
                            continue;
                        }

                        bool isTransitionIcon =
                            (idStr.Contains("AreaTransition", StringComparison.OrdinalIgnoreCase) ||
                             idStr.Contains("Arena", StringComparison.OrdinalIgnoreCase)) &&
                            !idStr.Contains("Portal", StringComparison.OrdinalIgnoreCase) &&
                            !idStr.Contains("Hideout", StringComparison.OrdinalIgnoreCase) &&
                            !idStr.Contains("Harvest", StringComparison.OrdinalIgnoreCase) &&
                            !idStr.Contains("Vaal", StringComparison.OrdinalIgnoreCase) &&
                            !idStr.Contains("Abyss", StringComparison.OrdinalIgnoreCase) &&
                            !idStr.Contains("Mirage", StringComparison.OrdinalIgnoreCase) &&
                            !idStr.Contains("Town", StringComparison.OrdinalIgnoreCase);

                        if (isTransitionIcon && !IsBossTransitionVisited(grid))
                        {
                            if (!_rememberedBossDoors.ContainsKey(id))
                                ctx.Log($"[BossRadar][Minimap] Spotted Boss door icon '{idStr}' id={id} at ({grid.X:F0},{grid.Y:F0})");
                            _rememberedBossDoors[id] = grid;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if ((DateTime.Now - _lastBossRadarErrorLog).TotalSeconds >= 10.0)
                {
                    _lastBossRadarErrorLog = DateTime.Now;
                    ctx.Log($"[BossRadar] ScanBossRadar error: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private void MarkBossHintVisited(Vector2 pos)
        {
            foreach (var v in _visitedBossHints)
                if (Vector2.Distance(v, pos) <= 35f)
                    return;
            _visitedBossHints.Add(pos);
        }

        private bool IsBossHintVisited(Vector2 pos)
        {
            foreach (var v in _visitedBossHints)
                if (Vector2.Distance(v, pos) <= 35f)
                    return true;
            return false;
        }

        /// <summary>Returns last known grid position of a previously spotted alive Map Boss that drifted
        /// out of network bubble, auto-pruning if we arrive within 25g and no live boss is there.</summary>
        private Vector2? TryGetRememberedBossPos(BotContext ctx, Vector2 playerPos)
        {
            if (_trackedBossPositions.Count == 0) return null;

            // Collect currently visible entity IDs so we don't loop back to an already-visible
            // frozen/untargetable boss statue via the off-bubble memory fallback.
            HashSet<long>? visibleIds = null;
            var entities = ctx.Game?.EntityListWrapper?.OnlyValidEntities;
            if (entities != null)
            {
                visibleIds = new HashSet<long>();
                foreach (var e in entities)
                    visibleIds.Add(e.Id);
            }

            var toRemove = new List<long>();
            Vector2? best = null;
            float bestDist = float.MaxValue;

            foreach (var kv in _trackedBossPositions)
            {
                if (_killedBossIds.Contains(kv.Key))
                {
                    toRemove.Add(kv.Key);
                    continue;
                }
                if (visibleIds != null && visibleIds.Contains(kv.Key))
                    continue;
                float d = Vector2.Distance(playerPos, kv.Value);
                if (d <= 25f)
                {
                    toRemove.Add(kv.Key);
                    continue;
                }
                var snapped = ctx.Exploration.SnapToActiveBlob(kv.Value, 35f);
                if (!snapped.HasValue) continue;
                if (IsFailedExploreTarget(snapped.Value)) continue;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = snapped.Value;
                }
            }

            foreach (var id in toRemove)
                _trackedBossPositions.Remove(id);

            return best;
        }

        /// <summary>Returns the highest-priority map-wide Boss Radar navigation target:
        ///   1) On-blob Boss Beacon (MapBoss / AuguryBossObject from TileEntities or MinimapIcons)
        ///   2) Highest-priority unvisited TileMap Boss/Arena tile hint
        ///   3) Nearest walkable region on our active blob toward an off-blob (sealed Boss Arena) beacon</summary>
        private Vector2? TryGetBossRadarTarget(BotContext ctx, Vector2 playerPos, out string label, out bool isBossAltarBeacon)
        {
            label = "Sprinting to Boss";
            isBossAltarBeacon = false;

            // 1. On-blob Boss Beacons (MapBoss / AuguryBossObject)
            Vector2? bestBeacon = null;
            float bestBeaconDist = float.MaxValue;
            Vector2? offBlobBeacon = null;
            float offBlobDist = float.MaxValue;

            foreach (var kv in _rememberedBossBeacons)
            {
                var pos = kv.Value;
                if (IsBossHintVisited(pos)) continue;

                var snapped = ctx.Exploration.SnapToActiveBlob(pos, 35f);
                if (snapped.HasValue && Vector2.Distance(snapped.Value, pos) <= 35f)
                {
                    if (IsFailedExploreTarget(snapped.Value) || IsBossHintVisited(snapped.Value)) continue;
                    float d = Vector2.Distance(playerPos, snapped.Value);
                    if (d < bestBeaconDist)
                    {
                        bestBeaconDist = d;
                        bestBeacon = snapped.Value;
                    }
                }
                else
                {
                    float d = Vector2.Distance(playerPos, pos);
                    if (d < offBlobDist)
                    {
                        offBlobDist = d;
                        offBlobBeacon = pos;
                    }
                }
            }

            if (bestBeacon.HasValue)
            {
                label = "Sprinting to Boss beacon";
                isBossAltarBeacon = true;
                return bestBeacon.Value;
            }

            // 2. TileMap Boss/Arena landmark hints (sorted by priority: boss > arena > chamber/stairs)
            Vector2? bestHint = null;
            int bestHintPrio = -1;
            float bestHintDist = float.MaxValue;
            string bestHintName = "";

            foreach (var h in _tileBossHints)
            {
                if (IsBossHintVisited(h.Pos) || IsFailedExploreTarget(h.Pos)) continue;
                float d = Vector2.Distance(playerPos, h.Pos);
                if (h.Priority > bestHintPrio || (h.Priority == bestHintPrio && d < bestHintDist))
                {
                    bestHintPrio = h.Priority;
                    bestHintDist = d;
                    bestHint = h.Pos;
                    bestHintName = h.Label;
                }
            }

            if (bestHint.HasValue)
            {
                label = $"Sprinting to Boss tile '{bestHintName}'";
                return bestHint.Value;
            }

            // 3. Off-blob sealed Boss Arena beacon: push toward the walkable region on our active blob
            //    physically closest to the Boss Arena so TileEntities spots the Boss Arena door fast!
            if (offBlobBeacon.HasValue && ctx.Exploration.ActiveBlob != null && ctx.Exploration.ActiveBlob.Regions.Count > 0)
            {
                Vector2? bestRegion = null;
                float bestToArena = float.MaxValue;
                foreach (var r in ctx.Exploration.ActiveBlob.Regions)
                {
                    if (r.CellCount < 15) continue;
                    if (IsBossHintVisited(r.Center) || IsFailedExploreTarget(r.Center)) continue;
                    float dToArena = Vector2.Distance(r.Center, offBlobBeacon.Value);
                    if (dToArena < bestToArena)
                    {
                        bestToArena = dToArena;
                        bestRegion = r.Center;
                    }
                }
                if (bestRegion.HasValue && Vector2.Distance(playerPos, bestRegion.Value) > 35f)
                {
                    label = "Sprinting toward sealed Boss Arena";
                    return bestRegion.Value;
                }
            }

            return null;
        }

        /// <summary>
        /// Drops a safety portal (PortalKey) once per map right before entering a Boss Arena door
        /// or on first sight of the Map Boss so any death re-entry lands right next to the boss.
        /// Retries once after 1.0s if no portal spawned on the first key press (e.g. hit/stun recovery).
        /// </summary>
        private bool TryDropSafetyPortalBeforeBoss(BotContext ctx, Vector2 playerPos)
        {
            if (_safetyPortalHoldUntil != DateTime.MinValue)
            {
                if (DateTime.Now < _safetyPortalHoldUntil)
                {
                    Status = "[AtlasRush] Dropping safety portal before Boss...";
                    Decision = "SafetyPortal";
                    return true;
                }
                _safetyPortalHoldUntil = DateTime.MinValue;
            }

            if (!AtlasBossRush || IsInSubZone || _safetyPortalDropped || _bossKilled)
                return false;
            if (ctx.Interaction.IsBusy || ctx.Mechanics.ActiveMechanic != null)
                return false;

            var gc = ctx.Game;
            var portalKey = ctx.Settings.Run.PortalKey.Value.Key;
            if (portalKey == System.Windows.Forms.Keys.None)
            {
                _safetyPortalDropped = true;
                return false;
            }

            // If we already tried once recently, wait 1.0s before verifying whether a portal appeared
            if (_safetyPortalAttempts > 0)
            {
                var verifyPortal = ModeHelpers.FindNearestPortal(gc);
                if (verifyPortal != null && verifyPortal.DistancePlayer <= 65f)
                {
                    _safetyPortalDropped = true;
                    return false;
                }
                if (_safetyPortalAttempts >= 2)
                {
                    _safetyPortalDropped = true;
                    return false;
                }
                if ((DateTime.Now - _safetyPortalLastAttempt).TotalSeconds < 1.0)
                    return false;
            }

            // Trigger 1: Standing right outside an unvisited Boss Arena transition (<= 45g)
            string? triggerReason = null;
            bool onCompactArena = _inBossArena &&
                (ctx.Exploration.ActiveBlob == null || ctx.Exploration.ActiveBlob.Regions.Count <= 14);
            if (!onCompactArena)
            {
                var currentAreaName = gc.Area?.CurrentArea?.Name;
                foreach (var t in ctx.Entities.AreaTransitions)
                {
                    if (t == null || !t.IsValid || !t.IsTargetable) continue;
                    if (!IsBossArenaTransition(t.RenderName, t.Path, currentAreaName)) continue;
                    if (IsBossTransitionVisited(t.GridPosNum)) continue;
                    float d = Vector2.Distance(playerPos, t.GridPosNum);
                    if (d <= 45f)
                    {
                        triggerReason = $"Boss Arena '{t.RenderName}' ({d:F0}g)";
                        break;
                    }
                }
            }

            // Trigger 2: Live Map Boss spotted within 135g (open-arena maps or first boss sight)
            if (triggerReason == null)
            {
                var boss = FindNearestAliveUnique(ctx, playerPos);
                if (boss != null)
                {
                    float dBoss = Vector2.Distance(playerPos, boss.GridPosNum);
                    if (dBoss <= 135f)
                        triggerReason = $"Boss '{boss.RenderName}' ({dBoss:F0}g)";
                }
            }

            if (triggerReason == null)
                return false;

            // Only check for an existing portal AFTER we actually reached the Boss / Boss Arena
            // (checking earlier would trigger on the map entrance portal at spawn!).
            var existingPortal = ModeHelpers.FindNearestPortal(gc);
            if (existingPortal != null && existingPortal.DistancePlayer <= 55f)
            {
                _safetyPortalDropped = true;
                return false;
            }

            // Stop movement & channeling cleanly so the Portal Scroll cast isn't cancelled
            if (ctx.Navigation.IsNavigating)
                ctx.Navigation.Stop(gc);
            BotInput.StopMovement();
            if (ctx.Combat.IsChanneling)
                ctx.Combat.ForceReleaseChannel();
            if (BotInput.HasHeldKeys)
                BotInput.ReleaseAllKeys();

            if (!BotInput.CanAct)
            {
                Status = "[AtlasRush] Preparing safety portal before Boss...";
                Decision = "SafetyPortal";
                return true;
            }

            if (BotInput.PressKey(portalKey))
            {
                _safetyPortalAttempts++;
                _safetyPortalLastAttempt = DateTime.Now;
                _safetyPortalHoldUntil = DateTime.Now.AddMilliseconds(420);
                Status = $"[AtlasRush] Safety portal dropped ({triggerReason})";
                Decision = "SafetyPortal";
                ctx.Log($"[Wave] Safety portal dropped before {triggerReason} (attempt {_safetyPortalAttempts}/2)!");
                return true;
            }

            return false;
        }

        // Shrines & world interactables moved to PassiveRadarService + WorldActivationTask.

        private WaveAction? TryGetBossArenaTransitionAction(BotContext ctx, Vector2 playerPos)
        {
            var currentAreaName = ctx.Game.Area?.CurrentArea?.Name;

            // 1. Check live targetable AreaTransition entities first — ALWAYS union EntityCache
            //    with OnlyValidEntities (and TileEntities fallback below) so multi-part maps like
            //    Tropical Island 'Cave' are never hidden behind an unrelated transition in EntityCache!
            ExileCore.PoEMemory.MemoryObjects.Entity? bestLive = null;
            float bestLiveDist = float.MaxValue;
            var seenTransIds = new HashSet<uint>();
            var liveTransitions = new List<ExileCore.PoEMemory.MemoryObjects.Entity>();
            foreach (var ce in ctx.Entities.AreaTransitions)
            {
                if (ce != null && ce.IsValid && seenTransIds.Add(ce.Id))
                    liveTransitions.Add(ce);
            }
            if (ctx.Game?.EntityListWrapper?.OnlyValidEntities != null)
            {
                foreach (var oe in ctx.Game.EntityListWrapper.OnlyValidEntities)
                {
                    if (oe != null && oe.IsValid && oe.Type == ExileCore.Shared.Enums.EntityType.AreaTransition &&
                        seenTransIds.Add(oe.Id))
                    {
                        liveTransitions.Add(oe);
                    }
                }
            }
            bool canTakeForwardSameArea = ctx.Exploration.ActiveBlobIndex > 0 && !_bossKilled && !_sawUniqueBoss;
            foreach (var t in liveTransitions)
            {
                if (t == null || !t.IsValid || !t.IsTargetable) continue;
                bool farFromLanding = _newBlobLandingPos == Vector2.Zero
                    || Vector2.Distance(t.GridPosNum, _newBlobLandingPos) > 85f;
                if (!IsBossArenaTransition(t.RenderName, t.Path, currentAreaName,
                        allowSameAreaForwardTransition: canTakeForwardSameArea && farFromLanding)) continue;
                if (IsBossTransitionVisited(t.GridPosNum)) continue;
                if (_bossTransitionAttempts.GetValueOrDefault(t.Id) >= MaxBossTransitionAttempts) continue;

                float d = Vector2.Distance(playerPos, t.GridPosNum);
                if (d < bestLiveDist)
                {
                    bestLiveDist = d;
                    bestLive = t;
                }
            }

            if (bestLive != null)
            {
                // Hand off to InteractionSystem once within 45g (it navigates right up to InteractRadius
                // and clicks without ever adding the Boss Arena doorway to _failedExploreTargets).
                if (bestLiveDist <= 45f)
                {
                    ctx.Log($"[Wave] Clicking Boss Arena transition '{bestLive.RenderName}' (id={bestLive.Id}, dist={bestLiveDist:F0}g)");
                    _pendingBossTransitionId = bestLive.Id;
                    _pendingBossTransitionPos = bestLive.GridPosNum;
                    return WaveAction.Interact(bestLive.Id, bestLive.GridPosNum);
                }
                // Snap onto our active walkable blob first (up to 45g) so recessed doorways like
                // Jungle Valley's 'The Loom Chamber', Tropical Island 'Cave', or Mausoleum's 'Arena' resolve cleanly.
                var navPos = ctx.Exploration.SnapToActiveBlob(bestLive.GridPosNum, 45f)
                    ?? (ctx.Game != null ? ctx.Navigation.FindNearestWalkable(ctx.Game, bestLive.GridPosNum, searchRadius: 45) : null)
                    ?? bestLive.GridPosNum;
                if (!IsFailedExploreTarget(navPos))
                    return WaveAction.Explore(navPos);

                var wideSnap = ctx.Exploration.SnapToActiveBlob(bestLive.GridPosNum, 65f);
                if (wideSnap.HasValue && !IsFailedExploreTarget(wideSnap.Value))
                    return WaveAction.Explore(wideSnap.Value);

                if (bestLiveDist <= 65f)
                {
                    _pendingBossTransitionId = bestLive.Id;
                    _pendingBossTransitionPos = bestLive.GridPosNum;
                    return WaveAction.Interact(bestLive.Id, bestLive.GridPosNum);
                }
            }

            // 2. Long-range Boss Arena doors spotted via TileEntities (~400g) & ServerData.MinimapIcons (~250g+)
            Vector2? bestRadarDoor = null;
            float bestRadarDoorDist = float.MaxValue;
            var staleDoorIds = new List<uint>();
            foreach (var kv in _rememberedBossDoors)
            {
                if (IsBossTransitionVisited(kv.Value))
                {
                    staleDoorIds.Add(kv.Key);
                    continue;
                }
                var navPos = ctx.Exploration.SnapToActiveBlob(kv.Value, 50f)
                    ?? ctx.Exploration.SnapToActiveBlob(kv.Value, 85f)
                    ?? (ctx.Game != null ? ctx.Navigation.FindNearestWalkable(ctx.Game, kv.Value, searchRadius: 45) : null);
                if (!navPos.HasValue) continue;
                if (IsFailedExploreTarget(navPos.Value)) continue;

                float d = Vector2.Distance(playerPos, kv.Value);
                if (d <= 12f)
                {
                    // Do NOT delete the remembered Boss Arena door just because we passed within 12g during combat!
                    // Only IsBossTransitionVisited (entering a new blob / landing there) marks a door visited.
                    continue;
                }
                if (d < bestRadarDoorDist)
                {
                    bestRadarDoorDist = d;
                    bestRadarDoor = navPos.Value;
                }
            }
            foreach (var id in staleDoorIds)
                _rememberedBossDoors.Remove(id);

            if (bestRadarDoor.HasValue)
                return WaveAction.Explore(bestRadarDoor.Value);

            // 2b. Live TileEntities sweep fallback (catches Cave / Arena transitions not yet promoted to _rememberedBossDoors)
            if (ctx.Game != null)
            {
                Vector2? bestTileDoor = null;
                float bestTileDist = float.MaxValue;
                foreach (var te in Tasks.PassiveRadarService.GetCachedTileEntities(ctx.Game))
                {
                    if (te.Type != ExileCore.Shared.Enums.EntityType.AreaTransition &&
                        !te.Path.Contains("AreaTransition", StringComparison.OrdinalIgnoreCase))
                        continue;
                    bool farFromLanding = _newBlobLandingPos == Vector2.Zero
                        || Vector2.Distance(te.GridPosNum, _newBlobLandingPos) > 85f;
                    if (!IsBossArenaTransition(te.RenderName, te.Path, currentAreaName,
                            allowSameAreaForwardTransition: canTakeForwardSameArea && farFromLanding)) continue;
                    if (IsBossTransitionVisited(te.GridPosNum)) continue;

                    var navPos = ctx.Exploration.SnapToActiveBlob(te.GridPosNum, 50f);
                    if (!navPos.HasValue || IsFailedExploreTarget(navPos.Value)) continue;

                    float d = Vector2.Distance(playerPos, te.GridPosNum);
                    if (d <= 12f || d >= bestTileDist) continue;
                    bestTileDist = d;
                    bestTileDoor = navPos.Value;
                }
                if (bestTileDoor.HasValue)
                    return WaveAction.Explore(bestTileDoor.Value);
            }

            // 3. Fallback: check ExplorationMap.KnownTransitions recorded earlier in this blob
            int activeBlob = ctx.Exploration.ActiveBlobIndex;
            Vector2? bestKnown = null;
            float bestKnownDist = float.MaxValue;
            foreach (var kt in ctx.Exploration.KnownTransitions)
            {
                if (kt.SourceBlobIndex != activeBlob) continue;
                bool farFromLanding = _newBlobLandingPos == Vector2.Zero
                    || Vector2.Distance(kt.GridPos, _newBlobLandingPos) > 85f;
                if (!IsBossArenaTransition(kt.Name, kt.Name, currentAreaName,
                        allowSameAreaForwardTransition: canTakeForwardSameArea && farFromLanding)) continue;
                if (IsBossTransitionVisited(kt.GridPos)) continue;

                var navPos = ctx.Exploration.SnapToActiveBlob(kt.GridPos, 50f)
                    ?? (ctx.Game != null ? ctx.Navigation.FindNearestWalkable(ctx.Game, kt.GridPos, searchRadius: 50) : null)
                    ?? kt.GridPos;
                if (IsFailedExploreTarget(navPos)) continue;

                float d = Vector2.Distance(playerPos, kt.GridPos);
                if (d < bestKnownDist)
                {
                    bestKnownDist = d;
                    bestKnown = navPos;
                }
            }

            if (bestKnown.HasValue)
            {
                // If we arrived right at the remembered transition and no live entity exists, give up on it
                if (bestKnownDist <= 22f)
                {
                    MarkBossTransitionVisited(bestKnown.Value);
                    return null;
                }
                return WaveAction.Explore(bestKnown.Value);
            }

            return null;
        }

        /// <summary>Execute the chosen action. Returns true if map is done (ExitMap).</summary>
        private bool Execute(WaveAction action, BotContext ctx, ExileCore.GameController gc, Vector2 playerPos)
        {
            switch (action.Type)
            {
                case WaveActionType.Explore:
                    // Hold outside freshly opened Strongbox ambush radius (48g for 4.5s) so Explore
                    // never walks back into spawning Ice Nova / Detonate Dead / Pale Blackguard packs!
                    if (_passiveRadar.OpeningStrongboxes.Count > 0)
                    {
                        var nowBox = DateTime.Now;
                        foreach (var kv in _passiveRadar.OpeningStrongboxes)
                        {
                            if ((nowBox - kv.Value.StartedAt).TotalSeconds < 4.5 &&
                                Vector2.Distance(action.TargetGridPos, kv.Value.Pos) < 48f &&
                                Vector2.Distance(playerPos, kv.Value.Pos) < 62f)
                            {
                                if (ctx.Navigation.IsNavigating)
                                    ctx.Navigation.Stop(gc);
                                BotInput.StopMovement();
                                Status = "Holding safe range from opening Strongbox";
                                return false;
                            }
                        }
                    }

                    // Ranged survival brake: hard-brake Explore when a live hostile closes inside 46g,
                    // a real pack (4+ mobs) is within 56g, or an ambush emerges inside 30g — keeps archer
                    // safely at bow range (especially approaching Shrine packs!) without stalling on 1 distant mob.
                    if (ctx.Combat.Profile.Positioning == CombatPositioning.Ranged &&
                        (_lastSafety.NearestLiveMobDist <= 66f ||
                         (_lastSafety.LiveHostileCount >= 3 && _lastSafety.NearestLiveMobDist <= 74f) ||
                         (ctx.Combat.NearestDormantPos.HasValue &&
                          Vector2.Distance(playerPos, ctx.Combat.NearestDormantPos.Value) <= 36f)))
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);

                        // Emergency close-range evade inside Explore: if mobs already breached <= 28g,
                        // NEVER freeze via StopMovement() — pop flasks and blink/run straight away!
                        if (_lastSafety.NearestLiveMobDist <= 28f && _lastSafety.NearestLiveMobPos != Vector2.Zero)
                        {
                            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                            var away = playerPos - _lastSafety.NearestLiveMobPos;
                            var awayDir = away.LengthSquared() > 0.5f ? Vector2.Normalize(away) : new Vector2(1f, 0f);
                            var fleeTarget = playerPos + awayDir * 34f;
                            var pfExplore = gc.IngameState?.Data?.RawFramePathfindingData;
                            if (pfExplore != null && pfExplore.Length > 0 && pfExplore[0].Length > 0)
                            {
                                var opt = new TacticalSafety.EvalOptions
                                {
                                    PlayerPos = playerPos,
                                    PreferredDir = awayDir,
                                    HazardCenter = _lastSafety.NearestLiveMobPos,
                                    MobAvoidanceWeight = 1.8f,
                                    HazardWeight = 2.8f,
                                    RequireWalkLos = true,
                                    MinWalkCell = 2,
                                    ExtraPenalty = spot => EvaluateRangedLandingPenalty(ctx, spot),
                                };
                                var safeSpot = TacticalSafety.FindSafestSpot(
                                    pfExplore, ctx.Threat, ctx.Threat.NearbyMobPositions, 34f, in opt);
                                if (safeSpot.HasValue)
                                    fleeTarget = safeSpot.Value;
                            }

                            bool blinked = false;
                            foreach (var ms in ctx.Navigation.MovementSkills)
                            {
                                if (!SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false)) continue;
                                if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                                if (!SafeSkillHelper.IsInstant(ms.ActorSkill)) continue;
                                var wr = gc.Window.GetWindowRectangle();
                                var scr = NavigationSystem.ClampWalkScreenPoint(
                                    Pathfinding.GridToScreen(gc, fleeTarget), wr.Width, wr.Height);
                                if (BotInput.ForceCursorPressKey(new Vector2(wr.X + scr.X, wr.Y + scr.Y), ms.Key, instantSkill: true))
                                {
                                    ms.LastUsedAt = DateTime.Now;
                                    _closeKiteShootUntil = DateTime.Now.AddMilliseconds(550);
                                    blinked = true;
                                    break;
                                }
                            }
                            if (!blinked)
                                ctx.Navigation.MoveToward(gc, fleeTarget);

                            _forceReEval = true;
                            Status = $"Explore close-evade ({_lastSafety.NearestLiveMobDist:F0}g)";
                            return false;
                        }

                        bool isRangedExplore = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
                        if (!isRangedExplore || _lastSafety.NearestLiveMobDist > 54f)
                            BotInput.StopMovement();
                        ctx.Combat.InvalidateThreatScan();
                        ctx.Combat.SuppressTargetedSkills = false;
                        ctx.Combat.SuppressPositioning = false;
                        ctx.Combat.Tick(ctx);
                        if (ctx.Combat.WantsToMove && ctx.Combat.MoveTargetGrid != Vector2.Zero && !BotInput.IsCursorLocked)
                            ctx.Navigation.MoveToward(gc, ctx.Combat.MoveTargetGrid);
                        else if (isRangedExplore && _lastSafety.NearestLiveMobDist <= 54f && !BotInput.IsCursorLocked)
                        {
                            var awayDir = playerPos - _lastSafety.NearestLiveMobPos;
                            if (awayDir.LengthSquared() > 0.5f)
                                ctx.Navigation.MoveToward(gc, playerPos + Vector2.Normalize(awayDir) * 30f);
                        }
                        _forceReEval = true;
                        Status = "Braking Explore — firing at spotted hostiles";
                        return false;
                    }

                    // Navigate to exploration target — only repath if target changed significantly
                    // AND enough time has passed. Frequent repaths cause movement key spam
                    // (stop+start each time) which can trigger anti-cheat disconnects.
                    var currentDest = ctx.Navigation.Destination ?? Vector2.Zero;
                    var distToNewTarget = Vector2.Distance(currentDest, action.TargetGridPos);
                    var timeSinceRepath = (DateTime.Now - _lastExplorePath).TotalMilliseconds;

                    if (!ctx.Navigation.IsNavigating ||
                        (distToNewTarget > 30f && timeSinceRepath > 500))
                    {
                        bool pathOk = ctx.Navigation.NavigateTo(gc, action.TargetGridPos);
                        _lastExplorePath = DateTime.Now;

                        if (!pathOk)
                        {
                            // Pathfinding failed — target is unreachable. Mark it so we don't
                            // keep retrying the same position every tick.
                            AddFailedExploreTarget(action.TargetGridPos);
                            ctx.Perf.RecordFailure("explore", "no path");
                            ctx.Log($"[Wave] Explore target unreachable ({action.TargetGridPos.X:F0},{action.TargetGridPos.Y:F0}) — {_failedExploreTargets.Count} failed targets");

                            // Global non-resettable unreachable-loop guard (fixes 58-min Run 936 stall).
                            var nowUnreach = DateTime.Now;
                            if (_exploreGlobalUnreachableSince == DateTime.MinValue)
                            {
                                _exploreGlobalUnreachableSince = nowUnreach;
                                _exploreUnreachableAnchor = playerPos;
                            }
                            else if (Vector2.Distance(playerPos, _exploreUnreachableAnchor) > 35f)
                            {
                                _exploreUnreachableAnchor = playerPos;
                                _exploreUnreachableStreak = 0;
                                _exploreGlobalUnreachableSince = nowUnreach;
                            }
                            _exploreUnreachableStreak++;
                            // When trapped next to an Augury cauldron / Abyss rock / water edge, A* fails for
                            // every target in the map. Try a short direct nudge toward the nearest walkable cell
                            // before ever abandoning a partially cleared map.
                            if (_exploreUnreachableStreak == 3 || _exploreUnreachableStreak == 8 || _exploreUnreachableStreak == 14)
                            {
                                var nearWalk = ctx.Navigation.FindNearestWalkable(gc, playerPos, searchRadius: 20);
                                if (nearWalk.HasValue && Vector2.Distance(playerPos, nearWalk.Value) >= 3f && BotInput.CanAct)
                                {
                                    var wPos = new Vector2(nearWalk.Value.X * 10.87f, nearWalk.Value.Y * 10.87f);
                                    var pz = gc.Player.BoundsCenterPosNum.Z;
                                    var sp = gc.IngameState.Camera.WorldToScreen(new Vector3(wPos.X, wPos.Y, pz));
                                    var wr = gc.Window.GetWindowRectangle();
                                    BotInput.StartMovement(new Vector2(wr.X + sp.X, wr.Y + sp.Y), ctx.Navigation.MoveKey);
                                    ctx.Log($"[Wave] Unsticking player from unwalkable cell ({playerPos.X:F0},{playerPos.Y:F0}) -> ({nearWalk.Value.X:F0},{nearWalk.Value.Y:F0}) (streak={_exploreUnreachableStreak})");
                                }
                            }
                            double unreachSec = (nowUnreach - _exploreGlobalUnreachableSince).TotalSeconds;
                            // Require at least 18s before exiting on streak so post-relog terrain/grid settle
                            // doesn't immediately abort a valid map in 6s.
                            if ((_exploreUnreachableStreak >= 20 && unreachSec >= 18.0) || unreachSec >= 90.0)
                            {
                                ctx.Navigation.Stop(gc);
                                ctx.Log($"[Wave] Global Explore unreachable stall (streak={_exploreUnreachableStreak}, elapsed={unreachSec:F0}s, cov={ctx.Exploration.ActiveBlobCoverage:P0}) — exiting map cleanly");
                                _exploreUnreachableStreak = 0;
                                _exploreGlobalUnreachableSince = DateTime.MinValue;
                                Status = $"Explore unreachable stall ({ctx.Exploration.ActiveBlobCoverage:P0}) — exiting map";
                                return true;
                            }

                            // Immediate fallback: try standard exploration (terrain-based, always reachable)
                            var fallback = ctx.Exploration.GetNextExplorationTarget(playerPos);
                            if (fallback.HasValue)
                                ctx.Navigation.NavigateTo(gc, fallback.Value);
                        }
                        else if (_exploreUnreachableStreak > 0 &&
                                 Vector2.Distance(playerPos, _exploreUnreachableAnchor) > 35f)
                        {
                            _exploreUnreachableStreak = 0;
                            _exploreGlobalUnreachableSince = DateTime.MinValue;
                        }
                    }
                    // Safety watchdog: if we make zero progress toward the same Explore target for 22s
                    // of ACTUAL Explore time (ignoring time spent in Combat, Looting, Mechanics, Shrines, or Dodge),
                    // blacklist it so remembered unreachable mechanics never stall forever.
                    var nowWatch = DateTime.Now;
                    float distToExploreTarget = Vector2.Distance(playerPos, action.TargetGridPos);
                    bool resumedAfterOtherTask = _exploreWatchLastTick != DateTime.MinValue &&
                                                 (nowWatch - _exploreWatchLastTick).TotalSeconds > 1.5;
                    bool recentlyDodged = (nowWatch - _lastDodgeTime).TotalSeconds < 3.0;
                    _exploreWatchLastTick = nowWatch;

                    if (Vector2.Distance(_exploreWatchTarget, action.TargetGridPos) > 25f || resumedAfterOtherTask)
                    {
                        _exploreWatchTarget = action.TargetGridPos;
                        _exploreWatchBestDist = distToExploreTarget;
                        _exploreWatchProgressAt = nowWatch;
                    }
                    else if (distToExploreTarget < _exploreWatchBestDist - 6f || ctx.Combat.InCombat || recentlyDodged)
                    {
                        if (distToExploreTarget < _exploreWatchBestDist)
                            _exploreWatchBestDist = distToExploreTarget;
                        _exploreWatchProgressAt = nowWatch;
                    }
                    else if ((nowWatch - _exploreWatchProgressAt).TotalSeconds > 22.0)
                    {
                        AddFailedExploreTarget(action.TargetGridPos);
                        ctx.Navigation.Stop(gc);
                        _exploreWatchTarget = Vector2.Zero;
                        _exploreWatchBestDist = float.MaxValue;
                        _exploreWatchProgressAt = nowWatch;
                        _forceReEval = true;
                        ctx.Log($"[Wave] Explore target stalled >22s ({action.TargetGridPos.X:F0},{action.TargetGridPos.Y:F0}, dist={distToExploreTarget:F0}g) — skipping target");
                        return false;
                    }

                    // Hard player-position stationary watchdog: catches ClearPlan global stall /
                    // oscillating zero-waypoint Explore targets where TargetGridPos shifts every tick
                    // while the character stands completely still (e.g. 10-min stall at cov=70%).
                    if (_explorePlayerMovedAt == DateTime.MinValue || resumedAfterOtherTask ||
                        ctx.Combat.InCombat || recentlyDodged ||
                        Vector2.Distance(playerPos, _exploreLastPlayerPos) > 8f)
                    {
                        _exploreLastPlayerPos = playerPos;
                        _explorePlayerMovedAt = nowWatch;
                    }
                    else
                    {
                        double stationarySec = (nowWatch - _explorePlayerMovedAt).TotalSeconds;
                        if (stationarySec > 45.0)
                        {
                            ctx.Navigation.Stop(gc);
                            _explorePlayerMovedAt = nowWatch;
                            ctx.Log($"[Wave] Explore hard-stall ({stationarySec:F0}s stationary at cov={ctx.Exploration.ActiveBlobCoverage:P0}) — exiting map cleanly");
                            Status = $"Explore stalled ({ctx.Exploration.ActiveBlobCoverage:P0}) — exiting map";
                            return true;
                        }
                        if (stationarySec > 20.0 && !ctx.Navigation.IsNavigating)
                        {
                            AddFailedExploreTarget(action.TargetGridPos);
                            var fallback = ctx.Exploration.GetNextExplorationTarget(playerPos);
                            if (fallback.HasValue)
                                ctx.Navigation.NavigateTo(gc, fallback.Value);
                            _forceReEval = true;
                        }
                    }

                    // Non-resettable global map progress watchdog: catches multi-minute/multi-hour stalls
                    // even when Combat.InCombat or resumedAfterOtherTask flickers (e.g. frozen boss/arena).
                    float curCov = ctx.Exploration.ActiveBlobCoverage;
                    bool madeGlobalProgress = _exploreGlobalProgressAt == DateTime.MinValue
                        || curCov >= _exploreGlobalProgressCov + 0.015f
                        || _killedBossIds.Count > _exploreGlobalProgressKills
                        || ctx.Mechanics.ActiveMechanic != null;
                    if (madeGlobalProgress)
                    {
                        _exploreGlobalProgressAt = nowWatch;
                        _exploreGlobalProgressCov = curCov;
                        _exploreGlobalProgressPos = playerPos;
                        _exploreGlobalProgressKills = _killedBossIds.Count;
                    }
                    else if ((nowWatch - _exploreGlobalProgressAt).TotalSeconds > 60.0)
                    {
                        ctx.Navigation.Stop(gc);
                        _exploreGlobalProgressAt = nowWatch;
                        ctx.Log($"[Wave] Global Explore watchdog triggered (>60s no progress at cov={curCov:P0}) — exiting map cleanly");
                        Status = $"No map progress >60s ({curCov:P0}) — exiting map";
                        return true;
                    }

                    ctx.Navigation.Tick(gc);
                    if (!Status.StartsWith("[AtlasRush]", StringComparison.Ordinal))
                        Status = AtlasBossRush
                            ? $"[AtlasRush] Seeking boss ({ctx.Exploration.ActiveBlobCoverage:P0})"
                            : $"Exploring ({ctx.Exploration.ActiveBlobCoverage:P0})";
                    return false;

                case WaveActionType.PickupLoot:
                    _lootPickup.TryStartPickupById(ctx, action.TargetEntityId, "PickupLoot", _lastSafety);
                    return false;

                case WaveActionType.Interact:
                    var interactEntity = FindEntity(ctx, action.TargetEntityId);
                    if (interactEntity == null)
                    {
                        foreach (var t in ctx.Entities.AreaTransitions)
                            if (t != null && t.IsValid && t.Id == action.TargetEntityId) { interactEntity = t; break; }
                    }
                    if (interactEntity == null)
                    {
                        foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                            if (e != null && e.IsValid && e.Id == action.TargetEntityId) { interactEntity = e; break; }
                    }
                    if (interactEntity != null)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        ctx.Interaction.InteractWithEntity(interactEntity, ctx.Navigation);
                        Status = $"Interacting: {interactEntity.RenderName}";
                    }
                    return false;

                case WaveActionType.EngageMechanic:
                    if (action.MechanicEntry.HasValue)
                    {
                        var entry = action.MechanicEntry.Value;
                        _deferred.MarkEngaged(entry.Mechanic);

                        // Navigate to mechanic position — detection will re-trigger on arrival
                        var dist = Vector2.Distance(playerPos, entry.GridPos);
                        if (dist > 30f)
                        {
                            ctx.Navigation.NavigateTo(gc, entry.GridPos);
                            ctx.Navigation.Tick(gc);
                            Status = $"Moving to deferred {entry.Mechanic.Name}";
                        }
                        else
                        {
                            // Close enough — let mechanic detection pick it up next scan
                            _lastMechanicScan = DateTime.MinValue; // force immediate rescan
                        }
                    }
                    return false;

                case WaveActionType.NavigateToMechanic:
                    ctx.Navigation.NavigateTo(gc, action.TargetGridPos);
                    ctx.Navigation.Tick(gc);
                    Status = "Navigating to mechanic";
                    return false;

                case WaveActionType.ExitMap:
                    Status = "Map complete";
                    return true;

                case WaveActionType.None:
                default:
                    // Tick navigation if we're already moving
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Tick(gc);
                    return false;
            }
        }

        /// <summary>
        /// Top-priority threat evasion. Interrupts looting, interactions, and non-instant casts
        /// whenever ThreatSystem detects a boss/rare slam, ground explosion, Volatile, Bearers,
        /// incoming mortar/projectile, or sudden HP-drop puddle.
        /// Prefers instant movement skill (Frostblink) → Leap Slam → direct walk evade.
        /// </summary>
        private bool TryDodge(BotContext ctx, Vector2 playerPos)
        {
            var gc = ctx.Game;
            var now = DateTime.Now;

            // Continue brief walk-evade burst (Strongbox escape or cooldown dodge)
            if (now < _dodgeWalkUntil && _dodgeWalkTarget != Vector2.Zero)
            {
                // Stop Strongbox retreat early only once safely >= 68g away from the box so Ice Nova /
                // Lightning Storm / Detonate Dead and spawn packs never catch us walking back in!
                if (_strongboxRetreatCenter != Vector2.Zero &&
                    Vector2.Distance(playerPos, _strongboxRetreatCenter) >= 68f)
                {
                    _dodgeWalkUntil = DateTime.MinValue;
                    _dodgeWalkTarget = Vector2.Zero;
                    _strongboxRetreatCenter = Vector2.Zero;
                    _strongboxBlinkAt = DateTime.MinValue;
                }
                else
                {
                    // Immediately shatter Strongbox Freeze or top up flasks during retreat!
                    if (_strongboxRetreatCenter != Vector2.Zero &&
                        (ctx.Threat.IsFrozen || ctx.Combat.EffectiveHpPercent < 0.85f))
                    {
                        ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                    }

                    // Bulletproof Strongbox escape:
                    // NEVER stand still spamming repeated blinks! Allow at most 1 quick retry (after 220ms)
                    // if the initial Shift+Q blink didn't displace us yet, OR 1 W chain if already displaced.
                    // On ALL other ticks, continuously sprint away so we never stall at 7g inside Ice Nova/DD!
                    float distFromBox = _strongboxRetreatCenter != Vector2.Zero
                        ? Vector2.Distance(playerPos, _strongboxRetreatCenter)
                        : float.MaxValue;
                    bool alreadyDisplaced = Vector2.Distance(playerPos, _strongboxBlinkFromPos) >= 12f;
                    double msSinceTry = _strongboxBlinkLastTryAt == DateTime.MinValue
                        ? 9999.0
                        : (now - _strongboxBlinkLastTryAt).TotalMilliseconds;

                    bool wantChainOrRetry =
                        _strongboxRetreatCenter != Vector2.Zero &&
                        _strongboxBlinkAt != DateTime.MinValue &&
                        _strongboxBlinkRetryCount < 1 &&
                        !BotInput.IsCursorLocked &&
                        ((!alreadyDisplaced && msSinceTry >= 220 && distFromBox < 26f) ||
                         (alreadyDisplaced && msSinceTry >= 220 && distFromBox < 26f));

                    bool retryBlinkFired = false;
                    if (wantChainOrRetry)
                    {
                        MovementSkillInfo? retrySkill = null;
                        foreach (var ms in ctx.Navigation.MovementSkills)
                        {
                            if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                            bool isDifferent = _strongboxLastBlinkKey != System.Windows.Forms.Keys.None && ms.Key != _strongboxLastBlinkKey;
                            if (alreadyDisplaced && isDifferent) { retrySkill = ms; break; }
                            if (!alreadyDisplaced && SafeSkillHelper.IsInstant(ms.ActorSkill)) { retrySkill = ms; break; }
                            if (!alreadyDisplaced) retrySkill ??= ms;
                        }

                        if (retrySkill != null)
                        {
                            _strongboxBlinkRetryCount++;
                            _strongboxBlinkLastTryAt = now;
                            bool retryInstant = SafeSkillHelper.IsInstant(retrySkill.ActorSkill);
                            bool retryCanUse = SafeSkillHelper.CanBeUsed(retrySkill.ActorSkill, fallback: false);
                            float retryCd = SafeSkillHelper.Cooldown(retrySkill.ActorSkill);
                            var aimGrid = retryInstant ? _strongboxBlinkTarget : _dodgeWalkTarget;
                            var retryWinRect = gc.Window.GetWindowRectangle();
                            var rawRetryScr = Pathfinding.GridToScreen(gc, aimGrid);
                            float rx = Math.Clamp(rawRetryScr.X, 80f, Math.Max(160f, retryWinRect.Width - 80f));
                            float ry = Math.Clamp(rawRetryScr.Y, 80f, Math.Max(160f, retryWinRect.Height - 140f));
                            var retryAbsPos = new Vector2(retryWinRect.X + rx, retryWinRect.Y + ry);
                            if (BotInput.ForceCursorPressKey(retryAbsPos, retrySkill.Key, instantSkill: retryInstant, minHoldMs: 95))
                            {
                                retrySkill.LastUsedAt = now;
                                _strongboxLastBlinkKey = retrySkill.Key;
                                retryBlinkFired = true;
                                var extendedUntil = now.AddMilliseconds(1600);
                                if (extendedUntil > _dodgeWalkUntil)
                                    _dodgeWalkUntil = extendedUntil;
                                ctx.Log($"[WorldTask] Strongbox escape chain #{_strongboxBlinkRetryCount} {retrySkill.Key} (instant={retryInstant}, dist={distFromBox:F0}g, displaced={alreadyDisplaced}, pPos=({playerPos.X:F0},{playerPos.Y:F0}), frozen={ctx.Threat.IsFrozen}, canUse={retryCanUse}, cd={retryCd:F2}, scr=({rx:F0},{ry:F0}))!");
                            }
                        }
                        else
                        {
                            // No skill off cooldown — stop retrying blinks and keep sprinting away!
                            _strongboxBlinkRetryCount = 1;
                        }
                    }

                    if (!retryBlinkFired && !BotInput.IsCursorLocked)
                    {
                        if (BotInput.NextActionAt > now)
                            BotInput.NextActionAt = DateTime.MinValue;
                        ctx.Navigation.MoveToward(gc, _dodgeWalkTarget);
                    }
                    Status = $"Dodging ({LastDodgeAction})";
                    Decision = "Dodge";
                    return true;
                }
            }
            _strongboxRetreatCenter = Vector2.Zero;
            _strongboxBlinkAt = DateTime.MinValue;

            var threatSettings = ctx.Settings.Threat;
            if (!threatSettings.AutoDodge.Value || !ctx.Threat.DodgeUrgent)
                return false;

            if ((now - _lastDodgeTime).TotalMilliseconds < threatSettings.DodgeCooldownMs.Value)
                return false;

            // Don't interrupt active Cyclone / combat with a slow non-instant Leap Slam (or walk evade)
            // for minor trash projectiles while HP is healthy! Cancelling Cyclone mid-pack strips
            // stun immunity + life leech and causes avoidable deaths.
            var threatName = ctx.Threat.ThreatSkillName ?? "";
            bool isGenericProjectile = threatName.StartsWith("Projectile:", StringComparison.OrdinalIgnoreCase);
            bool healthyHp = ctx.Combat.EffectiveHpPercent >= 0.72f;

            // If Life Flask / leech keeps us healthy (ranged >= 72%, melee >= 88%) during mild HpDegen
            // (e.g. Burning Ground maps), never interrupt combat or waste Frostblink (Q) on it.
            float hpDegenSkipThreshold = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged ? 0.72f : 0.88f;
            if (threatName.StartsWith("HpDegen", StringComparison.OrdinalIgnoreCase) &&
                ctx.Combat.EffectiveHpPercent >= hpDegenSkipThreshold)
                return false;

            // Pick best ready movement skill (MovementSkills is already sorted: instant Frostblink first).
            // Live-check CanBeUsed & IsOnCooldown (TryDodge runs in P0 BEFORE P5 Combat.RefreshSkillBar,
            // so ms.IsReady can be stale from the previous tick!). Also if our last blink < 1.1s ago failed
            // to displace the player (< 6g), skip blink and immediately walk-evade instead of freezing in place!
            bool lastBlinkFailedToMove = (now - _lastBlinkDodgeAt).TotalSeconds < 1.1 &&
                                         Vector2.Distance(playerPos, _lastBlinkDodgeFromPos) < 6f;
            MovementSkillInfo? blinkSkill = null;
            if (!lastBlinkFailedToMove)
            {
                foreach (var ms in ctx.Navigation.MovementSkills)
                {
                    if (!SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false)) continue;
                    if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                    double minGapMs = Math.Max(ms.MinCastIntervalMs, SafeSkillHelper.Cooldown(ms.ActorSkill) > 0.2f ? 350.0 : 0.0);
                    if (minGapMs > 0 && (now - ms.LastUsedAt).TotalMilliseconds < minGapMs)
                        continue;
                    blinkSkill = ms;
                    break;
                }
            }

            bool isRangedDodge = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
            bool blinkIsInstant = SafeSkillHelper.IsInstant(blinkSkill?.ActorSkill);
            float preThreatDist = ctx.Threat.ThreatDestination != Vector2.Zero
                ? Vector2.Distance(playerPos, ctx.Threat.ThreatDestination)
                : 0f;
            bool isMinorVolleyOrCharge =
                threatName.StartsWith("Volley:1x", StringComparison.OrdinalIgnoreCase) ||
                threatName.StartsWith("Volley:2x", StringComparison.OrdinalIgnoreCase) ||
                threatName.StartsWith("Charge:1x", StringComparison.OrdinalIgnoreCase);

            // Don't waste Frostblink (Q) or stop shooting at high HP for stray projectiles or 1-2 mob volleys/charges —
            // melt them in 1 bow shot and keep Q 100% READY for lethal Slams, Volatiles, Strongboxes, and HP spikes!
            if (isRangedDodge && ctx.Combat.EffectiveHpPercent >= 0.88f &&
                (isGenericProjectile || (isMinorVolleyOrCharge && (preThreatDist == 0f || preThreatDist >= 22f))))
                return false;
            if (isGenericProjectile && healthyHp && !isRangedDodge)
            {
                // While channeling Cyclone (melee) at healthy HP, ignore trash projectiles completely (keep leeching)
                if (ctx.Combat.IsChanneling)
                    return false;
                // Even out of channel, never freeze in mid-air with slow non-instant Leap Slam for a trash projectile at >=72% HP
                if (!blinkIsInstant)
                    return false;
            }
            // Tanky melee/aggressive builds (e.g. Mamba Pathfinder with Petrified Blood + Master Surgeon):
            // at high HP (>=85%), don't cancel DPS / flask-charge generation to W/Q-spam away from basic
            // Boss:Melee, non-heavy Mob: trash casts (Taunt, Spark, WarlordsMark, BurningArrow), or 1x minor
            // charge/volley. Still ALWAYS dodge Boss/Rare/MobHeavy Slams, Volatiles (HarvestRedStationaryVolatileDaemon),
            // ManaDonutDaemon, HpSpike, HpDegen, multi-mob charge swarms, and anything while below 85% HP!
            if (!isRangedDodge && ctx.Combat.EffectiveHpPercent >= 0.85f &&
                (threatName.Equals("Boss:Melee", StringComparison.OrdinalIgnoreCase) ||
                 threatName.StartsWith("Mob:", StringComparison.OrdinalIgnoreCase) ||
                 threatName.Contains("MonsterBurningArrow", StringComparison.OrdinalIgnoreCase) ||
                 threatName.Contains("Taunt", StringComparison.OrdinalIgnoreCase) ||
                 threatName.Contains("WarlordsMark", StringComparison.OrdinalIgnoreCase) ||
                 threatName.Contains("MonsterSpark", StringComparison.OrdinalIgnoreCase) ||
                 isMinorVolleyOrCharge))
            {
                return false;
            }

            // Immediately interrupt looting or world interaction so we never stand in an explosion clicking loot
            if (ctx.Interaction.IsBusy)
                ctx.Interaction.Cancel(gc);
            _lootPickup.ClearPendingState();
            _worldActivation.ClearPendingId();
            ctx.Navigation.Stop(gc);

            var dodgeDir = ctx.Threat.DodgeDirection;
            if (dodgeDir.LengthSquared() < 0.01f)
                dodgeDir = new Vector2(1f, 0f);
            else
                dodgeDir = Vector2.Normalize(dodgeDir);

            float dodgeDist = Math.Max(18f, threatSettings.DodgeDistance.Value);
            var dodgeTarget = playerPos + dodgeDir * dodgeDist;

            // Unified TacticalSafety evaluation: checks walkability, ground hazard zones, incoming attack
            // perpendicularity (for Volley/Charge), AND ALL alive hostile mobs within 85g so emergency
            // Frostblink (Q) NEVER jumps straight into a melee pack (e.g. Grotesque Maw @ 4g)!
            var pfDodge = gc.IngameState?.Data?.RawFramePathfindingData;
            if (pfDodge != null && pfDodge.Length > 0 && pfDodge[0].Length > 0)
            {
                bool isLinearThreat = threatName.StartsWith("Volley:", StringComparison.OrdinalIgnoreCase) ||
                                      threatName.StartsWith("Charge:", StringComparison.OrdinalIgnoreCase);
                var dodgeOpt = new TacticalSafety.EvalOptions
                {
                    PlayerPos = playerPos,
                    PreferredDir = dodgeDir,
                    HazardCenter = ctx.Threat.ThreatDestination != Vector2.Zero ? ctx.Threat.ThreatDestination : playerPos,
                    PreferPerpendicular = isLinearThreat,
                    MobAvoidanceWeight = isRangedDodge ? 1.65f : 0.75f,
                    HazardWeight = 2.8f,
                    RequireWalkLos = true,
                    MinWalkCell = 2,
                    ExtraPenalty = isRangedDodge ? (spot => EvaluateRangedLandingPenalty(ctx, spot)) : null,
                };
                var safeDodge = TacticalSafety.FindSafestSpot(
                    pfDodge, ctx.Threat, ctx.Threat.NearbyMobPositions, dodgeDist, in dodgeOpt);
                if (safeDodge.HasValue)
                    dodgeTarget = safeDodge.Value;
            }

            var windowRect = gc.Window.GetWindowRectangle();
            var screenPos = Pathfinding.GridToScreen(gc, dodgeTarget);

            // Clamp screen target inside safe game viewport margins instead of aborting dodge
            float clampedX = Math.Clamp(screenPos.X, 80f, Math.Max(160f, windowRect.Width - 80f));
            float clampedY = Math.Clamp(screenPos.Y, 80f, Math.Max(160f, windowRect.Height - 140f));
            var absPos = new Vector2(windowRect.X + clampedX, windowRect.Y + clampedY);

            int hpPct = (int)(ctx.Combat.EffectiveHpPercent * 100f);
            float threatDist = ctx.Threat.ThreatDestination != Vector2.Zero
                ? Vector2.Distance(playerPos, ctx.Threat.ThreatDestination)
                : 0f;

            // Smart Frostblink (Q) budget for Ranged builds:
            // - NEVER use slow non-instant BlinkArrow (W) in emergency TryDodge.
            // - For Burning Ground (GroundDebuff) while HP is healthy (>= 78%), step out via fast walk
            //   so instant Frostblink (Q) stays 100% READY for lethal Volleys, Charges, Volatiles, and HpSpikes!
            bool isGroundHazard = threatName.StartsWith("Hazard:", StringComparison.OrdinalIgnoreCase);
            bool isLethalBurstHazard = isGroundHazard && (
                threatName.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                threatName.Contains("Bearer", StringComparison.OrdinalIgnoreCase) ||
                threatName.Contains("Meteor", StringComparison.OrdinalIgnoreCase) ||
                threatName.Contains("DetonateDead", StringComparison.OrdinalIgnoreCase) ||
                threatName.Contains("ChestDaemon", StringComparison.OrdinalIgnoreCase));
            bool isGroundDebuffHighHp = threatName.StartsWith("GroundDebuff:", StringComparison.OrdinalIgnoreCase) &&
                                        ctx.Combat.EffectiveHpPercent >= 0.88f;
            bool allowBlinkSkill = blinkSkill != null &&
                                   !isGroundDebuffHighHp &&
                                   (blinkIsInstant || (!isRangedDodge && (isLethalBurstHazard || !isGroundHazard || !healthyHp || threatDist < 10f)));

            if (allowBlinkSkill && blinkSkill != null)
            {
                bool isInstant = blinkIsInstant;
                // Always release held ranged attack (R) before blinking so PoE never leaves it in a
                // phantom-held state after teleporting; only Cyclone (melee) preserves channel across instant blink.
                if (!isInstant || isRangedDodge)
                    ctx.Combat.ForceReleaseChannel();

                if (threatName.StartsWith("HpSpike", StringComparison.OrdinalIgnoreCase) ||
                    threatName.StartsWith("HpDegen", StringComparison.OrdinalIgnoreCase) ||
                    ctx.Combat.EffectiveHpPercent < 0.72f)
                {
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                }

                if (BotInput.ForceCursorPressKey(absPos, blinkSkill.Key, instantSkill: isInstant))
                {
                    ctx.Threat.ConsumeDodge();
                    _lastDodgeTime = now;
                    _lastBlinkDodgeAt = now;
                    _lastBlinkDodgeFromPos = playerPos;
                    blinkSkill.LastUsedAt = now;
                    if (SafeSkillHelper.Cooldown(blinkSkill.ActorSkill) > 0.2f)
                        blinkSkill.IsReady = false;
                    LastDodgeAction = $"{blinkSkill.Key} vs {ctx.Threat.ThreatSkillName}";
                    Status = $"DODGE! {LastDodgeAction}";
                    Decision = "Dodge";
                    var daemonPath = (ctx.Threat.ThreatSkillName ?? "").Contains("Daemon", StringComparison.OrdinalIgnoreCase)
                    ? $" path={ctx.Threat.ThreatSource?.Path ?? "?"}"
                    : "";
                ctx.Log($"[Wave] DODGE! {ctx.Threat.ThreatSkillName} via {blinkSkill.Key} (instant={isInstant}, hp={hpPct}%, dist={threatDist:F0}g){daemonPath}");
                    return true;
                }
            }

            // For Ranged bow builds when instant Q is on cooldown:
            // NEVER freeze the archer in a zero-DPS/zero-leech walk-dodge for HpSpike, HpDegen,
            // Volley, Charge, Projectiles, or generic unknown 'Hazard:Daemon' while melee mobs are on us!
            bool isGenericUnknownDaemon = threatName.Equals("Hazard:Daemon", StringComparison.OrdinalIgnoreCase);
            bool isAreaGroundSlamOrHazard =
                (isGroundHazard && (!isGenericUnknownDaemon || !_lastSafety.HasMeleeAmbush)) ||
                threatName.StartsWith("Boss:", StringComparison.OrdinalIgnoreCase);
            if (isRangedDodge && !isAreaGroundSlamOrHazard)
            {
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                ctx.Threat.ConsumeDodge();
                _lastDodgeTime = now;
                return false;
            }

            // Fallback: movement skill on cooldown — brief sprint out of ground hazard / boss slam
            ctx.Threat.ConsumeDodge();
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
            ctx.Combat.ForceReleaseChannel();
            ctx.Navigation.MoveToward(gc, dodgeTarget);
            _dodgeWalkTarget = dodgeTarget;
            _dodgeWalkUntil = now.AddMilliseconds(isRangedDodge ? 240 : 450);
            _lastDodgeTime = now;
            LastDodgeAction = $"walk vs {ctx.Threat.ThreatSkillName}";
            Status = $"DODGE! {LastDodgeAction}";
            Decision = "Dodge";
            ctx.Log($"[Wave] DODGE (walk)! {ctx.Threat.ThreatSkillName} (hp={hpPct}%, dist={threatDist:F0}g)");
            return true;
        }

        /// <summary>
        /// Penalizes ranged blink/kite landings in unrevealed fog-of-war or inside unclaimed Shrine guard packs
        /// so emergency Frostblink (Q) and kite steps always stay on already-cleared terrain.
        /// </summary>
        private float EvaluateRangedLandingPenalty(BotContext ctx, Vector2 spot)
        {
            float penalty = 0f;
            if (!ctx.Exploration.IsRevealed(spot))
                penalty += 180f;
            foreach (var shr in _passiveRadar.RememberedShrines.Values)
            {
                if (Vector2.DistanceSquared(spot, shr) < 55f * 55f)
                {
                    penalty += 85f;
                    break;
                }
            }
            return penalty;
        }

        /// <summary>
        /// Immediately blinks and sprints away from a freshly clicked Strongbox so Ice Nova,
        /// Detonate Dead, Corpse Explosion, and spawn ambushes never kill the character on open.
        /// </summary>
        private void TriggerStrongboxRetreat(BotContext ctx, Vector2 boxPos)
        {
            var gc = ctx.Game;
            if (gc?.Player == null) return;

            var now = DateTime.Now;
            var playerPos = gc.Player.GridPosNum;
            var away = playerPos - boxPos;
            var retreatDir = away.LengthSquared() > 1f
                ? Vector2.Normalize(away)
                : new Vector2(1f, 0f);

            const float blinkDist = 24f; // Strictly inside Frostblink's range AND safely centered on-screen!
            const float retreatDist = 64f;
            var blinkTarget = playerPos + retreatDir * blinkDist;
            var retreatTarget = boxPos + retreatDir * retreatDist;

            // Keep a 5.5s hazard zone around the opened Strongbox so Augury, RangedKite, and Loot
            // never walk back into Ice Nova / Detonate Dead / ChestDaemon while it's still armed!
            ctx.Threat.AddExternalHazardZone(boxPos, 52f, 5.5);

            var pf = gc.IngameState?.Data?.RawFramePathfindingData;
            if (pf != null && pf.Length > 0 && pf[0].Length > 0)
            {
                var opt = new TacticalSafety.EvalOptions
                {
                    PlayerPos = playerPos,
                    PreferredDir = retreatDir,
                    HazardCenter = boxPos,
                    PreferPerpendicular = false,
                    MobAvoidanceWeight = 1.6f,
                    HazardWeight = 3.2f,
                    RequireWalkLos = true,
                    MinWalkCell = 2,
                };
                var safeBlink = TacticalSafety.FindSafestSpot(
                    pf, ctx.Threat, ctx.Threat.NearbyMobPositions, blinkDist, in opt);
                if (safeBlink.HasValue)
                    blinkTarget = safeBlink.Value;
                var safeSpot = TacticalSafety.FindSafestSpot(
                    pf, ctx.Threat, ctx.Threat.NearbyMobPositions, retreatDist, in opt);
                if (safeSpot.HasValue)
                    retreatTarget = safeSpot.Value;
            }
            // Snap blink & retreat targets to verified walkable blob terrain so Q never fires into a wall/rock
            blinkTarget = ctx.Exploration.SnapToActiveBlob(blinkTarget, 14f) ?? blinkTarget;
            retreatTarget = ctx.Exploration.SnapToActiveBlob(retreatTarget, 18f) ?? retreatTarget;

            ctx.Combat.ForceReleaseChannel();
            if (ctx.Navigation.IsNavigating)
                ctx.Navigation.Stop(gc);

            // Only cancel pending inputs if cursor lock is still held by an unfinished click;
            // avoids spawning an async SendLeftUp race when the chest click already finished.
            if (BotInput.IsCursorLocked)
                BotInput.CancelPendingInputs();
            if (BotInput.NextActionAt > now)
                BotInput.NextActionAt = DateTime.MinValue;

            bool blinked = false;
            MovementSkillInfo? chosenEscapeSkill = null;
            MovementSkillInfo? fallbackEscapeSkill = null;
            foreach (var ms in ctx.Navigation.MovementSkills)
            {
                if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                if (SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false))
                {
                    if (SafeSkillHelper.IsInstant(ms.ActorSkill)) { chosenEscapeSkill = ms; break; }
                    chosenEscapeSkill ??= ms;
                }
                else
                {
                    if (SafeSkillHelper.IsInstant(ms.ActorSkill)) fallbackEscapeSkill ??= ms;
                    else fallbackEscapeSkill ??= ms;
                }
            }
            // During PoE's Strongbox click stutter frame, CanBeUsed can transiently read false —
            // still press our non-cooldown escape skill so we never leave Q/W unused on open!
            chosenEscapeSkill ??= fallbackEscapeSkill;

            // Tick flasks BEFORE blink (freeze cure + defensive utility + life) so Strongbox
            // "Freezes you when activated" is shattered before Q fires!
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);

            bool diagCanUse = false;
            float diagCd = -1f;
            float diagCx = 0f, diagCy = 0f;
            if (chosenEscapeSkill != null)
            {
                bool escapeInstant = SafeSkillHelper.IsInstant(chosenEscapeSkill.ActorSkill);
                diagCanUse = SafeSkillHelper.CanBeUsed(chosenEscapeSkill.ActorSkill, fallback: false);
                diagCd = SafeSkillHelper.Cooldown(chosenEscapeSkill.ActorSkill);
                var aimGrid = escapeInstant ? blinkTarget : retreatTarget;
                var winRect = gc.Window.GetWindowRectangle();
                var rawScreenPos = Pathfinding.GridToScreen(gc, aimGrid);
                diagCx = Math.Clamp(rawScreenPos.X, 80f, Math.Max(160f, winRect.Width - 80f));
                diagCy = Math.Clamp(rawScreenPos.Y, 80f, Math.Max(160f, winRect.Height - 140f));
                var absPos = new Vector2(winRect.X + diagCx, winRect.Y + diagCy);

                if (BotInput.ForceCursorPressKey(absPos, chosenEscapeSkill.Key, instantSkill: escapeInstant, minHoldMs: 115))
                {
                    chosenEscapeSkill.LastUsedAt = now;
                    if (diagCd > 0.2f)
                        chosenEscapeSkill.IsReady = false;
                    blinked = true;
                }
            }

            // ONLY start walk-retreat immediately if blink did NOT fire; when blink fired, let the async
            // settle + keydown complete untouched, and TryDodge will immediately chain Q/sprint!
            if (!blinked)
                ctx.Navigation.MoveToward(gc, retreatTarget);

            _strongboxRetreatCenter = boxPos;
            _strongboxBlinkFromPos = playerPos;
            _strongboxBlinkTarget = blinkTarget;
            // ALWAYS arm _strongboxBlinkAt so TryDodge retries/chains Q even if initial blink=False!
            _strongboxBlinkAt = now;
            _strongboxBlinkLastTryAt = blinked ? now : DateTime.MinValue;
            _strongboxBlinkRetryCount = 0;
            _strongboxLastBlinkKey = blinked && chosenEscapeSkill != null ? chosenEscapeSkill.Key : System.Windows.Forms.Keys.None;
            _dodgeWalkTarget = retreatTarget;
            _dodgeWalkUntil = now.AddMilliseconds(blinked ? 2500 : 2800);
            _lastDodgeTime = now;
            LastDodgeAction = blinked ? "Strongbox blink+retreat" : "Strongbox sprint retreat";
            Status = $"Strongbox opened — retreating!";
            Decision = "StrongboxRetreat";
            ctx.Log($"[WorldTask] Strongbox opened — instant retreat from ({boxPos.X:F0},{boxPos.Y:F0}) pPos=({playerPos.X:F0},{playerPos.Y:F0}) -> blink({blinkTarget.X:F0},{blinkTarget.Y:F0}) / walk({retreatTarget.X:F0},{retreatTarget.Y:F0}) (blink={blinked}, key={_strongboxLastBlinkKey}, frozen={ctx.Threat.IsFrozen}, canUse={diagCanUse}, cd={diagCd:F2}, scr=({diagCx:F0},{diagCy:F0}))");
        }

        private static ExileCore.PoEMemory.MemoryObjects.Entity? FindEntity(
            BotContext ctx, long entityId)
        {
            // O(1) lookup via entity cache
            return ctx.Entities.Get(entityId);
        }

        /// <summary>Check if a position is near any recently failed explore target.</summary>
        private bool IsFailedExploreTarget(Vector2 pos)
        {
            foreach (var f in _failedExploreTargets)
            {
                if (Vector2.Distance(pos, f.GridPos) < FailedTargetRadius)
                    return true;
            }
            return false;
        }

        /// <summary>Add a position to the failed explore targets list, escalating expiry on repeated stalls.</summary>
        private void AddFailedExploreTarget(Vector2 pos)
        {
            for (int i = 0; i < _failedExploreTargets.Count; i++)
            {
                if (Vector2.Distance(pos, _failedExploreTargets[i].GridPos) < FailedTargetRadius)
                {
                    var existing = _failedExploreTargets[i];
                    existing.FailCount++;
                    existing.FailedAt = DateTime.Now;
                    _failedExploreTargets[i] = existing;
                    return;
                }
            }
            _failedExploreTargets.Add(new FailedExploreTarget
            {
                GridPos = pos,
                FailedAt = DateTime.Now,
                FailCount = 1,
            });
        }

        /// <summary>Remove expired failed explore targets.</summary>
        private void PruneFailedExploreTargets()
        {
            var now = DateTime.Now;
            _failedExploreTargets.RemoveAll(f =>
            {
                float ttl = f.FailCount >= 2 ? 180f : FailedTargetExpirySeconds;
                return (now - f.FailedAt).TotalSeconds > ttl;
            });
        }
    }

    internal struct FailedExploreTarget
    {
        public Vector2 GridPos;
        public DateTime FailedAt;
        public int FailCount;
    }

    internal struct MissedLootEntry
    {
        public Vector2 GridPos;
        public long EntityId;
        public string ItemName;
        public double ChaosValue;
        public DateTime FirstSeen;
        public int Attempts;      // times we've dispatched P3b for this entry
        public DateTime InBubbleSince; // first tick we were within network bubble of GridPos; MinValue = never
    }
}
