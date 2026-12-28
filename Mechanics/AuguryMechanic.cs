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

        private const float ClickCooldownMs = 340f;
        private const float PhaseTimeoutSeconds = 30f;
        private DateTime _lastTickAt = DateTime.MinValue;
        private const float PanelConfirmDelayMs = 340f;
        private const int MaxClickAttempts = 10;

        // ── Phase state ──
        private AuguryPhase _phase = AuguryPhase.Idle;
        private DateTime _phaseStartTime = DateTime.Now;
        private DateTime _encounterStartTime = DateTime.Now;
        private DateTime _lastClickTime = DateTime.MinValue;
        private DateTime _lastCombatTime = DateTime.MinValue;
        private int _clickAttempts;
        private int _navReturnCount;
        private const double MaxCombatExtensionSeconds = 45.0;
        private const double MaxEncounterSeconds = 75.0;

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
        private readonly List<Vector2> _completedCauldronPositions = new();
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
        private int _invokeLastOfferedCount = -1;
        private int _invokeSlotRetries;
        private int _cauldronReselectCount;
        private bool _bossInvokeDoneThisMap;
        private bool _bossInvokeAltarConfirmedAbsent;
        private Vector2? _rememberedBossInvokePos;
        private bool _dumpedPanelDiag;
        private DateTime _lastNavIssuedAt = DateTime.MinValue;
        private DateTime _lastCloserCauldronScan = DateTime.MinValue;
        private uint _navProgressCauldronId;
        private float _navProgressBestDist = float.MaxValue;
        private DateTime _navProgressAt = DateTime.MinValue;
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
            if (Vector2.Distance(playerPos, pos) <= 24f)
            {
                bool liveFound = false;
                bool liveAlreadyDone = false;
                var entities = gc.EntityListWrapper?.OnlyValidEntities;
                if (entities != null)
                {
                    foreach (var e in entities)
                    {
                        if (e == null || !e.IsValid || string.IsNullOrEmpty(e.Path)) continue;
                        if (e.Path.Contains("AuguryBossObject", StringComparison.OrdinalIgnoreCase))
                        {
                            if (IsCauldronDone(e) || _skippedCauldronIds.Contains(e.Id))
                            {
                                liveAlreadyDone = true;
                                continue;
                            }
                            if (e.IsTargetable)
                            {
                                liveFound = true;
                                _rememberedBossInvokePos = new Vector2(e.GridPosNum.X, e.GridPosNum.Y);
                                break;
                            }
                        }
                    }
                }
                if (!liveFound)
                {
                    // Clear the remembered nav coordinate and block TileRadar / MinimapIcons from
                    // endlessly re-adding the same static phantom coordinate (e.g. already-awake boss).
                    // Only mark _bossInvokeDoneThisMap when IsCauldronDone() was explicitly true.
                    _rememberedBossInvokePos = null;
                    if (liveAlreadyDone)
                        _bossInvokeDoneThisMap = true;
                    else
                        _bossInvokeAltarConfirmedAbsent = true;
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
        public bool IsWalkingToCauldron => _phase == AuguryPhase.NavigateToCauldron && !_isBossInvocation;
        public bool IsPanelOpenPhase => _phase is AuguryPhase.ChooseFate
            or AuguryPhase.InvokeFates
            or AuguryPhase.ConfirmPanel
            or AuguryPhase.ClosingPanel
            or AuguryPhase.WaitForPanel;
        public float CurrentTargetDistance(Vector2 playerPos) =>
            _phase == AuguryPhase.NavigateToCauldron ? Vector2.Distance(playerPos, _cauldronGridPos) : 0f;
        public void RememberCurrentCauldron()
        {
            if (!_isBossInvocation && _cauldronId != 0 &&
                !_completedCauldronIds.Contains(_cauldronId) && !_skippedCauldronIds.Contains(_cauldronId))
            {
                _rememberedCauldrons[_cauldronId] = _cauldronGridPos;
            }
        }
        public void TouchPhaseTimer()
        {
            // Never let cooperative Combat/Loot/Shrine yields keep NavigateToCauldron alive forever.
            if (_phase == AuguryPhase.NavigateToCauldron && (DateTime.Now - _encounterStartTime).TotalSeconds >= 20.0)
                return;
            if (!_isBossInvocation && (DateTime.Now - _encounterStartTime).TotalSeconds >= 35.0)
                return;
            _phaseStartTime = DateTime.Now;
        }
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

                bool skipCauldronsOnly = string.Equals(ctx.Settings.Mechanics.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase);

                foreach (var entity in entities)
                {
                    if (entity == null || !entity.IsValid) continue;
                    if (entity.Id == 0 || _skippedCauldronIds.Contains(entity.Id)) continue;
                    if (entity.Id == _lastCompletedCauldronId && (DateTime.Now - _lastCompletedAt).TotalSeconds < 2.5)
                        continue;
                    if (_deferredUntilById.TryGetValue(entity.Id, out var deferUntil) && DateTime.Now < deferUntil)
                    {
                        // Failure retries MUST honor the full cooldown unconditionally (prevents 0ms re-entry
                        // loops after NavigateToCauldron timeout); combat-only defers can resume once clear.
                        if (_cauldronFailCounts.ContainsKey(entity.Id) ||
                            ctx.Combat.NearbyMonsterCount > 0 ||
                            ctx.Combat.HpPercent < 0.70f)
                            continue;
                    }
                    var path = entity.Path;
                    if (string.IsNullOrEmpty(path)) continue;

                    bool isMainCauldron = path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase);
                    if (skipCauldronsOnly && isMainCauldron) continue;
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
                        _bossInvokeAltarConfirmedAbsent = false;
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
                    // Only hijack immediate movement for non-boss Cauldrons within 85g so nearby
                    // Shrines/Strongboxes/Altars are grabbed in smooth forward order without
                    // 500g cross-map backtracking (far Cauldrons remain remembered above!).
                    float maxDetectDist = isBossInvokeObject ? Pathfinding.NetworkBubbleRadius : 85f;
                    if (dist > maxDetectDist) continue;

                    // Prioritize boss invocation & ready/targetable cauldrons first, otherwise nearest
                    // Cap ready bonus to -30g (not 0.5x) so a 180g cauldron never beats a 65g cauldron right ahead!
                    bool ready = entity.IsTargetable || isOwed || isInvokeLabeled;
                    float effectiveDist = isBossInvokeObject ? dist * 0.25f : (ready ? MathF.Max(0f, dist - 30f) : dist);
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
                _navReturnCount = 0;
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

                // If the player teleported to another terrain blob (e.g., exited Boss Arena back to main map),
                // abort cleanly instead of stalling 16s in ClickCauldron/WaitForPanel trying to reach a 1900g-away altar.
                if (_cauldronGridPos != Vector2.Zero &&
                    _phase is AuguryPhase.NavigateToCauldron or AuguryPhase.ClearCoven or AuguryPhase.ClickCauldron or AuguryPhase.WaitForPanel)
                {
                    var pGridNow = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                    float distToAnchor = Vector2.Distance(pGridNow, _cauldronGridPos);
                    if (distToAnchor > 450f)
                    {
                        ctx.Log($"[Augury] Aborting {_phase} — player moved to another terrain blob ({distToAnchor:F0}g from anchor)");
                        SetPhase(AuguryPhase.Abandoned, "Left cauldron terrain blob");
                        return MechanicResult.Abandoned;
                    }
                }

                // Pause phase timeout clock while WaveTick suspends Augury for Combat/Dodge/Shrine/Loot,
                // but cap NavigateToCauldron wall-clock duration at 20s so pauses can never extend it indefinitely.
                var tickNow = DateTime.Now;
                if (_phase == AuguryPhase.NavigateToCauldron && _lastTickAt != DateTime.MinValue)
                {
                    var gap = tickNow - _lastTickAt;
                    if (gap.TotalSeconds > 1.5 && gap.TotalSeconds < 120.0 && (tickNow - _encounterStartTime).TotalSeconds < 20.0)
                        _phaseStartTime = _phaseStartTime.Add(gap);
                }
                _lastTickAt = tickNow;

                // Global per-phase AND overall encounter timeout protection
                // (prevents infinite ping-pong between NavigateToCauldron and ClickCauldron!)
                if (_phase != AuguryPhase.Idle && _phase != AuguryPhase.ClosingPanel && !IsComplete)
                {
                    float phaseLimit = _phase is AuguryPhase.ClickCauldron or AuguryPhase.ChooseFate or AuguryPhase.ConfirmPanel
                        ? 16f
                        : _phase == AuguryPhase.NavigateToCauldron ? 20f : PhaseTimeoutSeconds;
                    double overallLimit = _isBossInvocation ? 90.0 : 35.0;
                    bool phaseTimedOut = (DateTime.Now - _phaseStartTime).TotalSeconds > phaseLimit;
                    bool encounterTimedOut = (DateTime.Now - _encounterStartTime).TotalSeconds > overallLimit;
                    if (phaseTimedOut || encounterTimedOut)
                    {
                        ctx.Log(encounterTimedOut
                            ? $"[Augury] Overall encounter timed out after {overallLimit:F0}s (phase {_phase})"
                            : $"[Augury] Phase {_phase} timed out after {phaseLimit:F0}s");
                        if (_isBossInvocation)
                        {
                            if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                            _bossInvokeDoneThisMap = true;
                        }
                        else
                        {
                            var failId = ResolveFailureCauldronId(gc);
                            if (failId != 0)
                                RecordCauldronFailure(failId, encounterTimedOut ? "overall encounter timeout" : $"phase {_phase} timeout", ctx);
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

                // Keep life/mana/utility flasks alive while navigating the Fate selection modal panel
                if (IsPanelOpenPhase)
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build);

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
            _invokeLastOfferedCount = -1;
            _invokeSlotRetries = 0;
            _cauldronReselectCount = 0;
            _cachedPanel = null;
            AnchorGridPos = null;
            Status = "";
            _clickAttempts = 0;
            _navReturnCount = 0;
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
            bool isRanged = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
            bool closeMobBeforeCombat = ctx.Combat.NearestMonsterPos.HasValue &&
                Vector2.Distance(playerGrid, ctx.Combat.NearestMonsterPos.Value) <= 52f;
            ctx.Navigation.ReserveInstantBlinkForCombat = isRanged;
            ctx.Navigation.SuppressDashForSpeed = isRanged && (ctx.Combat.InCombat || closeMobBeforeCombat);

            // Dynamic retargeting en route: only switch while still far (>60g) and at most every 3s
            // so we NEVER ping-pong back and forth between two nearby Cauldrons!
            if (!_isBossInvocation && dist > 60f && (DateTime.Now - _lastCloserCauldronScan).TotalMilliseconds >= 3000)
            {
                _lastCloserCauldronScan = DateTime.Now;
                var entities = gc.EntityListWrapper?.OnlyValidEntities;
                if (entities != null)
                {
                    Entity? closer = null;
                    float closerDist = dist;
                    foreach (var e in entities)
                    {
                        if (e == null || !e.IsValid || e.Id == 0 || e.Id == _cauldronId) continue;
                        if (_skippedCauldronIds.Contains(e.Id) || _completedCauldronIds.Contains(e.Id)) continue;
                        if (string.IsNullOrEmpty(e.Path) || !e.Path.Contains("AuguryCardObject", StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsCauldronDone(e)) continue;
                        float dOther = Vector2.Distance(playerGrid, e.GridPosNum);
                        if ((dOther <= 68f && dOther < dist - 14f) || dOther < dist - 28f)
                        {
                            if (dOther < closerDist)
                            {
                                closerDist = dOther;
                                closer = e;
                            }
                        }
                    }
                    if (closer != null)
                    {
                        if (_cauldronId != 0 && !_completedCauldronIds.Contains(_cauldronId) && !_skippedCauldronIds.Contains(_cauldronId))
                            _rememberedCauldrons[_cauldronId] = _cauldronGridPos;
                        ctx.Log($"[Augury] Switching en route to closer Cauldron id={closer.Id} ({closerDist:F0}g vs {dist:F0}g for id={_cauldronId})");
                        _cauldron = closer;
                        _cauldronId = closer.Id;
                        _cauldronGridPos = closer.GridPosNum;
                        AnchorGridPos = _cauldronGridPos;
                        dist = closerDist;
                        _phaseStartTime = DateTime.Now;
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                    }
                }
            }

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

            // Check LIVE hostiles & LIVE HP directly (never stale ctx.Combat, which only updates when Combat.Tick runs!).
            // If Cauldron is already unlocked and no live hostile is within 38g and HP >= 78%, skip Combat.Tick so R
            // channel doesn't lock BotInput.CanAct while clicking; otherwise immediately refresh & fight!
            float liveMobDist = ComputeLiveThreatNearPlayer(gc, playerGrid, out float liveHpPct);
            bool cauldronAlreadyReady = _cauldron != null && _cauldron.IsValid && IsCauldronReadyToClick(gc, _cauldron);
            if (cauldronAlreadyReady && liveMobDist > 38f && liveHpPct >= 0.78f)
            {
                ctx.Combat.ForceReleaseChannel();
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build);
                ctx.Navigation.ReserveInstantBlinkForCombat = isRanged;
                ctx.Navigation.SuppressDashForSpeed = isRanged && liveMobDist <= 52f;
                if (dist <= 36f)
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    BotInput.StopMovement();
                    SetPhase(AuguryPhase.ClickCauldron, "Cauldron ready in range — clicking immediately");
                    return MechanicResult.InProgress;
                }
            }
            else
            {
                if (liveMobDist <= 42f && !ctx.Combat.InCombat)
                    ctx.Combat.InvalidateThreatScan();
                // Fight monsters along the way while ALWAYS keeping LeashAnchor on the Cauldron so
                // Ranged never kites backwards away from the Cauldron until the nav watchdog abandons it!
                ctx.Combat.SuppressTargetedSkills = false;
                ctx.Combat.SuppressPositioning = false;
                var navPrevAnchor = ctx.Combat.Profile.LeashAnchor;
                var navPrevRadius = ctx.Combat.Profile.LeashRadius;
                ctx.Combat.Profile.LeashAnchor = _cauldronGridPos;
                ctx.Combat.Profile.LeashRadius = Math.Max(65f, dist + 25f);
                try { ctx.Combat.Tick(ctx); }
                finally
                {
                    ctx.Combat.Profile.LeashAnchor = navPrevAnchor;
                    ctx.Combat.Profile.LeashRadius = navPrevRadius;
                }
                float nearestMobNow = Math.Min(liveMobDist, ctx.Combat.NearestMonsterPos.HasValue
                    ? Vector2.Distance(playerGrid, ctx.Combat.NearestMonsterPos.Value)
                    : float.MaxValue);
                ctx.Navigation.ReserveInstantBlinkForCombat = isRanged;
                ctx.Navigation.SuppressDashForSpeed = isRanged && (ctx.Combat.InCombat || nearestMobNow <= 52f);

                bool closeMobGuard = nearestMobNow <= (isRanged ? 36f : 30f);
                bool shouldFightOnApproach =
                    (ctx.Combat.InCombat || ctx.Combat.NearbyMonsterCount > 0 || closeMobGuard) &&
                    (!cauldronAlreadyReady || nearestMobNow <= 32f || ctx.Combat.HpPercent < 0.72f);
                if (shouldFightOnApproach)
                {
                    // Fighting/dodging along the way is NOT navigation stall — keep resetting the nav progress timer
                    // so a 15-20s Rare fight doesn't instantly abandon the Cauldron on the first tick after combat!
                    _navProgressAt = DateTime.Now;
                    if ((DateTime.Now - _encounterStartTime).TotalSeconds < MaxCombatExtensionSeconds)
                        _phaseStartTime = DateTime.Now;
                    if (isRanged)
                    {
                        float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.1f);
                        var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                        float targetDistFromPlayer = Vector2.Distance(playerGrid, target);
                        float targetDistToCauldron = Vector2.Distance(target, _cauldronGridPos);
                        bool canShoot = ctx.Combat.BestTarget != null && ctx.Combat.BestTargetHasLOS && targetDistFromPlayer <= maxShootRange;
                        bool pullsAwayFromCauldron = targetDistToCauldron > dist + 35f && nearestMobNow > 24f;
                        if (ctx.Combat.WantsToMove)
                        {
                            if (!ctx.Combat.BestTargetHasLOS && ctx.Combat.MoveTargetGrid != Vector2.Zero)
                            {
                                MoveTowardCombatTarget(ctx, ctx.Combat.MoveTargetGrid);
                            }
                            else if (ctx.Navigation.IsNavigating)
                            {
                                ctx.Navigation.ClearPath();
                            }
                        }
                        else if (canShoot && !pullsAwayFromCauldron)
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                        }
                        else if (pullsAwayFromCauldron || nearestMobNow > 24f)
                        {
                            // Keep advancing smoothly toward the Cauldron instead of freezing or walking backward!
                            NavigateToThrottled(ctx, _cauldronGridPos);
                        }
                        else
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                        }
                    }
                    else if (ctx.Combat.IsChanneling)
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
            }

            // Emergency survival: if HP drops sharply with no killable monsters seen,
            // defer and retry later rather than permanently giving up on the first spike.
            // Never permanently blacklist a Boss Invoke altar on low HP — skipping it leaves the Map Boss frozen in stasis!
            if (ctx.Combat.HpPercent < 0.45f)
            {
                ctx.Log($"[Augury] Heavy damage ({ctx.Combat.HpPercent:P0} HP, 0 mobs) walking to {(_isBossInvocation ? "Boss Invoke" : "Cauldron")} {_cauldronId} — deferring");
                if (_cauldronId != 0)
                {
                    if (_isBossInvocation)
                        _deferredUntilById[_cauldronId] = DateTime.Now.AddSeconds(4);
                    else
                        RecordCauldronFailure(_cauldronId, "low HP on approach", ctx);
                }
                SetPhase(AuguryPhase.Abandoned, "Deferred dangerous Cauldron");
                return MechanicResult.Abandoned;
            }

            if (dist <= 34f)
            {
                // Brake IMMEDIATELY before switching phases so high-MS builds (Acceleration Shrine + Quicksilver)
                // don't coast 60-80g past the Cauldron on held Move key!
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                BotInput.StopMovement();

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

            // No-progress navigation stall detector: if out of combat and distance to a non-boss
            // Cauldron hasn't improved by >= 6g for 10s (e.g. behind cliff/partial path), defer for 12s
            // so normal exploration routes around the obstacle instead of burning 30s×2 timeouts!
            if (!_isBossInvocation && _cauldronId != 0 && dist > 34f)
            {
                if (_navProgressCauldronId != _cauldronId)
                {
                    _navProgressCauldronId = _cauldronId;
                    _navProgressBestDist = dist;
                    _navProgressAt = DateTime.Now;
                }
                else if (dist < _navProgressBestDist - 6f)
                {
                    _navProgressBestDist = dist;
                    _navProgressAt = DateTime.Now;
                }
                else if ((DateTime.Now - _navProgressAt).TotalSeconds >= 14.0)
                {
                    ctx.Log($"[Augury] Cauldron {_cauldronId} nav stalled for 14s at dist={dist:F0}g — deferring");
                    RecordCauldronFailure(_cauldronId, "nav stalled", ctx);
                    _navProgressCauldronId = 0;
                    SetPhase(AuguryPhase.Abandoned, "Cauldron nav stalled — deferring");
                    return MechanicResult.Abandoned;
                }
            }

            if (!NavigateToThrottled(ctx, _cauldronGridPos))
            {
                ctx.Log($"[Augury] Cauldron {_cauldronId} path failed — recording retry");
                if (_cauldronId != 0) RecordCauldronFailure(_cauldronId, "unreachable", ctx);
                _navProgressCauldronId = 0;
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
            ctx.Combat.SuppressPositioning = false;
            bool isRangedClear = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
            ctx.Navigation.SuppressDashForSpeed = isRangedClear;
            var clearPrevAnchor = ctx.Combat.Profile.LeashAnchor;
            var clearPrevRadius = ctx.Combat.Profile.LeashRadius;
            // Never pin Ranged builds to a tight 65g Cauldron leash while 20-35 coven monsters rush them!
            if (isRangedClear)
            {
                ctx.Combat.Profile.LeashAnchor = null;
                ctx.Combat.Profile.LeashRadius = 0f;
            }
            else
            {
                ctx.Combat.Profile.LeashAnchor = _cauldronGridPos;
                ctx.Combat.Profile.LeashRadius = 65f;
            }
            try { ctx.Combat.Tick(ctx); }
            finally
            {
                ctx.Combat.Profile.LeashAnchor = clearPrevAnchor;
                ctx.Combat.Profile.LeashRadius = clearPrevRadius;
            }
            if (ctx.Combat.InCombat || ctx.Combat.NearbyMonsterCount > 0)
            {
                _lastCombatTime = DateTime.Now;
                if ((DateTime.Now - _encounterStartTime).TotalSeconds < MaxCombatExtensionSeconds)
                    _phaseStartTime = DateTime.Now; // Bounded combat extension — never infinite
                if (isRangedClear)
                {
                    var pGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                    float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.1f);
                    var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                    float targetDist = Vector2.Distance(pGrid, target);
                    bool canShoot = ctx.Combat.BestTarget != null && ctx.Combat.BestTargetHasLOS && targetDist <= maxShootRange;
                    if (ctx.Combat.WantsToMove)
                    {
                        if (!ctx.Combat.BestTargetHasLOS && ctx.Combat.MoveTargetGrid != Vector2.Zero)
                        {
                            MoveTowardCombatTarget(ctx, ctx.Combat.MoveTargetGrid);
                        }
                        else if (ctx.Navigation.IsNavigating)
                        {
                            ctx.Navigation.ClearPath();
                        }
                    }
                    else if (canShoot)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                    }
                    else
                    {
                        // Only hold ground if a Coven monster is dangerously close (<= 24g);
                        // if blocked by terrain/dunes at 25-54g, flank toward target so we never stall!
                        float nearestMobDistNow = ctx.Combat.NearestMonsterPos.HasValue
                            ? Vector2.Distance(pGrid, ctx.Combat.NearestMonsterPos.Value)
                            : float.MaxValue;
                        if (nearestMobDistNow <= 24f)
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                        }
                        else
                        {
                            MoveTowardCombatTarget(ctx, target);
                        }
                    }
                }
                else if (ctx.Combat.IsChanneling)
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
                var clickPlayerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                float liveMobDistForClick = ComputeLiveThreatNearPlayer(gc, clickPlayerGrid, out float liveHpClick);
                bool closeStraggler = liveMobDistForClick <= 38f || liveHpClick < 0.78f;
                if (!closeStraggler)
                {
                    // Unlocked Cauldron & no live close threat (>38g): skip Combat.Tick so R channel never
                    // locks BotInput.CanAct while moving closer or clicking the Cauldron!
                    ctx.Combat.ForceReleaseChannel();
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build);
                }
                else
                {
                    if (!ctx.Combat.InCombat)
                        ctx.Combat.InvalidateThreatScan();
                    ctx.Combat.SuppressTargetedSkills = false;
                    ctx.Combat.SuppressPositioning = false;
                    bool isRangedClick = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
                    ctx.Navigation.SuppressDashForSpeed = isRangedClick;
                    var prevAnchor = ctx.Combat.Profile.LeashAnchor;
                    var prevRadius = ctx.Combat.Profile.LeashRadius;
                    if (isRangedClick)
                    {
                        ctx.Combat.Profile.LeashAnchor = null;
                        ctx.Combat.Profile.LeashRadius = 0f;
                    }
                    else
                    {
                        ctx.Combat.Profile.LeashAnchor = _cauldronGridPos;
                        ctx.Combat.Profile.LeashRadius = 55f;
                    }
                    try { ctx.Combat.Tick(ctx); }
                    finally
                    {
                        ctx.Combat.Profile.LeashAnchor = prevAnchor;
                        ctx.Combat.Profile.LeashRadius = prevRadius;
                    }
                    float nearestMobForClick = Math.Min(liveMobDistForClick, ctx.Combat.NearestMonsterPos.HasValue
                        ? Vector2.Distance(clickPlayerGrid, ctx.Combat.NearestMonsterPos.Value)
                        : float.MaxValue);
                    float clickThreatDist = isRangedClick ? 55f : 38f;
                    bool stragglerThreatensClick =
                        (ctx.Combat.InCombat || ctx.Combat.NearbyMonsterCount > 0 || liveMobDistForClick <= clickThreatDist) &&
                        (nearestMobForClick <= clickThreatDist || liveHpClick < 0.78f);
                    if (stragglerThreatensClick)
                    {
                        if ((DateTime.Now - _encounterStartTime).TotalSeconds < MaxCombatExtensionSeconds)
                            _phaseStartTime = DateTime.Now;
                        if (isRangedClick)
                        {
                            var pGrid = clickPlayerGrid;
                            float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.1f);
                            var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                            float targetDist = Vector2.Distance(pGrid, target);
                            bool canShoot = ctx.Combat.BestTarget != null && ctx.Combat.BestTargetHasLOS && targetDist <= maxShootRange;
                            if (ctx.Combat.WantsToMove)
                            {
                                if (!ctx.Combat.BestTargetHasLOS && ctx.Combat.MoveTargetGrid != Vector2.Zero)
                                {
                                    MoveTowardCombatTarget(ctx, ctx.Combat.MoveTargetGrid);
                                }
                                else if (ctx.Navigation.IsNavigating)
                                {
                                    ctx.Navigation.ClearPath();
                                }
                            }
                            else if (canShoot)
                            {
                                if (ctx.Navigation.IsNavigating)
                                    ctx.Navigation.Stop(gc);
                            }
                            else if (nearestMobForClick <= 22f)
                            {
                                if (ctx.Navigation.IsNavigating)
                                    ctx.Navigation.Stop(gc);
                            }
                            else
                            {
                                MoveTowardCombatTarget(ctx, target);
                            }
                        }
                        else if (!ctx.Combat.IsChanneling)
                        {
                            var pGrid = clickPlayerGrid;
                            var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;
                            if (Vector2.Distance(pGrid, target) > 22f)
                                MoveTowardCombatTarget(ctx, target);
                        }
                        Status = $"[Click+Combat] Clearing close stragglers ({nearestMobForClick:F0}g)";
                        return MechanicResult.InProgress;
                    }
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
            if (dist > 75f && !_isBossInvocation && _navReturnCount < 2)
            {
                // Ranged kiting carried us far from the Cauldron — return to NavigateToCauldron (capped at 2x
                // so high-MS overshoots can NEVER ping-pong endlessly!)
                _navReturnCount++;
                _cauldronGridPos = _cauldron.GridPosNum;
                SetPhase(AuguryPhase.NavigateToCauldron, $"Returning to Cauldron ({dist:F0}g)");
                return MechanicResult.InProgress;
            }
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

            int maxClicks = Math.Min(MaxClickAttempts, 5);
            if (_clickAttempts >= maxClicks)
            {
                ctx.Log($"[Augury] Failed to open Cauldron {_cauldronId} after {_clickAttempts} clicks");
                if (_cauldronId != 0) _skippedCauldronIds.Add(_cauldronId);
                SetPhase(AuguryPhase.Failed, "Too many click attempts on Cauldron");
                return MechanicResult.Failed;
            }

            // Prefer clicking the ground label ("Select a Fate" / "Invoke Fates") if visible, else entity world pos.
            // Escalate to real hover+hold click from attempt #2 so PoE 3.30 registers the altar/cauldron reliably.
            var labelEl = FindCauldronLabel(gc, _cauldronId);
            if (labelEl != null && labelEl.IsVisible)
            {
                if (_clickAttempts >= 1)
                {
                    var wrC = gc.Window.GetWindowRectangle();
                    var cr = labelEl.GetClientRectCache;
                    BotInput.ClickRealHold(new Vector2(wrC.X + cr.Center.X, wrC.Y + cr.Center.Y), hoverMs: 100, holdMs: 70);
                }
                else
                {
                    ClickRect(gc, labelEl.GetClientRectCache);
                }
            }
            else if (!_cauldron.IsTargetable)
            {
                Status = _isBossInvocation ? "[BossInvoke] Waiting for targetable altar..." : "Waiting for targetable Cauldron...";
                return MechanicResult.InProgress;
            }
            else if (_clickAttempts >= 1 && BotInput.GetEntityScreenBounds(gc, _cauldron, out var cs, out _, out _))
            {
                var wrC = gc.Window.GetWindowRectangle();
                BotInput.ClickRealHold(new Vector2(wrC.X + cs.X, wrC.Y + cs.Y), hoverMs: 100, holdMs: 70);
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

            // Allow 350ms for PoE 3.30's Fate panel open animation to settle so the very first Ctrl+Click
            // lands cleanly instead of triggering reselect/confirm retries.
            if ((DateTime.Now - _phaseStartTime).TotalMilliseconds < 350)
                return MechanicResult.InProgress;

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
            _cauldronReselectCount = 0;

            // Ensure no attack/channel key is held when interacting with the Fate panel
            ctx.Combat.ForceReleaseChannel();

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
            var rewardTag = bestCard.Rewards.Count > 0
                ? string.Join("+", bestCard.Rewards.Select(r => $"{(r.CopiesNeeded > 1 ? $"[{r.CopiesNeeded}x]" : "")}{ShortRewardLabel(r.Text)}({r.BaseWeight})"))
                : "none";
            ctx.Log($"[Augury] Ctrl-selected Fate '{bestCard.Name}' [{rewardTag}] (score {bestScore:F1} from [{string.Join(", ", scoresLog)}], collection={panel.Collection.Count}{counterTag})");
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

            // Reset retry counter whenever a new card successfully landed in the top row
            if (panel.Offered.Count != _invokeLastOfferedCount)
            {
                _invokeLastOfferedCount = panel.Offered.Count;
                _invokeSlotRetries = 0;
            }

            // Stop slotting when top row is full, no unplaced cards left, or slotting stuck after retries.
            // CRITICAL (PoE 3.30 Covens of Umbra): The Map Boss stays trapped in STASIS (invulnerable)
            // until the Invoke/Confirm button is clicked — EVEN WITH 0 FATES! Always click ConfirmRect
            // whenever visible so the boss wakes up instead of staying invulnerable forever.
            if (panel.Offered.Count >= maxSlots || unplaced.Count == 0 || _invokeSlotRetries >= 5)
            {
                if (_invokeSlotRetries >= 5)
                    ctx.Log($"[Augury] Slotting did not advance after {_invokeSlotRetries} attempts (offered={panel.Offered.Count}/{maxSlots}, unplaced={unplaced.Count}) — proceeding to Confirm");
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
                _invokeSlotRetries++;
                // Plain Left-Click normally moves a collection card into the next top slot;
                // if 2 plain clicks didn't advance the top row, alternate Ctrl+Click as fallback.
                if (_invokeSlotRetries >= 3 && _invokeSlotRetries % 2 == 1)
                    CtrlClickRect(gc, best.Rect);
                else
                    ClickRect(gc, best.Rect);
                _lastClickTime = DateTime.Now;
                _phaseStartTime = DateTime.Now;
                ctx.Log($"[Augury] Slotting '{best.Name}' into slot {panel.Offered.Count + 1}/{maxSlots} (try {_invokeSlotRetries}, plan: {planSummary}, totalScore={bestScore:F1})");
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
            ctx.Combat.ForceReleaseChannel();

            int maxConfirmAttempts = (_wasConfirmingInvocation || _isBossInvocation) ? MaxClickAttempts : 8;

            // For normal Cauldron Fates: if no offered card is currently Selected, NEVER spam a disabled
            // Confirm button — use direct Ctrl+Click on the target card (in PoE 3.30 Ctrl+Click on an
            // unselected card selects & confirms atomically and closes the panel).
            if (!_wasConfirmingInvocation && panel.Title == ChoosingTitle && panel.Offered.Count > 0)
            {
                var selectedCard = panel.Offered.FirstOrDefault(c => c.Selected);
                var targetCard = panel.Offered.FirstOrDefault(c =>
                    string.Equals(c.Name, LastChosenFate, StringComparison.OrdinalIgnoreCase)) ?? panel.Offered[0];

                if (selectedCard == null && _cauldronReselectCount < 3)
                {
                    if (IsRectValid(targetCard.Rect))
                    {
                        _cauldronReselectCount++;
                        CtrlClickRect(gc, targetCard.Rect);
                        _lastClickTime = DateTime.Now.AddMilliseconds(100);
                        ctx.Log($"[Augury] No Fate selected — Ctrl+Clicking '{targetCard.Name}' (try {_cauldronReselectCount}/3)");
                        Status = $"Ctrl-selecting Fate '{targetCard.Name}'...";
                        return MechanicResult.InProgress;
                    }
                }
                else if (selectedCard != null && _clickAttempts == 2 && _cauldronReselectCount < 3)
                {
                    // Confirm button failed twice while a card is Selected — plain left-click to unselect it
                    // so the next tick's atomic Ctrl+Click selects & confirms without needing ConfirmRect!
                    if (IsRectValid(selectedCard.Rect))
                    {
                        _clickAttempts++;
                        ClickRect(gc, selectedCard.Rect);
                        _lastClickTime = DateTime.Now;
                        ctx.Log($"[Augury] Confirm did not close panel after 2 clicks (ConfirmRect={panel.ConfirmRect.X:F0},{panel.ConfirmRect.Y:F0},{panel.ConfirmRect.Width:F0}x{panel.ConfirmRect.Height:F0}) — unselecting '{selectedCard.Name}' for Ctrl+Click");
                        Status = $"Resetting Fate selection '{selectedCard.Name}'...";
                        return MechanicResult.InProgress;
                    }
                }
            }

            // Click Confirm button if visible & valid inside window
            if (IsRectValid(panel.ConfirmRect))
            {
                ClickRect(gc, panel.ConfirmRect);
                _lastClickTime = DateTime.Now;
                _clickAttempts++;
                Status = $"Confirming Fate ({LastChosenFate})... ({_clickAttempts}/{maxConfirmAttempts})";

                if (_clickAttempts == 2 && !_dumpedPanelDiag)
                {
                    _dumpedPanelDiag = true;
                    DumpPanelDiagnostics(ctx, gc);
                }

                // Guard against stuck confirm button
                if (_clickAttempts >= maxConfirmAttempts)
                {
                    if (_wasConfirmingInvocation || _isBossInvocation) _bossInvokeDoneThisMap = true;
                    else
                    {
                        var failId = ResolveFailureCauldronId(gc);
                        if (failId != 0) RecordCauldronFailure(failId, "confirm button did not close panel", ctx);
                    }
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
                if (_clickAttempts >= maxConfirmAttempts)
                {
                    ctx.Log($"[Augury] Confirm button unavailable after {_clickAttempts} attempts — closing panel cleanly");
                    if (_wasConfirmingInvocation || _isBossInvocation) _bossInvokeDoneThisMap = true;
                    else
                    {
                        var failId = ResolveFailureCauldronId(gc);
                        if (failId != 0) RecordCauldronFailure(failId, "confirm button missing", ctx);
                    }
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
                // Alternate X button and Space (CloseAllUI) — NEVER press Escape here!
                // In PoE 3.30, pressing Escape right after X closes the panel opens the ESC Pause Menu
                // and freezes the entire game instance until AFK disconnect.
                if (_clickAttempts % 2 == 0 && IsRectValid(panel.CloseRect))
                    ClickRect(gc, panel.CloseRect);
                else
                    BotInput.PressKey(System.Windows.Forms.Keys.Space);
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

            // Count how many composite/combo reward icons of each normalized type we already hold across ALL cards
            var existingComboCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in collection)
            {
                foreach (var r in c.Rewards)
                {
                    if (r.CopiesNeeded <= 1) continue;
                    var key = NormalizeRewardKey(r.Text);
                    if (!string.IsNullOrEmpty(key))
                        existingComboCounts[key] = existingComboCounts.GetValueOrDefault(key) + 1;
                }
            }

            double singleSum = 0;
            double pairSum = 0;
            double tripleSum = 0;
            double crossCardComboBonus = 0;
            double futureScale = offersLeft > 0 ? Math.Min(1.0, offersLeft * 0.32) : 0.0;

            foreach (var r in card.Rewards)
            {
                if (r.CopiesNeeded >= 3)
                {
                    tripleSum += r.BaseWeight;
                    var key = NormalizeRewardKey(r.Text);
                    int held = string.IsNullOrEmpty(key) ? 0 : existingComboCounts.GetValueOrDefault(key);
                    if (held >= 2)
                        crossCardComboBonus += r.BaseWeight * 2.4; // Completes a 3-piece composite reward across cards!
                    else if (held == 1 && offersLeft > 0)
                        crossCardComboBonus += r.BaseWeight * (0.95 * futureScale);
                }
                else if (r.CopiesNeeded == 2)
                {
                    pairSum += r.BaseWeight;
                    var key = NormalizeRewardKey(r.Text);
                    int held = string.IsNullOrEmpty(key) ? 0 : existingComboCounts.GetValueOrDefault(key);
                    if (held >= 1)
                        crossCardComboBonus += r.BaseWeight * 1.85; // Completes a 2-piece composite reward across cards!
                }
                else
                {
                    singleSum += r.BaseWeight;
                }
            }

            double fateBonus = GetFateNameModifier(card.Name, settings);

            if (!settings.PreferPairsAndTriples.Value)
                return singleSum + crossCardComboBonus + pairSum * 0.25 + tripleSum * 0.10 + fateBonus;

            // If we already hold 1 or 2 copies of this Fate, estimate the marginal gain from
            // duplicate tripling (1st copy's rewards are tripled AND count as 3x pips toward its own
            // 2-copy and 3-copy composite icons!).
            double bestExistingEmpowered = 0;
            foreach (var c in collection)
            {
                if (!string.Equals(c.Name, card.Name, StringComparison.OrdinalIgnoreCase)) continue;
                double val = EvalCardRewardsForCopyCount(c, 3);
                if (val > bestExistingEmpowered) bestExistingEmpowered = val;
            }
            double thisEmpowered = EvalCardRewardsForCopyCount(card, 3);

            // Completing a 3-copy triple (3.30.0b Hotfix 3: 1st AND 3rd copies are tripled!)
            if (existingCopies >= 2)
                return Math.Max(thisEmpowered, bestExistingEmpowered) * 3.0 + crossCardComboBonus * 0.5 + fateBonus * 1.4 + 40.0;

            // Completing a 2-copy pair (stronger copy's rewards are tripled + 3x pips unlock both 2-copy & 3-copy combos!)
            if (existingCopies == 1)
            {
                double peakEmpowered = Math.Max(thisEmpowered, bestExistingEmpowered);
                // Only value the pair bonus proportionally to real profit (don't pair junk armor/weapon cards over Divine/Currency!)
                double pairFlat = peakEmpowered >= 45.0 ? 22.0 : (peakEmpowered >= 25.0 ? 10.0 : 0.0);
                return peakEmpowered * 2.4 + crossCardComboBonus * 0.4 + fateBonus * 1.1 + pairFlat;
            }

            // New Fate: immediate 1-copy rewards + cross-card composite completion + future pair/triple potential
            return singleSum + crossCardComboBonus + pairSum * (0.45 * futureScale) + tripleSum * (0.30 * futureScale) + fateBonus;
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
            // Track composite/combo reward pips across ALL active (non-nullified) cards in the invocation:
            // - Single card contributes 1 pip per reward icon
            // - Empowered (tripled) copy in a pair (slot 1) or triple (slots 1 & 3) contributes 3 pips per reward icon!
            // - Nullified 2nd copy contributes 0 pips.
            var comboPips = new Dictionary<string, (int Pips, int Needed, int Weight)>(StringComparer.OrdinalIgnoreCase);

            void AccumulateCard(FateCardInfo card, int multiplier)
            {
                foreach (var r in card.Rewards)
                {
                    if (r.CopiesNeeded <= 1)
                    {
                        total += r.BaseWeight * multiplier;
                        if (r.Text.Contains("Viscera", StringComparison.OrdinalIgnoreCase))
                            totalVisceraClaws += multiplier;
                    }
                    else
                    {
                        var key = NormalizeRewardKey(r.Text);
                        if (string.IsNullOrEmpty(key)) continue;
                        if (comboPips.TryGetValue(key, out var cur))
                            comboPips[key] = (cur.Pips + multiplier, Math.Min(cur.Needed, r.CopiesNeeded), Math.Max(cur.Weight, r.BaseWeight));
                        else
                            comboPips[key] = (multiplier, r.CopiesNeeded, r.BaseWeight);
                    }
                }
            }

            foreach (var (fateName, copies) in groups)
            {
                int count = copies.Count;
                double fateMod = GetFateNameModifier(fateName, settings);

                if (count == 1)
                {
                    AccumulateCard(copies[0], 1);
                    total += fateMod;
                }
                else if (count == 2)
                {
                    // PoE 3.30 duplicate rule:
                    // 1st copy gets rewards TRIPLED (x3); 2nd copy's rewards are DISCARDED (x0)!
                    AccumulateCard(copies[0], 3);
                    // Small tiebreak so weaker copy is strictly preferred in discarded slot 2
                    total -= GetCardBaseValue(copies[1]) * 0.01;
                    total += fateMod * 1.4;
                }
                else
                {
                    // PoE 3.30.0b Hotfix 3 triple rule:
                    // 1st & 3rd copies get rewards TRIPLED (x3); 2nd copy's rewards are DISCARDED (x0)!
                    AccumulateCard(copies[0], 3);
                    total -= GetCardBaseValue(copies[1]) * 0.01;
                    AccumulateCard(copies[2], 3);
                    total += fateMod * 1.8 + 25.0; // bonus for tier-3 merge
                }
            }

            // Pay out completed composite (2-pip and 3-pip) rewards (excess pips roll over into extra payouts!)
            foreach (var (key, info) in comboPips)
            {
                int completions = info.Pips / info.Needed;
                if (completions > 0)
                {
                    total += completions * info.Weight * 1.35;
                    if (key.Contains("Viscera", StringComparison.OrdinalIgnoreCase))
                        totalVisceraClaws += completions * 2;
                }
            }

            // Claw Card (Viscera) rule in PoE 3.30.0c: 1 Claw = 0.5 Viscera; 2 Claws = 1 full Viscera,
            // 4 Claws (e.g. 1 Empowered Claw x3 + 1 Claw) = 2 full Viscera!
            int guaranteedViscera = totalVisceraClaws / 2;
            if (guaranteedViscera > 0)
                total += guaranteedViscera * 55.0;

            return total;
        }

        private static string NormalizeRewardKey(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            // Prefer exact bracketed PoE Outcome Id (e.g. "[AuguryRewardCurrency2]") when available
            int lb = text.LastIndexOf('[');
            int rb = text.LastIndexOf(']');
            if (lb >= 0 && rb > lb + 1)
                return text.Substring(lb + 1, rb - lb - 1).Trim();
            return text.Trim();
        }

        private static string ShortRewardLabel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "?";
            var clean = StripAuguryBoilerplate(text);
            return clean.Length > 34 ? clean.Substring(0, 34) : clean;
        }

        private static string StripAuguryBoilerplate(string text)
        {
            var s = text.Replace("\r", " ").Replace("\n", " ").Trim();
            string[] prefixes =
            {
                "Empowered Monster will drop ",
                "Empowered Boss will drop ",
                "Empowered Monster drops ",
                "Empowered Boss drops ",
                "Empowered Monster has ",
                "Empowered Boss has ",
                "Empowered Monster ",
                "Empowered Boss ",
                "Empowered ",
            };
            foreach (var p in prefixes)
            {
                if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    s = s.Substring(p.Length).Trim();
            }
            return s;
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

            // Strip "Empowered Monster/Boss..." boilerplate FIRST so keywords like "Empower" NEVER
            // false-match every single Fate reward description as Tier S!
            var clean = StripAuguryBoilerplate(text);

            // Explicitly demote generic non-chase gear (Rare Armour/Weapon/Ring/Amulet/Belt, basic Unique Armour/Weapon/Flask)
            // unless it carries a high-tier chase tag (Gem-Modifier, League Unique, Divine, Currency, Rarity, etc.)
            bool isChaseTag = ContainsAny(clean,
                "Mirror", "Hinekora", "Fracturing", "Divine", "Reflective", "Reflecting",
                "Annulment", "Exalted", "Sacred", "Exceptional", "Awakened", "Enlighten Support", "Empower Support", "Enhance Support",
                "Gem-Modifier", "Currency", "Stacked Deck", "Divination", "Thread", "Rarity",
                "Viscera", "Scarab", "Dreadmaiden", "Sacrament", "Ordered Fate", "Corpse Rose", "Vendigo", "Doedre", "Opulent");

            if (settings != null)
            {
                if (MatchesCsvKeywords(clean, settings.RewardTierS?.Value)) return 120;
                if (MatchesCsvKeywords(clean, settings.RewardTierA?.Value)) return 75;
                if (MatchesCsvKeywords(clean, settings.RewardTierB?.Value)) return 42;
                if (MatchesCsvKeywords(clean, settings.RewardTierC?.Value)) return 6;
            }

            if (!isChaseTag && ContainsAny(clean, "Armour", "Weapon", "Helmet", "Gloves", "Boots", "Shield", "Quiver", "Flask", "Rare Item", "Fated Rare"))
                return 2;

            // Fallback built-in PoE 3.30.0d profit table (Currency, Rarity, Divination Cards, Threads, Chase Orbs)
            if (ContainsAny(clean, "Mirror", "Hinekora", "Fracturing", "Divine Orb", "DivineOrb", "ReflectiveMist", "Reflective Mist", "Reflecting Mist", "Exalted Orb"))
                return 120;
            if (ContainsAny(clean, "Opulent", "Exceptional", "Awakened", "Enlighten Support", "Empower Support", "Enhance Support", "SacredOrb", "Sacred Orb", "AnnulmentOrb", "Annulment Orb"))
                return 90;
            if (ContainsAny(clean, "Valuable Currency", "Dreadmaiden", "Sacrament", "Stacked Deck", "Divination", "Threads of Creation", "Thread", "Item Rarity", "IncreasedRarity", "Rarity"))
                return 75;
            if (ContainsAny(clean, "Currency", "Viscera", "Scarab", "Ordered Fate", "Grim Fate", "Soul Core", "Eldritch"))
                return 55;
            if (ContainsAny(clean, "Unique Jewel", "UniqueJewel", "Fragment", "Essence", "Catalyst", "Oil", "Fossil", "Rare Map", "Map"))
                return 25;
            if (ContainsAny(clean, "Gold", "Quality", "Gem", "Unique", "Rare"))
                return 5;

            return 2;
        }

        private static bool MatchesCsvKeywords(string text, string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return false;
            var terms = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var term in terms)
            {
                if (term.Length == 0) continue;
                int idx = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                while (idx >= 0)
                {
                    // Guard against substring false positives like "Empower" inside "Empowered"
                    bool leftOk = idx == 0 || !char.IsLetter(text[idx - 1]);
                    int end = idx + term.Length;
                    bool rightOk = end >= text.Length || !char.IsLetter(text[end]) ||
                                   (term.Length >= 5 && (text[end] == 's' || text[end] == 'S'));
                    if (leftOk && rightOk)
                        return true;
                    idx = text.IndexOf(term, idx + 1, StringComparison.OrdinalIgnoreCase);
                }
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

                bool isInvoking = title == InvokingTitle;
                var shapeRows = CardRowsOf(body);
                if (shapeRows.Count > 0)
                {
                    (offered, topSlots) = ReadCardsRow(shapeRows[0], winRect, settings,
                        allowUnnamedFallback: title == ChoosingTitle,
                        requireCardPresent: isInvoking);
                    (collection, _) = shapeRows.Count > 1
                        ? ReadCardsRow(shapeRows[1], winRect, settings,
                            allowUnnamedFallback: false,
                            requireCardPresent: true)
                        : (new List<FateCardInfo>(), 0);
                }
                else
                {
                    // Fallback for unexpected layouts: 3.30.0.4 indices [6,0]/[7,0], then structural scan
                    (offered, topSlots) = ReadCardsRow(ChildAt(body, 6, 0), winRect, settings,
                        allowUnnamedFallback: title == ChoosingTitle,
                        requireCardPresent: isInvoking);
                    (collection, _) = ReadCardsRow(ChildAt(body, 7, 0), winRect, settings,
                        allowUnnamedFallback: false,
                        requireCardPresent: true);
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
            bool requireCardPresent = false)
        {
            var cards = new List<FateCardInfo>();
            var yOffsets = new List<float>();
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

                // Empty collection & boss-invocation slots keep stale/garbage UI text in memory
                // (e.g. "鬰뫹ѩ"). Trust IsCardPresent == false on BOTH the collection row AND
                // the boss invocation top row so empty slots are never misread as placed Fates!
                if (requireCardPresent && isPresent == false)
                    continue;

                var content = ChildAt(cardEl, 0, 0) ?? cardEl;
                var nameEl = ChildAt(content, 4);
                string? name = (nameEl != null && nameEl.IsVisible) ? SafeGetText(nameEl)?.Trim() : null;
                if (!IsPlausibleFateName(name))
                    name = null;

                // Fallback: if PoE UI child index shifted, scan visible child texts for card title
                if (string.IsNullOrWhiteSpace(name))
                {
                    var fallbackName = FindFirstCardTitleText(cardEl, maxDepth: 6);
                    if (IsPlausibleFateName(fallbackName))
                        name = fallbackName;
                }
                if (string.IsNullOrWhiteSpace(name) && IsPlausibleFateName(typedCardId))
                    name = typedCardId;

                var rewards = typedRewards.Count > 0
                    ? typedRewards
                    : ReadCardRewards(ChildAt(content, 8, 0), settings);
                if (rewards.Count == 0)
                    rewards = ReadCardRewards(ChildAt(content, 8), settings);

                // On empty invocation/collection slots, if typed card overlay couldn't confirm presence
                // and we have neither a valid ASCII Fate name nor any rewards, treat the slot as empty!
                if (string.IsNullOrWhiteSpace(name))
                {
                    if (allowUnnamedFallback && !requireCardPresent && cardRect.Width >= 45f && cardRect.Height >= 60f)
                        name = $"Fate#{slots}";
                    else
                        continue;
                }

                // Record vertical offset for relative visual selection fallback after reading all cards.
                float yOffset = 0f;
                if (content != cardEl)
                {
                    var contentRect = content.GetClientRect();
                    if (contentRect.Height > 40f)
                        yOffset = contentRect.Y - cardRect.Y;
                }

                bool placed = !cardEl.IsActive;
                cards.Add(new FateCardInfo(name, cardRect, rewards, placed, isSelected));
                yOffsets.Add(yOffset);
            }

            // Fallback visual selection check (resolution-independent):
            // At 800x600 all cards can share a baseline negative Y offset (~-5px).
            // Only treat a card as visually selected if no card had typed IsSelected == true
            // AND exactly one card is lifted noticeably higher than the rest.
            if (cards.Count > 0 && !cards.Any(c => c.Selected))
            {
                if (cards.Count == 1)
                {
                    if (yOffsets[0] < -10f)
                        cards[0] = cards[0] with { Selected = true };
                }
                else
                {
                    float baseline = yOffsets.Max();
                    var lifted = new List<int>();
                    for (int i = 0; i < yOffsets.Count; i++)
                    {
                        if (yOffsets[i] <= baseline - 10f)
                            lifted.Add(i);
                    }
                    if (lifted.Count == 1)
                    {
                        int idx = lifted[0];
                        cards[idx] = cards[idx] with { Selected = true };
                    }
                }
            }

            return (cards, slots);
        }

        private static bool IsPlausibleFateName(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            int asciiLetters = 0;
            int weirdChars = 0;
            foreach (char ch in text)
            {
                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                    asciiLetters++;
                else if (ch > 0x7E || char.IsControl(ch))
                    weirdChars++;
            }
            // Real English Fate names (e.g. "Alchemist", "Black Frost", "Crowkeeper") have >= 3 ASCII letters
            // and zero UTF-16 garbage / CJK / control characters.
            return asciiLetters >= 3 && weirdChars == 0;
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

                // Scan ONLY visible ground labels — iterating the full off-screen ItemsOnGroundLabels
                // list causes 500-1100ms main-thread freezes in dense maps; off-screen Augury objects are
                // already tracked via Data.TileEntities & ServerData.MinimapIcons.
                ScanLabels(ui.ItemsOnGroundLabelsVisible, requireVisible: true);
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
            if (!_isBossInvocation && !_wasConfirmingInvocation && _cauldronGridPos != Vector2.Zero)
                PurgeCompletedCauldronArea(_cauldronGridPos);
        }

        private void PurgeCompletedCauldronArea(Vector2 completedPos)
        {
            if (completedPos.X <= 0f && completedPos.Y <= 0f) return;
            bool alreadyRecorded = false;
            foreach (var p in _completedCauldronPositions)
            {
                if (Vector2.Distance(p, completedPos) <= 20f) { alreadyRecorded = true; break; }
            }
            if (!alreadyRecorded)
                _completedCauldronPositions.Add(completedPos);

            // Also purge any duplicate radar IDs (e.g. ServerMinimapIcons vs TileEntities) at the same spot!
            List<uint>? dupes = null;
            foreach (var kv in _rememberedCauldrons)
            {
                if (Vector2.Distance(kv.Value, completedPos) <= 20f)
                {
                    _completedCauldronIds.Add(kv.Key);
                    (dupes ??= new()).Add(kv.Key);
                }
            }
            if (dupes != null)
                foreach (var id in dupes)
                    _rememberedCauldrons.Remove(id);
        }

        private bool IsNearCompletedCauldron(Vector2 pos)
        {
            foreach (var p in _completedCauldronPositions)
                if (Vector2.Distance(p, pos) <= 20f)
                    return true;
            return false;
        }

        private bool IsNearRememberedCauldron(Vector2 pos, uint excludeId = 0)
        {
            foreach (var kv in _rememberedCauldrons)
                if (kv.Key != excludeId && Vector2.Distance(kv.Value, pos) <= 20f)
                    return true;
            return false;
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
                        if (IsCauldronDone(entity))
                        {
                            _completedCauldronIds.Add(entity.Id);
                            PurgeCompletedCauldronArea(new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y));
                        }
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
                        if (!isOwed && (IsNearCompletedCauldron(pos) || IsNearRememberedCauldron(pos, entity.Id)))
                            continue;
                        _rememberedCauldrons[entity.Id] = pos;
                        ctx.Log($"[Augury] Remembered Fate Cauldron id={entity.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedCauldrons.Count}]");
                    }
                    else
                    {
                        _rememberedCauldrons[entity.Id] = pos;
                    }
                }
            }

            // Long-range radar #1: TileEntities (shared 2.5s snapshot cache)
            try
            {
                var tileEntities = AutoExile.Modes.WaveFarm.Tasks.PassiveRadarService.GetCachedTileEntities(gc);
                foreach (var te in tileEntities)
                {
                    var path = te.Path;
                    var pos = te.GridPosNum;

                    if (!_bossInvokeDoneThisMap && !_bossInvokeAltarConfirmedAbsent && FatesInvokedThisMap == 0 &&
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
                    if (_skippedCauldronIds.Contains(te.Id) || _completedCauldronIds.Contains(te.Id))
                        continue;
                    var entity = te.Entity;
                    if (entity != null && entity.IsValid && IsCauldronDone(entity))
                    {
                        _completedCauldronIds.Add(te.Id);
                        PurgeCompletedCauldronArea(pos);
                        _rememberedCauldrons.Remove(te.Id);
                        continue;
                    }

                    if (!_rememberedCauldrons.ContainsKey(te.Id))
                    {
                        if (IsNearCompletedCauldron(pos) || IsNearRememberedCauldron(pos, te.Id))
                            continue;
                        _rememberedCauldrons[te.Id] = pos;
                        ctx.Log($"[Augury] TileRadar spotted Fate Cauldron id={te.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedCauldrons.Count}]");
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
                            if (!_bossInvokeDoneThisMap && !_bossInvokeAltarConfirmedAbsent && FatesInvokedThisMap == 0 &&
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
                            if (IsNearCompletedCauldron(grid) || IsNearRememberedCauldron(grid, id))
                                continue;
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
                    ctx.Log($"[Augury] Pruned absent remembered Cauldron id={id} at ({pos.X:F0},{pos.Y:F0}) (dist={Vector2.Distance(playerPos, pos):F0}g)");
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
        /// Reads LIVE nearest hostile distance and LIVE player HP directly from game memory so
        /// TickNavigateToCauldron / TickClickCauldron never rely on stale ctx.Combat values
        /// when Combat.Tick was skipped on previous frames.
        /// </summary>
        private static float ComputeLiveThreatNearPlayer(GameController gc, Vector2 playerGrid, out float liveHpPct)
        {
            liveHpPct = 1f;
            var life = gc?.Player?.GetComponent<Life>();
            if (life != null && life.MaxHP > 0)
            {
                float hp = life.HPPercentage;
                float es = life.MaxES > 0 ? life.ESPercentage : 0f;
                liveHpPct = life.MaxES > life.MaxHP * 0.5f ? Math.Max(hp, es) : hp;
            }

            float nearest = float.MaxValue;
            var entities = gc?.EntityListWrapper?.OnlyValidEntities;
            if (entities != null)
            {
                foreach (var m in entities)
                {
                    if (m == null || !m.IsValid || m.Type != EntityType.Monster) continue;
                    if (!m.IsAlive || !m.IsHostile || !m.IsTargetable) continue;
                    if (CombatSystem.IsMonsterInvulnerable(m)) continue;
                    float d = Vector2.Distance(playerGrid, m.GridPosNum);
                    if (d < nearest) nearest = d;
                }
            }
            return nearest;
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
            _deferredUntilById[id] = DateTime.Now.AddSeconds(12);
            ctx.Log($"[Augury] Cauldron id={id} attempt {fails}/{MaxCauldronRetries} failed ({reason}) — will retry in 12s");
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
                _completedCauldronPositions.Clear();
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
                _bossInvokeAltarConfirmedAbsent = false;
                _rememberedBossInvokePos = null;
                _navProgressCauldronId = 0;
                IsCrowkeeperActive = false;
                LastInvocationPlan = "";
            }
        }

        private uint ResolveFailureCauldronId(GameController gc)
        {
            if (_cauldronId != 0) return _cauldronId;
            var p = gc.Player;
            if (p == null) return 0;
            var pGrid = new Vector2(p.GridPosNum.X, p.GridPosNum.Y);
            uint bestId = 0;
            float bestDist = 55f;
            foreach (var kv in _rememberedCauldrons)
            {
                if (_skippedCauldronIds.Contains(kv.Key) || _completedCauldronIds.Contains(kv.Key)) continue;
                float d = Vector2.Distance(pGrid, kv.Value);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestId = kv.Key;
                }
            }
            return bestId;
        }

        private bool NavigateToThrottled(BotContext ctx, Vector2 targetGrid)
        {
            var gc = ctx.Game;
            // Release Ranged hold-to-shoot (IsChanneling) so BotCore navigation actually moves!
            ctx.Combat.ForceReleaseChannel();
            var playerGrid = gc?.Player != null
                ? new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y)
                : targetGrid;
            float distToTarget = Vector2.Distance(playerGrid, targetGrid);
            var currentDest = ctx.Navigation.Destination ?? Vector2.Zero;
            bool destChanged = !ctx.Navigation.Destination.HasValue || Vector2.Distance(currentDest, targetGrid) > 26f;

            if (!ctx.Navigation.IsNavigating || destChanged ||
                (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 1200)
            {
                var navTarget = ctx.Navigation.FindNearestWalkable(gc!, targetGrid, searchRadius: 18) ?? targetGrid;
                bool ok = ctx.Navigation.NavigateTo(gc!, navTarget);

                // If direct center cell is enclosed by Cauldron/Wicker decor, probe a ring around the Cauldron
                // starting toward the player so A* lands on a genuinely reachable cell instead of failing!
                if (!ok)
                {
                    var toPlayer = playerGrid - targetGrid;
                    var baseDir = toPlayer.LengthSquared() > 1f
                        ? Vector2.Normalize(toPlayer)
                        : new Vector2(1f, 0f);
                    ReadOnlySpan<float> angles = stackalloc float[] { 0f, 0.785f, -0.785f, 1.57f, -1.57f, 3.14f };
                    ReadOnlySpan<float> radii = stackalloc float[] { 16f, 24f };
                    for (int ri = 0; ri < radii.Length && !ok; ri++)
                    {
                        float r = radii[ri];
                        for (int ai = 0; ai < angles.Length && !ok; ai++)
                        {
                            float c = MathF.Cos(angles[ai]);
                            float s = MathF.Sin(angles[ai]);
                            var dir = new Vector2(baseDir.X * c - baseDir.Y * s, baseDir.X * s + baseDir.Y * c);
                            var probe = targetGrid + dir * r;
                            var walkable = ctx.Navigation.FindNearestWalkable(gc!, probe, searchRadius: 8);
                            if (walkable.HasValue && ctx.Navigation.NavigateTo(gc!, walkable.Value))
                                ok = true;
                        }
                    }
                }

                _lastNavIssuedAt = DateTime.Now;
                if (!ok)
                {
                    // CRITICAL: Never keep ticking a stale Explore path pointing away from the Cauldron!
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc!);
                    if (distToTarget <= 58f)
                    {
                        ctx.Navigation.MoveToward(gc!, targetGrid);
                        return true;
                    }
                    _navFailCount++;
                    return _navFailCount < 3;
                }
                _navFailCount = 0;
            }

            // Only tick navigation when its destination actually belongs to this Cauldron
            if (ctx.Navigation.IsNavigating &&
                ctx.Navigation.Destination.HasValue &&
                Vector2.Distance(ctx.Navigation.Destination.Value, targetGrid) <= 34f)
            {
                ctx.Navigation.Tick(gc!);
            }
            return true;
        }

        private void MoveTowardCombatTarget(BotContext ctx, Vector2 targetGrid)
        {
            var gc = ctx.Game;
            ctx.Combat.ForceReleaseChannel();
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
                        BotInput.PressKey(System.Windows.Forms.Keys.Space);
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
