using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;
using System.Windows.Forms;

namespace AutoExile.Systems
{
    /// <summary>
    /// Flexible combat system that handles threat detection, skill execution,
    /// flask management, and positioning. Modes configure behavior via CombatProfile.
    /// </summary>
    public class CombatSystem
    {
        // ── Public state (read by modes, rendered in debug) ──

        /// <summary>Whether hostile monsters are nearby and combat is active.</summary>
        public bool InCombat { get; private set; }

        /// <summary>Number of alive hostile monsters within CombatRange.</summary>
        public int NearbyMonsterCount { get; private set; }

        /// <summary>
        /// Rarity-weighted density score for nearby monsters.
        /// Normal=1, Magic=2, Rare=5, Unique=8.
        /// Use for density-gated detour decisions: a lone rare (5) triggers
        /// a detour at threshold 5, but 2 normals (2) don't.
        /// </summary>
        public int WeightedDensity { get; private set; }

        /// <summary>
        /// Nearest dormant (alive + hostile but not yet targetable) monster position.
        /// Map bosses and some encounter enemies need proximity to become targetable.
        /// Modes can use this to navigate toward dormant threats.
        /// </summary>
        public Vector2? NearestDormantPos { get; private set; }

        /// <summary>Distance to nearest dormant monster (grid units). float.MaxValue if none.</summary>
        public float NearestDormantDistance { get; private set; } = float.MaxValue;

        /// <summary>Metadata path of the nearest dormant monster (for timeout-based ignore).</summary>
        public string? NearestDormantPath { get; private set; }

        /// <summary>Rarity of the nearest dormant monster (so maps only approach dormant Unique bosses).</summary>
        public MonsterRarity NearestDormantRarity { get; private set; } = MonsterRarity.White;

        /// <summary>Total number of alive hostile monsters in the entity list (awareness tier).</summary>
        public int CachedMonsterCount { get; private set; }

        /// <summary>Grid position of the nearest alive hostile monster (for mode navigation).</summary>
        public Vector2? NearestMonsterPos { get; private set; }

        /// <summary>Grid position of the nearest monster within CombatRange that failed LOS checks.
        /// Used for repositioning when all nearby enemies are behind terrain.</summary>
        public Vector2? NearestBlockedPos { get; private set; }

        /// <summary>True when at least one in-range monster has straight-line walk LOS (or is within melee close range).</summary>
        public bool HasWalkableThreat { get; private set; }

        /// <summary>Distance to the nearest walkable in-range threat (grid units). float.MaxValue if none.</summary>
        public float NearestWalkableThreatDist { get; private set; } = float.MaxValue;

        /// <summary>Best target entity (highest priority: rarity + distance).</summary>
        public Entity? BestTarget { get; private set; }

        /// <summary>Center of mass of ALL monster pack (grid coords). Used for skill targeting.</summary>
        public Vector2 PackCenter { get; private set; }

        /// <summary>Position of the monster in the densest cluster within chase radius (grid coords). Used for positioning.</summary>
        public Vector2 DenseClusterCenter { get; private set; }

        /// <summary>Nearest corpse position for offering skills (grid coords).</summary>
        public Vector2? NearestCorpse { get; private set; }


        /// <summary>Player HP percentage (0-1) last tick.</summary>
        public float HpPercent { get; private set; }

        /// <summary>Player ES percentage (0-1) last tick.</summary>
        public float EsPercent { get; private set; }

        /// <summary>Effective survival pool percentage (0-1): accounts for CI and hybrid ES builds.</summary>
        public float EffectiveHpPercent { get; private set; } = 1f;

        /// <summary>Player mana percentage (0-1) last tick.</summary>
        public float ManaPercent { get; private set; }

        /// <summary>Current combat profile set by mode.</summary>
        public CombatProfile Profile { get; private set; } = CombatProfile.Default;

        /// <summary>What the system decided to do last tick.</summary>
        public string LastAction { get; private set; } = "";

        /// <summary>
        /// When true, combat still scans threats but skips repositioning.
        /// Set by modes when another system (e.g. InteractionSystem) is navigating and
        /// combat movement would conflict.
        /// </summary>
        public bool SuppressPositioning { get; set; }

        /// <summary>
        /// When true, combat skips skills that require cursor movement (Enemy/Corpse targeted).
        /// Self-cast skills still fire. Set by modes during loot pickup to prevent cursor
        /// interference with click-based interactions.
        /// </summary>
        public bool SuppressTargetedSkills { get; set; }

        /// <summary>
        /// When true, boss is invulnerable (e.g. boss_life_bar=0 during emergence cinematic).
        /// Suppresses utility flask usage to avoid wasting charges. Skills still fire (traps pre-lay).
        /// Set by boss encounters that detect invulnerability via StateMachine.
        /// </summary>
        public bool BossInvulnerable { get; set; }

        /// <summary>
        /// Optional high-priority target override set by a mechanic (e.g. Legion General / War Hoard / reward sergeant).
        /// Cleared by caller after Tick(); when valid, alive, in range and in LOS, it strongly wins target selection.
        /// </summary>
        public Entity? PriorityTargetOverride { get; set; }

        /// <summary>
        /// When true (during Legion BreakStasis), skip Legion monsters whose stasis bar is already broken (HP <= 1%)
        /// so ranged builds never waste stasis seconds shooting already-freed enemies.
        /// </summary>
        public bool IgnoreBrokenLegionStasis { get; set; }

        /// <summary>
        /// When true (AtlasBossRush transit toward boss — outside Boss Arena and not fighting a Unique),
        /// avoids starting movement-channel skills (Cyclone) on 1-6 scattered trash mobs at high HP
        /// so Navigation + Leap Slam / Frostblink sprint straight to the boss room at full speed.
        /// Still spins immediately on dense blocking packs (>= 7 mobs / w >= 10), HP < 80%, or Uniques.
        /// </summary>
        public bool BossRushMode { get; set; }

        /// <summary>Debug: last skill execution detail.</summary>
        public string LastSkillAction { get; private set; } = "";

        /// <summary>Whether the system wants the player to reposition for combat.</summary>
        public bool WantsToMove { get; private set; }

        /// <summary>Target position the system wants to move toward (world coords).</summary>
        public Vector2 MoveTarget { get; private set; }

        /// <summary>Target position in grid coords (for A* pathfinding by modes).</summary>
        public Vector2 MoveTargetGrid { get; private set; }

        // ── Movement info (exposed for NavigationSystem) ──

        /// <summary>Key for the primary movement (Move Only) binding, or null if not configured.</summary>
        public Keys? PrimaryMoveKey { get; private set; }

        /// <summary>All configured movement skills (dash/blink), sorted by priority.</summary>
        public List<MovementSkillInfo> MovementSkills { get; private set; } = new();
        public int PrimaryAttackCastCount { get; private set; }
        public void ResetAttackTelemetry() => PrimaryAttackCastCount = 0;

        /// <summary>Whether any movement skill can cross terrain gaps.</summary>
        public bool HasGapCrosser => MovementSkills.Any(m => m.CanCrossTerrain);

        /// <summary>Optional ThreatSystem reference for ground-hazard-aware kiting and Life Flask triggers.</summary>
        public ThreatSystem? Threats { get; set; }

        /// <summary>Optional penalty applied to ranged kite landing spots (e.g., avoid fog-of-war &amp; unclaimed Shrine packs).</summary>
        public Func<Vector2, float>? KiteSpotPenalty { get; set; }

        // ── Global enemy blacklist (by render name) ──

        /// <summary>Enemy render names to ignore globally. Synced from settings each tick.</summary>
        public HashSet<string> BlacklistedEnemies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // ── Default entity path blacklist (never targetable / untargetable decorations) ──

        /// <summary>Entity path substrings to always exclude from combat targeting.
        /// These are monsters that appear hostile but are never actually attackable,
        /// or are attackable but blow up for heavy damage on death.</summary>
        private static readonly string[] DefaultPathBlacklist =
        {
            "MysticFetish",                     // King in the Mist totems — never targetable
            "VoodooKingBoss2RitualPillar",      // King encounter pillars — Unique rarity but decorative
            "Volatile",                         // All "Volatile" monsters — explode on death, never worth killing
        };

        // ── Dormant entity path ignore list ──
        // Paths learned at runtime when dormant entities never activate after proximity timeout.
        // Pre-seeded with known non-activatable entity paths (critters, volatiles, etc.).

        /// <summary>Entity path substrings to ignore for dormant tracking.
        /// Populated via timeout (modes call IgnoreDormantPath) and pre-seeded with known junk.</summary>
        private readonly HashSet<string> _ignoredDormantPaths = new(StringComparer.OrdinalIgnoreCase)
        {
            "Critters/",    // Pigeons, rats, etc. — decorative, permanently untargetable
            "Daemon/",      // Shrine daemons, effect daemons — visual-only, never targetable
            "Volatile",     // Explode on death — don't dormant-approach them either
            "Invisible",    // InvisibleCurse / invisible aura markers — never targetable
            "Archnemesis",  // Archnemesis invisible curse/effect markers
            "Proxy",        // Proxy / spawner helpers
            "Spawner",      // Monster spawner placeholders
            "BloodWorm",    // Writhing Jar / flask worms — irrelevant dormant entities
            "FlaskWorm",    // Flask-spawned worms
        };

        /// <summary>Number of dormant paths learned this session (not counting pre-seeded).</summary>
        public int LearnedDormantIgnoreCount { get; private set; }

        /// <summary>Add a path substring to the dormant ignore list. Future scans skip matching entities.</summary>
        public void IgnoreDormantPath(string pathSubstring)
        {
            if (_ignoredDormantPaths.Add(pathSubstring))
                LearnedDormantIgnoreCount++;
        }

        // ── Attack connectivity tracking ──
        // Monitors whether attacks are actually connecting (target HP changing).
        // After a timeout with no damage, blacklists the entire cluster as unreachable.

        /// <summary>Unreachable monster cluster anchors (entity IDs). Excluded from threat scan.</summary>
        private readonly HashSet<long> _unreachableMonsters = new();

        /// <summary>Number of unreachable clusters blacklisted this session.</summary>
        public int UnreachableClusterCount { get; private set; }

        private long _lastAttackTargetId;
        private float _lastAttackTargetHp = -1f;
        private DateTime _attackConnectivityStart = DateTime.MinValue;
        private const float BaseAttackConnectTimeoutSec = 2.5f;

        // ── Target focus timeout — deprioritize targets we've been stuck on too long ──
        // Tracks per-entity focus time. After the rarity-based timeout, the entity gets a
        // large negative score penalty so other targets win. Cleared when entity dies or
        // on area change. Different from unreachable blacklist (which is for zero-damage).
        private readonly Dictionary<long, DateTime> _targetFocusStart = new();
        private readonly HashSet<long> _deprioritizedTargets = new();

        /// <summary>Number of targets deprioritized this session (for diagnostics).</summary>
        public int DeprioritizedCount => _deprioritizedTargets.Count;
        /// <summary>Extra seconds added to server-response timeouts. Synced from settings.</summary>
        public float ExtraLatencySec { get; set; }
        private const float UnreachableClusterRadius = 45f; // grid units — blacklist all monsters in this radius

        // ── Timing ──

        private DateTime _lastSkillUseAt = DateTime.MinValue;
        private DateTime _lastFlaskUseAt = DateTime.MinValue;
        private DateTime _lastKiteDashAt = DateTime.MinValue;
        private DateTime _lastKiteBlinkAt = DateTime.MinValue;
        private DateTime _lastObstructionStrafeAt = DateTime.MinValue;
        private DateTime _obstacleStrafeUntil = DateTime.MinValue;
        private Vector2? _obstacleStrafeTarget;
        private int _strafeSign = 1;
        private const float RangedNoDamageStrafeSec = 0.85f;
        private const double ObstructionStrafeCooldownMs = 950.0;
        private DateTime _rangedHoldStartAt = DateTime.MinValue;
        private DateTime _lastCombatStrafeAt = DateTime.MinValue;
        private const double RangedStutterHoldMs = 2600.0;
        private const double RangedStutterCooldownMs = 1500.0;
        private DateTime _kiteMoveUntil = DateTime.MinValue;
        private const int MinSkillIntervalMs = 45;
        private const int MinFlaskIntervalMs = 120;
        private const int KiteDashCooldownMs = 250;

        // ── Channel tracking ──
        /// <summary>Currently channeling skill entry, or null if not channeling.</summary>
        private SkillBarEntry? _activeChannel;

        /// <summary>True if a channeling skill is currently being held.</summary>
        public bool IsChanneling => _activeChannel != null && BotInput.IsHeld(_activeChannel.Key);

        // ── Vitals & mana-starvation tracking ──
        private int _curMana;
        private int _unreservedMaxMana;
        private DateTime _channelManaPausedUntil = DateTime.MinValue;

        // ── Movement-channel (Cyclone / Cyclone of Tumult) steering state ──
        private DateTime _channelStartedAt = DateTime.MinValue;
        private DateTime _channelTargetLostAt = DateTime.MinValue;
        private DateTime _channelIdleSince = DateTime.MinValue;
        private DateTime _channelNoWalkableSince = DateTime.MinValue;
        private int _orbitSign = 1;
        private DateTime _lastOrbitFlipAt = DateTime.MinValue;
        private Vector2 _lastChannelCheckPos;
        private DateTime _lastChannelProgressAt = DateTime.MinValue;
        private const float CycloneEngageRange = 36f;
        private const float CycloneDisengageRange = 46f;
        private const int CycloneTargetLostGraceMs = 1200;

        // ── Cached skill bar data ──

        private List<SkillBarEntry> _skillBar = new();
        private SkillBarEntry? _primaryMovementEntry;
        private List<SkillBarEntry> _movementSkillEntries = new();
        private DateTime _lastSkillBarReadAt = DateTime.MinValue;

        // Preserve per-skill cast timestamps across skill bar refreshes
        private readonly Dictionary<Keys, DateTime> _lastCastByKey = new();
        private const int SkillBarRefreshMs = 500;

        // ── Flask tracking ──

        private enum EquippedFlaskKind { Unknown, Life, Mana, Hybrid, Utility }
        private readonly EquippedFlaskKind[] _flaskKinds = new EquippedFlaskKind[5];
        private DateTime _lastFlaskScanAt = DateTime.MinValue;
        private readonly DateTime[] _lastFlaskPress = new DateTime[5];
        private bool _seenMasterSurgeon;

        private static readonly Keys[] DefaultFlaskKeys = { Keys.D1, Keys.D2, Keys.D3, Keys.D4, Keys.D5 };

        /// <summary>Actual flask key bindings read from in-game settings. Falls back to defaults.</summary>
        private Keys[] FlaskKeys = { Keys.D1, Keys.D2, Keys.D3, Keys.D4, Keys.D5 };

        /// <summary>Actual skill slot key bindings read from in-game settings. Index 0-7 = bar positions.</summary>
        private readonly Keys[] _slotKeys = new Keys[8];
        private bool _keybindsLoaded;

        // ═══════════════════════════════════════════════════
        // Public API
        // ═══════════════════════════════════════════════════

        /// <summary>Set the combat profile. Called by modes on enter or when behavior changes.</summary>
        public void SetProfile(CombatProfile profile)
        {
            Profile = profile;
        }

        /// <summary>
        /// Main tick. Scans threats, executes skills, manages flasks, repositions.
        /// Returns true if combat actions were taken this tick.
        /// </summary>
        public bool Tick(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Build;

            WantsToMove = false;

            if (!Profile.Enabled)
            {
                // Release any active channel when combat is disabled
                if (_activeChannel != null)
                {
                    BotInput.ReleaseKey(_activeChannel.Key);
                    _activeChannel = null;
                }
                InCombat = false;
                NearbyMonsterCount = 0;
            WeightedDensity = 0;
                BestTarget = null;
                LastAction = "disabled";
                return false;
            }

            // Read vitals
            ReadVitals(gc);

            // Scan threats (use entity cache when available for pre-filtered monster list)
            ScanThreats(gc, settings, ctx.Entities);

            // Check if active channel should be released (target died, conditions changed, etc.)
            ReleaseChannelIfNeeded(gc, settings);

            // Refresh skill bar data periodically
            RefreshSkillBar(gc, settings);

            // Ranged melee-ambush emergency escape: MUST run BEFORE flasks, self-skills, and the
            // BotInput.CanAct gate because ForceCursorPressKey preempts normal input pacing.
            // Prevents burrowed/leaping mobs (e.g. Carrion Burrowers @ 5g at a Shrine) from killing
            // the archer while a flask or self-buff temporarily holds CanAct == false.
            if (Profile.Positioning == CombatPositioning.Ranged &&
                InCombat && NearestMonsterPos.HasValue && gc.Player != null && !BotInput.HasHeldModifiers)
            {
                float emergencyDist = Vector2.Distance(gc.Player.GridPosNum, NearestMonsterPos.Value);
                bool canPreemptNow = !SuppressPositioning || emergencyDist < 20f;
                bool emergencyMelee = emergencyDist < 21f ||
                    (emergencyDist < 26f && (NearbyMonsterCount >= 5 || EffectiveHpPercent < 0.78f));
                if (canPreemptNow && emergencyMelee &&
                    (DateTime.Now - _lastKiteBlinkAt).TotalMilliseconds >= KiteDashCooldownMs &&
                    MovementSkills.Any(ms =>
                        SafeSkillHelper.IsInstant(ms.ActorSkill) &&
                        SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false) &&
                        !SafeSkillHelper.IsOnCooldown(ms.ActorSkill)))
                {
                    _rangedHoldStartAt = DateTime.MinValue;
                    if (IsChanneling)
                        ForceReleaseChannel();
                    var prevEmergencyBlinkAt = _lastKiteBlinkAt;
                    TickPositioning(ctx);
                    if (_lastKiteBlinkAt != prevEmergencyBlinkAt)
                        return true;
                }
            }

