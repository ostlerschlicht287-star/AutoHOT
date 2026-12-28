using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;

namespace AutoExile.Mechanics
{
    /// <summary>
    /// Handles Abyss cracks in linear Delirium maps (e.g. Tropical Island with 1x Abyss Thread):
    ///   - Detects AbyssStartNode / AbyssCrack ahead of the player and walks onto it to activate.
    ///   - Follows the active Abyss crack / spawned monster packs while clearing.
    ///   - Explicitly kills Stygian Spire when spawned (sets Combat.PriorityTargetOverride).
    ///   - Opens Abyssal Trove ONLY when nearby and Delirium fog is not critically pressing.
    ///   - STRICT BLACKLIST against clicking or entering Abyssal Depths portals (also enforced globally in InteractionSystem).
    ///   - STRICT ANTI-BACKTRACK & TIMEOUT GUARD so Delirium fog NEVER drops!
    /// </summary>
    public class AbyssMechanic : IMapMechanic
    {
        public string Name => "Abyss";
        public string Status { get; private set; } = "";
        public Vector2? AnchorGridPos => _anchorPos;
        public bool IsEncounterActive => _phase == Phase.ApproachStart || _phase == Phase.FollowCrack ||
                                         _phase == Phase.KillPriorityBoss || _phase == Phase.OpenChest ||
                                         _phase == Phase.ClearPit || _phase == Phase.WaitFinalChest;
        public bool IsComplete => _phase == Phase.Complete || _phase == Phase.Abandoned;
        public bool IsRepeatable => true;

        private enum Phase
        {
            Idle,
            ApproachStart,
            FollowCrack,
            KillPriorityBoss,
            OpenChest,
            ClearPit,
            WaitFinalChest,
            Complete,
            Abandoned,
        }

        private Phase _phase = Phase.Idle;
        private long _startNodeId;
        private long _activeChestId;
        private Vector2? _anchorPos;
        private Vector2 _activationOrigin;
        private Vector2 _furthestPoint;
        private float _furthestDistFromOrigin;
        private DateTime _encounterStartedAt = DateTime.MinValue;
        private DateTime _lastCrackSeenAt = DateTime.MinValue;
        private DateTime _lastProgressAt = DateTime.MinValue;
        private DateTime _chestInteractStartedAt = DateTime.MinValue;
        private DateTime _finalChestWaitStartedAt = DateTime.MinValue;
        private string _activePriorityLabel = "";
        private readonly HashSet<long> _handledIds = new();
        private readonly HashSet<long> _visitedCrackIds = new();
        private readonly HashSet<long> _openedChestIds = new();
        private readonly HashSet<long> _loggedDepthsIds = new();
        private readonly List<Vector2> _abandonedCenters = new();
        private uint _lastAreaHash;

        // Per-map ROI telemetry (logged at map end for 2h benchmark)
        public int MapEncountersDetected { get; private set; }
        public int MapEncountersCompleted { get; private set; }
        public int MapEncountersAbandoned { get; private set; }
        public int MapChestsOpened { get; private set; }
        public int MapSpiresKilled { get; private set; }
        public int MapConsortsKilled { get; private set; }
        public double MapAbyssSeconds { get; private set; }

        public string FormatMapStats() =>
            $"enc={MapEncountersDetected}(ok={MapEncountersCompleted},ab={MapEncountersAbandoned}) chests={MapChestsOpened} spires={MapSpiresKilled} consorts={MapConsortsKilled} time={MapAbyssSeconds:F1}s";

        private struct AbyssFrameScan
        {
            public Entity? PriorityBoss; // Stygian Spire or Abyssal Consort
            public string PriorityLabel;
            public Entity? Chest;        // Abyssal Trove or Abyssal Hoard
            public Entity? LeadCrack;    // Furthest-forward unvisited active crack/pit node
            public bool HasAbyssMonsters;
            public List<Entity>? DepthsPortals;
        }

