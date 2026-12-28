using System.Numerics;
using AutoExile.Modes.Shared;
using AutoExile.Systems;
using ExileCore.PoEMemory.MemoryObjects;

namespace AutoExile.Modes.WaveFarm.Tasks
{
    /// <summary>
    /// Dedicated DreamBot-style task owning ALL ground item and Gold pickups, label toggling,
    /// throttled loot scanning, and missed-loot recovery.
    /// Runs strictly AFTER P3:Combat and P4:WorldActivation, and enforces the unified
    /// InteractionSafetyGuard on BOTH items and Gold so the bot never dies clicking loot/gold.
    /// </summary>
    public sealed class LootPickupTask : IWaveTask
    {
        public WaveTaskPriority Priority => WaveTaskPriority.LootPickup;
        public string Name => "P5:LootPickup";

        private const int LootScanIntervalMs = 12;
        private const double MissedLootMinValue = 0.5;
        private const float MissedLootMaxAge = 120f;
        private const int MissedLootMaxAttempts = 2;
        private const float MissedLootBubbleConfirmSeconds = 1.0f;

        private readonly DirectionTracker _direction;
        private readonly Func<bool> _isBossKilled;
        private readonly Action _touchProgress;
        private readonly Action<string, string> _setStatus;
        private readonly Action _forceReEval;

        private readonly LootFilter _lootFilter = new();
        private readonly LootPickupTracker _lootTracker = new();
        private readonly List<MissedLootEntry> _missedLoot = new();
        private readonly Dictionary<long, int> _abortCounts = new();
        private long _pendingGoldEntityId;
        private DateTime _lastLootScan = DateTime.MinValue;

        public LootFilter LootMetrics => _lootFilter;
        public LootPickupTracker LootTracker => _lootTracker;
        public string LootDebug { get; private set; } = "";
        public void SetLootDebug(string text) => LootDebug = text;
        public bool HasPending => _lootTracker.HasPending || _pendingGoldEntityId != 0;
        public bool HasPendingGold => _pendingGoldEntityId != 0;

        public LootPickupTask(
            DirectionTracker direction,
            Func<bool> isBossKilled,
            Action touchProgress,
            Action<string, string> setStatus,
            Action forceReEval)
        {
            _direction = direction;
            _isBossKilled = isBossKilled;
            _touchProgress = touchProgress;
            _setStatus = setStatus;
            _forceReEval = forceReEval;
        }

        public void Reset()
        {
            _lootFilter.Reset();
            _lootTracker.Reset();
            _missedLoot.Clear();
            _abortCounts.Clear();
            _pendingGoldEntityId = 0;
            _lastLootScan = DateTime.MinValue;
            LootDebug = "";
        }

        public void ClearPendingState()
        {
            _lootTracker.Reset();
            _pendingGoldEntityId = 0;
        }

        public void CancelPending(BotContext ctx, string? logReason = null)
        {
            if (!HasPending) return;
            if (ctx.Interaction.IsBusy)
                ctx.Interaction.Cancel(ctx.Game);
            _lootTracker.Reset();
            _pendingGoldEntityId = 0;
            if (!string.IsNullOrEmpty(logReason))
                ctx.Log(logReason);
        }

        public void ForceRescan()
        {
            _lastLootScan = DateTime.MinValue;
        }

        public void ScanIfDue(BotContext ctx)
        {
            if ((DateTime.Now - _lastLootScan).TotalMilliseconds < LootScanIntervalMs)
                return;
            using (ctx.Perf.SectionScope("loot.scan"))
                ctx.Loot.Scan(ctx.Game);
            _lastLootScan = DateTime.Now;
        }

        public bool HasImmediatePriorityLoot(BotContext ctx)
        {
            if (ctx.Combat.InCombat || !ctx.Loot.HasLootNearby) return false;
            foreach (var c in ctx.Loot.Candidates)
            {
                if (!c.IsGold && c.Distance <= 75f)
                    return true;
            }
            return false;
        }

