using ExileCore.PoEMemory;
using ExileCore.Shared.Attributes;
using ExileCore.Shared.Interfaces;
using ExileCore.Shared.Nodes;
using Hexa.NET.ImGui;
using AutoExile.Mechanics;
using AutoExile.Systems;
using System.Windows.Forms;

namespace AutoExile
{
    public class BotSettings : ISettings
    {
        public ToggleNode Enable { get; set; } = new ToggleNode(false);
        public ToggleNode Running { get; set; } = new ToggleNode(false);
        public HotkeyNodeV2 ToggleRunning { get; set; } = new HotkeyNodeV2(Keys.Insert);

        [Menu("Test Map Explore", "Hotkey to start/restart map exploration test (navigate to beacon, fight, explore 70%).")]
        public HotkeyNodeV2 TestMapExplore { get; set; } = new HotkeyNodeV2(Keys.F5);

        [Menu("Dump Game State", "Hotkey to dump terrain, exploration, and pathfinding data to image + JSON files.")]
        public HotkeyNodeV2 DumpGameState { get; set; } = new HotkeyNodeV2(Keys.F6);

        [Menu("Dump Recording", "Hotkey to dump last ~10 seconds of tick-level state (decisions, threats, navigation, actions).")]
        public HotkeyNodeV2 DumpRecording { get; set; } = new HotkeyNodeV2(Keys.F7);

        [Menu("Scan Tile Signatures", "Hotkey to scan nearby tiles for unique/rare map signatures and overlay results.")]
        public HotkeyNodeV2 ScanTileSignatures { get; set; } = new HotkeyNodeV2(Keys.F8);

        [Menu("Record Gameplay", "Toggle human gameplay recording (F9). Records game state each tick for offline analysis. Stop bot before recording.")]
        public HotkeyNodeV2 RecordGameplay { get; set; } = new HotkeyNodeV2(Keys.F9);

        [Menu("Active Mode", "Bot mode to run. Persists across reloads.")]
        public ListNode ActiveMode { get; set; } = new ListNode() { Value = "Idle" };

        [Menu("Action Cooldown (ms)", "Minimum time between mouse actions. Prevents server kicks from input spam.")]
        public RangeNode<int> ActionCooldownMs { get; set; } = new RangeNode<int>(100, 25, 300);

        [Menu("Extra Latency (ms)", "Extra time added to server-response timeouts (portal spawns, click verification, damage confirmation, phase timeouts). 0 = auto-detect from game's ServerData.Latency. Set manually to override.")]
        public RangeNode<int> ExtraLatencyMs { get; set; } = new RangeNode<int>(0, 0, 5000);

        [Menu("Max Click Attempts", "Maximum click retry attempts for entity interactions, atlas nodes, altars, etc. Higher values help on laggy connections.")]
        public RangeNode<int> MaxClickAttempts { get; set; } = new RangeNode<int>(5, 1, 20);

        [Menu("Background Mode", "Experimental: send keyboard/mouse via Win32 PostMessage when unfocused. PoE 3.30 reads OS GetCursorPos/GetAsyncKeyState for 3D aiming and channeling (Cyclone), so keep OFF (focused PoE or VM) for reliable map farming.")]
        public ToggleNode BackgroundMode { get; set; } = new ToggleNode(false);

        [Menu("No Physical Mouse Navigation", "Send navigation, steering, dashes, and entity aiming via Win32 PostMessage(WM_MOUSEMOVE) without moving the physical OS cursor. Keep cursor off the PoE window while browsing, or toggle OFF if PoE ignores virtual aiming.")]
        public ToggleNode NoPhysicalMouseNavigation { get; set; } = new ToggleNode(true);

        [Menu("Yield Mouse To User", "Pause bot cursor and movement for a short moment whenever you physically move the mouse, so the bot never fights your hand.")]
        public ToggleNode YieldMouseToUser { get; set; } = new ToggleNode(true);

        [Menu("Mouse Yield Seconds", "Seconds to wait after your hand stops moving the mouse before the bot resumes.")]
        public RangeNode<float> UserMouseYieldSeconds { get; set; } = new RangeNode<float>(2.5f, 0.5f, 10f);

        [Menu("Smooth Mouse Movement", "Visibly glide the mouse cursor along curved human-like paths for stash tabs, item transfers, loot pickup, map upgrades, mechanics, and walking.")]
        public ToggleNode SmoothMouseMovement { get; set; } = new ToggleNode(true);

        [Menu("Mouse Move Speed", "Cursor glide speed multiplier (1.0 = natural smooth 65-240ms, lower = slower, higher = faster).")]
        public RangeNode<float> MouseMoveSpeed { get; set; } = new RangeNode<float>(1.0f, 0.4f, 2.5f);

        [Menu("Web UI Enabled", "Enable embedded web dashboard.")]
        public ToggleNode WebUiEnabled { get; set; } = new ToggleNode(true);

        [Menu("Web UI Port", "Port for the web dashboard (requires restart to change).")]
        public RangeNode<int> WebUiPort { get; set; } = new RangeNode<int>(9876, 1024, 65535);

        [Menu("Web UI Network Access", "Allow access from other devices on the network (requires admin or URL reservation).")]
        public ToggleNode WebUiNetworkAccess { get; set; } = new ToggleNode(false);

        [Menu("Auto Level Gems", "Automatically level up skill gems when the level-up panel appears.")]
        public ToggleNode AutoLevelGems { get; set; } = new ToggleNode(true);

        [Menu("Auto Apply Incubators", "Apply incubators from stash to equipment during stash phase (disabled by default to protect equipped gear).")]
        public ToggleNode AutoApplyIncubators { get; set; } = new ToggleNode(false);

        [Menu("Auto Relog On Disconnect", "Automatically click LOG IN -> PLAY if disconnected to login/character screen, and send /hideout from town.")]
        public ToggleNode AutoRelogOnDisconnect { get; set; } = new ToggleNode(true);

        [Menu("Debug Incubator Overlay", "Show equipment slot indices and stash item rects when inventory/stash is open.")]
        public ToggleNode DebugIncubatorOverlay { get; set; } = new ToggleNode(false);

        [Menu("Debug Perf Overlay", "Show per-section tick timings (avg/max ms) and loot/interaction/explore failure tallies during wave farming.")]
        public ToggleNode DebugPerfOverlay { get; set; } = new ToggleNode(false);

        [Menu("Interact Radius", "Grid distance at which the bot can click entities, items, stash, map device, etc.")]
        public RangeNode<int> InteractRadius { get; set; } = new RangeNode<int>(20, 10, 80);

        [Menu("Area Settle Time (s)", "Seconds to wait after zone transitions (entering maps, returning to hideout) before acting. Allows entities and game state to stabilize.")]
        public RangeNode<float> AreaSettleSeconds { get; set; } = new RangeNode<float>(3f, 0.3f, 10f);

        // --- Build (player setup: movement, skills, combat, flasks) ---

        public BuildSettings Build { get; set; } = new BuildSettings();

        // --- Loot ---

        public LootSettings Loot { get; set; } = new LootSettings();

        // --- Threat / Dodge ---

        public ThreatSettings Threat { get; set; } = new ThreatSettings();

        // --- In-map Mechanics ---

        public MechanicsSettings Mechanics { get; set; } = new MechanicsSettings();

        // --- Farming Mode ---

        public FarmingSettings Farming { get; set; } = new FarmingSettings();

        // --- Boss Mode ---

        public BossSettings Boss { get; set; } = new BossSettings();

        // --- Run (shared across all modes that run+exit a zone) ---

        public RunSettings Run { get; set; } = new RunSettings();

        // --- Stash (shared across all modes) ---

        public StashSettings Stash { get; set; } = new StashSettings();

        // --- Map Rolling (shared by anything that withdraws + rolls maps) ---

        public MapRollingSettings MapRolling { get; set; } = new MapRollingSettings();

        // --- Atlas Progression (automatic Atlas bonus completion for passive points) ---

        public AtlasProgressionSettings AtlasProgression { get; set; } = new AtlasProgressionSettings();

        // --- Map Device (shared slot config for atlas inserts) ---

        public MapDeviceSettings MapDevice { get; set; } = new MapDeviceSettings();

        // --- Faustus Currency Exchange ---

        public FaustusSettings Faustus { get; set; } = new FaustusSettings();

        // --- Notifications (Discord webhook) ---

        public NotificationSettings Notifications { get; set; } = new NotificationSettings();

        // =====================================================================
        // Submenu classes
        // =====================================================================

        [Submenu(CollapsedByDefault = false)]
        public class BuildSettings
        {
            // ── Movement ──

            [Menu("Blink Range", "Max grid distance for gap-jumping with movement skills. Gaps wider than this won't be attempted.")]
            public RangeNode<int> BlinkRange { get; set; } = new RangeNode<int>(40, 5, 50);

            [Menu("Dash Min Distance", "Min straight-line grid distance ahead before using dash for speed. Too low and dash animation lock is slower than walking. 0 = disable dash-for-speed.")]
            public RangeNode<int> DashMinDistance { get; set; } = new RangeNode<int>(60, 0, 200);

            [Menu("Path Merge Threshold", "Merge consecutive walk waypoints closer than this (grid units). Reduces micro-stutter on stairs/gradients. 0 = disabled. Higher = smoother but may clip tight corners.")]
            public RangeNode<int> PathMergeThreshold { get; set; } = new RangeNode<int>(8, 0, 20);

            // ── Skill Slots ──
            // Configure each skill on your bar: what key it's bound to, what role it plays,
            // and its priority (higher = checked first during combat).
            // One slot should be PrimaryMovement (your Move Only key).
            // Movement skills (dash/blink) use the MovementSkill role.