        private static bool IsAbyssChestEntity(Entity e)
        {
            if (e.Type != EntityType.Chest || !e.IsTargetable) return false;
            if (e.TryGetComponent<Chest>(out var c) && c.IsOpened) return false;
            var p = e.Path ?? "";
            var name = e.RenderName ?? "";
            return p.Contains("AbyssChest", StringComparison.OrdinalIgnoreCase) ||
                   p.Contains("AbyssHoard", StringComparison.OrdinalIgnoreCase) ||
                   p.Contains("AbyssalHoard", StringComparison.OrdinalIgnoreCase) ||
                   p.Contains("AbyssTrove", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Abyssal Trove", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Abyssal Hoard", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Тайник Бездны", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Сокровище Бездны", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Сундук Бездны", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAbyssSpireOrConsort(Entity e, out string label)
        {
            label = "";
            if (e.Type != EntityType.Monster || !e.IsAlive || !e.IsHostile || !e.IsTargetable)
                return false;
            var p = e.Path ?? "";
            var name = e.RenderName ?? "";
            if (p.Contains("AbyssSpire", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("StygianSpire", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("AbyssalSpire", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Stygian Spire", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Стигийский шпиль", StringComparison.OrdinalIgnoreCase))
            {
                label = "Stygian Spire";
                return true;
            }
            if (p.Contains("AbyssalConsort", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("ConsortOfTheDepths", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Abyssal Consort", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Консорт Бездны", StringComparison.OrdinalIgnoreCase))
            {
                label = "Abyssal Consort";
                return true;
            }
            return false;
        }

        /// <summary>
        /// Single-pass scan over OnlyValidEntities (replaces 5 separate full-list loops per frame for much higher FPS!).
        /// </summary>
        private AbyssFrameScan ScanAbyssWorld(GameController gc, Vector2 playerPos, float chestMaxDist)
        {
            var scan = new AbyssFrameScan { PriorityLabel = "" };
            float bestBossDist = 115f;
            float bestChestDist = chestMaxDist;
            float bestLeadDistFromOrigin = -1f;
            float bestFallbackDist = 145f;
            Entity? fallbackCrack = null;

            try
            {
                var ents = gc.EntityListWrapper.OnlyValidEntities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (e == null || !e.IsValid) continue;

                    if (IsAbyssalDepthsEntity(e))
                    {
                        (scan.DepthsPortals ??= new List<Entity>(2)).Add(e);
                        continue;
                    }

                    var p = e.Path ?? "";
                    if (e.Type == EntityType.Monster && e.IsAlive && e.IsHostile && e.IsTargetable)
                    {
                        if (IsAbyssSpireOrConsort(e, out var bLabel))
                        {
                            float d = Vector2.Distance(playerPos, e.GridPosNum);
                            if (d < bestBossDist)
                            {
                                bestBossDist = d;
                                scan.PriorityBoss = e;
                                scan.PriorityLabel = bLabel;
                            }
                        }
                        if (!scan.HasAbyssMonsters && p.Contains("Abyss", StringComparison.OrdinalIgnoreCase) &&
                            Vector2.Distance(playerPos, e.GridPosNum) <= 70f)
                        {
                            scan.HasAbyssMonsters = true;
                        }
                        continue;
                    }

                    if (e.Type == EntityType.Chest && !_openedChestIds.Contains(e.Id) && IsAbyssChestEntity(e))
                    {
                        float d = Vector2.Distance(playerPos, e.GridPosNum);
                        if (d <= bestChestDist)
                        {
                            bestChestDist = d;
                            scan.Chest = e;
                        }
                        continue;
                    }

                    if (_handledIds.Contains(e.Id)) continue;
                    if (p.Contains("AbyssNode", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("AbyssCrack", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("AbyssStartNode", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("AbyssFinalNode", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsNearAbandonedAbyss(e.GridPosNum)) continue;
                        float dPlayer = Vector2.Distance(playerPos, e.GridPosNum);
                        if (dPlayer > 145f) continue;

                        if (!_visitedCrackIds.Contains(e.Id))
                        {
                            float dOrigin = Vector2.Distance(_activationOrigin, e.GridPosNum);
                            // Prefer the FURTHEST-forward unvisited node along the crack, not a stale node behind us!
                            if (dOrigin > bestLeadDistFromOrigin)
                            {
                                bestLeadDistFromOrigin = dOrigin;
                                scan.LeadCrack = e;
                            }
                        }
                        else if (dPlayer < bestFallbackDist)
                        {
                            bestFallbackDist = dPlayer;
                            fallbackCrack = e;
                        }
                    }
                }
            }
            catch { }

            scan.LeadCrack ??= fallbackCrack;
            return scan;
        }

        /// <summary>
        /// Explicit blacklist matching Abyssal Depths entrance portals so NO system ever clicks or enters them.
        /// </summary>
        public static bool IsAbyssalDepthsEntity(Entity? e)
        {
            if (e == null) return false;
            var p = e.Path ?? "";
            var name = e.RenderName ?? "";

            if (name.Contains("Abyssal Depths", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Глубины Бездны", StringComparison.OrdinalIgnoreCase))
                return true;

            if (p.Contains("AbyssalDepths", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("AbyssDepths", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("AbyssSubArea", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("AbyssFinalNodeSubArea", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("AbyssPortal", StringComparison.OrdinalIgnoreCase))
                return true;

            if (e.Type == EntityType.AreaTransition &&
                (p.Contains("Abyss", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Abyss", StringComparison.OrdinalIgnoreCase)))
                return true;

            return false;
        }

        public bool Detect(BotContext ctx)
        {
            var cfg = ctx.Settings.Mechanics.Abyss;
            if (string.Equals(cfg.Mode.Value, MechanicMode.Skip.ToString(), StringComparison.OrdinalIgnoreCase))
                return false;

            var gc = ctx.Game;
            if (gc?.Player == null) return false;
            var curHash = gc.Area?.CurrentArea?.Hash ?? 0u;
            if (curHash != 0u && curHash != _lastAreaHash)
            {
                _lastAreaHash = curHash;
                _handledIds.Clear();
                _visitedCrackIds.Clear();
                _openedChestIds.Clear();
                _abandonedCenters.Clear();
                _loggedDepthsIds.Clear();
                MapEncountersDetected = 0;
                MapEncountersCompleted = 0;
                MapEncountersAbandoned = 0;
                MapChestsOpened = 0;
                MapSpiresKilled = 0;
                MapConsortsKilled = 0;
                MapAbyssSeconds = 0;
            }
            if (_phase != Phase.Idle && !IsComplete) return false;

            var playerPos = gc.Player.GridPosNum;
            Entity? best = null;
            float bestDist = 115f;

            try
            {
                var ents = gc.EntityListWrapper.OnlyValidEntities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (e == null || !e.IsValid) continue;
                    if (IsAbyssalDepthsEntity(e)) continue;
                    if (IsNearAbandonedAbyss(e.GridPosNum)) continue;

                    // Also pick up un-opened Abyssal Troves/Hoards sitting nearby even after crack closed!
                    if (!_openedChestIds.Contains(e.Id) && IsAbyssChestEntity(e))
                    {
                        float dc = Vector2.Distance(playerPos, e.GridPosNum);
                        if (dc <= 65f)
                        {
                            best = e;
                            bestDist = dc;
                            break;
                        }
                    }

                    if (_handledIds.Contains(e.Id)) continue;
                    var p = e.Path ?? "";
                    if (p.Contains("AbyssStartNode", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("AbyssNodeSmall", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("AbyssCrack", StringComparison.OrdinalIgnoreCase))
                    {
                        float d = Vector2.Distance(playerPos, e.GridPosNum);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = e;
                        }
                    }
                }
            }
            catch { }

            if (best == null) return false;

            _startNodeId = best.Id;
            _activeChestId = 0;
            _anchorPos = best.GridPosNum;
            _activationOrigin = best.GridPosNum; // Anchor at crack start itself, NOT playerPos up to 115g away!
            _furthestPoint = best.GridPosNum;
            _furthestDistFromOrigin = 0f;
            _encounterStartedAt = DateTime.Now;
            _lastCrackSeenAt = DateTime.Now;
            _lastProgressAt = DateTime.Now;
            _chestInteractStartedAt = DateTime.MinValue;
            _finalChestWaitStartedAt = DateTime.MinValue;
            _activePriorityLabel = "";
            MapEncountersDetected++;
            _phase = IsAbyssChestEntity(best) ? Phase.OpenChest : Phase.ApproachStart;
            Status = _phase == Phase.OpenChest
                ? $"Approaching Abyss chest ({bestDist:F0}g)"
                : $"Approaching Abyss ({bestDist:F0}g)";
            ctx.Log($"[Abyss] Detected {(IsAbyssChestEntity(best) ? "chest" : "crack")} at ({best.GridPosNum.X:F0},{best.GridPosNum.Y:F0}) dist={bestDist:F0}g");
            return true;
        }

        public MechanicResult Tick(BotContext ctx)
        {
            var gc = ctx.Game;
            if (gc?.Player == null) return MechanicResult.Idle;

            var cfg = ctx.Settings.Mechanics.Abyss;
            var playerPos = gc.Player.GridPosNum;
            double elapsed = (DateTime.Now - _encounterStartedAt).TotalSeconds;
            float maxSec = Math.Clamp(cfg.MaxEncounterSeconds.Value, 15f, 60f);

            // Hard time cap so Abyss NEVER causes Delirium fog to drop!
            if (elapsed > maxSec)
                return Abandon(ctx, $"timeout ({elapsed:F1}s) — keeping Delirium fog alive");

            bool fogActive = DeliriumMechanic.IsDeliriumFogActive(gc);
            float chestMaxDist = fogActive ? 65f : 85f;
            var scan = ScanAbyssWorld(gc, playerPos, chestMaxDist);

            // Register any spawned Abyssal Depths portal as a danger zone and NEVER enter it!
            if (scan.DepthsPortals != null)
            {
                for (int i = 0; i < scan.DepthsPortals.Count; i++)
                {
                    var dp = scan.DepthsPortals[i];
                    ctx.Interaction.DangerZones.Add(dp.GridPosNum);
                    if (_loggedDepthsIds.Add(dp.Id))
                        ctx.Log($"[Abyss] Blacklisted Abyssal Depths portal at ({dp.GridPosNum.X:F0},{dp.GridPosNum.Y:F0}) — NEVER entering");
                }
            }

            // 1. Stygian Spire OR Abyssal Consort priority kill!
            if (scan.PriorityBoss != null)
            {
                _phase = Phase.KillPriorityBoss;
                _activePriorityLabel = scan.PriorityLabel;
                _lastCrackSeenAt = DateTime.Now;
                _lastProgressAt = DateTime.Now;
                var bossPos = scan.PriorityBoss.GridPosNum;
                _anchorPos = bossPos;

                ctx.Combat.PriorityTargetOverride = scan.PriorityBoss;
                ctx.Combat.SuppressPositioning = false;
                ctx.Combat.Tick(ctx);

                float distBoss = Vector2.Distance(playerPos, bossPos);
                if (distBoss > 18f)
                {
                    if (!ctx.Navigation.IsNavigating || Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, bossPos) > 12f)
                        ctx.Navigation.NavigateTo(gc, bossPos);
                    ctx.Navigation.Tick(gc);
                }
                Status = $"Killing {_activePriorityLabel} ({distBoss:F0}g, {elapsed:F0}s)";
                return MechanicResult.InProgress;
            }
            else if (_phase == Phase.KillPriorityBoss)
            {
                ctx.Combat.PriorityTargetOverride = null;
                if (_activePriorityLabel == "Stygian Spire") MapSpiresKilled++;
                else if (_activePriorityLabel == "Abyssal Consort") MapConsortsKilled++;
                ctx.Log($"[Abyss] {_activePriorityLabel} killed after {elapsed:F1}s — checking reward chest");
                _finalChestWaitStartedAt = DateTime.Now;
                _phase = Phase.WaitFinalChest;
                return MechanicResult.InProgress;
            }

            // Always allow combat against Abyss packs!
            ctx.Combat.PriorityTargetOverride = null;
            ctx.Combat.SuppressPositioning = false;
            ctx.Combat.Tick(ctx);

            // 2. Open ALL Abyssal Troves & Abyssal Hoards along the crack and at the end!
            if (scan.Chest != null)
            {
                var chest = scan.Chest;
                float chestDist = Vector2.Distance(playerPos, chest.GridPosNum);
                string chestName = !string.IsNullOrWhiteSpace(chest.RenderName) ? chest.RenderName : "Abyss chest";

                if (_phase != Phase.OpenChest || _activeChestId != chest.Id)
                {
                    _phase = Phase.OpenChest;
                    _activeChestId = chest.Id;
                    _chestInteractStartedAt = DateTime.Now;
                }

                bool opened = !chest.IsTargetable ||
                              (chest.TryGetComponent<Chest>(out var chestComp) && chestComp.IsOpened);
                if (opened)
                {
                    _openedChestIds.Add(chest.Id);
                    MapChestsOpened++;
                    ctx.Log($"[Abyss] Opened {chestName} (#{MapChestsOpened}, id={chest.Id}) at {elapsed:F1}s");
                    _activeChestId = 0;
                    _lastProgressAt = DateTime.Now;
                    _finalChestWaitStartedAt = DateTime.Now;
                    // Return to following the crack if more pits/hoards remain; otherwise wait briefly for drops
                    _phase = scan.LeadCrack != null ? Phase.FollowCrack : Phase.WaitFinalChest;
                    return MechanicResult.InProgress;
                }

                if ((DateTime.Now - _chestInteractStartedAt).TotalSeconds >= 3.2)
                {
                    _openedChestIds.Add(chest.Id);
                    ctx.Log($"[Abyss] {chestName} interact timed out (3.2s) — continuing");
                    _activeChestId = 0;
                    _phase = scan.LeadCrack != null ? Phase.FollowCrack : Phase.WaitFinalChest;
                    return MechanicResult.InProgress;
                }

                ctx.Interaction.Tick(gc);
                if (!ctx.Interaction.IsBusy)
                    ctx.Interaction.InteractWithEntity(chest, ctx.Navigation);

                Status = $"Opening {chestName} ({chestDist:F0}g)";
                return MechanicResult.InProgress;
            }
            else if (_phase == Phase.OpenChest)
            {
                if (_activeChestId != 0)
                {
                    _openedChestIds.Add(_activeChestId);
                    MapChestsOpened++;
                    ctx.Log($"[Abyss] Abyss chest opened (#{MapChestsOpened}) after {elapsed:F1}s");
                    _activeChestId = 0;
                }
                _finalChestWaitStartedAt = DateTime.Now;
                _phase = scan.LeadCrack != null ? Phase.FollowCrack : Phase.WaitFinalChest;
                return MechanicResult.InProgress;
            }

            // 3. Follow the furthest-forward UNVISITED Abyss crack node (prevents false backtrack loops!)
            if (scan.LeadCrack != null)
            {
                var activeNode = scan.LeadCrack;
                _lastCrackSeenAt = DateTime.Now;
                var nPos = activeNode.GridPosNum;
                _anchorPos = nPos;

                float distToNode = Vector2.Distance(playerPos, nPos);
                if (distToNode <= 20f)
                {
                    if (_phase == Phase.ApproachStart)
                    {
                        _phase = Phase.FollowCrack;
                        _lastProgressAt = DateTime.Now;
                        ctx.Log("[Abyss] Crack triggered — following trail");
                    }
                    _visitedCrackIds.Add(activeNode.Id);
                }

                float distFromOrigin = Vector2.Distance(_activationOrigin, nPos);
                if (distFromOrigin > _furthestDistFromOrigin + 8f)
                {
                    _furthestDistFromOrigin = distFromOrigin;
                    _furthestPoint = nPos;
                    _lastProgressAt = DateTime.Now;
                }
                else
                {
                    float backtrack = Vector2.Distance(_furthestPoint, nPos);
                    if (!_visitedCrackIds.Contains(activeNode.Id) && backtrack > cfg.MaxBacktrackDistance.Value)
                        return Abandon(ctx, $"lead crack backtracked {backtrack:F0}g > {cfg.MaxBacktrackDistance.Value:F0}g limit");
                }

                if ((DateTime.Now - _lastProgressAt).TotalSeconds > 11.0 && !scan.HasAbyssMonsters)
                    return Abandon(ctx, $"no progress for 11s ({elapsed:F1}s)");

                if (distToNode > 24f)
                {
                    if (!ctx.Navigation.IsNavigating || Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, nPos) > 18f)
                        ctx.Navigation.NavigateTo(gc, nPos);
                    ctx.Navigation.Tick(gc);
                }
                Status = $"Following Abyss ({distToNode:F0}g, {elapsed:F0}s, chests={MapChestsOpened})";
                return MechanicResult.InProgress;
            }

            // 4. No active crack visible — clear remaining Abyss pack briefly, then wait up to 2.2s for final Trove/Hoard spawn
            if (scan.HasAbyssMonsters && (DateTime.Now - _lastCrackSeenAt).TotalSeconds < 6.5)
            {
                _phase = Phase.ClearPit;
                Status = $"Clearing Abyss pit pack (chests={MapChestsOpened})";
                return MechanicResult.InProgress;
            }

            if (_phase != Phase.WaitFinalChest)
            {
                _phase = Phase.WaitFinalChest;
                _finalChestWaitStartedAt = DateTime.Now;
            }
            if ((DateTime.Now - _finalChestWaitStartedAt).TotalSeconds < 2.2)
            {
                Status = "Waiting for Abyssal Trove/Hoard...";
                return MechanicResult.InProgress;
            }

            return CompleteEncounter(ctx, elapsed, $"Abyss complete (chests={MapChestsOpened})");
        }

        private MechanicResult CompleteEncounter(BotContext ctx, double elapsed, string reason)
        {
            ctx.Combat.PriorityTargetOverride = null;
            _handledIds.Add(_startNodeId);
            MapEncountersCompleted++;
            MapAbyssSeconds += elapsed;
            _phase = Phase.Complete;
            Status = reason;
            ctx.Log($"[Abyss] Completed after {elapsed:F1}s (chests={MapChestsOpened}, spires={MapSpiresKilled}, consorts={MapConsortsKilled})");
            return MechanicResult.Complete;
        }

        private bool IsNearAbandonedAbyss(Vector2 pos)
        {
            for (int i = 0; i < _abandonedCenters.Count; i++)
            {
                if (Vector2.Distance(pos, _abandonedCenters[i]) <= 150f)
                    return true;
            }
            return false;
        }

        private MechanicResult Abandon(BotContext ctx, string reason)
        {
            double elapsed = _encounterStartedAt != DateTime.MinValue
                ? (DateTime.Now - _encounterStartedAt).TotalSeconds
                : 0;
            ctx.Combat.PriorityTargetOverride = null;
            _handledIds.Add(_startNodeId);
            if (_anchorPos.HasValue) _abandonedCenters.Add(_anchorPos.Value);
            _abandonedCenters.Add(_activationOrigin);
            _abandonedCenters.Add(_furthestPoint);
            try
            {
                if (ctx.Game?.EntityListWrapper?.OnlyValidEntities != null)
                {
                    foreach (var e in ctx.Game.EntityListWrapper.OnlyValidEntities)
                    {
                        if (e == null || !e.IsValid) continue;
                        var p = e.Path ?? "";
                        if (p.Contains("AbyssNode", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("AbyssCrack", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("AbyssStartNode", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("AbyssFinalNode", StringComparison.OrdinalIgnoreCase))
                        {
                            _handledIds.Add(e.Id);
                        }
                    }
                }
            }
            catch { }
            MapEncountersAbandoned++;
            MapAbyssSeconds += elapsed;
            _phase = Phase.Abandoned;
            Status = $"Abyss abandoned ({reason})";
            ctx.Log($"[Abyss] Abandoning: {reason} (chests={MapChestsOpened})");
            return MechanicResult.Abandoned;
        }

        public void Reset()
        {
            _phase = Phase.Idle;
            _startNodeId = 0;
            _activeChestId = 0;
            _anchorPos = null;
            _encounterStartedAt = DateTime.MinValue;
            _lastCrackSeenAt = DateTime.MinValue;
            _lastProgressAt = DateTime.MinValue;
            _chestInteractStartedAt = DateTime.MinValue;
            _finalChestWaitStartedAt = DateTime.MinValue;
            _activePriorityLabel = "";
            Status = "";
        }
    }
}
