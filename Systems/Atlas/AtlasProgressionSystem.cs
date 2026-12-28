using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.Elements.InventoryElements;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;

namespace AutoExile.Systems
{
    public enum AtlasMapBand
    {
        White,  // T1-T5  (Magic+)
        Yellow, // T6-T10 (Rare)
        Red,    // T11-T16 (Corrupted Rare)
        Unique, // Unique map (run as-is)
    }

    public enum AtlasCraftAction
    {
        Ready,
        Identify,
        ApplyTransmute,
        ApplyAlchemy,
        ApplyRegal,
        ApplyScouring,
        ApplyChaos,
        ApplyAlteration,
        ApplyVaal,
        BrickDiscard,
        MissingCurrency,
    }

    public enum AtlasCraftOutcome
    {
        None,
        Ready,
        Bricked,
        MissingCurrency,
        NoSuitableMap,
    }

    public sealed record AtlasNodeCandidate(
        string AreaId,
        string MapName,
        int BaseTier,
        bool IsUnique,
        bool IsCompletedWithoutBonus,
        bool IsAdjacentToCompleted,
        bool IsSupportedInDb);

    public sealed record AtlasProgressSnapshot(
        int TotalTrackableNodes,
        int BonusCompletedCount,
        int CompletedCount,
        List<AtlasNodeCandidate> UncompletedNodes);

    public sealed record AtlasSelectionOptions(
        int MinTier,
        int MaxTier,
        bool RunUniqueMaps,
        bool RequireAvailableMap = false);

    public readonly record struct AtlasMapState(
        int EffectiveTier,
        ItemRarity Rarity,
        bool IsIdentified,
        bool IsCorrupted,
        bool IsSafe,
        bool IsUniqueMap);

    public readonly record struct AtlasCraftRules(
        bool UseAlchemyForWhiteMaps,
        bool UseVaalForRedMaps,
        bool AllowUnidentifiedCorrupted);

    public readonly record struct AtlasCurrencyAvailability(
        bool HasWisdom,
        bool HasTransmute,
        bool HasAlteration,
        bool HasAlchemy,
        bool HasRegal,
        bool HasScouring,
        bool HasChaos,
        bool HasVaal);

    /// <summary>
    /// Per-run configuration passed into StashSystem &amp; HideoutFlow when crafting/withdrawing
    /// a map for Atlas Progression.
    /// </summary>
    public sealed class AtlasCraftConfig
    {
        public required string TargetMapName { get; init; }
        public required string TargetAreaId { get; init; }
        public required int TargetNodeBaseTier { get; init; }
        public required int MaxTier { get; init; }
        public required bool IsUniqueTarget { get; init; }
        public required AtlasCraftRules Rules { get; init; }
        public required string DangerousModsCsv { get; init; }
        public string? MapStashTabName { get; init; }
        public required HashSet<long> BrickedMapAddresses { get; init; }
        public Action<IReadOnlyCollection<int>, IReadOnlyCollection<string>>? OnStashMapsScanned { get; init; }
    }

    /// <summary>
    /// Pure, deterministic PoE 3.30 Atlas bonus crafting &amp; Vaal-brick rule engine.
    /// Verified PoE 3.30 bonus rules:
    ///   - White  (T1-T5)  : Magic or higher (safe)
    ///   - Yellow (T6-T10) : Rare (safe)
    ///   - Red    (T11-T16): Corrupted Rare (safe; Vaal Orb applied AFTER Rare + safe check)
    ///   - Unique          : Run as-is (identified, safe)
    /// </summary>
    public static class AtlasCraftPlanner
    {
        public static AtlasMapBand GetBand(int effectiveTier, bool isUnique)
        {
            if (isUnique) return AtlasMapBand.Unique;
            if (effectiveTier >= 11) return AtlasMapBand.Red;
            if (effectiveTier >= 6) return AtlasMapBand.Yellow;
            return AtlasMapBand.White;
        }