            public SkillSlotConfig Skill1 { get; set; } = new SkillSlotConfig(Keys.T, SkillRole.PrimaryMovement);
            public SkillSlotConfig Skill2 { get; set; } = new SkillSlotConfig(Keys.Q);
            public SkillSlotConfig Skill3 { get; set; } = new SkillSlotConfig(Keys.W);
            public SkillSlotConfig Skill4 { get; set; } = new SkillSlotConfig(Keys.E);
            public SkillSlotConfig Skill5 { get; set; } = new SkillSlotConfig(Keys.R);
            public SkillSlotConfig Skill6 { get; set; } = new SkillSlotConfig(Keys.None);
            public SkillSlotConfig Skill7 { get; set; } = new SkillSlotConfig(Keys.None);
            public SkillSlotConfig Skill8 { get; set; } = new SkillSlotConfig(Keys.None);

            /// <summary>All configured skill slots.</summary>
            [IgnoreMenu]
            [Newtonsoft.Json.JsonIgnore]
            public IEnumerable<SkillSlotConfig> AllSkillSlots => new[] { Skill1, Skill2, Skill3, Skill4, Skill5, Skill6, Skill7, Skill8 };

            /// <summary>Find the first skill slot with PrimaryMovement role, or null.</summary>
            public SkillSlotConfig? GetPrimaryMovement()
            {
                foreach (var slot in AllSkillSlots)
                {
                    if (slot.Key.Value.Key != Keys.None && slot.Role.Value == SkillRole.PrimaryMovement.ToString())
                        return slot;
                }
                return null;
            }

            /// <summary>Find all movement skills (dash/blink), ordered by priority.</summary>
            public List<SkillSlotConfig> GetMovementSkills()
            {
                var result = new List<SkillSlotConfig>();
                foreach (var slot in AllSkillSlots)
                {
                    if (slot.Key.Value.Key != Keys.None && slot.Role.Value == SkillRole.MovementSkill.ToString())
                        result.Add(slot);
                }
                result.Sort((a, b) => b.Priority.Value.CompareTo(a.Priority.Value));
                return result;
            }

            // ── Combat Behavior ──

            [Menu("Blacklisted Enemies", "Comma-separated enemy render names to ignore globally. These monsters are excluded from all combat and seek-and-destroy logic.")]
            public TextNode BlacklistedEnemies { get; set; } = new TextNode("");

            [Menu("Default Positioning", "How to position relative to monsters. Modes can override.")]
            public ListNode DefaultPositioning { get; set; } = new ListNode();

            [Menu("Fight Range", "Preferred grid distance to fight monsters from. Melee/Ranged positioning target. Aggressive ignores this.")]
            public RangeNode<int> FightRange { get; set; } = new RangeNode<int>(40, 5, 80);

            [Menu("Combat Range", "Grid distance threshold for 'in combat'. Monsters within this trigger positioning and skills.")]
            public RangeNode<int> CombatRange { get; set; } = new RangeNode<int>(80, 20, 200);

            // ── Guard / Defensive Thresholds ──

            [Menu("Guard HP Threshold", "Use guard skill when HP drops below this (0-1).")]
            public RangeNode<float> GuardHpThreshold { get; set; } = new RangeNode<float>(0.7f, 0.1f, 1.0f);

            [Menu("Guard ES Threshold", "Use guard skill when ES drops below this (0-1). Only if char has ES.")]
            public RangeNode<float> GuardEsThreshold { get; set; } = new RangeNode<float>(0.5f, 0.1f, 1.0f);

            // ── Vaal ──

            [Menu("Vaal Min Monsters", "Min nearby monsters to use vaal skills.")]
            public RangeNode<int> VaalMinMonsters { get; set; } = new RangeNode<int>(5, 1, 30);

            // ── Summon ──

            [Menu("Summon Expected Count", "Expected deployed count for summon skills. Recast if fewer.")]
            public RangeNode<int> SummonExpectedCount { get; set; } = new RangeNode<int>(1, 1, 20);

            // ── Flasks ──

            [Menu("Flasks Enabled", "Enable automatic flask usage (Life / Mana flasks).")]
            public ToggleNode FlasksEnabled { get; set; } = new ToggleNode(true);

            [Menu("Life Flask Slot (0=none)", "Flask slot for life flask (1-5, 0 to disable).")]
            public RangeNode<int> LifeFlaskSlot { get; set; } = new RangeNode<int>(1, 0, 5);

            [Menu("Life Flask HP Threshold", "Use life flask when HP drops below this (0-1).")]
            public RangeNode<float> LifeFlaskHpThreshold { get; set; } = new RangeNode<float>(0.8f, 0.1f, 0.95f);

            [Menu("Life Flask Emergency HP", "Press life flask faster when HP drops below this (0-1).")]
            public RangeNode<float> LifeFlaskEmergencyHpThreshold { get; set; } = new RangeNode<float>(0.45f, 0.1f, 0.85f);

            [Menu("Life Flask Cooldown (ms)", "Normal delay between life flask presses (ms).")]
            public RangeNode<int> LifeFlaskCooldownMs { get; set; } = new RangeNode<int>(850, 150, 3000);

            [Menu("Life Flask Emergency CD (ms)", "Fast delay between life flask presses at emergency HP (ms).")]
            public RangeNode<int> LifeFlaskEmergencyCooldownMs { get; set; } = new RangeNode<int>(350, 100, 1500);

            [Menu("Life Flask on Ground Degen", "Press life flask proactively when standing in Burning/Caustic/Desecrated Ground (<92% HP).")]
            public ToggleNode LifeFlaskOnGroundDegen { get; set; } = new ToggleNode(true);

            [Menu("Life Flask on Bleed / CB", "Press life flask immediately on Bleeding / Corrupted Blood (<95% HP).")]
            public ToggleNode LifeFlaskOnBleed { get; set; } = new ToggleNode(true);

            [Menu("Mana Flask Slot (0=none)", "Flask slot for mana flask (1-5, 0 to disable).")]
            public RangeNode<int> ManaFlaskSlot { get; set; } = new RangeNode<int>(0, 0, 5);

            [Menu("Mana Flask Threshold", "Use mana flask when mana below this (0-1).")]
            public RangeNode<float> ManaFlaskManaThreshold { get; set; } = new RangeNode<float>(0.3f, 0.1f, 0.9f);

            [Menu("Auto-Use Utility Flasks", "Off by default when utility flasks are automated in-game via Instilling Orbs.")]
            public ToggleNode AutoUseUtilityFlasks { get; set; } = new ToggleNode(false);

            [Menu("Utility Flask Interval (ms)", "How often to press utility flasks during combat (if Auto-Use Utility Flasks is enabled).")]
            public RangeNode<int> UtilityFlaskIntervalMs { get; set; } = new RangeNode<int>(5000, 1000, 30000);

            public BuildSettings()
            {
                DefaultPositioning.SetListValues(Enum.GetNames<CombatPositioning>().ToList());
                DefaultPositioning.Value = CombatPositioning.Aggressive.ToString();
            }
        }

        [Submenu(CollapsedByDefault = true)]
        public class SkillSlotConfig
        {
            public SkillSlotConfig() : this(Keys.None) { }

            public SkillSlotConfig(Keys defaultKey, SkillRole defaultRole = SkillRole.Disabled)
            {
                Key = new HotkeyNodeV2(defaultKey);
                Role.SetListValues(Enum.GetNames<SkillRole>().ToList());
                Role.Value = defaultRole.ToString();
                TargetFilter.SetListValues(Enum.GetNames<SkillTargetFilter>().ToList());
                TargetFilter.Value = SkillTargetFilter.Any.ToString();
            }

            [Menu("Key", "Keyboard key bound to this skill slot in-game.")]
            public HotkeyNodeV2 Key { get; set; } = new HotkeyNodeV2(Keys.None);

            [Menu("Role", "Where to aim: Enemy (at target), Corpse (at corpse), Self (no cursor). PrimaryMovement/MovementSkill for navigation.")]
            public ListNode Role { get; set; } = new ListNode();

            [Menu("Priority", "Execution priority (higher = checked first). 10=highest.")]
            public RangeNode<int> Priority { get; set; } = new RangeNode<int>(5, 0, 10);

            [Menu("Can Cross Terrain", "MovementSkill only: can this skill blink/jump across gaps?")]
            public ToggleNode CanCrossTerrain { get; set; } = new ToggleNode(false);

            // ── Skill Conditions ──
            // All "when to fire" logic is configured here. The Role only controls cursor targeting.

            [Menu("Target Filter", "Restrict skill to certain monster rarities.")]
            public ListNode TargetFilter { get; set; } = new ListNode();

            [Menu("Min Nearby Enemies", "Only use when at least this many enemies are within engage radius. 0=disabled.")]
            public RangeNode<int> MinNearbyEnemies { get; set; } = new RangeNode<int>(0, 0, 30);

            [Menu("Max Target Range", "Only use when target is within this grid distance. 0=disabled (use engage radius).")]
            public RangeNode<int> MaxTargetRange { get; set; } = new RangeNode<int>(0, 0, 200);

            [Menu("Only When Buff Missing", "Skip if buff/debuff is already active — checks player buffs (Self) or target debuffs (Enemy).")]
            public ToggleNode OnlyWhenBuffMissing { get; set; } = new ToggleNode(false);

            [Menu("Only On Low Life", "Only use when HP is below guard threshold.")]
            public ToggleNode OnlyOnLowLife { get; set; } = new ToggleNode(false);

            [Menu("Summon Recast", "Recast when deployed count below Summon Expected Count. For summon/minion skills.")]
            public ToggleNode SummonRecast { get; set; } = new ToggleNode(false);

            [Menu("Min Cast Interval (ms)", "Minimum time between casts of this skill in milliseconds. 0=no limit. Prevents debuffs from overriding primary attacks.")]
            public RangeNode<int> MinCastIntervalMs { get; set; } = new RangeNode<int>(0, 0, 10000);

