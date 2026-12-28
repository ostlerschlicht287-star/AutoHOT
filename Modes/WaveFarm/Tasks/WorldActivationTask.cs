using System.Numerics;
using AutoExile.Mechanics;
using AutoExile.Systems;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;

namespace AutoExile.Modes.WaveFarm.Tasks
{
    /// <summary>
    /// Dedicated DreamBot-style task owning ALL world object activations:
    /// Eldritch Altars, Shrines, Strongboxes, Heist/Djinn Caches, Memory Tears, and Boss-Invoke sync.
    /// Runs strictly AFTER P3:Combat and is gated by the shared per-tick InteractionSafetyGuard.
    /// </summary>
    public sealed class WorldActivationTask : IWaveTask
    {
        public WaveTaskPriority Priority => WaveTaskPriority.WorldActivation;
        public string Name => "P4:WorldActivation";

        private readonly PassiveRadarService _radar;
        private readonly Func<bool> _isInBossArena;
        private readonly Func<bool> _sawUniqueBoss;
        private readonly Func<bool> _isClearPlanComplete;
        private readonly Func<Vector2, bool> _isFailedExploreTarget;
        private readonly Action _touchProgress;
        private readonly Action<string, string> _setStatus;
        private readonly Action _forceReEval;
        private readonly Action<BotContext, Vector2>? _onStrongboxOpened;

        private readonly HashSet<long> _failedInteractables = new();
        private readonly Dictionary<long, int> _interactableFailCount = new();
        private readonly Dictionary<long, int> _interactableAbortCount = new();
        private readonly Dictionary<long, DateTime> _interactableRetryAfter = new();
        private long _pendingInteractableId;
        private bool _pendingIsStrongbox;
        private Vector2 _pendingTargetPos;
        private DateTime _lastUrgentBossAuguryScan = DateTime.MinValue;

        public bool HasPending => _pendingInteractableId != 0;
        public long PendingInteractableId => _pendingInteractableId;
        public bool PendingIsStrongbox => _pendingIsStrongbox;
        public IReadOnlySet<long> FailedInteractables => _failedInteractables;
        public bool HasGuardedShrineNearby { get; private set; }
        public bool HasGuardedStrongboxNearby { get; private set; }

        public WorldActivationTask(
            PassiveRadarService radar,
            Func<bool> isInBossArena,
            Func<bool> sawUniqueBoss,
            Func<bool> isClearPlanComplete,
            Func<Vector2, bool> isFailedExploreTarget,
            Action touchProgress,
            Action<string, string> setStatus,
            Action forceReEval,
            Action<BotContext, Vector2>? onStrongboxOpened = null)
        {
            _radar = radar;
            _isInBossArena = isInBossArena;
            _sawUniqueBoss = sawUniqueBoss;
            _isClearPlanComplete = isClearPlanComplete;
            _isFailedExploreTarget = isFailedExploreTarget;
            _touchProgress = touchProgress;
            _setStatus = setStatus;
            _forceReEval = forceReEval;
            _onStrongboxOpened = onStrongboxOpened;
        }

        public void Reset()
        {
            _failedInteractables.Clear();
            _interactableFailCount.Clear();
            _interactableAbortCount.Clear();
            _interactableRetryAfter.Clear();
            _pendingInteractableId = 0;
            _pendingIsStrongbox = false;
            _pendingTargetPos = Vector2.Zero;
            _lastUrgentBossAuguryScan = DateTime.MinValue;
            _strongboxReadyWaitId = 0;
            _strongboxReadyWaitSince = DateTime.MinValue;
            HasGuardedShrineNearby = false;
            HasGuardedStrongboxNearby = false;
        }

        private long _strongboxReadyWaitId;
        private DateTime _strongboxReadyWaitSince = DateTime.MinValue;

        /// <summary>
        /// Never open a Strongbox while our instant escape skill (Frostblink / Q) is on cooldown
        /// or mana is too low to blink out — waiting <= 1.8s prevents ~40% Strongbox ambush deaths.
        /// </summary>
        private bool IsStrongboxEscapeReady(BotContext ctx, long boxId)
        {
            var skills = ctx.Navigation?.MovementSkills;
            if (skills == null || skills.Count == 0) return true;

            bool hasInstant = false;
            bool instantReady = false;
            bool anyReady = false;
            foreach (var ms in skills)
            {
                bool onCd = SafeSkillHelper.IsOnCooldown(ms.ActorSkill);
                bool inst = SafeSkillHelper.IsInstant(ms.ActorSkill);
                if (inst)
                {
                    hasInstant = true;
                    if (!onCd) instantReady = true;
                }
                if (!onCd) anyReady = true;
            }

            bool manaOk = true;
            try
            {
                var life = ctx.Game?.Player?.GetComponent<ExileCore.PoEMemory.Components.Life>();
                if (life != null && life.MaxMana > 0)
                    manaOk = life.CurMana >= 25;
            }
            catch { }

            bool ready = (hasInstant ? instantReady : anyReady) && manaOk;
            if (ready)
            {
                if (_strongboxReadyWaitId == boxId)
                {
                    _strongboxReadyWaitId = 0;
                    _strongboxReadyWaitSince = DateTime.MinValue;
                }
                return true;
            }

            if (_strongboxReadyWaitId != boxId)
            {
                _strongboxReadyWaitId = boxId;
                _strongboxReadyWaitSince = DateTime.Now;
            }
            // Cap wait at 1.8s so we never deadlock if mana is permanently low or skill data lags
            if ((DateTime.Now - _strongboxReadyWaitSince).TotalSeconds >= 1.8)
                return true;

            // Pre-pop utility / mana flasks while waiting a split second for Q cooldown
            if (ctx.Game != null)
                ctx.Combat.TickFlasks(ctx.Game, ctx.Settings.Build, forceUtility: true);
            return false;
        }

        public void ClearPendingId()
        {
            _pendingInteractableId = 0;
            _pendingIsStrongbox = false;
            _pendingTargetPos = Vector2.Zero;
        }