        public WaveTaskResult Tick(WaveTickFrame frame)
        {
            var ctx = frame.Ctx;
            var gc = ctx.Game;
            var playerPos = frame.PlayerPos;
            var safety = frame.Safety;

            // 1. Continue or safely abort an in-progress ground item OR Gold pickup
            if (HasPending)
            {
                if (!ctx.Interaction.IsBusy)
                {
                    ClearPendingState();
                }
                else if (safety.EffectiveHpPercent < 0.65f ||
                         (safety.DodgeUrgent &&
                          (safety.IsGroundUnsafe || safety.EffectiveHpPercent < 0.90f || safety.NearestLiveMobDist <= 60f)))
                {
                    long abortedId = _pendingGoldEntityId != 0 ? _pendingGoldEntityId : _lootTracker.PendingEntityId;
                    string kind = _pendingGoldEntityId != 0 ? "gold" : (_lootTracker.PendingItemName ?? "item");
                    bool isHighValueOrMap = _pendingGoldEntityId == 0 &&
                        (_lootTracker.PendingAlwaysBacktrack ||
                         _lootTracker.PendingChaosValue >= 0.5 ||
                         (!string.IsNullOrEmpty(_lootTracker.PendingItemName) &&
                          (_lootTracker.PendingItemName.Contains("Map (", StringComparison.OrdinalIgnoreCase) ||
                           _lootTracker.PendingItemName.Contains("Waystone", StringComparison.OrdinalIgnoreCase))));
                    CancelPending(ctx, $"[LootTask] Aborted pending {kind} pickup (hostileDist={safety.NearestLiveMobDist:F0}g, groundUnsafe={safety.IsGroundUnsafe}, hp={safety.EffectiveHpPercent:P0})");
                    // Never push maps/waystones/high-value drops into a long "combat abort loop" cooldown;
                    // clear monsters first and immediately re-pick them once safe.
                    if (abortedId != 0 && !isHighValueOrMap)
                    {
                        _abortCounts.TryGetValue(abortedId, out int ac);
                        ac++;
                        _abortCounts[abortedId] = ac;
                        if (ac >= 6)
                        {
                            _abortCounts.Remove(abortedId);
                            ctx.Loot.MarkFailed(abortedId, "combat abort loop");
                            ctx.Log($"[LootTask] Deferring {kind} (id={abortedId}) after {ac} combat aborts");
                        }
                    }
                    return WaveTaskResult.Continue;
                }
                else
                {
                    _touchProgress();
                    ctx.Combat.ForceReleaseChannel();
                    InteractionResult result;
                    bool combatPaused = ctx.Combat.InCombat && (ctx.Combat.IsChanneling || ctx.Combat.WantsToMove);
                    using (ctx.Perf.SectionScope("lootTask.interaction"))
                        result = ctx.Interaction.Tick(gc, combatPaused);

                    HandlePickupResult(ctx, result);

                    if (ctx.Interaction.IsBusy)
                    {
                        string st = _lootTracker.HasPending
                            ? $"Looting: {_lootTracker.PendingItemName}"
                            : "Collecting gold";
                        _setStatus(st, "PickupLoot");
                        // When fighting at safe HP with FastLoot, let P3:Combat keep attacking concurrently!
                        if (ctx.Combat.InCombat && BotInput.IsFastLootEnabled && safety.EffectiveHpPercent >= 0.68f && !safety.DodgeUrgent)
                            return WaveTaskResult.Continue;
                        return WaveTaskResult.Handled;
                    }
                    _forceReEval();
                }
            }

            // Do not hijack a non-loot interaction (e.g. Boss Arena transition)
            if (ctx.Interaction.IsBusy)
                return WaveTaskResult.Continue;

            // 2. Label toggle recovery (only when no hostiles right next to us)
            if (ctx.Loot.TogglePhase != LootSystem.LabelTogglePhase.Idle && !safety.HasNearbyHostile)
            {
                if (ctx.Loot.TickLabelToggle(gc))
                {
                    _setStatus($"Label toggle: {ctx.Loot.ToggleStatus}", "LabelToggle");
                    return WaveTaskResult.Handled;
                }
                ctx.Loot.Scan(gc);
                _lastLootScan = DateTime.Now;
                _forceReEval();
            }

            // 3. Throttled loot scan (only once P3:Combat has cleared or when safe to loot)
            if (!safety.DodgeUrgent)
                ScanIfDue(ctx);

            // 4. Opportunistic instant loot during combat: fire fast non-mouse-stealing click
            //    while letting Combat keep attacking on the very same tick.
            if (!safety.SafeForLoot)
            {
                if (!safety.DodgeUrgent &&
                    safety.EffectiveHpPercent >= 0.68f &&
                    BotInput.IsFastLootEnabled &&
                    ctx.Loot.HasLootNearby)
                {
                    var closeLoot = ctx.Loot.Candidates
                        .FirstOrDefault(c => c.Entity != null && c.Distance <= 35f && !ctx.Threat.IsPointInHazard(c.Entity.GridPosNum, 2f));
                    if (closeLoot != null)
                    {
                        LootDebug = $"FAST-COMBAT: {closeLoot.ItemName} ({closeLoot.ChaosValue:F0}c, {closeLoot.Distance:F0}g)";
                        StartPickupCandidate(ctx, closeLoot, "PickupLoot");
                        return WaveTaskResult.Continue;
                    }
                }
                LootDebug = $"HOLD (unsafe: mobDist={safety.NearestLiveMobDist:F0}g, ground={safety.IsGroundUnsafe}, hp={safety.EffectiveHpPercent:P0})";
                return WaveTaskResult.Continue;
            }

            // 5. Select next safe loot / gold candidate
            if (frame.AtlasBossRush)
                return TryStartAtlasRushLoot(frame);

            var config = frame.Config;

            // 5a. Forward loot (skip items inside active ground hazards)
            var forwardLoot = _lootFilter.GetForwardLoot(ctx.Loot, playerPos,
                _direction, config.ForwardAngle, ctx.Threat);
            if (forwardLoot != null)
            {
                LootDebug = $"P1: {forwardLoot.ItemName} ({forwardLoot.ChaosValue:F0}c, {forwardLoot.Distance:F0}g)";
                if (StartPickupCandidate(ctx, forwardLoot, "PickupLoot"))
                    return WaveTaskResult.Handled;
            }

            bool inDeliriumFog = ctx.Settings.Mechanics.Delirium.DisableBacktrackingInFog.Value &&
                (ctx.Mechanics.GetMechanic<Mechanics.DeliriumMechanic>()?.IsFogCurrentlyActive ?? false);

            // 5b. High-value backtrack loot (skip items inside active ground hazards; tightened in Delirium fog)
            var backtrackLoot = _lootFilter.GetBacktrackLoot(ctx.Loot, playerPos,
                _direction, config.ForwardAngle, config.BacktrackLootThreshold, ctx.Threat, inDeliriumFog);
            if (backtrackLoot != null)
            {
                LootDebug = $"P3: {backtrackLoot.ItemName} ({backtrackLoot.ChaosValue:F0}c backtrack)";
                if (StartPickupCandidate(ctx, backtrackLoot, "PickupLoot"))
                    return WaveTaskResult.Handled;
            }

            // Diagnostics when candidates exist but were skipped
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

            // 5c. Missed valuable loot recovery (defer far backtracking while Delirium fog is active)
            if (!inDeliriumFog && TryStartMissedLoot(ctx, playerPos))
                return WaveTaskResult.Handled;

            return WaveTaskResult.Continue;
        }

