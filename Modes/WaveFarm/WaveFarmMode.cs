using System.Numerics;
using AutoExile.Mechanics;
using AutoExile.Modes.Shared;
using AutoExile.Systems;
using ExileCore.PoEMemory.MemoryObjects;

namespace AutoExile.Modes.WaveFarm
{
    /// <summary>
    /// Wave-based map farming mode. The bot is always a wave moving forward through the map.
    /// Combat happens continuously while exploring. Mechanics are deferred and engaged strategically.
    ///
    /// Orchestrates: hideout flow → map entry → wave tick loop → exit → repeat.
    /// Delegates in-map decisions to WaveTick.
    /// </summary>
    public class WaveFarmMode : IBotMode
    {
        public virtual string Name => "Wave Farming";
        protected virtual bool ForceAtlasProgression => false;

        private bool IsAtlasProgressionEnabled(BotContext ctx) =>
            ForceAtlasProgression
            || ctx.Settings.AtlasProgression.EnableAtlasProgression.Value
            || string.Equals(ctx.Settings.Farming.FarmStrategy.Value, "Atlas Progression", StringComparison.OrdinalIgnoreCase);

        private readonly WaveTick _wave = new();
        private readonly HideoutFlow _hideoutFlow = new();
        private readonly ZoneStateCache _zoneCache = new();
        private readonly AtlasProgressionSystem _atlas = new();
        private readonly Dictionary<string, IFarmPlan> _plans = new();
        private IFarmPlan? _activePlan;
        private bool _atlasFallbackActive;
        private bool _atlasRunPendingVerify;
        private bool _hideoutAtlasEnabled;
        private int _hideoutAtlasMinTier;
        private int _hideoutAtlasMaxTier;
        private bool _hideoutAtlasRunUnique;
        private string _hideoutAtlasMapTab = "";

        private WaveFarmPhase _phase = WaveFarmPhase.Idle;
        private DateTime _zoneEnteredAt;
        private DateTime _startTime;
        private long _lastZoneHash;
        private string _lastAreaName = "";
        private int _runsCompleted;
        private bool _mapCompleted;
        private int _deathsThisMap;
        public int DeathsThisMap => _deathsThisMap;
        private long _activeMapHash;
        private long _lastCompletedMapHash;

        // Exit map
        private bool _portalKeyPressed;
        private DateTime _portalKeyTime;
        private DateTime _lastClickTime;
        private int _portalRetryCount;
        private int _portalClickAttempts;
        private DateTime _portalClickStartedAt;
        private DateTime _exitLootSweepStartedAt = DateTime.MinValue;
        private DateTime _lastExitLootLogAt = DateTime.MinValue;
        private Vector2? _entranceGridPos;
        private readonly HashSet<int> _portalSearchVisitedRegions = new();
        private DateTime _portalSearchStartedAt = DateTime.MinValue;
        private Vector2? _portalSearchTarget;

        // Zone settle
        private DateTime? _zoneSettleUntil;
        private const float ZoneSettleSeconds = 1f;

        // Sub-zone (wish/mirage) tracking
        private bool _isInSubZone;
        private long _parentZoneHash;
        private Vector2? _exitPortalGridPos; // Cached SekhemaPortal position
        private DateTime _atCachedExitSince = DateTime.MinValue;
        private DateTime _noExitSearchSince = DateTime.MinValue;
        private Vector2 _lastInMapPlayerPos;
        private DateTime _lastInMapPosAt = DateTime.MinValue;
        private bool _hasLastInMapPlayerPos;
        private string _hideoutMapName = "";
        private string _hideoutDumpTab = "";
        private string _hideoutBackupDumpTabs = "";
        private string _hideoutSupplyTab = "";
        private int _hideoutMinMapTier = -1;
        // Dedicated LootPickupTracker for Delirium reward bursts & late pre-portal sweeps
        // so EVERY picked Simulacrum Splinter / Delirium Orb / Stacked Deck / Divine is recorded!
        private readonly LootPickupTracker _specialLootTracker = new();

        public string Status { get; private set; } = "";
        public string Decision => _wave.Decision;
        public int RunsCompleted => _runsCompleted;
        public AtlasProgressionSystem AtlasProgression => _atlas;

        // ══════════════════════════════════════════════════════════════
        // Plan registration
        // ══════════════════════════════════════════════════════════════

        public void Register(IFarmPlan plan) => _plans[plan.Name] = plan;

