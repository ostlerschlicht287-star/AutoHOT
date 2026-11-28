using System.Numerics;
using System.Text.RegularExpressions;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using AutoExile.Systems;
using Pathfinding = AutoExile.Systems.Pathfinding;
using RectangleF = SharpDX.RectangleF;

namespace AutoExile.Mechanics
{
    public enum AuguryPhase
    {
        Idle,
        NavigateToCauldron,
        ClearCoven,
        ClickCauldron,
        WaitForPanel,
        ChooseFate,
        InvokeFates,
        ConfirmPanel,
        ClosingPanel,
        Complete,
        Abandoned,
        Failed,
    }

    /// <summary>
    /// PoE 3.30 (Covens of Umbra) league mechanic handler: Cauldrons &amp; Fates (Augury).
    ///
    /// Uses real 3.30 ExileCore structures:
    ///   - Cauldron entity: Metadata/Terrain/Leagues/Augury/Objects/AuguryCardObject
    ///   - Done state: StateMachine "card_chosen" != 0 or MinimapIcon.IsHide == true
    ///   - Ready to pick: IsTargetable == true or visible ground label "Select a Fate"
    ///   - Fates panel: IngameUi.AuguryFateWindow (or IngameUi child with [2][3].Text == "Fates" / "Invoke Fates")
    ///     - Body = panel[2]
    ///     - Offered / Invocation slots = body[5][0]
    ///     - Collection = body[6][0]
    ///     - Confirm button = body[9]
    ///     - Close button = panel[3]
    ///     - Card content = card[0][0]: [4] Name, [8][0] Reward icons (each icon [3] = reward text)
    /// </summary>
    public class AuguryMechanic : IMapMechanic
    {
        public string Name => "Augury";
        public string Status { get; private set; } = "";
        public Vector2? AnchorGridPos { get; private set; }
        public bool IsEncounterActive => _phase is AuguryPhase.ClearCoven
                                                or AuguryPhase.ChooseFate
                                                or AuguryPhase.InvokeFates
                                                or AuguryPhase.ConfirmPanel
                                                or AuguryPhase.ClosingPanel;
        public bool IsComplete => _phase is AuguryPhase.Complete
                                         or AuguryPhase.Abandoned
                                         or AuguryPhase.Failed;
        public bool IsRepeatable => true;

        private const string CauldronPath = "Metadata/Terrain/Leagues/Augury/Objects/AuguryCardObject";
        private const string OwedLabelText = "Select a Fate";
        private const string ChoosingTitle = "Fates";
        private const string InvokingTitle = "Invoke Fates";
        private const int MaxTextLength = 4096;

        private const float ClickCooldownMs = 450f;
        private const float PhaseTimeoutSeconds = 30f;
        private const float PanelConfirmDelayMs = 350f;
        private const int MaxClickAttempts = 10;

        // ── Phase state ──
        private AuguryPhase _phase = AuguryPhase.Idle;
        private DateTime _phaseStartTime = DateTime.Now;
        private DateTime _encounterStartTime = DateTime.Now;
        private DateTime _lastClickTime = DateTime.MinValue;
        private DateTime _lastCombatTime = DateTime.MinValue;
        private int _clickAttempts;
        private const double MaxCombatExtensionSeconds = 45.0;

        // ── Current cauldron / boss invocation object ──
        private Entity? _cauldron;
        private uint _cauldronId;
        private Vector2 _cauldronGridPos;
        private bool _isBossInvocation;
        private Element? _cachedPanel;
        private DateTime _lastPanelScan = DateTime.MinValue;
        private const float PanelScanIntervalMs = 500f;

        // ── Per-area memory (survives Reset() between repeatable cauldrons in same map) ──
        private uint _trackedAreaHash;
        private readonly HashSet<uint> _skippedCauldronIds = new();
        private readonly HashSet<uint> _completedCauldronIds = new();
        private readonly Dictionary<uint, Vector2> _rememberedCauldrons = new();
        private readonly Dictionary<uint, int> _cauldronFailCounts = new();
        private readonly Dictionary<uint, DateTime> _deferredUntilById = new();
        private readonly Dictionary<uint, Vector2> _currentAreaIconGrids = new();
        private Dictionary<uint, Vector2> _leftAreaCauldronIcons = new();
        private int _skippedNormalCauldronCount;
        private const int MaxCauldronRetries = 3;
        private const string CauldronMinimapIconId = "AuguryEncounter";

