using System.Numerics;
using System.Text;
using System.Windows.Forms;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using AutoExile.Systems;
using Pathfinding = AutoExile.Systems.Pathfinding;

namespace AutoExile.Mechanics
{
    public enum HarvestPhase
    {
        Idle,
        NavigateToChest,
        ClearBeforeCraft,
        CraftQuickUse,
        ProbeQuickUseIcons,
        WaitForCraftChange,
        CraftInventoryFallback,
        CloseInventoryBeforeActivate,
        ClickToActivate,
        WaitForEncounter,
        Fighting,
        Looting,
        Complete,
        Abandoned,
        Failed,
    }

    public enum SacredFloraColour
    {
        Unknown,
        Wild,
        Vivid,
        Primal,
    }

    public enum HarvestOrbType
    {
        None,
        Wisdom,
        Scouring,
        Alchemy,
        Chaos,
    }

    /// <summary>
    /// Path of Exile 3.30 Harvest encounter mechanic handler (Sacred Flora &amp; Sacred Specimen).
    ///
    /// Lifecycle:
    ///   Detect Sacred Flora / Sacred Specimen chest on map → Navigate → Clear nearby monsters →
    ///   (Sacred Flora only, if crafting enabled) Craft via quick-use currency icons under world label
    ///   (with optional inventory fallback) until target mod or roll limit →
    ///   Activate chest → Fight Sacred Fauna waves / Harvest Boss → Loot Lifeforce &amp; drops → Complete.
    ///
    /// Repeatable per map: remembers handled entity IDs per area hash so skipped or completed
    /// chests are never re-targeted on the same map.
    /// </summary>
    public class HarvestMechanic : IMapMechanic
    {
        public string Name => "Harvest";
        public string Status { get; private set; } = "";
        public Vector2? AnchorGridPos { get; private set; }
        public bool IsEncounterActive => _phase is HarvestPhase.Fighting
                                            or HarvestPhase.WaitForEncounter;
        public bool IsWalkingToChest => _phase == HarvestPhase.NavigateToChest;
        public bool IsModalCraftPhase => _phase is HarvestPhase.CraftQuickUse
                                            or HarvestPhase.ProbeQuickUseIcons
                                            or HarvestPhase.WaitForCraftChange
                                            or HarvestPhase.CraftInventoryFallback
                                            or HarvestPhase.CloseInventoryBeforeActivate;
        public float CurrentTargetDistance(Vector2 playerPos) =>
            _phase == HarvestPhase.NavigateToChest && AnchorGridPos.HasValue
                ? Vector2.Distance(playerPos, AnchorGridPos.Value)
                : 0f;
        public bool IsComplete => _phase is HarvestPhase.Complete
                                       or HarvestPhase.Abandoned
                                       or HarvestPhase.Failed;
        public bool IsRepeatable => true;

        // ── Currency metadata substrings ──
        private const string PathWisdom   = "CurrencyIdentification";
        private const string PathScouring = "CurrencyConvertToNormal";
        private const string PathAlchemy  = "CurrencyUpgradeToRare";
        private const string PathChaos    = "CurrencyRerollRare";

        // ── Timing & thresholds (tuned for max crafting speed via PostMessage) ──
        private const float ApproachRangeGrid = 22f;
        private const float ClickCooldownMs = 20f;
        private const float PostStopSettleMs = 20f;
        private const float PreCraftCalmSeconds = 0.10f;
        private const float CraftChangeTimeoutMs = 1350f;
        private const float PostCraftUiSettleMs = 120f;
        private const float QuickUseProbeHoverMs = 25f;
        private const float QuickUseProbeStepTimeoutMs = 65f;
        private const float WaitEncounterTimeoutSeconds = 11.0f;
        private const float WaitDormantMaxSeconds = 18.0f;
        private const float CombatClearCalmSeconds = 2.0f;
        private const float BasePhaseTimeoutSeconds = 35f;
        private const int MaxOrbRetriesPerStep = 2;
        private const int MaxActivateClicks = 10;

        // ── Phase machine ──
        private HarvestPhase _phase = HarvestPhase.Idle;
        private DateTime _phaseStartTime = DateTime.Now;

        // ── Per-area memory (survives repeatable Reset() within the same map) ──
        private uint _handledAreaHash;
        private readonly HashSet<uint> _handledEntityIds = new();
        private readonly HashSet<uint> _nonHarvestEntityIds = new();
        private readonly List<Vector2> _handledChestPositions = new();
        private readonly Dictionary<uint, Vector2> _rememberedChests = new();
        private readonly Dictionary<uint, int> _chestFailCounts = new();
        private readonly Dictionary<uint, DateTime> _chestDeferUntil = new();
        private readonly Dictionary<uint, Vector2> _currentAreaHarvestIconGrids = new();
        private Dictionary<uint, Vector2> _leftAreaHarvestIcons = new();
        private const int MaxChestRetries = 3;
        private bool _dumpedFloraDiag;
        private bool _dumpedSpecimenDiag;

        // ── Stationary player guard (borrowed from ClickIt/HarvestEncounterUpgrade) ──
        // Sacred Flora quick-use currency icons move with the camera, so clicking while sliding
        // shifts the icon out from under the cursor and clicks the Flora itself.
        private Vector2? _stationaryAnchor;
        private DateTime _stationarySince = DateTime.MinValue;
        private DateTime _dormantWaitStartedAt = DateTime.MinValue;
        private int _stationaryConsecutiveFrames;
        private Vector2? _stationaryButtonCenter;
        private const float StationaryDriftThreshold = 0.10f;
        private const double StationaryRequiredMs = 35.0;
        private bool _probeRetriedTooltip;

        /// <summary>Number of spotted, unopened Harvest chests remembered on this map.</summary>
        public int RememberedChestCount => _rememberedChests.Count;

        // ── Active chest state ──
        private Entity? _chest;
        private uint _chestId;
        private Vector2 _chestGridPos;
        private bool _isSpecimen;
        private SacredFloraColour _colour = SacredFloraColour.Unknown;
        private bool _diagLoggedForCurrent;

        // ── Navigation / click / craft state ──
        private DateTime _lastClickTime = DateTime.MinValue;
        private DateTime _lastCalmTime = DateTime.Now;
        private DateTime _stoppedMovingAt = DateTime.MinValue;
        private int _activateClickAttempts;
        private int _rollsUsed;
        private int _orbRetries;
        private HarvestOrbType _pendingOrb = HarvestOrbType.None;
        private bool _pendingOrbCountsAsRoll;
        private ChestStateSnapshot? _snapshotBeforeCraft;
        private int _orbCountBeforeCraft;
        private DateTime _craftChangeDetectedAt = DateTime.MinValue;
        private bool _inventoryCraftRunning;
        private Task? _inventoryCraftTask;
        private bool IsInventoryCraftBusy => _inventoryCraftRunning || (_inventoryCraftTask is { IsCompleted: false });
        private bool _wasInventoryCraftRunning;
        private DateTime _labelMissingSince = DateTime.MinValue;
        private DateTime _quickRowMissingSince = DateTime.MinValue;
        private DateTime _lastNavIssuedAt = DateTime.MinValue;
        private DateTime _encounterStartTime = DateTime.MinValue;
        private DateTime _craftLoopStartTime = DateTime.MinValue;
        private int _degenInterruptCount;
        private int _navFailCount;

        // ── Quick-use icon hover-probe state (reads live tooltips in PoE 3.30 without opening inventory) ──
        private HarvestOrbType _probeOrb = HarvestOrbType.None;
        private bool _probeCountsAsRoll;
        private string _probeReason = "";
        private ChestStateSnapshot? _probeStateBefore;
        private int _probeOrbCountBefore;
        private int _probeIndex;
        private DateTime _probeHoveredAt = DateTime.MinValue;
        private string _probedSignature = "";
        private readonly List<string> _probeSeenTooltips = new();
        // Per-tree cache of quick-use button indices so consecutive rolls skip re-hovering icons
        private readonly Dictionary<HarvestOrbType, int> _quickUseIndexCache = new();
        private volatile string? _lastDiagNote;

        // ── Combat & loot state ──
        private DateTime _lastCombatTime;
        private DateTime _encounterOpenedAt = DateTime.MinValue;
        private DateTime _lootStartTime;
        private bool _returnedToTreeForLoot;
        private bool _postDodgeLootReturnDone;
        private DateTime _lastLootScan = DateTime.MinValue;
        private uint _pendingLootId;
        private string? _pendingLootName;
        private double _pendingLootValue;
        private int _lootConsecutiveFailures;
        private int _reapproachCount;
        private DateTime _activateUnclickableSince = DateTime.MinValue;
        private const int MaxLootConsecutiveFailures = 3;
        private const int MaxReapproaches = 2;

        // ── Public debug state ──
        public HarvestPhase Phase => _phase;
        public bool IsSpecimen => _isSpecimen;
        public SacredFloraColour Colour => _colour;
        public int RollsUsed => _rollsUsed;

        // ══════════════════════════════════════════════════════════════
        // IMapMechanic
        // ══════════════════════════════════════════════════════════════

        public bool Detect(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Player == null || gc.Area?.CurrentArea == null ||
                gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown)
                return false;
            SyncAreaCache(gc);

            if (_phase != HarvestPhase.Idle)
                return _chest != null;

            var settings = ctx.Settings.Mechanics.Harvest;
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);

