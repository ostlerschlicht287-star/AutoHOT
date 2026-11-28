using System.Numerics;
using AutoExile.Mechanics;
using AutoExile.Modes.Shared;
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
        private readonly LootFilter _lootFilter = new();
        private readonly LootPickupTracker _lootTracker = new();
        private readonly ClearPlan _clearPlan = new();
        public ClearPlan ClearPlan => _clearPlan;

        private IFarmPlan _plan = null!;
        private DateTime _lastLootScan = DateTime.MinValue;
        private DateTime _lastMechanicScan = DateTime.MinValue;
        private const int LootScanIntervalMs = 500;
        private const int MechanicScanIntervalMs = 1000;

        // Interactable tracking
        private readonly HashSet<long> _failedInteractables = new();
        private long _pendingInteractableId;
        private long _pendingGoldEntityId;
        private int _interactableClickAttempts;

        // Boss Arena transition & Boss Kill tracking (True Map Complete)
        private readonly List<Vector2> _visitedBossTransitions = new();
        private readonly List<Vector2> _blobLandingPositions = new();
        private readonly Dictionary<long, int> _bossTransitionAttempts = new();
        private long _pendingBossTransitionId;
        private Vector2 _pendingBossTransitionPos;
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

        // Map-wide Boss & Boss-Room Radar (mirrors Augury Cauldron & Harvest radar:
        // TileMap on load + Data.TileEntities ~400g + ServerData.MinimapIcons ~250g+ with ghost guard)
        private uint _bossRadarAreaHash;
        private DateTime _lastBossRadarScan = DateTime.MinValue;
        private bool _tileBossHintsScanned;
        private Dictionary<uint, Vector2> _leftAreaBossIcons = new();
        private readonly Dictionary<uint, Vector2> _currentAreaBossIcons = new();
        private readonly Dictionary<uint, Vector2> _rememberedBossDoors = new();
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
        private DateTime _mapStartTime = DateTime.MinValue;
        private const float BossLootSettleSeconds = 3.0f;
        private const double ArenaMinDwellSeconds = 12.0;
        private const double MapBossHuntMaxSeconds = 420.0; // 7 min safety cap if map has unreachable boss
        private const int MaxBossTransitionAttempts = 3;

        public bool BossKilled => _bossKilled;
        public string KilledBossSummary => _killedBossNames.Count > 0 ? string.Join(", ", _killedBossNames) : "none";

        // Combat engagement lock — once we commit to a pack, finish it
        private bool _engagedInCombat;
        private DateTime _engageStartTime;
        private DateTime _lastUrgentBossAuguryScan = DateTime.MinValue;

        // Top-priority dodge state (interrupts combat & looting on big attacks/explosions/AoE)
        private DateTime _lastDodgeTime = DateTime.MinValue;
        private DateTime _dodgeWalkUntil = DateTime.MinValue;
        private Vector2 _dodgeWalkTarget;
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

        // Failed explore targets — positions where NavigateTo failed (unreachable).
        // Prevents the bot from repeatedly pathing to the same unreachable position
        // (e.g., stale monsters from wish zones, entities across walls).
        private readonly List<FailedExploreTarget> _failedExploreTargets = new();
        private const float FailedTargetRadius = 30f; // grid — consider nearby targets as "same"
        private const float FailedTargetExpirySeconds = 30f; // forget after this long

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

        // Missed valuable loot — items that failed pickup but are worth going back for.
        // Stored as (gridPos, itemName, chaosValue, firstSeen) so we can navigate back.
        private readonly List<MissedLootEntry> _missedLoot = new();
        private const double MissedLootMinValue = 5.0; // chaos — minimum value to remember
        private const float MissedLootMaxAge = 120f; // seconds — forget after this long
        private const int MissedLootMaxAttempts = 2; // drop after this many re-dispatches
        private const float MissedLootBubbleConfirmSeconds = 1.0f; // in-bubble duration before declaring phantom

        // Loot decision logging — tracks why loot wasn't chosen each tick for debugging
        public string LootDebug { get; private set; } = "";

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
        public LootFilter LootMetrics => _lootFilter;
        public LootPickupTracker LootTracker => _lootTracker;

        public void Initialize(IFarmPlan plan)
        {
            _plan = plan;
            Reset();
        }

        public void Reset()
        {
            _direction.Reset();
            _deferred.Reset();
            _lootFilter.Reset();
            _lootTracker.Reset();
            _clearPlan.Reset();
            _failedInteractables.Clear();
            _pendingInteractableId = 0;
            _pendingGoldEntityId = 0;
            _interactableClickAttempts = 0;
            _visitedBossTransitions.Clear();
            _blobLandingPositions.Clear();
            _bossTransitionAttempts.Clear();
            _pendingBossTransitionId = 0;
            _pendingBossTransitionPos = Vector2.Zero;
            _inBossArena = false;
            _enteredNewBlobAt = DateTime.MinValue;
            _newBlobLandingPos = Vector2.Zero;
            _arenaWalkedIntoCenter = false;
            _invulnBossSince = DateTime.MinValue;
            _sawUniqueBoss = false;
            _bossKilled = false;
            _lastBossKillAt = DateTime.MinValue;
            _safetyPortalDropped = false;
            _safetyPortalAttempts = 0;
            _safetyPortalLastAttempt = DateTime.MinValue;
            _safetyPortalHoldUntil = DateTime.MinValue;
            _trackedBosses.Clear();
            _trackedBossPositions.Clear();
            _killedBossIds.Clear();
            _killedBossNames.Clear();
            _lastBossRadarScan = DateTime.MinValue;
            _tileBossHintsScanned = false;
            _bossRadarRestoredThisRun = false;
            _rememberedBossDoors.Clear();
            _rememberedBossBeacons.Clear();
            _tileBossHints.Clear();
            _visitedBossHints.Clear();
            _bossRadarNavTarget = Vector2.Zero;
            _bossRadarNavBestDist = float.MaxValue;
            _bossRadarNavProgressAt = DateTime.MinValue;
            _bossClearSettleStart = DateTime.MinValue;
            ForceBossCompletion = false;
            AtlasBossRush = false;
            _mapStartTime = DateTime.Now;
            _engagedInCombat = false;
            _lastDodgeTime = DateTime.MinValue;
            _dodgeWalkUntil = DateTime.MinValue;
            _dodgeWalkTarget = Vector2.Zero;
            LastDodgeAction = "";
            _dormantApproachStart = DateTime.MinValue;
            _dormantTotalStart = DateTime.MinValue;
            _dormantApproachPath = null;
            _missedLoot.Clear();
            _failedExploreTargets.Clear();
            _lastExplorePath = DateTime.MinValue;
            _lastFullReconcile = DateTime.MinValue;
            _lastLootScan = DateTime.MinValue;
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
                if (t != null && t.IsValid && Vector2.Distance(t.GridPosNum, landingPos) <= 45f)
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
            _lastLootScan = DateTime.MinValue;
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

            // Map-wide Boss & Boss-Room radar (TileMap + Data.TileEntities + ServerData.MinimapIcons)
            if (AtlasBossRush && !_bossKilled &&
                (DateTime.Now - _lastBossRadarScan).TotalMilliseconds >= 250)
            {
                ScanBossRadar(ctx, playerPos);
                _lastBossRadarScan = DateTime.Now;
            }

            // Advance the chunk plan — pops cleared/stalled chunks, updates status.
            // Keep progress alive while actively fighting, doing mechanics, or looting so
            // ClearPlan's 45s stall timeout never abandons unexplored map regions mid-fight.
            if (ctx.Mechanics.ActiveMechanic != null || ctx.Combat.InCombat || _engagedInCombat || ctx.Interaction.IsBusy)
                _clearPlan.TouchProgress();
            using (ctx.Perf.SectionScope("clearPlan.update"))
                _clearPlan.Update(ctx, playerPos);

            // ── 0. TOP PRIORITY: Dodge lethal attacks, explosions, Volatiles, and AoE puddles ──
            // Interrupts combat, looting, and interactions immediately.
            if (TryDodge(ctx, playerPos))
                return false;

            // ── 1. Active mechanic — tick it first (mechanics manage their own combat) ──
            if (ctx.Mechanics.ActiveMechanic != null)
            {
                _clearPlan.TouchProgress();
                // CRITICAL: never leak SuppressTargetedSkills=true from a prior loot/gold pickup
                // into an active mechanic (mechanics return early before Step 2 resets it).
                if (ctx.Interaction.IsBusy)
                    ctx.Interaction.Cancel(gc);
                ctx.Combat.SuppressTargetedSkills = false;
                ctx.Combat.SuppressPositioning = false;

                using var _s = ctx.Perf.SectionScope("mechanic.tickActive");
                var mechResult = ctx.Mechanics.TickActive(ctx);
                if (mechResult == MechanicResult.InProgress)
                {
                    Status = $"Mechanic: {ctx.Mechanics.ActiveMechanic.Name} — {ctx.Mechanics.ActiveMechanic.Status}";
                    Decision = "Mechanic";
                    return false;
                }
                // Mechanic finished — fall through to pick next action
            }

            // ── 1b. Eldritch Altar handler ── (skip during AtlasBossRush for maximum boss-rush speed)
            if (!AtlasBossRush)
            {
                Mechanics.AltarTickResult altarResult;
                using (ctx.Perf.SectionScope("altar.tick"))
                    altarResult = ctx.AltarHandler.Tick(ctx);
                if (altarResult == Mechanics.AltarTickResult.Busy)
                {
                    _clearPlan.TouchProgress();
                    Status = "Eldritch Altar — interacting";
                    Decision = "Altar";
                    return false;
                }
            }

            // Sync whether Boss Altar invocation (AuguryBossObject) is allowed right now:
            // Skipped entirely during AtlasBossRush (we skip all Cauldrons & league mechanics and kill boss directly).
            if (!AtlasBossRush)
            {
                float currentCoverage = ctx.Exploration.ActiveBlobCoverage;
                float configuredMinCov = config.MinCoverage > 0f
                    ? config.MinCoverage
                    : ctx.Settings.Farming.MinCoverage.Value;
                bool hasUnfinishedRememberedNow = false;
                bool hasMissingCounterCauldrons = false;
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic augChk &&
                        !string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (augChk.RememberedCauldronCount > 0)
                            hasUnfinishedRememberedNow = true;
                        if (augChk.HasUncollectedAreaCauldrons)
                            hasMissingCounterCauldrons = true;
                    }
                    else if (m is HarvestMechanic harvChk &&
                             !string.Equals(ctx.Settings.Mechanics.Harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (harvChk.RememberedChestCount > 0)
                            hasUnfinishedRememberedNow = true;
                    }
                }
                float requiredCovForBossInvoke = hasMissingCounterCauldrons
                    ? MathF.Max(configuredMinCov, 0.94f)
                    : configuredMinCov;
                bool allowBossInvokeNow = _inBossArena ||
                    (!hasUnfinishedRememberedNow &&
                     (currentCoverage >= requiredCovForBossInvoke || (_clearPlan.IsInitialized && _clearPlan.IsComplete)) &&
                     !AuguryMechanic.HasNearbyUnfinishedCauldron(ctx, 180f));
                foreach (var m in ctx.Mechanics.AllMechanics)
                    if (m is AuguryMechanic augSync)
                        augSync.AllowBossInvocation = allowBossInvokeNow;

                // ── 1c. Urgent Boss Invoke (AuguryBossObject) check BEFORE combat lock ──
                if (allowBossInvokeNow &&
                    ctx.Mechanics.ActiveMechanic == null &&
                    (_inBossArena || _sawUniqueBoss || ctx.Combat.BestTarget?.Rarity == ExileCore.Shared.Enums.MonsterRarity.Unique) &&
                    (DateTime.Now - _lastUrgentBossAuguryScan).TotalMilliseconds >= 250)
                {
                    _lastUrgentBossAuguryScan = DateTime.Now;
                    var urgentBossAugury = ctx.Mechanics.DetectUrgentBossAugury(ctx);
                    if (urgentBossAugury != null)
                    {
                        if (ctx.Interaction.IsBusy)
                            ctx.Interaction.Cancel(gc);
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        if (ctx.Combat.IsChanneling)
                            BotInput.ReleaseAllKeys();
                        ctx.Mechanics.SetActive(urgentBossAugury);
                        var mechResult = ctx.Mechanics.TickActive(ctx);
                        if (mechResult == MechanicResult.InProgress)
                        {
                            _clearPlan.TouchProgress();
                            Status = $"Mechanic: {urgentBossAugury.Name} — {urgentBossAugury.Status}";
                            Decision = "Mechanic: BossInvoke";
                            return false;
                        }
                    }
                }
            }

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
                pauseDensity = ctx.Combat.HpPercent < 0.80f ? Math.Min(Math.Max(pauseDensity, 5), 6) : Math.Max(pauseDensity, 10);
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
                            if (r != ExileCore.Shared.Enums.MonsterRarity.Unique) continue;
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
            if (AtlasBossRush && !_inBossArena && !rareDetour && !bossNearPlayer)
            {
                float nearestDist = ctx.Combat.NearestMonsterPos.HasValue
                    ? Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value)
                    : float.MaxValue;
                bool nearbyRare = ctx.Combat.BestTarget?.Rarity == ExileCore.Shared.Enums.MonsterRarity.Rare &&
                    Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum) <= 32f;
                closeThreat = ctx.Combat.InCombat && (
                    nearbyRare ||
                    (ctx.Combat.HpPercent < 0.90f && nearestDist <= 46f) ||
                    ((ctx.Combat.NearbyMonsterCount >= 4 || ctx.Combat.WeightedDensity >= 5) && nearestDist <= 28f));
            }
            else
            {
                closeThreat = ctx.Combat.InCombat &&
                    ctx.Combat.NearestMonsterPos.HasValue &&
                    Vector2.Distance(playerPos, ctx.Combat.NearestMonsterPos.Value) <= 34f;
            }

            bool denseEnough = closeThreat || (pauseDensity > 0 && ctx.Combat.InCombat &&
                ctx.Combat.WeightedDensity >= pauseDensity);

            if (denseEnough || rareDetour)
            {
                if (!_engagedInCombat)
                    _engageStartTime = DateTime.Now;
                _engagedInCombat = true;
            }
            if (_engagedInCombat && !ctx.Combat.InCombat)
                _engagedInCombat = false; // Pack cleared — release

            double maxEngageSec = (AtlasBossRush && !_inBossArena && !rareDetour && ctx.Combat.HpPercent >= 0.88f) ? 3.5 : 15.0;
            if (_engagedInCombat && !closeThreat && (DateTime.Now - _engageStartTime).TotalSeconds > maxEngageSec)
                _engagedInCombat = false;

            // ── 2b-portal. Drop a safety portal once per map right before Boss / Boss Arena ──
            if (TryDropSafetyPortalBeforeBoss(ctx, playerPos))
                return false;

            // Awareness-range detour: rare/unique visible but we're NOT yet InCombat.
            // Walk toward the cluster anchor until combat triggers; the InCombat
            // branch below then takes over with pack targeting. Runs BEFORE the
            // engagedInCombat block so the detour target wins over exploration.
            if (rareDetour && !ctx.Combat.InCombat && rareDetourTarget.HasValue && !ctx.Interaction.IsBusy)
            {
                ctx.Navigation.MoveToward(gc, rareDetourTarget.Value);
                Status = $"Approaching rare/unique cluster ({Vector2.Distance(playerPos, rareDetourTarget.Value):F0}g)";
                Decision = $"RareDetour @ ({rareDetourTarget.Value.X:F0},{rareDetourTarget.Value.Y:F0})";
                return false;
            }

            // If CombatSystem is actively channeling a movement skill (e.g. Cyclone of Tumult)
            // against a WALKABLE threat, let Cyclone own movement cleanly — stop any stale exploration
            // path so Move-Only (T) cannot fight the channel, and stay engaged until the local pack is cleared.
            if (ctx.Combat.IsChanneling && ctx.Combat.InCombat && ctx.Combat.HasWalkableThreat && !ctx.Interaction.IsBusy)
            {
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                var combatTarget = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                Status = $"Engaging [ChannelOrbit]: ({ctx.Combat.NearbyMonsterCount} monsters)";
                Decision = $"ChannelOrbit @ ({combatTarget.X:F0},{combatTarget.Y:F0})";
                return false;
            }

            if (_engagedInCombat && ctx.Combat.InCombat)
            {
                // If we were picking up loot and monsters surround or hurt us, abort loot
                // immediately so combat skills (especially channeled attacks like Cyclone)
                // stay active instead of standing still taking lethal hits.
                if (ctx.Interaction.IsBusy &&
                    (ctx.Combat.HpPercent < 0.75f || ctx.Combat.NearbyMonsterCount >= 2))
                {
                    ctx.Interaction.Cancel(gc);
                    _lootTracker.Reset();
                }

                // Scan loot periodically, but only attempt mid-pack pickup when completely safe
                // (high HP, <= 1 monster, not actively channeling) — otherwise finish the pack
                // first and let P1 forward loot grab drops right after.
                if ((DateTime.Now - _lastLootScan).TotalMilliseconds >= LootScanIntervalMs)
                {
                    ctx.Loot.Scan(gc);
                    _lastLootScan = DateTime.Now;
                    _forceReEval = true;
                }
                bool safeToLootInCombat = ctx.Combat.HpPercent >= 0.85f
                    && ctx.Combat.NearbyMonsterCount <= 1
                    && !ctx.Combat.IsChanneling;
                if (safeToLootInCombat && !ctx.Interaction.IsBusy && ctx.Loot.HasLootNearby)
                {
                    var (_, candidate) = ctx.Loot.PickupNext(ctx.Interaction, ctx.Navigation);
                    if (candidate != null && ctx.Interaction.IsBusy)
                    {
                        _lootTracker.SetPending(candidate.Entity.Id, candidate.ItemName, candidate.ChaosValue);
                        Status = $"Pack loot: {candidate.ItemName}";
                    }
                }

                // Approach the closest active threat (don't run blindly past nearby monsters
                // toward a distant cluster). Once within Cyclone range, ChannelOrbit above takes over.
                if (!ctx.Interaction.IsBusy)
                {
                    var combatTarget = ctx.Combat.DenseClusterCenter;
                    if (ctx.Combat.BestTarget != null &&
                        Vector2.Distance(playerPos, ctx.Combat.BestTarget.GridPosNum) < Vector2.Distance(playerPos, combatTarget))
                    {
                        combatTarget = ctx.Combat.BestTarget.GridPosNum;
                    }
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
                }
                else
                {
                    Status = $"In pack, looting ({ctx.Combat.NearbyMonsterCount} monsters)";
                    Decision = "InPack+Loot";
                }
                return false;
            }

            // ── 2c. Approach dormant monsters (alive but not yet targetable) ──
            // Skipped during AtlasBossRush (we never waste 12s waking white dormant Rhoas/skeletons —
            // burrowed Map Bosses like Tunneltrap are woken directly by the AtlasBossRush fast path!).
            if (!AtlasBossRush && !ctx.Combat.InCombat && !_engagedInCombat &&
                ctx.Combat.NearestDormantPos.HasValue &&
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
                        // Still within timeout — keep approaching
                        ctx.Navigation.MoveToward(gc, ctx.Combat.NearestDormantPos.Value);
                        Status = $"Approaching dormant monster ({ctx.Combat.NearestDormantDistance:F0}g, {elapsed:F0}s/{DormantTimeoutSeconds:F0}s)";
                        Decision = "ApproachDormant";
                        return false;
                    }
                }
                else
                {
                    // Not close yet — walk toward it, keep total approach timer running
                    _dormantApproachStart = DateTime.MinValue;
                    ctx.Navigation.MoveToward(gc, ctx.Combat.NearestDormantPos.Value);
                    Status = $"Approaching dormant monster ({ctx.Combat.NearestDormantDistance:F0}g)";
                    Decision = "ApproachDormant";
                    return false;
                }
            }
            else
            {
                // No dormant nearby — reset tracking
                _dormantApproachStart = DateTime.MinValue;
                _dormantTotalStart = DateTime.MinValue;
                _dormantApproachPath = null;
            }

            // ── 3. Interaction system (pending click) ──
            if (ctx.Interaction.IsBusy)
            {
                InteractionResult result;
                using (ctx.Perf.SectionScope("interaction.tick"))
                    result = ctx.Interaction.Tick(gc);
                var hadPending = _lootTracker.HasPending;
                _lootTracker.HandleResult(result, ctx);

                if (result == InteractionResult.Failed)
                {
                    var reason = ctx.Interaction.LastFailReason;
                    var category = hadPending ? "loot" : "interact";
                    ctx.Perf.RecordFailure(category, string.IsNullOrEmpty(reason) ? "(unknown)" : reason);
                }

                if (hadPending && result == InteractionResult.Succeeded)
                {
                    _lootFilter.RecordSuccess();
                    // Remove from missed loot if we went back for it
                    var pickedId = _lootTracker.PendingEntityId;
                    _missedLoot.RemoveAll(e => e.EntityId == pickedId);
                    ctx.Loot.Scan(gc);
                    _lastLootScan = DateTime.Now;
                }
                else if (hadPending && result == InteractionResult.Failed)
                {
                    _lootFilter.RecordFailure();
                    // Remember valuable failed pickups so we can come back
                    if (_lootTracker.PendingChaosValue >= MissedLootMinValue)
                    {
                        var pendingId = _lootTracker.PendingEntityId;
                        var entity = FindEntity(ctx, pendingId);
                        if (entity != null)
                        {
                            _missedLoot.Add(new MissedLootEntry
                            {
                                GridPos = entity.GridPosNum,
                                EntityId = pendingId,
                                ItemName = _lootTracker.PendingItemName ?? "?",
                                ChaosValue = _lootTracker.PendingChaosValue,
                                FirstSeen = DateTime.Now,
                            });
                            ctx.Log($"[Wave] Remembering missed loot: {_lootTracker.PendingItemName} ({_lootTracker.PendingChaosValue:F0}c) at ({entity.GridPosNum.X:F0},{entity.GridPosNum.Y:F0})");
                        }
                    }
                }

                // Handle Gold walk-over completion separately so it doesn't pollute loot stats
                if (_pendingGoldEntityId != 0 && result != InteractionResult.InProgress && result != InteractionResult.None)
                {
                    if (result == InteractionResult.Failed)
                        ctx.Loot.MarkFailed(_pendingGoldEntityId, ctx.Interaction.LastFailReason ?? "gold failed");
                    else if (result == InteractionResult.Succeeded)
                    {
                        ctx.Loot.Scan(gc);
                        _lastLootScan = DateTime.Now;
                    }
                    _pendingGoldEntityId = 0;
                }

                // Handle interactable results
                if (result != InteractionResult.InProgress && result != InteractionResult.None
                    && _pendingInteractableId != 0)
                {
                    if (result == InteractionResult.Failed)
                        _failedInteractables.Add(_pendingInteractableId);
                    _pendingInteractableId = 0;
                }

                // Handle Boss Arena transition click attempt tracking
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
                }

                if (ctx.Interaction.IsBusy)
                {
                    if (_lootTracker.HasPending)
                        Status = $"Looting: {_lootTracker.PendingItemName}";
                    else if (_pendingGoldEntityId != 0)
                        Status = "Collecting gold";
                    return false;
                }

                // Interaction just completed — state changed materially, force re-eval
                _forceReEval = true;
            }

            // ── 4. Periodic scans ──
            if ((DateTime.Now - _lastLootScan).TotalMilliseconds >= LootScanIntervalMs)
            {
                using (ctx.Perf.SectionScope("loot.scan"))
                    ctx.Loot.Scan(gc);
                _lastLootScan = DateTime.Now;
                _forceReEval = true;
            }

            // Label toggle unstick
            if (ctx.Loot.TogglePhase != LootSystem.LabelTogglePhase.Idle)
            {
                if (ctx.Loot.TickLabelToggle(gc))
                {
                    Status = $"Label toggle: {ctx.Loot.ToggleStatus}";
                    return false;
                }
                ctx.Loot.Scan(gc);
                _lastLootScan = DateTime.Now;
                _forceReEval = true;
            }

            // Mechanic detection scan — skipped completely during AtlasBossRush (ignore all league mechanics!)
            if (!AtlasBossRush && (DateTime.Now - _lastMechanicScan).TotalMilliseconds >= MechanicScanIntervalMs)
            {
                using var _s = ctx.Perf.SectionScope("mechanic.detect");
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic augMem) augMem.ScanAndRememberCauldrons(ctx);
                    else if (m is HarvestMechanic harvMem) harvMem.ScanAndRememberChests(ctx);
                }
                var detected = ctx.Mechanics.DetectAndPrioritize(ctx);
                if (detected != null && detected.AnchorGridPos.HasValue)
                {
                    // Never defer Harvest chests or Augury Cauldrons/Boss Invokes — engage them immediately
                    // on sight (also avoids defer-spam loops on repeatable mechanics).
                    bool engageImmediately = detected is HarvestMechanic || detected is AuguryMechanic;
                    var coverage = ctx.Exploration.ActiveBlobCoverage;
                    if (!engageImmediately && _deferred.ShouldDefer(detected, detected.AnchorGridPos.Value,
                            playerPos, _direction, _plan, coverage))
                    {
                        // Deferred — suppress it
                        ctx.Mechanics.ForceCompleteActive();
                        _forceReEval = true;
                        ctx.Log($"[Wave] Deferred {detected.Name} at {detected.AnchorGridPos.Value}");
                    }
                    else
                    {
                        // Engage immediately
                        ctx.Mechanics.SetActive(detected);
                        Status = $"Engaging {detected.Name}";
                        Decision = $"Mechanic: {detected.Name}";
                        return false;
                    }
                }
                _lastMechanicScan = DateTime.Now;
            }

            // ── 5. Evaluate best action ──
            // Throttle priority-list evaluation — the decision rarely changes at
            // 60hz, but rescanning all loot candidates and ThreatMap chunks does.
            // Execute() still runs every tick so navigation keeps moving.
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
                return Execute(_cachedAction, ctx, gc, playerPos);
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
                            if (!c.IsGold && (c.AlwaysBacktrack || c.ChaosValue >= 2.0) && c.Distance <= 65f)
                            {
                                Status = $"[AtlasRush] Boss drop: {c.ItemName} ({c.ChaosValue:F1}c)";
                                return WaveAction.PickupLoot(c.Entity.Id, c.Entity.GridPosNum);
                            }
                        }
                    }

                    if (_bossClearSettleStart == DateTime.MinValue)
                    {
                        _bossClearSettleStart = DateTime.Now;
                        _lastLootScan = DateTime.MinValue;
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

                        // 2) If boss stays invulnerable for >= 3s and an AuguryBossObject altar is present, activate it!
                        if (invulnSec >= 3.0)
                        {
                            foreach (var m in ctx.Mechanics.AllMechanics)
                                if (m is AuguryMechanic augSync)
                                    augSync.AllowBossInvocation = true;
                            var urgentBossAltar = ctx.Mechanics.DetectUrgentBossAugury(ctx);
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
                        // and wait up to 25s for emergence / invulnerability phase to end.
                        if (invulnSec < 25.0)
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
                    }
                    else
                    {
                        _invulnBossSince = DateTime.MinValue;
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
                                var urgentBossAltar = ctx.Mechanics.DetectUrgentBossAugury(ctx);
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
                        LootDebug = $"AtlasRush Loot: {bestRushLoot.ItemName} ({bestRushLoot.ChaosValue:F1}c, {bestRushLoot.Distance:F0}g)";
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

            // P1: Forward loot
            var forwardLoot = _lootFilter.GetForwardLoot(ctx.Loot, playerPos,
                _direction, config.ForwardAngle);
            if (forwardLoot != null)
            {
                LootDebug = $"P1: {forwardLoot.ItemName} ({forwardLoot.ChaosValue:F0}c, {forwardLoot.Distance:F0}g)";
                return WaveAction.PickupLoot(forwardLoot.Entity.Id, forwardLoot.Entity.GridPosNum);
            }

            // P2: Deferred mechanic ready
            var deferredReady = _deferred.GetReadyMechanic(ctx, playerPos, _plan);
            if (deferredReady.HasValue)
                return WaveAction.EngageMechanic(deferredReady.Value);

            // P3: High-value backtrack loot
            var backtrackLoot = _lootFilter.GetBacktrackLoot(ctx.Loot, playerPos,
                _direction, config.ForwardAngle, config.BacktrackLootThreshold);
            if (backtrackLoot != null)
            {
                LootDebug = $"P3: {backtrackLoot.ItemName} ({backtrackLoot.ChaosValue:F0}c backtrack)";
                return WaveAction.PickupLoot(backtrackLoot.Entity.Id, backtrackLoot.Entity.GridPosNum);
            }

            // Log why loot wasn't chosen when there ARE candidates available
            if (ctx.Loot.HasLootNearby)
            {
                var nearest = ctx.Loot.Candidates[0];
                var dist = Vector2.Distance(playerPos, nearest.Entity.GridPosNum);
                var isAhead = _direction.IsAhead(playerPos, nearest.Entity.GridPosNum, config.ForwardAngle);
                LootDebug = $"SKIP: {ctx.Loot.Candidates.Count} items, nearest={nearest.ItemName} ({nearest.ChaosValue:F0}c, {dist:F0}g, ahead={isAhead}, btThresh={config.BacktrackLootThreshold})";
            }
            else
            {
                LootDebug = $"No candidates (failed={ctx.Loot.FailedCount}, scan={ctx.Loot.LootableCount})";
            }

            // P3b: Missed valuable loot — items we tried to pick up but failed.
            // Navigate back to their last known position so they re-enter scan range.
            //
            // Three kill conditions, in order:
            //   1. Entity no longer valid in cache → drop (original behavior).
            //   2. We've dispatched PickupLoot for this entry >= MissedLootMaxAttempts times
            //      → drop + blacklist via LootSystem.MarkFailed. Stops the
            //      wait-leave-comeback loop when the entity reference is stale.
            //   3. We're within the network bubble of the last-known pos for >= 1s AND
            //      no loot candidate currently exists for that EntityId → the item is
            //      gone from the world even though the cached Entity may still claim
            //      IsValid. Drop + blacklist.
            PruneMissedLoot();
            if (_missedLoot.Count > 0)
            {
                var best = _missedLoot[0]; // highest value first (sorted on insert)
                var entity = FindEntity(ctx, best.EntityId);
                if (entity == null || !entity.IsValid)
                {
                    _missedLoot.RemoveAt(0);
                }
                else if (best.Attempts >= MissedLootMaxAttempts)
                {
                    ctx.Log($"[Wave] Dropping missed loot {best.ItemName} (id={best.EntityId}) after {best.Attempts} failed attempts");
                    ctx.Loot.MarkFailed(best.EntityId, "phantom — max retries");
                    _missedLoot.RemoveAt(0);
                }
                else
                {
                    float distToMissed = Vector2.Distance(playerPos, best.GridPos);
                    bool inBubble = distToMissed <= Pathfinding.NetworkBubbleRadius;

                    if (inBubble && best.InBubbleSince == DateTime.MinValue)
                    {
                        best.InBubbleSince = DateTime.Now;
                        _missedLoot[0] = best;
                    }
                    else if (!inBubble)
                    {
                        best.InBubbleSince = DateTime.MinValue;
                        _missedLoot[0] = best;
                    }

                    bool inBubbleLongEnough = best.InBubbleSince != DateTime.MinValue &&
                        (DateTime.Now - best.InBubbleSince).TotalSeconds >= MissedLootBubbleConfirmSeconds;

                    if (inBubbleLongEnough && !LootCandidateExists(ctx, best.EntityId))
                    {
                        ctx.Log($"[Wave] Dropping missed loot {best.ItemName} (id={best.EntityId}) — in bubble {MissedLootBubbleConfirmSeconds:F1}s with no label, item gone");
                        ctx.Loot.MarkFailed(best.EntityId, "phantom — in bubble, no label");
                        _missedLoot.RemoveAt(0);
                    }
                    else
                    {
                        // Count this tick's dispatch as an attempt. Actual pickup
                        // may fail/succeed; the outer interaction-result handler
                        // will clear this entry on success or let us loop to the
                        // retry cap on continued failure.
                        best.Attempts++;
                        _missedLoot[0] = best;
                        return WaveAction.PickupLoot(best.EntityId, best.GridPos);
                    }
                }
            }

            // Periodic ThreatMap cleanup — local Reconcile() only sweeps within 200g of the
            // player, so distant LeftRange entities can accumulate. A periodic global pass
            // keeps alive counts honest, which matters for ClearPlan's per-chunk clearing check.
            if (ctx.ThreatMap.IsInitialized &&
                (DateTime.Now - _lastFullReconcile).TotalSeconds > FullReconcileIntervalSeconds)
            {
                int beforeAlive = ctx.ThreatMap.TotalAlive;
                using (ctx.Perf.SectionScope("threatmap.reconcileAll"))
                    ctx.ThreatMap.ReconcileAll(ctx.Entities);
                int afterAlive = ctx.ThreatMap.TotalAlive;
                if (beforeAlive != afterAlive)
                    ctx.Log($"[Wave] Background reconcile: alive {beforeAlive} -> {afterAlive}");
                _lastFullReconcile = DateTime.Now;
            }

            bool bossPriority = ForceBossCompletion || ctx.Settings.Farming.PrioritizeBossCompletion.Value;
            float effectiveMinCoverage = config.MinCoverage > 0f
                ? config.MinCoverage
                : ctx.Settings.Farming.MinCoverage.Value;

            // Check if we collected Augury Fates that should still be invoked at the Map Boss
            bool hasUninvokedFates = false;
            if (ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value &&
                !string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic aug && aug.FatesChosenThisMap > 0 && aug.FatesInvokedThisMap == 0)
                    {
                        hasUninvokedFates = true;
                        break;
                    }
                }
            }

            // Check remembered out-of-bubble Augury Cauldrons and Harvest chests across the entire map.
            // Never allow early Boss Arena entry or ExitMap while any spotted Cauldron or Harvest remains!
            Vector2? rememberedMechanicPos = null;
            string rememberedMechanicLabel = "";
            float bestRememberedDist = float.MaxValue;
            if (!_inBossArena)
            {
                foreach (var m in ctx.Mechanics.AllMechanics)
                {
                    if (m is AuguryMechanic augM &&
                        !string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        var pos = augM.GetNextRememberedCauldron(ctx, playerPos);
                        if (pos.HasValue && !IsFailedExploreTarget(pos.Value))
                        {
                            float d = Vector2.Distance(playerPos, pos.Value);
                            if (d < bestRememberedDist)
                            {
                                bestRememberedDist = d;
                                rememberedMechanicPos = pos.Value;
                                rememberedMechanicLabel = $"Returning to remembered Augury Cauldron ({d:F0}g)";
                            }
                        }
                    }
                    else if (m is HarvestMechanic harvM &&
                             !string.Equals(ctx.Settings.Mechanics.Harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        var pos = harvM.GetNextRememberedChest(ctx, playerPos);
                        if (pos.HasValue && !IsFailedExploreTarget(pos.Value))
                        {
                            float d = Vector2.Distance(playerPos, pos.Value);
                            if (d < bestRememberedDist)
                            {
                                bestRememberedDist = d;
                                rememberedMechanicPos = pos.Value;
                                rememberedMechanicLabel = $"Returning to remembered Harvest ({d:F0}g)";
                            }
                        }
                    }
                }
            }

            if (rememberedMechanicPos.HasValue)
            {
                Status = rememberedMechanicLabel;
                return WaveAction.Explore(rememberedMechanicPos.Value);
            }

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
            float requiredCovForBoss = hasUncollectedAreaCauldrons
                ? MathF.Max(effectiveMinCoverage, 0.94f)
                : effectiveMinCoverage;

            // Strict map order: explore to effectiveMinCoverage (82%, or 94% when Fate counter says
            // Cauldrons are still uncollected) + clear ALL remembered Augury Cauldrons & Harvest chests
            // BEFORE waking/fighting the Map Boss!
            bool readyForBossEncounter = _inBossArena ||
                (!hasPendingMapObjectives &&
                 !rememberedMechanicPos.HasValue &&
                 (coverage >= requiredCovForBoss || (_clearPlan.IsInitialized && _clearPlan.IsComplete)) &&
                 !AuguryMechanic.HasNearbyUnfinishedCauldron(ctx, 180f));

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
                    Status = $"Engaging map boss: {aliveBoss.RenderName}";
                    return WaveAction.Explore(aliveBoss.GridPosNum);
                }
            }

            // P3d (STRICT ORDER): Only enter a separate Boss Arena AFTER target map coverage (~80-85%)
            // is reached and ALL spotted Augury Cauldrons & Harvest chests are finished, so we invoke
            // maximum collected Fates on the boss without skipping any mechanics!
            bool readyForBossArena = !_inBossArena && !_bossKilled && readyForBossEncounter;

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
            bool mapCoverageSatisfied = _inBossArena || coverage >= effectiveMinCoverage || (_clearPlan.IsInitialized && _clearPlan.IsComplete);
            if (_bossKilled && aliveBoss == null && mapCoverageSatisfied && !hasPendingMapObjectives)
            {
                if (!ctx.Combat.InCombat && ctx.Combat.NearbyMonsterCount == 0 && !ctx.Loot.HasLootNearby)
                {
                    if (_bossClearSettleStart == DateTime.MinValue)
                    {
                        _bossClearSettleStart = DateTime.Now;
                        _lastLootScan = DateTime.MinValue;
                        _lastMechanicScan = DateTime.MinValue;
                    }
                    if ((DateTime.Now - _bossClearSettleStart).TotalSeconds < BossLootSettleSeconds)
                    {
                        Status = $"Map Complete ({KilledBossSummary}) — collecting boss drops...";
                        return WaveAction.None;
                    }
                    return WaveAction.ExitMap;
                }
                return WaveAction.None;
            }

            // P3f (COVERAGE REACHED, BOSS NOT YET KILLED):
            // NEVER exit early without killing the boss when bossPriority is enabled!
            // If coverage >= effectiveMinCoverage and boss is not killed yet, actively route to
            // boss / Boss Arena / remaining unexplored map up to 95% safety cap.
            bool coverageTargetMet = !_inBossArena &&
                !ctx.Combat.InCombat &&
                effectiveMinCoverage > 0f && effectiveMinCoverage < 0.98f &&
                coverage >= effectiveMinCoverage &&
                !hasPendingMapObjectives;

            if (coverageTargetMet)
            {
                if (!_bossKilled && (bossPriority || hasUninvokedFates))
                {
                    if (aliveBoss != null && !IsFailedExploreTarget(aliveBoss.GridPosNum))
                    {
                        Status = $"Coverage {coverage:P0} reached — killing map boss";
                        return WaveAction.Explore(aliveBoss.GridPosNum);
                    }
                    var bossTransForCompletion = TryGetBossArenaTransitionAction(ctx, playerPos);
                    if (bossTransForCompletion.HasValue)
                    {
                        Status = $"Coverage {coverage:P0} reached — entering Boss Arena";
                        return bossTransForCompletion.Value;
                    }

                    // Boss/Arena not found yet: keep exploring up to 95% safety cap to locate the boss!
                    if (coverage < 0.95f)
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

                // Only exit if boss was killed, OR bossPriority is off and no uninvoked fates,
                // OR 95%+ safety cap reached with no boss/arena found anywhere on the map.
                bool safeToExitNow = _bossKilled ||
                                     (!bossPriority && !hasUninvokedFates) ||
                                     coverage >= 0.95f;
                if (safeToExitNow && !ctx.Loot.HasLootNearby)
                {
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
                // Nav refused this chunk — pop it and try again next tick (do NOT fall through to ExitMap!).
                _clearPlan.SkipCurrent(ctx);
                return WaveAction.None;
            }

            // Dormant map-boss approach. ThreatMap doesn't track non-hostile-alive entities,
            // so the ClearPlan won't route us to a dormant boss — handle it explicitly.
            if (ctx.Combat.NearestDormantPos.HasValue &&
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

            // P4b: Post-observation straggler hunt — ONLY when user explicitly asks for full 95%+ clear.
            // Never chase leftover white trash mobs across the map when MinCoverage < 0.95!
            bool allowStragglerHunt = !bossPriority && (effectiveMinCoverage <= 0f || effectiveMinCoverage >= 0.95f);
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
            }

            // P5c: Post-boss loot & Augury settle — wait briefly in Boss Arena (or after seeing
            // a Unique boss) so boss drops and Augury invocation rewards finish spawning.
            if ((_inBossArena || _sawUniqueBoss || _bossKilled) && !ctx.Combat.InCombat && ctx.Combat.NearbyMonsterCount == 0)
            {
                if (_bossClearSettleStart == DateTime.MinValue)
                {
                    _bossClearSettleStart = DateTime.Now;
                    _lastLootScan = DateTime.MinValue;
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
                p.Contains("LeagueArchnemesis", StringComparison.OrdinalIgnoreCase) ||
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
                p.Contains("Leagues/Augury/Monsters", StringComparison.OrdinalIgnoreCase))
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
                        _trackedBossPositions.Remove(e.Id);
                        _persistedBossPositions.Remove(e.Id);
                        _killedBossNames.Add(name);
                        _lastBossKillAt = DateTime.Now;
                        ctx.Log($"[Wave] Map Boss KILLED: '{name}' (id={e.Id}, killed={_killedBossIds.Count}/{_trackedBosses.Count})");
                    }
                }

                bool allTrackedDead = _killedBossIds.Count >= _trackedBosses.Count && !anyTrackedAlive;
                // Multi-statue arenas (e.g. Defiled Cathedral with Corrupted Guardian of Eternity statues):
                // once a real Map Boss dies and NO damageable boss remains for 6s, confirm Map Complete
                // instead of waiting forever on unactivated decorative statues.
                bool postKillOnlyDormantLeft = _killedBossIds.Count > 0 &&
                    !anyTrackedDamageableAlive &&
                    _lastBossKillAt != DateTime.MinValue &&
                    (DateTime.Now - _lastBossKillAt).TotalSeconds >= 6.0;

                if (!_bossKilled && _trackedBosses.Count > 0 && (allTrackedDead || postKillOnlyDormantLeft))
                {
                    _bossKilled = true;
                    _trackedBossPositions.Clear();
                    _bossClearSettleStart = DateTime.MinValue;
                    _lastLootScan = DateTime.MinValue;
                    var area = gc.Area?.CurrentArea?.Name ?? "Unknown";
                    ctx.Log($"[Wave] MAP COMPLETE CONFIRMED! Boss killed: {KilledBossSummary} (area={area}, coverage={ctx.Exploration.ActiveBlobCoverage:P0})");
                }
            }
            catch { }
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

        private static bool IsBossArenaTransition(string? name, string? path, string? currentAreaName = null)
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
            // Marshes) is the Boss Arena EXIT door back to the main map — NEVER treat as an entrance!
            if (!string.IsNullOrEmpty(currentAreaName) &&
                !string.IsNullOrEmpty(n) &&
                string.Equals(n, currentAreaName.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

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
                combined.Contains("Labyrinth", StringComparison.OrdinalIgnoreCase))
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
                                 shortLower.Contains("stairs_up"))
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

            // 2. Data.TileEntities long-range radar (~360-400g — 2x network bubble!)
            try
            {
                var tileEntities = gc?.IngameState?.Data?.TileEntities;
                if (tileEntities != null)
                {
                    foreach (var e in tileEntities)
                    {
                        if (e == null || e.Id == 0 || string.IsNullOrEmpty(e.Path)) continue;
                        var pos = new Vector2(e.GridPosNum.X, e.GridPosNum.Y);
                        if (pos.X <= 0f && pos.Y <= 0f) continue;

                        if (IsBossArenaTransition(e.RenderName, e.Path, currentAreaName))
                        {
                            if (!IsBossTransitionVisited(pos) && !_rememberedBossDoors.ContainsKey(e.Id))
                            {
                                _rememberedBossDoors[e.Id] = pos;
                                _persistedBossDoors[e.Id] = pos;
                                var doorName = string.IsNullOrWhiteSpace(e.RenderName) ? "AreaTransition" : e.RenderName;
                                ctx.Log($"[BossRadar][TileEntity] Spotted Boss Arena door '{doorName}' id={e.Id} at ({pos.X:F0},{pos.Y:F0})");
                            }
                            continue;
                        }

                        if (e.Path.Contains("AuguryBossObject", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!_rememberedBossBeacons.ContainsKey(e.Id))
                                ctx.Log($"[BossRadar][TileEntity] Spotted Boss Altar (AuguryBossObject) id={e.Id} at ({pos.X:F0},{pos.Y:F0})");
                            _rememberedBossBeacons[e.Id] = pos;
                            _persistedBossBeacons[e.Id] = pos;
                            continue;
                        }

                        if (IsMapBossCandidate(e) && e.IsAlive && !_killedBossIds.Contains(e.Id))
                        {
                            if (!_trackedBossPositions.ContainsKey(e.Id))
                                ctx.Log($"[BossRadar][TileEntity] Spotted Map Boss '{e.RenderName}' id={e.Id} at ({pos.X:F0},{pos.Y:F0})");
                            _trackedBossPositions[e.Id] = pos;
                            _persistedBossPositions[e.Id] = pos;
                        }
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
            catch { }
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
            var portalKey = ctx.Settings.Run.PortalKey.Value;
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

        private WaveAction? TryGetBossArenaTransitionAction(BotContext ctx, Vector2 playerPos)
        {
            var currentAreaName = ctx.Game.Area?.CurrentArea?.Name;

            // 1. Check live targetable AreaTransition entities first
            ExileCore.PoEMemory.MemoryObjects.Entity? bestLive = null;
            float bestLiveDist = float.MaxValue;
            foreach (var t in ctx.Entities.AreaTransitions)
            {
                if (t == null || !t.IsValid || !t.IsTargetable) continue;
                if (!IsBossArenaTransition(t.RenderName, t.Path, currentAreaName)) continue;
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
                // Snap onto our active walkable blob first (up to 35g) so recessed doorways like
                // Jungle Valley's 'The Loom Chamber' or Mausoleum's 'Arena' always resolve to a reachable point.
                var navPos = ctx.Exploration.SnapToActiveBlob(bestLive.GridPosNum, 35f)
                    ?? ctx.Navigation.FindNearestWalkable(ctx.Game, bestLive.GridPosNum, searchRadius: 35)
                    ?? bestLive.GridPosNum;
                if (!IsFailedExploreTarget(navPos))
                    return WaveAction.Explore(navPos);

                // Even if navPos failed once, try a wider snap to the active blob — or hand off directly
                // to Interact if close enough (<= 65g) so we NEVER abandon a live Boss Arena door!
                var wideSnap = ctx.Exploration.SnapToActiveBlob(bestLive.GridPosNum, 60f);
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
                var navPos = ctx.Exploration.SnapToActiveBlob(kv.Value, 45f);
                if (!navPos.HasValue) continue;
                if (IsFailedExploreTarget(navPos.Value)) continue;

                float d = Vector2.Distance(playerPos, kv.Value);
                if (d <= 12f)
                {
                    // Standing directly on the coordinate with no live targetable transition —
                    // prune ONLY from remembered radar (NEVER MarkBossTransitionVisited, because
                    // in indoor maps like Mausoleum/Dungeon a thin wall or delayed targetable state
                    // must not permanently blacklist the real Boss Arena door!).
                    staleDoorIds.Add(kv.Key);
                    _persistedBossDoors.Remove(kv.Key);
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

            // 3. Fallback: check ExplorationMap.KnownTransitions recorded earlier in this blob
            int activeBlob = ctx.Exploration.ActiveBlobIndex;
            Vector2? bestKnown = null;
            float bestKnownDist = float.MaxValue;
            foreach (var kt in ctx.Exploration.KnownTransitions)
            {
                if (kt.SourceBlobIndex != activeBlob) continue;
                if (!IsBossArenaTransition(kt.Name, kt.Name, currentAreaName)) continue;
                if (IsBossTransitionVisited(kt.GridPos)) continue;

                var navPos = ctx.Exploration.SnapToActiveBlob(kt.GridPos, 35f)
                    ?? ctx.Navigation.FindNearestWalkable(ctx.Game, kt.GridPos, searchRadius: 35)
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

                            // Immediate fallback: try standard exploration (terrain-based, always reachable)
                            var fallback = ctx.Exploration.GetNextExplorationTarget(playerPos);
                            if (fallback.HasValue)
                                ctx.Navigation.NavigateTo(gc, fallback.Value);
                        }
                    }
                    ctx.Navigation.Tick(gc);
                    if (!Status.StartsWith("[AtlasRush]", StringComparison.Ordinal))
                        Status = AtlasBossRush
                            ? $"[AtlasRush] Seeking boss ({ctx.Exploration.ActiveBlobCoverage:P0})"
                            : $"Exploring ({ctx.Exploration.ActiveBlobCoverage:P0})";
                    return false;

                case WaveActionType.PickupLoot:
                    // Navigate toward item, then InteractionSystem picks it up (or walks over Gold)
                    var candidate = FindCandidate(ctx.Loot, action.TargetEntityId);
                    var lootEntity = FindEntity(ctx, action.TargetEntityId) ?? candidate?.Entity;
                    if (lootEntity != null && lootEntity.IsValid)
                    {
                        if (candidate?.IsGold == true)
                        {
                            ctx.Interaction.PickupGold(lootEntity, ctx.Navigation);
                            _pendingGoldEntityId = lootEntity.Id;
                            Status = $"Collecting: {candidate.ItemName}";
                        }
                        else
                        {
                            _lootFilter.RecordAttempt();
                            ctx.Interaction.PickupGroundItem(lootEntity, ctx.Navigation,
                                requireProximity: lootEntity.DistancePlayer > ctx.Interaction.InteractRadius);
                            if (candidate != null)
                                _lootTracker.SetPending(candidate.Entity.Id, candidate.ItemName, candidate.ChaosValue);
                            Status = $"Picking up: {candidate?.ItemName ?? "item"}";
                        }
                    }
                    else
                    {
                        // Entity missing from world after zone re-entry — mark failed so PickupLoot never stalls forever
                        ctx.Loot.MarkFailed(action.TargetEntityId, "entity missing in world");
                        Status = "Skipping missing loot entity";
                    }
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
                        ctx.Interaction.InteractWithEntity(interactEntity, ctx.Navigation);
                        _pendingInteractableId = action.TargetEntityId;
                        _interactableClickAttempts = 0;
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

            // Continue brief walk-evade burst if a movement skill was on cooldown
            if (now < _dodgeWalkUntil && _dodgeWalkTarget != Vector2.Zero)
            {
                ctx.Navigation.MoveToward(gc, _dodgeWalkTarget);
                Status = $"Dodging ({LastDodgeAction})";
                Decision = "Dodge";
                return true;
            }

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
            bool healthyHp = ctx.Combat.HpPercent >= 0.72f;

            // Pick best ready movement skill (MovementSkills is already sorted: instant Frostblink first)
            MovementSkillInfo? blinkSkill = null;
            foreach (var ms in ctx.Navigation.MovementSkills)
            {
                if (!ms.IsReady) continue;
                if (ms.MinCastIntervalMs > 0 && (now - ms.LastUsedAt).TotalMilliseconds < ms.MinCastIntervalMs)
                    continue;
                blinkSkill = ms;
                break;
            }

            bool blinkIsInstant = blinkSkill?.ActorSkill?.IsInstant ?? false;
            if (isGenericProjectile && healthyHp)
            {
                // While channeling Cyclone at healthy HP, ignore trash projectiles completely (keep leeching)
                if (ctx.Combat.IsChanneling)
                    return false;
                // Even out of channel, never freeze in mid-air with slow non-instant Leap Slam for a trash projectile at >=72% HP
                if (!blinkIsInstant)
                    return false;
            }

            // Immediately interrupt looting or world interaction so we never stand in an explosion clicking loot
            if (ctx.Interaction.IsBusy)
                ctx.Interaction.Cancel(gc);
            _pendingGoldEntityId = 0;
            _pendingInteractableId = 0;
            ctx.Navigation.Stop(gc);

            var dodgeDir = ctx.Threat.DodgeDirection;
            if (dodgeDir.LengthSquared() < 0.01f)
                dodgeDir = new Vector2(1f, 0f);
            else
                dodgeDir = Vector2.Normalize(dodgeDir);

            float dodgeDist = Math.Max(18f, threatSettings.DodgeDistance.Value);
            var dodgeTarget = playerPos + dodgeDir * dodgeDist;
            var windowRect = gc.Window.GetWindowRectangle();
            var screenPos = Pathfinding.GridToScreen(gc, dodgeTarget);

            // Clamp screen target inside safe game viewport margins instead of aborting dodge
            float clampedX = Math.Clamp(screenPos.X, 80f, Math.Max(160f, windowRect.Width - 80f));
            float clampedY = Math.Clamp(screenPos.Y, 80f, Math.Max(160f, windowRect.Height - 140f));
            var absPos = new Vector2(windowRect.X + clampedX, windowRect.Y + clampedY);

            int hpPct = (int)(ctx.Combat.HpPercent * 100f);
            float threatDist = ctx.Threat.ThreatDestination != Vector2.Zero
                ? Vector2.Distance(playerPos, ctx.Threat.ThreatDestination)
                : 0f;

            if (blinkSkill != null)
            {
                bool isInstant = blinkIsInstant;
                if (!isInstant)
                    ctx.Combat.ForceReleaseChannel();

                if (BotInput.ForceCursorPressKey(absPos, blinkSkill.Key, instantSkill: isInstant))
                {
                    _lastDodgeTime = now;
                    blinkSkill.LastUsedAt = now;
                    LastDodgeAction = $"{blinkSkill.Key} vs {ctx.Threat.ThreatSkillName}";
                    Status = $"DODGE! {LastDodgeAction}";
                    Decision = "Dodge";
                    ctx.Log($"[Wave] DODGE! {ctx.Threat.ThreatSkillName} via {blinkSkill.Key} (instant={isInstant}, hp={hpPct}%, dist={threatDist:F0}g)");
                    return true;
                }
            }

            // Fallback: movement skill on cooldown — immediately sprint out of danger zone
            ctx.Combat.ForceReleaseChannel();
            ctx.Navigation.MoveToward(gc, dodgeTarget);
            _dodgeWalkTarget = dodgeTarget;
            _dodgeWalkUntil = now.AddMilliseconds(380);
            _lastDodgeTime = now;
            LastDodgeAction = $"walk vs {ctx.Threat.ThreatSkillName}";
            Status = $"DODGE! {LastDodgeAction}";
            Decision = "Dodge";
            ctx.Log($"[Wave] DODGE (walk)! {ctx.Threat.ThreatSkillName} (hp={hpPct}%, dist={threatDist:F0}g)");
            return true;
        }

        private static ExileCore.PoEMemory.MemoryObjects.Entity? FindEntity(
            BotContext ctx, long entityId)
        {
            // O(1) lookup via entity cache
            return ctx.Entities.Get(entityId);
        }

        /// <summary>True if LootSystem currently reports a visible candidate for the
        /// given entity id. Used by the missed-loot pass to drop phantom entries
        /// when the entity is supposedly cached-live but no label exists anywhere.</summary>
        private static bool LootCandidateExists(BotContext ctx, long entityId)
        {
            foreach (var c in ctx.Loot.Candidates)
                if (c.Entity.Id == entityId) return true;
            return false;
        }

        private static LootCandidate? FindCandidate(LootSystem loot, long entityId)
        {
            foreach (var c in loot.Candidates)
            {
                if (c.Entity.Id == entityId) return c;
            }
            return null;
        }

        /// <summary>Remove expired or picked-up entries from missed loot memory.</summary>
        private void PruneMissedLoot()
        {
            var now = DateTime.Now;
            _missedLoot.RemoveAll(e =>
                (now - e.FirstSeen).TotalSeconds > MissedLootMaxAge);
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

        /// <summary>Add a position to the failed explore targets list.</summary>
        private void AddFailedExploreTarget(Vector2 pos)
        {
            // Don't add duplicates
            if (!IsFailedExploreTarget(pos))
            {
                _failedExploreTargets.Add(new FailedExploreTarget
                {
                    GridPos = pos,
                    FailedAt = DateTime.Now,
                });
            }
        }

        /// <summary>Remove expired failed explore targets.</summary>
        private void PruneFailedExploreTargets()
        {
            var now = DateTime.Now;
            _failedExploreTargets.RemoveAll(f =>
                (now - f.FailedAt).TotalSeconds > FailedTargetExpirySeconds);
        }
    }

    internal struct FailedExploreTarget
    {
        public Vector2 GridPos;
        public DateTime FailedAt;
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
