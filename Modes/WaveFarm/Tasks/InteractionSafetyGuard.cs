using System.Numerics;
using AutoExile.Systems;
using ExileCore;
using ExileCore.Shared.Enums;

namespace AutoExile.Modes.WaveFarm.Tasks
{
    /// <summary>
    /// Zero-allocation per-tick safety snapshot shared by Combat, WorldActivation,
    /// LootPickup, CooperativeRoute, and Explore. Eliminates redundant OnlyValidEntities
    /// loops across tasks and enforces one consistent survival contract everywhere.
    /// </summary>
    public readonly struct WorldThreatSnapshot
    {
        public bool HasNearbyHostile { get; init; }
        public bool HasCloseHostile { get; init; }
        public bool HasMeleeAmbush { get; init; }
        public float NearestLiveMobDist { get; init; }
        public Vector2 NearestLiveMobPos { get; init; }
        public int LiveHostileCount { get; init; }
        public bool IsGroundUnsafe { get; init; }
        public bool PostDodgeCooldown { get; init; }
        public float EffectiveHpPercent { get; init; }
        public bool DodgeUrgent { get; init; }

        /// <summary>Safe to start or continue a Strongbox / risky world object activation.</summary>
        public bool SafeForWorldClick { get; init; }

        /// <summary>Safe to immediately grab an Eldritch Altar or Shrine (instant buff/UI click).</summary>
        public bool SafeForQuickClick { get; init; }

        /// <summary>Safe to start or continue a ground item or Gold pickup.</summary>
        public bool SafeForLoot { get; init; }

        /// <summary>True when an in-progress Strongbox click MUST be aborted immediately.</summary>
        public bool ShouldAbortWorldClick { get; init; }

        /// <summary>True when an in-progress Shrine/Altar click MUST be aborted immediately.</summary>
        public bool ShouldAbortQuickClick { get; init; }

        /// <summary>True when an in-progress Loot OR Gold pickup MUST be aborted immediately.</summary>
        public bool ShouldAbortLootOrGold { get; init; }
    }

