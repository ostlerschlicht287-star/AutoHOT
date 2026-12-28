using System.Numerics;
using System.Text.RegularExpressions;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;
using AutoExile.Systems;

namespace AutoExile.Mechanics
{
    /// <summary>
    /// Result of an altar tick — tells WaveFarmMode whether we're busy.
    /// </summary>
    public enum AltarTickResult
    {
        Nothing,    // No altar nearby or not worth taking
        Busy,       // Settling/clicking an altar — don't explore
        Done,       // Just finished clicking an altar, resume normal flow
    }

    /// <summary>
    /// Lightweight eldritch altar handler. NOT an IMapMechanic — altars are
    /// opportunistic clicks during exploration, not dedicated encounters.
    ///
    /// Called each tick by WaveFarmMode alongside interactable checks.
    /// When a visible altar label is found:
    ///   1. Score both choices using configurable mod weights
    ///   2. If best choice net score >= threshold → settle movement → click → verify
    ///   3. If below threshold → skip, blacklist to avoid re-evaluating
    ///
    /// Entity paths:
    ///   - Searing Exarch: "CleansingFireAltar"
    ///   - Eater of Worlds: "TangleAltar"
    ///
    /// Scoring: net = sum(upside_weights) - sum(downside_weights).
    ///   Score >= threshold → take it. Deadly mods have very high negative weight.
    /// </summary>
    public class EldritchAltarHandler
    {
        // ── State ──
        private Element? _pendingButton;
        private uint _pendingAltarEntityId;
        private int _clickAttempts;
        private DateTime _lastClickTime = DateTime.MinValue;
        // MaxClickAttempts read from ctx.Settings.MaxClickAttempts.Value
        private const float ClickCooldownMs = 250;

        // Pre-click stop-and-settle state. The bot must explicitly halt continuous
        // movement and wait a settle window BEFORE clicking an altar choice — without
        // it the character drifts mid-click and the click can land off the button.
        private bool _altarStopInitiated;
        private DateTime _altarStopAt;
        private const float AltarSettleMs = 45;

        // Approach progress watchdog — prevents infinite Busy freeze if an altar is behind a wall/rock
        // or its button stays clipped off-screen.
        private uint _approachAltarId;
        private DateTime _approachStartedAt = DateTime.MinValue;
        private DateTime _approachProgressAt = DateTime.MinValue;
        private float _approachBestDist = float.MaxValue;

        // ── Blacklist & remembered altars — never forget a spotted altar after kiting away in combat ──
        private readonly HashSet<uint> _blacklist = new();
        private uint _blacklistAreaHash;
        private readonly Dictionary<uint, Vector2> _rememberedAltars = new();

        // ── Status for overlay ──
        public string Status { get; private set; } = "";
        public bool IsBusy => _altarStopInitiated || _pendingButton != null;
        public int RememberedAltarCount => _rememberedAltars.Count;

        /// <summary>
        /// Passively remembers spotted, targetable Eldritch Altars (Blue/Red) so kiting away
        /// during combat or finishing a nearby Cauldron never causes the bot to forget and leave them behind.
        /// </summary>
        public void ScanAndRememberAltars(BotContext ctx)
        {
            var settings = ctx.Settings.Mechanics.EldritchAltar;
            if (!settings.Enabled.Value || (!settings.BlueAltars.Value && !settings.RedAltars.Value))
                return;
            var gc = ctx.Game;
            var entities = gc?.EntityListWrapper?.OnlyValidEntities;
            if (gc?.Player == null || entities == null) return;

            uint curHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
            if (curHash != 0 && curHash != _blacklistAreaHash)
            {
                _blacklistAreaHash = curHash;
                _blacklist.Clear();
            }

            var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
            var liveAltarIds = new HashSet<uint>();
            var visibleLabelIds = new HashSet<uint>();

            // 1) Scan visible ground altar labels first (authoritative — an Eldritch Altar label can be
            //    visible and clickable even if e.IsTargetable briefly reports false on spawn/approach).
            var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
            if (labels != null)
            {
                for (int i = 0; i < labels.Count; i++)
                {
                    var lbl = labels[i];
                    var item = lbl?.ItemOnGround;
                    if (item == null || item.Id == 0) continue;
                    var path = item.Path;
                    if (string.IsNullOrEmpty(path) || !IsAltarPath(path)) continue;
                    bool isBlue = path.Contains("TangleAltar", StringComparison.OrdinalIgnoreCase);
                    bool isRed = path.Contains("CleansingFireAltar", StringComparison.OrdinalIgnoreCase);
                    if (isBlue && !settings.BlueAltars.Value) continue;
                    if (isRed && !settings.RedAltars.Value) continue;
                    if (_blacklist.Contains(item.Id))
                    {
                        _rememberedAltars.Remove(item.Id);
                        continue;
                    }
                    if (lbl?.Label?.IsVisible != true) continue;
                    visibleLabelIds.Add(item.Id);
                    var pos = new Vector2(item.GridPosNum.X, item.GridPosNum.Y);
                    if (pos.X > 0f || pos.Y > 0f)
                        _rememberedAltars[item.Id] = pos;
                }
            }

            // 2) Scan entity list so off-screen altars inside the network bubble are remembered too
            foreach (var e in entities)
            {
                if (e == null || !e.IsValid || e.Id == 0 || string.IsNullOrEmpty(e.Path)) continue;
                if (!IsAltarPath(e.Path)) continue;
                bool isBlue = e.Path.Contains("TangleAltar", StringComparison.OrdinalIgnoreCase);
                bool isRed = e.Path.Contains("CleansingFireAltar", StringComparison.OrdinalIgnoreCase);
                if (isBlue && !settings.BlueAltars.Value) continue;
                if (isRed && !settings.RedAltars.Value) continue;

                if (_blacklist.Contains(e.Id) || (!e.IsTargetable && !visibleLabelIds.Contains(e.Id)))
                {
                    _rememberedAltars.Remove(e.Id);
                    continue;
                }

                liveAltarIds.Add(e.Id);
                var pos = new Vector2(e.GridPosNum.X, e.GridPosNum.Y);
                if (pos.X > 0f || pos.Y > 0f)
                    _rememberedAltars[e.Id] = pos;
            }

            // Prune remembered altars we are standing right next to that are gone / consumed
            if (_rememberedAltars.Count > 0)
            {
                List<uint>? toRemove = null;
                foreach (var kv in _rememberedAltars)
                {
                    if (_blacklist.Contains(kv.Key) ||
                        (!liveAltarIds.Contains(kv.Key) && !visibleLabelIds.Contains(kv.Key) &&
                         Vector2.Distance(playerGrid, kv.Value) <= 35f))
                    {
                        toRemove ??= new List<uint>();
                        toRemove.Add(kv.Key);
                    }
                }
                if (toRemove != null)
                {
                    foreach (var id in toRemove)
                        _rememberedAltars.Remove(id);
                }
            }
        }