            [Menu("Require Targetable", "Only cast when the target is targetable (not invulnerable/phasing). Useful for debuffs, totems, or skills you don't want wasted on immune targets.")]
            public ToggleNode RequireTargetable { get; set; } = new ToggleNode(false);

            [Menu("Channel Skill", "Hold key down instead of press-release. For channeling skills (Cyclone, Flameblast, Scorching Ray, etc.). Key releases automatically when conditions no longer met.")]
            public ToggleNode IsChannel { get; set; } = new ToggleNode(false);

            [Menu("Buff/Debuff Name", "Name to match in buff list (substring, case-insensitive). Used with OnlyWhenBuffMissing to check player buffs or target debuffs. Use Scan to discover.")]
            public TextNode BuffDebuffName { get; set; } = new TextNode("");
        }

        [Submenu(CollapsedByDefault = true)]
        public class LootSettings
        {
            public LootSettings()
            {
                LootClickMode.SetListValues(new List<string>
                {
                    "Auto (No Mouse Steal)",
                    "PostMessage Only",
                    "Instant Restore",
                    "Smooth Cursor",
                });
                LootClickMode.Value = "Auto (No Mouse Steal)";
            }

            [Menu("Loot Click Mode", "How ground loot labels are clicked. Auto tries zero-cursor PostMessage first and falls back to 25ms Instant Save/Restore without stealing your mouse.")]
            public ListNode LootClickMode { get; set; } = new ListNode() { Value = "Auto (No Mouse Steal)" };

            [Menu("Skip Low-Value Uniques", "Skip unique items below the minimum value threshold.")]
            public ToggleNode SkipLowValueUniques { get; set; } = new ToggleNode(true);

            [Menu("Min Unique Chaos Value", "Minimum chaos value for a unique to be picked up (used when Min Unique Divine Value is 0).")]
            public RangeNode<int> MinUniqueChaosValue { get; set; } = new RangeNode<int>(10, 1, 5000);

            [Menu("Min Unique Divine Value (0=use Chaos)", "Minimum Divine Orb value for a unique to be picked up (multiplied by live poe.ninja Divine price).")]
            public RangeNode<int> MinUniqueDivineValue { get; set; } = new RangeNode<int>(5, 0, 50);

            [Menu("Skip Unpriced (0c) Junk Uniques", "Skip 0c/unpriced unique gear bases while still keeping MustLootUniques and T0 bases (Heavy/Leather Belt, Amethyst Flask, Jewels).")]
            public ToggleNode SkipUnpricedUniques { get; set; } = new ToggleNode(true);

            [Menu("Min Chaos Per Slot (0=off)", "Minimum chaos value per inventory slot. 0 to disable.")]
            public RangeNode<int> MinChaosPerSlot { get; set; } = new RangeNode<int>(0, 0, 10);

            [Menu("Ignore Quest Items", "Skip quest items (heist contracts, etc.) during loot pickup.")]
            public ToggleNode IgnoreQuestItems { get; set; } = new ToggleNode(true);

            // --- Cluster Jewel Filtering ---

            [Menu("Filter Cluster Jewels", "Enable ilvl / base / value filtering for non-unique cluster jewels.")]
            public ToggleNode FilterClusterJewels { get; set; } = new ToggleNode(false);

            [Menu("Min Cluster Jewel Chaos Value", "Skip non-unique cluster jewels below this chaos value (when not matched by whitelist). 0 = rely on ilvl + whitelist.")]
            public RangeNode<int> MinClusterJewelChaosValue { get; set; } = new RangeNode<int>(0, 0, 500);

            [Menu("Min Cluster Jewel Item Level", "Minimum ilvl for non-unique cluster jewels (default 84 skips ilvl 83 trash in T16 maps unless high poe.ninja value). 0 = disabled.")]
            public RangeNode<int> MinClusterJewelItemLevel { get; set; } = new RangeNode<int>(84, 0, 86);

            [Menu("Cluster Jewel Whitelist", "Comma-separated valuable bases/passives for ilvl >= MinClusterJewelItemLevel (e.g. 'Large:8,Large:12,Medium:4,Medium:5,Small:3:Reservation,Chaos Damage,Damage over Time,Aura'). Empty = allow any ilvl 84+ above chaos floor.")]
            public TextNode ClusterJewelWhitelist { get; set; } = new TextNode("Large:8,Large:12,Medium:4,Medium:5,Small:2:Reservation,Small:3:Reservation,Chaos Damage,Damage over Time,Non-Curse Auras,Minion Damage,Flask,Curse,Projectile,Bow,Claw,Spell Damage,Attack Damage");

            // --- Skill Gem Filtering ---

            [Menu("Filter Skill Gems", "Enable value-based filtering for skill gems on the ground.")]
            public ToggleNode FilterSkillGems { get; set; } = new ToggleNode(false);

            [Menu("Min Gem Chaos Value", "Skip skill gems below this chaos value.")]
            public RangeNode<int> MinGemChaosValue { get; set; } = new RangeNode<int>(5, 1, 500);

            [Menu("Always Loot 20% Quality Gems", "Always pick up skill gems with 20% quality regardless of value.")]
            public ToggleNode AlwaysLoot20QualityGems { get; set; } = new ToggleNode(true);

            // --- Synthesised Item Filtering ---

            [Menu("Filter Synthesised Items", "When enabled, only pick up synthesised items whose implicits match the whitelist.")]
            public ToggleNode FilterSynthesisedItems { get; set; } = new ToggleNode(false);

            [Menu("Synthesised Implicit Whitelist", "Comma-separated implicit mod substrings to keep. Case-insensitive. Items matching ANY entry are looted.")]
            public TextNode SynthesisedWhitelist { get; set; } = new TextNode("Onslaught,Explode,extra curse,Tailwind,Elusive,base Critical,maximum Power Charge,maximum Frenzy Charge,maximum Endurance Charge,Cooldown Recovery,additional Arrow,additional Projectile");

            // --- Must-Loot Uniques ---

            [Menu("Must-Loot Uniques", "Comma-separated unique item names to always pick up regardless of value filtering. Use the web UI to search and add from poe.ninja data.")]
            public TextNode MustLootUniques { get; set; } = new TextNode("");

            // --- Label Toggle Unstick ---

            [Menu("Label Toggle Unstick", "Press Z to cycle loot labels off/on when items exist but labels are stacked off-screen. Allows re-looting after explosions.")]
            public ToggleNode LabelToggleUnstick { get; set; } = new ToggleNode(true);

            [Menu("Label Toggle Cooldown (s)", "Minimum seconds between label toggle attempts.")]
            public RangeNode<float> LabelToggleCooldownSeconds { get; set; } = new RangeNode<float>(5f, 2f, 30f);

            // --- Misc ---

            [Menu("Stash Cooldown (ms)", "Delay between each Ctrl+click when stashing items.")]
            public RangeNode<int> StashItemCooldownMs { get; set; } = new RangeNode<int>(450, 60, 1000);
        }

        [Submenu(CollapsedByDefault = true)]
        public class FarmingSettings
        {
            public FarmingSettings()
            {
                FarmStrategy.SetListValues(new List<string> { "Stacked Deck", "Alch & Go", "Atlas Progression" });
                FarmStrategy.Value = "Stacked Deck";

                MapName.SetListValues(new List<string> { "" });
                MapName.Value = "";

                var witnessOptions = new List<string> { "None", "Searing Exarch", "Eater of Worlds", "Maven" };
                WitnessType.SetListValues(witnessOptions);
                WitnessType.Value = "None";
            }

            [Menu("Farm Strategy", "Which farming strategy to use.")]
            public ListNode FarmStrategy { get; set; } = new ListNode();

            [Menu("Map Name", "Which map to farm.")]
            public ListNode MapName { get; set; } = new ListNode();

            [Menu("Min Pack Density", "Weighted monster density to interrupt exploration. Rares count as 5, Uniques as 8. Set to 0 to never detour for packs. Lower = more aggressive engagement (good for RF/melee).")]
            public RangeNode<int> MinPackDensity { get; set; } = new RangeNode<int>(5, 0, 30);

            [Menu("Detour For Rares", "Always detour to fight rare/unique monsters within range, even if pack density is below threshold.")]
            public ToggleNode DetourForRares { get; set; } = new ToggleNode(true);

            [Menu("Max Detour Distance", "Max grid distance to chase a rare/unique from current path.")]
            public RangeNode<int> MaxDetourDistance { get; set; } = new RangeNode<int>(60, 10, 150);

            [Menu("Min Coverage", "Minimum map exploration % before clearing is considered done. Higher = more thorough clear.")]
            public RangeNode<float> MinCoverage { get; set; } = new RangeNode<float>(0.85f, 0f, 1f);

            [Menu("Prioritize Boss Completion", "Focus navigation on finding the Boss Arena / map boss, guarantee the boss kill (Map Complete), and exit once boss loot is collected instead of clearing 100% of trash.")]
            public ToggleNode PrioritizeBossCompletion { get; set; } = new ToggleNode(false);

            // ── Atlas setup (pre-populated by strategy defaults, user can override) ──

            [Menu("Witness Type", "Which endgame witness to use. Strategies pre-populate this but you can override.")]
            public ListNode WitnessType { get; set; } = new ListNode();

            [Menu("Atlas Tree Preset", "Which atlas passive tree preset to use (1-3). 0 = don't switch.")]
            public RangeNode<int> AtlasTreePreset { get; set; } = new RangeNode<int>(0, 0, 3);

            // ── Per-strategy settings ──

            public StackedDeckStrategySettings StackedDeck { get; set; } = new StackedDeckStrategySettings();
        }

        [Submenu(CollapsedByDefault = false)]
        public class StackedDeckStrategySettings
        {
            public StackedDeckStrategySettings()
            {
                PreferredWish.SetListValues(new List<string> { "Any", "Coin of Power", "Coin of Skill", "Coin of Knowledge" });
                PreferredWish.Value = "Coin of Power";
            }

