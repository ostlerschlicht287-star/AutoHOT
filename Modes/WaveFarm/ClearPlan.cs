using System.Numerics;
using AutoExile.Systems;

namespace AutoExile.Modes.WaveFarm
{
    /// <summary>
    /// Region-based map clearing with observer set-cover.
    ///
    /// Every ExplorationMap Region (the 80×80 colored blocks on the overlay) is a
    /// unit to observe. We don't walk into each one — the network bubble (~180g)
    /// covers whatever is within its observation radius from an adjacent point.
    /// At each step we pick the observer point that brings the most still-pending
    /// regions inside the bubble, navigate there, dwell briefly, then recompute.
    ///
    /// **Observation ≠ killing.** Once a region has been inside the bubble for
    /// <see cref="DwellSeconds"/> it's retired from the queue regardless of what's
    /// in it. Combat is WaveTick's job: pack-engagement takes over whenever InCombat
    /// triggers as we walk between observers. Stragglers that never came into
    /// combat range are handled by WaveTick's post-observation hunt phase once
    /// every region has been observed.
    ///
    /// Loot that drops AFTER a region is retired still gets picked up by the
    /// normal P1/P3 loot priorities — "retired" only means "not in the nav queue".
    /// </summary>
    public class ClearPlan
    {
        private const float DwellSeconds = 0.12f;     // quick "was in bubble" confirmation
        private const float ArriveRadius = 32f;       // "reached" observer point (faster turn-around)
        private const double PlanStallSeconds = 6.5;  // per-observer stall threshold (also reset while closing distance)
        private const double BossRushStallSeconds = 5.5; // skip stuck corners quickly during boss rush
        private const int MaxConsecutiveStalls = 8;   // skip problematic corners without dropping the whole map
        private const int BossRushMaxConsecutiveStalls = 6;
        private const int MinRegionCellCount = 50;    // ignore tiny pockets
        private const float ObservationFloor = 65f;   // clamp: never drop observer radius below this
        private const float BossRushObservationFloor = 95f;
        private const float AlreadySeenRatio = 0.60f; // pre-seen edge pockets start visited (no 97% corner grind)

        private class RegionEntry
        {
            public int Index;
            public Vector2 Center;           // snapped-to-walkable centroid
            public float BoundingRadius;    // farthest cell from raw centroid
            public float ObservationRadius; // max distance for bubble to fully cover the region
            public DateTime DwellStart;     // MinValue = not dwelling
            public bool Visited;
        }

        private readonly Dictionary<int, RegionEntry> _regions = new();
        private readonly HashSet<int> _blockedObservers = new();
        private readonly HashSet<int> _persistedBlockedObservers = new();
        private uint _persistedBlockedHash;
        private Vector2? _currentObserver;
        private int _currentObserverRegionIndex = -1;
        private float _bestDistToObserver = float.MaxValue;
        private DateTime _planLastProgress = DateTime.MinValue;
        private int _consecutiveStalls;
        private int _consecutiveSkips;
        private bool _clearedBlockedOnce;
        private uint _zoneHash;
        private bool _initialized;
        private Vector2 _spawnPos;
        private Vector2 _mapCenter;
        private float _maxCenterDist = 1f;
        private bool _prioritizeBoss;

        public bool IsInitialized => _initialized;
        public bool IsComplete => _initialized && PendingCount == 0;
        public Vector2? CurrentTarget => _currentObserver;
        public int RemainingCount => PendingCount;
        public int VisitedCount => CountVisited();
        public int TotalCount => _regions.Count;
        public string Status { get; private set; } = "";

        private int PendingCount
        {
            get
            {
                int n = 0;
                foreach (var r in _regions.Values) if (!r.Visited) n++;
                return n;
            }
        }

        private int CountVisited()
        {
            int n = 0;
            foreach (var r in _regions.Values) if (r.Visited) n++;
            return n;
        }