        /// <summary>True if an unconsumed, non-blacklisted Eldritch Altar sits within maxDist of playerPos.</summary>
        public bool HasNearbyAltar(BotContext ctx, Vector2 playerPos, float maxDist = 90f)
        {
            var settings = ctx.Settings.Mechanics.EldritchAltar;
            if (!settings.Enabled.Value || (!settings.BlueAltars.Value && !settings.RedAltars.Value))
                return false;
            ScanAndRememberAltars(ctx);
            foreach (var kv in _rememberedAltars)
            {
                if (_blacklist.Contains(kv.Key)) continue;
                if (Vector2.Distance(playerPos, kv.Value) <= maxDist)
                    return true;
            }
            return false;
        }

        /// <summary>Returns the nearest remembered Eldritch Altar within maxDist so WaveTick can return after kiting.</summary>
        public Vector2? GetNextRememberedAltar(BotContext ctx, Vector2 playerPos, float maxDist = 180f)
        {
            ScanAndRememberAltars(ctx);
            if (_rememberedAltars.Count == 0) return null;

            Vector2? bestPos = null;
            float bestDist = maxDist;
            foreach (var kv in _rememberedAltars)
            {
                if (_blacklist.Contains(kv.Key)) continue;
                var snapped = ctx.Exploration.SnapToActiveBlob(kv.Value, 24f) ?? kv.Value;
                float d = Vector2.Distance(playerPos, snapped);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestPos = snapped;
                }
            }
            return bestPos;
        }

        /// <summary>
        /// Call each tick during WaveFarmMode exploration. Returns whether
        /// the handler is busy (WaveFarmMode should not navigate).
        /// </summary>
        public AltarTickResult Tick(BotContext ctx)
        {
            var gc = ctx.Game;

            // ── Combat safety gate (live monster scan!) ──
            // AltarHandler runs at Step 1b BEFORE Combat.Tick(ctx) — if we stay Busy for 2-3s
            // clicking an altar while an Eater pack walks up to 6g, Combat.Tick never runs and
            // Ranged builds die mid-click. Check live monsters directly and yield to combat first!
            if (gc.Player != null && gc.Player.IsAlive)
            {
                bool isRanged = ctx.Combat.Profile.Positioning == CombatPositioning.Ranged;
                float safeRadius = isRanged ? 22f : 20f;
                int maxAllowedMobs = isRanged ? 0 : 2;
                var pGrid = gc.Player.GridPosNum;
                var life = gc.Player.GetComponent<ExileCore.PoEMemory.Components.Life>();
                bool lowHp = life != null && life.MaxHP > 0 && life.HPPercentage < (isRanged ? 0.68f : 0.60f);
                bool groundUnsafe = ctx.Threat.IsStandingInGroundDegen || ctx.Threat.IsPointInHazard(pGrid, 3f);
                bool dodgeUrgent = ctx.Threat.DodgeUrgent;

                int closeMobs = 0;
                if (gc.EntityListWrapper?.ValidEntitiesByType != null &&
                    gc.EntityListWrapper.ValidEntitiesByType.TryGetValue(ExileCore.Shared.Enums.EntityType.Monster, out var liveMobs))
                {
                    foreach (var m in liveMobs)
                    {
                        if (m == null || !m.IsValid || !m.IsAlive || !m.IsHostile || !m.IsTargetable)
                            continue;
                        if (Vector2.Distance(pGrid, m.GridPosNum) <= safeRadius)
                        {
                            closeMobs++;
                            if (closeMobs > maxAllowedMobs)
                                break;
                        }
                    }
                }

                if (lowHp || groundUnsafe || dodgeUrgent || closeMobs > maxAllowedMobs)
                {
                    if (_pendingAltarEntityId != 0 || _altarStopInitiated)
                        ClearPending();
                    return AltarTickResult.Nothing;
                }
            }

            // ── Pending click verification ──
            if (_pendingAltarEntityId != 0)
            {
                // Check if altar was consumed (both entity targetable AND label gone)
                var altar = FindEntityById(gc, _pendingAltarEntityId);
                var label = FindAltarLabelForEntity(gc, _pendingAltarEntityId);
                if (altar == null || (!altar.IsTargetable && label == null))
                {
                    ctx.Log($"[Altar] Choice applied successfully");
                    _rememberedAltars.Remove(_pendingAltarEntityId);
                    ClearPending();
                    return AltarTickResult.Done;
                }

                // Label gone = choice accepted
                if (label == null && (DateTime.Now - _lastClickTime).TotalMilliseconds > 500)
                {
                    ctx.Log($"[Altar] Choice accepted (label gone)");
                    _blacklist.Add(_pendingAltarEntityId);
                    _rememberedAltars.Remove(_pendingAltarEntityId);
                    ClearPending();
                    return AltarTickResult.Done;
                }

                // Click didn't take — if player is still >20g from altar (or button clipped near screen edge),
                // walk closer first; otherwise retry click (capped at 3 attempts so we never freeze 30s!)
                if ((DateTime.Now - _lastClickTime).TotalMilliseconds > 450)
                {
                    var maxClicks = Math.Min(ctx.Settings.MaxClickAttempts.Value, 3);
                    if (_clickAttempts >= maxClicks)
                    {
                        ctx.Log($"[Altar] Max click attempts ({maxClicks}), blacklisting altar");
                        _blacklist.Add(_pendingAltarEntityId);
                        _rememberedAltars.Remove(_pendingAltarEntityId);
                        ClearPending();
                        return AltarTickResult.Done;
                    }

                    // Re-score to get fresh element reference
                    if (label != null)
                    {
                        var rescore = TryScoreAltar(label, ctx);
                        if (rescore != null && !rescore.Value.Skip)
                        {
                            _pendingButton = rescore.Value.Button;
                        }
                    }

                    bool buttonClipped = _pendingButton != null && !IsElementInsideSafeViewport(gc, _pendingButton);
                    float distToAltar = gc.Player != null ? Vector2.Distance(gc.Player.GridPosNum, altar.GridPosNum) : 0f;
                    bool retryWalkTimedOut = _approachAltarId == _pendingAltarEntityId &&
                        ((DateTime.Now - _approachStartedAt).TotalSeconds >= 6.0 ||
                         (DateTime.Now - _approachProgressAt).TotalSeconds >= 3.0);
                    if (gc.Player != null && !retryWalkTimedOut && (distToAltar > 18f || (buttonClipped && distToAltar > 10f)))
                    {
                        if (_approachAltarId != _pendingAltarEntityId)
                        {
                            _approachAltarId = _pendingAltarEntityId;
                            _approachStartedAt = DateTime.Now;
                            _approachProgressAt = DateTime.Now;
                            _approachBestDist = distToAltar;
                        }
                        else if (distToAltar < _approachBestDist - 3f)
                        {
                            _approachBestDist = distToAltar;
                            _approachProgressAt = DateTime.Now;
                        }

                        ctx.Combat.ForceReleaseChannel();
                        if (distToAltar <= 16f)
                        {
                            if (ctx.Navigation.IsNavigating)
                                ctx.Navigation.Stop(gc);
                            ctx.Navigation.MoveToward(gc, altar.GridPosNum);
                        }
                        else
                        {
                            if (!ctx.Navigation.IsNavigating || Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, altar.GridPosNum) > 10f)
                                ctx.Navigation.NavigateTo(gc, altar.GridPosNum);
                            ctx.Navigation.Tick(gc);
                        }
                        Status = $"Moving closer to altar before retry ({distToAltar:F0}g)";
                        return AltarTickResult.Busy;
                    }

                    if (_pendingButton != null && BotInput.CanAct)
                    {
                        ctx.Combat.ForceReleaseChannel();
                        BotInput.StopMovement();
                        if (BotInput.HasHeldKeys)
                            BotInput.ReleaseAllKeys();
                        ClickElement(gc, _pendingButton);
                        _clickAttempts++;
                        _lastClickTime = DateTime.Now;
                        ctx.Log($"[Altar] Retry click {_clickAttempts}/{maxClicks}");
                    }
                }

                Status = $"Verifying altar click ({_clickAttempts}/{ctx.Settings.MaxClickAttempts.Value})";
                return AltarTickResult.Busy;
            }