        private static readonly Regex FateCounterRegex = new(@"^\s*(\d+)\s*/\s*(\d+)\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>Number of spotted, unfinished Augury Cauldrons remembered on this map.</summary>
        public int RememberedCauldronCount => _rememberedCauldrons.Count;

        /// <summary>Exact total Cauldrons in this map read from PoE 3.30.0.4's "N/M" Fate counter (0 if unknown yet).</summary>
        public int TotalCauldronsInArea { get; private set; }

        /// <summary>Collected Fates count read from PoE 3.30.0.4's "N/M" Fate counter (synced on every Fate pick).</summary>
        public int CollectedFatesFromCounter { get; private set; }

        /// <summary>
        /// True when PoE 3.30.0.4's Fate counter ("N/M") proves this map still has uncollected Cauldrons
        /// (accounting for any permanently skipped lethal/broken Cauldrons).
        /// </summary>
        public bool HasUncollectedAreaCauldrons =>
            TotalCauldronsInArea > 0 &&
            (Math.Max(FatesChosenThisMap, CollectedFatesFromCounter) + _skippedNormalCauldronCount) < TotalCauldronsInArea;

        /// <summary>
        /// Parses PoE 3.30.0.4's Fate counter text ("collected/available", e.g. "1/4", "4/4").
        /// Returns false when empty, malformed, or total &lt; 1.
        /// </summary>
        public static bool TryParseFateCounter(string? text, out int collected, out int inArea)
        {
            collected = 0;
            inArea = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var match = FateCounterRegex.Match(text);
            if (!match.Success) return false;
            if (!int.TryParse(match.Groups[1].Value, out collected) ||
                !int.TryParse(match.Groups[2].Value, out inArea) ||
                inArea < 1)
            {
                collected = 0;
                inArea = 0;
                return false;
            }
            return true;
        }
        private uint _lastCompletedCauldronId;
        private DateTime _lastCompletedAt = DateTime.MinValue;
        private bool _wasConfirmingInvocation;
        private bool _bossInvokeDoneThisMap;
        private Vector2? _rememberedBossInvokePos;
        private bool _dumpedPanelDiag;
        private DateTime _lastNavIssuedAt = DateTime.MinValue;
        private int _navFailCount;
        private AuguryPhase _closingTargetPhase = AuguryPhase.Complete;
        private string _closingStatus = "";

        /// <summary>
        /// Controlled by WaveTick: when false, AuguryBossObject coordinates are remembered
        /// passively but NOT invoked yet so all Cauldrons &amp; Harvests are cleared first.
        /// </summary>
        public bool AllowBossInvocation { get; set; } = true;

        /// <summary>Grid coordinates of a spotted, un-invoked Boss Altar (AuguryBossObject) on this map.</summary>
        public Vector2? RememberedBossInvokePos => _bossInvokeDoneThisMap ? null : _rememberedBossInvokePos;

        /// <summary>
        /// Returns remembered Boss Invoke altar coordinates, auto-pruning if we are already standing
        /// within 45g of it and no unfinished AuguryBossObject entity is present anymore.
        /// </summary>
        public Vector2? GetRememberedBossInvokePos(BotContext ctx, Vector2 playerPos)
        {
            var gc = ctx.Game;
            SyncAreaHash(gc);
            if (_bossInvokeDoneThisMap || FatesInvokedThisMap > 0 || !_rememberedBossInvokePos.HasValue)
                return null;

            var pos = _rememberedBossInvokePos.Value;
            if (Vector2.Distance(playerPos, pos) <= 45f)
            {
                bool liveFound = false;
                var entities = gc.EntityListWrapper?.OnlyValidEntities;
                if (entities != null)
                {
                    foreach (var e in entities)
                    {
                        if (e == null || !e.IsValid || string.IsNullOrEmpty(e.Path)) continue;
                        if (e.Path.Contains("AuguryBossObject", StringComparison.OrdinalIgnoreCase) &&
                            !_skippedCauldronIds.Contains(e.Id) && !IsCauldronDone(e))
                        {
                            liveFound = true;
                            _rememberedBossInvokePos = new Vector2(e.GridPosNum.X, e.GridPosNum.Y);
                            break;
                        }
                    }
                }
                if (!liveFound)
                {
                    _rememberedBossInvokePos = null;
                    _bossInvokeDoneThisMap = true;
                    return null;
                }
            }

            return _rememberedBossInvokePos;
        }

        public bool BossInvokeDoneThisMap => _bossInvokeDoneThisMap;

        // ── Last choice & stats for overlay/logging ──
        public AuguryPhase Phase => _phase;
        public string LastChosenFate { get; private set; } = "";
        public string LastInvocationPlan { get; private set; } = "";
        public bool IsBossInvocation => _isBossInvocation || _phase == AuguryPhase.InvokeFates;
        public bool IsCrowkeeperActive { get; private set; }
        public int FatesChosenThisMap { get; private set; }
        public int FatesInvokedThisMap { get; private set; }

        /// <summary>True if there is an unfinished Cauldron nearby (used so Boss Rush finishes
        /// Cauldrons in the current bubble before stepping into a sealed Boss Arena).</summary>
        public static bool HasNearbyUnfinishedCauldron(BotContext ctx, float maxDist = 150f)
        {
            try
            {
                var gc = ctx.Game;
                if (gc?.Player == null) return false;
                if (ctx.Settings.Mechanics.Augury.Mode.Value == MechanicMode.Skip.ToString()) return false;
                var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                var entities = gc.EntityListWrapper?.OnlyValidEntities;
                if (entities == null) return false;
                foreach (var e in entities)
                {
                    if (e == null || !e.IsValid || string.IsNullOrEmpty(e.Path)) continue;
                    if (!e.Path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsCauldronDone(e)) continue;
                    if (Vector2.Distance(playerGrid, e.GridPosNum) <= maxDist)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private sealed record FateRewardInfo(string Text, int CopiesNeeded, int BaseWeight);
        private sealed record FateCardInfo(
            string Name,
            RectangleF Rect,
            List<FateRewardInfo> Rewards,
            bool Placed,
            bool Selected = false);

        private sealed record PanelSnapshot(
            bool Visible,
            string Title,
            List<FateCardInfo> Offered,
            List<FateCardInfo> Collection,
            int TotalTopSlots,
            RectangleF ConfirmRect,
            RectangleF CloseRect,
            int CounterCollected = -1,
            int CounterTotal = -1);

        // ══════════════════════════════════════════════════════════════
        // IMapMechanic
        // ══════════════════════════════════════════════════════════════

        public bool Detect(BotContext ctx)
        {
            if (_phase != AuguryPhase.Idle) return true;

            try
            {
                var gc = ctx.Game;
                if (gc?.Player == null || gc.Area?.CurrentArea == null) return false;
                if (gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown) return false;

                SyncAreaHash(gc);

                // 1. Check if the Fates or Invoke Fates panel is already open
                var panelSnap = ReadPanel(gc, ctx.Settings.Mechanics.Augury);
                if (panelSnap.Visible)
                {
                    if (panelSnap.Title == ChoosingTitle && panelSnap.Offered.Count > 0)
                    {
                        _cauldron = null;
                        _cauldronId = 0;
                        _isBossInvocation = false;
                        AnchorGridPos = gc.Player.GridPosNum;
                        SetPhase(AuguryPhase.ChooseFate, "Fates panel open — selecting best Fate");
                        return true;
                    }
                    if (panelSnap.Title == InvokingTitle && ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value)
                    {
                        if (_bossInvokeDoneThisMap || FatesInvokedThisMap > 0)
                        {
                            // Already handled boss invocation on this map — just dismiss stray panel cleanly
                            _cauldron = null;
                            _cauldronId = 0;
                            _isBossInvocation = false;
                            AnchorGridPos = gc.Player.GridPosNum;
                            BeginClosePanel(AuguryPhase.Complete, "Closing finished Invoke Fates panel");
                            return true;
                        }
                        _cauldron = null;
                        _cauldronId = 0;
                        _isBossInvocation = true;
                        AnchorGridPos = gc.Player.GridPosNum;
                        SetPhase(AuguryPhase.InvokeFates, "Invoke Fates panel open — slotting Fates");
                        return true;
                    }
                }

                // 2. Scan nearby valid entities for an unfinished Cauldron or Boss Invoke pedestal/object
                var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                var (owedIds, invokeLabelIds) = ReadAuguryLabelIds(gc);

                Entity? bestCauldron = null;
                bool bestIsBossInvoke = false;
                float bestDist = float.MaxValue;

                var entities = gc.EntityListWrapper?.OnlyValidEntities;
                if (entities == null) return false;

                foreach (var entity in entities)
                {
                    if (entity == null || !entity.IsValid) continue;
                    if (entity.Id == 0 || _skippedCauldronIds.Contains(entity.Id)) continue;
                    if (entity.Id == _lastCompletedCauldronId && (DateTime.Now - _lastCompletedAt).TotalSeconds < 2.5)
                        continue;
                    if (_deferredUntilById.TryGetValue(entity.Id, out var deferUntil) &&
                        DateTime.Now < deferUntil && ctx.Combat.NearbyMonsterCount > 0)
                        continue;
                    var path = entity.Path;
                    if (string.IsNullOrEmpty(path)) continue;

                    bool isMainCauldron = path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase);
                    bool isOwed = owedIds.Contains(entity.Id);
                    if (_completedCauldronIds.Contains(entity.Id) && !isOwed) continue;
                    bool isInvokeLabeled = invokeLabelIds.Contains(entity.Id);
                    bool isAuguryMiscObject = !isMainCauldron &&
                        ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value &&
                        path.Contains("Leagues/Augury/", StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains("EffigyObject", StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains("/Monsters/", StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains("Daemon", StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains("GroundEffect", StringComparison.OrdinalIgnoreCase) &&
                        (entity.IsTargetable || isInvokeLabeled);
                    bool isBossInvokeObject = isInvokeLabeled || isAuguryMiscObject;

                    if (isBossInvokeObject && (_bossInvokeDoneThisMap || FatesInvokedThisMap > 0)) continue;
                    if (!isMainCauldron && !isBossInvokeObject && !isOwed) continue;
                    if (IsCauldronDone(entity))
                    {
                        _completedCauldronIds.Add(entity.Id);
                        _rememberedCauldrons.Remove(entity.Id);
                        continue;
                    }

                    // Always remember Boss Invoke altar position even when boss invocation is deferred
                    // until Cauldrons/Harvests & target coverage finish!
                    if (isBossInvokeObject)
                    {
                        var bossAltarPos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                        if (!_rememberedBossInvokePos.HasValue)
                            ctx.Log($"[Augury] Remembered Boss Invoke altar at ({bossAltarPos.X:F0},{bossAltarPos.Y:F0}) (allowNow={AllowBossInvocation})");
                        _rememberedBossInvokePos = bossAltarPos;

                        if (!AllowBossInvocation)
                            continue;
                    }

                    // Persist coordinates of every spotted unfinished Fate Cauldron so leaving
                    // the network bubble (combat/loot/exploration) never loses track of it.
                    if (isMainCauldron || isOwed)
                        _rememberedCauldrons[entity.Id] = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);

                    var dist = Vector2.Distance(playerGrid, entity.GridPosNum);
                    if (dist > Pathfinding.NetworkBubbleRadius) continue;

                    // Prioritize boss invocation & ready/targetable cauldrons first, otherwise nearest
                    bool ready = entity.IsTargetable || isOwed || isInvokeLabeled;
                    float effectiveDist = isBossInvokeObject ? dist * 0.25f : (ready ? dist * 0.5f : dist);
                    if (effectiveDist < bestDist)
                    {
                        bestDist = effectiveDist;
                        bestCauldron = entity;
                        bestIsBossInvoke = isBossInvokeObject;
                    }
                }

                if (bestCauldron == null) return false;

                _cauldron = bestCauldron;
                _cauldronId = bestCauldron.Id;
                _cauldronGridPos = bestCauldron.GridPosNum;
                _isBossInvocation = bestIsBossInvoke;
                _encounterStartTime = DateTime.Now;
                AnchorGridPos = _cauldronGridPos;
                var kindTag = _isBossInvocation ? "Boss Invoke" : "Cauldron";
                Status = $"Detected {kindTag} ({Vector2.Distance(playerGrid, _cauldronGridPos):F0}g away)";
                ctx.Log($"[Augury] Detected {kindTag} '{bestCauldron.Path}' (id={bestCauldron.Id}, targetable={bestCauldron.IsTargetable}, dist={Vector2.Distance(playerGrid, _cauldronGridPos):F0}g)");
                return true;
            }
            catch (Exception ex)
            {
                ctx.Log($"[Augury] Detect error: {ex.Message}");
                return false;
            }
        }

        public MechanicResult Tick(BotContext ctx)
        {
            try
            {
                var gc = ctx.Game;
                if (gc?.Player == null || gc.Area?.CurrentArea == null)
                    return MechanicResult.Idle;

                SyncAreaHash(gc);

                // If player died while working on this Cauldron, skip it permanently for this map
                // so we never burn multiple portals suiciding into the same lethal Cauldron.
                if (!gc.Player.IsAlive)
                {
                    if (_cauldronId != 0 && _skippedCauldronIds.Add(_cauldronId))
                    {
                        if (!_isBossInvocation) _skippedNormalCauldronCount++;
                        _rememberedCauldrons.Remove(_cauldronId);
                        ctx.Log($"[Augury] Player died at Cauldron {_cauldronId} — skipping it for this map");
                    }
                    SetPhase(AuguryPhase.Abandoned, "Player died — skipping Cauldron");
                    return MechanicResult.Abandoned;
                }

                // Refresh cauldron reference if we have an ID
                if (_cauldronId != 0 && (_cauldron == null || !_cauldron.IsValid))
                    RefreshCauldronEntity(gc);

                // Global per-phase timeout protection (retry up to 3 attempts on transient lag/pathing)
                if (_phase != AuguryPhase.Idle && _phase != AuguryPhase.ClosingPanel && !IsComplete)
                {
                    if ((DateTime.Now - _phaseStartTime).TotalSeconds > PhaseTimeoutSeconds)
                    {
                        ctx.Log($"[Augury] Phase {_phase} timed out after {PhaseTimeoutSeconds}s");
                        if (_isBossInvocation)
                        {
                            if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                            _bossInvokeDoneThisMap = true;
                        }
                        else if (_cauldronId != 0)
                        {
                            RecordCauldronFailure(_cauldronId, $"phase {_phase} timeout", ctx);
                        }
                        var openSnap = ReadPanel(gc, ctx.Settings.Mechanics.Augury);
                        if (openSnap.Visible)
                        {
                            BeginClosePanel(AuguryPhase.Failed, $"Timed out in {_phase} — closing panel");
                            return MechanicResult.InProgress;
                        }
                        SetPhase(AuguryPhase.Failed, $"Timed out in {_phase}");
                        return MechanicResult.Failed;
                    }
                }

                return _phase switch
                {
                    AuguryPhase.Idle => TickIdle(ctx),
                    AuguryPhase.NavigateToCauldron => TickNavigateToCauldron(ctx),
                    AuguryPhase.ClearCoven => TickClearCoven(ctx),
                    AuguryPhase.ClickCauldron => TickClickCauldron(ctx),
                    AuguryPhase.WaitForPanel => TickWaitForPanel(ctx),
                    AuguryPhase.ChooseFate => TickChooseFate(ctx),
                    AuguryPhase.InvokeFates => TickInvokeFates(ctx),
                    AuguryPhase.ConfirmPanel => TickConfirmPanel(ctx),
                    AuguryPhase.ClosingPanel => TickClosingPanel(ctx),
                    AuguryPhase.Complete => MechanicResult.Complete,
                    AuguryPhase.Abandoned => MechanicResult.Abandoned,
                    AuguryPhase.Failed => MechanicResult.Failed,
                    _ => MechanicResult.Idle,
                };
            }
            catch (Exception ex)
            {
                ctx.Log($"[Augury] Tick error in {_phase}: {ex.Message}");
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                SetPhase(AuguryPhase.Failed, $"Error: {ex.Message}");
                return MechanicResult.Failed;
            }
        }

        public void Reset()
        {
            _phase = AuguryPhase.Idle;
            _cauldron = null;
            _cauldronId = 0;
            _isBossInvocation = false;
            _wasConfirmingInvocation = false;
            _cachedPanel = null;
            AnchorGridPos = null;
            Status = "";
            _clickAttempts = 0;
            _lastCombatTime = DateTime.MinValue;
            _lastNavIssuedAt = DateTime.MinValue;
            _navFailCount = 0;
            _closingTargetPhase = AuguryPhase.Complete;
            _closingStatus = "";
        }

        // ══════════════════════════════════════════════════════════════
        // Phase handlers
        // ══════════════════════════════════════════════════════════════

        private MechanicResult TickIdle(BotContext ctx)
        {
            var panel = ReadPanel(ctx.Game, ctx.Settings.Mechanics.Augury);
            if (panel.Visible)
            {
                if (panel.Title == ChoosingTitle)
                {
                    SetPhase(AuguryPhase.ChooseFate, "Fates panel open");
                    return MechanicResult.InProgress;
                }
                if (panel.Title == InvokingTitle && ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value)
                {
                    SetPhase(AuguryPhase.InvokeFates, "Invoke Fates panel open");
                    return MechanicResult.InProgress;
                }
            }

            if (_cauldron == null && _cauldronId == 0)
                return MechanicResult.Idle;

            SetPhase(AuguryPhase.NavigateToCauldron, "Navigating to Cauldron");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickNavigateToCauldron(BotContext ctx)
        {
            var gc = ctx.Game;

            // Panel opened externally?
            var panel = ReadPanel(gc, ctx.Settings.Mechanics.Augury);
            if (panel.Visible)
            {
                if (panel.Title == ChoosingTitle)
                {
                    SetPhase(AuguryPhase.ChooseFate, "Fates panel opened");
                    return MechanicResult.InProgress;
                }
                if (panel.Title == InvokingTitle && ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value)
                {
                    SetPhase(AuguryPhase.InvokeFates, "Invoke Fates panel opened");
                    return MechanicResult.InProgress;
                }
            }

            if (_cauldron != null && _cauldron.IsValid && IsCauldronDone(_cauldron))
            {
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                if (_isBossInvocation) FatesInvokedThisMap = Math.Max(1, FatesInvokedThisMap);
                ClosePanelIfOpen(gc, ctx.Settings.Mechanics.Augury);
                SetPhase(AuguryPhase.Complete, "Cauldron already completed");
                return MechanicResult.Complete;
            }

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var dist = Vector2.Distance(playerGrid, _cauldronGridPos);

            // Boss Arena AuguryBossObject: walk straight to it and activate it WITHOUT
            // fighting/orbiting the unactivated boss (keep flasks/vitals alive only).
            bool isDeferredNow = _cauldronId != 0 &&
                _deferredUntilById.TryGetValue(_cauldronId, out var deferUntil) &&
                DateTime.Now < deferUntil;
            if (_isBossInvocation && !isDeferredNow)
            {
                if (ctx.Combat.IsChanneling)
                    BotInput.ReleaseAllKeys();
                ctx.Combat.SuppressTargetedSkills = true;
                ctx.Combat.SuppressPositioning = true;
                ctx.Combat.Tick(ctx);

                if (ctx.Combat.HpPercent < 0.55f)
                {
                    if (_cauldronId != 0) _deferredUntilById[_cauldronId] = DateTime.Now.AddSeconds(10);
                    ctx.Log($"[Augury] Low HP ({ctx.Combat.HpPercent:P0}) approaching Boss Invoke — yielding to fight");
                    SetPhase(AuguryPhase.Abandoned, "Yielding to fight boss");
                    return MechanicResult.Abandoned;
                }

                if (dist <= 32f && IsCauldronReadyToClick(gc, _cauldron))
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    SetPhase(AuguryPhase.ClickCauldron, "In range of Boss Invoke — clicking");
                    return MechanicResult.InProgress;
                }

                if (!NavigateToThrottled(ctx, _cauldronGridPos))
                {
                    if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                    _bossInvokeDoneThisMap = true;
                    SetPhase(AuguryPhase.Abandoned, "Boss Invoke altar unreachable");
                    return MechanicResult.Abandoned;
                }
                Status = $"[BossInvoke] Walking to altar ({dist:F0}g away)";
                return MechanicResult.InProgress;
            }

            // Fight monsters along the way — but NEVER let a chain of monsters drag us far away from
            // the Cauldron (keep combat leash anchored toward the Cauldron while walking to it).
            ctx.Combat.SuppressTargetedSkills = false;
            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat || ctx.Combat.NearbyMonsterCount > 0)
            {
                if ((DateTime.Now - _encounterStartTime).TotalSeconds < MaxCombatExtensionSeconds)
                    _phaseStartTime = DateTime.Now;
                if (ctx.Combat.IsChanneling)
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                }
                else
                {
                    var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                    float targetDistFromPlayer = Vector2.Distance(playerGrid, target);
                    float targetDistToCauldron = Vector2.Distance(target, _cauldronGridPos);
                    // Only chase a monster if it's close OR lies roughly toward/near the Cauldron;
                    // otherwise keep advancing toward the Cauldron while attacking in range.
                    bool pullsAwayFromCauldron = targetDistToCauldron > dist + 35f && targetDistFromPlayer > 25f;
                    if (pullsAwayFromCauldron)
                    {
                        NavigateToThrottled(ctx, _cauldronGridPos);
                    }
                    else if (targetDistFromPlayer > 20f)
                    {
                        MoveTowardCombatTarget(ctx, target);
                    }
                }
                Status = $"[Nav+Combat] Clearing monsters ({ctx.Combat.NearbyMonsterCount} nearby, {dist:F0}g to Cauldron)";
                return MechanicResult.InProgress;
            }

            // Emergency survival: if HP drops sharply with no killable monsters seen,
            // defer and retry later rather than permanently giving up on the first spike.
            if (ctx.Combat.HpPercent < 0.45f)
            {
                ctx.Log($"[Augury] Heavy damage ({ctx.Combat.HpPercent:P0} HP, 0 mobs) walking to Cauldron {_cauldronId} — deferring");
                if (_cauldronId != 0) RecordCauldronFailure(_cauldronId, "low HP on approach", ctx);
                SetPhase(AuguryPhase.Abandoned, "Deferred dangerous Cauldron");
                return MechanicResult.Abandoned;
            }

            if (dist <= 30f)
            {
                bool ready = IsCauldronReadyToClick(gc, _cauldron);
                if (ready)
                    SetPhase(AuguryPhase.ClickCauldron, "In range — clicking Cauldron");
                else
                {
                    _lastCombatTime = DateTime.Now;
                    SetPhase(AuguryPhase.ClearCoven, "Clearing coven around Cauldron");
                }
                return MechanicResult.InProgress;
            }

            if (!NavigateToThrottled(ctx, _cauldronGridPos))
            {
                ctx.Log($"[Augury] Cauldron {_cauldronId} path failed — recording retry");
                if (_cauldronId != 0) RecordCauldronFailure(_cauldronId, "unreachable", ctx);
                SetPhase(AuguryPhase.Abandoned, "Cauldron path failed");
                return MechanicResult.Abandoned;
            }
            Status = $"[Nav] Walking to Cauldron ({dist:F0}g away)";
            return MechanicResult.InProgress;
        }

        private MechanicResult TickClearCoven(BotContext ctx)
        {
            var gc = ctx.Game;

            if (_cauldron != null && _cauldron.IsValid && IsCauldronDone(_cauldron))
            {
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                if (_isBossInvocation) FatesInvokedThisMap = Math.Max(1, FatesInvokedThisMap);
                ClosePanelIfOpen(gc, ctx.Settings.Mechanics.Augury);
                SetPhase(AuguryPhase.Complete, "Cauldron already completed");
                return MechanicResult.Complete;
            }

            ctx.Combat.SuppressTargetedSkills = false;
            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat || ctx.Combat.NearbyMonsterCount > 0)
            {
                _lastCombatTime = DateTime.Now;
                if ((DateTime.Now - _encounterStartTime).TotalSeconds < MaxCombatExtensionSeconds)
                    _phaseStartTime = DateTime.Now; // Bounded combat extension — never infinite
                if (ctx.Combat.IsChanneling)
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                }
                else
                {
                    var pGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                    var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                    if (Vector2.Distance(pGrid, target) > 22f)
                        MoveTowardCombatTarget(ctx, target);
                }
                Status = $"[Combat] Clearing coven ({ctx.Combat.NearbyMonsterCount} nearby)";
                return MechanicResult.InProgress;
            }

            // Emergency survival: if taking heavy unseen damage with 0 mobs visible, abort Cauldron!
            if (ctx.Combat.HpPercent < 0.50f)
            {
                ctx.Log($"[Augury] Heavy damage ({ctx.Combat.HpPercent:P0} HP, 0 mobs) waiting at Cauldron {_cauldronId} — skipping");
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                SetPhase(AuguryPhase.Abandoned, "Skipped dangerous Cauldron");
                return MechanicResult.Abandoned;
            }

            // Once coven is dead and no nearby monsters remain, click the Cauldron
            if (IsCauldronReadyToClick(gc, _cauldron))
            {
                SetPhase(AuguryPhase.ClickCauldron, "Coven cleared — clicking Cauldron");
                return MechanicResult.InProgress;
            }

            // Never stand completely motionless waiting for the Cauldron to unlock:
            // chase LOS-blocked / dormant / nearby monsters around the Cauldron, or circle it
            // so we avoid ground DoTs and wake up hidden coven witches.
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            if (ctx.Combat.NearestBlockedPos.HasValue &&
                Vector2.Distance(ctx.Combat.NearestBlockedPos.Value, _cauldronGridPos) <= 65f)
            {
                MoveTowardCombatTarget(ctx, ctx.Combat.NearestBlockedPos.Value);
                Status = "[Clear] Flanking LOS-blocked coven monster";
            }
            else if (ctx.Combat.NearestDormantPos.HasValue &&
                Vector2.Distance(ctx.Combat.NearestDormantPos.Value, _cauldronGridPos) <= 55f)
            {
                MoveTowardCombatTarget(ctx, ctx.Combat.NearestDormantPos.Value);
                Status = "[Clear] Waking dormant coven monster";
            }
            else if (ctx.Combat.NearestMonsterPos.HasValue &&
                Vector2.Distance(ctx.Combat.NearestMonsterPos.Value, _cauldronGridPos) <= 65f)
            {
                MoveTowardCombatTarget(ctx, ctx.Combat.NearestMonsterPos.Value);
                Status = "[Clear] Chasing coven straggler";
            }
            else if (Vector2.Distance(playerGrid, _cauldronGridPos) > 25f)
            {
                NavigateToThrottled(ctx, _cauldronGridPos);
                Status = "[Clear] Returning to Cauldron";
            }
            else
            {
                // Circle gently around the Cauldron instead of standing still in ground effects
                double angle = (DateTime.Now - _phaseStartTime).TotalSeconds * 1.4;
                var orbitTarget = _cauldronGridPos + new Vector2((float)Math.Cos(angle) * 18f, (float)Math.Sin(angle) * 18f);
                ctx.Navigation.MoveToward(gc, orbitTarget);
                Status = "[Clear] Circling Cauldron while unlocking...";
            }

            // If no monsters for 6 seconds and cauldron still never became targetable, skip it
            if ((DateTime.Now - _lastCombatTime).TotalSeconds > 6.0)
            {
                ctx.Log($"[Augury] Cauldron {_cauldronId} not targetable after clear — skipping");
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                SetPhase(AuguryPhase.Abandoned, "Cauldron not targetable");
                return MechanicResult.Abandoned;
            }

            return MechanicResult.InProgress;
        }

        private MechanicResult TickClickCauldron(BotContext ctx)
        {
            var gc = ctx.Game;

            // Check if panel is already open
            var panel = ReadPanel(gc, ctx.Settings.Mechanics.Augury);
            if (panel.Visible)
            {
                if (panel.Title == ChoosingTitle)
                {
                    SetPhase(AuguryPhase.ChooseFate, "Fates panel opened");
                    return MechanicResult.InProgress;
                }
                if (panel.Title == InvokingTitle && ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value)
                {
                    SetPhase(AuguryPhase.InvokeFates, "Invoke Fates panel opened");
                    return MechanicResult.InProgress;
                }
            }

            if (_cauldron != null && _cauldron.IsValid && IsCauldronDone(_cauldron))
            {
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                if (_isBossInvocation) FatesInvokedThisMap = Math.Max(1, FatesInvokedThisMap);
                ClosePanelIfOpen(gc, ctx.Settings.Mechanics.Augury);
                SetPhase(AuguryPhase.Complete, "Cauldron already completed");
                return MechanicResult.Complete;
            }

            // Fight stragglers BEFORE trying to click normal Cauldrons.
            // For Boss Invoke (AuguryBossObject), NEVER start channeling/combat while clicking
            // (it races with ReleaseAllKeys + ClickRect and activates the boss!). Only tick vitals/flasks.
            if (_isBossInvocation)
            {
                if (ctx.Combat.IsChanneling)
                    BotInput.ReleaseAllKeys();
                ctx.Combat.SuppressTargetedSkills = true;
                ctx.Combat.SuppressPositioning = true;
                ctx.Combat.Tick(ctx);

                if (ctx.Combat.HpPercent < 0.55f && _cauldronId != 0)
                {
                    _deferredUntilById[_cauldronId] = DateTime.Now.AddSeconds(10);
                    ctx.Log($"[Augury] Low HP ({ctx.Combat.HpPercent:P0}) at Boss Invoke — yielding to fight boss");
                    SetPhase(AuguryPhase.Abandoned, "Yielding to fight boss");
                    return MechanicResult.Abandoned;
                }
            }
            else
            {
                ctx.Combat.SuppressTargetedSkills = false;
                ctx.Combat.Tick(ctx);
                if (ctx.Combat.InCombat || ctx.Combat.NearbyMonsterCount > 0)
                {
                    if ((DateTime.Now - _encounterStartTime).TotalSeconds < MaxCombatExtensionSeconds)
                        _phaseStartTime = DateTime.Now;
                    if (!ctx.Combat.IsChanneling)
                    {
                        var pGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                        var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                        if (Vector2.Distance(pGrid, target) > 22f)
                            MoveTowardCombatTarget(ctx, target);
                    }
                    Status = $"[Click+Combat] Clearing stragglers ({ctx.Combat.NearbyMonsterCount} nearby)";
                    return MechanicResult.InProgress;
                }
            }

            if (_cauldron == null || !_cauldron.IsValid)
            {
                RefreshCauldronEntity(gc);
                if (_cauldron == null)
                {
                    SetPhase(AuguryPhase.Failed, "Cauldron entity disappeared");
                    return MechanicResult.Failed;
                }
            }

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var dist = Vector2.Distance(playerGrid, _cauldron.GridPosNum);
            if (dist > 34f)
            {
                NavigateToThrottled(ctx, _cauldron.GridPosNum);
                Status = _isBossInvocation
                    ? $"[BossInvoke] Moving closer ({dist:F0}g)"
                    : $"Moving closer to Cauldron ({dist:F0}g)";
                return MechanicResult.InProgress;
            }

            // Stop movement and release held keys on a clean frame BEFORE clicking so KeyUp never races with Click
            if (ctx.Navigation.IsNavigating || BotInput.IsMovementActive || BotInput.HasHeldKeys)
            {
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                BotInput.StopMovement();
                if (BotInput.HasHeldKeys)
                    BotInput.ReleaseAllKeys();
                Status = _isBossInvocation ? "[BossInvoke] Settling before click..." : "Settling before click...";
                return MechanicResult.InProgress;
            }

            if (!CanClick()) return MechanicResult.InProgress;

            if (_clickAttempts >= MaxClickAttempts)
            {
                ctx.Log($"[Augury] Failed to open Cauldron {_cauldronId} after {_clickAttempts} clicks");
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                SetPhase(AuguryPhase.Failed, "Too many click attempts on Cauldron");
                return MechanicResult.Failed;
            }

            // Prefer clicking the ground label ("Select a Fate" / "Invoke Fates") if visible, else entity world pos
            var labelEl = FindCauldronLabel(gc, _cauldronId);
            if (labelEl != null && labelEl.IsVisible)
            {
                ClickRect(gc, labelEl.GetClientRectCache);
            }
            else if (!BotInput.ClickEntity(gc, _cauldron))
            {
                Status = "Cauldron off-screen or click blocked";
                return MechanicResult.InProgress;
            }

            _clickAttempts++;
            _lastClickTime = DateTime.Now;
            SetPhase(AuguryPhase.WaitForPanel, $"Clicked {(_isBossInvocation ? "Boss Invoke" : "Cauldron")} (#{_clickAttempts}), waiting for panel");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickWaitForPanel(BotContext ctx)
        {
            var gc = ctx.Game;
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);
            var panel = ReadPanel(gc, ctx.Settings.Mechanics.Augury);

            if (panel.Visible)
            {
                if (panel.Title == ChoosingTitle)
                {
                    SetPhase(AuguryPhase.ChooseFate, "Fates panel ready");
                    return MechanicResult.InProgress;
                }
                if (panel.Title == InvokingTitle && ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value)
                {
                    SetPhase(AuguryPhase.InvokeFates, "Invoke Fates panel ready");
                    return MechanicResult.InProgress;
                }
            }

            if (_cauldron != null && _cauldron.IsValid && IsCauldronDone(_cauldron))
            {
                MarkEncounterCompleted();
                SetPhase(AuguryPhase.Complete, "Cauldron completed");
                return MechanicResult.Complete;
            }

            // If taking heavy damage while trying to open Boss Invoke, yield to fight
            if (_isBossInvocation && ctx.Combat.HpPercent < 0.55f && ctx.Combat.NearbyMonsterCount > 0)
            {
                if (_cauldronId != 0) _deferredUntilById[_cauldronId] = DateTime.Now.AddSeconds(10);
                ctx.Log($"[Augury] Low HP ({ctx.Combat.HpPercent:P0}) waiting for Boss Invoke — fighting boss first");
                SetPhase(AuguryPhase.Abandoned, "Yielding to fight boss");
                return MechanicResult.Abandoned;
            }

            // Retry clicking if panel didn't open within 1.5s
            if ((DateTime.Now - _phaseStartTime).TotalSeconds > 1.5)
            {
                // If Boss Invoke didn't open after 4 clean clicks while boss is alive, defer briefly
                if (_isBossInvocation && _clickAttempts >= 4 && ctx.Combat.NearbyMonsterCount > 0 && _cauldronId != 0)
                {
                    _deferredUntilById[_cauldronId] = DateTime.Now.AddSeconds(12);
                    ctx.Log($"[Augury] Boss Invoke {_cauldronId} did not open after {_clickAttempts} clicks — deferring 12s");
                    SetPhase(AuguryPhase.Abandoned, "Deferred Boss Invoke");
                    return MechanicResult.Abandoned;
                }
                SetPhase(AuguryPhase.ClickCauldron, "Panel did not open — retrying click");
                return MechanicResult.InProgress;
            }

            Status = "Waiting for Fates panel...";
            return MechanicResult.InProgress;
        }

        private void RecordFateChosen()
        {
            FatesChosenThisMap++;
            if (TotalCauldronsInArea > 0 && CollectedFatesFromCounter < TotalCauldronsInArea)
                CollectedFatesFromCounter = Math.Min(TotalCauldronsInArea, Math.Max(CollectedFatesFromCounter + 1, FatesChosenThisMap));
        }

        private MechanicResult TickChooseFate(BotContext ctx)
        {
            var gc = ctx.Game;
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);
            var settings = ctx.Settings.Mechanics.Augury;
            var panel = ReadPanel(gc, settings);

            if (!panel.Visible || panel.Title != ChoosingTitle)
            {
                RecordFateChosen();
                MarkEncounterCompleted();
                SetPhase(AuguryPhase.Complete, $"Fate chosen ({LastChosenFate})");
                return MechanicResult.Complete;
            }

            if (panel.Offered.Count == 0)
            {
                // If panel is open but 0 cards parsed for > 4s, dump diagnostics once and close cleanly
                // instead of stalling 30s with the UI open blocking combat/movement!
                if ((DateTime.Now - _phaseStartTime).TotalSeconds > 4.0)
                {
                    if (!_dumpedPanelDiag)
                    {
                        _dumpedPanelDiag = true;
                        DumpPanelDiagnostics(ctx, gc);
                    }
                    ctx.Log($"[Augury] ChooseFate saw 0 offered cards for 4s — closing panel safely");
                    if (_cauldronId != 0 && _skippedCauldronIds.Add(_cauldronId))
                        _skippedNormalCauldronCount++;
                    BeginClosePanel(AuguryPhase.Failed, "No offered cards parsed — closing panel");
                    return MechanicResult.InProgress;
                }
                Status = "Waiting for offered Fate cards...";
                return MechanicResult.InProgress;
            }

            if (!CanClick()) return MechanicResult.InProgress;

            int areaLevel = gc.Area?.CurrentArea?.RealLevel ?? 78;
            int knownTotal = TotalCauldronsInArea > 0
                ? TotalCauldronsInArea
                : (areaLevel <= 72 ? 3 : areaLevel <= 77 ? 4 : 5);
            int offersLeft = Math.Max(0, knownTotal - panel.Collection.Count - 1);

            FateCardInfo? bestCard = null;
            double bestScore = double.MinValue;
            var scoresLog = new List<string>();

            foreach (var card in panel.Offered)
            {
                double score = ScoreOfferedCard(card, panel.Collection, offersLeft, settings);
                scoresLog.Add($"{card.Name}={score:F1}");
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCard = card;
                }
            }

            if (bestCard == null)
            {
                SetPhase(AuguryPhase.Failed, "No selectable Fate card found");
                return MechanicResult.Failed;
            }

            LastChosenFate = bestCard.Name;
            _wasConfirmingInvocation = false;

            // Borrowed from AutoAugury (PoE 3.30.0.4):
            // - Ctrl+Click on an UNSELECTED offered card picks it immediately and closes the panel (no Confirm needed).
            // - NEVER Ctrl+Click a card where Selected == true (it UNSELECTS the card!) — click Confirm instead.
            // Transitioning to ConfirmPanel handles BOTH cases: if Ctrl+Click closed the panel, ConfirmPanel
            // immediately completes on the next tick; if it stayed open with the card selected, ConfirmPanel clicks Confirm.
            if (bestCard.Selected)
            {
                if (IsRectValid(panel.ConfirmRect))
                {
                    ClickRect(gc, panel.ConfirmRect);
                    _lastClickTime = DateTime.Now;
                    ctx.Log($"[Augury] Fate '{bestCard.Name}' already selected — clicking Confirm directly");
                }
                else
                {
                    ctx.Log($"[Augury] Fate '{bestCard.Name}' already selected — waiting for Confirm button");
                }
                SetPhase(AuguryPhase.ConfirmPanel, $"Confirming selected '{bestCard.Name}'");
                return MechanicResult.InProgress;
            }

            CtrlClickRect(gc, bestCard.Rect);
            _lastClickTime = DateTime.Now;
            var counterTag = TotalCauldronsInArea > 0 ? $", counter={CollectedFatesFromCounter}/{TotalCauldronsInArea}" : "";
            ctx.Log($"[Augury] Ctrl-selected Fate '{bestCard.Name}' (score {bestScore:F1} from [{string.Join(", ", scoresLog)}], collection={panel.Collection.Count}{counterTag})");
            SetPhase(AuguryPhase.ConfirmPanel, $"Selected '{bestCard.Name}' — confirming");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickInvokeFates(BotContext ctx)
        {
            var gc = ctx.Game;
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);
            var settings = ctx.Settings.Mechanics.Augury;
            var panel = ReadPanel(gc, settings);

            if (!panel.Visible || panel.Title != InvokingTitle)
            {
                _bossInvokeDoneThisMap = true;
                MarkEncounterCompleted();
                SetPhase(AuguryPhase.Complete, "Fates invoked");
                return MechanicResult.Complete;
            }

            if (ctx.Combat.HpPercent < 0.60f && ctx.Combat.NearbyMonsterCount > 0)
            {
                if (_cauldronId != 0) _deferredUntilById[_cauldronId] = DateTime.Now.AddSeconds(8);
                ctx.Log($"[Augury] Low HP ({ctx.Combat.HpPercent:P0}) inside Invoke Fates UI — closing to fight");
                BeginClosePanel(AuguryPhase.Abandoned, "Closing panel to fight boss");
                return MechanicResult.InProgress;
            }

            if (!CanClick()) return MechanicResult.InProgress;

            int maxSlots = panel.TotalTopSlots > 0 ? panel.TotalTopSlots : 3;
            var unplaced = panel.Collection.Where(c => !c.Placed).ToList();

            // Stop slotting when top row is full or no unplaced cards left.
            // CRITICAL (PoE 3.30 Covens of Umbra): The Map Boss stays trapped in STASIS (invulnerable)
            // until the Invoke/Confirm button is clicked — EVEN WITH 0 FATES! Always click ConfirmRect
            // whenever visible so the boss wakes up instead of staying invulnerable forever.
            if (panel.Offered.Count >= maxSlots || unplaced.Count == 0)
            {
                if (IsRectValid(panel.ConfirmRect))
                {
                    _wasConfirmingInvocation = true;
                    IsCrowkeeperActive = panel.Offered.Any(c =>
                        c.Name.Contains("Crowkeeper", StringComparison.OrdinalIgnoreCase));
                    ClickRect(gc, panel.ConfirmRect);
                    _lastClickTime = DateTime.Now;
                    if (panel.Offered.Count > 0)
                    {
                        var slottedNames = string.Join(" -> ", panel.Offered.Select((c, i) => $"#{i + 1}:{c.Name}"));
                        ctx.Log($"[Augury] Confirming boss invocation ({panel.Offered.Count} Fates: {slottedNames})");
                    }
                    else
                    {
                        ctx.Log("[Augury] Confirming boss invocation with 0 Fates (releasing boss from stasis)");
                    }
                    SetPhase(AuguryPhase.ConfirmPanel, "Confirming boss invocation");
                    return MechanicResult.InProgress;
                }

                // Confirm button itself is missing/unreadable — dump diagnostics once and close cleanly
                if (!_dumpedPanelDiag)
                {
                    _dumpedPanelDiag = true;
                    DumpPanelDiagnostics(ctx, gc);
                }
                _bossInvokeDoneThisMap = true;
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                FatesInvokedThisMap = Math.Max(1, FatesInvokedThisMap + panel.Offered.Count);
                MarkEncounterCompleted();
                ctx.Log($"[Augury] Invoke Confirm button not found (offered={panel.Offered.Count}, unplaced={unplaced.Count}) — closing panel");
                BeginClosePanel(AuguryPhase.Complete, "Invoke confirm unavailable — closing panel");
                return MechanicResult.InProgress;
            }

            // Compute mathematically optimal ordered sequence for PoE 3.30.0c boss invocation:
            // - 2 copies of same Fate: Slot A (earlier) rewards x3, Slot B (later) rewards DISCARDED (x0)
            //   => ALWAYS place Stronger copy BEFORE Weaker copy!
            // - 3 copies of same Fate (3.30.0b Hotfix 3): 1st & 3rd copies x3, 2nd copy DISCARDED (x0)
            //   => ALWAYS place Strongest -> Weakest -> 2nd Strongest!
            // - Cross-card 2-copy & 3-copy combo rewards & danger penalties accounted for exactly.
            var (best, bestScore, planSummary) = PickNextOptimalInvocationCard(panel.Offered, unplaced, maxSlots, settings);

            if (best != null && IsRectValid(best.Rect))
            {
                LastInvocationPlan = planSummary;
                ClickRect(gc, best.Rect);
                _lastClickTime = DateTime.Now;
                _phaseStartTime = DateTime.Now;
                ctx.Log($"[Augury] Slotting '{best.Name}' into slot {panel.Offered.Count + 1}/{maxSlots} (plan: {planSummary}, totalScore={bestScore:F1})");
                Status = $"Slotting Fate '{best.Name}' ({panel.Offered.Count + 1}/{maxSlots})";
            }

            return MechanicResult.InProgress;
        }

