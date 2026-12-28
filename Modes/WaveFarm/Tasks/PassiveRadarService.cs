using System.Numerics;
using AutoExile.Mechanics;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;

namespace AutoExile.Modes.WaveFarm.Tasks
{
    /// <summary>
    /// Decoupled map-wide passive radar for Shrines, Eldritch Altars, Augury Cauldrons,
    /// Harvest chests, and Legion Monoliths.
    /// Automatically pauses during heavy combat (12+ mobs or urgent dodge) so FPS stays smooth
    /// in dense packs and immediately resumes once the pack thins.
    /// </summary>
    public readonly record struct TileEntitySnapshot(
        uint Id,
        string Path,
        string RenderName,
        Vector2 GridPosNum,
        EntityType Type,
        Entity Entity);

    public sealed class PassiveRadarService
    {
        private const int PassiveScanIntervalMs = 2000;
        private const int EmptyTileRetryMs = 3500;
        private const int TileMoveRefreshCooldownMs = 6000;
        private const float TileMoveRefreshDistGrid = 120f;
        private const int HeavyCombatMobThreshold = 12;
        private const double OpeningStrongboxMaxSeconds = 15.0;

        private static uint _tileCacheAreaHash;
        private static DateTime _tileCacheAt = DateTime.MinValue;
        private static bool _tileCachePopulated;
        private static Vector2 _tileCachePlayerPos;
        private static List<TileEntitySnapshot> _tileCache = new();

        /// <summary>
        /// Single shared, movement-gated cache of relevant Data.TileEntities across ALL radar scanners
        /// (Shrines, Strongboxes, Harvest, Legion, Augury, Mirage, BossRadar). Refreshes only on new
        /// AreaHash or after moving >= 120g (and >= 6s elapsed) so streamed chunks are discovered
        /// without causing recurring 100-487ms remote memory stalls every 2.5 seconds.
        /// </summary>
        public static IReadOnlyList<TileEntitySnapshot> GetCachedTileEntities(ExileCore.GameController? gc)
        {
            var area = gc?.Area?.CurrentArea;
            if (gc == null || area == null || area.IsHideout || area.IsTown)
                return Array.Empty<TileEntitySnapshot>();

            uint hash = area.Hash;
            var now = DateTime.Now;
            var pPos = gc.Player != null ? new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y) : Vector2.Zero;
            if (hash == _tileCacheAreaHash)
            {
                double ageMs = (now - _tileCacheAt).TotalMilliseconds;
                if (_tileCachePopulated)
                {
                    if (ageMs < TileMoveRefreshCooldownMs || Vector2.Distance(pPos, _tileCachePlayerPos) < TileMoveRefreshDistGrid)
                        return _tileCache;
                }
                else if (ageMs < EmptyTileRetryMs)
                {
                    return _tileCache;
                }
            }

            _tileCacheAreaHash = hash;
            _tileCacheAt = now;
            _tileCachePlayerPos = pPos;
            var list = new List<TileEntitySnapshot>(32);
            try
            {
                var tileEntities = gc.IngameState?.Data?.TileEntities;
                if (tileEntities != null)
                {
                    foreach (var te in tileEntities)
                    {
                        if (te == null || te.Id == 0) continue;
                        var p = te.Path;
                        if (string.IsNullOrEmpty(p)) continue;
                        bool interesting =
                            te.Type == EntityType.Shrine ||
                            te.Type == EntityType.AreaTransition ||
                            (te.Type == EntityType.Monster && te.Rarity == MonsterRarity.Unique) ||
                            p.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Legion", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Augury", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Faridun", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Shrines", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Strongbox", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                            p.Contains("Arena", StringComparison.OrdinalIgnoreCase);
                        if (!interesting) continue;
                        var pos = te.GridPosNum;
                        if (pos.X <= 0f && pos.Y <= 0f) continue;
                        list.Add(new TileEntitySnapshot(te.Id, p, te.RenderName ?? "", pos, te.Type, te));
                    }
                }
            }
            catch { }
            _tileCache = list;
            _tileCachePopulated = list.Count > 0;
            return _tileCache;
        }

        public static void ClearTileCache()
        {
            _tileCacheAreaHash = 0;
            _tileCacheAt = DateTime.MinValue;
            _tileCachePopulated = false;
            _tileCache = new List<TileEntitySnapshot>();
        }

        private DateTime _lastPassiveScan = DateTime.MinValue;
        private uint _trackedAreaHash;
        private readonly HashSet<uint> _completedShrineIds = new();
        private readonly Dictionary<uint, Vector2> _rememberedShrines = new();
        private readonly HashSet<uint> _completedStrongboxIds = new();
        private readonly Dictionary<uint, Vector2> _rememberedStrongboxes = new();
        private readonly Dictionary<uint, (Vector2 Pos, DateTime StartedAt)> _openingStrongboxes = new();