        /// <summary>
        /// Evaluate the current state of a map item against PoE 3.30 Atlas bonus requirements,
        /// dangerous mods, Vaal-brick conditions, and available crafting orbs.
        /// </summary>
        public static (AtlasCraftAction Action, string Reason) Evaluate(
            AtlasMapState map,
            AtlasCraftRules rules,
            AtlasCurrencyAvailability orbs,
            int expectedMinTier)
        {
            // 1. Unique maps cannot be modified with standard orbs
            if (map.IsUniqueMap || map.Rarity == ItemRarity.Unique)
            {
                if (!map.IsIdentified)
                {
                    if (map.IsCorrupted)
                        return rules.AllowUnidentifiedCorrupted
                            ? (AtlasCraftAction.Ready, "Corrupted unidentified Unique map allowed")
                            : (AtlasCraftAction.BrickDiscard, "Corrupted unidentified Unique map disallowed");
                    return orbs.HasWisdom
                        ? (AtlasCraftAction.Identify, "Identify Unique map")
                        : (AtlasCraftAction.MissingCurrency, "Missing Scroll of Wisdom");
                }
                if (!map.IsSafe)
                    return (AtlasCraftAction.BrickDiscard, "Unique map has blacklisted dangerous mod");
                return (AtlasCraftAction.Ready, "Unique map ready");
            }

            int effectiveTier = Math.Max(1, map.EffectiveTier);
            // PoE 3.28-3.30 official rule: Atlas Bonus Objective rarity/corruption requirement
            // is determined by the ATLAS NODE'S tier (expectedMinTier), NOT the higher tier of the
            // MapKey item slotted into it (e.g. a non-corrupted Rare T12 MapKey grants bonus on
            // White T1-T5 and Yellow T6-T10 nodes without needing a Vaal Orb!).
            int bonusRuleTier = expectedMinTier > 0 ? expectedMinTier : effectiveTier;
            var band = GetBand(bonusRuleTier, isUnique: false);

            // Guard for BOTH corrupted and non-corrupted maps: map tier must meet target node BaseTier
            if (expectedMinTier > 0 && effectiveTier < expectedMinTier)
                return (AtlasCraftAction.BrickDiscard, $"Map tier T{effectiveTier} < required node tier T{expectedMinTier}");

            // 2. Corrupted maps (including right after applying Vaal Orb) — strict Vaal-brick guard!
            if (map.IsCorrupted)
            {
                if (expectedMinTier > 0 && effectiveTier < expectedMinTier)
                    return (AtlasCraftAction.BrickDiscard, $"Vaal brick: tier T{effectiveTier} < required T{expectedMinTier}");

                if (!map.IsIdentified)
                {
                    if (!rules.AllowUnidentifiedCorrupted)
                        return (AtlasCraftAction.BrickDiscard, "Vaal brick: corrupted unidentified map disallowed");

                    // Even if unid corrupted is allowed, verify rarity still meets Atlas bonus condition!
                    if (band == AtlasMapBand.Red && map.Rarity != ItemRarity.Rare)
                        return (AtlasCraftAction.BrickDiscard, $"Vaal brick: Red corrupted unid map is {map.Rarity} (needs Rare)");
                    if (band == AtlasMapBand.Yellow && map.Rarity != ItemRarity.Rare)
                        return (AtlasCraftAction.BrickDiscard, $"Vaal brick: Yellow corrupted unid map is {map.Rarity} (needs Rare)");
                    if (map.Rarity == ItemRarity.Normal)
                        return (AtlasCraftAction.BrickDiscard, "Vaal brick: corrupted Normal map grants no bonus");

                    return (AtlasCraftAction.Ready, $"Corrupted unid T{effectiveTier} ({map.Rarity}) allowed");
                }

                if (!map.IsSafe)
                    return (AtlasCraftAction.BrickDiscard, $"Vaal brick: dangerous mod on corrupted T{effectiveTier}");

                if (band == AtlasMapBand.Red && map.Rarity != ItemRarity.Rare)
                    return (AtlasCraftAction.BrickDiscard, $"Vaal brick: Red corrupted T{effectiveTier} is {map.Rarity} (needs Rare)");
                if (band == AtlasMapBand.Yellow && map.Rarity != ItemRarity.Rare)
                    return (AtlasCraftAction.BrickDiscard, $"Vaal brick: Yellow corrupted T{effectiveTier} is {map.Rarity} (needs Rare)");
                if (map.Rarity == ItemRarity.Normal)
                    return (AtlasCraftAction.BrickDiscard, $"Vaal brick: corrupted Normal T{effectiveTier} grants no bonus");

                return (AtlasCraftAction.Ready, $"Corrupted T{effectiveTier} {map.Rarity} meets Atlas bonus");
            }

            // 3. Non-corrupted maps: identify first
            if (!map.IsIdentified)
            {
                return orbs.HasWisdom
                    ? (AtlasCraftAction.Identify, $"Identify T{effectiveTier} map")
                    : (AtlasCraftAction.MissingCurrency, "Missing Scroll of Wisdom");
            }

            // 4. White maps (T1-T5): Magic or Rare (safe)
            if (band == AtlasMapBand.White)
            {
                if (map.Rarity == ItemRarity.Normal)
                {
                    if (rules.UseAlchemyForWhiteMaps)
                    {
                        if (orbs.HasAlchemy) return (AtlasCraftAction.ApplyAlchemy, $"White T{effectiveTier} Normal -> Orb of Alchemy");
                        if (orbs.HasTransmute) return (AtlasCraftAction.ApplyTransmute, $"White T{effectiveTier} Normal -> Orb of Transmutation (no Alch)");
                        return (AtlasCraftAction.MissingCurrency, "Missing Orb of Alchemy / Transmutation for White map");
                    }
                    else
                    {
                        if (orbs.HasTransmute) return (AtlasCraftAction.ApplyTransmute, $"White T{effectiveTier} Normal -> Orb of Transmutation");
                        if (orbs.HasAlchemy) return (AtlasCraftAction.ApplyAlchemy, $"White T{effectiveTier} Normal -> Orb of Alchemy (no Transmute)");
                        return (AtlasCraftAction.MissingCurrency, "Missing Orb of Transmutation / Alchemy for White map");
                    }
                }

                if (map.Rarity == ItemRarity.Magic)
                {
                    if (!map.IsSafe)
                    {
                        if (orbs.HasAlteration) return (AtlasCraftAction.ApplyAlteration, $"White T{effectiveTier} Magic has dangerous mod -> Alteration");
                        if (orbs.HasScouring && (orbs.HasTransmute || orbs.HasAlchemy))
                            return (AtlasCraftAction.ApplyScouring, $"White T{effectiveTier} Magic has dangerous mod -> Scouring");
                        return (AtlasCraftAction.MissingCurrency, "Missing Alteration/Scouring to reroll dangerous White Magic map");
                    }
                    return (AtlasCraftAction.Ready, $"White T{effectiveTier} Magic ready for Atlas bonus");
                }

                // Rare White map
                if (!map.IsSafe)
                {
                    if (orbs.HasChaos) return (AtlasCraftAction.ApplyChaos, $"White T{effectiveTier} Rare has dangerous mod -> Chaos");
                    if (orbs.HasScouring && (orbs.HasAlchemy || orbs.HasTransmute))
                        return (AtlasCraftAction.ApplyScouring, $"White T{effectiveTier} Rare has dangerous mod -> Scouring");
                    return (AtlasCraftAction.MissingCurrency, "Missing Chaos/Scouring to reroll dangerous White Rare map");
                }
                return (AtlasCraftAction.Ready, $"White T{effectiveTier} Rare ready for Atlas bonus");
            }

            // 5. Yellow maps (T6-T10): Rare (safe)
            if (band == AtlasMapBand.Yellow)
            {
                if (map.Rarity == ItemRarity.Normal)
                {
                    return orbs.HasAlchemy
                        ? (AtlasCraftAction.ApplyAlchemy, $"Yellow T{effectiveTier} Normal -> Orb of Alchemy")
                        : (AtlasCraftAction.MissingCurrency, "Missing Orb of Alchemy for Yellow map");
                }

                if (map.Rarity == ItemRarity.Magic)
                {
                    if (orbs.HasRegal) return (AtlasCraftAction.ApplyRegal, $"Yellow T{effectiveTier} Magic -> Regal Orb");
                    if (orbs.HasScouring && orbs.HasAlchemy) return (AtlasCraftAction.ApplyScouring, $"Yellow T{effectiveTier} Magic -> Scouring (for Alch)");
                    return (AtlasCraftAction.MissingCurrency, "Missing Regal or Scouring+Alchemy for Yellow Magic map");
                }

                // Rare Yellow map
                if (!map.IsSafe)
                {
                    if (orbs.HasChaos) return (AtlasCraftAction.ApplyChaos, $"Yellow T{effectiveTier} Rare has dangerous mod -> Chaos");
                    if (orbs.HasScouring && orbs.HasAlchemy) return (AtlasCraftAction.ApplyScouring, $"Yellow T{effectiveTier} Rare has dangerous mod -> Scouring");
                    return (AtlasCraftAction.MissingCurrency, "Missing Chaos or Scouring+Alchemy to reroll Yellow Rare map");
                }

                return (AtlasCraftAction.Ready, $"Yellow T{effectiveTier} Rare ready for Atlas bonus");
            }

            // 6. Red maps (T11-T16): Rare + Safe -> Vaal Orb (Corrupted Rare)
            if (map.Rarity == ItemRarity.Normal)
            {
                return orbs.HasAlchemy
                    ? (AtlasCraftAction.ApplyAlchemy, $"Red T{effectiveTier} Normal -> Orb of Alchemy")
                    : (AtlasCraftAction.MissingCurrency, "Missing Orb of Alchemy for Red map");
            }

            if (map.Rarity == ItemRarity.Magic)
            {
                if (orbs.HasRegal) return (AtlasCraftAction.ApplyRegal, $"Red T{effectiveTier} Magic -> Regal Orb");
                if (orbs.HasScouring && orbs.HasAlchemy) return (AtlasCraftAction.ApplyScouring, $"Red T{effectiveTier} Magic -> Scouring (for Alch)");
                return (AtlasCraftAction.MissingCurrency, "Missing Regal or Scouring+Alchemy for Red Magic map");
            }

            // Rare Red map
            if (!map.IsSafe)
            {
                if (orbs.HasChaos) return (AtlasCraftAction.ApplyChaos, $"Red T{effectiveTier} Rare has dangerous mod -> Chaos");
                if (orbs.HasScouring && orbs.HasAlchemy) return (AtlasCraftAction.ApplyScouring, $"Red T{effectiveTier} Rare has dangerous mod -> Scouring");
                return (AtlasCraftAction.MissingCurrency, "Missing Chaos or Scouring+Alchemy to reroll Red Rare map");
            }

            if (rules.UseVaalForRedMaps)
            {
                return orbs.HasVaal
                    ? (AtlasCraftAction.ApplyVaal, $"Red T{effectiveTier} Safe Rare -> Vaal Orb for Atlas bonus")
                    : (AtlasCraftAction.MissingCurrency, "Missing Vaal Orb for Red T11-T16 Corrupted Rare bonus");
            }

            return (AtlasCraftAction.Ready, $"Red T{effectiveTier} Safe Rare ready (Vaal disabled by setting)");
        }