        /// <summary>
        /// Cooperative en-route valuable loot handler called ONLY while walking to a distant
        /// Augury Cauldron or Harvest Chest. Strictly gated by InteractionSafetyGuard.
        /// </summary>
        public WaveTaskResult TryCooperativeRouteLoot(
            WaveTickFrame frame,
            string activeName,
            Action touchObjTimer)
        {
            var ctx = frame.Ctx;
            var gc = ctx.Game;
            var safety = frame.Safety;

            if (_lootTracker.HasPending && ctx.Interaction.IsBusy)
            {
                if (safety.ShouldAbortLootOrGold)
                {
                    CancelPending(ctx, $"[LootTask] Aborted route loot ({_lootTracker.PendingItemName}) due to threat");
                    return WaveTaskResult.Continue;
                }

                touchObjTimer();
                ctx.Combat.ForceReleaseChannel();
                var lootRes = ctx.Interaction.Tick(gc, combatPaused: false);
                var pName = _lootTracker.PendingItemName;
                HandlePickupResult(ctx, lootRes);
                _setStatus($"[{activeName}] Looting on route: {pName ?? "item"}", "RouteLoot");
                return WaveTaskResult.Handled;
            }

            if (!safety.SafeForLoot || ctx.Interaction.IsBusy)
                return WaveTaskResult.Continue;

            ScanIfDue(ctx);
            LootCandidate? routeLoot = null;
            foreach (var c in ctx.Loot.Candidates)
            {
                if (!c.IsGold && c.Distance <= 85f &&
                    !ctx.Threat.IsPointInHazard(c.Entity.GridPosNum, 4f))
                {
                    routeLoot = c;
                    break;
                }
            }

            if (routeLoot != null && routeLoot.Entity != null && routeLoot.Entity.IsValid)
            {
                touchObjTimer();
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                ctx.Combat.ForceReleaseChannel();
                _lootFilter.RecordAttempt();
                ctx.Interaction.PickupGroundItem(routeLoot.Entity, ctx.Navigation,
                    requireProximity: routeLoot.Entity.DistancePlayer > ctx.Interaction.InteractRadius);
                _lootTracker.SetPending(routeLoot.Entity.Id, routeLoot.ItemName, routeLoot.ChaosValue, routeLoot.AlwaysBacktrack);
                _setStatus($"[{activeName}] Looting on route: {routeLoot.ItemName}", "RouteLoot");
                return WaveTaskResult.Handled;
            }

            return WaveTaskResult.Continue;
        }