        public IReadOnlyDictionary<uint, Vector2> RememberedShrines => _rememberedShrines;
        public IReadOnlyDictionary<uint, Vector2> RememberedStrongboxes => _rememberedStrongboxes;
        public IReadOnlyDictionary<uint, (Vector2 Pos, DateTime StartedAt)> OpeningStrongboxes => _openingStrongboxes;

        public bool IsShrineCompleted(uint id) => _completedShrineIds.Contains(id);
        public bool IsStrongboxCompleted(uint id) => _completedStrongboxIds.Contains(id);

        public void MarkShrineCompleted(uint id)
        {
            _completedShrineIds.Add(id);
            _rememberedShrines.Remove(id);
        }

        public void ForgetShrine(uint id)
        {
            _rememberedShrines.Remove(id);
        }

        public void MarkStrongboxOpening(uint id, Vector2 pos)
        {
            _rememberedStrongboxes.Remove(id);
            if (!_completedStrongboxIds.Contains(id))
                _openingStrongboxes[id] = (pos, DateTime.Now);
        }

        public void MarkStrongboxCompleted(uint id)
        {
            _completedStrongboxIds.Add(id);
            _rememberedStrongboxes.Remove(id);
            _openingStrongboxes.Remove(id);
        }

        public void ForgetStrongbox(uint id)
        {
            _rememberedStrongboxes.Remove(id);
            _openingStrongboxes.Remove(id);
        }

        public void Reset()
        {
            _lastPassiveScan = DateTime.MinValue;
            // Keep _completedShrineIds, _completedStrongboxIds, and _openingStrongboxes across
            // portal re-entries into the SAME map (all cleared on new _trackedAreaHash in Tick)
            // so re-entering after a death never re-spots already-taken Shrines or opened Strongboxes!
            _rememberedShrines.Clear();
            _rememberedStrongboxes.Clear();
        }

        public static bool IsStrongboxEntity(Entity? chest, out Chest? chestComp)
        {
            chestComp = null;
            if (chest == null || !chest.IsValid) return false;
            var path = chest.Path ?? "";
            if (path.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Legion", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Augury", StringComparison.OrdinalIgnoreCase))
                return false;

