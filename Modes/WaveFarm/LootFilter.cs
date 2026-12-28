using System.Numerics;
using AutoExile.Systems;

namespace AutoExile.Modes.WaveFarm
{
    /// <summary>
    /// Wraps LootSystem with directional awareness for wave farming.
    /// Forward loot is always grabbed. Backtrack loot only if above value threshold.
    /// Tracks pickup metrics for efficiency analysis.
    /// </summary>
    public class LootFilter
    {
        // ── Metrics ──
        public int PickupAttempts { get; private set; }
        public int PickupSuccesses { get; private set; }
        public int PickupsFailed { get; private set; }
        public float SuccessRate => PickupAttempts > 0 ? (float)PickupSuccesses / PickupAttempts : 0;

        private float _grabRadius = 95f;

        /// <summary>
        /// Find the nearest forward/nearby loot candidate (sorted nearest-first in LootSystem).
        /// Skips Gold piles completely — Gold auto-vacuums in PoE when running past.
        /// </summary>
        public LootCandidate? GetForwardLoot(LootSystem loot, Vector2 playerPos,
            DirectionTracker dir, float forwardAngle, ThreatSystem? threat = null)
        {
            foreach (var c in loot.Candidates)
            {
                if (c.IsGold) continue;

                var itemPos = c.Entity.GridPosNum;
                var dist = Vector2.Distance(playerPos, itemPos);

                // Never walk into an active ground hazard (Burning Ground / vortex / explosion) for loot
                if (threat != null && threat.IsPointInHazard(itemPos, 2f))
                    continue;

                // Sweep nearest-first inside grab radius, ahead of player, or any priority drop <= 160g
                if (dist <= _grabRadius ||
                    (c.AlwaysBacktrack && dist <= 160f) ||
                    dir.IsAhead(playerPos, itemPos, forwardAngle))
                    return c;
            }
            return null;
        }

        /// <summary>
        /// Find high-value loot or priority drops (Currency/DivCards/Threads)
        /// behind the player that justify backtracking. Never backtracks for Gold.
        /// When inDeliriumFog is true, limits backtrack radius so the fog wave stays alive!
        /// </summary>
        public LootCandidate? GetBacktrackLoot(LootSystem loot, Vector2 playerPos,
            DirectionTracker dir, float forwardAngle, double valueThreshold, ThreatSystem? threat = null,
            bool inDeliriumFog = false)
        {
            LootCandidate? best = null;
            double bestValue = valueThreshold;
            LootCandidate? nearestPriority = null;
            float nearestPriorityDist = float.MaxValue;
            float maxPriorityBacktrack = inDeliriumFog ? 58f : 180f;

            foreach (var c in loot.Candidates)
            {
                if (c.IsGold) continue;

                var itemPos = c.Entity.GridPosNum;
                var dist = Vector2.Distance(playerPos, itemPos);

                // Defer items sitting inside an active ground hazard until the hazard clears
                if (threat != null && threat.IsPointInHazard(itemPos, 2f))
                    continue;

                // Always backtrack for Currency, Divination Cards, Threads, and must-loot items
                // (capped tighter inside Delirium fog unless super valuable >= 15c)
                if (c.AlwaysBacktrack && (dist <= maxPriorityBacktrack || (inDeliriumFog && c.ChaosValue >= 15.0 && dist <= 130f)))
                {
                    if (dist < nearestPriorityDist)
                    {
                        nearestPriorityDist = dist;
                        nearestPriority = c;
                    }
                    continue;
                }

                if (inDeliriumFog && dist > 65f && c.ChaosValue < 15.0) continue;
                if (c.ChaosValue < valueThreshold) continue;

                // Only consider items that are behind us
                if (!dir.IsAhead(playerPos, itemPos, forwardAngle) && c.ChaosValue >= bestValue)
                {
                    bestValue = c.ChaosValue;
                    best = c;
                }
            }
            return nearestPriority ?? best;
        }

        /// <summary>Record a pickup attempt.</summary>
        public void RecordAttempt() => PickupAttempts++;

        /// <summary>Record a successful pickup.</summary>
        public void RecordSuccess() => PickupSuccesses++;

        /// <summary>Record a failed pickup.</summary>
        public void RecordFailure() => PickupsFailed++;

        /// <summary>Restore counters from a snapshot (zone state cache).</summary>
        public void RestoreCounters(int attempts, int successes, int failures)
        {
            PickupAttempts = attempts;
            PickupSuccesses = successes;
            PickupsFailed = failures;
        }

        public void Reset()
        {
            PickupAttempts = 0;
            PickupSuccesses = 0;
            PickupsFailed = 0;
        }
    }
}