        private WaveTaskResult TryStartAtlasRushLoot(WaveTickFrame frame)
        {
            var ctx = frame.Ctx;
            if (!ctx.Loot.HasLootNearby) return WaveTaskResult.Continue;

            if (_isBossKilled())
            {
                foreach (var c in ctx.Loot.Candidates)
                {
                    if (!c.IsGold && (c.AlwaysBacktrack || c.ChaosValue >= LootSystem.UniversalMinChaosValue) &&
                        c.Distance <= 75f && !ctx.Threat.IsPointInHazard(c.Entity.GridPosNum, 4f))
                    {
                        LootDebug = $"[AtlasRush] Boss drop: {c.ItemName} ({c.ChaosValue:F1}c)";
                        if (StartPickupCandidate(ctx, c, "AtlasRushBossLoot"))
                            return WaveTaskResult.Handled;
                    }
                }
                return WaveTaskResult.Continue;
            }

            LootCandidate? bestRushLoot = null;
            foreach (var c in ctx.Loot.Candidates)
            {
                if (c.IsGold) continue;
                bool wanted = c.AlwaysBacktrack || c.ChaosValue >= 3.0;
                float maxDist = c.AlwaysBacktrack || c.ChaosValue >= 10.0 ? 50f : 38f;
                if (!wanted || c.Distance > maxDist) continue;
                if (ctx.Threat.IsPointInHazard(c.Entity.GridPosNum, 4f)) continue;
                if (bestRushLoot == null || c.Distance < bestRushLoot.Distance)
                    bestRushLoot = c;
            }
            if (bestRushLoot != null)
            {
                LootDebug = $"AtlasRush Loot: {bestRushLoot.ItemName} ({bestRushLoot.ChaosValue:F1}c, {bestRushLoot.Distance:F0}g)";
                if (StartPickupCandidate(ctx, bestRushLoot, "AtlasRushLoot"))
                    return WaveTaskResult.Handled;
            }

            return WaveTaskResult.Continue;
        }

        public bool TryStartPickupById(BotContext ctx, long entityId, string decision, WorldThreatSnapshot safety)
        {
            if (!safety.SafeForLoot || ctx.Interaction.IsBusy)
                return false;

            var candidate = FindCandidate(ctx.Loot, entityId);
            if (candidate != null)
                return StartPickupCandidate(ctx, candidate, decision);

            var lootEntity = ctx.Entities.Get(entityId);
            if (lootEntity == null || !lootEntity.IsValid)
            {
                ctx.Loot.MarkFailed(entityId, "entity missing in world");
                _setStatus("Skipping missing loot entity", decision);
                return false;
            }

            _lootFilter.RecordAttempt();
            ctx.Interaction.PickupGroundItem(lootEntity, ctx.Navigation,
                requireProximity: lootEntity.DistancePlayer > ctx.Interaction.InteractRadius);
            _lootTracker.SetPending(entityId, "item", 0, false);
            _touchProgress();
            _setStatus("Picking up: item", decision);
            return true;
        }