        public void Initialize(BotContext ctx, Vector2? spawnPos = null, bool prioritizeBoss = false)
        {
            var gc = ctx.Game;
            var currentHash = gc?.IngameState?.Data?.CurrentAreaHash ?? 0;
            if (_initialized && currentHash == _zoneHash && PendingCount > 0) return;

            Reset();
            _zoneHash = currentHash;
            // Restore blocked corners when re-entering the SAME map instance after a death portal
            if (_zoneHash != 0 && _zoneHash == _persistedBlockedHash)
            {
                foreach (var idx in _persistedBlockedObservers)
                    _blockedObservers.Add(idx);
            }
            else
            {
                _persistedBlockedHash = _zoneHash;
                _persistedBlockedObservers.Clear();
            }
            _prioritizeBoss = prioritizeBoss;
            _spawnPos = spawnPos ?? (gc?.Player != null
                ? new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y)
                : Vector2.Zero);

            if (!ctx.Exploration.IsInitialized) return;
            var blob = ctx.Exploration.ActiveBlob;
            if (blob == null || blob.Regions.Count == 0) return;

            foreach (var region in blob.Regions)
            {
                if (region.CellCount < MinRegionCellCount) continue;
                if (ctx.Exploration.FailedRegions.Contains(region.Index)) continue;

                // Region bounding radius: farthest cell from centroid.
                float maxDistSq = 0f;
                foreach (var cell in region.Cells)
                {
                    float dx = cell.X - region.Center.X;
                    float dy = cell.Y - region.Center.Y;
                    float d = dx * dx + dy * dy;
                    if (d > maxDistSq) maxDistSq = d;
                }
                float boundRadius = MathF.Sqrt(maxDistSq);

                // Snap the observation point to actual walkable terrain — the raw
                // centroid can land on a wall for oddly-shaped regions.
                var snappedCenter = ctx.Exploration.SnapToActiveBlob(region.Center, 120f) ?? region.Center;

                // In boss-priority mode on the main map blob, Data.TileEntities (~380g) and
                // MinimapIcons (~250g+) already spot bosses/doors from far away, so wide 220g hops
                // sweep the map 2-3x faster. Inside a Boss Arena / side blob (blob.Id != 0 or <= 12
                // regions), use a tight 45g bubble so we actually walk to dormant bosses like Tolman!
                bool isSmallArena = ctx.Exploration.ActiveBlobIndex > 0 || blob.Regions.Count <= 12;
                bool isRanged = string.Equals(ctx.Settings?.Build?.DefaultPositioning?.Value, "Ranged", StringComparison.OrdinalIgnoreCase);
                var effectiveBubble = isSmallArena
                    ? 45f
                    : (_prioritizeBoss ? 300f : (isRanged ? 245f : 230f));
                var obsFloor = isSmallArena
                    ? 25f
                    : (_prioritizeBoss ? BossRushObservationFloor : (isRanged ? 105f : 95f));
                var obsRadius = MathF.Max(obsFloor, effectiveBubble - boundRadius);

                _regions[region.Index] = new RegionEntry
                {
                    Index = region.Index,
                    Center = snappedCenter,
                    BoundingRadius = boundRadius,
                    ObservationRadius = obsRadius,
                    DwellStart = DateTime.MinValue,
                    Visited = region.ExploredRatio > AlreadySeenRatio,
                };
            }

            _initialized = true;
            _planLastProgress = DateTime.Now;
            _consecutiveStalls = 0;
            _consecutiveSkips = 0;
            _clearedBlockedOnce = false;

            // Compute map centroid & max radius for two-phase PerimeterFirst -> InwardSweep routing
            if (_regions.Count > 0)
            {
                Vector2 sum = Vector2.Zero;
                foreach (var r in _regions.Values) sum += r.Center;
                _mapCenter = sum / _regions.Count;
                float maxD = 1f;
                foreach (var r in _regions.Values)
                {
                    float dc = Vector2.Distance(r.Center, _mapCenter);
                    if (dc > maxD) maxD = dc;
                }
                _maxCenterDist = maxD;
            }
            else
            {
                _mapCenter = _spawnPos;
                _maxCenterDist = 1f;
            }
            bool logSmallArena = ctx.Exploration.ActiveBlobIndex > 0 || blob.Regions.Count <= 12;
            bool logRanged = string.Equals(ctx.Settings?.Build?.DefaultPositioning?.Value, "Ranged", StringComparison.OrdinalIgnoreCase);
            var modeTag = logSmallArena ? "boss-arena" : (_prioritizeBoss ? "boss-priority" : "full-clear");
            var logBubble = logSmallArena ? 45f : (_prioritizeBoss ? 300f : (logRanged ? 245f : 230f));
            ctx.Log($"[ClearPlan] Initialized ({modeTag}): {PendingCount} pending of {_regions.Count} regions (bubble={logBubble:F0}g)");
        }