        public bool CancelPending(BotContext ctx)
        {
            if (_pendingInteractableId == 0) return false;
            long id = _pendingInteractableId;
            bool wasBox = _pendingIsStrongbox;
            var boxPos = _pendingTargetPos;
            if (ctx.Interaction.IsBusy)
                ctx.Interaction.Cancel(ctx.Game);
            _pendingInteractableId = 0;
            _pendingIsStrongbox = false;
            _pendingTargetPos = Vector2.Zero;

            // If we clicked the Strongbox right before combat interrupted, trigger immediate retreat anyway!
            if (wasBox && WasStrongboxTriggered(ctx, id))
            {
                _radar.MarkStrongboxOpening((uint)id, boxPos);
                _onStrongboxOpened?.Invoke(ctx, boxPos);
                return true;
            }
            // Track repeated safety aborts on the same object so a Strongbox/Shrine sitting inside
            // persistent hazards can never trap the bot in an infinite approach -> abort -> dodge loop.
            int aborts = _interactableAbortCount.GetValueOrDefault(id) + 1;
            _interactableAbortCount[id] = aborts;
            if (aborts >= 5)
            {
                _failedInteractables.Add(id);
                _radar.ForgetShrine((uint)id);
                _radar.ForgetStrongbox((uint)id);
                ctx.Log($"[WorldTask] Skipping object id={id} after {aborts} safety aborts");
            }
            else if (aborts >= 3)
            {
                _interactableRetryAfter[id] = DateTime.Now.AddSeconds(6.0);
            }
            else if (ctx.Game?.Player != null && Vector2.Distance(ctx.Game.Player.GridPosNum, boxPos) > 35f)
            {
                _interactableRetryAfter[id] = DateTime.Now.AddSeconds(2.5);
            }
            return false;
        }

        private static bool WasStrongboxTriggered(BotContext ctx, long id)
        {
            var e = ctx.Entities.Get(id);
            if (e == null || !e.IsValid) return false;
            if (e.IsOpened || !e.IsTargetable) return true;
            try
            {
                if (e.TryGetComponent<Chest>(out var c) && c != null && (c.IsOpened || c.IsLocked))
                    return true;
            }
            catch { }
            return false;
        }

        private static bool HasChestDaemonNear(ExileCore.GameController gc, Vector2 boxPos, float radius)
        {
            var entities = gc?.EntityListWrapper?.OnlyValidEntities;
            if (entities == null) return false;
            float rSq = radius * radius;
            foreach (var e in entities)
            {
                if (e == null || !e.IsValid) continue;
                var p = e.Path;
                if (string.IsNullOrEmpty(p)) continue;
                if (!p.Contains("ChestDaemon", StringComparison.OrdinalIgnoreCase)) continue;
                if (Vector2.DistanceSquared(e.GridPosNum, boxPos) <= rSq)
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
            HasGuardedShrineNearby = false;
            HasGuardedStrongboxNearby = false;

            // 1. Continue or safely abort an in-progress Shrine/Strongbox/Interactable click
            if (_pendingInteractableId != 0)
            {
                bool shouldAbort = _pendingIsStrongbox
                    ? (safety.ShouldAbortWorldClick || safety.EffectiveHpPercent < 0.72f)
                    : safety.ShouldAbortQuickClick;
                if (!ctx.Interaction.IsBusy)
                {
                    ClearPendingId();
                }
                else if (shouldAbort)
                {
                    bool retreatedFromBox = CancelPending(ctx);
                    ctx.Log("[WorldTask] Aborted pending world activation due to hostile/hazard");
                    return retreatedFromBox ? WaveTaskResult.Handled : WaveTaskResult.Continue;
                }
                else if (TryPostClickStrongboxEscape(ctx, playerPos, safety, "world"))
                {
                    _setStatus("Strongbox clicked — retreating!", "StrongboxRetreat");
                    return WaveTaskResult.Handled;
                }
                else
                {
                    // Pre-buff defensive/utility flasks right before clicking a Strongbox so Jade/Quartz/Granite/Quicksilver
                    // are active BEFORE the ambush & ChestDaemon fire (and keep life flasks ticking mid-click!).
                    bool preBuffBox = _pendingIsStrongbox && Vector2.Distance(playerPos, _pendingTargetPos) <= 28f;
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: preBuffBox);

                    _touchProgress();
                    ctx.Combat.ForceReleaseChannel();
                    InteractionResult res;
                    using (ctx.Perf.SectionScope("worldTask.interaction"))
                        res = ctx.Interaction.Tick(gc, combatPaused: false);

                    bool triggeredRetreat = HandleInteractableResult(ctx, res, "world");
                    if (triggeredRetreat)
                    {
                        _setStatus("Strongbox opened — retreating!", "StrongboxRetreat");
                        return WaveTaskResult.Handled;
                    }
                    if (ctx.Interaction.IsBusy)
                    {
                        _setStatus("Activating world object", "WorldActivation");
                        return WaveTaskResult.Handled;
                    }
                    _forceReEval();
                }
            }

            if (frame.AtlasBossRush)
                return WaveTaskResult.Continue;

            // 2. Sync Augury Boss-Invocation eligibility & urgent boss altar trigger
            var bossInvokeRes = SyncBossInvocation(frame);
            if (bossInvokeRes != WaveTaskResult.Continue)
                return bossInvokeRes;

            // Do not hijack an in-progress loot/gold or boss transition interaction
            if (ctx.Interaction.IsBusy)
                return WaveTaskResult.Continue;

            // Priority order: 1. Shrines -> 2. Eldritch Altars -> 3. Strongboxes/Caches/Other
            var candidate = FindBestLiveInteractable(ctx, playerPos, frame.IsRanged, safety, out string kind, out float dist);
            bool isShrineCandidate = candidate != null && kind == "Shrine";

            // 3. Live Shrines FIRST (Priority #1 — always grab Shrine buffs before Altars/mechanics)
            if (isShrineCandidate && safety.SafeForQuickClick)
            {
                ctx.Combat.ForceReleaseChannel();
                if (ctx.Interaction.InteractWithEntity(candidate!, ctx.Navigation))
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    _pendingInteractableId = candidate!.Id;
                    _pendingIsStrongbox = false;
                    _pendingTargetPos = candidate.GridPosNum;
                    _touchProgress();
                    ctx.Log($"[WorldTask] Activating Shrine '{candidate.RenderName ?? kind}' (id={candidate.Id}, dist={dist:F0}g)");
                    _setStatus($"Activating Shrine: {candidate.RenderName}", "World:Shrine");
                    return WaveTaskResult.Handled;
                }
            }

            // 4. Eldritch Altar SECOND (Priority #2 — right after Shrines)
            if (safety.SafeForQuickClick || ctx.AltarHandler.IsBusy)
            {
                AltarTickResult altarResult;
                using (ctx.Perf.SectionScope("altar.tick"))
                    altarResult = ctx.AltarHandler.Tick(ctx);
                if (altarResult == AltarTickResult.Busy)
                {
                    _touchProgress();
                    _setStatus("Eldritch Altar — interacting", "Altar");
                    return WaveTaskResult.Handled;
                }
            }

