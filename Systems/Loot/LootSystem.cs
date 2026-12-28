using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Scans visible ground item labels and decides what to pick up.
    /// Respects the in-game loot filter (only visible labels are candidates).
    /// Always picks nearest item first for efficient pathing.
    /// </summary>
    public class LootSystem
    {
        // Price service — set by BotCore each tick
        public NinjaPriceService? PriceService { get; set; }

        /// <summary>
        /// Universal minimum value floor (0.5 chaos) for tradeable items, uniques, cluster jewels,
        /// gems, and gear. Unpriced (0c) uniques/clusters shown by the in-game PoE filter are NEVER skipped.
        /// </summary>
        public const double UniversalMinChaosValue = 0.5;

        // Configurable thresholds
        public int MinUniqueChaosValue { get; set; } = 10;

        /// <summary>Minimum Divine Orb value for a unique to be picked up (multiplied by live Divine price; 0 = use MinUniqueChaosValue).</summary>
        public int MinUniqueDivineValue { get; set; } = 5;

        /// <summary>When true, skip 0c/unpriced unique gear bases except MustLootUniques and narrow T0 bases.</summary>
        public bool SkipUnpricedUniques { get; set; } = true;

        private static readonly HashSet<string> UnpricedT0Bases = new(StringComparer.OrdinalIgnoreCase)
        {
            "Heavy Belt", "Leather Belt", "Amethyst Flask",
            "Crimson Jewel", "Cobalt Jewel", "Viridian Jewel", "Prismatic Jewel", "Timeless Jewel",
            "Large Cluster Jewel", "Medium Cluster Jewel", "Small Cluster Jewel",
            "Unset Ring", "Gold Ring", "Diamond Flask", "Quartz Flask", "Topaz Flask",
            "Ruby Flask", "Sapphire Flask", "Silver Flask", "Jade Flask", "Granite Flask", "Stibnite Flask",
        };
        public bool SkipLowValueUniques { get; set; } = true;

        /// <summary>
        /// Minimum chaos-per-inventory-slot to pick up a unique.
        /// Set to 0 to disable size-based filtering (only use flat MinUniqueChaosValue).
        /// </summary>
        public int MinChaosPerSlot { get; set; } = 0;

        /// <summary>
        /// Skip quest items (heist contracts, etc.) during loot scans.
        /// </summary>
        public bool IgnoreQuestItems { get; set; } = true;

        // ── Cluster jewel filtering ──
        public bool FilterClusterJewels { get; set; }
        public int MinClusterJewelChaosValue { get; set; }
        public int MinClusterJewelItemLevel { get; set; } = 84;
        public List<string> ClusterJewelWhitelist { get; set; } = new();

        // ── Skill gem filtering ──
        public bool FilterSkillGems { get; set; }
        public int MinGemChaosValue { get; set; } = 5;
        public bool AlwaysLoot20QualityGems { get; set; } = true;

        // ── Synthesised item filtering ──
        public bool FilterSynthesisedItems { get; set; }
        /// <summary>Parsed whitelist entries (lowercase). Set from settings comma-separated string.</summary>
        public List<string> SynthesisedWhitelist { get; set; } = new();

        // ── Must-loot uniques (always pick up regardless of value) ──
        /// <summary>Unique item names that bypass value filtering. Case-insensitive matching.</summary>
        public HashSet<string> MustLootUniques { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // ── Must-loot items (any rarity — mode-specific whitelist) ──
        /// <summary>Item label names to always pick up. Set by active mode (e.g., boss encounters).
        /// Bypasses ALL value filtering. Case-insensitive substring match.</summary>
        public HashSet<string> MustLootItems { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Callback fired when an item is skipped during scan (value filter, cooldown block, etc.)
        /// or when a pickup fails. Args: (itemName, reason, chaosValue).
        /// Deduped per entity ID — each item only fires once per area.
        /// </summary>
        public Action<string, string, double>? OnItemSkipped { get; set; }

        // ── Label toggle unstick ──
        public bool LabelToggleUnstick { get; set; } = true;
        public float LabelToggleCooldownSeconds { get; set; } = 5f;

        /// <summary>Current label toggle state machine phase.</summary>
        public LabelTogglePhase TogglePhase { get; private set; } = LabelTogglePhase.Idle;
        public string ToggleStatus { get; private set; } = "";
        private DateTime _toggleStartTime;
        private DateTime _lastToggleAttempt = DateTime.MinValue;
        private int _preToggleLabelCount;
        private const int ToggleDelayMs = 250;

        public enum LabelTogglePhase
        {
            Idle,
            PressingOff,    // Pressed Z to hide, waiting for labels to disappear
            WaitingOff,     // Verifying labels are gone
            PressingOn,     // Pressed Z to show, waiting for labels to reappear
            WaitingOn,      // Verifying labels returned
        }

        // State
        public bool HasLootNearby { get; private set; }
        public int LootableCount { get; private set; }
        public string LastSkipReason { get; private set; } = "";
        public string NinjaBridgeStatus => PriceService?.Status ?? "no price service";

        // Cached loot candidates from last scan — always sorted nearest-first
        private readonly List<LootCandidate> _candidates = new();
        public IReadOnlyList<LootCandidate> Candidates => _candidates;

        // Cached GC reference from last Scan() for overlap checks in PickupNext
        private GameController? _gameController;

        // Debug: schedule a delayed dump when specific items are seen on the ground
        /// <summary>
        /// When non-null, BotCore should fire both game state + recorder dumps at this time.
        /// Set by Scan() when a unique Large Cluster Jewel is first spotted.
        /// BotCore clears this after firing.
        /// </summary>

        // Failed pickup tracking — items that couldn't be picked up are skipped in future scans
        private readonly Dictionary<long, FailedLootEntry> _failedEntities = new();

        // Dedup for OnItemSkipped — each entity only fires one skip event per area
        private readonly HashSet<long> _loggedSkipIds = new();

        public int FailedCount => _failedEntities.Count;
        public IReadOnlyDictionary<long, FailedLootEntry> FailedEntries => _failedEntities;

        /// <summary>
        /// Mark an entity as failed to pick up — it will be excluded from future scans.
        /// </summary>
        public void MarkFailed(long entityId, string reason = "unknown")
        {
            var prevCount = _failedEntities.TryGetValue(entityId, out var prev) ? prev.FailCount : 0;
            _failedEntities[entityId] = new FailedLootEntry
            {
                EntityId = entityId,
                Reason = reason,
                FailedAt = DateTime.Now,
                FailCount = prevCount + 1,
            };
        }

        /// <summary>
        /// Clear the failed entity list. Call on area change or phase reset.
        /// </summary>
        public void ClearFailed()
        {
            _failedEntities.Clear();
            _loggedSkipIds.Clear();
            _scanCache.Clear();
        }

        /// <summary>
        /// Scan visible ground items and build a prioritized pickup list.
        /// Excludes items previously marked as failed.
        /// Always sorts by distance (nearest first) for efficient pathing.
        /// Call each tick when not busy to get fresh data.
        /// </summary>
        // ── Scan result cache: avoid re-reading components for items we've already evaluated ──
        // Keyed by entity ID. Cleared on area change. Items don't change once on the ground.
        private readonly Dictionary<long, CachedScanResult> _scanCache = new(128);

        private struct CachedScanResult
        {
            public bool ShouldLoot;
            public bool AlwaysBacktrack;
            public bool SkipCache;
            public double ChaosValue;
            public int InventorySlots;
            public double ChaosPerSlot;
            public string ItemName;
        }

        public void Scan(GameController gc)
        {
            _gameController = gc;
            _candidates.Clear();
            HasLootNearby = false;
            LootableCount = 0;
            LastSkipReason = "";

            try
            {
                var labels = gc.IngameState.IngameUi.ItemsOnGroundLabelElement.VisibleGroundItemLabels;
                if (labels != null)
                {
                    foreach (var label in labels)
                    {
                        if (label.Label == null || !label.Label.IsVisible)
                            continue;
                        if (label.Entity == null || !label.Entity.IsValid)
                            continue;

                        var worldItemEntity = label.Entity;
                        if (_failedEntities.TryGetValue(worldItemEntity.Id, out var failEntry) && !failEntry.IsExpired)
                        {
                            LogSkipEvent(worldItemEntity.Id, label.Label.Text ?? "?",
                                $"blocked by previous failure: {failEntry.Reason} (attempt {failEntry.FailCount}, cooldown {failEntry.Cooldown.TotalSeconds:F0}s)", 0);
                            continue;
                        }

                        var itemName = label.Label.Text ?? "?";

                        // Gold auto-vacuums passively while running in PoE — never scan or detour for Gold piles
                        if (itemName.EndsWith(" Gold", StringComparison.OrdinalIgnoreCase))
                            continue;

                        // ── Check scan cache: skip component reads for already-evaluated items ──
                        if (_scanCache.TryGetValue(worldItemEntity.Id, out var cached))
                        {
                            if (cached.ShouldLoot)
                            {
                                _candidates.Add(new LootCandidate
                                {
                                    Entity = worldItemEntity,
                                    ItemName = cached.ItemName,
                                    Distance = worldItemEntity.DistancePlayer,
                                    ChaosValue = cached.ChaosValue,
                                    InventorySlots = cached.InventorySlots,
                                    ChaosPerSlot = cached.ChaosPerSlot,
                                    AlwaysBacktrack = cached.AlwaysBacktrack,
                                });
                            }
                            continue;
                        }

                        // ── First time seeing this item — evaluate with full component reads ──
                        var evaluated = EvaluateItem(gc, worldItemEntity, itemName);
                        // Do NOT permanently cache unhydrated negative results during FPS drops;
                        // re-evaluate on next scan once WorldItem.ItemEntity finishes loading.
                        if (!evaluated.SkipCache)
                            _scanCache[worldItemEntity.Id] = evaluated;

                        if (evaluated.ShouldLoot)
                        {
                            _candidates.Add(new LootCandidate
                            {
                                Entity = worldItemEntity,
                                ItemName = evaluated.ItemName,
                                Distance = worldItemEntity.DistancePlayer,
                                ChaosValue = evaluated.ChaosValue,
                                InventorySlots = evaluated.InventorySlots,
                                ChaosPerSlot = evaluated.ChaosPerSlot,
                                AlwaysBacktrack = evaluated.AlwaysBacktrack,
                            });
                        }
                    }
                }

                // Gold auto-vacuums passively while running — skip fallback WorldItem Gold scans completely.

                // Always sort nearest first — efficient pathing beats value optimization
                _candidates.Sort((a, b) => a.Distance.CompareTo(b.Distance));

                LootableCount = _candidates.Count;
                HasLootNearby = _candidates.Count > 0;
            }
            catch { }
        }

        /// <summary>
        /// Full evaluation of an item — reads components, checks price, applies filters.
        /// Called once per item (result cached for subsequent scans).
        /// </summary>
        private CachedScanResult EvaluateItem(GameController gc, Entity worldItemEntity, string itemName)
        {
            // Get inner item entity (component read)
            Entity? itemEntity = null;
            if (worldItemEntity.TryGetComponent<WorldItem>(out var worldItem))
                itemEntity = worldItem.ItemEntity;

            var priceEntity = (itemEntity != null && !string.IsNullOrEmpty(itemEntity.Path))
                ? itemEntity
                : worldItemEntity;

            var itemPath = itemEntity?.Path ?? "";

            // Explicit guaranteed Delirium reward drops (Simulacrum Splinter, Simulacrum, Refracting Fog, Delirium Orbs)
            // MUST ALWAYS be looted regardless of MinChaosPerSlot or temporary 0c pricing!
            bool isDeliriumGuaranteedDrop =
                itemName.Contains("Simulacrum Splinter", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Simulacrum", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Refracting Fog", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Delirium Orb", StringComparison.OrdinalIgnoreCase);

            // Explicit tradeable/boss-key league items (e.g. PoE 3.30 "The Black Barya", Foulborn orbs,
            // Invitations, Reliquary Keys, Puzzle Boxes, Memories, Ultimatums) must ALWAYS be looted even
            // if unpriced on poe.ninja (0c) or placed under a Quest/League path!
            bool isTradeableBossOrLeagueKey =
                isDeliriumGuaranteedDrop ||
                itemName.Contains("Barya", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Foulborn", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Forbidden Tome", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Reliquary Key", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Vault Key", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Puzzle Box", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Valdo", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Voidborn", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Invitation", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Logbook", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Omen of ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Tattoo of ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Runegraft", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Inscribed Ultimatum", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Memory of ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Offering to the Goddess", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Gift to the Goddess", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Dedication to the Goddess", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Tribute to the Goddess", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Nightmare Map", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Originator", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Breachstone", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Scout Report", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Wombgift", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Bloodline", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(itemPath) &&
                 (itemPath.Contains("Barya", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Foulborn", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("BossKey", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("AtlasMemories", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Reliquary", StringComparison.OrdinalIgnoreCase)));

            // Skip generic quest items (cannot be stashed / not loot), except explicit boss/league keys
            if (!isTradeableBossOrLeagueKey && IgnoreQuestItems && !string.IsNullOrEmpty(itemPath) &&
                itemPath.Contains("/Quest", StringComparison.OrdinalIgnoreCase))
                return new CachedScanResult { ShouldLoot = false, ItemName = itemName };

            // User-mandated trust-the-PoE-filter categories:
            // Pick up ALL visible Currency, Divination Cards, Threads, and core league drops
            // with zero internal price floor and unconditional backtracking.
            bool isThread =
                ScarabDatabase.IsThread(itemName) ||
                ScarabDatabase.IsThread(itemPath) ||
                itemName.Contains("Frayed Thread", StringComparison.OrdinalIgnoreCase);

            bool isDivinationCard =
                (!string.IsNullOrEmpty(itemPath) &&
                 (itemPath.Contains("Metadata/Items/DivinationCards/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("DivinationCard", StringComparison.OrdinalIgnoreCase))) ||
                itemName.Contains("Stacked Deck", StringComparison.OrdinalIgnoreCase);

            bool isNonCurrencyPath = !string.IsNullOrEmpty(itemPath) &&
                (itemPath.Contains("Metadata/Items/Gems/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Jewels/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Rings/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Amulets/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Belts/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Weapons/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Armours/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Flasks/", StringComparison.OrdinalIgnoreCase) ||
                 itemPath.Contains("Metadata/Items/Quivers/", StringComparison.OrdinalIgnoreCase));
            bool isUniqueItem = itemEntity != null && itemEntity.TryGetComponent<Mods>(out var itemModsCheck) &&
                itemModsCheck.ItemRarity == ItemRarity.Unique;

            bool isCurrency =
                (!string.IsNullOrEmpty(itemPath) &&
                 (itemPath.Contains("Metadata/Items/Currency/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("/Currency/", StringComparison.OrdinalIgnoreCase))) ||
                (!isNonCurrencyPath && !isUniqueItem && IsCurrencyLabelName(itemName));

            // Allow T16 maps and Nightmare Maps (Tier 17 / "Nightmare Map"); skip low-tier maps (< T16)
            // when speed-farming (MinChaosPerSlot >= 1).
            bool isNightmareMap =
                itemName.Contains("Nightmare Map", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(itemPath) &&
                 itemPath.Contains("Metadata/Items/Maps/", StringComparison.OrdinalIgnoreCase) &&
                 itemPath.Contains("Nightmare", StringComparison.OrdinalIgnoreCase));

            bool isMapItem =
                (!string.IsNullOrEmpty(itemPath) &&
                 itemPath.Contains("Metadata/Items/Maps/", StringComparison.OrdinalIgnoreCase)) ||
                (itemEntity != null && itemEntity.HasComponent<MapKey>()) ||
                itemName.StartsWith("Map (", StringComparison.OrdinalIgnoreCase) ||
                (itemName.EndsWith(" Map", StringComparison.OrdinalIgnoreCase) &&
                 !itemName.Contains("Fragment", StringComparison.OrdinalIgnoreCase));

            if (isMapItem && !isNightmareMap && MinChaosPerSlot >= 1)
            {
                bool isT16Plus = itemName.Contains("Tier 16", StringComparison.OrdinalIgnoreCase) ||
                                 itemName.Contains("Tier 17", StringComparison.OrdinalIgnoreCase);
                if (!isT16Plus && itemEntity != null)
                    isT16Plus = StashSystem.GetMapTier(itemEntity) >= 16;
                if (!isT16Plus && !itemName.StartsWith("Map (Tier ", StringComparison.OrdinalIgnoreCase))
                {
                    // Named maps without tier in label: only skip if we know tier < 16
                    if (itemEntity != null && itemEntity.HasComponent<MapKey>())
                        return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
                }
                else if (!isT16Plus)
                {
                    return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
                }
            }

            bool isMapOrFragment =
                (!string.IsNullOrEmpty(itemPath) &&
                 (itemPath.Contains("Metadata/Items/Maps/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/MapFragments/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Scarabs/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Legion/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Heist/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Delve/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Ultimatum/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Expedition/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Harvest/", StringComparison.OrdinalIgnoreCase) ||
                  itemPath.Contains("Metadata/Items/Sanctum/", StringComparison.OrdinalIgnoreCase))) ||
                (itemEntity != null && itemEntity.HasComponent<MapKey>()) ||
                itemName.StartsWith("Map (", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains(" Map", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Scarab", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Timeless ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Splinter", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Emblem", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Incubator", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Blueprint", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Contract", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Rogue's Marker", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Fragment of ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Mortal ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Sacrifice at ", StringComparison.OrdinalIgnoreCase);

            bool isLeaguePriorityDrop =
                isTradeableBossOrLeagueKey || isThread || isDivinationCard || isCurrency || isMapOrFragment ||
                itemName.Contains("Viscera", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Grim Fate", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Ordered Fate", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Astrolabe", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Soul Core", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Cursed Poppet", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Divine Vessel", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Allflame", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Lifeforce", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Sacred Blossom", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Delirium Orb", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Tainted ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Sacred ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Veiled ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Awakener", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Maven", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Crescent", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Reflecting", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Reflective", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Vial of ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Blessing of ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Deafening ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Shrieking ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Screaming ", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Remnant of Corruption", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Coffin", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Silver Coin", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Eldritch", StringComparison.OrdinalIgnoreCase) ||
                itemName.Contains("Graft", StringComparison.OrdinalIgnoreCase);

            bool isMustLoot = isLeaguePriorityDrop ||
                (MustLootItems.Count > 0 && MustLootItems.Any(m =>
                    itemName.Contains(m, StringComparison.OrdinalIgnoreCase)));

            if (isMustLoot)
            {
                double mustLootChaos = 0;
                try { mustLootChaos = GetPriceResult(gc, priceEntity).MaxChaosValue; } catch { }

                // When MinChaosPerSlot >= 1 (speed-farming mode), skip penny basic orbs & low-tier maps
                // worth < MinChaosPerSlot so the bot never wastes 30-60s/map bending over for 0c Whetstones,
                // Jeweller's, Fusings, Chromatics, Alchs, or Scrolls. Big stacks (>= MinChaosPerSlot) and
                // ALL real currency (Chaos/Divine/Exalt/Vaal/Scour/Chisel/Regret), DivCards, Stacked Decks,
                // Threads, Scarabs, Fragments, Essences, Lifeforce, and T14+ Maps are ALWAYS looted!
                if (!isDeliriumGuaranteedDrop && MinChaosPerSlot >= 1 && mustLootChaos < MinChaosPerSlot)
                {
                    bool isPennyOrb =
                        itemName.Contains("Whetstone", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Armourer's Scrap", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Scroll of Wisdom", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Portal Scroll", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Scroll Fragment", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Transmutation", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Augmentation", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Alteration", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Orb of Chance", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Chromatic Orb", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Jeweller's Orb", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Orb of Fusing", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Alchemy Shard", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Orb of Binding", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Engineer's Orb", StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains("Rogue's Marker", StringComparison.OrdinalIgnoreCase);

                    bool isLowTierMap =
                        itemName.StartsWith("Map (Tier ", StringComparison.OrdinalIgnoreCase) &&
                        !itemName.Contains("Tier 16", StringComparison.OrdinalIgnoreCase) &&
                        !itemName.Contains("Tier 17", StringComparison.OrdinalIgnoreCase);

                    if (isPennyOrb || isLowTierMap)
                    {
                        LastSkipReason = $"Skipped low-value orb/map '{itemName}' ({mustLootChaos:F2}c < {MinChaosPerSlot}c)";
                        return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
                    }
                }

                return new CachedScanResult
                {
                    ShouldLoot = true,
                    AlwaysBacktrack = true,
                    ItemName = itemName,
                    ChaosValue = mustLootChaos,
                    InventorySlots = 1,
                    ChaosPerSlot = mustLootChaos,
                };
            }

            var priceResult = GetPriceResult(gc, priceEntity);
            var chaosValue = priceResult.MaxChaosValue;

            if (priceResult.DetailsId.Contains("voices", StringComparison.OrdinalIgnoreCase))
                chaosValue = priceResult.MaxChaosValue / 150.0;
            var invSlots = GetInventorySlots(priceEntity);
            var chaosPerSlot = invSlots > 0 ? chaosValue / invSlots : chaosValue;

            // Strict non-Unique equipment / flask / tincture / jewellery / generic jewel filter:
            // Check itemEntity.Path directly without gating on itemEntity.IsValid (inner WorldItem
            // entities frequently report IsValid=false in ExileCore while Path/Mods are still readable).
            if (!string.IsNullOrEmpty(itemPath))
            {
                bool isEquippableOrFlask =
                    itemPath.Contains("Metadata/Items/Armours/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Weapons/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Flasks/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Tinctures/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Rings/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Amulets/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Belts/", StringComparison.OrdinalIgnoreCase) ||
                    itemPath.Contains("Metadata/Items/Quivers/", StringComparison.OrdinalIgnoreCase) ||
                    (itemPath.Contains("Metadata/Items/Jewels/", StringComparison.OrdinalIgnoreCase) &&
                     !IsNonUniqueClusterJewel(priceEntity, itemName));

                if (isEquippableOrFlask)
                {
                    bool isUnique = itemEntity!.TryGetComponent<Mods>(out var gearMods) &&
                                    gearMods.ItemRarity == ItemRarity.Unique;
                    if (!isUnique)
                    {
                        bool isSixLink = itemEntity.TryGetComponent<Sockets>(out var socks) &&
                                         socks.LargestLinkSize >= 6;
                        // Skip non-Unique trash gear/jewellery/flasks (including random 0c fractured/synth Gold Rings)
                        // unless 6-link or priced >= 3.0c — keeps bow mapping fast and stash tabs clean.
                        if (!isSixLink && chaosValue < 3.0)
                        {
                            LastSkipReason = $"Skipped junk gear/flask '{itemName}' ({chaosValue:F1}c < 3.0c)";
                            LogSkipEvent(worldItemEntity.Id, itemName, LastSkipReason, chaosValue);
                            return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
                        }
                    }
                }
            }
            else if (chaosValue < UniversalMinChaosValue &&
                     !itemName.StartsWith("Map (", StringComparison.OrdinalIgnoreCase) &&
                     !itemName.Contains("Map", StringComparison.OrdinalIgnoreCase) &&
                     !itemName.Contains("Scarab", StringComparison.OrdinalIgnoreCase) &&
                     !itemName.Contains("Fragment", StringComparison.OrdinalIgnoreCase) &&
                     !itemName.Contains("Blueprint", StringComparison.OrdinalIgnoreCase) &&
                     !itemName.Contains("Contract", StringComparison.OrdinalIgnoreCase))
            {
                // Unhydrated itemEntity during FPS drop (no Path yet): NEVER permanently cache a skip,
                // because Divination Cards AND Unique Flasks (e.g. Progenesis = "Amethyst Flask") have
                // generic labels until WorldItem.ItemEntity finishes hydrating on the next scan!
                return new CachedScanResult
                {
                    ShouldLoot = false,
                    SkipCache = true,
                    ItemName = itemName,
                };
            }

            // Apply filters
            if (SkipLowValueUniques && ShouldSkipUnique(priceEntity, priceResult, chaosPerSlot, itemName))
            {
                LogSkipEvent(worldItemEntity.Id, itemName, LastSkipReason, chaosValue);
                return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
            }

            if (FilterClusterJewels &&
                IsNonUniqueClusterJewel(priceEntity, itemName) &&
                ShouldSkipClusterJewel(priceEntity, priceResult, itemName))
            {
                LogSkipEvent(worldItemEntity.Id, itemName, LastSkipReason, chaosValue);
                return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
            }

            if (FilterSkillGems && IsSkillGem(priceEntity) && ShouldSkipGem(priceEntity, priceResult, itemName))
            {
                LogSkipEvent(worldItemEntity.Id, itemName, LastSkipReason, chaosValue);
                return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
            }

            if (FilterSynthesisedItems && ShouldSkipSynthesised(priceEntity, itemName, chaosValue))
            {
                LogSkipEvent(worldItemEntity.Id, itemName, LastSkipReason, chaosValue);
                return new CachedScanResult { ShouldLoot = false, ItemName = itemName };
            }

            bool isUniqueFinal = priceEntity.TryGetComponent<Mods>(out var finalMods) &&
                                 finalMods.ItemRarity == ItemRarity.Unique;

            return new CachedScanResult
            {
                ShouldLoot = true,
                AlwaysBacktrack = isUniqueFinal || chaosValue >= 1.0,
                ItemName = itemName,
                ChaosValue = chaosValue,
                InventorySlots = invSlots,
                ChaosPerSlot = chaosPerSlot,
            };
        }

        /// <summary>
        /// Get the best candidate to pick up (nearest visible item).
        /// Does NOT remove from the list — the next Scan() call will rebuild with fresh data.
        /// Returns null if no candidates.
        /// </summary>
        public LootCandidate? GetBestCandidate()
        {
            return _candidates.Count > 0 ? _candidates[0] : null;
        }

        /// <summary>
        /// Start picking up the nearest candidate using the interaction system.
        /// Items within interactRadius are clicked directly; items beyond require navigation.
        /// Returns (wasInRadius, candidate) if pickup was initiated, or (false, null) if nothing to pick up.
        /// Callers should record to LootTracker only after InteractionResult.Succeeded.
        /// </summary>
        public (bool WasInRadius, LootCandidate? Candidate) PickupNext(InteractionSystem interaction, NavigationSystem nav)
        {
            if (interaction.IsBusy)
                return (false, null);

            // Find best candidate that isn't in the failed list (stale scan results
            // may still contain items that were picked up since the last Scan() call)
            LootCandidate? best = null;
            foreach (var c in _candidates)
            {
                if (_failedEntities.TryGetValue(c.Entity.Id, out var fail) && !fail.IsExpired)
                    continue;
                best = c;
                break;
            }
            if (best == null)
                return (false, null);

            var withinRadius = best.Distance <= interaction.InteractRadius;

            // Gold auto-vacuums on walk-over — never click Gold labels
            if (best.IsGold)
            {
                interaction.PickupGold(best.Entity, nav);
                return (withinRadius, best);
            }

            // If within click radius but label is overlapped by another label,
            // nudge the player toward the label to shift the isometric camera angle.
            // One move-key press toward the label center is enough to separate them.
            // Verified via MCP testing: walking toward the label center clears the overlap
            // and isTargeted returns true afterward.
            if (withinRadius && _gameController != null && nav != null)
            {
                if (IsLabelOverlapped(_gameController, best.Entity.Id))
                {
                    var labelScreenPos = GetLabelScreenCenter(_gameController, best.Entity.Id);
                    if (labelScreenPos.HasValue)
                    {
                        // Single move toward label center to shift camera angle
                        var wr = _gameController.Window.GetWindowRectangle();
                        var absPos = new Vector2(wr.X + labelScreenPos.Value.X, wr.Y + labelScreenPos.Value.Y);
                        BotInput.StartMovement(absPos, nav.MoveKey);
                        // Don't pick up this tick — let the nudge happen, next tick re-checks overlap
                        return (false, null);
                    }
                }
            }

            interaction.PickupGroundItem(best.Entity, nav,
                requireProximity: !withinRadius);

            return (withinRadius, best);
        }

        /// <summary>
        /// Get the screen-space center of a ground item's label.
        /// Returns null if label not found or not visible.
        /// </summary>
        private static Vector2? GetLabelScreenCenter(GameController gc, long entityId)
        {
            try
            {
                foreach (var l in gc.IngameState.IngameUi.ItemsOnGroundLabelElement.LabelsOnGround)
                {
                    if (l?.ItemOnGround?.Id == entityId && l.Label?.IsVisible == true)
                    {
                        var r = l.Label.GetClientRect();
                        return new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Check if a ground item's label rect overlaps any other label in LabelsOnGround.
        /// Uses rect intersection — cheap O(n) over visible labels (typically 5-15).
        /// When overlapped, the caller should force requireProximity=true to walk toward
        /// the item, which shifts the isometric camera angle and separates the labels.
        /// </summary>
        private static bool IsLabelOverlapped(GameController gc, long entityId)
        {
            try
            {
                var labels = gc.IngameState.IngameUi.ItemsOnGroundLabelElement.LabelsOnGround;
                SharpDX.RectangleF? targetRect = null;

                // First pass: find the target label's rect
                foreach (var l in labels)
                {
                    if (l?.ItemOnGround?.Id == entityId && l.Label?.IsVisible == true)
                    {
                        targetRect = l.Label.GetClientRect();
                        break;
                    }
                }
                if (!targetRect.HasValue) return false;

                var t = targetRect.Value;

                // Second pass: check for intersection with any other visible label
                foreach (var l in labels)
                {
                    if (l?.ItemOnGround == null || l.ItemOnGround.Id == entityId) continue;
                    if (l.Label == null || !l.Label.IsVisible) continue;

                    var o = l.Label.GetClientRect();
                    bool overlaps = t.X < o.X + o.Width && t.X + t.Width > o.X &&
                                    t.Y < o.Y + o.Height && t.Y + t.Height > o.Y;
                    if (overlaps) return true;
                }
            }
            catch { }
            return false;
        }

        // =================================================================
        // Label Toggle Unstick
        // =================================================================

        /// <summary>
        /// Check if a label toggle is needed: no loot candidates but WorldItem entities
        /// exist nearby (labels stacked off-screen after loot explosion).
        /// </summary>
        public bool ShouldToggleLabels(GameController gc, bool allowWhenCandidatesExist = false)
        {
            if (!LabelToggleUnstick) return false;
            if (TogglePhase != LabelTogglePhase.Idle) return false;
            if ((DateTime.Now - _lastToggleAttempt).TotalSeconds < LabelToggleCooldownSeconds) return false;
            if (!allowWhenCandidatesExist && _candidates.Count > 0) return false;

            if (allowWhenCandidatesExist)
                return true;

            // Check if WorldItem entities exist nearby but we have no candidates
            int nearbyItems = 0;
            if (gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(EntityType.WorldItem, out var worldItems))
            {
                foreach (var entity in worldItems)
                {
                    if (entity.DistancePlayer > 30) continue; // within loot range
                    if (_failedEntities.ContainsKey(entity.Id)) continue;
                    nearbyItems++;
                    if (nearbyItems >= 2) break; // enough to justify a toggle
                }
            }

            return nearbyItems >= 2;
        }

        /// <summary>
        /// Start the label toggle sequence. Call when ShouldToggleLabels returns true
        /// and the interaction system is idle.
        /// </summary>
        public bool StartLabelToggle(GameController gc)
        {
            if (TogglePhase != LabelTogglePhase.Idle) return false;

            _preToggleLabelCount = gc.IngameState.IngameUi.ItemsOnGroundLabelElement
                .LabelsOnGroundVisible.Count;
            _lastToggleAttempt = DateTime.Now;
            _toggleStartTime = DateTime.Now;

            // Press Z to turn labels OFF
            if (!BotInput.PressKeyOverlay(System.Windows.Forms.Keys.Z)) return false;

            TogglePhase = LabelTogglePhase.PressingOff;
            ToggleStatus = "Toggling labels off...";
            return true;
        }

        /// <summary>
        /// Tick the label toggle state machine. Returns true while busy.
        /// Caller should not do other loot actions while this returns true.
        /// </summary>
        public bool TickLabelToggle(GameController gc)
        {
            if (TogglePhase == LabelTogglePhase.Idle) return false;

            var elapsed = (DateTime.Now - _toggleStartTime).TotalMilliseconds;

            // Safety timeout — 3s max for the whole sequence
            if (elapsed > 3000)
            {
                // If labels seem off (very few visible), press Z to restore
                var currentCount = gc.IngameState.IngameUi.ItemsOnGroundLabelElement
                    .LabelsOnGroundVisible.Count;
                if (currentCount < _preToggleLabelCount / 2 && _preToggleLabelCount > 3)
                {
                    BotInput.PressKeyOverlay(System.Windows.Forms.Keys.Z);
                    ToggleStatus = "Safety: restoring labels after timeout";
                }
                TogglePhase = LabelTogglePhase.Idle;
                ToggleStatus = "";
                return false;
            }

            switch (TogglePhase)
            {
                case LabelTogglePhase.PressingOff:
                    // Wait for the key press to process
                    if (!BotInput.CanAct) return true;
                    TogglePhase = LabelTogglePhase.WaitingOff;
                    _toggleStartTime = DateTime.Now; // reset for delay timing
                    ToggleStatus = "Waiting for labels to hide...";
                    return true;

                case LabelTogglePhase.WaitingOff:
                {
                    if (elapsed < ToggleDelayMs) return true;

                    // Verify labels actually disappeared
                    var currentCount = gc.IngameState.IngameUi.ItemsOnGroundLabelElement
                        .LabelsOnGroundVisible.Count;

                    if (currentCount >= _preToggleLabelCount && _preToggleLabelCount > 3)
                    {
                        // Labels didn't disappear — Z didn't work or wrong key. Abort.
                        TogglePhase = LabelTogglePhase.Idle;
                        ToggleStatus = "";
                        return false;
                    }

                    // Labels are off — press Z again to turn them back on
                    if (!BotInput.PressKeyOverlay(System.Windows.Forms.Keys.Z)) return true;
                    TogglePhase = LabelTogglePhase.PressingOn;
                    ToggleStatus = "Toggling labels back on...";
                    return true;
                }

                case LabelTogglePhase.PressingOn:
                    if (!BotInput.CanAct) return true;
                    TogglePhase = LabelTogglePhase.WaitingOn;
                    _toggleStartTime = DateTime.Now;
                    ToggleStatus = "Waiting for labels to show...";
                    return true;

                case LabelTogglePhase.WaitingOn:
                {
                    if (elapsed < ToggleDelayMs) return true;

                    // Verify labels came back
                    var currentCount = gc.IngameState.IngameUi.ItemsOnGroundLabelElement
                        .LabelsOnGroundVisible.Count;

                    if (currentCount <= 1 && _preToggleLabelCount > 3)
                    {
                        // Labels didn't come back — press Z one more time as safety
                        BotInput.PressKeyOverlay(System.Windows.Forms.Keys.Z);
                        ToggleStatus = "Safety: labels didn't return, pressing Z again";
                    }

                    TogglePhase = LabelTogglePhase.Idle;
                    ToggleStatus = "";
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// Filter non-unique Cluster Jewels by item level (default ilvl >= 84), passive count / enchant base whitelist,
        /// and poe.ninja value so T16 Delirium maps NEVER flood inventory with worthless ilvl 83 clusters.
        /// </summary>
        private bool ShouldSkipClusterJewel(Entity entity, PriceResult priceResult, string itemName)
        {
            double maxValue = priceResult.MaxChaosValue;
            double effectiveMin = Math.Max(MinClusterJewelChaosValue, UniversalMinChaosValue);

            int ilvl = 0;
            int passiveCount = 0;
            string enchantText = "";

            if (entity.TryGetComponent<Mods>(out var mods))
            {
                ilvl = mods.ItemLevel;
                if (mods.EnchantedStats != null && mods.EnchantedStats.Count > 0)
                {
                    enchantText = string.Join(" | ", mods.EnchantedStats);
                    foreach (var stat in mods.EnchantedStats)
                    {
                        if (stat.StartsWith("Adds ", StringComparison.OrdinalIgnoreCase) &&
                            stat.Contains("Passive Skill", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = stat.Split(' ');
                            if (parts.Length >= 2 && int.TryParse(parts[1], out int parsed))
                                passiveCount = parsed;
                        }
                    }
                }
            }

            if (passiveCount == 0 && entity.TryGetComponent<LocalStats>(out var ls) && ls?.StatDictionary != null)
            {
                try
                {
                    ls.StatDictionary.TryGetValue(GameStat.LocalJewelExpansionPassiveNodeCount, out passiveCount);
                }
                catch { }
            }

            // 1. Strict ilvl gate: skip ilvl < MinClusterJewelItemLevel (e.g. ilvl 83 junk in T16)
            //    unless poe.ninja explicitly values this exact base/passives at >= 15c (or MinClusterJewelChaosValue).
            if (MinClusterJewelItemLevel > 0 && ilvl > 0 && ilvl < MinClusterJewelItemLevel)
            {
                double lowIlvlFloor = Math.Max(effectiveMin, 15.0);
                if (maxValue >= lowIlvlFloor)
                    return false;
                LastSkipReason = $"Skipped cluster '{itemName}' (ilvl {ilvl} < {MinClusterJewelItemLevel}, {maxValue:F1}c < {lowIlvlFloor:F0}c)";
                return true;
            }

            // 2. High-value poe.ninja hit always kept
            if (maxValue >= effectiveMin && MinClusterJewelChaosValue > 0)
                return false;

            // 3. Whitelist match for ilvl >= MinClusterJewelItemLevel (supports "Large:8", "Small:3:Reservation", or enchant substring)
            if (ClusterJewelWhitelist.Count > 0)
            {
                if (MatchesClusterWhitelist(itemName, passiveCount, enchantText))
                    return false;
                LastSkipReason = $"Skipped cluster '{itemName}' (ilvl {ilvl}, {passiveCount}p, not in whitelist, {maxValue:F1}c)";
                return true;
            }

            // 4. No whitelist configured: require poe.ninja value >= effectiveMin (or unpriced ilvl >= 84)
            if (maxValue > 0 && maxValue < effectiveMin)
            {
                LastSkipReason = $"Skipped cluster '{itemName}' ({maxValue:F2}c < {effectiveMin:F1}c)";
                return true;
            }
            return false;
        }

        private bool MatchesClusterWhitelist(string itemName, int passiveCount, string enchantText)
        {
            foreach (var rawEntry in ClusterJewelWhitelist)
            {
                var entry = rawEntry.Trim();
                if (string.IsNullOrEmpty(entry)) continue;

                if (entry.Contains(':'))
                {
                    var parts = entry.Split(':', StringSplitOptions.TrimEntries);
                    if (parts.Length >= 2)
                    {
                        bool sizeOk = string.IsNullOrEmpty(parts[0]) ||
                            itemName.Contains(parts[0], StringComparison.OrdinalIgnoreCase);
                        bool passivesOk = !int.TryParse(parts[1], out int wantP) || (passiveCount > 0 && passiveCount == wantP);
                        bool keywordOk = parts.Length < 3 || string.IsNullOrEmpty(parts[2]) ||
                            enchantText.Contains(parts[2], StringComparison.OrdinalIgnoreCase);
                        if (sizeOk && passivesOk && keywordOk)
                            return true;
                    }
                }
                else
                {
                    if (enchantText.Contains(entry, StringComparison.OrdinalIgnoreCase) ||
                        itemName.Contains(entry, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private static bool IsNonUniqueClusterJewel(Entity entity, string itemName)
        {
            if (!itemName.Contains("Cluster Jewel", StringComparison.OrdinalIgnoreCase)) return false;
            if (!entity.TryGetComponent<Mods>(out var mods)) return false;
            return mods.ItemRarity != ItemRarity.Unique;
        }

        private static bool IsCurrencyLabelName(string itemName)
        {
            if (string.IsNullOrEmpty(itemName)) return false;
            return itemName.Contains("Orb", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Shard", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Scroll", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Chisel", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Bauble", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Armourer's Scrap", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Blacksmith's Whetstone", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Gemcutter's Prism", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Tailoring", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Tempering", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Oil", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Catalyst", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Essence", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Fossil", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Resonator", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Splinter", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Tattoo", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Omen", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Ember", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Ichor", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Lifeforce", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Mirror of Kalandra", StringComparison.OrdinalIgnoreCase) ||
                   itemName.Contains("Hinekora", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCheapJunkCurrency(string itemName)
        {
            if (string.IsNullOrEmpty(itemName)) return false;
            // Strip leading stack count prefix on ground labels (e.g. "4x Jeweller's Orb" -> "Jeweller's Orb")
            string clean = itemName.Trim();
            int xIdx = clean.IndexOf("x ", StringComparison.OrdinalIgnoreCase);
            if (xIdx > 0 && xIdx <= 5 && int.TryParse(clean.AsSpan(0, xIdx), out _))
                clean = clean.Substring(xIdx + 2).Trim();

            return clean.Equals("Orb of Transmutation", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Orb of Augmentation", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Orb of Alteration", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Armourer's Scrap", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Blacksmith's Whetstone", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Orb of Chance", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Chromatic Orb", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Jeweller's Orb", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Scroll of Wisdom", StringComparison.OrdinalIgnoreCase) ||
                   clean.Equals("Portal Scroll", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasSynthesisedImplicit(Entity entity)
        {
            if (!entity.TryGetComponent<Mods>(out var mods)) return false;
            var implicitMods = mods.ImplicitMods;
            if (implicitMods == null) return false;
            foreach (var mod in implicitMods)
            {
                if (mod.RawName != null && mod.RawName.StartsWith("Synthesis", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Check if a skill gem should be skipped based on value, level, and quality.
        /// </summary>
        private bool ShouldSkipGem(Entity entity, PriceResult priceResult, string itemName)
        {
            // Check quality — 20q gems always picked up if setting enabled
            if (AlwaysLoot20QualityGems && entity.TryGetComponent<Quality>(out var quality) && quality.ItemQuality >= 20)
                return false;

            // Level 21+ gems are always worth picking up
            if (entity.TryGetComponent<SkillGem>(out var sg) && sg.Level >= 21)
                return false;

            var maxValue = priceResult.MaxChaosValue;
            if (maxValue <= 0)
            {
                // Keep exceptional / awakened / transfigured / Vaal gems when unpriced; skip common 0c gems
                bool isSpecialGem =
                    itemName.Contains("Awakened ", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("Enlighten", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("Empower", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("Enhance", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("Vaal ", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains(" of ", StringComparison.Ordinal);
                if (isSpecialGem)
                    return false;

                LastSkipReason = $"Skipped unpriced/0c gem '{itemName}'";
                return true;
            }

            double effectiveMin = Math.Max(MinGemChaosValue, UniversalMinChaosValue);
            if (maxValue < effectiveMin)
            {
                LastSkipReason = $"Skipped gem '{itemName}' ({maxValue:F2}c < {effectiveMin:F1}c)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Check if a synthesised item should be skipped based on its implicit mods and value.
        /// Never skips Uniques or items worth >= 0.5c.
        /// </summary>
        private bool ShouldSkipSynthesised(Entity entity, string itemName, double chaosValue)
        {
            if (chaosValue >= UniversalMinChaosValue)
                return false;

            if (!entity.TryGetComponent<Mods>(out var mods))
                return false;

            if (mods.ItemRarity == ItemRarity.Unique)
                return false;

            // Check if item has synthesised implicits
            // Synthesised items have implicit mods with RawName starting with "Synthesis"
            var implicitMods = mods.ImplicitMods;
            if (implicitMods == null) return false;

            bool isSynthesised = false;
            var implicitTexts = new List<string>();
            foreach (var mod in implicitMods)
            {
                if (mod.RawName != null && mod.RawName.StartsWith("Synthesis", StringComparison.Ordinal))
                {
                    isSynthesised = true;
                    if (!string.IsNullOrEmpty(mod.Translation))
                        implicitTexts.Add(mod.Translation);
                }
            }

            if (!isSynthesised) return false;

            // Check whitelist — if any implicit matches any whitelist entry, keep it
            foreach (var implicitText in implicitTexts)
            {
                foreach (var entry in SynthesisedWhitelist)
                {
                    if (implicitText.Contains(entry, StringComparison.OrdinalIgnoreCase))
                        return false; // Matches whitelist, don't skip
                }
            }

            var implicitSummary = implicitTexts.Count > 0 ? string.Join("; ", implicitTexts) : "unknown";
            LastSkipReason = $"Skipped synthesised '{itemName}' (implicits: {implicitSummary})";
            return true;
        }

        /// <summary>
        /// Check if a skill gem entity based on path.
        /// </summary>
        private static bool IsSkillGem(Entity entity)
        {
            var path = entity.Path;
            if (path == null) return false;
            return path.Contains("Metadata/Items/Gems/", StringComparison.Ordinal);
        }

        /// <summary>
        /// Check if a unique item should be skipped based on value and size.
        /// Uses MaxChaosValue — if the item COULD be valuable, don't skip it.
        /// </summary>
        private bool ShouldSkipUnique(Entity entity, PriceResult priceResult, double chaosPerSlot, string itemName)
        {
            if (!entity.TryGetComponent<Mods>(out var mods))
                return false;

            if (mods.ItemRarity != ItemRarity.Unique)
                return false;

            // Must-loot override — check unique name, art candidates, and display name
            if (MustLootUniques.Count > 0)
            {
                var uniqueName = mods.UniqueName;
                if (!string.IsNullOrEmpty(uniqueName) && MustLootUniques.Contains(uniqueName))
                    return false;

                // For unidentified uniques, resolve art → candidate names
                if (!mods.Identified && PriceService != null)
                {
                    var candidates = PriceService.GetCandidateNames(entity);
                    foreach (var candidate in candidates)
                    {
                        if (MustLootUniques.Contains(candidate))
                            return false;
                    }
                }

                // Also check the label text (visible name)
                if (MustLootUniques.Contains(itemName))
                    return false;
            }

            var maxValue = priceResult.MaxChaosValue;

            // Compute real unique threshold: MinUniqueDivineValue * live Divine price (fallback 195c/div)
            double divChaos = 0;
            try
            {
                if (PriceService != null)
                {
                    var divPrice = PriceService.GetPrice("Divine Orb", NinjaPriceCategory.Currency);
                    divChaos = divPrice.MinChaosValue > 20 ? divPrice.MinChaosValue : divPrice.MaxChaosValue;
                }
            }
            catch { }
            if (divChaos < 20) divChaos = 195.0;

            double effectiveMin = MinUniqueDivineValue > 0
                ? Math.Max(MinUniqueChaosValue, MinUniqueDivineValue * divChaos)
                : MinUniqueChaosValue;

            if (maxValue <= 0)
            {
                if (!SkipUnpricedUniques)
                    return false;

                string baseName = entity.TryGetComponent<Base>(out var b) ? (b.Name ?? "") : "";
                if (UnpricedT0Bases.Contains(itemName) || (!string.IsNullOrEmpty(baseName) && UnpricedT0Bases.Contains(baseName)))
                    return false;

                LastSkipReason = $"Skipped unpriced unique '{itemName}' (0c, non-T0 base)";
                return true;
            }

            if (maxValue < effectiveMin)
            {
                if (priceResult.MatchCount > 1)
                    LastSkipReason = $"Skipped '{itemName}' (max {maxValue:F1}c across {priceResult.MatchCount} candidates < {effectiveMin:F0}c)";
                else
                    LastSkipReason = $"Skipped '{itemName}' ({maxValue:F1}c < {effectiveMin:F0}c threshold)";
                return true;
            }

            // Per-slot value check only applies if the item is already below UniversalMinChaosValue
            if (MinChaosPerSlot > 0 && maxValue < UniversalMinChaosValue && chaosPerSlot < MinChaosPerSlot)
            {
                var slots = GetInventorySlots(entity);
                LastSkipReason = $"Skipped '{itemName}' ({maxValue:F2}c / {slots} slots = {chaosPerSlot:F1}c/slot < {MinChaosPerSlot}c/slot)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Get inventory slot count for an item (width * height).
        /// Returns 1 as minimum (for items where we can't read size).
        /// </summary>
        private int GetInventorySlots(Entity entity)
        {
            if (entity.TryGetComponent<Base>(out var baseComp))
            {
                var w = baseComp.ItemCellsSizeX;
                var h = baseComp.ItemCellsSizeY;
                if (w > 0 && h > 0)
                    return w * h;
            }
            return 1;
        }

        /// <summary>
        /// Log an item skip/failure event (deduped by entity ID).
        /// Called internally from Scan() and externally from LootPickupTracker on failure.
        /// </summary>
        public void LogSkipEvent(long entityId, string itemName, string reason, double chaosValue)
        {
            if (OnItemSkipped == null) return;
            if (!_loggedSkipIds.Add(entityId)) return; // Already logged this entity
            OnItemSkipped(itemName, reason, chaosValue);
        }

        private PriceResult GetPriceResult(GameController gc, Entity entity)
        {
            if (PriceService == null || !PriceService.IsLoaded)
                return PriceResult.Zero;

            try
            {
                return PriceService.GetPrice(gc, entity);
            }
            catch
            {
                return PriceResult.Zero;
            }
        }
    }

    public class LootCandidate
    {
        public required Entity Entity;
        public string ItemName = "";
        public float Distance;
        public double ChaosValue;
        public int InventorySlots = 1;
        public double ChaosPerSlot;
        public bool IsGold;
        public bool AlwaysBacktrack;
    }

    public class FailedLootEntry
    {
        public long EntityId;
        public string Reason = "";
        public DateTime FailedAt;
        public int FailCount;

        /// <summary>
        /// Cooldown before retry. Successfully picked up items get 30s (prevent flicker re-pickup).
        /// Entity-gone failures escalate: first time 0.5s (might be flicker), then permanent.
        /// Unreachable gold is blacklisted for the map (300s); gold timeout escalates 45s -> 300s.
        /// Actual click failures escalate: 5s, 15s, 30s.
        /// </summary>
        public TimeSpan Cooldown
        {
            get
            {
                if (Reason == "picked up")
                    return TimeSpan.FromSeconds(30);
                if (Reason == "left bubble / transient unload")
                    return TimeSpan.FromSeconds(1);
                if (Reason == "unverified gone")
                    return TimeSpan.FromSeconds(3);
                if (Reason == "inventory full")
                    return TimeSpan.FromSeconds(30);
                if (Reason == "gold unreachable")
                    return TimeSpan.FromSeconds(300);
                if (Reason == "gold timeout" || Reason == "gold failed")
                {
                    return FailCount <= 1
                        ? TimeSpan.FromSeconds(45)
                        : TimeSpan.FromSeconds(300);
                }
                if (Reason == "entity gone before click")
                {
                    // First time: brief cooldown (might be label flicker).
                    // Second time: entity is definitively gone — long block.
                    return FailCount <= 1
                        ? TimeSpan.FromSeconds(0.5)
                        : TimeSpan.FromSeconds(120);
                }

                if (Reason is "label vanished after click" or "blocked by UI" or "combat abort loop")
                {
                    return FailCount switch
                    {
                        1 => TimeSpan.FromSeconds(2),
                        2 => TimeSpan.FromSeconds(8),
                        _ => TimeSpan.FromSeconds(20),
                    };
                }

                return FailCount switch
                {
                    1 => TimeSpan.FromSeconds(5),
                    2 => TimeSpan.FromSeconds(15),
                    _ => TimeSpan.FromSeconds(30),
                };
            }
        }

        public bool IsExpired => DateTime.Now >= FailedAt + Cooldown;
    }
}