        /// <summary>Reset global stall timer while the bot is legitimately busy with combat,
        /// mechanics (Augury/Essence), or looting so ClearPlan never abandons unexplored regions.</summary>
        public void TouchProgress()
        {
            if (_initialized)
                _planLastProgress = DateTime.Now;
        }

        public void Update(BotContext ctx, Vector2 playerPos)
        {
            if (!_initialized) return;

            // Actively closing distance toward the current observer IS real progress — never falsely
            // stall while walking 350-450g across an open map like Dunes to the next pending region.
            if (_currentObserver.HasValue)
            {
                float curDistToObs = Vector2.Distance(playerPos, _currentObserver.Value);
                if (curDistToObs < _bestDistToObserver - 16f)
                {
                    _bestDistToObserver = curDistToObs;
                    _planLastProgress = DateTime.Now;
                }
            }

            // Never count a stall when no observer has even been picked yet (e.g., right after
            // zone settle or a death re-entry). Pick one first and give it a fresh progress clock!
            if (!_currentObserver.HasValue && PendingCount > 0)
            {
                PickNextObserver(playerPos);
                if (!_currentObserver.HasValue && _blockedObservers.Count > 0)
                {
                    if (!_clearedBlockedOnce && _consecutiveSkips < Math.Max(6, PendingCount))
                    {
                        _clearedBlockedOnce = true;
                        _blockedObservers.Clear();
                        _persistedBlockedObservers.Clear();
                        PickNextObserver(playerPos);
                    }
                    else
                    {
                        int abandoned = PendingCount;
                        foreach (var r in _regions.Values) if (!r.Visited) r.Visited = true;
                        _currentObserver = null;
                        _currentObserverRegionIndex = -1;
                        _bestDistToObserver = float.MaxValue;
                        Status = "unreachable observers exhausted — finishing plan";
                        ctx.Log($"[ClearPlan] All remaining {abandoned} observer(s) unreachable (skips={_consecutiveSkips}) — finishing plan cleanly");
                        return;
                    }
                }
                if (_currentObserver.HasValue)
                {
                    _bestDistToObserver = Vector2.Distance(playerPos, _currentObserver.Value);
                    _planLastProgress = DateTime.Now;
                    return;
                }
            }

            double stallLimit = _prioritizeBoss ? BossRushStallSeconds : PlanStallSeconds;
            int maxStalls = _prioritizeBoss ? BossRushMaxConsecutiveStalls : MaxConsecutiveStalls;
            if (PendingCount > 0 && _currentObserverRegionIndex >= 0 && (DateTime.Now - _planLastProgress).TotalSeconds > stallLimit)
            {
                _consecutiveStalls++;
                if (_consecutiveStalls < maxStalls)
                {
                    int skippedIdx = _currentObserverRegionIndex;
                    _blockedObservers.Add(skippedIdx);
                    _persistedBlockedObservers.Add(skippedIdx);
                    _persistedBlockedHash = _zoneHash;
                    // Also block sibling regions right next to the stuck corner (<= 55g)
                    // so we don't bounce down the exact same cliff edge repeatedly!
                    if (_regions.TryGetValue(skippedIdx, out var skippedRegion))
                    {
                        foreach (var r in _regions.Values)
                        {
                            if (!r.Visited && Vector2.Distance(r.Center, skippedRegion.Center) <= 55f)
                            {
                                _blockedObservers.Add(r.Index);
                                _persistedBlockedObservers.Add(r.Index);
                            }
                        }
                    }
                    _currentObserver = null;
                    _currentObserverRegionIndex = -1;
                    _bestDistToObserver = float.MaxValue;
                    _planLastProgress = DateTime.Now;
                    PickNextObserver(playerPos);
                    if (_currentObserver.HasValue)
                    {
                        _bestDistToObserver = Vector2.Distance(playerPos, _currentObserver.Value);
                        Status = $"observer stalled ({_consecutiveStalls}/{maxStalls}) — trying another route";
                        ctx.Log($"[ClearPlan] Observer #{skippedIdx} stalled after {stallLimit:F0}s ({_consecutiveStalls}/{maxStalls}) — reselecting instead of abandoning map");
                        return;
                    }
                }

                int abandoned = PendingCount;
                foreach (var r in _regions.Values) if (!r.Visited) r.Visited = true;
                _currentObserver = null;
                _currentObserverRegionIndex = -1;
                _bestDistToObserver = float.MaxValue;
                Status = "plan stall — giving up";
                ctx.Log($"[ClearPlan] Global stall after {_consecutiveStalls} stalled observers — abandoning {abandoned} regions");
                return;
            }

            // 1. Dwell check. Any pending region inside the bubble for DwellSeconds
            //    gets marked observed — full stop. No kill-check, no loot-check.
            //    Combat is handled by WaveTick's pack engagement as we pass through;
            //    stragglers get chased by the post-observation hunt phase.
            foreach (var r in _regions.Values)
            {
                if (r.Visited) continue;
                float dist = Vector2.Distance(playerPos, r.Center);
                if (dist > r.ObservationRadius)
                {
                    r.DwellStart = DateTime.MinValue;
                    continue;
                }

                if (r.DwellStart == DateTime.MinValue)
                    r.DwellStart = DateTime.Now;

                if ((DateTime.Now - r.DwellStart).TotalSeconds < DwellSeconds)
                    continue;

                r.Visited = true;
                _planLastProgress = DateTime.Now;
                _consecutiveStalls = 0;
                _consecutiveSkips = 0;
                _clearedBlockedOnce = false;
            }

            // 2. Reselect observer if the current one no longer covers any pending region.
            if (_currentObserver.HasValue && !CurrentObserverStillUseful(playerPos, _currentObserver.Value))
            {
                _currentObserver = null;
                _currentObserverRegionIndex = -1;
                _bestDistToObserver = float.MaxValue;
            }

            if (!_currentObserver.HasValue && PendingCount > 0)
            {
                PickNextObserver(playerPos);
                _bestDistToObserver = _currentObserver.HasValue
                    ? Vector2.Distance(playerPos, _currentObserver.Value)
                    : float.MaxValue;
            }

            if (_currentObserver.HasValue)
            {
                float d = Vector2.Distance(playerPos, _currentObserver.Value);
                int covered = CountCoverageAt(_currentObserver.Value);
                Status = d <= ArriveRadius
                    ? $"observing {covered} regions ({CountVisited()}/{_regions.Count})"
                    : $"en route → ({_currentObserver.Value.X:F0},{_currentObserver.Value.Y:F0}) [{d:F0}g, covers {covered}]";
            }
            else
            {
                Status = IsComplete ? "complete" : "no reachable observer";
            }
        }