            // Keep active channel cursor smoothly steered every tick (even while flasks/self-skills
            // are on the CanAct gate, or during brief gaps between packs) so Cyclone never freezes.
            // Never touch the cursor while a higher-priority dodge or click holds the cursor lock.
            if (_activeChannel != null && BotInput.IsHeld(_activeChannel.Key))
            {
                if (!BotInput.IsCursorLocked)
                {
                    var channelTarget = GetSkillTargetGrid(gc, _activeChannel) ?? NearestMonsterPos ?? NearestBlockedPos;
                    if (channelTarget.HasValue)
                        UseSkill(gc, _activeChannel, channelTarget);
                }
            }
            else if (!SuppressTargetedSkills && !BotInput.IsCursorLocked && InCombat && BestTarget != null && !BotInput.HasHeldModifiers)
            {
                // Start movement-channel skills (Cyclone of Tumult) BEFORE flasks/self-skills so
                // emergency flask drinking or Blood Rage never starves Cyclone from starting when
                // a pack rushes us. PressKeyOverlay (flasks/buffs) fires cleanly alongside held R.
                foreach (var entry in _skillBar)
                {
                    if (!IsMovementChannel(entry)) continue;
                    if (entry.Skill != null && !SafeSkillHelper.CanBeUsed(entry.Skill)) continue;
                    if (IsChannelManaRecoveryWait(entry)) continue;
                    if (!CheckSkillConditions(gc, entry, settings)) continue;
                    var targetGridPos = GetSkillTargetGrid(gc, entry);
                    if (targetGridPos.HasValue)
                    {
                        UseSkill(gc, entry, targetGridPos);
                        break;
                    }
                }
            }

            // Flasks (always check, even out of combat)
            // Only one input per tick — prevent concurrent async input tasks.
            // Safety for Ranged builds: if flasks just consumed the CanAct gate while walking
            // forward (Move key T held) into a pack within 65g, immediately brake forward movement
            // so drinking Silver/Diamond/Quicksilver flasks never walks the archer straight into 50 mobs!
            TickFlasks(gc, settings);
            if (!BotInput.CanAct)
            {
                if (Profile.Positioning == CombatPositioning.Ranged && InCombat &&
                    NearestMonsterPos.HasValue && gc.Player != null &&
                    DateTime.Now >= _obstacleStrafeUntil &&
                    Vector2.Distance(gc.Player.GridPosNum, NearestMonsterPos.Value) <= 28f)
                {
                    BotInput.StopMovement();
                }
                return false;
            }

            // Self-cast skills (buffs, guards, summons) fire regardless of InCombat.
            // They don't move the cursor, so they're safe during navigation/interaction.
            // Targeted skills still require InCombat (monsters in range + reachable).
            bool usedSkill = TickSelfSkills(gc, settings);
            if (usedSkill)
            {
                if (Profile.Positioning == CombatPositioning.Ranged && InCombat &&
                    NearestMonsterPos.HasValue && gc.Player != null &&
                    DateTime.Now >= _obstacleStrafeUntil &&
                    Vector2.Distance(gc.Player.GridPosNum, NearestMonsterPos.Value) <= 28f)
                {
                    BotInput.StopMovement();
                }
                return true; // gate consumed, don't fire more this tick
            }

            if (!InCombat)
            {
                // Monsters in range but behind terrain — reposition to get LOS
                if (NearestBlockedPos.HasValue && !SuppressPositioning && BotInput.CanAct)
                {
                    WantsToMove = true;
                    MoveTargetGrid = NearestBlockedPos.Value;
                    MoveTarget = ToWorld(NearestBlockedPos.Value);
                    LastAction = $"no LOS — moving toward ({NearestBlockedPos.Value.X:F0},{NearestBlockedPos.Value.Y:F0})";
                    return false;
                }
                LastAction = "no threats";
                return false;
            }

            // Track attack connectivity every combat tick (even when skills fire continuously)
            TickAttackConnectivity(gc, settings);

            // For Ranged builds (e.g. Elemental Hit of the Spectrum):
            // 1) Continue a brief in-progress obstacle sidestep (around Augury Cauldron / pillar / rock)
            //    so the character cleanly steps 15-20g sideways before resuming full-speed firing.
            // 2) If actively shooting a target whose HP hasn't dropped for ~0.85s OR an Augury Cauldron
            //    sits directly on the line of fire, trigger a short perpendicular sidestep.
            if (!SuppressPositioning && Profile.Positioning == CombatPositioning.Ranged &&
                BestTarget != null && gc.Player != null && BotInput.CanAct)
            {
                var pGrid = gc.Player.GridPosNum;
                bool urgentBlinkInterrupt = NearestMonsterPos.HasValue &&
                    Vector2.Distance(pGrid, NearestMonsterPos.Value) < 25f &&
                    (DateTime.Now - _lastKiteBlinkAt).TotalMilliseconds >= KiteDashCooldownMs &&
                    MovementSkills.Any(ms =>
                        SafeSkillHelper.IsInstant(ms.ActorSkill) &&
                        SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false) &&
                        !SafeSkillHelper.IsOnCooldown(ms.ActorSkill));
                if (_obstacleStrafeTarget.HasValue && DateTime.Now < _obstacleStrafeUntil && !urgentBlinkInterrupt)
                {
                    if (Vector2.Distance(pGrid, _obstacleStrafeTarget.Value) <= 5f)
                    {
                        _obstacleStrafeTarget = null;
                        _obstacleStrafeUntil = DateTime.MinValue;
                    }
                    else
                    {
                        if (IsChanneling)
                            ForceReleaseChannel();
                        WantsToMove = true;
                        MoveTargetGrid = _obstacleStrafeTarget.Value;
                        MoveTarget = ToWorld(_obstacleStrafeTarget.Value);
                        ExecuteMove(gc, _obstacleStrafeTarget.Value);
                        return true;
                    }
                }
                else if (_obstacleStrafeTarget.HasValue)
                {
                    _obstacleStrafeTarget = null;
                    _obstacleStrafeUntil = DateTime.MinValue;
                    // Measure the post-walk shooting window AFTER the walk-kite finishes so the bow
                    // NEVER enters a zero-DPS walk-lock when Frostblink (Q) is on cooldown!
                    _lastKiteDashAt = DateTime.Now;
                }

                float distToBest = Vector2.Distance(pGrid, BestTarget.GridPosNum);
                float maxStrafeDist = Math.Max(36f, settings.FightRange.Value + 16f);
                if (BestTargetHasLOS && distToBest <= maxStrafeDist &&
                    (DateTime.Now - _lastObstructionStrafeAt).TotalMilliseconds >= ObstructionStrafeCooldownMs)
                {
                    double noDamageSec = (_lastAttackTargetId == BestTarget.Id && _attackConnectivityStart != DateTime.MinValue)
                        ? (DateTime.Now - _attackConnectivityStart).TotalSeconds
                        : 0.0;
                    bool cauldronBlocks = distToBest > 10f &&
                        IsCauldronBlockingLineOfFire(gc, pGrid, BestTarget.GridPosNum);
                    bool noDamageStalled = noDamageSec >= RangedNoDamageStrafeSec &&
                        noDamageSec < BaseAttackConnectTimeoutSec + ExtraLatencySec;

                    if (cauldronBlocks || noDamageStalled)
                    {
                        var pfGridStrafe = gc.IngameState?.Data?.RawFramePathfindingData;
                        var tgtGridStrafe = gc.IngameState?.Data?.RawTerrainTargetingData;
                        var strafeSpot = FindObstacleStrafeSpot(
                            gc, pfGridStrafe, tgtGridStrafe, pGrid, BestTarget.GridPosNum);
                        if (strafeSpot.HasValue)
                        {
                            _lastObstructionStrafeAt = DateTime.Now;
                            _obstacleStrafeTarget = strafeSpot.Value;
                            _obstacleStrafeUntil = DateTime.Now.AddMilliseconds(340);
                            if (noDamageStalled)
                                _strafeSign = -_strafeSign;
                            if (IsChanneling)
                                ForceReleaseChannel();
                            WantsToMove = true;
                            MoveTargetGrid = strafeSpot.Value;
                            MoveTarget = ToWorld(strafeSpot.Value);
                            LastAction = cauldronBlocks
                                ? "ranged: strafing around Cauldron"
                                : $"ranged: obstacle strafe (no dmg {noDamageSec:F1}s)";
                            ExecuteMove(gc, strafeSpot.Value);
                            return true;
                        }
                    }
                }
            }

