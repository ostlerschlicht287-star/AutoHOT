using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Per-monster threat tracking state. Exposed publicly for debug rendering.
    /// </summary>
    public class MonsterThreat
    {
        public long EntityId;
        public Entity? Entity;
        public Vector2 GridPos;
        public string AnimationName = "";
        public string SkillName = "";
        public int AnimationStage;
        public float AnimationProgress;
        public float TimeRemainingMs;
        public float AnimationSpeed;
        public Vector2 CastDestination;
        public bool HasCast;
        public bool DodgeSignaled;
        public DateTime CastStartTime;

        // Change detection (internal)
        internal string PrevSkillName = "";
        internal float PrevProgress = 1f;
    }

    /// <summary>
    /// Multi-layer threat detector producing high-priority dodge signals for:
    ///   1. Telegraphed Unique/Rare monster attacks (slams, blasts, novas, beams).
    ///   2. Lethal ground hazards / explosions / after-death effects / volatiles / bearers / daemons.
    ///   3. Incoming dangerous hostile projectiles / mortars aimed at the player.
    ///   4. Sudden HP-drop spikes / invisible ground puddles (catches unlabelled 3.30 AoE effects).
    ///
    /// Always computes a safe, terrain-verified escape direction when possible.
    /// </summary>
    public class ThreatSystem
    {
        private readonly Dictionary<long, MonsterThreat> _tracked = new();

        // Track already-dodged ground hazard entity IDs with short re-trigger cooldown
        // so we dodge immediately on spawn and again if we stay inside a persistent blast zone.
        private readonly Dictionary<long, DateTime> _hazardDodgeTimes = new();
        private const double HazardRetriggerMs = 950;

        // Sliding window of player HP samples to detect sudden AoE spikes / ground puddles
        private readonly Queue<(DateTime Time, float HpPct, Vector2 Pos)> _hpHistory = new();
        private DateTime _lastHpSpikeDodge = DateTime.MinValue;
        private const double HpSpikeWindowMs = 550;
        private const float HpSpikeDropThreshold = 0.20f;      // >= 20% HP lost within 550ms
        private const float LowHpSustainedDropThreshold = 0.10f; // >= 10% HP lost while already below 55% HP
        private const double HpSpikeCooldownMs = 1100;

        // ── Output: the most urgent dodge signal this tick ──

        /// <summary>True when a dangerous attack, explosion, hazard, or HP spike requires an immediate dodge.</summary>
        public bool DodgeUrgent { get; private set; }

        /// <summary>Normalized direction to dodge (verified against terrain when available, grid coords).</summary>
        public Vector2 DodgeDirection { get; private set; }

        /// <summary>Grid position of the threat center / attack destination.</summary>
        public Vector2 ThreatDestination { get; private set; }

        /// <summary>Name / category of the threatening skill or hazard.</summary>
        public string ThreatSkillName { get; private set; } = "";

        /// <summary>The entity causing the threat (may be null for HP-spike puddle escape).</summary>
        public Entity? ThreatSource { get; private set; }

        /// <summary>Animation progress of the threatening cast (0-1), or 1.0 for immediate explosions/hazards.</summary>
        public float ThreatProgress { get; private set; }

        /// <summary>Milliseconds until the threatening animation completes.</summary>
        public float ThreatTimeRemainingMs { get; private set; }

        /// <summary>Number of active lethal ground hazards detected near the player this tick.</summary>
        public int ActiveHazardCount { get; private set; }

        // ── Debug / stats ──

        public IReadOnlyDictionary<long, MonsterThreat> TrackedMonsters => _tracked;
        public int DodgesTriggered { get; private set; }
        public int CastsDetected { get; private set; }
        public int HazardsDetected { get; private set; }
        public string LastAction { get; private set; } = "";

        // ── Config (synced from settings each tick) ──

        public bool Enabled { get; set; }
        public float ThreatRadius { get; set; } = 65f;
        public float DodgeTriggerDistance { get; set; } = 22f;
        public float DodgeMinProgress { get; set; } = 0.15f;
        public float DodgeMaxProgress { get; set; } = 0.35f;
        public bool MonitorRares { get; set; } = true;

        // Animations that never need dodging
        private static readonly HashSet<string> SafeAnimations = new()
        {
            "Run", "Idle", "Death", "Spawn", "Stunned", "Flinch"
        };

        // Heavy telegraphed skill names — dodge earlier (at DodgeMinProgress) and wider radius
        private static readonly string[] HeavySkillKeywords =
        {
            "Slam", "Smash", "Nova", "Meteor", "Blast", "Explosion", "Explode",
            "Detonate", "Beam", "Laser", "Breath", "Mortar", "Discharge", "Volcano",
            "Storm", "Cleave", "Sunder", "Earthquake", "Cascade", "Avalanche",
            "Tempest", "Barrage", "Shockwave", "Eruption", "Shatter", "Annihilate",
            "Volatile", "SunOrb", "Fireball", "Magma"
        };

        // Lethal ground hazards / after-death explosions / volatile orbs / dangerous daemons
        private static readonly string[] LethalHazardKeywords =
        {
            "Volatile", "Bearer", "LightningClone", "LightningMirage",
            "DetonateDead", "CorpseExplosion", "BloodlinesExplode", "ElementalExplosion",
            "Meteor", "LavaOrb", "SunOrb", "MagmaOrb", "MagmaBarrier",
            "Explosive", "Explosion", "DelayedBlast", "Mine", "Bomb", "Mortar",
            "Caustic", "AcidPool", "Toxic", "SporePod", "BlightBomb",
            "BurningGround", "DesecratedGround",
            "SearingBond", "CrystalBomb", "StormCall", "LightningStorm", "IceStorm",
            "FireStorm", "Flameblast", "Discharge", "Shockwave", "Avalanche",
            "Tempest", "GroundSlam", "Aftershock", "SpikeTrap", "Sawblade",
            "Hazard", "VisibleServerGroundEffect", "GroundSludge", "Puddle", "OrbOfStorms",
            "AuguryBlast", "AuguryBeam", "AuguryOrb", "AuguryExplosion", "AuguryMeteor"
        };

        // Always ignore benign player/cosmetic/environmental/map-mod-floor effect paths
        private static readonly string[] BenignEffectKeywords =
        {
            "ClientOnlyGroundEffect", "ChilledGround", "ShockedGround", "EmptyGround",
            "Footprint", "Cosmetic", "MTX", "Microtransaction", "Pet", "Hideout",
            "Portal", "Shrine", "Flask", "Aura", "Herald", "BloodAndSand", "FleshAndStone",
            "Cyclone", "Frostblink", "LeapSlam", "Desecrate", "GeneralCry", "CallToArms",
            "Player", "Character", "Decoration", "Ambient", "Water", "Torch", "Lamp",
            "Grass", "Tree", "Fog", "Rain", "Snow", "Dust", "Smoke", "Leaf", "Leaves",
            "Checkpoint", "Waypoint", "Stash", "Chest", "Barrel", "Crate", "Vase"
        };

        public void Tick(GameController gc)
        {
            DodgeUrgent = false;
            ThreatSource = null;
            ThreatSkillName = "";
            ActiveHazardCount = 0;

            if (!Enabled) return;

            var player = gc.Player;
            if (player == null || !player.IsAlive) return;

            // Never dodge in town or hideout
            var area = gc.Area?.CurrentArea;
            if (area == null || area.IsHideout || area.IsTown) return;

            var playerGrid = new Vector2(player.GridPosNum.X, player.GridPosNum.Y);
            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
            var now = DateTime.Now;

            // Mark all tracked monsters as stale (re-set if still visible)
            foreach (var mt in _tracked.Values)
                mt.Entity = null;

            float bestThreatScore = float.MaxValue;
            Vector2 hazardCentroidSum = Vector2.Zero;
            int hazardCount = 0;
            Entity? nearestHazardEntity = null;
            string nearestHazardName = "";
            float nearestHazardDist = float.MaxValue;

            Vector2 monsterClusterSum = Vector2.Zero;
            int nearbyHostileCount = 0;

            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity == null || !entity.IsValid) continue;

                var entityGrid = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                var dist = Vector2.Distance(entityGrid, playerGrid);

                // ── Layer 2: Lethal ground hazards / explosions / Volatiles / Bearers / Daemons ──
                if (dist <= 30f && IsLethalHazardEntity(entity, dist))
                {
                    // Avoid spamming dodges on the exact same long-lived entity every frame
                    bool onCooldown = _hazardDodgeTimes.TryGetValue(entity.Id, out var lastDodge)
                        && (now - lastDodge).TotalMilliseconds < HazardRetriggerMs;

                    hazardCount++;
                    hazardCentroidSum += entityGrid;

                    if (!onCooldown && dist < nearestHazardDist)
                    {
                        nearestHazardDist = dist;
                        nearestHazardEntity = entity;
                        nearestHazardName = ShortEntityName(entity);
                    }
                }

                // ── Layer 3: Incoming hostile projectiles / mortars ──
                if (dist <= 26f && entity.IsHostile &&
                    entity.Path != null &&
                    entity.Path.Contains("/Projectiles/", StringComparison.OrdinalIgnoreCase) &&
                    !entity.Path.EndsWith("/Empty", StringComparison.OrdinalIgnoreCase))
                {
                    var positioned = entity.GetComponent<Positioned>();
                    if (positioned != null)
                    {
                        var travelTarget = new Vector2(positioned.TravelTarget.X / 10.869565f,
                            positioned.TravelTarget.Y / 10.869565f);
                        // Check if TravelTarget is valid and aimed near player
                        if (travelTarget.LengthSquared() > 1f)
                        {
                            float aimDist = Vector2.Distance(travelTarget, playerGrid);
                            bool onCd = _hazardDodgeTimes.TryGetValue(entity.Id, out var lastP)
                                && (now - lastP).TotalMilliseconds < HazardRetriggerMs;
                            if (!onCd && aimDist <= 14f && dist >= 4f)
                            {
                                float score = 5f + aimDist;
                                if (score < bestThreatScore)
                                {
                                    bestThreatScore = score;
                                    var rawDir = CalcDodgeDirection(entityGrid, travelTarget, playerGrid);
                                    DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, entityGrid);
                                    DodgeUrgent = true;
                                    ThreatDestination = travelTarget;
                                    ThreatSkillName = $"Projectile:{ShortEntityName(entity)}";
                                    ThreatSource = entity;
                                    ThreatProgress = 0.8f;
                                    ThreatTimeRemainingMs = 250f;
                                    _hazardDodgeTimes[entity.Id] = now;
                                    DodgesTriggered++;
                                }
                            }
                        }
                    }
                }

                // ── Layer 1: Telegraphed Unique/Rare monster skill casts ──
                if (entity.Type != EntityType.Monster) continue;
                if (!entity.IsHostile || !entity.IsAlive) continue;

                if (dist <= 35f && entity.IsTargetable)
                {
                    monsterClusterSum += entityGrid;
                    nearbyHostileCount++;
                }

                if (!entity.IsTargetable) continue;

                // Monitor Unique (always), Rare (if enabled), and ANY monster with Volatile/Exploding path
                bool isVolatileMonster = entity.Path != null &&
                    (entity.Path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                     entity.Path.Contains("Bearer", StringComparison.OrdinalIgnoreCase));

                if (!isVolatileMonster &&
                    entity.Rarity != MonsterRarity.Unique &&
                    !(MonitorRares && entity.Rarity == MonsterRarity.Rare))
                    continue;

                if (dist > ThreatRadius) continue;

                if (!_tracked.TryGetValue(entity.Id, out var mt))
                {
                    mt = new MonsterThreat { EntityId = entity.Id };
                    _tracked[entity.Id] = mt;
                }

                mt.Entity = entity;
                mt.GridPos = entityGrid;

                var actor = entity.GetComponent<Actor>();
                if (actor == null) continue;

                var currentAction = actor.CurrentAction;
                var animController = actor.AnimationController;

                var skillName = currentAction?.Skill?.Name ?? "";
                var internalName = currentAction?.Skill?.InternalName ?? "";
                var animName = actor.Animation.ToString();
                var progress = animController?.AnimationProgress ?? 0f;
                var timeRemaining = (float)(animController?.AnimationCompletesIn.TotalMilliseconds ?? 0);
                var stage = animController?.CurrentAnimationStage ?? 0;
                var speed = animController?.AnimationSpeed ?? 1f;

                mt.AnimationName = animName;
                mt.SkillName = string.IsNullOrEmpty(skillName) ? internalName : skillName;
                mt.AnimationStage = stage;
                mt.AnimationProgress = progress;
                mt.TimeRemainingMs = timeRemaining;
                mt.AnimationSpeed = speed;

                // Detect new cast
                bool isNewCast = false;
                if (!string.IsNullOrEmpty(mt.SkillName))
                {
                    if (mt.SkillName != mt.PrevSkillName)
                        isNewCast = true;
                    else if (progress < 0.15f && mt.PrevProgress > 0.5f)
                        isNewCast = true;
                }

                if (isNewCast)
                {
                    mt.HasCast = true;
                    mt.DodgeSignaled = false;
                    mt.CastStartTime = now;
                    mt.CastDestination = new Vector2(
                        currentAction?.DestinationX ?? 0,
                        currentAction?.DestinationY ?? 0);
                    CastsDetected++;
                }
                else if (string.IsNullOrEmpty(mt.SkillName) && mt.HasCast)
                {
                    mt.HasCast = false;
                    mt.DodgeSignaled = false;
                }

                if (mt.HasCast && currentAction != null)
                {
                    mt.CastDestination = new Vector2(
                        currentAction.DestinationX,
                        currentAction.DestinationY);
                }

                mt.PrevSkillName = mt.SkillName;
                if (!string.IsNullOrEmpty(mt.SkillName))
                    mt.PrevProgress = progress;

                // Evaluate dodge need
                if (mt.HasCast && !mt.DodgeSignaled && !SafeAnimations.Contains(animName))
                {
                    bool isHeavy = IsHeavySkill(mt.SkillName) || IsHeavySkill(internalName);
                    bool isUnique = entity.Rarity == MonsterRarity.Unique;
                    // Dodge heavy telegraphed skills & Unique boss casts earlier and with wider trigger radius
                    float requiredProgress = (isHeavy || isUnique)
                        ? Math.Min(DodgeMinProgress + 0.05f, DodgeMaxProgress)
                        : DodgeMaxProgress;
                    float triggerRadius = (isHeavy || isUnique)
                        ? DodgeTriggerDistance + 6f
                        : DodgeTriggerDistance;

                    // Ignore trivial default melee auto-attacks on non-Unique rares when healthy
                    bool isBasicMelee = !isHeavy && !isUnique &&
                        (mt.SkillName.Equals("Melee", StringComparison.OrdinalIgnoreCase) ||
                         mt.SkillName.Equals("DefaultAttack", StringComparison.OrdinalIgnoreCase) ||
                         internalName.Equals("melee", StringComparison.OrdinalIgnoreCase));

                    if (!isBasicMelee && progress >= requiredProgress && progress < 0.92f)
                    {
                        bool destSane = mt.CastDestination.LengthSquared() > 1f
                            && MathF.Abs(mt.CastDestination.X) < 10000f
                            && MathF.Abs(mt.CastDestination.Y) < 10000f
                            && Vector2.Distance(mt.CastDestination, mt.GridPos) < 250f;
                        var dest = destSane ? mt.CastDestination : mt.GridPos;
                        var destDist = Vector2.Distance(dest, playerGrid);
                        // Also catch point-blank radial novas/slams centered on the monster itself
                        var monsterDist = Vector2.Distance(mt.GridPos, playerGrid);
                        bool aimedAtUs = destDist < triggerRadius || (isHeavy && monsterDist < triggerRadius);

                        if (aimedAtUs)
                        {
                            float effectiveDist = Math.Min(destDist, monsterDist);
                            float threatScore = (isHeavy ? 0f : 6f) + effectiveDist + progress * 5f;
                            if (threatScore < bestThreatScore)
                            {
                                bestThreatScore = threatScore;
                                var rawDir = CalcDodgeDirection(mt.GridPos, dest, playerGrid);
                                DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, dest);
                                DodgeUrgent = true;
                                ThreatDestination = dest;
                                ThreatSkillName = $"{(isUnique ? "Boss:" : "Rare:")}{mt.SkillName}";
                                ThreatSource = entity;
                                ThreatProgress = progress;
                                ThreatTimeRemainingMs = timeRemaining;

                                mt.DodgeSignaled = true;
                                DodgesTriggered++;
                            }
                        }
                    }
                }
            }

            ActiveHazardCount = hazardCount;

            // Ground explosions / Volatiles / Bearers take HIGHEST priority when right on top of player
            if (nearestHazardEntity != null)
            {
                float hazardScore = nearestHazardDist * 0.5f; // almost always beats distant casts
                if (!DodgeUrgent || hazardScore < bestThreatScore)
                {
                    var hazardCenter = hazardCount > 0 ? hazardCentroidSum / hazardCount : nearestHazardEntity.GridPosNum;
                    var away = playerGrid - hazardCenter;
                    var rawDir = away.Length() > 0.5f ? Vector2.Normalize(away) : Vector2.UnitX;

                    DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, hazardCenter);
                    DodgeUrgent = true;
                    ThreatDestination = hazardCenter;
                    ThreatSkillName = $"Hazard:{nearestHazardName}";
                    ThreatSource = nearestHazardEntity;
                    ThreatProgress = 1.0f;
                    ThreatTimeRemainingMs = 200f;
                    _hazardDodgeTimes[nearestHazardEntity.Id] = now;
                    HazardsDetected++;
                    DodgesTriggered++;
                }
            }

            // ── Layer 4: Emergency HP-Spike / Invisible Ground Puddle Escape ──
            var life = player.GetComponent<Life>();
            if (life != null && life.MaxHP > 0)
            {
                float hpPct = life.HPPercentage;
                _hpHistory.Enqueue((now, hpPct, playerGrid));
                while (_hpHistory.Count > 0 && (now - _hpHistory.Peek().Time).TotalMilliseconds > HpSpikeWindowMs)
                    _hpHistory.Dequeue();

                if (!DodgeUrgent && (now - _lastHpSpikeDodge).TotalMilliseconds >= HpSpikeCooldownMs && _hpHistory.Count >= 2)
                {
                    float maxRecentHp = hpPct;
                    foreach (var sample in _hpHistory)
                        if (sample.HpPct > maxRecentHp) maxRecentHp = sample.HpPct;

                    float drop = maxRecentHp - hpPct;
                    bool bigSpike = drop >= HpSpikeDropThreshold && hpPct < 0.80f;
                    bool dangerousDrain = hpPct < 0.55f && drop >= LowHpSustainedDropThreshold;

                    if (bigSpike || dangerousDrain)
                    {
                        Vector2 dangerCenter = hazardCount > 0
                            ? hazardCentroidSum / hazardCount
                            : (nearbyHostileCount > 0 ? monsterClusterSum / nearbyHostileCount : playerGrid);

                        var away = playerGrid - dangerCenter;
                        var rawDir = away.Length() > 0.5f ? Vector2.Normalize(away) : new Vector2(1f, 0f);

                        DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, dangerCenter);
                        DodgeUrgent = true;
                        ThreatDestination = dangerCenter;
                        ThreatSkillName = $"HpSpike(-{drop * 100f:F0}%->hp={hpPct * 100f:F0}%)";
                        ThreatSource = null;
                        ThreatProgress = 1.0f;
                        ThreatTimeRemainingMs = 150f;
                        _lastHpSpikeDodge = now;
                        DodgesTriggered++;
                    }
                }
            }

            // Clean up stale monster entries & old hazard cooldowns
            var staleIds = new List<long>();
            foreach (var kv in _tracked)
                if (kv.Value.Entity == null) staleIds.Add(kv.Key);
            foreach (var id in staleIds)
                _tracked.Remove(id);

            if (_hazardDodgeTimes.Count > 64)
            {
                var expired = new List<long>();
                foreach (var kv in _hazardDodgeTimes)
                    if ((now - kv.Value).TotalSeconds > 10) expired.Add(kv.Key);
                foreach (var id in expired)
                    _hazardDodgeTimes.Remove(id);
            }

            int castingCount = 0;
            foreach (var mt in _tracked.Values)
                if (mt.HasCast) castingCount++;

            LastAction = DodgeUrgent
                ? $"DODGE! {ThreatSkillName} prog={ThreatProgress:F2} dest=({ThreatDestination.X:F0},{ThreatDestination.Y:F0})"
                : $"Tracking {_tracked.Count} mobs ({castingCount} casting), {ActiveHazardCount} hazards";
        }

        private static bool IsHeavySkill(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (var kw in HeavySkillKeywords)
                if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static bool IsLethalHazardEntity(Entity entity, float dist)
        {
            var path = entity.Path;
            if (string.IsNullOrEmpty(path)) return false;

            // Ignore empty placeholder effect entities
            if (path.EndsWith("/Empty", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entity.RenderName, "Empty", StringComparison.OrdinalIgnoreCase))
                return false;

            // Exclude known benign/player effects first
            foreach (var safe in BenignEffectKeywords)
                if (path.Contains(safe, StringComparison.OrdinalIgnoreCase))
                    return false;

            // For Monster entities: MUST be ALIVE (never dodge dead monster corpses!) and ONLY
            // trigger as a Layer-2 proximity hazard for true Volatile/Bearer/Mirage/Detonator orbs.
            // Normal alive monsters are handled by Layer 1 (telegraphed casts) and their spawned
            // ground AoE / explosion Effects & Daemons.
            if (entity.Type == EntityType.Monster)
            {
                if (!entity.IsAlive || !entity.IsHostile) return false;
                if (path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("Bearer", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("LightningClone", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("LightningMirage", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("MagmaBarrier", StringComparison.OrdinalIgnoreCase))
                {
                    return dist <= 24f;
                }
                return false;
            }

            // Only consider Effects, Daemons, or Misc objects for ground hazards / explosions
            bool candidateType = entity.Type == EntityType.Effect ||
                                 entity.Type == EntityType.Daemon ||
                                 entity.Type == EntityType.MiscellaneousObjects;
            if (!candidateType) return false;

            // Volatile cores / Bearers chase player — trigger up to 24g away!
            if (path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Bearer", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("LightningClone", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("LightningMirage", StringComparison.OrdinalIgnoreCase))
            {
                return dist <= 24f;
            }

            // Other ground explosions / AoE effects — trigger within 19g
            if (dist > 19f) return false;

            foreach (var kw in LethalHazardKeywords)
                if (path.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private static string ShortEntityName(Entity entity)
        {
            if (!string.IsNullOrEmpty(entity.RenderName))
                return entity.RenderName;
            var p = entity.Path ?? "?";
            int slash = p.LastIndexOf('/');
            return slash >= 0 && slash + 1 < p.Length ? p[(slash + 1)..] : p;
        }

        /// <summary>
        /// Pick the best walkable escape direction near preferredDir so the bot
        /// never blinks straight into a wall or right back onto the hazard.
        /// </summary>
        private static Vector2 PickWalkableEscapeDirection(int[][]? pfGrid, Vector2 playerPos,
            Vector2 preferredDir, Vector2 hazardCenter)
        {
            if (preferredDir.LengthSquared() < 0.001f)
                preferredDir = Vector2.UnitX;
            else
                preferredDir = Vector2.Normalize(preferredDir);

            if (pfGrid == null || pfGrid.Length == 0)
                return preferredDir;

            int rows = pfGrid.Length;
            int cols = pfGrid[0].Length;

            // Test preferred direction first, then progressively wider angles (±35°, ±70°, ±105°, ±140°, 180°)
            float[] angleOffsets = { 0f, 0.61f, -0.61f, 1.22f, -1.22f, 1.83f, -1.83f, 2.44f, -2.44f, 3.14f };
            Vector2 bestDir = preferredDir;
            float bestScore = float.MinValue;

            foreach (float angle in angleOffsets)
            {
                float c = MathF.Cos(angle);
                float s = MathF.Sin(angle);
                var dir = new Vector2(preferredDir.X * c - preferredDir.Y * s,
                                      preferredDir.X * s + preferredDir.Y * c);

                // Check landing walkability at 16g and 24g
                var landMid = playerPos + dir * 16f;
                var landFar = playerPos + dir * 24f;

                bool midWalkable = IsWalkable(pfGrid, rows, cols, landMid);
                bool farWalkable = IsWalkable(pfGrid, rows, cols, landFar);
                if (!midWalkable && !farWalkable) continue;

                var testPos = farWalkable ? landFar : landMid;
                float distFromHazard = Vector2.Distance(testPos, hazardCenter);
                float alignBonus = Vector2.Dot(dir, preferredDir) * 8f;
                float losBonus = Pathfinding.HasLineOfSight(pfGrid, playerPos, testPos) ? 6f : 0f;
                float score = distFromHazard + alignBonus + losBonus + (farWalkable ? 4f : 0f);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestDir = dir;
                }
            }

            return Vector2.Normalize(bestDir);
        }

        private static bool IsWalkable(int[][] pfGrid, int rows, int cols, Vector2 pos)
        {
            int x = (int)pos.X;
            int y = (int)pos.Y;
            if (x < 0 || x >= cols || y < 0 || y >= rows) return false;
            return pfGrid[y][x] >= 2;
        }

        /// <summary>
        /// Calculate dodge direction: perpendicular to the attack vector,
        /// choosing the side the player is already on (don't cross through the attack).
        /// </summary>
        private static Vector2 CalcDodgeDirection(Vector2 monsterPos, Vector2 castDest, Vector2 playerPos)
        {
            var attackDir = castDest - monsterPos;
            var attackLen = attackDir.Length();

            if (attackLen < 2.0f)
            {
                // Melee/point-blank slam on top of us — move away from monster
                var away = playerPos - monsterPos;
                return away.Length() > 0.01f ? Vector2.Normalize(away) : Vector2.UnitX;
            }

            attackDir /= attackLen;
            var perpA = new Vector2(-attackDir.Y, attackDir.X);
            var perpB = new Vector2(attackDir.Y, -attackDir.X);

            // Pick the perpendicular that moves player further from the cast destination
            var playerOffset = playerPos - castDest;
            return Vector2.Dot(playerOffset, perpA) >= 0 ? perpA : perpB;
        }

        public void Reset()
        {
            _tracked.Clear();
            _hazardDodgeTimes.Clear();
            _hpHistory.Clear();
            DodgeUrgent = false;
            ThreatSource = null;
            ThreatSkillName = "";
            ActiveHazardCount = 0;
            DodgesTriggered = 0;
            CastsDetected = 0;
            HazardsDetected = 0;
            LastAction = "";
        }
    }
}