        /// <summary>Called when NavigateTo refuses the current observer point.
        /// Marks that region's center as a non-viable standing point; other observers
        /// may still cover the region when we stand elsewhere.</summary>
        public void SkipCurrent(BotContext ctx)
        {
            if (_currentObserverRegionIndex >= 0)
                _blockedObservers.Add(_currentObserverRegionIndex);
            _currentObserver = null;
            _currentObserverRegionIndex = -1;
            _bestDistToObserver = float.MaxValue;
            _planLastProgress = DateTime.Now;
            _consecutiveSkips++;

            // Stop infinite WaveAction.None ping-pong when every remaining observer is failed/unreachable
            if (PendingCount > 0 && _blockedObservers.Count >= PendingCount && _clearedBlockedOnce)
            {
                int abandoned = PendingCount;
                foreach (var r in _regions.Values) if (!r.Visited) r.Visited = true;
                Status = "unreachable observers exhausted — finishing plan";
                ctx.Log($"[ClearPlan] All remaining {abandoned} observer(s) failed/blocked (skips={_consecutiveSkips}) — finishing plan cleanly");
                return;
            }
            if (PendingCount > 0 && _consecutiveSkips >= Math.Max(12, PendingCount * 2))
            {
                int abandoned = PendingCount;
                foreach (var r in _regions.Values) if (!r.Visited) r.Visited = true;
                Status = "skip limit reached — finishing plan";
                ctx.Log($"[ClearPlan] Skip limit reached (skips={_consecutiveSkips}, abandoned={abandoned}) — finishing plan cleanly");
                return;
            }
            Status = "unreachable observer — reselecting";
        }