            // 5. Other live interactables (Strongboxes, Heist/Djinn Caches, Memory Tears, Crafting Recipes)
            bool canStartCandidate = candidate != null && !isShrineCandidate &&
                (kind == "Strongbox" ? safety.SafeForWorldClick : safety.SafeForQuickClick);
            if (candidate != null && canStartCandidate)
            {
                ctx.Combat.ForceReleaseChannel();
                if (ctx.Interaction.InteractWithEntity(candidate, ctx.Navigation))
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    _pendingInteractableId = candidate.Id;
                    _pendingIsStrongbox = kind == "Strongbox";
                    _pendingTargetPos = candidate.GridPosNum;
                    _touchProgress();
                    ctx.Log($"[WorldTask] Activating {kind} '{candidate.RenderName ?? kind}' (id={candidate.Id}, dist={dist:F0}g)");
                    _setStatus($"Activating {kind}: {candidate.RenderName}", $"World:{kind}");
                    return WaveTaskResult.Handled;
                }
            }

            return WaveTaskResult.Continue;
        }

        /// <summary>
        /// High-priority Shrine preemption called BEFORE normal combat engages.
        /// Ensures unclaimed Shrines in sight (<= 52g, or Divine Shrine <= 75g) are clicked FIRST
        /// so monsters stop receiving Shrine buffs / Divine invulnerability.
        /// </summary>
        public WaveTaskResult TryPreemptCombatForShrine(WaveTickFrame frame)
        {
            var ctx = frame.Ctx;
            var gc = ctx.Game;
            var safety = frame.Safety;
            if (frame.AtlasBossRush || ctx.Interaction.IsBusy) return WaveTaskResult.Continue;
            if (safety.DodgeUrgent || safety.EffectiveHpPercent < 0.62f)
                return WaveTaskResult.Continue;

            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter == null || !inter.IsEnabled(inter.Shrines))
                return WaveTaskResult.Continue;

            var playerPos = frame.PlayerPos;
            Entity? bestShrine = null;
            float bestDist = float.MaxValue;
            bool bestIsDivine = false;

            void CheckShrine(Entity? s)
            {
                if (!IsAvailableShrine(s)) return;
                if (InteractionSystem.IsBlacklistedTrialEntity(s!)) return;
                bool isDivine = (s!.RenderName != null && s.RenderName.Contains("Divine", StringComparison.OrdinalIgnoreCase)) ||
                                (s.Path != null && s.Path.Contains("Divine", StringComparison.OrdinalIgnoreCase));
                float maxRange = isDivine ? 75f : 52f;
                float d = Vector2.Distance(playerPos, s.GridPosNum);
                if (d > maxRange) return;
                if (isDivine && !bestIsDivine)
                {
                    bestIsDivine = true;
                    bestDist = d;
                    bestShrine = s;
                }
                else if (isDivine == bestIsDivine && d < bestDist)
                {
                    bestDist = d;
                    bestShrine = s;
                }
            }

            foreach (var s in ctx.Entities.Shrines) CheckShrine(s);
            if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Shrine, out var liveS))
            {
                foreach (var s in liveS) CheckShrine(s);
            }

            if (bestShrine == null) return WaveTaskResult.Continue;

            int tries = _interactableAbortCount.GetValueOrDefault(bestShrine.Id) + 1;
            _interactableAbortCount[bestShrine.Id] = tries;
            if (tries > 6)
            {
                _failedInteractables.Add(bestShrine.Id);
                _radar.ForgetShrine((uint)bestShrine.Id);
                ctx.Log($"[WorldTask] Skipping stuck Shrine '{bestShrine.RenderName ?? "Shrine"}' (id={bestShrine.Id}) after 6 priority attempts");
                return WaveTaskResult.Continue;
            }

            ctx.Combat.ForceReleaseChannel();
            if (ctx.Interaction.InteractWithEntity(bestShrine, ctx.Navigation))
            {
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                _pendingInteractableId = bestShrine.Id;
                _pendingIsStrongbox = false;
                _pendingTargetPos = bestShrine.GridPosNum;
                _touchProgress();
                ctx.Log($"[WorldTask] Priority-grabbing Shrine '{bestShrine.RenderName ?? "Shrine"}'{(bestIsDivine ? " [DIVINE]" : "")} before combat (id={bestShrine.Id}, dist={bestDist:F0}g)");
                _setStatus($"Priority Shrine: {bestShrine.RenderName}", "World:ShrinePreempt");
                return WaveTaskResult.Handled;
            }

            return WaveTaskResult.Continue;
        }

        /// <summary>
        /// Instant on-sight Shrine (Priority #1, <= 46g) & visible Eldritch Altar (Priority #2, <= 64g)
        /// grabber called even while InCombat (when mobs are at medium/long range > 19g and HP >= 72%).
        /// </summary>
        public WaveTaskResult TryInstantQuickActivationDuringCombat(WaveTickFrame frame)
        {
            var ctx = frame.Ctx;
            var gc = ctx.Game;
            var safety = frame.Safety;
            if (frame.AtlasBossRush || ctx.Interaction.IsBusy) return WaveTaskResult.Continue;
            if (!safety.SafeForQuickClick || safety.HasMeleeAmbush || safety.EffectiveHpPercent < 0.72f)
                return WaveTaskResult.Continue;

            var playerPos = frame.PlayerPos;

            // 1. Nearby available Shrine within 46g FIRST (Priority #1)
            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter != null && inter.IsEnabled(inter.Shrines))
            {
                Entity? nearShrine = null;
                float nearDist = 46f;

                void CheckNearShrine(Entity? s)
                {
                    if (!IsAvailableShrine(s)) return;
                    if (InteractionSystem.IsBlacklistedTrialEntity(s!)) return;
                    float d = Vector2.Distance(playerPos, s!.GridPosNum);
                    if (d >= nearDist) return;
                    if (InteractionSafetyGuard.IsPointGuarded(gc, s.GridPosNum, 12f, ctx.Threat, checkHostiles: false))
                        return;
                    nearDist = d;
                    nearShrine = s;
                }

                foreach (var s in ctx.Entities.Shrines) CheckNearShrine(s);
                if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                    gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Shrine, out var liveS))
                {
                    foreach (var s in liveS) CheckNearShrine(s);
                }

                if (nearShrine != null)
                {
                    int shrineTries = _interactableAbortCount.GetValueOrDefault(nearShrine.Id) + 1;
                    _interactableAbortCount[nearShrine.Id] = shrineTries;
                    if (shrineTries > 5)
                    {
                        _failedInteractables.Add(nearShrine.Id);
                        _radar.ForgetShrine((uint)nearShrine.Id);
                        ctx.Log($"[WorldTask] Skipping stuck Shrine '{nearShrine.RenderName ?? "Shrine"}' (id={nearShrine.Id}) after 5 attempts");
                        return WaveTaskResult.Continue;
                    }
                    ctx.Combat.ForceReleaseChannel();
                    if (ctx.Interaction.InteractWithEntity(nearShrine, ctx.Navigation))
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        _pendingInteractableId = nearShrine.Id;
                        _pendingIsStrongbox = false;
                        _pendingTargetPos = nearShrine.GridPosNum;
                        _touchProgress();
                        ctx.Log($"[WorldTask] Instant-grabbing Shrine '{nearShrine.RenderName ?? "Shrine"}' (id={nearShrine.Id}, dist={nearDist:F0}g)");
                        _setStatus($"Grabbing Shrine: {nearShrine.RenderName}", "World:ShrineInstant");
                        return WaveTaskResult.Handled;
                    }
                }
            }

            // 2. Visible Eldritch Altar button within 64g SECOND (Priority #2)
            bool safeForCombatAltar = safety.EffectiveHpPercent >= 0.86f &&
                                      !safety.IsGroundUnsafe &&
                                      safety.NearestLiveMobDist >= 34f;
            bool altarNearbyVisible = ctx.AltarHandler.IsBusy;
            if (!altarNearbyVisible && safeForCombatAltar && ctx.Settings.Mechanics.EldritchAltar.Enabled.Value)
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels != null)
                {
                    for (int i = 0; i < labels.Count; i++)
                    {
                        var lbl = labels[i];
                        var item = lbl?.ItemOnGround;
                        if (item == null || lbl?.Label?.IsVisible != true || string.IsNullOrEmpty(item.Path)) continue;
                        if (!item.Path.Contains("TangleAltar", StringComparison.OrdinalIgnoreCase) &&
                            !item.Path.Contains("CleansingFireAltar", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (Vector2.Distance(playerPos, item.GridPosNum) <= 64f)
                        {
                            altarNearbyVisible = true;
                            break;
                        }
                    }
                }
            }
            if (altarNearbyVisible && (safeForCombatAltar || ctx.AltarHandler.IsBusy))
            {
                ctx.Combat.ForceReleaseChannel();
                var altarRes = ctx.AltarHandler.Tick(ctx);
                if (altarRes == AltarTickResult.Busy)
                {
                    _touchProgress();
                    _setStatus("Eldritch Altar — instant click", "AltarInstant");
                    return WaveTaskResult.Handled;
                }
            }

            return WaveTaskResult.Continue;
        }

        /// <summary>
        /// P0:Survival urgent post-click Strongbox escape. Runs BEFORE P3:Combat so newly spawned
        /// Strongbox monsters can NEVER hijack the tick and delay Q-retreat for 4 seconds!
        /// </summary>
        public bool CheckUrgentStrongboxEscape(WaveTickFrame frame)
        {
            if (!_pendingIsStrongbox || _pendingInteractableId == 0 || frame.Ctx.Interaction.ClickAttempts <= 0)
                return false;
            if (TryPostClickStrongboxEscape(frame.Ctx, frame.PlayerPos, frame.Safety, "P0-urgent"))
            {
                _setStatus("Strongbox clicked — retreating!", "StrongboxRetreat");
                return true;
            }
            return false;
        }

        /// <summary>
        /// Shared post-click Strongbox escape guard used by P0:Survival, Tick, and TryCooperativeActivation.
        /// Fires instant Q retreat the instant the box triggers (IsLocked/IsOpened/ChestDaemon), danger appears,
        /// OR right after the close-range click finishes (!IsCursorLocked) — escaping BEFORE Ice Nova / stutter!
        /// </summary>
        private bool TryPostClickStrongboxEscape(
            BotContext ctx,
            Vector2 playerPos,
            WorldThreatSnapshot safety,
            string source)
        {
            if (!_pendingIsStrongbox || ctx.Interaction.ClickAttempts <= 0)
                return false;

            var gc = ctx.Game;
            bool confirmedOpen = WasStrongboxTriggered(ctx, _pendingInteractableId) ||
                                 HasChestDaemonNear(gc, _pendingTargetPos, 35f);
            bool preStutterCloseClick = ctx.Interaction.LastClickTime != DateTime.MinValue &&
                                        !BotInput.IsCursorLocked &&
                                        (DateTime.Now - ctx.Interaction.LastClickTime).TotalMilliseconds >= 45 &&
                                        Vector2.Distance(playerPos, _pendingTargetPos) <= 16.5f;
            bool dangerNow = safety.EffectiveHpPercent < 0.84f ||
                             safety.HasMeleeAmbush ||
                             safety.IsGroundUnsafe ||
                             safety.DodgeUrgent;

            if (!confirmedOpen && !preStutterCloseClick && !dangerNow)
                return false;

            long boxId = _pendingInteractableId;
            var boxPos = _pendingTargetPos;
            if (confirmedOpen)
                _radar.MarkStrongboxOpening((uint)boxId, boxPos);
            else
                _interactableRetryAfter[boxId] = DateTime.Now.AddSeconds(2.0);
            if (BotInput.NextActionAt > DateTime.Now)
                BotInput.NextActionAt = DateTime.Now;
            ctx.Interaction.Cancel(gc);
            ClearPendingId();
            _onStrongboxOpened?.Invoke(ctx, boxPos);
            ctx.Log($"[WorldTask] Post-click Strongbox escape ({source}, confirmed={confirmedOpen}, preStutter={preStutterCloseClick}, hp={safety.EffectiveHpPercent:P0}) — instant Q retreat!");
            return true;
        }

        /// <summary>
        /// Cooperative en-route Altar & Shrine handler called ONLY while walking to a distant
        /// Augury Cauldron or Harvest Chest. Uses the shared WorldThreatSnapshot (zero extra scans).
        /// </summary>
        public WaveTaskResult TryCooperativeActivation(
            WaveTickFrame frame,
            bool lootHasPending,
            float distToFarObj,
            string activeName,
            Action touchObjTimer,
            Action yieldFarMechanic)
        {
            var ctx = frame.Ctx;
            var gc = ctx.Game;
            var playerPos = frame.PlayerPos;
            var safety = frame.Safety;

            // 1) Eldritch Altar en route (grab immediately when SafeForQuickClick or already mid-click)
            if (!lootHasPending && _pendingInteractableId == 0 && (safety.SafeForQuickClick || ctx.AltarHandler.IsBusy))
            {
                AltarTickResult routeAltarRes;
                using (ctx.Perf.SectionScope("altar.tick"))
                    routeAltarRes = ctx.AltarHandler.Tick(ctx);
                if (routeAltarRes == AltarTickResult.Busy)
                {
                    touchObjTimer();
                    _setStatus($"[{activeName}] Taking Eldritch Altar on route", "RouteAltar");
                    return WaveTaskResult.Handled;
                }
            }

            // 2) Continue or safely abort an in-progress mid-walk Shrine/Strongbox click
            if (_pendingInteractableId != 0 && ctx.Interaction.IsBusy)
            {
                bool preClickAmbush = _pendingIsStrongbox && ctx.Interaction.ClickAttempts == 0 &&
                                      (safety.HasMeleeAmbush || safety.NearestLiveMobDist <= 20f || safety.EffectiveHpPercent < 0.78f);
                bool shouldAbort = _pendingIsStrongbox
                    ? (safety.ShouldAbortWorldClick || safety.EffectiveHpPercent < 0.72f || preClickAmbush)
                    : safety.ShouldAbortQuickClick;
                if (shouldAbort)
                {
                    bool retreatedFromBox = CancelPending(ctx);
                    return retreatedFromBox ? WaveTaskResult.Handled : WaveTaskResult.Continue;
                }

                if (TryPostClickStrongboxEscape(ctx, playerPos, safety, $"route to {activeName}"))
                {
                    _setStatus($"[{activeName}] Strongbox clicked — retreating!", "StrongboxRetreat");
                    return WaveTaskResult.Handled;
                }

                bool preBuffBox = _pendingIsStrongbox && Vector2.Distance(playerPos, _pendingTargetPos) <= 28f;
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: preBuffBox);

                touchObjTimer();
                ctx.Combat.ForceReleaseChannel();
                var shRes = ctx.Interaction.Tick(gc, combatPaused: false);
                bool triggeredRetreat = HandleInteractableResult(ctx, shRes, $"route to {activeName}");
                if (triggeredRetreat)
                {
                    _setStatus($"[{activeName}] Strongbox opened — retreating!", "StrongboxRetreat");
                    return WaveTaskResult.Handled;
                }
                var label = _pendingIsStrongbox ? "Strongbox" : "Shrine";
                _setStatus($"[{activeName}] Activating {label} on route", _pendingIsStrongbox ? "RouteStrongbox" : "RouteShrine");
                return WaveTaskResult.Handled;
            }

            // 3) Opportunistic Shrine / Altar on route (<= 85g), or yield far walk (> 85g)
            if (ctx.Interaction.IsBusy || _pendingInteractableId != 0 || lootHasPending)
                return WaveTaskResult.Continue;

            if (distToFarObj > 85f && ctx.AltarHandler.HasNearbyAltar(ctx, playerPos, 85f))
            {
                yieldFarMechanic();
                ctx.Log($"[WorldTask] Yielding far {activeName} ({distToFarObj:F0}g) to claim nearby Eldritch Altar on route");
                _setStatus("Claiming Eldritch Altar on route", "YieldForRouteAltar");
                return WaveTaskResult.Handled;
            }

            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter != null && inter.IsEnabled(inter.Shrines))
            {
                Entity? routeShrine = null;
                float routeShrineDist = 48f;
                bool guardedRouteShrine = false;

                void CheckRouteShrine(Entity? s)
                {
                    if (!IsAvailableShrine(s)) return;
                    float d = Vector2.Distance(playerPos, s!.GridPosNum);
                    if (d >= routeShrineDist) return;
                    if (InteractionSafetyGuard.IsPointGuarded(gc, s.GridPosNum, 12f, ctx.Threat, checkHostiles: false))
                    {
                        if (d <= 48f) guardedRouteShrine = true;
                        return;
                    }
                    routeShrineDist = d;
                    routeShrine = s;
                }

                foreach (var s in ctx.Entities.Shrines) CheckRouteShrine(s);
                if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                    gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Shrine, out var liveRouteS))
                {
                    foreach (var s in liveRouteS) CheckRouteShrine(s);
                }

                if (routeShrine != null && safety.SafeForQuickClick)
                {
                    touchObjTimer();
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    ctx.Combat.ForceReleaseChannel();
                    if (ctx.Interaction.InteractWithEntity(routeShrine, ctx.Navigation))
                    {
                        _pendingInteractableId = routeShrine.Id;
                        _pendingIsStrongbox = false;
                        _pendingTargetPos = routeShrine.GridPosNum;
                        ctx.Log($"[WorldTask] Grabbing Shrine '{routeShrine.RenderName ?? "Shrine"}' (id={routeShrine.Id}, dist={routeShrineDist:F0}g) on route to {activeName}");
                        _setStatus($"[{activeName}] Shrine on route: {routeShrine.RenderName}", "RouteShrine");
                        return WaveTaskResult.Handled;
                    }
                }
                else if ((guardedRouteShrine || routeShrine != null) && distToFarObj > 85f)
                {
                    yieldFarMechanic();
                    ctx.Log($"[WorldTask] Yielding far {activeName} ({distToFarObj:F0}g) to clear & grab nearby Shrine on route");
                    _setStatus("Clearing Shrine on route", "YieldForRouteShrine");
                    return WaveTaskResult.Handled;
                }
            }

            if (inter != null && inter.IsEnabled(inter.Strongboxes))
            {
                Entity? routeBox = null;
                float routeBoxDist = 38f;
                bool guardedRouteBox = false;
                var seenBoxIds = new HashSet<uint>();

                void CheckRouteBox(Entity? c)
                {
                    if (!IsAvailableStrongbox(c)) return;
                    if (!seenBoxIds.Add(c!.Id)) return;
                    float d = Vector2.Distance(playerPos, c.GridPosNum);
                    if (d >= routeBoxDist) return;
                    if (InteractionSafetyGuard.IsPointGuarded(gc, c.GridPosNum, 24f, ctx.Threat, checkHostiles: frame.IsRanged))
                    {
                        if (d <= 75f) guardedRouteBox = true;
                        return;
                    }
                    routeBoxDist = d;
                    routeBox = c;
                }

                foreach (var c in ctx.Entities.Chests) CheckRouteBox(c);
                if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                    gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Chest, out var liveRouteC))
                {
                    foreach (var c in liveRouteC) CheckRouteBox(c);
                }

                // Never open a Strongbox right next to an active Cauldron (<= 75g) or while Q blink is on cooldown!
                if (routeBox != null && safety.SafeForWorldClick && distToFarObj > 75f)
                {
                    if (!IsStrongboxEscapeReady(ctx, routeBox.Id))
                    {
                        _setStatus("Waiting for blink before Strongbox", "StrongboxWaitBlink");
                        return WaveTaskResult.Handled;
                    }
                    touchObjTimer();
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    ctx.Combat.ForceReleaseChannel();
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                    if (ctx.Interaction.InteractWithEntity(routeBox, ctx.Navigation))
                    {
                        _pendingInteractableId = routeBox.Id;
                        _pendingIsStrongbox = true;
                        _pendingTargetPos = routeBox.GridPosNum;
                        ctx.Log($"[WorldTask] Opening Strongbox '{routeBox.RenderName ?? "Strongbox"}' (id={routeBox.Id}, dist={routeBoxDist:F0}g) on route to {activeName}");
                        _setStatus($"[{activeName}] Strongbox on route: {routeBox.RenderName}", "RouteStrongbox");
                        return WaveTaskResult.Handled;
                    }
                }
                else if ((guardedRouteBox || routeBox != null) && distToFarObj > 85f)
                {
                    yieldFarMechanic();
                    ctx.Log($"[WorldTask] Yielding far {activeName} ({distToFarObj:F0}g) to clear & open nearby Strongbox on route");
                    _setStatus("Clearing Strongbox on route", "YieldForRouteStrongbox");
                    return WaveTaskResult.Handled;
                }
            }

            return WaveTaskResult.Continue;
        }

        /// <summary>
        /// Returns a navigation target for a remembered out-of-bubble Shrine spotted earlier
        /// (used by P6:ExploreAndBoss when no closer live world object exists).
        /// </summary>
        public Vector2? TryGetRememberedShrineTarget(BotContext ctx, Vector2 playerPos, out float bestDist)
        {
            bestDist = float.MaxValue;
            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter == null || !inter.IsEnabled(inter.Shrines) || _radar.RememberedShrines.Count == 0)
                return null;

            // Priority #1 (Shrines): route to radar-spotted Shrines up to 320g (450g if Required)
            // so the character grabs speed/damage/defense buffs BEFORE Altars, Legion, and Cauldrons!
            float remMaxDist = inter.IsRequired(inter.Shrines) ? 450f : 320f;
            Vector2? bestRem = null;
            foreach (var kv in _radar.RememberedShrines)
            {
                if (_failedInteractables.Contains(kv.Key)) continue;
                if (_interactableRetryAfter.TryGetValue(kv.Key, out var rAt) && DateTime.Now < rAt) continue;
                var snapped = ctx.Exploration.SnapToActiveBlob(kv.Value, 32f) ?? kv.Value;
                if (_isFailedExploreTarget(snapped)) continue;
                float d = Vector2.Distance(playerPos, snapped);
                if (d <= remMaxDist && d < bestDist)
                {
                    bestDist = d;
                    bestRem = snapped;
                }
            }
            return bestRem;
        }

        /// <summary>
        /// Returns a navigation target for a remembered unopened Strongbox or a freshly triggered
        /// opening Strongbox (so the bot returns to loot its burst after kiting the ambush pack).
        /// </summary>
        public Vector2? TryGetRememberedStrongboxTarget(
            BotContext ctx,
            Vector2 playerPos,
            out float bestDist,
            out bool isOpeningLootWait)
        {
            bestDist = float.MaxValue;
            isOpeningLootWait = false;
            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter == null || !inter.IsEnabled(inter.Strongboxes))
                return null;

            // 1. Freshly clicked strongboxes still spawning/unlocking: NEVER walk back on top of an
            //    exploding Strongbox (Ice Nova / Detonate Dead / Corpse Explosion) during the first 5.0s!
            //    Only return to collect its loot burst after 5.0s once safe.
            if (_radar.OpeningStrongboxes.Count > 0)
            {
                var now = DateTime.Now;
                Vector2? bestOpen = null;
                foreach (var kv in _radar.OpeningStrongboxes)
                {
                    if (_failedInteractables.Contains(kv.Key)) continue;
                    if ((now - kv.Value.StartedAt).TotalSeconds < 5.0) continue;
                    if (ctx.Threat.IsPointInHazard(kv.Value.Pos, 18f)) continue;
                    var snapped = ctx.Exploration.SnapToActiveBlob(kv.Value.Pos, 32f) ?? kv.Value.Pos;
                    if (_isFailedExploreTarget(snapped)) continue;
                    float d = Vector2.Distance(playerPos, snapped);
                    if (d > 32f && d <= 220f && d < bestDist)
                    {
                        bestDist = d;
                        bestOpen = snapped;
                    }
                }
                if (bestOpen.HasValue)
                {
                    isOpeningLootWait = true;
                    return bestOpen;
                }
            }

            if (_radar.RememberedStrongboxes.Count == 0)
                return null;

            float remMaxDist = inter.IsRequired(inter.Strongboxes) ? 450f : 160f;
            Vector2? bestRem = null;
            foreach (var kv in _radar.RememberedStrongboxes)
            {
                if (_failedInteractables.Contains(kv.Key)) continue;
                if (_interactableRetryAfter.TryGetValue(kv.Key, out var rAt) && DateTime.Now < rAt) continue;
                var snapped = ctx.Exploration.SnapToActiveBlob(kv.Value, 32f) ?? kv.Value;
                if (_isFailedExploreTarget(snapped)) continue;
                float d = Vector2.Distance(playerPos, snapped);
                if (d <= remMaxDist && d < bestDist)
                {
                    bestDist = d;
                    bestRem = snapped;
                }
            }
            return bestRem;
        }

        private bool IsAvailableStrongbox(Entity? chest)
        {
            if (chest == null || !chest.IsValid || !chest.IsTargetable || chest.IsOpened) return false;
            if (_failedInteractables.Contains(chest.Id) || _radar.IsStrongboxCompleted(chest.Id)) return false;
            if (_interactableRetryAfter.TryGetValue(chest.Id, out var rAt) && DateTime.Now < rAt) return false;
            if (!PassiveRadarService.IsStrongboxEntity(chest, out var chestComp)) return false;
            if (chestComp?.IsOpened == true || chestComp?.IsLocked == true) return false;
            return true;
        }

        private bool IsAvailableShrine(Entity? s)
        {
            if (s == null || !s.IsValid || !s.IsTargetable) return false;
            if (_failedInteractables.Contains(s.Id) || _radar.IsShrineCompleted(s.Id)) return false;
            if (_interactableRetryAfter.TryGetValue(s.Id, out var rAt) && DateTime.Now < rAt) return false;
            try
            {
                if (s.TryGetComponent<Shrine>(out var shComp) && shComp != null && !shComp.IsAvailable)
                    return false;
            }
            catch { }
            return true;
        }

        private Entity? FindBestLiveInteractable(
            BotContext ctx,
            Vector2 playerPos,
            bool isRanged,
            WorldThreatSnapshot safety,
            out string bestKind,
            out float bestDist)
        {
            bestKind = "";
            bestDist = float.MaxValue;
            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter == null) return null;

            var gc = ctx.Game;
            Entity? best = null;
            string foundKind = "";
            float foundDist = float.MaxValue;
            float bestScore = float.MaxValue;

            void Consider(Entity e, string kind, float maxRange, float priorityBonus, bool isShrine, bool isStrongbox = false)
            {
                if (e == null || !e.IsValid || !e.IsTargetable) return;
                if (InteractionSystem.IsBlacklistedTrialEntity(e)) return;
                if (_failedInteractables.Contains(e.Id)) return;
                if (_interactableRetryAfter.TryGetValue(e.Id, out var retryAt) && DateTime.Now < retryAt) return;

                float dist = Vector2.Distance(playerPos, e.GridPosNum);
                if (dist > maxRange) return;

                // Shrines ALWAYS spawn inside a monster pack — never reject a Shrine because of nearby mobs
                // (only reject if the Shrine itself sits in a lethal ground hazard). Strongboxes check close mobs (<= 20g).
                bool checkHostilesForThis = !isShrine && isRanged;
                if (InteractionSafetyGuard.IsPointGuarded(gc, e.GridPosNum, isShrine ? 12f : 20f, ctx.Threat, checkHostiles: checkHostilesForThis))
                {
                    if (isShrine && dist <= 125f) HasGuardedShrineNearby = true;
                    if (isStrongbox && dist <= 105f) HasGuardedStrongboxNearby = true;
                    return;
                }

                bool safeForThis = isStrongbox ? safety.SafeForWorldClick : safety.SafeForQuickClick;
                if (!safeForThis)
                {
                    if (isShrine && dist <= 125f) HasGuardedShrineNearby = true;
                    if (isStrongbox && dist <= 105f) HasGuardedStrongboxNearby = true;
                    return;
                }

                var snap = ctx.Exploration.SnapToActiveBlob(e.GridPosNum, 18f);
                if (!snap.HasValue && dist > 28f) return;

                float score = dist - priorityBonus;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = e;
                    foundKind = kind;
                    foundDist = dist;
                }
            }

            // 1. Shrines (highest priority interactable — speed/damage/defense buffs).
            // Keep direct InteractWithEntity range tight (<= 62g, on-screen!) so distant Shrines are
            // approached at full speed via P6 Explore (with W Blink Arrow + Quicksilver + bow combat)
            // and then clicked in 0.5s instead of slow non-combat InteractionSystem walking for 15-27s!
            if (inter.IsEnabled(inter.Shrines))
            {
                float maxRange = inter.IsRequired(inter.Shrines) ? 48f : 44f;
                var seenShrineIds = new HashSet<long>();
                void CheckShrine(Entity? shrine)
                {
                    if (!IsAvailableShrine(shrine)) return;
                    if (!seenShrineIds.Add(shrine!.Id)) return;
                    Consider(shrine, "Shrine", maxRange, priorityBonus: 90f, isShrine: true);
                }

                foreach (var shrine in ctx.Entities.Shrines)
                    CheckShrine(shrine);

                if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                    gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Shrine, out var liveShrines))
                {
                    foreach (var shrine in liveShrines)
                        CheckShrine(shrine);
                }
            }

            // 2. Strongboxes, Heist Caches, Djinn Caches
            bool wantStrongbox = inter.IsEnabled(inter.Strongboxes);
            bool wantHeist = inter.IsEnabled(inter.HeistCaches);
            bool wantDjinn = inter.IsEnabled(inter.DjinnCaches);
            if (wantStrongbox || wantHeist || wantDjinn)
            {
                var seenChestIds = new HashSet<uint>();
                void CheckChest(Entity? chest)
                {
                    if (chest == null || !chest.IsValid || !chest.IsTargetable || chest.IsOpened) return;
                    if (!seenChestIds.Add(chest.Id)) return;
                    var path = chest.Path ?? "";
                    if (path.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("Legion", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("Augury", StringComparison.OrdinalIgnoreCase))
                        return;

                    bool isStrongbox = PassiveRadarService.IsStrongboxEntity(chest, out var chestComp);
                    if (chestComp?.IsOpened == true || chestComp?.IsLocked == true) return;

                    if (wantStrongbox && isStrongbox && !_radar.IsStrongboxCompleted(chest.Id))
                    {
                        float maxRange = inter.IsRequired(inter.Strongboxes) ? 38f : 35f;
                        float bonus = inter.IsRequired(inter.Strongboxes) ? 55f : 30f;
                        if (Vector2.Distance(playerPos, chest.GridPosNum) <= maxRange &&
                            !IsStrongboxEscapeReady(ctx, chest.Id))
                        {
                            HasGuardedStrongboxNearby = true;
                            return;
                        }
                        Consider(chest, "Strongbox", maxRange, priorityBonus: bonus, isShrine: false, isStrongbox: true);
                    }
                    else if (wantHeist && (path.Contains("HeistChest", StringComparison.OrdinalIgnoreCase) ||
                                           path.Contains("SmugglersCache", StringComparison.OrdinalIgnoreCase) ||
                                           (chest.RenderName?.Contains("Smuggler", StringComparison.OrdinalIgnoreCase) == true)))
                    {
                        float maxRange = inter.IsRequired(inter.HeistCaches) ? 75f : 60f;
                        Consider(chest, "Heist Cache", maxRange, priorityBonus: 20f, isShrine: false);
                    }
                    else if (wantDjinn && path.Contains("Djinn", StringComparison.OrdinalIgnoreCase))
                    {
                        float maxRange = inter.IsRequired(inter.DjinnCaches) ? 75f : 60f;
                        Consider(chest, "Djinn Cache", maxRange, priorityBonus: 20f, isShrine: false);
                    }
                }

                foreach (var chest in ctx.Entities.Chests)
                    CheckChest(chest);

                if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                    gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Chest, out var liveChests))
                {
                    foreach (var chest in liveChests)
                        CheckChest(chest);
                }
            }

            // 3. Memory Tears & Crafting Recipes
            bool wantMemory = inter.IsEnabled(inter.MemoryTears);
            bool wantCraft = inter.IsEnabled(inter.CraftingRecipes);
            if (wantMemory || wantCraft)
            {
                foreach (var e in ctx.Entities.ById.Values)
                {
                    if (e == null || !e.IsValid || !e.IsTargetable) continue;
                    var path = e.Path ?? "";
                    if (wantMemory && path.Contains("MemoryTear", StringComparison.OrdinalIgnoreCase))
                    {
                        float maxRange = inter.IsRequired(inter.MemoryTears) ? 150f : 65f;
                        Consider(e, "Memory Tear", maxRange, priorityBonus: 25f, isShrine: false);
                    }
                    else if (wantCraft && path.Contains("CraftingUnlock", StringComparison.OrdinalIgnoreCase))
                    {
                        float maxRange = inter.IsRequired(inter.CraftingRecipes) ? 140f : 55f;
                        Consider(e, "Crafting Recipe", maxRange, priorityBonus: 10f, isShrine: false);
                    }
                }
            }

            bestKind = foundKind;
            bestDist = foundDist;
            return best;
        }

        private bool HandleInteractableResult(BotContext ctx, InteractionResult res, string contextLabel)
        {
            if (res == InteractionResult.InProgress || res == InteractionResult.None)
                return false;

            bool triggeredStrongboxRetreat = false;
            if (res == InteractionResult.Succeeded)
            {
                long id = _pendingInteractableId;
                bool wasBox = _pendingIsStrongbox;
                var boxPos = _pendingTargetPos;
                ctx.Log($"[WorldTask] Activated id={id} ({contextLabel})");
                if (wasBox)
                    _radar.MarkStrongboxOpening((uint)id, boxPos);
                else
                    _radar.MarkShrineCompleted((uint)id);
                _interactableFailCount.Remove(id);
                _interactableRetryAfter.Remove(id);

                ClearPendingId();
                if (wasBox && _onStrongboxOpened != null)
                {
                    _onStrongboxOpened(ctx, boxPos);
                    triggeredStrongboxRetreat = true;
                }
                return triggeredStrongboxRetreat;
            }
            else if (res == InteractionResult.Failed)
            {
                var reason = ctx.Interaction.LastFailReason;
                ctx.Perf.RecordFailure("interact", string.IsNullOrEmpty(reason) ? "(unknown)" : reason);
                int fails = _interactableFailCount.GetValueOrDefault(_pendingInteractableId) + 1;
                _interactableFailCount[_pendingInteractableId] = fails;
                if (string.Equals(reason, "entity left bubble", StringComparison.OrdinalIgnoreCase))
                {
                    // Transient unload (e.g. Boss Arena transition or fast dash) — never blacklist or mark done!
                    _interactableRetryAfter[_pendingInteractableId] = DateTime.Now.AddSeconds(0.5);
                    ctx.Log($"[WorldTask] Interactable id={_pendingInteractableId} left bubble — keeping active for retry");
                }
                else if (fails >= 3 || string.Equals(reason, "entity gone before click", StringComparison.OrdinalIgnoreCase))
                {
                    _failedInteractables.Add(_pendingInteractableId);
                    if (_pendingIsStrongbox)
                        _radar.ForgetStrongbox((uint)_pendingInteractableId);
                    else
                        _radar.ForgetShrine((uint)_pendingInteractableId);
                    ctx.Log($"[WorldTask] Interactable id={_pendingInteractableId} failed #{fails} ({reason}) — skipping");
                }
                else
                {
                    _interactableRetryAfter[_pendingInteractableId] = DateTime.Now.AddSeconds(4.0);
                    ctx.Log($"[WorldTask] Interactable id={_pendingInteractableId} failed #{fails} ({reason}) — retry in 4s");
                }
            }

            ClearPendingId();
            return false;
        }

        private WaveTaskResult SyncBossInvocation(WaveTickFrame frame)
        {
            var ctx = frame.Ctx;
            var gc = ctx.Game;
            var config = frame.Config;

            float currentCoverage = ctx.Exploration.ActiveBlobCoverage;
            float configuredMinCov = config.MinCoverage > 0f
                ? config.MinCoverage
                : ctx.Settings.Farming.MinCoverage.Value;

            bool hasUnfinishedRememberedNow = false;
            bool hasMissingCounterCauldrons = false;
            foreach (var m in ctx.Mechanics.AllMechanics)
            {
                if (m is AuguryMechanic augChk &&
                    !string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                {
                    if (augChk.RememberedCauldronCount > 0)
                        hasUnfinishedRememberedNow = true;
                    if (augChk.HasUncollectedAreaCauldrons)
                        hasMissingCounterCauldrons = true;
                }
                else if (m is HarvestMechanic harvChk &&
                         !string.Equals(ctx.Settings.Mechanics.Harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                {
                    if (harvChk.RememberedChestCount > 0)
                        hasUnfinishedRememberedNow = true;
                }
                else if (m is LegionMechanic legChk &&
                         !string.Equals(ctx.Settings.Mechanics.Legion.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                {
                    if (legChk.RememberedMonolithCount > 0)
                        hasUnfinishedRememberedNow = true;
                }
            }

            float requiredCovForBossInvoke = hasMissingCounterCauldrons
                ? MathF.Max(configuredMinCov, 0.94f)
                : configuredMinCov;
            bool allowBossInvokeNow = _isInBossArena() ||
                (!hasUnfinishedRememberedNow &&
                 (currentCoverage >= requiredCovForBossInvoke || _isClearPlanComplete()) &&
                 !AuguryMechanic.HasNearbyUnfinishedCauldron(ctx, 180f));

            foreach (var m in ctx.Mechanics.AllMechanics)
                if (m is AuguryMechanic augSync)
                    augSync.AllowBossInvocation = allowBossInvokeNow;

            if (allowBossInvokeNow &&
                ctx.Mechanics.ActiveMechanic == null &&
                (_isInBossArena() || _sawUniqueBoss() || ctx.Combat.BestTarget?.Rarity == MonsterRarity.Unique) &&
                (DateTime.Now - _lastUrgentBossAuguryScan).TotalMilliseconds >= 250)
            {
                _lastUrgentBossAuguryScan = DateTime.Now;
                var urgentBossAugury = ctx.Mechanics.DetectUrgentBossAugury(ctx);
                if (urgentBossAugury != null)
                {
                    if (ctx.Interaction.IsBusy)
                        ctx.Interaction.Cancel(gc);
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    if (ctx.Combat.IsChanneling)
                        BotInput.ReleaseAllKeys();
                    ctx.Mechanics.SetActive(urgentBossAugury);
                    var mechResult = ctx.Mechanics.TickActive(ctx);
                    if (mechResult == MechanicResult.InProgress)
                    {
                        _touchProgress();
                        _setStatus($"Mechanic: {urgentBossAugury.Name} — {urgentBossAugury.Status}", "Mechanic: BossInvoke");
                        return WaveTaskResult.Handled;
                    }
                }
            }

            return WaveTaskResult.Continue;
        }
    }
}
