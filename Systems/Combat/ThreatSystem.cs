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

        /// <summary>
        /// Dynamic soft-cost ground hazard zone used by A* pathfinding, ranged kiting,
        /// dodge direction selection, and danger-aware looting.
        /// </summary>
        public struct HazardZone
        {
            public Vector2 Center;
            public float Radius;
            public DateTime ExpiresAt;
        }

        // Active dynamic ground hazard zones (explosions, Burning/Caustic/Desecrated ground, vortices)
        private readonly List<HazardZone> _hazardZones = new(32);
        public IReadOnlyList<HazardZone> ActiveHazardZones => _hazardZones;

        // Track already-dodged ground hazard entity IDs with short re-trigger cooldown
        // so we dodge immediately on spawn and again if we stay inside a persistent blast zone.
        private readonly Dictionary<long, DateTime> _hazardDodgeTimes = new();
        private readonly Dictionary<long, int> _hazardDodgeCounts = new();
        private const double HazardRetriggerMs = 2200;

        // Sliding window of player HP samples to detect sudden AoE spikes / ground puddles
        private readonly Queue<(DateTime Time, float HpPct, Vector2 Pos)> _hpHistory = new();
        // Reusable buffer of nearby alive hostile monsters (including emerging/non-targetable packs)
        // exposed to TacticalSafety & TryDodge so emergency blinks NEVER land inside a melee pack.
        private readonly List<Vector2> _nearbyMobPositions = new(256);
        public IReadOnlyList<Vector2> NearbyMobPositions => _nearbyMobPositions;
        private DateTime _lastHpSpikeDodge = DateTime.MinValue;
        private DateTime _lastGroundDebuffDodge = DateTime.MinValue;
        private DateTime _groundDebuffFirstSeenAt = DateTime.MinValue;
        private Vector2 _groundDebuffAnchorPos = Vector2.Zero;
        private DateTime _lastVolleyDodge = DateTime.MinValue;
        private DateTime _lastChargeDodge = DateTime.MinValue;
        private DateTime _lastEntityScan = DateTime.MinValue;
        private const double VolleyDodgeCooldownMs = 1350;
        private const double ChargeDodgeCooldownMs = 600;
        private const double GroundDebuffDodgeCooldownMs = 450;
        private const double GroundDebuffHighHpCooldownMs = 1150;
        private const double EntityScanIntervalMs = 16; // ~60 Hz cap
        private const double HpSpikeWindowMs = 550;
        private const double HpDegenWindowMs = 1500;
        private const float HpSpikeDropThreshold = 0.20f;      // >= 20% HP lost within 550ms
        private const float LowHpSustainedDropThreshold = 0.10f; // >= 10% HP lost while already below 55% HP
        private const double HpSpikeCooldownMs = 650;

        // ── Layer 0: Player Debuff Awareness (Burning/Caustic/Desecrated Ground, Bleed, CB) ──
        public bool IsStandingInGroundDegen { get; private set; }
        public bool IsPassiveMapGroundMod { get; private set; }
        public bool HasBleedOrCorruptedBlood { get; private set; }
        public bool IsFrozen { get; private set; }
        public bool IsIgnited { get; private set; }
        public string ActiveGroundDebuffName { get; private set; } = "";

        private static readonly string[] PassiveMapGroundKeywords =
        {
            "ground_fire_burn", "burning_ground", "ground_caustic", "caustic_ground",
            "ground_desecration", "desecrated_ground"
        };

        private static readonly string[] GroundDegenBuffKeywords =
        {
            "ground_fire_burn", "burning_ground", "ground_caustic", "caustic_ground",
            "ground_desecration", "desecrated_ground", "burning_tar", "ground_tar_burn",
            "exarch_rune", "searing_exarch_burn", "drowning", "sirus_degen",
            "vortex_degen", "ground_cold_degen", "ground_chaos_degen", "degen_ground"
        };

        private static readonly string[] BleedBuffKeywords =
        {
            "corrupted_blood", "bleeding", "puncture"
        };

        /// <summary>Consume the current dodge signal after the mode executes an evade.</summary>
        public void ConsumeDodge() => DodgeUrgent = false;

        /// <summary>True if a grid point lies inside any active dynamic hazard zone.</summary>
        public bool IsPointInHazard(Vector2 pos, float extraMargin = 0f)
        {
            for (int i = 0; i < _hazardZones.Count; i++)
            {
                var z = _hazardZones[i];
                float r = z.Radius + extraMargin;
                if (Vector2.DistanceSquared(pos, z.Center) <= r * r)
                    return true;
            }
            return false;
        }

        /// <summary>Returns a soft danger penalty (0 outside, up to 40 at center) for steering/kiting.</summary>
        public float GetHazardPenalty(Vector2 pos)
        {
            float total = 0f;
            for (int i = 0; i < _hazardZones.Count; i++)
            {
                var z = _hazardZones[i];
                float d = Vector2.Distance(pos, z.Center);
                if (d < z.Radius)
                    total += (1f - d / z.Radius) * 40f;
            }
            return total;
        }

        /// <summary>Register a temporary external danger zone (e.g. freshly opened Strongbox Ice Nova / Detonate Dead).</summary>
        public void AddExternalHazardZone(Vector2 center, float radius, double ttlSeconds)
        {
            StampHazardZone(center, radius, ttlSeconds, DateTime.Now);
        }

        private void StampHazardZone(Vector2 center, float radius, double ttlSeconds, DateTime now)
        {
            var exp = now.AddSeconds(ttlSeconds);
            for (int i = 0; i < _hazardZones.Count; i++)
            {
                var existing = _hazardZones[i];
                if (Vector2.DistanceSquared(existing.Center, center) <= 64f) // within 8g — merge/refresh
                {
                    existing.Radius = MathF.Max(existing.Radius, radius);
                    if (exp > existing.ExpiresAt) existing.ExpiresAt = exp;
                    _hazardZones[i] = existing;
                    return;
                }
            }
            if (_hazardZones.Count >= 24)
                _hazardZones.RemoveAt(0);
            _hazardZones.Add(new HazardZone { Center = center, Radius = radius, ExpiresAt = exp });
        }

        private void PruneExpiredHazardZones(DateTime now)
        {
            for (int i = _hazardZones.Count - 1; i >= 0; i--)
            {
                if (now >= _hazardZones[i].ExpiresAt)
                    _hazardZones.RemoveAt(i);
            }
        }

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
        public bool IsRangedBuild { get; set; }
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
            "Volatile", "SunOrb", "Fireball", "Magma", "Vomit", "InsectSpawner", "SporeBarrage", "Screech"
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
            "Hazard", "VisibleServerGroundEffect", "FillGroundEffect", "EyrieWhirl",
            "Tornado", "Vortex", "GroundSludge", "Puddle", "OrbOfStorms",
            "AuguryBlast", "AuguryBeam", "AuguryOrb", "AuguryExplosion", "AuguryMeteor",
            "ArchnemesisObelisk", "BloodBlast", "BrineKingSpawner",
            "FlameBubble", "VolatileFlameblood", "GhostNova",
            "BloodboneProjectile", "Screecher",
            "Beacon", "ManaDonut", "ManaSiphon", "SiphonAura",
            "LivingCrystal", "crystal_beam", "GlacialCage", "VoodooDoll", "HyperNova", "PoisonBombs", "DrowningOrb", "WaterOrb", "WaterVortex",
            "ColdBeamRetaliation", "FireProjectileRetaliation", "NemesisDaemonLightningStorm",
            "EASCorpseThornSlam", "EASBloodSplashes", "MonsterModsOnDeath",
            "Pustule", "FlyingBroomsticksPustule",
            "HarvestRedStationaryVolatile", "HarvestGreenStationaryVolatile",
            "HarvestBlueStationaryVolatile", "HarvestBearBossVine",
            "ChestDaemonExplode", "ChestDaemonIceNova", "ChestDaemonDetonate",
            "ChestDaemonIgnite", "ChestDaemonFirestorm", "ChestDaemonLightningStorm", "ChestDaemonCaustic"
        };

        // Always ignore benign player/cosmetic/environmental/map-mod-floor effect paths
        private static readonly string[] BenignEffectKeywords =
        {
            "ClientOnlyGroundEffect", "ChilledGround", "ShockedGround", "EmptyGround",
            "SpawnerDaemon", "DaemonYellowMonsters", "DaemonRedMonsters", "BestiaryMod",
            "RejuvenatorDaemon", "SmokeDaemon", "ShrineDaemon",
            "LightningCloneRetaliationDaemon", "RetaliationDaemon", "ChargeGeneratorDaemon",
            "NemesisDaemon", "NecromancerDaemon", "ConsecrateDaemon", "BloodlineDaemon",
            "ShatterLarge", "ShatterSmall",
            "Footprint", "Cosmetic", "MTX", "Microtransaction", "Pet", "Hideout",
            "Portal", "Shrine", "Flask", "Aura", "Herald", "BloodAndSand", "FleshAndStone",
            "Cyclone", "Frostblink", "LeapSlam", "BlinkArrow", "MirrorArrow", "Desecrate", "GeneralCry", "CallToArms",
            "Player", "Character", "Decoration", "Ambient", "Water", "Torch", "Lamp",
            "Grass", "Tree", "Fog", "Rain", "Snow", "Dust", "Smoke", "Leaf", "Leaves",
            "Checkpoint", "Waypoint", "Stash", "Chest", "Barrel", "Crate", "Vase"
        };

        public void Tick(GameController gc)
        {
            if (!Enabled)
            {
                DodgeUrgent = false;
                ThreatSource = null;
                ThreatSkillName = "";
                ActiveHazardCount = 0;
                IsStandingInGroundDegen = false;
                HasBleedOrCorruptedBlood = false;
                ActiveGroundDebuffName = "";
                return;
            }

            var player = gc.Player;
            if (player == null || !player.IsAlive)
            {
                DodgeUrgent = false;
                IsStandingInGroundDegen = false;
                HasBleedOrCorruptedBlood = false;
                ActiveGroundDebuffName = "";
                return;
            }

            // Never dodge in town or hideout
            var area = gc.Area?.CurrentArea;
            if (area == null || area.IsHideout || area.IsTown)
            {
                DodgeUrgent = false;
                ActiveHazardCount = 0;
                IsStandingInGroundDegen = false;
                HasBleedOrCorruptedBlood = false;
                ActiveGroundDebuffName = "";
                _hazardZones.Clear();
                return;
            }

            var now = DateTime.Now;

            // Rate-limit full OnlyValidEntities scan to ~28 Hz (35ms) to preserve FPS on juiced maps.
            // CRITICAL: do NOT wipe DodgeUrgent / ActiveHazardCount BEFORE this check, otherwise
            // half of all frames silently drop valid dodge signals while waiting for CanAct!
            // Also bypass the 35ms throttle whenever a hostile is already inside close range (<= 45g)
            // so fast dashes/melee packs never hit us between scan intervals.
            bool hasCloseCachedThreat = DodgeUrgent;
            if (!hasCloseCachedThreat && _nearbyMobPositions.Count > 0)
            {
                var pNow = new Vector2(player.GridPosNum.X, player.GridPosNum.Y);
                for (int i = 0; i < _nearbyMobPositions.Count; i++)
                {
                    if (Vector2.DistanceSquared(pNow, _nearbyMobPositions[i]) <= 45f * 45f)
                    { hasCloseCachedThreat = true; break; }
                }
            }
            if (!hasCloseCachedThreat && (now - _lastEntityScan).TotalMilliseconds < EntityScanIntervalMs)
                return;
            _lastEntityScan = now;

            DodgeUrgent = false;
            ThreatSource = null;
            ThreatSkillName = "";
            ActiveHazardCount = 0;
            IsStandingInGroundDegen = false;
            HasBleedOrCorruptedBlood = false;
            IsFrozen = false;
            IsIgnited = false;
            ActiveGroundDebuffName = "";

            PruneExpiredHazardZones(now);

            var playerGrid = new Vector2(player.GridPosNum.X, player.GridPosNum.Y);
            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;

            // ── Layer 0: Read player Buffs/Debuffs directly (Burning/Caustic/Desecrated Ground, Bleed/CB) ──
            IsPassiveMapGroundMod = false;
            try
            {
                var buffs = player.Buffs;
                if (buffs != null)
                {
                    foreach (var b in buffs)
                    {
                        var bn = b?.Name;
                        if (string.IsNullOrEmpty(bn)) continue;

                        if (!IsStandingInGroundDegen &&
                            !bn.Contains("consecrated", StringComparison.OrdinalIgnoreCase) &&
                            !bn.Contains("chilled_ground", StringComparison.OrdinalIgnoreCase) &&
                            !bn.Contains("shocked_ground", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var kw in GroundDegenBuffKeywords)
                            {
                                if (bn.Contains(kw, StringComparison.OrdinalIgnoreCase))
                                {
                                    IsStandingInGroundDegen = true;
                                    ActiveGroundDebuffName = bn;
                                    foreach (var pkw in PassiveMapGroundKeywords)
                                    {
                                        if (bn.Contains(pkw, StringComparison.OrdinalIgnoreCase))
                                        {
                                            IsPassiveMapGroundMod = true;
                                            break;
                                        }
                                    }
                                    break;
                                }
                            }
                        }

                        if (!HasBleedOrCorruptedBlood)
                        {
                            foreach (var kw in BleedBuffKeywords)
                            {
                                if (bn.Contains(kw, StringComparison.OrdinalIgnoreCase))
                                {
                                    HasBleedOrCorruptedBlood = true;
                                    break;
                                }
                            }
                        }

                        if (!IsFrozen && bn.Contains("frozen", StringComparison.OrdinalIgnoreCase))
                            IsFrozen = true;

                        if (!IsIgnited && bn.Contains("ignite", StringComparison.OrdinalIgnoreCase))
                            IsIgnited = true;
                    }
                }
            }
            catch { }

            var tickLife = player.GetComponent<Life>();
            float tickHp = (tickLife != null && tickLife.MaxHP > 0) ? tickLife.HPPercentage : 1f;
            // For Ranged glass-cannon builds, stamp Burning/Caustic/Fill ground effects earlier (88% HP)
            // instead of waiting until HP is already critically low (72%).
            float groundDegenStampHp = IsRangedBuild ? 0.88f : 0.72f;
            bool shouldStampGroundDegen = IsStandingInGroundDegen && (!IsPassiveMapGroundMod || tickHp < groundDegenStampHp);

            if (shouldStampGroundDegen)
                StampHazardZone(playerGrid, 16f, 2.5, now);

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
            Vector2 wideMonsterClusterSum = Vector2.Zero;
            int wideHostileCount = 0;
            _nearbyMobPositions.Clear();
            Vector2? deferredRawDir = null;
            Vector2 deferredDangerCenter = Vector2.Zero;

            Vector2 volleySum = Vector2.Zero;
            int volleyCount = 0;
            bool volleyHasEater = false;
            float nearestVolleyDist = float.MaxValue;
            string volleySampleSkill = "";
            Entity? nearestVolleyEntity = null;

            Vector2 chargeSum = Vector2.Zero;
            Vector2 nearestChargeDest = Vector2.Zero;
            int chargeCount = 0;
            float nearestChargeDist = float.MaxValue;
            string chargeSampleSkill = "";
            Entity? nearestChargeEntity = null;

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

                    // Persistent/attached map daemons and props (e.g. generic .../Daemon or leftover spawners)
                    // can trigger infinite dodge loops at 0g/100% HP and permanently block loot pickup.
                    // Cap retries on non-burst persistent hazards to 2 per entity AND stop stamping their zone.
                    bool cappedPersistentDaemon = false;
                    if ((entity.Type == EntityType.Daemon ||
                         entity.Type == EntityType.MiscellaneousObjects ||
                         string.Equals(entity.RenderName, "Daemon", StringComparison.OrdinalIgnoreCase)) &&
                        _hazardDodgeCounts.TryGetValue(entity.Id, out var dc) && dc >= 2)
                    {
                        var dp = entity.Path ?? "";
                        bool isBurstDaemon =
                            (dp.Contains("Volatile", StringComparison.OrdinalIgnoreCase) &&
                             !dp.Contains("VolatileFlamebloodDaemon", StringComparison.OrdinalIgnoreCase)) ||
                            dp.Contains("Bearer", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("ChestDaemon", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("Meteor", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("DetonateDead", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("LightningClone", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("LightningMirage", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("PoisonBomb", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("MagmaOrb", StringComparison.OrdinalIgnoreCase) ||
                            dp.Contains("HyperNova", StringComparison.OrdinalIgnoreCase);
                        cappedPersistentDaemon = !isBurstDaemon;
                    }

                    if (!cappedPersistentDaemon)
                    {
                        // Stamp dynamic soft-cost zone for pathfinding, kiting, and danger-aware looting
                        float zoneRad = (entity.Path != null && entity.Path.Contains("FillGroundEffect", StringComparison.OrdinalIgnoreCase)) ? 17f : 14f;
                        StampHazardZone(entityGrid, zoneRad, 1.5, now);

                        hazardCount++;
                        hazardCentroidSum += entityGrid;

                        if (!onCooldown && dist < nearestHazardDist)
                        {
                            nearestHazardDist = dist;
                            nearestHazardEntity = entity;
                            nearestHazardName = ShortEntityName(entity);
                        }
                    }
                }
                else if (shouldStampGroundDegen && dist <= 18f &&
                         entity.Path != null &&
                         (entity.Path.Contains("ClientOnlyGroundEffect", StringComparison.OrdinalIgnoreCase) ||
                          entity.Path.Contains("FillGroundEffect", StringComparison.OrdinalIgnoreCase)))
                {
                    // Stamp nearby ground-degen patches only when lethal or HP is actually dropping (<72%)
                    StampHazardZone(entityGrid, 16f, 2.5, now);
                }

                // ── Layer 3: Incoming hostile projectiles / mortars (line-of-fire segment check) ──
                if (dist <= 34f && dist >= 3f && entity.IsHostile &&
                    entity.Path != null &&
                    entity.Path.Contains("/Projectiles/", StringComparison.OrdinalIgnoreCase) &&
                    !entity.Path.EndsWith("/Empty", StringComparison.OrdinalIgnoreCase))
                {
                    var positioned = entity.GetComponent<Positioned>();
                    if (positioned != null)
                    {
                        var travelTarget = new Vector2(
                            positioned.TravelTarget.X * Pathfinding.WorldToGrid,
                            positioned.TravelTarget.Y * Pathfinding.WorldToGrid);
                        if (travelTarget.LengthSquared() > 1f)
                        {
                            var toTarget = travelTarget - entityGrid;
                            float segLenSq = toTarget.LengthSquared();
                            var toPlayer = playerGrid - entityGrid;
                            float dot = Vector2.Dot(toPlayer, toTarget);
                            if (segLenSq > 4f && dot > 0f)
                            {
                                float t = Math.Clamp(dot / segLenSq, 0f, 1f);
                                var closestPt = entityGrid + toTarget * t;
                                float perpDist = Vector2.Distance(closestPt, playerGrid);
                                bool onCd = _hazardDodgeTimes.TryGetValue(entity.Id, out var lastP)
                                    && (now - lastP).TotalMilliseconds < HazardRetriggerMs;
                                if (!onCd && perpDist <= 8.5f)
                                {
                                    float score = 5f + perpDist;
                                    if (score < bestThreatScore)
                                    {
                                        bestThreatScore = score;
                                        deferredRawDir = CalcDodgeDirection(entityGrid, travelTarget, playerGrid);
                                        deferredDangerCenter = entityGrid;
                                        DodgeUrgent = true;
                                        ThreatDestination = closestPt;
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
                }

                // ── Layer 1: Telegraphed Unique/Rare monster skill casts & White/Magic Volley Packs ──
                if (entity.Type != EntityType.Monster) continue;
                if (!entity.IsHostile || !entity.IsAlive) continue;

                // Record ALL alive hostile mobs within 85g (even emerging burrowers not yet targetable)
                // so emergency Frostblink/walk dodges NEVER land inside an adjacent melee or Shrine pack!
                if (dist <= 85f)
                {
                    if (_nearbyMobPositions.Count < 256)
                        _nearbyMobPositions.Add(entityGrid);
                }
                if (dist <= 58f)
                {
                    wideMonsterClusterSum += entityGrid;
                    wideHostileCount++;
                }

                if (dist <= 35f && entity.IsTargetable)
                {
                    monsterClusterSum += entityGrid;
                    nearbyHostileCount++;
                }

                // Emerging/burrowed (!IsTargetable) hostiles within 26g must still be tracked as close threats
                // (prevents "Tracking 0 mobs" deaths right as Wild Brambleback / Harvest burrowers erupt).
                bool isEmergingCloseThreat = !entity.IsTargetable && dist <= 26f;
                if (!entity.IsTargetable && !isEmergingCloseThreat) continue;

                // Track synchronized ranged volleys (<= 56g) AND high-speed charges / leaps / dashes (<= 68g)
                // from ANY rarity including White/Magic packs!
                if (entity.IsTargetable && dist <= 72f)
                {
                    var vActor = entity.GetComponent<Actor>();
                    var vSkill = vActor?.CurrentAction?.Skill?.Name ?? vActor?.CurrentAction?.Skill?.InternalName ?? "";
                    if (!string.IsNullOrEmpty(vSkill))
                    {
                        bool isEaterThrall = vSkill.Contains("OtherworldlyThral", StringComparison.OrdinalIgnoreCase);
                        bool isVolley = dist <= 56f && (isEaterThrall ||
                            vSkill.Contains("Barrage", StringComparison.OrdinalIgnoreCase) ||
                            vSkill.Contains("Volley", StringComparison.OrdinalIgnoreCase) ||
                            vSkill.Contains("Mortar", StringComparison.OrdinalIgnoreCase) ||
                            vSkill.Contains("Projectiles", StringComparison.OrdinalIgnoreCase) ||
                            vSkill.Contains("Laser", StringComparison.OrdinalIgnoreCase) ||
                            vSkill.Contains("Beam", StringComparison.OrdinalIgnoreCase));

                        if (isVolley)
                        {
                            float vProg = vActor?.AnimationController?.AnimationProgress ?? 0.5f;
                            if (isEaterThrall || (vProg >= 0.08f && vProg < 0.88f))
                            {
                                volleySum += entityGrid;
                                volleyCount++;
                                if (isEaterThrall)
                                    volleyHasEater = true;
                                if (dist < nearestVolleyDist)
                                {
                                    nearestVolleyDist = dist;
                                    volleySampleSkill = vSkill;
                                    nearestVolleyEntity = entity;
                                }
                            }
                        }
                        else if (dist <= 68f &&
                                 (vSkill.Contains("ShieldCharge", StringComparison.OrdinalIgnoreCase) ||
                                  vSkill.Contains("WhirlingCharge", StringComparison.OrdinalIgnoreCase) ||
                                  vSkill.Contains("BullCharge", StringComparison.OrdinalIgnoreCase) ||
                                  vSkill.Contains("Leap", StringComparison.OrdinalIgnoreCase) ||
                                  vSkill.Contains("Dash", StringComparison.OrdinalIgnoreCase) ||
                                  (vSkill.Contains("Charge", StringComparison.OrdinalIgnoreCase) &&
                                   !vSkill.Contains("Discharge", StringComparison.OrdinalIgnoreCase) &&
                                   !vSkill.Contains("Frenzy", StringComparison.OrdinalIgnoreCase) &&
                                   !vSkill.Contains("Endurance", StringComparison.OrdinalIgnoreCase) &&
                                   !vSkill.Contains("Power", StringComparison.OrdinalIgnoreCase))))
                        {
                            var cDestRaw = vActor?.CurrentAction?.Destination ?? Vector2.Zero;
                            bool cDestSane = cDestRaw.X > 1f && cDestRaw.X < 5000f &&
                                             cDestRaw.Y > 1f && cDestRaw.Y < 5000f &&
                                             Vector2.Distance(cDestRaw, entityGrid) < 250f;
                            bool aimedAtPlayer = false;
                            Vector2 cDest = playerGrid;
                            if (cDestSane)
                            {
                                cDest = cDestRaw;
                                var seg = cDest - entityGrid;
                                float segLenSq = seg.LengthSquared();
                                if (segLenSq > 4f)
                                {
                                    var toPlayer = playerGrid - entityGrid;
                                    float dot = Vector2.Dot(toPlayer, seg);
                                    if (dot > 0f)
                                    {
                                        float t = Math.Clamp(dot / segLenSq, 0f, 1.15f);
                                        var closestPt = entityGrid + seg * t;
                                        if (Vector2.Distance(closestPt, playerGrid) <= 13f)
                                            aimedAtPlayer = true;
                                    }
                                }
                                else if (Vector2.Distance(cDest, playerGrid) <= 15f)
                                {
                                    aimedAtPlayer = true;
                                }
                            }
                            else if (dist <= 30f)
                            {
                                aimedAtPlayer = true;
                            }

                            if (aimedAtPlayer)
                            {
                                chargeSum += entityGrid;
                                chargeCount++;
                                if (dist < nearestChargeDist)
                                {
                                    nearestChargeDist = dist;
                                    chargeSampleSkill = vSkill;
                                    nearestChargeEntity = entity;
                                    nearestChargeDest = cDest;
                                }
                            }
                        }
                    }
                }

                // Monitor Unique (always), Rare (if enabled), Volatile/Exploding, and any Magic/White monster
                // within close-mid range (<= 48g) so melee/leap-slam packs never kill the player while tracking 0 mobs.
                bool isVolatileMonster = entity.Path != null &&
                    (entity.Path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                     entity.Path.Contains("Bearer", StringComparison.OrdinalIgnoreCase));
                bool isClosePackThreat = dist <= 48f &&
                    (isEmergingCloseThreat || entity.Rarity == MonsterRarity.Magic || entity.Rarity == MonsterRarity.White);

                if (!isVolatileMonster &&
                    !isClosePackThreat &&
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
                    bool isRare = entity.Rarity == MonsterRarity.Rare;

                    // When MonitorRares is disabled, only react to genuinely heavy telegraphed skills
                    // on White/Magic/Rare mobs (Slams, Novas, Breaths, Bombs) — never interrupt combat
                    // for routine trash pack casts (Taunt, Spark, WarlordsMark, BurningArrow, etc.).
                    if (!isUnique && !isHeavy && !MonitorRares)
                        continue;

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
                                deferredRawDir = CalcDodgeDirection(mt.GridPos, dest, playerGrid);
                                deferredDangerCenter = dest;
                                DodgeUrgent = true;
                                ThreatDestination = dest;
                                string prefix = isUnique ? "Boss:" : (isRare ? "Rare:" : (isHeavy ? "MobHeavy:" : "Mob:"));
                                ThreatSkillName = $"{prefix}{mt.SkillName}";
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

            // Now that _nearbyMobPositions is fully populated for this tick, resolve deferred Layer 1/3 direction
            if (DodgeUrgent && deferredRawDir.HasValue)
            {
                DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, deferredRawDir.Value, deferredDangerCenter);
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

                    // Also bias escape away from nearby monster packs (e.g. Harvest Sacred Fauna)
                    // so dodging a ground hazard never blinks straight into melee monsters.
                    if (nearbyHostileCount > 0)
                    {
                        var mobCenter = monsterClusterSum / nearbyHostileCount;
                        var awayMobs = playerGrid - mobCenter;
                        if (awayMobs.Length() > 0.5f)
                        {
                            var blended = rawDir * 0.65f + Vector2.Normalize(awayMobs) * 0.35f;
                            if (blended.Length() > 0.1f)
                                rawDir = Vector2.Normalize(blended);
                        }
                    }

                    DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, hazardCenter);
                    DodgeUrgent = true;
                    ThreatDestination = hazardCenter;
                    ThreatSkillName = $"Hazard:{nearestHazardName}";
                    ThreatSource = nearestHazardEntity;
                    ThreatProgress = 1.0f;
                    ThreatTimeRemainingMs = 200f;
                    _hazardDodgeTimes[nearestHazardEntity.Id] = now;
                    _hazardDodgeCounts[nearestHazardEntity.Id] =
                        _hazardDodgeCounts.TryGetValue(nearestHazardEntity.Id, out var prevDc) ? prevDc + 1 : 1;
                    HazardsDetected++;
                    DodgesTriggered++;
                }
            }

            // ── Layer 1c: White/Magic Charge/Leap packs (e.g. Dunes Bone Rhoa / BullCharge stun-oneshot) ──
            if (chargeCount >= 1 &&
                (now - _lastChargeDodge).TotalMilliseconds >= ChargeDodgeCooldownMs &&
                (!DodgeUrgent || nearestChargeDist <= 28f))
            {
                var chargeCenter = chargeSum / chargeCount;
                // Always sidestep PERPENDICULAR to the charge vector (away from mob cluster)
                // so we never blink straight backward along a BullCharge line!
                var chargeLine = nearestChargeDest - chargeCenter;
                if (chargeLine.LengthSquared() < 4f)
                    chargeLine = playerGrid - chargeCenter;
                Vector2 rawDir;
                if (chargeLine.LengthSquared() > 1f)
                {
                    var dirNorm = Vector2.Normalize(chargeLine);
                    var perpA = new Vector2(-dirNorm.Y, dirNorm.X);
                    var perpB = -perpA;
                    if (nearbyHostileCount > 0)
                    {
                        var awayMobs = playerGrid - (monsterClusterSum / nearbyHostileCount);
                        rawDir = Vector2.Dot(perpA, awayMobs) >= Vector2.Dot(perpB, awayMobs) ? perpA : perpB;
                    }
                    else
                    {
                        rawDir = perpA;
                    }
                }
                else
                {
                    rawDir = CalcDodgeDirection(chargeCenter, nearestChargeDest, playerGrid);
                }
                DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, chargeCenter, preferPerpendicular: true);
                DodgeUrgent = true;
                ThreatDestination = nearestChargeDest;
                ThreatSkillName = $"Charge:{chargeCount}x{chargeSampleSkill}";
                ThreatSource = nearestChargeEntity;
                ThreatProgress = 0.85f;
                ThreatTimeRemainingMs = 180f;
                _lastChargeDodge = now;
                DodgesTriggered++;
            }

            // ── Layer 1b: Synchronized ranged volleys (e.g. White/Magic Eater Consuming Thrall packs) ──
            if (!DodgeUrgent &&
                (now - _lastVolleyDodge).TotalMilliseconds >= VolleyDodgeCooldownMs &&
                (volleyCount >= 2 || (volleyCount >= 1 && volleyHasEater && nearestVolleyDist <= 34f)))
            {
                var volleyCenter = volleySum / volleyCount;
                var rawDir = CalcDodgeDirection(volleyCenter, playerGrid, playerGrid);
                DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, volleyCenter, preferPerpendicular: true);
                DodgeUrgent = true;
                ThreatDestination = volleyCenter;
                ThreatSkillName = $"Volley:{volleyCount}x{volleySampleSkill}";
                ThreatSource = nearestVolleyEntity;
                ThreatProgress = 0.7f;
                ThreatTimeRemainingMs = 220f;
                _lastVolleyDodge = now;
                DodgesTriggered++;
            }

            // ── Layer 0b: Smart escape when standing in a confirmed ground-degen debuff ──
            // On maps with the "Burning Ground" map mod, patches cover ~30% of the floor.
            // Do NOT spam Q-dodge every 650ms at 98% HP while the player is already running through a patch;
            // ONLY trigger immediate escape if HP is actually dipping (<84%) OR player stood still on fire >=450ms!
            if (IsStandingInGroundDegen)
            {
                if (_groundDebuffFirstSeenAt == DateTime.MinValue)
                {
                    _groundDebuffFirstSeenAt = now;
                    _groundDebuffAnchorPos = playerGrid;
                }
                else if (Vector2.Distance(playerGrid, _groundDebuffAnchorPos) >= 5.5f)
                {
                    // Player is actively moving across ground — reset stationary timer so running isn't interrupted
                    _groundDebuffFirstSeenAt = now;
                    _groundDebuffAnchorPos = playerGrid;
                }

                var life0 = player.GetComponent<Life>();
                float hp0 = (life0 != null && life0.MaxHP > 0) ? life0.HPPercentage : 1f;
                bool stationaryOnFire = (now - _groundDebuffFirstSeenAt).TotalMilliseconds >= 450.0;
                // Passive map-mod patches (Desecrated/Burning/Caustic Ground) cover ~30% of the floor
                // and only tick ~1-2% HP/s — NEVER bounce back and forth at 70-95% HP (causes 90s loops
                // around Strongboxes!). Only dodge passive ground mods if HP actually drops < 65%.
                // Boss degens (Sirus/Exarch/Drowning) still react immediately below 86%.
                double debuffCdMs = IsPassiveMapGroundMod
                    ? 1400.0
                    : (hp0 < 0.86f ? GroundDebuffDodgeCooldownMs : GroundDebuffHighHpCooldownMs);
                bool shouldDodgeDebuff = IsPassiveMapGroundMod
                    ? (hp0 < 0.65f)
                    : (hp0 < 0.86f || (hp0 < 0.90f && stationaryOnFire));

                if (!DodgeUrgent &&
                    shouldDodgeDebuff &&
                    (now - _lastGroundDebuffDodge).TotalMilliseconds >= debuffCdMs)
                {
                    Vector2 dangerCenter = hazardCount > 0
                        ? hazardCentroidSum / hazardCount
                        : playerGrid;
                    Vector2 rawDir;
                    if (hazardCount > 0 && Vector2.Distance(playerGrid, dangerCenter) > 1f)
                        rawDir = Vector2.Normalize(playerGrid - dangerCenter);
                    else if (nearbyHostileCount > 0)
                        rawDir = Vector2.Normalize(playerGrid - (monsterClusterSum / nearbyHostileCount));
                    else if (wideHostileCount > 0)
                        rawDir = Vector2.Normalize(playerGrid - (wideMonsterClusterSum / wideHostileCount));
                    else
                        rawDir = Vector2.UnitX;

                    DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, dangerCenter);
                    DodgeUrgent = true;
                    ThreatDestination = dangerCenter;
                    ThreatSkillName = $"GroundDebuff:{ActiveGroundDebuffName}";
                    ThreatSource = null;
                    ThreatProgress = 1.0f;
                    ThreatTimeRemainingMs = 150f;
                    _lastGroundDebuffDodge = now;
                    _groundDebuffFirstSeenAt = now;
                    _groundDebuffAnchorPos = playerGrid;
                    DodgesTriggered++;
                }
            }
            else
            {
                _groundDebuffFirstSeenAt = DateTime.MinValue;
            }

            // ── Layer 4: Emergency HP-Spike / Steady Ground Degen Escape ──
            var life = player.GetComponent<Life>();
            if (life != null && life.MaxHP > 0)
            {
                float hpPct = life.HPPercentage;
                _hpHistory.Enqueue((now, hpPct, playerGrid));
                while (_hpHistory.Count > 0 && (now - _hpHistory.Peek().Time).TotalMilliseconds > HpDegenWindowMs)
                    _hpHistory.Dequeue();

                if (!DodgeUrgent && (now - _lastHpSpikeDodge).TotalMilliseconds >= HpSpikeCooldownMs && _hpHistory.Count >= 2)
                {
                    float maxRecent550 = hpPct;
                    float maxRecent1500 = hpPct;
                    Vector2 oldestPos = playerGrid;
                    bool gotOldest = false;
                    foreach (var sample in _hpHistory)
                    {
                        if (!gotOldest) { oldestPos = sample.Pos; gotOldest = true; }
                        if (sample.HpPct > maxRecent1500) maxRecent1500 = sample.HpPct;
                        if ((now - sample.Time).TotalMilliseconds <= HpSpikeWindowMs && sample.HpPct > maxRecent550)
                            maxRecent550 = sample.HpPct;
                    }

                    float drop550 = maxRecent550 - hpPct;
                    float drop1500 = maxRecent1500 - hpPct;
                    bool bigSpike = drop550 >= HpSpikeDropThreshold && hpPct < 0.80f;
                    bool dangerousDrain = hpPct < 0.55f && drop550 >= LowHpSustainedDropThreshold;
                    // Catch slow-to-medium ground degens (e.g. Burning Ground burning 7-11% per 1.5s)
                    // all the way down so the character NEVER silently burns from 25% -> 0% on empty ground!
                    bool steadyDegen = (hpPct < 0.78f && drop1500 >= 0.12f) ||
                                       (hpPct < 0.55f && drop1500 >= 0.07f) ||
                                       (hpPct < 0.35f && drop1500 >= 0.04f);

                    if (bigSpike || dangerousDrain || steadyDegen)
                    {
                        // Stamp player position (and nearby floor effects) as a temporary hazard zone
                        // so pathfinding & subsequent Explore ticks route around this degen patch!
                        if (steadyDegen || (nearbyHostileCount == 0 && wideHostileCount == 0))
                            StampHazardZone(playerGrid, 16f, 5.0, now);

                        Vector2 dangerCenter;
                        Vector2 rawDir;
                        if (hazardCount > 0)
                        {
                            dangerCenter = hazardCentroidSum / hazardCount;
                            var away = playerGrid - dangerCenter;
                            rawDir = away.Length() > 0.5f ? Vector2.Normalize(away) : new Vector2(1f, 0f);
                        }
                        else if (nearbyHostileCount > 0)
                        {
                            dangerCenter = monsterClusterSum / nearbyHostileCount;
                            var away = playerGrid - dangerCenter;
                            rawDir = away.Length() > 0.5f ? Vector2.Normalize(away) : new Vector2(1f, 0f);
                        }
                        else if (wideHostileCount > 0)
                        {
                            // Ranged attackers (35–58g) or emerging burrowers (not yet targetable):
                            // retreat strictly AWAY from the pack instead of blinking blind!
                            dangerCenter = wideMonsterClusterSum / wideHostileCount;
                            var away = playerGrid - dangerCenter;
                            rawDir = away.Length() > 0.5f ? Vector2.Normalize(away) : new Vector2(1f, 0f);
                        }
                        else
                        {
                            // Invisible ground vortex/puddle (0 mobs, 0 known hazards): step back toward
                            // where we came from (safe ground 1.5s ago); if stationary, 16-ray steering
                            // will pick the cleanest hazard-free walkable ray instead of a blind East step.
                            dangerCenter = playerGrid;
                            var backOut = oldestPos - playerGrid;
                            rawDir = backOut.Length() > 2.0f ? Vector2.Normalize(backOut) : Vector2.Zero;
                        }

                        DodgeDirection = PickWalkableEscapeDirection(pfGrid, playerGrid, rawDir, dangerCenter);
                        DodgeUrgent = true;
                        ThreatDestination = dangerCenter;
                        ThreatSkillName = (bigSpike || dangerousDrain)
                            ? $"HpSpike(-{drop550 * 100f:F0}%->hp={hpPct * 100f:F0}%)"
                            : $"HpDegen(-{drop1500 * 100f:F0}%/1.5s->hp={hpPct * 100f:F0}%)";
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
                {
                    _hazardDodgeTimes.Remove(id);
                    _hazardDodgeCounts.Remove(id);
                }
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

            // Exclude known benign/player effects first — EXCEPT true lethal ground/daemon effects
            // whose path may contain benign substrings (e.g. "SpawnerDaemon", "Water", "Chest").
            bool isPriorityLethal =
                path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("ChestDaemon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("GhostNova", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("FillGroundEffect", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Beacon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("ManaDonut", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("ManaSiphon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("ColdBeamRetaliation", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("FireProjectileRetaliation", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("VoodooDoll", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("HarvestBearBossVine", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("LivingCrystal", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("DrowningOrb", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("WaterOrb", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("WaterVortex", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("EASCorpseThornSlam", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("EASBloodSplashes", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Pustule", StringComparison.OrdinalIgnoreCase);
            if (!isPriorityLethal)
            {
                foreach (var safe in BenignEffectKeywords)
                    if (path.Contains(safe, StringComparison.OrdinalIgnoreCase))
                        return false;
            }

            // For Monster entities: MUST be ALIVE (never dodge dead monster corpses!) and ONLY
            // trigger as a Layer-2 proximity hazard for true Volatile/Bearer/Mirage/Detonator orbs.
            // Normal alive monsters are handled by Layer 1 (telegraphed casts) and their spawned
            // ground AoE / explosion Effects & Daemons.
            if (entity.Type == EntityType.Monster)
            {
                if (!entity.IsAlive || !entity.IsHostile) return false;
                if (path.Contains("LightningClone", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("LightningMirage", StringComparison.OrdinalIgnoreCase))
                {
                    return dist <= 15f;
                }
                if (path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("Bearer", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("MagmaBarrier", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("FlameBubble", StringComparison.OrdinalIgnoreCase))
                {
                    return dist <= 26f;
                }
                return false;
            }

            // Only consider Effects, Daemons, or Misc objects for ground hazards / explosions
            bool candidateType = entity.Type == EntityType.Effect ||
                                 entity.Type == EntityType.Daemon ||
                                 entity.Type == EntityType.MiscellaneousObjects;
            if (!candidateType) return false;

            // Real spawned Lightning Mirage clones only threaten at close detonation range (<= 15g)
            if (path.Contains("LightningClone", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("LightningMirage", StringComparison.OrdinalIgnoreCase))
            {
                return dist <= 15f;
            }

            // Volatile cores / Bearers / FlameBubbles explode fast — trigger within 26g
            if (path.Contains("Volatile", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Bearer", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("FlameBubble", StringComparison.OrdinalIgnoreCase))
            {
                return dist <= 26f;
            }

            // Delayed-detonation beams/beacons/orbs (ThreatSense-verified PoE lethal ground hazards)
            if (path.Contains("Beacon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("DrowningOrb", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("WaterOrb", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("WaterVortex", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("LivingCrystal", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("GlacialCage", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("VoodooDoll", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("HyperNova", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("PoisonBomb", StringComparison.OrdinalIgnoreCase))
            {
                return dist <= 24f;
            }

            if (path.Contains("ManaDonut", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("ManaSiphon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("SiphonAura", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("ColdBeamRetaliation", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("FireProjectileRetaliation", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("DevourerHole", StringComparison.OrdinalIgnoreCase))
            {
                return dist <= 22f;
            }

            if (path.Contains("EASCorpseThornSlam", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("EASBloodSplashes", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Pustule", StringComparison.OrdinalIgnoreCase))
            {
                return dist <= 22f;
            }

            // Persistent Harvest vine daemons only hurt at tight contact — never spam dodges from 22g!
            if (path.Contains("HarvestBearBossVine", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("VineDaemon", StringComparison.OrdinalIgnoreCase))
                return dist <= 10f;

            // Generic VisibleServerGroundEffect (e.g. Harvest vines/ground pools) — dodge within 14g
            if (path.Contains("VisibleServerGroundEffect", StringComparison.OrdinalIgnoreCase))
                return dist <= 14f;

            // Conqueror / boss ground fill effects (e.g. Veritania EyrieWhirl FillGroundEffect) — dodge within 18g
            if (path.Contains("FillGroundEffect", StringComparison.OrdinalIgnoreCase))
                return dist <= 18f;

            // Other ground explosions / AoE effects — trigger within 21g
            if (dist > 21f) return false;

            foreach (var kw in LethalHazardKeywords)
                if (path.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private static string ShortEntityName(Entity entity)
        {
            if (!string.IsNullOrEmpty(entity.RenderName) &&
                !string.Equals(entity.RenderName, "Daemon", StringComparison.OrdinalIgnoreCase))
                return entity.RenderName;
            var p = entity.Path ?? "?";
            int slash = p.LastIndexOf('/');
            var leaf = slash >= 0 && slash + 1 < p.Length ? p[(slash + 1)..] : p;
            if (string.Equals(leaf, "Daemon", StringComparison.OrdinalIgnoreCase) && slash > 0)
            {
                int prevSlash = p.LastIndexOf('/', slash - 1);
                return prevSlash >= 0 ? p[(prevSlash + 1)..] : p;
            }
            return leaf;
        }

        /// <summary>
        /// Context-steering escape picker (16 radial rays): picks the cleanest walkable direction
        /// avoiding walls (pfGrid >= 3), active ground hazard zones, and dense monster packs.
        /// </summary>
        private Vector2 PickWalkableEscapeDirection(int[][]? pfGrid, Vector2 playerPos,
            Vector2 preferredDir, Vector2 hazardCenter, bool preferPerpendicular = false)
        {
            bool hasPreference = preferredDir.LengthSquared() >= 0.001f;
            var baseDir = hasPreference ? Vector2.Normalize(preferredDir) : Vector2.UnitX;

            if (pfGrid == null || pfGrid.Length == 0)
                return baseDir;

            int rows = pfGrid.Length;
            int cols = pfGrid[0].Length;

            // For linear projectiles / charges, compute the incoming axis so we strictly reward
            // perpendicular sidesteps instead of blinking straight backwards down the projectile line.
            var fromHazard = playerPos - hazardCenter;
            bool hasAttackAxis = preferPerpendicular && fromHazard.LengthSquared() > 16f;
            var attackAxis = hasAttackAxis ? Vector2.Normalize(fromHazard) : Vector2.Zero;

            // 16 evenly-spaced context-steering rays (22.5° steps around baseDir)
            const int RayCount = 16;
            const float StepRad = (2f * MathF.PI) / RayCount;
            Vector2 bestDir = baseDir;
            float bestScore = float.MinValue;

            for (int ri = 0; ri < RayCount; ri++)
            {
                float angle = ri * StepRad;
                float c = MathF.Cos(angle);
                float s = MathF.Sin(angle);
                var dir = new Vector2(baseDir.X * c - baseDir.Y * s,
                                      baseDir.X * s + baseDir.Y * c);

                // Check landing walkability at 16g, 24g, and 32g (clear wide Burning Ground patches!)
                var landMid = playerPos + dir * 16f;
                var landFar = playerPos + dir * 24f;
                var landExtra = playerPos + dir * 32f;

                bool midWalkable = IsWalkable(pfGrid, rows, cols, landMid);
                bool farWalkable = IsWalkable(pfGrid, rows, cols, landFar);
                bool extraWalkable = IsWalkable(pfGrid, rows, cols, landExtra);
                if (!midWalkable && !farWalkable) continue;

                var testPos = extraWalkable ? landExtra : (farWalkable ? landFar : landMid);
                // Unified tactical safety scoring: considers walkability, ground hazards, AND ALL nearby mobs up to 85g
                var evalOpt = new TacticalSafety.EvalOptions
                {
                    PlayerPos = playerPos,
                    PreferredDir = hasPreference ? baseDir : Vector2.Zero,
                    HazardCenter = hazardCenter,
                    PreferPerpendicular = preferPerpendicular,
                    MobAvoidanceWeight = 1.35f,
                    HazardWeight = 2.6f,
                    RequireWalkLos = false,
                    MinWalkCell = 2,
                };
                float losBonus = Pathfinding.HasLineOfSight(pfGrid, playerPos, testPos) ? 6f : 0f;
                float score = TacticalSafety.EvaluateSpot(pfGrid, this, _nearbyMobPositions, testPos, angle * (180f / MathF.PI), extraWalkable ? 1.0f : 0.75f, in evalOpt)
                            + losBonus
                            + (farWalkable ? 4f : 0f);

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
            if (x < 0 || y < 0 || y >= rows || x >= pfGrid[y].Length) return false;
            return pfGrid[y][x] >= 3;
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
            _hazardDodgeCounts.Clear();
            _hazardZones.Clear();
            _hpHistory.Clear();
            IsStandingInGroundDegen = false;
            HasBleedOrCorruptedBlood = false;
            IsFrozen = false;
            IsIgnited = false;
            ActiveGroundDebuffName = "";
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
