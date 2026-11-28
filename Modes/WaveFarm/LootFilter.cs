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
        private const float GoldGrabRadius = 85f;

        /// <summary>
        /// Find the best forward loot candidate (ahead of player or within grab radius).
        /// Prioritizes real items (Currency, Divination Cards, Threads, etc.) over Gold piles
        /// so the bot never runs past a drop to chase Gold.
        /// </summary>
        public LootCandidate? GetForwardLoot(LootSystem loot, Vector2 playerPos,
            DirectionTracker dir, float forwardAngle)
        {
            LootCandidate? goldFallback = null;
            foreach (var c in loot.Candidates)
            {
                var itemPos = c.Entity.GridPosNum;
                var dist = Vector2.Distance(playerPos, itemPos);

                if (c.IsGold)
                {
                    if (goldFallback == null && (dist <= GoldGrabRadius || dir.IsAhead(playerPos, itemPos, forwardAngle)))
                        goldFallback = c;
                    continue;
                }

                if (dist <= _grabRadius)
                    return c;

                // Always grab visible priority drops (Currency/DivCards/Threads) within reasonable screen range
                if (c.AlwaysBacktrack && dist <= 120f)
                    return c;

                // Otherwise must be ahead
                if (dir.IsAhead(playerPos, itemPos, forwardAngle))
                    return c;
            }
            return goldFallback;
        }

        /// <summary>
        /// Find high-value loot, priority drops (Currency/DivCards/Threads), or nearby Gold
        /// behind the player that justifies backtracking.
        /// </summary>
        public LootCandidate? GetBacktrackLoot(LootSystem loot, Vector2 playerPos,
            DirectionTracker dir, float forwardAngle, double valueThreshold)
        {
            LootCandidate? best = null;
            double bestValue = valueThreshold;
            LootCandidate? nearestPriority = null;
            float nearestPriorityDist = float.MaxValue;
            LootCandidate? nearestGold = null;
            float nearestGoldDist = float.MaxValue;

            foreach (var c in loot.Candidates)
            {
                var itemPos = c.Entity.GridPosNum;
                var dist = Vector2.Distance(playerPos, itemPos);

                if (c.IsGold && dist <= GoldGrabRadius && dist < nearestGoldDist)
                {
                    nearestGoldDist = dist;
                    nearestGold = c;
                    continue;
                }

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
            return nearestPriority ?? best ?? nearestGold;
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