        /// <summary>
        /// Called when the user picks a farm strategy in the web UI. Pushes the
        /// plan's defaults — map device scarab slots and altar mod weight overrides —
        /// into <paramref name="settings"/> so the bot is configured for that strategy
        /// without manual setup. Existing user values are overwritten; users save
        /// their own profile if they want personalized overrides.
        /// </summary>
        public void ApplyPlanDefaults(string planName, BotSettings settings, Action<string>? log = null)
        {
            if (!_plans.TryGetValue(planName, out var plan)) return;

            // Map device slots
            settings.MapDevice.SetDefaults(plan.AtlasConfig.Scarabs);

            // Altar mod weights — replace entirely, not merge, so de-emphasized
            // mods from a previous plan don't linger.
            if (plan.AltarWeightDefaults.Count > 0)
            {
                settings.Mechanics.EldritchAltar.ModWeights =
                    new Dictionary<string, int>(plan.AltarWeightDefaults, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                // Empty plan defaults = revert to engine defaults (let Eldritch
                // handler use its built-in DefaultModWeights).
                settings.Mechanics.EldritchAltar.ModWeights = new Dictionary<string, int>();
            }

            log?.Invoke($"[WaveFarm] Applied '{planName}' defaults: " +
                $"{plan.AtlasConfig.Scarabs.Count} scarab slots, {plan.AltarWeightDefaults.Count} altar overrides, " +
                $"{plan.MustLootItems.Count} must-loot keywords");
        }

        /// <summary>
        /// Push the active plan's MustLootItems into the live LootSystem. Called on
        /// mode entry and after each area transition — these get cleared when other
        /// modes (Boss/Sim) own the loot system, so we re-assert ownership each map.
        /// </summary>
        private void ReassertMustLoot(BotContext ctx)
        {
            if (_activePlan == null) return;
            var loot = ctx.Loot;
            loot.MustLootItems.Clear();
            foreach (var keyword in _activePlan.MustLootItems)
                loot.MustLootItems.Add(keyword);
        }

        // ══════════════════════════════════════════════════════════════
        // Mode lifecycle
        // ══════════════════════════════════════════════════════════════

        public void OnEnter(BotContext ctx)
        {
            _startTime = DateTime.Now;
            _zoneEnteredAt = DateTime.Now;
            _lastZoneHash = ctx.Game?.IngameState?.Data?.CurrentAreaHash ?? 0;
            _runsCompleted = 0;
            _mapCompleted = false;
            _atlas.ResetSession();
            _atlasFallbackActive = false;
            _atlasRunPendingVerify = false;
            ctx.Perf.Reset();

            // Resolve plan
            var selectedName = ctx.Settings.Farming.FarmStrategy.Value;
            if (string.IsNullOrEmpty(selectedName) || !_plans.TryGetValue(selectedName, out _activePlan))
                _activePlan = _plans.Values.FirstOrDefault();

            if (_activePlan == null)
            {
                Status = "No farm plans registered";
                _phase = WaveFarmPhase.Idle;
                return;
            }

            // Apply plan's mechanic mode overrides
            ctx.Mechanics.SetPlanOverrides(_activePlan.MechanicModeOverrides.Count > 0
                ? _activePlan.MechanicModeOverrides : null);

            var gc = ctx.Game;
            var currentArea = gc?.Area?.CurrentArea;
            _lastAreaName = currentArea?.Name ?? "";

            if (currentArea == null || currentArea.IsHideout || currentArea.IsTown)
                StartHideoutFlow(ctx);
            else
                InitMapState(ctx, gc!);

            // Take ownership of LootSystem.MustLootItems so the active plan's
            // bypass keywords (Stacked Decks, Blueprints, etc.) are honored.
            // Boss/Sim modes clear this on their own entry, so we re-assert
            // each time we become the active mode.
            ReassertMustLoot(ctx);

            ctx.Log($"[WaveFarm] Mode entered — plan: {_activePlan.Name}");
        }

        public void OnExit()
        {
            _phase = WaveFarmPhase.Idle;
            _hideoutFlow.Cancel();
            _wave.Reset();
            _zoneCache.Clear();
            _mapCompleted = false;
            _atlasFallbackActive = false;
            _atlasRunPendingVerify = false;
        }

        // ══════════════════════════════════════════════════════════════
        // Main tick
        // ══════════════════════════════════════════════════════════════

        public void Tick(BotContext ctx)
        {
            if (_activePlan == null) return;
            var gc = ctx.Game;
            if (gc?.Player == null || !gc.InGame) return;

            // Check for plan or hideout-setting changes (e.g. user edited MapName/Stash tabs in web UI).
            // Never abort an active death portal re-entry, Faustus exchange, or Market map restock.
            if (_phase == WaveFarmPhase.InHideout && !_hideoutFlow.IsPortalReentry && !_hideoutFlow.IsRestockingMaps && !_hideoutFlow.IsLiquidatingAtFaustus)
            {
                bool hideoutSettingsChanged = false;
                var selectedName = ctx.Settings.Farming.FarmStrategy.Value;
                if (!string.IsNullOrEmpty(selectedName) && _plans.TryGetValue(selectedName, out var newPlan)
                    && newPlan != _activePlan)
                {
                    _activePlan = newPlan;
                    ctx.Mechanics.SetPlanOverrides(_activePlan.MechanicModeOverrides.Count > 0
                        ? _activePlan.MechanicModeOverrides : null);
                    ctx.Log($"[WaveFarm] Plan changed to: {_activePlan.Name}");
                    hideoutSettingsChanged = true;
                }

                var curMap = ctx.Settings.Farming.MapName.Value ?? "";
                var curDump = ctx.Settings.Stash.DumpTabName.Value ?? "";
                var curBackupDump = ctx.Settings.Stash.BackupDumpTabs.Value ?? "";
                var curSupply = ctx.Settings.Stash.MappingSuppliesTabName.Value ?? "";
                int curMinMapTier = ctx.Settings.MapRolling.MinMapTier.Value;
                var ap = ctx.Settings.AtlasProgression;
                bool curAtlasEnabled = IsAtlasProgressionEnabled(ctx);
                int curAtlasMin = ap.MinTier.Value;
                int curAtlasMax = ap.MaxTier.Value;
                bool curAtlasUnique = ap.RunUniqueMaps.Value;
                var curAtlasTab = ap.MapStashTabName.Value ?? "";

                bool mapNameRelevant = !curAtlasEnabled || _atlasFallbackActive;
                if ((mapNameRelevant && !string.Equals(curMap, _hideoutMapName, StringComparison.OrdinalIgnoreCase))
                    || (mapNameRelevant && curMinMapTier != _hideoutMinMapTier)
                    || !string.Equals(curDump, _hideoutDumpTab, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(curBackupDump, _hideoutBackupDumpTabs, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(curSupply, _hideoutSupplyTab, StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Log($"[WaveFarm] Hideout settings changed (map='{curMap}', minTier={curMinMapTier}, dump='{curDump}', backup='{curBackupDump}', supply='{curSupply}') — restarting hideout flow");
                    hideoutSettingsChanged = true;
                }

                if (curAtlasEnabled != _hideoutAtlasEnabled
                    || curAtlasMin != _hideoutAtlasMinTier
                    || curAtlasMax != _hideoutAtlasMaxTier
                    || curAtlasUnique != _hideoutAtlasRunUnique
                    || !string.Equals(curAtlasTab, _hideoutAtlasMapTab, StringComparison.OrdinalIgnoreCase))
                {
                    if (curAtlasEnabled && !_hideoutAtlasEnabled)
                        _atlas.ResetSession();
                    _atlasFallbackActive = false;
                    ctx.Log($"[Atlas] Settings changed (enabled={curAtlasEnabled}, T{curAtlasMin}-T{curAtlasMax}, unique={curAtlasUnique}, tab='{curAtlasTab}') — restarting hideout flow");
                    hideoutSettingsChanged = true;
                }

                if (hideoutSettingsChanged)
                    StartHideoutFlow(ctx);
            }

            // Area change detection
            var currentArea = gc.Area?.CurrentArea?.Name ?? "";
            if (currentArea != _lastAreaName)
            {
                _lastAreaName = currentArea;
                _lastZoneHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
                OnAreaChanged(ctx, currentArea);
                return;
            }

            // Zone hash change (sub-zone transitions within same area name — ONLY while InMap!
            // During Hideout -> Map loading, CurrentAreaHash updates before Area.Name updates,
            // so running this in InHideout falsely treated Hideout's 99% map as a sub-zone.)
            var currentHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
            if (_phase == WaveFarmPhase.InMap && currentHash != _lastZoneHash && _lastZoneHash != 0)
            {
                ctx.Log($"[WaveFarm] Zone hash changed: {_lastZoneHash} -> {currentHash} (sub-zone transition)");

                // Full reinitialization — navigation, exploration, mechanics, combat
                ctx.Navigation.Stop(gc);
                ModeHelpers.CancelAllSystems(ctx);

                if (_phase == WaveFarmPhase.InMap)
                {
                    // Save current zone's exploration + threat map + mechanics state before transitioning.
                    // Mechanics state matters: e.g., if Wishes was completed in the parent map (entered
                    // the mirage portal), the parent zone's mechanic completion must persist across the
                    // sub-zone round-trip so the bot doesn't think Wishes is still pending on return.
                    _zoneCache.Save(_lastZoneHash, ctx.Exploration, ctx.ThreatMap, _wave, ctx.Mechanics);
                    ctx.Log($"[WaveFarm] Saved zone state for hash={_lastZoneHash} (coverage={ctx.Exploration.ActiveBlobCoverage:P0}, threats={ctx.ThreatMap.TotalAlive} alive)");

                    if (!_isInSubZone && currentHash != _parentZoneHash)
                    {
                        // Potential sub-zone entry — validate with concrete signals before
                        // committing. Hash changes can happen within the same zone (wave events,
                        // obelisk state changes) without being a mirage/wish zone transition.
                        // Require exit button OR SekhemaPortal entity as proof.
                        bool confirmedSubZone = false;
                        _exitPortalGridPos = null;

                        var exitBtn = FindWishZoneExitButton(gc);
                        if (exitBtn?.IsVisible == true)
                        {
                            confirmedSubZone = true;
                            ctx.Log("[WaveFarm] Sub-zone confirmed via exit button");
                        }

                        if (!confirmedSubZone)
                        {
                            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                            {
                                if (entity.Path != null && entity.Path.Contains("SekhemaPortal") && entity.IsTargetable)
                                {
                                    _exitPortalGridPos = entity.GridPosNum;
                                    confirmedSubZone = true;
                                    ctx.Log($"[WaveFarm] Sub-zone confirmed via SekhemaPortal at ({entity.GridPosNum.X:F0},{entity.GridPosNum.Y:F0})");
                                    break;
                                }
                            }
                        }

                        if (confirmedSubZone)
                        {
                            _parentZoneHash = _lastZoneHash;
                            _isInSubZone = true;

                            // Cache SekhemaPortal if not already found above
                            if (!_exitPortalGridPos.HasValue)
                            {
                                foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                                {
                                    if (entity.Path != null && entity.Path.Contains("SekhemaPortal") && entity.IsTargetable)
                                    {
                                        _exitPortalGridPos = entity.GridPosNum;
                                        ctx.Log($"[WaveFarm] Cached exit portal at ({entity.GridPosNum.X:F0},{entity.GridPosNum.Y:F0})");
                                        break;
                                    }
                                }
                            }
                            ctx.Log($"[WaveFarm] Entered sub-zone — parent hash={_parentZoneHash}, exitPortal={(_exitPortalGridPos.HasValue ? "found" : "NOT FOUND")}");
                        }
                        else
                        {
                            ctx.Log($"[WaveFarm] Hash changed {_lastZoneHash} -> {currentHash} but no sub-zone signals — treating as same-zone hash change");
                        }
                    }
                    else if (_isInSubZone && currentHash == _parentZoneHash)
                    {
                        // Returning to parent map
                        _isInSubZone = false;
                        _exitPortalGridPos = null;
                        ctx.Log("[WaveFarm] Returned to parent map from sub-zone");
                    }

                    // Always reset entity-ID-based state (entities differ per zone)
                    ctx.Loot.ClearFailed();
                    ctx.Combat.ClearUnreachable();
                    ctx.Entities.Rebuild(gc.EntityListWrapper.OnlyValidEntities);
                    ctx.Mechanics.Reset();
                    ModeHelpers.EnableDefaultCombat(ctx);
                    _mapCompleted = false;

                    // Try restoring cached state for this zone (parent returning from sub-zone).
                    // WaveTick is reset first, then metrics are restored from cache if available.
                    _wave.Reset();
                    _wave.Initialize(_activePlan!);
                    bool isAtlasMainMap = !_isInSubZone
                        && IsAtlasProgressionEnabled(ctx)
                        && !_atlasFallbackActive;
                    _wave.ForceBossCompletion = isAtlasMainMap;
                    _wave.AtlasBossRush = isAtlasMainMap;
                    if (_zoneCache.TryRestore(currentHash, ctx.Exploration, ctx.ThreatMap, _wave, ctx.Mechanics))
                    {
                        ctx.Log($"[WaveFarm] Restored zone state for hash={currentHash} (coverage={ctx.Exploration.ActiveBlobCoverage:P0}, threats={ctx.ThreatMap.TotalAlive} alive)");
                    }
                    else
                    {
                        // Fresh zone — initialize ThreatMap from pathfinding grid
                        var pfGrid = gc.IngameState?.Data?.RawPathfindingData;
                        if (pfGrid != null)
                        {
                            ctx.ThreatMap.Initialize(pfGrid);
                            ctx.ThreatMap.RebuildFromEntities(ctx.Entities.Monsters);
                        }
                    }
                    // Exploration will be initialized in the settle handler below if not restored
                }

                _lastZoneHash = currentHash;
                _zoneEnteredAt = DateTime.Now;
                _zoneSettleUntil = DateTime.Now.AddSeconds(ZoneSettleSeconds);
            }

            // Zone settle gate
            if (_zoneSettleUntil.HasValue && DateTime.Now < _zoneSettleUntil.Value)
            {
                Status = "Zone settling...";
                return;
            }
            if (_zoneSettleUntil.HasValue)
            {
                // Settle just ended — initialize exploration ONLY if not already restored
                // from area cache (e.g., on death re-entry into the same map instance).
                _zoneSettleUntil = null;
                var pfGrid = gc.IngameState?.Data?.RawPathfindingData;
                var tgtGrid = gc.IngameState?.Data?.RawTerrainTargetingData;
                if (pfGrid != null && gc.Player != null)
                {
                    bool restoredFromCache = ctx.Exploration.IsInitialized
                        && ctx.Exploration.ActiveBlobCoverage > 0.02f;
                    if (!restoredFromCache)
                    {
                        var playerPos = gc.Player.GridPosNum;
                        ctx.Exploration.Initialize(pfGrid, tgtGrid, playerPos,
                            ctx.Settings.Build.BlinkRange.Value);
                        ctx.Log($"[WaveFarm] Exploration reinitialized after settle — {ctx.Exploration.TotalWalkableCells} cells");
                    }
                    else
                    {
                        var playerPos = gc.Player.GridPosNum;
                        int beforeBlob = ctx.Exploration.ActiveBlobIndex;
                        int syncedBlob = ctx.Exploration.EnterNewBlob(pfGrid, tgtGrid, playerPos,
                            ctx.Settings.Build.BlinkRange.Value);
                        if (syncedBlob >= 0 && syncedBlob != beforeBlob)
                            ctx.Log($"[WaveFarm] Resynced active blob after settle: #{beforeBlob} -> #{syncedBlob} at ({playerPos.X:F0},{playerPos.Y:F0})");
                        ctx.Log($"[WaveFarm] Preserved cached exploration after settle (blob #{ctx.Exploration.ActiveBlobIndex}, {ctx.Exploration.ActiveBlobCoverage:P0})");
                    }
                    var spawnPos = gc.Player.GridPosNum;
                    _wave.ClearPlan.Initialize(ctx, spawnPos, ShouldRushBossExplore(ctx));
                }

                // Cache exit portal if we're in a sub-zone and haven't found it yet
                // Cache exit portal + detect sub-zone via UI button
                if (!_isInSubZone)
                {
                    var exitBtn = FindWishZoneExitButton(gc);
                    if (exitBtn?.IsVisible == true)
                    {
                        _isInSubZone = true;
                        ctx.Log("[WaveFarm] Sub-zone detected via exit button visibility");
                    }
                }
                if (_isInSubZone && !_exitPortalGridPos.HasValue)
                {
                    foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                    {
                        if (entity.Path != null && entity.Path.Contains("SekhemaPortal") && entity.IsTargetable)
                        {
                            _exitPortalGridPos = entity.GridPosNum;
                            ctx.Log($"[WaveFarm] Cached exit portal (post-settle) at ({entity.GridPosNum.X:F0},{entity.GridPosNum.Y:F0})");
                            break;
                        }
                    }
                }
            }

            switch (_phase)
            {
                case WaveFarmPhase.InHideout:
                    TickHideout(ctx);
                    break;
                case WaveFarmPhase.InMap:
                    TickInMap(ctx);
                    break;
                case WaveFarmPhase.ExitMap:
                    TickExitMap(ctx, gc);
                    break;
            }
        }

        // ══════════════════════════════════════════════════════════════
        // Hideout
        // ══════════════════════════════════════════════════════════════

        private void StartHideoutFlow(BotContext ctx)
        {
            _phase = WaveFarmPhase.InHideout;
            _deathsThisMap = 0;
            _activeMapHash = 0;
            ModeHelpers.CancelAllSystems(ctx);
            ModeHelpers.EnableDefaultCombat(ctx);

            var stash = ctx.Settings.Stash;
            _hideoutMapName = ctx.Settings.Farming.MapName.Value ?? "";
            _hideoutDumpTab = stash.DumpTabName.Value ?? "";
            _hideoutBackupDumpTabs = stash.BackupDumpTabs.Value ?? "";
            _hideoutSupplyTab = stash.MappingSuppliesTabName.Value ?? "";
            _hideoutMinMapTier = ctx.Settings.MapRolling.MinMapTier.Value;

            var ap = ctx.Settings.AtlasProgression;
            bool atlasEnabled = IsAtlasProgressionEnabled(ctx);
            _hideoutAtlasEnabled = atlasEnabled;
            _hideoutAtlasMinTier = ap.MinTier.Value;
            _hideoutAtlasMaxTier = ap.MaxTier.Value;
            _hideoutAtlasRunUnique = ap.RunUniqueMaps.Value;
            _hideoutAtlasMapTab = ap.MapStashTabName.Value ?? "";

            // ── Atlas Progression Target Resolution ───────────────────────────
            AtlasCraftConfig? atlasCraft = null;
            if (atlasEnabled && _atlasFallbackActive)
            {
                // Re-check Atlas eligibility on every hideout cycle after a fallback map run
                // in case new maps or crafting orbs dropped during the run.
                _atlasFallbackActive = false;
                _atlas.ClearCurrencyBlockedBands();
            }
            if (atlasEnabled && !_atlasFallbackActive)
            {
                if (_atlasRunPendingVerify)
                {
                    _atlasRunPendingVerify = false;
                    _atlas.VerifyLastRunCompletion(ctx.Game, ap, ctx.Log);
                }

                var atlasTarget = _atlas.SelectOrKeepTarget(ctx.Game, ctx.Settings, ctx.MapDatabase, out string atlasReason, ctx.Log);
                if (atlasTarget != null)
                {
                    atlasCraft = _atlas.BuildCraftConfig(atlasTarget, ctx.Settings);
                    ctx.Log($"[Atlas] {atlasReason}");
                }
                else if (_atlas.LastTotalTrackableNodes == 0)
                {
                    // AtlasNodes data hasn't finished streaming in yet — wait cleanly instead of stopping or falling back
                    Status = $"Atlas loading: {atlasReason}";
                    return;
                }
                else if (!ctx.Settings.Running.Value)
                {
                    // Bot is paused at startup (game/Atlas data may still be loading) — don't latch fallback yet
                    Status = $"Atlas waiting: {atlasReason}";
                    return;
                }
                else if (ap.FallbackToRegularFarm.Value)
                {
                    _atlasFallbackActive = true;
                    ctx.Log($"[Atlas] {atlasReason} — falling back to regular farm plan '{_activePlan?.Name}'");
                }
                else
                {
                    ctx.Log($"[Atlas] {atlasReason} — stopping bot (FallbackToRegularFarm=false)");
                    ctx.Settings.Running.Value = false;
                    Status = $"Atlas stopped: {atlasReason}";
                    return;
                }
            }

            // ── Build the per-stash-trip withdrawal list ──────────────────────
            //
            // BATCH model: pull enough consumables for ~20 runs in one trip so we
            // don't spend half our time round-tripping to stash. Every entry below
            // counts CURRENT inventory and only withdraws the deficit, so a partially-
            // stocked inventory just tops up.
            //
            // PATH TRANSLATION: the user's MapDevice slots store display names
            // ("Divination Scarab of The Cloister"). Entity paths use suffixes
            // ("ScarabDivinationCardsNew1"). ScarabDatabase translates one to the
            // other; without this, every scarab withdrawal silently fails because
            // the substring match on entity path never hits.
            const int RunsPerStashTrip = 20;
            var displayNames = atlasCraft != null ? new List<string>() : ctx.Settings.MapDevice.ActiveSlots();
            var resolvedScarabPaths = new List<string>();
            var withdrawals = new List<(string PathSubstring, int Count)>();

            // De-dupe slot entries by resolved path.
            // PoE 3.30 removed Scarabs (replaced by Threads of Creation that persist
            // in the Map Device UI and draw directly from Stash). Skip legacy scarabs
            // and 3.30 Threads here so old configs never stall hideout withdrawals.
            var perPathPerRun = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var displayName in displayNames)
            {
                if (Systems.ScarabDatabase.IsLegacyRemovedScarab(displayName))
                {
                    ctx.Log($"[WaveFarm] Skipping legacy 3.30-removed scarab slot '{displayName}'");
                    continue;
                }
                if (Systems.ScarabDatabase.IsThread(displayName))
                {
                    ctx.Log($"[WaveFarm] Skipping '{displayName}' withdrawal — PoE 3.30 Threads persist in Map Device and draw from Stash");
                    continue;
                }
                var path = ResolveScarabPath(displayName);
                resolvedScarabPaths.Add(path);
                perPathPerRun[path] = perPathPerRun.GetValueOrDefault(path) + 1;
            }
            foreach (var (path, perRun) in perPathPerRun)
                withdrawals.Add((path, perRun * RunsPerStashTrip));

            // Maps: withdraw 3 ready maps when batch-stashing (StashItemThreshold > 1) so we skip
            // unnecessary stash visits between maps; otherwise strictly 1 map per run.
            int mapsToWithdraw = ctx.Settings.Run.StashItemThreshold.Value > 1 ? 3 : 1;
            withdrawals.Add(("Maps/MapKey", mapsToWithdraw));

            // Portal scrolls — single stack covers a session. PoE1 path:
            // Metadata/Items/Currency/CurrencyPortal
            withdrawals.Add(("CurrencyPortal", 20));

            // Map crafting consumables: always keep Exalted & Vaal stocked in inventory when enabled
            if (atlasCraft == null && ctx.Settings.MapRolling.UseExaltedOrbs.Value)
                withdrawals.Add(("CurrencyAddModToRare", 10));
            if (atlasCraft == null && ctx.Settings.MapRolling.UseVaalOrbs.Value)
                withdrawals.Add(("CurrencyCorrupt", 10));

            // Harvest 3.30 Sacred Flora crafting orbs: always protect configured stocks from being
            // stashed while Harvest crafting is enabled, and auto-withdraw when enabled.
            var harvest = ctx.Settings.Mechanics.Harvest;
            var harvestOrbTargets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool harvestCraftingEnabled = !string.Equals(harvest.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase)
                                          && harvest.CraftSacredFlora.Value;
            if (harvestCraftingEnabled)
            {
                if (harvest.WisdomStock.Value > 0)
                {
                    harvestOrbTargets["CurrencyIdentification"] = harvest.WisdomStock.Value;
                    if (harvest.AutoWithdrawCurrency.Value)
                        withdrawals.Add(("CurrencyIdentification", harvest.WisdomStock.Value));
                }
                if (harvest.ScouringStock.Value > 0)
                {
                    harvestOrbTargets["CurrencyConvertToNormal"] = harvest.ScouringStock.Value;
                    if (harvest.AutoWithdrawCurrency.Value)
                        withdrawals.Add(("CurrencyConvertToNormal", harvest.ScouringStock.Value));
                }
                if (harvest.AlchemyStock.Value > 0)
                {
                    harvestOrbTargets["CurrencyUpgradeToRare"] = harvest.AlchemyStock.Value;
                    if (harvest.AutoWithdrawCurrency.Value)
                        withdrawals.Add(("CurrencyUpgradeToRare", harvest.AlchemyStock.Value));
                }
                if (harvest.ChaosStock.Value > 0)
                {
                    harvestOrbTargets["CurrencyRerollRare"] = harvest.ChaosStock.Value;
                    if (harvest.AutoWithdrawCurrency.Value)
                        withdrawals.Add(("CurrencyRerollRare", harvest.ChaosStock.Value));
                }
            }

            ctx.Log($"[WaveFarm] Stash trip: {withdrawals.Count} entries, supply tab='{stash.MappingSuppliesTabName.Value}'");
            foreach (var (p, c) in withdrawals)
                ctx.Log($"[WaveFarm]   want {c}× '{p}'");

            // Build the "keep in inventory" filter: every withdrawal entry's path
            // becomes a keep-keyword. Without this the StashSystem deposits ALL
            // inventory contents (including the maps/scarabs/portals we just pulled)
            // into the dump tab the moment storing kicks in.
            var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, _) in withdrawals)
                keepPaths.Add(path);
            // Also explicit broad categories in case a withdrawal path is more
            // specific than the inventory item path (e.g. plan-specific scarab).
            keepPaths.Add("Maps/MapKey");
            keepPaths.Add("Metadata/Items/Scarabs/");
            keepPaths.Add("CurrencyPortal");

            Func<ExileCore.PoEMemory.MemoryObjects.ServerInventory.InventSlotItem, bool> stashFilter = item =>
            {
                var entity = item.Item;
                var path = entity?.Path;
                if (path == null) return true;

                // Quest items cannot be stashed — always skip.
                if (path.Contains("QuestItems", StringComparison.OrdinalIgnoreCase))
                    return false;

                // Maps:
                //   - Atlas Progression mode: keep ONLY the single best matching non-bricked map
                //     for the active Atlas target; stash Vaal-bricked, wrong-tier, or extra maps.
                //   - Regular farm mode: keep AT MOST ONE identified non-Unique map (highest tier).
                if (path.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase) ||
                    entity!.TryGetComponent<ExileCore.PoEMemory.Components.MapKey>(out _))
                {
                    if (atlasCraft != null)
                    {
                        var bestAtlas = Systems.StashSystem.FindBestAtlasInventoryMap(ctx.Game, atlasCraft, requireNotBricked: true);
                        long keepAddr = bestAtlas?.Entity.Address ?? 0;
                        return keepAddr == 0 || entity!.Address != keepAddr;
                    }

                    if (!Systems.StashSystem.IsUsableMap(entity))
                        return true; // STASH — preserve Unique / unidentified maps safely

                    var invMaps = Systems.StashSystem.GetUsableInventoryMaps(ctx.Game);
                    var modChecker = new Systems.MapModChecker(ctx.Settings.MapRolling.DangerousMapMods.Value ?? "");
                    bool reqMirror = ctx.Settings.MapRolling.RequireDeliriumMirror.Value;
                    long bestUsableAddr = 0;
                    int bestTier = -1;
                    int bestScore = -1;
                    foreach (var m in invMaps)
                    {
                        bool corr = Systems.StashSystem.IsCorruptedItem(m.Entity);
                        bool hasM = m.Entity.TryGetComponent<ExileCore.PoEMemory.Components.Mods>(out var mm);
                        bool isId = hasM && mm!.Identified;
                        bool isRare = hasM && mm!.ItemRarity == ExileCore.Shared.Enums.ItemRarity.Rare;
                        bool safe = isId && modChecker.IsSafe(m.Entity);
                        if (reqMirror)
                        {
                            if (corr || Systems.MapModChecker.IsMirroredMap(m.Entity) || Systems.MapModChecker.HasMapInfluence(m.Entity) || Systems.MapModChecker.IsDeliriousMap(m.Entity))
                                continue;
                            bool hasMirrorMod = isId && isRare && safe && Systems.MapModChecker.HasDeliriumMirrorMod(m.Entity);
                            bool preserveOnly = ctx.Settings.MapRolling.PreserveExistingMapMods.Value;
                            if (preserveOnly && !hasMirrorMod) continue;
                            int mScore = hasMirrorMod ? 10 : (safe && isRare ? 5 : 2);
                            if (bestUsableAddr == 0 || mScore > bestScore || (mScore == bestScore && m.Tier > bestTier))
                            {
                                bestUsableAddr = m.Entity.Address;
                                bestTier = m.Tier;
                                bestScore = mScore;
                            }
                            continue;
                        }
                        bool readyCorr = corr && Systems.StashSystem.IsReadyCorruptedMap(
                            m.Entity, m.Tier, ctx.Settings.MapRolling.DangerousMapMods.Value ?? "",
                            ctx.Settings.MapRolling.AllowUnidentifiedCorrupted.Value);
                        if (corr && !readyCorr) continue; // never keep bricked corrupted maps over clean ones
                        bool safeRare = isId && isRare && safe;
                        int score = readyCorr ? 3 : (safeRare ? 2 : 1);
                        if (bestUsableAddr == 0 || m.Tier > bestTier || (m.Tier == bestTier && score > bestScore))
                        {
                            bestUsableAddr = m.Entity.Address;
                            bestTier = m.Tier;
                            bestScore = score;
                        }
                    }
                    return bestUsableAddr == 0 || entity!.Address != bestUsableAddr;
                }

                // Harvest crafting orbs: keep only enough stacks (largest first) to satisfy the
                // configured target stock so extra looted Chaos/Alch/Scouring/Wisdom stacks still
                // get deposited cleanly into stash instead of filling the inventory.
                // Never treat currency Shards (Alchemy Shard / Scroll Fragment) as crafting orbs!
                if (!path.Contains("Shard", StringComparison.OrdinalIgnoreCase))
                foreach (var (orbKey, targetStock) in harvestOrbTargets)
                {
                    if (!path.Contains(orbKey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var invItems = Systems.StashSystem.GetInventorySlotItems(ctx.Game);
                    if (invItems == null) return false;

                    var matching = new List<(long Addr, int Size)>();
                    foreach (var slot in invItems)
                    {
                        var slotEntity = slot.Item;
                        if (slotEntity?.Path?.Contains(orbKey, StringComparison.OrdinalIgnoreCase) != true)
                            continue;
                        int sz = 1;
                        if (slotEntity.TryGetComponent<ExileCore.PoEMemory.Components.Stack>(out var st) && st.Size > 0)
                            sz = st.Size;
                        matching.Add((slotEntity.Address, sz));
                    }

                    // Deterministic order: largest stacks first, then lowest address.
                    matching.Sort((a, b) =>
                    {
                        int cmp = b.Size.CompareTo(a.Size);
                        return cmp != 0 ? cmp : a.Addr.CompareTo(b.Addr);
                    });

                    int keptUnits = 0;
                    bool keepThisSlot = false;
                    foreach (var m in matching)
                    {
                        if (keptUnits >= targetStock && keptUnits > 0)
                            break;
                        if (m.Addr == entity!.Address)
                            keepThisSlot = true;
                        keptUnits += m.Size;
                    }
                    return !keepThisSlot; // false = KEEP, true = STASH excess stack
                }

                foreach (var keep in keepPaths)
                    if (path.Contains(keep, StringComparison.OrdinalIgnoreCase))
                        return false; // KEEP — don't stash
                return true;          // stash this loot item
            };

            // Map filter: if user picked a specific map name, the device's named-map
            // flow handles it via TargetMapName. Plan-driven flow uses _ => true so
            // any in-stash map matches as a fallback.
            var targetMapName = atlasCraft != null ? atlasCraft.TargetMapName : ctx.Settings.Farming.MapName.Value;

            _hideoutFlow.Start(
                mapFilter: _ => true,
                stashItemFilter: stashFilter,
                targetMapName: string.IsNullOrWhiteSpace(targetMapName) ? null : targetMapName,
                minMapTier: atlasCraft != null ? atlasCraft.TargetNodeBaseTier : ctx.Settings.MapRolling.MinMapTier.Value,
                // Tells MapDevice to look in player INVENTORY for the map (not just
                // the device's stash panel) when the named-flow can't find it in
                // stash. Required because we just withdrew the maps to inventory
                // — they're not in the device's view anymore.
                inventoryFragmentPath: "Maps/MapKey",
                stashItemThreshold: ctx.Settings.Run.StashItemThreshold.Value,
                dumpTabName:     string.IsNullOrWhiteSpace(stash.DumpTabName.Value)
                                    ? null : stash.DumpTabName.Value,
                resourceTabName: string.IsNullOrWhiteSpace(stash.MappingSuppliesTabName.Value)
                                    ? null : stash.MappingSuppliesTabName.Value,
                withdrawList: withdrawals,
                // After map insertion, ctrl+click each of these into device slots
                // before pressing activate. Use resolved paths so the substring
                // match against inventory entity paths actually works.
                scarabPaths: resolvedScarabPaths.Count > 0 ? resolvedScarabPaths : null,
                craftMaps: true,
                dangerousMapMods: atlasCraft != null ? atlasCraft.DangerousModsCsv : ctx.Settings.MapRolling.DangerousMapMods.Value,
                backupDumpTabs: string.IsNullOrWhiteSpace(stash.BackupDumpTabs.Value)
                                    ? null : stash.BackupDumpTabs.Value,
                minMapQuantity: atlasCraft != null ? 0 : ctx.Settings.MapRolling.MinMapQuantity.Value,
                useChisels: atlasCraft != null ? false : ctx.Settings.MapRolling.UseChisels.Value,
                useVaalOrbs: atlasCraft != null ? false : ctx.Settings.MapRolling.UseVaalOrbs.Value,
                allowUnidentifiedCorrupted: atlasCraft != null ? false : ctx.Settings.MapRolling.AllowUnidentifiedCorrupted.Value,
                atlasCraft: atlasCraft);

            Status = atlasCraft != null
                ? $"[Atlas] Preparing {atlasCraft.TargetMapName} (T{atlasCraft.TargetNodeBaseTier})"
                : "Hideout — preparing next run";
        }

        /// <summary>
        /// Translate a scarab display name (what the user sees and what the plan
        /// declares — e.g. "Divination Scarab of The Cloister") into the path
        /// suffix that appears in entity metadata paths (e.g. "ScarabDivinationCardsNew1").
        /// Falls back to the original string if the lookup misses, on the assumption
        /// the user typed a raw path substring directly.
        /// </summary>
        private static string ResolveScarabPath(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName)) return displayName;
            return Systems.ScarabDatabase.NameToPath.TryGetValue(displayName, out var pathSuffix)
                ? pathSuffix
                : displayName;
        }