            // ── Scan for altar labels ──
            var settings = ctx.Settings.Mechanics.EldritchAltar;
            if (!settings.Enabled.Value) return AltarTickResult.Nothing;
            if (!settings.BlueAltars.Value && !settings.RedAltars.Value) return AltarTickResult.Nothing;

            var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
            if (labels == null) return AltarTickResult.Nothing;

            for (int i = 0; i < labels.Count; i++)
            {
                var lbl = labels[i];
                if (lbl?.ItemOnGround?.Path == null || lbl.Label?.IsVisible != true) continue;
                var altarPath = lbl.ItemOnGround.Path;
                if (!IsAltarPath(altarPath)) continue;

                bool isBlue = altarPath.Contains("TangleAltar", StringComparison.OrdinalIgnoreCase);
                bool isRed = altarPath.Contains("CleansingFireAltar", StringComparison.OrdinalIgnoreCase);
                if (isBlue && !settings.BlueAltars.Value) continue;
                if (isRed && !settings.RedAltars.Value) continue;

                var entityId = lbl.ItemOnGround.Id;
                if (_blacklist.Contains(entityId)) continue;

                // Score the choices
                var result = TryScoreAltar(lbl.Label, ctx);
                if (result == null) continue; // mod text not loaded

                var (button, bestScore, chosenText, skip) = result.Value;

                if (skip || bestScore < settings.MinScoreThreshold.Value)
                {
                    _blacklist.Add(entityId);
                    _rememberedAltars.Remove(entityId);
                    ctx.Log($"[Altar] Skipping (score {bestScore} < threshold {settings.MinScoreThreshold.Value}): {chosenText}");
                    continue;
                }

                // Worth taking — check distance & ensure button rect is cleanly inside playable screen area
                if (gc.Player == null) continue;
                var playerGrid = new Vector2(gc.Player.GridPosNum.X, gc.Player.GridPosNum.Y);
                var altarGrid = new Vector2(lbl.ItemOnGround.GridPosNum.X, lbl.ItemOnGround.GridPosNum.Y);
                _rememberedAltars[entityId] = altarGrid;
                var dist = Vector2.Distance(playerGrid, altarGrid);

                var liveBtnRect = GetLiveRect(button);
                var winRectCheck = gc.Window.GetWindowRectangleTimeCache;
                bool btnOnScreen = liveBtnRect.Width >= 5f && liveBtnRect.Height >= 5f &&
                    liveBtnRect.Center.X >= 40f && liveBtnRect.Center.X <= winRectCheck.Width - 40f &&
                    liveBtnRect.Center.Y >= 40f && liveBtnRect.Center.Y <= winRectCheck.Height - 120f;

                // Track approach progress per altar so unreachable/rock-blocked altars can NEVER freeze the bot!
                if (_approachAltarId != entityId)
                {
                    _approachAltarId = entityId;
                    _approachStartedAt = DateTime.Now;
                    _approachProgressAt = DateTime.Now;
                    _approachBestDist = dist;
                }
                else if (dist < _approachBestDist - 3f)
                {
                    _approachBestDist = dist;
                    _approachProgressAt = DateTime.Now;
                }

                bool approachStalled = (DateTime.Now - _approachStartedAt).TotalSeconds >= 8.0 ||
                                       (DateTime.Now - _approachProgressAt).TotalSeconds >= 3.5;

                // PoE Eldritch Altar UI buttons accept clicks from anywhere on screen (<= 90g)!
                // Clicking immediately from safe bow range saves 5-15s per altar and avoids walking into
                // ground effects (dist=0g) or stalling on rocks between the player and the altar.
                bool needApproach = !btnOnScreen || dist > 90f;
                if (needApproach)
                {
                    // Do not chase or permanently blacklist far-off ground labels (>180g) — just defer
                    // so we naturally pick up the altar once map exploration brings us closer.
                    if (dist > 180f)
                    {
                        ClearPending();
                        continue;
                    }
                    if (approachStalled)
                    {
                        ctx.Navigation.Stop(gc);
                        _blacklist.Add(entityId);
                        _rememberedAltars.Remove(entityId);
                        ClearPending();
                        ctx.Log($"[Altar] Approach stalled/unreachable (dist={dist:F0}g, btnOnScreen={btnOnScreen}) — skipping altar id={entityId}");
                        continue;
                    }

                    ctx.Combat.ForceReleaseChannel();
                    if (dist <= 16f)
                    {
                        if (ctx.Navigation.IsNavigating)
                            ctx.Navigation.Stop(gc);
                        ctx.Navigation.MoveToward(gc, altarGrid);
                    }
                    else
                    {
                        bool needNewPath = !ctx.Navigation.IsNavigating ||
                            Vector2.Distance(ctx.Navigation.Destination ?? Vector2.Zero, altarGrid) > 14f;
                        if (needNewPath && !ctx.Navigation.NavigateTo(gc, altarGrid))
                        {
                            // Fallback to direct step if A* fails while close, else blacklist immediately
                            if (dist <= 30f)
                            {
                                ctx.Navigation.MoveToward(gc, altarGrid);
                            }
                            else
                            {
                                _blacklist.Add(entityId);
                                _rememberedAltars.Remove(entityId);
                                ClearPending();
                                ctx.Log($"[Altar] No nav path to altar id={entityId} (dist={dist:F0}g) — skipping");
                                continue;
                            }
                        }
                        else
                        {
                            // CRITICAL: WaveTick returns early when AltarHandler returns Busy, so we MUST drive
                            // Navigation.Tick(gc) right here or the character freezes indefinitely on the path!
                            ctx.Navigation.Tick(gc);
                        }
                    }
                    Status = $"Approaching {(isBlue ? "Blue" : isRed ? "Red" : "Eldritch")} Altar ({dist:F0}g, score {bestScore})";
                    return AltarTickResult.Busy;
                }

                // Close enough — settle then click
                if ((DateTime.Now - _lastClickTime).TotalMilliseconds < 500)
                {
                    // Just finished a click recently, wait
                    continue;
                }

                // STOP-AND-SETTLE before clicking. Release held attack/channel keys too — PoE ignores
                // altar choice clicks while a skill key (e.g. Ranged hold-to-shoot R) is still held down!
                if (!_altarStopInitiated)
                {
                    ctx.Combat.ForceReleaseChannel();
                    BotInput.StopMovement();
                    if (BotInput.HasHeldKeys)
                        BotInput.ReleaseAllKeys();
                    _altarStopInitiated = true;
                    _altarStopAt = DateTime.Now;
                    Status = $"Altar in range — halting before click";
                    return AltarTickResult.Busy;
                }
                if ((DateTime.Now - _altarStopAt).TotalMilliseconds < AltarSettleMs)
                {
                    ctx.Combat.ForceReleaseChannel();
                    Status = $"Altar — settling ({(int)(DateTime.Now - _altarStopAt).TotalMilliseconds}/{AltarSettleMs}ms)";
                    return AltarTickResult.Busy;
                }

                var btnRect = GetLiveRect(button);
                if (btnRect.Width < 5f || btnRect.Height < 5f)
                    continue;

                ctx.Log($"[Altar] Taking altar (score {bestScore}, dist={dist:F0}g): {chosenText}");

                if (!BotInput.CanAct) return AltarTickResult.Busy;

                // Click the choice
                ctx.Combat.ForceReleaseChannel();
                ClickElement(gc, button);
                _pendingButton = button;
                _pendingAltarEntityId = entityId;
                _clickAttempts = 1;
                _lastClickTime = DateTime.Now;
                _altarStopInitiated = false; // reset for next altar
                Status = $"Clicked altar: {chosenText} (score {bestScore})";
                return AltarTickResult.Busy;
            }