            // ── Ritual reward shop ──

            [Menu("Always Buy Value (chaos)", "Items worth at least this much are bought immediately if affordable, regardless of reroll strategy. 0 = disabled.")]
            public RangeNode<int> AlwaysBuyValue { get; set; } = new RangeNode<int>(100, 0, 1000);

            [Menu("Min Buy Value (chaos)", "Minimum chaos value to consider buying. On final shop (no rerolls left), buy all items above this, best chaos/tribute ratio first.")]
            public RangeNode<int> MinBuyValue { get; set; } = new RangeNode<int>(3, 0, 100);

            [Menu("Reroll Buy Threshold (chaos)", "Total shop value must exceed this to buy instead of rerolling. Below this, save tribute for reroll if available.")]
            public RangeNode<int> RerollBuyThreshold { get; set; } = new RangeNode<int>(50, 0, 500);

            [Menu("Tribute Reserve", "Don't buy items if it would bring tribute below this amount and rerolls are still available. Saves tribute for potentially better rerolls.")]
            public RangeNode<int> TributeReserve { get; set; } = new RangeNode<int>(3000, 0, 10000);

            // ── Wishes ──

            [Menu("Preferred Wish Coin", "Coin type preference for tiebreaking wish selection. Best wish is always picked by value; this breaks ties.")]
            public ListNode PreferredWish { get; set; } = new ListNode();
        }

        [Submenu(CollapsedByDefault = true)]
        public class BossSettings
        {
            [Menu("Boss Type", "Which boss encounter to farm.")]
            public ListNode BossType { get; set; } = new ListNode();

            [Menu("Fragment Stock", "Keep this many fragments in inventory. Withdraws from resource tab to maintain stock.")]
            public RangeNode<int> FragmentStock { get; set; } = new RangeNode<int>(20, 1, 60);

            [Menu("Key Drop Value (chaos)", "Assumed chaos value per key drop for profit tracking. Set to the average unidentified value of the target item.")]
            public RangeNode<int> KeyDropChaosValue { get; set; } = new RangeNode<int>(15, 0, 500);

            [Menu("Fear DPS Position", "Grid position to stand at during Incarnation of Fear pre-lay phase. Format: X,Y. Use 'Set Current Pos' button to capture. Empty = default (206,320).")]
            public TextNode FearDpsPosition { get; set; } = new TextNode();
        }

        [Submenu(CollapsedByDefault = true)]
        public class MechanicsSettings
        {
            [Menu("Post-Mechanic Settle (s)", "Seconds to wait after a mechanic completes before moving on. Allows loot to drop and be picked up.")]
            public RangeNode<float> PostMechanicSettleSeconds { get; set; } = new RangeNode<float>(5f, 0f, 30f);

            public UltimatumMechanicSettings Ultimatum { get; set; } = new UltimatumMechanicSettings();
            public HarvestMechanicSettings Harvest { get; set; } = new HarvestMechanicSettings();
            public WishesMechanicSettings Wishes { get; set; } = new WishesMechanicSettings();
            public DeliriumMechanicSettings Delirium { get; set; } = new DeliriumMechanicSettings();
            public AbyssMechanicSettings Abyss { get; set; } = new AbyssMechanicSettings();
            public EssenceMechanicSettings Essence { get; set; } = new EssenceMechanicSettings();
            public LegionMechanicSettings Legion { get; set; } = new LegionMechanicSettings();
            public RitualMechanicSettings Ritual { get; set; } = new RitualMechanicSettings();
            public AuguryMechanicSettings Augury { get; set; } = new AuguryMechanicSettings();
            public EldritchAltarSettings EldritchAltar { get; set; } = new EldritchAltarSettings();
            public InteractableSettings Interactables { get; set; } = new InteractableSettings();
        }

        [Submenu(CollapsedByDefault = false)]
        public class InteractableSettings
        {
            private static ListNode MakeInteractableMode(string defaultValue = "Optional")
            {
                var node = new ListNode();
                node.SetListValues(new List<string> { "Ignore", "Optional", "Required" });
                node.Value = defaultValue;
                return node;
            }

            [Menu("Shrines", "Ignore=skip, Optional=click when passing, Required=route toward.")]
            public ListNode Shrines { get; set; } = MakeInteractableMode();

            [Menu("Strongboxes", "Ignore=skip, Optional=click when passing, Required=route toward.")]
            public ListNode Strongboxes { get; set; } = MakeInteractableMode();

            [Menu("Djinn Caches", "Ignore=skip, Optional=click when passing, Required=route toward.")]
            public ListNode DjinnCaches { get; set; } = MakeInteractableMode();

            [Menu("Heist Caches", "Ignore=skip, Optional=click when passing, Required=route toward.")]
            public ListNode HeistCaches { get; set; } = MakeInteractableMode();

            [Menu("Crafting Recipes", "Ignore=skip, Optional=click when passing, Required=route toward.")]
            public ListNode CraftingRecipes { get; set; } = MakeInteractableMode();

            [Menu("Memory Tears", "Ignore=skip, Optional=click when passing, Required=route toward. Loot drops ~3s after clicking.")]
            public ListNode MemoryTears { get; set; } = MakeInteractableMode();

            /// <summary>Check if a setting is not Ignore (i.e., Optional or Required).</summary>
            public bool IsEnabled(ListNode setting) => setting.Value != "Ignore";

            /// <summary>Check if a setting is Required (actively route toward).</summary>
            public bool IsRequired(ListNode setting) => setting.Value == "Required";
        }

        [Submenu(CollapsedByDefault = false)]
        public class DeliriumMechanicSettings
        {
            public DeliriumMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Skip.ToString();
            }

            [Menu("Mode", "Skip=ignore, Optional=trigger if seen, Required=walk through Mirror & click >> after boss.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Pause After Mirror (s)", "Micro-pause after walking through Mirror so the Delirium fog wave expands forward.")]
            public RangeNode<float> PauseAfterMirrorSeconds { get; set; } = new RangeNode<float>(0.75f, 0.2f, 2.0f);

            [Menu("End Delirium After Boss (>>)", "CRITICAL: click >> (End Delirium Encounter) after killing the map boss and wait for the reward loot explosion before opening portal.")]
            public ToggleNode EndDeliriumAfterBoss { get; set; } = new ToggleNode(true);

            [Menu("Post-End Loot Min Wait (s)", "Minimum seconds to wait after Delirium fog ends before advancing from explosion wait to Z-reset & sweep (default 5.0s).")]
            public RangeNode<float> PostEndLootWaitSeconds { get; set; } = new RangeNode<float>(5.0f, 2.0f, 8.0f);

            [Menu("Post-End Loot Max Wait (s)", "Maximum seconds to wait for dynamic Delirium reward drops before moving to Z-reset & final sweep (default 8.0s).")]
            public RangeNode<float> PostEndLootMaxWaitSeconds { get; set; } = new RangeNode<float>(8.0f, 5.0f, 12.0f);

            [Menu("Post-End Loot Quiet Window (s)", "Seconds of zero newly spawned ground item labels required (after Min Wait) before finishing explosion wait (default 1.75s).")]
            public RangeNode<float> PostEndLootQuietSeconds { get; set; } = new RangeNode<float>(1.75f, 1.0f, 3.5f);

            [Menu("Forward-Only In Fog", "Disable backtracking for distant stray mobs while Delirium fog is active (linear maps like Tropical Island).")]
            public ToggleNode DisableBacktrackingInFog { get; set; } = new ToggleNode(true);
        }

        [Submenu(CollapsedByDefault = false)]
        public class AbyssMechanicSettings
        {
            public AbyssMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Skip.ToString();
            }

            [Menu("Mode", "Skip=ignore, Optional=follow Abyss cracks if forward, Required=seek & clear.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Max Backtrack Distance", "Abandon Abyss immediately if the crack turns backward further than this grid distance from forward progress (protects Delirium fog).")]
            public RangeNode<float> MaxBacktrackDistance { get; set; } = new RangeNode<float>(90f, 30f, 250f);

