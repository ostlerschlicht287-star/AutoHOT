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

        private float _grabRadius = 55f;

        /// <summary>
        /// Find the best forward loot candidate (ahead of player or within grab radius).
        /// Skips Gold piles completely — Gold auto-vacuums in PoE when running past,
        /// so detouring for Gold only slows mapping and causes back-and-forth oscillation.
        /// </summary>
        public LootCandidate? GetForwardLoot(LootSystem loot, Vector2 playerPos,
            DirectionTracker dir, float forwardAngle, ThreatSystem? threat = null)
        {
            LootCandidate? firstRegular = null;
            foreach (var c in loot.Candidates)
            {
                if (c.IsGold) continue;

                var itemPos = c.Entity.GridPosNum;
                var dist = Vector2.Distance(playerPos, itemPos);

                // Never walk into an active ground hazard (Burning Ground / vortex / explosion) for loot
                if (threat != null && threat.IsPointInHazard(itemPos, 2f))
                    continue;

                // Always prioritize Maps/Waystones/Currency/DivCards/Threads ahead of filler items
                if (c.AlwaysBacktrack && dist <= 120f)
                    return c;

                if (firstRegular == null && (dist <= _grabRadius || dir.IsAhead(playerPos, itemPos, forwardAngle)))
                    firstRegular = c;
            }
            return firstRegular;
        }

        /// <summary>
        /// Find high-value loot or priority drops (Currency/DivCards/Threads)
        /// behind the player that justify backtracking. Never backtracks for Gold.
        /// </summary>
        public LootCandidate? GetBacktrackLoot(LootSystem loot, Vector2 playerPos,
            DirectionTracker dir, float forwardAngle, double valueThreshold, ThreatSystem? threat = null)
        {
            LootCandidate? best = null;
            double bestValue = valueThreshold;
            LootCandidate? nearestPriority = null;
            float nearestPriorityDist = float.MaxValue;

            foreach (var c in loot.Candidates)
            {
                if (c.IsGold) continue;

                var itemPos = c.Entity.GridPosNum;
                var dist = Vector2.Distance(playerPos, itemPos);

                // Defer items sitting inside an active ground hazard until the hazard clears
                if (threat != null && threat.IsPointInHazard(itemPos, 2f))
                    continue;

                // Always backtrack for Currency, Divination Cards, Threads, and must-loot items
                if (c.AlwaysBacktrack && dist <= 140f)
                {
                    if (dist < nearestPriorityDist)
                    {
                        nearestPriorityDist = dist;
                        nearestPriority = c;
                    }
                    continue;
                }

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