        public void Reset()
        {
            _regions.Clear();
            _blockedObservers.Clear();
            _currentObserver = null;
            _currentObserverRegionIndex = -1;
            _bestDistToObserver = float.MaxValue;
            _initialized = false;
            _zoneHash = 0;
            _planLastProgress = DateTime.MinValue;
            _consecutiveStalls = 0;
            _consecutiveSkips = 0;
            _clearedBlockedOnce = false;
            Status = "";
        }

        private bool CurrentObserverStillUseful(Vector2 playerPos, Vector2 observer)
        {
            // While still en route, don't abandon the commitment — we might not cover
            // anything until we've closed most of the distance.
            if (Vector2.Distance(playerPos, observer) > ArriveRadius) return true;
            return CountCoverageAt(observer) > 0;
        }

        private int CountCoverageAt(Vector2 point)
        {
            int n = 0;
            foreach (var r in _regions.Values)
            {
                if (r.Visited) continue;
                if (Vector2.Distance(point, r.Center) <= r.ObservationRadius) n++;
            }
            return n;
        }

        /// <summary>Pick the next observer point.
        /// In Boss-Priority mode, push outward away from the map spawn point toward the far end
        /// where the Boss Arena / map boss resides, rather than sweeping dead-end pockets near spawn.
        /// In Full-Clear mode, greedy set-cover picks the observer covering the most pending regions.</summary>
        private void PickNextObserver(Vector2 playerPos)
        {
            // Two-phase Dunes guide strategy: PerimeterFirst while < 55% of regions are observed
            // AND no stalls have occurred yet — after the first stuck edge, drop the perimeter bonus
            // so we immediately switch to nearby reachable clusters instead of grinding cliff corners.
            float visitedRatio = _regions.Count > 0 ? (float)CountVisited() / _regions.Count : 1f;
            bool perimeterPhase = _consecutiveStalls == 0 && _regions.Count >= 16 && visitedRatio < 0.55f;

            if (_prioritizeBoss)
            {
                float bestScore = float.NegativeInfinity;
                Vector2? bestBoss = null;
                int bestBossIdx = -1;

                foreach (var candidate in _regions.Values)
                {
                    if (candidate.Visited) continue;
                    if (_blockedObservers.Contains(candidate.Index)) continue;

                    int cover = CountCoverageAt(candidate.Center);
                    if (cover == 0) continue;

                    float distFromSpawn = Vector2.Distance(candidate.Center, _spawnPos);
                    float distFromPlayer = Vector2.Distance(candidate.Center, playerPos);
                    float perimBonus = perimeterPhase
                        ? (Vector2.Distance(candidate.Center, _mapCenter) / _maxCenterDist) * 32f
                        : 0f;

                    // Smooth wide arc sweep outward from spawn (300g bubble + 400g BossRadar covers Dunes fast
                    // without jumping repeatedly into stalled edge corners).
                    float score = distFromSpawn * 1.25f - distFromPlayer * 0.90f + cover * 7f + perimBonus;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestBoss = candidate.Center;
                        bestBossIdx = candidate.Index;
                    }
                }

                _currentObserver = bestBoss;
                _currentObserverRegionIndex = bestBossIdx;
                return;
            }

            // Nearest-frontier weighted routing: strongly prefer nearby high-coverage clusters
            // instead of zig-zagging across the entire map just for +1 region of coverage.
            float bestRouteScore = float.NegativeInfinity;
            Vector2? best = null;
            int bestIdx = -1;

            foreach (var candidate in _regions.Values)
            {
                if (candidate.Visited) continue;
                if (_blockedObservers.Contains(candidate.Index)) continue;

                int cover = CountCoverageAt(candidate.Center);
                if (cover == 0) continue;

                float d = Vector2.Distance(playerPos, candidate.Center);
                float perimBonus = perimeterPhase
                    ? (Vector2.Distance(candidate.Center, _mapCenter) / _maxCenterDist) * 45f
                    : 0f;
                // Trade off coverage gain vs travel distance: ~1 extra region is worth ~65g of travel,
                // keeping the clear route smooth, local, and free of long cross-map backtracking.
                float routeScore = cover * 32f - d * 0.50f + perimBonus;
                if (routeScore > bestRouteScore)
                {
                    bestRouteScore = routeScore;
                    best = candidate.Center;
                    bestIdx = candidate.Index;
                }
            }

            _currentObserver = best;
            _currentObserverRegionIndex = bestIdx;
        }
    }
}
