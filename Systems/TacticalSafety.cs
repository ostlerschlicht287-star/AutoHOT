using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Unified Tactical Safety Field shared across TryDodge, ThreatSystem, CombatSystem (RangedKite),
    /// and mechanics (e.g. Harvest stand-off). Evaluates candidate positions against walkability,
    /// wall clearance, ALL nearby hostile monsters (including emerging burrowers), ground hazard zones,
    /// incoming attack axis (perpendicularity for volleys/charges), and optional firing line-of-sight.
    ///
    /// Guarantees that emergency blinks and kite steps NEVER jump blindly into a melee pack or fire puddle.
    /// </summary>
    public static class TacticalSafety
    {
        public readonly struct EvalOptions
        {
            public Vector2 PlayerPos { get; init; }
            public Vector2 PreferredDir { get; init; }
            public Vector2 HazardCenter { get; init; }
            public bool PreferPerpendicular { get; init; }
            public Vector2? FiringTarget { get; init; }
            public int[][]? TargetingGrid { get; init; }
            public Vector2? LeashAnchor { get; init; }
            public float LeashRadius { get; init; }
            /// <summary>Weight multiplier for monster clearance (higher for glass-cannon ranged builds).</summary>
            public float MobAvoidanceWeight { get; init; }
            /// <summary>Weight multiplier for ground hazard zones.</summary>
            public float HazardWeight { get; init; }
            /// <summary>Require direct walkable LOS from PlayerPos to candidate.</summary>
            public bool RequireWalkLos { get; init; }
            /// <summary>Minimum pfGrid walkability cell value (2 = walkable edge, 3 = clean open floor).</summary>
            public int MinWalkCell { get; init; }
            /// <summary>Optional caller penalty (e.g., avoid unrevealed fog-of-war or unclaimed Shrine packs).</summary>
            public Func<Vector2, float>? ExtraPenalty { get; init; }
        }

        /// <summary>
        /// Score a single candidate grid position. Returns float.MinValue if invalid / unwalkable / outside leash.
        /// </summary>
        public static float EvaluateSpot(
            int[][]? pfGrid,
            ThreatSystem? threats,
            IReadOnlyList<Vector2>? mobPositions,
            Vector2 cand,
            float angleOffsetDeg,
            float distScale,
            in EvalOptions opt)
        {
            if (opt.LeashAnchor.HasValue && opt.LeashRadius > 0f &&
                Vector2.Distance(cand, opt.LeashAnchor.Value) > opt.LeashRadius)
            {
                return float.MinValue;
            }

            int cellVal = 3;
            if (pfGrid != null && pfGrid.Length > 0 && pfGrid[0].Length > 0)
            {
                int cx = (int)cand.X;
                int cy = (int)cand.Y;
                if (cy < 0 || cy >= pfGrid.Length || cx < 0 || cx >= pfGrid[cy].Length)
                    return float.MinValue;

                cellVal = pfGrid[cy][cx];
                int minCell = opt.MinWalkCell > 0 ? opt.MinWalkCell : 2;
                if (cellVal < minCell)
                    return float.MinValue;

                if (opt.RequireWalkLos && !Pathfinding.HasLineOfSight(pfGrid, opt.PlayerPos, cand))
                    return float.MinValue;
            }

            float mobWeight = opt.MobAvoidanceWeight > 0f ? opt.MobAvoidanceWeight : 1.0f;
            float hazWeight = opt.HazardWeight > 0f ? opt.HazardWeight : 2.5f;

            // 1. Monster clearance & crowd avoidance (CRITICAL: never blink or kite into melee mobs!)
            float mobScore = 0f;
            float minMobDist = float.MaxValue;
            if (mobPositions != null && mobPositions.Count > 0)
            {
                int meleeMobs14 = 0;
                int closeMobs22 = 0;
                for (int i = 0; i < mobPositions.Count; i++)
                {
                    float md = Vector2.Distance(cand, mobPositions[i]);
                    if (md < minMobDist) minMobDist = md;
                    if (md < 14f) meleeMobs14++;
                    else if (md < 22f) closeMobs22++;
                }

                // Strongly reward clearance up to 36g and heavily punish landing inside melee range (< 14g)
                mobScore = MathF.Min(minMobDist, 36f) * 2.2f
                         - meleeMobs14 * 16.0f
                         - closeMobs22 * 6.5f;
                if (minMobDist < 10f)
                    mobScore -= (10f - minMobDist) * 4.5f;
                mobScore *= mobWeight;
            }

            // 2. Ground hazard penalty (check 1/3, 2/3, AND landing spot so steps/blinks never clip through fire)
            float hazardPenalty = 0f;
            if (threats != null)
            {
                var p1 = Vector2.Lerp(opt.PlayerPos, cand, 0.33f);
                var p2 = Vector2.Lerp(opt.PlayerPos, cand, 0.66f);
                hazardPenalty = (threats.GetHazardPenalty(p1) * 0.35f +
                                 threats.GetHazardPenalty(p2) * 0.50f +
                                 threats.GetHazardPenalty(cand) * 1.35f) * hazWeight;
            }

            // 3. Geometry: perpendicular sidestep for linear volleys/charges, or distance from hazard center
            float geomScore = 0f;
            var stepVec = cand - opt.PlayerPos;
            var stepDir = stepVec.LengthSquared() > 0.01f ? Vector2.Normalize(stepVec) : Vector2.UnitX;

            if (opt.PreferPerpendicular && opt.HazardCenter != Vector2.Zero)
            {
                var fromHazard = opt.PlayerPos - opt.HazardCenter;
                if (fromHazard.LengthSquared() > 16f)
                {
                    var attackAxis = Vector2.Normalize(fromHazard);
                    float perpFactor = 1f - MathF.Abs(Vector2.Dot(stepDir, attackAxis));
                    geomScore += perpFactor * 26f;
                }
            }
            else if (opt.HazardCenter != Vector2.Zero && opt.HazardCenter != opt.PlayerPos)
            {
                float distFromHaz = Vector2.Distance(cand, opt.HazardCenter);
                geomScore += MathF.Min(distFromHaz, 40f) * 0.45f;
            }

            if (opt.PreferredDir.LengthSquared() > 0.01f)
                geomScore += Vector2.Dot(stepDir, Vector2.Normalize(opt.PreferredDir)) * 10f;

            // 4. Optional firing LOS bonus (reduced when surrounded so survival always wins over DPS)
            float losBonus = 0f;
            if (opt.FiringTarget.HasValue)
            {
                var tgt = opt.FiringTarget.Value;
                bool hasLos = opt.TargetingGrid == null || Pathfinding.HasTargetingLOS(
                    opt.TargetingGrid, (int)cand.X, (int)cand.Y, (int)tgt.X, (int)tgt.Y);
                if (hasLos)
                    losBonus = minMobDist < 18f ? 3f : 12f;
            }

            // 5. Open floor preference & slight preference for full stride + small angle deviation
            float floorBonus = cellVal >= 3 ? 10f : 0f;
            float strideBonus = distScale * 4f - MathF.Abs(angleOffsetDeg) * 0.06f;
            float extraPenalty = opt.ExtraPenalty?.Invoke(cand) ?? 0f;

            return mobScore + geomScore + losBonus + floorBonus + strideBonus - hazardPenalty - extraPenalty;
        }

        private static readonly float[] FanAnglesDeg =
            { 0f, 25f, -25f, 50f, -50f, 75f, -75f, 100f, -100f, 130f, -130f, 155f, -155f, 180f };

        private static readonly float[] DistScales = { 1.0f, 0.72f };

        /// <summary>
        /// Search a full 360° fan around PreferredDir at 2 distance scales and return the safest spot.
        /// </summary>
        public static Vector2? FindSafestSpot(
            int[][]? pfGrid,
            ThreatSystem? threats,
            IReadOnlyList<Vector2>? mobPositions,
            float baseDist,
            in EvalOptions opt)
        {
            var baseDir = opt.PreferredDir.LengthSquared() > 0.01f
                ? Vector2.Normalize(opt.PreferredDir)
                : Vector2.UnitX;

            Vector2? bestSpot = null;
            float bestScore = float.MinValue;

            foreach (float scale in DistScales)
            {
                float d = baseDist * scale;
                foreach (float deg in FanAnglesDeg)
                {
                    float rad = deg * (MathF.PI / 180f);
                    float c = MathF.Cos(rad);
                    float s = MathF.Sin(rad);
                    var dir = new Vector2(baseDir.X * c - baseDir.Y * s, baseDir.X * s + baseDir.Y * c);
                    var cand = opt.PlayerPos + dir * d;

                    float score = EvaluateSpot(pfGrid, threats, mobPositions, cand, deg, scale, in opt);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSpot = cand;
                    }
                }
            }

            return bestSpot;
        }
    }
}