        private MechanicResult TickConfirmPanel(BotContext ctx)
        {
            var gc = ctx.Game;
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);
            var settings = ctx.Settings.Mechanics.Augury;
            var panel = ReadPanel(gc, settings);

            // Panel closed -> choice accepted!
            if (!panel.Visible)
            {
                if (_wasConfirmingInvocation)
                {
                    _bossInvokeDoneThisMap = true;
                    FatesInvokedThisMap++;
                    ctx.Log($"[Augury] Boss Fates invocation CONFIRMED ({LastInvocationPlan})");
                }
                else
                {
                    RecordFateChosen();
                }
                _wasConfirmingInvocation = false;
                MarkEncounterCompleted();
                SetPhase(AuguryPhase.Complete, $"Done ({LastChosenFate})");
                return MechanicResult.Complete;
            }

            if ((DateTime.Now - _lastClickTime).TotalMilliseconds < PanelConfirmDelayMs)
                return MechanicResult.InProgress;

            if (!CanClick()) return MechanicResult.InProgress;

            // Click Confirm button if visible & valid inside window
            if (IsRectValid(panel.ConfirmRect))
            {
                ClickRect(gc, panel.ConfirmRect);
                _lastClickTime = DateTime.Now;
                _clickAttempts++;
                Status = $"Confirming Fate ({LastChosenFate})... ({_clickAttempts}/{MaxClickAttempts})";

                if (_clickAttempts == 2 && !_dumpedPanelDiag)
                {
                    _dumpedPanelDiag = true;
                    DumpPanelDiagnostics(ctx, gc);
                }

                // Guard against stuck confirm button
                if (_clickAttempts >= MaxClickAttempts)
                {
                    if (_wasConfirmingInvocation || _isBossInvocation) _bossInvokeDoneThisMap = true;
                    else if (_cauldronId != 0) RecordCauldronFailure(_cauldronId, "confirm button did not close panel", ctx);
                    BeginClosePanel(AuguryPhase.Failed, "Confirm button did not close panel — closing");
                    return MechanicResult.InProgress;
                }
                return MechanicResult.InProgress;
            }