        private bool StartPickupCandidate(BotContext ctx, LootCandidate candidate, string decision)
        {
            var lootEntity = ctx.Entities.Get(candidate.Entity.Id) ?? candidate.Entity;
            if (lootEntity == null || !lootEntity.IsValid)
            {
                ctx.Loot.MarkFailed(candidate.Entity.Id, "entity missing in world");
                return false;
            }

            if (candidate.IsGold)
                return false;

            _lootFilter.RecordAttempt();
            ctx.Interaction.PickupGroundItem(lootEntity, ctx.Navigation,
                requireProximity: lootEntity.DistancePlayer > ctx.Interaction.InteractRadius);
            _lootTracker.SetPending(candidate.Entity.Id, candidate.ItemName, candidate.ChaosValue, candidate.AlwaysBacktrack);
            _touchProgress();
            _setStatus($"Picking up: {candidate.ItemName}", decision);
            return true;
        }

        private bool TryStartMissedLoot(BotContext ctx, Vector2 playerPos)
        {
            PruneMissedLoot();
            while (_missedLoot.Count > 0)
            {
                var best = _missedLoot[0];
                var entity = ctx.Entities.Get(best.EntityId);
                if (entity == null || !entity.IsValid)
                {
                    _missedLoot.RemoveAt(0);
                    continue;
                }
                if (best.Attempts >= MissedLootMaxAttempts)
                {
                    ctx.Log($"[LootTask] Dropping missed loot {best.ItemName} (id={best.EntityId}) after {best.Attempts} failed attempts");
                    ctx.Loot.MarkFailed(best.EntityId, "phantom — max retries");
                    _missedLoot.RemoveAt(0);
                    continue;
                }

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
                bool inBubbleTimedOut = best.InBubbleSince != DateTime.MinValue &&
                    (DateTime.Now - best.InBubbleSince).TotalSeconds >= 5.0;

                if (inBubbleTimedOut)
                {
                    ctx.Log($"[LootTask] Dropping missed loot {best.ItemName} (id={best.EntityId}) — stuck in bubble >5s without pickup");
                    ctx.Loot.MarkFailed(best.EntityId, "retry timeout >5s");
                    _missedLoot.RemoveAt(0);
                    continue;
                }

                if (inBubbleLongEnough && !LootCandidateExists(ctx, best.EntityId))
                {
                    ctx.Log($"[LootTask] Dropping missed loot {best.ItemName} (id={best.EntityId}) — in bubble {MissedLootBubbleConfirmSeconds:F1}s with no label, item gone");
                    ctx.Loot.MarkFailed(best.EntityId, "phantom — in bubble, no label");
                    _missedLoot.RemoveAt(0);
                    continue;
                }

                if (ctx.Threat.IsPointInHazard(entity.GridPosNum, 4f))
                    return false;

                best.Attempts++;
                _missedLoot[0] = best;

                var candidate = FindCandidate(ctx.Loot, best.EntityId);
                if (candidate != null)
                    return StartPickupCandidate(ctx, candidate, "MissedLoot");

                _lootFilter.RecordAttempt();
                ctx.Interaction.PickupGroundItem(entity, ctx.Navigation,
                    requireProximity: entity.DistancePlayer > ctx.Interaction.InteractRadius);
                _lootTracker.SetPending(best.EntityId, best.ItemName, best.ChaosValue, true);
                _touchProgress();
                _setStatus($"Recovering loot: {best.ItemName}", "MissedLoot");
                return true;
            }
            return false;
        }

