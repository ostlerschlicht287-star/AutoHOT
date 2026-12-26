using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AutoExile.Systems
{
    public enum MapTradeResult
    {
        None,
        InProgress,
        Succeeded,
        Failed,
    }

    /// <summary>
    /// Automates PoE 3.30 in-game asynchronous map buying via The Market ('/' hotkey) ->
    /// Travel to Hideout -> Seller's Merchant Tab (PurchaseWindow) -> /hideout.
    /// Enforces a strict two-layer price safety guard (Market row filter + hovered Ctrl+C Note verification)
    /// so expensive currencies (Divine/Exalted/Mirror) and Corrupted/Unique maps are never purchased.
    /// </summary>
    public class AsyncMapTradeSystem
    {
        // ── Win32 Clipboard (thread-safe, no STA requirement) ──
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        private const uint CF_UNICODETEXT = 13;

        // ── Regexes ──
        private static readonly Regex TierRegex = new(@"\(Tier\s+(\d+)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QtyRegex = new(@"^(?:(\d+(?:\.\d+)?)\s*[x×]|[x×]\s*(\d+(?:\.\d+)?))$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex InlinePriceRegex = new(@"^(\d+(?:\.\d+)?)\s*[x×]?\s+((?:Chaos|Divine|Exalted|Vaal|Chromatic|Regal|Sacred|Annulment)\s+Orb|Orb\s+of\s+[A-Za-z]+|Jeweller'?s\s+Orb|Mirror\s+of\s+Kalandra)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PureNumberRegex = new(@"^(\d+(?:\.\d+)?)$", RegexOptions.Compiled);
        private static readonly Regex NotePriceRegex = new(@"Note:\s*~(?:b/o|price)\s+(\d+(?:\.\d+)?)\s+([a-zA-Z0-9\-' ]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // ── Limits & timeouts ──
        private const float HardTotalTimeoutSeconds = 240f;
        private const float MaxTeleportWaitSeconds = 12f;
        private const float MaxPurchaseWindowWaitSeconds = 6f;
        private const float MaxSearchResultsWaitSeconds = 8f;
        private const float MaxReturnHomeWaitSeconds = 10f;
        private const int MaxGoldFeePerMap = 5000;
        private const int MaxSellersPerSession = 10;
        private const int MinFreeInventorySlots = 4;

        // Known PoE unique map titles (Market rows don't always contain the literal word "Unique")
        private static readonly string[] KnownUniqueMapSubstrings =
        {
            "Acton's Nightmare", "Caer Blaidd", "Death and Taxes", "Doryani's Machinarium",
            "Hall of Grandmasters", "Hallowed Ground", "Maelström of Chaos", "Maelstrom of Chaos",
            "Mao Kun", "Oba's Cursed Trove", "Olmec's Sanctum", "Pillars of Arun",
            "Poorjoy's Asylum", "Putrid Cloister", "The Coward's Trial", "The Twilight Temple",
            "The Vinktar Square", "Vaults of Atziri", "Whakawairua Tuahu", "The Beachhead",
            "Untainted Paradise", "Cortex", "Altered Distant Memory", "Augmented Distant Memory",
            "Rewritten Distant Memory", "Twisted Distant Memory", "Replica Cortex",
            "Replica Pillars", "Replica Poorjoy", "Starfall Crater",
        };

        // ── State machine ──
        private enum TradeState
        {
            Idle,
            ClosePanels,
            OpenMarket,
            SetRarityNonUnique,
            EnsureMapFilters,
            TypeMinTier,
            TypeMaxTier,
            SetCorruptedNo,
            ClickSearch,
            WaitResults,
            SelectAndTeleport,
            WaitTeleport,
            WaitMerchantWindow,
            InspectMerchantItem,
            VerifyMerchantItemPrice,
            WaitBuyConfirm,
            ReturnHome,
            CloseMarketAndFinish,
        }

        private TradeState _state = TradeState.Idle;
        private bool _finishSucceeded;
        private string _finishReason = "";
        private bool _filtersCleared;
        private bool _rarityDropdownClicked;
        private bool _rarityOptionClicked;
        private bool _corruptedExpanded;
        private bool _corruptedDropdownClicked;
        private bool _corruptedOptionClicked;
        private bool _sessionFiltersApplied;
        private DateTime _sessionStartedAt = DateTime.MinValue;
        private DateTime _stateEnteredAt = DateTime.MinValue;
        private DateTime _lastActionAt = DateTime.MinValue;

        // ── Config ──
        private int _minTier = 16;
        private int _maxTier = 16;
        private int _targetBatchCount = 25;
        private int _maxChaosPerMap = 10;
        private int _minGoldReserve = 50000;
        private Action<string>? _log;

        // ── Session tracking ──
        private long _homeAreaHash;
        private string _homeAreaName = "";
        private int _mapsBought;
        private int _sellersVisited;
        private int _openMarketAttempts;
        private int _searchAttempts;
        private int _scrollAttempts;
        private int _returnHomeAttempts;
        private readonly HashSet<string> _triedSellers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _unavailableCurrencies = new(StringComparer.OrdinalIgnoreCase);

        // ── Current seller / item tracking ──
        private long _preTeleportAreaHash;
        private string _currentSeller = "";
        private string _currentListingCurrency = "";
        private int _mapsBoughtOnSeller;
        private int _consecutiveBuyFailsOnSeller;
        private readonly HashSet<long> _triedMerchantItemAddrs = new();

        private long _pendingItemAddr;
        private Vector2 _pendingItemAbsPos;
        private int _pendingItemTier;
        private string _pendingVerifiedPrice = "";
        private string _pendingVerifiedCurrency = "";
        private int _preBuyQualifiedCount;
        private int _preBuyTotalMapsCount;

        public bool IsBusy => _state != TradeState.Idle;
        public string Status { get; private set; } = "";
        public int MapsBoughtThisSession => _mapsBought;
        public bool RanOutOfChaos { get; private set; }

        public void Start(
            GameController gc,
            int minTier,
            int maxTier,
            int batchCount,
            int maxChaosPerMap,
            int minGoldReserve,
            Action<string>? log = null)
        {
            _minTier = Math.Clamp(minTier, 1, 16);
            _maxTier = Math.Clamp(Math.Max(maxTier, _minTier), _minTier, 16);
            _targetBatchCount = Math.Clamp(batchCount, 1, 30);
            _maxChaosPerMap = Math.Clamp(maxChaosPerMap, 1, 20);
            _minGoldReserve = Math.Max(0, minGoldReserve);
            _log = log;

            _homeAreaHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
            _homeAreaName = gc.Area?.CurrentArea?.Name ?? "";
            _mapsBought = 0;
            _sellersVisited = 0;
            _openMarketAttempts = 0;
            _searchAttempts = 0;
            _scrollAttempts = 0;
            _returnHomeAttempts = 0;
            _triedSellers.Clear();
            _unavailableCurrencies.Clear();
            _triedMerchantItemAddrs.Clear();
            _sessionFiltersApplied = false;
            RanOutOfChaos = false;

            _sessionStartedAt = DateTime.Now;
            SetState(TradeState.ClosePanels, $"Starting map restock (T{_minTier}-T{_maxTier}, target {_targetBatchCount}, max {_maxChaosPerMap}c)");
            _log?.Invoke($"[MapTrade] Started: T{_minTier}-T{_maxTier}, batch={_targetBatchCount}, maxChaos={_maxChaosPerMap}c, gold={GetGold(gc)}");
        }

        public void Cancel()
        {
            _state = TradeState.Idle;
            Status = "";
        }

        public MapTradeResult Tick(BotContext ctx)
        {
            if (_state == TradeState.Idle)
                return MapTradeResult.None;

            var gc = ctx.Game;
            if (gc == null || !gc.InGame || gc.Player == null)
            {
                Status = "MapTrade: waiting for game";
                return MapTradeResult.InProgress;
            }

            // Hard total timeout guard — if we are in a seller's hideout, return home first!
            if ((DateTime.Now - _sessionStartedAt).TotalSeconds > HardTotalTimeoutSeconds && _state != TradeState.ReturnHome)
            {
                _log?.Invoke($"[MapTrade] Session hard timeout ({HardTotalTimeoutSeconds:F0}s), bought={_mapsBought} — returning home");
                SetState(TradeState.ReturnHome, "Restock timeout — returning to own hideout");
            }

            if (BotInput.IsBatchRunning)
                return MapTradeResult.InProgress;

            return _state switch
            {
                TradeState.ClosePanels => TickClosePanels(gc),
                TradeState.OpenMarket => TickOpenMarket(gc),
                TradeState.SetRarityNonUnique => TickSetRarityNonUnique(gc),
                TradeState.EnsureMapFilters => TickEnsureMapFilters(gc),
                TradeState.TypeMinTier => TickTypeTier(gc, isMin: true),
                TradeState.TypeMaxTier => TickTypeTier(gc, isMin: false),
                TradeState.SetCorruptedNo => TickSetCorruptedNo(gc),
                TradeState.ClickSearch => TickClickSearch(gc),
                TradeState.WaitResults => TickWaitResults(gc),
                TradeState.SelectAndTeleport => TickSelectAndTeleport(gc),
                TradeState.WaitTeleport => TickWaitTeleport(gc),
                TradeState.WaitMerchantWindow => TickWaitMerchantWindow(gc),
                TradeState.InspectMerchantItem => TickInspectMerchantItem(gc),
                TradeState.VerifyMerchantItemPrice => TickVerifyMerchantItemPrice(gc),
                TradeState.WaitBuyConfirm => TickWaitBuyConfirm(gc),
                TradeState.ReturnHome => TickReturnHome(gc),
                TradeState.CloseMarketAndFinish => TickCloseMarketAndFinish(gc),
                _ => MapTradeResult.None,
            };
        }

        // ══════════════════════════════════════════════════════════════
        // States
        // ══════════════════════════════════════════════════════════════

        private MapTradeResult TickClosePanels(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            if (ui == null) return MapTradeResult.InProgress;

            // If Market is already open and no blocking panels are open, go straight to filters
            bool blockingOpen = ui.StashElement?.IsVisible == true
                || ui.InventoryPanel?.IsVisible == true
                || ui.Atlas?.IsVisible == true
                || ui.PurchaseWindow?.IsVisible == true
                || ui.NpcDialog?.IsVisible == true;

            if (blockingOpen)
            {
                if (CanAct(350))
                {
                    BotInput.PressKey(Keys.Escape);
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: closing open panels";
                }
                if (StateElapsed > 5f)
                    SetState(TradeState.OpenMarket, "MapTrade: proceeding to open Market");
                return MapTradeResult.InProgress;
            }

            SetState(TradeState.OpenMarket, "MapTrade: opening The Market");
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickOpenMarket(GameController gc)
        {
            var ms = gc.IngameState?.IngameUi?.MarketSearchPanel;
            if (ms?.IsVisible == true)
            {
                _openMarketAttempts = 0;
                _filtersCleared = false;
                _rarityDropdownClicked = false;
                _rarityOptionClicked = false;
                _corruptedExpanded = false;
                _corruptedDropdownClicked = false;
                _corruptedOptionClicked = false;
                if (_sessionFiltersApplied)
                {
                    // PoE preserves Market filter selections across visits in the same session!
                    SetState(TradeState.ClickSearch, "MapTrade: Market open (filters preserved) — clicking Search");
                }
                else
                {
                    SetState(TradeState.SetRarityNonUnique, "MapTrade: Market open — setting Item Rarity = Non-Unique");
                }
                return MapTradeResult.InProgress;
            }

            if (_openMarketAttempts >= 4 && StateElapsed > 2.5f)
                return BeginFinish(gc, false, "Could not open MarketSearchPanel with '/'");

            if (CanAct(900))
            {
                _openMarketAttempts++;
                BotInput.PressKey(Keys.OemQuestion); // '/' opens The Market in PoE 3.30
                _lastActionAt = DateTime.Now;
                Status = $"MapTrade: opening The Market (attempt {_openMarketAttempts})";
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickSetRarityNonUnique(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            var ms = ui?.MarketSearchPanel;
            if (ms?.IsVisible != true)
            {
                SetState(TradeState.OpenMarket, "MapTrade: Market closed — reopening");
                return MapTradeResult.InProgress;
            }

            var rarityLabel = FindVisibleElementByExactText(ms, "Item Rarity");
            if (StateElapsed > 7.5f)
            {
                var diagTexts = new List<string>();
                var diagRow = rarityLabel != null ? FindFilterRowContainer(rarityLabel) : null;
                if (diagRow != null) CollectTexts(diagRow, diagTexts, 0, 8);
                _log?.Invoke($"[MapTrade] Item Rarity=Non-Unique timed out (rowTexts=[{string.Join("|", diagTexts.Take(8))}]) — proceeding");
                SetState(TradeState.EnsureMapFilters, "MapTrade: checking Map Filters");
                return MapTradeResult.InProgress;
            }

            // MarketSearchPanel remembers scroll position! If Type Filters / Item Rarity is scrolled
            // above the viewport (Y < 105), click the scrollbar UP arrow until it's cleanly visible.
            var msRect = ms.GetClientRect();
            float viewportTop = msRect.Y + msRect.Height * 0.21f;
            if (rarityLabel != null && rarityLabel.GetClientRect().Y < viewportTop)
            {
                if (CanAct(140))
                {
                    ClickFilterScrollbarUp(gc, ms);
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: scrolling filters up to Item Rarity";
                }
                return MapTradeResult.InProgress;
            }

            if (rarityLabel == null || rarityLabel.GetClientRect().Height <= 2)
            {
                var typeHdr = FindVisibleElementByExactText(ms, "Type Filters");
                if (typeHdr != null && typeHdr.GetClientRect().Y < viewportTop)
                {
                    if (CanAct(140))
                    {
                        ClickFilterScrollbarUp(gc, ms);
                        _lastActionAt = DateTime.Now;
                        Status = "MapTrade: scrolling filters up to Type Filters";
                    }
                    return MapTradeResult.InProgress;
                }
                if (typeHdr != null && CanAct(450))
                {
                    BotInput.Click(ToAbsCenter(gc, typeHdr));
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: expanding Type Filters";
                }
                return MapTradeResult.InProgress;
            }

            // Step 0: click "Clear" at bottom of MarketSearchPanel once so any stale filter
            // (e.g. leftover Unique/Twice Corrupted) resets cleanly to "Any" before setting our filters.
            if (!_filtersCleared)
            {
                var clearBtn = FindBottomButtonByText(ms, "clear");
                if (clearBtn != null && CanAct(450))
                {
                    if (BotInput.Click(ToAbsCenter(gc, clearBtn)))
                    {
                        _filtersCleared = true;
                        _lastActionAt = DateTime.Now;
                        Status = "MapTrade: clearing old Market filters";
                    }
                    return MapTradeResult.InProgress;
                }
                else if (clearBtn == null)
                {
                    _filtersCleared = true;
                }
                else
                {
                    return MapTradeResult.InProgress;
                }
            }

            // Step 2: once we clicked the dropdown, select "Any Non-Unique" (7th/last item in the dropdown).
            // Pixel-measured live on PoE 3.30 (800x600, lr=(12,140,177x8)):
            // box spans y=140..154 (center 144 = lr.Center.Y), dropdown list spans y=154..222 (~9.7px/item),
            // 7th/last item "Any Non-Unique" spans y=212..222 -> center 215..216 (ddY + 71..72).
            if (_rarityDropdownClicked && !_rarityOptionClicked && CanAct(620))
            {
                var lr = rarityLabel.GetClientRect();
                var ddCenter = ResolveRarityDropdownCenter(gc, rarityLabel);
                var winRect = gc.Window.GetWindowRectangle();
                var optEl = FindVisibleElementByExactText(ms, "Any Non-Unique")
                    ?? (gc.IngameState?.IngameUi != null ? FindVisibleElementByExactText(gc.IngameState.IngameUi, "Any Non-Unique") : null);
                Vector2 optPos;
                if (optEl != null && optEl.GetClientRect().Height >= 6)
                {
                    var or = optEl.GetClientRect();
                    optPos = new Vector2(winRect.X + or.Center.X, winRect.Y + or.Center.Y);
                }
                else
                {
                    // Scale proportionally by window height (71.5px @ 600px -> ~120px @ 1009px);
                    // lr.Height*8.9 overshot the 7th item on 1920x1009 and closed the dropdown without selecting.
                    float itemOffsetY = MathF.Max(68f, winRect.Height * (71.5f / 600f));
                    optPos = new Vector2(ddCenter.X, ddCenter.Y + itemOffsetY);
                }
                if (BotInput.Click(optPos))
                {
                    _rarityOptionClicked = true;
                    _lastActionAt = DateTime.Now;
                    _log?.Invoke($"[MapTrade] Selected Market filter: Item Rarity = Any Non-Unique (el={optEl != null}, ddY={ddCenter.Y:F0}, optY={optPos.Y:F0}, lr=({lr.X:F0},{lr.Y:F0},{lr.Width:F0}x{lr.Height:F0}))");
                    SetState(TradeState.EnsureMapFilters, "MapTrade: Item Rarity = Any Non-Unique — checking Map Filters");
                }
                return MapTradeResult.InProgress;
            }

            // Step 1: open the Item Rarity dropdown box to the right of the label
            if (!_rarityDropdownClicked && CanAct(550))
            {
                var ddCenter = ResolveRarityDropdownCenter(gc, rarityLabel);
                if (BotInput.Click(ddCenter))
                {
                    _rarityDropdownClicked = true;
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: opening Item Rarity dropdown";
                }
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickEnsureMapFilters(GameController gc)
        {
            var ms = gc.IngameState?.IngameUi?.MarketSearchPanel;
            if (ms?.IsVisible != true)
            {
                SetState(TradeState.OpenMarket, "MapTrade: Market closed — reopening");
                return MapTradeResult.InProgress;
            }

            var msRect = ms.GetClientRect();
            float viewportTop = msRect.Y + msRect.Height * 0.21f;
            var mapTierLabel = FindVisibleElementByExactText(ms, "Map Tier");
            if (mapTierLabel != null && mapTierLabel.GetClientRect().Height > 2)
            {
                if (mapTierLabel.GetClientRect().Y < viewportTop)
                {
                    if (CanAct(140))
                    {
                        ClickFilterScrollbarUp(gc, ms);
                        _lastActionAt = DateTime.Now;
                        Status = "MapTrade: scrolling up to Map Tier";
                    }
                    return MapTradeResult.InProgress;
                }
                SetState(TradeState.TypeMinTier, $"MapTrade: typing Min Tier {_minTier}");
                return MapTradeResult.InProgress;
            }

            if (StateElapsed > 5f)
                return BeginFinish(gc, false, "Could not find/expand 'Map Filters' -> 'Map Tier'");

            var mapFiltersHeader = FindVisibleElementByExactText(ms, "Map Filters");
            if (mapFiltersHeader != null && mapFiltersHeader.GetClientRect().Y < viewportTop)
            {
                if (CanAct(140))
                {
                    ClickFilterScrollbarUp(gc, ms);
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: scrolling up to Map Filters";
                }
                return MapTradeResult.InProgress;
            }
            if (mapFiltersHeader != null && CanAct(550))
            {
                var absPos = ToAbsCenter(gc, mapFiltersHeader);
                BotInput.Click(absPos);
                _lastActionAt = DateTime.Now;
                Status = "MapTrade: expanding Map Filters";
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickTypeTier(GameController gc, bool isMin)
        {
            var ms = gc.IngameState?.IngameUi?.MarketSearchPanel;
            if (ms?.IsVisible != true)
            {
                SetState(TradeState.OpenMarket, "MapTrade: Market closed — reopening");
                return MapTradeResult.InProgress;
            }

            var mapTierLabel = FindVisibleElementByExactText(ms, "Map Tier");
            if (mapTierLabel == null)
            {
                SetState(TradeState.EnsureMapFilters, "MapTrade: re-expanding Map Filters");
                return MapTradeResult.InProgress;
            }

            if (!CanAct(450)) return MapTradeResult.InProgress;

            var (minCenter, maxCenter) = ResolveMapTierInputCenters(gc, mapTierLabel);
            var targetPos = isMin ? minCenter : maxCenter;
            var valueText = (isMin ? _minTier : _maxTier).ToString(CultureInfo.InvariantCulture);

            if (BotInput.ClickAndTypeText(targetPos, valueText))
            {
                _lastActionAt = DateTime.Now;
                if (isMin)
                    SetState(TradeState.TypeMaxTier, $"MapTrade: typing Max Tier {_maxTier}");
                else
                {
                    _corruptedExpanded = false;
                    _corruptedDropdownClicked = false;
                    _corruptedOptionClicked = false;
                    SetState(TradeState.SetCorruptedNo, "MapTrade: setting Corrupted = No");
                }
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickSetCorruptedNo(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            var ms = ui?.MarketSearchPanel;
            if (ms?.IsVisible != true)
            {
                SetState(TradeState.OpenMarket, "MapTrade: Market closed — reopening");
                return MapTradeResult.InProgress;
            }

            var corrLabel = FindVisibleElementByExactText(ms, "Corrupted");
            if (StateElapsed > 7.5f)
            {
                _log?.Invoke($"[MapTrade] Corrupted=No timed out (corrFound={corrLabel != null}) — proceeding to Search");
                _sessionFiltersApplied = true;
                SetState(TradeState.ClickSearch, "MapTrade: clicking Search");
                return MapTradeResult.InProgress;
            }

            var msRect = ms.GetClientRect();
            float viewportTop = msRect.Y + msRect.Height * 0.22f;
            float viewportBottom = msRect.Y + msRect.Height * 0.73f; // leave room below Corrupted for the 3-item dropdown popup!
            float miscVisibleMaxY = msRect.Y + msRect.Height * 0.84f;
            if (corrLabel == null || corrLabel.GetClientRect().Height <= 2)
            {
                var miscHdr = FindVisibleElementByExactText(ms, "Miscellaneous");
                if (miscHdr != null && CanAct(350))
                {
                    if (!_corruptedExpanded && miscHdr.GetClientRect().Y <= miscVisibleMaxY)
                    {
                        BotInput.Click(ToAbsCenter(gc, miscHdr));
                        _corruptedExpanded = true;
                        _lastActionAt = DateTime.Now;
                        Status = "MapTrade: expanding Miscellaneous filters";
                    }
                    else
                    {
                        ClickFilterScrollbarDown(gc, ms);
                        _lastActionAt = DateTime.Now;
                        Status = "MapTrade: scrolling down to Corrupted filter";
                    }
                }
                return MapTradeResult.InProgress;
            }

            // Ensure Corrupted row sits comfortably inside the viewport (resolution-scaled)
            var cr = corrLabel.GetClientRect();
            if (cr.Center.Y > viewportBottom && CanAct(140))
            {
                ClickFilterScrollbarDown(gc, ms);
                _lastActionAt = DateTime.Now;
                Status = "MapTrade: scrolling Corrupted filter into view";
                return MapTradeResult.InProgress;
            }
            if (cr.Y < viewportTop && CanAct(140))
            {
                ClickFilterScrollbarUp(gc, ms);
                _lastActionAt = DateTime.Now;
                Status = "MapTrade: scrolling Corrupted filter down into view";
                return MapTradeResult.InProgress;
            }

            // Step 2: once we clicked the Corrupted dropdown, select "No" (3rd item: Any / Yes / No)
            if (_corruptedDropdownClicked && !_corruptedOptionClicked && CanAct(620))
            {
                var noOpt = FindYesNoDropdownOption(ms, "No", maxDepth: 18)
                    ?? (ui != null ? FindYesNoDropdownOption(ui, "No", maxDepth: 16) : null);
                bool clicked;
                string how;
                if (noOpt != null)
                {
                    clicked = BotInput.Click(ToAbsCenter(gc, noOpt));
                    how = $"UI element @ {noOpt.GetClientRect().Center}";
                }
                else
                {
                    // Left-column Yes/No/Any dropdown (~9.7px/item at 800x600):
                    // Any (+12px), Yes (+22px), No (+32px = 4.0 * labelHeight)
                    var ddCenter = ResolveLeftColumnDropdownCenter(gc, corrLabel);
                    float noOffsetY = MathF.Max(31f, cr.Height * 4.0f);
                    clicked = BotInput.Click(new Vector2(ddCenter.X, ddCenter.Y + noOffsetY));
                    how = $"offset +{noOffsetY:F0}px";
                }
                if (clicked)
                {
                    _corruptedOptionClicked = true;
                    _sessionFiltersApplied = true;
                    _lastActionAt = DateTime.Now;
                    _log?.Invoke($"[MapTrade] Selected Market filter: Corrupted = No ({how})");
                    SetState(TradeState.ClickSearch, "MapTrade: clicking Search");
                }
                return MapTradeResult.InProgress;
            }

            // Step 1: open the Corrupted dropdown box (left column: between x=95 and x=180)
            if (!_corruptedDropdownClicked && CanAct(550))
            {
                var ddCenter = ResolveLeftColumnDropdownCenter(gc, corrLabel);
                if (BotInput.Click(ddCenter))
                {
                    _corruptedDropdownClicked = true;
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: opening Corrupted dropdown";
                }
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickClickSearch(GameController gc)
        {
            var ms = gc.IngameState?.IngameUi?.MarketSearchPanel;
            if (ms?.IsVisible != true)
            {
                SetState(TradeState.OpenMarket, "MapTrade: Market closed — reopening");
                return MapTradeResult.InProgress;
            }

            if (!CanAct(550)) return MapTradeResult.InProgress;

            var searchBtn = FindBottomSearchButton(ms);
            if (searchBtn == null)
            {
                if (StateElapsed > 4f)
                    return BeginFinish(gc, false, "Could not locate Market 'search' button");
                return MapTradeResult.InProgress;
            }

            _searchAttempts++;
            _scrollAttempts = 0;
            BotInput.Click(ToAbsCenter(gc, searchBtn));
            _lastActionAt = DateTime.Now;
            SetState(TradeState.WaitResults, $"MapTrade: waiting for T{_minTier}-T{_maxTier} search results");
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickWaitResults(GameController gc)
        {
            var mr = gc.IngameState?.IngameUi?.MarketSearchResultsPanel;
            if (mr?.IsVisible == true && StateElapsed >= 2.0f)
            {
                var resultsContainer = FindSearchResultsPanel(mr);
                var rowsContainer = resultsContainer?.GetChildFromIndices(3, 1, 0);
                if (rowsContainer?.Children != null && rowsContainer.Children.Count > 0)
                {
                    // Confirm at least one row looks like a tiered map (not stale results from a prior non-map search)
                    bool hasMapRow = false;
                    foreach (var row in rowsContainer.Children)
                    {
                        var title = ExtractRowTitle(row);
                        if (!string.IsNullOrEmpty(title) && TierRegex.IsMatch(title))
                        {
                            hasMapRow = true;
                            break;
                        }
                    }

                    if (hasMapRow)
                    {
                        SetState(TradeState.SelectAndTeleport, "MapTrade: scanning map listings");
                        return MapTradeResult.InProgress;
                    }
                }
            }

            if (StateElapsed > MaxSearchResultsWaitSeconds)
            {
                if (_searchAttempts < 2)
                {
                    _log?.Invoke("[MapTrade] Search results did not load in time — retrying filter & search");
                    SetState(TradeState.EnsureMapFilters, "MapTrade: retrying search");
                    return MapTradeResult.InProgress;
                }
                return BeginFinish(gc, false, $"Market search returned no T{_minTier}-T{_maxTier} map listings");
            }

            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickSelectAndTeleport(GameController gc)
        {
            var mr = gc.IngameState?.IngameUi?.MarketSearchResultsPanel;
            if (mr?.IsVisible != true)
            {
                SetState(TradeState.OpenMarket, "MapTrade: results closed — reopening Market");
                return MapTradeResult.InProgress;
            }

            if (!CanAct(500)) return MapTradeResult.InProgress;

            var resultsContainer = FindSearchResultsPanel(mr);
            var scrollViewport = resultsContainer?.GetChildFromIndices(3);
            var rowsContainer = resultsContainer?.GetChildFromIndices(3, 1, 0);
            if (scrollViewport == null || rowsContainer?.Children == null || rowsContainer.Children.Count == 0)
            {
                SetState(TradeState.ClickSearch, "MapTrade: empty results — re-searching");
                return MapTradeResult.InProgress;
            }

            var vpRect = scrollViewport.GetClientRect();
            long currentGold = GetGold(gc);

            // First pass: parse all eligible listings and count how many eligible T16 maps each seller has (bulk preference!)
            var eligibleRows = new List<ParsedListing>();
            var sellerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rowsContainer.Children)
            {
                var parsed = ParseListingRow(row);
                if (parsed == null) continue;
                var l = parsed.Value;

                if (l.Tier < _minTier || l.Tier > _maxTier) continue;
                if (string.IsNullOrWhiteSpace(l.Seller) || _triedSellers.Contains(l.Seller)) continue;
                if (_unavailableCurrencies.Contains(l.Currency)) continue;
                if (!IsAllowedCurrencyPrice(l.Currency, l.Qty, _maxChaosPerMap)) continue;
                if (l.GoldFee > MaxGoldFeePerMap) continue;
                if (currentGold - l.GoldFee < _minGoldReserve) continue;
                if (l.TravelButton == null) continue;

                eligibleRows.Add(l);
                sellerCounts[l.Seller] = sellerCounts.TryGetValue(l.Seller, out int c) ? c + 1 : 1;
            }

            // Second pass: pick the best visible eligible listing, strongly preferring bulk sellers with multiple maps
            (Element Btn, string Seller, string Currency, double Qty, int Fee, int Tier, string Title, int BulkCount, int Score)? best = null;

            foreach (var l in eligibleRows)
            {
                var btnRect = l.TravelButton!.GetClientRect();
                var cy = btnRect.Center.Y;
                if (cy < vpRect.Top + 8 || cy > vpRect.Bottom - 8) continue; // outside visible scroll viewport

                int bulkCount = sellerCounts.TryGetValue(l.Seller, out int bc) ? bc : 1;
                double approxChaos = EstimateChaosCost(l.Currency, l.Qty);
                // Huge priority bonus for sellers listing multiple maps so we buy a full batch in 1-2 hideout trips
                int score = l.Tier * 100 + Math.Min(bulkCount, 12) * 250 - (int)(approxChaos * 15);
                if (l.Currency.Contains("Chaos", StringComparison.OrdinalIgnoreCase)) score += 20;
                else if (l.Currency.Contains("Alchemy", StringComparison.OrdinalIgnoreCase)) score += 18;
                else if (l.Currency.Contains("Chromatic", StringComparison.OrdinalIgnoreCase)) score += 15;
                else if (l.Currency.Contains("Vaal", StringComparison.OrdinalIgnoreCase)) score += 12;

                if (best == null || score > best.Value.Score)
                    best = (l.TravelButton, l.Seller, l.Currency, l.Qty, l.GoldFee, l.Tier, l.Title, bulkCount, score);
            }

            if (best != null)
            {
                var pick = best.Value;
                _currentSeller = pick.Seller;
                _currentListingCurrency = pick.Currency;
                _triedSellers.Add(pick.Seller);
                _preTeleportAreaHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
                _mapsBoughtOnSeller = 0;
                _consecutiveBuyFailsOnSeller = 0;
                _triedMerchantItemAddrs.Clear();

                var absBtn = ToAbsCenter(gc, pick.Btn);
                BotInput.Click(absBtn);
                _lastActionAt = DateTime.Now;
                _log?.Invoke($"[MapTrade] Traveling to {pick.Seller} (bulk={pick.BulkCount}) for T{pick.Tier} '{pick.Title}' ({pick.Qty}x {pick.Currency}, fee {pick.Fee}g)");
                SetState(TradeState.WaitTeleport, $"MapTrade: traveling to {pick.Seller} (bulk x{pick.BulkCount})");
                return MapTradeResult.InProgress;
            }

            // No eligible listing visible in current scroll viewport — try scrolling down up to 10 times
            if (_scrollAttempts < 10)
            {
                _scrollAttempts++;
                var winRect = gc.Window.GetWindowRectangle();
                var scrollPos = new Vector2(winRect.X + vpRect.Center.X, winRect.Y + vpRect.Center.Y);
                BotInput.ScrollWheel(scrollPos, -360);
                _lastActionAt = DateTime.Now;
                Status = $"MapTrade: scrolling listings ({_scrollAttempts}/10)";
                return MapTradeResult.InProgress;
            }

            if (_mapsBought > 0)
                return BeginFinish(gc, true, "");

            // Diagnostic summary when all rows were rejected or off-viewport
            var sampleDiag = new List<string>();
            int totalRows = rowsContainer.Children.Count;
            foreach (var row in rowsContainer.Children.Take(5))
            {
                var p = ParseListingRow(row);
                if (p == null)
                {
                    var raw = new List<string>();
                    CollectTexts(row, raw, 0, 16);
                    var head = string.Join("|", raw.Take(2)).Replace("\r", "").Replace("\n", " ");
                    var tail = string.Join("|", raw.Skip(Math.Max(2, raw.Count - 9))).Replace("\r", "").Replace("\n", " ");
                    sampleDiag.Add($"unparsed[{head} ... {tail}]");
                }
                else
                {
                    var l = p.Value;
                    var by = l.TravelButton != null ? l.TravelButton.GetClientRect().Center.Y : -1f;
                    sampleDiag.Add($"T{l.Tier}/{l.Qty}x{l.Currency}/{l.Seller}/fee={l.GoldFee}/btnY={by:F0}");
                }
            }
            _log?.Invoke($"[MapTrade] Scan diag: totalRows={totalRows}, eligible={eligibleRows.Count}, vpY=[{vpRect.Top:F0}..{vpRect.Bottom:F0}], triedSellers={_triedSellers.Count}, samples=[{string.Join("; ", sampleDiag)}]");
            return BeginFinish(gc, false, $"No eligible T{_minTier}-T{_maxTier} maps within {_maxChaosPerMap}c found");
        }

        private MapTradeResult TickWaitTeleport(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            long curHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;

            if (ui?.PurchaseWindow?.IsVisible == true)
            {
                _sellersVisited++;
                SetState(TradeState.InspectMerchantItem, $"MapTrade: browsing {_currentSeller}'s Merchant tab");
                return MapTradeResult.InProgress;
            }

            if (curHash != 0 && curHash != _preTeleportAreaHash && gc.Area?.CurrentArea?.IsHideout == true)
            {
                _sellersVisited++;
                SetState(TradeState.WaitMerchantWindow, $"MapTrade: arrived at {_currentSeller}'s hideout — waiting for Merchant tab");
                return MapTradeResult.InProgress;
            }

            if (StateElapsed > MaxTeleportWaitSeconds)
            {
                _log?.Invoke($"[MapTrade] Teleport to {_currentSeller} timed out — trying next seller");
                if (ui?.MarketSearchResultsPanel?.IsVisible == true)
                    SetState(TradeState.SelectAndTeleport, "MapTrade: seller unreachable — picking next");
                else
                    SetState(TradeState.ReturnHome, "MapTrade: teleport failed — returning home");
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickWaitMerchantWindow(GameController gc)
        {
            if (gc.IngameState?.IngameUi?.PurchaseWindow?.IsVisible == true)
            {
                SetState(TradeState.InspectMerchantItem, $"MapTrade: Merchant tab open ({_currentSeller})");
                return MapTradeResult.InProgress;
            }

            if (StateElapsed > MaxPurchaseWindowWaitSeconds)
            {
                _log?.Invoke($"[MapTrade] PurchaseWindow did not open at {_currentSeller}'s hideout — returning home");
                SetState(TradeState.ReturnHome, "MapTrade: Merchant window missing — returning home");
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickInspectMerchantItem(GameController gc)
        {
            var pw = gc.IngameState?.IngameUi?.PurchaseWindow;
            if (pw?.IsVisible != true)
            {
                _log?.Invoke("[MapTrade] PurchaseWindow closed — returning home");
                SetState(TradeState.ReturnHome, "MapTrade: done with seller — returning home");
                return MapTradeResult.InProgress;
            }

            // Check stop conditions first
            if (_mapsBought >= _targetBatchCount)
            {
                _log?.Invoke($"[MapTrade] Batch complete ({_mapsBought}/{_targetBatchCount}) — returning home");
                SetState(TradeState.ReturnHome, $"MapTrade: bought {_mapsBought} maps — returning home");
                return MapTradeResult.InProgress;
            }

            if (CountFreeInventorySlots(gc) <= MinFreeInventorySlots)
            {
                _log?.Invoke($"[MapTrade] Inventory almost full (free <= {MinFreeInventorySlots}) — returning home with {_mapsBought} maps");
                SetState(TradeState.ReturnHome, "MapTrade: inventory full — returning home");
                return MapTradeResult.InProgress;
            }

            if (GetGold(gc) < _minGoldReserve)
            {
                _log?.Invoke($"[MapTrade] Gold reserve reached ({GetGold(gc)} < {_minGoldReserve}) — returning home");
                SetState(TradeState.ReturnHome, "MapTrade: low gold — returning home");
                return MapTradeResult.InProgress;
            }

            if (!CanAct(220)) return MapTradeResult.InProgress;

            var candidate = FindNextCandidateMapInPurchaseWindow(pw);
            if (candidate == null)
            {
                // PurchaseWindow often renders visibly ~0.5-1.5s BEFORE server items hydrate into its slots!
                if (_mapsBoughtOnSeller == 0 && StateElapsed < 2.2f)
                {
                    Status = $"MapTrade: waiting for {_currentSeller}'s Merchant tab items ({StateElapsed:F1}s)";
                    return MapTradeResult.InProgress;
                }
                var (entCount, mapCount, mapSummary, tabSummary) = CountPurchaseWindowEntities(pw);
                _log?.Invoke($"[MapTrade] No more eligible T{_minTier}-T{_maxTier} maps in {_currentSeller}'s tab (bought {_mapsBoughtOnSeller} here, {_mapsBought}/{_targetBatchCount} total, pwEntities={entCount}, pwMaps={mapCount} [{mapSummary}], pwTabs=[{tabSummary}])");
                SetState(TradeState.ReturnHome, "MapTrade: seller tab finished — returning home");
                return MapTradeResult.InProgress;
            }

            _pendingItemAddr = candidate.Value.Address;
            _pendingItemAbsPos = ToAbsCenter(gc, candidate.Value.Element);
            _pendingItemTier = candidate.Value.Tier;
            _triedMerchantItemAddrs.Add(_pendingItemAddr);

            // Clear clipboard and hover + Ctrl+C to read the EXACT item price note BEFORE clicking!
            ClearClipboard();
            if (BotInput.HoverAndCopy(_pendingItemAbsPos))
            {
                _lastActionAt = DateTime.Now;
                SetState(TradeState.VerifyMerchantItemPrice, $"MapTrade: verifying price of T{_pendingItemTier} map");
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickVerifyMerchantItemPrice(GameController gc)
        {
            if (StateElapsed < 0.14f)
                return MapTradeResult.InProgress;

            string clip = ReadClipboardText();
            if (string.IsNullOrWhiteSpace(clip))
            {
                if (StateElapsed < 0.55f)
                    return MapTradeResult.InProgress;

                _log?.Invoke($"[MapTrade] Could not read item price tooltip for T{_pendingItemTier} map — skipping for safety");
                SetState(TradeState.InspectMerchantItem, "MapTrade: skipping unverified item");
                return MapTradeResult.InProgress;
            }

            if (!ValidateCopiedMapText(clip, out string priceDesc, out string currencyNorm, out string rejectReason))
            {
                _log?.Invoke($"[MapTrade] SAFETY SKIP T{_pendingItemTier} map: {rejectReason}");
                SetState(TradeState.InspectMerchantItem, $"MapTrade: skipped unsafe item ({rejectReason})");
                return MapTradeResult.InProgress;
            }

            if (_unavailableCurrencies.Contains(currencyNorm))
            {
                _log?.Invoke($"[MapTrade] Skipping T{_pendingItemTier} map priced in unavailable currency '{currencyNorm}'");
                SetState(TradeState.InspectMerchantItem, "MapTrade: skipping unavailable currency");
                return MapTradeResult.InProgress;
            }

            // Verified 100% safe! Buy with Ctrl+LeftClick!
            _pendingVerifiedPrice = priceDesc;
            _pendingVerifiedCurrency = currencyNorm;
            _preBuyQualifiedCount = CountQualifiedMapsInInventory(gc);
            _preBuyTotalMapsCount = StashSystem.GetUsableInventoryMaps(gc).Count;

            if (BotInput.CtrlClick(_pendingItemAbsPos))
            {
                _lastActionAt = DateTime.Now;
                SetState(TradeState.WaitBuyConfirm, $"MapTrade: buying T{_pendingItemTier} map ({priceDesc})");
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickWaitBuyConfirm(GameController gc)
        {
            int curQualified = CountQualifiedMapsInInventory(gc);
            int curTotalMaps = StashSystem.GetUsableInventoryMaps(gc).Count;
            bool bought = curQualified > _preBuyQualifiedCount || curTotalMaps > _preBuyTotalMapsCount;

            if (bought)
            {
                _mapsBought++;
                _mapsBoughtOnSeller++;
                _consecutiveBuyFailsOnSeller = 0;
                _log?.Invoke($"[MapTrade] Bought T{_pendingItemTier} map #{_mapsBought}/{_targetBatchCount} for {_pendingVerifiedPrice} (gold={GetGold(gc)})");
                SetState(TradeState.InspectMerchantItem, $"MapTrade: bought {_mapsBought}/{_targetBatchCount} maps");
                return MapTradeResult.InProgress;
            }

            if (StateElapsed < 1.55f)
            {
                // PoE 3.27+/3.30 bait-and-switch protection: buying a second map at a different price
                // in the same seller's Merchant tab shows a confirmation popup ("Confirm" / "Purchase" / "Accept").
                // Because ValidateCopiedMapText ALREADY verified price <= _maxChaosPerMap, click Confirm once!
                if (StateElapsed >= 0.35f && CanAct(450))
                {
                    var confirmBtn = FindBuyConfirmPopupButton(gc);
                    if (confirmBtn != null)
                    {
                        var btnPos = ToAbsCenter(gc, confirmBtn);
                        BotInput.Click(btnPos);
                        _lastActionAt = DateTime.Now;
                        _log?.Invoke($"[MapTrade] Confirmed price-difference popup for {_pendingVerifiedPrice}");
                        Status = $"MapTrade: confirming purchase ({_pendingVerifiedPrice})";
                    }
                }
                return MapTradeResult.InProgress;
            }

            // Purchase did not register (insufficient currency in stash, item sold, or tab locked)
            _consecutiveBuyFailsOnSeller++;
            _log?.Invoke($"[MapTrade] Buy click did not add map (fail #{_consecutiveBuyFailsOnSeller} on {_currentSeller}, price={_pendingVerifiedPrice}, gold={GetGold(gc)}, freeSlots={CountFreeInventorySlots(gc)})");

            if (_consecutiveBuyFailsOnSeller >= 2)
            {
                if (_mapsBoughtOnSeller == 0 && !string.IsNullOrEmpty(_pendingVerifiedCurrency))
                {
                    _unavailableCurrencies.Add(_pendingVerifiedCurrency);
                    if (!string.IsNullOrEmpty(_currentListingCurrency))
                        _unavailableCurrencies.Add(_currentListingCurrency);
                    if (_pendingVerifiedCurrency.Contains("Chaos", StringComparison.OrdinalIgnoreCase) ||
                        _currentListingCurrency.Contains("Chaos", StringComparison.OrdinalIgnoreCase))
                        RanOutOfChaos = true;
                    _log?.Invoke($"[MapTrade] Marking currency '{_pendingVerifiedCurrency}' unavailable for this restock session");
                }
                SetState(TradeState.ReturnHome, "MapTrade: switching seller — returning home");
                return MapTradeResult.InProgress;
            }

            SetState(TradeState.InspectMerchantItem, "MapTrade: trying next map in tab");
            return MapTradeResult.InProgress;
        }

        private MapTradeResult TickReturnHome(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            if (ui?.PurchaseWindow?.IsVisible == true
                || ui?.MarketSearchPanel?.IsVisible == true)
            {
                if (CanAct(350))
                {
                    BotInput.PressKey(Keys.Escape);
                    _lastActionAt = DateTime.Now;
                    Status = "MapTrade: closing trade UI";
                }
                return MapTradeResult.InProgress;
            }

            long curHash = gc.IngameState?.Data?.CurrentAreaHash ?? 0;
            string curArea = gc.Area?.CurrentArea?.Name ?? "";
            bool isHome = (_homeAreaHash != 0 && curHash == _homeAreaHash)
                || (curHash != _preTeleportAreaHash && !string.IsNullOrEmpty(_homeAreaName)
                    && string.Equals(curArea, _homeAreaName, StringComparison.OrdinalIgnoreCase));

            if (isHome)
            {
                _returnHomeAttempts = 0;
                bool needMore = _mapsBought < _targetBatchCount
                    && _sellersVisited < MaxSellersPerSession
                    && CountFreeInventorySlots(gc) > MinFreeInventorySlots
                    && GetGold(gc) >= _minGoldReserve
                    && (DateTime.Now - _sessionStartedAt).TotalSeconds < HardTotalTimeoutSeconds - 20f;

                if (needMore)
                {
                    _log?.Invoke($"[MapTrade] Back home with {_mapsBought}/{_targetBatchCount} maps ({_sellersVisited}/{MaxSellersPerSession} sellers) — buying more");
                    SetState(TradeState.OpenMarket, $"MapTrade: bought {_mapsBought}/{_targetBatchCount} — next seller");
                    return MapTradeResult.InProgress;
                }

                return BeginFinish(gc, _mapsBought > 0, "No maps could be purchased");
            }

            if (_returnHomeAttempts >= 4 && StateElapsed > MaxReturnHomeWaitSeconds)
            {
                return BeginFinish(gc, _mapsBought > 0, "Failed to return to own hideout via /hideout");
            }

            if (CanAct(3000))
            {
                _returnHomeAttempts++;
                BotInput.SendChatCommand("/hideout");
                _lastActionAt = DateTime.Now;
                Status = $"MapTrade: returning to own hideout (attempt {_returnHomeAttempts})";
            }
            return MapTradeResult.InProgress;
        }

        // ══════════════════════════════════════════════════════════════
        // UI Tree & Parsing Helpers
        // ══════════════════════════════════════════════════════════════

        private readonly record struct ParsedListing(
            string Title,
            int Tier,
            double Qty,
            string Currency,
            int GoldFee,
            string Seller,
            Element? TravelButton);

        private ParsedListing? ParseListingRow(Element row)
        {
            if (row == null || !row.IsVisible) return null;

            var texts = new List<string>();
            CollectTexts(row, texts, 0, 16);
            if (texts.Count == 0) return null;

            string? title = null;
            int tier = 0;
            foreach (var t in texts)
            {
                var trimmed = t.Trim();
                // Reject exact status badges (do NOT match "Unique Boss..." map mods!)
                if (trimmed.Equals("Corrupted", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("Mirrored", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("Unique", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("Rarity: Unique", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (title == null)
                {
                    var m = TierRegex.Match(t);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int parsedTier))
                    {
                        title = t;
                        tier = parsedTier;
                    }
                }
            }

            if (title == null || tier <= 0) return null;

            // Reject non-standard / unique maps based on map title only
            if (title.Contains("Blighted", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Blight-ravaged", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Synthesised", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Nightmare Map", StringComparison.OrdinalIgnoreCase)
                || KnownUniqueMapSubstrings.Any(u => title.Contains(u, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            // Price quantity + currency + Gold fee + seller
            double qty = 0;
            string currency = "";
            int goldFee = 0;
            string seller = "";

            for (int i = 0; i < texts.Count; i++)
            {
                var t = texts[i].Trim();
                if (qty <= 0)
                {
                    var qm = QtyRegex.Match(t);
                    if (qm.Success)
                    {
                        string numStr = qm.Groups[1].Success ? qm.Groups[1].Value : qm.Groups[2].Value;
                        if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double q) && q > 0)
                        {
                            qty = q;
                            if (i + 1 < texts.Count)
                                currency = texts[i + 1].Trim();
                            continue;
                        }
                    }

                    var im = InlinePriceRegex.Match(t);
                    if (im.Success && double.TryParse(im.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double iq) && iq > 0)
                    {
                        qty = iq;
                        currency = im.Groups[2].Value.Trim();
                        continue;
                    }

                    // Anchor on known currency text (e.g. "Chaos Orb") and inspect preceding token(s) for numeric qty
                    if (LooksLikeCurrencyLabel(t) && i > 0)
                    {
                        for (int back = 1; back <= 2 && i - back >= 0; back++)
                        {
                            var prev = texts[i - back].Trim();
                            var pm = PureNumberRegex.Match(prev);
                            if (!pm.Success) pm = QtyRegex.Match(prev);
                            if (pm.Success)
                            {
                                string numStr = pm.Groups[1].Success ? pm.Groups[1].Value : pm.Groups[2].Value;
                                if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double pq) && pq > 0)
                                {
                                    qty = pq;
                                    currency = t;
                                    break;
                                }
                            }
                        }
                    }
                }

                if (goldFee == 0 && t.Equals("Fee:", StringComparison.OrdinalIgnoreCase) && i + 1 < texts.Count)
                {
                    var feeDigits = new string(texts[i + 1].Where(char.IsDigit).ToArray());
                    int.TryParse(feeDigits, out goldFee);
                }

                if (string.IsNullOrEmpty(seller) && t.Contains('#') && !t.StartsWith("~"))
                    seller = t;
            }

            if (qty <= 0 || string.IsNullOrWhiteSpace(currency) || string.IsNullOrWhiteSpace(seller))
                return null;

            var travelBtn = FindTravelButtonInRow(row);
            return new ParsedListing(title, tier, qty, currency, goldFee, seller, travelBtn);
        }

        private static bool LooksLikeCurrencyLabel(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 36) return false;
            return text.EndsWith(" Orb", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("Orb of ", StringComparison.OrdinalIgnoreCase)
                || text.Equals("Mirror of Kalandra", StringComparison.OrdinalIgnoreCase)
                || text.Equals("Chaos", StringComparison.OrdinalIgnoreCase)
                || text.Equals("Divine", StringComparison.OrdinalIgnoreCase);
        }

        private static Element? FindTravelButtonInRow(Element row)
        {
            // Semantic lookup first: visible element with Tooltip == "Travel to Hideout"
            var byTip = FindElementByTooltip(row, "Travel to Hideout", 0, 10);
            if (byTip != null) return byTip;

            // Structural fallback verified in PoE 3.30: row.0.1.2.0.4.0
            var btn = row.GetChildFromIndices(0, 1, 2, 0, 4, 0);
            if (btn != null && btn.IsVisible) return btn;
            return null;
        }

        private static Element? FindElementByTooltip(Element el, string tooltipSubstr, int depth, int maxDepth)
        {
            if (el == null || !el.IsVisible || depth > maxDepth) return null;
            var tip = el.Tooltip?.TextNoTags;
            if (!string.IsNullOrEmpty(tip) && tip.Contains(tooltipSubstr, StringComparison.OrdinalIgnoreCase))
                return el;

            var kids = el.Children;
            if (kids != null)
            {
                for (int i = 0; i < kids.Count; i++)
                {
                    var found = FindElementByTooltip(kids[i], tooltipSubstr, depth + 1, maxDepth);
                    if (found != null) return found;
                }
            }
            return null;
        }

        private static string? ExtractRowTitle(Element row)
        {
            var direct = row.GetChildFromIndices(0, 1, 1, 0, 0)?.TextNoTags;
            if (!string.IsNullOrWhiteSpace(direct)) return direct;
            var texts = new List<string>();
            CollectTexts(row, texts, 0, 8);
            return texts.FirstOrDefault(t => TierRegex.IsMatch(t));
        }

        private static Element? FindSearchResultsPanel(Element mr)
        {
            if (mr?.Children == null) return null;
            for (int i = 0; i < mr.Children.Count; i++)
            {
                var child = mr.Children[i];
                if (child == null || !child.IsVisible) continue;
                var hdr = child.GetChildFromIndices(0)?.TextNoTags;
                if (string.Equals(hdr?.Trim(), "Search Results", StringComparison.OrdinalIgnoreCase))
                    return child;
            }
            // Fallback: widest visible child
            return mr.Children
                .Where(c => c != null && c.IsVisible && c.GetClientRect().Width > 300)
                .OrderByDescending(c => c.GetClientRect().Width)
                .FirstOrDefault();
        }

        private static Element? FindVisibleElementByExactText(Element root, string exactText, int depth = 0, int maxDepth = 14)
        {
            if (root == null || !root.IsVisible || depth > maxDepth) return null;
            var t = root.TextNoTags?.Trim();
            if (!string.IsNullOrEmpty(t) && string.Equals(t, exactText, StringComparison.OrdinalIgnoreCase))
                return root;

            var kids = root.Children;
            if (kids != null)
            {
                for (int i = 0; i < kids.Count; i++)
                {
                    var found = FindVisibleElementByExactText(kids[i], exactText, depth + 1, maxDepth);
                    if (found != null) return found;
                }
            }
            return null;
        }

        private static Element? FindBottomSearchButton(Element ms) =>
            FindBottomButtonByText(ms, "search");

        private static Element? FindBottomButtonByText(Element ms, string buttonText)
        {
            var msRect = ms.GetClientRect();
            float minY = msRect.Y + msRect.Height * 0.5f;
            Element? best = null;
            Walk(ms, 0);
            return best;

            void Walk(Element el, int depth)
            {
                if (el == null || !el.IsVisible || depth > 12) return;
                var t = el.TextNoTags?.Trim();
                if (string.Equals(t, buttonText, StringComparison.OrdinalIgnoreCase))
                {
                    var r = el.GetClientRect();
                    if (r.Y >= minY && r.Width > 5 && r.Height > 5)
                    {
                        best = el;
                        return;
                    }
                }
                var kids = el.Children;
                if (kids != null)
                {
                    for (int i = 0; i < kids.Count && best == null; i++)
                        Walk(kids[i], depth + 1);
                }
            }
        }

        private static (Vector2 MinAbs, Vector2 MaxAbs) ResolveMapTierInputCenters(GameController gc, Element mapTierLabel)
        {
            var winRect = gc.Window.GetWindowRectangle();
            var lr = mapTierLabel.GetClientRect();

            // Try to find the two input boxes in the Map Tier row container (2-3 levels up)
            Element? row = mapTierLabel.Parent?.Parent;
            if (row != null && row.GetClientRect().Width < lr.Width * 1.5f)
                row = row.Parent;

            if (row != null)
            {
                var boxes = new List<SharpDX.RectangleF>();
                CollectInputBoxesRightOf(row, lr.Right - 2f, lr.Y - 12f, lr.Bottom + 12f, boxes, 0);
                // Deduplicate overlapping boxes and take leftmost two
                var distinct = new List<SharpDX.RectangleF>();
                foreach (var b in boxes.OrderBy(x => x.X))
                {
                    if (distinct.Count == 0 || MathF.Abs(b.Center.X - distinct[^1].Center.X) > 15f)
                        distinct.Add(b);
                }
                if (distinct.Count >= 2)
                {
                    return (
                        new Vector2(winRect.X + distinct[0].Center.X, winRect.Y + distinct[0].Center.Y),
                        new Vector2(winRect.X + distinct[1].Center.X, winRect.Y + distinct[1].Center.Y));
                }
            }

            // Exact proportional fallback verified at 800x600 (label x=12,w=83 -> min=114, max=152)
            float minX = lr.Right + MathF.Max(14f, lr.Width * 0.23f);
            float maxX = lr.Right + MathF.Max(46f, lr.Width * 0.69f);
            float cy = lr.Center.Y;
            return (
                new Vector2(winRect.X + minX, winRect.Y + cy),
                new Vector2(winRect.X + maxX, winRect.Y + cy));
        }

        private static void CollectInputBoxesRightOf(Element el, float minX, float minY, float maxY, List<SharpDX.RectangleF> outBoxes, int depth)
        {
            if (el == null || !el.IsVisible || depth > 5) return;
            var r = el.GetClientRect();
            if (r.X >= minX && r.Center.Y >= minY && r.Center.Y <= maxY && r.Width >= 20f && r.Width <= 80f && r.Height >= 10f && r.Height <= 32f)
                outBoxes.Add(r);
            var kids = el.Children;
            if (kids != null)
            {
                for (int i = 0; i < kids.Count; i++)
                    CollectInputBoxesRightOf(kids[i], minX, minY, maxY, outBoxes, depth + 1);
            }
        }

        private static Element? FindBuyConfirmPopupButton(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            if (ui == null) return null;

            // Check PopUpWindow / modal dialog overlays rendered above PurchaseWindow
            var roots = new List<Element>();
            try
            {
                if (ui.PopUpWindow?.IsVisible == true)
                    roots.Add(ui.PopUpWindow);
            }
            catch { }

            // Also scan direct visible modal children of IngameUi with small centered dialog bounds
            try
            {
                var win = gc.Window.GetWindowRectangle();
                var kids = ui.Children;
                if (kids != null)
                {
                    for (int i = kids.Count - 1; i >= 0; i--)
                    {
                        var c = kids[i];
                        if (c == null || !c.IsVisible) continue;
                        var r = c.GetClientRect();
                        if (r.Width >= 140 && r.Width <= win.Width * 0.7f
                            && r.Height >= 60 && r.Height <= win.Height * 0.5f
                            && MathF.Abs(r.Center.X - win.Width * 0.5f) < win.Width * 0.2f
                            && MathF.Abs(r.Center.Y - win.Height * 0.5f) < win.Height * 0.25f)
                        {
                            roots.Add(c);
                        }
                    }
                }
            }
            catch { }

            foreach (var root in roots)
            {
                foreach (var label in new[] { "Confirm", "Purchase", "Buy", "Accept", "Yes", "OK" })
                {
                    var btn = FindVisibleElementByExactText(root, label, 0, 8);
                    if (btn != null && btn.IsVisible)
                    {
                        var br = btn.GetClientRect();
                        if (br.Width >= 24 && br.Height >= 10)
                            return btn;
                    }
                }
            }
            return null;
        }

        private (Element Element, long Address, int Tier)? FindNextCandidateMapInPurchaseWindow(Element pw)
        {
            (Element Element, long Address, int Tier)? best = null;
            Walk(pw, 0);
            return best;

            void Walk(Element el, int depth)
            {
                if (el == null || !el.IsVisible || depth > 10) return;

                var ent = el.Entity;
                if (ent != null && ent.Address != 0 && !_triedMerchantItemAddrs.Contains(ent.Address))
                {
                    int tier = StashSystem.GetMapTier(ent);
                    if (ent.Path != null && ent.Path.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase)
                        && tier >= _minTier && tier <= _maxTier
                        && !StashSystem.IsCorruptedItem(ent)
                        && !(ent.TryGetComponent<Mods>(out var mods) && mods.ItemRarity == ItemRarity.Unique))
                    {
                        var r = el.GetClientRect();
                        if (r.Width >= 10 && r.Height >= 10)
                        {
                            if (best == null || tier > best.Value.Tier)
                                best = (el, ent.Address, tier);
                        }
                    }
                }

                var kids = el.Children;
                if (kids != null)
                {
                    for (int i = 0; i < kids.Count; i++)
                        Walk(kids[i], depth + 1);
                }
            }
        }

        private bool ValidateCopiedMapText(string clip, out string priceDesc, out string currencyNorm, out string rejectReason)
        {
            priceDesc = "";
            currencyNorm = "";
            rejectReason = "";

            if (!clip.Contains("Item Class: Maps", StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = "not a Map";
                return false;
            }
            if (clip.Contains("Rarity: Unique", StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = "Unique map";
                return false;
            }
            if (Regex.IsMatch(clip, @"(?m)^Corrupted\s*$"))
            {
                rejectReason = "Corrupted map";
                return false;
            }
            if (clip.Contains("Blighted Map", StringComparison.OrdinalIgnoreCase)
                || clip.Contains("Blight-ravaged", StringComparison.OrdinalIgnoreCase)
                || clip.Contains("Nightmare Map", StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = "Blighted/Nightmare map";
                return false;
            }

            var tierMatch = TierRegex.Match(clip);
            if (!tierMatch.Success)
                tierMatch = Regex.Match(clip, @"Map Tier:\s*(\d+)", RegexOptions.IgnoreCase);
            if (!tierMatch.Success || !int.TryParse(tierMatch.Groups[1].Value, out int tier)
                || tier < _minTier || tier > _maxTier)
            {
                rejectReason = $"tier out of range (want T{_minTier}-T{_maxTier})";
                return false;
            }

            var noteMatch = NotePriceRegex.Match(clip);
            if (!noteMatch.Success)
            {
                rejectReason = "missing price Note";
                return false;
            }

            if (!double.TryParse(noteMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double qty) || qty <= 0)
            {
                rejectReason = "invalid price qty";
                return false;
            }

            string rawCur = noteMatch.Groups[2].Value.Trim();
            currencyNorm = NormalizeCurrencyName(rawCur);
            priceDesc = $"{qty}x {currencyNorm}";

            if (!IsAllowedCurrencyPrice(currencyNorm, qty, _maxChaosPerMap))
            {
                rejectReason = $"price '{priceDesc}' exceeds safety limit ({_maxChaosPerMap}c)";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Strict currency whitelist. Only Chaos Orb (<= maxChaosPerMap) and cheap sub-chaos crafting orbs
        /// (<= maxChaosPerMap * 2) are ever permitted. Divine, Exalted, Mirror, Sacred, etc. are ALWAYS rejected.
        /// </summary>
        private static double EstimateChaosCost(string currency, double qty)
        {
            var norm = NormalizeCurrencyName(currency);
            return norm switch
            {
                "Chaos Orb" => qty,
                "Vaal Orb" => qty * 0.5,
                "Orb of Fusing" => qty * 0.25,
                "Orb of Scouring" => qty * 0.3,
                "Orb of Regret" => qty * 0.3,
                "Regal Orb" => qty * 0.3,
                "Orb of Alchemy" => qty * 0.15,
                "Chromatic Orb" => qty * 0.1,
                "Orb of Alteration" => qty * 0.1,
                "Jeweller's Orb" => qty * 0.1,
                _ => qty * 0.2,
            };
        }

        private static bool IsAllowedCurrencyPrice(string currency, double qty, int maxChaosPerMap)
        {
            if (qty <= 0 || string.IsNullOrWhiteSpace(currency)) return false;
            var norm = NormalizeCurrencyName(currency);

            if (norm == "Chaos Orb")
                return qty <= maxChaosPerMap;

            return norm switch
            {
                "Chromatic Orb" => qty <= maxChaosPerMap * 2,
                "Orb of Alchemy" => qty <= maxChaosPerMap * 2,
                "Vaal Orb" => qty <= maxChaosPerMap * 2,
                "Orb of Alteration" => qty <= maxChaosPerMap * 3,
                "Jeweller's Orb" => qty <= maxChaosPerMap * 3,
                "Orb of Fusing" => qty <= maxChaosPerMap * 2,
                "Orb of Chance" => qty <= maxChaosPerMap * 3,
                "Orb of Scouring" => qty <= maxChaosPerMap * 2,
                "Orb of Regret" => qty <= maxChaosPerMap * 2,
                "Regal Orb" => qty <= maxChaosPerMap * 2,
                "Blessed Orb" => qty <= maxChaosPerMap * 2,
                "Orb of Augmentation" => qty <= maxChaosPerMap * 4,
                "Orb of Transmutation" => qty <= maxChaosPerMap * 4,
                _ => false,
            };
        }

        private static string NormalizeCurrencyName(string raw)
        {
            var s = raw.Trim().ToLowerInvariant();
            if (s is "c" or "chaos" or "chaos orb") return "Chaos Orb";
            if (s is "chrome" or "chrom" or "chromatic" or "chromatic orb") return "Chromatic Orb";
            if (s is "alch" or "alchemy" or "orb of alchemy") return "Orb of Alchemy";
            if (s is "vaal" or "vaal orb") return "Vaal Orb";
            if (s is "alt" or "alteration" or "orb of alteration") return "Orb of Alteration";
            if (s is "jew" or "jeweller" or "jewellers" or "jeweller's orb") return "Jeweller's Orb";
            if (s is "fuse" or "fusing" or "orb of fusing") return "Orb of Fusing";
            if (s is "chance" or "orb of chance") return "Orb of Chance";
            if (s is "scour" or "scouring" or "orb of scouring") return "Orb of Scouring";
            if (s is "regret" or "orb of regret") return "Orb of Regret";
            if (s is "regal" or "regal orb") return "Regal Orb";
            if (s is "blessed" or "blessed orb") return "Blessed Orb";
            if (s is "aug" or "augmentation" or "orb of augmentation") return "Orb of Augmentation";
            if (s is "transmute" or "transmutation" or "orb of transmutation") return "Orb of Transmutation";
            return raw.Trim();
        }

        private static void CollectTexts(Element el, List<string> dst, int depth, int maxDepth)
        {
            if (el == null || !el.IsVisible || depth > maxDepth) return;
            var t = el.TextNoTags?.Trim();
            if (!string.IsNullOrEmpty(t)) dst.Add(t);
            var kids = el.Children;
            if (kids != null)
            {
                for (int i = 0; i < kids.Count; i++)
                    CollectTexts(kids[i], dst, depth + 1, maxDepth);
            }
        }

        private int CountQualifiedMapsInInventory(GameController gc)
        {
            return StashSystem.GetUsableInventoryMaps(gc)
                .Count(m => m.Tier >= _minTier && m.Tier <= _maxTier && !StashSystem.IsCorruptedItem(m.Entity));
        }

        private static int CountFreeInventorySlots(GameController gc)
        {
            var inv = gc.IngameState?.Data?.ServerData?.PlayerInventories?[0]?.Inventory;
            if (inv?.InventorySlotItems == null) return 0;
            int used = 0;
            foreach (var item in inv.InventorySlotItems)
                used += Math.Max(1, item.SizeX) * Math.Max(1, item.SizeY);
            return Math.Max(0, 60 - used);
        }

        private static long GetGold(GameController gc)
        {
            try { return gc.IngameState?.ServerData?.Gold ?? 0; }
            catch { return 0; }
        }

        private static Vector2 ToAbsCenter(GameController gc, Element el)
        {
            var win = gc.Window.GetWindowRectangle();
            var r = el.GetClientRect();
            return new Vector2(win.X + r.Center.X, win.Y + r.Center.Y);
        }

        private static void ClearClipboard()
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return;
                try { EmptyClipboard(); }
                finally { CloseClipboard(); }
            }
            catch { }
        }

        private static string ReadClipboardText()
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return "";
                try
                {
                    var handle = GetClipboardData(CF_UNICODETEXT);
                    if (handle == IntPtr.Zero) return "";
                    var ptr = GlobalLock(handle);
                    if (ptr == IntPtr.Zero) return "";
                    try { return Marshal.PtrToStringUni(ptr) ?? ""; }
                    finally { GlobalUnlock(handle); }
                }
                finally { CloseClipboard(); }
            }
            catch
            {
                return "";
            }
        }

        private bool CanAct(int cooldownMs) =>
            BotInput.CanAct && (DateTime.Now - _lastActionAt).TotalMilliseconds >= cooldownMs;

        private float StateElapsed => (float)(DateTime.Now - _stateEnteredAt).TotalSeconds;

        private void SetState(TradeState next, string status)
        {
            _state = next;
            _stateEnteredAt = DateTime.Now;
            Status = status;
        }

        private static Element? FindFilterRowContainer(Element label)
        {
            var lr = label.GetClientRect();
            var cur = label.Parent;
            for (int up = 0; up < 5 && cur != null; up++)
            {
                var r = cur.GetClientRect();
                if (r.Width >= MathF.Max(lr.Width * 1.35f, 240f) && r.Height <= 55f)
                    return cur;
                cur = cur.Parent;
            }
            return label.Parent?.Parent?.Parent ?? label.Parent?.Parent;
        }

        private static bool RowContainsText(Element row, string exactText)
        {
            var texts = new List<string>();
            CollectTexts(row, texts, 0, 8);
            return texts.Any(t => string.Equals(t, exactText, StringComparison.OrdinalIgnoreCase));
        }

        private static bool RowContainsSubstring(Element row, string substr)
        {
            var texts = new List<string>();
            CollectTexts(row, texts, 0, 8);
            return texts.Any(t => t.Contains(substr, StringComparison.OrdinalIgnoreCase));
        }

        private static Element? FindVisibleElementBySubstring(Element root, string substr, int depth = 0, int maxDepth = 14)
        {
            if (root == null || !root.IsVisible || depth > maxDepth) return null;
            var t = root.TextNoTags?.Trim();
            if (!string.IsNullOrEmpty(t) && t.Contains(substr, StringComparison.OrdinalIgnoreCase))
            {
                var r = root.GetClientRect();
                if (r.Width >= 10 && r.Height >= 6)
                    return root;
            }
            var kids = root.Children;
            if (kids != null)
            {
                for (int i = 0; i < kids.Count; i++)
                {
                    var found = FindVisibleElementBySubstring(kids[i], substr, depth + 1, maxDepth);
                    if (found != null) return found;
                }
            }
            return null;
        }

        private static Element? FindYesNoDropdownOption(Element root, string targetText, int maxDepth = 14)
        {
            Element? match = null;
            Walk(root, 0);
            return match;

            void Walk(Element el, int depth)
            {
                if (el == null || !el.IsVisible || depth > maxDepth || match != null) return;
                var kids = el.Children;
                if (kids != null && kids.Count >= 2 && kids.Count <= 6)
                {
                    bool hasYes = false;
                    Element? foundTarget = null;
                    for (int i = 0; i < kids.Count; i++)
                    {
                        var childTexts = new List<string>();
                        CollectTexts(kids[i], childTexts, 0, 3);
                        if (childTexts.Any(t => string.Equals(t, "Yes", StringComparison.OrdinalIgnoreCase)))
                            hasYes = true;
                        if (foundTarget == null && childTexts.Any(t => string.Equals(t, targetText, StringComparison.OrdinalIgnoreCase)))
                            foundTarget = kids[i];
                    }
                    if (hasYes && foundTarget != null && foundTarget.GetClientRect().Height >= 8)
                    {
                        match = foundTarget;
                        return;
                    }
                }
                if (kids != null)
                {
                    for (int i = 0; i < kids.Count && match == null; i++)
                        Walk(kids[i], depth + 1);
                }
            }
        }

        private static void ClickFilterScrollbarUp(GameController gc, Element ms)
        {
            var upBtn = ms.GetChildFromIndices(2, 3, 1, 0, 0, 1, 3, 0);
            if (upBtn != null && upBtn.IsVisible && upBtn.GetClientRect().Width >= 8)
            {
                BotInput.Click(ToAbsCenter(gc, upBtn));
                return;
            }
            var win = gc.Window.GetWindowRectangle();
            var msr = ms.GetClientRect();
            float sbX = msr.Right - MathF.Max(16f, msr.Width * 0.025f);
            BotInput.Click(new Vector2(win.X + sbX, win.Y + msr.Y + msr.Height * 0.21f));
        }

        private static void ClickFilterScrollbarDown(GameController gc, Element ms)
        {
            var downBtn = ms.GetChildFromIndices(2, 3, 1, 0, 0, 1, 3, 1);
            if (downBtn != null && downBtn.IsVisible && downBtn.GetClientRect().Width >= 8)
            {
                BotInput.Click(ToAbsCenter(gc, downBtn));
                return;
            }
            var win = gc.Window.GetWindowRectangle();
            var msr = ms.GetClientRect();
            float sbX = msr.Right - MathF.Max(16f, msr.Width * 0.025f);
            BotInput.Click(new Vector2(win.X + sbX, win.Y + msr.Y + msr.Height * 0.87f));
        }

        private static Vector2 ResolveRarityDropdownCenter(GameController gc, Element rarityLabel)
        {
            // Pixel-measured live on PoE 3.30 (800x600):
            // label r=(12,140,177x8), dropdown box spans x=192..340, y=140..154 (center y = lr.Center.Y = 144).
            var win = gc.Window.GetWindowRectangle();
            var lr = rarityLabel.GetClientRect();
            float cx = lr.Right + MathF.Max(45f, lr.Width * 0.43f);
            float cy = lr.Center.Y;
            return new Vector2(win.X + cx, win.Y + cy);
        }

        private static Vector2 ResolveLeftColumnDropdownCenter(GameController gc, Element leftLabel)
        {
            // Pixel-verified on live PoE 3.30 (800x600): dropdown box aligns vertically with label center
            // (same as Item Rarity; previously lr.Y + 12px landed in the gap below the box!).
            var win = gc.Window.GetWindowRectangle();
            var lr = leftLabel.GetClientRect();
            float cx = lr.Right + MathF.Max(28f, lr.Width * 0.48f);
            float cy = lr.Center.Y;
            return new Vector2(win.X + cx, win.Y + cy);
        }

        private static (int Entities, int Maps, string MapSummary, string TabSummary) CountPurchaseWindowEntities(Element pw)
        {
            int ents = 0, maps = 0;
            var samples = new List<string>();
            var tabs = new List<string>();
            Walk(pw, 0);
            return (ents, maps, string.Join(", ", samples), string.Join("|", tabs.Take(10)));

            void Walk(Element el, int depth)
            {
                if (el == null || !el.IsVisible || depth > 10) return;
                if (depth <= 5)
                {
                    var txt = el.TextNoTags?.Trim();
                    if (!string.IsNullOrEmpty(txt) && txt.Length <= 28 && !tabs.Contains(txt))
                    {
                        var tr = el.GetClientRect();
                        if (tr.Y < 160 && tr.Height >= 8 && tr.Height <= 35)
                            tabs.Add($"{txt}@({tr.Center.X:F0},{tr.Center.Y:F0})");
                    }
                }
                var ent = el.Entity;
                if (ent != null && ent.Address != 0)
                {
                    ents++;
                    if (ent.Path != null && ent.Path.Contains("Maps/MapKey", StringComparison.OrdinalIgnoreCase))
                    {
                        maps++;
                        if (samples.Count < 5)
                        {
                            int t = StashSystem.GetMapTier(ent);
                            bool corr = StashSystem.IsCorruptedItem(ent);
                            string rar = "?";
                            string idTag = "?";
                            string uName = "";
                            if (ent.TryGetComponent<Mods>(out var m))
                            {
                                rar = m.ItemRarity.ToString();
                                idTag = m.Identified ? "id" : "unid";
                                uName = m.UniqueName ?? "";
                            }
                            string bName = ent.TryGetComponent<Base>(out var b) ? (b.Name ?? "") : "";
                            samples.Add($"T{t}/{(corr ? "corr" : "clean")}/{rar}/{idTag}/'{bName}'/'{uName}'");
                        }
                    }
                }
                var kids = el.Children;
                if (kids != null)
                {
                    for (int i = 0; i < kids.Count; i++)
                        Walk(kids[i], depth + 1);
                }
            }
        }

        private MapTradeResult BeginFinish(GameController gc, bool succeeded, string reason)
        {
            _finishSucceeded = succeeded;
            _finishReason = reason;
            var ui = gc.IngameState?.IngameUi;
            if (ui?.MarketSearchPanel?.IsVisible == true
                || ui?.PurchaseWindow?.IsVisible == true)
            {
                SetState(TradeState.CloseMarketAndFinish, "MapTrade: closing Market UI");
                return MapTradeResult.InProgress;
            }
            return succeeded ? FinishSuccess() : FinishFail(reason);
        }

        private MapTradeResult TickCloseMarketAndFinish(GameController gc)
        {
            var ui = gc.IngameState?.IngameUi;
            bool anyOpen = ui?.MarketSearchPanel?.IsVisible == true
                || ui?.PurchaseWindow?.IsVisible == true;

            if (!anyOpen || StateElapsed > 2.5f)
                return _finishSucceeded ? FinishSuccess() : FinishFail(_finishReason);

            if (CanAct(350))
            {
                BotInput.PressKey(Keys.Escape);
                _lastActionAt = DateTime.Now;
                Status = "MapTrade: closing Market UI";
            }
            return MapTradeResult.InProgress;
        }

        private MapTradeResult FinishSuccess()
        {
            _log?.Invoke($"[MapTrade] Restock succeeded: bought {_mapsBought} T{_minTier}-T{_maxTier} maps from {_sellersVisited} seller(s)");
            Status = $"Bought {_mapsBought} maps";
            _state = TradeState.Idle;
            return MapTradeResult.Succeeded;
        }

        private MapTradeResult FinishFail(string reason)
        {
            _log?.Invoke($"[MapTrade] Restock failed: {reason} (bought={_mapsBought})");
            Status = $"Restock failed: {reason}";
            _state = TradeState.Idle;
            return MapTradeResult.Failed;
        }
    }
}