            [Menu("Max Encounter Seconds", "Hard timeout per Abyss crack so Delirium fog never drops.")]
            public RangeNode<float> MaxEncounterSeconds { get; set; } = new RangeNode<float>(24f, 8f, 60f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class HarvestMechanicSettings
        {
            public HarvestMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Optional.ToString();

                RollMethod.SetListValues(new List<string> { "Chaos Orb", "Scour + Alch" });
                RollMethod.Value = "Chaos Orb";
            }

            [Menu("Mode", "Skip=ignore, Optional=do if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map after this mechanic completes. Used for mechanic-targeted farming.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            [Menu("Open Sacred Specimen (Boss)", "Activate Sacred Specimen chests to fight the Harvest boss (cannot be crafted).")]
            public ToggleNode EnableSacredSpecimen { get; set; } = new ToggleNode(true);

            [Menu("Allow Wild (Purple)", "Process Wild Sacred Flora chests.")]
            public ToggleNode AllowWild { get; set; } = new ToggleNode(true);

            [Menu("Allow Vivid (Yellow)", "Process Vivid Sacred Flora chests.")]
            public ToggleNode AllowVivid { get; set; } = new ToggleNode(true);

            [Menu("Allow Primal (Blue)", "Process Primal Sacred Flora chests.")]
            public ToggleNode AllowPrimal { get; set; } = new ToggleNode(true);

            [Menu("Craft Sacred Flora", "Identify, upgrade to Rare, and roll Sacred Flora before activating.")]
            public ToggleNode CraftSacredFlora { get; set; } = new ToggleNode(true);

            [Menu("Rare Roll Method", "Currency used to reroll Rare Sacred Flora when no target mod is present.")]
            public ListNode RollMethod { get; set; } = new ListNode();

            [Menu("Max Roll Attempts", "Maximum rerolls on Rare Sacred Flora (0 = only identify & upgrade to Rare).")]
            public RangeNode<int> MaxRollAttempts { get; set; } = new RangeNode<int>(3, 0, 20);

            [Menu("Open If Roll Limit Reached", "Still activate Sacred Flora if no target mod hit within Max Roll Attempts.")]
            public ToggleNode OpenIfRollLimitReached { get; set; } = new ToggleNode(true);

            [Menu("Inventory Fallback", "Fallback to opening inventory to apply orbs if quick-use icon is not found under the label.")]
            public ToggleNode UseInventoryFallback { get; set; } = new ToggleNode(true);

            [Menu("Target: of Prophecy", "Rare-only: Tier 3 Sacred Fauna drop additional Stacked Decks.")]
            public ToggleNode ModProphecy { get; set; } = new ToggleNode(true);

            [Menu("Target: of Threading", "Rare-only: Tier 3 Sacred Fauna drop additional Threads.")]
            public ToggleNode ModThreading { get; set; } = new ToggleNode(true);

            [Menu("Target: of Prosperity", "Rare-only: Tier 3 Sacred Fauna drop additional Currency Items.")]
            public ToggleNode ModProsperity { get; set; } = new ToggleNode(true);

            [Menu("Target: of Duplication", "Rare-only: Items dropped by Sacred Fauna are Duplicated.")]
            public ToggleNode ModDuplication { get; set; } = new ToggleNode(true);

            [Menu("Target: Additional Unique", "Rare-only: Sacred Fauna drop an additional Unique Item.")]
            public ToggleNode ModUniqueItem { get; set; } = new ToggleNode(true);

            [Menu("Target: of Abundance", "Increased Quantity of Lifeforce.")]
            public ToggleNode ModAbundance { get; set; } = new ToggleNode(true);

            [Menu("Target: Flourishing", "Additional Rare Tier 3 Sacred Fauna.")]
            public ToggleNode ModFlourishing { get; set; } = new ToggleNode(true);

            [Menu("Target: of Wisps", "Additional Wildwood Wisps.")]
            public ToggleNode ModWisps { get; set; } = new ToggleNode(false);

            [Menu("Extra Target Mods", "Comma-separated extra mod names or descriptions to accept (case-insensitive).")]
            public TextNode CustomTargetMods { get; set; } = new TextNode("");

            [Menu("Auto-Withdraw Orbs", "Keep Wisdom, Scouring, Alchemy, and Chaos Orbs in inventory when Harvest crafting is enabled.")]
            public ToggleNode AutoWithdrawCurrency { get; set; } = new ToggleNode(true);

            [Menu("Wisdom Stock", "Target Scroll of Wisdom count to keep in inventory.")]
            public RangeNode<int> WisdomStock { get; set; } = new RangeNode<int>(40, 0, 80);

            [Menu("Scouring Stock", "Target Orb of Scouring count to keep in inventory.")]
            public RangeNode<int> ScouringStock { get; set; } = new RangeNode<int>(30, 0, 60);

            [Menu("Alchemy Stock", "Target Orb of Alchemy count to keep in inventory.")]
            public RangeNode<int> AlchemyStock { get; set; } = new RangeNode<int>(20, 0, 60);

            [Menu("Chaos Stock", "Target Chaos Orb count to keep in inventory.")]
            public RangeNode<int> ChaosStock { get; set; } = new RangeNode<int>(20, 0, 60);

            [Menu("Loot Sweep Seconds", "How long to loot after Sacred Fauna combat ends.")]
            public RangeNode<float> LootSweepSeconds { get; set; } = new RangeNode<float>(3.5f, 1f, 15f);

            [Menu("Diagnostic Dump (Once)", "Log Metadata, all mods, and Label.Children hierarchy on first Sacred Flora / Specimen.")]
            public ToggleNode LogDiagnosticDumpOnce { get; set; } = new ToggleNode(true);
        }

        [Submenu(CollapsedByDefault = false)]
        public class WishesMechanicSettings
        {
            public WishesMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Optional.ToString();

                PreferredWish.SetListValues(new List<string> { "Any", "Coin of Power", "Coin of Skill", "Coin of Knowledge" });
                PreferredWish.Value = "Any";
            }

            [Menu("Mode", "Skip=ignore, Optional=do if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map after this mechanic completes. Used for mechanic-targeted farming.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            [Menu("Preferred Wish", "Select by reward coin type. Any = pick the first available.")]
            public ListNode PreferredWish { get; set; } = new ListNode();

            [Menu("Loot Sweep Seconds", "How long to loot in the wish zone before returning.")]
            public RangeNode<float> LootSweepSeconds { get; set; } = new RangeNode<float>(5f, 1f, 15f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class EssenceMechanicSettings
        {
            public EssenceMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Optional.ToString();
                MinEssenceTier.SetListValues(new List<string> {
                    "Any", "Whispering", "Muttering", "Weeping", "Wailing",
                    "Screaming", "Shrieking", "Deafening"
                });
                MinEssenceTier.Value = "Any";
            }

            [Menu("Mode", "Skip=ignore, Optional=do if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map after this mechanic completes. Used for mechanic-targeted farming.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            [Menu("Min Essence Tier", "Skip encounters below this tier. 'Any' = always do.")]
            public ListNode MinEssenceTier { get; set; } = new ListNode();

            [Menu("Corrupt Essences", "Use Vaal Orb on encounters with corruption-target essences (Misery/Envy/Dread/Scorn → Insanity/Horror/Delirium/Hysteria).")]
            public ToggleNode CorruptEssences { get; set; } = new ToggleNode(true);

            [Menu("Loot Sweep Seconds", "How long to loot after killing the essence monster.")]
            public RangeNode<float> LootSweepSeconds { get; set; } = new RangeNode<float>(3f, 1f, 10f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class LegionMechanicSettings
        {
            public LegionMechanicSettings()
            {
                Mode.SetListValues(new List<string> { "Skip", "Optional", "Required" });
                Mode.Value = "Optional";
            }

            [Menu("Mode", "Skip=ignore, Optional=do Legion monoliths if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map right after Legion encounter completes.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            [Menu("Stasis Break Duration (s)", "How many seconds to spend breaking frozen Legion monsters before fighting released waves.")]
            public RangeNode<float> StasisDurationSeconds { get; set; } = new RangeNode<float>(15f, 8f, 25f);

            [Menu("Loot Sweep Seconds", "Seconds to sweep rewards (splinters, emblems, currency, maps) after clearing Legion.")]
            public RangeNode<float> LootSweepSeconds { get; set; } = new RangeNode<float>(4f, 1.5f, 12f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class RitualMechanicSettings
        {
            public RitualMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Skip.ToString();
            }

            [Menu("Mode", "BETA — Skip=ignore, Optional=do if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map after this mechanic completes. Used for mechanic-targeted farming.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            [Menu("Loot Sweep Seconds", "How long to loot after each ritual encounter.")]
            public RangeNode<float> LootSweepSeconds { get; set; } = new RangeNode<float>(3f, 1f, 10f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class AuguryMechanicSettings
        {
            public AuguryMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Optional.ToString();
            }

            [Menu("Mode", "Skip=ignore, Optional=do Cauldrons if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map after completing a Cauldron encounter.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            [Menu("Prefer Pairs & Triples", "Prioritize duplicate Fates to unlock 2-copy bonuses and 3-copy x3 merges (PoE 3.30).")]
            public ToggleNode PreferPairsAndTriples { get; set; } = new ToggleNode(true);

            [Menu("Invoke Fates at Boss", "Automatically slot and confirm collected Fates when the boss Invoke Fates panel opens.")]
            public ToggleNode InvokeFatesAtBoss { get; set; } = new ToggleNode(true);

            [Menu("S-Tier Rewards (100)", "Comma-separated chase reward keywords (highest priority, always tripled on boss).")]
            public TextNode RewardTierS { get; set; } = new TextNode("Mirror,Hinekora,Fracturing,Divine Orb,Reflective Mist,Reflecting Mist,Sacred Orb,Annulment Orb,Exalted Orb,Exceptional Support,Exceptional,Awakened,Enlighten Support,Empower Support,Enhance Support,Gem-Modifier");

            [Menu("A-Tier Rewards (75)", "Comma-separated high-profit reward keywords.")]
            public TextNode RewardTierA { get; set; } = new TextNode("Valuable Currency,Opulent,Dreadmaiden,Sacrament,Stacked Deck,Divination Card,Threads of Creation,Thread,Item Rarity,IncreasedRarity,Rarity,Viscera,Scarab,Ordered Fate,Grim Fate,Soul Core");

            [Menu("B-Tier Rewards (42)", "Comma-separated solid mid-tier reward keywords.")]
            public TextNode RewardTierB { get; set; } = new TextNode("Currency,Eldritch,Fragment,Essence,Catalyst,Oil,Fossil,Unique Jewel,Rare Map,Map");

            [Menu("C-Tier Rewards (6)", "Comma-separated low-priority filler reward keywords.")]
            public TextNode RewardTierC { get; set; } = new TextNode("Unique Jewellery,Unique Ring,Unique Amulet,Unique Belt,Unique Armour,Unique Weapon,Unique Flask,Unique,Quality,Gem,Rare,Gold");

            [Menu("Fate Name Bonuses", "Comma-separated FateName:Weight bonuses (e.g. Viscera-spawning Fates in PoE 3.30.0c).")]
            public TextNode FateNameBonuses { get; set; } = new TextNode("Savage:28,Pestilent:28,Sadist:28,Opulent:20,Dreadmaiden:16");

            [Menu("Dangerous Fate Penalties", "Comma-separated FateName:Penalty weights for lethal boss mods (negative numbers).")]
            public TextNode DangerousFatePenalties { get; set; } = new TextNode("Sanguine:-28,Crowkeeper:-26,Houndmaster:-24,Rotted:-16,Black Frost:-14,Stormcaller:-14,Torchbearer:-14,Deathbringer:-14,Conjurer:-12,Alchemist:-10,Doomsayer:-10,Blood Moon:-10,Bloodthirsty:-10,Gravewalker:-10,Avalanche:-8,Butcher:-8,Incandescent:-8,Wildfire:-8,Murderous:-8");
        }

        [Submenu(CollapsedByDefault = false)]
        public class EldritchAltarSettings
        {
            [Menu("Enabled", "Click eldritch altars during mapping when a choice scores above the threshold.")]
            public ToggleNode Enabled { get; set; } = new ToggleNode(true);

            [Menu("Blue Altars (Eater of Worlds)", "Click Eater of Worlds (blue / Tangle) altars.")]
            public ToggleNode BlueAltars { get; set; } = new ToggleNode(true);

            [Menu("Red Altars (Searing Exarch)", "Click Searing Exarch (red / Cleansing Fire) altars.")]
            public ToggleNode RedAltars { get; set; } = new ToggleNode(true);

            [Menu("Min Score Threshold", "Only take an altar if the best choice's net score (positive - negative weights) is at or above this value. Higher = pickier. 0 = take anything not net-negative.")]
            public RangeNode<int> MinScoreThreshold { get; set; } = new RangeNode<int>(0, -500, 500);

            /// <summary>
            /// User overrides for mod weights. Key = NormalizeLetters(mod text), Value = weight.
            /// Positive = reward, negative = danger. Overrides the built-in defaults.
            /// Managed via web UI altar mod editor.
            /// </summary>
            [IgnoreMenu]
            public Dictionary<string, int> ModWeights { get; set; } = new();
        }

        [Submenu(CollapsedByDefault = false)]
        public class UltimatumMechanicSettings
        {
            public UltimatumMechanicSettings()
            {
                Mode.SetListValues(Enum.GetNames<MechanicMode>().ToList());
                Mode.Value = MechanicMode.Optional.ToString();
            }

            [Menu("Mode", "Skip=ignore, Optional=do if found, Required=must complete for map done.")]
            public ListNode Mode { get; set; } = new ListNode();

            [Menu("Exit After", "Exit map after this mechanic completes. Used for mechanic-targeted farming.")]
            public ToggleNode ExitAfter { get; set; } = new ToggleNode(false);

            // ── Encounter types ──

            [Menu("Do Survive", "Complete Survive encounters.")]
            public ToggleNode DoSurvive { get; set; } = new ToggleNode(true);

            [Menu("Do Kill Enemies", "Complete Kill Enemies encounters.")]
            public ToggleNode DoKillEnemies { get; set; } = new ToggleNode(true);

            [Menu("Do Defend Altar", "Complete Defend the Altar encounters.")]
            public ToggleNode DoDefendAltar { get; set; } = new ToggleNode(true);

            [Menu("Do Stand in Circles", "Complete Stand in the Circles encounters (requires positional logic).")]
            public ToggleNode DoStandInCircles { get; set; } = new ToggleNode(false);

            // ── Risk management ──

            [Menu("Max Waves", "Maximum wave to push to before taking rewards.")]
            public RangeNode<int> MaxWaves { get; set; } = new RangeNode<int>(10, 1, 10);

            [Menu("Danger Threshold", "Take rewards when cumulative modifier danger exceeds this. Higher = more risk tolerance. Each mod is 1-5 danger, so 30 ≈ 10 medium mods.")]
            public RangeNode<int> DangerThreshold { get; set; } = new RangeNode<int>(30, 5, 100);

            [Menu("Min Secure Value (chaos)", "Take rewards early when accumulated reward value (via NinjaPrice) exceeds this chaos threshold. 0 = disabled (only danger/wave limits apply).")]
            public RangeNode<int> MinSecureValue { get; set; } = new RangeNode<int>(0, 0, 500);

            // ── Positioning ──

            [Menu("Orbit Radius", "Stay within this grid distance of the altar during combat. Halved when limited area mod is active.")]
            public RangeNode<float> OrbitRadius { get; set; } = new RangeNode<float>(50f, 10f, 80f);

            // ── Modifier danger overrides ──
            public UltimatumModRanking ModRanking { get; set; } = new();

            /// <summary>
            /// Get the effective danger rating for a modifier (user override > default > 3).
            /// </summary>
            public int GetModDanger(string modId)
            {
                return UltimatumModDanger.GetDanger(modId, ModRanking.DangerOverrides);
            }
        }

        [Submenu(RenderMethod = nameof(Render))]
        public class UltimatumModRanking
        {
            // Key = modifier Id, Value = danger tier (1-5 or 99=SKIP)
            public Dictionary<string, int> DangerOverrides { get; set; } = new();
            private string _filter = "";

            private static readonly string[] TierLabels = { "Free", "Easy", "Medium", "Hard", "Very Hard", "SKIP" };
            private static readonly int[] TierValues = { 0, 1, 3, 5, 10, UltimatumModDanger.BlockedValue };

            private static int ValueToComboIndex(int value) => value switch
            {
                0 => 0,
                1 => 1,
                2 or 3 => 2,
                4 or 5 => 3,
                >= 6 and < UltimatumModDanger.BlockedValue => 4,
                >= UltimatumModDanger.BlockedValue => 5,
                _ => 2,
            };

            public void Render()
            {
                ImGui.TextWrapped("Rate each modifier: Free (trivial) → Very Hard (deadly) → SKIP (never accept)");
                ImGui.Separator();
                ImGui.InputTextWithHint("##ModFilter", "Filter mods...", ref _filter, 100);
                ImGui.Separator();

                // Try to load full mod list from game files, fall back to known defaults
                var modEntries = new List<(string Id, string DisplayName)>();
                try
                {
                    var fileMods = RemoteMemoryObject.pTheGame.Files.UltimatumModifiers.EntriesList;
                    if (fileMods != null)
                    {
                        foreach (var m in fileMods)
                        {
                            var display = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name;
                            modEntries.Add((m.Id, display));
                        }
                    }
                }
                catch { }

                // Fallback: use known defaults + any overrides
                if (modEntries.Count == 0)
                {
                    var allIds = new HashSet<string>(UltimatumModDanger.Defaults.Keys);
                    foreach (var k in DangerOverrides.Keys) allIds.Add(k);
                    foreach (var id in allIds.OrderBy(x => x))
                        modEntries.Add((id, id));
                }

                foreach (var (modId, displayName) in modEntries)
                {
                    if (!string.IsNullOrEmpty(_filter) &&
                        !displayName.Contains(_filter, StringComparison.OrdinalIgnoreCase) &&
                        !modId.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var currentValue = UltimatumModDanger.GetDanger(modId, DangerOverrides);
                    var comboIndex = ValueToComboIndex(currentValue);
                    var isOverridden = DangerOverrides.ContainsKey(modId);
                    var label = isOverridden ? $"{displayName} *" : displayName;

                    ImGui.PushItemWidth(120);
                    if (ImGui.Combo($"{label}###{modId}", ref comboIndex, TierLabels, TierLabels.Length))
                    {
                        var newValue = TierValues[comboIndex];
                        if (UltimatumModDanger.Defaults.TryGetValue(modId, out var def) && newValue == def)
                            DangerOverrides.Remove(modId);
                        else
                            DangerOverrides[modId] = newValue;
                    }
                    ImGui.PopItemWidth();
                }
            }
        }

        [Submenu(CollapsedByDefault = true)]
        public class ThreatSettings
        {
            [Menu("Enable Threat Scanning", "Monitor Unique/Rare monsters for dangerous skill casts.")]
            public ToggleNode Enabled { get; set; } = new ToggleNode(false);

            [Menu("Monitor Rares", "Also track Rare monsters (not just Uniques).")]
            public ToggleNode MonitorRares { get; set; } = new ToggleNode(true);

            [Menu("Auto Dodge", "Automatically dodge detected threats (move perpendicular to attack vector).")]
            public ToggleNode AutoDodge { get; set; } = new ToggleNode(false);

            [Menu("Threat Radius", "Only monitor monsters within this grid distance.")]
            public RangeNode<int> ThreatRadius { get; set; } = new RangeNode<int>(60, 20, 150);

            [Menu("Dodge Trigger Distance", "Dodge when attack destination is within this grid distance of player.")]
            public RangeNode<int> DodgeTriggerDistance { get; set; } = new RangeNode<int>(15, 5, 40);

            [Menu("Dodge Distance", "How far to sidestep when dodging (grid units).")]
            public RangeNode<int> DodgeDistance { get; set; } = new RangeNode<int>(20, 5, 50);

            [Menu("Dodge Min Progress", "Earliest animation progress to trigger dodge (dest not locked before this). 0.15 = 15%.")]
            public RangeNode<float> DodgeMinProgress { get; set; } = new RangeNode<float>(0.15f, 0.0f, 0.5f);

            [Menu("Dodge Max Progress", "Latest animation progress to trigger dodge (too late after this). 0.50 = 50%.")]
            public RangeNode<float> DodgeMaxProgress { get; set; } = new RangeNode<float>(0.50f, 0.2f, 0.8f);

            [Menu("Dodge Cooldown (ms)", "Minimum time between dodge movements.")]
            public RangeNode<int> DodgeCooldownMs { get; set; } = new RangeNode<int>(500, 100, 2000);
        }

        [Submenu(CollapsedByDefault = false)]
        public class RunSettings
        {
            [Menu("Max Deaths", "Abandon current run after this many deaths. Shared across all modes; per-mode logic may interpret 'run' differently (Lab = whole run, Boss = per encounter, Sim = per simulacrum).")]
            public RangeNode<int> MaxDeaths { get; set; } = new RangeNode<int>(3, 1, 20);

            [Menu("Stash Item Threshold", "Stash items between runs / waves when inventory has at least this many items. 0 = always stash.")]
            public RangeNode<int> StashItemThreshold { get; set; } = new RangeNode<int>(5, 0, 30);

            [Menu("Loot Sweep Timeout (s)", "Max seconds spent picking up loot after a kill before moving on.")]
            public RangeNode<float> LootSweepTimeoutSeconds { get; set; } = new RangeNode<float>(5f, 3f, 60f);

            [Menu("Portal Key", "Hotkey to scroll a portal in-game (used to open a portal back to hideout). Match your in-game keybinding.")]
            public HotkeyNodeV2 PortalKey { get; set; } = new HotkeyNodeV2(Keys.F);

            [Menu("Max Runtime (minutes)", "Stop the bot after this many minutes of *active* runtime (paused time doesn't count). 0 = no limit. Default 300 = 5 hours.")]
            public RangeNode<int> MaxRuntimeMinutes { get; set; } = new RangeNode<int>(300, 0, 1440);
        }

        [Submenu(CollapsedByDefault = true)]
        public class MapRollingSettings
        {
            [Menu("Min Map Tier", "Minimum map tier to pick from stash. 0 = any tier.")]
            public RangeNode<int> MinMapTier { get; set; } = new RangeNode<int>(16, 0, 16);

            [Menu("Dangerous Map Mods", "Comma-separated mod group names to avoid. Maps with any of these get rerolled (e.g. MapElementalReflect, MapPhysicalReflect, MapNoRegen, MapHexproof, MapCannotLeech).")]
            public TextNode DangerousMapMods { get; set; } = new TextNode("MapElementalReflect,MapPhysicalReflect,MapNoRegen,MapCannotLeech,MapPlayerMaxResists");

            [Menu("Min Map Quantity %", "Minimum item-quantity % on maps before running. 0 = don't check. Maps below this get rerolled.")]
            public RangeNode<int> MinMapQuantity { get; set; } = new RangeNode<int>(70, 0, 150);

            [Menu("Use Chisels", "Apply standard Cartographer's Chisels to non-corrupted maps below 20% quality (never uses Maven's Chisels).")]
            public ToggleNode UseChisels { get; set; } = new ToggleNode(true);

            [Menu("Use Exalted Orbs", "Apply Exalted Orb to safe Rare maps with fewer than 6 explicit mods before Vaal Orb (mods are re-checked after each Exalt).")]
            public ToggleNode UseExaltedOrbs { get; set; } = new ToggleNode(true);

            [Menu("Use Vaal Orbs", "Apply Vaal Orb to safe chiselled Rare maps (Vaal-bricked maps with dangerous mods or T17 upgrades are automatically stashed into the dump tab).")]
            public ToggleNode UseVaalOrbs { get; set; } = new ToggleNode(true);

            [Menu("Allow Unidentified Corrupted", "Allow running corrupted unidentified maps created by Vaal Orb (+30% IIQ bonus since pre-Vaal mods were verified safe).")]
            public ToggleNode AllowUnidentifiedCorrupted { get; set; } = new ToggleNode(true);

            [Menu("Auto-Buy Maps When Empty", "Automatically buy T16 maps via PoE's in-game Market (asynchronous Merchant Tab) when stash runs out of MinMapTier+ maps.")]
            public ToggleNode AutoBuyMapsWhenEmpty { get; set; } = new ToggleNode(true);

            [Menu("Auto-Buy Batch Count", "How many maps to purchase per Market restock trip.")]
            public RangeNode<int> AutoBuyBatchCount { get; set; } = new RangeNode<int>(25, 1, 30);

            [Menu("Auto-Buy Max Chaos / Map", "Maximum price per map in Chaos Orbs (cheap sub-chaos orbs like Chromatic/Alchemy/Vaal are also allowed up to 2x). Divine/Exalted are strictly blocked.")]
            public RangeNode<int> AutoBuyMaxChaosPerMap { get; set; } = new RangeNode<int>(10, 1, 80);

            [Menu("Min Pack Size %", "Minimum Monster Pack Size % required when auto-buying/filtering Delirium maps (default 22%). 0 = disabled.")]
            public RangeNode<int> MinPackSize { get; set; } = new RangeNode<int>(22, 0, 60);

            [Menu("Max Exalt Price (chaos)", "Skip auto-slamming Exalted Orbs onto 4-5 mod maps when live poe.ninja Exalted Orb price exceeds this threshold (default 10c). 0 = no price cap.")]
            public RangeNode<int> MaxExaltPriceChaos { get; set; } = new RangeNode<int>(10, 0, 100);

            [Menu("Require Delirium Mirror Suffix", "Only withdraw and auto-buy Rare non-corrupted maps that have 'Area contains a Mirror of Delirium' (skips Delirium-orbed / corrupted maps).")]
            public ToggleNode RequireDeliriumMirror { get; set; } = new ToggleNode(false);

            [Menu("Preserve Existing Map Mods (Exalt Only)", "NEVER Scour/Alch/Chaos/Chisel/Vaal maps. Only Exalt 4-5 mod maps to 6 mods if enabled; if Exalt rolls a dangerous mod, stash map for resale instead of rerolling.")]
            public ToggleNode PreserveExistingMapMods { get; set; } = new ToggleNode(false);

            [Menu("Auto-Buy Min Gold Reserve", "Never spend Gold below this reserve when auto-buying maps from the Market.")]
            public RangeNode<int> AutoBuyMinGoldReserve { get; set; } = new RangeNode<int>(50000, 0, 500000);
        }

        [Submenu(CollapsedByDefault = false)]
        public class AtlasProgressionSettings
        {
            [Menu("Enable Atlas Progression", "Automatically detect uncompleted Atlas bonus objectives, craft maps per PoE 3.30 tier rules, kill the boss, and track bonus credit.")]
            public ToggleNode EnableAtlasProgression { get; set; } = new ToggleNode(false);

            [Menu("Min Tier", "Lowest Atlas map tier to target for bonus completion (1-16).")]
            public RangeNode<int> MinTier { get; set; } = new RangeNode<int>(1, 1, 16);

            [Menu("Max Tier", "Highest Atlas map tier to target for bonus completion (1-16).")]
            public RangeNode<int> MaxTier { get; set; } = new RangeNode<int>(16, 1, 16);

            [Menu("Run Unique Maps", "Also run uncompleted Unique Atlas maps when a matching Unique map is found in inventory or stash (never crafted).")]
            public ToggleNode RunUniqueMaps { get; set; } = new ToggleNode(false);

            [Menu("Use Alchemy For White Maps", "White maps (T1-T5) only need Magic (Transmute) for Atlas bonus. Turn ON to use Orb of Alchemy instead.")]
            public ToggleNode UseAlchemyForWhiteMaps { get; set; } = new ToggleNode(false);

            [Menu("Use Vaal For Red Maps", "Apply Vaal Orb to safe Rare Red maps (T11-T16) to satisfy Corrupted Rare Atlas bonus (with Vaal-brick protection).")]
            public ToggleNode UseVaalForRedMaps { get; set; } = new ToggleNode(true);

            [Menu("Allow Unidentified Corrupted", "Allow running corrupted unidentified maps if Vaal Orb turned a Rare map unidentified. OFF = treat as Vaal brick and stash.")]
            public ToggleNode AllowUnidentifiedCorrupted { get; set; } = new ToggleNode(false);

            [Menu("Fallback To Regular Farm", "When all available uncompleted Atlas maps are finished or crafting orbs run out, cleanly switch to regular farming. OFF = stop bot.")]
            public ToggleNode FallbackToRegularFarm { get; set; } = new ToggleNode(true);

            [Menu("Max Attempts Per Map", "Temporarily blacklist a map for this session if Atlas bonus is not credited after this many runs (protects against bugged arenas/bosses).")]
            public RangeNode<int> MaxAttemptsPerMap { get; set; } = new RangeNode<int>(2, 1, 5);

            [Menu("Dangerous Map Mods", "Comma-separated mod groups to avoid/reroll in Atlas Progression (leave empty to inherit MapRolling.DangerousMapMods).")]
            public TextNode DangerousMapMods { get; set; } = new TextNode("MapElementalReflect,MapPhysicalReflect,MapNoRegen,MapCannotLeech,MapPlayerMaxResists");

            [Menu("Map Stash Tab Name", "Optional name of your Map Stash Tab (leave blank to auto-detect MapStash tab + MappingSuppliesTabName).")]
            public TextNode MapStashTabName { get; set; } = new TextNode("");
        }

        [Submenu(CollapsedByDefault = true)]
        public class MapDeviceSettings
        {
            [Menu("Slot 1", "Item path/name to insert in map device slot 1. Empty = no item. Strategies populate defaults; user can override.")]
            public TextNode Slot1 { get; set; } = new TextNode("");

            [Menu("Slot 2", "Item path/name for slot 2.")]
            public TextNode Slot2 { get; set; } = new TextNode("");

            [Menu("Slot 3", "Item path/name for slot 3.")]
            public TextNode Slot3 { get; set; } = new TextNode("");

            [Menu("Slot 4", "Item path/name for slot 4.")]
            public TextNode Slot4 { get; set; } = new TextNode("");

            [Menu("Slot 5", "Item path/name for slot 5. Requires 5th slot unlocked in-game.")]
            public TextNode Slot5 { get; set; } = new TextNode("");

            [Menu("Map Thread Name (3.30)", "Thread type to keep active in the PoE 3.30 circular Thread slot (e.g. 'Legion Thread'). Empty = leave untouched.")]
            public TextNode ThreadName { get; set; } = new TextNode("");

            [Menu("Map Thread Count (3.30)", "Number of threads per map (1-8). 0 = do not modify threads.")]
            public RangeNode<int> ThreadCount { get; set; } = new RangeNode<int>(0, 0, 8);

            /// <summary>Returns non-empty slot values in order.</summary>
            public List<string> ActiveSlots()
            {
                var list = new List<string>();
                foreach (var s in new[] { Slot1, Slot2, Slot3, Slot4, Slot5 })
                    if (!string.IsNullOrWhiteSpace(s.Value)) list.Add(s.Value.Trim());
                return list;
            }

            /// <summary>Replace all slot values from an ordered list (used by strategy plans for defaults).</summary>
            public void SetDefaults(IReadOnlyList<string> values)
            {
                Slot1.Value = values.Count > 0 ? values[0] : "";
                Slot2.Value = values.Count > 1 ? values[1] : "";
                Slot3.Value = values.Count > 2 ? values[2] : "";
                Slot4.Value = values.Count > 3 ? values[3] : "";
                Slot5.Value = values.Count > 4 ? values[4] : "";
            }
        }

        [Submenu(CollapsedByDefault = false)]
        public class StashSettings
        {
            [Menu("Dump Tab", "Stash tab to deposit bulk loot into (rares, uniques, currency, etc.). Empty = use current tab. Shared across all modes. Auto-populates with the live tab list after opening your stash once.")]
            public ListNode DumpTabName { get; set; } = new ListNode { Value = "" };

            [Menu("Backup Dump Tabs", "Optional comma-separated backup tab names (e.g. '4,5,Dump2'). Used automatically in order if the main Dump Tab runs out of space.")]
            public TextNode BackupDumpTabs { get; set; } = new TextNode("");

            [Menu("Fragment Tab", "Stash tab to deposit/withdraw boss fragments and simulacrum splinters. For Boss/Simulacrum modes only. Should be a regular tab type — premium Fragment Stash sub-tab navigation is not supported yet.")]
            public ListNode FragmentTabName { get; set; } = new ListNode { Value = "" };

            [Menu("Mapping Supplies Tab", "Stash tab containing pre-rolled maps + scarabs the wave-farming mode pulls from each run. Should be a regular tab type (Quad/Premium) — premium Map/Fragment sub-tab navigation is not supported yet, so consolidate maps and scarabs into one regular tab.")]
            public ListNode MappingSuppliesTabName { get; set; } = new ListNode { Value = "" };
        }

        [Submenu(CollapsedByDefault = true)]
        public class FaustusSettings
        {
            [Menu("Enable Faustus Restock", "Use Faustus NPC Currency Exchange to buy scarabs/splinters in the hideout.")]
            public ToggleNode EnableFaustusRestock { get; set; } = new ToggleNode(false);

            [Menu("Scarab Restock Threshold", "Buy scarabs from Faustus if fewer than this many are in inventory.")]
            public RangeNode<int> ScarabRestockThreshold { get; set; } = new RangeNode<int>(5, 0, 50);

            [Menu("Simulacrum Restock Threshold", "Buy full Simulacrums from Faustus if fewer than this many are in inventory.")]
            public RangeNode<int> SimulacrumRestockThreshold { get; set; } = new RangeNode<int>(1, 0, 10);

            [Menu("Pay Currency", "Currency BaseName to use when buying from Faustus (e.g. 'Chaos Orb' or 'Divine Orb').")]
            public TextNode FaustusPayCurrency { get; set; } = new TextNode("Chaos Orb");

            [Menu("Auto-Liquidate Stash at Faustus", "Automatically convert excess small currency / cheap scarabs -> Chaos -> Divine at Faustus when dump tabs fill up or periodically.")]
            public ToggleNode EnableAutoLiquidate { get; set; } = new ToggleNode(true);

            [Menu("Liquidate Every N Maps", "Also run a quick Faustus compaction every N maps even before tabs overflow (0 = overflow / low craft currency only).")]
            public RangeNode<int> LiquidateEveryNMaps { get; set; } = new RangeNode<int>(5, 0, 30);

            [Menu("Sell Excess Small Currency", "Sell excess small currency stacks (above crafting reserves) for Chaos Orbs.")]
            public ToggleNode LiquidateSmallCurrency { get; set; } = new ToggleNode(true);

            [Menu("Sell Excess Cheap Scarabs", "Sell accumulated scarab stacks (>= 10) for Chaos Orbs to free stash space.")]
            public ToggleNode LiquidateCheapScarabs { get; set; } = new ToggleNode(true);

            [Menu("Convert Excess Chaos -> Divine", "Buy Divine Orbs with excess Chaos Orbs once Chaos exceeds the trigger threshold.")]
            public ToggleNode LiquidateChaosToDivine { get; set; } = new ToggleNode(true);

            [Menu("Chaos -> Divine Trigger", "Start converting Chaos Orbs to Divine Orbs when total Chaos stock reaches at least this amount.")]
            public RangeNode<int> ChaosToDivineTrigger { get; set; } = new RangeNode<int>(600, 150, 5000);

            [Menu("Chaos Orb Reserve", "Always keep at least this many Chaos Orbs untouched for crafting and map buying.")]
            public RangeNode<int> ChaosReserve { get; set; } = new RangeNode<int>(200, 50, 2000);

            [Menu("Auto-Restock Crafting Orbs", "When map crafting runs out of Alchemy/Scouring orbs, automatically buy a small batch from Faustus.")]
            public ToggleNode AutoRestockCraftingCurrency { get; set; } = new ToggleNode(true);

            [Menu("Faustus Min Gold Reserve", "Never spend Gold below this reserve on Faustus currency exchange trades.")]
            public RangeNode<int> MinGoldReserve { get; set; } = new RangeNode<int>(40000, 0, 500000);

            [Menu("Max Price Deviation %", "Safety guard: skip any Faustus trade whose live ratio is more than this % worse than poe.ninja.")]
            public RangeNode<int> MaxPriceDeviationPercent { get; set; } = new RangeNode<int>(25, 5, 50);
        }

        [Submenu(CollapsedByDefault = true)]
        public class NotificationSettings
        {
            [Menu("Enable Discord Notifications", "Send a message to a Discord webhook when specific items drop.")]
            public ToggleNode EnableDiscordNotifications { get; set; } = new ToggleNode(false);

            [Menu("Discord Webhook URL", "The full Webhook URL from Discord channel settings.")]
            public TextNode DiscordWebhookUrl { get; set; } = new TextNode("");

            [Menu("Notification Keywords", "Comma-separated list of item names or substrings to notify for (e.g. 'Large Cluster Jewel'). Empty = notify for all items above min value.")]
            public TextNode NotificationKeywords { get; set; } = new TextNode("");

            [Menu("Min Chaos Value", "Only notify for items worth at least this much chaos. 0 = always notify.")]
            public RangeNode<int> MinChaosValueNotification { get; set; } = new RangeNode<int>(100, 0, 10000);
        }

        /// <summary>
        /// Deserializes HotkeyNodeV2 from either standard object format ({"Value": {"Key": 86}}, {"Value": 86}) or legacy
        /// raw Keys integer/string format (86 / "V") so existing AutoExile_settings.json files
        /// never fail to load on startup.
        /// </summary>
        public sealed class FlexibleHotkeyNodeConverter : Newtonsoft.Json.JsonConverter<HotkeyNodeV2>
        {
            public override HotkeyNodeV2 ReadJson(
                Newtonsoft.Json.JsonReader reader,
                Type objectType,
                HotkeyNodeV2? existingValue,
                bool hasExistingValue,
                Newtonsoft.Json.JsonSerializer serializer)
            {
                var target = existingValue ?? new HotkeyNodeV2(Keys.V);
                try
                {
                    if (reader.TokenType == Newtonsoft.Json.JsonToken.Integer && reader.Value != null)
                    {
                        target.Value = new HotkeyNodeV2.HotkeyNodeValue((Keys)Convert.ToInt32(reader.Value), false);
                        return target;
                    }
                    if (reader.TokenType == Newtonsoft.Json.JsonToken.String && reader.Value is string s)
                    {
                        if (Enum.TryParse<Keys>(s, ignoreCase: true, out var parsed))
                            target.Value = new HotkeyNodeV2.HotkeyNodeValue(parsed, false);
                        return target;
                    }
                    if (reader.TokenType == Newtonsoft.Json.JsonToken.StartObject)
                    {
                        var jo = Newtonsoft.Json.Linq.JObject.Load(reader);
                        var valTok = jo["Value"] ?? jo["value"];
                        if (valTok != null)
                        {
                            if (valTok.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                                target.Value = new HotkeyNodeV2.HotkeyNodeValue((Keys)(int)valTok, false);
                            else if (valTok.Type == Newtonsoft.Json.Linq.JTokenType.String &&
                                     Enum.TryParse<Keys>((string?)valTok, ignoreCase: true, out var parsed))
                                target.Value = new HotkeyNodeV2.HotkeyNodeValue(parsed, false);
                            else if (valTok.Type == Newtonsoft.Json.Linq.JTokenType.Object)
                            {
                                var keyTok = valTok["Key"] ?? valTok["key"];
                                var win = (bool?)(valTok["Win"] ?? valTok["win"]) ?? false;
                                if (keyTok?.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                                    target.Value = new HotkeyNodeV2.HotkeyNodeValue((Keys)(int)keyTok, win);
                                else if (keyTok?.Type == Newtonsoft.Json.Linq.JTokenType.String &&
                                         Enum.TryParse<Keys>((string?)keyTok, ignoreCase: true, out var parsedNested))
                                    target.Value = new HotkeyNodeV2.HotkeyNodeValue(parsedNested, win);
                            }
                        }
                        return target;
                    }
                }
                catch { }
                return target;
            }

            public override void WriteJson(
                Newtonsoft.Json.JsonWriter writer,
                HotkeyNodeV2? value,
                Newtonsoft.Json.JsonSerializer serializer)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("Value");
                writer.WriteStartObject();
                writer.WritePropertyName("Key");
                writer.WriteValue((int)(value?.Value.Key ?? Keys.V));
                writer.WritePropertyName("Win");
                writer.WriteValue(value?.Value.Win ?? false);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }
    }
}