            Entity? bestEntity = null;
            float bestDist = float.MaxValue;
            bool bestIsSpecimen = false;
            SacredFloraColour bestColour = SacredFloraColour.Unknown;

            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity == null || !entity.IsValid || entity.Id == 0) continue;
                if (_handledEntityIds.Contains(entity.Id) || _nonHarvestEntityIds.Contains(entity.Id)) continue;

                // Skip non-interactable entity types (monsters, players, drops, effects, portals, NPCs)
                if (entity.Type is EntityType.Monster
                    or EntityType.Player
                    or EntityType.WorldItem
                    or EntityType.Effect
                    or EntityType.TownPortal
                    or EntityType.AreaTransition
                    or EntityType.Npc
                    or EntityType.Pet
                    or EntityType.Daemon)
                    continue;

                if (_chestDeferUntil.TryGetValue(entity.Id, out var deferUntil) && DateTime.Now < deferUntil)
                    continue;

                if (!ClassifyHarvestChest(gc, entity, out bool isSpecimen, out var colour))
                {
                    if (!string.IsNullOrEmpty(entity.Path))
                        _nonHarvestEntityIds.Add(entity.Id);
                    continue;
                }

                // Skip already-opened chests (use strict check so 1-frame IsTargetable flicker never drops Sacred Flora)
                if (IsChestOpened(entity, allowUntargetableFallback: false))
                {
                    _handledEntityIds.Add(entity.Id);
                    _rememberedChests.Remove(entity.Id);
                    continue;
                }

                if (isSpecimen && !settings.EnableSacredSpecimen.Value)
                    continue;

                if (!isSpecimen && !IsColourAllowed(colour, settings))
                    continue;

                // Persist coordinates of every spotted Harvest chest so leaving the network bubble never loses it
                _rememberedChests[entity.Id] = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);

                var dist = Vector2.Distance(playerGrid, entity.GridPosNum);
                // Delay takeover until closer (<= 95g) so we don't sprint straight through uncleared packs from 172g!
                if (dist > 95f) continue;

                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestEntity = entity;
                    bestIsSpecimen = isSpecimen;
                    bestColour = colour;
                }
            }

            if (bestEntity == null)
                return false;

            _chest = bestEntity;
            _chestId = bestEntity.Id;
            _chestGridPos = new Vector2(bestEntity.GridPosNum.X, bestEntity.GridPosNum.Y);
            _isSpecimen = bestIsSpecimen;
            _colour = bestColour;
            _diagLoggedForCurrent = false;
            AnchorGridPos = _chestGridPos;

            var kindLabel = _isSpecimen ? "Sacred Specimen (Boss)" : $"{_colour} Sacred Flora";
            ctx.Log($"[Harvest] Detected {kindLabel} (id={_chestId}) at ({_chestGridPos.X:F0}, {_chestGridPos.Y:F0}), dist={bestDist:F0}, path='{bestEntity.Path}'");

            // If label is already visible on detection, log the one-time diagnostic dump immediately.
            TryLogDiagnosticDump(ctx, bestEntity, requireLabelVisible: true);
            return true;
        }

        public MechanicResult Tick(BotContext ctx)
        {
            var gc = ctx.Game;
            SyncAreaCache(gc);
            RefreshChest(gc);

            // Handle player death cleanly
            if (!gc.Player.IsAlive && !IsComplete && _phase != HarvestPhase.Idle)
            {
                EnsureInventoryClosed(gc);
                ctx.Log($"[Harvest] Player died during {_phase}");
                Status = "Failed: player died";
                _phase = HarvestPhase.Failed;
                return MechanicResult.Failed;
            }

            // Hard craft-loop watchdog: defeats ClearBeforeCraft <-> CraftQuickUse ping-pong
            // (e.g. permanent Burning Ground under a Sacred Flora) where SetPhase resets _phaseStartTime.
            // IMPORTANT: Only counts once we have arrived at the chest (ClearBeforeCraft/Craft phases),
            // NEVER during NavigateToChest travel/combat from 160g away!
            if (_phase == HarvestPhase.ClearBeforeCraft ||
                _phase == HarvestPhase.CraftQuickUse ||
                _phase == HarvestPhase.ProbeQuickUseIcons ||
                _phase == HarvestPhase.WaitForCraftChange ||
                _phase == HarvestPhase.CraftInventoryFallback ||
                _phase == HarvestPhase.CloseInventoryBeforeActivate ||
                _phase == HarvestPhase.ClickToActivate)
            {
                if (_craftLoopStartTime == DateTime.MinValue)
                    _craftLoopStartTime = DateTime.Now;
                double craftLoopSec = (DateTime.Now - _craftLoopStartTime).TotalSeconds;
                if (craftLoopSec > 32.0)
                {
                    EnsureInventoryClosed(gc);
                    if (_chestId != 0)
                    {
                        _handledEntityIds.Add(_chestId);
                        _rememberedChests.Remove(_chestId);
                        MarkChestPositionHandled(_chestGridPos);
                    }
                    ctx.Log($"[Harvest] Hard craft-loop timeout ({craftLoopSec:F0}s in {_phase}) — skipping chest {_chestId}");
                    Status = $"Craft-loop timeout ({craftLoopSec:F0}s)";
                    _phase = HarvestPhase.Failed;
                    return MechanicResult.Failed;
                }
                if (craftLoopSec > 19.0 && _phase != HarvestPhase.ClickToActivate && _phase != HarvestPhase.WaitForCraftChange && !ctx.Combat.InCombat)
                {
                    var capSnap = _chest != null ? ReadChestState(gc, _chest, ctx.Settings.Mechanics.Harvest) : null;
                    if (capSnap != null && capSnap.HasBannedWispsMod && !ctx.Settings.Mechanics.Harvest.ModWisps.Value)
                    {
                        EnsureInventoryClosed(gc);
                        if (_chestId != 0)
                        {
                            _handledEntityIds.Add(_chestId);
                            _rememberedChests.Remove(_chestId);
                            MarkChestPositionHandled(_chestGridPos);
                        }
                        ctx.Log($"[Harvest] Craft-loop cap ({craftLoopSec:F0}s) with banned 'of Wisps' — skipping chest {_chestId}");
                        SetPhase(HarvestPhase.Abandoned, "Craft-loop cap with banned 'of Wisps' — skipped");
                        return MechanicResult.Abandoned;
                    }
                    EnsureInventoryClosed(gc);
                    ctx.Log($"[Harvest] Craft-loop cap ({craftLoopSec:F0}s in {_phase}) — activating chest {_chestId} as-is");
                    SetPhase(HarvestPhase.ClickToActivate, "Craft-loop cap — activating as-is");
                }
            }

            // Phase timeout guard (skip during Fighting while combat is active)
            if (_phase != HarvestPhase.Idle && !IsComplete)
            {
                var timeout = BasePhaseTimeoutSeconds + ctx.Settings.ExtraLatencyMs.Value / 1000f;
                if (_phase == HarvestPhase.Fighting)
                    timeout = 65f;
                else if (_phase == HarvestPhase.NavigateToChest)
                    timeout = 22f;
                else if (_phase == HarvestPhase.Looting)
                    timeout = 20f;

                if ((DateTime.Now - _phaseStartTime).TotalSeconds > timeout)
                {
                    EnsureInventoryClosed(gc);
                    // If we were already in Looting, the Harvest encounter WAS opened & cleared —
                    // mark it complete/handled cleanly so we never loop back to an already-looted chest!
                    if (_phase == HarvestPhase.Looting)
                    {
                        if (_chestId != 0)
                        {
                            _handledEntityIds.Add(_chestId);
                            _rememberedChests.Remove(_chestId);
                            MarkChestPositionHandled(_chestGridPos);
                        }
                        ctx.Log($"[Harvest] Looting sweep reached {timeout:F0}s cap on chest {_chestId} — completing cleanly");
                        SetPhase(HarvestPhase.Complete, "Harvest loot sweep finished");
                        return MechanicResult.Complete;
                    }
                    if (_chestId != 0)
                    {
                        int fails = _chestFailCounts.GetValueOrDefault(_chestId) + 1;
                        _chestFailCounts[_chestId] = fails;
                        if (fails >= MaxChestRetries)
                        {
                            _handledEntityIds.Add(_chestId);
                            _rememberedChests.Remove(_chestId);
                            MarkChestPositionHandled(_chestGridPos);
                            ctx.Log($"[Harvest] Phase {_phase} timed out after {timeout:F0}s — permanently skipping chest {_chestId} ({fails}/{MaxChestRetries})");
                        }
                        else
                        {
                            _chestDeferUntil[_chestId] = DateTime.Now.AddSeconds(5);
                            ctx.Log($"[Harvest] Phase {_phase} timed out after {timeout:F0}s — chest {_chestId} retry {fails}/{MaxChestRetries}");
                        }
                    }
                    Status = $"Timed out in {_phase}";
                    _phase = HarvestPhase.Failed;
                    return MechanicResult.Failed;
                }
            }

            return _phase switch
            {
                HarvestPhase.Idle => TickIdle(ctx),
                HarvestPhase.NavigateToChest => TickNavigateToChest(ctx),
                HarvestPhase.ClearBeforeCraft => TickClearBeforeCraft(ctx),
                HarvestPhase.CraftQuickUse => TickCraftQuickUse(ctx),
                HarvestPhase.ProbeQuickUseIcons => TickProbeQuickUseIcons(ctx),
                HarvestPhase.WaitForCraftChange => TickWaitForCraftChange(ctx),
                HarvestPhase.CraftInventoryFallback => TickCraftInventoryFallback(ctx),
                HarvestPhase.CloseInventoryBeforeActivate => TickCloseInventoryBeforeActivate(ctx),
                HarvestPhase.ClickToActivate => TickClickToActivate(ctx),
                HarvestPhase.WaitForEncounter => TickWaitForEncounter(ctx),
                HarvestPhase.Fighting => TickFighting(ctx),
                HarvestPhase.Looting => TickLooting(ctx),
                HarvestPhase.Complete => MechanicResult.Complete,
                HarvestPhase.Abandoned => MechanicResult.Abandoned,
                HarvestPhase.Failed => MechanicResult.Failed,
                _ => MechanicResult.Idle,
            };
        }

        public void Reset()
        {
            _phase = HarvestPhase.Idle;
            _phaseStartTime = DateTime.Now;
            _chest = null;
            _chestId = 0;
            _isSpecimen = false;
            _colour = SacredFloraColour.Unknown;
            _diagLoggedForCurrent = false;
            _activateClickAttempts = 0;
            _rollsUsed = 0;
            _orbRetries = 0;
            _pendingOrb = HarvestOrbType.None;
            _pendingOrbCountsAsRoll = false;
            _snapshotBeforeCraft = null;
            _orbCountBeforeCraft = 0;
            _craftChangeDetectedAt = DateTime.MinValue;
            if (IsInventoryCraftBusy)
                BotInput.CancelPendingInputs();
            _wasInventoryCraftRunning = false;
            _labelMissingSince = DateTime.MinValue;
            _quickRowMissingSince = DateTime.MinValue;
            _stoppedMovingAt = DateTime.MinValue;
            _stationaryAnchor = null;
            _stationarySince = DateTime.MinValue;
            _probeRetriedTooltip = false;
            _encounterOpenedAt = DateTime.MinValue;
            _lastNavIssuedAt = DateTime.MinValue;
            _encounterStartTime = DateTime.MinValue;
            _craftLoopStartTime = DateTime.MinValue;
            _degenInterruptCount = 0;
            _returnedToTreeForLoot = false;
            _postDodgeLootReturnDone = false;
            _navFailCount = 0;
            _probeOrb = HarvestOrbType.None;
            _probeCountsAsRoll = false;
            _probeReason = "";
            _probeStateBefore = null;
            _probeOrbCountBefore = 0;
            _probeIndex = 0;
            _probeHoveredAt = DateTime.MinValue;
            _probedSignature = "";
            _probeSeenTooltips.Clear();
            _quickUseIndexCache.Clear();
            _pendingLootId = 0;
            _pendingLootName = null;
            _pendingLootValue = 0;
            _lootConsecutiveFailures = 0;
            _reapproachCount = 0;
            _activateUnclickableSince = DateTime.MinValue;
            AnchorGridPos = null;
            Status = "";
            // Intentionally do NOT clear _handledEntityIds here — SyncAreaCache clears it on area change.
        }

        // ══════════════════════════════════════════════════════════════
        // Phase Handlers
        // ══════════════════════════════════════════════════════════════

        private MechanicResult TickIdle(BotContext ctx)
        {
            if (_chest == null) return MechanicResult.Idle;

            _encounterStartTime = DateTime.Now;
            var kindLabel = _isSpecimen ? "Sacred Specimen" : $"{_colour} Sacred Flora";
            SetPhase(HarvestPhase.NavigateToChest, $"Navigating to {kindLabel}");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickNavigateToChest(BotContext ctx)
        {
            var gc = ctx.Game;
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);

            if (_chest != null)
            {
                _chestGridPos = new Vector2(_chest.GridPosNum.X, _chest.GridPosNum.Y);
                AnchorGridPos = _chestGridPos;
            }

            // If chest was definitively opened (Chest.IsOpened or StateMachine active!=0), jump to encounter.
            // NEVER use !IsTargetable fallback here — transient flicker during combat/dodge must NOT skip craft/open!
            if (_chest != null && IsChestOpened(_chest, allowUntargetableFallback: false))
            {
                ctx.Navigation.Stop(gc);
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.WaitForEncounter, "Chest already opened — waiting for Sacred Fauna");
                return MechanicResult.InProgress;
            }

            // Defend ourselves while walking up so monsters don't pile up.
            // Stop forward navigation when engaging packs so Ranged shoots from 65g+ instead of face-checking!
            ctx.Navigation.SuppressDashForSpeed = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
            ctx.Combat.SuppressTargetedSkills = false;
            TickCombatLeashed(ctx, approaching: true);
            if (ctx.Combat.InCombat)
            {
                // Extend NavigateToChest timer while actively fighting packs en route to the chest
                // (capped to 42s total so en-route combat never triggers premature 22s NavigateToChest failures).
                if (_encounterStartTime != DateTime.MinValue &&
                    (DateTime.Now - _encounterStartTime).TotalSeconds < 42.0 &&
                    Vector2.Distance(playerGrid, _chestGridPos) <= 130f)
                    _phaseStartTime = DateTime.Now;
                if (ctx.Combat.Profile.Positioning == CombatPositioning.Ranged && !ctx.Combat.WantsToMove && ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                MoveForCombat(ctx);
                Status = $"[Harvest] Clearing monsters on approach ({ctx.Combat.NearbyMonsterCount})";
                return MechanicResult.InProgress;
            }

            var dist = Vector2.Distance(playerGrid, _chestGridPos);
            if (dist <= ApproachRangeGrid)
            {
                ctx.Navigation.Stop(gc);
                _stoppedMovingAt = DateTime.Now;
                _lastCalmTime = DateTime.Now;

                if (_chest != null)
                    TryLogDiagnosticDump(ctx, _chest, requireLabelVisible: false);

                SetPhase(HarvestPhase.ClearBeforeCraft, "In range — checking safety before crafting");
                return MechanicResult.InProgress;
            }

            // Guard NavigateTo so we don't recalculate A* every tick
            if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 1500)
            {
                var navTarget = ctx.Navigation.FindNearestWalkable(gc, _chestGridPos, searchRadius: 18) ?? _chestGridPos;
                bool pathOk = ctx.Navigation.NavigateTo(gc, navTarget);
                _lastNavIssuedAt = DateTime.Now;
                if (!pathOk)
                {
                    _navFailCount++;
                    if (_navFailCount >= 3)
                    {
                        if (_chestId != 0) _handledEntityIds.Add(_chestId);
                        ctx.Log($"[Harvest] Chest {_chestId} unreachable after {_navFailCount} path attempts — skipping");
                        SetPhase(HarvestPhase.Abandoned, "Chest unreachable — skipped");
                        return MechanicResult.Abandoned;
                    }
                }
                else
                {
                    _navFailCount = 0;
                }
            }

            Status = $"[Nav] Walking to {(_isSpecimen ? "Sacred Specimen" : "Sacred Flora")} ({dist:F0}g away)";
            return MechanicResult.InProgress;
        }

        private MechanicResult TickClearBeforeCraft(BotContext ctx)
        {
            var gc = ctx.Game;

            if (_chest == null)
            {
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Failed, "Chest entity lost before craft");
                return MechanicResult.Failed;
            }

            if (IsChestOpened(_chest, allowUntargetableFallback: false))
            {
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.WaitForEncounter, "Chest opened — waiting for monsters");
                return MechanicResult.InProgress;
            }

            // Ensure inventory is closed while clearing
            if (IsInventoryOpen(gc))
            {
                EnsureInventoryClosed(gc);
                return MechanicResult.InProgress;
            }

            ctx.Combat.SuppressTargetedSkills = false;
            TickCombatLeashed(ctx, approaching: false);
            double clearElapsed = (DateTime.Now - _phaseStartTime).TotalSeconds;
            bool hasTargetableCloseMob = ctx.Combat.BestTarget != null &&
                ctx.Combat.BestTarget.IsValid &&
                ctx.Combat.BestTarget.IsTargetable &&
                gc.Player != null &&
                Vector2.Distance(new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y), ctx.Combat.BestTarget.GridPosNum) <= 32f;
            if (ctx.Combat.InCombat && (clearElapsed < 14.0 || hasTargetableCloseMob))
            {
                if (hasTargetableCloseMob && _encounterStartTime != DateTime.MinValue &&
                    (DateTime.Now - _encounterStartTime).TotalSeconds < 20.0)
                    _phaseStartTime = DateTime.Now;
                MoveForCombat(ctx);
                _lastCalmTime = DateTime.Now;
                Status = $"[Combat] Clearing nearby monsters before craft ({ctx.Combat.NearbyMonsterCount})";
                return MechanicResult.InProgress;
            }

            var calmSeconds = (DateTime.Now - _lastCalmTime).TotalSeconds;
            var settleMs = (DateTime.Now - _stoppedMovingAt).TotalMilliseconds;
            if (calmSeconds < PreCraftCalmSeconds || settleMs < PostStopSettleMs)
            {
                Status = $"[Harvest] Stabilizing before interaction ({calmSeconds:F1}s)";
                return MechanicResult.InProgress;
            }

            // If fighting/dodging pushed us away from the chest, walk back directly before crafting
            if (gc.Player != null && _chestGridPos != Vector2.Zero)
            {
                var pGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                float distToChest = Vector2.Distance(pGrid, _chestGridPos);
                if (distToChest > ApproachRangeGrid + 10f)
                {
                    if (ctx.Combat.InCombat || (TryFindNearestHostileNearChest(gc, out var blockerPos) && Vector2.Distance(pGrid, blockerPos) <= 65f))
                    {
                        ctx.Combat.InvalidateThreatScan();
                        MoveForCombat(ctx);
                        _lastCalmTime = DateTime.Now;
                        Status = "[Combat] Clearing pack before returning to Sacred Flora";
                        return MechanicResult.InProgress;
                    }
                    MoveTowardTargetSmart(ctx, _chestGridPos);
                    Status = $"[Harvest] Returning to Sacred Flora ({distToChest:F0}g away)";
                    return MechanicResult.InProgress;
                }
            }

            // Log one-time diagnostic dump now that we are standing right next to the chest
            TryLogDiagnosticDump(ctx, _chest, requireLabelVisible: false);

            // Sacred Specimen cannot be crafted — go straight to activation
            var settings = ctx.Settings.Mechanics.Harvest;
            if (_isSpecimen || !settings.CraftSacredFlora.Value)
            {
                SetPhase(HarvestPhase.ClickToActivate, _isSpecimen
                    ? "Activating Sacred Specimen (Boss)"
                    : "Crafting disabled — activating Sacred Flora");
                return MechanicResult.InProgress;
            }

            SetPhase(HarvestPhase.CraftQuickUse, "Evaluating Sacred Flora mods");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickCraftQuickUse(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Mechanics.Harvest;

            if (_chest == null)
            {
                EnsureInventoryClosed(gc);
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Failed, "Sacred Flora entity lost");
                return MechanicResult.Failed;
            }

            // If chest opened accidentally or externally, immediately transition to combat
            if (IsChestOpened(_chest, allowUntargetableFallback: false))
            {
                EnsureInventoryClosed(gc);
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.WaitForEncounter, "Sacred Flora opened — preparing for waves");
                return MechanicResult.InProgress;
            }

            // If monsters attacked us or HP dropped / standing in ground degen mid-craft, pop flasks and clear first.
            // Cap pure-degen interrupts at 2 (permanent Burning Ground under the tree must not loop forever!).
            TickCombatLeashed(ctx, approaching: false);
            bool degenInterrupt = ctx.Threat.IsStandingInGroundDegen && (_degenInterruptCount < 2 || ctx.Combat.EffectiveHpPercent < 0.68f);
            if (ctx.Combat.InCombat || ctx.Combat.EffectiveHpPercent < 0.72f || degenInterrupt)
            {
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                EnsureInventoryClosed(gc);
                _lastCalmTime = DateTime.Now;
                if (!ctx.Combat.InCombat && ctx.Threat.IsStandingInGroundDegen)
                    _degenInterruptCount++;
                SetPhase(HarvestPhase.ClearBeforeCraft, "Interrupted by threat/degen — clearing");
                return MechanicResult.InProgress;
            }
            if (ctx.Threat.IsStandingInGroundDegen)
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);

            // Close inventory if open so quick-use icons aren't obstructed
            if (IsInventoryOpen(gc))
            {
                EnsureInventoryClosed(gc);
                Status = "Closing inventory before quick-use craft";
                return MechanicResult.InProgress;
            }

            // If combat/dodge moved us too far from the Sacred Flora, re-approach so the label
            // and its quick-use icon row stay centered inside the 800x600 viewport.
            var playerGridForCraft = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            _chestGridPos = new Vector2(_chest.GridPosNum.X, _chest.GridPosNum.Y);
            var craftDist = Vector2.Distance(playerGridForCraft, _chestGridPos);
            if (craftDist > 140f)
            {
                // Soft-release if combat/death stranded us far from the Sacred Flora instead of looping 50s+ timeouts
                if (_chestId != 0)
                    _chestDeferUntil[_chestId] = DateTime.Now.AddSeconds(10);
                ctx.Log($"[Harvest] Stranded {craftDist:F0}g from Sacred Flora before craft — releasing to explore/fight back (defer 10s)");
                SetPhase(HarvestPhase.Idle, "Released — too far from Sacred Flora");
                return MechanicResult.Abandoned;
            }
            if (craftDist > ApproachRangeGrid + 10f && _reapproachCount < MaxReapproaches)
            {
                _reapproachCount++;
                _labelMissingSince = DateTime.MinValue;
                _quickRowMissingSince = DateTime.MinValue;
                _craftLoopStartTime = DateTime.MinValue;
                ctx.Log($"[Harvest] Drifted {craftDist:F0}g away from Sacred Flora before craft — re-approaching ({_reapproachCount}/{MaxReapproaches})");
                SetPhase(HarvestPhase.NavigateToChest, "Re-approaching Sacred Flora for quick-use bar");
                return MechanicResult.InProgress;
            }

            // NEVER craft blind without a visible ground label: PoE Strongboxes/Sacred Flora
            // often store Unidentified state & English mod descriptions on the label rather than
            // an item Mods component. Wait briefly if the label flickered off-screen.
            var visibleLabel = FindChestLabel(gc, _chest);
            if (visibleLabel == null || !visibleLabel.IsVisible)
            {
                if (_labelMissingSince == DateTime.MinValue)
                    _labelMissingSince = DateTime.Now;
                if ((DateTime.Now - _labelMissingSince).TotalMilliseconds < 1500)
                {
                    Status = "Waiting for Sacred Flora label...";
                    return MechanicResult.InProgress;
                }
                _labelMissingSince = DateTime.MinValue;
                ctx.Log("[Harvest] Sacred Flora label not visible after 1.5s — activating as-is to avoid crafting blind");
                SetPhase(HarvestPhase.CloseInventoryBeforeActivate, "Label unavailable — activating as-is");
                return MechanicResult.InProgress;
            }
            _labelMissingSince = DateTime.MinValue;

            // Re-read fresh chest state from memory + live ground label
            var state = ReadChestState(gc, _chest, settings);

            // Decide next action
            var decision = DecideCraftAction(ctx, state, settings, out var orbToUse, out bool countsAsRoll, out string reason);

            if (decision == CraftDecision.Activate)
            {
                ctx.Log($"[Harvest] Craft complete ({reason}) — activating Sacred Flora (rolls={_rollsUsed}/{settings.MaxRollAttempts.Value})");
                SetPhase(HarvestPhase.CloseInventoryBeforeActivate, $"Activating: {reason}");
                return MechanicResult.InProgress;
            }

            if (decision == CraftDecision.Abandon)
            {
                ctx.Log($"[Harvest] Skipping Sacred Flora ({reason})");
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Abandoned, $"Skipped: {reason}");
                return MechanicResult.Abandoned;
            }

            // Need to apply orbToUse. Verify we actually have it in inventory.
            var orbPath = GetOrbPath(orbToUse);
            int orbCount = StashSystem.CountInventoryItems(gc, orbPath);
            string friendlyOrbName = orbToUse switch
            {
                HarvestOrbType.Alchemy  => "Orb of Alchemy",
                HarvestOrbType.Scouring => "Orb of Scouring",
                HarvestOrbType.Wisdom   => "Scroll of Wisdom",
                HarvestOrbType.Chaos    => "Chaos Orb",
                _ => ""
            };
            // Proactive restock request BEFORE hitting 0 so Faustus refills on the very next hideout trip
            if (orbCount <= 6 && !string.IsNullOrEmpty(friendlyOrbName))
                ctx.Stash.MarkExternalCraftingOrbNeeded(friendlyOrbName);

            if (orbCount <= 0)
            {
                ctx.Log($"[Harvest] Out of {orbToUse} ({orbPath}) — cannot continue crafting");
                if (settings.OpenIfRollLimitReached.Value)
                {
                    SetPhase(HarvestPhase.CloseInventoryBeforeActivate, $"Out of {orbToUse} — activating as-is");
                    return MechanicResult.InProgress;
                }
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Abandoned, $"Out of {orbToUse} — skipping");
                return MechanicResult.Abandoned;
            }

            // Stop movement & release held keys on a clean frame before clicking quick-use orb
            // so character slide never shifts the label out from under the cursor.
            if (ctx.Navigation.IsNavigating || BotInput.IsMovementActive || BotInput.HasHeldKeys)
            {
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                BotInput.StopMovement();
                if (BotInput.HasHeldKeys)
                    BotInput.ReleaseAllKeys();
                _stoppedMovingAt = DateTime.Now;
                _stationaryAnchor = null;
                Status = $"Settling before applying {orbToUse}...";
                return MechanicResult.InProgress;
            }

            // Stationary player gate (borrowed from ClickIt/HarvestEncounterUpgrade):
            // Wait until player grid position has settled (<= 0.12g drift for 120ms) so residual
            // camera motion never slides the quick-use icon away and clicks the Sacred Flora itself.
            if (!IsPlayerStationaryForCraft(gc))
            {
                Status = $"Waiting for character to stop before {orbToUse}...";
                return MechanicResult.InProgress;
            }

            if (!CanClick())
                return MechanicResult.InProgress;

            // CRITICAL: Always search fresh Label.Children right before clicking — never cache coordinates!
            var quickButton = FindQuickUseOrbButton(gc, _chest, orbToUse, state.IsIdentified);
            if (quickButton == null)
            {
                // In PoE 3.30, quick-use currency icons under Sacred Flora often have empty TextureName/Entity
                // and only populate Tooltip when the mouse hovers over them. Probe the quick-use icon row directly
                // before ever falling back to opening player inventory!
                var rowButtons = CollectQuickUseRowButtons(gc, _chest);
                if (rowButtons.Count == 0)
                {
                    if (_quickRowMissingSince == DateTime.MinValue)
                        _quickRowMissingSince = DateTime.Now;
                    if ((DateTime.Now - _quickRowMissingSince).TotalMilliseconds < 650)
                    {
                        Status = $"Waiting for {orbToUse} quick-use bar...";
                        return MechanicResult.InProgress;
                    }
                    _quickRowMissingSince = DateTime.MinValue;
                }
                else
                {
                    _quickRowMissingSince = DateTime.MinValue;
                    // Fast path: reuse cached quick-use icon index for this Sacred Flora tree
                    if (_quickUseIndexCache.TryGetValue(orbToUse, out int cachedIdx) &&
                        cachedIdx >= 0 && cachedIdx < rowButtons.Count &&
                        TryGetButtonAbsCenter(gc, rowButtons[cachedIdx], out var cachedCenter))
                    {
                        var cachedRect = rowButtons[cachedIdx].GetClientRectCache;
                        if (cachedRect.Width < 16f || cachedRect.Height < 16f || !IsQuickUseButtonStable(cachedCenter))
                            return MechanicResult.InProgress;

                        var targetOrbCached = orbToUse;
                        Func<Vector2?> cachedCorrection = () =>
                        {
                            if (_chest == null) return null;
                            var freshRow = CollectQuickUseRowButtons(gc, _chest);
                            if (cachedIdx < freshRow.Count && TryGetButtonAbsCenter(gc, freshRow[cachedIdx], out var c))
                                return Vector2.Distance(c, cachedCenter) <= 10f ? c : null;
                            return null;
                        };
                        if (BotInput.ClickUiFast(cachedCenter, rightClick: false, cachedCorrection, strictCorrection: true))
                        {
                            _lastClickTime = DateTime.Now;
                            _pendingOrb = orbToUse;
                            _pendingOrbCountsAsRoll = countsAsRoll;
                            _snapshotBeforeCraft = state;
                            _orbCountBeforeCraft = orbCount;
                            _craftChangeDetectedAt = DateTime.MinValue;
                            _probedSignature = "";
                            ctx.Log($"[Harvest] Quick-use click (cached #{cachedIdx + 1}/{rowButtons.Count}): {orbToUse} ({reason}) at ({cachedCenter.X:F0}, {cachedCenter.Y:F0})");
                            SetPhase(HarvestPhase.WaitForCraftChange, $"Applied {orbToUse}, waiting for update...");
                        }
                        return MechanicResult.InProgress;
                    }
                    string probeSig = $"{state.Rarity}:{state.IsIdentified}:{state.ModsHash}:{orbToUse}";
                    if (!string.Equals(_probedSignature, probeSig, StringComparison.Ordinal))
                    {
                        _probeOrb = orbToUse;
                        _probeCountsAsRoll = countsAsRoll;
                        _probeReason = reason;
                        _probeStateBefore = state;
                        _probeOrbCountBefore = orbCount;
                        _probeIndex = 0;
                        _probeHoveredAt = DateTime.MinValue;
                        _probeSeenTooltips.Clear();
                        SetPhase(HarvestPhase.ProbeQuickUseIcons, $"Scanning {rowButtons.Count} quick-use icons for {orbToUse}");
                        return MechanicResult.InProgress;
                    }
                }

                if (settings.UseInventoryFallback.Value)
                {
                    ctx.Log($"[Harvest] Quick-use icon for {orbToUse} not found under label — switching to inventory fallback");
                    _pendingOrb = orbToUse;
                    _pendingOrbCountsAsRoll = countsAsRoll;
                    _snapshotBeforeCraft = state;
                    _orbCountBeforeCraft = orbCount;
                    SetPhase(HarvestPhase.CraftInventoryFallback, $"Fallback: applying {orbToUse} from inventory");
                    return MechanicResult.InProgress;
                }

                ctx.Log($"[Harvest] Quick-use icon for {orbToUse} not found and inventory fallback disabled");
                if (settings.OpenIfRollLimitReached.Value)
                {
                    SetPhase(HarvestPhase.CloseInventoryBeforeActivate, $"No quick-use icon for {orbToUse} — activating as-is");
                    return MechanicResult.InProgress;
                }
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Abandoned, $"No quick-use icon for {orbToUse}");
                return MechanicResult.Abandoned;
            }
            _quickRowMissingSince = DateTime.MinValue;

            // Compute fresh screen center and pass live positionCorrection to BotInput.Click
            // so even a tiny screen shift before mouse-down stays dead-center on the icon.
            if (!TryGetButtonAbsCenter(gc, quickButton, out var absCenter))
            {
                Status = $"Quick-use icon for {orbToUse} off-screen";
                return MechanicResult.InProgress;
            }
            if (!IsQuickUseButtonStable(absCenter))
                return MechanicResult.InProgress;

            var targetOrb = orbToUse;
            var targetIdentified = state.IsIdentified;
            Func<Vector2?> liveCorrection = () =>
            {
                if (_chest == null) return null;
                var freshBtn = FindQuickUseOrbButton(gc, _chest, targetOrb, targetIdentified);
                if (freshBtn != null && TryGetButtonAbsCenter(gc, freshBtn, out var freshCenter))
                    return freshCenter;
                return null;
            };

            if (BotInput.ClickUiFast(absCenter, rightClick: false, liveCorrection, strictCorrection: true))
            {
                _lastClickTime = DateTime.Now;
                _pendingOrb = orbToUse;
                _pendingOrbCountsAsRoll = countsAsRoll;
                _snapshotBeforeCraft = state;
                _orbCountBeforeCraft = orbCount;
                _craftChangeDetectedAt = DateTime.MinValue;
                _probedSignature = "";
                ctx.Log($"[Harvest] Quick-use click: {orbToUse} ({reason}) at ({absCenter.X:F0}, {absCenter.Y:F0})");
                SetPhase(HarvestPhase.WaitForCraftChange, $"Applied {orbToUse}, waiting for update...");
            }

            return MechanicResult.InProgress;
        }

        private bool IsPlayerStationaryForCraft(GameController gc)
        {
            if (gc?.Player == null) return false;
            var pos = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y)) return false;

            var now = DateTime.Now;
            if (!_stationaryAnchor.HasValue ||
                MathF.Abs(pos.X - _stationaryAnchor.Value.X) > StationaryDriftThreshold ||
                MathF.Abs(pos.Y - _stationaryAnchor.Value.Y) > StationaryDriftThreshold)
            {
                _stationaryAnchor = pos;
                _stationarySince = now;
                _stationaryConsecutiveFrames = 0;
                _stationaryButtonCenter = null;
                return false;
            }

            _stationaryConsecutiveFrames++;
            return _stationaryConsecutiveFrames >= 2 &&
                   (now - _stationarySince).TotalMilliseconds >= StationaryRequiredMs;
        }

        private bool IsQuickUseButtonStable(Vector2 center)
        {
            if (!_stationaryButtonCenter.HasValue ||
                Vector2.Distance(_stationaryButtonCenter.Value, center) > 3f)
            {
                _stationaryButtonCenter = center;
                return false;
            }
            return true;
        }

        private static bool IsHoverOnButton(Element? hover, long buttonAddress)
        {
            if (buttonAddress == 0) return false;
            for (int depth = 0; depth < 6 && hover != null && hover.Address != 0; depth++, hover = hover.Parent)
            {
                if (hover.Address == buttonAddress)
                    return true;
            }
            return false;
        }

        private static bool TryGetTooltipResetAbsPos(GameController gc, Element btn, out Vector2 resetAbsPos)
        {
            resetAbsPos = Vector2.Zero;
            var rect = btn.GetClientRect();
            var win = gc.Window.GetWindowRectangle();
            if (rect.Width < 4f || rect.Height < 4f || win.Width < 100f || win.Height < 100f)
                return false;

            ReadOnlySpan<Vector2> candidates = stackalloc Vector2[]
            {
                new(rect.Left - 12f, rect.Center.Y),
                new(rect.Right + 12f, rect.Center.Y),
                new(rect.Center.X, rect.Top - 12f),
                new(rect.Center.X, rect.Bottom + 12f),
            };
            foreach (var c in candidates)
            {
                if (c.X >= 6f && c.Y >= 6f && c.X <= win.Width - 6f && c.Y <= win.Height - 6f)
                {
                    resetAbsPos = new Vector2(win.X + c.X, win.Y + c.Y);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Briefly hover each visible currency button in the Sacred Flora quick-use bar (root[1][0])
        /// so PoE populates its live Tooltip / UIHoverTooltip, then click the matching orb directly
        /// under the flora label without ever opening the player's inventory.
        /// Uses ClickIt's IsHoverOnButton check and 12px tooltip-reset nudge when a tooltip stays empty.
        /// </summary>
        private MechanicResult TickProbeQuickUseIcons(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Mechanics.Harvest;

            if (_chest == null)
            {
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Failed, "Sacred Flora lost during icon probe");
                return MechanicResult.Failed;
            }

            if (IsChestOpened(_chest, allowUntargetableFallback: false))
            {
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.WaitForEncounter, "Sacred Flora opened — preparing for waves");
                return MechanicResult.InProgress;
            }

            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat)
            {
                _lastCalmTime = DateTime.Now;
                SetPhase(HarvestPhase.ClearBeforeCraft, "Interrupted by monsters — clearing");
                return MechanicResult.InProgress;
            }

            if (IsInventoryOpen(gc))
            {
                EnsureInventoryClosed(gc);
                return MechanicResult.InProgress;
            }

            if (!IsPlayerStationaryForCraft(gc))
            {
                Status = "Waiting for character to stop before probing icons...";
                return MechanicResult.InProgress;
            }

            var rowButtons = CollectQuickUseRowButtons(gc, _chest);
            if (rowButtons.Count == 0 || _probeIndex >= rowButtons.Count)
            {
                var curState = _probeStateBefore ?? ReadChestState(gc, _chest, settings);
                _probedSignature = $"{curState.Rarity}:{curState.IsIdentified}:{curState.ModsHash}:{_probeOrb}";
                ctx.Log($"[Harvest] Quick-use bar probed ({rowButtons.Count} icons: [{string.Join(" | ", _probeSeenTooltips)}]) — {_probeOrb} not matched");
                SetPhase(HarvestPhase.CraftQuickUse, $"Quick-use {_probeOrb} not in bar");
                return MechanicResult.InProgress;
            }

            var btn = rowButtons[_probeIndex];
            if (!TryGetButtonAbsCenter(gc, btn, out var absCenter))
            {
                _probeSeenTooltips.Add($"#{_probeIndex + 1}:offscreen");
                _probeIndex++;
                _probeHoveredAt = DateTime.MinValue;
                _probeRetriedTooltip = false;
                return MechanicResult.InProgress;
            }

            // Instant check BEFORE even moving the cursor: PoE often populates button.Tooltip[0][0] directly!
            string directTitle = ReadQuickUseButtonTitle(btn) ?? "";
            if (!string.IsNullOrEmpty(directTitle))
            {
                CacheTooltipForKnownOrbs(directTitle, _probeIndex);
                if (MatchesOrbTooltip(directTitle, _probeOrb))
                {
                    if (!CanClick()) return MechanicResult.InProgress;
                    return ClickProbedQuickUseButton(ctx, gc, settings, rowButtons, _probeIndex, absCenter);
                }
                _probeSeenTooltips.Add($"#{_probeIndex + 1}:{directTitle}");
                _probeIndex++;
                _probeHoveredAt = DateTime.MinValue;
                _probeRetriedTooltip = false;
                return MechanicResult.InProgress;
            }

            if (_probeHoveredAt == DateTime.MinValue)
            {
                BotInput.HoverUiFast(absCenter);
                _probeHoveredAt = DateTime.Now;
                Status = $"Probing quick-use icon {_probeIndex + 1}/{rowButtons.Count} for {_probeOrb}...";
                return MechanicResult.InProgress;
            }

            var hoverMs = (DateTime.Now - _probeHoveredAt).TotalMilliseconds;
            if (hoverMs < QuickUseProbeHoverMs)
                return MechanicResult.InProgress;

            // Read live tooltip from button.Tooltip[0][0], child icon, AND global IngameState.UIHoverTooltip
            bool hoverReached = IsHoverOnButton(gc.IngameState?.UIHoverElement, btn.Address);
            // Gate tooltip reads on hoverReached so stray world labels (Vivid Roots, Primal Roots, Barrel)
            // under the cursor never pollute orb caching or masquerade as quick-use icons.
            string liveTip = hoverReached ? ReadLiveHoverTooltip(gc, btn) : string.Empty;
            if (!string.IsNullOrEmpty(liveTip) &&
                !liveTip.Contains("Guarded by", StringComparison.OrdinalIgnoreCase) &&
                !liveTip.Contains("Roots", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(liveTip.Trim(), "Barrel", StringComparison.OrdinalIgnoreCase))
                CacheTooltipForKnownOrbs(liveTip, _probeIndex);
            else
                liveTip = string.Empty;
            bool matched = MatchesOrbTooltip(liveTip, _probeOrb) || ScoreElementForOrb(btn, _probeOrb) > 0;

            if (matched)
            {
                if (!CanClick())
                    return MechanicResult.InProgress;
                return ClickProbedQuickUseButton(ctx, gc, settings, rowButtons, _probeIndex, absCenter);
            }

            // If tooltip stayed empty on first hover (PoE quirk when cursor started near the icon),
            // nudge 12px off the button and re-hover once (borrowed from ClickIt/TryFindTooltipResetPoint).
            if (string.IsNullOrEmpty(liveTip) && !_probeRetriedTooltip && hoverMs >= QuickUseProbeStepTimeoutMs)
            {
                _probeRetriedTooltip = true;
                if (TryGetTooltipResetAbsPos(gc, btn, out var resetPos))
                {
                    BotInput.HoverUiFast(resetPos);
                    BotInput.HoverUiFast(absCenter);
                    _probeHoveredAt = DateTime.Now;
                    return MechanicResult.InProgress;
                }
            }

            if (hoverMs >= QuickUseProbeStepTimeoutMs || (!string.IsNullOrEmpty(liveTip) && hoverReached))
            {
                var shortTip = string.IsNullOrEmpty(liveTip) ? "(empty)" : (liveTip.Length > 36 ? liveTip[..36] : liveTip);
                _probeSeenTooltips.Add($"#{_probeIndex + 1}:{shortTip}");
                _probeIndex++;
                _probeHoveredAt = DateTime.MinValue;
                _probeRetriedTooltip = false;
            }

            return MechanicResult.InProgress;
        }

        /// <summary>
        /// In PoE 3.30.0e, Sacred Flora quick-use icons remain anchored in the bottom bar for this tree.
        /// Cache every known orb index discovered during probing so subsequent craft steps click directly
        /// without repeating multi-second hover scans.
        /// </summary>
        private void CacheTooltipForKnownOrbs(string tooltip, int buttonIndex)
        {
            if (string.IsNullOrEmpty(tooltip) || buttonIndex < 0) return;
            if (MatchesOrbTooltip(tooltip, HarvestOrbType.Wisdom))
                _quickUseIndexCache[HarvestOrbType.Wisdom] = buttonIndex;
            else if (MatchesOrbTooltip(tooltip, HarvestOrbType.Scouring))
                _quickUseIndexCache[HarvestOrbType.Scouring] = buttonIndex;
            else if (MatchesOrbTooltip(tooltip, HarvestOrbType.Alchemy))
                _quickUseIndexCache[HarvestOrbType.Alchemy] = buttonIndex;
            else if (MatchesOrbTooltip(tooltip, HarvestOrbType.Chaos))
                _quickUseIndexCache[HarvestOrbType.Chaos] = buttonIndex;
        }

        private MechanicResult ClickProbedQuickUseButton(
            BotContext ctx,
            GameController gc,
            BotSettings.HarvestMechanicSettings settings,
            List<Element> rowButtons,
            int matchedIdx,
            Vector2 absCenter)
        {
            var targetOrb = _probeOrb;
            Func<Vector2?> liveCorrection = () =>
            {
                if (_chest == null) return null;
                var freshRow = CollectQuickUseRowButtons(gc, _chest);
                if (matchedIdx < freshRow.Count && TryGetButtonAbsCenter(gc, freshRow[matchedIdx], out var c))
                    return c;
                var byScore = FindQuickUseOrbButton(gc, _chest, targetOrb, true);
                if (byScore != null && TryGetButtonAbsCenter(gc, byScore, out var c2))
                    return c2;
                return null;
            };

            if (BotInput.ClickUiFast(absCenter, rightClick: false, liveCorrection, strictCorrection: true))
            {
                _lastClickTime = DateTime.Now;
                _pendingOrb = _probeOrb;
                _pendingOrbCountsAsRoll = _probeCountsAsRoll;
                _quickUseIndexCache[_probeOrb] = matchedIdx;
                _snapshotBeforeCraft = _probeStateBefore ?? ReadChestState(gc, _chest!, settings);
                _orbCountBeforeCraft = _probeOrbCountBefore;
                _craftChangeDetectedAt = DateTime.MinValue;
                _probedSignature = "";
                _probeRetriedTooltip = false;
                ctx.Log($"[Harvest] Quick-use click (probed #{matchedIdx + 1}/{rowButtons.Count}): {_probeOrb} ({_probeReason}) at ({absCenter.X:F0}, {absCenter.Y:F0})");
                SetPhase(HarvestPhase.WaitForCraftChange, $"Applied {_probeOrb}, waiting for update...");
            }
            return MechanicResult.InProgress;
        }

        private MechanicResult TickWaitForCraftChange(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Mechanics.Harvest;

            if (_chest == null)
            {
                EnsureInventoryClosed(gc);
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Failed, "Chest lost during craft wait");
                return MechanicResult.Failed;
            }

            // Did the chest open (e.g., accidental miss or external click)?
            if (IsChestOpened(_chest, allowUntargetableFallback: false))
            {
                EnsureInventoryClosed(gc);
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                ctx.Log("[Harvest] Chest opened during craft — switching to encounter");
                SetPhase(HarvestPhase.WaitForEncounter, "Sacred Flora opened — preparing for waves");
                return MechanicResult.InProgress;
            }

            // Interrupted by monsters or lethal ground degen / low HP
            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat || ctx.Combat.EffectiveHpPercent < 0.72f || ctx.Threat.IsStandingInGroundDegen)
            {
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                EnsureInventoryClosed(gc);
                _lastCalmTime = DateTime.Now;
                SetPhase(HarvestPhase.ClearBeforeCraft, "Interrupted by threat/degen — clearing");
                return MechanicResult.InProgress;
            }

            // Wait for async inventory fallback task if it's still clicking
            if (IsInventoryCraftBusy)
            {
                _wasInventoryCraftRunning = true;
                Status = $"Applying {_pendingOrb} from inventory...";
                return MechanicResult.InProgress;
            }
            if (_wasInventoryCraftRunning)
            {
                // Start the full state-change timeout AFTER the async inventory click actually finished
                _wasInventoryCraftRunning = false;
                _phaseStartTime = DateTime.Now;
            }

            // Check whether real state changed (Identified / Rarity / ModsHash / Label text / Orb stack count)
            var currentState = ReadChestState(gc, _chest, settings);
            int currentOrbCount = _pendingOrb != HarvestOrbType.None
                ? StashSystem.CountInventoryItems(gc, GetOrbPath(_pendingOrb))
                : _orbCountBeforeCraft;

            // Wait for the chest's actual memory/label signature to update rather than triggering
            // prematurely on orb-count drop (orb consumption arrives before chest mods refresh, AND
            // ExileCore's "Too many items in inventory, breaking" can temporarily read a truncated/0 count!).
            // Only accept the orb-count fallback when EXACTLY 1 orb was consumed AND >= 750ms elapsed.
            bool chestSignatureChanged = _snapshotBeforeCraft == null
                                         || !currentState.EqualsSignature(_snapshotBeforeCraft);
            int orbDelta = _orbCountBeforeCraft - currentOrbCount;
            bool orbSpentAndSettled = orbDelta == 1
                                      && (DateTime.Now - _phaseStartTime).TotalMilliseconds >= 750.0;
            bool stateChanged = chestSignatureChanged || orbSpentAndSettled;

            if (stateChanged)
            {
                if (_craftChangeDetectedAt == DateTime.MinValue)
                {
                    _craftChangeDetectedAt = DateTime.Now;
                    if (_pendingOrbCountsAsRoll)
                        _rollsUsed++;
                    _orbRetries = 0;
                    ctx.Log($"[Harvest] {_pendingOrb} applied → Rarity={currentState.Rarity}, Id={currentState.IsIdentified}, " +
                            $"Match={currentState.MatchedTargetMod ?? "none"}, Rolls={_rollsUsed}/{settings.MaxRollAttempts.Value}" +
                            (chestSignatureChanged ? "" : " (label refresh pending)"));
                }

                // Wait briefly for label height & icon row to finish re-laying out before next lookup
                if ((DateTime.Now - _craftChangeDetectedAt).TotalMilliseconds < PostCraftUiSettleMs)
                {
                    Status = $"Waiting for label layout update after {_pendingOrb}...";
                    return MechanicResult.InProgress;
                }

                _pendingOrb = HarvestOrbType.None;
                _pendingOrbCountsAsRoll = false;
                _snapshotBeforeCraft = null;
                SetPhase(HarvestPhase.CraftQuickUse, "Evaluating updated Sacred Flora");
                return MechanicResult.InProgress;
            }

            // Timed out without seeing any change
            if ((DateTime.Now - _phaseStartTime).TotalMilliseconds >= CraftChangeTimeoutMs)
            {
                _orbRetries++;
                _quickUseIndexCache.Remove(_pendingOrb);
                var diag = _lastDiagNote;
                _lastDiagNote = null;
                ctx.Log($"[Harvest] No state change after {_pendingOrb} (retry {_orbRetries}/{MaxOrbRetriesPerStep}){(diag != null ? " — " + diag : "")}");

                // Retry once after clearing cached quick-use coordinates before trying inventory fallback.
                if (_orbRetries < MaxOrbRetriesPerStep && string.IsNullOrEmpty(_probedSignature))
                {
                    SetPhase(HarvestPhase.CraftQuickUse, $"Retrying {_pendingOrb}...");
                    return MechanicResult.InProgress;
                }

                // Retries exhausted: try inventory fallback once if we haven't already used it
                if (settings.UseInventoryFallback.Value && !IsInventoryOpen(gc) && _orbRetries == MaxOrbRetriesPerStep && string.IsNullOrEmpty(_probedSignature))
                {
                    ctx.Log($"[Harvest] Quick-use {_pendingOrb} produced no change — trying inventory fallback");
                    SetPhase(HarvestPhase.CraftInventoryFallback, $"Fallback: applying {_pendingOrb} from inventory");
                    return MechanicResult.InProgress;
                }

                // Give up on crafting to avoid looping forever
                ctx.Log($"[Harvest] Crafting stalled on {_pendingOrb} — moving on");
                _orbRetries = 0;
                if (settings.OpenIfRollLimitReached.Value)
                {
                    SetPhase(HarvestPhase.CloseInventoryBeforeActivate, "Craft stalled — activating as-is");
                    return MechanicResult.InProgress;
                }
                EnsureInventoryClosed(gc);
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Abandoned, "Craft stalled — skipping");
                return MechanicResult.Abandoned;
            }

            Status = $"Waiting for {_pendingOrb} effect...";
            return MechanicResult.InProgress;
        }

        private MechanicResult TickCraftInventoryFallback(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Mechanics.Harvest;

            if (_chest == null)
            {
                EnsureInventoryClosed(gc);
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Failed, "Chest lost in inventory fallback");
                return MechanicResult.Failed;
            }

            if (IsChestOpened(_chest, allowUntargetableFallback: false))
            {
                EnsureInventoryClosed(gc);
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.WaitForEncounter, "Chest opened — waiting for waves");
                return MechanicResult.InProgress;
            }

            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat)
            {
                EnsureInventoryClosed(gc);
                _lastCalmTime = DateTime.Now;
                SetPhase(HarvestPhase.ClearBeforeCraft, "Interrupted by monsters — clearing");
                return MechanicResult.InProgress;
            }

            if (IsInventoryCraftBusy)
            {
                Status = $"Applying {_pendingOrb} from inventory...";
                return MechanicResult.InProgress;
            }

            // Open inventory first
            if (!IsInventoryOpen(gc))
            {
                if (CanClick() && BotInput.PressKey(Keys.I))
                {
                    _lastClickTime = DateTime.Now;
                    Status = "Opening inventory for fallback craft";
                }
                return MechanicResult.InProgress;
            }

            // Find the orb slot inside player inventory
            var orbPos = FindInventoryOrbAbsPos(gc, GetOrbPath(_pendingOrb));
            if (orbPos == null)
            {
                EnsureInventoryClosed(gc);
                ctx.Log($"[Harvest] Fallback: {_pendingOrb} not found in inventory");
                if (settings.OpenIfRollLimitReached.Value)
                {
                    SetPhase(HarvestPhase.CloseInventoryBeforeActivate, $"Out of {_pendingOrb} — activating as-is");
                    return MechanicResult.InProgress;
                }
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Abandoned, $"Out of {_pendingOrb}");
                return MechanicResult.Abandoned;
            }

            // Find chest click target on screen and ensure InventoryPanel doesn't cover it
            if (!TryGetChestFallbackClickPos(gc, _chest, out var chestAbsPos))
            {
                EnsureInventoryClosed(gc);
                ctx.Log("[Harvest] Fallback: chest covered by inventory panel or off-screen — cannot apply orb safely");
                if (settings.OpenIfRollLimitReached.Value)
                {
                    SetPhase(HarvestPhase.CloseInventoryBeforeActivate, "Chest covered by inventory — activating as-is");
                    return MechanicResult.InProgress;
                }
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                SetPhase(HarvestPhase.Abandoned, "Chest covered by inventory");
                return MechanicResult.Abandoned;
            }

            if (!CanClick())
                return MechanicResult.InProgress;

            _inventoryCraftRunning = true;
            _lastClickTime = DateTime.Now;
            _craftChangeDetectedAt = DateTime.MinValue;
            _orbCountBeforeCraft = StashSystem.CountInventoryItems(gc, GetOrbPath(_pendingOrb));
            _snapshotBeforeCraft = ReadChestState(gc, _chest, settings);

            ctx.Log($"[Harvest] Fallback: RightClick {_pendingOrb} -> LeftClick Sacred Flora");
            _inventoryCraftTask = DoInventoryOrbApplyAsync(gc, orbPos.Value, chestAbsPos);
            SetPhase(HarvestPhase.WaitForCraftChange, $"Fallback applying {_pendingOrb}...");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickCloseInventoryBeforeActivate(BotContext ctx)
        {
            var gc = ctx.Game;

            if (HasItemOnCursor(gc) || IsInventoryOpen(gc))
            {
                EnsureInventoryClosed(gc);
                Status = "Closing inventory / clearing cursor before activation";
                return MechanicResult.InProgress;
            }

            SetPhase(HarvestPhase.ClickToActivate, "Activating chest");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickClickToActivate(BotContext ctx)
        {
            var gc = ctx.Game;

            if (_chest == null || IsChestOpened(_chest))
            {
                _encounterOpenedAt = DateTime.Now;
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.WaitForEncounter, "Chest activated — waiting for Sacred Fauna");
                return MechanicResult.InProgress;
            }

            // Safety check: make sure inventory & cursor are clear
            if (IsInventoryOpen(gc) || HasItemOnCursor(gc))
            {
                SetPhase(HarvestPhase.CloseInventoryBeforeActivate, "Clearing UI before activation");
                return MechanicResult.InProgress;
            }

            // Defend if attacked
            ctx.Combat.SuppressTargetedSkills = false;
            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat)
            {
                MoveForCombat(ctx);
                Status = $"[Combat] Clearing stragglers before activate ({ctx.Combat.NearbyMonsterCount})";
                return MechanicResult.InProgress;
            }

            // If combat/dodge pushed us away from the chest, re-approach before attempting clicks
            var playerGridAct = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            _chestGridPos = new Vector2(_chest.GridPosNum.X, _chest.GridPosNum.Y);
            var actDist = Vector2.Distance(playerGridAct, _chestGridPos);
            if (actDist > ApproachRangeGrid + 10f && _reapproachCount < MaxReapproaches)
            {
                _reapproachCount++;
                _activateUnclickableSince = DateTime.MinValue;
                ctx.Log($"[Harvest] Drifted {actDist:F0}g away from chest before activate — re-approaching ({_reapproachCount}/{MaxReapproaches})");
                SetPhase(HarvestPhase.NavigateToChest, "Re-approaching chest to activate");
                return MechanicResult.InProgress;
            }

            // Stop movement and release held keys cleanly before clicking chest
            if (ctx.Navigation.IsNavigating || BotInput.IsMovementActive || BotInput.HasHeldKeys)
            {
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                BotInput.StopMovement();
                if (BotInput.HasHeldKeys)
                    BotInput.ReleaseAllKeys();
                Status = "Settling before activating chest...";
                return MechanicResult.InProgress;
            }

            if (!CanClick())
                return MechanicResult.InProgress;

            if (_activateClickAttempts >= MaxActivateClicks)
            {
                if (_chestId != 0) _handledEntityIds.Add(_chestId);
                ctx.Log($"[Harvest] Failed to activate chest {_chestId} after {MaxActivateClicks} clicks");
                SetPhase(HarvestPhase.Failed, "Failed: too many activation clicks");
                return MechanicResult.Failed;
            }

            // Alternate between clicking the chest's top title header (avoiding quick-use currency icons)
            // and clicking the 3D chest entity directly so trees/corpses never block activation.
            bool clicked = false;
            if (_activateClickAttempts % 2 == 0 && TryGetChestTitleHeaderAbsCenter(gc, _chest, out var headerCenter))
            {
                clicked = BotInput.ClickUiFast(headerCenter);
            }
            if (!clicked)
            {
                clicked = BotInput.ClickEntity(gc, _chest);
            }

            if (clicked)
            {
                _activateClickAttempts++;
                _activateUnclickableSince = DateTime.MinValue;
                _lastClickTime = DateTime.Now;
                Status = $"Activating {(_isSpecimen ? "Sacred Specimen" : "Sacred Flora")} (attempt {_activateClickAttempts})";
                ctx.Log($"[Harvest] Clicking to activate chest {_chestId} (attempt {_activateClickAttempts})");
            }
            else
            {
                if (_activateUnclickableSince == DateTime.MinValue)
                    _activateUnclickableSince = DateTime.Now;
                var unclickableSec = (DateTime.Now - _activateUnclickableSince).TotalSeconds;
                if (unclickableSec >= 2.5 && _reapproachCount < MaxReapproaches)
                {
                    _reapproachCount++;
                    _activateUnclickableSince = DateTime.MinValue;
                    ctx.Log($"[Harvest] Chest {_chestId} unclickable/off-screen for {unclickableSec:F1}s (dist={actDist:F0}g) — re-approaching");
                    SetPhase(HarvestPhase.NavigateToChest, "Chest off-screen — re-approaching");
                    return MechanicResult.InProgress;
                }
                if (unclickableSec >= 6.0)
                {
                    ctx.Log($"[Harvest] Chest {_chestId} remained unclickable for {unclickableSec:F1}s — failing fast for retry/skip");
                    SetPhase(HarvestPhase.Failed, "Failed: chest unclickable/off-screen");
                    return MechanicResult.Failed;
                }
                ctx.Navigation.MoveToward(gc, _chestGridPos);
                Status = $"Repositioning to click chest ({actDist:F0}g, {unclickableSec:F1}s)";
            }

            return MechanicResult.InProgress;
        }

        private MechanicResult TickWaitForEncounter(BotContext ctx)
        {
            var gc = ctx.Game;
            bool isRanged = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
            ctx.Navigation.SuppressDashForSpeed = isRanged;

            ctx.Combat.SuppressTargetedSkills = false;
            ctx.Combat.Tick(ctx);

            if (ctx.Combat.InCombat || TryFindNearestHostileNearChest(gc, out _))
            {
                MoveForCombat(ctx);
                _lastCombatTime = DateTime.Now;
                SetPhase(HarvestPhase.Fighting, _isSpecimen
                    ? "Fighting Harvest Boss!"
                    : "Fighting Sacred Fauna waves!");
                ctx.Log($"[Harvest] Encounter combat started ({(_isSpecimen ? "Sacred Specimen Boss" : "Sacred Fauna")})");
                return MechanicResult.InProgress;
            }

            // If chest still isn't opened after 2s, go back and click again
            if (_chest != null && !IsChestOpened(_chest) && (DateTime.Now - _phaseStartTime).TotalSeconds > 2.0)
            {
                SetPhase(HarvestPhase.ClickToActivate, "Chest not opened yet — clicking again");
                return MechanicResult.InProgress;
            }

            // Once opened, Sacred Flora roots spread and spawn monsters within ~2-5s; timeout safely after 8s
            if (_encounterOpenedAt == DateTime.MinValue)
                _encounterOpenedAt = DateTime.Now;

            var waitElapsed = (DateTime.Now - _encounterOpenedAt).TotalSeconds;

            // Keep utility/life flasks active while roots erupt so unlabelled spawn AoE / GrubHole
            // cannot one-shot a ranged character while mobs are still untargetable (mobs=[]).
            if (waitElapsed >= 1.2 || ctx.Combat.EffectiveHpPercent < 0.88f || ctx.Threat.IsStandingInGroundDegen)
                ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);

            // Ranged builds: immediately back off to a wide 50g stand-off distance from the chest
            // Back off from the chest while Sacred Fauna erupt so delayed spawn AoE / GrubHole
            // cannot one-shot us while mobs are still untargetable (mobs=[]):
            // Ranged holds 54g+, melee steps back to 28g+ (safe outside center eruption, instant engage on spawn).
            float desiredChestDist = isRanged ? 54f : 28f;
            if (_chestGridPos != Vector2.Zero)
            {
                var pGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                float distToChest = Vector2.Distance(pGrid, _chestGridPos);
                bool inSpawnHazard = ctx.Threat.IsStandingInGroundDegen || ctx.Threat.IsPointInHazard(pGrid, 6f);
                if (distToChest < desiredChestDist || inSpawnHazard)
                {
                    var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
                    var away = pGrid - _chestGridPos;
                    if (away.LengthSquared() < 1f) away = new Vector2(1f, 0f);
                    away = Vector2.Normalize(away);
                    var opt = new TacticalSafety.EvalOptions
                    {
                        PlayerPos = pGrid,
                        PreferredDir = away,
                        HazardCenter = _chestGridPos,
                        MobAvoidanceWeight = 1.6f,
                        HazardWeight = 3.0f,
                        RequireWalkLos = true,
                        MinWalkCell = 2,
                    };
                    float searchDist = isRanged
                        ? Math.Clamp(62f - distToChest + 8f, 22f, 50f)
                        : Math.Clamp(32f - distToChest + 6f, 14f, 28f);
                    var safeStand = TacticalSafety.FindSafestSpot(
                        pfGrid, ctx.Threat, ctx.Threat.NearbyMobPositions, searchDist, in opt);
                    if (safeStand.HasValue)
                    {
                        ctx.Combat.ForceReleaseChannel();
                        bool blinked = false;
                        if (isRanged && (distToChest < 48f || inSpawnHazard))
                        {
                            MovementSkillInfo? escapeSkill = null;
                            foreach (var ms in ctx.Navigation.MovementSkills)
                            {
                                if (!SafeSkillHelper.CanBeUsed(ms.ActorSkill, fallback: false)) continue;
                                if (SafeSkillHelper.IsOnCooldown(ms.ActorSkill)) continue;
                                // STRICTLY instant blink (Q) only — never freeze on non-instant Blink Arrow (W) during Harvest spawn!
                                if (SafeSkillHelper.IsInstant(ms.ActorSkill)) { escapeSkill = ms; break; }
                            }
                            if (escapeSkill != null)
                            {
                                var winRect = gc.Window.GetWindowRectangle();
                                var scr = NavigationSystem.ClampWalkScreenPoint(
                                    Pathfinding.GridToScreen(gc, safeStand.Value), winRect.Width, winRect.Height);
                                var absPos = new Vector2(winRect.X + scr.X, winRect.Y + scr.Y);
                                bool isInst = SafeSkillHelper.IsInstant(escapeSkill.ActorSkill);
                                if (BotInput.ForceCursorPressKey(absPos, escapeSkill.Key, instantSkill: isInst))
                                {
                                    escapeSkill.LastUsedAt = DateTime.Now;
                                    blinked = true;
                                }
                            }
                        }
                        if (!blinked)
                            ctx.Navigation.MoveToward(gc, safeStand.Value);
                    }
                    else
                    {
                        // Fallback if FindSafestSpot returns null (e.g. roots/obstacles blocking LOS):
                        // always step straight away from the Sacred Flora instead of standing in spawn range.
                        float fbDist = isRanged
                            ? Math.Clamp(56f - distToChest + 8f, 18f, 34f)
                            : Math.Clamp(30f - distToChest + 6f, 12f, 22f);
                        var fallbackSpot = pGrid + away * fbDist;
                        ctx.Navigation.MoveToward(gc, fallbackSpot);
                    }
                }
                else if (isRanged && waitElapsed >= 1.0 && (DateTime.Now - _lastClickTime).TotalMilliseconds >= 1100.0)
                {
                    // Gentle lateral orbit at 42-50g while roots erupt so delayed invisible Harvest spawn AoE
                    // / GrubHoles aimed at our previous spot cannot one-shot a stationary ranged character.
                    var away = Vector2.Normalize(pGrid - _chestGridPos);
                    var perp = new Vector2(-away.Y, away.X);
                    if (((int)waitElapsed % 2) == 1) perp = -perp;
                    var orbitSpot = pGrid + perp * 14f;
                    var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
                    if (pfGrid == null || Pathfinding.HasLineOfSight(pfGrid, pGrid, orbitSpot))
                    {
                        ctx.Navigation.MoveToward(gc, orbitSpot);
                        _lastClickTime = DateTime.Now;
                    }
                }
            }

            bool dormantEmerging = HasDormantHarvestMonstersNearChest(gc);
            float effectiveTimeout = dormantEmerging ? WaitDormantMaxSeconds : WaitEncounterTimeoutSeconds;
            if (waitElapsed >= effectiveTimeout)
            {
                ctx.Log($"[Harvest] No monsters appeared within {effectiveTimeout:F0}s after opening — moving to loot");
                _lootStartTime = DateTime.Now;
                _lastLootScan = DateTime.MinValue;
                _lootConsecutiveFailures = 0;
                SetPhase(HarvestPhase.Looting, "No active monsters — sweeping loot");
                return MechanicResult.InProgress;
            }

            Status = dormantEmerging
                ? $"Waiting for emerging Sacred Fauna ({waitElapsed:F1}s)"
                : $"Waiting for {(_isSpecimen ? "Harvest Boss" : "Sacred Fauna")} spawn ({waitElapsed:F1}s)";
            return MechanicResult.InProgress;
        }

        private MechanicResult TickFighting(BotContext ctx)
        {
            var gc = ctx.Game;
            ctx.Navigation.SuppressDashForSpeed = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
            ctx.Combat.SuppressTargetedSkills = false;
            TickCombatLeashed(ctx, approaching: false);

            if (ctx.Combat.InCombat)
            {
                _dormantWaitStartedAt = DateTime.MinValue;
                if (ctx.Combat.EffectiveHpPercent < 0.86f || ctx.Combat.NearbyMonsterCount >= 2)
                    ctx.Combat.TickFlasks(gc, ctx.Settings.Build, forceUtility: true);
                MoveForCombat(ctx);
                _lastCombatTime = DateTime.Now;
                Status = $"[Combat] Fighting {(_isSpecimen ? "Harvest Boss" : "Sacred Fauna")} ({ctx.Combat.NearbyMonsterCount} nearby)";
                return MechanicResult.InProgress;
            }

            if (TryFindNearestHostileNearChest(gc, out var hostilePos))
            {
                _dormantWaitStartedAt = DateTime.MinValue;
                MoveTowardTargetSmart(ctx, hostilePos);
                _lastCombatTime = DateTime.Now;
                Status = $"[Combat] Closing in on {(_isSpecimen ? "Harvest Boss" : "Sacred Fauna")}";
                return MechanicResult.InProgress;
            }

            // Do NOT enter Looting while burrowed/emerging Sacred Fauna are still surfacing —
            // capped at 8s so permanently-burrowed/untargetable mobs never stall Fighting for 120s!
            if (HasDormantHarvestMonstersNearChest(gc))
            {
                if (_dormantWaitStartedAt == DateTime.MinValue)
                    _dormantWaitStartedAt = DateTime.Now;
                double dormantSec = (DateTime.Now - _dormantWaitStartedAt).TotalSeconds;
                if (dormantSec < 8.0)
                {
                    _lastCombatTime = DateTime.Now;
                    Status = $"[Combat] Waiting for burrowed Sacred Fauna ({dormantSec:F1}s/8s)";
                    return MechanicResult.InProgress;
                }
            }
            else
            {
                _dormantWaitStartedAt = DateTime.MinValue;
            }

            // Sacred Flora spawns waves — wait 3.5s of calm before assuming all waves are cleared
            var calmSeconds = (DateTime.Now - _lastCombatTime).TotalSeconds;
            if (calmSeconds < CombatClearCalmSeconds)
            {
                Status = $"[Combat] Waiting for next wave / clear ({calmSeconds:F1}s / {CombatClearCalmSeconds:F1}s)";
                return MechanicResult.InProgress;
            }

            _lootStartTime = DateTime.Now;
            _lastLootScan = DateTime.MinValue;
            _lootConsecutiveFailures = 0;
            _returnedToTreeForLoot = false;
            _postDodgeLootReturnDone = false;
            SetPhase(HarvestPhase.Looting, "Waves cleared — looting Lifeforce & drops");
            ctx.Log("[Harvest] Encounter combat cleared — starting loot sweep");
            return MechanicResult.InProgress;
        }

        private MechanicResult TickLooting(BotContext ctx)
        {
            var gc = ctx.Game;
            var settings = ctx.Settings.Mechanics.Harvest;
            var elapsed = (DateTime.Now - _lootStartTime).TotalSeconds;

            // Keep combat active in case late wave/stragglers appear or burrowers begin emerging
            ctx.Combat.SuppressTargetedSkills = false;
            TickCombatLeashed(ctx, approaching: false);
            bool dormantTooLong = _dormantWaitStartedAt != DateTime.MinValue &&
                                  (DateTime.Now - _dormantWaitStartedAt).TotalSeconds >= 8.0;
            if (ctx.Combat.InCombat || TryFindNearestHostileNearChest(gc, out _) ||
                (!dormantTooLong && HasDormantHarvestMonstersNearChest(gc)))
            {
                if (ctx.Interaction.IsBusy)
                    ctx.Interaction.Cancel(gc);
                if (ctx.Combat.InCombat)
                    MoveForCombat(ctx);
                _lastCombatTime = DateTime.Now;
                _lootStartTime = DateTime.Now;
                SetPhase(HarvestPhase.Fighting, "Late Harvest wave detected — back to combat");
                return MechanicResult.InProgress;
            }

            if ((DateTime.Now - _lastLootScan).TotalMilliseconds >= 60)
            {
                ctx.Loot.Scan(gc);
                _lastLootScan = DateTime.Now;
            }

            if (ctx.Interaction.IsBusy)
            {
                var result = ctx.Interaction.Tick(gc);
                if (result == InteractionResult.Succeeded && _pendingLootName != null)
                {
                    ctx.LootTracker.RecordItem(_pendingLootName, _pendingLootValue, _pendingLootId);
                    if (_pendingLootId > 0)
                        ctx.Loot.MarkFailed(_pendingLootId, "picked up");
                    ctx.Log($"[Harvest] Picked up: {_pendingLootName} ({_pendingLootValue:F0}c)");
                    _pendingLootName = null;
                    _lootConsecutiveFailures = 0;
                    _lootStartTime = DateTime.Now;
                    ctx.Loot.Scan(gc);
                    _lastLootScan = DateTime.Now;
                }
                else if (result == InteractionResult.Failed && _pendingLootId > 0)
                {
                    var failReason = string.IsNullOrWhiteSpace(ctx.Interaction.LastFailReason)
                        ? "harvest loot failed"
                        : ctx.Interaction.LastFailReason;
                    ctx.Loot.MarkFailed(_pendingLootId, failReason);
                    _pendingLootName = null;
                    _lootConsecutiveFailures++;
                    if (_lootConsecutiveFailures >= MaxLootConsecutiveFailures)
                    {
                        if (_chestId != 0)
                        {
                            _handledEntityIds.Add(_chestId);
                            _rememberedChests.Remove(_chestId);
                            MarkChestPositionHandled(_chestGridPos);
                        }
                        ctx.Log($"[Harvest] Ending loot sweep early after {_lootConsecutiveFailures} consecutive failures (last: {failReason})");
                        SetPhase(HarvestPhase.Complete, "Harvest loot sweep finished (inventory full / unreachable)");
                        return MechanicResult.Complete;
                    }
                    ctx.Loot.Scan(gc);
                    _lastLootScan = DateTime.Now;
                }
                if (ctx.Interaction.IsBusy)
                {
                    Status = $"Looting ({elapsed:F1}s)";
                    return MechanicResult.InProgress;
                }
            }

            if (ctx.Loot.HasLootNearby)
            {
                var (_, candidate) = ctx.Loot.PickupNext(ctx.Interaction, ctx.Navigation);
                if (candidate != null && ctx.Interaction.IsBusy)
                {
                    _pendingLootId = candidate.Entity.Id;
                    _pendingLootName = candidate.ItemName;
                    _pendingLootValue = candidate.ChaosValue;
                    Status = $"Picking up: {candidate.ItemName}";
                    return MechanicResult.InProgress;
                }
            }

            // PoE 3.30.0d: all Lifeforce drops centrally at the Sacred Flora tree base at encounter end.
            // Ranged builds wait a 1.5s on-death safety buffer before walking back; melee builds already
            // standing near the tree use a brief 0.4s buffer so loot completes cleanly at ~3s instead of capping.
            if (!_returnedToTreeForLoot && _chestGridPos != Vector2.Zero && gc.Player != null)
            {
                var pGridLoot = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                float distToTree = Vector2.Distance(pGridLoot, _chestGridPos);
                bool isRangedLoot = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
                double bufferSec = isRangedLoot ? 1.5 : 0.4;
                if (elapsed < bufferSec)
                {
                    Status = $"Post-kill safety buffer before tree loot ({elapsed:F1}s)";
                    return MechanicResult.InProgress;
                }
                if (distToTree <= 26f)
                {
                    _returnedToTreeForLoot = true;
                    _lootStartTime = DateTime.Now;
                    _lastLootScan = DateTime.MinValue; // force immediate rescan at tree base
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    Status = "At Sacred Flora base — scanning Lifeforce";
                    return MechanicResult.InProgress;
                }
                if (elapsed < 6.0)
                {
                    MoveTowardTargetSmart(ctx, _chestGridPos);
                    Status = $"Returning to Sacred Flora base for Lifeforce ({distToTree:F0}g)";
                    return MechanicResult.InProgress;
                }
                _returnedToTreeForLoot = true;
            }

            // Post-dodge recovery: if a P0 DODGE pushed the player away from the Sacred Flora tree after
            // looting started, return once and rescan so remaining Lifeforce/Threads are never left behind.
            if (_returnedToTreeForLoot && !_postDodgeLootReturnDone && _chestGridPos != Vector2.Zero && gc.Player != null)
            {
                float distAfterDodge = Vector2.Distance(gc.Player.GridPosNum, _chestGridPos);
                if (distAfterDodge > 26f)
                {
                    MoveTowardTargetSmart(ctx, _chestGridPos);
                    Status = $"Returning to tree after dodge ({distAfterDodge:F0}g)";
                    return MechanicResult.InProgress;
                }
                _postDodgeLootReturnDone = true;
                _lootStartTime = DateTime.Now;
                _lastLootScan = DateTime.MinValue;
                ctx.Loot.Scan(gc);
                Status = "Re-scanning Lifeforce after dodge";
                return MechanicResult.InProgress;
            }

            // Never exit on LootSweepSeconds while visible loot candidates remain (20s hard cap still applies)
            if (!ctx.Loot.HasLootNearby && elapsed >= settings.LootSweepSeconds.Value)
            {
                if (_chestId != 0)
                {
                    _handledEntityIds.Add(_chestId);
                    _rememberedChests.Remove(_chestId);
                    MarkChestPositionHandled(_chestGridPos);
                }
                SetPhase(HarvestPhase.Complete, "Harvest encounter complete");
                ctx.Log($"[Harvest] Completed {(_isSpecimen ? "Sacred Specimen" : $"{_colour} Sacred Flora")} (id={_chestId})");
                return MechanicResult.Complete;
            }

            Status = $"Looting ({elapsed:F1}s / {settings.LootSweepSeconds.Value:F1}s)";
            return MechanicResult.InProgress;
        }

        // ══════════════════════════════════════════════════════════════
        // Crafting Decision Logic
        // ══════════════════════════════════════════════════════════════

        private enum CraftDecision
        {
            ApplyOrb,
            Activate,
            Abandon,
        }

        private CraftDecision DecideCraftAction(
            BotContext ctx,
            ChestStateSnapshot state,
            BotSettings.HarvestMechanicSettings settings,
            out HarvestOrbType orbToUse,
            out bool countsAsRoll,
            out string reason)
        {
            orbToUse = HarvestOrbType.None;
            countsAsRoll = false;

            // 1. Unidentified -> Scroll of Wisdom
            if (!state.IsIdentified)
            {
                orbToUse = HarvestOrbType.Wisdom;
                reason = "Unidentified -> Scroll of Wisdom";
                return CraftDecision.ApplyOrb;
            }

            // 2. Unique -> never touch, activate immediately
            if (state.Rarity == ItemRarity.Unique)
            {
                reason = "Unique rarity";
                return CraftDecision.Activate;
            }

            // 3. Normal (white) -> Orb of Alchemy
            if (state.Rarity == ItemRarity.Normal)
            {
                orbToUse = HarvestOrbType.Alchemy;
                reason = "Normal -> Orb of Alchemy";
                return CraftDecision.ApplyOrb;
            }

            // 4. Magic (blue) -> Orb of Scouring (next step becomes Normal -> Alchemy)
            if (state.Rarity == ItemRarity.Magic)
            {
                orbToUse = HarvestOrbType.Scouring;
                reason = "Magic -> Orb of Scouring";
                return CraftDecision.ApplyOrb;
            }

            // 5. Rare (yellow) -> ALWAYS ban "of Wisps" (2000-4000 Wildwood Wisps = lethal on glass-cannon)
            if (state.HasBannedWispsMod && !settings.ModWisps.Value)
            {
                int safetyCap = settings.MaxRollAttempts.Value + 2;
                if (_rollsUsed >= safetyCap)
                {
                    reason = $"Banned 'of Wisps' remained after {safetyCap} safety rolls — abandoning";
                    return CraftDecision.Abandon;
                }
                countsAsRoll = true;
                if (string.Equals(settings.RollMethod.Value, "Scour + Alch", StringComparison.OrdinalIgnoreCase))
                {
                    orbToUse = HarvestOrbType.Scouring;
                    reason = $"Rerolling lethal 'of Wisps' ({_rollsUsed + 1}/{safetyCap}, Scour + Alch)";
                }
                else
                {
                    orbToUse = HarvestOrbType.Chaos;
                    reason = $"Rerolling lethal 'of Wisps' ({_rollsUsed + 1}/{safetyCap}, Chaos Orb)";
                }
                return CraftDecision.ApplyOrb;
            }

            // 6. Rare (yellow) without Wisps -> check target mods
            if (!string.IsNullOrEmpty(state.MatchedTargetMod))
            {
                reason = $"Hit target mod: {state.MatchedTargetMod}";
                return CraftDecision.Activate;
            }

            // No target mod yet — check roll limit
            if (_rollsUsed >= settings.MaxRollAttempts.Value)
            {
                reason = settings.MaxRollAttempts.Value == 0
                    ? "Upgraded to Rare (MaxRollAttempts=0)"
                    : $"Roll limit reached ({_rollsUsed}/{settings.MaxRollAttempts.Value})";
                return settings.OpenIfRollLimitReached.Value
                    ? CraftDecision.Activate
                    : CraftDecision.Abandon;
            }

            // Reroll Rare using configured method
            countsAsRoll = true;
            if (string.Equals(settings.RollMethod.Value, "Scour + Alch", StringComparison.OrdinalIgnoreCase))
            {
                orbToUse = HarvestOrbType.Scouring;
                reason = $"Rare roll {_rollsUsed + 1}/{settings.MaxRollAttempts.Value} (Scour + Alch)";
            }
            else
            {
                orbToUse = HarvestOrbType.Chaos;
                reason = $"Rare roll {_rollsUsed + 1}/{settings.MaxRollAttempts.Value} (Chaos Orb)";
            }
            return CraftDecision.ApplyOrb;
        }

        // ══════════════════════════════════════════════════════════════
        // Quick-Use Currency Button Discovery (ClickIt LabelActionButtons + Fallback)
        // ══════════════════════════════════════════════════════════════

        /// <summary>
        /// Reads PoE 3.30's action button tooltip title directly from memory (button.Tooltip[0][0]),
        /// matching ClickIt's LabelActionButtons.ReadTitle ("Scroll of Wisdom", "Orb of Scouring",
        /// "Orb of Alchemy", "Chaos Orb"). Returns null if tooltip is not yet populated.
        /// </summary>
        private static string? ReadQuickUseButtonTitle(Element? button)
        {
            if (button == null) return null;
            try
            {
                var tip = button.Tooltip;
                if (tip?.Children != null && tip.Children.Count > 0)
                {
                    var body = tip.Children[0];
                    if (body?.Children != null && body.Children.Count > 0)
                    {
                        var title = body.Children[0];
                        var plain = title?.TextNoTags?.Trim();
                        if (!string.IsNullOrWhiteSpace(plain)) return plain;
                        var raw = title?.Text?.Trim();
                        if (!string.IsNullOrWhiteSpace(raw)) return raw;
                    }
                }
            }
            catch { }
            return null;
        }

        private static Element? GetActionRow(Element? labelRoot, int sectionIndex)
        {
            if (labelRoot?.Children == null || sectionIndex < 0 || sectionIndex >= labelRoot.Children.Count)
                return null;
            var section = labelRoot.Children[sectionIndex];
            if (section == null || !section.IsVisible) return null;
            if (section.Children == null || section.Children.Count == 0) return null;
            var row = section.Children[0];
            return row != null && row.IsVisible ? row : null;
        }

        private static Element? FindQuickUseOrbButton(
            GameController gc,
            Entity chest,
            HarvestOrbType orb,
            bool isIdentified = true)
        {
            var label = FindChestLabel(gc, chest);
            if (label == null || !label.IsVisible) return null;

            var windowRect = gc.Window.GetWindowRectangle();

            // 0. PRIMARY (PoE 3.30 exact tree from ClickIt/LabelActionButtons):
            //    Action buttons live directly at label[1][0][i] (alternate: label[2][0][i]),
            //    with tooltip titles at button.Tooltip[0][0].TextNoTags — instant 0ms match!
            foreach (int sectionIdx in new[] { 1, 2 })
            {
                var row = GetActionRow(label, sectionIdx);
                var rowChildren = row?.Children;
                if (rowChildren == null || rowChildren.Count == 0 || rowChildren.Count > 32)
                    continue;

                foreach (var btn in rowChildren)
                {
                    if (btn == null || !btn.IsVisible) continue;
                    var rect = btn.GetClientRect();
                    if (rect.Width < 8f || rect.Height < 8f ||
                        rect.Center.X < 4f || rect.Center.Y < 4f ||
                        rect.Center.X > windowRect.Width - 4f || rect.Center.Y > windowRect.Height - 4f)
                        continue;

                    var directTitle = ReadQuickUseButtonTitle(btn);
                    if (!string.IsNullOrEmpty(directTitle) && MatchesOrbTooltip(directTitle, orb))
                        return btn;

                    if (ScoreElementForOrb(btn, orb) > 0)
                        return btn;
                }
            }

            // 1. Generic deep-walk fallback if a future PoE patch moves the action row
            var labelRect = label.GetClientRect();
            Element? bestMatch = null;
            float bestArea = float.MaxValue;
            int bestScore = 0;

            // Track icon-sized candidates in the bottom icon row (for single-icon Unidentified Wisdom fallback)
            var bottomRowIcons = new List<(Element El, float Area)>();

            void Visit(Element el, int depth)
            {
                if (el == null || depth > 8) return;
                if (!el.IsVisible) return;

                // Never match the root label container itself
                if (depth > 0)
                {
                    var rect = el.GetClientRect();
                    bool iconSized = rect.Width >= 10 && rect.Width <= 110 &&
                                     rect.Height >= 10 && rect.Height <= 110 &&
                                     rect.Center.X >= 0 && rect.Center.Y >= 0 &&
                                     rect.Center.X <= windowRect.Width &&
                                     rect.Center.Y <= windowRect.Height;

                    if (iconSized)
                    {
                        // Square-ish icon sitting in the lower section of the label (supports 800x600 14px icons)
                        bool squareIsh = MathF.Abs(rect.Width - rect.Height) <= MathF.Max(rect.Width, rect.Height) * 0.55f;
                        if (squareIsh && rect.Width >= 12 && rect.Width <= 72 &&
                            rect.Center.Y >= labelRect.Top + labelRect.Height * 0.55f)
                        {
                            bottomRowIcons.Add((el, rect.Width * rect.Height));
                        }

                        int score = ScoreElementForOrb(el, orb);
                        if (score > 0)
                        {
                            float area = rect.Width * rect.Height;
                            // Prefer higher confidence match; tie-break by tightest icon rect
                            if (score > bestScore || (score == bestScore && area < bestArea))
                            {
                                bestScore = score;
                                bestArea = area;
                                bestMatch = el;
                            }
                        }
                    }
                }

                var children = el.Children;
                if (children == null) return;
                for (int i = 0; i < children.Count; i++)
                    Visit(children[i], depth + 1);
            }

            Visit(label, 0);
            if (bestMatch != null)
                return bestMatch;

            // Unidentified chests in PoE 3.30 display ONLY ONE quick-use icon underneath (Scroll of Wisdom).
            // If texture/tooltip fields were not populated on that button, match only if all bottom-row
            // icon candidates collapse to a single distinct icon position (never guess across multi-orb rows).
            if (orb == HarvestOrbType.Wisdom && !isIdentified && bottomRowIcons.Count > 0)
            {
                var firstCenter = bottomRowIcons[0].El.GetClientRect().Center;
                bool singleDistinctSpot = true;
                for (int i = 1; i < bottomRowIcons.Count; i++)
                {
                    var c = bottomRowIcons[i].El.GetClientRect().Center;
                    if (MathF.Abs(c.X - firstCenter.X) > 18f || MathF.Abs(c.Y - firstCenter.Y) > 18f)
                    {
                        singleDistinctSpot = false;
                        break;
                    }
                }
                if (singleDistinctSpot)
                    return bottomRowIcons.OrderBy(x => x.Area).First().El;
            }

            return null;
        }

        /// <summary>
        /// Collect all distinct visible quick-use currency icon buttons from Sacred Flora's
        /// bottom icon bar, ordered left-to-right.
        /// Primary: exact PoE 3.30 row label[1][0].Children (from ClickIt/LabelActionButtons) so we
        /// ALWAYS get individual clickable buttons instead of stopping on the outer wrapper root[1]!
        /// Works across both 800x600 (15x15 icons) and 1920x1080 (27x27 icons).
        /// </summary>
        private static List<Element> CollectQuickUseRowButtons(GameController gc, Entity chest)
        {
            var result = new List<Element>();
            var label = FindChestLabel(gc, chest);
            if (label == null || !label.IsVisible) return result;

            var windowRect = gc.Window.GetWindowRectangle();

            // Primary: exact PoE 3.30 action row label[1][0].Children (alternate: label[2][0].Children)
            foreach (int sectionIdx in new[] { 1, 2 })
            {
                var row = GetActionRow(label, sectionIdx);
                var rowChildren = row?.Children;
                if (rowChildren == null || rowChildren.Count == 0 || rowChildren.Count > 32)
                    continue;

                var rowButtons = new List<(Element El, float CenterX)>();
                foreach (var child in rowChildren)
                {
                    if (child == null || !child.IsVisible) continue;
                    var rect = child.GetClientRect();
                    if (rect.Width < 8f || rect.Height < 8f) continue;
                    if (rect.Center.X < 4f || rect.Center.Y < 4f ||
                        rect.Center.X > windowRect.Width - 4f || rect.Center.Y > windowRect.Height - 4f)
                        continue;
                    rowButtons.Add((child, rect.Center.X));
                }

                if (rowButtons.Count > 0)
                {
                    rowButtons.Sort((a, b) => a.CenterX.CompareTo(b.CenterX));
                    foreach (var rb in rowButtons)
                        result.Add(rb.El);
                    return result;
                }
            }

            // Spatial fallback if PoE shifts the quick-use bar out of label[1][0]
            var labelRect = label.GetClientRect();
            var candidates = new List<(Element El, Vector2 Center, float Area)>();

            void CollectFromBar(Element node, int depth)
            {
                if (node == null || !node.IsVisible || depth > 5) return;
                var rect = node.GetClientRect();
                bool onScreen = rect.Center.X >= 4 && rect.Center.Y >= 4 &&
                                rect.Center.X <= windowRect.Width - 4 &&
                                rect.Center.Y <= windowRect.Height - 4;

                bool isButtonSized = rect.Width >= 10 && rect.Width <= 85 &&
                                     rect.Height >= 10 && rect.Height <= 85 &&
                                     MathF.Abs(rect.Width - rect.Height) <= MathF.Max(rect.Width, rect.Height) * 0.55f;

                var kids = node.Children;
                bool hasVisibleButtonChild = false;
                if (kids != null)
                {
                    for (int i = 0; i < kids.Count; i++)
                    {
                        var k = kids[i];
                        if (k == null || !k.IsVisible) continue;
                        var kr = k.GetClientRect();
                        if (kr.Width >= 10 && kr.Height >= 10 && kr.Width <= 85 && kr.Height <= 85)
                        {
                            hasVisibleButtonChild = true;
                            break;
                        }
                    }
                }

                // Prefer leaf/actual button elements rather than outer row wrappers
                if (onScreen && isButtonSized && !hasVisibleButtonChild &&
                    rect.Center.Y >= labelRect.Top + labelRect.Height * 0.45f)
                {
                    candidates.Add((node, new Vector2(rect.Center.X, rect.Center.Y), rect.Width * rect.Height));
                    return;
                }

                if (kids == null) return;
                for (int i = 0; i < kids.Count; i++)
                    CollectFromBar(kids[i], depth + 1);
            }

            if (label.Children != null)
            {
                for (int i = 1; i < label.Children.Count; i++)
                    CollectFromBar(label.Children[i], 0);
            }

            candidates.Sort((a, b) => a.Center.X.CompareTo(b.Center.X));
            foreach (var cand in candidates)
            {
                bool duplicate = false;
                for (int i = 0; i < result.Count; i++)
                {
                    var r = result[i].GetClientRect();
                    if (MathF.Abs(r.Center.X - cand.Center.X) < 10f &&
                        MathF.Abs(r.Center.Y - cand.Center.Y) < 10f)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate)
                    result.Add(cand.El);
            }

            return result;
        }

        /// <summary>
        /// Read live tooltip text for a hovered quick-use icon button from button.Tooltip[0][0],
        /// button.Tooltip, its inner icon child, and ExileCore's global IngameState.UIHoverTooltip.
        /// </summary>
        private static string ReadLiveHoverTooltip(GameController gc, Element btn)
        {
            var sb = new StringBuilder();
            void AppendText(string? txt)
            {
                if (string.IsNullOrWhiteSpace(txt)) return;
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(SanitizeOneLine(txt));
            }
            void AppendTip(Element? tipEl)
            {
                if (tipEl == null) return;
                try { AppendText(CollectElementText(tipEl, maxDepth: 4, visibleOnly: false)); }
                catch { }
            }

            AppendText(ReadQuickUseButtonTitle(btn));
            try { AppendTip(btn.Tooltip); } catch { }
            try
            {
                if (btn.Children != null)
                {
                    for (int i = 0; i < btn.Children.Count && i < 4; i++)
                        AppendTip(btn.Children[i]?.Tooltip);
                }
            }
            catch { }
            try { AppendTip(gc.IngameState?.UIHoverTooltip); } catch { }
            try { AppendTip(gc.IngameState?.UIHoverElement?.Tooltip); } catch { }

            return sb.ToString();
        }

        private static string SafeTextureName(Element? el)
        {
            if (el == null) return "";
            try { return el.TextureName ?? ""; }
            catch { return ""; }
        }

        private static int ScoreElementForOrb(Element el, HarvestOrbType orb)
        {
            int score = 0;

            // 1. Check TextureName directly on element (highest confidence)
            if (MatchesOrbTexture(SafeTextureName(el), orb))
                score += 100;

            // 2. Check attached Entity.Path (if PoE attaches the currency entity to the quick-use slot)
            try
            {
                var entPath = el.Entity?.Path;
                if (MatchesOrbPath(entPath, orb))
                    score += 90;
            }
            catch { }

            // 3. Check Tooltip text (e.g., "Scroll of Wisdom", "Orb of Scouring", "Orb of Alchemy", "Chaos Orb")
            //    Tooltips on unhovered buttons can have IsVisible=false in memory, so pass visibleOnly: false.
            try
            {
                var directTitle = ReadQuickUseButtonTitle(el);
                if (!string.IsNullOrEmpty(directTitle) && MatchesOrbTooltip(directTitle, orb))
                    score += 95;
                else if (el.Tooltip != null)
                {
                    var tipText = CollectElementText(el.Tooltip, maxDepth: 4, visibleOnly: false);
                    if (MatchesOrbTooltip(tipText, orb))
                        score += 80;
                }
            }
            catch { }

            // 4. If container wraps an icon child (1-2 levels deep, as in Essence/Strongbox quick-use), inspect descendants
            if (score == 0 && el.Children != null)
            {
                int CheckDescendant(Element node, int depthLeft)
                {
                    if (node == null || !node.IsVisible || depthLeft < 0) return 0;
                    if (MatchesOrbTexture(SafeTextureName(node), orb)) return 70;
                    try { if (MatchesOrbPath(node.Entity?.Path, orb)) return 65; } catch { }
                    try
                    {
                        var childTitle = ReadQuickUseButtonTitle(node);
                        if (!string.IsNullOrEmpty(childTitle) && MatchesOrbTooltip(childTitle, orb)) return 75;
                        if (node.Tooltip != null && MatchesOrbTooltip(CollectElementText(node.Tooltip, maxDepth: 3, visibleOnly: false), orb))
                            return 60;
                    }
                    catch { }
                    var kids = node.Children;
                    if (kids == null || depthLeft == 0) return 0;
                    for (int i = 0; i < kids.Count; i++)
                    {
                        int s = CheckDescendant(kids[i], depthLeft - 1);
                        if (s > 0) return s;
                    }
                    return 0;
                }

                for (int i = 0; i < el.Children.Count; i++)
                {
                    int childScore = CheckDescendant(el.Children[i], 2);
                    if (childScore > 0)
                    {
                        score += childScore;
                        break;
                    }
                }
            }

            return score;
        }

        private static bool MatchesOrbTexture(string? textureName, HarvestOrbType orb)
        {
            if (string.IsNullOrEmpty(textureName)) return false;

            return orb switch
            {
                HarvestOrbType.Wisdom =>
                    textureName.Contains("CurrencyIdentification", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("Wisdom", StringComparison.OrdinalIgnoreCase),
                HarvestOrbType.Scouring =>
                    textureName.Contains("CurrencyConvertToNormal", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("Scouring", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("Scour", StringComparison.OrdinalIgnoreCase),
                HarvestOrbType.Alchemy =>
                    textureName.Contains("CurrencyUpgradeToRare", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("Alchemy", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("UpgradeToRare", StringComparison.OrdinalIgnoreCase),
                HarvestOrbType.Chaos =>
                    textureName.Contains("CurrencyRerollRare", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("RerollRare", StringComparison.OrdinalIgnoreCase) ||
                    textureName.Contains("ChaosOrb", StringComparison.OrdinalIgnoreCase) ||
                    (textureName.Contains("Chaos", StringComparison.OrdinalIgnoreCase) &&
                     textureName.Contains("Currency", StringComparison.OrdinalIgnoreCase)),
                _ => false,
            };
        }

        private static bool MatchesOrbPath(string? path, HarvestOrbType orb)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var expected = GetOrbPath(orb);
            return !string.IsNullOrEmpty(expected) &&
                   path.Contains(expected, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesOrbTooltip(string? tooltipText, HarvestOrbType orb)
        {
            if (string.IsNullOrEmpty(tooltipText)) return false;

            return orb switch
            {
                HarvestOrbType.Wisdom   => tooltipText.Contains("Scroll of Wisdom", StringComparison.OrdinalIgnoreCase),
                HarvestOrbType.Scouring => tooltipText.Contains("Orb of Scouring", StringComparison.OrdinalIgnoreCase),
                HarvestOrbType.Alchemy  => tooltipText.Contains("Orb of Alchemy", StringComparison.OrdinalIgnoreCase),
                HarvestOrbType.Chaos    => tooltipText.Contains("Chaos Orb", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }

        private static bool TryGetButtonAbsCenter(GameController gc, Element button, out Vector2 absCenter)
        {
            absCenter = Vector2.Zero;
            var rect = button.GetClientRect();
            if (rect.Width < 8 || rect.Height < 8) return false;

            var win = gc.Window.GetWindowRectangle();
            if (rect.Center.X < 4 || rect.Center.Y < 4 ||
                rect.Center.X > win.Width - 4 || rect.Center.Y > win.Height - 4)
                return false;

            absCenter = new Vector2(win.X + rect.Center.X, win.Y + rect.Center.Y);
            return true;
        }

        // ══════════════════════════════════════════════════════════════
        // Inventory Fallback Orb Application
        // ══════════════════════════════════════════════════════════════

        private static Vector2? FindInventoryOrbAbsPos(GameController gc, string pathSubstring)
        {
            var items = StashSystem.GetInventorySlotItems(gc);
            if (items == null) return null;

            var win = gc.Window.GetWindowRectangleTimeCache;
            foreach (var slot in items)
            {
                if (slot == null) continue;
                var p = slot.Item?.Path;
                if (p == null || !p.Contains(pathSubstring, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!pathSubstring.Contains("Shard", StringComparison.OrdinalIgnoreCase) &&
                    p.Contains("Shard", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rect = slot.GetClientRect();
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                return new Vector2(win.X + rect.Center.X, win.Y + rect.Center.Y);
            }
            return null;
        }

        private static bool TryGetChestFallbackClickPos(GameController gc, Entity chest, out Vector2 absPos)
        {
            absPos = Vector2.Zero;
            var win = gc.Window.GetWindowRectangleTimeCache;
            var invPanel = gc.IngameState.IngameUi.InventoryPanel;
            var invRect = invPanel?.IsVisible == true ? invPanel.GetClientRect() : default;

            // Prefer the visible ground label title area, else world-to-screen of chest entity
            Vector2? clientPos = null;
            var label = FindChestLabel(gc, chest);
            if (label != null && label.IsVisible)
            {
                var r = label.GetClientRectCache;
                if (r.Width > 10 && r.Height > 10)
                    clientPos = new Vector2(r.Center.X, r.Top + Math.Min(16f, r.Height * 0.25f));
            }

            if (clientPos == null)
            {
                var screen = gc.IngameState.Camera.WorldToScreen(chest.PosNum);
                if (screen.X > 10 && screen.Y > 10 && screen.X < win.Width - 10 && screen.Y < win.Height - 10)
                    clientPos = screen;
            }

            if (clientPos == null) return false;

            // Ensure InventoryPanel does not cover the target point
            if (invPanel?.IsVisible == true &&
                clientPos.Value.X >= invRect.Left - 8 && clientPos.Value.X <= invRect.Right + 8 &&
                clientPos.Value.Y >= invRect.Top - 8 && clientPos.Value.Y <= invRect.Bottom + 8)
            {
                return false;
            }

            absPos = new Vector2(win.X + clientPos.Value.X, win.Y + clientPos.Value.Y);
            return true;
        }

        private async Task DoInventoryOrbApplyAsync(GameController gc, Vector2 orbAbsPos, Vector2 chestAbsPos)
        {
            var ct = BotInput.InputToken;
            try
            {
                // Pure PostMessage Right-Click on orb -> Left-Click on Sacred Flora (zero OS mouse movement!)
                if (!BotInput.ClickUiFast(orbAbsPos, rightClick: true))
                {
                    await Task.Delay(45, ct);
                    if (!BotInput.ClickUiFast(orbAbsPos, rightClick: true))
                        return;
                }

                await Task.Delay(120, ct);
                // Guard against opening an unrolled Sacred Flora chest if right-clicking the orb missed!
                if (!HasItemOnCursor(gc))
                {
                    await Task.Delay(120, ct);
                    if (!HasItemOnCursor(gc))
                    {
                        var cur = gc.IngameState?.IngameUi?.Cursor;
                        _lastDiagNote = $"cursorEmpty(ch={cur?.ChildCount ?? -1},act={cur?.Action.ToString() ?? "null"},orb={orbAbsPos.X:F0},{orbAbsPos.Y:F0})";
                        return;
                    }
                }
                if (ct.IsCancellationRequested || !HasItemOnCursor(gc)) return;

                if (!BotInput.ClickUiFast(chestAbsPos, rightClick: false))
                {
                    await Task.Delay(45, ct);
                    if (ct.IsCancellationRequested || !HasItemOnCursor(gc)) return;
                    BotInput.ClickUiFast(chestAbsPos, rightClick: false);
                }

                await Task.Delay(110, ct);
                // Clear cursor if orb remained attached
                if (!ct.IsCancellationRequested && HasItemOnCursor(gc))
                {
                    BotInput.ClickUiFast(chestAbsPos, rightClick: true);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                _inventoryCraftRunning = false;
            }
        }

        // ══════════════════════════════════════════════════════════════
        // Chest Identification, State & Target Mod Matching
        // ══════════════════════════════════════════════════════════════

        private sealed class ChestStateSnapshot
        {
            public bool IsIdentified { get; init; }
            public ItemRarity Rarity { get; init; }
            public long ModsHash { get; init; }
            public long MagicPropsHash { get; init; }
            public int LabelTextHash { get; init; }
            public string? MatchedTargetMod { get; init; }
            public bool HasBannedWispsMod { get; init; }

            public bool EqualsSignature(ChestStateSnapshot other)
            {
                return IsIdentified == other.IsIdentified &&
                       Rarity == other.Rarity &&
                       ModsHash == other.ModsHash &&
                       MagicPropsHash == other.MagicPropsHash &&
                       LabelTextHash == other.LabelTextHash;
            }
        }

        private static ChestStateSnapshot ReadChestState(
            GameController gc,
            Entity chest,
            BotSettings.HarvestMechanicSettings settings)
        {
            bool hasModsComp = false;
            bool identified = true;
            ItemRarity rarity = ItemRarity.Normal;
            long modsHash = 0;
            long ompHash = 0;

            var searchableModLines = new List<string>();

            // 1. Mods component (if present on chest)
            try
            {
                if (chest.TryGetComponent<Mods>(out var mods) && mods != null)
                {
                    hasModsComp = true;
                    identified = mods.Identified;
                    rarity = mods.ItemRarity;
                    modsHash = mods.Hash;

                    if (mods.ItemMods != null)
                    {
                        foreach (var m in mods.ItemMods)
                        {
                            if (m == null) continue;
                            if (!string.IsNullOrEmpty(m.RawName)) searchableModLines.Add(m.RawName);
                            if (!string.IsNullOrEmpty(m.Name)) searchableModLines.Add(m.Name);
                            if (!string.IsNullOrEmpty(m.DisplayName)) searchableModLines.Add(m.DisplayName);
                            if (!string.IsNullOrEmpty(m.Translation)) searchableModLines.Add(m.Translation);
                        }
                    }

                    if (mods.HumanStats != null)
                    {
                        foreach (var s in mods.HumanStats)
                            if (!string.IsNullOrEmpty(s)) searchableModLines.Add(s);
                    }
                }
            }
            catch { }

            // 2. ObjectMagicProperties component (standard on PoE Strongboxes / Chests)
            try
            {
                if (chest.TryGetComponent<ObjectMagicProperties>(out var omp) && omp != null)
                {
                    ompHash = omp.ModsHash;
                    var mapped = MapMonsterRarity(omp.Rarity);
                    if (!hasModsComp || rarity == ItemRarity.Normal)
                        rarity = mapped;

                    if (omp.Mods != null)
                    {
                        foreach (var m in omp.Mods)
                            if (!string.IsNullOrEmpty(m)) searchableModLines.Add(m);
                    }
                }
            }
            catch { }

            // 3. Ground label text (authoritative on-screen English title + mod descriptions + "Unidentified")
            string labelText = "";
            var label = FindChestLabel(gc, chest);
            if (label != null && label.IsVisible)
            {
                labelText = CollectElementText(label, maxDepth: 6);
                if (!string.IsNullOrEmpty(labelText))
                {
                    searchableModLines.Add(labelText);

                    if (labelText.Contains("Unidentified", StringComparison.OrdinalIgnoreCase))
                        identified = false;
                }
            }

            string? matchedMod = identified ? FindMatchedTargetMod(searchableModLines, settings) : null;
            bool hasBannedWisps = identified && ContainsWispsMod(searchableModLines);

            return new ChestStateSnapshot
            {
                IsIdentified = identified,
                Rarity = rarity,
                ModsHash = modsHash,
                MagicPropsHash = ompHash,
                LabelTextHash = StringComparer.Ordinal.GetHashCode(labelText),
                MatchedTargetMod = matchedMod,
                HasBannedWispsMod = hasBannedWisps,
            };
        }

        private static bool ContainsWispsMod(List<string> lines)
        {
            foreach (var line in lines)
            {
                if (line.Contains("of Wisps", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("additional Wildwood Wisps", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("affected by", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("Wildwood Wisp", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string? FindMatchedTargetMod(
            List<string> lines,
            BotSettings.HarvestMechanicSettings settings)
        {
            if (lines.Count == 0) return null;

            bool ContainsAny(params string[] needles)
            {
                foreach (var line in lines)
                {
                    foreach (var n in needles)
                    {
                        if (line.Contains(n, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                return false;
            }

            // Rare-only high-value mods
            if (settings.ModProphecy.Value &&
                ContainsAny("of Prophecy", "Stacked Deck", "Stacked Decks"))
                return "of Prophecy";

            if (settings.ModThreading.Value &&
                ContainsAny("of Threading", "additional Thread", "additional Threads"))
                return "of Threading";

            if (settings.ModProsperity.Value &&
                ContainsAny("of Prosperity", "additional Currency"))
                return "of Prosperity";

            if (settings.ModDuplication.Value &&
                ContainsAny("of Duplication", "are Duplicated", "Duplicated"))
                return "of Duplication";

            if (settings.ModUniqueItem.Value &&
                ContainsAny("additional Unique Item", "additional Unique"))
                return "Additional Unique Item";

            // General strong mods
            if (settings.ModAbundance.Value &&
                ContainsAny("of Abundance", "Quantity of Lifeforce", "Lifeforce Quantity"))
                return "of Abundance";

            if (settings.ModFlourishing.Value &&
                ContainsAny("Flourishing", "Rare Tier 3 Sacred Fauna", "additional Rare Tier 3"))
                return "Flourishing";

            if (ContainsAny("Teeming", "increased Pack Size"))
                return "Teeming";

            if (ContainsAny("of Ferocity", "chance to be Rare"))
                return "of Ferocity";

            if (settings.ModWisps.Value &&
                ContainsAny("of Wisps", "Wildwood Wisp", "Wildwood Wisps"))
                return "of Wisps";

            // User custom comma-separated mod filters
            var custom = settings.CustomTargetMods.Value;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                var tokens = custom.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var token in tokens)
                {
                    if (token.Length < 2) continue;
                    if (ContainsAny(token))
                        return $"Custom({token})";
                }
            }

            return null;
        }

        private static bool ClassifyHarvestChest(
            GameController gc,
            Entity entity,
            out bool isSpecimen,
            out SacredFloraColour colour,
            bool allowLabelFallback = true)
        {
            var path = entity.Path ?? "";
            var renderName = entity.RenderName ?? "";
            bool maybeHarvest =
                path.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains("Sacred", StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains("Roots", StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains("Flora", StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains("Specimen", StringComparison.OrdinalIgnoreCase);
            if (!maybeHarvest)
            {
                isSpecimen = false;
                colour = SacredFloraColour.Unknown;
                return false;
            }

            try
            {
                if (entity.TryGetComponent<Base>(out var baseComp) && !string.IsNullOrEmpty(baseComp?.Name))
                    renderName = string.IsNullOrEmpty(renderName) ? baseComp.Name : $"{renderName} {baseComp.Name}";
            }
            catch { }

            string labelText = "";

            // Fast path: classify by cheap entity Path + RenderName/Base.Name first.
            // Only walk expensive remote UI label trees when needed and allowed (never in passive radar!).
            bool classified = ClassifyHarvestChestStrings(path, renderName, "", out isSpecimen, out colour);
            if ((!classified || colour == SacredFloraColour.Unknown) && allowLabelFallback)
            {
                var label = FindChestLabel(gc, entity);
                if (label != null)
                {
                    labelText = CollectElementText(label, maxDepth: 4);
                    classified = ClassifyHarvestChestStrings(path, renderName, labelText, out isSpecimen, out colour);
                }
            }
            if (!classified)
                return false;

            // Defence-in-depth for live entities: real PoE 3.30 Sacred Flora / Specimen ALWAYS has
            // at least one interactive marker (Targetable, ObjectMagicProperties, Chest, RenderName, or visible label).
            // Pure decorative props (like ground root fissures) have none of these and must never stall the bot.
            if (!entity.IsTargetable &&
                string.IsNullOrWhiteSpace(renderName) &&
                string.IsNullOrWhiteSpace(labelText) &&
                !entity.TryGetComponent<ObjectMagicProperties>(out _) &&
                !entity.TryGetComponent<Chest>(out _))
            {
                return false;
            }

            return true;
        }

        internal static bool ClassifyHarvestChestStrings(
            string path,
            string renderName,
            string labelText,
            out bool isSpecimen,
            out SacredFloraColour colour)
        {
            isSpecimen = false;
            colour = SacredFloraColour.Unknown;

            path ??= "";
            renderName ??= "";
            labelText ??= "";

            // Never match monsters, effects, daemons, projectiles, or non-interactive Harvest root/ground decorations
            if (path.Contains("/Monsters/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/Effects/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("GroundEffect", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Daemon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/Projectiles/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Portal", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("RootPath", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("RootFissure", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Fissure", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Horticrafting", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Extractor", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Irrigator", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Dispenser", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Disperser", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Collector", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Pylon", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("StorageTank", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Condenser", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Stanchion", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Decoration", StringComparison.OrdinalIgnoreCase))
                return false;

            static bool HasAny(string text, params string[] terms)
            {
                if (string.IsNullOrEmpty(text)) return false;
                foreach (var t in terms)
                    if (text.Contains(t, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }

            string combined = $"{renderName} {labelText} {path}";
            if (combined.Contains("Wild", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("TreePurple", StringComparison.OrdinalIgnoreCase))
                colour = SacredFloraColour.Wild;
            else if (combined.Contains("Vivid", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("TreeYellow", StringComparison.OrdinalIgnoreCase))
                colour = SacredFloraColour.Vivid;
            else if (combined.Contains("Primal", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("TreeBlue", StringComparison.OrdinalIgnoreCase))
                colour = SacredFloraColour.Primal;

            // 1. Sacred Specimen (Harvest Boss chest — Wild/Vivid/Primal Specimen / BossSeed; CANNOT be crafted)
            //    PoE 3.30 BossSeed metadata path confirmed via ClickIt/MechanicClassifier ("Leagues/Harvest/Objects/BossSeed").
            if (HasAny(renderName, "Sacred Specimen", "Wild Specimen", "Vivid Specimen", "Primal Specimen") ||
                HasAny(labelText, "Sacred Specimen", "Wild Specimen", "Vivid Specimen", "Primal Specimen") ||
                HasAny(path, "SacredSpecimen", "Sacred_Specimen", "WildSpecimen", "VividSpecimen", "PrimalSpecimen",
                    "HarvestSpecimen", "HarvestBossChest", "HarvestBoss", "Harvest/Objects/BossSeed", "BossSeed"))
            {
                isSpecimen = true;
                return true;
            }

            // 2. Sacred Flora (PoE 3.30 confirmed metadata:
            //    Metadata/Terrain/Leagues/Harvest/Objects/HarvestEncounterTree{Blue|Yellow|Purple}
            //    in-game RenderNames: "Wild Roots", "Vivid Roots", "Primal Roots", subtitle: "Guarded by Sacred Fauna").
            //    NEVER use overly broad wildcards like "/Harvest/" or "Leagues/Harvest/" which match 70+ RootPath fissures!
            if (HasAny(renderName, "Wild Roots", "Vivid Roots", "Primal Roots", "Sacred Flora") ||
                HasAny(labelText, "Wild Roots", "Vivid Roots", "Primal Roots", "Sacred Flora", "Guarded by Sacred Fauna", "Sacred Fauna") ||
                HasAny(path, "HarvestEncounterTree", "SacredFlora", "Sacred_Flora",
                    "HarvestFeatureChest", "HarvestChest", "HarvestFlora", "HarvestRoots",
                    "Chests/Harvest", "WildRoots", "VividRoots", "PrimalRoots"))
            {
                isSpecimen = false;
                return true;
            }

            return false;
        }

        private static bool IsColourAllowed(SacredFloraColour colour, BotSettings.HarvestMechanicSettings settings)
        {
            return colour switch
            {
                SacredFloraColour.Wild   => settings.AllowWild.Value,
                SacredFloraColour.Vivid  => settings.AllowVivid.Value,
                SacredFloraColour.Primal => settings.AllowPrimal.Value,
                _ => true,
            };
        }

        // ══════════════════════════════════════════════════════════════
        // One-Time Diagnostic Dump (Metadata + Mods + Label.Children)
        // ══════════════════════════════════════════════════════════════

        private void TryLogDiagnosticDump(BotContext ctx, Entity entity, bool requireLabelVisible)
        {
            var settings = ctx.Settings.Mechanics.Harvest;
            if (!settings.LogDiagnosticDumpOnce.Value) return;
            if (_diagLoggedForCurrent) return;
            if (_isSpecimen && _dumpedSpecimenDiag) return;
            if (!_isSpecimen && _dumpedFloraDiag) return;

            var gc = ctx.Game;
            var label = FindChestLabel(gc, entity);
            if (requireLabelVisible && (label == null || !label.IsVisible))
                return;

            _diagLoggedForCurrent = true;
            if (_isSpecimen) _dumpedSpecimenDiag = true;
            else _dumpedFloraDiag = true;

            var sb = new StringBuilder();
            sb.AppendLine($"[Harvest][DIAG] === {(_isSpecimen ? "Sacred Specimen" : "Sacred Flora")} Dump ===");
            sb.AppendLine($"  Id={entity.Id}, Type={entity.Type}, RenderName='{entity.RenderName}', Path='{entity.Path}'");

            try
            {
                if (entity.TryGetComponent<Chest>(out var ch) && ch != null)
                    sb.AppendLine($"  Chest: IsOpened={ch.IsOpened}, IsLocked={ch.IsLocked}, IsStrongbox={ch.IsStrongbox}");
            }
            catch { }

            try
            {
                if (entity.TryGetComponent<ObjectMagicProperties>(out var omp) && omp != null)
                {
                    var ompMods = omp.Mods != null ? string.Join(" | ", omp.Mods) : "(null)";
                    sb.AppendLine($"  ObjectMagicProperties: Rarity={omp.Rarity}, ModsHash={omp.ModsHash}, Mods=[{ompMods}]");
                }
            }
            catch { }

            try
            {
                if (entity.TryGetComponent<Mods>(out var mods) && mods != null)
                {
                    sb.AppendLine($"  Mods: Identified={mods.Identified}, ItemRarity={mods.ItemRarity}, Hash={mods.Hash}");
                    if (mods.ItemMods != null)
                    {
                        foreach (var m in mods.ItemMods)
                        {
                            if (m == null) continue;
                            sb.AppendLine($"    ItemMod: Raw='{m.RawName}' Name='{m.Name}' Display='{m.DisplayName}' Trans='{m.Translation}'");
                        }
                    }
                    if (mods.HumanStats != null && mods.HumanStats.Count > 0)
                        sb.AppendLine($"    HumanStats: {string.Join(" | ", mods.HumanStats)}");
                }
            }
            catch { }

            try
            {
                if (entity.TryGetComponent<StateMachine>(out var sm) && sm?.States != null && sm.States.Count > 0)
                {
                    var states = string.Join(", ", sm.States.Select(s => $"{s.Name}={s.Value}"));
                    sb.AppendLine($"  StateMachine: [{states}]");
                }
            }
            catch { }

            if (label == null)
            {
                sb.AppendLine("  Label: (not found in ItemsOnGroundLabelsVisible)");
            }
            else
            {
                sb.AppendLine($"  Label Tree (Visible={label.IsVisible}, ChildCount={label.ChildCount}):");
                int nodesLogged = 0;
                DumpElementTree(label, "root", 0, sb, ref nodesLogged, maxDepth: 7, maxNodes: 140);
            }

            ctx.Log(sb.ToString());
        }

        private static void DumpElementTree(
            Element el,
            string idxPath,
            int depth,
            StringBuilder sb,
            ref int nodesLogged,
            int maxDepth,
            int maxNodes)
        {
            if (el == null || depth > maxDepth || nodesLogged >= maxNodes) return;
            nodesLogged++;

            var rect = el.GetClientRectCache;
            var txt = SanitizeOneLine(el.TextNoTags);
            var tex = el.TextureName ?? "";
            string entPath = "";
            try { entPath = el.Entity?.Path ?? ""; } catch { }
            string tip = "";
            try
            {
                if (el.Tooltip != null)
                    tip = SanitizeOneLine(CollectElementText(el.Tooltip, maxDepth: 3, visibleOnly: false));
            }
            catch { }

            sb.Append($"    {idxPath}: vis={el.IsVisible} rect=({rect.X:F0},{rect.Y:F0},{rect.Width:F0}x{rect.Height:F0})");
            if (!string.IsNullOrEmpty(txt)) sb.Append($" text='{txt}'");
            if (!string.IsNullOrEmpty(tex)) sb.Append($" tex='{tex}'");
            if (!string.IsNullOrEmpty(entPath)) sb.Append($" ent='{entPath}'");
            if (!string.IsNullOrEmpty(tip)) sb.Append($" tip='{tip}'");
            sb.AppendLine();

            var children = el.Children;
            if (children == null) return;
            for (int i = 0; i < children.Count && nodesLogged < maxNodes; i++)
                DumpElementTree(children[i], $"{idxPath}[{i}]", depth + 1, sb, ref nodesLogged, maxDepth, maxNodes);
        }

        // ══════════════════════════════════════════════════════════════
        // Helpers & Map-Wide Harvest Radar (TileEntities + ServerMinimapIcons + Labels)
        // ══════════════════════════════════════════════════════════════

        internal static bool IsHarvestMinimapIconId(string? iconId)
        {
            if (string.IsNullOrWhiteSpace(iconId)) return false;
            if (iconId.Contains("Portal", StringComparison.OrdinalIgnoreCase) ||
                iconId.Contains("Horticrafting", StringComparison.OrdinalIgnoreCase) ||
                iconId.Contains("Condenser", StringComparison.OrdinalIgnoreCase) ||
                iconId.Contains("Disperser", StringComparison.OrdinalIgnoreCase) ||
                iconId.Contains("Stanchion", StringComparison.OrdinalIgnoreCase))
                return false;

            return iconId.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                   iconId.Contains("SacredFlora", StringComparison.OrdinalIgnoreCase) ||
                   iconId.Contains("SacredSpecimen", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsServerHarvestIcon(ServerDataMinimapIcon? icon)
        {
            if (icon == null) return false;
            try
            {
                var iconId = icon.MinimapIcon?.Id;
                if (!string.IsNullOrEmpty(iconId))
                    return IsHarvestMinimapIconId(iconId);
                return icon.MinimapIconIndex is
                    MapIconsIndex.HarvestCollectorYellow or
                    MapIconsIndex.HarvestCollectorBlue or
                    MapIconsIndex.HarvestCollectorPurple or
                    MapIconsIndex.HarvestCollectorNeutral or
                    MapIconsIndex.HarvestSeedCache or
                    MapIconsIndex.HarvestOshabiBoss;
            }
            catch
            {
                return false;
            }
        }

        private bool IsLeftOverHarvestIcon(uint id, Vector2 grid)
        {
            return _leftAreaHarvestIcons.TryGetValue(id, out var prevGrid) &&
                   Vector2.DistanceSquared(prevGrid, grid) < 1f;
        }

        /// <summary>
        /// Passive map-wide Harvest radar (mirrors Augury Cauldron radar):
        /// combines live entities, Data.TileEntities (~360-400g range), ServerData.MinimapIcons (~250g+
        /// with previous-map ghost guard), and off-screen ground labels so Sacred Flora &amp; Boss Seeds
        /// are spotted and remembered across the entire map.
        /// </summary>
        public void ScanAndRememberChests(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Player == null || gc.Area?.CurrentArea == null ||
                gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown)
                return;
            var settings = ctx.Settings.Mechanics.Harvest;
            if (string.Equals(settings.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                return;

            SyncAreaCache(gc);
            var perfSw = System.Diagnostics.Stopwatch.StartNew();

            var seenLiveIds = new HashSet<uint>();

            // 1. Live entities inside network bubble (~180-215g)
            var entities = gc.EntityListWrapper?.OnlyValidEntities;
            if (entities != null)
            {
                foreach (var entity in entities)
                {
                    if (entity == null || !entity.IsValid || entity.Id == 0) continue;
                    if (_handledEntityIds.Contains(entity.Id) || _nonHarvestEntityIds.Contains(entity.Id))
                    {
                        _rememberedChests.Remove(entity.Id);
                        continue;
                    }
                    if (entity.Type is EntityType.Monster or EntityType.Player or EntityType.WorldItem
                        or EntityType.Effect or EntityType.TownPortal or EntityType.AreaTransition
                        or EntityType.Npc or EntityType.Pet or EntityType.Daemon)
                        continue;

                    if (_rememberedChests.ContainsKey(entity.Id))
                    {
                        if (IsChestOpened(entity, allowUntargetableFallback: false))
                        {
                            _handledEntityIds.Add(entity.Id);
                            _rememberedChests.Remove(entity.Id);
                        }
                        else
                        {
                            seenLiveIds.Add(entity.Id);
                            _rememberedChests[entity.Id] = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                        }
                        continue;
                    }

                    if (!ClassifyHarvestChest(gc, entity, out bool isSpecimen, out var colour, allowLabelFallback: false))
                    {
                        if (!string.IsNullOrEmpty(entity.Path))
                            _nonHarvestEntityIds.Add(entity.Id);
                        continue;
                    }

                    if (IsChestOpened(entity, allowUntargetableFallback: false))
                    {
                        _handledEntityIds.Add(entity.Id);
                        _rememberedChests.Remove(entity.Id);
                        continue;
                    }
                    if (isSpecimen && !settings.EnableSacredSpecimen.Value) continue;
                    if (!isSpecimen && !IsColourAllowed(colour, settings)) continue;

                    seenLiveIds.Add(entity.Id);
                    var pos = new Vector2(entity.GridPosNum.X, entity.GridPosNum.Y);
                    if (!_rememberedChests.ContainsKey(entity.Id))
                    {
                        _rememberedChests[entity.Id] = pos;
                        ctx.Log($"[Harvest] Remembered {(isSpecimen ? "Sacred Specimen" : $"{colour} Sacred Flora")} id={entity.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedChests.Count}]");
                    }
                    else
                    {
                        _rememberedChests[entity.Id] = pos;
                    }
                }
            }

            long tLive = perfSw.ElapsedMilliseconds;

            // 2. Long-range TileEntities radar (~360-400g — shared 2.5s snapshot cache)
            try
            {
                var tileEntities = AutoExile.Modes.WaveFarm.Tasks.PassiveRadarService.GetCachedTileEntities(gc);
                foreach (var te in tileEntities)
                {
                    if (_handledEntityIds.Contains(te.Id)) continue;
                    var entity = te.Entity;
                    if (entity != null && entity.IsValid && IsChestOpened(entity, allowUntargetableFallback: false))
                    {
                        _handledEntityIds.Add(te.Id);
                        _rememberedChests.Remove(te.Id);
                        continue;
                    }

                    if (!ClassifyHarvestChestStrings(te.Path, te.RenderName, "", out bool isSpecimen, out var colour))
                        continue;
                    if (isSpecimen && !settings.EnableSacredSpecimen.Value) continue;
                    if (!isSpecimen && !IsColourAllowed(colour, settings)) continue;

                    var pos = te.GridPosNum;
                    if (!_rememberedChests.ContainsKey(te.Id))
                    {
                        _rememberedChests[te.Id] = pos;
                        ctx.Log($"[Harvest] TileRadar spotted {(isSpecimen ? "Sacred Specimen" : $"{colour} Sacred Flora")} id={te.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedChests.Count}]");
                    }
                }
            }
            catch { }

            long tTile = perfSw.ElapsedMilliseconds;

            // 3. Long-range ServerData.MinimapIcons radar (~250g+, mirrors Augury Cauldron radar)
            try
            {
                var icons = gc.IngameState?.ServerData?.MinimapIcons;
                if (icons != null)
                {
                    foreach (var icon in icons)
                    {
                        if (!IsServerHarvestIcon(icon)) continue;
                        uint id = icon.EntityId;
                        if (id == 0u) continue;
                        var grid = new Vector2(icon.GridPosition.X, icon.GridPosition.Y);
                        if (grid.X <= 0f || grid.Y <= 0f) continue;

                        // Guard against stale icons lingering ~0.5s from the previous map
                        if (!seenLiveIds.Contains(id) && IsLeftOverHarvestIcon(id, grid))
                            continue;

                        _currentAreaHarvestIconGrids[id] = grid;

                        if (_handledEntityIds.Contains(id) || IsNearHandledChest(grid))
                            continue;

                        // Respect colour/specimen settings when the icon reveals them
                        var iconName = icon.MinimapIcon?.Id ?? icon.MinimapIconIndex.ToString();
                        if (iconName.Contains("Oshabi", StringComparison.OrdinalIgnoreCase) && !settings.EnableSacredSpecimen.Value)
                            continue;
                        if (iconName.Contains("Yellow", StringComparison.OrdinalIgnoreCase) && !settings.AllowVivid.Value)
                            continue;
                        if (iconName.Contains("Blue", StringComparison.OrdinalIgnoreCase) && !settings.AllowPrimal.Value)
                            continue;
                        if (iconName.Contains("Purple", StringComparison.OrdinalIgnoreCase) && !settings.AllowWild.Value)
                            continue;

                        if (!_rememberedChests.ContainsKey(id))
                        {
                            _rememberedChests[id] = grid;
                            ctx.Log($"[Harvest] MinimapRadar spotted Harvest ({iconName}) id={id} at ({grid.X:F0},{grid.Y:F0}) [total remembered: {_rememberedChests.Count}]");
                        }
                    }
                }
            }
            catch { }

            long tMini = perfSw.ElapsedMilliseconds;

            // 4. Visible ground labels scan (never iterate full off-screen ItemsOnGroundLabels — causes 800-1100ms freezes in dense maps!)
            try
            {
                var visLabels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (visLabels != null)
                {
                    foreach (var lbl in visLabels)
                    {
                        var ent = lbl?.ItemOnGround;
                        if (ent == null || ent.Id == 0 || _handledEntityIds.Contains(ent.Id)) continue;
                        if (_rememberedChests.ContainsKey(ent.Id)) continue;

                        var entPath = ent.Path ?? "";
                        var entName = ent.RenderName ?? "";
                        bool maybeHarvestLabel =
                            entPath.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                            entName.Contains("Sacred", StringComparison.OrdinalIgnoreCase) ||
                            entName.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                            entName.Contains("Roots", StringComparison.OrdinalIgnoreCase) ||
                            entName.Contains("Flora", StringComparison.OrdinalIgnoreCase) ||
                            entName.Contains("Specimen", StringComparison.OrdinalIgnoreCase);
                        if (!maybeHarvestLabel) continue;
                        if (ent.IsValid && IsChestOpened(ent, allowUntargetableFallback: false)) continue;

                        string lblText = lbl!.Label != null ? CollectElementText(lbl.Label, maxDepth: 4, visibleOnly: true) : "";
                        if (!ClassifyHarvestChestStrings(entPath, entName, lblText, out bool isSpecimen, out var colour))
                            continue;
                        if (isSpecimen && !settings.EnableSacredSpecimen.Value) continue;
                        if (!isSpecimen && !IsColourAllowed(colour, settings)) continue;

                        var pos = new Vector2(ent.GridPosNum.X, ent.GridPosNum.Y);
                        if (pos.X <= 0f || pos.Y <= 0f) continue;
                        if (IsNearHandledChest(pos)) continue;

                        _rememberedChests[ent.Id] = pos;
                        ctx.Log($"[Harvest] LabelRadar spotted {(isSpecimen ? "Sacred Specimen" : $"{colour} Sacred Flora")} id={ent.Id} at ({pos.X:F0},{pos.Y:F0}) [total remembered: {_rememberedChests.Count}]");
                    }
                }
            }
            catch { }
            long tLbl = perfSw.ElapsedMilliseconds;
            if (tLbl >= 60)
                ctx.Log($"[Perf][HarvScan] {tLbl}ms (live={tLive}, tile={tTile - tLive}, mini={tMini - tTile}, lbl={tLbl - tMini})");
        }

        /// <summary>
        /// Returns the grid position of the nearest remembered unopened Harvest chest on this map,
        /// even if currently outside the network bubble.
        /// </summary>
        public Vector2? GetNextRememberedChest(BotContext ctx, Vector2 playerPos)
        {
            var gc = ctx.Game;
            SyncAreaCache(gc);
            if (_rememberedChests.Count == 0) return null;

            var toRemove = new List<uint>();
            uint bestId = 0;
            Vector2 bestPos = Vector2.Zero;
            float bestDist = float.MaxValue;

            foreach (var (id, pos) in _rememberedChests)
            {
                if (_handledEntityIds.Contains(id) || IsNearHandledChest(pos))
                {
                    toRemove.Add(id);
                    continue;
                }
                if (_chestDeferUntil.TryGetValue(id, out var deferUntil) && DateTime.Now < deferUntil)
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
                    if (IsChestOpened(live, allowUntargetableFallback: false))
                    {
                        _handledEntityIds.Add(id);
                        toRemove.Add(id);
                        continue;
                    }
                }
                else if (Vector2.Distance(playerPos, pos) <= 55f)
                {
                    _handledEntityIds.Add(id);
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
                _rememberedChests.Remove(id);

            return bestId != 0 ? bestPos : null;
        }

        private void SyncAreaCache(GameController gc)
        {
            var areaHash = gc.Area?.CurrentArea?.Hash ?? 0;
            if (areaHash != 0 && areaHash != _handledAreaHash)
            {
                // Preserve previous map's ServerData.MinimapIcons positions to reject lingering ghost icons
                _leftAreaHarvestIcons = new Dictionary<uint, Vector2>(_currentAreaHarvestIconGrids);
                _currentAreaHarvestIconGrids.Clear();

                _handledAreaHash = areaHash;
                _handledEntityIds.Clear();
                _nonHarvestEntityIds.Clear();
                _handledChestPositions.Clear();
                _rememberedChests.Clear();
                _chestFailCounts.Clear();
                _chestDeferUntil.Clear();
            }
        }

        private void MarkChestPositionHandled(Vector2 pos)
        {
            if (pos == Vector2.Zero) return;
            _handledChestPositions.Add(pos);
            var stale = _rememberedChests.Where(kv => Vector2.Distance(kv.Value, pos) <= 45f).Select(kv => kv.Key).ToList();
            foreach (var k in stale)
                _rememberedChests.Remove(k);
        }

        private bool IsNearHandledChest(Vector2 pos)
        {
            for (int i = 0; i < _handledChestPositions.Count; i++)
            {
                if (Vector2.Distance(_handledChestPositions[i], pos) <= 45f)
                    return true;
            }
            return false;
        }

        private void RefreshChest(GameController gc)
        {
            if (_chestId == 0) return;

            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Id == _chestId)
                {
                    _chest = entity;
                    return;
                }
            }
        }

        private static bool IsChestOpened(Entity? chest, bool allowUntargetableFallback = true)
        {
            if (chest == null) return true;
            try
            {
                var comp = chest.GetComponent<Chest>();
                if (comp?.IsOpened == true)
                    return true;
            }
            catch { }
            try
            {
                if (chest.TryGetComponent<StateMachine>(out var sm) && sm?.States != null)
                {
                    foreach (var st in sm.States)
                    {
                        // PoE 3.30 Sacred Flora (HarvestEncounterTreeYellow/Blue/Purple) uses StateMachine[active]:
                        // active == 0 is authoritatively CLOSED (must never be overridden by 1-frame IsTargetable flicker!)
                        if (string.Equals(st.Name, "active", StringComparison.OrdinalIgnoreCase))
                            return st.Value != 0;

                        if ((string.Equals(st.Name, "opened", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(st.Name, "activated", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(st.Name, "completed", StringComparison.OrdinalIgnoreCase)) &&
                            st.Value != 0)
                            return true;
                    }
                }
            }
            catch { }
            return allowUntargetableFallback && !chest.IsTargetable;
        }

        private void TickCombatLeashed(BotContext ctx, bool approaching)
        {
            var prevAnchor = ctx.Combat.Profile.LeashAnchor;
            var prevRadius = ctx.Combat.Profile.LeashRadius;
            try
            {
                if (_chestGridPos != Vector2.Zero && ctx.Game?.Player != null)
                {
                    var p = new Vector2(ctx.Game.Player.GridPosNum.X, ctx.Game.Player.GridPosNum.Y);
                    float dist = Vector2.Distance(p, _chestGridPos);
                    // CRITICAL: Never leash combat to _chestGridPos when still far away (> 55g) approaching the tree!
                    // Leashing to a distant tree drags Ranged kiting FORWARD into uncleared packs instead of backing away.
                    if (approaching && dist > 55f)
                    {
                        // Allow safe backward kiting (+35g) without drifting 240g+ away from the Sacred Flora
                        ctx.Combat.Profile.LeashAnchor = _chestGridPos;
                        ctx.Combat.Profile.LeashRadius = MathF.Min(dist + 35f, 140f);
                    }
                    else
                    {
                        ctx.Combat.Profile.LeashAnchor = _chestGridPos;
                        ctx.Combat.Profile.LeashRadius = _phase == HarvestPhase.Fighting ? 86f : 62f;
                    }
                }
                ctx.Combat.Tick(ctx);
            }
            finally
            {
                ctx.Combat.Profile.LeashAnchor = prevAnchor;
                ctx.Combat.Profile.LeashRadius = prevRadius;
            }
        }

        private void MoveForCombat(BotContext ctx)
        {
            var gc = ctx.Game;
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var target = ctx.Combat.BestTarget?.GridPosNum ?? ctx.Combat.DenseClusterCenter;

            if (ctx.Combat.Profile.Positioning == CombatPositioning.Ranged)
            {
                ctx.Navigation.SuppressDashForSpeed = true;
                // Enforce a safe ranged combat orbit around Sacred Flora: NEVER drag the archer straight back
                // into the tree center while hostiles/volatiles are nearby (prevents Harvest center-pack deaths!).
                if (_chestGridPos != Vector2.Zero && _phase != HarvestPhase.NavigateToChest)
                {
                    float distFromChest = Vector2.Distance(playerGrid, _chestGridPos);
                    float maxLeash = _phase == HarvestPhase.Fighting ? 86f : 58f;
                    if (distFromChest > maxLeash)
                    {
                        if (_phase == HarvestPhase.Fighting && ctx.Combat.InCombat)
                        {
                            // Orbit tangentially around the tree instead of running straight into the pack center
                            var toChest = Vector2.Normalize(_chestGridPos - playerGrid);
                            var tangent = new Vector2(-toChest.Y, toChest.X);
                            var orbitGoal = _chestGridPos - toChest * 64f + tangent * 22f;
                            MoveTowardTargetSmart(ctx, orbitGoal);
                        }
                        else
                        {
                            MoveTowardTargetSmart(ctx, _chestGridPos);
                        }
                        return;
                    }
                }
                if (ctx.Combat.WantsToMove)
                {
                    if (!ctx.Combat.BestTargetHasLOS && ctx.Combat.MoveTargetGrid != Vector2.Zero)
                    {
                        MoveTowardTargetSmart(ctx, ctx.Combat.MoveTargetGrid);
                    }
                    else if (ctx.Navigation.IsNavigating)
                    {
                        ctx.Navigation.ClearPath();
                    }
                    return; // Let CombatSystem's leashed Ranged kiting move freely, or navigate around LOS walls!
                }

                float maxShootRange = Math.Max(45f, ctx.Settings.Build.FightRange.Value * 1.1f);
                float targetDist = target == Vector2.Zero ? 0f : Vector2.Distance(playerGrid, target);
                bool canShoot = ctx.Combat.BestTarget != null && ctx.Combat.BestTargetHasLOS && targetDist <= maxShootRange;
                if (canShoot)
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                }
                else if (target != Vector2.Zero)
                {
                    if (_chestGridPos != Vector2.Zero && _phase != HarvestPhase.NavigateToChest &&
                        Vector2.Distance(target, _chestGridPos) > 48f)
                    {
                        // Orbit at a safe 54g standoff instead of running straight into the Harvest plot center
                        var dirFromChest = playerGrid - _chestGridPos;
                        var safeDir = dirFromChest.LengthSquared() > 1f ? Vector2.Normalize(dirFromChest) : new Vector2(1f, 0f);
                        var tangent = new Vector2(-safeDir.Y, safeDir.X);
                        MoveTowardTargetSmart(ctx, _chestGridPos + safeDir * 54f + tangent * 18f);
                    }
                    else
                    {
                        MoveTowardTargetSmart(ctx, target);
                    }
                }
                return;
            }

            if (ctx.Combat.IsChanneling)
            {
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                return;
            }

            if (target == Vector2.Zero) return;
            if (Vector2.Distance(playerGrid, target) <= 18f) return;

            MoveTowardTargetSmart(ctx, target);
        }

        private void MoveTowardTargetSmart(BotContext ctx, Vector2 targetGrid)
        {
            var gc = ctx.Game;
            ctx.Combat.ForceReleaseChannel();
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var pfGrid = gc.IngameState?.Data?.RawFramePathfindingData;
            bool clearWalk = pfGrid == null || Pathfinding.HasLineOfSight(pfGrid, playerGrid, targetGrid);
            if (clearWalk)
            {
                ctx.Navigation.MoveToward(gc, targetGrid);
            }
            else if (!ctx.Navigation.IsNavigating || (DateTime.Now - _lastNavIssuedAt).TotalMilliseconds >= 800)
            {
                ctx.Navigation.NavigateTo(gc, targetGrid);
                _lastNavIssuedAt = DateTime.Now;
            }
        }

        private bool TryFindNearestHostileNearChest(GameController gc, out Vector2 nearestPos)
        {
            nearestPos = Vector2.Zero;
            float bestDist = float.MaxValue;
            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Type != EntityType.Monster) continue;
                if (!entity.IsAlive || !entity.IsHostile || !entity.IsTargetable) continue;
                if (Vector2.Distance(_chestGridPos, entity.GridPosNum) > 65f) continue;
                float d = Vector2.Distance(playerGrid, entity.GridPosNum);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearestPos = entity.GridPosNum;
                }
            }
            return bestDist < float.MaxValue;
        }

        /// <summary>
        /// True if any alive hostile monster is still emerging / burrowed (!IsTargetable) near the Harvest roots.
        /// Prevents switching to Looting and walking onto the plot right as Wave 2 (e.g. Vivid Weta) erupts!
        /// </summary>
        private bool HasDormantHarvestMonstersNearChest(GameController gc)
        {
            if (_chestGridPos == Vector2.Zero) return false;
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity == null || !entity.IsValid || entity.Type != EntityType.Monster) continue;
                if (!entity.IsAlive || !entity.IsHostile || entity.IsTargetable) continue;
                if (Vector2.Distance(_chestGridPos, entity.GridPosNum) > 65f) continue;
                var meta = entity.Metadata ?? "";
                if (meta.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                    meta.Contains("LeagueHarvest", StringComparison.OrdinalIgnoreCase) ||
                    Vector2.Distance(_chestGridPos, entity.GridPosNum) <= 38f)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryGetChestTitleHeaderAbsCenter(GameController gc, Entity chest, out Vector2 absCenter)
        {
            absCenter = Vector2.Zero;
            var label = FindChestLabel(gc, chest);
            if (label == null || !label.IsVisible) return false;

            // Prefer Child[0] (the title bar at the top, away from the quick-use currency icon row)
            Element targetEl = label;
            if (label.ChildCount > 0)
            {
                var c0 = label.GetChildAtIndex(0);
                if (c0 != null && c0.IsVisible && c0.GetClientRect().Width > 40 && c0.GetClientRect().Height >= 14)
                    targetEl = c0;
            }

            var rect = targetEl.GetClientRect();
            if (rect.Width < 30 || rect.Height < 12) return false;

            var win = gc.Window.GetWindowRectangle();
            // Click near top center of the box (definitely above any currency buttons)
            float cx = rect.Center.X;
            float cy = targetEl == label ? rect.Top + Math.Min(16f, rect.Height * 0.22f) : rect.Center.Y;
            if (cx < 8 || cy < 8 || cx > win.Width - 8 || cy > win.Height - 8)
                return false;

            absCenter = new Vector2(win.X + cx, win.Y + cy);
            return true;
        }

        private static Element? FindChestLabel(GameController gc, Entity chest)
        {
            var ui = gc.IngameState?.IngameUi;
            if (ui == null) return null;

            var visible = ui.ItemsOnGroundLabelsVisible;
            if (visible != null)
            {
                foreach (var label in visible)
                {
                    if (label?.ItemOnGround != null &&
                        label.ItemOnGround.Id == chest.Id &&
                        label.Label != null)
                    {
                        return label.Label;
                    }
                }
            }

            // Fallback to full ItemsOnGroundLabels (borrowed from EssenceCorrupt) when a label
            // momentarily clips near the window border.
            var all = ui.ItemsOnGroundLabels;
            if (all != null)
            {
                foreach (var label in all)
                {
                    if (label?.ItemOnGround != null &&
                        label.ItemOnGround.Id == chest.Id &&
                        label.Label != null &&
                        label.Label.IsVisible)
                    {
                        return label.Label;
                    }
                }
            }
            return null;
        }

        private static string CollectElementText(Element root, int maxDepth, bool visibleOnly = true)
        {
            var sb = new StringBuilder();

            void Walk(Element el, int depth)
            {
                if (el == null || depth > maxDepth) return;
                // Skip hidden nodes (e.g. PoE 3.30's hidden root[0][1][4] vis=False text='Unidentified')
                // when reading live ground labels so stale hidden text never overrides live state.
                if (visibleOnly && !el.IsVisible) return;
                var text = el.TextNoTags;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append(text.Trim());
                }
                var children = el.Children;
                if (children == null) return;
                for (int i = 0; i < children.Count; i++)
                    Walk(children[i], depth + 1);
            }

            Walk(root, 0);
            return sb.ToString();
        }

        private static string SanitizeOneLine(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var cleaned = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return cleaned.Length > 140 ? cleaned[..140] + "..." : cleaned;
        }

        private static ItemRarity MapMonsterRarity(MonsterRarity r)
        {
            return r switch
            {
                MonsterRarity.Magic  => ItemRarity.Magic,
                MonsterRarity.Rare   => ItemRarity.Rare,
                MonsterRarity.Unique => ItemRarity.Unique,
                _                    => ItemRarity.Normal,
            };
        }

        private static string GetOrbPath(HarvestOrbType orb)
        {
            return orb switch
            {
                HarvestOrbType.Wisdom   => PathWisdom,
                HarvestOrbType.Scouring => PathScouring,
                HarvestOrbType.Alchemy  => PathAlchemy,
                HarvestOrbType.Chaos    => PathChaos,
                _ => "",
            };
        }

        private static bool IsInventoryOpen(GameController gc)
        {
            return gc.IngameState?.IngameUi?.InventoryPanel?.IsVisible == true;
        }

        private static bool HasItemOnCursor(GameController gc)
        {
            try
            {
                var cur = gc.IngameState?.IngameUi?.Cursor;
                return cur != null && (cur.ChildCount > 0 || cur.Action != MouseActionType.Free);
            }
            catch { return false; }
        }

        private void EnsureInventoryClosed(GameController gc)
        {
            if (!CanClick()) return;

            // Cancel UseItem / currency-on-cursor via safe RightClick (NEVER blind Escape, which
            // opens the PoE Pause/Options menu if InventoryPanel is already closed!).
            if (HasItemOnCursor(gc))
            {
                var win = gc.Window.GetWindowRectangleTimeCache;
                if (win.Width > 20 && win.Height > 20)
                {
                    var safePos = new Vector2(win.X + win.Width * 0.5f, win.Y + win.Height * 0.5f);
                    if (BotInput.RightClick(safePos))
                        _lastClickTime = DateTime.Now;
                }
                return;
            }

            if (IsInventoryOpen(gc))
            {
                if (BotInput.PressKey(Keys.I))
                    _lastClickTime = DateTime.Now;
            }
        }

        private void SetPhase(HarvestPhase phase, string status)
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
    }
}
