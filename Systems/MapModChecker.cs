using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Text.RegularExpressions;

namespace AutoExile.Systems
{
    /// <summary>
    /// Checks map mods for dangerous affixes that a build can't handle.
    /// Reads ExplicitMods from the map item's Mods component.
    /// Mod names follow pattern: Map{Effect}{Tier}MapWorlds, groups are Map{Effect}.
    ///
    /// Usage:
    ///   var checker = new MapModChecker(dangerousMods);
    ///   var (safe, badMods) = checker.CheckMap(mapEntity);
    ///   if (!safe) reroll();
    /// </summary>
    public class MapModChecker
    {
        /// <summary>
        /// Known dangerous map mod groups. Key = mod group prefix (matched against ExplicitMod.Group).
        /// Value = human-readable description for logging/UI.
        ///
        /// Mod groups from research (ExplicitMod.Group values):
        ///   MapHexproof, MapMonsterCannotBeStunned, MapPoisoning,
        ///   MapMonsterAccuracyPlayersUnlockyDodge, MapMonstersStealChargesOnHit,
        ///   MapBloodlinesModOnMagics, MapMonsterDamage, MapMonstersEnduranceChargeOnHit,
        ///   MapMonstersPowerChargeOnHit, MapMonstersMaximumLifeAddedEnergyShield,
        ///   MapMonsterAreaOfEffect
        /// </summary>
        public static readonly Dictionary<string, string> AllKnownDangerousMods = new()
        {
            // Reflect — instant death for many builds
            ["MapElementalReflect"] = "Elemental Reflect",
            ["MapPhysicalReflect"] = "Physical Reflect",

            // Recovery — dangerous for regen/leech builds
            ["MapNoRegen"] = "No Regeneration",
            ["MapReducedRecovery"] = "Reduced Recovery",
            ["MapPlayerMaxResists"] = "Reduced Max Resistances",
            ["MapCannotLeech"] = "Cannot Leech",

            // Avoidance — dangerous for evasion/dodge builds
            ["MapMonsterAccuracyPlayersUnlockyDodge"] = "Unlucky Dodge / Reduced Evasion",

            // Curse immunity — dangerous for curse builds
            ["MapHexproof"] = "Hexproof (Curse Immune)",

            // Stun — dangerous for stun builds
            ["MapMonsterCannotBeStunned"] = "Cannot Be Stunned",

            // Status ailment — dangerous for ailment builds
            ["MapMonsterStatusAilmentThreshold"] = "Reduced Ailment Effect",
            ["MapPoisoning"] = "Poisoning (players take poison damage)",

            // Monster power — general danger
            ["MapBloodlinesModOnMagics"] = "Bloodlines (dangerous magic packs)",
            ["MapMonstersStealChargesOnHit"] = "Monsters Steal Charges",
            ["MapMonstersCritChance"] = "Monsters Crit Chance",
        };

        private readonly HashSet<string> _dangerousGroups;