        private void HandlePickupResult(BotContext ctx, InteractionResult result)
        {
            var gc = ctx.Game;
            var hadPending = _lootTracker.HasPending;
            var pendingId = _lootTracker.PendingEntityId;
            var pendingName = _lootTracker.PendingItemName;
            var pendingValue = _lootTracker.PendingChaosValue;
            var pendingAlwaysBacktrack = _lootTracker.PendingAlwaysBacktrack;

            _lootTracker.HandleResult(result, ctx);

            if (result == InteractionResult.Failed)
            {
                var reason = ctx.Interaction.LastFailReason;
                ctx.Perf.RecordFailure("loot", string.IsNullOrEmpty(reason) ? "(unknown)" : reason);
            }

            if (hadPending && result == InteractionResult.Succeeded)
            {
                _lootFilter.RecordSuccess();
                _missedLoot.RemoveAll(e => e.EntityId == pendingId);
                ctx.Loot.Scan(gc);
                _lastLootScan = DateTime.Now;
            }
            else if (hadPending && result == InteractionResult.Failed)
            {
                _lootFilter.RecordFailure();
                var failReason = ctx.Interaction.LastFailReason ?? "";
                // On label drift/vanish or UI overlap for valuable drops, immediately queue Z-key label re-anchor
                if ((pendingAlwaysBacktrack || pendingValue >= 1.0) &&
                    (failReason.Contains("label vanished", StringComparison.OrdinalIgnoreCase) ||
                     failReason.Contains("blocked by UI", StringComparison.OrdinalIgnoreCase)) &&
                    ctx.Loot.ShouldToggleLabels(gc, allowWhenCandidatesExist: true))
                {
                    ctx.Loot.StartLabelToggle(gc);
                    ctx.Log($"[LootTask] Triggering Z-label refresh after '{failReason}' on {pendingName} ({pendingValue:F0}c)");
                }
                bool isCheapPenny = pendingValue < 1.0 && !string.IsNullOrEmpty(pendingName) &&
                    (pendingName.Contains("Whetstone", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Scrap", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Jeweller", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Fusing", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Chromatic", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Alchemy", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Alteration", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Transmutation", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Augmentation", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Chance", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Scroll", StringComparison.OrdinalIgnoreCase) ||
                     pendingName.Contains("Lesser Eldritch", StringComparison.OrdinalIgnoreCase));
                bool invFull = StashSystem.CountFreeInventoryCells(gc) < 1
                    || failReason.Contains("full", StringComparison.OrdinalIgnoreCase)
                    || failReason.Contains("no space", StringComparison.OrdinalIgnoreCase)
                    || failReason.Contains("inventory", StringComparison.OrdinalIgnoreCase);
                if (invFull)
                {
                    ctx.Loot.MarkFailed(pendingId, "inventory full");
                    _missedLoot.RemoveAll(e => e.EntityId == pendingId);
                    ctx.Log($"[LootTask] Skipping {pendingName} — inventory full ({failReason})");
                }
                else if (!isCheapPenny && (pendingAlwaysBacktrack || pendingValue >= MissedLootMinValue))
                {
                    var entity = ctx.Entities.Get(pendingId);
                    if (entity != null && !_missedLoot.Any(e => e.EntityId == pendingId))
                    {
                        _missedLoot.Add(new MissedLootEntry
                        {
                            GridPos = entity.GridPosNum,
                            EntityId = pendingId,
                            ItemName = pendingName ?? "?",
                            ChaosValue = pendingAlwaysBacktrack ? Math.Max(pendingValue, MissedLootMinValue) : pendingValue,
                            FirstSeen = DateTime.Now,
                        });
                        ctx.Log($"[LootTask] Remembering missed loot: {pendingName} ({pendingValue:F0}c, priority={pendingAlwaysBacktrack}) at ({entity.GridPosNum.X:F0},{entity.GridPosNum.Y:F0})");
                    }
                }
            }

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
        }

        private void PruneMissedLoot()
        {
            var now = DateTime.Now;
            _missedLoot.RemoveAll(e => (now - e.FirstSeen).TotalSeconds > MissedLootMaxAge);
        }

        private static bool LootCandidateExists(BotContext ctx, long entityId)
        {
            foreach (var c in ctx.Loot.Candidates)
                if (c.Entity.Id == entityId) return true;
            return false;
        }

        private static LootCandidate? FindCandidate(LootSystem loot, long entityId)
        {
            foreach (var c in loot.Candidates)
                if (c.Entity.Id == entityId) return c;
            return null;
        }
    }
}
