using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using System.Numerics;
using System.Windows.Forms;
using AutoExile.Systems;

namespace AutoExile.Mechanics
{
    /// <summary>
    /// Handles PoE 3.30 Mirror of Delirium farming (e.g. Tropical Island Simulacrum):
    ///   1. Detects Mirror of Delirium near map entrance and routes STRAIGHT THROUGH it (never around).
    ///   2. Holds a short micro-pause (0.75s) so the fog wave expands forward.
    ///   3. Tracks active Delirium fog during the run (used by WaveTick for forward-only clearing).
    ///   4. CRITICAL post-boss hook: blocks portal opening while fog is active, clicks the bottom-right
    ///      '>>' (End Delirium Encounter) button (with timer-expiry fallback), waits 3.2s for the full
    ///      reward explosion (100-220+ Simulacrum Splinters, Delirium Orbs, Stacked Decks, Divines),
    ///      resets stacked ground labels (Z toggle), and allows full loot sweep before opening portal!
    /// </summary>
    public class DeliriumMechanic : IMapMechanic
    {
        public string Name => "Delirium";
        public string Status { get; private set; } = "";
        public Vector2? AnchorGridPos => _mirrorPos;
        public bool IsEncounterActive => _phase == Phase.WalkThroughMirror || _phase == Phase.PostMirrorPause;
        public bool IsComplete => _phase == Phase.FogRunning || _phase == Phase.Done;

        public bool MirrorTriggered => _mirrorTriggered;
        public bool IsFogCurrentlyActive => _fogActiveLastTick;

        private enum Phase
        {
            Idle,
            WalkThroughMirror,
            PostMirrorPause,
            FogRunning,
            Done,
        }

        private Phase _phase = Phase.Idle;
        private long _mirrorEntityId;
        private Vector2? _mirrorPos;
        private Vector2 _walkThroughTarget;
        private DateTime _phaseStartedAt = DateTime.MinValue;
        private bool _mirrorTriggered;
        private bool _fogActiveLastTick;

        // Mid-map early fog termination tracking (Active -> Ended before map boss dies)
        private bool _fogEverSustainedActive;
        private DateTime _fogFirstActiveAt = DateTime.MinValue;
        private DateTime _fogInactiveSince = DateTime.MinValue;
        private bool _earlyFogCollectorActive;
        private bool _earlyFogLootCollected;

        // Dynamic reward explosion tracking (shared by post-boss & mid-map early fog end)
        private enum RewardCollectPhase
        {
            None,
            EndingFog,
            WaitingLootExplosion,
            LabelUnstick,
            LootSweep,
            Finished,
        }

        private RewardCollectPhase _postBossPhase = RewardCollectPhase.None;
        private DateTime _postBossStartedAt = DateTime.MinValue;
        private DateTime _postBossPhaseAt = DateTime.MinValue;
        private DateTime _lastEndClickAt = DateTime.MinValue;
        private int _endClickAttempts;
        private bool _loggedButtonDiag;
        private int _labelResetStep;

        private readonly HashSet<uint> _seenGroundLabelIds = new();
        private DateTime _lastNewLootLabelAt = DateTime.MinValue;
        private int _newDeliriumLabelsObserved;