            // If still open after 1.5s with no confirm button, dump diagnostics once and re-select card (capped)
            if ((DateTime.Now - _phaseStartTime).TotalSeconds > 1.5)
            {
                if (!_dumpedPanelDiag)
                {
                    _dumpedPanelDiag = true;
                    DumpPanelDiagnostics(ctx, gc);
                }
                _clickAttempts++;
                if (_clickAttempts >= MaxClickAttempts)
                {
                    ctx.Log($"[Augury] Confirm button unavailable after {_clickAttempts} attempts — closing panel cleanly");
                    if (_wasConfirmingInvocation || _isBossInvocation) _bossInvokeDoneThisMap = true;
                    else if (_cauldronId != 0) RecordCauldronFailure(_cauldronId, "confirm button missing", ctx);
                    BeginClosePanel(AuguryPhase.Failed, "Confirm button missing — closing");
                    return MechanicResult.InProgress;
                }
                SetPhase(panel.Title == InvokingTitle ? AuguryPhase.InvokeFates : AuguryPhase.ChooseFate,
                    "Retrying Fate selection");
            }

            return MechanicResult.InProgress;
        }

        private MechanicResult TickClosingPanel(BotContext ctx)
        {
            var gc = ctx.Game;
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);
            var settings = ctx.Settings.Mechanics.Augury;
            var panel = ReadPanel(gc, settings);

            if (!panel.Visible || (DateTime.Now - _phaseStartTime).TotalSeconds > 3.5)
            {
                var finalPhase = _closingTargetPhase;
                SetPhase(finalPhase, string.IsNullOrEmpty(_closingStatus) ? "Panel closed" : _closingStatus);
                return finalPhase switch
                {
                    AuguryPhase.Complete => MechanicResult.Complete,
                    AuguryPhase.Abandoned => MechanicResult.Abandoned,
                    _ => MechanicResult.Failed,
                };
            }

            if (CanClick())
            {
                // Alternate between clicking X button and pressing Escape so panel ALWAYS closes
                if (_clickAttempts % 2 == 0 && IsRectValid(panel.CloseRect))
                    ClickRect(gc, panel.CloseRect);
                else
                    BotInput.PressKey(System.Windows.Forms.Keys.Escape);
                _clickAttempts++;
                _lastClickTime = DateTime.Now;
            }