            try { chest.TryGetComponent(out chestComp); } catch { }
            return chestComp?.IsStrongbox == true ||
                   path.Contains("StrongBoxes", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains("Strongbox", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Runs the throttled 500ms passive radar unless paused for AtlasBossRush or heavy combat.
        /// </summary>
        public void Tick(
            BotContext ctx,
            Vector2 playerPos,
            bool atlasBossRush,
            WorldThreatSnapshot safety,
            IReadOnlySet<long> failedInteractables)
        {
            if (atlasBossRush) return;

            var curArea = ctx.Game?.Area?.CurrentArea;
            if (curArea != null && !curArea.IsHideout && !curArea.IsTown)
            {
                uint areaHash = curArea.Hash;
                if (areaHash != 0 && areaHash != _trackedAreaHash)
                {
                    _trackedAreaHash = areaHash;
                    _completedShrineIds.Clear();
                    _completedStrongboxIds.Clear();
                    _rememberedShrines.Clear();
                    _rememberedStrongboxes.Clear();
                    _openingStrongboxes.Clear();
                }
            }

            // FPS protection: skip expensive TileEntities & map-wide scans while dodging or fighting 12+ mobs
            if (safety.DodgeUrgent ||
                safety.LiveHostileCount >= HeavyCombatMobThreshold ||
                ctx.Combat.NearbyMonsterCount >= HeavyCombatMobThreshold)
            {
                return;
            }

            if ((DateTime.Now - _lastPassiveScan).TotalMilliseconds < StaggeredScanIntervalMs)
                return;

            _lastPassiveScan = DateTime.Now;

            // Stagger the 6 map-wide scanners across ticks (~340ms each -> ~2.0s full cycle)
            // instead of running all 6 synchronously inside one 12-44ms frame spike.
            int slot = _radarScanSlot++ % 6;
            using (ctx.Perf.SectionScope("passiveRadar.tick"))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var mechSettings = ctx.Settings.Mechanics;
                switch (slot)
                {
                    case 0:
                        ScanAndRememberShrines(ctx, playerPos, failedInteractables);
                        break;
                    case 1:
                        ScanAndRememberStrongboxes(ctx, playerPos, failedInteractables);
                        break;
                    case 2:
                        ctx.AltarHandler.ScanAndRememberAltars(ctx);
                        break;
                    case 3:
                        if (!string.Equals(mechSettings.Harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var m in ctx.Mechanics.AllMechanics)
                                if (m is HarvestMechanic harvMem) { harvMem.ScanAndRememberChests(ctx); break; }
                        }
                        break;
                    case 4:
                        if (!string.Equals(mechSettings.Augury.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase) ||
                            mechSettings.Augury.InvokeFatesAtBoss.Value)
                        {
                            foreach (var m in ctx.Mechanics.AllMechanics)
                                if (m is AuguryMechanic augMem) { augMem.ScanAndRememberCauldrons(ctx); break; }
                        }
                        break;
                    case 5:
                        if (!string.Equals(mechSettings.Legion.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var m in ctx.Mechanics.AllMechanics)
                                if (m is LegionMechanic legMem) { legMem.ScanAndRememberMonoliths(ctx); break; }
                        }
                        break;
                }
                long total = sw.ElapsedMilliseconds;
                if (total >= 40)
                    ctx.Log($"[Perf][Radar] slot={slot} took {total}ms");
            }
        }

        private int _radarScanSlot;
        private const double StaggeredScanIntervalMs = 900.0;

        private void ScanAndRememberShrines(
            BotContext ctx,
            Vector2 playerPos,
            IReadOnlySet<long> failedInteractables)
        {
            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter == null || !inter.IsEnabled(inter.Shrines)) return;
            var gc = ctx.Game;
            if (gc?.Area?.CurrentArea == null || gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown)
                return;

            var seenLiveIds = new HashSet<uint>();
            void InspectLiveShrine(Entity? shrine)
            {
                if (shrine == null || !shrine.IsValid || shrine.Id == 0) return;
                seenLiveIds.Add(shrine.Id);
                bool unavailable = !shrine.IsTargetable ||
                                   failedInteractables.Contains(shrine.Id) ||
                                   _completedShrineIds.Contains(shrine.Id);
                if (!unavailable)
                {
                    try
                    {
                        if (shrine.TryGetComponent<Shrine>(out var shComp) &&
                            shComp != null && !shComp.IsAvailable)
                            unavailable = true;
                    }
                    catch { }
                }
                if (unavailable)
                {
                    _completedShrineIds.Add(shrine.Id);
                    _rememberedShrines.Remove(shrine.Id);
                    return;
                }
                if (!_rememberedShrines.ContainsKey(shrine.Id))
                    ctx.Log($"[Radar] Remembered Shrine '{shrine.RenderName}' (id={shrine.Id}) at ({shrine.GridPosNum.X:F0},{shrine.GridPosNum.Y:F0})");
                _rememberedShrines[shrine.Id] = shrine.GridPosNum;
            }

            foreach (var s in ctx.Entities.Shrines)
                InspectLiveShrine(s);

            if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Shrine, out var liveShrines))
            {
                foreach (var s in liveShrines)
                    InspectLiveShrine(s);
            }

            // Long-range TileEntities radar (~360-400g) for Shrines (shared 2.5s snapshot cache)
            try
            {
                var tileEntities = GetCachedTileEntities(gc);
                foreach (var te in tileEntities)
                {
                    if (failedInteractables.Contains(te.Id) ||
                        _completedShrineIds.Contains(te.Id))
                        continue;
                    if (te.Type != EntityType.Shrine &&
                        !te.Path.Contains("/Shrines/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (seenLiveIds.Contains(te.Id)) continue;
                    var pos = te.GridPosNum;
                    if (!_rememberedShrines.ContainsKey(te.Id))
                    {
                        _rememberedShrines[te.Id] = pos;
                        ctx.Log($"[Radar] TileRadar spotted Shrine id={te.Id} at ({pos.X:F0},{pos.Y:F0})");
                    }
                }
            }
            catch { }

            // Prune remembered shrines when we arrive near them and no available live shrine exists
            if (_rememberedShrines.Count > 0)
            {
                List<uint>? stale = null;
                foreach (var kv in _rememberedShrines)
                {
                    if (failedInteractables.Contains(kv.Key) || _completedShrineIds.Contains(kv.Key))
                    {
                        (stale ??= new()).Add(kv.Key);
                        continue;
                    }
                    if (Vector2.Distance(playerPos, kv.Value) <= 38f && !seenLiveIds.Contains(kv.Key))
                    {
                        ctx.Log($"[Radar] Pruned absent Shrine id={kv.Key} at ({kv.Value.X:F0},{kv.Value.Y:F0})");
                        _completedShrineIds.Add(kv.Key);
                        (stale ??= new()).Add(kv.Key);
                    }
                }
                if (stale != null)
                    foreach (var id in stale)
                        _rememberedShrines.Remove(id);
            }
        }

        private void ScanAndRememberStrongboxes(
            BotContext ctx,
            Vector2 playerPos,
            IReadOnlySet<long> failedInteractables)
        {
            var inter = ctx.Settings.Mechanics.Interactables;
            if (inter == null || !inter.IsEnabled(inter.Strongboxes)) return;
            var gc = ctx.Game;
            if (gc?.Area?.CurrentArea == null || gc.Area.CurrentArea.IsHideout || gc.Area.CurrentArea.IsTown)
                return;

            var now = DateTime.Now;
            var seenLiveIds = new HashSet<uint>();

            void InspectLiveChest(Entity? chest)
            {
                if (chest == null || !chest.IsValid || chest.Id == 0) return;
                if (!IsStrongboxEntity(chest, out var chestComp)) return;
                if (!seenLiveIds.Add(chest.Id)) return;

                bool opened = chest.IsOpened || chestComp?.IsOpened == true;
                if (opened || failedInteractables.Contains(chest.Id) || _completedStrongboxIds.Contains(chest.Id))
                {
                    _completedStrongboxIds.Add(chest.Id);
                    _rememberedStrongboxes.Remove(chest.Id);
                    _openingStrongboxes.Remove(chest.Id);
                    return;
                }

                bool lockedOrActive = chestComp?.IsLocked == true || !chest.IsTargetable;
                if (lockedOrActive)
                {
                    _rememberedStrongboxes.Remove(chest.Id);
                    if (!_openingStrongboxes.ContainsKey(chest.Id))
                        _openingStrongboxes[chest.Id] = (chest.GridPosNum, now);
                    return;
                }

                if (_openingStrongboxes.ContainsKey(chest.Id))
                {
                    _rememberedStrongboxes.Remove(chest.Id);
                    return;
                }

                if (!_rememberedStrongboxes.ContainsKey(chest.Id))
                    ctx.Log($"[Radar] Remembered Strongbox '{chest.RenderName ?? "Strongbox"}' (id={chest.Id}) at ({chest.GridPosNum.X:F0},{chest.GridPosNum.Y:F0})");
                _rememberedStrongboxes[chest.Id] = chest.GridPosNum;
            }

            foreach (var c in ctx.Entities.Chests)
                InspectLiveChest(c);

            if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.Chest, out var liveChests))
            {
                foreach (var c in liveChests)
                    InspectLiveChest(c);
            }

            // Long-range TileEntities radar (~360-400g) for Strongboxes (shared 2.5s snapshot cache)
            try
            {
                var tileEntities = GetCachedTileEntities(gc);
                foreach (var te in tileEntities)
                {
                    if (seenLiveIds.Contains(te.Id) ||
                        failedInteractables.Contains(te.Id) ||
                        _completedStrongboxIds.Contains(te.Id) ||
                        _openingStrongboxes.ContainsKey(te.Id))
                        continue;
                    var p = te.Path;
                    if (p.Contains("Harvest", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("Legion", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("Augury", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!p.Contains("StrongBoxes", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains("Strongbox", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var pos = te.GridPosNum;
                    if (!_rememberedStrongboxes.ContainsKey(te.Id))
                    {
                        _rememberedStrongboxes[te.Id] = pos;
                        ctx.Log($"[Radar] TileRadar spotted Strongbox id={te.Id} at ({pos.X:F0},{pos.Y:F0})");
                    }
                }
            }
            catch { }

            // Prune remembered strongboxes when we arrive near them and no live unopened strongbox exists
            if (_rememberedStrongboxes.Count > 0)
            {
                List<uint>? stale = null;
                foreach (var kv in _rememberedStrongboxes)
                {
                    if (failedInteractables.Contains(kv.Key) || _completedStrongboxIds.Contains(kv.Key))
                    {
                        (stale ??= new()).Add(kv.Key);
                        continue;
                    }
                    if (Vector2.Distance(playerPos, kv.Value) <= 38f && !seenLiveIds.Contains(kv.Key))
                    {
                        _completedStrongboxIds.Add(kv.Key);
                        (stale ??= new()).Add(kv.Key);
                    }
                }
                if (stale != null)
                    foreach (var id in stale)
                        _rememberedStrongboxes.Remove(id);
            }

            // Expire opening strongboxes after max wait window (15s) or if marked failed/completed
            if (_openingStrongboxes.Count > 0)
            {
                List<uint>? expired = null;
                foreach (var kv in _openingStrongboxes)
                {
                    if (failedInteractables.Contains(kv.Key) ||
                        _completedStrongboxIds.Contains(kv.Key) ||
                        (now - kv.Value.StartedAt).TotalSeconds >= OpeningStrongboxMaxSeconds)
                    {
                        (expired ??= new()).Add(kv.Key);
                    }
                }
                if (expired != null)
                {
                    foreach (var id in expired)
                    {
                        _completedStrongboxIds.Add(id);
                        _openingStrongboxes.Remove(id);
                    }
                }
            }
        }
    }
}
