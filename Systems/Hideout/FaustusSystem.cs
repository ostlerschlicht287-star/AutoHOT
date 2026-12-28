using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.Elements.Village;
using ExileCore.PoEMemory.MemoryObjects;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AutoExile.Systems
{
    /// <summary>
    /// Drives the Faustus NPC Currency Exchange in Hideout:
    ///   1. Legacy buy mode: Start(wantedMetaSubstring, quantity, payCurrencyBaseName)
    ///   2. Auto-Liquidation & Craft Restock mode: StartLiquidation(ctx, ...)
    ///      - Claims any completed orders first via verified Ctrl+Click
    ///      - Reads owned stock directly from Faustus's "I Have" picker across entire stash
    ///      - Sells excess small currency & cheap scarabs -> Chaos Orb (preserving crafting reserves)
    ///      - Converts excess Chaos Orb -> Divine Orb (keeping ChaosReserve)
    ///      - Auto-buys missing map-crafting orbs (Alchemy / Scouring) when CraftMap ran dry
    ///      - Strict safety: hardcoded high-tier currency blacklist + poe.ninja price deviation guard
    ///        + Gold reserve guard.
    /// </summary>
    public class FaustusSystem
    {
        private const string FaustusPath = "Metadata/NPC/League/Kalguur/VillageFaustusHideout";

        private const int ClickCooldownMs = 115;
        private const float StateTimeoutSeconds = 16f;
        private const int MaxTradesPerVisit = 8;
        private const double MinTradeChaosValue = 8.0;

        // ── Hardcoded NEVER-SELL high-value / essential items ──
        private static readonly HashSet<string> NeverSellBaseNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Divine Orb",
            "Mirror of Kalandra",
            "Mirror Shard",
            "Hinekora's Lock",
            "Fracturing Orb",
            "Fracturing Shard",
            "Sacred Orb",
            "Reflecting Mist",
            "Veiled Orb",
            "Veiled Chaos Orb",
            "Awakener's Orb",
            "Tailoring Orb",
            "Tempering Orb",
            "Orb of Conflict",
            "Orb of Dominance",
            "Eldritch Chaos Orb",
            "Eldritch Exalted Orb",
            "Eldritch Orb of Annulment",
            "Exalted Orb",
            "Orb of Annulment",
            "Scroll of Wisdom",
            "Portal Scroll",
            "Chaos Orb", // Chaos is handled exclusively via the dedicated Chaos -> Divine rule
            "Simulacrum",
            "Simulacrum Splinter", // User sells assembled Simulacrums manually
        };

        // ── Crafting / mapping reserves to ALWAYS keep untouched ──
        private static readonly Dictionary<string, int> KeepReserves = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Orb of Alchemy"]        = 100,
            ["Orb of Scouring"]       = 150,
            ["Orb of Alteration"]     = 60,
            ["Orb of Transmutation"]  = 40,
            ["Orb of Augmentation"]   = 40,
            ["Orb of Chance"]         = 30,
            ["Cartographer's Chisel"] = 40,
            ["Vaal Orb"]              = 60,
            ["Regal Orb"]             = 20,
            ["Orb of Regret"]         = 20,
            ["Orb of Unmaking"]       = 20,
            ["Orb of Horizons"]       = 20,
            ["Chromatic Orb"]         = 40,
            ["Jeweller's Orb"]        = 40,
            ["Orb of Fusing"]         = 40,
            ["Glassblower's Bauble"]  = 20,
            ["Gemcutter's Prism"]     = 10,
            ["Instilling Orb"]        = 15,
            ["Enkindling Orb"]        = 10,
            ["Blessed Orb"]           = 10,
            ["Orb of Binding"]        = 20,
            ["Armourer's Scrap"]      = 40,
            ["Blacksmith's Whetstone"] = 40,
        };

        // ── Whitelisted liquidatable small currencies (sold -> Chaos Orb) ──
        private static readonly HashSet<string> LiquidatableSmallCurrencies = new(StringComparer.OrdinalIgnoreCase)
        {
            "Orb of Alteration",
            "Orb of Augmentation",
            "Orb of Transmutation",
            "Chromatic Orb",
            "Jeweller's Orb",
            "Orb of Fusing",
            "Glassblower's Bauble",
            "Gemcutter's Prism",
            "Orb of Alchemy",
            "Orb of Scouring",
            "Vaal Orb",
            "Regal Orb",
            "Blessed Orb",
            "Orb of Binding",
            "Orb of Horizons",
            "Orb of Regret",
            "Orb of Unmaking",
            "Cartographer's Chisel",
            "Instilling Orb",
            "Enkindling Orb",
            "Orb of Chance",
            "Armourer's Scrap",
            "Blacksmith's Whetstone",
            "Lesser Eldritch Ichor",
            "Greater Eldritch Ichor",
            "Grand Eldritch Ichor",
            "Exceptional Eldritch Ichor",
            "Lesser Eldritch Ember",
            "Greater Eldritch Ember",
            "Grand Eldritch Ember",
            "Exceptional Eldritch Ember",
            "Stacked Deck",
            "Refracting Fog",
            "Diviner's Delirium Orb",
            "Skittering Delirium Orb",
            "Fine Delirium Orb",
            "Cartographer's Delirium Orb",
            "Threaded Delirium Orb",
            "Fossilised Delirium Orb",
            "Blighted Delirium Orb",
            "Singular Delirium Orb",
            "Whispering Delirium Orb",
            "Foreboding Delirium Orb",
            "Thaumaturge's Delirium Orb",
            "Imperial Delirium Orb",
            "Obscured Delirium Orb",
            "Fragmented Delirium Orb",
            "Timeless Delirium Orb",
            "Abyssal Delirium Orb",
        };

        private sealed class ExchangeTrade
        {
            public required string WantBaseName { get; init; }
            public required string HaveBaseName { get; init; }
            public required int MaxSellQty { get; init; }
            public required int KeepReserve { get; init; }
            public required double ExpectedHaveUnitChaos { get; init; }
            public required double ExpectedWantUnitChaos { get; init; }
            public required bool IsCraftRestock { get; init; }
            public int DesiredBuyQty { get; init; }
            public string Label => $"{HaveBaseName} -> {WantBaseName}";
        }

        // ── State ──
        private FaustusState _state = FaustusState.Idle;
        private bool _liquidateMode;
        private DateTime _stateEnteredAt = DateTime.MinValue;
        private DateTime _lastClickAt = DateTime.MinValue;

        // ── Legacy purchase parameters ──
        private string _wantedMetaSubstring = "";
        private int _quantity;
        private string _payCurrencyBaseName = "";
        private int _ordersPlaced;
        private bool _wantItemPicked;
        private bool _payItemPicked;

        // ── Liquidation parameters & tracking ──
        private bool _restockCraftRequested;
        private bool _needChaosRequested;
        private string _missingCraftOrb = "";
        private readonly Dictionary<string, DateTime> _safetySkipCooldowns = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<ExchangeTrade> _tradeQueue = new();
        private ExchangeTrade? _activeTrade;
        private bool _searchTypedForPicker;
        private DateTime _searchTypedAt = DateTime.MinValue;
        private DateTime _pickClickSentAt = DateTime.MinValue;
        private int _pickClickAttempts;
        private bool _haveQtyTyped;
        private bool _wantQtyTyped;
        private int _plannedSellQty;
        private int _plannedWantQty;
        private int _fillVerifyRetries;
        private DateTime _ratioWaitSince = DateTime.MinValue;
        private int _claimClicksDone;
        private bool _didPostTradeClaim;
        private int _dialogRetries;
        private int _wrongNpcRetries;
        private bool _panelLayoutLogged;
        private bool _ordersDiagLogged;
        private bool _loggedRatioDiag;
        private int _placeOrderAttempts;
        private int _ratioRefillRetries;
        private bool _loggedPopupDiag;
        private DateTime _placeClickSentAt = DateTime.MinValue;
        private int _slotsBeforePlace = -1;
        private int _ordersBeforePlace = -1;
        private int _lastAttemptedSellQty;
        private int _lastAttemptedWantQty;

        public bool IsBusy => _state != FaustusState.Idle;
        public string Status { get; private set; } = "";
        public int TradesExecutedLastRun { get; private set; }
        public int OrdersClaimedLastRun { get; private set; }

        /// <summary>Legacy single-item buy mode.</summary>
        public void Start(string wantedItemMetadataSubstring, int quantity, string payCurrencyBaseName)
        {
            _liquidateMode = false;
            _wantedMetaSubstring = wantedItemMetadataSubstring;
            _quantity = quantity;
            _payCurrencyBaseName = payCurrencyBaseName;
            _ordersPlaced = 0;
            _dialogRetries = 0;
            _wrongNpcRetries = 0;
            _wantItemPicked = false;
            _payItemPicked = false;
            TradesExecutedLastRun = 0;
            OrdersClaimedLastRun = 0;
            SetState(FaustusState.WalkingToFaustus);
        }

        /// <summary>
        /// Start automatic stash liquidation + optional crafting orb restock at Faustus.
        /// Claims finished orders, converts excess small currency/scarabs -> Chaos -> Divine,
        /// and restocks missing crafting orbs if CraftMap ran out.
        /// </summary>
        public void StartLiquidation(bool restockCraft = false, string? missingCraftOrb = null, bool needChaos = false)
        {
            _liquidateMode = true;
            _restockCraftRequested = restockCraft;
            _needChaosRequested = needChaos;
            _missingCraftOrb = missingCraftOrb ?? "";
            _tradeQueue.Clear();
            _activeTrade = null;
            _dialogRetries = 0;
            _wrongNpcRetries = 0;
            _wantItemPicked = false;
            _payItemPicked = false;
            _searchTypedForPicker = false;
            _searchTypedAt = DateTime.MinValue;
            _pickClickSentAt = DateTime.MinValue;
            _pickClickAttempts = 0;
            _haveQtyTyped = false;
            _wantQtyTyped = false;
            _plannedSellQty = 0;
            _plannedWantQty = 0;
            _fillVerifyRetries = 0;
            _ratioWaitSince = DateTime.MinValue;
            _claimClicksDone = 0;
            _didPostTradeClaim = false;
            _dialogRetries = 0;
            _ordersDiagLogged = false;
            _loggedRatioDiag = false;
            _placeOrderAttempts = 0;
            _ratioRefillRetries = 0;
            _loggedPopupDiag = false;
            _placeClickSentAt = DateTime.MinValue;
            _slotsBeforePlace = -1;
            _ordersBeforePlace = -1;
            _lastAttemptedSellQty = 0;
            _lastAttemptedWantQty = 0;
            TradesExecutedLastRun = 0;
            OrdersClaimedLastRun = 0;
            SetState(FaustusState.WalkingToFaustus);
            Status = "Faustus: starting stash liquidation";
        }

        public void Cancel(GameController? gc = null, NavigationSystem? nav = null)
        {
            if (nav != null && gc != null)
                nav.Stop(gc);
            _tradeQueue.Clear();
            _activeTrade = null;
            _dialogRetries = 0;
            _wrongNpcRetries = 0;
            SetState(FaustusState.Idle);
        }

        public FaustusResult Tick(BotContext ctx)
        {
            if (_state == FaustusState.Idle)
                return FaustusResult.None;

            if ((DateTime.Now - _stateEnteredAt).TotalSeconds > StateTimeoutSeconds)
            {
                ctx.Log($"[Faustus] Timeout in state {_state} ({Status}) — closing cleanly");
                Status = $"Faustus: timeout in {_state}";
                TryPressEscape(ctx.Game);
                Cancel(ctx.Game, ctx.Navigation);
                return TradesExecutedLastRun > 0 || OrdersClaimedLastRun > 0
                    ? FaustusResult.Succeeded
                    : FaustusResult.Failed;
            }

            return _state switch
            {
                FaustusState.WalkingToFaustus => TickWalkingToFaustus(ctx),
                FaustusState.WaitingForDialog => TickWaitingForDialog(ctx),
                FaustusState.ClickingCurrencyExchange => TickClickingCurrencyExchange(ctx),
                FaustusState.WaitingForPanel => TickWaitingForPanel(ctx),
                // Legacy buy mode
                FaustusState.PickingWantedItem => TickPickingWantedItem(ctx),
                FaustusState.PickingPayCurrency => TickPickingPayCurrency(ctx),
                FaustusState.PlacingOrder => TickPlacingOrder(ctx),
                // Auto-liquidation mode
                FaustusState.ClaimingOrders => TickClaimingOrders(ctx),
                FaustusState.ScanningOwnedStock => TickScanningOwnedStock(ctx),
                FaustusState.LiquidatePickWant => TickLiquidatePickWant(ctx),
                FaustusState.LiquidatePickHave => TickLiquidatePickHave(ctx),
                FaustusState.LiquidateFillAndVerify => TickLiquidateFillAndVerify(ctx),
                FaustusState.LiquidatePlaceOrder => TickLiquidatePlaceOrder(ctx),
                FaustusState.ClosingPanel => TickClosingPanel(ctx),
                FaustusState.Done => FaustusResult.Succeeded,
                FaustusState.Failed => FaustusResult.Failed,
                _ => FaustusResult.InProgress,
            };
        }

        // ══════════════════════════════════════════════════════════════
        // Shared NPC Walk & Open Exchange Panel
        // ══════════════════════════════════════════════════════════════

        private FaustusResult TickWalkingToFaustus(BotContext ctx)
        {
            var gc = ctx.Game;

            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel != null && panel.IsVisible)
            {
                ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                Status = "Faustus: panel already open";
                EnterAfterPanelOpen();
                return FaustusResult.InProgress;
            }

            // Close any lingering Stash / Inventory / MapDevice window so it never blocks clicking Faustus!
            var ui = gc.IngameState.IngameUi;
            if (ui.StashElement?.IsVisible == true || ui.InventoryPanel?.IsVisible == true || ui.MapDeviceWindow?.IsVisible == true)
            {
                if (CanClick() && BotInput.PressKey(Keys.Escape))
                {
                    _lastClickAt = DateTime.Now;
                    Status = "Faustus: closing open stash/UI before talking to NPC";
                }
                return FaustusResult.InProgress;
            }

            // Let previous Stash-close Escape/Space settle before opening Faustus dialog
            if ((DateTime.Now - _stateEnteredAt).TotalMilliseconds < 700)
                return FaustusResult.InProgress;

            var dialog = gc.IngameState.IngameUi.NpcDialog;
            if (dialog != null && dialog.IsVisible)
            {
                ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                Status = "Faustus: dialog already open";
                SetState(FaustusState.ClickingCurrencyExchange);
                return FaustusResult.InProgress;
            }

            var faustus = FindFaustus(gc);
            if (faustus == null)
            {
                Status = "Faustus: NPC not found in hideout";
                if ((DateTime.Now - _stateEnteredAt).TotalSeconds > 3.5)
                {
                    ctx.Log("[Faustus] Faustus NPC not found in hideout — skipping exchange");
                    SetState(FaustusState.Failed);
                    return FaustusResult.Failed;
                }
                return FaustusResult.InProgress;
            }

            // Prefer clicking Faustus's exact ground nameplate label (or Ctrl+Click) when close so an adjacent NPC
            // like Lilly Roth never intercepts the click!
            float distToFaustus = Vector2.Distance(gc.Player.GridPosNum, faustus.GridPosNum);
            if (!ctx.Interaction.IsBusy && distToFaustus <= 32f)
            {
                var labelPos = FindFaustusLabelScreenPos(gc, faustus);
                if (labelPos.HasValue && CanClick())
                {
                    ctx.Navigation.Stop(gc);
                    // Ctrl+LeftClick on Faustus opens Currency Exchange directly in PoE 3.30; fallback to plain click on odd retries
                    bool ok = (_wrongNpcRetries % 2 == 0)
                        ? BotInput.CtrlClick(labelPos.Value)
                        : BotInput.Click(labelPos.Value);
                    if (ok)
                    {
                        _lastClickAt = DateTime.Now;
                        Status = "Faustus: clicking nameplate label";
                        SetState(FaustusState.WaitingForDialog);
                        return FaustusResult.InProgress;
                    }
                }
                else if (_wrongNpcRetries > 0 && distToFaustus <= 24f && CanClick())
                {
                    // Fallback if nameplate isn't visible: aim at Faustus's upper torso/head (offset Y) with Ctrl+Click
                    var scr = gc.IngameState.Camera.WorldToScreen(faustus.BoundsCenterPosNum);
                    var win = gc.Window.GetWindowRectangle();
                    float yOff = _wrongNpcRetries switch { 1 => -24f, 2 => -40f, _ => 8f };
                    var pt = new Vector2(win.X + scr.X, win.Y + scr.Y + yOff);
                    if (BotInput.CtrlClick(pt))
                    {
                        _lastClickAt = DateTime.Now;
                        Status = $"Faustus: direct Ctrl+Click retry #{_wrongNpcRetries}";
                        SetState(FaustusState.WaitingForDialog);
                        return FaustusResult.InProgress;
                    }
                }
            }

            if (ctx.Interaction.IsBusy)
            {
                var interResult = ctx.Interaction.Tick(gc);
                Status = $"Faustus: walking to NPC ({ctx.Interaction.Status})";
                if (interResult == InteractionResult.Succeeded || interResult == InteractionResult.Failed)
                {
                    ctx.Navigation.Stop(gc);
                    SetState(FaustusState.WaitingForDialog);
                }
                return FaustusResult.InProgress;
            }

            ctx.Interaction.InteractWithEntity(faustus, ctx.Navigation, requireProximity: true);
            Status = "Faustus: interacting with NPC";
            return FaustusResult.InProgress;
        }

        private FaustusResult TickWaitingForDialog(BotContext ctx)
        {
            var gc = ctx.Game;

            if (gc.IngameState.IngameUi.CurrencyExchangePanel?.IsVisible == true)
            {
                ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                EnterAfterPanelOpen();
                return FaustusResult.InProgress;
            }

            var dialog = gc.IngameState.IngameUi.NpcDialog;
            if (dialog != null && dialog.IsVisible)
            {
                // Immediately cancel any lingering interaction/navigation so a stray step doesn't close the dialog!
                ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                SetState(FaustusState.ClickingCurrencyExchange);
                return FaustusResult.InProgress;
            }

            if (ctx.Interaction.IsBusy)
            {
                var interResult = ctx.Interaction.Tick(gc);
                Status = $"Faustus: waiting for dialog ({ctx.Interaction.Status})";
                if (interResult == InteractionResult.Failed)
                {
                    ctx.Navigation.Stop(gc);
                    if (_dialogRetries < 3)
                    {
                        _dialogRetries++;
                        ctx.Log($"[Faustus] Interaction failed — retrying ({_dialogRetries}/3)");
                        SetState(FaustusState.WalkingToFaustus);
                        return FaustusResult.InProgress;
                    }
                    SetState(FaustusState.Failed);
                    return FaustusResult.Failed;
                }
                return FaustusResult.InProgress;
            }

            // Interaction ended without dialog opening yet — wait up to 2.2s, then retry walking/clicking
            if ((DateTime.Now - _stateEnteredAt).TotalSeconds > 2.2)
            {
                if (_dialogRetries < 3)
                {
                    _dialogRetries++;
                    ctx.Log($"[Faustus] Dialog did not open — retrying ({_dialogRetries}/3)");
                    SetState(FaustusState.WalkingToFaustus);
                    return FaustusResult.InProgress;
                }
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            Status = "Faustus: waiting for dialog";
            return FaustusResult.InProgress;
        }

        private FaustusResult TickClickingCurrencyExchange(BotContext ctx)
        {
            var gc = ctx.Game;

            if (gc.IngameState.IngameUi.CurrencyExchangePanel?.IsVisible == true)
            {
                ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                EnterAfterPanelOpen();
                return FaustusResult.InProgress;
            }

            var dialog = gc.IngameState.IngameUi.NpcDialog;
            if (dialog == null || !dialog.IsVisible)
            {
                // Brief grace period for dialog animation/flicker before treating as closed
                if ((DateTime.Now - _stateEnteredAt).TotalMilliseconds < 650)
                    return FaustusResult.InProgress;

                ctx.Interaction.Cancel(gc);
                ctx.Navigation.Stop(gc);
                if (_dialogRetries < 3)
                {
                    _dialogRetries++;
                    ctx.Log($"[Faustus] Dialog closed before Exchange clicked — retrying ({_dialogRetries}/3)");
                    SetState(FaustusState.WalkingToFaustus);
                    return FaustusResult.InProgress;
                }
                Status = "Faustus: dialog closed unexpectedly";
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            if (!CanClick()) return FaustusResult.InProgress;

            var lines = dialog.NpcLines;
            if (lines == null || lines.Count == 0)
            {
                Status = "Faustus: no dialog lines";
                return FaustusResult.InProgress;
            }

            foreach (var line in lines)
            {
                if (line?.Text?.Contains("Continue", StringComparison.OrdinalIgnoreCase) == true)
                {
                    Status = "Faustus: clicking Continue";
                    ClickElement(gc, line.Element);
                    return FaustusResult.InProgress;
                }
            }

            foreach (var line in lines)
            {
                if (line?.Text?.Contains("Currency Exchange", StringComparison.OrdinalIgnoreCase) == true ||
                    line?.Text?.Contains("Exchange", StringComparison.OrdinalIgnoreCase) == true)
                {
                    Status = "Faustus: opening Currency Exchange";
                    ClickElement(gc, line.Element);
                    SetState(FaustusState.WaitingForPanel);
                    return FaustusResult.InProgress;
                }
            }

            var lineTexts = string.Join(" | ", lines.Select(l => (l?.Text ?? "").Trim()).Where(t => t.Length > 0).Take(8));
            if (_wrongNpcRetries < 4)
            {
                _wrongNpcRetries++;
                ctx.Log($"[Faustus] Wrong NPC dialog opened ([{lineTexts}]) — closing with Esc and retrying Faustus ({_wrongNpcRetries}/4)");
                BotInput.PressKey(Keys.Escape);
                _lastClickAt = DateTime.Now;
                SetState(FaustusState.WalkingToFaustus);
                return FaustusResult.InProgress;
            }
            ctx.Log($"[Faustus] Wrong NPC dialog persisted after 4 retries ([{lineTexts}]) — aborting cleanly");
            BotInput.PressKey(Keys.Escape);
            SetState(FaustusState.Failed);
            return FaustusResult.Failed;
        }

        private FaustusResult TickWaitingForPanel(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel != null && panel.IsVisible)
            {
                Status = "Faustus: panel opened";
                EnterAfterPanelOpen();
                return FaustusResult.InProgress;
            }

            if ((DateTime.Now - _stateEnteredAt).TotalSeconds < 2.2)
            {
                Status = "Faustus: waiting for exchange panel";
                return FaustusResult.InProgress;
            }

            var dialog = gc.IngameState.IngameUi.NpcDialog;
            if (dialog != null && dialog.IsVisible)
            {
                SetState(FaustusState.ClickingCurrencyExchange);
                return FaustusResult.InProgress;
            }

            if (_dialogRetries < 3)
            {
                _dialogRetries++;
                ctx.Log($"[Faustus] Exchange panel did not open — re-clicking Faustus ({_dialogRetries}/3)");
                SetState(FaustusState.WalkingToFaustus);
                return FaustusResult.InProgress;
            }

            Status = "Faustus: waiting for exchange panel";
            return FaustusResult.InProgress;
        }

        private void EnterAfterPanelOpen()
        {
            if (_liquidateMode)
            {
                _claimClicksDone = 0;
                SetState(FaustusState.ClaimingOrders);
            }
            else
            {
                SetState(FaustusState.PickingWantedItem);
            }
        }

        // ══════════════════════════════════════════════════════════════
        // Auto-Liquidation Mode
        // ══════════════════════════════════════════════════════════════

        private FaustusResult TickClaimingOrders(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible)
            {
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            if (!_panelLayoutLogged)
            {
                _panelLayoutLogged = true;
                LogPanelLayoutOnce(ctx, panel);
            }

            // Wait after panel opens or after a trade for PoE server order elements / instant fills to sync
            int settleMs = _didPostTradeClaim ? 750 : 220;
            if ((DateTime.Now - _stateEnteredAt).TotalMilliseconds < settleMs)
                return FaustusResult.InProgress;

            if (!CanClick()) return FaustusResult.InProgress;

            if (!_ordersDiagLogged)
            {
                _ordersDiagLogged = LogOrdersDiagIfAny(ctx, panel);
            }

            // Debounce claims so PoE has time to clear completed order slots after Ctrl+RightClick ALL
            if ((DateTime.Now - _lastClickAt).TotalMilliseconds < 420)
                return FaustusResult.InProgress;

            var claimable = FindClaimableOrderElement(panel);
            if (claimable != null && _claimClicksDone < 8)
            {
                var clickTarget = FindOrderClaimSlot(claimable, _claimClicksDone) ?? claimable;
                var rect = clickTarget.GetClientRect();
                var center = new Vector2(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f);
                // PoE Currency Exchange shortcut: Ctrl+RightClick claims ALL stacks that fit into inventory at once!
                // Fall back to Ctrl+LeftClick on every 4th retry only in case a partial slot needs a single-stack pull.
                bool useCtrlRightClick = (_claimClicksDone % 4) != 3;
                if (BotInput.CtrlClickUiFast(ToAbsolutePos(gc, center), rightClick: useCtrlRightClick))
                {
                    _lastClickAt = DateTime.Now;
                    _claimClicksDone++;
                    OrdersClaimedLastRun++;
                    Status = $"Faustus: claiming all stacks #{OrdersClaimedLastRun}";
                    ctx.Log($"[Faustus] Claiming completed order #{OrdersClaimedLastRun} ({(useCtrlRightClick ? "Ctrl+RightClick ALL" : "Ctrl+LeftClick")}) at ({rect.Center.X:F0},{rect.Center.Y:F0})");
                }
                return FaustusResult.InProgress;
            }

            if (_didPostTradeClaim)
            {
                // Done claiming instant fills after our trade batch — advance to next queued trade or close
                if (AdvanceToNextTrade(ctx))
                    return FaustusResult.InProgress;
                SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            // Initial claim done -> scan owned stock inside "I Have" picker
            SetState(FaustusState.ScanningOwnedStock);
            Status = "Faustus: scanning owned currency stock";
            return FaustusResult.InProgress;
        }

        private FaustusResult TickScanningOwnedStock(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible)
            {
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            var picker = panel.CurrencyPicker;

            // If picker is open for I Want, close it first
            if (picker != null && picker.IsVisible && picker.IsPickingWantedCurrency)
            {
                if (CanClick())
                {
                    TryPressEscape(gc);
                    _lastClickAt = DateTime.Now;
                }
                return FaustusResult.InProgress;
            }

            // Open "I Have" picker so PoE populates owned stock counts across entire stash
            if (picker == null || !picker.IsVisible)
            {
                if (!CanClick()) return FaustusResult.InProgress;
                var haveBtn = FindHaveButton(panel);
                if (haveBtn != null)
                {
                    ClickElement(gc, haveBtn);
                    Status = "Faustus: opening I Have picker to scan stash stock";
                }
                return FaustusResult.InProgress;
            }

            // Before scanning/queuing new orders, enforce PoE's 10 active orders limit!
            var (slotsUsedScan, slotsMaxScan) = ReadOrderSlotCapacity(panel);
            if (slotsUsedScan >= slotsMaxScan)
            {
                if (FindClaimableOrderElement(panel) != null)
                {
                    ctx.Log($"[Faustus] Order slots full ({slotsUsedScan}/{slotsMaxScan}) with claimable orders — claiming first");
                    _claimClicksDone = 0;
                    SetState(FaustusState.ClaimingOrders);
                    return FaustusResult.InProgress;
                }
                ctx.Log($"[Faustus] Active order limit reached ({slotsUsedScan}/{slotsMaxScan}) and 0 claimable orders — closing panel cleanly");
                SetState(FaustusState.ClosingPanel);
                Status = $"Faustus: {slotsUsedScan}/{slotsMaxScan} orders full — closing";
                return FaustusResult.InProgress;
            }

            // Picker is visible for I Have — read all owned stocks and build prioritized trade queue
            BuildLiquidationQueue(ctx, picker);

            if (_tradeQueue.Count == 0)
            {
                ctx.Log($"[Faustus] Nothing above reserves to liquidate (claimed={OrdersClaimedLastRun})");
                SetState(FaustusState.ClosingPanel);
                Status = "Faustus: nothing to liquidate — closing";
                return FaustusResult.InProgress;
            }

            // NEVER press Escape here — in PoE, Escape closes the entire CurrencyExchangePanel!
            // Keep the already-open "I Have" picker open and pick the first trade's Have item directly!
            ctx.Log($"[Faustus] Queued {_tradeQueue.Count} exchange trades: {string.Join(", ", _tradeQueue.Select(t => t.Label))}");
            AdvanceToNextTrade(ctx);
            return FaustusResult.InProgress;
        }

        private void BuildLiquidationQueue(BotContext ctx, dynamic picker)
        {
            _tradeQueue.Clear();
            var cfg = ctx.Settings.Faustus;
            long gold = ctx.Game.IngameState?.ServerData?.Gold ?? 0;
            if (gold < cfg.MinGoldReserve.Value)
            {
                ctx.Log($"[Faustus] Gold {gold} below reserve {cfg.MinGoldReserve.Value} — skipping new trades");
                return;
            }

            var ownedStock = new Dictionary<string, (int Stock, string Meta)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var opt in picker.Options)
                {
                    if (opt == null) continue;
                    string? baseName = null;
                    string? meta = null;
                    try
                    {
                        var it = opt.ItemType;
                        baseName = it?.BaseName;
                        meta = it?.Metadata;
                    }
                    catch { continue; }
                    if (string.IsNullOrEmpty(baseName)) continue;

                    int stock = ReadOptionStock(opt);
                    if (stock <= 0) continue;

                    if (ownedStock.TryGetValue(baseName, out var prev))
                    {
                        if (stock > prev.Stock)
                            ownedStock[baseName] = (stock, meta ?? prev.Meta);
                    }
                    else
                    {
                        ownedStock[baseName] = (stock, meta ?? "");
                    }
                }
            }
            catch (Exception ex)
            {
                ctx.Log($"[Faustus] Error reading picker stock: {ex.Message}");
            }

            int chaosOwned = ownedStock.TryGetValue("Chaos Orb", out var chEntry) ? chEntry.Stock : 0;
            int divOwnedLog = ownedStock.TryGetValue("Divine Orb", out var divLogEntry) ? divLogEntry.Stock : 0;
            int vividLog = ownedStock.TryGetValue("Vivid Crystallised Lifeforce", out var vivLogEntry) ? vivLogEntry.Stock : 0;
            ctx.Log($"[Faustus] Stock snapshot: Chaos={chaosOwned}, Divine={divOwnedLog}, VividLF={vividLog}, needChaos={_needChaosRequested}");
            double divineChaos = ctx.NinjaPrice.GetPrice("Divine Orb", NinjaPriceCategory.Currency).MinChaosValue;
            if (divineChaos <= 10) divineChaos = 0;

            var candidates = new List<(double PriorityScore, ExchangeTrade Trade)>();

            // 0. Emergency Chaos liquidity: if MapTrade ran out of Chaos Orbs (or Chaos is too low for map batch),
            // sell Divine Orb -> Chaos Orb first (for Delirium 30-map batches, sell enough Divines to cover ~batch*maxChaos!),
            // falling back to Harvest Lifeforce if no Divine Orb is available.
            bool deliAutoBuy = ctx.Settings.MapRolling.RequireDeliriumMirror.Value && ctx.Settings.MapRolling.AutoBuyMapsWhenEmpty.Value;
            int desiredChaosBuffer = deliAutoBuy
                ? Math.Clamp(ctx.Settings.MapRolling.AutoBuyBatchCount.Value * Math.Min(ctx.Settings.MapRolling.AutoBuyMaxChaosPerMap.Value, 35), 250, 900)
                : 50;
            if (_needChaosRequested || chaosOwned < (deliAutoBuy ? 180 : 50))
            {
                bool queuedChaosSource = false;
                if (divineChaos > 20 &&
                    ownedStock.TryGetValue("Divine Orb", out var divEntry) &&
                    divEntry.Stock >= 1)
                {
                    int chaosDeficit = Math.Max((int)Math.Ceiling(divineChaos), desiredChaosBuffer - chaosOwned);
                    int divsToSell = Math.Clamp((int)Math.Ceiling(chaosDeficit / divineChaos), 1, Math.Min(divEntry.Stock, 4));
                    candidates.Add((200000.0, new ExchangeTrade
                    {
                        WantBaseName = "Chaos Orb",
                        HaveBaseName = "Divine Orb",
                        MaxSellQty = divsToSell,
                        KeepReserve = 0,
                        ExpectedHaveUnitChaos = divineChaos,
                        ExpectedWantUnitChaos = 1.0,
                        IsCraftRestock = false,
                        DesiredBuyQty = 0,
                    }));
                    queuedChaosSource = true;
                }

                if (!queuedChaosSource)
                {
                    string[] lifeforceNames =
                    {
                        "Vivid Crystallised Lifeforce",
                        "Wild Crystallised Lifeforce",
                        "Primal Crystallised Lifeforce",
                    };
                    foreach (var lfName in lifeforceNames)
                    {
                        if (ownedStock.TryGetValue(lfName, out var lfEntry) && lfEntry.Stock >= 1500)
                        {
                            double lfUnitC = ctx.NinjaPrice.GetPrice(lfName, NinjaPriceCategory.Currency).MinChaosValue;
                            if (lfUnitC <= 0) lfUnitC = 0.04;
                            int sellQty = Math.Min(lfEntry.Stock, 3500);
                            candidates.Add((200000.0, new ExchangeTrade
                            {
                                WantBaseName = "Chaos Orb",
                                HaveBaseName = lfName,
                                MaxSellQty = sellQty,
                                KeepReserve = 0,
                                ExpectedHaveUnitChaos = lfUnitC,
                                ExpectedWantUnitChaos = 1.0,
                                IsCraftRestock = false,
                                DesiredBuyQty = 0,
                            }));
                            break;
                        }
                    }
                }
            }

            // 1. Unified restock rule for essential & Harvest crafting consumables:
            //    Respects Harvest configured targets (WisdomStock, ScouringStock, AlchemyStock, ChaosStock)
            //    so Harvest NEVER runs dry even when total stash+inventory stock sits between 10 and target!
            var harvestCfg = ctx.Settings.Mechanics.Harvest;
            bool harvestCraftOn = !string.Equals(harvestCfg.Mode.Value, "Skip", StringComparison.OrdinalIgnoreCase)
                                  && harvestCfg.CraftSacredFlora.Value;
            string configuredThread = (ctx.Settings.MapDevice.ThreadName.Value ?? "").Trim();
            bool threadRestockOn = !string.IsNullOrEmpty(configuredThread) && ctx.Settings.MapDevice.ThreadCount.Value > 0;
            bool exaltFocusOn = ctx.Settings.MapRolling.UseExaltedOrbs.Value && ctx.Settings.MapRolling.PreserveExistingMapMods.Value;
            int maxExaltPrice = ctx.Settings.MapRolling.MaxExaltPriceChaos.Value;
            double liveExaltChaos = ctx.NinjaPrice.GetPrice("Exalted Orb", NinjaPriceCategory.Currency).MinChaosValue;
            bool exaltPriceOk = maxExaltPrice <= 0 || liveExaltChaos <= 0 || liveExaltChaos <= maxExaltPrice;
            bool selfRollDeliriumOn = ctx.Settings.MapRolling.RequireDeliriumMirror.Value &&
                !ctx.Settings.MapRolling.PreserveExistingMapMods.Value;
            var orbMinThreshold = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["Orb of Alchemy"]        = selfRollDeliriumOn ? 120 : (harvestCraftOn ? Math.Max(20, harvestCfg.AlchemyStock.Value) : 15),
                ["Orb of Scouring"]       = selfRollDeliriumOn ? 120 : (harvestCraftOn ? Math.Max(25, harvestCfg.ScouringStock.Value) : 15),
                ["Scroll of Wisdom"]      = harvestCraftOn ? Math.Max(40, harvestCfg.WisdomStock.Value) : 20,
                ["Portal Scroll"]         = 20,
                ["Vaal Orb"]              = 12,
                ["Cartographer's Chisel"] = 20,
            };
            if (exaltPriceOk)
                orbMinThreshold["Exalted Orb"] = (exaltFocusOn || selfRollDeliriumOn) ? 25 : 10;
            else if (exaltFocusOn)
                ctx.Log($"[Faustus] Skipping Exalted Orb restock: live price {liveExaltChaos:F1}c > MaxExaltPriceChaos ({maxExaltPrice}c)");
            int knownThreadStock = ctx.MapDevice.GetKnownThreadStock(configuredThread);
            bool threadKnownLow = knownThreadStock >= 0 && knownThreadStock < (threadRestockOn ? Math.Max(30, ctx.Settings.MapDevice.ThreadCount.Value * 30) : 0);
            if (threadRestockOn && (knownThreadStock < 0 || threadKnownLow))
                orbMinThreshold[configuredThread] = Math.Max(30, ctx.Settings.MapDevice.ThreadCount.Value * 30);

            var restockList = new List<string>();
            if (threadRestockOn && (knownThreadStock < 0 || threadKnownLow))
                restockList.Add(configuredThread);
            if (!string.IsNullOrEmpty(_missingCraftOrb))
                restockList.Add(_missingCraftOrb);
            foreach (var m in ctx.Stash.GetExternalMissingCraftingOrbsSnapshot())
            {
                if (!string.IsNullOrWhiteSpace(m))
                    restockList.Add(m);
            }
            restockList.AddRange(new[]
            {
                "Orb of Scouring",
                "Orb of Alchemy",
                "Scroll of Wisdom",
                "Portal Scroll",
                "Vaal Orb",
                "Exalted Orb",
            });

            bool anyEssentialLow = restockList.Any(n =>
            {
                if (string.IsNullOrWhiteSpace(n) || !orbMinThreshold.TryGetValue(n, out int minStock))
                    return false;
                int haveStock = ownedStock.TryGetValue(n, out var st) ? st.Stock : 0;
                return haveStock < minStock;
            });

            if (cfg.AutoRestockCraftingCurrency.Value && (_restockCraftRequested || anyEssentialLow) && chaosOwned >= 15)
            {
                int remainingChaosBudget = Math.Max(0, chaosOwned - 10);
                var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                double priority = 100000.0;
                foreach (var orbName in restockList)
                {
                    if (string.IsNullOrWhiteSpace(orbName) || !tried.Add(orbName)) continue;
                    if (!orbMinThreshold.TryGetValue(orbName, out int minThreshold))
                        continue;

                    int curCraft = ownedStock.TryGetValue(orbName, out var cr) ? cr.Stock : 0;
                    // For Threads stored inside Map Device Storage, honor the real stock read from Map Device!
                    if (orbName.Contains("Thread", StringComparison.OrdinalIgnoreCase))
                    {
                        int mdStock = ctx.MapDevice.GetKnownThreadStock(orbName);
                        if (mdStock >= 0) curCraft = Math.Max(curCraft, mdStock);
                    }
                    if (curCraft >= minThreshold) continue;

                    double unitC = ctx.NinjaPrice.GetPrice(orbName, NinjaPriceCategory.Currency).MinChaosValue;
                    if (unitC <= 0)
                    {
                        unitC = orbName.Equals("Scroll of Wisdom", StringComparison.OrdinalIgnoreCase) ||
                                orbName.Equals("Portal Scroll", StringComparison.OrdinalIgnoreCase)
                            ? 0.02
                            : orbName.Equals("Exalted Orb", StringComparison.OrdinalIgnoreCase) ? 10.0 : 0.35;
                    }
                    // Buy enough to cover multiple maps cleanly (2x target, capped safely per currency type)
                    int desiredTopUp = orbName.Equals("Scroll of Wisdom", StringComparison.OrdinalIgnoreCase) ||
                                       orbName.Equals("Portal Scroll", StringComparison.OrdinalIgnoreCase)
                        ? Math.Clamp(minThreshold * 2, 60, 120)
                        : orbName.Contains("Thread", StringComparison.OrdinalIgnoreCase)
                            ? Math.Clamp(minThreshold + 30, 50, 100)
                        : orbName.Equals("Exalted Orb", StringComparison.OrdinalIgnoreCase) ||
                          orbName.Equals("Vaal Orb", StringComparison.OrdinalIgnoreCase)
                            ? 30
                            : Math.Clamp(minThreshold * 2, 40, 80);
                    int buyQty = Math.Max(20, desiredTopUp - curCraft);
                    int estCap = Math.Max(10, (int)Math.Ceiling(buyQty * unitC * 1.35));
                    int maxPayChaos = Math.Min(remainingChaosBudget, estCap);
                    if (maxPayChaos >= 3)
                    {
                        candidates.Add((priority, new ExchangeTrade
                        {
                            WantBaseName = orbName,
                            HaveBaseName = "Chaos Orb",
                            MaxSellQty = maxPayChaos,
                            KeepReserve = 10,
                            ExpectedHaveUnitChaos = 1.0,
                            ExpectedWantUnitChaos = unitC,
                            IsCraftRestock = true,
                            DesiredBuyQty = buyQty,
                        }));
                        priority -= 100.0;
                        remainingChaosBudget -= maxPayChaos;
                        if (remainingChaosBudget < 5) break;
                    }
                }
            }

            // 2. Excess Chaos Orb -> Divine Orb (frees massive stash space!)
            if (cfg.LiquidateChaosToDivine.Value &&
                divineChaos > 20 &&
                chaosOwned >= cfg.ChaosToDivineTrigger.Value)
            {
                int excessChaos = chaosOwned - cfg.ChaosReserve.Value;
                int divinesCanBuy = (int)(excessChaos / divineChaos);
                if (divinesCanBuy >= 1)
                {
                    int sellChaos = Math.Min(excessChaos, (int)Math.Ceiling(divinesCanBuy * divineChaos * 1.05));
                    candidates.Add((50000.0, new ExchangeTrade
                    {
                        WantBaseName = "Divine Orb",
                        HaveBaseName = "Chaos Orb",
                        MaxSellQty = sellChaos,
                        KeepReserve = cfg.ChaosReserve.Value,
                        ExpectedHaveUnitChaos = 1.0,
                        ExpectedWantUnitChaos = divineChaos,
                        IsCraftRestock = false,
                        DesiredBuyQty = divinesCanBuy,
                    }));
                }
            }

            // 3. Excess small currency & cheap scarabs -> Chaos Orb
            foreach (var kv in ownedStock)
            {
                string name = kv.Key;
                int stock = kv.Value.Stock;
                string meta = kv.Value.Meta;

                if (NeverSellBaseNames.Contains(name)) continue;
                if (_safetySkipCooldowns.TryGetValue(name, out var skipUntil) && DateTime.Now < skipUntil) continue;

                bool isScarab = name.Contains("Scarab", StringComparison.OrdinalIgnoreCase) ||
                                meta.Contains("Scarab", StringComparison.OrdinalIgnoreCase);
                bool isSmallCurr = LiquidatableSmallCurrencies.Contains(name);

                // Never liquidate essential Harvest crafting orbs during a craft-restock visit
                if (_restockCraftRequested &&
                    (string.Equals(name, "Orb of Alchemy", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "Orb of Scouring", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (isScarab && !cfg.LiquidateCheapScarabs.Value) continue;
                if (!isScarab && (!isSmallCurr || !cfg.LiquidateSmallCurrency.Value)) continue;

                int reserve = KeepReserves.TryGetValue(name, out var r) ? r : (isScarab ? 3 : 0);
                int excess = stock - reserve;
                int minStack = isScarab ? 10 : 15;
                if (excess < minStack) continue;

                var cat = isScarab ? NinjaPriceCategory.Scarab : NinjaPriceCategory.Currency;
                double unitChaos = ctx.NinjaPrice.GetPrice(name, cat).MinChaosValue;
                if (unitChaos <= 0 && !isScarab)
                    unitChaos = ctx.NinjaPrice.GetPrice(name, NinjaPriceCategory.Fragment).MinChaosValue;
                if (unitChaos <= 0) continue;

                // Never liquidate expensive scarabs (> 25c each) as "cheap scarabs"
                if (isScarab && unitChaos > 25.0) continue;

                double totalChaos = excess * unitChaos;
                if (totalChaos < MinTradeChaosValue) continue;

                candidates.Add((totalChaos, new ExchangeTrade
                {
                    WantBaseName = "Chaos Orb",
                    HaveBaseName = name,
                    MaxSellQty = excess,
                    KeepReserve = reserve,
                    ExpectedHaveUnitChaos = unitChaos,
                    ExpectedWantUnitChaos = 1.0,
                    IsCraftRestock = false,
                }));
            }

            foreach (var c in candidates.OrderByDescending(x => x.PriorityScore).Take(MaxTradesPerVisit))
                _tradeQueue.Enqueue(c.Trade);
        }

        private bool AdvanceToNextTrade(BotContext ctx)
        {
            if (_tradeQueue.Count == 0)
            {
                _activeTrade = null;
                return false;
            }
            _activeTrade = _tradeQueue.Dequeue();
            _wantItemPicked = false;
            _payItemPicked = false;
            _searchTypedForPicker = false;
            _searchTypedAt = DateTime.MinValue;
            _pickClickSentAt = DateTime.MinValue;
            _pickClickAttempts = 0;
            _haveQtyTyped = false;
            _wantQtyTyped = false;
            _plannedSellQty = 0;
            _plannedWantQty = 0;
            _fillVerifyRetries = 0;
            _loggedRatioDiag = false;
            _ratioWaitSince = DateTime.MinValue;
            _placeOrderAttempts = 0;
            _ratioRefillRetries = 0;
            _loggedPopupDiag = false;
            _placeClickSentAt = DateTime.MinValue;
            _slotsBeforePlace = -1;
            _ordersBeforePlace = -1;
            // Always pick I Have FIRST (picker is already open after ScanningOwnedStock!), then I Want!
            SetState(FaustusState.LiquidatePickHave);
            Status = $"Faustus: preparing {_activeTrade.Label}";
            return true;
        }

        private FaustusResult TickLiquidatePickHave(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible || _activeTrade == null)
            {
                SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            if (BotInput.IsBatchRunning)
                return FaustusResult.InProgress;

            // Dismiss any stray confirmation/warning popup from a previous trade so it never blocks picker clicks
            var (_, strayCancel, _) = FindConfirmationDialogButtons(gc, panel);
            if (strayCancel != null && strayCancel.IsVisible && CanClick())
            {
                var rCancel = strayCancel.GetClientRect();
                BotInput.ClickUiFast(ToAbsolutePos(gc, new Vector2(rCancel.X + rCancel.Width / 2f, rCancel.Y + rCancel.Height / 2f)));
                _lastClickAt = DateTime.Now;
                return FaustusResult.InProgress;
            }

            var picker = panel.CurrencyPicker;
            string? curHave = SafeGetBaseName(() => panel.OfferedItemType?.BaseName);
            if (!_payItemPicked &&
                (picker == null || !picker.IsVisible) &&
                string.Equals(curHave, _activeTrade.HaveBaseName, StringComparison.OrdinalIgnoreCase))
            {
                _searchTypedForPicker = false;
                _pickClickAttempts = 0;
                SetState(FaustusState.LiquidatePickWant);
                return FaustusResult.InProgress;
            }

            if (_payItemPicked)
            {
                if (picker == null || !picker.IsVisible)
                {
                    _searchTypedForPicker = false;
                    _pickClickAttempts = 0;
                    SetState(FaustusState.LiquidatePickWant);
                    return FaustusResult.InProgress;
                }
                // Picker didn't close after click -> click missed or option was clipped/hidden! Retry via SearchBar.
                if ((DateTime.Now - _pickClickSentAt).TotalSeconds > 1.25)
                {
                    _payItemPicked = false;
                    if (_pickClickAttempts >= 3)
                    {
                        ctx.Log($"[Faustus] I Have '{_activeTrade.HaveBaseName}' click did not close picker after 3 tries — skipping");
                        if (!AdvanceToNextTrade(ctx))
                            SetState(FaustusState.ClosingPanel);
                        return FaustusResult.InProgress;
                    }
                    ctx.Log($"[Faustus] I Have '{_activeTrade.HaveBaseName}' picker stayed open — retrying with search (try {_pickClickAttempts}/3)");
                }
                else
                {
                    return FaustusResult.InProgress;
                }
            }

            if (picker != null && picker.IsVisible && !picker.IsPickingWantedCurrency)
            {
                if (_searchTypedForPicker && (DateTime.Now - _searchTypedAt).TotalMilliseconds < 220)
                    return FaustusResult.InProgress;
                if (!CanClick()) return FaustusResult.InProgress;

                var searchBar = FindPickerSearchBar(picker);
                var pickerEl = picker as Element;
                var opt = FindPickerOption(picker, null, _activeTrade.HaveBaseName);
                bool insideViewport = opt != null && IsOptionInsidePickerViewport(gc, pickerEl, searchBar, opt);

                // If previous attempt missed OR option is in a tall/multi-category group (e.g. Eldritch)
                // OR outside visible viewport -> filter via SearchBar first!
                bool preferSearchFirst = _activeTrade.HaveBaseName.Contains("Eldritch", StringComparison.OrdinalIgnoreCase) ||
                                         _activeTrade.HaveBaseName.Contains("Divine", StringComparison.OrdinalIgnoreCase);
                if (!_searchTypedForPicker && (preferSearchFirst || !insideViewport || _pickClickAttempts > 0) && searchBar != null)
                {
                    var r = searchBar.GetClientRect();
                    if (BotInput.ClickAndTypeTextFast(ToAbsolutePos(gc, new Vector2(r.Center.X, r.Center.Y)), _activeTrade.HaveBaseName))
                    {
                        _searchTypedForPicker = true;
                        _searchTypedAt = DateTime.Now;
                        _lastClickAt = DateTime.Now;
                        Status = $"Faustus: searching I Have '{_activeTrade.HaveBaseName}'";
                    }
                    return FaustusResult.InProgress;
                }

                if (opt != null && (insideViewport || (_searchTypedForPicker && IsElementOnScreen(gc, opt))))
                {
                    ClickElement(gc, opt);
                    _payItemPicked = true;
                    _pickClickSentAt = DateTime.Now;
                    _pickClickAttempts++;
                    Status = $"Faustus: selected I Have = {_activeTrade.HaveBaseName}";
                    return FaustusResult.InProgress;
                }

                if ((DateTime.Now - _stateEnteredAt).TotalSeconds > 6.0)
                {
                    ctx.Log($"[Faustus] Could not find I Have '{_activeTrade.HaveBaseName}' (searched={_searchTypedForPicker}) — skipping trade");
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                }
                return FaustusResult.InProgress;
            }

            if (!CanClick()) return FaustusResult.InProgress;
            var haveBtn = FindHaveButton(panel);
            if (haveBtn != null)
            {
                ClickElement(gc, haveBtn);
                _searchTypedForPicker = false;
                _pickClickAttempts = 0;
                Status = $"Faustus: opening I Have picker ({_activeTrade.HaveBaseName})";
            }
            return FaustusResult.InProgress;
        }

        private FaustusResult TickLiquidatePickWant(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible || _activeTrade == null)
            {
                SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            if (BotInput.IsBatchRunning)
                return FaustusResult.InProgress;

            // Dismiss any stray confirmation/warning popup from a previous trade so it never blocks picker clicks
            var (_, strayCancel, _) = FindConfirmationDialogButtons(gc, panel);
            if (strayCancel != null && strayCancel.IsVisible && CanClick())
            {
                var rCancel = strayCancel.GetClientRect();
                BotInput.ClickUiFast(ToAbsolutePos(gc, new Vector2(rCancel.X + rCancel.Width / 2f, rCancel.Y + rCancel.Height / 2f)));
                _lastClickAt = DateTime.Now;
                return FaustusResult.InProgress;
            }

            var picker = panel.CurrencyPicker;
            string? curWant = SafeGetBaseName(() => panel.WantedItemType?.BaseName);
            if (!_wantItemPicked &&
                (picker == null || !picker.IsVisible) &&
                string.Equals(curWant, _activeTrade.WantBaseName, StringComparison.OrdinalIgnoreCase))
            {
                _haveQtyTyped = false;
                _wantQtyTyped = false;
                _plannedSellQty = 0;
                _plannedWantQty = 0;
                _fillVerifyRetries = 0;
                _loggedRatioDiag = false;
                _ratioWaitSince = DateTime.Now;
                SetState(FaustusState.LiquidateFillAndVerify);
                return FaustusResult.InProgress;
            }

            if (_wantItemPicked)
            {
                if (picker == null || !picker.IsVisible)
                {
                    _haveQtyTyped = false;
                    _wantQtyTyped = false;
                    _plannedSellQty = 0;
                    _plannedWantQty = 0;
                    _fillVerifyRetries = 0;
                    _loggedRatioDiag = false;
                    _ratioWaitSince = DateTime.Now;
                    SetState(FaustusState.LiquidateFillAndVerify);
                    return FaustusResult.InProgress;
                }
                if ((DateTime.Now - _pickClickSentAt).TotalSeconds > 1.25)
                {
                    _wantItemPicked = false;
                    if (_pickClickAttempts >= 3)
                    {
                        ctx.Log($"[Faustus] I Want '{_activeTrade.WantBaseName}' click did not close picker after 3 tries — skipping");
                        if (!AdvanceToNextTrade(ctx))
                            SetState(FaustusState.ClosingPanel);
                        return FaustusResult.InProgress;
                    }
                    ctx.Log($"[Faustus] I Want '{_activeTrade.WantBaseName}' picker stayed open — retrying with search (try {_pickClickAttempts}/3)");
                }
                else
                {
                    return FaustusResult.InProgress;
                }
            }

            if (picker != null && picker.IsVisible && picker.IsPickingWantedCurrency)
            {
                if (_searchTypedForPicker && (DateTime.Now - _searchTypedAt).TotalMilliseconds < 220)
                    return FaustusResult.InProgress;
                if (!CanClick()) return FaustusResult.InProgress;

                var searchBar = FindPickerSearchBar(picker);
                var pickerEl = picker as Element;
                var opt = FindPickerOption(picker, null, _activeTrade.WantBaseName);
                bool insideViewport = opt != null && IsOptionInsidePickerViewport(gc, pickerEl, searchBar, opt);

                bool preferSearchFirstWant = _activeTrade.WantBaseName.Contains("Eldritch", StringComparison.OrdinalIgnoreCase) ||
                                             _activeTrade.WantBaseName.Contains("Divine", StringComparison.OrdinalIgnoreCase);
                if (!_searchTypedForPicker && (preferSearchFirstWant || !insideViewport || _pickClickAttempts > 0) && searchBar != null)
                {
                    var r = searchBar.GetClientRect();
                    if (BotInput.ClickAndTypeTextFast(ToAbsolutePos(gc, new Vector2(r.Center.X, r.Center.Y)), _activeTrade.WantBaseName))
                    {
                        _searchTypedForPicker = true;
                        _searchTypedAt = DateTime.Now;
                        _lastClickAt = DateTime.Now;
                        Status = $"Faustus: searching I Want '{_activeTrade.WantBaseName}'";
                    }
                    return FaustusResult.InProgress;
                }

                if (opt != null && (insideViewport || (_searchTypedForPicker && IsElementOnScreen(gc, opt))))
                {
                    ClickElement(gc, opt);
                    _wantItemPicked = true;
                    _pickClickSentAt = DateTime.Now;
                    _pickClickAttempts++;
                    Status = $"Faustus: selected I Want = {_activeTrade.WantBaseName}";
                    return FaustusResult.InProgress;
                }

                if ((DateTime.Now - _stateEnteredAt).TotalSeconds > 6.0)
                {
                    ctx.Log($"[Faustus] Could not find I Want '{_activeTrade.WantBaseName}' (searched={_searchTypedForPicker}) — skipping trade");
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                }
                return FaustusResult.InProgress;
            }

            if (!CanClick()) return FaustusResult.InProgress;
            var wantBtn = FindWantButton(panel);
            if (wantBtn != null)
            {
                ClickElement(gc, wantBtn);
                _searchTypedForPicker = false;
                _pickClickAttempts = 0;
                Status = $"Faustus: opening I Want picker ({_activeTrade.WantBaseName})";
            }
            return FaustusResult.InProgress;
        }

        private FaustusResult TickLiquidateFillAndVerify(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible || _activeTrade == null)
            {
                SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            if (BotInput.IsBatchRunning)
                return FaustusResult.InProgress;

            // Step 0: Compute planned sell & want quantities ONCE from live market ratio
            if (_plannedSellQty <= 0 || _plannedWantQty <= 0)
            {
                if ((DateTime.Now - _ratioWaitSince).TotalMilliseconds < 280)
                    return FaustusResult.InProgress;

                if (!TryReadLiveMarketRatio(panel, out int wantedRatio, out int offeredRatio, _lastAttemptedWantQty, _lastAttemptedSellQty) ||
                    offeredRatio <= 0 || wantedRatio <= 0)
                {
                    if (!_loggedRatioDiag && (DateTime.Now - _ratioWaitSince).TotalSeconds > 1.5)
                    {
                        _loggedRatioDiag = true;
                        string wT = SafeGetBaseName(() => panel.WantedItemCountInput?.TextNoTags ?? panel.WantedItemCountInput?.Text) ?? "null";
                        string oT = SafeGetBaseName(() => panel.OfferedItemCountInput?.TextNoTags ?? panel.OfferedItemCountInput?.Text) ?? "null";
                        string c13 = SafeGetBaseName(() => TryGetChild(panel, 13)?.TextNoTags ?? TryGetChild(panel, 13)?.Text) ?? "null";
                        ctx.Log($"[Faustus] Ratio wait diag ({_activeTrade.Label}): wantBox='{wT}', haveBox='{oT}', child13='{c13}'");
                    }
                    if ((DateTime.Now - _ratioWaitSince).TotalSeconds > 3.2)
                    {
                        ctx.Log($"[Faustus] No live market ratio for {_activeTrade.Label} — skipping");
                        if (!AdvanceToNextTrade(ctx))
                            SetState(FaustusState.ClosingPanel);
                    }
                    return FaustusResult.InProgress;
                }

                // Live price safety check against poe.ninja!
                // Both lower bound (never sell below market) AND upper bound (reject stale ratios from previous trade!)
                // Craft restock (Alchemy / Scouring / Wisdom) is allowed a wider spread because live Faustus
                // rates for cheap crafting orbs routinely differ 30-45% from poe.ninja, and spend is capped by maxPayChaos.
                double liveValueRatio = ((double)wantedRatio * _activeTrade.ExpectedWantUnitChaos) /
                                        ((double)offeredRatio * Math.Max(0.0001, _activeTrade.ExpectedHaveUnitChaos));
                double minAcceptable = _activeTrade.IsCraftRestock
                    ? 0.35
                    : 1.0 - (ctx.Settings.Faustus.MaxPriceDeviationPercent.Value / 100.0);
                double maxAcceptable = _activeTrade.IsCraftRestock ? 3.0 : 1.85;
                if (liveValueRatio > maxAcceptable)
                {
                    // Stale quantity box from previous trade (e.g., 178:1 before PoE refreshed) — wait up to 2.5s, else skip!
                    if ((DateTime.Now - _ratioWaitSince).TotalSeconds < 2.5)
                        return FaustusResult.InProgress;
                    ctx.Log($"[Faustus] SAFETY SKIP {_activeTrade.Label}: suspicious/stale ratio {wantedRatio}:{offeredRatio} ({liveValueRatio:F2}x poe.ninja)");
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }
                if (liveValueRatio < minAcceptable)
                {
                    // Wait up to 2.5s for PoE's Market Ratio element to finish refreshing after picking Have/Want
                    // (otherwise a stale/truncated rate causes a false SAFETY SKIP!).
                    string rawMr = SafeGetBaseName(() => TryGetChild(panel, 14)?.TextNoTags ?? TryGetChild(panel, 14)?.Text) ?? "";
                    bool ratioLooksIncomplete = !rawMr.Contains(':') && !rawMr.Any(char.IsDigit);
                    double waitLimit = ratioLooksIncomplete ? 2.6 : 2.0;
                    if ((DateTime.Now - _ratioWaitSince).TotalSeconds < waitLimit)
                        return FaustusResult.InProgress;
                    ctx.Log($"[Faustus] SAFETY SKIP {_activeTrade.Label}: live ratio {wantedRatio}:{offeredRatio} is {(1.0 - liveValueRatio) * 100:F0}% below poe.ninja (max {(1.0 - minAcceptable) * 100:F0}%, raw='{rawMr.Replace("\n", " ")}') — cooling down 30m");
                    if (!_activeTrade.IsCraftRestock)
                        _safetySkipCooldowns[_activeTrade.HaveBaseName] = DateTime.Now.AddMinutes(30);
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }

                // Compute clean integer sell/want pair directly from continuous market rate
                // (immune to leftover multi-unit numbers like 178:1068 or 178:1407 from prior trade!)
                int availToSell = _activeTrade.MaxSellQty;
                double wantPerHave = (double)wantedRatio / offeredRatio;
                int finalWantQty = (int)Math.Floor(availToSell * wantPerHave);
                // Whenever selling for Chaos Orbs under low-chaos conditions, undercut by 3% so the
                // order instant-fills immediately instead of sitting partially filled!
                if (_activeTrade.WantBaseName.Equals("Chaos Orb", StringComparison.OrdinalIgnoreCase) &&
                    (_needChaosRequested || _activeTrade.HaveBaseName.Equals("Divine Orb", StringComparison.OrdinalIgnoreCase)) &&
                    finalWantQty >= 20)
                {
                    finalWantQty = Math.Max(1, (int)Math.Floor(finalWantQty * 0.97));
                }
                if (_activeTrade.DesiredBuyQty > 0 && finalWantQty > _activeTrade.DesiredBuyQty)
                    finalWantQty = _activeTrade.DesiredBuyQty;

                if (finalWantQty < 1)
                {
                    ctx.Log($"[Faustus] Insufficient excess stock for {_activeTrade.Label} (avail={availToSell}, rate={wantedRatio}:{offeredRatio}) — skipping");
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }

                // Compute exact minimum Have units needed AND re-align finalWantQty UP to match market rate!
                // CRITICAL: if ratio is 11:1 and DesiredBuyQty=26, Ceiling(26/11)=3 Chaos; we MUST ask for
                // 3*11 = 33 Alchemy (NOT 26!), otherwise 3->26 is 22% worse than market and triggers PoE's
                // "worse than market ratio" confirmation popup!
                int finalSellQty = Math.Min(availToSell, Math.Max(1, (int)Math.Ceiling(finalWantQty / wantPerHave)));
                if (_activeTrade.IsCraftRestock || _activeTrade.DesiredBuyQty > 0)
                {
                    int alignedWant = (int)Math.Floor(finalSellQty * wantPerHave);
                    if (alignedWant > finalWantQty)
                        finalWantQty = alignedWant;
                }
                if (finalSellQty <= 0 || finalWantQty <= 0)
                {
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }

                // Initial Gold reserve check
                long curGold = gc.IngameState?.ServerData?.Gold ?? 0;
                long dealGold = ReadDealGoldCost(panel);
                if (dealGold > 0 && curGold - dealGold < ctx.Settings.Faustus.MinGoldReserve.Value)
                {
                    ctx.Log($"[Faustus] Gold guard: deal costs {dealGold}g, would drop below reserve {ctx.Settings.Faustus.MinGoldReserve.Value}g — skipping");
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }

                _plannedSellQty = finalSellQty;
                _plannedWantQty = finalWantQty;
                ctx.Log($"[Faustus] Filling {_activeTrade.Label}: I Have={_plannedSellQty}, I Want={_plannedWantQty} (ratio {wantedRatio}:{offeredRatio}, ninjaRatio={liveValueRatio:F2})");
                Status = $"Faustus: {_plannedSellQty} {_activeTrade.HaveBaseName} -> {_plannedWantQty} {_activeTrade.WantBaseName}";
            }

            Element? haveInput = null;
            try { haveInput = panel.OfferedItemCountInput; } catch { }
            haveInput ??= TryGetChild(panel, 8);

            Element? wantInput = null;
            try { wantInput = panel.WantedItemCountInput; } catch { }
            wantInput ??= TryGetChild(panel, 5);

            if (haveInput == null || !haveInput.IsVisible || wantInput == null || !wantInput.IsVisible)
            {
                ctx.Log("[Faustus] Quantity input boxes not visible — aborting trade");
                if (!AdvanceToNextTrade(ctx))
                    SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            // Step 1: Type I Have quantity (OfferedItemCountInput) without moving OS mouse
            if (!_haveQtyTyped)
            {
                if (!CanClick()) return FaustusResult.InProgress;
                var r = haveInput.GetClientRect();
                if (BotInput.ClickAndTypeTextFast(ToAbsolutePos(gc, new Vector2(r.Center.X, r.Center.Y)), _plannedSellQty.ToString()))
                {
                    _haveQtyTyped = true;
                    _lastClickAt = DateTime.Now;
                }
                return FaustusResult.InProgress;
            }

            // Step 2: Type I Want quantity (WantedItemCountInput) — CRITICAL in PoE so ratio stays exact!
            if (!_wantQtyTyped)
            {
                if (!CanClick()) return FaustusResult.InProgress;
                var r = wantInput.GetClientRect();
                if (BotInput.ClickAndTypeTextFast(ToAbsolutePos(gc, new Vector2(r.Center.X, r.Center.Y)), _plannedWantQty.ToString()))
                {
                    _wantQtyTyped = true;
                    _lastClickAt = DateTime.Now;
                }
                return FaustusResult.InProgress;
            }

            // Step 3: Verify BOTH boxes contain our exact planned integers before placing order!
            if ((DateTime.Now - _lastClickAt).TotalMilliseconds < 180)
                return FaustusResult.InProgress;

            int readHave = ParsePositiveInt(haveInput.TextNoTags ?? haveInput.Text);
            int readWant = ParsePositiveInt(wantInput.TextNoTags ?? wantInput.Text);
            if (readHave != _plannedSellQty || readWant != _plannedWantQty)
            {
                if (_fillVerifyRetries < 2)
                {
                    _fillVerifyRetries++;
                    if (readHave != _plannedSellQty) _haveQtyTyped = false;
                    if (readWant != _plannedWantQty) _wantQtyTyped = false;
                    ctx.Log($"[Faustus] Qty verify mismatch (have={readHave}/{_plannedSellQty}, want={readWant}/{_plannedWantQty}) — retrying ({_fillVerifyRetries}/2)");
                    return FaustusResult.InProgress;
                }
                ctx.Log($"[Faustus] SAFETY ABORT {_activeTrade.Label}: boxes still mismatched (have={readHave}/{_plannedSellQty}, want={readWant}/{_plannedWantQty})");
                if (!AdvanceToNextTrade(ctx))
                    SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            SetState(FaustusState.LiquidatePlaceOrder);
            return FaustusResult.InProgress;
        }

        private FaustusResult TickLiquidatePlaceOrder(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible || _activeTrade == null)
            {
                SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            // Let typed quantity finish & PoE recalculate deal gold cost (observed 15g -> 780g lag)
            if (BotInput.IsBatchRunning || (DateTime.Now - _stateEnteredAt).TotalMilliseconds < 380)
                return FaustusResult.InProgress;

            if (!CanClick() || !BotInput.CanAct) return FaustusResult.InProgress;

            // Final gold check AFTER both quantities were typed!
            long curGold = gc.IngameState?.ServerData?.Gold ?? 0;
            long dealGold = ReadDealGoldCost(panel);
            if (dealGold > 0 && curGold - dealGold < ctx.Settings.Faustus.MinGoldReserve.Value)
            {
                ctx.Log($"[Faustus] Post-fill Gold guard: {dealGold}g exceeds budget — skipping {_activeTrade.Label}");
                if (!AdvanceToNextTrade(ctx))
                    SetState(FaustusState.ClosingPanel);
                return FaustusResult.InProgress;
            }

            // Hard 10 active orders limit check right before placing a new order!
            if (_placeOrderAttempts == 0)
            {
                var (usedSlots, maxSlots) = ReadOrderSlotCapacity(panel);
                if (usedSlots >= maxSlots)
                {
                    if (FindClaimableOrderElement(panel) != null)
                    {
                        ctx.Log($"[Faustus] Order slots full ({usedSlots}/{maxSlots}) before placing {_activeTrade.Label} — claiming completed orders first");
                        _didPostTradeClaim = false;
                        _claimClicksDone = 0;
                        SetState(FaustusState.ClaimingOrders);
                        return FaustusResult.InProgress;
                    }
                    ctx.Log($"[Faustus] Active order limit reached ({usedSlots}/{maxSlots}) — stopping new placements");
                    SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }
            }

            var placeBtn = FindPlaceOrderButton(panel);
            if (placeBtn == null || !placeBtn.IsVisible)
            {
                Status = "Faustus: waiting for Place Order button";
                return FaustusResult.InProgress;
            }

            // If we already clicked Place Order, handle price-change / ratio warning popups AND verify acceptance
            if (_placeOrderAttempts > 0)
            {
                var (confirmBtn, cancelBtn, popupSummary) = FindConfirmationDialogButtons(gc, panel);
                if ((confirmBtn != null || cancelBtn != null) && (DateTime.Now - _placeClickSentAt).TotalMilliseconds >= 220)
                {
                    if (!_loggedPopupDiag)
                    {
                        _loggedPopupDiag = true;
                        ctx.Log($"[Faustus] Confirmation/warning popup detected: '{popupSummary}'");
                    }

                    // Re-verify live market ratio against poe.ninja before confirming a price/ratio warning!
                    bool ratioSafeToConfirm = true;
                    if (TryReadLiveMarketRatio(panel, out int liveW, out int liveO) && liveW > 0 && liveO > 0)
                    {
                        double liveValRatio = ((double)liveW * _activeTrade.ExpectedWantUnitChaos) /
                                              ((double)liveO * Math.Max(0.0001, _activeTrade.ExpectedHaveUnitChaos));
                        double minOk = _activeTrade.IsCraftRestock
                            ? 0.35
                            : 1.0 - (ctx.Settings.Faustus.MaxPriceDeviationPercent.Value / 100.0);
                        double maxOk = _activeTrade.IsCraftRestock ? 3.5 : 2.0;
                        if (liveValRatio < minOk || liveValRatio > maxOk)
                        {
                            ratioSafeToConfirm = false;
                            ctx.Log($"[Faustus] Popup SAFETY CANCEL for {_activeTrade.Label}: live ratio {liveW}:{liveO} ({liveValRatio:F2}x poe.ninja) outside safe bounds");
                        }
                    }

                    if (ratioSafeToConfirm && confirmBtn != null && confirmBtn.IsVisible)
                    {
                        var cmr = confirmBtn.GetClientRect();
                        var cmAbs = ToAbsolutePos(gc, new Vector2(cmr.X + cmr.Width / 2f, cmr.Y + cmr.Height / 2f));
                        if (BotInput.ClickUiFast(cmAbs))
                        {
                            _lastClickAt = DateTime.Now;
                            _placeClickSentAt = DateTime.Now;
                            ctx.Log($"[Faustus] Confirmed warning popup (ratio verified safe) at ({cmAbs.X:F0},{cmAbs.Y:F0})");
                        }
                        return FaustusResult.InProgress;
                    }

                    // Unsafe shift or no Confirm button -> Cancel cleanly and skip trade
                    if (cancelBtn != null && cancelBtn.IsVisible)
                    {
                        var crCancel = cancelBtn.GetClientRect();
                        BotInput.ClickUiFast(ToAbsolutePos(gc, new Vector2(crCancel.X + crCancel.Width / 2f, crCancel.Y + crCancel.Height / 2f)));
                        _lastClickAt = DateTime.Now;
                    }
                    else
                    {
                        TryPressEscape(gc);
                        _lastClickAt = DateTime.Now;
                    }
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }

                int curSlotsNow = ReadOrderSlotsUsed(panel);
                int curOrdersNow = 0;
                try { curOrdersNow = panel.OrderElements?.Count ?? 0; } catch { }
                bool slotsIncreased = _slotsBeforePlace >= 0 && curSlotsNow > _slotsBeforePlace;
                bool ordersIncreased = _ordersBeforePlace >= 0 && curOrdersNow > _ordersBeforePlace;
                if (slotsIncreased || ordersIncreased)
                {
                    TradesExecutedLastRun++;
                    ctx.Log($"[Faustus] Order CONFIRMED #{TradesExecutedLastRun}: {_activeTrade.Label} ({_plannedSellQty} -> {_plannedWantQty}, slots={_slotsBeforePlace}->{curSlotsNow}, orders={_ordersBeforePlace}->{curOrdersNow}, attempts={_placeOrderAttempts})");
                    Status = $"Faustus: confirmed order #{TradesExecutedLastRun} ({_activeTrade.Label})";
                    _didPostTradeClaim = true;
                    _claimClicksDone = 0;
                    SetState(FaustusState.ClaimingOrders);
                    return FaustusResult.InProgress;
                }

                if ((DateTime.Now - _placeClickSentAt).TotalMilliseconds < 700)
                    return FaustusResult.InProgress;

                // If PoE auto-adjusted the ratio boxes mid-order (market price shifted), re-fill ONCE with fresh live rate!
                if (_ratioRefillRetries < 1)
                {
                    int boxHave = ParsePositiveInt(SafeGetBaseName(() => panel.OfferedItemCountInput?.TextNoTags ?? panel.OfferedItemCountInput?.Text));
                    int boxWant = ParsePositiveInt(SafeGetBaseName(() => panel.WantedItemCountInput?.TextNoTags ?? panel.WantedItemCountInput?.Text));
                    if ((boxHave > 0 && boxHave != _plannedSellQty) || (boxWant > 0 && boxWant != _plannedWantQty))
                    {
                        _ratioRefillRetries++;
                        ctx.Log($"[Faustus] Live price shifted mid-order (boxes {boxHave}->{boxWant}, planned {_plannedSellQty}->{_plannedWantQty}) — re-evaluating fresh ratio");
                        _plannedSellQty = 0;
                        _plannedWantQty = 0;
                        _haveQtyTyped = false;
                        _wantQtyTyped = false;
                        _placeOrderAttempts = 0;
                        _loggedPopupDiag = false;
                        _ratioWaitSince = DateTime.Now;
                        SetState(FaustusState.LiquidateFillAndVerify);
                        return FaustusResult.InProgress;
                    }
                }

                if (_placeOrderAttempts >= 3)
                {
                    // Log any visible overlay/popup children so we never miss a new PoE confirmation layout
                    LogUnexpectedModalDiag(ctx, gc, panel);
                    ctx.Log($"[Faustus] ORDER NOT PLACED (slots={curSlotsNow}, orders={curOrdersNow}, gold={dealGold}, have={_plannedSellQty}, want={_plannedWantQty}) after {_placeOrderAttempts} attempts — skipping {_activeTrade.Label}");
                    if (!AdvanceToNextTrade(ctx))
                        SetState(FaustusState.ClosingPanel);
                    return FaustusResult.InProgress;
                }
            }

            // Snapshot slots & orders BEFORE clicking so we can verify real acceptance
            if (_placeOrderAttempts == 0)
            {
                _slotsBeforePlace = ReadOrderSlotsUsed(panel);
                try { _ordersBeforePlace = panel.OrderElements?.Count ?? 0; } catch { _ordersBeforePlace = 0; }
                _lastAttemptedSellQty = _plannedSellQty;
                _lastAttemptedWantQty = _plannedWantQty;
            }

            var b16 = TryGetChild(panel, 16);
            var b16Child = b16?.GetChildAtIndex(0);
            // Click b16Child FIRST (confirmed working on 3/3 successful placements), then rotate to b16 -> placeBtn
            Element clickBtn = _placeOrderAttempts switch
            {
                0 => (b16Child != null && b16Child.IsVisible && b16Child.GetClientRect().Width >= 40) ? b16Child : placeBtn,
                1 => (b16 != null && b16.IsVisible && b16.GetClientRect().Width >= 80) ? b16 : placeBtn,
                _ => placeBtn
            };

            string btnTxt = SafeGetBaseName(() => placeBtn.TextNoTags ?? placeBtn.Text) ?? "";
            string slotsTxt = SafeGetBaseName(() => TryGetChild(panel, 19)?.TextNoTags ?? TryGetChild(panel, 19)?.Text) ?? "?";
            var cr = clickBtn.GetClientRect();
            var clickAbs = ToAbsolutePos(gc, new Vector2(cr.X + cr.Width / 2f, cr.Y + cr.Height / 2f));
            if (!BotInput.ClickUiFast(clickAbs))
                return FaustusResult.InProgress;

            _lastClickAt = DateTime.Now;
            _placeClickSentAt = DateTime.Now;
            _placeOrderAttempts++;
            ctx.Log($"[Faustus] Click Place Order try {_placeOrderAttempts}/3: {_activeTrade.Label} ({_plannedSellQty} -> {_plannedWantQty}, gold={dealGold}, slots={slotsTxt}, orders={_ordersBeforePlace}, btn='{btnTxt}' clickAbs=({clickAbs.X:F0},{clickAbs.Y:F0}))");
            Status = $"Faustus: confirming order ({_activeTrade.Label})";
            return FaustusResult.InProgress;
        }

        private FaustusResult TickClosingPanel(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible)
            {
                ctx.Log($"[Faustus] Liquidation finished (trades={TradesExecutedLastRun}, claimed={OrdersClaimedLastRun})");
                SetState(FaustusState.Done);
                return FaustusResult.Succeeded;
            }

            if (CanClick())
            {
                TryPressEscape(gc);
                _lastClickAt = DateTime.Now;
                Status = "Faustus: closing exchange panel";
            }
            return FaustusResult.InProgress;
        }

        // ══════════════════════════════════════════════════════════════
        // Legacy Single-Item Buy Mode (preserved intact)
        // ══════════════════════════════════════════════════════════════

        private FaustusResult TickPickingWantedItem(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible)
            {
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            var picker = panel.CurrencyPicker;
            if (_wantItemPicked)
            {
                if (picker != null && picker.IsVisible)
                    return FaustusResult.InProgress;
                SetState(FaustusState.PickingPayCurrency);
                return FaustusResult.InProgress;
            }

            if (picker != null && picker.IsVisible && picker.IsPickingWantedCurrency)
            {
                var option = FindPickerOption(picker, _wantedMetaSubstring, null);
                if (option == null) return FaustusResult.InProgress;
                if (!CanClick()) return FaustusResult.InProgress;
                ClickElement(gc, option);
                _wantItemPicked = true;
                return FaustusResult.InProgress;
            }

            if (!CanClick()) return FaustusResult.InProgress;
            var wantBtn = FindWantButton(panel);
            if (wantBtn != null) ClickElement(gc, wantBtn);
            return FaustusResult.InProgress;
        }

        private FaustusResult TickPickingPayCurrency(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible)
            {
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            var picker = panel.CurrencyPicker;
            if (_payItemPicked)
            {
                if (picker != null && picker.IsVisible)
                    return FaustusResult.InProgress;
                SetState(FaustusState.PlacingOrder);
                return FaustusResult.InProgress;
            }

            if (picker != null && picker.IsVisible && picker.IsPickingWantedCurrency)
                return FaustusResult.InProgress;

            if (picker != null && picker.IsVisible && !picker.IsPickingWantedCurrency)
            {
                var option = FindPickerOption(picker, null, _payCurrencyBaseName);
                if (option == null) return FaustusResult.InProgress;
                if (!CanClick()) return FaustusResult.InProgress;
                ClickElement(gc, option);
                _payItemPicked = true;
                return FaustusResult.InProgress;
            }

            if (!CanClick()) return FaustusResult.InProgress;
            var haveBtn = FindHaveButton(panel);
            if (haveBtn != null) ClickElement(gc, haveBtn);
            return FaustusResult.InProgress;
        }

        private FaustusResult TickPlacingOrder(BotContext ctx)
        {
            var gc = ctx.Game;
            var panel = gc.IngameState.IngameUi.CurrencyExchangePanel;
            if (panel == null || !panel.IsVisible)
            {
                SetState(FaustusState.Failed);
                return FaustusResult.Failed;
            }

            if (!CanClick()) return FaustusResult.InProgress;
            var placeBtn = FindPlaceOrderButton(panel);
            if (placeBtn != null && placeBtn.IsVisible)
            {
                ClickElement(gc, placeBtn);
                _ordersPlaced++;
                if (_ordersPlaced >= _quantity)
                {
                    SetState(FaustusState.Done);
                    return FaustusResult.Succeeded;
                }
                _wantItemPicked = false;
                _payItemPicked = false;
                SetState(FaustusState.PickingWantedItem);
            }
            return FaustusResult.InProgress;
        }

        // ══════════════════════════════════════════════════════════════
        // Resilient PoE 3.30 UI Element Discovery Helpers
        // ══════════════════════════════════════════════════════════════

        private static Element? FindWantButton(Element panel)
        {
            var e = TryGetChild(panel, 7)?.GetChildAtIndex(0);
            if (e != null && e.IsVisible) return e;
            return TryGetChild(panel, 7);
        }

        private static Element? FindHaveButton(Element panel)
        {
            var e = TryGetChild(panel, 10)?.GetChildAtIndex(0);
            if (e != null && e.IsVisible) return e;
            return TryGetChild(panel, 10);
        }

        private static Element? FindPlaceOrderButton(Element panel)
        {
            // 1. Recursive search for the smallest button-sized visible element matching "Place Order" / RU text
            var byText = FindButtonByTextRecursive(panel, 4, "Place Order", "Разместить");
            if (byText != null) return byText;

            // 2. PoE 1 (ExileCore 3.30) canonical index first: panel[16][0] (from original AutoExile)
            var b16Child = TryGetChild(panel, 16)?.GetChildAtIndex(0);
            if (b16Child != null && b16Child.IsVisible && b16Child.GetClientRect().Width >= 50) return b16Child;
            var b16 = TryGetChild(panel, 16);
            if (b16 != null && b16.IsVisible && b16.GetClientRect().Width >= 50 && b16.GetClientRect().Height <= 80) return b16;

            // 3. Last resort: PoE 2 index [15]
            var b15 = TryGetChild(panel, 15);
            if (b15 != null && b15.IsVisible && b15.GetClientRect().Width >= 50 && b15.GetClientRect().Height <= 80) return b15;
            return null;
        }

        private static Element? FindButtonByTextRecursive(Element el, int depth, params string[] needles)
        {
            if (el == null || !el.IsVisible) return null;
            Element? best = null;
            float bestArea = float.MaxValue;

            void Visit(Element node, int d)
            {
                if (node == null || !node.IsVisible) return;
                var r = node.GetClientRect();
                bool sizeOk = r.Width >= 50 && r.Width <= 380 && r.Height >= 18 && r.Height <= 76;
                string? txt = null;
                try { txt = node.TextNoTags ?? node.Text; } catch { }
                if (sizeOk && !string.IsNullOrEmpty(txt))
                {
                    foreach (var n in needles)
                    {
                        if (txt.Contains(n, StringComparison.OrdinalIgnoreCase))
                        {
                            float area = r.Width * r.Height;
                            if (area < bestArea)
                            {
                                bestArea = area;
                                best = node;
                            }
                            break;
                        }
                    }
                }
                if (d <= 0) return;
                try
                {
                    foreach (var c in node.Children)
                    {
                        if (c != null && c.IsVisible) Visit(c, d - 1);
                    }
                }
                catch { }
            }

            Visit(el, depth);
            return best;
        }

        private static int ParsePositiveInt(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var digits = Regex.Replace(text, @"[^\d]", "");
            return int.TryParse(digits, out int val) && val > 0 ? val : 0;
        }

        private static void LogPanelLayoutOnce(BotContext ctx, CurrencyExchangePanel panel)
        {
            try
            {
                var parts = new List<string>();
                for (int i = 0; i < Math.Min(22, panel.Children.Count); i++)
                {
                    var c = panel.Children[i];
                    if (c == null || !c.IsVisible) continue;
                    var r = c.GetClientRect();
                    string t = (c.TextNoTags ?? c.Text ?? "").Replace("\r", "").Replace("\n", " ").Trim();
                    if (string.IsNullOrEmpty(t) && c.Children.Count > 0)
                    {
                        try { t = (c.Children[0]?.TextNoTags ?? c.Children[0]?.Text ?? "").Replace("\r", "").Replace("\n", " ").Trim(); } catch { }
                    }
                    if (t.Length > 24) t = t.Substring(0, 24);
                    parts.Add($"[{i}]({r.Width:F0}x{r.Height:F0}:'{t}')");
                }
                int orderCount = 0;
                try { orderCount = panel.OrderElements?.Count ?? 0; } catch { }
                ctx.Log($"[Faustus] Panel layout (orders={orderCount}): {string.Join(" ", parts)}");
            }
            catch { }
        }

        private static Element? FindPickerSearchBar(dynamic picker)
        {
            try
            {
                Element? sb = picker.SearchBar;
                if (sb != null && sb.IsVisible) return sb;
            }
            catch { }
            try
            {
                Element? pEl = picker as Element;
                if (pEl != null)
                {
                    // Search anywhere inside the picker (PoE 1 places the filter box near the bottom,
                    // while other layouts place it near the top; support 800x600 where height is 12-17px).
                    Element? namedMatch = null;
                    Element? fallbackMatch = null;
                    float bestFallbackY = float.MinValue;
                    void Walk(Element el, int depth)
                    {
                        if (el == null || !el.IsVisible || depth > 4) return;
                        var r = el.GetClientRect();
                        if (depth >= 1 && r.Width >= 80 && r.Height >= 10 && r.Height <= 36)
                        {
                            string txt = (el.TextNoTags ?? el.Text ?? "").Trim();
                            if (txt.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                                txt.Contains("Filter", StringComparison.OrdinalIgnoreCase))
                            {
                                namedMatch ??= el;
                            }
                            else if (string.IsNullOrEmpty(txt) && r.Width >= 110 && r.Width <= 420 && r.Top > bestFallbackY)
                            {
                                bestFallbackY = r.Top;
                                fallbackMatch = el;
                            }
                        }
                        if (el.Children != null)
                        {
                            for (int i = 0; i < el.Children.Count; i++)
                                Walk(el.Children[i], depth + 1);
                        }
                    }
                    Walk(pEl, 0);
                    if (namedMatch != null) return namedMatch;
                    if (fallbackMatch != null) return fallbackMatch;
                }
            }
            catch { }
            return null;
        }

        private static bool TryReadLiveMarketRatio(CurrencyExchangePanel panel, out int wantedRatio, out int offeredRatio, int ignoreStaleWant = 0, int ignoreStaleHave = 0)
        {
            wantedRatio = 0;
            offeredRatio = 0;

            // 1. PoE 1 (3.30) confirmed Market Ratio element [14] (and fallback [13]) — immune to stale input boxes!
            bool sawNoStockOrUnselected = false;
            foreach (int idx in new[] { 14, 13 })
            {
                try
                {
                    var mrEl = TryGetChild(panel, idx);
                    if (mrEl == null || !mrEl.IsVisible) continue;
                    string? mrText = mrEl.TextNoTags ?? mrEl.Text;
                    if (IsNoStockOrPlaceholderText(mrText)) sawNoStockOrUnselected = true;
                    if (TryParseRatioText(mrText, out wantedRatio, out offeredRatio))
                        return true;
                    foreach (var ch in mrEl.Children)
                    {
                        var ct = ch?.TextNoTags ?? ch?.Text;
                        if (IsNoStockOrPlaceholderText(ct)) sawNoStockOrUnselected = true;
                        if (TryParseRatioText(ct, out wantedRatio, out offeredRatio))
                            return true;
                    }
                    var tipChildren = mrEl.Tooltip?.Children;
                    if (tipChildren != null)
                    {
                        for (int i = 0; i < tipChildren.Count; i++)
                        {
                            var t = tipChildren[i]?.TextNoTags ?? tipChildren[i]?.Text;
                            if (TryParseRatioText(t, out wantedRatio, out offeredRatio))
                                return true;
                        }
                    }
                }
                catch { }
            }

            // CRITICAL: When PoE displays "Market Ratio: No Stock" (or "Select cur"),
            // NEVER fall back to the default 1 : 1 quantity boxes — that creates stuck 1:1 orders!
            if (sawNoStockOrUnselected)
                return false;

            // 2. Fallback: PoE auto-fills WantedItemCountInput and OfferedItemCountInput — reduce by GCD
            // Ignore exact leftover numbers from the immediately preceding trade (unplaced/stale boxes)
            // and reject default 1:1 placeholders when no real Market Ratio was present.
            try
            {
                string? wTxt = panel.WantedItemCountInput?.TextNoTags ?? panel.WantedItemCountInput?.Text;
                string? oTxt = panel.OfferedItemCountInput?.TextNoTags ?? panel.OfferedItemCountInput?.Text;
                if (int.TryParse(Regex.Replace(wTxt ?? "", @"[^\d]", ""), out int wVal) &&
                    int.TryParse(Regex.Replace(oTxt ?? "", @"[^\d]", ""), out int oVal) &&
                    wVal > 0 && oVal > 0)
                {
                    if (wVal == 1 && oVal == 1)
                        return false;
                    if (ignoreStaleWant > 0 && ignoreStaleHave > 0 && wVal == ignoreStaleWant && oVal == ignoreStaleHave)
                        return false;

                    int g = Gcd(wVal, oVal);
                    wantedRatio = wVal / g;
                    offeredRatio = oVal / g;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private static bool IsNoStockOrPlaceholderText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.Contains("No Stock", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Select cur", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Нет в наличии", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Выберите валюту", StringComparison.OrdinalIgnoreCase);
        }

        private static (Element? ConfirmBtn, Element? CancelBtn, string Summary) FindConfirmationDialogButtons(
            GameController gc,
            CurrencyExchangePanel exchangePanel)
        {
            try
            {
                var ui = gc.IngameState?.IngameUi;
                if (ui == null) return (null, null, "");
                long exAddr = exchangePanel?.Address ?? 0;

                // 1. Check PoE's dedicated PopUpWindow first (price/ratio change & confirmation modals live here),
                //    then overlay children inside CurrencyExchangePanel itself (index >= 21, e.g. ratio warning modal),
                //    then visible top-level IngameUi modal children up to depth 8.
                var roots = new List<Element>();
                try
                {
                    var pop = ui.PopUpWindow;
                    if (pop != null && pop.IsVisible && (exAddr == 0 || pop.Address != exAddr))
                        roots.Add(pop);
                }
                catch { }

                try
                {
                    long pickerAddr = 0;
                    try { pickerAddr = (exchangePanel?.CurrencyPicker as Element)?.Address ?? 0; } catch { }
                    if (exchangePanel?.Children != null)
                    {
                        for (int i = 21; i < exchangePanel.Children.Count; i++)
                        {
                            var ov = exchangePanel.Children[i];
                            if (ov == null || !ov.IsVisible) continue;
                            if (pickerAddr != 0 && ov.Address == pickerAddr) continue;
                            if (ov.GetClientRect().Width >= 120)
                                roots.Add(ov);
                        }
                    }
                }
                catch { }

                foreach (var child in ui.Children)
                {
                    if (child == null || !child.IsVisible) continue;
                    if (exAddr != 0 && child.Address == exAddr) continue;
                    if (roots.Any(r => r.Address == child.Address)) continue;
                    roots.Add(child);
                }

                foreach (var root in roots)
                {
                    var confirm = FindButtonByTextRecursive(root, 8,
                        "Confirm", "Accept", "Continue", "Proceed", "Yes", "OK", "Place Order",
                        "Подтвердить", "Принять", "Продолжить", "Да");
                    var cancel = FindButtonByTextRecursive(root, 8,
                        "Cancel", "Decline", "No", "Close", "Отмена", "Нет");
                    if (confirm == null && cancel == null) continue;

                    // Validate button dimensions so we don't accidentally match tiny HUD labels
                    bool validConfirm = confirm != null && confirm.IsVisible &&
                        confirm.GetClientRect() is var cr && cr.Width >= 36 && cr.Width <= 320 && cr.Height >= 14 && cr.Height <= 68;
                    bool validCancel = cancel != null && cancel.IsVisible &&
                        cancel.GetClientRect() is var xr && xr.Width >= 36 && xr.Width <= 320 && xr.Height >= 14 && xr.Height <= 68;
                    if (!validConfirm && !validCancel) continue;

                    var texts = new List<string>();
                    CollectTextsRecursive(root, 6, texts);
                    string summary = string.Join(" | ", texts.Take(8));
                    if (summary.Length > 180) summary = summary.Substring(0, 180);
                    return (validConfirm ? confirm : null, validCancel ? cancel : null, summary);
                }
            }
            catch { }
            return (null, null, "");
        }

        private static void LogUnexpectedModalDiag(BotContext ctx, GameController gc, CurrencyExchangePanel panel)
        {
            try
            {
                var parts = new List<string>();
                var pop = gc.IngameState?.IngameUi?.PopUpWindow;
                if (pop != null && pop.IsVisible)
                {
                    var t = new List<string>();
                    CollectTextsRecursive(pop, 6, t);
                    parts.Add($"PopUpWindow(ch={pop.ChildCount}):'{string.Join("|", t.Take(6))}'");
                }
                if (panel.Children != null && panel.Children.Count > 21)
                {
                    for (int i = 21; i < panel.Children.Count; i++)
                    {
                        var c = panel.Children[i];
                        if (c == null || !c.IsVisible) continue;
                        var t = new List<string>();
                        CollectTextsRecursive(c, 5, t);
                        parts.Add($"panel[{i}](ch={c.ChildCount}):'{string.Join("|", t.Take(6))}'");
                    }
                }
                if (parts.Count > 0)
                    ctx.Log($"[Faustus] Modal diag on failed place: {string.Join(" ; ", parts)}");
            }
            catch { }
        }

        private static (int Used, int Max) ReadOrderSlotCapacity(CurrencyExchangePanel panel)
        {
            int parsedUsed = -1;
            int parsedMax = 10;
            try
            {
                bool Search(Element? el, int depth)
                {
                    if (el == null || !el.IsVisible || depth < 0) return false;
                    string? s = el.TextNoTags ?? el.Text;
                    if (!string.IsNullOrEmpty(s))
                    {
                        var m = Regex.Match(s, @"(\d+)\s*/\s*(\d+)");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int used) &&
                            int.TryParse(m.Groups[2].Value, out int max) && max >= 1 && max <= 20)
                        {
                            parsedUsed = used;
                            parsedMax = max;
                            return true;
                        }
                    }
                    var ch = el.Children;
                    if (ch != null)
                    {
                        for (int i = 0; i < ch.Count; i++)
                        {
                            if (Search(ch[i], depth - 1)) return true;
                        }
                    }
                    return false;
                }

                if (!Search(TryGetChild(panel, 19), 2))
                {
                    for (int i = 0; i < Math.Min(22, panel.Children.Count); i++)
                    {
                        if (i == 19) continue;
                        if (Search(panel.Children[i], 1)) break;
                    }
                }
            }
            catch { }

            int liveOrders = 0;
            try { liveOrders = panel.OrderElements?.Count ?? 0; } catch { }
            int effectiveUsed = Math.Max(parsedUsed, liveOrders);
            return (effectiveUsed, parsedMax);
        }

        private static int ReadOrderSlotsUsed(CurrencyExchangePanel panel)
        {
            try
            {
                int Search(Element? el, int depth)
                {
                    if (el == null || !el.IsVisible || depth < 0) return -1;
                    string? s = el.TextNoTags ?? el.Text;
                    if (!string.IsNullOrEmpty(s))
                    {
                        var m = Regex.Match(s, @"(\d+)\s*/\s*(\d+)");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int used) &&
                            int.TryParse(m.Groups[2].Value, out int max) && max >= 1 && max <= 20)
                            return used;
                    }
                    var ch = el.Children;
                    if (ch != null)
                    {
                        for (int i = 0; i < ch.Count; i++)
                        {
                            int found = Search(ch[i], depth - 1);
                            if (found >= 0) return found;
                        }
                    }
                    return -1;
                }

                int v = Search(TryGetChild(panel, 19), 2);
                if (v >= 0) return v;
                for (int i = 0; i < Math.Min(22, panel.Children.Count); i++)
                {
                    if (i == 19) continue;
                    v = Search(panel.Children[i], 1);
                    if (v >= 0) return v;
                }
            }
            catch { }
            return -1;
        }

        private static bool TryParseRatioText(string? text, out int left, out int right)
        {
            left = 0;
            right = 0;
            if (string.IsNullOrEmpty(text)) return false;
            // Support both integer ("1 : 6", "89 : 20") and decimal ("4.45 : 1", "1 : 7.9") ratios
            var m = Regex.Match(text, @"(\d[\d,]*(?:\.\d+)?)\s*:\s*(\d[\d,]*(?:\.\d+)?)");
            if (!m.Success) return false;
            string lStr = m.Groups[1].Value.Replace(",", "");
            string rStr = m.Groups[2].Value.Replace(",", "");
            if (!double.TryParse(lStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lVal) ||
                !double.TryParse(rStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double rVal) ||
                lVal <= 0 || rVal <= 0)
                return false;

            int lInt = (int)Math.Round(lVal * 100.0);
            int rInt = (int)Math.Round(rVal * 100.0);
            if (lInt <= 0 || rInt <= 0) return false;
            int g = Gcd(lInt, rInt);
            left = lInt / g;
            right = rInt / g;
            return left > 0 && right > 0;
        }

        private static int Gcd(int a, int b)
        {
            a = Math.Abs(a);
            b = Math.Abs(b);
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return a > 0 ? a : 1;
        }

        private static bool LogOrdersDiagIfAny(BotContext ctx, CurrencyExchangePanel panel)
        {
            try
            {
                var orderEls = panel.OrderElements;
                if (orderEls == null || orderEls.Count == 0) return false;
                var summaries = new List<string>();
                int idx = 0;
                foreach (var oe in orderEls)
                {
                    if (oe == null || !oe.IsVisible) { idx++; continue; }
                    var texts = new List<string>();
                    CollectTextsRecursive(oe, 4, texts);
                    var r = oe.GetClientRect();
                    string joined = string.Join("|", texts.Take(6));
                    if (joined.Length > 60) joined = joined.Substring(0, 60);
                    summaries.Add($"#{idx}({r.Width:F0}x{r.Height:F0},ch={oe.Children.Count}:'{joined}')");
                    idx++;
                }
                if (summaries.Count > 0)
                {
                    ctx.Log($"[Faustus] Orders diag ({summaries.Count}): {string.Join(" ; ", summaries)}");
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void CollectTextsRecursive(Element el, int depth, List<string> dst)
        {
            if (el == null || !el.IsVisible || dst.Count >= 10) return;
            try
            {
                string? t = (el.TextNoTags ?? el.Text)?.Replace("\r", "").Replace("\n", " ").Trim();
                // Filter out non-Latin/non-Cyrillic icon glyph garbage seen on order headers
                if (!string.IsNullOrEmpty(t) && t.Any(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= 'А' && c <= 'я')))
                    dst.Add(t);
                if (depth <= 0) return;
                foreach (var c in el.Children)
                {
                    if (c != null && c.IsVisible) CollectTextsRecursive(c, depth - 1, dst);
                }
            }
            catch { }
        }

        private static Element? FindClaimableOrderElement(CurrencyExchangePanel panel)
        {
            try
            {
                var orderEls = panel.OrderElements;
                if (orderEls != null)
                {
                    foreach (var oe in orderEls)
                    {
                        if (oe == null || !oe.IsVisible) continue;
                        if (ContainsTextRecursive(oe, "Complete", 4) ||
                            ContainsTextRecursive(oe, "Claim", 4) ||
                            ContainsTextRecursive(oe, "100%", 4) ||
                            ContainsTextRecursive(oe, "Заверш", 4) ||
                            ContainsTextRecursive(oe, "Забрать", 4))
                            return oe;
                        // Also claim partially filled orders (e.g. "Buying|Selling|155|0|215") when any currency is ready!
                        if (HasPartiallyFilledOrder(oe))
                            return oe;
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool HasPartiallyFilledOrder(Element oe)
        {
            try
            {
                var texts = new List<string>();
                void Collect(Element el, int depth)
                {
                    if (el == null || !el.IsVisible || depth < 0) return;
                    var t = el.TextNoTags ?? el.Text;
                    if (!string.IsNullOrWhiteSpace(t)) texts.Add(t.Trim());
                    var ch = el.Children;
                    if (ch != null)
                        for (int i = 0; i < ch.Count; i++)
                            Collect(ch[i], depth - 1);
                }
                Collect(oe, 4);
                // Pattern in PoE 3.30: "Buying", "Selling", "<filled>", "<remaining>", "<total>"
                int idx = texts.FindIndex(t => t.Equals("Selling", StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && idx + 1 < texts.Count && ParsePositiveInt(texts[idx + 1]) > 0)
                    return true;
            }
            catch { }
            return false;
        }

        private static Element? FindOrderClaimSlot(Element orderEl, int attempt = 0)
        {
            // Confirmed from live screenshot:
            // On ORDER COMPLETED cards, LEFT box holds bought currency (e.g. 33 Alchemy),
            // and RIGHT box can hold refund/change (e.g. 1 Chaos Orb).
            // Start with LEFT box ("Buying") and alternate to RIGHT box on even/odd clicks so both clear.
            try
            {
                var slots = new List<(Element El, float X)>();
                foreach (var c in orderEl.Children)
                {
                    if (c == null || !c.IsVisible) continue;
                    var r = c.GetClientRect();
                    if (r.Width >= 32 && r.Width <= 80 && r.Height >= 32 && r.Height <= 80)
                    {
                        slots.Add((c, r.X));
                        continue;
                    }
                    foreach (var gc in c.Children)
                    {
                        if (gc == null || !gc.IsVisible) continue;
                        var gr = gc.GetClientRect();
                        if (gr.Width >= 32 && gr.Width <= 80 && gr.Height >= 32 && gr.Height <= 80)
                            slots.Add((gc, gr.X));
                    }
                }

                if (slots.Count == 0)
                    return null;
                slots.Sort((a, b) => a.X.CompareTo(b.X)); // leftmost ("Buying") first, rightmost (change) second
                return slots[attempt % slots.Count].El;
            }
            catch { }
            return null;
        }

        private static long ReadDealGoldCost(Element panel)
        {
            // PoE 1 (3.30) confirmed layout: [15] is the Gold Cost element (e.g. '?' or '12,450')
            try
            {
                var goldEl = TryGetChild(panel, 15);
                var txt = goldEl?.TextNoTags ?? goldEl?.Text;
                if (!string.IsNullOrEmpty(txt))
                {
                    var digits = Regex.Replace(txt, @"[^\d]", "");
                    if (long.TryParse(digits, out var val))
                        return val;
                }
            }
            catch { }
            return 0;
        }

        private static int ReadOptionStock(dynamic opt)
        {
            try
            {
                int s = (int)opt.Stock;
                if (s > 0) return s;
            }
            catch { }

            try
            {
                Element? el = opt as Element;
                if (el != null)
                {
                    // tachikoma layout: [1, 0].Text contains owned stock count
                    string? t = el.GetChildFromIndices(1, 0)?.TextNoTags ?? el.GetChildFromIndices(1, 0)?.Text;
                    if (!string.IsNullOrEmpty(t))
                    {
                        var digits = Regex.Replace(t, @"[^\d]", "");
                        if (int.TryParse(digits, out var parsed))
                            return parsed;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static bool ContainsTextRecursive(Element el, string needle, int maxDepth)
        {
            try
            {
                if (!string.IsNullOrEmpty(el.Text) &&
                    el.Text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (maxDepth <= 0) return false;
                foreach (var c in el.Children)
                {
                    if (c != null && ContainsTextRecursive(c, needle, maxDepth - 1))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static Element? TryGetChild(Element parent, int index)
        {
            try { return parent.GetChildAtIndex(index); } catch { return null; }
        }

        private static string? SafeGetBaseName(Func<string?> getter)
        {
            try { return getter(); } catch { return null; }
        }

        private static bool IsElementOnScreen(GameController gc, Element el)
        {
            try
            {
                if (!el.IsVisible) return false;
                var wr = gc.Window.GetWindowRectangle();
                var r = el.GetClientRect();
                return r.Width > 6 && r.Height > 6 &&
                       r.Center.X > 10 && r.Center.X < wr.Width - 10 &&
                       r.Center.Y > 10 && r.Center.Y < wr.Height - 10;
            }
            catch { return false; }
        }

        private static bool IsOptionInsidePickerViewport(GameController gc, Element? pickerEl, Element? searchBar, Element opt)
        {
            if (!IsElementOnScreen(gc, opt)) return false;
            if (pickerEl == null || !pickerEl.IsVisible) return true;
            try
            {
                var pr = pickerEl.GetClientRect();
                var or = opt.GetClientRect();
                if (pr.Width < 120 || pr.Height < 120) return true;
                float minY = pr.Top + 65f;
                if (searchBar != null && searchBar.IsVisible)
                {
                    var sr = searchBar.GetClientRect();
                    if (sr.Bottom > pr.Top && sr.Bottom < pr.Bottom - 40f)
                        minY = MathF.Max(minY, sr.Bottom + 4f);
                }
                float maxY = pr.Bottom - 12f;
                return or.Center.X >= pr.Left + 8f &&
                       or.Center.X <= pr.Right - 22f &&
                       or.Center.Y >= minY &&
                       or.Center.Y <= maxY;
            }
            catch { return false; }
        }

        private void SetState(FaustusState newState)
        {
            _state = newState;
            _stateEnteredAt = DateTime.Now;
        }

        private bool CanClick()
        {
            return (DateTime.Now - _lastClickAt).TotalMilliseconds >= ClickCooldownMs
                   && BotInput.CanAct && !BotInput.IsBatchRunning;
        }

        private bool ClickElement(GameController gc, Element element)
        {
            try
            {
                var rect = element.GetClientRect();
                var center = new Vector2(rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f);
                if (BotInput.ClickUiFast(ToAbsolutePos(gc, center)))
                {
                    _lastClickAt = DateTime.Now;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void TryPressEscape(GameController gc)
        {
            try
            {
                if (gc?.IngameState?.IngameUi?.CurrencyExchangePanel?.IsVisible == true)
                    BotInput.PressKey(Keys.Escape);
            }
            catch { }
        }

        private static Vector2 ToAbsolutePos(GameController gc, Vector2 clientPos)
        {
            var wr = gc.Window.GetWindowRectangle();
            return new Vector2(wr.X + clientPos.X, wr.Y + clientPos.Y);
        }

        private static Entity? FindFaustus(GameController gc)
        {
            foreach (var entity in gc.EntityListWrapper.OnlyValidEntities)
            {
                if (entity.Path?.Contains(FaustusPath, StringComparison.OrdinalIgnoreCase) == true)
                    return entity;
            }
            return null;
        }

        private static Vector2? FindFaustusLabelScreenPos(GameController gc, Entity faustus)
        {
            try
            {
                var labels = gc.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels == null) return null;
                var win = gc.Window.GetWindowRectangle();
                foreach (var lbl in labels)
                {
                    if (lbl?.Label == null || !lbl.Label.IsVisible) continue;
                    var item = lbl.ItemOnGround;
                    if (item == null) continue;
                    bool match = item.Id == faustus.Id
                        || item.Path?.Contains(FaustusPath, StringComparison.OrdinalIgnoreCase) == true;
                    if (!match) continue;
                    var r = lbl.Label.GetClientRect();
                    if (r.Width >= 10 && r.Height >= 6
                        && r.Center.X > 10 && r.Center.X < win.Width - 10
                        && r.Center.Y > 10 && r.Center.Y < win.Height - 10)
                    {
                        return new Vector2(win.X + r.Center.X, win.Y + r.Center.Y);
                    }
                }
            }
            catch { }
            return null;
        }

        private static Element? FindPickerOption(
            dynamic picker,
            string? metaSubstring,
            string? baseName)
        {
            try
            {
                foreach (var option in picker.Options)
                {
                    if (option == null) continue;
                    var itemType = option.ItemType;
                    if (itemType == null) continue;

                    string? meta = itemType.Metadata;
                    string? bname = itemType.BaseName;

                    if (metaSubstring != null)
                    {
                        if (meta?.Contains(metaSubstring, StringComparison.OrdinalIgnoreCase) == true)
                            return (Element)option;
                    }
                    else if (baseName != null)
                    {
                        if (bname?.Equals(baseName, StringComparison.OrdinalIgnoreCase) == true)
                            return (Element)option;
                    }
                }
            }
            catch { }
            return null;
        }
    }

    public enum FaustusResult
    {
        None,
        InProgress,
        Succeeded,
        Failed,
    }

    internal enum FaustusState
    {
        Idle,
        WalkingToFaustus,
        WaitingForDialog,
        ClickingCurrencyExchange,
        WaitingForPanel,
        // Legacy buy states
        PickingWantedItem,
        PickingPayCurrency,
        PlacingOrder,
        // Auto-liquidation states
        ClaimingOrders,
        ScanningOwnedStock,
        LiquidatePickWant,
        LiquidatePickHave,
        LiquidateFillAndVerify,
        LiquidatePlaceOrder,
        ClosingPanel,
        Done,
        Failed,
    }
}