            // Long-range bow playstyle (Elemental Hit of the Spectrum):
            // Balance safe range AND constant DPS/Leech: kite/blink when mobs breach 28-32g
            // (34-38g when swarmed/low HP, Unique boss < 44g) so we don't starve shots by over-running!
            if (!SuppressPositioning && Profile.Positioning == CombatPositioning.Ranged &&
                NearestMonsterPos.HasValue && gc.Player != null && BotInput.CanAct)
            {
                float nearestDist = Vector2.Distance(gc.Player.GridPosNum, NearestMonsterPos.Value);
                bool bossTooClose = BestTarget != null && BestTarget.Rarity == MonsterRarity.Unique &&
                    Vector2.Distance(gc.Player.GridPosNum, BestTarget.GridPosNum) < 44f;
                bool criticalMelee = nearestDist < 28f || (nearestDist < 34f && NearbyMonsterCount >= 5);
                bool meleeRush = criticalMelee || nearestDist < 32f ||
                    (nearestDist < 38f && (NearbyMonsterCount >= 4 || EffectiveHpPercent < 0.80f));
                bool instantBlinkReady = (DateTime.Now - _lastKiteBlinkAt).TotalMilliseconds >= KiteDashCooldownMs &&
                    MovementSkills.Any(ms =>
                        SafeSkillHelper.IsInstant(ms.ActorSkill) &&
                        SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false) &&
                        !SafeSkillHelper.IsOnCooldown(ms.ActorSkill));
                bool urgentBlinkNow = instantBlinkReady && (
                    nearestDist < 28f
                    || (nearestDist < 34f && (NearbyMonsterCount >= 4 || EffectiveHpPercent < 0.80f)));
                double kiteCdMs = meleeRush ? 380.0 : 480.0;
                bool needKite = urgentBlinkNow || ((DateTime.Now - _lastKiteDashAt).TotalMilliseconds >= kiteCdMs &&
                    (meleeRush || bossTooClose));
                if (needKite)
                {
                    _rangedHoldStartAt = DateTime.MinValue;
                    if (IsChanneling)
                        ForceReleaseChannel();
                    var prevBlinkAt = _lastKiteBlinkAt;
                    TickPositioning(ctx);
                    if (WantsToMove)
                    {
                        // If we walked instead of blinking, update ONLY walk-kite pacing (_lastKiteDashAt)
                        // — NEVER reset _lastKiteBlinkAt, or walking backwards permanently starves Frostblink (Q)!
                        if (_lastKiteBlinkAt == prevBlinkAt)
                        {
                            _lastKiteDashAt = DateTime.Now;
                            _obstacleStrafeTarget = MoveTargetGrid;
                            int walkMs = nearestDist < 14f ? 190 : 150;
                            _obstacleStrafeUntil = DateTime.Now.AddMilliseconds(walkMs);
                        }
                        return true;
                    }
                }
            }

            // Ranged stutter-step (micro lateral strafe): never stand frozen like a turret for >1.35s
            // while firing into a ranged pack (e.g. Eater Consuming Thralls) — a crisp 175ms sidestep
            // causes synchronized enemy projectile volleys aimed at our previous spot to miss cleanly.
            if (!SuppressPositioning && Profile.Positioning == CombatPositioning.Ranged &&
                gc.Player != null && BestTarget != null && BestTargetHasLOS && BotInput.CanAct)
            {
                if (IsChanneling && NearbyMonsterCount >= 2)
                {
                    if (_rangedHoldStartAt == DateTime.MinValue)
                        _rangedHoldStartAt = DateTime.Now;
                    else if ((DateTime.Now - _rangedHoldStartAt).TotalMilliseconds >= RangedStutterHoldMs &&
                             (DateTime.Now - _lastCombatStrafeAt).TotalMilliseconds >= RangedStutterCooldownMs)
                    {
                        var pGrid = gc.Player.GridPosNum;
                        var pfStrafe = gc.IngameState?.Data?.RawFramePathfindingData;
                        var tgtStrafe = gc.IngameState?.Data?.RawTerrainTargetingData;
                        var strafeSpot = FindObstacleStrafeSpot(gc, pfStrafe, tgtStrafe, pGrid, BestTarget.GridPosNum);
                        _rangedHoldStartAt = DateTime.MinValue;
                        _lastCombatStrafeAt = DateTime.Now;
                        if (strafeSpot.HasValue)
                        {
                            _strafeSign = -_strafeSign;
                            ForceReleaseChannel();
                            _obstacleStrafeTarget = strafeSpot.Value;
                            _obstacleStrafeUntil = DateTime.Now.AddMilliseconds(175);
                            WantsToMove = true;
                            MoveTargetGrid = strafeSpot.Value;
                            MoveTarget = ToWorld(strafeSpot.Value);
                            LastAction = "ranged: combat stutter-step";
                            ExecuteMove(gc, strafeSpot.Value);
                            return true;
                        }
                    }
                }
                else
                {
                    _rangedHoldStartAt = DateTime.MinValue;
                }
            }
            else
            {
                _rangedHoldStartAt = DateTime.MinValue;
            }

            // Execute targeted skills (Enemy/Corpse roles need combat context) — ALWAYS first!
            if (!BotInput.CanAct) return false;
            usedSkill = TickSkills(gc, settings);
            if (usedSkill)
                return true;

            // Positioning — uses cursor + move key (only runs when no skill fired, e.g. out of range / no LOS)
            if (!SuppressPositioning && !IsChanneling && BotInput.CanAct)
                TickPositioning(ctx);

            return false;
        }

        /// <summary>Reset state (call on mode exit).</summary>
        public void Reset()
        {
            InCombat = false;
            NearbyMonsterCount = 0;
            WeightedDensity = 0;
            CachedMonsterCount = 0;
            NearestMonsterPos = null;
            NearestBlockedPos = null;
            HasWalkableThreat = false;
            NearestWalkableThreatDist = float.MaxValue;
            _channelNoWalkableSince = DateTime.MinValue;
            BestTarget = null;
            PackCenter = Vector2.Zero;
            DenseClusterCenter = Vector2.Zero;
            NearestCorpse = null;
            WantsToMove = false;
            LastAction = "";
            LastSkillAction = "";
            _walkableMonsterWeighted.Clear();
            _allMonsterWeighted.Clear();
            BestTargetHasLOS = false;
            _seenMasterSurgeon = false;
            _skillBar.Clear();
            _primaryMovementEntry = null;
            _movementSkillEntries.Clear();
            PrimaryMoveKey = null;
            MovementSkills.Clear();
            _lastSkillBarReadAt = DateTime.MinValue;
            _lastCastByKey.Clear();
            _curMana = 0;
            _unreservedMaxMana = 0;
            _channelManaPausedUntil = DateTime.MinValue;
            NearestDormantPos = null;
            NearestDormantDistance = float.MaxValue;
            NearestDormantPath = null;
            NearestDormantRarity = MonsterRarity.White;
            _obstacleStrafeTarget = null;
            _obstacleStrafeUntil = DateTime.MinValue;
            _lastKiteDashAt = DateTime.MinValue;
            _lastKiteBlinkAt = DateTime.MinValue;
            Profile = CombatProfile.Default;
            ClearUnreachable();
        }

        // ═══════════════════════════════════════════════════
        // Vitals
        // ═══════════════════════════════════════════════════

        private void ReadVitals(GameController gc)
        {
            var life = gc.Player?.GetComponent<Life>();
            if (life != null)
            {
                HpPercent = life.HPPercentage;
                EsPercent = life.ESPercentage;
                // Effective survival pool: CI builds (MaxHP <= 10 with ES) use ES.
                // Life-based builds running Petrified Blood / Blood Rage / Master Surgeon (e.g. Corrupted Soul
                // or Sorrow of the Divine with ES=0 out of combat) must track real HP% instead of blending
                // 100% HP + 0% ES down to ~70% HP (which falsely triggers loot aborts, Harvest interrupts, and panic dodges).
                bool lifeBasedWithEsDrain = life.MaxHP > 10 && gc.Player != null &&
                    (_seenMasterSurgeon ||
                     EntityHasBuff(gc.Player, "petrified_blood") ||
                     EntityHasBuff(gc.Player, "blood_rage") ||
                     EntityHasBuff(gc.Player, "flask_effect_life_not_removed_when_full"));
                if (life.MaxHP <= 10 && life.MaxES > 0)
                    EffectiveHpPercent = life.ESPercentage;
                else if (!lifeBasedWithEsDrain && life.MaxES > 0 && life.MaxES >= life.MaxHP * 0.25f)
                    EffectiveHpPercent = Math.Clamp((float)(life.CurHP + life.CurES) / Math.Max(1, life.MaxHP + life.MaxES), 0f, 1f);
                else
                    EffectiveHpPercent = life.HPPercentage;

                ManaPercent = life.MPPercentage;
                _curMana = life.CurMana;
                if (life.MPPercentage > 0.05f && life.CurMana > 0)
                    _unreservedMaxMana = Math.Max(life.CurMana, (int)Math.Round(life.CurMana / life.MPPercentage));
                else if (_unreservedMaxMana == 0 && life.MaxMana > 0)
                    _unreservedMaxMana = life.MaxMana;
            }
        }

        private bool IsChannelManaRecoveryWait(SkillBarEntry entry)
        {
            if (!IsMovementChannel(entry)) return false;
            int cost = entry.Skill?.Cost ?? 0;
            if (cost <= 0) return false;
            // Resume immediately once we have enough mana to channel cleanly (never stall 1.8s in a pack!)
            int fastResumeMana = Math.Max(cost + 2, Math.Min(cost * 2 + 2, 16));
            if (_unreservedMaxMana > 0)
                fastResumeMana = Math.Min(fastResumeMana, Math.Max(cost + 1, _unreservedMaxMana / 2));
            if (_curMana >= fastResumeMana)
            {
                _channelManaPausedUntil = DateTime.MinValue;
                return false;
            }
            if (DateTime.Now < _channelManaPausedUntil)
                return true;
            if (_curMana < cost)
                return true;
            return false;
        }

        // ═══════════════════════════════════════════════════
        // Threat scanning
        // ═══════════════════════════════════════════════════

        /// <summary>Cluster radius for density calculation — monsters within this grid distance count as neighbors.</summary>
        private const float DensityClusterRadius = 25f;

        /// <summary>Positions of all nearby monsters within chase radius (reused buffer).</summary>
        private readonly List<Vector2> _nearbyMonsterPositions = new();

        /// <summary>Only monsters reachable via straight-line walk (pf LOS), with rarity weight for density.</summary>
        private readonly List<(Vector2 pos, float weight)> _walkableMonsterWeighted = new();

        /// <summary>All alive hostile monsters with rarity weight, regardless of range or LOS. Used for Aggressive positioning.</summary>
        private readonly List<(Vector2 pos, float weight)> _allMonsterWeighted = new();

        // Spatial grids for O(1) density queries (rebuilt during ScanThreats)
        private readonly SpatialGrid<long> _allMonsterGrid = new();
        private readonly SpatialGrid<long> _walkableMonsterGrid = new();

        /// <summary>Spatial grid of all nearby monsters. Available for external queries.</summary>
        public SpatialGrid<long> MonsterGrid => _allMonsterGrid;

        /// <summary>Whether BestTarget can be hit from current position via targeting LOS.</summary>
        public bool BestTargetHasLOS { get; private set; }

        // Rate limit: full threat scan is expensive (entity iteration + LOS checks).
        // 25ms gives 2x faster reaction to newly emerging/ambush mobs for high-speed Ranged builds.
        private DateTime _lastThreatScan = DateTime.MinValue;
        private const double ThreatScanIntervalMs = 16;

        /// <summary>Force immediate monster scan on next Tick (used after lag spikes or emergency stops).</summary>
        public void InvalidateThreatScan() => _lastThreatScan = DateTime.MinValue;

        private void ScanThreats(GameController gc, BotSettings.BuildSettings settings,
            EntityCache? entityCache = null)
        {
            if ((DateTime.Now - _lastThreatScan).TotalMilliseconds < ThreatScanIntervalMs)
                return; // use cached results
            _lastThreatScan = DateTime.Now;

            var playerGrid = gc.Player.GridPosNum;
            float combatRange = settings.CombatRange.Value;

            var pfGrid = gc.IngameState.Data.RawFramePathfindingData;
            var tgtGrid = gc.IngameState.Data.RawTerrainTargetingData;
            int px = (int)playerGrid.X, py = (int)playerGrid.Y;

            Entity? bestTarget = null;
            float bestScore = float.MinValue;
            int combatCount = 0;    // within CombatRange
            int weightedDensity = 0; // rarity-weighted density for detour decisions
            int cachedCount = 0;    // all alive hostiles
            var combatSum = Vector2.Zero;
            float nearestDormantDist = float.MaxValue;
            Vector2? nearestDormantPos = null;
            string? nearestDormantPath = null;
            MonsterRarity nearestDormantRarity = MonsterRarity.White;
            float nearestCorpseDist = float.MaxValue;
            Vector2? nearestCorpse = null;
            float nearestMonsterDist = float.MaxValue;
            Vector2? nearestMonsterPos = null;
            float nearestBlockedDist = float.MaxValue;
            Vector2? nearestBlockedPos = null;
            float nearestWalkableDist = float.MaxValue;

            _nearbyMonsterPositions.Clear();
            _walkableMonsterWeighted.Clear();
            _allMonsterWeighted.Clear();

            // Scan live OnlyValidEntities directly (ScanThreats is rate-limited to 50ms).
            // Avoids stale/pruned EntityCache misses after deaths, re-entries, or burrowed/spawning mobs.
            var monsters = gc.EntityListWrapper.OnlyValidEntities;

            foreach (var entity in monsters)
            {
                if (entity.Type != EntityType.Monster) continue;
                if (!entity.IsHostile) continue;

                var dist = Vector2.Distance(entity.GridPosNum, playerGrid);

                // Corpse detection (dead but still in world)
                if (!entity.IsAlive && dist < combatRange)
                {
                    if (dist < nearestCorpseDist)
                    {
                        nearestCorpseDist = dist;
                        nearestCorpse = entity.GridPosNum;
                    }
                    continue;
                }

                if (!entity.IsAlive) continue;

                // Track dormant monsters (alive + hostile but not targetable yet).
                // Map bosses need proximity to activate. Track nearest for approach navigation.
                // Skip entities whose paths match the learned ignore list (critters, volatiles, etc.).
                // Also validate the entity has a readable Life component — stale entity references
                // from zone transitions can report IsAlive=true from garbage memory.
                if (!entity.IsTargetable)
                {
                    if (dist < nearestDormantDist && dist < combatRange && entity.Path != null)
                    {
                        // Validate entity is real — stale refs from same-name zone transitions
                        // (e.g. mirage zones) can have recycled memory with garbage properties.
                        var life = entity.GetComponent<ExileCore.PoEMemory.Components.Life>();
                        if (life == null || life.CurHP <= 0)
                            goto skipDormant;

                        // Never approach monsters locked in Essence monoliths or Augury Boss stasis
                        // (CannotBeDamaged / MonsterInsideMonolith) — proximity cannot wake them!
                        if (IsInsideMonolith(entity))
                            goto skipDormant;

                        bool ignoredPath = false;
                        foreach (var ignored in _ignoredDormantPaths)
                        {
                            if (entity.Path.Contains(ignored, StringComparison.OrdinalIgnoreCase))
                            {
                                ignoredPath = true;
                                break;
                            }
                        }
                        if (!ignoredPath)
                        {
                            nearestDormantDist = dist;
                            nearestDormantPos = entity.GridPosNum;
                            nearestDormantPath = entity.Path;
                            nearestDormantRarity = entity.Rarity;
                        }
                    }
                    skipDormant:
                    continue;
                }

                // Skip monsters trapped inside essence monoliths or locked in stasis/invulnerability
                // (e.g., PoE 3.30 Covens of Umbra map bosses before AuguryBossObject invocation).
                if (IsInsideMonolith(entity)) continue;

                // Skip globally blacklisted enemies (user-configured by render name)
                if (BlacklistedEnemies.Count > 0 && !string.IsNullOrEmpty(entity.RenderName) &&
                    BlacklistedEnemies.Contains(entity.RenderName)) continue;

                // Skip default path-blacklisted entities (never targetable decorations)
                if (entity.Path != null)
                {
                    bool pathBlocked = false;
                    foreach (var blocked in DefaultPathBlacklist)
                    {
                        if (entity.Path.Contains(blocked))
                        {
                            pathBlocked = true;
                            break;
                        }
                    }
                    if (pathBlocked) continue;
                }

                // Skip monsters blacklisted as unreachable (attacks don't connect)
                if (_unreachableMonsters.Contains(entity.Id)) continue;

                // During Legion BreakStasis, skip Legion monsters whose stasis shell is already broken
                if (IgnoreBrokenLegionStasis && IsLegionStasisBroken(entity)) continue;

                cachedCount++;

                // Rarity weight used for both targeting and density
                float rarityWeight = entity.Rarity switch
                {
                    MonsterRarity.Magic => 2f,
                    MonsterRarity.Rare => 10f,
                    MonsterRarity.Unique => 25f,
                    _ => 1f
                };
                if (IsPriorityTarget(entity))
                    rarityWeight = 100f;

                // Track ALL alive hostiles for Aggressive density (no range/LOS filter)
                _allMonsterWeighted.Add((entity.GridPosNum, rarityWeight));

                // Track nearest monster (for awareness-tier navigation)
                if (dist < nearestMonsterDist)
                {
                    nearestMonsterDist = dist;
                    nearestMonsterPos = entity.GridPosNum;
                }

                // Only count monsters within CombatRange for combat decisions
                if (dist > combatRange) continue;

                // Reachability classification via terrain LOS.
                // Very close monsters (<= 10g) are always treated as reachable (avoids fringe-cell rejection
                // next to trees/rocks/Cauldrons). Between 10g and 28g, require targeting LOS so solid walls
                // or closed jail doors (Cells/Dungeon) are NOT treated as walkable.
                bool veryClose = dist <= 10f;
                bool hasTgtLos = tgtGrid != null &&
                    Pathfinding.HasTargetingLOS(tgtGrid, px, py, (int)entity.GridPosNum.X, (int)entity.GridPosNum.Y);
                bool isWalkable = veryClose
                    || (pfGrid != null && Pathfinding.HasLineOfSight(pfGrid, playerGrid, entity.GridPosNum))
                    || (dist <= 28f && (tgtGrid == null || hasTgtLos));
                bool isTargetable = veryClose || hasTgtLos;

                // Skip unreachable monsters (far away and can't walk to AND can't shoot)
                if (pfGrid != null && !isWalkable && !isTargetable)
                {
                    // Track nearest in-range monster blocked by LOS for repositioning
                    if (dist < nearestBlockedDist)
                    {
                        nearestBlockedDist = dist;
                        nearestBlockedPos = entity.GridPosNum;
                    }
                    continue;
                }

                combatCount++;
                combatSum += entity.GridPosNum;
                _nearbyMonsterPositions.Add(entity.GridPosNum);

                // Rarity-weighted density for detour decisions (separate from cluster scoring)
                weightedDensity += entity.Rarity switch
                {
                    MonsterRarity.Magic => 2,
                    MonsterRarity.Rare => 5,
                    MonsterRarity.Unique => 8,
                    _ => 1
                };

                // Track walkable monsters separately for positioning (don't walk into gaps)
                if (isWalkable || pfGrid == null)
                {
                    _walkableMonsterWeighted.Add((entity.GridPosNum, rarityWeight));
                    if (dist < nearestWalkableDist)
                        nearestWalkableDist = dist;
                }

                float score = rarityWeight - dist * 0.1f;

                // Mechanic priority target override (e.g. Legion General / War Hoard / Reward Sergeant)
                if (PriorityTargetOverride != null && entity.Id == PriorityTargetOverride.Id)
                    score += 1000f;

                // Target focus timeout — deprioritize monsters we've been attacking too long.
                // Rarity-based timeouts: normals 2s, magic 3s, rares 5s, uniques 10s.
                // Once timed out, apply a large penalty so other targets win.
                // The target isn't blacklisted — it can become BestTarget again if nothing else is alive.
                if (_deprioritizedTargets.Contains(entity.Id))
                    score -= 200f; // massive penalty — only wins if nothing else is available

                // Defense anchor: heavily favor monsters closer to the objective
                if (Profile.DefenseAnchor.HasValue)
                {
                    float distToObjective = Vector2.Distance(entity.GridPosNum, Profile.DefenseAnchor.Value);
                    // Monsters within 30 grid units of objective get large bonus,
                    // scaling down with distance. This dominates over rarity for nearby threats.
                    score += MathF.Max(0f, 60f - distToObjective);
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestTarget = entity;
                }
            }

            NearbyMonsterCount = combatCount;
            WeightedDensity = weightedDensity;
            CachedMonsterCount = cachedCount;
            NearestDormantPos = nearestDormantPos;
            NearestDormantDistance = nearestDormantDist;
            NearestDormantPath = nearestDormantPath;
            NearestDormantRarity = nearestDormantRarity;
            BestTarget = bestTarget;
            InCombat = combatCount > 0;
            PackCenter = combatCount > 0 ? combatSum / combatCount : playerGrid;
            NearestCorpse = nearestCorpse;
            NearestMonsterPos = nearestMonsterPos;
            NearestBlockedPos = nearestBlockedPos;
            HasWalkableThreat = _walkableMonsterWeighted.Count > 0;
            NearestWalkableThreatDist = nearestWalkableDist;

            // Set BestTargetHasLOS — can we shoot the best target from here?
            BestTargetHasLOS = false;
            if (bestTarget != null && tgtGrid != null)
                BestTargetHasLOS = Pathfinding.HasTargetingLOS(tgtGrid, px, py,
                    (int)bestTarget.GridPosNum.X, (int)bestTarget.GridPosNum.Y);

            // Build spatial grids from weighted lists for O(1) density queries
            RebuildGrids(playerGrid, combatRange);

            // Dense cluster for positioning — use spatial grid instead of O(n²)
            if (bestTarget != null && IsPriorityTarget(bestTarget))
                DenseClusterCenter = bestTarget.GridPosNum;
            else if (Profile.Positioning == CombatPositioning.Aggressive && _allMonsterGrid.TotalItems > 0)
                DenseClusterCenter = _allMonsterGrid.FindDensestPosition(playerGrid);
            else if (_walkableMonsterGrid.TotalItems > 0)
                DenseClusterCenter = _walkableMonsterGrid.FindDensestPosition(playerGrid);
            else
                DenseClusterCenter = playerGrid;
        }

        private readonly List<(long, Vector2, float)> _gridBuildBuffer = new(256);

        private void RebuildGrids(Vector2 playerGrid, float combatRange)
        {
            // All monsters grid
            _gridBuildBuffer.Clear();
            foreach (var (pos, weight) in _allMonsterWeighted)
                _gridBuildBuffer.Add((0, pos, weight));
            _allMonsterGrid.Rebuild(_gridBuildBuffer, playerGrid, combatRange * 2f);

            // Walkable monsters grid
            _gridBuildBuffer.Clear();
            foreach (var (pos, weight) in _walkableMonsterWeighted)
                _gridBuildBuffer.Add((0, pos, weight));
            _walkableMonsterGrid.Rebuild(_gridBuildBuffer, playerGrid, combatRange);
        }

        /// <summary>
        /// Find the position in the list that has the most neighbors within DensityClusterRadius.
        /// Returns the position with highest neighbor count (density champion).
        /// Falls back to centroid for 0-2 monsters.
        /// </summary>
        private Vector2 FindDensestPosition(List<Vector2> positions, Vector2 fallback)
        {
            if (positions.Count == 0) return fallback;
            if (positions.Count <= 2)
            {
                var sum = Vector2.Zero;
                foreach (var p in positions) sum += p;
                return sum / positions.Count;
            }

            int bestNeighborCount = -1;
            Vector2 bestPos = positions[0];

            for (int i = 0; i < positions.Count; i++)
            {
                int neighborCount = 0;
                for (int j = 0; j < positions.Count; j++)
                {
                    if (i == j) continue;
                    if (Vector2.DistanceSquared(positions[i], positions[j]) <=
                        DensityClusterRadius * DensityClusterRadius)
                        neighborCount++;
                }

                if (neighborCount > bestNeighborCount)
                {
                    bestNeighborCount = neighborCount;
                    bestPos = positions[i];
                }
            }

            return bestPos;
        }

        /// <summary>
        /// Find the position with highest weighted density — rarity-weighted neighbor contribution.
        /// A unique (25) near other monsters contributes 25x a white (1) to density score.
        /// Falls back to weighted centroid for 0-2 monsters.
        /// </summary>
        private Vector2 FindWeightedDensestPosition(List<(Vector2 pos, float weight)> monsters, Vector2 fallback)
        {
            if (monsters.Count == 0) return fallback;
            if (monsters.Count <= 2)
            {
                var sum = Vector2.Zero;
                float totalWeight = 0f;
                foreach (var (pos, weight) in monsters)
                {
                    sum += pos * weight;
                    totalWeight += weight;
                }
                return totalWeight > 0f ? sum / totalWeight : fallback;
            }

            float bestScore = -1f;
            Vector2 bestPos = monsters[0].pos;

            for (int i = 0; i < monsters.Count; i++)
            {
                float score = monsters[i].weight; // self-weight included
                for (int j = 0; j < monsters.Count; j++)
                {
                    if (i == j) continue;
                    if (Vector2.DistanceSquared(monsters[i].pos, monsters[j].pos) <=
                        DensityClusterRadius * DensityClusterRadius)
                        score += monsters[j].weight;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = monsters[i].pos;
                }
            }

            return bestPos;
        }

        // ═══════════════════════════════════════════════════
        // Skill bar reading
        // ═══════════════════════════════════════════════════

        /// <summary>
        /// Refresh skill bar data — updates MovementSkills readiness every tick,
        /// full rebuild every 500ms. Public so BotCore can call it even when combat is disabled
        /// (NavigationSystem needs MovementSkills for dash-for-speed).
        /// </summary>
        public void RefreshSkillBar(GameController gc, BotSettings.BuildSettings settings)
        {
            // Update movement skill readiness every tick (cheap check)
            foreach (var ms in MovementSkills)
                ms.IsReady = SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: true);

            if ((DateTime.Now - _lastSkillBarReadAt).TotalMilliseconds < SkillBarRefreshMs && (_skillBar.Count > 0 || _primaryMovementEntry != null))
                return;

            _lastSkillBarReadAt = DateTime.Now;

            // Save cast timestamps before clearing
            foreach (var entry in _skillBar)
                _lastCastByKey[entry.Key] = entry.LastCastAt;

            _skillBar.Clear();
            _primaryMovementEntry = null;
            _movementSkillEntries.Clear();

            // Iterate user-configured slots (key-based, not slot-index-based)
            foreach (var slotConfig in settings.AllSkillSlots)
            {
                var key = slotConfig.Key.Value.Key;
                if (key == Keys.None) continue;

                if (!Enum.TryParse<SkillRole>(slotConfig.Role.Value, out var role))
                    role = SkillRole.Disabled;
                if (role == SkillRole.Disabled) continue;

                // PrimaryMovement doesn't need an ActorSkill match — it's just a key
                if (role == SkillRole.PrimaryMovement)
                {
                    _primaryMovementEntry = new SkillBarEntry
                    {
                        Skill = null,
                        Key = key,
                        Role = role,
                        Priority = 0,
                    };
                    PrimaryMoveKey = key;
                    continue;
                }

                // Try to find the matching ActorSkill via ServerData.SkillBarIds
                // SkillBarIds maps bar position (0-7) to skill IDs matching ActorSkill.Id
                ActorSkill? matchedSkill = null;
                var actor = gc.Player?.GetComponent<Actor>();
                if (actor?.ActorSkills != null)
                {
                    var barIds = gc.IngameState?.ServerData?.SkillBarIds;
                    if (barIds != null)
                    {
                        // Find the bar position for this key
                        int targetBarPos = -1;
                        for (int bi = 0; bi < 8 && bi < barIds.Count; bi++)
                        {
                            if (KeyForSlot(bi) == key) { targetBarPos = bi; break; }
                        }

                        if (targetBarPos >= 0 && targetBarPos < barIds.Count)
                        {
                            var targetId = barIds[targetBarPos];
                            if (targetId != 0)
                            {
                                foreach (var skill in actor.ActorSkills)
                                {
                                    if (skill.Id == targetId)
                                    {
                                        matchedSkill = skill;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    // Fallback: match by ActorSkill.SkillSlotIndex (legacy)
                    if (matchedSkill == null)
                    {
                        foreach (var skill in actor.ActorSkills)
                        {
                            if (!skill.IsOnSkillBar) continue;
                            if (skill.InternalName != null && skill.Name != null)
                            {
                                // Try direct key name match as last resort
                                var slotKey = KeyForSlot(skill.SkillSlotIndex);
                                if (slotKey == key) { matchedSkill = skill; break; }
                            }
                        }
                    }
                }

                // Skip slots where no actual skill is equipped in-game
                // (settings may still have Key=Q, Role=Self from a previously equipped skill)
                if (matchedSkill == null)
                    continue;

                // Parse condition settings
                Enum.TryParse<SkillTargetFilter>(slotConfig.TargetFilter.Value, out var targetFilter);

                // Auto-sanitize stale skill bindings when the player swapped gems on their bar
                // (e.g. old Blood Rage Self-buff replaced by Leap Slam, or old Golem replaced by Desecrate)
                var effectiveRole = role;
                var effectivePriority = slotConfig.Priority.Value;
                var effectiveCanCrossTerrain = slotConfig.CanCrossTerrain.Value;
                var effectiveTargetFilter = targetFilter;
                var effectiveMaxTargetRange = slotConfig.MaxTargetRange.Value;
                var effectiveOnlyWhenBuffMissing = slotConfig.OnlyWhenBuffMissing.Value;
                var effectiveSummonRecast = slotConfig.SummonRecast.Value;
                var effectiveBuffDebuffName = slotConfig.BuffDebuffName.Value ?? "";
                var effectiveMinCastIntervalMs = slotConfig.MinCastIntervalMs.Value;

                var internalName = matchedSkill.InternalName ?? "";
                bool isKnownMovementSkill =
                    internalName.Contains("leap_slam", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Contains("frostblink", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Contains("flame_dash", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Contains("whirling_blades", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Contains("shield_charge", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Equals("dash", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Contains("blink_arrow", StringComparison.OrdinalIgnoreCase) ||
                    internalName.Contains("lightning_warp", StringComparison.OrdinalIgnoreCase);

                if (isKnownMovementSkill && effectiveRole == SkillRole.Self)
                {
                    effectiveRole = SkillRole.MovementSkill;
                    effectiveOnlyWhenBuffMissing = false;
                    effectiveBuffDebuffName = "";
                    effectiveCanCrossTerrain =
                        !internalName.Contains("whirling_blades", StringComparison.OrdinalIgnoreCase) &&
                        !internalName.Contains("shield_charge", StringComparison.OrdinalIgnoreCase);
                    bool matchedInstant = SafeSkillHelper.IsInstant(matchedSkill);
                    effectiveMinCastIntervalMs = matchedInstant ? 0 : Math.Min(effectiveMinCastIntervalMs, 800);
                    effectivePriority = matchedInstant ? Math.Max(effectivePriority, 8) : Math.Max(effectivePriority, 5);
                }
                else if (internalName.Contains("desecrate", StringComparison.OrdinalIgnoreCase) &&
                    (effectiveRole == SkillRole.Self || effectiveSummonRecast))
                {
                    effectiveRole = SkillRole.Enemy;
                    effectiveTargetFilter = SkillTargetFilter.RareOrAbove;
                    effectiveSummonRecast = false;
                    effectiveOnlyWhenBuffMissing = false;
                    effectiveBuffDebuffName = "";
                    effectiveMaxTargetRange = effectiveMaxTargetRange > 0 ? effectiveMaxTargetRange : 45;
                    effectiveMinCastIntervalMs = Math.Max(effectiveMinCastIntervalMs, 5000);
                }

                var entry = new SkillBarEntry
                {
                    Skill = matchedSkill,
                    Key = key,
                    Role = effectiveRole,
                    Priority = effectivePriority,
                    CanCrossTerrain = effectiveCanCrossTerrain,
                    TargetFilter = effectiveTargetFilter,
                    MinNearbyEnemies = slotConfig.MinNearbyEnemies.Value,
                    MaxTargetRange = effectiveMaxTargetRange,
                    OnlyWhenBuffMissing = effectiveOnlyWhenBuffMissing,
                    OnlyOnLowLife = slotConfig.OnlyOnLowLife.Value,
                    SummonRecast = effectiveSummonRecast,
                    BuffDebuffName = effectiveBuffDebuffName,
                    MinCastIntervalMs = effectiveMinCastIntervalMs,
                    RequireTargetable = slotConfig.RequireTargetable.Value,
                    IsChannel = slotConfig.IsChannel.Value,
                };

                // Auto-detect properties from skill stats
                if (matchedSkill != null)
                {
                    try
                    {
                        var stats = matchedSkill.Stats;
                        if (stats != null)
                        {
                            if (stats.TryGetValue(GameStat.ActiveSkillBaseRadius, out var radius))
                                entry.AoeRadius = radius;
                        }
                    }
                    catch { }
                }

                // Restore per-skill cast timestamp from previous refresh
                if (_lastCastByKey.TryGetValue(key, out var prevCastAt))
                    entry.LastCastAt = prevCastAt;

                if (effectiveRole == SkillRole.MovementSkill)
                {
                    _movementSkillEntries.Add(entry);
                }
                else
                {
                    _skillBar.Add(entry);
                }
            }

            // Sort combat skills by priority (higher first)
            _skillBar.Sort((a, b) => b.Priority.CompareTo(a.Priority));

            // Sort movement skills BEFORE building MovementSkills:
            // instant blinks first (e.g. Frostblink), then gap-crossers (e.g. Leap Slam), then priority.
            _movementSkillEntries.Sort((a, b) =>
            {
                bool aInstant = SafeSkillHelper.IsInstant(a.Skill);
                bool bInstant = SafeSkillHelper.IsInstant(b.Skill);
                int instantCompare = bInstant.CompareTo(aInstant);
                if (instantCompare != 0) return instantCompare;
                int crossCompare = b.CanCrossTerrain.CompareTo(a.CanCrossTerrain);
                return crossCompare != 0 ? crossCompare : b.Priority.CompareTo(a.Priority);
            });

            // Build movement skill info list for NavigationSystem
            // Snapshot LastUsedAt before clearing — preserve across rebuilds
            var prevUsedTimes = new Dictionary<Keys, DateTime>();
            foreach (var ms in MovementSkills)
                prevUsedTimes[ms.Key] = ms.LastUsedAt;

            MovementSkills.Clear();
            foreach (var entry in _movementSkillEntries)
            {
                prevUsedTimes.TryGetValue(entry.Key, out var lastUsed);
                int effectiveInterval = entry.MinCastIntervalMs;
                var internalName = entry.Skill?.InternalName ?? "";
                if (internalName.Contains("leap_slam", StringComparison.OrdinalIgnoreCase) &&
                    effectiveInterval > 380)
                    effectiveInterval = 380;

                MovementSkills.Add(new MovementSkillInfo
                {
                    Key = entry.Key,
                    CanCrossTerrain = entry.CanCrossTerrain,
                    IsReady = SafeSkillHelper.CanBeUsed(entry.Skill, fallback: true),
                    ActorSkill = entry.Skill,
                    MinCastIntervalMs = effectiveInterval,
                    LastUsedAt = lastUsed,
                });
            }
        }

        /// <summary>
        /// Default key for a POE skill slot index (used to match ActorSkills to user key configs).
        /// Returns Keys.None for unknown/unmapped slots.
        /// </summary>
        /// <summary>
        /// Default key for a POE skill bar position.
        /// Bar positions come from ServerData.SkillBarIds array indices:
        /// 0=LMB, 1=RMB, 2=MMB, 3=Q, 4=W, 5=E, 6=R, 7=T
        /// Note: ActorSkill.SkillSlotIndex uses a DIFFERENT numbering
        /// (even indices for keyboard slots). This method maps bar positions.
        /// </summary>
        public static Keys DefaultKeyForSlot(int barPosition) => barPosition switch
        {
            0 => Keys.None,        // LMB — move only
            1 => Keys.RButton,     // RMB
            2 => Keys.MButton,     // Middle mouse
            3 => Keys.Q,
            4 => Keys.W,
            5 => Keys.E,
            6 => Keys.R,
            7 => Keys.T,
            _ => Keys.None
        };

        /// <summary>
        /// Get the actual key for a skill bar position, using in-game keybindings if loaded.
        /// </summary>
        public Keys KeyForSlot(int barPosition)
        {
            if (!_keybindsLoaded || barPosition < 0 || barPosition >= _slotKeys.Length)
                return DefaultKeyForSlot(barPosition);
            var key = _slotKeys[barPosition];
            return key != Keys.None ? key : DefaultKeyForSlot(barPosition);
        }

        /// <summary>
        /// Read actual keybindings from IngameState.ShortcutSettings.Shortcuts.
        /// Call on startup and area change.
        /// </summary>
        public void RefreshKeybindings(GameController gc)
        {
            try
            {
                var shortcuts = gc.IngameState?.ShortcutSettings?.Shortcuts;
                if (shortcuts == null || shortcuts.Count < 15) return;

                // Skill slots: Shortcuts indices 7-14 map to Skill1-Skill8
                // Bar positions 0-7 correspond to Skill1-Skill8
                // Shortcuts index = bar position + 7
                for (int bar = 0; bar < 8; bar++)
                {
                    var shortcut = shortcuts[bar + 7];
                    var consoleKey = shortcut.MainKey;
                    _slotKeys[bar] = ConsoleKeyToKeys(consoleKey, bar);
                }

                // Flask keys: Shortcuts indices 0-4 = Flask1-Flask5
                for (int f = 0; f < 5; f++)
                {
                    var shortcut = shortcuts[f];
                    var mapped = ConsoleKeyToKeys(shortcut.MainKey, -1);
                    if (mapped != Keys.None)
                        FlaskKeys[f] = mapped;
                }

                _keybindsLoaded = true;
            }
            catch
            {
                // Fall back to defaults if anything fails
            }
        }

        /// <summary>
        /// Convert System.ConsoleKey to System.Windows.Forms.Keys.
        /// For mouse buttons (bar positions 0-2), use special mapping since
        /// ConsoleKey uses raw values 1/2/4 for LMB/RMB/MMB.
        /// </summary>
        private static Keys ConsoleKeyToKeys(ConsoleKey consoleKey, int barPosition)
        {
            // Mouse button slots (bar positions 0-2)
            if (barPosition >= 0 && barPosition <= 2)
            {
                return (int)consoleKey switch
                {
                    1 => Keys.None,      // LMB — move only, don't bind
                    2 => Keys.RButton,   // RMB
                    4 => Keys.MButton,   // MMB
                    _ => Keys.None
                };
            }

            // ConsoleKey and Keys share the same underlying values for most keys
            var intVal = (int)consoleKey;

            // Quick validation — ConsoleKey values map to Keys for common ranges
            if (intVal >= 48 && intVal <= 57) return (Keys)intVal;   // D0-D9
            if (intVal >= 65 && intVal <= 90) return (Keys)intVal;   // A-Z
            if (intVal >= 112 && intVal <= 123) return (Keys)intVal; // F1-F12

            // Named keys with matching values
            return consoleKey switch
            {
                ConsoleKey.Spacebar => Keys.Space,
                ConsoleKey.Tab => Keys.Tab,
                ConsoleKey.Enter => Keys.Enter,
                ConsoleKey.Escape => Keys.Escape,
                ConsoleKey.Insert => Keys.Insert,
                ConsoleKey.Delete => Keys.Delete,
                ConsoleKey.Home => Keys.Home,
                ConsoleKey.End => Keys.End,
                ConsoleKey.PageUp => Keys.PageUp,
                ConsoleKey.PageDown => Keys.PageDown,
                ConsoleKey.UpArrow => Keys.Up,
                ConsoleKey.DownArrow => Keys.Down,
                ConsoleKey.LeftArrow => Keys.Left,
                ConsoleKey.RightArrow => Keys.Right,
                ConsoleKey.Backspace => Keys.Back,
                ConsoleKey.OemComma => Keys.Oemcomma,
                ConsoleKey.OemPeriod => Keys.OemPeriod,
                ConsoleKey.OemMinus => Keys.OemMinus,
                ConsoleKey.OemPlus => Keys.Oemplus,
                _ => (Keys)intVal // Direct cast as fallback — values match for most keys
            };
        }

        // ═══════════════════════════════════════════════════
        // Skill execution
        // ═══════════════════════════════════════════════════

        /// <summary>
        /// Fire Self-role skills (buffs, guards, summons) independently of InCombat.
        /// These don't need a target or cursor movement — just a key press.
        /// </summary>
        private bool TickSelfSkills(GameController gc, BotSettings.BuildSettings settings)
        {
            if (!BotInput.CanAct) return false;
            if ((DateTime.Now - _lastSkillUseAt).TotalMilliseconds < MinSkillIntervalMs) return false;

            foreach (var entry in _skillBar)
            {
                if (entry.Role != SkillRole.Self) continue;
                if (entry.Skill != null && !SafeSkillHelper.CanBeUsed(entry.Skill)) continue;
                if (!CheckSkillConditions(gc, entry, settings)) continue;

                UseSkill(gc, entry, null);
                return true;
            }
            return false;
        }

        internal bool TickSkills(GameController gc, BotSettings.BuildSettings settings)
        {
            // If channeling, update cursor toward target each tick.
            // Don't block the skill loop — higher-priority skills (curses, debuffs) can
            // interrupt the channel via CursorPressKey (which calls ReleaseAllKeys).
            // The channel auto-restarts next tick when the interrupted skill's gate clears.
            if (_activeChannel != null && BotInput.IsHeld(_activeChannel.Key))
            {
                var targetGridPos = GetSkillTargetGrid(gc, _activeChannel);
                if (targetGridPos.HasValue)
                    UseSkill(gc, _activeChannel, targetGridPos); // Just updates cursor
                // Fall through — let other skills fire if their conditions are met
            }

            if (!BotInput.CanAct) return false;
            if ((DateTime.Now - _lastSkillUseAt).TotalMilliseconds < MinSkillIntervalMs) return false;

            foreach (var entry in _skillBar)
            {
                // Self-role already handled by TickSelfSkills
                if (entry.Role == SkillRole.Self) continue;

                // Universal gate: game says skill can't be used (cooldown/mana/souls)
                if (entry.Skill != null && !SafeSkillHelper.CanBeUsed(entry.Skill)) continue;

                // Suppress cursor-moving skills during loot pickup to avoid cursor interference
                if (SuppressTargetedSkills && (entry.Role == SkillRole.Enemy || entry.Role == SkillRole.Corpse))
                    continue;

                // Targeting prerequisite: Enemy needs a target, Corpse needs a corpse
                if (entry.Role == SkillRole.Enemy && (BestTarget == null || !InCombat)) continue;
                if (entry.Role == SkillRole.Corpse && !NearestCorpse.HasValue) continue;

                // All "when to fire" logic is in conditions
                if (!CheckSkillConditions(gc, entry, settings)) continue;

                var targetGridPos = GetSkillTargetGrid(gc, entry);
                UseSkill(gc, entry, targetGridPos);
                return true;
            }

            LastSkillAction = "no skill ready";
            return false;
        }

        /// <summary>
        /// Check per-skill user-configured conditions. Returns false to skip the skill.
        /// </summary>
        private bool CheckSkillConditions(GameController gc, SkillBarEntry entry, BotSettings.BuildSettings settings)
        {
            // Per-skill cast interval — prevents debuffs from overriding primary attacks
            if (entry.MinCastIntervalMs > 0 &&
                (DateTime.Now - entry.LastCastAt).TotalMilliseconds < entry.MinCastIntervalMs)
                return false;

            // Require targetable — skip if target is invulnerable/untargetable
            if (entry.RequireTargetable && BestTarget != null && !BestTarget.IsTargetable)
                return false;

            // Target filter — restrict to certain rarities
            if (entry.TargetFilter != SkillTargetFilter.Any && BestTarget != null)
            {
                var rarity = BestTarget.Rarity;
                if (entry.TargetFilter == SkillTargetFilter.RareOrAbove &&
                    rarity != MonsterRarity.Rare && rarity != MonsterRarity.Unique)
                    return false;
                if (entry.TargetFilter == SkillTargetFilter.UniqueOnly &&
                    rarity != MonsterRarity.Unique)
                    return false;
            }

            // Min nearby enemies
            if (entry.MinNearbyEnemies > 0 && NearbyMonsterCount < entry.MinNearbyEnemies)
                return false;

            // Buff/debuff presence check
            if (entry.OnlyWhenBuffMissing)
            {
                // For Self-targeted: check player buffs
                // For Enemy-targeted: check target's debuffs
                if (entry.Role == SkillRole.Enemy && BestTarget != null)
                {
                    if (HasDebuffOnTarget(BestTarget, entry.BuffDebuffName.Length > 0 ? entry.BuffDebuffName : entry.Skill?.InternalName ?? ""))
                        return false;
                }
                else
                {
                    if (HasBuff(gc, entry.Skill, entry.BuffDebuffName))
                        return false;
                }
            }

            // Only on low life
            if (entry.OnlyOnLowLife && HpPercent >= settings.GuardHpThreshold.Value)
                return false;

            // Close enemies / max target range
            if (entry.MaxTargetRange > 0 && BestTarget != null)
            {
                var playerGrid = gc.Player.GridPosNum;
                var dist = Vector2.Distance(playerGrid, BestTarget.GridPosNum);
                if (dist > entry.MaxTargetRange)
                    return false;
            }

            if (IsMovementChannel(entry) && IsChannelManaRecoveryWait(entry))
                return false;

            // Movement-channel skills (e.g. Cyclone of Tumult has -50% move speed):
            // NEVER start channeling across walls/ditches (no walkable LOS) or from across the screen!
            // Let A* Navigation + Leap Slam/Frostblink close the gap at full speed, and start spinning
            // immediately once a walkable threat is within engage range (36g, or 42g in heavy packs).
            if (IsMovementChannel(entry) && _activeChannel != entry && BestTarget != null)
            {
                if (!HasWalkableThreat)
                    return false;
                if (BossRushMode && BestTarget.Rarity != MonsterRarity.Unique)
                {
                    bool needLeech = HpPercent < 0.90f;
                    bool rareNearby = BestTarget.Rarity == MonsterRarity.Rare && NearestWalkableThreatDist <= 34f;
                    bool denseBlockingPack = (NearbyMonsterCount >= 4 || WeightedDensity >= 5) &&
                        NearestWalkableThreatDist <= 28f;
                    if (!needLeech && !rareNearby && !denseBlockingPack)
                        return false;
                }
                float engageLimit = (HpPercent < 0.85f || NearbyMonsterCount >= 2) ? 48f : Math.Max(CycloneEngageRange, 40f);
                if (NearestWalkableThreatDist > engageLimit)
                    return false;
            }

            // Smart Desecrate (Autoexertion / General's Cry):
            // only cast when no corpses exist nearby, HP is safe, AND we have plenty of mana
            // so Desecrate never interrupts Cyclone or drains our last mana on a boss.
            if (entry.Skill != null &&
                (entry.Skill.InternalName ?? "").Contains("desecrate", StringComparison.OrdinalIgnoreCase))
            {
                int desecrateCost = entry.Skill.Cost;
                if (NearestCorpse.HasValue || HpPercent < 0.70f || ManaPercent < 0.50f ||
                    (desecrateCost > 0 && _curMana < desecrateCost * 3) ||
                    (IsChanneling && ManaPercent < 0.65f))
                    return false;
            }

            // Summon recast — skip if enough minions deployed nearby, and never interrupt
            // an active channel (e.g. Cyclone) or heavy combat with a non-instant summon cast.
            if (entry.SummonRecast && entry.Skill != null)
            {
                if (!SafeSkillHelper.IsInstant(entry.Skill) &&
                    (IsChanneling || (InCombat && (NearbyMonsterCount >= 4 || HpPercent < 0.85f))))
                    return false;
                if (!ShouldResummon(entry.Skill, entry.Role, settings))
                    return false;
            }

            return true;
        }

        private Vector2? GetSkillTargetGrid(GameController gc, SkillBarEntry entry)
        {
            return entry.Role switch
            {
                SkillRole.Enemy => BestTarget?.GridPosNum,
                SkillRole.Corpse => NearestCorpse,
                SkillRole.Self => null,
                _ => null
            };
        }

        private static bool IsMovementChannel(SkillBarEntry? entry)
        {
            if (entry == null || !entry.IsChannel || entry.Role != SkillRole.Enemy)
                return false;
            var internalName = entry.Skill?.InternalName ?? "";
            var name = entry.Skill?.Name ?? "";
            return internalName.Contains("cyclone", StringComparison.OrdinalIgnoreCase)
                || name.Contains("cyclone", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Compute cursor screen position for movement-channel skills (Cyclone / Cyclone of Tumult).
        /// Orbits smoothly around the pack at the outer edge of Cyclone AoE instead of standing
        /// dead-center on top of melee monsters, keeping 5 Tumult stages + Overleech active while
        /// dodging slams/projectiles and flipping direction when hitting walls.
        /// </summary>
        private Vector2 ComputeCycloneCursorAbsPos(GameController gc, Vector2 anchorGrid)
        {
            var windowRect = gc.Window.GetWindowRectangle();
            if (windowRect.Width < 40f || windowRect.Height < 40f)
                return new Vector2(windowRect.X, windowRect.Y);
            var center = new Vector2(windowRect.Width / 2f, windowRect.Height / 2f);
            var playerGrid = gc.Player.GridPosNum;

            var toAnchor = anchorGrid - playerGrid;
            float dist = toAnchor.Length();
            var now = DateTime.Now;

            // Detect spinning into a wall/obstacle and reverse orbit direction
            if ((now - _lastChannelProgressAt).TotalMilliseconds >= 700)
            {
                if (Vector2.Distance(playerGrid, _lastChannelCheckPos) < 2.5f)
                {
                    _orbitSign = -_orbitSign;
                    _lastOrbitFlipAt = now;
                }
                _lastChannelCheckPos = playerGrid;
                _lastChannelProgressAt = now;
            }
            else if ((now - _lastOrbitFlipAt).TotalSeconds >= 4.0)
            {
                _orbitSign = -_orbitSign;
                _lastOrbitFlipAt = now;
            }

            // Cyclone of Tumult ramps to 5 stages over ~2s.
            // Keep a tight orbit (5..10g) on single targets / Rares / Uniques so melee hits
            // & Mana Leech connect every tick; slightly wider (8..14g) when surrounded by packs.
            bool singleOrBossTarget = NearbyMonsterCount <= 2 ||
                BestTarget?.Rarity is MonsterRarity.Rare or MonsterRarity.Unique;
            double channelAgeSec = (now - _channelStartedAt).TotalSeconds;
            bool ramped = channelAgeSec >= 1.2;
            float desiredMin = singleOrBossTarget ? 5f : (ramped ? 8f : 7f);
            float desiredMax = singleOrBossTarget ? 10f : (ramped ? 14f : 12f);
            if (HpPercent < 0.72f)
            {
                // Slight kite widen on low HP while still staying inside Cyclone hit/leech radius
                desiredMin += 2f;
                desiredMax += 2f;
            }

            var radialDir = dist > 0.5f ? toAnchor / dist : new Vector2(1f, 0f);
            var tangentDir = new Vector2(-radialDir.Y * _orbitSign, radialDir.X * _orbitSign);

            Vector2 steerDir;
            if (dist > 28f)
            {
                // Approaching pack while Cyclone stays held: move directly toward pack
                // with slight curve so we close distance fast while keeping Tumult stages alive.
                steerDir = SafeNormalize(radialDir * 0.94f + tangentDir * 0.20f);
            }
            else if (dist > desiredMax)
            {
                // Spiral smoothly inward toward the pack edge
                steerDir = SafeNormalize(radialDir * 0.85f + tangentDir * 0.45f);
            }
            else if (dist < desiredMin)
            {
                // Too close to pack center — circle outward away from melee overlap
                steerDir = SafeNormalize(-radialDir * 0.65f + tangentDir * 0.75f);
            }
            else
            {
                // Sweet spot: pure circular strafe around pack edge
                steerDir = tangentDir;
            }

            // Check walkability in the chosen direction; flip orbit if blocked by terrain
            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
            var candidateGrid = playerGrid + steerDir * 16f;
            if (pfGrid != null && !Pathfinding.HasLineOfSight(pfGrid, playerGrid, candidateGrid))
            {
                var altTangent = -tangentDir;
                var altDir = dist > desiredMax
                    ? SafeNormalize(radialDir * 0.85f + altTangent * 0.45f)
                    : (dist < desiredMin
                        ? SafeNormalize(-radialDir * 0.65f + altTangent * 0.75f)
                        : altTangent);
                var altGrid = playerGrid + altDir * 16f;
                if (Pathfinding.HasLineOfSight(pfGrid, playerGrid, altGrid))
                {
                    _orbitSign = -_orbitSign;
                    _lastOrbitFlipAt = now;
                    candidateGrid = altGrid;
                }
                else
                {
                    // Narrow hallway — steer along line to pack (or slightly away if on top)
                    candidateGrid = dist > 10f ? anchorGrid : playerGrid - radialDir * 14f;
                }
            }

            var screenPos = Pathfinding.GridToScreen(gc, candidateGrid);
            var dirScreen = screenPos - center;
            float len = dirScreen.Length();
            const float minCycloneCursorPx = 115f;
            float maxCycloneCursorPx = Math.Min(windowRect.Width, windowRect.Height) * 0.34f;
            if (len < 1f)
            {
                dirScreen = new Vector2(minCycloneCursorPx * _orbitSign, 0f);
            }
            else
            {
                float clampedLen = Math.Clamp(len, minCycloneCursorPx, Math.Max(minCycloneCursorPx, maxCycloneCursorPx));
                dirScreen = (dirScreen / len) * clampedLen;
            }

            if (windowRect.Width <= 20 || windowRect.Height <= 20)
                return new Vector2(windowRect.X, windowRect.Y);
            var finalRel = center + dirScreen;
            float absX = Math.Clamp(windowRect.X + finalRel.X, windowRect.X + 10f, windowRect.X + windowRect.Width - 10f);
            float absY = Math.Clamp(windowRect.Y + finalRel.Y, windowRect.Y + 10f, windowRect.Y + windowRect.Height - 10f);
            return new Vector2(absX, absY);
        }

        private void UseSkill(GameController gc, SkillBarEntry entry, Vector2? gridTarget)
        {
            bool acted;

            if (entry.IsChannel)
            {
                // ── Channel skill — hold key down continuously ──
                // For movement-channel skills (Cyclone / Cyclone of Tumult), stop Move-Only (T)
                // completely so T never interrupts the channel and resets ramping stages.
                // Refresh TrackHeldKey every tick while active so the 5s stuck-key watchdog
                // never cancels an active channel mid-fight.
                // Choose the LOCAL pack anchor for Cyclone orbiting — never orbit around a far-away
                // cluster 60g+ offscreen while closer monsters are actively hitting us.
                bool isMoveChannel = IsMovementChannel(entry);
                Vector2? steerAnchor = gridTarget;
                if (isMoveChannel)
                {
                    var playerGrid = gc.Player.GridPosNum;
                    float bestDist = BestTarget != null ? Vector2.Distance(playerGrid, BestTarget.GridPosNum) : float.MaxValue;
                    float clusterDist = DenseClusterCenter != Vector2.Zero ? Vector2.Distance(playerGrid, DenseClusterCenter) : float.MaxValue;
                    float nearestDist = NearestMonsterPos.HasValue ? Vector2.Distance(playerGrid, NearestMonsterPos.Value) : float.MaxValue;

                    if (NearestMonsterPos.HasValue && nearestDist <= 30f && bestDist > 30f)
                        steerAnchor = NearestMonsterPos.Value;
                    else if (NearbyMonsterCount >= 2 && clusterDist <= 34f)
                        steerAnchor = DenseClusterCenter;
                    else if (BestTarget != null && bestDist <= 42f)
                        steerAnchor = BestTarget.GridPosNum;
                    else if (NearestMonsterPos.HasValue && nearestDist <= 55f)
                        steerAnchor = NearestMonsterPos.Value;
                    else if (BestTarget != null)
                        steerAnchor = BestTarget.GridPosNum;
                }

                if (_activeChannel == entry && BotInput.IsHeld(entry.Key))
                {
                    // Keep held-key watchdog alive while actively fighting
                    BotInput.TrackHeldKey(entry.Key);

                    if (steerAnchor.HasValue && BotInput.GameIsForeground && !BotInput.IsCursorLocked)
                    {
                        if (isMoveChannel)
                        {
                            var absPos = ComputeCycloneCursorAbsPos(gc, steerAnchor.Value);
                            BotInput.SetVirtualCursor(absPos);
                            var anchorDist = Vector2.Distance(gc.Player.GridPosNum, steerAnchor.Value);
                            LastAction = $"cyclone-orbit (dist={anchorDist:F0}g, sign={_orbitSign})";
                        }
                        else
                        {
                            var screenPos = Pathfinding.GridToScreen(gc, steerAnchor.Value);
                            var windowRect = gc.Window.GetWindowRectangle();
                            if (windowRect.Width > 100 && windowRect.Height > 200)
                            {
                                bool offScreen = screenPos.X < 20f || screenPos.X > windowRect.Width - 20f ||
                                                 screenPos.Y < 20f || screenPos.Y > windowRect.Height - 135f;
                                if (offScreen && Profile.Positioning == CombatPositioning.Ranged)
                                    screenPos = NavigationSystem.ClampWalkScreenPoint(screenPos, windowRect.Width, windowRect.Height);
                                if (screenPos.X >= 0 && screenPos.X <= windowRect.Width &&
                                    screenPos.Y >= 0 && screenPos.Y <= windowRect.Height)
                                {
                                    var absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
                                    BotInput.SetVirtualCursor(absPos);
                                }
                            }
                        }
                    }
                    return;
                }

                // Start new channel — STOP continuous movement (T) so it cannot auto-resume
                // and cancel Cyclone. Set cursor BEFORE KeyDown so the first spin frame steers
                // in the right direction.
                if (!BotInput.GameIsForeground) return;
                BotInput.StopMovement();

                if (steerAnchor.HasValue)
                {
                    if (isMoveChannel)
                    {
                        var absPos = ComputeCycloneCursorAbsPos(gc, steerAnchor.Value);
                        BotInput.SetVirtualCursor(absPos);
                    }
                    else
                    {
                        var screenPos = Pathfinding.GridToScreen(gc, steerAnchor.Value);
                        var windowRect = gc.Window.GetWindowRectangle();
                        if (windowRect.Width > 100 && windowRect.Height > 200)
                        {
                            bool offScreen = screenPos.X < 20f || screenPos.X > windowRect.Width - 20f ||
                                             screenPos.Y < 20f || screenPos.Y > windowRect.Height - 135f;
                            if (offScreen && Profile.Positioning == CombatPositioning.Ranged)
                                screenPos = NavigationSystem.ClampWalkScreenPoint(screenPos, windowRect.Width, windowRect.Height);
                            if (screenPos.X >= 0 && screenPos.X <= windowRect.Width &&
                                screenPos.Y >= 0 && screenPos.Y <= windowRect.Height)
                            {
                                var absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
                                BotInput.SetVirtualCursor(absPos);
                            }
                        }
                    }
                }

                if (!BotInput.IsHeld(entry.Key))
                {
                    BotInput.RawKeyDown(entry.Key, "channel-start");
                    BotInput.TrackHeldKey(entry.Key);
                }
                _activeChannel = entry;
                _channelStartedAt = DateTime.Now;
                _channelTargetLostAt = DateTime.MinValue;
                _lastChannelCheckPos = gc.Player.GridPosNum;
                _lastChannelProgressAt = DateTime.Now;
                acted = true;
            }
            else
            {
                // ── Normal skill — press and release ──
                if (gridTarget.HasValue)
                {
                    // Targeted skill — needs cursor, suspends movement
                    var screenPos = Pathfinding.GridToScreen(gc, gridTarget.Value);
                    var windowRect = gc.Window.GetWindowRectangle();
                    bool offScreen = screenPos.X < 20f || screenPos.X > windowRect.Width - 20f ||
                                     screenPos.Y < 20f || screenPos.Y > windowRect.Height - 135f;
                    if (offScreen)
                    {
                        // For Ranged builds (Elemental Hit of the Spectrum, Vaal Burning Arrow, etc.),
                        // clamp aim along the ray from screen center into the safe playable viewport
                        // so bow projectiles still fire accurately toward edge/off-screen targets!
                        if (Profile.Positioning == CombatPositioning.Ranged && entry.Role == SkillRole.Enemy &&
                            windowRect.Width > 100 && windowRect.Height > 200)
                        {
                            screenPos = NavigationSystem.ClampWalkScreenPoint(screenPos, windowRect.Width, windowRect.Height);
                        }
                        else
                        {
                            LastSkillAction = $"{entry.Skill?.Name ?? entry.Key.ToString()}: target off-screen";
                            return;
                        }
                    }
                    // For melee targeted attacks (e.g. Viper Strike of the Mamba), avoid spamming redundant
                    // presses while the previous swing is still mid-animation, and use FastTargetPressKey
                    // (no center-snapping SuspendMovement / slow cursor interpolation) for crisp strike cadence.
                    bool isMeleeTargeted = Profile.Positioning != CombatPositioning.Ranged && entry.Role == SkillRole.Enemy;
                    if (isMeleeTargeted)
                    {
                        var skillId = entry.Skill?.Id ?? 0;
                        if (skillId != 0)
                        {
                            try
                            {
                                var pActor = gc.Player?.GetComponent<Actor>();
                                if (pActor?.CurrentAction?.Skill?.Id == skillId &&
                                    (pActor.AnimationController?.AnimationProgress ?? 1f) < 0.72f)
                                {
                                    return;
                                }
                            }
                            catch { }
                        }
                    }

                    var absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
                    acted = isMeleeTargeted
                        ? BotInput.FastTargetPressKey(absPos, entry.Key)
                        : BotInput.CursorPressKey(absPos, entry.Key);
                }
                else
                {
                    // Self-cast skill — fires alongside movement without interrupting it
                    acted = BotInput.PressKeyOverlay(entry.Key);
                }

                if (!acted) return;
            }

            _lastSkillUseAt = DateTime.Now;
            entry.LastCastAt = DateTime.Now;
            if (entry.Role == SkillRole.Enemy)
                PrimaryAttackCastCount++;
            var skillName = entry.Skill?.Name ?? entry.Key.ToString();
            var channelTag = entry.IsChannel ? " [HOLD]" : "";
            LastSkillAction = $"{skillName} ({entry.Key}, {entry.Role}){channelTag}";
            LastAction = $"skill: {skillName}{channelTag}";
        }

        /// <summary>
        /// Immediately release any active channeling skill (e.g., before a non-instant dodge or movement evade).
        /// </summary>
        public void ForceReleaseChannel()
        {
            if (_activeChannel == null) return;
            if (BotInput.IsHeld(_activeChannel.Key))
                BotInput.ReleaseKey(_activeChannel.Key);
            _activeChannel = null;
            _channelTargetLostAt = DateTime.MinValue;
        }

        /// <summary>
        /// Release the active channeling skill if conditions are no longer met.
        /// Called at the start of each combat tick.
        /// </summary>
        private void ReleaseChannelIfNeeded(GameController gc, BotSettings.BuildSettings settings)
        {
            if (_activeChannel == null) return;

            // Channel key was released externally (by BotInput.ReleaseAllKeys, another action, etc.)
            if (!BotInput.IsHeld(_activeChannel.Key))
            {
                _activeChannel = null;
                _channelTargetLostAt = DateTime.MinValue;
                return;
            }

            bool shouldRelease = false;
            bool isMoveChannel = IsMovementChannel(_activeChannel);

            // Combat suppressed (e.g. looting)
            if (SuppressTargetedSkills &&
                (_activeChannel.Role == SkillRole.Enemy || _activeChannel.Role == SkillRole.Corpse))
            {
                shouldRelease = true;
            }
            else if (isMoveChannel)
            {
                // Release channel cleanly if PoE stops channeling due to low mana / unusable state
                // so TickPositioning & Navigation aren't locked behind a phantom held key.
                int skillCost = SafeSkillHelper.Cost(_activeChannel.Skill);
                bool heldLongEnough = (DateTime.Now - _channelStartedAt).TotalMilliseconds >= 220;
                bool cantUse = _activeChannel.Skill != null && !SafeSkillHelper.CanBeUsed(_activeChannel.Skill);
                bool outOfMana = skillCost > 0 && _curMana < skillCost;
                if (heldLongEnough && (cantUse || outOfMana))
                {
                    shouldRelease = true;
                    _channelManaPausedUntil = DateTime.Now.AddMilliseconds(450);
                    var sName = _activeChannel.Skill?.Name ?? _activeChannel.Key.ToString();
                    LastSkillAction = $"{sName}: released (mana={_curMana}/{skillCost}, canUse={!cantUse})";
                }
                // Detect phantom held channel: if PoE interrupted Cyclone (stun, freeze, Frostblink,
                // Leap Slam, click, focus blip, etc.) OR the OS key state dropped while we think R
                // is held, release R immediately so the next tick cleanly re-presses R and spins!
                // NOTE: ActorSkill.IsChanneling is a static gem flag (always true for Cyclone) —
                // check Actor.Animation & Actor.CurrentAction.Skill.Id instead!
                else if (heldLongEnough && InCombat)
                {
                    bool osKeyDropped = !BotInput.BackgroundMode && BotInput.IsRealForeground &&
                        !BotInput.IsOsKeyDown(_activeChannel.Key);
                    bool gameIdle = false;
                    try
                    {
                        var pActor = gc.Player?.GetComponent<Actor>();
                        if (pActor != null)
                        {
                            var animStr = pActor.Animation.ToString();
                            var curActionSkillId = pActor.CurrentAction?.Skill?.Id ?? 0;
                            var channelSkillId = _activeChannel.Skill?.Id ?? 0;
                            bool actionMatchesChannel = channelSkillId != 0 && curActionSkillId == channelSkillId;
                            bool isIdleAnim = animStr.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
                                              animStr.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                                              pActor.CurrentAction == null;
                            gameIdle = isIdleAnim && !actionMatchesChannel;
                        }
                    }
                    catch { }

                    if (osKeyDropped)
                    {
                        shouldRelease = true;
                        _channelIdleSince = DateTime.MinValue;
                        var sName = _activeChannel.Skill?.Name ?? _activeChannel.Key.ToString();
                        LastSkillAction = $"{sName}: restarted (OS key dropped)";
                    }
                    else if (gameIdle)
                    {
                        if (_channelIdleSince == DateTime.MinValue)
                            _channelIdleSince = DateTime.Now;
                        else if ((DateTime.Now - _channelIdleSince).TotalMilliseconds >= 180)
                        {
                            shouldRelease = true;
                            _channelIdleSince = DateTime.MinValue;
                            var sName = _activeChannel.Skill?.Name ?? _activeChannel.Key.ToString();
                            LastSkillAction = $"{sName}: restarted (character Idle in pack)";
                        }
                    }
                    else
                    {
                        _channelIdleSince = DateTime.MinValue;
                    }
                }
                else
                {
                    _channelIdleSince = DateTime.MinValue;
                }

                // Cyclone of Tumult: keep 5 ramping stages alive across brief target gaps,
                // but drop channel if pack is dead, across an unwalkable wall/ditch, or out of range
                // so A* Navigation + Leap Slam/Frostblink can close distance fast instead of wall-spinning.
                if (!shouldRelease && (BestTarget == null || !InCombat))
                {
                    _channelNoWalkableSince = DateTime.MinValue;
                    if (_channelTargetLostAt == DateTime.MinValue)
                        _channelTargetLostAt = DateTime.Now;
                    else if ((DateTime.Now - _channelTargetLostAt).TotalMilliseconds >= CycloneTargetLostGraceMs)
                        shouldRelease = true;
                }
                else if (!shouldRelease)
                {
                    _channelTargetLostAt = DateTime.MinValue;
                    if (!HasWalkableThreat)
                    {
                        if (_channelNoWalkableSince == DateTime.MinValue)
                            _channelNoWalkableSince = DateTime.Now;
                        else if ((DateTime.Now - _channelNoWalkableSince).TotalMilliseconds >= 700)
                        {
                            shouldRelease = true;
                            _channelNoWalkableSince = DateTime.MinValue;
                        }
                    }
                    else
                    {
                        _channelNoWalkableSince = DateTime.MinValue;
                        if (NearestWalkableThreatDist > CycloneDisengageRange)
                            shouldRelease = true;
                        else if (BossRushMode &&
                                 BestTarget?.Rarity != MonsterRarity.Unique &&
                                 BestTarget?.Rarity != MonsterRarity.Rare &&
                                 HpPercent >= 0.90f &&
                                 (NearbyMonsterCount <= 2 || NearestWalkableThreatDist > 26f))
                            shouldRelease = true;
                    }
                }
            }
            else
            {
                // No more targets or target lost LOS (don't keep shooting into walls)
                if (_activeChannel.Role == SkillRole.Enemy && (BestTarget == null || !InCombat || !BestTargetHasLOS))
                    shouldRelease = true;

                // CRITICAL: Detect phantom held attack (e.g. Elemental Hit R with isChannel=true):
                // If PoE interrupted the held key (stun, freeze, Frostblink Q, micro-lag, or OOM) so the
                // character is standing Idle in a pack while AutoExile still thinks R is held, IMMEDIATELY
                // release R so the next tick re-presses R (or walks/blinks) instead of freezing and dying!
                bool heldLongEnough = (DateTime.Now - _channelStartedAt).TotalMilliseconds >= 180;
                if (!shouldRelease && heldLongEnough)
                {
                    int skillCost = SafeSkillHelper.Cost(_activeChannel.Skill);
                    bool cantUse = _activeChannel.Skill != null && !SafeSkillHelper.CanBeUsed(_activeChannel.Skill);
                    bool outOfMana = skillCost > 0 && _curMana < skillCost;
                    bool osKeyDropped = !BotInput.BackgroundMode && BotInput.IsRealForeground &&
                        !BotInput.IsOsKeyDown(_activeChannel.Key);

                    if (osKeyDropped || cantUse || outOfMana)
                    {
                        shouldRelease = true;
                        _channelIdleSince = DateTime.MinValue;
                    }
                    else if (InCombat)
                    {
                        bool gameIdle = false;
                        try
                        {
                            var pActor = gc.Player?.GetComponent<Actor>();
                            if (pActor != null)
                            {
                                var animStr = pActor.Animation.ToString();
                                var curActionSkillId = pActor.CurrentAction?.Skill?.Id ?? 0;
                                var channelSkillId = _activeChannel.Skill?.Id ?? 0;
                                bool actionMatchesChannel = channelSkillId != 0 && curActionSkillId == channelSkillId;
                                bool isIdleAnim = animStr.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
                                                  animStr.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                                                  pActor.CurrentAction == null;
                                gameIdle = isIdleAnim && !actionMatchesChannel;
                            }
                        }
                        catch { }

                        if (gameIdle)
                        {
                            if (_channelIdleSince == DateTime.MinValue)
                                _channelIdleSince = DateTime.Now;
                            else if ((DateTime.Now - _channelIdleSince).TotalMilliseconds >= 140)
                            {
                                shouldRelease = true;
                                _channelIdleSince = DateTime.MinValue;
                                var sName = _activeChannel.Skill?.Name ?? _activeChannel.Key.ToString();
                                LastSkillAction = $"{sName}: restarted (character Idle in combat)";
                            }
                        }
                        else
                        {
                            _channelIdleSince = DateTime.MinValue;
                        }
                    }
                }

                // Conditions no longer met (target died, moved out of range, etc.)
                if (!shouldRelease && !CheckSkillConditions(gc, _activeChannel, settings))
                    shouldRelease = true;
            }

            if (shouldRelease)
            {
                BotInput.ReleaseKey(_activeChannel.Key);
                var name = _activeChannel.Skill?.Name ?? _activeChannel.Key.ToString();
                LastAction = $"released channel: {name}";
                _activeChannel = null;
                _channelTargetLostAt = DateTime.MinValue;
            }
        }

        // ═══════════════════════════════════════════════════
        // Buff / debuff checking
        // ═══════════════════════════════════════════════════

        /// <summary>
        /// Check if the player has a buff matching the skill.
        /// Uses configured BuffDebuffName if set, otherwise falls back to skill internal name.
        /// </summary>
        private bool HasBuff(GameController gc, ActorSkill? skill, string configuredName = "")
        {
            var searchName = !string.IsNullOrEmpty(configuredName) ? configuredName : skill?.InternalName;
            if (string.IsNullOrEmpty(searchName)) return false;

            return EntityHasBuff(gc.Player, searchName);
        }

        /// <summary>
        /// Check if a target entity has a debuff matching the search name.
        /// Returns true if any buff on the entity contains the search string.
        /// </summary>
        private bool HasDebuffOnTarget(Entity? target, string searchName)
        {
            if (target == null || string.IsNullOrEmpty(searchName)) return false;
            return EntityHasBuff(target, searchName);
        }

        /// <summary>
        /// Check if any buff on the entity matches the search name (substring, case-insensitive).
        /// </summary>
        private static bool EntityHasBuff(Entity entity, string searchName)
        {
            try
            {
                var buffs = entity.Buffs;
                if (buffs == null) return false;

                foreach (var buff in buffs)
                {
                    if (buff.Name == null) continue;
                    if (buff.Name.Contains(searchName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }

            return false;
        }

        // ═══════════════════════════════════════════════════
        // Summon checking
        // ═══════════════════════════════════════════════════

        private bool ShouldResummon(ActorSkill skill, SkillRole role, BotSettings.BuildSettings settings)
        {
            try
            {
                var deployed = skill.DeployedObjects;
                if (deployed == null) return true;

                var expected = settings.SummonExpectedCount.Value;

                // Below count — always resummon
                if (deployed.Count < expected)
                    return true;

                // At cap — for targeted summons (totems/ballistae), check if ALL
                // are near the combat target. If any are out of range, recast to
                // place fresh totems on top of the current target.
                if (role == SkillRole.Enemy)
                {
                    var referencePos = BestTarget?.GridPosNum ?? PackCenter;
                    float effectiveRange = settings.CombatRange.Value;
                    foreach (var d in deployed)
                    {
                        try
                        {
                            if (d.Entity != null &&
                                Vector2.Distance(d.Entity.GridPosNum, referencePos) > effectiveRange)
                                return true; // at least one totem is out of range — recast
                        }
                        catch { }
                    }
                    return false; // all totems are in range
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        // ═══════════════════════════════════════════════════
        // Flask management
        // ═══════════════════════════════════════════════════

        private void RefreshEquippedFlaskKinds(GameController gc)
        {
            if ((DateTime.Now - _lastFlaskScanAt).TotalSeconds < 2.0) return;
            _lastFlaskScanAt = DateTime.Now;
            try
            {
                var inventories = gc.IngameState?.ServerData?.PlayerInventories;
                if (inventories == null) return;
                for (int i = 0; i < 5; i++) _flaskKinds[i] = EquippedFlaskKind.Unknown;
                foreach (var holder in inventories)
                {
                    var inv = holder?.Inventory;
                    if (inv == null || inv.InventSlot != ExileCore.Shared.Enums.InventorySlotE.Flask1) continue;
                    foreach (var slot in inv.InventorySlotItems)
                    {
                        int idx = slot.PosX;
                        if (idx < 0 || idx >= 5) continue;
                        var path = slot.Item?.Path ?? "";
                        if (path.Contains("FlaskLife", StringComparison.OrdinalIgnoreCase))
                            _flaskKinds[idx] = EquippedFlaskKind.Life;
                        else if (path.Contains("FlaskMana", StringComparison.OrdinalIgnoreCase))
                            _flaskKinds[idx] = EquippedFlaskKind.Mana;
                        else if (path.Contains("FlaskHybrid", StringComparison.OrdinalIgnoreCase))
                            _flaskKinds[idx] = EquippedFlaskKind.Hybrid;
                        else if (path.Length > 0)
                            _flaskKinds[idx] = EquippedFlaskKind.Utility;
                    }
                    break;
                }
            }
            catch { }
        }

        internal void TickFlasks(GameController gc, BotSettings.BuildSettings settings, bool emergencyOnly = false, bool forceUtility = false)
        {
            if (!settings.FlasksEnabled.Value) return;
            if ((DateTime.Now - _lastFlaskUseAt).TotalMilliseconds < MinFlaskIntervalMs) return;

            // Never break PoE portal re-entry grace_period invulnerability by drinking a flask
            var graceBuffs = gc.Player?.Buffs;
            if (graceBuffs != null)
            {
                foreach (var b in graceBuffs)
                {
                    if (b?.Name != null && b.Name.Contains("grace_period", StringComparison.OrdinalIgnoreCase))
                        return;
                }
            }

            // Always read live vitals here so standalone callers (ExitMap, UI phases, BotCore
            // emergency guard) never act on stale HP/Mana values.
            ReadVitals(gc);
            RefreshEquippedFlaskKinds(gc);
            var now = DateTime.Now;

            // Master Surgeon / Petrified Blood awareness:
            // Read active life flask buff remaining timer so we keep continuous uptime (healing both HP
            // above Petrified Blood's 50% cap AND ES via The Sorrow of the Divine) WITHOUT wasting charges
            // by re-drinking a non-instant life flask while it still has >0.70s remaining.
            bool inCombatArea = gc.Area?.CurrentArea != null && !gc.Area.CurrentArea.IsHideout && !gc.Area.CurrentArea.IsTown;
            bool isPlayerMoving = gc.Player?.GetComponent<Actor>()?.isMoving == true;
            float lifeFlaskRemaining = GetActiveLifeFlaskRemainingSeconds(gc, out bool hasNotRemovedWhenFull);
            if (hasNotRemovedWhenFull)
                _seenMasterSurgeon = true;
            bool hasPetrifiedBlood = gc.Player != null && EntityHasBuff(gc.Player, "petrified_blood");
            bool isMasterSurgeonMode = hasPetrifiedBlood || hasNotRemovedWhenFull || _seenMasterSurgeon;
            bool lifeFlaskAlreadyActive = isMasterSurgeonMode && lifeFlaskRemaining > 0.90f;

            // Life flask — uses ForcePressKeyOverlay so in-flight clicks/dashes/skills NEVER block
            // emergency healing on T16 maps. Respects dedicated Life Flask settings (normal & emergency
            // thresholds/cooldowns, proactive trigger on Ground Degen or Bleed/Corrupted Blood).
            // Prefer pure Life flasks first; only use a Hybrid flask for healing at emergency HP or if
            // no pure Life flask has charges, keeping Hybrid charges reserved for mana.
            float emergencyHp = settings.LifeFlaskEmergencyHpThreshold.Value;
            bool needLifeForHp = HpPercent > 0f && HpPercent < settings.LifeFlaskHpThreshold.Value;
            bool needLifeForDegen = settings.LifeFlaskOnGroundDegen.Value &&
                                    Threats?.IsStandingInGroundDegen == true &&
                                    HpPercent > 0f && HpPercent < 0.92f;
            bool needLifeForBleed = settings.LifeFlaskOnBleed.Value &&
                                    Threats?.HasBleedOrCorruptedBlood == true &&
                                    HpPercent > 0f && HpPercent < 0.95f;
            bool needFreezeCure = Threats?.IsFrozen == true;
            bool needIgniteCure = Threats?.IsIgnited == true && HpPercent > 0f && HpPercent < 0.90f;
            bool needLifeForSustain = isMasterSurgeonMode && inCombatArea && lifeFlaskRemaining <= 0.90f &&
                                      (InCombat || isPlayerMoving || HpPercent < 0.98f || EsPercent < 0.90f ||
                                       Threats?.IsIgnited == true || Threats?.IsStandingInGroundDegen == true ||
                                       Threats?.HasBleedOrCorruptedBlood == true);

            // While Master Surgeon life flask is already active (>0.70s left), avoid wasting charges by
            // re-pressing it unless truly critical (<40% HP as safety net for instant flask/desync) or frozen.
            bool skipActiveLifeFlaskRefresh = lifeFlaskAlreadyActive && HpPercent >= 0.40f && !needFreezeCure;

            // Instant freeze-shatter: if frozen (e.g. Strongbox "Freezes you when activated"),
            // immediately fire an emergency Utility or Life flask bypassing input locks so Q/W can fire!
            if (needFreezeCure || (needIgniteCure && HpPercent < 0.78f))
            {
                for (int i = 0; i < 5; i++)
                {
                    if (_flaskKinds[i] == EquippedFlaskKind.Mana) continue;
                    bool isLifeSlot = _flaskKinds[i] == EquippedFlaskKind.Life ||
                                      (i == (settings.LifeFlaskSlot.Value - 1) && _flaskKinds[i] != EquippedFlaskKind.Hybrid);
                    if (isLifeSlot && skipActiveLifeFlaskRefresh) continue;
                    if (!FlaskHasCharges(gc, i)) continue;
                    if ((now - _lastFlaskPress[i]).TotalMilliseconds < 450) continue;
                    TryFlask(i, emergency: true);
                    break;
                }
            }

            if ((needLifeForSustain || needLifeForHp || needLifeForDegen || needLifeForBleed || needFreezeCure || needIgniteCure) &&
                !skipActiveLifeFlaskRefresh)
            {
                bool isEmergencyHp = (HpPercent < emergencyHp && lifeFlaskRemaining <= 0f) || needFreezeCure ||
                                     (needIgniteCure && HpPercent < 0.75f && !lifeFlaskAlreadyActive);
                int perFlaskCdMs = lifeFlaskAlreadyActive
                    ? Math.Max(900, settings.LifeFlaskCooldownMs.Value)
                    : (isEmergencyHp ? settings.LifeFlaskEmergencyCooldownMs.Value : settings.LifeFlaskCooldownMs.Value);
                int bestIdx = -1;
                double bestScore = double.MinValue;
                bool allowHybridForLife = isEmergencyHp;
                for (int pass = 0; pass < 2 && bestIdx < 0; pass++)
                {
                    if (pass == 1 && !allowHybridForLife)
                    {
                        // Only fall back to Hybrid on pass 1 if NO pure Life flask has charges
                        bool anyPureLifeCharged = false;
                        for (int j = 0; j < 5; j++)
                        {
                            bool pureLife = _flaskKinds[j] == EquippedFlaskKind.Life ||
                                (j == (settings.LifeFlaskSlot.Value - 1) && _flaskKinds[j] != EquippedFlaskKind.Hybrid);
                            if (pureLife && FlaskHasCharges(gc, j)) { anyPureLifeCharged = true; break; }
                        }
                        if (anyPureLifeCharged) break;
                    }

                    for (int i = 0; i < 5; i++)
                    {
                        bool isPureLife = _flaskKinds[i] == EquippedFlaskKind.Life
                            || (i == (settings.LifeFlaskSlot.Value - 1) && _flaskKinds[i] != EquippedFlaskKind.Hybrid);
                        bool isHybrid = _flaskKinds[i] == EquippedFlaskKind.Hybrid;
                        if (pass == 0 ? !isPureLife : !isHybrid) continue;
                        if (!FlaskHasCharges(gc, i)) continue;
                        var elapsed = (now - _lastFlaskPress[i]).TotalMilliseconds;
                        if (elapsed < perFlaskCdMs) continue;
                        if (elapsed > bestScore)
                        {
                            bestScore = elapsed;
                            bestIdx = i;
                        }
                    }
                }
                if (bestIdx >= 0)
                {
                    TryFlask(bestIdx, emergency: true);
                    return;
                }
            }

            // Mana flask — rotate across ALL equipped Mana/Hybrid flasks with usable charges.
            // Also trigger proactively (even out of combat!) whenever unreserved mana drops below
            // 2x main skill cost (e.g. <70 mana for 35-cost Elemental Hit on 115 unreserved mana)
            // so the character NEVER runs dry at 12 mana unable to shoot or Frostblink!
            bool channelNeedsMana = false;
            int maxAttackCost = 0;
            foreach (var s in _skillBar)
            {
                if (s.Skill == null) continue;
                int cost = SafeSkillHelper.Cost(s.Skill);
                bool isMainRangedOrAttack = (s.Role == SkillRole.Enemy && cost >= 15) || IsMovementChannel(s);
                if (!isMainRangedOrAttack) continue;
                if (cost > maxAttackCost) maxAttackCost = cost;
                if ((InCombat && !SafeSkillHelper.CanBeUsed(s.Skill)) || (cost > 0 && _curMana < cost * 2))
                {
                    channelNeedsMana = true;
                    break;
                }
            }
            bool criticallyLowMana = maxAttackCost > 0 && _curMana < maxAttackCost + 10;
            if (ManaPercent < settings.ManaFlaskManaThreshold.Value || channelNeedsMana)
            {
                int manaPerFlaskCdMs = criticallyLowMana ? 550 : 900;
                int bestIdx = -1;
                double bestScore = double.MinValue;
                for (int i = 0; i < 5; i++)
                {
                    bool isMana = _flaskKinds[i] is EquippedFlaskKind.Mana or EquippedFlaskKind.Hybrid
                        || i == (settings.ManaFlaskSlot.Value - 1);
                    if (!isMana) continue;
                    if (!FlaskHasCharges(gc, i)) continue;
                    var elapsed = (now - _lastFlaskPress[i]).TotalMilliseconds;
                    if (elapsed < manaPerFlaskCdMs) continue;
                    if (elapsed > bestScore)
                    {
                        bestScore = elapsed;
                        bestIdx = i;
                    }
                }
                if (bestIdx >= 0)
                {
                    TryFlask(bestIdx, emergency: true);
                    return;
                }
            }

            if (emergencyOnly || (!forceUtility && !settings.AutoUseUtilityFlasks.Value) || !BotInput.CanAct) return;

            // Utility flasks (Quicksilver / Silver / Jade / Diamond): keep active both in combat
            // AND while actively running across a map (never in Hideout/Town or while standing idle).
            if (forceUtility || (inCombatArea && !BossInvulnerable &&
                ((InCombat && BestTarget?.IsTargetable == true) || isPlayerMoving)))
            {
                for (int i = 0; i < 5; i++)
                {
                    if (i == (settings.LifeFlaskSlot.Value - 1) || i == (settings.ManaFlaskSlot.Value - 1))
                        continue;
                    if (_flaskKinds[i] is EquippedFlaskKind.Life or EquippedFlaskKind.Mana or EquippedFlaskKind.Hybrid)
                        continue;
                    if (!FlaskHasCharges(gc, i)) continue;

                    var elapsed = (now - _lastFlaskPress[i]).TotalMilliseconds;
                    if (elapsed > settings.UtilityFlaskIntervalMs.Value)
                    {
                        TryFlask(i, emergency: false);
                        return;
                    }
                }
            }
        }

        private static bool FlaskHasCharges(GameController gc, int slotIndex)
        {
            try
            {
                var inventories = gc.IngameState?.ServerData?.PlayerInventories;
                if (inventories == null) return true;
                foreach (var holder in inventories)
                {
                    var inv = holder?.Inventory;
                    if (inv == null || inv.InventSlot != ExileCore.Shared.Enums.InventorySlotE.Flask1) continue;
                    foreach (var slot in inv.InventorySlotItems)
                    {
                        if (slot.PosX != slotIndex) continue;
                        var charges = slot.Item?.GetComponent<Charges>();
                        if (charges == null) return true;
                        return charges.NumCharges >= Math.Max(1, charges.ChargesPerUse);
                    }
                    return false;
                }
            }
            catch { }
            return true;
        }

        /// <summary>
        /// Returns remaining duration in seconds of the active life flask buff, or -1 if none is active.
        /// Sets <paramref name="notRemovedWhenFull"/> when Master Surgeon's
        /// flask_effect_life_not_removed_when_full buff is active.
        /// </summary>
        private static float GetActiveLifeFlaskRemainingSeconds(GameController gc, out bool notRemovedWhenFull)
        {
            notRemovedWhenFull = false;
            float maxTimer = -1f;
            try
            {
                var buffs = gc.Player?.Buffs;
                if (buffs == null) return -1f;
                foreach (var b in buffs)
                {
                    var name = b?.Name;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!name.Contains("flask_effect_life", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Contains("not_removed_when_full", StringComparison.OrdinalIgnoreCase))
                        notRemovedWhenFull = true;
                    float t = b!.Timer;
                    if (float.IsNaN(t) || float.IsInfinity(t)) t = 0f;
                    if (t > maxTimer) maxTimer = t;
                }
            }
            catch { }
            return maxTimer;
        }

        private void TryFlask(int index, bool emergency = false)
        {
            if (index < 0 || index >= 5) return;
            // Flasks fire alongside movement — never interrupt continuous movement or Cyclone
            bool sent = emergency
                ? BotInput.ForcePressKeyOverlay(FlaskKeys[index])
                : BotInput.PressKeyOverlay(FlaskKeys[index]);
            if (!sent) return;

            _lastFlaskPress[index] = DateTime.Now;
            _lastFlaskUseAt = DateTime.Now;
        }

        // ═══════════════════════════════════════════════════
        // Positioning — uses cursor + move key, never clicks
        // ═══════════════════════════════════════════════════

        private void TickPositioning(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Build;

            // Never press Move-Only (T) while channeling (e.g. Cyclone of Tumult) —
            // Cyclone moves via cursor steering and pressing T cancels the channel!
            if (IsChanneling) return;

            if (BestTarget == null || NearbyMonsterCount == 0) return;

            bool hasMoveChannel = false;
            foreach (var s in _skillBar)
            {
                if (IsMovementChannel(s)) { hasMoveChannel = true; break; }
            }

            // If no walkable monsters exist, handle gap-only combat
            if (_walkableMonsterWeighted.Count == 0)
            {
                if (hasMoveChannel && BestTarget != null)
                {
                    // Melee Cyclone cannot "attack across gap" — pathfind around terrain to engage.
                    var closeTarget = NearestMonsterPos ?? BestTarget.GridPosNum;
                    WantsToMove = true;
                    MoveTargetGrid = closeTarget;
                    MoveTarget = ToWorld(closeTarget);
                    LastAction = $"melee: closing gap to ({closeTarget.X:F0},{closeTarget.Y:F0})";
                    return;
                }
                if (BestTargetHasLOS)
                    LastAction = "attacking across gap";
                else
                    LastAction = "no reachable targets";
                return; // skills fire via TickSkills, no movement needed
            }

            var playerGrid = gc.Player.GridPosNum;
            var aggTarget = DenseClusterCenter;
            float dist = Vector2.Distance(playerGrid, aggTarget);
            if (NearestMonsterPos.HasValue)
            {
                float nearestDist = Vector2.Distance(playerGrid, NearestMonsterPos.Value);
                if (nearestDist < 48f && dist > 55f)
                {
                    aggTarget = NearestMonsterPos.Value;
                    dist = nearestDist;
                }
            }
            float fightRange = settings.FightRange.Value;

            Vector2? desiredGridPos = null;

            switch (Profile.Positioning)
            {
                case CombatPositioning.Aggressive:
                    // Aggressive: expose local pack/cluster target for mode to A* pathfind to.
                    // Only use cursor-walk for very short range (already nearly on top of cluster).
                    if (dist > 15f)
                    {
                        // Far away — signal the mode to pathfind there, don't cursor-walk
                        WantsToMove = true;
                        MoveTargetGrid = aggTarget;
                        MoveTarget = ToWorld(aggTarget);
                        LastAction = $"aggressive: pathfind to density @ ({aggTarget.X:F0},{aggTarget.Y:F0}) dist={dist:F0}";
                        return;
                    }
                    if (dist > 3f)
                        desiredGridPos = aggTarget;
                    break;

                case CombatPositioning.Melee:
                    // Walk toward pack until within fight range
                    if (dist > fightRange)
                        desiredGridPos = DenseClusterCenter;
                    break;

                case CombatPositioning.Ranged:
                    // Run-and-Gun Ranged Kiting (Elemental Hit of the Spectrum):
                    // Never backpedal from 1-2 harmless white trash mobs at full HP — stand & one-shot them in 0.15s
                    // Glass-cannon Ranged distance discipline (3.30 spec): never ignore Normal/Magic mobs
                    // in close range and proactively kite before fast packs breach melee range.
                    {
                        float idealRange = Math.Clamp(fightRange, 42f, 75f);
                        bool bossClose = BestTarget != null && BestTarget.Rarity == MonsterRarity.Unique &&
                            Vector2.Distance(playerGrid, BestTarget.GridPosNum) < 48f;
                        float retreatTrigger = bossClose
                            ? 48f
                            : ((NearbyMonsterCount >= 4 || EffectiveHpPercent < 0.85f) ? 42f : 36f);
                        float approachTrigger = idealRange * 1.15f;
                        var bestPos = BestTarget != null ? BestTarget.GridPosNum : DenseClusterCenter;
                        float distToBest = Vector2.Distance(playerGrid, bestPos);
                        float nearestDist = NearestMonsterPos.HasValue
                            ? Vector2.Distance(playerGrid, NearestMonsterPos.Value)
                            : distToBest;

                        if (nearestDist < retreatTrigger)
                        {
                            // Compute repulsion vector away from ALL nearby monsters (avoids backing into another pack)
                            Vector2 awaySum = Vector2.Zero;
                            foreach (var mPos in _nearbyMonsterPositions)
                            {
                                float md = Vector2.Distance(playerGrid, mPos);
                                if (md > idealRange * 0.9f || md < 0.1f) continue;
                                var diff = playerGrid - mPos;
                                awaySum += (diff / md) * (1f / MathF.Max(4f, md));
                            }
                            if (awaySum.LengthSquared() < 0.0001f)
                                awaySum = playerGrid - (NearestMonsterPos ?? bestPos);
                            var awayDir = SafeNormalize(awaySum);

                            var pfKite = gc.IngameState?.Data?.RawFramePathfindingData;
                            var tgtKite = gc.IngameState?.Data?.RawTerrainTargetingData;
                            float stepDist = Math.Clamp(retreatTrigger - nearestDist + 20f, 26f, 38f);
                            Vector2? bestRetreatPos = FindBestRangedKiteSpot(
                                pfKite, tgtKite, playerGrid, awayDir, bestPos, stepDist, Profile.LeashAnchor, Profile.LeashRadius);

                            if (bestRetreatPos.HasValue)
                            {
                                // Reserve instant Frostblink (Q) for melee emergencies (< 34g,
                                // or < 40g when swarmed/low HP) so fast chargers (Brutes/Rhoa) can't close to 7g!
                                // If instant blink is on cooldown and a hostile is close (< 28g),
                                // fall back to any ready secondary MovementSkill (e.g. Dash / Flame Dash / Blink Arrow).
                                bool shouldBlinkEscape = nearestDist < MathF.Min(34f, idealRange * 0.55f)
                                    || (nearestDist < 40f && (NearbyMonsterCount >= 4 || EffectiveHpPercent < 0.82f));
                                if (shouldBlinkEscape &&
                                    (DateTime.Now - _lastKiteBlinkAt).TotalMilliseconds >= KiteDashCooldownMs &&
                                    MovementSkills.Count > 0)
                                {
                                    MovementSkillInfo? escapeSkill = null;
                                    foreach (var ms in MovementSkills)
                                    {
                                        if (!SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false)) continue;
                                        if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                                        if (ms.MinCastIntervalMs > 0 && (DateTime.Now - ms.LastUsedAt).TotalMilliseconds < ms.MinCastIntervalMs)
                                            continue;
                                        // STRICTLY instant blink (Q) only — never freeze on non-instant Blink Arrow (W) during combat kite!
                                        if (SafeSkillHelper.IsInstant(ms.ActorSkill))
                                        {
                                            escapeSkill = ms;
                                            break;
                                        }
                                    }
                                    if (escapeSkill != null)
                                    {
                                        var winRect = gc.Window.GetWindowRectangle();
                                        var dashScreen = NavigationSystem.ClampWalkScreenPoint(
                                            Pathfinding.GridToScreen(gc, bestRetreatPos.Value), winRect.Width, winRect.Height);
                                        var dashAbs = new Vector2(winRect.X + dashScreen.X, winRect.Y + dashScreen.Y);
                                        if (BotInput.ForceCursorPressKey(dashAbs, escapeSkill.Key, instantSkill: SafeSkillHelper.IsInstant(escapeSkill.ActorSkill)))
                                        {
                                            _lastKiteBlinkAt = DateTime.Now;
                                            _lastKiteDashAt = DateTime.Now;
                                            escapeSkill.LastUsedAt = DateTime.Now;
                                            WantsToMove = true;
                                            MoveTargetGrid = bestRetreatPos.Value;
                                            MoveTarget = ToWorld(bestRetreatPos.Value);
                                            LastAction = $"ranged: kite-dash {escapeSkill.Key} (nearest={nearestDist:F0}g)";
                                            return;
                                        }
                                    }
                                }

                                WantsToMove = true;
                                MoveTargetGrid = bestRetreatPos.Value;
                                MoveTarget = ToWorld(bestRetreatPos.Value);
                                LastAction = $"ranged: kiting back (nearest={nearestDist:F0}g -> {Vector2.Distance(bestRetreatPos.Value, NearestMonsterPos ?? bestPos):F0}g)";
                                ExecuteMove(gc, bestRetreatPos.Value);
                                return;
                            }
                        }
                        else if (!BestTargetHasLOS)
                        {
                            // Target behind wall — ask mode to A* path toward line of sight
                            WantsToMove = true;
                            MoveTargetGrid = bestPos;
                            MoveTarget = ToWorld(bestPos);
                            LastAction = $"ranged: seeking LOS to ({bestPos.X:F0},{bestPos.Y:F0})";
                            return;
                        }
                        else if (distToBest > approachTrigger)
                        {
                            // Stop at safe firing distance (idealRange * 0.90), never walk onto target
                            var toTarget = SafeNormalize(bestPos - playerGrid);
                            float moveStep = MathF.Min(distToBest - idealRange * 0.90f, 22f);
                            if (moveStep > 4f)
                                desiredGridPos = playerGrid + toTarget * moveStep;
                        }
                        // Else: in ideal safe shooting band [retreatTrigger .. approachTrigger] with LOS — hold ground and fire!
                    }
                    break;
            }

            if (!desiredGridPos.HasValue) return;

            // Enforce leash constraint — clamp desired position to stay within anchor radius
            if (Profile.LeashAnchor.HasValue)
            {
                var anchor = Profile.LeashAnchor.Value;
                var radius = Profile.LeashRadius;
                var distFromAnchor = Vector2.Distance(desiredGridPos.Value, anchor);
                if (distFromAnchor > radius)
                {
                    // Pull position back toward anchor to stay within radius
                    var toDesired = desiredGridPos.Value - anchor;
                    toDesired = SafeNormalize(toDesired);
                    desiredGridPos = anchor + toDesired * radius;
                }
            }

            // Validate the desired position: must be walkable and have targeting LOS to monsters
            var pfGrid2 = gc.IngameState?.Data?.RawFramePathfindingData;
            bool canWalkToDesired = pfGrid2 != null &&
                Pathfinding.HasLineOfSight(pfGrid2, playerGrid, desiredGridPos.Value);

            Vector2? validPos;
            if (canWalkToDesired)
                validPos = ctx.Navigation.FindWalkableWithLOS(gc, desiredGridPos.Value, DenseClusterCenter);
            else
                // Can't walk to desired pos — search near player for a position with targeting LOS
                validPos = ctx.Navigation.FindWalkableWithLOS(gc, playerGrid, DenseClusterCenter, 20);

            if (!validPos.HasValue) return;

            // Final safety: verify straight-line walkability from player to valid position
            if (pfGrid2 != null && !Pathfinding.HasLineOfSight(pfGrid2, playerGrid, validPos.Value))
                return;

            WantsToMove = true;
            MoveTargetGrid = validPos.Value;
            MoveTarget = ToWorld(validPos.Value);
            ExecuteMove(gc, validPos.Value);
        }

        /// <summary>
        /// Move toward a grid position using cursor + move key (same as NavigationSystem).
        /// Never clicks — prevents accidental item/entity interactions.
        /// </summary>
        private void ExecuteMove(GameController gc, Vector2 gridTarget)
        {
            var screenPos = Pathfinding.GridToScreen(gc, gridTarget);
            var windowRect = gc.Window.GetWindowRectangle();
            var center = new Vector2(windowRect.Width / 2f, windowRect.Height / 2f);

            Vector2 absPos;
            if (screenPos.X > 0 && screenPos.X < windowRect.Width &&
                screenPos.Y > 0 && screenPos.Y < windowRect.Height)
            {
                // Push outward if too close to screen center — same guard as NavigationSystem
                var dir = screenPos - center;
                if (dir.Length() < NavigationSystem.MinScreenDist)
                {
                    if (dir.Length() < 1f) return;
                    screenPos = center + Vector2.Normalize(dir) * NavigationSystem.MinScreenDist;
                }
                absPos = new Vector2(windowRect.X + screenPos.X, windowRect.Y + screenPos.Y);
            }
            else
            {
                var dir = new Vector2(screenPos.X, screenPos.Y) - center;
                if (dir.Length() < 1f) return;
                dir = Vector2.Normalize(dir);
                var edgePoint = center + dir * Math.Min(center.X, center.Y) * 0.8f;
                absPos = new Vector2(windowRect.X + edgePoint.X, windowRect.Y + edgePoint.Y);
            }

            var moveKey = PrimaryMoveKey ?? Keys.T;
            // Use continuous movement when available, fall back to pulse for compatibility
            if (BotInput.IsMovementActive && !BotInput.IsMovementSuspended)
                BotInput.UpdateMovementCursor(absPos);
            else
                BotInput.StartMovement(absPos, moveKey);
        }

        // ═══════════════════════════════════════════════════
        // Attack connectivity tracking
        // ═══════════════════════════════════════════════════

        /// <summary>
        /// Track whether attacks are connecting by monitoring BestTarget's HP.
        /// If HP doesn't change for BaseAttackConnectTimeoutSec + ExtraLatencySec, blacklist the entire
        /// cluster of monsters near the target as unreachable.
        /// </summary>
        private Vector2? FindBestRangedKiteSpot(
            int[][]? pfGrid, int[][]? tgtGrid,
            Vector2 playerGrid, Vector2 awayDir, Vector2 targetPos,
            float stepDist, Vector2? leashAnchor, float leashRadius)
        {
            // Unified TacticalSafety evaluator: guarantees kite steps respect walkability, ground hazards,
            // ALL nearby hostile mobs (including ThreatSystem's wider 85g emerging-mob list), and firing LOS.
            var mobList = (Threats != null && Threats.NearbyMobPositions.Count > _nearbyMonsterPositions.Count)
                ? Threats.NearbyMobPositions
                : (IReadOnlyList<Vector2>)_nearbyMonsterPositions;

            var opt = new TacticalSafety.EvalOptions
            {
                PlayerPos = playerGrid,
                PreferredDir = awayDir,
                HazardCenter = NearestMonsterPos ?? targetPos,
                PreferPerpendicular = false,
                FiringTarget = targetPos,
                TargetingGrid = tgtGrid,
                LeashAnchor = leashAnchor,
                LeashRadius = leashRadius,
                MobAvoidanceWeight = 1.25f,
                HazardWeight = 2.6f,
                RequireWalkLos = true,
                MinWalkCell = 2,
                ExtraPenalty = KiteSpotPenalty,
            };

            var spot = TacticalSafety.FindSafestSpot(pfGrid, Threats, mobList, stepDist, in opt);
            if (spot.HasValue)
                return spot;

            // Surrounded / corner fallback: relax walk-LOS and MinWalkCell so the archer NEVER freezes
            // in place at 5g when pinned against rocks/trees by a dense pack!
            var fallbackOpt = new TacticalSafety.EvalOptions
            {
                PlayerPos = playerGrid,
                PreferredDir = awayDir,
                HazardCenter = NearestMonsterPos ?? targetPos,
                PreferPerpendicular = false,
                LeashAnchor = leashAnchor,
                LeashRadius = leashRadius,
                MobAvoidanceWeight = 1.5f,
                HazardWeight = 2.6f,
                RequireWalkLos = false,
                MinWalkCell = 1,
                ExtraPenalty = KiteSpotPenalty,
            };
            return TacticalSafety.FindSafestSpot(pfGrid, Threats, mobList, MathF.Min(stepDist, 18f), in fallbackOpt);
        }

        /// <summary>
        /// Checks whether a small solid league prop (such as an Augury Cauldron, which isn't
        /// marked impassable in RawTerrainTargetingData) lies directly on the projectile segment
        /// between <paramref name="from"/> and <paramref name="to"/>.
        /// </summary>
        private static bool IsCauldronBlockingLineOfFire(GameController gc, Vector2 from, Vector2 to)
        {
            var seg = to - from;
            float segLenSq = seg.LengthSquared();
            if (segLenSq < 100f) return false; // < 10g — too close to be blocked by a cauldron between us

            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                var path = e.Path;
                if (path == null || !path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase))
                    continue;

                var p = e.GridPosNum;
                float t = Vector2.Dot(p - from, seg) / segLenSq;
                if (t <= 0.06f || t >= 0.94f) continue;

                var proj = from + seg * t;
                float perpDist = Vector2.Distance(p, proj);
                if (perpDist <= 9.5f)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Picks a short perpendicular sidestep spot around a Cauldron or small obstacle so a
        /// Ranged build immediately gets a clean projectile angle to <paramref name="targetPos"/>.
        /// </summary>
        private Vector2? FindObstacleStrafeSpot(
            GameController gc, int[][]? pfGrid, int[][]? tgtGrid,
            Vector2 playerGrid, Vector2 targetPos)
        {
            var toTarget = SafeNormalize(targetPos - playerGrid);
            if (toTarget.LengthSquared() < 0.001f) return null;

            float[] baseAngles = { 90f, 65f, 115f, -90f, -65f, -115f };
            float[] stepDists = { 18f, 24f, 14f };

            float curMinMobDist = float.MaxValue;
            foreach (var mPos in _nearbyMonsterPositions)
            {
                float md = Vector2.Distance(playerGrid, mPos);
                if (md < curMinMobDist) curMinMobDist = md;
            }

            Vector2? bestSpot = null;
            float bestScore = float.MinValue;

            foreach (float d in stepDists)
            {
                foreach (float rawDeg in baseAngles)
                {
                    float deg = rawDeg * _strafeSign;
                    float rad = deg * (MathF.PI / 180f);
                    float cos = MathF.Cos(rad);
                    float sin = MathF.Sin(rad);
                    var dir = new Vector2(toTarget.X * cos - toTarget.Y * sin, toTarget.X * sin + toTarget.Y * cos);
                    var cand = playerGrid + dir * d;

                    if (Profile.LeashAnchor.HasValue && Vector2.Distance(cand, Profile.LeashAnchor.Value) > Profile.LeashRadius)
                        continue;

                    if (Threats != null && Threats.IsPointInHazard(cand, 3f))
                        continue;

                    if (pfGrid != null)
                    {
                        int cx = (int)cand.X;
                        int cy = (int)cand.Y;
                        if (cy < 0 || cy >= pfGrid.Length || cx < 0 || cx >= pfGrid[0].Length)
                            continue;
                        if (pfGrid[cy][cx] < 2)
                            continue;
                        if (!Pathfinding.HasLineOfSight(pfGrid, playerGrid, cand))
                            continue;
                    }

                    bool hasLos = tgtGrid == null || Pathfinding.HasTargetingLOS(
                        tgtGrid, (int)cand.X, (int)cand.Y, (int)targetPos.X, (int)targetPos.Y);
                    if (!hasLos) continue;

                    bool stillBlockedByCauldron = IsCauldronBlockingLineOfFire(gc, cand, targetPos);
                    if (stillBlockedByCauldron) continue;

                    float minMobDist = float.MaxValue;
                    foreach (var mPos in _nearbyMonsterPositions)
                    {
                        float md = Vector2.Distance(cand, mPos);
                        if (md < minMobDist) minMobDist = md;
                    }
                    if (minMobDist == float.MaxValue)
                        minMobDist = Vector2.Distance(cand, targetPos);

                    // Never strafe into another monster pack closer than 24g (or closer than current distance)
                    if (minMobDist < 24f && minMobDist < curMinMobDist - 1f)
                        continue;

                    float score = minMobDist * 1.5f - MathF.Abs(MathF.Abs(rawDeg) - 90f) * 0.2f + (d == 18f ? 4f : 0f);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSpot = cand;
                    }
                }
                if (bestSpot.HasValue)
                    break;
            }

            return bestSpot;
        }

        private void TickAttackConnectivity(GameController gc, BotSettings.BuildSettings settings)
        {
            // Clean up focus tracking for dead entities
            if (_targetFocusStart.Count > 0)
            {
                var deadIds = new List<long>();
                foreach (var id in _targetFocusStart.Keys)
                {
                    var ent = gc.EntityListWrapper.OnlyValidEntities.FirstOrDefault(e => e.Id == id);
                    if (ent == null || !ent.IsAlive)
                        deadIds.Add(id);
                }
                foreach (var id in deadIds)
                {
                    _targetFocusStart.Remove(id);
                    _deprioritizedTargets.Remove(id);
                }
            }

            if (BestTarget == null || !InCombat)
            {
                _lastAttackTargetId = 0;
                _lastAttackTargetHp = -1f;
                return;
            }

            var targetId = BestTarget.Id;
            float targetHp;
            try
            {
                var life = BestTarget.GetComponent<Life>();
                if (life == null) return;
                targetHp = life.CurHP + life.CurES;
            }
            catch { return; }

            // ── Focus timeout — deprioritize targets we've been stuck on ──
            if (!_targetFocusStart.ContainsKey(targetId))
                _targetFocusStart[targetId] = DateTime.Now;

            if (!_deprioritizedTargets.Contains(targetId))
            {
                var focusDuration = (DateTime.Now - _targetFocusStart[targetId]).TotalSeconds;
                var focusTimeout = BestTarget.Rarity switch
                {
                    MonsterRarity.Unique => 10.0,
                    MonsterRarity.Rare => 5.0,
                    MonsterRarity.Magic => 3.0,
                    _ => 2.0
                };

                if (focusDuration >= focusTimeout)
                {
                    _deprioritizedTargets.Add(targetId);
                    LastAction = $"Deprioritized {BestTarget.RenderName ?? "?"} ({BestTarget.Rarity}) after {focusDuration:F1}s";
                }
            }

            // ── Attack connectivity — detect zero-damage (unreachable) ──
            // Judge connectivity within realistic engagement distance (wider for Ranged builds so bow/caster
            // characters firing from 40-65g still detect immune/blocked targets).
            var playerGridConn = gc.Player.GridPosNum;
            float distToTarget = Vector2.Distance(playerGridConn, BestTarget.GridPosNum);
            float maxConnDist = Profile.Positioning == CombatPositioning.Ranged
                ? Math.Max(32f, settings.FightRange.Value + 18f)
                : 28f;
            if (distToTarget > maxConnDist)
            {
                _attackConnectivityStart = DateTime.Now;
                _lastAttackTargetId = targetId;
                _lastAttackTargetHp = targetHp;
                return;
            }

            // New target — start tracking
            if (targetId != _lastAttackTargetId)
            {
                _lastAttackTargetId = targetId;
                _lastAttackTargetHp = targetHp;
                _attackConnectivityStart = DateTime.Now;
                return;
            }

            // HP dropped — attacks are connecting, reset connectivity AND focus timeout
            // so tanky Map Bosses actively taking damage are never deprioritized after 10s!
            // Ignore upward HP regen/leech fluctuations so immortal/regenerating mobs don't reset forever.
            if (targetHp < _lastAttackTargetHp - 1f)
            {
                _lastAttackTargetHp = targetHp;
                _attackConnectivityStart = DateTime.Now;
                if (BestTarget.Rarity == MonsterRarity.Unique)
                {
                    _targetFocusStart[targetId] = DateTime.Now;
                    _deprioritizedTargets.Remove(targetId);
                }
                return;
            }
            if (targetHp > _lastAttackTargetHp)
                _lastAttackTargetHp = targetHp;

            // HP hasn't changed — check timeout
            if ((DateTime.Now - _attackConnectivityStart).TotalSeconds < BaseAttackConnectTimeoutSec + ExtraLatencySec)
                return;

            // Never blacklist Unique-rarity monsters as unreachable.
            if (BestTarget.Rarity == MonsterRarity.Unique)
            {
                _attackConnectivityStart = DateTime.Now;
                return;
            }

            // Attacks not connecting while right next to target — blacklist ONLY this single entity
            // (never a 45g cluster, which falsely blinded the bot to entire Covens / packs!).
            _unreachableMonsters.Add(targetId);
            UnreachableClusterCount++;
            LastAction = $"Blacklisted unreachable {BestTarget.RenderName ?? "?"} ({targetId})";

            // Reset tracking so we pick a new target
            _lastAttackTargetId = 0;
            _lastAttackTargetHp = -1f;
        }

        /// <summary>
        /// Blacklist all valid alive monsters near a stuck/unreachable anchor position (excluding map uniques).
        /// Returns how many entities were blacklisted.
        /// </summary>
        public int BlacklistUnreachableNear(GameController gc, Vector2 center, float radius = 45f, bool includeUnique = false)
        {
            int added = 0;
            try
            {
                var monsters = gc.EntityListWrapper.ValidEntitiesByType[EntityType.Monster];
                if (monsters == null) return 0;
                foreach (var m in monsters)
                {
                    if (m == null || !m.IsValid || !m.IsAlive || !m.IsHostile) continue;
                    if (!includeUnique && m.Rarity == MonsterRarity.Unique) continue;
                    if (Vector2.Distance(center, m.GridPosNum) <= radius)
                    {
                        if (_unreachableMonsters.Add(m.Id))
                        {
                            added++;
                            UnreachableClusterCount++;
                        }
                    }
                }
                _lastAttackTargetId = 0;
                _lastAttackTargetHp = -1f;
            }
            catch { }
            return added;
        }

        /// <summary>
        /// Clear the unreachable blacklist. Call on area change — new zone, fresh state.
        /// Some monsters become targetable after encounter mechanics trigger.
        /// </summary>
        public void ClearUnreachable()
        {
            _unreachableMonsters.Clear();
            UnreachableClusterCount = 0;
            _lastAttackTargetId = 0;
            _lastAttackTargetHp = -1f;
            _targetFocusStart.Clear();
            _deprioritizedTargets.Clear();

            // Clear learned dormant ignores (keep ALL pre-seeded ones).
            // New zone may have different dormant entities that are valid.
            _ignoredDormantPaths.Clear();
            _ignoredDormantPaths.Add("Critters/");
            _ignoredDormantPaths.Add("Daemon/");
            _ignoredDormantPaths.Add("Volatile");
            _ignoredDormantPaths.Add("Invisible");
            _ignoredDormantPaths.Add("Archnemesis");
            _ignoredDormantPaths.Add("Proxy");
            _ignoredDormantPaths.Add("Spawner");
            _ignoredDormantPaths.Add("BloodWorm");
            _ignoredDormantPaths.Add("FlaskWorm");
            LearnedDormantIgnoreCount = 0;
        }

        // ═══════════════════════════════════════════════════
        // Helpers
        // ═══════════════════════════════════════════════════

        /// <summary>
        /// Entities that must be killed before nearby monsters can be damaged.
        /// These get massive targeting priority regardless of rarity or distance.
        /// </summary>
        private static bool IsPriorityTarget(Entity entity)
        {
            var path = entity.Metadata;
            if (path == null) return false;

            // "Allies Cannot Die" totems — grants invulnerability to all nearby monsters
            if (path.Contains("CannotDie", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        public static bool IsMonsterInvulnerable(Entity entity) => IsInsideMonolith(entity);

        /// <summary>
        /// During Legion BreakStasis, once a frozen monster's stasis shell is broken its HP drops to 1 (<= 1.5%)
        /// while staying alive & targetable until the stasis timer ends. Skip these so we break new targets.
        /// </summary>
        public static bool IsLegionStasisBroken(Entity entity)
        {
            if (entity == null || !entity.IsValid) return true;
            var p = entity.Path;
            if (string.IsNullOrEmpty(p) || !p.Contains("Legion", StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                var life = entity.GetComponent<Life>();
                if (life != null && life.MaxHP > 10 && (life.CurHP <= 1 || life.HPPercentage <= 0.015f))
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsInsideMonolith(Entity entity)
        {
            try
            {
                var stats = entity.GetComponent<Stats>();
                var dict = stats?.StatDictionary;
                if (dict != null)
                {
                    if (dict.TryGetValue(GameStat.MonsterInsideMonolith, out var mono) && mono > 0)
                        return true;
                    if (dict.TryGetValue(GameStat.CannotBeDamaged, out var invuln) && invuln > 0)
                        return true;
                    if (dict.TryGetValue(GameStat.BaseCannotBeDamaged, out var baseInvuln) && baseInvuln > 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static Vector2 ToWorld(Vector2 gridPos)
        {
            return gridPos * Pathfinding.GridToWorld;
        }

        private static Vector2 SafeNormalize(Vector2 v)
        {
            var len = v.Length();
            return len > 0.001f ? v / len : Vector2.UnitY;
        }

        // ═══════════════════════════════════════════════════
        // Internal types
        // ═══════════════════════════════════════════════════

        private class SkillBarEntry
        {
            public ActorSkill? Skill;  // null if no ActorSkill match found (still fires key)
            public Keys Key;
            public SkillRole Role;
            public int Priority;
            public int AoeRadius;
            public bool CanCrossTerrain;

            // Per-skill conditions
            public SkillTargetFilter TargetFilter;
            public int MinNearbyEnemies;
            public int MaxTargetRange;
            public bool OnlyWhenBuffMissing;
            public bool OnlyOnLowLife;
            public bool SummonRecast;
            public string BuffDebuffName = "";
            public int MinCastIntervalMs;
            public bool RequireTargetable;
            public bool IsChannel;
            public DateTime LastCastAt = DateTime.MinValue;
        }
    }

    /// <summary>
    /// Info about a configured movement skill, exposed to NavigationSystem.
    /// </summary>
    public class MovementSkillInfo
    {
        public Keys Key { get; set; }
        public bool CanCrossTerrain { get; set; }
        public bool IsReady { get; set; }
        public ActorSkill? ActorSkill { get; set; }
        public int MinCastIntervalMs { get; set; }
        public DateTime LastUsedAt { get; set; } = DateTime.MinValue;
    }

    // ═══════════════════════════════════════════════════
    // Enums
    // ═══════════════════════════════════════════════════

    /// <summary>
    /// What a skill slot does. Non-combat roles (PrimaryMovement, MovementSkill) are handled
    /// specially. Combat roles define WHERE the cursor aims — all "when to fire" logic is
    /// handled by per-skill conditions.
    /// </summary>
    public enum SkillRole
    {
        Disabled,           // Skip entirely
        PrimaryMovement,    // Move-only key — used by NavigationSystem and combat positioning
        MovementSkill,      // Dash/blink — used by navigation for gap crossing and speed
        Enemy,              // Aim at best hostile target (attacks, curses, debuffs, warcries)
        Corpse,             // Aim at nearest corpse (offerings, detonate dead)
        Self,               // No cursor needed — self-cast (buffs, guards, vaal, summons)
    }

    public enum SkillTargetFilter
    {
        Any,            // Use on any valid target
        RareOrAbove,    // Only rare, unique monsters
        UniqueOnly,     // Only unique monsters
    }

    public enum CombatPositioning
    {
        Aggressive,     // Walk into densest pack (RF, melee builds that want to be hit)
        Melee,          // Get within fight range of pack (attack skills, close-range casters)
        Ranged,         // Orbit around pack at fight range (ranged, summoner, DoT)
    }

    /// <summary>
    /// Combat behavior profile set by modes. Controls what the combat system does.
    /// </summary>
    public class CombatProfile
    {
        /// <summary>Whether combat is active at all.</summary>
        public bool Enabled { get; set; }

        /// <summary>How to position relative to monsters.</summary>
        public CombatPositioning Positioning { get; set; } = CombatPositioning.Aggressive;

        /// <summary>
        /// Optional leash anchor in grid coordinates. When set, combat positioning
        /// will never move the player beyond LeashRadius of this point.
        /// Used by mechanics like Ultimatum that require staying in a bounded area.
        /// </summary>
        public Vector2? LeashAnchor { get; set; }

        /// <summary>Leash radius in grid units. Only used when LeashAnchor is set.</summary>
        public float LeashRadius { get; set; }

        /// <summary>
        /// Optional defense anchor in grid coordinates. When set, target scoring
        /// heavily favors monsters closer to this point (protect-the-objective priority).
        /// Used by blight sweep to prioritize monsters threatening the pump hub.
        /// </summary>
        public Vector2? DefenseAnchor { get; set; }

        public static CombatProfile Default => new() { Enabled = false };
    }
}