            Status = "Closing Augury panel...";
            return MechanicResult.InProgress;
        }

        private void BeginClosePanel(AuguryPhase outcomePhase, string status)
        {
            _closingTargetPhase = outcomePhase;
            _closingStatus = status;
            _clickAttempts = 0;
            SetPhase(AuguryPhase.ClosingPanel, status);
        }

        // ══════════════════════════════════════════════════════════════
        // PoE 3.30.0c Fate Priority Scoring & Exact Boss Invocation Order
        // ══════════════════════════════════════════════════════════════

        private static double ScoreOfferedCard(
            FateCardInfo card,
            List<FateCardInfo> collection,
            int offersLeft,
            BotSettings.AuguryMechanicSettings settings)
        {
            int existingCopies = collection.Count(c =>
                string.Equals(c.Name, card.Name, StringComparison.OrdinalIgnoreCase));

            double singleSum = 0;
            double pairSum = 0;
            double tripleSum = 0;

            foreach (var r in card.Rewards)
            {
                if (r.CopiesNeeded >= 3) tripleSum += r.BaseWeight;
                else if (r.CopiesNeeded == 2) pairSum += r.BaseWeight;
                else singleSum += r.BaseWeight;
            }

            double fateBonus = GetFateNameModifier(card.Name, settings);

            if (!settings.PreferPairsAndTriples.Value)
                return singleSum + pairSum * 0.25 + tripleSum * 0.10 + fateBonus;

            // If we already hold 1 or 2 copies of this Fate, estimate the marginal gain from
            // duplicate tripling (strongest copy's rewards tripled on boss invocation).
            double bestExistingSingle = 0;
            foreach (var c in collection)
            {
                if (!string.Equals(c.Name, card.Name, StringComparison.OrdinalIgnoreCase)) continue;
                double val = GetCardSingleAndPairValue(c);
                if (val > bestExistingSingle) bestExistingSingle = val;
            }

            // Completing a 3-copy triple (3.30.0b Hotfix 3: 1st AND 3rd copies are tripled!)
            if (existingCopies >= 2)
                return Math.Max(singleSum, bestExistingSingle) * 3.0 + pairSum * 1.6 + tripleSum * 2.5 + fateBonus * 1.4 + 40.0;

            // Completing a 2-copy pair (stronger copy's rewards are tripled, weaker copy discarded!)
            if (existingCopies == 1)
            {
                double peakPairVal = Math.Max(singleSum + pairSum, bestExistingSingle);
                return peakPairVal * 2.2 + (offersLeft > 0 ? tripleSum * 0.45 : 0.0) + fateBonus * 1.2 + 18.0;
            }

            // New Fate: immediate 1-copy rewards + scaled future pair/triple potential
            double futureScale = offersLeft > 0 ? Math.Min(1.0, offersLeft * 0.28) : 0.0;
            return singleSum + pairSum * (0.40 * futureScale) + tripleSum * (0.20 * futureScale) + fateBonus;
        }

        /// <summary>
        /// Exact solver for PoE 3.30.0c Boss Invocation slot ordering.
        /// Enumerates all ordered completions of the remaining slots (at most 5*4*3 = 60 permutations)
        /// and picks the sequence maximizing true 3.30.0c payout:
        ///   - Duplicate (2x): 1st copy rewards x3, 2nd copy rewards x0 (discarded)
        ///   - Triple (3x): 1st &amp; 3rd copies rewards x3, 2nd copy rewards x0 (discarded)
        ///   - Combo icons requiring 2 or 3 copies unlock only when enough copies are slotted
        ///   - Includes configurable Fate bonuses (Viscera spawners) &amp; boss danger penalties.
        /// </summary>
        private static (FateCardInfo? Card, double Score, string PlanSummary) PickNextOptimalInvocationCard(
            List<FateCardInfo> alreadySlotted,
            List<FateCardInfo> unplaced,
            int maxSlots,
            BotSettings.AuguryMechanicSettings settings)
        {
            int remainingSlots = Math.Max(0, maxSlots - alreadySlotted.Count);
            if (unplaced.Count == 0 || remainingSlots == 0)
                return (null, 0, "");

            int toPick = Math.Min(remainingSlots, unplaced.Count);

            // Cap candidate pool to top 6 by base value if collection ever exceeds 6 (defensive)
            var candidates = unplaced.Count <= 6
                ? unplaced
                : unplaced.OrderByDescending(GetCardBaseValue).Take(6).ToList();

            List<FateCardInfo>? bestSequence = null;
            double bestScore = double.MinValue;

            var current = new List<FateCardInfo>(alreadySlotted);
            var used = new bool[candidates.Count];

            void Search(int depth)
            {
                if (depth == toPick)
                {
                    double score = EvaluateInvocationSequence(current, settings);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSequence = new List<FateCardInfo>(current);
                    }
                    return;
                }

                for (int i = 0; i < candidates.Count; i++)
                {
                    if (used[i]) continue;
                    used[i] = true;
                    current.Add(candidates[i]);
                    Search(depth + 1);
                    current.RemoveAt(current.Count - 1);
                    used[i] = false;
                }
            }

            Search(0);

            if (bestSequence == null || bestSequence.Count <= alreadySlotted.Count)
                return (candidates[0], GetCardBaseValue(candidates[0]), candidates[0].Name);

            var nextCard = bestSequence[alreadySlotted.Count];
            var summary = string.Join(" -> ", bestSequence.Select((c, idx) =>
                $"[{idx + 1}]{c.Name}({GetCardBaseValue(c):F0})"));
            return (nextCard, bestScore, summary);
        }

        /// <summary>
        /// Exact PoE 3.30.0c payout evaluator for an ordered boss invocation sequence [slot1, slot2, slot3].
        /// </summary>
        private static double EvaluateInvocationSequence(
            List<FateCardInfo> sequence,
            BotSettings.AuguryMechanicSettings settings)
        {
            if (sequence.Count == 0) return 0;

            double total = 0;

            // Group cards by Fate name while preserving exact slot order
            var groups = new Dictionary<string, List<FateCardInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (var card in sequence)
            {
                if (!groups.TryGetValue(card.Name, out var list))
                {
                    list = new List<FateCardInfo>();
                    groups[card.Name] = list;
                }
                list.Add(card);
            }

            int totalVisceraClaws = 0;

            foreach (var (fateName, copies) in groups)
            {
                int count = copies.Count;
                double fateMod = GetFateNameModifier(fateName, settings);

                if (count == 1)
                {
                    total += EvalCardRewardsForCopyCount(copies[0], 1) * 1.0 + fateMod;
                    totalVisceraClaws += CountVisceraClaws(copies[0], 1);
                }
                else if (count == 2)
                {
                    // PoE 3.30 duplicate rule:
                    // 1st copy gets rewards TRIPLED (x3); 2nd copy's rewards are DISCARDED (x0)!
                    total += EvalCardRewardsForCopyCount(copies[0], 2) * 3.0;
                    totalVisceraClaws += CountVisceraClaws(copies[0], 2) * 3;
                    // Small tiebreak so weaker copy is strictly preferred in discarded slot 2
                    total -= GetCardBaseValue(copies[1]) * 0.01;
                    total += fateMod * 1.4;
                }
                else
                {
                    // PoE 3.30.0b Hotfix 3 triple rule:
                    // 1st & 3rd copies get rewards TRIPLED (x3); 2nd copy's rewards are DISCARDED (x0)!
                    total += EvalCardRewardsForCopyCount(copies[0], 3) * 3.0;
                    total -= GetCardBaseValue(copies[1]) * 0.01;
                    total += EvalCardRewardsForCopyCount(copies[2], 3) * 3.0;
                    totalVisceraClaws += (CountVisceraClaws(copies[0], 3) + CountVisceraClaws(copies[2], 3)) * 3;
                    total += fateMod * 1.8 + 25.0; // bonus for tier-3 merge
                }
            }

            // Claw Card (Viscera) rule in PoE 3.30.0c: 1 Claw = 0.5 Viscera; 2 Claws = 1 full Viscera,
            // 4 Claws (e.g. 1 Empowered Claw x3 + 1 Claw) = 2 full Viscera!
            int guaranteedViscera = totalVisceraClaws / 2;
            if (guaranteedViscera > 0)
                total += guaranteedViscera * 55.0;

            return total;
        }

        private static int CountVisceraClaws(FateCardInfo card, int copyCount)
        {
            int claws = 0;
            foreach (var r in card.Rewards)
            {
                if (r.CopiesNeeded <= copyCount &&
                    r.Text.Contains("Viscera", StringComparison.OrdinalIgnoreCase))
                    claws++;
            }
            return claws;
        }

        private static double EvalCardRewardsForCopyCount(FateCardInfo card, int copyCount)
        {
            double sum = 0;
            foreach (var r in card.Rewards)
            {
                if (r.CopiesNeeded <= copyCount)
                    sum += r.BaseWeight;
            }
            return sum;
        }

        private static double GetCardSingleAndPairValue(FateCardInfo card)
        {
            double sum = 0;
            foreach (var r in card.Rewards)
                if (r.CopiesNeeded <= 2) sum += r.BaseWeight;
            return sum;
        }

        private static double GetCardBaseValue(FateCardInfo card)
        {
            double singleSum = 0;
            double pairSum = 0;
            double tripleSum = 0;

            foreach (var r in card.Rewards)
            {
                if (r.CopiesNeeded >= 3) tripleSum += r.BaseWeight;
                else if (r.CopiesNeeded == 2) pairSum += r.BaseWeight;
                else singleSum += r.BaseWeight;
            }

            return singleSum + pairSum * 0.6 + tripleSum * 0.5;
        }

        private static double GetFateNameModifier(string fateName, BotSettings.AuguryMechanicSettings settings)
        {
            if (string.IsNullOrWhiteSpace(fateName)) return 0;
            double mod = 0;
            mod += LookupWeightedEntry(fateName, settings.FateNameBonuses?.Value);
            mod += LookupWeightedEntry(fateName, settings.DangerousFatePenalties?.Value);
            return mod;
        }

        private static double LookupWeightedEntry(string name, string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return 0;
            var entries = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var entry in entries)
            {
                int colon = entry.IndexOf(':');
                if (colon <= 0) continue;
                var key = entry.Substring(0, colon).Trim();
                if (!name.Contains(key, StringComparison.OrdinalIgnoreCase)) continue;
                if (double.TryParse(entry.Substring(colon + 1).Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var weight))
                {
                    return weight;
                }
            }
            return 0;
        }

        private static int ScoreRewardText(string text, BotSettings.AuguryMechanicSettings? settings)
        {
            if (string.IsNullOrWhiteSpace(text)) return 1;

            if (settings != null)
            {
                if (MatchesCsvKeywords(text, settings.RewardTierS?.Value)) return 100;
                if (MatchesCsvKeywords(text, settings.RewardTierA?.Value)) return 60;
                if (MatchesCsvKeywords(text, settings.RewardTierB?.Value)) return 30;
                if (MatchesCsvKeywords(text, settings.RewardTierC?.Value)) return 8;
            }

            // Fallback built-in PoE 3.30.0c chase table (supports both tooltip text and PoEDB AuguryRewardIcon* IDs)
            if (ContainsAny(text, "Mirror", "Hinekora", "Fracturing", "Divine Orb", "DivineOrb", "ReflectiveMist", "Reflective Mist", "Reflecting Mist", "Exalted Orb"))
                return 100;
            if (ContainsAny(text, "Opulent", "Exceptional", "Awakened", "Enlighten", "Empower", "Enhance", "SacredOrb", "Sacred Orb", "AnnulmentOrb", "Annulment Orb"))
                return 80;
            if (ContainsAny(text, "Valuable Currency", "Dreadmaiden", "Sacrament", "Stacked Deck", "Divination", "UniqueAuguryItem"))
                return 60;
            if (ContainsAny(text, "Unique Jewellery", "UniqueJewellery", "Unique Ring", "Unique Amulet", "Unique Belt", "Unique Jewel", "UniqueJewel"))
                return 55;
            if (ContainsAny(text, "Threads of Creation", "Thread", "Viscera", "Grim Fate", "Ordered Fate", "Soul Core", "Scarab", "Eldritch"))
                return 45;
            if (ContainsAny(text, "Currency", "Essence", "Fragment", "Catalyst", "Oil", "Fossil"))
                return 32;
            if (ContainsAny(text, "Unique Armour", "Unique Weapon", "Unique Flask", "UniqueFlask", "Unique", "Item Rarity", "IncreasedRarity", "Rare Map"))
                return 22;
            if (ContainsAny(text, "Quality", "Gem", "Map", "Gold"))
                return 8;

            return 2;
        }

        private static bool MatchesCsvKeywords(string text, string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return false;
            var terms = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var term in terms)
            {
                if (term.Length > 0 && text.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool ContainsAny(string source, params string[] terms)
        {
            foreach (var term in terms)
                if (source.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        // ══════════════════════════════════════════════════════════════
        // ExileCore UI & Entity reading (null-safe)
        // ══════════════════════════════════════════════════════════════

        private PanelSnapshot ReadPanel(GameController gc, BotSettings.AuguryMechanicSettings? settings = null)
        {
            var empty = new PanelSnapshot(false, "", new(), new(), 0, default, default);
            try
            {
                var panel = FindFatesPanel(gc);
                if (panel == null || !panel.IsVisible) return empty;

                var title = GetPanelTitle(panel);
                if (title != ChoosingTitle && title != InvokingTitle) return empty;

                var body = ChildAt(panel, 2);
                if (body == null) return empty;

                var winRect = gc.Window.GetWindowRectangle();
                var panelRect = panel.GetClientRect();

                // 1. Read PoE 3.30.0.4 Fate counter ("collected/available", e.g. "1/4") by shape, not index.
                int counterCollected = -1;
                int counterTotal = -1;
                var counter = CounterOf(body);
                if (counter.HasValue)
                {
                    counterCollected = counter.Value.Collected;
                    counterTotal = counter.Value.Total;
                    TotalCauldronsInArea = counterTotal;
                    CollectedFatesFromCounter = counterCollected;
                }

                // 2. Read cards: ALWAYS use shape-based CardRowsOf(body) as primary (patch-proof against
                //    PoE 3.30.0.4's +1 child shift where body[5] became the "0/3" counter, shifting
                //    offered cards to body[6][0] and owned/collection cards to body[7][0]).
                //    ExileCore 330.9's AuguryFateWindow.CardChoices/OwnedCards hardcode legacy indices
                //    [2,5,0]/[2,6,0], which causes CardChoices to return 0 and OwnedCards to return the
                //    OFFERED cards! Instead, ReadCardsRow enriches each real card element via
                //    cardEl.AsObject<AuguryCardElement>() to get typed Rewards/IsSelected/IsCardPresent.
                List<FateCardInfo> offered;
                List<FateCardInfo> collection;
                int topSlots;

                var shapeRows = CardRowsOf(body);
                if (shapeRows.Count > 0)
                {
                    (offered, topSlots) = ReadCardsRow(shapeRows[0], winRect, settings, allowUnnamedFallback: title == ChoosingTitle, isCollectionRow: false);
                    (collection, _) = shapeRows.Count > 1
                        ? ReadCardsRow(shapeRows[1], winRect, settings, allowUnnamedFallback: false, isCollectionRow: true)
                        : (new List<FateCardInfo>(), 0);
                }
                else
                {
                    // Fallback for unexpected layouts: 3.30.0.4 indices [6,0]/[7,0], then structural scan
                    (offered, topSlots) = ReadCardsRow(ChildAt(body, 6, 0), winRect, settings, allowUnnamedFallback: title == ChoosingTitle, isCollectionRow: false);
                    (collection, _) = ReadCardsRow(ChildAt(body, 7, 0), winRect, settings, allowUnnamedFallback: false, isCollectionRow: true);
                    if (offered.Count == 0 && title == ChoosingTitle)
                    {
                        var fallbackRows = FindCardRowsByStructure(body, winRect, settings);
                        if (fallbackRows.Count > 0)
                        {
                            offered = fallbackRows[0].Cards;
                            topSlots = fallbackRows[0].Slots;
                            if (collection.Count == 0 && fallbackRows.Count > 1)
                                collection = fallbackRows[1].Cards;
                        }
                    }
                }

                // 3. Patch-proof Confirm button finder (AutoAugury):
                //    Patch 3.30.0.4 moved Confirm from body[9] -> body[10].
                //    Find by exact child[0] == "confirm" or IsButtonShaped (label + matching cover rect),
                //    then generic text search, then body[10] / body[9] validated against panel/window bounds.
                RectangleF confirmRect = default;
                var confirmByShape = ConfirmButtonOf(body);
                if (confirmByShape != null && confirmByShape.IsVisible)
                {
                    var r = confirmByShape.GetClientRect();
                    if (IsReasonableButtonRect(r, panelRect, winRect))
                        confirmRect = r;
                }
                if (!IsRectInsideWindow(confirmRect, winRect))
                {
                    var byText = FindButtonRectByText(body, winRect, "Confirm", "Choose", "Select", "Invoke", "Accept", "Take", "Bind");
                    if (IsReasonableButtonRect(byText, panelRect, winRect))
                        confirmRect = byText;
                }
                if (!IsRectInsideWindow(confirmRect, winRect))
                {
                    foreach (var idx in new[] { 10, 9 })
                    {
                        var confirmEl = ChildAt(body, idx);
                        if (confirmEl != null && confirmEl.IsVisible)
                        {
                            var r = confirmEl.GetClientRect();
                            if (IsReasonableButtonRect(r, panelRect, winRect))
                            {
                                confirmRect = r;
                                break;
                            }
                        }
                    }
                }
                if (!IsRectInsideWindow(confirmRect, winRect))
                    confirmRect = default;

                var closeEl = ChildAt(panel, 3);
                var closeRect = (closeEl != null && closeEl.IsVisible) ? closeEl.GetClientRect() : default;
                if (!IsRectInsideWindow(closeRect, winRect))
                    closeRect = default;

                return new PanelSnapshot(true, title, offered, collection, topSlots, confirmRect, closeRect, counterCollected, counterTotal);
            }
            catch
            {
                return empty;
            }
        }

        private static (bool? IsPresent, string? CardId, List<FateRewardInfo> Rewards, bool IsSelected) TryReadTypedCardOverlay(
            Element cardEl,
            BotSettings.AuguryMechanicSettings? settings)
        {
            var rewards = new List<FateRewardInfo>();
            try
            {
                var typed = cardEl.AsObject<AuguryCardElement>();
                if (typed == null || typed.Address == 0)
                    return (null, null, rewards, false);

                bool? isPresent = null;
                try { isPresent = typed.IsCardPresent; } catch { }

                string? cardId = null;
                try { cardId = typed.Card?.Id; } catch { }

                bool selected = false;
                try { selected = typed.IsSelected; } catch { }

                try
                {
                    var outcomes = typed.Rewards;
                    if (outcomes != null)
                    {
                        foreach (var outcome in outcomes)
                        {
                            if (outcome == null) continue;
                            var outcomeId = outcome.Id;
                            var desc = outcome.Description ?? "";
                            if (string.IsNullOrWhiteSpace(outcomeId) && string.IsNullOrWhiteSpace(desc))
                                continue;
                            var combined = string.IsNullOrWhiteSpace(desc)
                                ? outcomeId ?? ""
                                : (string.IsNullOrWhiteSpace(outcomeId) ? desc : $"{desc} [{outcomeId}]");
                            int copies = outcome.Tier >= 1 && outcome.Tier <= 3 ? outcome.Tier : 1;
                            if (copies == 1)
                            {
                                if (combined.Contains("three copies", StringComparison.OrdinalIgnoreCase)) copies = 3;
                                else if (combined.Contains("two copies", StringComparison.OrdinalIgnoreCase)) copies = 2;
                            }
                            rewards.Add(new FateRewardInfo(combined, copies, ScoreRewardText(combined, settings)));
                        }
                    }
                }
                catch { }

                return (isPresent, cardId, rewards, selected);
            }
            catch
            {
                return (null, null, rewards, false);
            }
        }

        private static List<Element> CardRowsOf(Element body)
        {
            var rows = new List<Element>();
            var children = body.Children;
            if (children == null) return rows;
            foreach (var holder in children)
            {
                var row = ChildAt(holder, 0);
                if (row == null || !IsCardRow(row)) continue;
                rows.Add(row);
                if (rows.Count == 2) break;
            }
            return rows;
        }

        private static bool IsCardRow(Element row)
        {
            var children = row.Children;
            if (children == null) return false;
            foreach (var card in children)
            {
                var content = ChildAt(card, 0, 0);
                if (content == null || (content.Children?.Count ?? 0) < 9) continue;
                if (ChildAt(content, 4) != null && ChildAt(content, 8) != null)
                    return true;
            }
            return false;
        }

        private static Element? ConfirmButtonOf(Element body)
        {
            var children = body.Children;
            if (children == null) return null;

            Element? shapedFallback = null;
            foreach (var c in children)
            {
                if (c == null || !c.IsVisible) continue;
                var labelText = SafeGetText(ChildAt(c, 0))?.Trim();
                if (string.Equals(labelText, "confirm", StringComparison.OrdinalIgnoreCase))
                    return c;
                if (shapedFallback == null && IsButtonShaped(c))
                    shapedFallback = c;
            }
            return shapedFallback;
        }

        private static bool IsButtonShaped(Element element)
        {
            var children = element.Children;
            if (children == null || children.Count != 2) return false;

            var label = children[0];
            if (label == null || string.IsNullOrWhiteSpace(SafeGetText(label)) || (label.Children?.Count ?? 0) != 0)
                return false;

            var rect = element.GetClientRect();
            var cover = children[1]?.GetClientRect() ?? default;
            return rect.Width > 0f &&
                   Math.Abs(rect.X - cover.X) < 1.5f &&
                   Math.Abs(rect.Y - cover.Y) < 1.5f &&
                   Math.Abs(rect.Width - cover.Width) < 1.5f &&
                   Math.Abs(rect.Height - cover.Height) < 1.5f;
        }

        private static (int Collected, int Total)? CounterOf(Element body)
        {
            var children = body.Children;
            if (children == null) return null;
            foreach (var holder in children)
            {
                if (holder == null) continue;
                var text = SafeGetText(ChildAt(holder, 0)) ?? SafeGetText(holder);
                if (TryParseFateCounter(text, out var col, out var total))
                    return (col, total);
            }
            return null;
        }

        private static bool IsRectInsideWindow(RectangleF rect, RectangleF winRect)
        {
            if (rect.Width < 10f || rect.Height < 10f) return false;
            if (winRect.Width < 100f || winRect.Height < 100f) return rect.Width > 2f && rect.Height > 2f;
            return rect.Center.X >= 4f && rect.Center.X <= winRect.Width - 4f &&
                   rect.Center.Y >= 4f && rect.Center.Y <= winRect.Height - 4f;
        }

        private static bool IsReasonableButtonRect(RectangleF rect, RectangleF panelRect, RectangleF winRect)
        {
            if (!IsRectInsideWindow(rect, winRect)) return false;
            if (rect.Width < 24f || rect.Height < 12f) return false;
            // Reject full-screen or full-panel containers that would click the wrong spot
            if (panelRect.Width > 100f && rect.Width > panelRect.Width * 0.65f) return false;
            if (panelRect.Height > 100f && rect.Height > panelRect.Height * 0.35f) return false;
            return true;
        }

        private static List<(List<FateCardInfo> Cards, int Slots, float CenterY)> FindCardRowsByStructure(
            Element body,
            RectangleF winRect,
            BotSettings.AuguryMechanicSettings? settings)
        {
            var rows = new List<(List<FateCardInfo> Cards, int Slots, float CenterY)>();

            void Scan(Element node, int depth)
            {
                if (node == null || !node.IsVisible || depth > 4) return;
                var children = node.Children;
                if (children == null || children.Count == 0) return;

                // Check if this container directly holds 2..6 visible card-sized children (scales down to 800x600)
                if (children.Count >= 2 && children.Count <= 8)
                {
                    int cardSized = 0;
                    foreach (var c in children)
                    {
                        if (c == null || !c.IsVisible) continue;
                        var r = c.GetClientRect();
                        if (r.Width >= 45f && r.Width <= 360f && r.Height >= 60f && r.Height <= 520f &&
                            IsRectInsideWindow(r, winRect))
                            cardSized++;
                    }
                    if (cardSized >= 2)
                    {
                        var (cards, slots) = ReadCardsRow(node, winRect, settings);
                        if (cards.Count >= 2)
                        {
                            rows.Add((cards, slots, node.GetClientRect().Center.Y));
                            return; // don't descend into the matched card row
                        }
                    }
                }

                for (int i = 0; i < children.Count; i++)
                    Scan(children[i], depth + 1);
            }

            Scan(body, 0);
            rows.Sort((a, b) => a.CenterY.CompareTo(b.CenterY)); // top row = offered, bottom row = collection
            return rows;
        }

        private static RectangleF FindButtonRectByText(Element root, RectangleF winRect, params string[] keywords)
        {
            RectangleF found = default;
            var rootRect = root.GetClientRect();

            void Walk(Element el, int depth)
            {
                if (el == null || !el.IsVisible || depth > 6 || IsRectValid(found)) return;
                var txt = SafeGetText(el)?.Trim() ?? "";
                if (txt.Length > 0 && txt.Length <= 32)
                {
                    foreach (var kw in keywords)
                    {
                        if (txt.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        {
                            // At 800x600, inner button text can be 11-15px tall — promote to parent button rect when sensible
                            var r = el.GetClientRect();
                            if ((r.Width < 36f || r.Height < 16f) && el.Parent != null && el.Parent.IsVisible)
                            {
                                var pr = el.Parent.GetClientRect();
                                if (IsReasonableButtonRect(pr, rootRect, winRect))
                                    r = pr;
                            }
                            if (IsRectInsideWindow(r, winRect) && r.Width >= 24f && r.Height >= 10f)
                            {
                                found = r;
                                return;
                            }
                        }
                    }
                }
                var kids = el.Children;
                if (kids == null) return;
                for (int i = 0; i < kids.Count; i++)
                    Walk(kids[i], depth + 1);
            }

            Walk(root, 0);
            return found;
        }

        private Element? FindFatesPanel(GameController gc)
        {
            // 0. Check ExileCore 3.30's direct IngameUi.AuguryFateWindow first (authoritative & zero scan cost)
            try
            {
                var direct = gc.IngameState?.IngameUi?.AuguryFateWindow;
                if (direct != null && direct.IsVisible && IsFatesPanel(direct))
                {
                    _cachedPanel = direct;
                    return direct;
                }
            }
            catch { }

            // 1. Check cached reference
            if (_cachedPanel != null && IsFatesPanel(_cachedPanel))
                return _cachedPanel;

            _cachedPanel = null;

            // Throttle full IngameUi child scan to avoid per-tick overhead
            if ((DateTime.Now - _lastPanelScan).TotalMilliseconds < PanelScanIntervalMs)
                return null;
            _lastPanelScan = DateTime.Now;

            // 2. Scan IngameUi children (matches ExileApi-AutoAugury FatesPanel)
            var uiChildren = gc.IngameState?.IngameUi?.Children;
            if (uiChildren == null) return null;

            foreach (var child in uiChildren)
            {
                if (child != null && IsFatesPanel(child))
                {
                    _cachedPanel = child;
                    return _cachedPanel;
                }
            }
            return null;
        }

        private static bool IsFatesPanel(Element? el)
        {
            if (el == null) return false;
            var title = GetPanelTitle(el);
            return title == ChoosingTitle || title == InvokingTitle;
        }

        private static string GetPanelTitle(Element panel)
        {
            try
            {
                var direct = ChildAt(panel, 2, 3)?.Text?.Trim();
                if (direct == ChoosingTitle || direct == InvokingTitle)
                    return direct;

                // Fallback: search top-level header texts inside panel[2] if child index drifted
                var body = ChildAt(panel, 2);
                if (body?.Children != null)
                {
                    for (int i = 0; i < Math.Min(body.Children.Count, 8); i++)
                    {
                        var t = body.Children[i]?.Text?.Trim();
                        if (t == ChoosingTitle || t == InvokingTitle)
                            return t;
                    }
                }
                return direct ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static (List<FateCardInfo> Cards, int VisibleSlots) ReadCardsRow(
            Element? row,
            RectangleF winRect,
            BotSettings.AuguryMechanicSettings? settings,
            bool allowUnnamedFallback = false,
            bool isCollectionRow = false)
        {
            var cards = new List<FateCardInfo>();
            int slots = 0;

            if (row == null || !row.IsVisible) return (cards, slots);

            var children = row.Children;
            if (children == null) return (cards, slots);

            foreach (var cardEl in children)
            {
                if (cardEl == null || !cardEl.IsVisible) continue;
                slots++;

                var cardRect = cardEl.GetClientRect();
                if (!IsRectInsideWindow(cardRect, winRect)) continue;

                var (isPresent, typedCardId, typedRewards, isSelected) = TryReadTypedCardOverlay(cardEl, settings);

                // Empty collection/invocation slots keep stale UI data in memory; trust IsCardPresent == false
                // on the collection row so we never treat an empty bottom slot as a real Fate card.
                if (isCollectionRow && isPresent == false)
                    continue;

                var content = ChildAt(cardEl, 0, 0) ?? cardEl;
                var nameEl = ChildAt(content, 4);
                string? name = (nameEl != null && nameEl.IsVisible) ? SafeGetText(nameEl)?.Trim() : null;

                // Fallback: if PoE UI child index shifted, scan visible child texts for card title
                if (string.IsNullOrWhiteSpace(name))
                    name = FindFirstCardTitleText(cardEl, maxDepth: 6);
                if (string.IsNullOrWhiteSpace(name))
                    name = typedCardId;
                if (string.IsNullOrWhiteSpace(name))
                {
                    if (allowUnnamedFallback && cardRect.Width >= 45f && cardRect.Height >= 60f)
                        name = $"Fate#{slots}";
                    else
                        continue;
                }

                var rewards = typedRewards.Count > 0
                    ? typedRewards
                    : ReadCardRewards(ChildAt(content, 8, 0), settings);
                if (rewards.Count == 0)
                    rewards = ReadCardRewards(ChildAt(content, 8), settings);

                bool placed = !cardEl.IsActive;
                cards.Add(new FateCardInfo(name, cardRect, rewards, placed, isSelected));
            }

            return (cards, slots);
        }

        private static List<FateRewardInfo> ReadCardRewards(
            Element? iconsRow,
            BotSettings.AuguryMechanicSettings? settings)
        {
            var list = new List<FateRewardInfo>();
            if (iconsRow == null) return list;

            var children = iconsRow.Children;
            if (children == null) return list;

            foreach (var icon in children)
            {
                if (icon == null || !icon.IsVisible) continue;
                var text = SafeGetText(ChildAt(icon, 3)) ?? "";
                var tex = SafeGetTextureName(icon) ?? SafeGetTextureName(ChildAt(icon, 0)) ?? "";
                var combined = string.IsNullOrWhiteSpace(text) ? tex :
                               (string.IsNullOrWhiteSpace(tex) ? text : $"{text} [{tex}]");
                if (string.IsNullOrWhiteSpace(combined)) continue;

                int copies = 1;
                if (combined.Contains("three copies", StringComparison.OrdinalIgnoreCase)) copies = 3;
                else if (combined.Contains("two copies", StringComparison.OrdinalIgnoreCase)) copies = 2;

                list.Add(new FateRewardInfo(combined, copies, ScoreRewardText(combined, settings)));
            }

            return list;
        }

        private static string? SafeGetTextureName(Element? el)
        {
            if (el == null) return null;
            try
            {
                return el.TextureName;
            }
            catch
            {
                return null;
            }
        }

        private static string? SafeGetText(Element? el)
        {
            if (el == null) return null;
            try
            {
                var txt = el.GetText(MaxTextLength);
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
                if (!string.IsNullOrWhiteSpace(el.Text)) return el.Text;
                return el.TextNoTags;
            }
            catch
            {
                return null;
            }
        }

        private static Element? ChildAt(Element? root, params int[] indices)
        {
            var cur = root;
            foreach (var idx in indices)
            {
                if (cur == null) return null;
                var children = cur.Children;
                if (children == null || idx < 0 || idx >= children.Count) return null;
                cur = children[idx];
            }
            return cur;
        }

        private static bool IsCauldronDone(Entity entity)
        {
            if (entity == null || !entity.IsValid) return false;
            try
            {
                if (entity.TryGetComponent<StateMachine>(out var sm) && sm?.States != null)
                {
                    foreach (var st in sm.States)
                    {
                        if (st.Name == "card_chosen" && st.Value != 0)
                            return true;
                    }
                }
                if (entity.TryGetComponent<MinimapIcon>(out var icon) && icon?.IsHide == true)
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsCauldronReadyToClick(GameController gc, Entity? cauldron)
        {
            if (cauldron == null || !cauldron.IsValid) return false;
            if (cauldron.IsTargetable) return true;
            return FindCauldronLabel(gc, cauldron.Id) != null;
        }

        private static (HashSet<uint> OwedIds, HashSet<uint> InvokeIds) ReadAuguryLabelIds(GameController gc)
        {
            var owed = new HashSet<uint>();
            var invoke = new HashSet<uint>();
            try
            {
                var ui = gc.IngameState?.IngameUi;
                if (ui == null) return (owed, invoke);

                void ScanLabels(IEnumerable<LabelOnGround>? labels, bool requireVisible)
                {
                    if (labels == null) return;
                    foreach (var lbl in labels)
                    {
                        if (lbl?.ItemOnGround == null) continue;
                        if (requireVisible && lbl.Label?.IsVisible != true) continue;
                        var text = ExtractLabelText(lbl.Label);
                        if (string.IsNullOrEmpty(text)) continue;
                        if (text.Contains(OwedLabelText, StringComparison.OrdinalIgnoreCase))
                            owed.Add(lbl.ItemOnGround.Id);
                        else if (text.Contains(InvokingTitle, StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Invoke Fate", StringComparison.OrdinalIgnoreCase))
                            invoke.Add(lbl.ItemOnGround.Id);
                    }
                }

                // Scan BOTH visible AND full ground labels (borrowed from AutoAugury/CauldronTracker:
                // waiting "Select a Fate" labels stay in ItemsOnGroundLabels even while off-screen).
                ScanLabels(ui.ItemsOnGroundLabelsVisible, requireVisible: true);
                ScanLabels(ui.ItemsOnGroundLabels, requireVisible: false);
            }
            catch { }
            return (owed, invoke);
        }

        private static string ExtractLabelText(Element? root)
        {
            if (root == null) return "";
            var own = root.Text;
            if (!string.IsNullOrWhiteSpace(own)) return own;
            try
            {
                var children = root.Children;
                if (children != null)
                {
                    for (int i = 0; i < children.Count && i < 6; i++)
                    {
                        var ct = children[i]?.Text;
                        if (!string.IsNullOrWhiteSpace(ct)) return ct;
                    }
                }
            }
            catch { }
            return "";
        }

        private static Element? FindCauldronLabel(GameController gc, uint cauldronId)
        {
            if (cauldronId == 0) return null;
            try
            {
                var ui = gc.IngameState?.IngameUi;
                if (ui == null) return null;

                var vis = ui.ItemsOnGroundLabelsVisible;
                if (vis != null)
                {
                    foreach (var lbl in vis)
                    {
                        if (lbl?.ItemOnGround != null &&
                            lbl.ItemOnGround.Id == cauldronId &&
                            lbl.Label?.IsVisible == true)
                        {
                            return lbl.Label;
                        }
                    }
                }

                // Fallback to full ItemsOnGroundLabels if briefly clipped near screen edge
                var all = ui.ItemsOnGroundLabels;
                if (all != null)
                {
                    foreach (var lbl in all)
                    {
                        if (lbl?.ItemOnGround != null &&
                            lbl.ItemOnGround.Id == cauldronId &&
                            lbl.Label != null &&
                            lbl.Label.IsVisible)
                        {
                            return lbl.Label;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private void RefreshCauldronEntity(GameController gc)
        {
            var entities = gc.EntityListWrapper?.OnlyValidEntities;
            if (entities == null) return;
            foreach (var e in entities)
            {
                if (e != null && e.Id == _cauldronId && e.IsValid)
                {
                    _cauldron = e;
                    _cauldronGridPos = e.GridPosNum;
                    AnchorGridPos = _cauldronGridPos;
                    return;
                }
            }
        }

        private void MarkEncounterCompleted()
        {
            if (_cauldronId != 0)
            {
                _lastCompletedCauldronId = _cauldronId;
                _lastCompletedAt = DateTime.Now;
                _completedCauldronIds.Add(_cauldronId);
                _rememberedCauldrons.Remove(_cauldronId);
                _cauldronFailCounts.Remove(_cauldronId);
                if (_isBossInvocation || _wasConfirmingInvocation)
                    _skippedCauldronIds.Add(_cauldronId);
            }
        }

        private static bool IsServerCauldronIcon(ServerDataMinimapIcon? icon)
        {
            if (icon == null) return false;
            try
            {
                var iconId = icon.MinimapIcon?.Id;
                if (!string.IsNullOrEmpty(iconId))
                    return string.Equals(iconId, CauldronMinimapIconId, StringComparison.OrdinalIgnoreCase);
                return icon.MinimapIconIndex == MapIconsIndex.AuguryEncounter;
            }
            catch
            {
                return false;
            }
        }

        private bool IsLeftOverServerIcon(uint id, Vector2 grid)
        {
            return _leftAreaCauldronIcons.TryGetValue(id, out var prevGrid) &&
                   Vector2.DistanceSquared(prevGrid, grid) < 1f;
        }

        /// <summary>
        /// Passive map-wide scan to remember coordinates of every spotted unfinished Fate Cauldron
        /// even while the bot is fighting, looting, or exploring past it.
        /// Combines live entities, off-screen ground labels, and PoE 3.30's ServerData.MinimapIcons
        /// (~250+ grid units long-range radar, borrowed from AutoAugury/CauldronTracker).
        /// </summary>
        public void ScanAndRememberCauldrons(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Area?.CurrentArea == null || gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown)
                return;
            if (string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                return;

            SyncAreaHash(gc);

            var entities = gc.EntityListWrapper?.OnlyValidEntities;
            var (owedIds, invokeLabelIds) = ReadAuguryLabelIds(gc);
            var seenLiveIds = new HashSet<uint>();

            if (entities != null)
            {
                foreach (var entity in entities)
                {
                    if (entity == null || !entity.IsValid || entity.Id == 0) continue;
                    var path = entity.Path;
                    if (string.IsNullOrEmpty(path)) continue;

                    // Also remember Boss Invoke altar coordinates passively so we can walk straight
                    // back to it once all Cauldrons & Harvests on the map are completed!
                    if (!_bossInvokeDoneThisMap && FatesInvokedThisMap == 0 &&
                        ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value &&
                        (invokeLabelIds.Contains(entity.Id) ||
                         path.Contains("AuguryBossObject", StringComparison.OrdinalIgnoreCase)))
                    {
                        var bossPos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                        if (!_rememberedBossInvokePos.HasValue)
                            ctx.Log($"[Augury] Remembered Boss Invoke altar at ({bossPos.X:F0},{bossPos.Y:F0})");
                        _rememberedBossInvokePos = bossPos;
                        continue;
                    }

                    bool isMainCauldron = path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase);
                    bool isOwed = owedIds.Contains(entity.Id);
                    if (!isMainCauldron && !isOwed) continue;

                    seenLiveIds.Add(entity.Id);

                    if (_skippedCauldronIds.Contains(entity.Id) || IsCauldronDone(entity))
                    {
                        if (IsCauldronDone(entity)) _completedCauldronIds.Add(entity.Id);
                        _rememberedCauldrons.Remove(entity.Id);
                        continue;
                    }

                    if (_completedCauldronIds.Contains(entity.Id) && !isOwed)
                    {
                        _rememberedCauldrons.Remove(entity.Id);
                        continue;
                    }

                    var pos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                    if (!_rememberedCauldrons.ContainsKey(entity.Id))
                    {
                        _rememberedCauldrons[entity.Id] = pos;
                        ctx.Log($"[Augury] Remembered Fate Cauldron id={entity.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedCauldrons.Count}]");
                    }
                    else
                    {
                        _rememberedCauldrons[entity.Id] = pos;
                    }
                }
            }

            // Long-range radar #1: TileEntities (~360-400g range — 2x network bubble!)
            try
            {
                var tileEntities = gc.IngameState?.Data?.TileEntities;
                if (tileEntities != null)
                {
                    foreach (var entity in tileEntities)
                    {
                        if (entity == null || entity.Id == 0 || string.IsNullOrEmpty(entity.Path)) continue;
                        var path = entity.Path;
                        var pos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                        if (pos.X <= 0f && pos.Y <= 0f) continue;

                        if (!_bossInvokeDoneThisMap && FatesInvokedThisMap == 0 &&
                            ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value &&
                            path.Contains("AuguryBossObject", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!_rememberedBossInvokePos.HasValue)
                                ctx.Log($"[Augury] TileRadar spotted Boss Invoke altar at ({pos.X:F0},{pos.Y:F0})");
                            _rememberedBossInvokePos = pos;
                            continue;
                        }

                        if (!path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (_skippedCauldronIds.Contains(entity.Id) || _completedCauldronIds.Contains(entity.Id))
                            continue;
                        if (entity.IsValid && IsCauldronDone(entity))
                        {
                            _completedCauldronIds.Add(entity.Id);
                            _rememberedCauldrons.Remove(entity.Id);
                            continue;
                        }

                        if (!_rememberedCauldrons.ContainsKey(entity.Id))
                        {
                            _rememberedCauldrons[entity.Id] = pos;
                            ctx.Log($"[Augury] TileRadar spotted Fate Cauldron id={entity.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedCauldrons.Count}]");
                        }
                    }
                }
            }
            catch { }

            // Long-range radar #2: ServerData.MinimapIcons (borrowed from AutoAugury/CauldronTracker):
            // Server minimap icons list AuguryEncounter Cauldrons AND AuguryBossObject well before OnlyValidEntities!
            try
            {
                var icons = gc.IngameState?.ServerData?.MinimapIcons;
                if (icons != null)
                {
                    foreach (var icon in icons)
                    {
                        if (icon == null) continue;
                        uint id = icon.EntityId;
                        if (id == 0u) continue;
                        var grid = new Vector2(icon.GridPosition.X, icon.GridPosition.Y);
                        if (grid.X <= 0f && grid.Y <= 0f) continue;

                        // Boss Altar icon on server minimap
                        bool isBossIcon = string.Equals(icon.MinimapIcon?.Id, "AuguryBossObject", StringComparison.OrdinalIgnoreCase) ||
                                          icon.MinimapIconIndex == MapIconsIndex.AuguryBossObject;
                        if (isBossIcon)
                        {
                            if (!_bossInvokeDoneThisMap && FatesInvokedThisMap == 0 &&
                                ctx.Settings.Mechanics.Augury.InvokeFatesAtBoss.Value &&
                                (seenLiveIds.Contains(id) || !IsLeftOverServerIcon(id, grid)))
                            {
                                _currentAreaIconGrids[id] = grid;
                                if (!_rememberedBossInvokePos.HasValue)
                                    ctx.Log($"[Augury] Radar spotted Boss Invoke altar via ServerMinimapIcons at ({grid.X:F0},{grid.Y:F0})");
                                _rememberedBossInvokePos = grid;
                            }
                            continue;
                        }

                        if (!IsServerCauldronIcon(icon)) continue;

                        // Guard against stale icons lingering for ~0.5s after leaving the previous map
                        if (!seenLiveIds.Contains(id) && IsLeftOverServerIcon(id, grid))
                            continue;

                        _currentAreaIconGrids[id] = grid;

                        if (_skippedCauldronIds.Contains(id) || _completedCauldronIds.Contains(id))
                            continue;

                        if (!_rememberedCauldrons.ContainsKey(id))
                        {
                            _rememberedCauldrons[id] = grid;
                            ctx.Log($"[Augury] Radar spotted Fate Cauldron id={id} via ServerMinimapIcons at ({grid.X:F0},{grid.Y:F0}) [total remembered: {_rememberedCauldrons.Count}]");
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Returns the grid position of the nearest remembered unfinished Fate Cauldron on this map,
        /// even if it is currently outside the network bubble. Prunes stale entries once we stand
        /// within 55g of the remembered spot and confirm the cauldron is gone or completed.
        /// </summary>
        public Vector2? GetNextRememberedCauldron(BotContext ctx, Vector2 playerPos)
        {
            var gc = ctx.Game;
            SyncAreaHash(gc);
            if (_rememberedCauldrons.Count == 0) return null;

            var toRemove = new List<uint>();
            uint bestId = 0;
            Vector2 bestPos = Vector2.Zero;
            float bestDist = float.MaxValue;

            foreach (var (id, pos) in _rememberedCauldrons)
            {
                if (_skippedCauldronIds.Contains(id) || _completedCauldronIds.Contains(id))
                {
                    toRemove.Add(id);
                    continue;
                }

                if (_deferredUntilById.TryGetValue(id, out var deferUntil) && DateTime.Now < deferUntil)
                    continue;

                Entity? live = null;
                var entities = gc.EntityListWrapper?.OnlyValidEntities;
                if (entities != null)
                {
                    foreach (var e in entities)
                    {
                        if (e != null && e.IsValid && e.Id == id)
                        {
                            live = e;
                            break;
                        }
                    }
                }

                if (live != null)
                {
                    if (IsCauldronDone(live))
                    {
                        _completedCauldronIds.Add(id);
                        toRemove.Add(id);
                        continue;
                    }
                }
                else if (Vector2.Distance(playerPos, pos) <= 55f)
                {
                    _completedCauldronIds.Add(id);
                    toRemove.Add(id);
                    continue;
                }

                float d = Vector2.Distance(playerPos, pos);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestId = id;
                    bestPos = pos;
                }
            }

            foreach (var id in toRemove)
                _rememberedCauldrons.Remove(id);

            return bestId != 0 ? bestPos : null;
        }

        /// <summary>
        /// Retry a failed cauldron up to MaxCauldronRetries (3) times before permanently skipping it.
        /// </summary>
        private bool RecordCauldronFailure(uint id, string reason, BotContext ctx)
        {
            if (id == 0) return true;
            int fails = _cauldronFailCounts.GetValueOrDefault(id) + 1;
            _cauldronFailCounts[id] = fails;
            if (fails >= MaxCauldronRetries)
            {
                if (_skippedCauldronIds.Add(id) && !_isBossInvocation)
                    _skippedNormalCauldronCount++;
                _rememberedCauldrons.Remove(id);
                ctx.Log($"[Augury] Permanently skipping cauldron id={id} after {fails}/{MaxCauldronRetries} failures ({reason})");
                return true;
            }
            _deferredUntilById[id] = DateTime.Now.AddSeconds(5);
            ctx.Log($"[Augury] Cauldron id={id} attempt {fails}/{MaxCauldronRetries} failed ({reason}) — will retry");
            return false;
        }

        private void SyncAreaHash(GameController gc)
        {
            var hash = gc.Area?.CurrentArea?.Hash ?? 0u;
            if (hash != 0u && hash != _trackedAreaHash)
            {
                // Preserve previous map's ServerData.MinimapIcons positions so we ignore any lingering
                // left-over icons for ~0.5s after entering the new map (AutoAugury/CauldronTracker).
                _leftAreaCauldronIcons = new Dictionary<uint, Vector2>(_currentAreaIconGrids);
                _currentAreaIconGrids.Clear();

                _trackedAreaHash = hash;
                _skippedCauldronIds.Clear();
                _completedCauldronIds.Clear();
                _rememberedCauldrons.Clear();
                _cauldronFailCounts.Clear();
                _deferredUntilById.Clear();
                _skippedNormalCauldronCount = 0;
                _lastCompletedCauldronId = 0;
                _cachedPanel = null;
                FatesChosenThisMap = 0;
                FatesInvokedThisMap = 0;
                TotalCauldronsInArea = 0;
                CollectedFatesFromCounter = 0;
                _bossInvokeDoneThisMap = false;
                _rememberedBossInvokePos = null;
                IsCrowkeeperActive = false;
                LastInvocationPlan = "";
            }
        }

        private bool NavigateToThrottled(BotContext ctx, Vector2 targetGrid)
        {
            var gc = ctx.Game;
            var currentDest = ctx.Navigation.Destination ?? Vector2.Zero;
            bool destChanged = Vector2.Distance(currentDest, targetGrid) > 15f;
            if (!ctx.Navigation.IsNavigating || destChanged ||
                (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 1500)
            {
                var navTarget = ctx.Navigation.FindNearestWalkable(gc, targetGrid, searchRadius: 18) ?? targetGrid;
                bool ok = ctx.Navigation.NavigateTo(gc, navTarget);
                _lastNavIssuedAt = DateTime.Now;
                if (!ok)
                {
                    _navFailCount++;
                    return _navFailCount < 3;
                }
                _navFailCount = 0;
            }
            return true;
        }

        private void MoveTowardCombatTarget(BotContext ctx, Vector2 targetGrid)
        {
            var gc = ctx.Game;
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
            if (pfGrid == null || Pathfinding.HasLineOfSight(pfGrid, playerGrid, targetGrid))
            {
                ctx.Navigation.MoveToward(gc, targetGrid);
            }
            else if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 800)
            {
                ctx.Navigation.NavigateTo(gc, targetGrid);
                _lastNavIssuedAt = DateTime.Now;
            }
        }

        private void DumpPanelDiagnostics(BotContext ctx, GameController gc)
        {
            try
            {
                var panel = FindFatesPanel(gc);
                if (panel == null) return;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[Augury][DIAG] Panel vis={panel.IsVisible} cc={panel.ChildCount} title='{GetPanelTitle(panel)}'");
                int count = 0;
                void Dump(Element? el, string path, int depth)
                {
                    if (el == null || depth > 7 || count >= 120) return;
                    count++;
                    var r = el.GetClientRectCache;
                    var t = SafeGetText(el)?.Replace("\r", " ").Replace("\n", " ").Trim() ?? "";
                    if (t.Length > 48) t = t[..48] + "...";
                    var tex = SafeGetTextureName(el) ?? "";
                    sb.AppendLine($"  {path}: vis={el.IsVisible} act={el.IsActive} cc={el.ChildCount} rect=({r.X:F0},{r.Y:F0},{r.Width:F0}x{r.Height:F0}) text='{t}'{(tex.Length > 0 ? $" tex='{tex}'" : "")}");
                    var kids = el.Children;
                    if (kids == null) return;
                    for (int i = 0; i < kids.Count && count < 120; i++)
                        Dump(kids[i], $"{path}[{i}]", depth + 1);
                }
                Dump(panel, "panel", 0);
                ctx.Log(sb.ToString());
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════════════
        // Overlay Render (null-safe, zero allocations on idle)
        // ══════════════════════════════════════════════════════════════

        public void Render(BotContext ctx)
        {
            if (_phase == AuguryPhase.Idle) return;

            try
            {
                var g = ctx.Graphics;
                var gc = ctx.Game;
                if (g == null || gc?.Player == null || !gc.InGame) return;

                var hudX = 20f;
                var hudY = 550f;
                const float lineH = 18f;

                var titleColor = _phase switch
                {
                    AuguryPhase.ClearCoven => SharpDX.Color.OrangeRed,
                    AuguryPhase.ChooseFate or AuguryPhase.InvokeFates => SharpDX.Color.Gold,
                    AuguryPhase.Complete => SharpDX.Color.LimeGreen,
                    AuguryPhase.Abandoned => SharpDX.Color.Gray,
                    AuguryPhase.Failed => SharpDX.Color.Red,
                    _ => SharpDX.Color.Cyan,
                };

                g.DrawText("=== AUGURY (3.30) ===", new Vector2(hudX, hudY), titleColor);
                hudY += lineH;
                g.DrawText($"Phase: {_phase}", new Vector2(hudX, hudY), titleColor);
                hudY += lineH;

                if (!string.IsNullOrEmpty(Status))
                {
                    g.DrawText(Status, new Vector2(hudX, hudY), SharpDX.Color.White);
                    hudY += lineH;
                }

                if (!string.IsNullOrEmpty(LastChosenFate))
                {
                    g.DrawText($"Last Fate: {LastChosenFate}", new Vector2(hudX, hudY), SharpDX.Color.Gold);
                }

                if (_cauldron != null && _cauldron.IsValid)
                {
                    var cam = gc.IngameState?.Camera;
                    if (cam != null)
                    {
                        var worldPos = _cauldron.PosNum;
                        var screenPos = cam.WorldToScreen(worldPos);
                        if (screenPos.X > -200f && screenPos.X < 3840f && screenPos.Y > -200f && screenPos.Y < 2160f)
                        {
                            g.DrawCircleInWorld(worldPos, 35f, titleColor, 3f);
                            g.DrawText("CAULDRON", screenPos + new Vector2(-32f, -28f), titleColor);
                        }
                    }
                }
            }
            catch
            {
                // Never crash overlay render
            }
        }

        private static string? FindFirstCardTitleText(Element? root, int maxDepth)
        {
            if (root == null || maxDepth < 0 || !root.IsVisible) return null;
            var txt = SafeGetText(root)?.Trim();
            if (!string.IsNullOrWhiteSpace(txt) && txt.Length >= 3 && txt.Length <= 48 &&
                !txt.Equals(ChoosingTitle, StringComparison.OrdinalIgnoreCase) &&
                !txt.Equals(InvokingTitle, StringComparison.OrdinalIgnoreCase) &&
                !int.TryParse(txt, out _))
            {
                return txt;
            }
            var children = root.Children;
            if (children == null) return null;
            for (int i = 0; i < children.Count; i++)
            {
                var found = FindFirstCardTitleText(children[i], maxDepth - 1);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
            return null;
        }

        private void ClosePanelIfOpen(GameController gc, BotSettings.AuguryMechanicSettings? settings = null)
        {
            try
            {
                var panel = ReadPanel(gc, settings);
                if (panel.Visible)
                {
                    if (IsRectValid(panel.CloseRect) && BotInput.CanAct)
                        ClickRect(gc, panel.CloseRect);
                    else
                        BotInput.PressKey(System.Windows.Forms.Keys.Escape);
                }
            }
            catch { }
        }

        private void SetPhase(AuguryPhase phase, string status)
        {
            _phase = phase;
            _phaseStartTime = DateTime.Now;
            Status = status;
        }

        private bool CanClick()
        {
            if (!BotInput.CanAct) return false;
            return (DateTime.Now - _lastClickTime).TotalMilliseconds >= ClickCooldownMs;
        }

        private static bool IsRectValid(RectangleF rect) => rect.Width > 2f && rect.Height > 2f;

        private static void ClickRect(GameController gc, RectangleF rect)
        {
            if (!IsRectValid(rect)) return;
            var windowRect = gc.Window.GetWindowRectangle();
            if (!IsRectInsideWindow(rect, windowRect)) return;
            var absPos = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
            BotInput.Click(absPos);
        }

        private static void CtrlClickRect(GameController gc, RectangleF rect)
        {
            if (!IsRectValid(rect)) return;
            var windowRect = gc.Window.GetWindowRectangle();
            if (!IsRectInsideWindow(rect, windowRect)) return;
            var absPos = new Vector2(windowRect.X + rect.Center.X, windowRect.Y + rect.Center.Y);
            BotInput.CtrlClick(absPos);
        }
    }
}