        /// <summary>
        /// Create a checker with specific dangerous mod groups.
        /// Pass the Group values from ExplicitMod.Group that this build cannot handle.
        /// </summary>
        public MapModChecker(IEnumerable<string> dangerousGroups)
        {
            _dangerousGroups = new HashSet<string>(dangerousGroups, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Create a checker from a comma-separated settings string.
        /// </summary>
        public MapModChecker(string dangerousGroupsCsv)
        {
            _dangerousGroups = new HashSet<string>(
                (dangerousGroupsCsv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Check if a map entity has any dangerous mods.
        /// Returns (isSafe, list of dangerous mod names found).
        /// Returns (true, empty) if map is unidentified or has no mods.
        /// </summary>
        public (bool IsSafe, List<string> DangerousMods) CheckMap(Entity mapEntity)
        {
            var dangerous = new List<string>();

            var mods = mapEntity?.GetComponent<Mods>();
            if (mods == null) return (true, dangerous);

            // Unidentified maps can't be checked — treat as safe (need to ID first)
            if (!mods.Identified) return (true, dangerous);

            var explicits = mods.ExplicitMods;
            if (explicits == null) return (true, dangerous);

            foreach (var mod in explicits)
            {
                if (mod == null) continue;
                string? matched = MatchDangerousMod(mod);
                if (matched != null && !dangerous.Contains(matched))
                {
                    dangerous.Add(matched);
                }
            }

            return (dangerous.Count == 0, dangerous);
        }

        private string? MatchDangerousMod(ExileCore.PoEMemory.MemoryObjects.ItemMod mod)
        {
            var group = mod.Group ?? "";
            var raw = mod.RawName ?? "";
            var name = mod.Name ?? "";
            var translation = mod.Translation ?? "";

            if (!string.IsNullOrEmpty(group) && _dangerousGroups.Contains(group))
                return group;

            foreach (var danger in _dangerousGroups)
            {
                if (string.IsNullOrWhiteSpace(danger)) continue;

                // Direct substring match on Group / RawName / Name
                if (group.Contains(danger, StringComparison.OrdinalIgnoreCase) ||
                    raw.Contains(danger, StringComparison.OrdinalIgnoreCase) ||
                    name.Contains(danger, StringComparison.OrdinalIgnoreCase))
                {
                    return danger;
                }

                // Resilient alias matching for core build-breaking mods across PoE patches
                if (danger.Equals("MapElementalReflect", StringComparison.OrdinalIgnoreCase) &&
                    (raw.Contains("ElementalReflect", StringComparison.OrdinalIgnoreCase) ||
                     raw.Contains("ReflectElemental", StringComparison.OrdinalIgnoreCase) ||
                     (translation.Contains("reflect", StringComparison.OrdinalIgnoreCase) &&
                      translation.Contains("elemental", StringComparison.OrdinalIgnoreCase))))
                    return danger;

                if (danger.Equals("MapPhysicalReflect", StringComparison.OrdinalIgnoreCase) &&
                    (raw.Contains("PhysicalReflect", StringComparison.OrdinalIgnoreCase) ||
                     raw.Contains("ReflectPhysical", StringComparison.OrdinalIgnoreCase) ||
                     (translation.Contains("reflect", StringComparison.OrdinalIgnoreCase) &&
                      translation.Contains("physical", StringComparison.OrdinalIgnoreCase))))
                    return danger;

                if (danger.Equals("MapNoRegen", StringComparison.OrdinalIgnoreCase) &&
                    (raw.Contains("NoRegen", StringComparison.OrdinalIgnoreCase) ||
                     raw.Contains("CannotRegenerate", StringComparison.OrdinalIgnoreCase) ||
                     translation.Contains("cannot regenerate", StringComparison.OrdinalIgnoreCase)))
                    return danger;

                if (danger.Equals("MapCannotLeech", StringComparison.OrdinalIgnoreCase) &&
                    (raw.Contains("CannotLeech", StringComparison.OrdinalIgnoreCase) ||
                     raw.Contains("NoLeech", StringComparison.OrdinalIgnoreCase) ||
                     translation.Contains("cannot leech", StringComparison.OrdinalIgnoreCase) ||
                     translation.Contains("cannot be leeched", StringComparison.OrdinalIgnoreCase)))
                    return danger;
            }

            return null;
        }

        /// <summary>
        /// Quick check — is this map safe to run?
        /// </summary>
        public bool IsSafe(Entity mapEntity)
        {
            return CheckMap(mapEntity).IsSafe;
        }

        private static readonly Regex HumanQtyRegex = new(
            @"(?:Item Quantity:\s*\+?(\d+)%|\+?(\d+)%\s+(?:increased\s+)?Quantity of Items)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Parse total map Item Quantity % from human-readable stat lines (HumanStats / HumanImpStats).
        /// </summary>
        internal static int ParseQuantityFromHumanStats(IEnumerable<string>? lines)
        {
            if (lines == null) return 0;
            int total = 0;
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var m = HumanQtyRegex.Match(line);
                if (!m.Success) continue;
                var numStr = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (int.TryParse(numStr, out int val) && val > 0)
                    total += val;
            }
            return total;
        }

        /// <summary>
        /// Read the item quantity % value from a map item entity using a 4-tier fallback:
        ///   1. LocalStats.StatDictionary (MapItemDropQuantityPct + MapImplicitItemDropQuantityPct)
        ///   2. Stats.StatDictionary
        ///   3. Mods.ItemMods ModRecord.StatNames + Values (+ Quality bonus)
        ///   4. Mods.HumanStats / HumanImpStats text parse
        /// Returns 0 if unidentified or unavailable.
        /// </summary>
        public static int GetItemQuantity(Entity? mapEntity)
        {
            if (mapEntity == null) return 0;
            try
            {
                var mods = mapEntity.GetComponent<Mods>();
                if (mods == null || !mods.Identified) return 0;

                // Tier 1: LocalStats (item-local stats on inventory items)
                if (mapEntity.TryGetComponent<LocalStats>(out var localStats) && localStats?.StatDictionary != null)
                {
                    int localQty = ReadQuantityFromStatDict(localStats.StatDictionary);
                    if (localQty > 0) return localQty;
                }

                // Tier 2: Stats component
                if (mapEntity.TryGetComponent<Stats>(out var stats) && stats?.StatDictionary != null)
                {
                    int statQty = ReadQuantityFromStatDict(stats.StatDictionary);
                    if (statQty > 0) return statQty;
                }

                // Tier 3: Sum map_item_drop_quantity_+% from ItemMods (or Explicit + Implicit) + Quality
                int modQty = 0;
                var modList = mods.ItemMods;
                if (modList == null || modList.Count == 0)
                {
                    var combined = new List<ItemMod>();
                    if (mods.ExplicitMods != null) combined.AddRange(mods.ExplicitMods);
                    if (mods.ImplicitMods != null) combined.AddRange(mods.ImplicitMods);
                    modList = combined;
                }

                foreach (var mod in modList)
                {
                    var statNames = mod?.ModRecord?.StatNames;
                    var values = mod?.Values;
                    if (statNames == null || values == null) continue;
                    int count = Math.Min(statNames.Length, values.Count);
                    for (int i = 0; i < count; i++)
                    {
                        var sr = statNames[i];
                        if (sr == null) continue;
                        if (sr.MatchingStat == GameStat.MapItemDropQuantityPct ||
                            sr.MatchingStat == GameStat.MapImplicitItemDropQuantityPct ||
                            (sr.Key != null && sr.Key.Contains("map_item_drop_quantity", StringComparison.OrdinalIgnoreCase)))
                        {
                            modQty += values[i];
                        }
                    }
                }
                if (modQty > 0)
                {
                    // In PoE 3.28-3.30, standard 20% map quality adds +10% IIQ (1% per 2% quality)
                    if (mapEntity.TryGetComponent<Quality>(out var q) && q.ItemQuality > 0)
                        modQty += q.ItemQuality / 2;
                    return modQty;
                }

                // Tier 4: Parse HumanStats / HumanImpStats
                int humanQty = ParseQuantityFromHumanStats(mods.HumanStats)
                             + ParseQuantityFromHumanStats(mods.HumanImpStats);
                if (humanQty > 0)
                {
                    if (mapEntity.TryGetComponent<Quality>(out var q) && q.ItemQuality > 0)
                        humanQty += q.ItemQuality / 2;
                    return humanQty;
                }
            }
            catch { }

            return 0;
        }

        private static int ReadQuantityFromStatDict(Dictionary<GameStat, int> dict)
        {
            int total = 0;
            if (dict.TryGetValue(GameStat.MapItemDropQuantityPct, out int mainQty))
                total += mainQty;
            if (dict.TryGetValue(GameStat.MapImplicitItemDropQuantityPct, out int impQty))
                total += impQty;
            if (total > 0) return total;

            foreach (var kv in dict)
            {
                var key = kv.Key.ToString();
                if (key.Contains("ItemDropQuantity", StringComparison.OrdinalIgnoreCase))
                    total += kv.Value;
            }
            return total;
        }

        /// <summary>Compact diagnostic summary of stat/mod sources on a map when IIQ unexpectedly reads as 0.</summary>
        public static string DescribeQuantitySources(Entity? mapEntity)
        {
            if (mapEntity == null) return "null";
            try
            {
                var parts = new List<string>();
                if (mapEntity.TryGetComponent<LocalStats>(out var ls) && ls?.StatDictionary != null)
                    parts.Add($"LocalStats({ls.StatDictionary.Count}):[{string.Join(",", ls.StatDictionary.Take(5).Select(kv => $"{kv.Key}={kv.Value}"))}]");
                if (mapEntity.TryGetComponent<Stats>(out var st) && st?.StatDictionary != null)
                    parts.Add($"Stats({st.StatDictionary.Count}):[{string.Join(",", st.StatDictionary.Take(5).Select(kv => $"{kv.Key}={kv.Value}"))}]");
                if (mapEntity.TryGetComponent<Mods>(out var m))
                    parts.Add($"Mods(exp={m.ExplicitMods?.Count ?? 0},human={m.HumanStats?.Count ?? 0})");
                if (mapEntity.TryGetComponent<Quality>(out var q))
                    parts.Add($"Q={q.ItemQuality}%");
                return parts.Count > 0 ? string.Join(" | ", parts) : "no components";
            }
            catch (Exception ex) { return $"err:{ex.Message}"; }
        }
    }
}