        private void TickHideout(BotContext ctx)
        {
            // Drive the InteractionSystem state machine. Without this, anything that
            // uses ctx.Interaction (map device portal entry, NPC clicks, etc.) starts
            // an interaction but never advances — bot stays stuck on the initial
            // "Interacting: ..." status forever. Other modes (Boss/Sim/Lab/Heist)
            // tick this in their own main loop; WaveFarm's hideout path needs it too.
            ctx.Interaction.Tick(ctx.Game);

            if (!_hideoutFlow.IsActive)
            {
                StartHideoutFlow(ctx);
                return;
            }

            var signal = _hideoutFlow.Tick(ctx);
            Status = _hideoutFlow.Status;

            switch (signal)
            {
                case HideoutSignal.PortalTimeout:
                    ctx.Log("[WaveFarm] Portal timeout — retrying hideout flow");
                    StartHideoutFlow(ctx);
                    break;
                case HideoutSignal.AtlasMapBricked:
                    ctx.Log($"[Atlas] Map bricked ({_hideoutFlow.LastAtlasCraftReason}) — fetching replacement copy");
                    _atlas.RecordCraftBrick(ctx.Log);
                    StartHideoutFlow(ctx);
                    break;
                case HideoutSignal.AtlasMissingCurrency:
                    ctx.Log($"[Atlas] Missing crafting currency ({_hideoutFlow.LastAtlasCraftReason}) — adjusting tier/fallback");
                    _atlas.RecordMissingCurrencyForActiveBand(_hideoutFlow.LastAtlasCraftReason, ctx.Log);
                    StartHideoutFlow(ctx);
                    break;
                case HideoutSignal.AtlasNoSuitableMap:
                    ctx.Log($"[Atlas] No suitable map ({_hideoutFlow.LastAtlasCraftReason}) — selecting next eligible target");
                    _atlas.RecordLaunchFailure(_hideoutFlow.LastAtlasCraftReason, ctx.Log);
                    StartHideoutFlow(ctx);
                    break;
                case HideoutSignal.AtlasMapDeviceFailed:
                    ctx.Log($"[Atlas] Map device launch failed ({_hideoutFlow.LastMapDeviceFailure}) — retrying or advancing target");
                    _atlas.RecordLaunchFailure(_hideoutFlow.LastMapDeviceFailure, ctx.Log);
                    StartHideoutFlow(ctx);
                    break;
            }
        }