        /// <summary>
        /// True if an already-present map entity meets Atlas bonus criteria with zero further crafting
        /// (used by MapDeviceSystem and inventory checks so we never launch an uncrafted/bricked map).
        /// </summary>
        public static bool IsMapReadyForAtlasBonus(
            Entity? entity,
            int targetNodeBaseTier,
            AtlasCraftRules rules,
            string dangerousModsCsv)
        {
            if (entity == null) return false;
            var state = ReadMapState(entity, targetNodeBaseTier, dangerousModsCsv);
            var (action, _) = Evaluate(state, rules, default, targetNodeBaseTier);
            return action == AtlasCraftAction.Ready;
        }

        /// <summary>
        /// True if an entity is already permanently bricked for this Atlas node (e.g., corrupted wrong rarity,
        /// corrupted dangerous mod, corrupted unid when disallowed, or tier dropped below node BaseTier).
        /// </summary>
        public static bool IsMapBrickedForAtlas(
            Entity? entity,
            int targetNodeBaseTier,
            AtlasCraftRules rules,
            string dangerousModsCsv)
        {
            if (entity == null) return true;
            var state = ReadMapState(entity, targetNodeBaseTier, dangerousModsCsv);
            var (action, _) = Evaluate(state, rules, default, targetNodeBaseTier);
            return action == AtlasCraftAction.BrickDiscard;
        }

        public static AtlasMapState ReadMapState(Entity entity, int targetNodeBaseTier, string dangerousModsCsv)
        {
            int itemTier = StashSystem.GetMapTier(entity);
            int effectiveTier = itemTier > 0 ? itemTier : Math.Max(1, targetNodeBaseTier);
            bool hasMods = entity.TryGetComponent<Mods>(out var mods);
            var rarity = hasMods && mods != null ? mods.ItemRarity : ItemRarity.Normal;
            bool identified = !hasMods || mods == null || mods.Identified;
            bool corrupted = StashSystem.IsCorruptedItem(entity);
            bool isUnique = rarity == ItemRarity.Unique;

            bool isSafe = true;
            if (identified && !string.IsNullOrWhiteSpace(dangerousModsCsv))
            {
                var checker = new MapModChecker(dangerousModsCsv);
                isSafe = checker.IsSafe(entity);
            }

            return new AtlasMapState(effectiveTier, rarity, identified, corrupted, isSafe, isUnique);
        }
    }

    /// <summary>
    /// Full Atlas Progression coordinator for PoE 3.30 (Covens of Umbra):
    ///   - Reads live completion state directly from ExileCore 330.9:
    ///       ServerData.BonusCompletedNodes (+0x021C)
    ///       ServerData.CompletedNodes      (+0x01EC)
    ///       Files.AtlasNodes.EntriesList
    ///   - Tracks inventory / stash / Map Stash Tab / Map Device Storage map tiers &amp; unique maps.
    ///   - Selects lowest-tier reachable uncompleted map within [MinTier..MaxTier].
    ///   - Verifies Atlas bonus credit after each map and blacklists bugged/uncredited maps after N attempts.
    ///   - Handles Vaal-brick discards, missing currency band skips, and clean fallback to regular farming.
    /// </summary>
    public class AtlasProgressionSystem
    {
        private readonly Dictionary<string, int> _attemptsByKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sessionBlacklist = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<AtlasMapBand> _currencyBlockedBands = new();
        private readonly HashSet<long> _brickedMapAddresses = new();