            return AltarTickResult.Nothing;
        }

        /// <summary>Clear transient state on area change (blacklist auto-clears only on new area hash).</summary>
        public void Reset()
        {
            ClearPending();
            _rememberedAltars.Clear();
            Status = "";
        }

        private void ClearPending()
        {
            _pendingButton = null;
            _pendingAltarEntityId = 0;
            _clickAttempts = 0;
            _altarStopInitiated = false;
            _approachAltarId = 0;
            _approachStartedAt = DateTime.MinValue;
            _approachProgressAt = DateTime.MinValue;
            _approachBestDist = float.MaxValue;
            Status = "";
        }

        // ══════════════════════════════════════════════════════════════
        // Scoring
        // ══════════════════════════════════════════════════════════════

        public const int HardBanWeight = -9999;

        private (Element Button, int BestScore, string Chosen, bool Skip)? TryScoreAltar(
            Element label, BotContext ctx)
        {
            try
            {
                var modElements = new List<Element>();
                FindElementsByText(label, "valuedefault", modElements);
                if (modElements.Count < 2) return null;

                var topMods = modElements[0];
                var bottomMods = modElements[1];

                string topClean = CleanText(topMods.Text ?? "");
                string botClean = CleanText(bottomMods.Text ?? "");
                if (string.IsNullOrWhiteSpace(topClean) || string.IsNullOrWhiteSpace(botClean))
                    return null;

                var weights = ctx.Settings.Mechanics.EldritchAltar.ModWeights;
                int topScore = ScoreChoice(topMods, weights);
                int bottomScore = ScoreChoice(bottomMods, weights);

                Element topButton = topMods.Parent;
                Element bottomButton = bottomMods.Parent;
                if (topButton == null || bottomButton == null) return null;

                // Pick the better option
                bool pickTop = topScore >= bottomScore;
                var button = pickTop ? topButton : bottomButton;
                var bestScore = pickTop ? topScore : bottomScore;
                bool hardBanned = bestScore <= HardBanWeight;
                string topShort = topClean.Replace("\n", " | ");
                string botShort = botClean.Replace("\n", " | ");
                if (topShort.Length > 110) topShort = topShort[..110] + "...";
                if (botShort.Length > 110) botShort = botShort[..110] + "...";
                var chosen = pickTop
                    ? $"TOP ({topScore}) [{topShort}] over BOT ({bottomScore}) [{botShort}]"
                    : $"BOT ({bottomScore}) [{botShort}] over TOP ({topScore}) [{topShort}]";

                return (button, bestScore, chosen, hardBanned);
            }
            catch (Exception ex)
            {
                ctx.Log($"[Altar] Score error: {ex.Message}");
                return null;
            }
        }

        private static bool HasHardBanMatching(Dictionary<string, int> userWeights, string needleA, string? needleB = null)
        {
            foreach (var kv in userWeights)
            {
                if (kv.Value > HardBanWeight) continue;
                if (!kv.Key.Contains(needleA, StringComparison.OrdinalIgnoreCase)) continue;
                if (needleB == null || kv.Key.Contains(needleB, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsHardBannedByPattern(string mod, bool isPlayerTarget, Dictionary<string, int> userWeights)
        {
            if (userWeights == null || userWeights.Count == 0) return false;

            // Meteor when you use a Flask
            if (mod.Contains("Meteor", StringComparison.OrdinalIgnoreCase) &&
                mod.Contains("Flask", StringComparison.OrdinalIgnoreCase) &&
                HasHardBanMatching(userWeights, "Meteor", "Flask"))
                return true;

            // Chaos Damage per second during any Flask Effect
            if (mod.Contains("Chaos Damage per second", StringComparison.OrdinalIgnoreCase) &&
                mod.Contains("Flask", StringComparison.OrdinalIgnoreCase) &&
                HasHardBanMatching(userWeights, "ChaosDamage", "Flask"))
                return true;

            // Lose Flask Charges / cannot gain Flask Charges
            if (mod.Contains("Flask Charges", StringComparison.OrdinalIgnoreCase) &&
                (mod.Contains("lose", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("cannot gain", StringComparison.OrdinalIgnoreCase)) &&
                HasHardBanMatching(userWeights, "FlaskCharges"))
                return true;

            // Chaos Resistance / maximum Chaos Resistance (lethal DPS brick for Poison builds on mobs/boss AND dangerous on player)
            if (mod.Contains("Chaos Resistance", StringComparison.OrdinalIgnoreCase) &&
                HasHardBanMatching(userWeights, "ChaosResistance"))
                return true;

            // Reduced Recovery Rate (Life/Mana/ES)
            if (mod.Contains("Recovery Rate", StringComparison.OrdinalIgnoreCase) &&
                (mod.Contains("reduced", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("less", StringComparison.OrdinalIgnoreCase)) &&
                HasHardBanMatching(userWeights, "RecoveryRate"))
                return true;

            // Burning Ground
            if (mod.Contains("Burning Ground", StringComparison.OrdinalIgnoreCase) &&
                HasHardBanMatching(userWeights, "BurningGround"))
                return true;

            // -Maximum Resistances on Player (never confuse with monster +10% max Fire/Cold/Lightning res)
            if (isPlayerTarget && mod.StartsWith("-") &&
                mod.Contains("maximum", StringComparison.OrdinalIgnoreCase) &&
                mod.Contains("Resistance", StringComparison.OrdinalIgnoreCase) &&
                HasHardBanMatching(userWeights, "maximum", "Resistance"))
                return true;

            // Player negative elemental/chaos resistances (Eater: -Cold/-Lightning, Exarch: -Fire/-Chaos)
            // Never confuse with Monster/Boss positive resistance buffs (+80% Cold/Lightning/Fire).
            if (isPlayerTarget && mod.StartsWith("-") &&
                mod.Contains("Resistance", StringComparison.OrdinalIgnoreCase))
            {
                if (mod.Contains("Cold", StringComparison.OrdinalIgnoreCase) &&
                    HasHardBanMatching(userWeights, "Cold", "Resistance"))
                    return true;
                if (mod.Contains("Lightning", StringComparison.OrdinalIgnoreCase) &&
                    HasHardBanMatching(userWeights, "Lightning", "Resistance"))
                    return true;
                if (mod.Contains("Fire", StringComparison.OrdinalIgnoreCase) &&
                    HasHardBanMatching(userWeights, "Fire", "Resistance"))
                    return true;
                if (mod.Contains("Chaos", StringComparison.OrdinalIgnoreCase) &&
                    HasHardBanMatching(userWeights, "Chaos", "Resistance"))
                    return true;
                if (mod.Contains("Elemental", StringComparison.OrdinalIgnoreCase) &&
                    HasHardBanMatching(userWeights, "Elemental", "Resistance"))
                    return true;
            }

            return false;
        }

        private static int ScoreChoice(Element modsElement,
            Dictionary<string, int> userWeights)
        {
            string raw = modsElement.Text ?? string.Empty;
            string cleaned = CleanText(raw);

            var lines = cleaned.Split('\n');
            if (lines.Length == 0) return 0;

            // Line 0 = target type ("Player", "Map boss", "Eldritch Minions").
            // Separate Player elemental resistance debuffs from harmless Monster/Boss elemental resistance buffs,
            // while STILL allowing explicit user bans on Chaos Resistance for Poison builds!
            string targetHeader = lines[0].Trim();
            bool isPlayerTarget = targetHeader.Contains("Player", StringComparison.OrdinalIgnoreCase);
            int net = 0;

            for (int i = 1; i < lines.Length; i++)
            {
                string mod = lines[i].Trim();
                if (string.IsNullOrEmpty(mod)) continue;

                string key = NormalizeLetters(mod);
                if (string.IsNullOrEmpty(key)) continue;

                // Hard-ban pattern guard: any -9999 match immediately disqualifies the entire choice!
                if (IsHardBannedByPattern(mod, isPlayerTarget, userWeights))
                    return HardBanWeight;

                // Protect Monster/Boss positive elemental resistance buffs (+80% Fire/Cold/Lightning, +10% max Ele)
                // from colliding with Player negative elemental resistance bans (Chaos Resistance is NOT skipped here!)
                bool isMonsterEleResBuff = !isPlayerTarget && mod.StartsWith("+") &&
                    mod.Contains("Resistance", StringComparison.OrdinalIgnoreCase) &&
                    !mod.Contains("Chaos", StringComparison.OrdinalIgnoreCase);

                if (!isMonsterEleResBuff && userWeights.TryGetValue(key, out var userWeight))
                {
                    if (userWeight <= HardBanWeight)
                        return HardBanWeight;
                    net += userWeight;
                    continue;
                }

                // Monster/Boss positive resistance or phys-reduction mods are NOT Player debuffs!
                if (!isPlayerTarget)
                {
                    if (mod.StartsWith("+") && mod.Contains("Resistance", StringComparison.OrdinalIgnoreCase))
                    {
                        net += -5;
                        continue;
                    }
                    if (!mod.StartsWith("-") && mod.Contains("Physical Damage Reduction", StringComparison.OrdinalIgnoreCase))
                    {
                        net += -5;
                        continue;
                    }
                    if (mod.Contains("Physical Damage as Extra", StringComparison.OrdinalIgnoreCase) &&
                        !mod.Contains("Chaos", StringComparison.OrdinalIgnoreCase))
                    {
                        net += -15;
                        continue;
                    }
                }

                if (DefaultModWeights.TryGetValue(key, out var defaultWeight))
                {
                    if (defaultWeight <= HardBanWeight)
                        return HardBanWeight;
                    net += defaultWeight;
                }
                else
                {
                    net += ScoreUnknownModFallback(mod);
                }
            }

            return net;
        }

        private static int ScoreUnknownModFallback(string mod)
        {
            if (mod.Contains("Meteor", StringComparison.OrdinalIgnoreCase) &&
                mod.Contains("Flask", StringComparison.OrdinalIgnoreCase)) return -500;
            if (mod.Contains("Chaos Damage per second", StringComparison.OrdinalIgnoreCase) &&
                mod.Contains("Flask", StringComparison.OrdinalIgnoreCase)) return -500;
            if (mod.Contains("Flask Charges", StringComparison.OrdinalIgnoreCase) &&
                (mod.Contains("lose", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("cannot gain", StringComparison.OrdinalIgnoreCase))) return -250;
            if (mod.Contains("Recovery Rate", StringComparison.OrdinalIgnoreCase) &&
                (mod.Contains("reduced", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("less", StringComparison.OrdinalIgnoreCase))) return -250;
            if (mod.Contains("Burning Ground", StringComparison.OrdinalIgnoreCase)) return -120;
            if (mod.Contains("Divine Orb", StringComparison.OrdinalIgnoreCase)) return 100;
            if (mod.Contains("Atlas Drops", StringComparison.OrdinalIgnoreCase) ||
                mod.Contains("increased Quantity", StringComparison.OrdinalIgnoreCase)) return 70;
            if (mod.Contains("increased Rarity", StringComparison.OrdinalIgnoreCase)) return 25;
            if (mod.Contains("Duplicated", StringComparison.OrdinalIgnoreCase)) return 45;
            if (mod.Contains("Stacked Deck", StringComparison.OrdinalIgnoreCase)) return 45;
            if (mod.Contains("Thread", StringComparison.OrdinalIgnoreCase)) return 45;
            if (mod.Contains("Divination Card", StringComparison.OrdinalIgnoreCase)) return 40;
            if (mod.Contains("Exalted Orb", StringComparison.OrdinalIgnoreCase) ||
                mod.Contains("Annulment", StringComparison.OrdinalIgnoreCase)) return 40;
            if (mod.Contains("Scarab", StringComparison.OrdinalIgnoreCase)) return 35;
            if (mod.Contains("Eldritch", StringComparison.OrdinalIgnoreCase) &&
                (mod.Contains("drop", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Ember", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Ichor", StringComparison.OrdinalIgnoreCase))) return 35;
            if (mod.Contains("Chaos Orb", StringComparison.OrdinalIgnoreCase) ||
                mod.Contains("Currency", StringComparison.OrdinalIgnoreCase)) return 30;
            if (mod.Contains("drop", StringComparison.OrdinalIgnoreCase) &&
                (mod.Contains("Orb", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Chisel", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Prism", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Map", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Unique", StringComparison.OrdinalIgnoreCase) ||
                 mod.Contains("Jewel", StringComparison.OrdinalIgnoreCase))) return 20;
            return 0;
        }

        // ══════════════════════════════════════════════════════════════
        // UI element helpers
        // ══════════════════════════════════════════════════════════════

        private static void FindElementsByText(Element element, string searchText, List<Element> results)
        {
            if (element == null) return;
            try
            {
                var text = element.Text ?? "";
                if (text.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                {
                    bool anyChildHasText = false;
                    foreach (var child in element.Children)
                    {
                        if ((child?.Text ?? "").Contains(searchText, StringComparison.OrdinalIgnoreCase))
                        { anyChildHasText = true; break; }
                    }
                    if (!anyChildHasText) { results.Add(element); return; }
                }
                foreach (var child in element.Children)
                    FindElementsByText(child, searchText, results);
            }
            catch { }
        }

        private static bool IsAltarPath(string path)
        {
            return path.Contains("CleansingFireAltar", StringComparison.OrdinalIgnoreCase)
                || path.Contains("TangleAltar", StringComparison.OrdinalIgnoreCase);
        }

        private static Element? FindAltarLabelForEntity(GameController gc, uint entityId)
        {
            try
            {
                var labels = gc.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
                if (labels == null) return null;
                for (int i = 0; i < labels.Count; i++)
                {
                    var lbl = labels[i];
                    if (lbl?.ItemOnGround == null || lbl.Label?.IsVisible != true) continue;
                    if (lbl.ItemOnGround.Id == entityId && IsAltarPath(lbl.ItemOnGround.Path ?? ""))
                        return lbl.Label;
                }
            }
            catch { }
            return null;
        }

        private static Entity? FindEntityById(GameController gc, uint id)
        {
            foreach (var e in gc.EntityListWrapper.OnlyValidEntities)
                if (e.Id == id) return e;
            return null;
        }

        private static SharpDX.RectangleF GetLiveRect(Element element)
        {
            var live = element.GetClientRect();
            return (live.Width >= 5f && live.Height >= 5f) ? live : element.GetClientRectCache;
        }

        private static bool IsElementInsideSafeViewport(GameController gc, Element element)
        {
            var rect = GetLiveRect(element);
            var wr = gc.Window.GetWindowRectangleTimeCache;
            if (wr.Width <= 0f || wr.Height <= 0f) return true;
            return rect.Center.X >= 45f && rect.Center.X <= wr.Width - 45f &&
                   rect.Center.Y >= 40f && rect.Center.Y <= wr.Height - 130f;
        }

        private void ClickElement(GameController gc, Element element)
        {
            var rect = GetLiveRect(element);
            var windowRect = gc.Window.GetWindowRectangleTimeCache;
            var absPos = new Vector2(rect.Center.X + windowRect.X, rect.Center.Y + windowRect.Y);
            Func<Vector2?> correction = () =>
            {
                var r = GetLiveRect(element);
                if (r.Width < 5f || r.Height < 5f) return null;
                var wr = gc.Window.GetWindowRectangleTimeCache;
                return new Vector2(r.Center.X + wr.X, r.Center.Y + wr.Y);
            };
            BotInput.Click(absPos, correction);
        }

        // ══════════════════════════════════════════════════════════════
        // Text normalization
        // ══════════════════════════════════════════════════════════════

        private static readonly Regex RgbRegex = new(@"<[^>]*>", RegexOptions.Compiled);

        private static string CleanText(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string s = text
                .Replace("<valuedefault>", "").Replace("{", "").Replace("}", "")
                .Replace("<enchanted>", "").Replace("\u00a0", "")
                .Replace("gain:", "").Replace("gains:", "");
            return RgbRegex.Replace(s, "");
        }

        internal static string NormalizeLetters(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var buf = new char[value.Length];
            int len = 0;
            foreach (char c in value)
                if (char.IsLetter(c)) buf[len++] = c;
            return new string(buf, 0, len);
        }

        // ══════════════════════════════════════════════════════════════
        // Default mod weights — positive = good, negative = bad
        // Key = NormalizeLetters(mod text), no target prefix needed
        // Users can override any of these via settings
        // ══════════════════════════════════════════════════════════════

        internal static readonly Dictionary<string, int> DefaultModWeights = BuildDefaults();

        /// <summary>
        /// All known altar mod texts for UI enumeration, grouped by default weight.
        /// Key = normalized letters, Value = (display text, default weight).
        /// </summary>
        internal static readonly Dictionary<string, (string Display, int Weight)> AllKnownMods = BuildKnownMods();

        private static Dictionary<string, int> BuildDefaults()
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in BuildKnownMods())
                d[kvp.Key] = kvp.Value.Weight;
            return d;
        }

        private static Dictionary<string, (string Display, int Weight)> BuildKnownMods()
        {
            var d = new Dictionary<string, (string Display, int Weight)>(StringComparer.OrdinalIgnoreCase);

            void Add(string display, int weight)
            {
                var key = NormalizeLetters(display);
                if (!d.ContainsKey(key))
                    d[key] = (display, weight);
            }

            // ────── POSITIVE (rewards) ──────
            Add("#% chance to drop an additional Divine Orb", 100);
            Add("Final Boss drops # additional Divine Orbs", 100);
            Add("#% increased Quantity of Items found in this Area", 70);
            Add("#% increased Atlas Drops found in this Area", 70);
            Add("#% increased Rarity of Items found in this Area", 25); // PoE 3.30: 10-20% Rarity — never override lethal downsides!
            Add("#% chance to drop an additional Lesser Eldritch Ember", 18);
            Add("Final Boss drops # additional Lesser Eldritch Embers", 18);
            Add("#% chance to drop an additional Exceptional Eldritch Ember", 60);
            Add("Final Boss drops # additional Exceptional Eldritch Embers", 60);
            Add("Scarabs dropped by slain Enemies have #% chance to be Duplicated", 60);
            Add("Threads dropped by slain Enemies have #% chance to be Duplicated", 55);
            Add("#% chance to drop an additional Divination Card which rewards League Currency", 55);
            Add("Final Boss drops # additional Divination Cards which reward League Currency", 55);
            Add("#% chance to drop an additional Exalted Orb", 50);
            Add("Final Boss drops # additional Exalted Orbs", 50);
            Add("Divination Cards dropped by slain Enemies have #% chance to be Duplicated", 50);
            Add("Basic Currency Items dropped by slain Enemies have #% chance to be Duplicated", 45);
            Add("#% chance to drop an additional Divination Card which rewards Currency", 45);
            Add("Final Boss drops # additional Divination Cards which reward Currency", 45);
            Add("#% chance to drop an additional Eldritch Exalted Orb", 45);
            Add("#% chance to drop an additional Grand Eldritch Ichor", 40);
            Add("#% chance to drop an additional Grand Eldritch Ember", 40);
            Add("Final Boss drops # additional Grand Eldritch Ichors", 40);
            Add("Final Boss drops # additional Grand Eldritch Embers", 40);
            Add("#% chance to drop an additional Eldritch Orb of Annulment", 38);
            Add("Final Boss drops # additional Eldritch Exalted Orbs", 36);
            Add("#% chance to drop an additional Thread", 35);
            Add("Final Boss drops # additional Threads", 35);
            Add("#% chance to drop an additional Orb of Annulment", 35);
            Add("Final Boss drops # additional Orbs of Annulment", 35);
            Add("Maps dropped by slain Enemies have #% chance to be Duplicated", 35);
            Add("#% chance to drop an additional Ambush Scarab", 32);
            Add("Final Boss drops # additional Ambush Scarabs", 32);
            Add("#% chance to drop an additional Divination Scarab", 30);
            Add("#% chance to drop an additional Domination Scarab", 30);
            Add("Final Boss drops # additional Eldritch Orbs of Annulment", 30);
            Add("Final Boss drops # additional Divination Scarabs", 30);
            Add("Final Boss drops # additional Domination Scarabs", 30);
            Add("Unique Items dropped by slain Enemies have #% chance to be Duplicated", 28);
            Add("#% chance to drop an additional Legion Scarab", 26);
            Add("Final Boss drops # additional Legion Scarabs", 26);
            Add("#% chance to drop an additional Breach Scarab", 25);
            Add("#% chance to drop an additional Vaal Orb", 25);
            Add("Final Boss drops # additional Breach Scarabs", 25);
            Add("#% increased Experience gain", 25);
            Add("#% chance to drop an additional Chaos Orb", 20);
            Add("Final Boss drops # additional Chaos Orbs", 20);
            Add("#% chance to drop an additional Greater Eldritch Ichor", 20);
            Add("#% chance to drop an additional Greater Eldritch Ember", 20);
            Add("Final Boss drops # additional Greater Eldritch Ichors", 20);
            Add("Final Boss drops # additional Greater Eldritch Embers", 20);
            Add("#% chance to drop an additional Regal Orb", 15);

            // ────── NEGATIVE (dangers) ──────
            // Deadly — very high penalty
            Add("#% reduced Recovery Rate of Life, Mana and Energy Shield per Endurance Charge", -500);
            Add("#% reduced Recovery Rate of Life and Energy Shield", -500);
            Add("Take # Chaos Damage per second during any Flask Effect", -500);
            Add("Enemies lose # Flask Charges every # seconds and cannot gain Flask Charges for # seconds after being Hit", -250);
            Add("Enemies cannot gain Flask Charges for # seconds after being Hit", -200);
            Add("Enemies lose # Flask Charges every # seconds", -120);
            Add("Drop Burning Ground on Death, dealing # Fire Damage per second", -150);
            Add("-#% to all maximum Resistances", -250);

            // Dangerous
            Add("Projectiles are fired in random directions", -100);
            Add("#% reduced Defences per Frenzy Charge", -100);
            Add("Non-Damaging Ailments you inflict are reflected back to you", -100);
            Add("Curses you inflict are reflected back to you", -100);
            Add("-#% to Chaos Resistance", -130);
            Add("Nearby Enemies Gain #% of their Physical Damage as Extra Chaos Damage", -75);
            Add("Gain # Grasping Vines per second while Stationary", -70);
            Add("Gain #% of Physical Damage as Extra Chaos Damage", -60);
            Add("-#% to Fire Resistance", -120);
            Add("-#% to Cold Resistance", -130);
            Add("-#% to Lightning Resistance", -130);
            Add("-#% additional Physical Damage Reduction", -100);
            Add("Gain #% of Physical Damage as Extra Cold Damage", -50);
            Add("Gain #% of Physical Damage as Extra Fire Damage", -50);
            Add("Gain #% of Physical Damage as Extra Lightning Damage", -50);
            Add("Damage Penetrates #% of Enemy Elemental Resistances", -75);
            Add("#% chance to be targeted by a Meteor when you use a Flask", -40);
            Add("Hits have #% chance to ignore Enemy Physical Damage Reduction", -40);
            Add("#% additional Physical Damage Reduction", -10);
            Add("+#% to maximum Fire Resistance", -15);
            Add("+#% to maximum Cold Resistance", -15);
            Add("+#% to maximum Lightning Resistance", -15);
            Add("+#% to maximum Chaos Resistance", -15);
            Add("All Damage taken from Hits can Sap you", -25);
            Add("All Damage taken from Hits can Scorch you", -25);
            Add("+#% to Fire Resistance", -10);
            Add("+#% to Cold Resistance", -10);
            Add("+#% to Lightning Resistance", -10);
            Add("+#% to Chaos Resistance", -10);
            Add("Skills fire # additional Projectiles", -55);
            Add("#% increased Area of Effect", -15);
            Add("#% increased Attack Speed", -15);
            Add("#% increased Cast Speed", -15);
            Add("#% increased Flask Charges used", -15);
            Add("#% reduced Flask Effect Duration", -15);
            Add("All Damage can Ignite", -15);
            Add("All Damage can Shock", -15);
            Add("#% increased Movement Speed", -10);
            Add("Hits always Ignite", -12);
            Add("Hits always Shock", -12);

            return d;
        }
    }
}