    /// <summary>
    /// Computes the shared per-tick WorldThreatSnapshot in a single pass over OnlyValidEntities
    /// and fixes the ranged exploration blind spot when packs emerge between throttled scans.
    /// </summary>
    public static class InteractionSafetyGuard
    {
        public static WorldThreatSnapshot Capture(
            BotContext ctx,
            Vector2 playerPos,
            bool isRanged,
            DateTime lastDodgeTime)
        {
            var gc = ctx.Game;
            // Crisp thresholds for fast bow mapping:
            // - Shrines & Eldritch Altars grab IMMEDIATELY on sight (never blocked by normal nearby mobs!)
            // - Strongboxes only pause if mobs are directly crowding the box (<= 24g)
            // - Loot pauses only for real close threats (<= 28g) instead of screen-edge stragglers
            float nearbyRange = isRanged ? 48f : 26f;
            float boxClearRange = isRanged ? 38f : 20f;
            float closeRange = isRanged ? 38f : 12f;
            float meleeAmbushRange = isRanged ? 30f : 9f;

            bool hasNearby = false;
            bool hasBoxThreat = false;
            bool hasClose = false;
            bool hasAmbush = false;
            float nearestDist = float.MaxValue;
            Vector2 nearestPos = Vector2.Zero;
            int hostileCount = 0;

            var entities = gc?.EntityListWrapper?.OnlyValidEntities;
            if (entities != null)
            {
                foreach (var m in entities)
                {
                    if (m == null || !m.IsValid || m.Type != EntityType.Monster) continue;
                    if (!m.IsAlive || !m.IsHostile) continue;
                    var mPos = m.GridPosNum;
                    float dist = Vector2.Distance(playerPos, mPos);
                    // Emerging/burrowed (!IsTargetable) monsters can still attack or erupt point-blank;
                    // count them as ambush/close threat within 26g so Explore/Loot never walk onto them.
                    if (!m.IsTargetable)
                    {
                        if (dist <= 26f)
                        {
                            if (dist < nearestDist)
                            {
                                nearestDist = dist;
                                nearestPos = mPos;
                            }
                            hasNearby = true;
                            hostileCount++;
                            hasClose = true;
                            if (dist <= meleeAmbushRange)
                                hasAmbush = true;
                        }
                        continue;
                    }
                    if (CombatSystem.IsMonsterInvulnerable(m)) continue;

                    if (dist < nearestDist)
                    {
                        nearestDist = dist;
                        nearestPos = mPos;
                    }
                    if (dist <= nearbyRange)
                    {
                        hasNearby = true;
                        hostileCount++;
                        if (dist <= boxClearRange)
                            hasBoxThreat = true;
                        if (dist <= closeRange)
                        {
                            hasClose = true;
                            if (dist <= meleeAmbushRange)
                                hasAmbush = true;
                        }
                    }
                }
            }

            // Fix ranged "Exploring" blind spot: if a newly emerged pack is within 68g while
            // CombatSystem still thinks !InCombat or NearbyMonsterCount == 0 (between throttled scans),
            // invalidate immediately so we never walk blindly into melee packs!
            if ((isRanged && nearestDist <= 68f && !ctx.Combat.InCombat) ||
                (nearestDist <= 38f && ctx.Combat.NearbyMonsterCount == 0))
            {
                ctx.Combat.InvalidateThreatScan();
            }

            float hp = ctx.Combat.EffectiveHpPercent;
            bool dodgeUrgent = ctx.Threat.DodgeUrgent;
            // Passive map-mod patches (Burning/Desecrated/Caustic Ground) must NOT abort Strongboxes,
            // Shrines, or Loot at 70-100% HP; only treat them as unsafe when HP drops below 68%.
            bool groundDegenDangerous = ctx.Threat.IsStandingInGroundDegen &&
                (!ctx.Threat.IsPassiveMapGroundMod || hp < 0.68f);
            bool groundUnsafe = groundDegenDangerous || ctx.Threat.IsPointInHazard(playerPos, 2f);
            bool postDodgeCooldown = (DateTime.Now - lastDodgeTime).TotalSeconds < 0.45;
            bool postDodgeLootCooldown = (DateTime.Now - lastDodgeTime).TotalSeconds < 0.18;

            bool hpOkQuick = hp >= 0.62f;
            bool hpOkWorld = hp >= (isRanged ? 0.76f : 0.68f);
            bool hpOkLoot = hp >= (isRanged ? 0.78f : 0.72f);

            // Shrines & Eldritch Altars are instant 1-click buffs — ALWAYS grab them immediately on sight
            // unless standing in lethal ground hazard, mid-dodge, or critically low HP (<62%).
            bool safeQuick = !groundUnsafe && !dodgeUrgent && hpOkQuick;
            bool safeWorld = !hasBoxThreat && !groundUnsafe && !postDodgeCooldown && !dodgeUrgent && hpOkWorld;
            bool ignitedUnsafe = ctx.Threat.IsIgnited && hp < 0.88f;
            bool lootHostilesUnsafe = isRanged
                ? (nearestDist <= 36f)
                : (hostileCount >= 3 && nearestDist <= 22f);
            bool safeLoot = !hasAmbush && !lootHostilesUnsafe && !groundUnsafe && !ignitedUnsafe && !postDodgeLootCooldown && !dodgeUrgent && hpOkLoot;

            // Shrines & Eldritch Altars are instant 1-click buffs — NEVER cancel them mid-click
            // at healthy HP (>= 72%) just because a distant Volatile/AoE pulsed dodgeUrgent;
            // only abort when HP actually drops dangerously low or ground degen is lethal.
            bool abortQuick = (groundUnsafe && hp < 0.72f) || (dodgeUrgent && hp < 0.72f) || hp < 0.54f;

            bool abortWorld = hasAmbush || hasClose || groundUnsafe || dodgeUrgent ||
                              (isRanged && hp < 0.72f) ||
                              (!isRanged && hp < 0.65f);

            bool abortLoot = hasAmbush || ignitedUnsafe || dodgeUrgent ||
                             (groundUnsafe && (hp < 0.85f || nearestDist < 30f || groundDegenDangerous)) ||
                             (isRanged && (hasClose || hp < 0.75f)) ||
                             (!isRanged && (hp < 0.65f || (hasClose && hp < 0.85f) || (hostileCount >= 4 && nearestDist <= 16f)));

            return new WorldThreatSnapshot
            {
                HasNearbyHostile = hasNearby,
                HasCloseHostile = hasClose,
                HasMeleeAmbush = hasAmbush,
                NearestLiveMobDist = nearestDist,
                NearestLiveMobPos = nearestPos,
                LiveHostileCount = hostileCount,
                IsGroundUnsafe = groundUnsafe,
                PostDodgeCooldown = postDodgeCooldown,
                EffectiveHpPercent = hp,
                DodgeUrgent = dodgeUrgent,
                SafeForWorldClick = safeWorld,
                SafeForQuickClick = safeQuick,
                SafeForLoot = safeLoot,
                ShouldAbortWorldClick = abortWorld,
                ShouldAbortQuickClick = abortQuick,
                ShouldAbortLootOrGold = abortLoot,
            };
        }

        /// <summary>
        /// Checks whether a world object (Shrine, Strongbox, Altar) is inside a ground hazard
        /// or closely guarded by live hostile monsters.
        /// </summary>
        public static bool IsPointGuarded(
            GameController gc,
            Vector2 point,
            float guardRadius,
            ThreatSystem threat,
            bool checkHostiles)
        {
            if (threat.IsPointInHazard(point, 4f))
                return true;

            if (!checkHostiles || gc?.EntityListWrapper?.OnlyValidEntities == null)
                return false;

            foreach (var m in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (m == null || !m.IsValid || m.Type != EntityType.Monster) continue;
                if (!m.IsAlive || !m.IsHostile || !m.IsTargetable) continue;
                if (CombatSystem.IsMonsterInvulnerable(m)) continue;
                if (Vector2.Distance(point, m.GridPosNum) <= guardRadius)
                    return true;
            }
            return false;
        }
    }
}