        // ══════════════════════════════════════════════════════════════
        // In map
        // ══════════════════════════════════════════════════════════════

        private void InitMapState(BotContext ctx, ExileCore.GameController gc)
        {
            _phase = WaveFarmPhase.InMap;
            _mapCompleted = false;
            _portalKeyPressed = false;
            _portalRetryCount = 0;
            _portalClickAttempts = 0;
            _portalClickStartedAt = DateTime.MinValue;
            _exitLootSweepStartedAt = DateTime.MinValue;
            _hasLastInMapPlayerPos = false;
            _entranceGridPos = ModeHelpers.FindNearestPortal(gc)?.GridPosNum
                               ?? FindPortalIconGridPos(gc)
                               ?? gc.Player?.GridPosNum;
            _portalSearchVisitedRegions.Clear();
            _portalSearchStartedAt = DateTime.MinValue;
            _portalSearchTarget = null;

            var curMapHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
            bool isNewMapInstance = curMapHash != 0 && curMapHash != _activeMapHash;
            if (isNewMapInstance)
            {
                _activeMapHash = curMapHash;
                _deathsThisMap = 0;
            }

            _wave.Initialize(_activePlan!, preserveBossTracking: !isNewMapInstance);
            _activePlan!.Reset();

            // Guarantee Map Boss kill during Atlas Progression runs so Atlas bonus is credited,
            // and rush straight to the boss skipping all league mechanics (even if restarted mid-map)!
            bool isAtlasRun = IsAtlasProgressionEnabled(ctx)
                              && !_atlasFallbackActive;
            _wave.ForceBossCompletion = isAtlasRun;
            _wave.AtlasBossRush = isAtlasRun;
            if (isAtlasRun)
            {
                if (_atlas.HasActiveTarget)
                {
                    _atlasRunPendingVerify = true;
                    ctx.Log($"[Atlas] Map run active for '{_atlas.ActiveTarget!.MapName}' (T{_atlas.ActiveTarget.BaseTier}) — AtlasBossRush=ON (skip all mechanics, rush boss)");
                }
                else
                {
                    ctx.Log($"[Atlas] Resumed mid-map '{gc.Area?.CurrentArea?.Name}' — AtlasBossRush=ON (skip all mechanics, rush boss)");
                }
            }

            // Enable combat
            ModeHelpers.EnableDefaultCombat(ctx);

            // Initialize exploration (preserve cached progress & restored mechanics on portal re-entry into same map)
            var pfGrid = gc.IngameState?.Data?.RawPathfindingData;
            var tgtGrid = gc.IngameState?.Data?.RawTerrainTargetingData;
            bool restoredFromCache = ctx.Exploration.IsInitialized
                && ctx.Exploration.ActiveBlobCoverage > 0.02f;
            if (pfGrid != null && gc.Player != null)
            {
                if (!restoredFromCache)
                {
                    var playerPos = gc.Player.GridPosNum;
                    var blinkRange = ctx.Settings.Build.BlinkRange.Value;
                    ctx.Exploration.Initialize(pfGrid, tgtGrid, playerPos, blinkRange);
                }
                var spawnPos = gc.Player.GridPosNum;
                _wave.ClearPlan.Initialize(ctx, spawnPos, ShouldRushBossExplore(ctx));
            }

            if (!restoredFromCache)
                ctx.Mechanics.Reset();
            // Always reset per-map input/loot telemetry on every fresh map init so cached re-entries
            // never repeat stale MouseYield=2x(5,0s) numbers from a previous run.
            _wave.ResetMapTelemetry(ctx);
            ctx.Loot.ClearFailed();

            Status = isAtlasRun ? "In map — Atlas Boss Rush" : "In map — wave farming";
            ctx.Log($"[WaveFarm] Map initialized: {gc.Area?.CurrentArea?.Name}");
        }

        /// <summary>
        /// Use ClearPlan's outward boss-oriented frontier during Atlas Boss Rush or whenever PrioritizeBossCompletion
        /// is enabled. WaveTick's readyForBossEncounter still guarantees we complete spotted Augury/Harvest/Strongboxes
        /// and reach MinCoverage (~68%) along the outward sweep instead of grinding empty spawn corners to 98-100%.
        /// </summary>
        private bool ShouldRushBossExplore(BotContext ctx)
        {
            if (_wave.AtlasBossRush) return true;
            return ctx.Settings.Farming.PrioritizeBossCompletion.Value;
        }

        private static bool IsLabyrinthTrialArea(string? areaName) =>
            !string.IsNullOrEmpty(areaName) &&
            (areaName.StartsWith("Trial of ", StringComparison.OrdinalIgnoreCase) ||
             areaName.Contains("LabyrinthTrial", StringComparison.OrdinalIgnoreCase));

        private bool TryEscapeLabyrinthTrial(BotContext ctx, ExileCore.GameController gc)
        {
            var areaName = gc.Area?.CurrentArea?.Name;
            if (!IsLabyrinthTrialArea(areaName))
                return false;

            // Blacklisted Labyrinth Trial side-area: Portal Scrolls (F) are disabled here!
            // Immediately walk to & click the LabyrinthTrialPortal exit back to the parent map.
            Entity? exitPortal = null;
            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (e == null || !e.IsValid || !e.IsTargetable) continue;
                if (e.Type == ExileCore.Shared.Enums.EntityType.AreaTransition &&
                    (e.Path?.Contains("LabyrinthTrialPortal", StringComparison.OrdinalIgnoreCase) == true ||
                     (!string.IsNullOrEmpty(e.RenderName) &&
                      !e.RenderName.StartsWith("Trial of ", StringComparison.OrdinalIgnoreCase))))
                {
                    exitPortal = e;
                    break;
                }
            }

            if (exitPortal != null)
            {
                float dist = exitPortal.DistancePlayer;
                if (dist > 20f)
                {
                    if (!ctx.Navigation.IsNavigating ||
                        Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, exitPortal.GridPosNum) > 10f)
                        ctx.Navigation.NavigateTo(gc, exitPortal.GridPosNum);
                    ctx.Navigation.Tick(gc);
                    Status = $"Blacklisted Trial — returning to map ({dist:F0}g)";
                }
                else
                {
                    if (ctx.Navigation.IsNavigating)
                        ctx.Navigation.Stop(gc);
                    ModeHelpers.ClickEntity(gc, exitPortal, ref _lastClickTime);
                    Status = "Blacklisted Trial — exiting back to map";
                }
                return true;
            }