        // Cached map availability from last stash / inventory / map-device scan
        private readonly HashSet<int> _knownStashMapTiers = new();
        private readonly HashSet<string> _knownStashUniqueMaps = new(StringComparer.OrdinalIgnoreCase);
        private bool _hasScannedStash;

        private AtlasNodeCandidate? _activeTarget;
        private int _brickRetriesThisTarget;
        private int _selectFailuresThisTarget;
        private bool _loggedSnapshotDiag;
        private const int MaxBrickRetriesPerTarget = 4;
        private const int MaxSelectFailuresPerTarget = 2;

        public AtlasNodeCandidate? ActiveTarget => _activeTarget;
        public bool HasActiveTarget => _activeTarget != null;
        public int LastBonusCompletedCount { get; private set; }
        public int LastTotalTrackableNodes { get; private set; }
        public int SessionBonusGained { get; private set; }
        public string Status { get; private set; } = "";
        public HashSet<long> BrickedMapAddresses => _brickedMapAddresses;
        public IReadOnlySet<string> SessionBlacklist => _sessionBlacklist;
        public IReadOnlySet<AtlasMapBand> CurrencyBlockedBands => _currencyBlockedBands;

        public void ResetSession()
        {
            _attemptsByKey.Clear();
            _sessionBlacklist.Clear();
            _currencyBlockedBands.Clear();
            _brickedMapAddresses.Clear();
            _knownStashMapTiers.Clear();
            _knownStashUniqueMaps.Clear();
            _hasScannedStash = false;
            _activeTarget = null;
            _brickRetriesThisTarget = 0;
            _selectFailuresThisTarget = 0;
            _loggedSnapshotDiag = false;
            SessionBonusGained = 0;
            Status = "";
        }

        public void ClearCurrencyBlockedBands()
        {
            _currencyBlockedBands.Clear();
        }

        public static string GetNodeKey(string? areaId, string? mapName)
            => !string.IsNullOrWhiteSpace(areaId) ? areaId.Trim() : (mapName?.Trim() ?? "");

        public static string GetUniqueMapName(Entity? entity)
        {
            if (entity == null) return "";
            try
            {
                if (entity.TryGetComponent<Mods>(out var mods) && !string.IsNullOrWhiteSpace(mods?.UniqueName))
                    return mods.UniqueName.Trim();
            }
            catch { }
            try
            {
                if (entity.TryGetComponent<Base>(out var b) && !string.IsNullOrWhiteSpace(b?.Name))
                    return b.Name.Trim();
            }
            catch { }
            return "";
        }

        /// <summary>
        /// Reads live Atlas bonus completion progress from ExileCore 330.9
        /// (Files.AtlasNodes.EntriesList + ServerData.BonusCompletedNodes + ServerData.CompletedNodes).
        /// </summary>
        public AtlasProgressSnapshot ReadProgressSnapshot(GameController? gc, MapDatabase? mapDb = null, Action<string>? log = null)
        {
            var uncompleted = new List<AtlasNodeCandidate>();
            if (gc?.Files?.AtlasNodes?.EntriesList == null || gc.IngameState?.ServerData == null)
                return new AtlasProgressSnapshot(0, 0, 0, uncompleted);

            try
            {
                var sd = gc.IngameState.ServerData;
                var bonusSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var completedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                void CollectNodeIds(IList<AtlasNode>? list, HashSet<string> target)
                {
                    if (list == null) return;
                    foreach (var n in list)
                    {
                        if (n == null) continue;
                        if (!string.IsNullOrWhiteSpace(n.Id)) target.Add(n.Id);
                        if (!string.IsNullOrWhiteSpace(n.Area?.Id)) target.Add(n.Area.Id);
                        if (!string.IsNullOrWhiteSpace(n.Area?.Name)) target.Add(n.Area.Name);
                    }
                }

                CollectNodeIds(sd.BonusCompletedNodes, bonusSet);
                CollectNodeIds(sd.CompletedNodes, completedSet);

                // Collect every node connected to at least one CompletedNode
                var adjacentToCompleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allNodes = gc.Files.AtlasNodes.EntriesList;

                static bool MatchesSet(AtlasNode n, HashSet<string> set)
                {
                    if (!string.IsNullOrWhiteSpace(n.Id) && set.Contains(n.Id)) return true;
                    if (!string.IsNullOrWhiteSpace(n.Area?.Id) && set.Contains(n.Area.Id)) return true;
                    if (!string.IsNullOrWhiteSpace(n.Area?.Name) && set.Contains(n.Area.Name)) return true;
                    return false;
                }

                foreach (var n in allNodes)
                {
                    if (n == null || n.Area == null || string.IsNullOrWhiteSpace(n.Area.Name)) continue;
                    if (!MatchesSet(n, completedSet) && !MatchesSet(n, bonusSet)) continue;
                    var conns = n.Connections;
                    if (conns == null) continue;
                    foreach (var c in conns)
                    {
                        if (c == null) continue;
                        if (!string.IsNullOrWhiteSpace(c.Id)) adjacentToCompleted.Add(c.Id);
                        if (!string.IsNullOrWhiteSpace(c.Area?.Id)) adjacentToCompleted.Add(c.Area.Id);
                        if (!string.IsNullOrWhiteSpace(c.Area?.Name)) adjacentToCompleted.Add(c.Area.Name);
                    }
                }

                int totalTrackable = 0;
                int bonusCount = 0;
                int compCount = 0;
                int normalTotal = 0;
                int uniqueTotal = 0;
                int skippedSpecial = 0;
                int uncompletedNormalCount = 0;
                int adjacentUncompletedCount = 0;
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int idx = 0; idx < allNodes.Count; idx++)
                {
                    var node = allNodes[idx];
                    if (node?.Area == null) continue;
                    var areaName = node.Area.Name?.Trim();
                    var areaId = node.Area.Id?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(areaName)) continue;

                    // IMPORTANT (ExileCore 330.9): WorldArea.IsUnique reads a broken offset (+0x00) and
                    // returns true for EVERY normal map! Never rely on node.Area.IsUnique.
                    // Use AtlasNode.IsUniqueMap + Area.Id check, and filter out Synthesis/T17/off-Atlas boss nodes.
                    bool isUnique = node.IsUniqueMap
                                    || areaId.Contains("Unique", StringComparison.OrdinalIgnoreCase);

                    if (IsSpecialNonStandardAtlasArea(areaId, areaName))
                    {
                        skippedSpecial++;
                        continue;
                    }

                    int tier = node.BaseTier;
                    if (!isUnique)
                    {
                        // Every genuine normal Atlas map in PoE 3.30 has BaseTier 1..16 and sits on the Atlas graph.
                        // Never fall back to AreaLevel-67 for BaseTier==0 entries (resurrects Synthesis/boss arenas as T1!).
                        if (tier < 1 || tier > 16 || node.Connections == null || node.Connections.Count == 0)
                        {
                            skippedSpecial++;
                            continue;
                        }
                    }
                    else if (tier < 1 || tier > 16)
                    {
                        int fromLevel = node.Area.AreaLevel - 67;
                        tier = Math.Clamp(fromLevel, 1, 16);
                    }

                    string key = GetNodeKey(areaId, areaName);
                    if (!seenKeys.Add(key)) continue;

                    totalTrackable++;
                    if (isUnique) uniqueTotal++; else normalTotal++;
                    bool hasBonus = MatchesSet(node, bonusSet);
                    bool isComp = hasBonus || MatchesSet(node, completedSet);
                    if (hasBonus) bonusCount++;
                    if (isComp) compCount++;

                    if (!hasBonus)
                    {
                        bool isAdj = MatchesSet(node, adjacentToCompleted);
                        bool supported = mapDb != null && mapDb.IsSupported(areaName);
                        if (!isUnique) uncompletedNormalCount++;
                        if (!isUnique && isAdj) adjacentUncompletedCount++;
                        uncompleted.Add(new AtlasNodeCandidate(
                            AreaId: areaId,
                            MapName: areaName,
                            BaseTier: tier,
                            IsUnique: isUnique,
                            IsCompletedWithoutBonus: isComp,
                            IsAdjacentToCompleted: isAdj,
                            IsSupportedInDb: supported));
                    }
                }