        public bool Detect(BotContext ctx)
        {
            var cfg = ctx.Settings.Mechanics.Delirium;
            if (string.Equals(cfg.Mode.Value, MechanicMode.Skip.ToString(), StringComparison.OrdinalIgnoreCase))
                return false;

            var gc = ctx.Game;
            if (gc?.Player == null) return false;

            _fogActiveLastTick = IsDeliriumFogActive(gc);

            if (_mirrorTriggered || _phase != Phase.Idle)
                return false;

            if (_fogActiveLastTick)
            {
                _mirrorTriggered = true;
                _phase = Phase.FogRunning;
                Status = "Delirium fog already active";
                return false;
            }

            var mirror = FindMirrorEntity(gc);
            if (mirror == null) return false;

            var playerPos = gc.Player.GridPosNum;
            var mPos = mirror.GridPosNum;
            if (Vector2.Distance(playerPos, mPos) > 160f) return false;

            _mirrorEntityId = mirror.Id;
            _mirrorPos = mPos;

            // Compute a target point 22 grid units PAST the Mirror so the bot walks straight THROUGH it
            var dir = mPos - playerPos;
            float len = dir.Length();
            var unit = len > 1f ? dir / len : new Vector2(1f, 0f);
            _walkThroughTarget = mPos + unit * 22f;

            _phase = Phase.WalkThroughMirror;
            _phaseStartedAt = DateTime.Now;
            Status = "Walking through Mirror of Delirium";
            ctx.Log($"[Delirium] Detected Mirror at ({mPos.X:F0},{mPos.Y:F0}) — walking straight through to ({_walkThroughTarget.X:F0},{_walkThroughTarget.Y:F0})");
            return true;
        }

        public MechanicResult Tick(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Player == null) return MechanicResult.Idle;

            var cfg = ctx.Settings.Mechanics.Delirium;
            _fogActiveLastTick = IsDeliriumFogActive(gc);

            switch (_phase)
            {
                case Phase.WalkThroughMirror:
                {
                    if (_fogActiveLastTick)
                    {
                        _mirrorTriggered = true;
                        _phase = Phase.PostMirrorPause;
                        _phaseStartedAt = DateTime.Now;
                        ctx.Navigation.Stop(gc);
                        Status = $"Mirror triggered — fog settle ({cfg.PauseAfterMirrorSeconds.Value:F2}s)";
                        ctx.Log("[Delirium] Mirror activated (fog active) — brief settle pause");
                        return MechanicResult.InProgress;
                    }

                    var mirror = FindMirrorEntity(gc);
                    var playerPos = gc.Player.GridPosNum;
                    float distToMirror = _mirrorPos.HasValue ? Vector2.Distance(playerPos, _mirrorPos.Value) : 999f;

                    // Mirror disappears or stops being targetable immediately upon walking through it
                    if (mirror == null && distToMirror <= 30f)
                    {
                        _mirrorTriggered = true;
                        _phase = Phase.PostMirrorPause;
                        _phaseStartedAt = DateTime.Now;
                        ctx.Navigation.Stop(gc);
                        Status = $"Mirror crossed — fog settle ({cfg.PauseAfterMirrorSeconds.Value:F2}s)";
                        ctx.Log("[Delirium] Mirror crossed — holding settle pause");
                        return MechanicResult.InProgress;
                    }

                    if ((DateTime.Now - _phaseStartedAt).TotalSeconds > 6.5)
                    {
                        _mirrorTriggered = true;
                        _phase = Phase.FogRunning;
                        Status = "Mirror walk timed out — proceeding forward";
                        ctx.Log("[Delirium] Mirror walk timeout (6.5s) — proceeding forward");
                        return MechanicResult.Complete;
                    }

                    // Move straight through the mirror plane (try walk-through target, fallback mirror pos itself)
                    var dest = _walkThroughTarget;
                    if (!ctx.Navigation.IsNavigating || Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, dest) > 15f)
                    {
                        if (!ctx.Navigation.NavigateTo(gc, dest) && _mirrorPos.HasValue)
                            ctx.Navigation.NavigateTo(gc, _mirrorPos.Value);
                    }
                    ctx.Navigation.Tick(gc);
                    Status = $"Crossing Mirror ({distToMirror:F0}g)";
                    return MechanicResult.InProgress;
                }

                case Phase.PostMirrorPause:
                {
                    // Allow combat skills while pausing if mobs are right on top of us
                    ctx.Combat.SuppressPositioning = true;
                    ctx.Combat.Tick(ctx);

                    float pauseSec = Math.Clamp(cfg.PauseAfterMirrorSeconds.Value, 0.2f, 2.0f);
                    if ((DateTime.Now - _phaseStartedAt).TotalSeconds >= pauseSec)
                    {
                        _phase = Phase.FogRunning;
                        Status = "Delirium fog running — pushing forward";
                        ctx.Log($"[Delirium] Settle complete ({pauseSec:F2}s) — starting linear fog push");
                        return MechanicResult.Complete;
                    }
                    return MechanicResult.InProgress;
                }