            if (_entranceGridPos.HasValue)
            {
                float d = Vector2.Distance(gc.Player.GridPosNum, _entranceGridPos.Value);
                if (d > 18f)
                {
                    if (!ctx.Navigation.IsNavigating)
                        ctx.Navigation.NavigateTo(gc, _entranceGridPos.Value);
                    ctx.Navigation.Tick(gc);
                    Status = $"Blacklisted Trial — walking to exit ({d:F0}g)";
                    return true;
                }
            }
            return true;
        }

        private void TickInMap(BotContext ctx)
        {
            // Self-rescue: if we ever land inside a blacklisted Labyrinth Trial ("Trial of ..."),
            // immediately exit back to the parent map via LabyrinthTrialPortal instead of farming or pressing F!
            if (TryEscapeLabyrinthTrial(ctx, ctx.Game))
                return;

            // Continuous sub-zone detection — the one-shot check at hash-change can
            // miss SekhemaPortal if entities near portals haven't streamed in yet
            // (documented: ~3s post-transition). If EITHER signal ever shows up, we
            // are in a mirage/wish sub-zone. This is a LATCHING check: once true,
            // it stays true until the hash-change handler flips us back on return
            // to the parent map. Portal-scroll exit is never allowed when this is set.
            RefreshSubZoneSignals(ctx, ctx.Game);

            // Keep danger zones updated — prevents clicking loot near exit portals & blacklisted Labyrinth Trials
            ctx.Interaction.DangerZones.Clear();
            if (_isInSubZone && _exitPortalGridPos.HasValue)
                ctx.Interaction.DangerZones.Add(_exitPortalGridPos.Value);
            foreach (var t in ctx.Entities.AreaTransitions)
            {
                if (t != null && t.IsValid && InteractionSystem.IsBlacklistedTrialEntity(t))
                    ctx.Interaction.DangerZones.Add(t.GridPosNum);
            }

            // Detect genuine same-zone teleport across a Boss Arena AreaTransition
            // (disconnected terrain blob on the SAME zone hash, e.g. Marshes Arena).
            // Allow up to 4s when jumpDist > 150g so brief PoE teleport stutters (>500ms)
            // never miss EnterNewBlob and leave us stuck in blob #0 inside the Boss Arena.
            var playerPos = ctx.Game.Player.GridPosNum;
            var nowPos = DateTime.Now;
            if (_hasLastInMapPlayerPos && ctx.Exploration.IsInitialized)
            {
                double dtMs = (nowPos - _lastInMapPosAt).TotalMilliseconds;
                float jumpDist = Vector2.Distance(_lastInMapPlayerPos, playerPos);
                bool isArenaTeleport = jumpDist > 125f &&
                    ((dtMs > 0 && dtMs <= 500) || (dtMs > 0 && dtMs <= 4000 && jumpDist > 165f)) &&
                    !ctx.Exploration.SnapToActiveBlob(playerPos, 18f).HasValue;
                if (isArenaTeleport)
                {
                    var pfGrid = ctx.Game.IngameState?.Data?.RawPathfindingData;
                    var tgtGrid = ctx.Game.IngameState?.Data?.RawTerrainTargetingData;
                    if (pfGrid != null)
                    {
                        int prevBlob = ctx.Exploration.ActiveBlobIndex;
                        int newBlob = ctx.Exploration.EnterNewBlob(pfGrid, tgtGrid, playerPos,
                            ctx.Settings.Build.BlinkRange.Value);
                        if (newBlob >= 0 && newBlob != prevBlob)
                        {
                            ctx.Navigation.Stop(ctx.Game);
                            ctx.Interaction.Cancel(ctx.Game);
                            if (ctx.Mechanics.ActiveMechanic != null && ctx.Mechanics.ActiveMechanic.IsRepeatable)
                            {
                                ctx.Log($"[WaveFarm] Yielding active mechanic '{ctx.Mechanics.ActiveMechanic.Name}' on terrain blob change #{prevBlob} -> #{newBlob}");
                                ctx.Mechanics.YieldActive();
                            }
                            ctx.Combat.ClearUnreachable();
                            ctx.Entities.Rebuild(ctx.Game.EntityListWrapper.OnlyValidEntities);
                            ctx.ThreatMap.Initialize(pfGrid);
                            ctx.ThreatMap.RebuildFromEntities(ctx.Entities.Monsters);
                            _wave.OnEnteredNewBlob(ctx, playerPos, newBlob);
                            string blobLabel = _wave.InBossArena ? "Boss Arena" : (newBlob == 0 ? "Main Map" : "Sub-blob");
                            ctx.Log($"[WaveFarm] Entered new terrain blob #{newBlob} ({blobLabel}) from blob #{prevBlob} at ({playerPos.X:F0},{playerPos.Y:F0}), jump={jumpDist:F0}g in {dtMs:F0}ms");
                        }
                    }
                }
            }
            _lastInMapPlayerPos = playerPos;
            _lastInMapPosAt = nowPos;
            _hasLastInMapPlayerPos = true;

            // Update exploration
            ctx.Exploration.Update(playerPos);

            // Sync sub-zone state so WaveTick knows whether a safety portal before Boss is legal
            _wave.IsInSubZone = _isInSubZone;

            // Mid-map early Delirium fog termination monitor (Active -> Ended before Map Boss dies):
            // Hold position for dynamic reward explosion (5-8s + quiet window), Z-reset labels, and sweep drops!
            if (!_isInSubZone)
            {
                var deliriumMech = ctx.Mechanics.GetMechanic<Mechanics.DeliriumMechanic>();
                if (deliriumMech != null && deliriumMech.TickMidMapFogMonitor(
                    ctx,
                    scanAndLootTick: c => TickSpecialTrackedLoot(c),
                    hasPendingOrNearbyLoot: c =>
                    {
                        if (c.Interaction.IsBusy || _specialLootTracker.HasPending) return true;
                        c.Loot.Scan(c.Game);
                        return c.Loot.HasLootNearby;
                    }))
                {
                    Status = deliriumMech.Status;
                    return;
                }
            }

            // Wave tick — returns true when map is done
            bool done = _wave.Tick(ctx);
            Status = _wave.Status;

            if (done)
            {
                // TODO: Ritual shop — open shop, buy items with accumulated tribute, then exit.
                // For now, skip straight to exit. Uncomment when shop purchasing is implemented.
                // if (HasRitualTribute(ctx)) { _phase = WaveFarmPhase.RitualShop; return; }

                // Final sub-zone re-check right before we commit to an exit path.
                // Even with the per-tick refresh above, re-verify now: pressing a
                // portal scroll inside a mirage zone is catastrophic (the scroll
                // does nothing, we get stuck). This is cheap and authoritative.
                RefreshSubZoneSignals(ctx, ctx.Game);
                ModeHelpers.CancelAllSystems(ctx);

                if (_isInSubZone)
                {
                    // Sub-zone complete — exit via SekhemaPortal back to parent map
                    _phase = WaveFarmPhase.ExitMap;
                    _portalKeyPressed = true; // Skip portal key — we use SekhemaPortal instead
                    _portalKeyTime = DateTime.Now;
                    Status = "Sub-zone complete — finding exit portal";
                    ctx.Log("[WaveFarm] Sub-zone map done (ritual shop: skipped), looking for SekhemaPortal");
                }
                else
                {
                    _phase = WaveFarmPhase.ExitMap;
                    _portalKeyPressed = false;
                    _portalRetryCount = 0;
                    _portalClickStartedAt = DateTime.MinValue;
                    _exitLootSweepStartedAt = DateTime.MinValue;
                    bool bossKilled = _wave.BossKilled;
                    // Intentional ExitMap after exhausting the map/boss — mark completed so Hideout
                    // never treats our own exit as an accidental portal return and loops back in.
                    _mapCompleted = true;
                    _wave.LogMapTelemetry(ctx, "MapEnd");
                    Status = bossKilled ? $"Map Complete ({_wave.KilledBossSummary}) — exiting" : "Map ended (no boss confirmed) — exiting";
                    ctx.Log(bossKilled
                        ? $"[WaveFarm] MAP COMPLETE! Boss killed: {_wave.KilledBossSummary} (cov={ctx.Exploration.ActiveBlobCoverage:P0}) — opening portal"
                        : $"[WaveFarm] Map exiting WITHOUT confirmed boss kill (cov={ctx.Exploration.ActiveBlobCoverage:P0}) — opening portal");
                }
            }
        }

        // ══════════════════════════════════════════════════════════════
        // Exit map
        // ══════════════════════════════════════════════════════════════

        private void TickExitMap(BotContext ctx, ExileCore.GameController gc)
        {
            // Safety guard: if we are already physically in Hideout or Town while still in ExitMap,
            // immediately hand off to OnAreaChanged so we can never stall clicking Hideout portals.
            var curArea = gc.Area?.CurrentArea;
            if (curArea != null && (curArea.IsHideout || curArea.IsTown))
            {
                _lastAreaName = curArea.Name ?? "";
                _lastZoneHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
                OnAreaChanged(ctx, _lastAreaName);
                return;
            }

            // Keep emergency Life/Mana flasks active while opening/clicking exit portal
            ctx.Combat.TickFlasks(gc, ctx.Settings.Build, emergencyOnly: true);

            // Never spam F (Portal Scroll) inside a blacklisted Labyrinth Trial — exit via LabyrinthTrialPortal!
            if (TryEscapeLabyrinthTrial(ctx, gc))
                return;

            // Last-chance sub-zone check before touching the portal key. Pressing a
            // portal scroll in a mirage zone does nothing and leaves us stuck; a
            // live re-check here closes the final window where _isInSubZone could
            // be stale (e.g. if we somehow reached ExitMap phase without an InMap
            // tick detecting it first).
            RefreshSubZoneSignals(ctx, gc);

            // Sub-zone exit: find and click SekhemaPortal (exit back to parent map)
            if (_isInSubZone)
            {
                TickExitSubZone(ctx, gc);
                return;
            }

            // Defend if monsters are right on top of us while trying to open/click the exit portal
            ctx.Combat.SuppressTargetedSkills = false;
            ctx.Combat.Tick(ctx);
            if (ctx.Combat.InCombat && ctx.Combat.NearestMonsterPos.HasValue &&
                Vector2.Distance(gc.Player.GridPosNum, ctx.Combat.NearestMonsterPos.Value) <= 28f)
            {
                if (!ctx.Combat.IsChanneling)
                    ctx.Navigation.MoveToward(gc, ctx.Combat.NearestMonsterPos.Value);
                Status = $"Clearing nearby threat before exit ({ctx.Combat.NearbyMonsterCount})";
                return;
            }

            // CRITICAL Delirium post-boss trigger: NEVER open exit portal while Delirium fog is active!
            // Click >> (End Delirium Encounter), wait for the 100-220+ Splinter/Orb reward explosion,
            // refresh stacked labels (Z), and sweep all valuable drops BEFORE casting Portal.
            var deliriumMech = ctx.Mechanics.GetMechanic<Mechanics.DeliriumMechanic>();
            if (!_portalKeyPressed && deliriumMech != null &&
                deliriumMech.TickPostBossEndAndLoot(
                    ctx,
                    scanAndLootTick: c => TickSpecialTrackedLoot(c),
                    hasPendingOrNearbyLoot: c =>
                    {
                        if (c.Interaction.IsBusy || _specialLootTracker.HasPending) return true;
                        c.Loot.Scan(c.Game);
                        return c.Loot.HasLootNearby;
                    }))
            {
                Status = "Delirium: ending fog & sweeping reward explosion";
                return;
            }

            // Always sweep late drops right BEFORE casting Portal AND while waiting for/before
            // clicking the portal (capped at 12s so an unreachable label can never stall exit forever).
            if (TrySweepLateExitLoot(ctx, gc))
                return;

            if (!_portalKeyPressed)
            {
                // Stop movement and release held keys cleanly before casting Portal so the key isn't interrupted
                if (ctx.Navigation.IsNavigating)
                    ctx.Navigation.Stop(gc);
                BotInput.StopMovement();
                if (BotInput.HasHeldKeys)
                    BotInput.ReleaseAllKeys();

                var portalKey = ctx.Settings.Run.PortalKey.Value.Key;
                if (BotInput.CanAct && BotInput.PressKey(portalKey))
                {
                    _portalKeyPressed = true;
                    _portalKeyTime = DateTime.Now;
                    _portalClickStartedAt = DateTime.MinValue;
                    Status = _portalRetryCount > 0 ? $"Opening portal (retry {_portalRetryCount})..." : "Opening portal...";
                }
                return;
            }

            // Wait for portal to appear then click it
            if ((DateTime.Now - _portalKeyTime).TotalSeconds < 1.5)
            {
                Status = "Waiting for portal...";
                return;
            }

            // Find nearest portal — distinguish freshly-cast local portal (<= 40g) from a
            // distant map-entrance portal (> 40g, off-screen). Never click an off-screen portal!
            var portal = ModeHelpers.FindNearestPortal(gc);
            if (portal != null && portal.DistancePlayer <= 40f)
            {
                if (!ctx.Settings.Farming.PrioritizeBossCompletion.Value || _wave.BossKilled)
                    _mapCompleted = true;
                if (_portalClickStartedAt == DateTime.MinValue)
                    _portalClickStartedAt = DateTime.Now;

                if (portal.DistancePlayer > 22f)
                {
                    ctx.Navigation.MoveToward(gc, portal.GridPosNum);
                    Status = $"Walking to portal ({portal.DistancePlayer:F0}g)...";
                }
                else
                {
                    if (ctx.Navigation.IsNavigating || BotInput.IsMovementActive || BotInput.HasHeldKeys)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        BotInput.StopMovement();
                        if (BotInput.HasHeldKeys)
                            BotInput.ReleaseAllKeys();
                        Status = "Settling before clicking portal...";
                        return;
                    }

                    // Alternate clicking the visible portal ground label and the 3D portal entity
                    // so neither an occluded label nor a crowded 3D hitbox can stall exit.
                    if (ModeHelpers.CanAct(_lastClickTime, 450f))
                    {
                        bool clicked = false;
                        if (_portalClickAttempts % 2 == 0)
                        {
                            var labelRect = FindPortalLabelRect(gc, portal.Id);
                            if (labelRect.HasValue)
                                clicked = BotInput.ClickLabel(gc, labelRect.Value);
                        }
                        if (!clicked)
                            clicked = BotInput.ClickEntity(gc, portal);
                        if (clicked)
                        {
                            _portalClickAttempts++;
                            _lastClickTime = DateTime.Now;
                        }
                    }
                    Status = "Clicking portal...";
                }

                // Safety: if clicking existing local portal failed for > 5s, ONLY press Escape when
                // a blocking UI panel is actually visible (never open the PoE Escape Menu on an empty screen!).
                // Otherwise take a short sidestep around the portal to clear overlapping entities/labels.
                if ((DateTime.Now - _portalClickStartedAt).TotalSeconds > 5.0)
                {
                    if (HasAnyBlockingUiOpen(gc))
                    {
                        BotInput.PressKey(System.Windows.Forms.Keys.Escape);
                        Status = "Portal click timed out — closing blocking UI";
                    }
                    else
                    {
                        double angle = (_portalRetryCount + 1) * 1.3;
                        var sidestep = portal.GridPosNum + new Vector2((float)Math.Cos(angle) * 10f, (float)Math.Sin(angle) * 10f);
                        ctx.Navigation.MoveToward(gc, sidestep);
                        Status = "Portal click timed out — sidestepping & retrying";
                    }
                    _portalClickStartedAt = DateTime.Now;
                    _portalRetryCount++;
                }
                return;
            }

            if ((DateTime.Now - _portalKeyTime).TotalSeconds > 3)
            {
                // Portal scroll didn't spawn a local portal — check if we're in a wish zone (no portals allowed).
                var exitBtn = FindWishZoneExitButton(gc);
                if (exitBtn?.IsVisible == true)
                {
                    _isInSubZone = true;
                    ctx.Log("[WaveFarm] Portal failed — wish zone exit button found, switching to sub-zone exit");
                    return;
                }

                foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (entity.Path != null && entity.Path.Contains("SekhemaPortal") && entity.IsTargetable)
                    {
                        _isInSubZone = true;
                        _exitPortalGridPos = entity.GridPosNum;
                        ctx.Log("[WaveFarm] Portal failed — SekhemaPortal found, switching to sub-zone exit");
                        return;
                    }
                }

                // If out of Portal Scrolls (still tried F once in case of Portal Gem), skip extra F retries
                bool hasPortalScrolls = StashSystem.CountInventoryItems(gc, "CurrencyPortal") > 0;
                if (!hasPortalScrolls && _portalRetryCount < 3)
                {
                    _portalRetryCount = 3;
                    ctx.Log("[WaveFarm] 0 Portal Scrolls in inventory and F opened no portal — walking to map entrance portal");
                }

                // Retry pressing Portal key up to 3 times before falling back to walking to entrance portal
                if (_portalRetryCount < 3)
                {
                    _portalRetryCount++;
                    _portalKeyPressed = false;
                    Status = $"No local portal — retrying ({_portalRetryCount}/3)";
                    ctx.Log($"[WaveFarm] No local portal after F (nearest={(portal != null ? $"{portal.DistancePlayer:F0}g" : "none")}) — retry {_portalRetryCount}/3");
                    return;
                }

                // Fallback (e.g. out of Portal Scrolls): walk to the distant entrance portal!
                if (portal != null)
                {
                    if (!ctx.Settings.Farming.PrioritizeBossCompletion.Value || _wave.BossKilled)
                        _mapCompleted = true;
                    if (!ctx.Navigation.IsNavigating)
                        ctx.Navigation.NavigateTo(gc, portal.GridPosNum);
                    ctx.Navigation.Tick(gc);
                    Status = $"Walking to entrance portal ({portal.DistancePlayer:F0}g)...";
                }
                else
                {
                    // Refresh entrance portal position from server minimap radar if available
                    var radarPortal = FindPortalIconGridPos(gc);
                    if (radarPortal.HasValue)
                    {
                        _entranceGridPos = radarPortal.Value;
                        _portalSearchTarget = null;
                    }

                    // If isolated inside Boss Arena without portal scrolls, take the non-"Arena" exit transition first
                    var arenaExit = _wave.InBossArena
                        ? ctx.Entities.AreaTransitions
                            .Where(t => t != null && t.IsValid && t.IsTargetable &&
                                (string.IsNullOrEmpty(t.RenderName) ||
                                 !t.RenderName.Contains("Arena", StringComparison.OrdinalIgnoreCase)))
                            .OrderBy(t => t.DistancePlayer)
                            .FirstOrDefault()
                        : null;
                    if (arenaExit != null)
                    {
                        if (arenaExit.DistancePlayer > 22f)
                            ctx.Navigation.MoveToward(gc, arenaExit.GridPosNum);
                        else
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                            ModeHelpers.ClickEntity(gc, arenaExit, ref _lastClickTime);
                        }
                        Status = $"No portal scrolls — exiting arena ({arenaExit.DistancePlayer:F0}g)...";
                    }
                    else if (_entranceGridPos.HasValue)
                    {
                        float distToEntrance = Vector2.Distance(gc.Player.GridPosNum, _entranceGridPos.Value);
                        if (distToEntrance <= 22f)
                        {
                            // Arrived at saved entrance pos (e.g. after mid-map HUD reload) and still no portal visible — sweep map to locate real entrance portal
                            ctx.Log($"[WaveFarm] No portal visible at saved entrance ({_entranceGridPos.Value.X:F0},{_entranceGridPos.Value.Y:F0}) — scanning map for entrance portal");
                            _entranceGridPos = null;
                            _portalSearchTarget = null;
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                        }
                        else
                        {
                            if (!ctx.Navigation.IsNavigating)
                                ctx.Navigation.NavigateTo(gc, _entranceGridPos.Value);
                            ctx.Navigation.Tick(gc);
                            Status = $"No portal scrolls — returning to entrance ({distToEntrance:F0}g)...";
                        }
                    }
                    else
                    {
                        // Sweep map regions until TownPortal entity or minimap radar spots the entrance portal
                        if (_portalSearchStartedAt == DateTime.MinValue)
                            _portalSearchStartedAt = DateTime.Now;
                        double searchElapsed = (DateTime.Now - _portalSearchStartedAt).TotalSeconds;
                        if (searchElapsed >= 35.0)
                        {
                            ctx.Log($"[WaveFarm] Entrance portal search reached {searchElapsed:F0}s cap — retrying portal key & resetting search");
                            _portalSearchStartedAt = DateTime.MinValue;
                            _portalSearchVisitedRegions.Clear();
            _portalSearchStartedAt = DateTime.MinValue;
                            _portalSearchTarget = null;
                            _portalRetryCount = 0;
                            _portalKeyPressed = false;
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                            Status = "Portal search timeout — retrying F";
                            return;
                        }
                        var playerPos = gc.Player.GridPosNum;
                        if (!_portalSearchTarget.HasValue ||
                            Vector2.Distance(playerPos, _portalSearchTarget.Value) <= 35f ||
                            !ctx.Navigation.IsNavigating)
                        {
                            _portalSearchTarget = PickNextPortalSearchPoint(ctx, playerPos);
                            if (_portalSearchTarget.HasValue)
                                ctx.Navigation.NavigateTo(gc, _portalSearchTarget.Value);
                        }
                        if (_portalSearchTarget.HasValue)
                        {
                            ctx.Navigation.Tick(gc);
                            Status = $"No portal scrolls — searching map for entrance portal ({Vector2.Distance(playerPos, _portalSearchTarget.Value):F0}g, {searchElapsed:F0}s)...";
                        }
                        else
                        {
                            ctx.Log("[WaveFarm] All map regions swept without finding entrance portal — retrying F");
                            _portalSearchStartedAt = DateTime.MinValue;
                            _portalSearchVisitedRegions.Clear();
            _portalSearchStartedAt = DateTime.MinValue;
                            _portalRetryCount = 0;
                            _portalKeyPressed = false;
                            Status = "Portal not found — retrying";
                        }
                    }
                }
            }
        }

        private static Vector2? FindPortalIconGridPos(ExileCore.GameController gc)
        {
            try
            {
                var icons = gc.IngameState?.ServerData?.MinimapIcons;
                if (icons == null) return null;
                Vector2 playerPos = gc.Player?.GridPosNum ?? Vector2.Zero;
                Vector2? best = null;
                float bestDist = float.MaxValue;
                foreach (var icon in icons)
                {
                    if (icon == null) continue;
                    string id = icon.MinimapIcon?.Id ?? "";
                    bool isPortal = id.Contains("Portal", StringComparison.OrdinalIgnoreCase) &&
                                    !id.Contains("Sekhema", StringComparison.OrdinalIgnoreCase) &&
                                    !id.Contains("Vaal", StringComparison.OrdinalIgnoreCase) &&
                                    !id.Contains("Breach", StringComparison.OrdinalIgnoreCase);
                    if (!isPortal) continue;
                    var grid = new Vector2(icon.GridPosition.X, icon.GridPosition.Y);
                    if (grid.X <= 0f && grid.Y <= 0f) continue;
                    float d = Vector2.Distance(playerPos, grid);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = grid;
                    }
                }
                return best;
            }
            catch { return null; }
        }

        private Vector2? PickNextPortalSearchPoint(BotContext ctx, Vector2 playerPos)
        {
            var blob = ctx.Exploration.ActiveBlob;
            if (blob == null || blob.Regions.Count == 0)
                return ctx.Exploration.GetNextExplorationTarget(playerPos);

            // Mark any nearby region visited
            foreach (var r in blob.Regions)
            {
                if (Vector2.Distance(playerPos, r.Center) <= 55f)
                    _portalSearchVisitedRegions.Add(r.Index);
            }

            if (_portalSearchVisitedRegions.Count >= blob.Regions.Count)
                return null;

            var next = blob.Regions
                .Where(r => !_portalSearchVisitedRegions.Contains(r.Index) && !ctx.Exploration.FailedRegions.Contains(r.Index))
                .OrderBy(r => Vector2.Distance(playerPos, r.Center))
                .FirstOrDefault();

            if (next == null)
                return ctx.Exploration.GetNextExplorationTarget(playerPos);

            _portalSearchVisitedRegions.Add(next.Index);
            return ctx.Exploration.SnapToActiveBlob(next.Center, 80f) ?? next.Center;
        }

        private static bool HasAnyBlockingUiOpen(ExileCore.GameController gc)
        {
            try
            {
                var ui = gc.IngameState?.IngameUi;
                if (ui == null) return false;
                return ui.InventoryPanel?.IsVisible == true ||
                       ui.AuguryFateWindow?.IsVisible == true ||
                       ui.RitualWindow?.IsVisible == true ||
                       ui.Atlas?.IsVisible == true ||
                       ui.StashElement?.IsVisible == true ||
                       ui.SellWindow?.IsVisible == true ||
                       ui.TreePanel?.IsVisible == true ||
                       ui.OpenLeftPanel?.IsVisible == true ||
                       ui.OpenRightPanel?.IsVisible == true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Drives a single ground-loot pickup step through _specialLootTracker so Delirium reward
        /// bursts and late pre-portal drops are ALWAYS recorded in LootTracker &amp; loot.jsonl.
        /// </summary>
        private void TickSpecialTrackedLoot(BotContext ctx)
        {
            if (ctx.Interaction.IsBusy)
            {
                var res = ctx.Interaction.Tick(ctx.Game);
                _specialLootTracker.HandleResult(res, ctx);
                return;
            }
            if (_specialLootTracker.HasPending)
                _specialLootTracker.HandleResult(InteractionResult.Failed, ctx);

            ctx.Loot.Scan(ctx.Game);
            if (!ctx.Loot.HasLootNearby) return;
            var (_, picked) = ctx.Loot.PickupNext(ctx.Interaction, ctx.Navigation);
            if (picked != null && ctx.Interaction.IsBusy)
                _specialLootTracker.SetPending(picked.Entity.Id, picked.ItemName, picked.ChaosValue, picked.AlwaysBacktrack);
        }

        /// <summary>
        /// Sweep any loot that dropped shortly before opening the exit portal or during portal cast/click.
        /// Capped at 12s per exit so an unclickable/occluded label can never trap the bot in ExitMap.
        /// </summary>
        private bool TrySweepLateExitLoot(BotContext ctx, ExileCore.GameController gc)
        {
            if (_exitLootSweepStartedAt != DateTime.MinValue &&
                (DateTime.Now - _exitLootSweepStartedAt).TotalSeconds >= 12.0)
            {
                return false;
            }

            if (ctx.Interaction.IsBusy)
            {
                if (_exitLootSweepStartedAt == DateTime.MinValue)
                    _exitLootSweepStartedAt = DateTime.Now;
                var res = ctx.Interaction.Tick(gc);
                _specialLootTracker.HandleResult(res, ctx);
                _portalClickStartedAt = DateTime.MinValue;
                Status = "Sweeping late loot before exit...";
                return true;
            }
            if (_specialLootTracker.HasPending)
                _specialLootTracker.HandleResult(InteractionResult.Failed, ctx);

            ctx.Loot.Scan(gc);
            if (!ctx.Loot.HasLootNearby)
                return false;

            var top = ctx.Loot.Candidates.FirstOrDefault(c => c.Entity != null && c.Entity.IsValid);
            if (top == null)
                return false;

            if (_exitLootSweepStartedAt == DateTime.MinValue)
                _exitLootSweepStartedAt = DateTime.Now;
            if ((DateTime.Now - _lastExitLootLogAt).TotalSeconds >= 1.5)
            {
                _lastExitLootLogAt = DateTime.Now;
                ctx.Log($"[WaveFarm] Sweeping late drop before portal exit: {top.ItemName} ({top.Distance:F0}g, {ctx.Loot.Candidates.Count} left)");
            }

            var (wasInRadius, picked) = ctx.Loot.PickupNext(ctx.Interaction, ctx.Navigation);
            if (picked != null && ctx.Interaction.IsBusy)
                _specialLootTracker.SetPending(picked.Entity.Id, picked.ItemName, picked.ChaosValue, picked.AlwaysBacktrack);
            if (picked != null || wasInRadius || ctx.Interaction.IsBusy)
            {
                _portalClickStartedAt = DateTime.MinValue;
                Status = $"Looting before exit: {picked?.ItemName ?? top.ItemName}";
                return true;
            }

            return false;
        }

        private static SharpDX.RectangleF? FindPortalLabelRect(ExileCore.GameController gc, uint portalId)
        {
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels == null) return null;
                foreach (var lbl in labels)
                {
                    if (lbl?.ItemOnGround != null &&
                        lbl.ItemOnGround.Id == portalId &&
                        lbl.Label?.IsVisible == true)
                    {
                        var r = lbl.Label.GetClientRectCache;
                        if (r.Width > 10f && r.Height > 10f)
                            return r;
                    }
                }
            }
            catch { }
            return null;
        }

        private void TickExitSubZone(BotContext ctx, ExileCore.GameController gc)
        {
            // Wish zones have a UI button in the bottom-right that teleports to the exit portal.
            // Much faster and more reliable than walking to the SekhemaPortal entity.
            var exitButton = FindWishZoneExitButton(gc);
            if (exitButton != null && exitButton.IsVisible)
            {
                if (BotInput.CanAct && (DateTime.Now - _lastClickTime).TotalMilliseconds > 500)
                {
                    var r = exitButton.GetClientRect();
                    var wr = gc.Window.GetWindowRectangle();
                    var absPos = new Vector2(wr.X + r.X + r.Width / 2, wr.Y + r.Y + r.Height / 2);
                    BotInput.Click(absPos);
                    _lastClickTime = DateTime.Now;
                    Status = "Clicking exit portal button...";
                    ctx.Log("[WaveFarm] Clicking wish zone exit button");
                }
                else
                {
                    Status = "Waiting to click exit button...";
                }
                return;
            }

            // Fallback: find and click SekhemaPortal entity directly
            Entity? exitPortal = null;
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Path != null && entity.Path.Contains("SekhemaPortal") && entity.IsTargetable)
                {
                    exitPortal = entity;
                    _exitPortalGridPos = entity.GridPosNum;
                    break;
                }
            }

            if (exitPortal != null)
            {
                _atCachedExitSince = DateTime.MinValue;
                _noExitSearchSince = DateTime.MinValue;
                var dist = exitPortal.DistancePlayer;
                if (dist > 20f)
                {
                    // A* path to the portal — the portal can be across walls,
                    // so raw MoveToward just wall-bangs. NavigateTo handles the route.
                    if (!ctx.Navigation.IsNavigating ||
                        Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, exitPortal.GridPosNum) > 10f)
                    {
                        ctx.Navigation.NavigateTo(gc, exitPortal.GridPosNum);
                    }
                    ctx.Navigation.Tick(gc);
                    Status = $"Walking to exit portal ({dist:F0} away)";
                }
                else
                {
                    ModeHelpers.ClickEntity(gc, exitPortal, ref _lastClickTime);
                    Status = "Clicking exit portal...";
                }
            }
            else if (_exitPortalGridPos.HasValue)
            {
                _noExitSearchSince = DateTime.MinValue;
                var playerPos = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                var cached = _exitPortalGridPos.Value;
                var cachedDist = Vector2.Distance(playerPos, cached);
                if (cachedDist <= 20f)
                {
                    if (_atCachedExitSince == DateTime.MinValue)
                        _atCachedExitSince = DateTime.Now;
                    var waitSec = (DateTime.Now - _atCachedExitSince).TotalSeconds;
                    if (waitSec >= 6.0)
                    {
                        ctx.Log($"[WaveFarm] No live targetable SekhemaPortal at cached exit ({cached.X:F0},{cached.Y:F0}) after {waitSec:F1}s — clearing sub-zone latch and opening town portal");
                        _exitPortalGridPos = null;
                        _isInSubZone = false;
                        _portalKeyPressed = false;
                        _atCachedExitSince = DateTime.MinValue;
                        return;
                    }
                    Status = $"At cached exit ({cachedDist:F0}g, {waitSec:F0}s/6s) — no live portal entity, re-scanning";
                    return;
                }
                _atCachedExitSince = DateTime.MinValue;
                bool pathOk = !ctx.Navigation.IsNavigating ||
                              Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, cached) > 10f
                    ? ctx.Navigation.NavigateTo(gc, cached)
                    : true;
                if (!pathOk)
                {
                    ctx.Log($"[WaveFarm] Cached exit ({cached.X:F0},{cached.Y:F0}) unreachable — clearing and exploring");
                    _exitPortalGridPos = null;
                    return;
                }
                ctx.Navigation.Tick(gc);
                Status = $"Walking to cached exit ({cachedDist:F0} away)";
            }
            else
            {
                _atCachedExitSince = DateTime.MinValue;
                if (_noExitSearchSince == DateTime.MinValue)
                    _noExitSearchSince = DateTime.Now;
                var searchSec = (DateTime.Now - _noExitSearchSince).TotalSeconds;
                if (searchSec >= 20.0)
                {
                    ctx.Log($"[WaveFarm] No SekhemaPortal or exit button found after {searchSec:F0}s — clearing sub-zone latch and opening town portal");
                    _isInSubZone = false;
                    _portalKeyPressed = false;
                    _noExitSearchSince = DateTime.MinValue;
                    return;
                }
                // No exit button, no entity, no cached position.
                // Explore to reveal the portal entity.
                var playerPos = gc.Player.GridPosNum;
                ctx.Exploration.Update(playerPos);
                var target = ctx.Exploration.GetNextExplorationTarget(playerPos);
                if (target.HasValue)
                {
                    if (!ctx.Navigation.IsNavigating ||
                        Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, target.Value) > 20f)
                    {
                        ctx.Navigation.NavigateTo(gc, target.Value);
                    }
                    ctx.Navigation.Tick(gc);
                }
                Status = $"No exit found — exploring to reveal portal ({searchSec:F0}s/20s)...";
            }
        }

        /// <summary>
        /// Latching sub-zone detector. Checks SekhemaPortal entity AND the wish-zone
        /// exit UI button. If either is present, we are in a mirage / wish sub-zone
        /// and MUST exit via the portal entity / exit button — portal scrolls do not
        /// work. Sets <see cref="_isInSubZone"/> to true on detection; caches portal
        /// position for danger-zone avoidance. Idempotent and cheap — safe to call
        /// every tick. Only the hash-change handler clears <see cref="_isInSubZone"/>,
        /// so a transient signal loss (entity briefly out of bubble) doesn't unflag us.
        /// </summary>
        private void RefreshSubZoneSignals(BotContext ctx, ExileCore.GameController gc)
        {
            // Signal 1: SekhemaPortal entity in the live entity list. Authoritative
            // (doesn't depend on UI indices). Also refresh the cached grid pos each
            // time we see it in case the zone has multiple portals or the entity id
            // rotated.
            bool portalSeen = false;
            try
            {
                foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
                {
                    if (entity.Path == null) continue;
                    if (!entity.Path.Contains("SekhemaPortal") || !entity.IsTargetable) continue;
                    portalSeen = true;
                    _exitPortalGridPos = entity.GridPosNum;
                    break;
                }
            }
            catch { /* entity list can race during zone transitions */ }

            // Signal 2: wish zone exit button in the bottom-right UI. Fallback for
            // the brief window where the portal entity hasn't streamed in yet.
            bool buttonSeen = false;
            try
            {
                var btn = FindWishZoneExitButton(gc);
                buttonSeen = btn?.IsVisible == true;
            }
            catch { /* UI reads can fail during transitions */ }

            if ((portalSeen || buttonSeen) && !_isInSubZone)
            {
                _isInSubZone = true;
                ctx.Log($"[WaveFarm] Sub-zone detected mid-map (portal={portalSeen}, button={buttonSeen}) — latching, will exit via SekhemaPortal");
            }
        }

        /// <summary>
        /// Find the wish zone exit portal UI button. Visible only inside wish/mirage sub-zones.
        /// Located at bottom-right of screen. Returns the clickable element or null.
        /// Walks the UI tree manually with ChildCount guards — never calls
        /// <c>GetChildFromIndices</c>, which logs an INFO line on every missing
        /// intermediate (producing noise at tick rate when indices have drifted
        /// across patches, as they currently have for this button).
        /// </summary>
        private static ExileCore.PoEMemory.Element? FindWishZoneExitButton(ExileCore.GameController gc)
        {
            try
            {
                var ui = gc.IngameState.IngameUi;
                if (ui == null) return null;
                var windowRect = gc.Window.GetWindowRectangle();
                var minX = windowRect.Width * 0.6f;
                var minY = windowRect.Height * 0.75f;

                // Manual walk: [142][7][17][0], bail silently on any missing index.
                var c142 = GetChildSafe(ui, 142);
                if (c142 == null) return null;
                var c7 = GetChildSafe(c142, 7);
                if (c7 == null) return null;

                // Fast path: the known deep path first.
                var btnFast = GetChildSafe(GetChildSafe(c7, 17), 0);
                if (btnFast?.IsVisible == true)
                {
                    var rF = btnFast.GetClientRect();
                    if (rF.X > minX && rF.Y > minY && rF.Width > 50 && rF.Width < 200)
                        return btnFast;
                }

                // Fallback: scan [142][7] children for a container with 11 kids
                // whose [0] lives in the bottom-right.
                for (int i = 0; i < c7.ChildCount; i++)
                {
                    var child = GetChildSafe(c7, i);
                    if (child == null || child.ChildCount != 11 || !child.IsVisible)
                        continue;

                    var btn = GetChildSafe(child, 0);
                    if (btn?.IsVisible != true) continue;

                    var r = btn.GetClientRect();
                    if (r.X > minX && r.Y > minY && r.Width > 50 && r.Width < 200)
                        return btn;
                }
            }
            catch { }
            return null;
        }

        /// <summary>GetChildAtIndex wrapper that respects ChildCount and never throws
        /// or logs on out-of-range indices. Returns null for any missing child.</summary>
        private static ExileCore.PoEMemory.Element? GetChildSafe(ExileCore.PoEMemory.Element? parent, int index)
        {
            if (parent == null) return null;
            try
            {
                if (index < 0 || index >= parent.ChildCount) return null;
                return parent.GetChildAtIndex(index);
            }
            catch { return null; }
        }

        // ══════════════════════════════════════════════════════════════
        // Area changes
        // ══════════════════════════════════════════════════════════════

        private void OnAreaChanged(BotContext ctx, string newArea)
        {
            var gc = ctx.Game;
            var area = gc.Area?.CurrentArea;
            if (_hideoutFlow.IsRestockingMaps && area?.IsHideout == true)
            {
                ctx.Log($"[WaveFarm] Hideout transition during map restock -> {newArea}");
                return;
            }

            ModeHelpers.CancelAllSystems(ctx);
            _hideoutFlow.Cancel();

            if (area != null && (area.IsHideout || area.IsTown))
            {
                bool cameFromMap = _phase == WaveFarmPhase.InMap || _phase == WaveFarmPhase.ExitMap;
                ctx.Mechanics.Reset();

                if (!cameFromMap)
                {
                    // Arrived in hideout from town (e.g. /hideout after startup) — never waste 2 minutes
                    // looking for a non-existent map death portal!
                    _wave.Reset(preserveBossTracking: false);
                    _mapCompleted = false;
                    _deathsThisMap = 0;
                    StartHideoutFlow(ctx);
                    ctx.Log($"[WaveFarm] Entered hideout/town from non-map state ({_phase}) — starting hideout flow");
                }
                else if (_mapCompleted)
                {
                    _wave.Reset(preserveBossTracking: false);
                    _mapCompleted = false;
                    int mapDeaths = _deathsThisMap;
                    _deathsThisMap = 0;
                    if (_activeMapHash != 0 && _activeMapHash == _lastCompletedMapHash)
                    {
                        ctx.Log($"[WaveFarm] Re-exited already completed map (hash={_activeMapHash}) — skipping duplicate Run #");
                    }
                    else
                    {
                        if (_activeMapHash != 0) _lastCompletedMapHash = _activeMapHash;
                        _runsCompleted++;
                        ctx.LootTracker.RecordMapComplete(mapDeaths);
                        ctx.Log($"[WaveFarm] Run #{_runsCompleted} complete (deaths={mapDeaths})");
                    }
                    StartHideoutFlow(ctx);
                }
                else
                {
                    // Died or unexpected return — enforce Run.MaxDeaths before burning remaining portals.
                    // In Atlas Progression mode, always use up to 5 re-entries (all 6 portals) so we finish
                    // the boss instead of throwing away remaining portals and opening a new map!
                    _deathsThisMap++;
                    int maxDeaths = ctx.Settings.Run.MaxDeaths.Value;
                    // In standard WaveFarm (non-Atlas-Progression), abandon a rippy map after 2 consecutive
                    // deaths instead of burning all 6 portals in a death-loop (e.g. Run 939: 6/6 in Harvest).
                    int effectiveMaxDeaths = (maxDeaths > 0 && IsAtlasProgressionEnabled(ctx))
                        ? Math.Max(maxDeaths, 5)
                        : (maxDeaths > 0 ? Math.Min(maxDeaths, 2) : 2);
                    if (effectiveMaxDeaths > 0 && _deathsThisMap >= effectiveMaxDeaths)
                    {
                        _wave.Reset(preserveBossTracking: false);
                        ctx.Log($"[WaveFarm] Reached max deaths ({_deathsThisMap}/{effectiveMaxDeaths}) on map — abandoning map and starting fresh run");
                        ctx.LootTracker.RecordMapAbandoned(_deathsThisMap);
                        _deathsThisMap = 0;
                        StartHideoutFlow(ctx);
                    }
                    else
                    {
                        // Preserve tracked boss positions & kill status across death re-entry into the same map
                        // so re-entering at 100% coverage still hunts down the boss instead of exiting immediately!
                        _wave.Reset(preserveBossTracking: true);
                        _phase = WaveFarmPhase.InHideout;
                        _hideoutFlow.StartPortalReentry();
                        Status = $"Returned to hideout (death {_deathsThisMap}/{(effectiveMaxDeaths > 0 ? effectiveMaxDeaths.ToString() : "∞")}) — re-entering";
                        ctx.Log($"[WaveFarm] Unexpected hideout return (death {_deathsThisMap}/{(effectiveMaxDeaths > 0 ? effectiveMaxDeaths.ToString() : "∞")}) — portal re-entry");
                    }
                }
            }
            else
            {
                // Entered a map zone
                ctx.Log($"[WaveFarm] Entered: {newArea}");
                ctx.LootTracker.NotifyMapStarted();
                _zoneEnteredAt = DateTime.Now;
                _zoneSettleUntil = DateTime.Now.AddSeconds(ZoneSettleSeconds);
                InitMapState(ctx, gc);
                // Re-assert plan's must-loot keywords each map — Boss/Sim modes
                // clear LootSystem.MustLootItems, so without this we'd lose the
                // plan's bypass list after any cross-mode session.
                ReassertMustLoot(ctx);
            }
        }

        public void Render(BotContext ctx)
        {
            var g = ctx.Graphics;
            if (g == null) return;

            var x = 100f;
            var y = 120f;
            const float lineH = 16f;
            var dim = new SharpDX.Color(180, 180, 180, 255);
            var bright = SharpDX.Color.White;
            var accent = SharpDX.Color.LimeGreen;
            var warn = SharpDX.Color.Yellow;
            var bad = SharpDX.Color.OrangeRed;

            // Phase + Status
            var subZoneTag = _isInSubZone ? " [SUB-ZONE]" : "";
            g.DrawText($"[{_phase}]{subZoneTag} {Status}", new Vector2(x, y), _isInSubZone ? warn : accent);
            y += lineH;

            // Atlas Progression bar (shown when enabled)
            if (IsAtlasProgressionEnabled(ctx))
            {
                var atlasText = _atlasFallbackActive
                    ? $"Atlas: fallback -> {_activePlan?.Name} (+{_atlas.SessionBonusGained} session)"
                    : $"Atlas: {_atlas.LastBonusCompletedCount}/{_atlas.LastTotalTrackableNodes} (+{_atlas.SessionBonusGained}) | Target: {(_atlas.ActiveTarget != null ? $"{_atlas.ActiveTarget.MapName} (T{_atlas.ActiveTarget.BaseTier})" : "selecting...")}";
                g.DrawText(atlasText, new Vector2(x, y), _atlasFallbackActive ? warn : accent);
                y += lineH;
            }

            // Decision
            g.DrawText($"Decision: {_wave.Decision}", new Vector2(x, y), bright);
            y += lineH;

            // Exploration
            var cov = ctx.Exploration.ActiveBlobCoverage;
            var covColor = cov > 0.9f ? accent : cov > 0.5f ? bright : warn;
            g.DrawText($"Coverage: {cov:P0}  Regions: {ctx.Exploration.ActiveBlob?.Regions.Count ?? 0}", new Vector2(x, y), covColor);
            y += lineH;

            // ThreatMap
            if (ctx.ThreatMap.IsInitialized)
            {
                var tm = ctx.ThreatMap;
                g.DrawText($"Threats: {tm.TotalAlive} alive / {tm.TotalTracked} seen / {tm.TotalDead} dead", new Vector2(x, y), dim);
                y += lineH;
            }

            // ClearPlan — chunk-queue status
            var plan = _wave.ClearPlan;
            if (plan.IsInitialized)
            {
                var planColor = plan.IsComplete ? accent : plan.CurrentTarget.HasValue ? bright : warn;
                g.DrawText($"ClearPlan: {plan.VisitedCount}/{plan.TotalCount} chunks — {plan.Status}",
                    new Vector2(x, y), planColor);
                y += lineH;
                if (plan.CurrentTarget.HasValue)
                {
                    var t = plan.CurrentTarget.Value;
                    g.DrawText($"  → target ({t.X:F0},{t.Y:F0})", new Vector2(x, y), dim);
                    y += lineH;
                }
            }

            // Combat
            var combat = ctx.Combat;
            if (combat.InCombat)
            {
                g.DrawText($"Combat: {combat.NearbyMonsterCount} mobs (w={combat.WeightedDensity})  Best: {combat.BestTarget?.RenderName ?? "?"}", new Vector2(x, y), bad);
                y += lineH;
                if (combat.DeprioritizedCount > 0)
                {
                    g.DrawText($"Deprioritized: {combat.DeprioritizedCount} targets", new Vector2(x, y), warn);
                    y += lineH;
                }
            }
            else
            {
                g.DrawText("Combat: idle", new Vector2(x, y), dim);
                y += lineH;
            }

            // Navigation
            var nav = ctx.Navigation;
            if (nav.IsNavigating)
            {
                var dest = nav.Destination ?? Vector2.Zero;
                var wp = nav.CurrentWaypointIndex;
                var total = nav.CurrentNavPath.Count;
                g.DrawText($"Nav: wp {wp}/{total} → ({dest.X:F0},{dest.Y:F0})  Stuck: {nav.StuckRecoveries}", new Vector2(x, y), bright);
            }
            else
            {
                g.DrawText($"Nav: stopped", new Vector2(x, y), dim);
            }
            y += lineH;

            // Input rate
            var inputRate = BotInput.RawInputEventsPerSecond;
            var inputColor = inputRate > 10 ? bad : inputRate > 5 ? warn : dim;
            g.DrawText($"Input: {inputRate} events/sec", new Vector2(x, y), inputColor);
            y += lineH;

            // Movement layer
            if (BotInput.IsMovementActive)
            {
                var suspended = BotInput.IsMovementSuspended ? " [SUSPENDED]" : "";
                g.DrawText($"Move: active{suspended}", new Vector2(x, y), accent);
            }
            else
            {
                g.DrawText("Move: off", new Vector2(x, y), dim);
            }
            y += lineH;

            // Loot
            if (ctx.Loot.HasLootNearby)
            {
                g.DrawText($"Loot: {ctx.Loot.Candidates.Count} items nearby", new Vector2(x, y), warn);
                y += lineH;
            }

            // Interaction
            if (ctx.Interaction.IsBusy)
            {
                g.DrawText($"Interact: {ctx.Interaction.Status}", new Vector2(x, y), warn);
                y += lineH;
            }

            // Loot stats
            var lm = _wave.LootMetrics;
            if (lm.PickupAttempts > 0)
            {
                g.DrawText($"Loot: {lm.PickupSuccesses}/{lm.PickupAttempts} ({lm.SuccessRate:P0})", new Vector2(x, y), lm.SuccessRate > 0.7f ? bright : warn);
                y += lineH;
            }
            // Loot decision debug — shows why loot was/wasn't chosen
            if (!string.IsNullOrEmpty(_wave.LootDebug))
            {
                g.DrawText($"LootDbg: {_wave.LootDebug}", new Vector2(x, y), dim);
                y += lineH;
            }

            // Active mechanic
            if (ctx.Mechanics.ActiveMechanic != null)
            {
                g.DrawText($"Mechanic: {ctx.Mechanics.ActiveMechanic.Name} — {ctx.Mechanics.ActiveMechanic.Status}", new Vector2(x, y), accent);
                y += lineH;
            }

            // Skill action
            if (!string.IsNullOrEmpty(combat.LastSkillAction))
            {
                g.DrawText($"Skill: {combat.LastSkillAction}", new Vector2(x, y), dim);
                y += lineH;
            }

            // Performance overlay (opt-in — off by default)
            if (ctx.Settings.DebugPerfOverlay.Value)
            {
                y += lineH / 2;
                g.DrawText("── Perf (ms) avg / p95 / max ──", new Vector2(x, y), bright);
                y += lineH;
                foreach (var (name, st) in ctx.Perf.TopSections(8))
                {
                    var c = st.MaxMs > 20 ? bad : st.MaxMs > 8 ? warn : dim;
                    g.DrawText($"  {name,-26} {st.AvgMs,5:F2} / {st.P95Ms,5:F2} / {st.MaxMs,5:F2}  (n={st.Count})",
                        new Vector2(x, y), c);
                    y += lineH;
                }

                var lootSkipTotal = ctx.Perf.FailureTotal("lootSkip");
                var lootTotal = ctx.Perf.FailureTotal("loot");
                var interactTotal = ctx.Perf.FailureTotal("interact");
                var exploreTotal = ctx.Perf.FailureTotal("explore");
                g.DrawText($"── Failures — lootSkip:{lootSkipTotal}  lootClick:{lootTotal}  interact:{interactTotal}  explore:{exploreTotal} ──",
                    new Vector2(x, y), bright);
                y += lineH;
                foreach (var cat in new[] { "loot", "interact", "lootSkip", "explore" })
                {
                    foreach (var (reason, count) in ctx.Perf.TopFailures(cat, 3))
                    {
                        g.DrawText($"  [{cat}] {reason}: {count}", new Vector2(x, y), warn);
                        y += lineH;
                    }
                }
            }
        }
    }

    internal enum WaveFarmPhase
    {
        Idle,
        InHideout,
        InMap,
        ExitMap,
    }
}