                LastTotalTrackableNodes = totalTrackable;
                LastBonusCompletedCount = bonusCount;

                if (log != null && !_loggedSnapshotDiag && totalTrackable > 0)
                {
                    _loggedSnapshotDiag = true;
                    var diagSamples = uncompleted
                        .Where(c => !c.IsUnique)
                        .OrderBy(c => c.BaseTier)
                        .ThenByDescending(c => c.IsAdjacentToCompleted)
                        .Take(6)
                        .Select(c => $"{c.MapName}(T{c.BaseTier},adj={c.IsAdjacentToCompleted},id={c.AreaId})")
                        .ToList();
                    log($"[Atlas][DIAG] Nodes={totalTrackable} (normal={normalTotal}, unique={uniqueTotal}, skippedSpecial={skippedSpecial}), bonus={bonusCount}, comp={compCount}, uncompletedNormal={uncompletedNormalCount} (adj={adjacentUncompletedCount}), lowest=[{string.Join(", ", diagSamples)}]");
                }

                return new AtlasProgressSnapshot(totalTrackable, bonusCount, compCount, uncompleted);
            }
            catch
            {
                return new AtlasProgressSnapshot(LastTotalTrackableNodes, LastBonusCompletedCount, 0, uncompleted);
            }
        }

        /// <summary>
        /// Identifies Synthesis Memories, T17/Nightmare maps, Pinnacle boss realms, and special
        /// non-standard maps that should never be selected as regular Atlas Progression targets.
        /// </summary>
        public static bool IsSpecialNonStandardAtlasArea(string? areaId, string? areaName)
        {
            var id = areaId ?? "";
            var name = areaName ?? "";

            if (id.Contains("Synthesis", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Tier17", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Uber", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Maven", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Shaper", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Elder", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Sirus", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Blight", StringComparison.OrdinalIgnoreCase))
                return true;

            if (name.Contains("Distant Memory", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Cortex", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Sanctuary", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Citadel", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Fortress", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Abomination", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Ziggurat", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Shaper's Realm", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Maven's Crucible", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        public bool IsTargetBonusCompleted(GameController? gc, AtlasNodeCandidate target)
        {
            if (gc?.IngameState?.ServerData?.BonusCompletedNodes == null) return false;
            try
            {
                foreach (var n in gc.IngameState.ServerData.BonusCompletedNodes)
                {
                    if (n == null) continue;
                    if (!string.IsNullOrWhiteSpace(target.AreaId) &&
                        string.Equals(n.Area?.Id, target.AreaId, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (!string.IsNullOrWhiteSpace(target.MapName) &&
                        string.Equals(n.Area?.Name, target.MapName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Updates cached known map tiers &amp; unique map names from a stash scan (regular tab or Map Stash Tab).
        /// </summary>
        public void UpdateStashMapAvailability(IReadOnlyCollection<int> tiers, IReadOnlyCollection<string> uniqueMapNames)
        {
            _hasScannedStash = true;
            _knownStashMapTiers.Clear();
            foreach (var t in tiers)
                if (t >= 1 && t <= 16) _knownStashMapTiers.Add(t);

            _knownStashUniqueMaps.Clear();
            foreach (var u in uniqueMapNames)
                if (!string.IsNullOrWhiteSpace(u)) _knownStashUniqueMaps.Add(u.Trim());
        }

        /// <summary>
        /// Scans current player inventory (and visible Atlas MapDeviceStorage if open) plus cached stash scan
        /// to build the set of currently available MapKey tiers and Unique map names.
        /// </summary>
        public (HashSet<int> Tiers, HashSet<string> Uniques, bool KnowsStashInventory) CollectAvailableMaps(
            GameController? gc, AtlasCraftRules rules, string dangerousModsCsv)
        {
            var tiers = new HashSet<int>(_knownStashMapTiers);
            var uniques = new HashSet<string>(_knownStashUniqueMaps, StringComparer.OrdinalIgnoreCase);

            if (gc != null)
            {
                // 1. Player inventory
                var invItems = StashSystem.GetInventorySlotItems(gc);
                if (invItems != null)
                {
                    foreach (var slot in invItems)
                    {
                        var ent = slot?.Item;
                        if (ent == null || _brickedMapAddresses.Contains(ent.Address)) continue;
                        AddEntityIfMap(ent, tiers, uniques, rules, dangerousModsCsv);
                    }
                }

                // 2. Built-in Map Device storage if Atlas panel is open
                try
                {
                    var storage = gc.IngameState?.IngameUi?.Atlas?.MapDeviceStorage?.VisibleInventoryItems;
                    if (storage != null)
                    {
                        foreach (var item in storage)
                        {
                            var ent = item?.Entity;
                            if (ent == null || _brickedMapAddresses.Contains(ent.Address)) continue;
                            AddEntityIfMap(ent, tiers, uniques, rules, dangerousModsCsv);
                        }
                    }
                }
                catch { }
            }

            return (tiers, uniques, _hasScannedStash);
        }

        private static void AddEntityIfMap(
            Entity ent,
            HashSet<int> tiers,
            HashSet<string> uniques,
            AtlasCraftRules rules,
            string dangerousModsCsv)
        {
            var path = ent.Path;
            if (path?.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) != true &&
                !ent.TryGetComponent<MapKey>(out _))
                return;

            if (path != null && (
                path.Contains("Tier17", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Nightmare", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Blight", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Uber", StringComparison.OrdinalIgnoreCase)))
                return;

            int tier = StashSystem.GetMapTier(ent);
            bool isUnique = ent.TryGetComponent<Mods>(out var mods) && mods?.ItemRarity == ItemRarity.Unique;

            if (isUnique)
            {
                if (!AtlasCraftPlanner.IsMapBrickedForAtlas(ent, Math.Max(1, tier), rules, dangerousModsCsv))
                {
                    var uName = GetUniqueMapName(ent);
                    if (!string.IsNullOrWhiteSpace(uName))
                        uniques.Add(uName);
                }
                return;
            }

            if (tier >= 1 && tier <= 16 &&
                !AtlasCraftPlanner.IsMapBrickedForAtlas(ent, tier, rules, dangerousModsCsv))
            {
                tiers.Add(tier);
            }
        }

        /// <summary>
        /// Pure, unit-testable candidate selector:
        ///   - Filters by [MinTier, MaxTier], RunUniqueMaps, session blacklist, currency-blocked bands.
        ///   - When stash/inventory map availability is known, filters/prioritizes nodes we actually have a map key for.
        ///   - Prefers reachable Atlas nodes (T1, already completed without bonus, or adjacent to completed).
        ///   - Sorts strictly from lowest BaseTier to highest BaseTier (ties: non-unique, exact-band key available, supported in DB).
        /// </summary>
        public static AtlasNodeCandidate? SelectNextCandidate(
            IReadOnlyList<AtlasNodeCandidate> uncompleted,
            AtlasSelectionOptions options,
            IReadOnlySet<int>? availableMapKeyTiers,
            IReadOnlySet<string>? availableUniqueMaps,
            IReadOnlySet<string>? sessionBlacklist,
            IReadOnlySet<AtlasMapBand>? currencyBlockedBands,
            bool anyCompletedNodesOnAtlas = true)
        {
            if (uncompleted == null || uncompleted.Count == 0)
                return null;

            int minTier = Math.Clamp(options.MinTier, 1, 16);
            int maxTier = Math.Clamp(options.MaxTier, minTier, 16);

            bool HasKeyForNode(AtlasNodeCandidate c, out bool hasSameBandKey)
            {
                hasSameBandKey = false;
                if (c.IsUnique)
                {
                    if (availableUniqueMaps == null) return !options.RequireAvailableMap;
                    hasSameBandKey = availableUniqueMaps.Contains(c.MapName);
                    return hasSameBandKey;
                }
                if (availableMapKeyTiers == null)
                    return !options.RequireAvailableMap;

                int nodeBandMax = c.BaseTier <= 5 ? 5 : (c.BaseTier <= 10 ? 10 : 16);
                bool anyValid = false;
                foreach (var t in availableMapKeyTiers)
                {
                    if (t >= c.BaseTier && t <= maxTier)
                    {
                        anyValid = true;
                        if (t <= nodeBandMax) hasSameBandKey = true;
                    }
                }
                return anyValid;
            }

            AtlasNodeCandidate? best = null;
            int bestScore = int.MinValue;

            foreach (var c in uncompleted)
            {
                string key = GetNodeKey(c.AreaId, c.MapName);
                if (sessionBlacklist != null &&
                    (sessionBlacklist.Contains(key) || sessionBlacklist.Contains(c.MapName)))
                    continue;

                if (c.IsUnique)
                {
                    if (!options.RunUniqueMaps) continue;
                    // Only attempt Unique maps when we actually know we have that Unique map item!
                    if (availableUniqueMaps == null || !availableUniqueMaps.Contains(c.MapName))
                        continue;
                }
                else
                {
                    if (c.BaseTier < minTier || c.BaseTier > maxTier) continue;
                }

                var band = AtlasCraftPlanner.GetBand(c.BaseTier, c.IsUnique);
                if (currencyBlockedBands != null && currencyBlockedBands.Contains(band))
                    continue;

                bool hasKey = HasKeyForNode(c, out bool hasSameBandKey);
                if (options.RequireAvailableMap && !hasKey)
                    continue;

                bool isReachable = c.BaseTier == 1 || c.IsCompletedWithoutBonus || c.IsAdjacentToCompleted || !anyCompletedNodesOnAtlas;

                // Deterministic hierarchical priority score:
                //   1. Actually has usable map key (+100,000)
                //   2. Reachable on Atlas graph (+20,000)
                //   3. Lower BaseTier first (-(BaseTier * 1,000)) -> T1 before T2 ... before T16
                //   4. Same-band key available (+200) -> avoids wasting a Red key on a White map
                //   5. Normal maps slightly before Unique maps of same tier (+50)
                //   6. Fast single-boss maps strongly preferred over slow multi-floor / multi-phase boss arenas (-3,500 penalty)
                //   7. Supported in MapDatabase (+10)
                bool isSlowMultiPhaseMap = IsSlowMultiPhaseBossMap(c.MapName);
                int score = (hasKey ? 100_000 : 0)
                          + (isReachable ? 20_000 : 0)
                          - (c.BaseTier * 1_000)
                          + (hasSameBandKey ? 200 : 0)
                          + (c.IsUnique ? 0 : 50)
                          - (isSlowMultiPhaseMap ? 3_500 : 0)
                          + (c.IsSupportedInDb ? 10 : 0);

                if (best == null || score > bestScore ||
                    (score == bestScore && string.Compare(c.MapName, best.MapName, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    best = c;
                    bestScore = score;
                }
            }

            return best;
        }

        private static readonly HashSet<string> SlowMultiPhaseBossMaps = new(StringComparer.OrdinalIgnoreCase)
        {
            "Colosseum", "Core", "Basilica", "Lava Lake", "Belfry",
            "Reef", "Tower", "Shrine", "Carcass", "Crimson Township",
            "Desert Spring", "Sunken City", "Overgrown Ruin", "Dungeon",
            "Cells", "Necropolis"
        };

        private static bool IsSlowMultiPhaseBossMap(string? mapName)
            => !string.IsNullOrWhiteSpace(mapName) && SlowMultiPhaseBossMaps.Contains(mapName.Trim());

        /// <summary>
        /// Called right after returning to hideout from an Atlas Progression map run.
        /// Verifies whether ServerData.BonusCompletedNodes now contains the target map;
        /// if not after MaxAttemptsPerMap attempts, adds the map to the session blacklist.
        /// </summary>
        public void VerifyLastRunCompletion(GameController? gc, BotSettings.AtlasProgressionSettings settings, Action<string>? log)
        {
            if (_activeTarget == null) return;

            var target = _activeTarget;
            string key = GetNodeKey(target.AreaId, target.MapName);

            if (IsTargetBonusCompleted(gc, target))
            {
                SessionBonusGained++;
                _attemptsByKey.Remove(key);
                _brickRetriesThisTarget = 0;
                _selectFailuresThisTarget = 0;
                log?.Invoke($"[Atlas] BONUS CREDITED! '{target.MapName}' (T{target.BaseTier}) completed (session +{SessionBonusGained}, total {LastBonusCompletedCount + 1}/{LastTotalTrackableNodes})");
                _activeTarget = null;
                return;
            }

            int attempts = _attemptsByKey.GetValueOrDefault(key) + 1;
            _attemptsByKey[key] = attempts;
            int maxAttempts = Math.Max(1, settings.MaxAttemptsPerMap.Value);

            if (attempts >= maxAttempts)
            {
                _sessionBlacklist.Add(key);
                _sessionBlacklist.Add(target.MapName);
                log?.Invoke($"[Atlas] '{target.MapName}' (T{target.BaseTier}) did NOT grant Atlas bonus after {attempts}/{maxAttempts} attempts — adding to session blacklist");
                _activeTarget = null;
                _brickRetriesThisTarget = 0;
                _selectFailuresThisTarget = 0;
            }
            else
            {
                log?.Invoke($"[Atlas] '{target.MapName}' (T{target.BaseTier}) bonus not credited yet (attempt {attempts}/{maxAttempts}) — will retry");
            }
        }

        /// <summary>
        /// Record that MapDevice failed to select or launch the current Atlas target (e.g. node locked/off-screen
        /// or out of suitable maps). Defers/blacklists the node after bounded retries so we move on cleanly.
        /// </summary>
        public void RecordLaunchFailure(string reason, Action<string>? log)
        {
            if (_activeTarget == null) return;
            _selectFailuresThisTarget++;
            var target = _activeTarget;
            string key = GetNodeKey(target.AreaId, target.MapName);

            if (_selectFailuresThisTarget >= MaxSelectFailuresPerTarget)
            {
                _sessionBlacklist.Add(key);
                _sessionBlacklist.Add(target.MapName);
                log?.Invoke($"[Atlas] Skipping '{target.MapName}' (T{target.BaseTier}) for this session after {_selectFailuresThisTarget} launch failures ({reason})");
                _activeTarget = null;
                _selectFailuresThisTarget = 0;
                _brickRetriesThisTarget = 0;
            }
            else
            {
                log?.Invoke($"[Atlas] Launch failed for '{target.MapName}' ({_selectFailuresThisTarget}/{MaxSelectFailuresPerTarget}: {reason})");
            }
        }

        /// <summary>
        /// Record a Vaal-bricked map during crafting. Returns true if we should retry with another copy;
        /// returns false if brick retry budget is exhausted for this node (moves on cleanly).
        /// </summary>
        public bool RecordCraftBrick(Action<string>? log)
        {
            _brickRetriesThisTarget++;
            if (_brickRetriesThisTarget >= MaxBrickRetriesPerTarget)
            {
                if (_activeTarget != null)
                {
                    var key = GetNodeKey(_activeTarget.AreaId, _activeTarget.MapName);
                    _sessionBlacklist.Add(key);
                    _sessionBlacklist.Add(_activeTarget.MapName);
                    log?.Invoke($"[Atlas] Hit {MaxBrickRetriesPerTarget} Vaal bricks on '{_activeTarget.MapName}' — blacklisting for session to protect orbs");
                    _activeTarget = null;
                }
                _brickRetriesThisTarget = 0;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Record that crafting currency is missing for the active target's tier band so we stop
        /// retrying that tier band and either pick an affordable lower tier or fall back cleanly.
        /// </summary>
        public void RecordMissingCurrencyForActiveBand(string reason, Action<string>? log)
        {
            if (_activeTarget == null) return;
            var band = AtlasCraftPlanner.GetBand(_activeTarget.BaseTier, _activeTarget.IsUnique);
            _currencyBlockedBands.Add(band);
            log?.Invoke($"[Atlas] Marking {band} tier maps unavailable for Atlas Progression ({reason}) — checking other tiers/fallback");
            _activeTarget = null;
            _brickRetriesThisTarget = 0;
            _selectFailuresThisTarget = 0;
        }

        /// <summary>
        /// Select (or keep) the next uncompleted Atlas target for the upcoming hideout trip.
        /// Returns null with a clear human-readable reason when all reachable/available targets are done.
        /// </summary>
        public AtlasNodeCandidate? SelectOrKeepTarget(
            GameController? gc,
            BotSettings settings,
            MapDatabase? mapDb,
            out string statusReason,
            Action<string>? log = null)
        {
            var ap = settings.AtlasProgression;
            var snap = ReadProgressSnapshot(gc, mapDb, log);

            if (snap.TotalTrackableNodes == 0)
            {
                _activeTarget = null;
                statusReason = "AtlasNodes data not loaded yet";
                Status = statusReason;
                return null;
            }

            if (snap.UncompletedNodes.Count == 0)
            {
                _activeTarget = null;
                statusReason = $"All {snap.TotalTrackableNodes} Atlas bonus objectives completed!";
                Status = statusReason;
                return null;
            }

            var rules = BuildCraftRules(ap);
            var dangerCsv = ResolveDangerousModsCsv(settings);
            var (availTiers, availUniques, knowsStash) = CollectAvailableMaps(gc, rules, dangerCsv);

            // If we already have an active target that's still uncompleted and not blocked, keep it
            if (_activeTarget != null)
            {
                var curKey = GetNodeKey(_activeTarget.AreaId, _activeTarget.MapName);
                var curBand = AtlasCraftPlanner.GetBand(_activeTarget.BaseTier, _activeTarget.IsUnique);
                bool stillValid = !_sessionBlacklist.Contains(curKey)
                                  && !_sessionBlacklist.Contains(_activeTarget.MapName)
                                  && !_currencyBlockedBands.Contains(curBand)
                                  && !IsTargetBonusCompleted(gc, _activeTarget)
                                  && (_activeTarget.IsUnique
                                      ? (ap.RunUniqueMaps.Value && availUniques.Contains(_activeTarget.MapName))
                                      : (_activeTarget.BaseTier >= ap.MinTier.Value && _activeTarget.BaseTier <= ap.MaxTier.Value));

                if (stillValid && (!knowsStash || _activeTarget.IsUnique || availTiers.Any(t => t >= _activeTarget.BaseTier && t <= ap.MaxTier.Value)))
                {
                    statusReason = $"Atlas target: {_activeTarget.MapName} (T{_activeTarget.BaseTier}) [{snap.BonusCompletedCount}/{snap.TotalTrackableNodes}]";
                    Status = statusReason;
                    return _activeTarget;
                }
            }

            var opts = new AtlasSelectionOptions(
                MinTier: ap.MinTier.Value,
                MaxTier: ap.MaxTier.Value,
                RunUniqueMaps: ap.RunUniqueMaps.Value,
                RequireAvailableMap: knowsStash);

            var next = SelectNextCandidate(
                snap.UncompletedNodes,
                opts,
                availTiers.Count > 0 || knowsStash ? availTiers : null,
                availUniques,
                _sessionBlacklist,
                _currencyBlockedBands,
                anyCompletedNodesOnAtlas: snap.CompletedCount > 0);

            _activeTarget = next;
            _brickRetriesThisTarget = 0;
            _selectFailuresThisTarget = 0;

            if (next == null)
            {
                string blockedNote = _currencyBlockedBands.Count > 0
                    ? $", out of currency for [{string.Join(",", _currencyBlockedBands)}]"
                    : "";
                string mapNote = knowsStash
                    ? $", available map tiers=[{string.Join(",", availTiers.OrderBy(t => t))}]"
                    : "";
                statusReason = $"No eligible uncompleted Atlas maps in T{ap.MinTier.Value}-T{ap.MaxTier.Value} ({snap.BonusCompletedCount}/{snap.TotalTrackableNodes} done{blockedNote}{mapNote})";
                Status = statusReason;
                return null;
            }

            statusReason = $"Next Atlas target: {next.MapName} (T{next.BaseTier}{(next.IsUnique ? " Unique" : "")}) [{snap.BonusCompletedCount}/{snap.TotalTrackableNodes} bonus]";
            Status = statusReason;
            return next;
        }

        public static AtlasCraftRules BuildCraftRules(BotSettings.AtlasProgressionSettings ap) => new(
            UseAlchemyForWhiteMaps: ap.UseAlchemyForWhiteMaps.Value,
            UseVaalForRedMaps: ap.UseVaalForRedMaps.Value,
            AllowUnidentifiedCorrupted: ap.AllowUnidentifiedCorrupted.Value);

        public static string ResolveDangerousModsCsv(BotSettings settings)
        {
            var dedicated = settings.AtlasProgression.DangerousMapMods.Value;
            return !string.IsNullOrWhiteSpace(dedicated)
                ? dedicated
                : (settings.MapRolling.DangerousMapMods.Value ?? "");
        }

        public AtlasCraftConfig BuildCraftConfig(AtlasNodeCandidate target, BotSettings settings)
        {
            var ap = settings.AtlasProgression;
            return new AtlasCraftConfig
            {
                TargetMapName = target.MapName,
                TargetAreaId = target.AreaId,
                TargetNodeBaseTier = target.BaseTier,
                MaxTier = Math.Clamp(ap.MaxTier.Value, target.BaseTier, 16),
                IsUniqueTarget = target.IsUnique,
                Rules = BuildCraftRules(ap),
                DangerousModsCsv = ResolveDangerousModsCsv(settings),
                MapStashTabName = string.IsNullOrWhiteSpace(ap.MapStashTabName.Value) ? null : ap.MapStashTabName.Value.Trim(),
                BrickedMapAddresses = _brickedMapAddresses,
                OnStashMapsScanned = UpdateStashMapAvailability,
            };
        }
    }
}