                case Phase.FogRunning:
                case Phase.Done:
                    return MechanicResult.Complete;

                default:
                    return MechanicResult.Idle;
            }
        }

        /// <summary>
        /// Monitors active Delirium fog throughout the map (before the Map Boss dies).
        /// If fog transitions from sustained Active -> Ended early anywhere in the map,
        /// pauses exploration on the spot, runs the dynamic 5.0-8.0s loot explosion wait
        /// (1.75s quiet window on ItemsOnGroundLabelsVisible), toggles Z labels, and sweeps
        /// all dropped Splinters/Orbs/Divines before letting the bot continue to the boss.
        /// Returns TRUE while collecting early-ended Delirium rewards.
        /// </summary>
        public bool TickMidMapFogMonitor(BotContext ctx, Action<BotContext> scanAndLootTick, Func<BotContext, bool> hasPendingOrNearbyLoot)
        {
            var cfg = ctx.Settings.Mechanics.Delirium;
            if (string.Equals(cfg.Mode.Value, MechanicMode.Skip.ToString(), StringComparison.OrdinalIgnoreCase))
                return false;

            var gc = ctx.Game;
            if (gc?.Player == null || !gc.Player.IsAlive) return false;

            bool fogActive = IsDeliriumFogActive(gc);
            _fogActiveLastTick = fogActive;

            if (fogActive)
            {
                if (_fogFirstActiveAt == DateTime.MinValue)
                    _fogFirstActiveAt = DateTime.Now;
                if ((DateTime.Now - _fogFirstActiveAt).TotalSeconds >= 2.0)
                    _fogEverSustainedActive = true;
                _fogInactiveSince = DateTime.MinValue;
                _earlyFogLootCollected = false;
                return false;
            }

            // If we are currently sweeping an early fog-end loot burst, drive it to completion
            if (_earlyFogCollectorActive)
            {
                bool stillBusy = TickRewardExplosionCollector(ctx, isPostBoss: false, scanAndLootTick, hasPendingOrNearbyLoot);
                if (!stillBusy)
                {
                    _earlyFogCollectorActive = false;
                    _earlyFogLootCollected = true;
                    _postBossPhase = RewardCollectPhase.None;
                }
                return stillBusy;
            }

            // Detect sustained Active -> Ended transition anywhere in the map (0.65s debounce against 1-frame UI hiccup)
            if (_fogEverSustainedActive && !_earlyFogLootCollected && (_mirrorTriggered || _phase == Phase.FogRunning))
            {
                if (_fogInactiveSince == DateTime.MinValue)
                    _fogInactiveSince = DateTime.Now;

                if ((DateTime.Now - _fogInactiveSince).TotalSeconds >= 0.65)
                {
                    _earlyFogCollectorActive = true;
                    _postBossPhase = RewardCollectPhase.WaitingLootExplosion;
                    _postBossStartedAt = DateTime.Now;
                    _postBossPhaseAt = DateTime.Now;
                    _labelResetStep = 0;
                    BeginDynamicLootWaitSnapshot(gc);
                    ctx.Navigation.Stop(gc);
                    ctx.Log("[Delirium] Fog ended early in-map (Active -> Ended) — holding position for dynamic reward explosion & loot sweep!");
                    Status = "Delirium fog ended early — waiting for loot explosion";
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// CRITICAL post-boss Delirium reward collector.
        /// Call right before opening the exit portal after the Map Boss is killed.
        /// Returns TRUE while still ending Delirium / waiting for the loot explosion / sweeping drops
        /// (caller MUST NOT open portal while this returns true).
        /// Returns FALSE once Delirium rewards have dropped and been collected (safe to open portal).
        /// </summary>
        public bool TickPostBossEndAndLoot(BotContext ctx, Action<BotContext> scanAndLootTick, Func<BotContext, bool> hasPendingOrNearbyLoot)
        {
            var cfg = ctx.Settings.Mechanics.Delirium;
            if (string.Equals(cfg.Mode.Value, MechanicMode.Skip.ToString(), StringComparison.OrdinalIgnoreCase) ||
                !cfg.EndDeliriumAfterBoss.Value)
                return false;

            var gc = ctx.Game;
            if (gc?.Player == null) return false;

            if (_postBossPhase == RewardCollectPhase.Finished)
                return false;

            bool fogActive = IsDeliriumFogActive(gc);
            _fogActiveLastTick = fogActive;

            if (_postBossPhase == RewardCollectPhase.None)
            {
                // Only engage if Delirium fog is actually running (or end button is visible)
                var endBtn = FindEndDeliriumButton(gc);
                if (!fogActive && endBtn == null)
                    return false;

                _postBossPhase = RewardCollectPhase.EndingFog;
                _postBossStartedAt = DateTime.Now;
                _postBossPhaseAt = DateTime.Now;
                _lastEndClickAt = DateTime.MinValue;
                _endClickAttempts = 0;
                _loggedButtonDiag = false;
                _labelResetStep = 0;
                ctx.Navigation.Stop(gc);
                ctx.Log($"[Delirium] Exiting map with Delirium active (fog={fogActive}, endBtn={endBtn != null}) — ending encounter BEFORE opening portal!");
            }

            return TickRewardExplosionCollector(ctx, isPostBoss: true, scanAndLootTick, hasPendingOrNearbyLoot);
        }

        private bool TickRewardExplosionCollector(BotContext ctx, bool isPostBoss, Action<BotContext> scanAndLootTick, Func<BotContext, bool> hasPendingOrNearbyLoot)
        {
            var cfg = ctx.Settings.Mechanics.Delirium;
            var gc = ctx.Game;
            if (gc?.Player == null) return false;

            double ceilingSec = isPostBoss ? 54.0 : 28.0;
            if ((DateTime.Now - _postBossStartedAt).TotalSeconds > ceilingSec)
            {
                ctx.Log($"[Delirium] {(isPostBoss ? "Post-boss" : "Mid-map")} loot collector hit {ceilingSec:F0}s ceiling — resuming");
                _postBossPhase = RewardCollectPhase.Finished;
                return false;
            }

            // Always keep combat/flasks alive if stragglers walk up during reward explosion
            ctx.Combat.SuppressPositioning = false;
            ctx.Combat.Tick(ctx);

            bool fogActive = IsDeliriumFogActive(gc);
            _fogActiveLastTick = fogActive;

            switch (_postBossPhase)
            {
                case RewardCollectPhase.EndingFog:
                {
                    var endBtn = FindEndDeliriumButton(gc);
                    if (!fogActive && endBtn == null)
                    {
                        _postBossPhase = RewardCollectPhase.WaitingLootExplosion;
                        _postBossPhaseAt = DateTime.Now;
                        BeginDynamicLootWaitSnapshot(gc);
                        float minW = Math.Clamp(cfg.PostEndLootWaitSeconds.Value, 5.0f, 8.0f);
                        float maxW = Math.Clamp(cfg.PostEndLootMaxWaitSeconds.Value, minW, 12.0f);
                        float quietW = Math.Clamp(cfg.PostEndLootQuietSeconds.Value, 1.0f, 3.5f);
                        ctx.Log($"[Delirium] Fog ended — dynamic reward explosion wait (min {minW:F1}s, max {maxW:F1}s, quiet {quietW:F2}s)...");
                        return true;
                    }

                    if (endBtn != null && _endClickAttempts < 4 && (DateTime.Now - _lastEndClickAt).TotalMilliseconds >= 650)
                    {
                        var r = endBtn.GetClientRect();
                        var wr = gc.Window.GetWindowRectangle();
                        var abs = new Vector2(wr.X + r.Center.X, wr.Y + r.Center.Y);
                        if (BotInput.Click(abs))
                        {
                            _endClickAttempts++;
                            _lastEndClickAt = DateTime.Now;
                            ctx.Log($"[Delirium] Clicked >> End Delirium Encounter button (attempt {_endClickAttempts}/4 at {r.Center.X:F0},{r.Center.Y:F0})");
                        }
                        return true;
                    }

                    if (endBtn == null && !_loggedButtonDiag && (DateTime.Now - _postBossPhaseAt).TotalSeconds >= 1.5)
                    {
                        _loggedButtonDiag = true;
                        ctx.Log("[Delirium] >> End button not matched in UI — waiting safely for Delirium fog timer to expire");
                    }

                    // Fallback: wait up to 22s for natural fog expiry if >> button wasn't found/clicked
                    if ((DateTime.Now - _postBossPhaseAt).TotalSeconds >= 22.0)
                    {
                        _postBossPhase = RewardCollectPhase.WaitingLootExplosion;
                        _postBossPhaseAt = DateTime.Now;
                        BeginDynamicLootWaitSnapshot(gc);
                        ctx.Log("[Delirium] End wait reached 22s — moving to dynamic loot explosion wait");
                    }
                    return true;
                }

                case RewardCollectPhase.WaitingLootExplosion:
                {
                    // Track newly appearing ItemsOnGroundLabelElement drops around the player
                    TrackNewGroundLootLabels(gc);

                    // Start picking up items immediately as they pop while holding phase until explosion finishes
                    scanAndLootTick(ctx);

                    float minWait = Math.Clamp(cfg.PostEndLootWaitSeconds.Value, 5.0f, 8.0f);
                    float maxWait = Math.Clamp(cfg.PostEndLootMaxWaitSeconds.Value, Math.Max(minWait, 5.0f), 12.0f);
                    float quietNeeded = Math.Clamp(cfg.PostEndLootQuietSeconds.Value, 1.5f, 3.0f);

                    double waited = (DateTime.Now - _postBossPhaseAt).TotalSeconds;
                    double quietSec = (DateTime.Now - _lastNewLootLabelAt).TotalSeconds;

                    Status = $"Delirium explosion wait ({waited:F1}s/{minWait:F0}-{maxWait:F0}s, +{_newDeliriumLabelsObserved} drops, quiet {quietSec:F1}s)";

                    bool quietSatisfied = waited >= minWait && quietSec >= quietNeeded;
                    bool maxReached = waited >= maxWait;

                    if (quietSatisfied || maxReached)
                    {
                        ctx.Log($"[Delirium] Explosion wait complete ({waited:F1}s, newLabels={_newDeliriumLabelsObserved}, quiet={quietSec:F1}s, reason={(maxReached ? "maxCap" : "quiet")}) — refreshing labels (Z)");
                        _postBossPhase = RewardCollectPhase.LabelUnstick;
                        _postBossPhaseAt = DateTime.Now;
                        _labelResetStep = 0;
                    }
                    return true;
                }

                case RewardCollectPhase.LabelUnstick:
                {
                    // Toggle ground item labels off/on once (Z key) so stacked Simulacrum Splinters/Orbs realign cleanly
                    if (_labelResetStep == 0)
                    {
                        if (BotInput.PressKey(Keys.Z))
                        {
                            _labelResetStep = 1;
                            _postBossPhaseAt = DateTime.Now;
                        }
                        return true;
                    }
                    if (_labelResetStep == 1 && (DateTime.Now - _postBossPhaseAt).TotalMilliseconds >= 160)
                    {
                        if (BotInput.PressKey(Keys.Z))
                        {
                            _labelResetStep = 2;
                            _postBossPhaseAt = DateTime.Now;
                            ctx.Log("[Delirium] Ground labels refreshed (Z toggle) — sweeping Delirium reward burst");
                            _postBossPhase = RewardCollectPhase.LootSweep;
                        }
                        return true;
                    }
                    if ((DateTime.Now - _postBossPhaseAt).TotalSeconds >= 1.2)
                    {
                        _postBossPhase = RewardCollectPhase.LootSweep;
                        _postBossPhaseAt = DateTime.Now;
                    }
                    return true;
                }

                case RewardCollectPhase.LootSweep:
                {
                    // Continue watching for delayed drops spawned right after the Z-label refresh
                    TrackNewGroundLootLabels(gc);
                    scanAndLootTick(ctx);
                    double sweepSec = (DateTime.Now - _postBossPhaseAt).TotalSeconds;
                    double quietSec = (DateTime.Now - _lastNewLootLabelAt).TotalSeconds;
                    double minSweep = isPostBoss ? 2.8 : 2.2;
                    double maxSweep = isPostBoss ? 22.0 : 16.0;
                    // Give PoE labels time to repopulate after Z toggle, and wait for quiet with ZERO loot left
                    bool stillHasLoot = hasPendingOrNearbyLoot(ctx);
                    if (sweepSec < minSweep || (sweepSec < maxSweep && (stillHasLoot || quietSec < 1.5)))
                        return true;

                    ctx.Log($"[Delirium] {(isPostBoss ? "Post-boss" : "Mid-map")} reward loot sweep complete ({sweepSec:F1}s, newLabels={_newDeliriumLabelsObserved})!");
                    _postBossPhase = RewardCollectPhase.Finished;
                    if (isPostBoss)
                        _phase = Phase.Done;
                    return false;
                }
            }

            return false;
        }

        private void BeginDynamicLootWaitSnapshot(GameController gc)
        {
            _seenGroundLabelIds.Clear();
            _newDeliriumLabelsObserved = 0;
            _lastNewLootLabelAt = DateTime.Now;
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                var pPos = gc.Player?.GridPosNum ?? Vector2.Zero;
                if (labels == null) return;
                for (int i = 0; i < labels.Count; i++)
                {
                    var lbl = labels[i];
                    var ent = lbl?.ItemOnGround;
                    if (ent == null || ent.Id == 0 || lbl?.Label?.IsVisible != true) continue;
                    if (ent.Type != ExileCore.Shared.Enums.EntityType.WorldItem) continue;
                    if (Vector2.Distance(pPos, ent.GridPosNum) <= 115f)
                        _seenGroundLabelIds.Add(ent.Id);
                }
            }
            catch { }
        }

        private void TrackNewGroundLootLabels(GameController gc)
        {
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                var pPos = gc.Player?.GridPosNum ?? Vector2.Zero;
                if (labels == null) return;
                int added = 0;
                for (int i = 0; i < labels.Count; i++)
                {
                    var lbl = labels[i];
                    var ent = lbl?.ItemOnGround;
                    if (ent == null || ent.Id == 0 || lbl?.Label?.IsVisible != true) continue;
                    if (ent.Type != ExileCore.Shared.Enums.EntityType.WorldItem) continue;
                    if (Vector2.Distance(pPos, ent.GridPosNum) > 115f) continue;
                    if (_seenGroundLabelIds.Add(ent.Id))
                        added++;
                }
                if (added > 0)
                {
                    _newDeliriumLabelsObserved += added;
                    _lastNewLootLabelAt = DateTime.Now;
                }
            }
            catch { }
        }

        private static DateTime _staticLastEndBtnCheckAt = DateTime.MinValue;
        private static bool _staticCachedEndBtnVisible;
        private static uint _staticCachedAreaHash;

        /// <summary>True when the player is currently inside an active Delirium Mirror encounter/fog.
        /// Caches the expensive UI tree walk (FindEndDeliriumButton) for 400ms to prevent FPS drops!</summary>
        public static bool IsDeliriumFogActive(GameController gc)
        {
            try
            {
                var buffs = gc.Player?.GetComponent<Buffs>()?.BuffsList;
                if (buffs != null)
                {
                    for (int i = 0; i < buffs.Count; i++)
                    {
                        var n = buffs[i]?.Name;
                        if (string.IsNullOrEmpty(n)) continue;
                        if (n.Contains("affliction", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("delirium_fog", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("delirium_mirror", StringComparison.OrdinalIgnoreCase))
                        {
                            _staticCachedEndBtnVisible = true;
                            _staticLastEndBtnCheckAt = DateTime.Now;
                            return true;
                        }
                    }
                }
            }
            catch { }

            uint curHash = gc.Area?.CurrentArea?.Hash ?? 0u;
            if (curHash != _staticCachedAreaHash)
            {
                _staticCachedAreaHash = curHash;
                _staticLastEndBtnCheckAt = DateTime.MinValue;
                _staticCachedEndBtnVisible = false;
            }
            if ((DateTime.Now - _staticLastEndBtnCheckAt).TotalMilliseconds < 400.0)
                return _staticCachedEndBtnVisible;

            _staticLastEndBtnCheckAt = DateTime.Now;
            _staticCachedEndBtnVisible = FindEndDeliriumButton(gc) != null;
            return _staticCachedEndBtnVisible;
        }

        /// <summary>
        /// Locate the bottom-right '>>' (End Delirium Encounter) UI button via tooltip/text/position.
        /// </summary>
        public static Element? FindEndDeliriumButton(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            if (ui == null) return null;
            var win = gc.Window.GetWindowRectangle();
            if (win.Width < 400 || win.Height < 300) return null;

            float minX = win.Width * 0.65f;
            float minY = win.Height * 0.60f;
            float maxY = win.Height * 0.96f;

            Element? found = null;
            void Walk(Element? el, int depth)
            {
                if (found != null || el == null || !el.IsVisible || depth > 7) return;
                var r = el.GetClientRect();
                if (r.Width >= 14 && r.Width <= 140 && r.Height >= 14 && r.Height <= 90 &&
                    r.Center.X >= minX && r.Center.Y >= minY && r.Center.Y <= maxY)
                {
                    var tip = el.Tooltip?.TextNoTags ?? "";
                    var txt = el.TextNoTags ?? "";
                    if (tip.Contains("End Delirium", StringComparison.OrdinalIgnoreCase) ||
                        tip.Contains("Delirium Encounter", StringComparison.OrdinalIgnoreCase) ||
                        txt.Contains(">>", StringComparison.OrdinalIgnoreCase))
                    {
                        found = el;
                        return;
                    }
                }

                var kids = el.Children;
                if (kids != null)
                {
                    for (int i = 0; i < kids.Count; i++)
                        Walk(kids[i], depth + 1);
                }
            }

            try { Walk(ui, 0); } catch { }
            return found;
        }

        private static Entity? FindMirrorEntity(GameController gc)
        {
            try
            {
                foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (e == null || !e.IsValid) continue;
                    var p = e.Path ?? "";
                    if (p.Contains("AfflictionInitiator", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("MirrorOfDelirium", StringComparison.OrdinalIgnoreCase))
                        return e;
                }
            }
            catch { }
            return null;
        }

        public void Reset()
        {
            _phase = Phase.Idle;
            _mirrorEntityId = 0;
            _mirrorPos = null;
            _walkThroughTarget = Vector2.Zero;
            _phaseStartedAt = DateTime.MinValue;
            _mirrorTriggered = false;
            _fogActiveLastTick = false;
            _fogEverSustainedActive = false;
            _fogFirstActiveAt = DateTime.MinValue;
            _fogInactiveSince = DateTime.MinValue;
            _earlyFogCollectorActive = false;
            _earlyFogLootCollected = false;
            _postBossPhase = RewardCollectPhase.None;
            _postBossStartedAt = DateTime.MinValue;
            _postBossPhaseAt = DateTime.MinValue;
            _lastEndClickAt = DateTime.MinValue;
            _endClickAttempts = 0;
            _loggedButtonDiag = false;
            _labelResetStep = 0;
            _seenGroundLabelIds.Clear();
            _lastNewLootLabelAt = DateTime.MinValue;
            _newDeliriumLabelsObserved = 0;
            _staticLastEndBtnCheckAt = DateTime.MinValue;
            _staticCachedEndBtnVisible = false;
            Status = "";
        }
    }
}
