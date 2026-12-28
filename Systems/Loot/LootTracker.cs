using System.Text.RegularExpressions;
using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Tracks looted items and their estimated chaos value over time.
    /// Records each pickup for total/per-hour statistics and aggregated session loot breakdown.
    /// Uses NinjaPriceService for valuations.
    /// </summary>
    public class LootTracker
    {
        private static readonly Regex StackPrefixRegex = new(@"^\s*(\d+)\s*[x×]\s+(.+)$", RegexOptions.Compiled);

        private DateTime _sessionStart;
        private DateTime _sessionStartUtc;
        private bool _sessionActive;
        private DateTime _pausedAt;
        private TimeSpan _pausedDuration;
        private double _totalChaosValue;
        private double _totalExpenseChaos;
        private double _totalMapBuyChaos;
        private double _lastMapUnitChaos = 22.0;
        private int _mapBuyCount;
        private int _totalItemsLooted;
        private int _mapsCompleted;
        private int _mapsFailed;
        private int _sessionDeaths;
        private int _sessionNumber = 1;
        private DateTime _currentMapStart;
        private readonly List<double> _sessionMapDurations = new();
        private readonly object _statsLock = new();
        private readonly Dictionary<string, (long Quantity, double TotalChaos)> _sessionItems = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long Quantity, double TotalChaos)> _sessionExpenses = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(DateTime Time, double Chaos)> _recentChaosTimeline = new();
        private readonly List<(DateTime Time, double Chaos)> _recentExpenseTimeline = new();

        /// <summary>Price service for valuing looted items. Set by BotCore.</summary>
        public NinjaPriceService? PriceService { get; set; }

        /// <summary>Optional callback fired after each successful loot recording. (itemName, chaosValue, slots)</summary>
        public Action<string, double, int>? OnItemRecorded { get; set; }

        /// <summary>Optional callback fired after each consumed expense recording. (itemName, qty, chaosValue)</summary>
        public Action<string, long, double>? OnExpenseRecorded { get; set; }

        /// <summary>Optional callback fired when a map run is completed.</summary>
        public Action<int>? OnMapCompleted { get; set; }

        // Recent loot log (capped to prevent unbounded growth)
        private readonly List<LootRecord> _recentLoot = new();
        private const int MaxRecentLoot = 100;

        // Entity ID dedup — prevents multi-counting when stale scan results
        // cause the same ground item to be "picked up" multiple times
        private readonly HashSet<long> _recordedEntityIds = new();
        private readonly Dictionary<uint, HashSet<long>> _recordedByAreaHash = new();
        private readonly Queue<uint> _recentAreaOrder = new();
        private uint _currentAreaHash;

        public double TotalChaosValue => _totalChaosValue;
        public double TotalExpenseChaos => _totalExpenseChaos;
        public double TotalMapBuyChaos => _totalMapBuyChaos;
        public double LastMapUnitChaos => _lastMapUnitChaos;
        public double NetChaosValue => _totalChaosValue - _totalExpenseChaos;
        public int TotalItemsLooted => _totalItemsLooted;
        public int MapsCompleted => _mapsCompleted;
        public int MapsFailed => _mapsFailed;
        public int SessionDeaths => _sessionDeaths;
        public int SessionNumber => _sessionNumber;
        public DateTime SessionStartUtc => _sessionStartUtc;
        public IReadOnlyList<LootRecord> RecentLoot => _recentLoot;

        public double NetChaosPerHour
        {
            get
            {
                var hours = SessionDuration.TotalHours;
                return hours > 0 ? NetChaosValue / hours : 0;
            }
        }

        public double ExpenseChaosPerHour
        {
            get
            {
                var hours = SessionDuration.TotalHours;
                return hours > 0 ? _totalExpenseChaos / hours : 0;
            }
        }

        public double NetChaosLast30Minutes
        {
            get
            {
                var cutoff = DateTime.UtcNow.AddMinutes(-30);
                lock (_statsLock)
                {
                    double gain = 0;
                    for (int i = _recentChaosTimeline.Count - 1; i >= 0; i--)
                    {
                        if (_recentChaosTimeline[i].Time < cutoff) break;
                        gain += _recentChaosTimeline[i].Chaos;
                    }
                    double cost = 0;
                    for (int i = _recentExpenseTimeline.Count - 1; i >= 0; i--)
                    {
                        if (_recentExpenseTimeline[i].Time < cutoff) break;
                        cost += _recentExpenseTimeline[i].Chaos;
                    }
                    return gain - cost;
                }
            }
        }

        public void RecordMapPurchase(int mapsBought, double chaosSpent)
        {
            if (mapsBought <= 0 || chaosSpent <= 0) return;
            lock (_statsLock)
            {
                _totalMapBuyChaos += chaosSpent;
                _mapBuyCount += mapsBought;
                if (_mapBuyCount > 0)
                    _lastMapUnitChaos = Math.Clamp(_totalMapBuyChaos / _mapBuyCount, 1.0, 120.0);
            }
        }

        public void RecordExpense(string itemName, long quantity, double totalChaosValue)
        {
            if (quantity <= 0 || totalChaosValue <= 0) return;
            if (_sessionStart == default) StartSession();

            string cleanName = string.IsNullOrWhiteSpace(itemName) ? "Unknown Cost" : itemName.Trim();
            var nowUtc = DateTime.UtcNow;
            lock (_statsLock)
            {
                _totalExpenseChaos += totalChaosValue;
                if (_sessionExpenses.TryGetValue(cleanName, out var cur))
                    _sessionExpenses[cleanName] = (cur.Quantity + quantity, cur.TotalChaos + totalChaosValue);
                else
                    _sessionExpenses[cleanName] = (quantity, totalChaosValue);

                _recentExpenseTimeline.Add((nowUtc, totalChaosValue));
                if (_recentExpenseTimeline.Count > 2000)
                {
                    var cutoff = nowUtc.AddMinutes(-35);
                    _recentExpenseTimeline.RemoveAll(e => e.Time < cutoff);
                }
            }
            OnExpenseRecorded?.Invoke(cleanName, quantity, totalChaosValue);
        }

        public List<SessionLootEntry> GetSessionExpenseSummary(double chaosPerDivine)
        {
            var cpd = chaosPerDivine > 0 ? chaosPerDivine : 200.0;
            lock (_statsLock)
            {
                return _sessionExpenses
                    .Select(kv => new SessionLootEntry
                    {
                        Name = kv.Key,
                        Quantity = kv.Value.Quantity,
                        ChaosValue = Math.Round(kv.Value.TotalChaos, 1),
                        DivineValue = Math.Round(kv.Value.TotalChaos / cpd, 2),
                        IconUrl = PriceService?.GetIconUrl(kv.Key),
                    })
                    .OrderByDescending(x => x.ChaosValue)
                    .ThenByDescending(x => x.Quantity)
                    .Take(20)
                    .ToList();
            }
        }

        public double MapsPerHour
        {
            get
            {
                var hours = SessionDuration.TotalHours;
                return hours > 0.001 ? _mapsCompleted / hours : 0;
            }
        }

        public double AverageMapSeconds
        {
            get
            {
                lock (_statsLock)
                {
                    return _sessionMapDurations.Count > 0 ? _sessionMapDurations.Average() : 0;
                }
            }
        }

        public double ChaosLast30Minutes
        {
            get
            {
                var cutoff = DateTime.UtcNow.AddMinutes(-30);
                lock (_statsLock)
                {
                    double sum = 0;
                    for (int i = _recentChaosTimeline.Count - 1; i >= 0; i--)
                    {
                        if (_recentChaosTimeline[i].Time < cutoff) break;
                        sum += _recentChaosTimeline[i].Chaos;
                    }
                    return sum;
                }
            }
        }

        public void NotifyMapStarted()
        {
            _currentMapStart = DateTime.UtcNow;
        }

        public void RecordDeath()
        {
            Interlocked.Increment(ref _sessionDeaths);
        }

        public List<SessionLootEntry> GetSessionLootSummary(double chaosPerDivine)
        {
            var cpd = chaosPerDivine > 0 ? chaosPerDivine : 200.0;
            lock (_statsLock)
            {
                return _sessionItems
                    .Select(kv => new SessionLootEntry
                    {
                        Name = kv.Key,
                        Quantity = kv.Value.Quantity,
                        ChaosValue = Math.Round(kv.Value.TotalChaos, 1),
                        DivineValue = Math.Round(kv.Value.TotalChaos / cpd, 2),
                        IconUrl = PriceService?.GetIconUrl(kv.Key),
                    })
                    .OrderByDescending(x => x.ChaosValue)
                    .ThenByDescending(x => x.Quantity)
                    .Take(50)
                    .ToList();
            }
        }

        private void AccumulateSessionItem(string rawName, double chaosValue)
        {
            long qty = 1;
            string cleanName = string.IsNullOrWhiteSpace(rawName) ? "Unknown Item" : rawName.Trim();
            var m = StackPrefixRegex.Match(cleanName);
            if (m.Success && long.TryParse(m.Groups[1].Value, out var parsedQty) && parsedQty > 0)
            {
                qty = parsedQty;
                cleanName = m.Groups[2].Value.Trim();
            }

            var nowUtc = DateTime.UtcNow;
            lock (_statsLock)
            {
                if (_sessionItems.TryGetValue(cleanName, out var cur))
                    _sessionItems[cleanName] = (cur.Quantity + qty, cur.TotalChaos + chaosValue);
                else
                    _sessionItems[cleanName] = (qty, chaosValue);

                _recentChaosTimeline.Add((nowUtc, chaosValue));
                if (_recentChaosTimeline.Count > 2000)
                {
                    var cutoff = nowUtc.AddMinutes(-35);
                    _recentChaosTimeline.RemoveAll(e => e.Time < cutoff);
                }
            }
        }

        public TimeSpan SessionDuration
        {
            get
            {
                if (_sessionStart == default) return TimeSpan.Zero;
                var total = (_sessionActive ? DateTime.Now : _pausedAt) - _sessionStart;
                return total - _pausedDuration;
            }
        }

        public double ChaosPerHour
        {
            get
            {
                var hours = SessionDuration.TotalHours;
                return hours > 0 ? _totalChaosValue / hours : 0;
            }
        }

        /// <summary>
        /// Start or resume the session. If already has data, resumes without clearing.
        /// Only resets on first start (no prior data).
        /// </summary>
        public void StartSession()
        {
            if (!_sessionActive)
            {
                if (_sessionStart == default)
                {
                    _sessionStart = DateTime.Now;
                    _sessionStartUtc = DateTime.UtcNow;
                }
                else
                    _pausedDuration += DateTime.Now - _pausedAt;
                _sessionActive = true;
            }
        }

        public void StopSession()
        {
            if (_sessionActive)
            {
                _pausedAt = DateTime.Now;
                _sessionActive = false;
            }
        }

        /// <summary>
        /// Fully reset all tracking data. Call explicitly when a fresh session is needed.
        /// </summary>
        public void ResetSession()
        {
            _sessionStart = DateTime.Now;
            _sessionStartUtc = DateTime.UtcNow;
            _sessionActive = false;
            _pausedDuration = TimeSpan.Zero;
            _pausedAt = DateTime.Now;
            _totalChaosValue = 0;
            _totalExpenseChaos = 0;
            _totalMapBuyChaos = 0;
            _mapBuyCount = 0;
            _totalItemsLooted = 0;
            _mapsCompleted = 0;
            _mapsFailed = 0;
            _sessionDeaths = 0;
            _sessionNumber++;
            _currentMapStart = default;
            _recentLoot.Clear();
            _recordedEntityIds.Clear();
            _recordedByAreaHash.Clear();
            _recentAreaOrder.Clear();
            _currentAreaHash = 0;
            lock (_statsLock)
            {
                _sessionItems.Clear();
                _sessionExpenses.Clear();
                _recentChaosTimeline.Clear();
                _recentExpenseTimeline.Clear();
                _sessionMapDurations.Clear();
            }
        }

        /// <summary>
        /// Track entity dedup set per AreaHash so dying and re-entering the same map instance
        /// (Dunes -> Hideout -> Dunes) NEVER double-records items that were already picked up!
        /// </summary>
        public void OnAreaChanged(uint areaHash = 0)
        {
            if (areaHash == 0)
            {
                _recordedEntityIds.Clear();
                _currentAreaHash = 0;
                return;
            }

            if (_currentAreaHash != 0 && _currentAreaHash != areaHash)
            {
                if (!_recordedByAreaHash.TryGetValue(_currentAreaHash, out var saved))
                {
                    saved = new HashSet<long>();
                    _recordedByAreaHash[_currentAreaHash] = saved;
                    _recentAreaOrder.Enqueue(_currentAreaHash);
                }
                saved.UnionWith(_recordedEntityIds);
                while (_recentAreaOrder.Count > 4)
                    _recordedByAreaHash.Remove(_recentAreaOrder.Dequeue());
            }

            _recordedEntityIds.Clear();
            _currentAreaHash = areaHash;
            if (_recordedByAreaHash.TryGetValue(areaHash, out var existing))
                _recordedEntityIds.UnionWith(existing);
        }

        public bool IsActive => _sessionActive;

        /// <summary>
        /// Fired when a map is abandoned (e.g. max deaths reached) so DataStore closes the run cleanly.
        /// </summary>
        public Action<int>? OnMapAbandoned { get; set; }

        /// <summary>
        /// Record that a map was completed.
        /// </summary>
        public void RecordMapComplete(int deaths = 0)
        {
            if (_sessionStart == default) StartSession();
            _mapsCompleted++;
            if (_currentMapStart != default)
            {
                var sec = (DateTime.UtcNow - _currentMapStart).TotalSeconds;
                if (sec is >= 5 and <= 3600)
                {
                    lock (_statsLock) { _sessionMapDurations.Add(sec); }
                }
                _currentMapStart = default;
            }
            OnMapCompleted?.Invoke(deaths);
        }

        /// <summary>
        /// Record that a map run was abandoned before completion.
        /// </summary>
        public void RecordMapAbandoned(int deaths)
        {
            if (_sessionStart == default) StartSession();
            _mapsFailed++;
            _currentMapStart = default;
            OnMapAbandoned?.Invoke(deaths);
        }

        /// <summary>
        /// Record a looted item. Call when an item is confirmed picked up.
        /// Deduplicates by entity ID.
        /// </summary>
        public void RecordItem(GameController gc, Entity itemEntity, string itemName)
        {
            // Deduplicate by entity ID
            if (itemEntity != null && !_recordedEntityIds.Add(itemEntity.Id))
                return;
            if (_sessionStart == default) StartSession();

            var chaosValue = 0.0;
            if (PriceService != null && PriceService.IsLoaded && itemEntity != null)
            {
                try { chaosValue = PriceService.GetPrice(gc, itemEntity).MaxChaosValue; }
                catch { }
            }

            _totalChaosValue += chaosValue;
            _totalItemsLooted++;
            AccumulateSessionItem(itemName, chaosValue);

            _recentLoot.Add(new LootRecord
            {
                ItemName = itemName,
                ChaosValue = chaosValue,
                Time = DateTime.Now,
            });

            // Cap recent log
            if (_recentLoot.Count > MaxRecentLoot)
                _recentLoot.RemoveAt(0);

            OnItemRecorded?.Invoke(itemName, chaosValue, 1);
        }

        /// <summary>
        /// Record a looted item by chaos value directly.
        /// If entityId is provided (non-zero), deduplicates — same entity can only be recorded once.
        /// </summary>
        public void RecordItem(string itemName, double chaosValue, long entityId = 0)
        {
            // Deduplicate by entity ID — stale scan results can cause the same
            // ground item to go through the pickup→succeed→record cycle multiple times
            if (entityId != 0 && !_recordedEntityIds.Add(entityId))
                return;
            if (_sessionStart == default) StartSession();

            _totalChaosValue += chaosValue;
            _totalItemsLooted++;
            AccumulateSessionItem(itemName, chaosValue);

            _recentLoot.Add(new LootRecord
            {
                ItemName = itemName,
                ChaosValue = chaosValue,
                Time = DateTime.Now,
            });

            if (_recentLoot.Count > MaxRecentLoot)
                _recentLoot.RemoveAt(0);

            OnItemRecorded?.Invoke(itemName, chaosValue, 1);
        }

        /// <summary>
        /// Render the loot tracker overlay. Call from BotCore.Render().
        /// </summary>
        public void Render(ExileCore.Graphics graphics, Vector2 position)
        {
            if (_sessionStart == default) return; // never started

            var lineH = 18f;
            var x = position.X;
            var y = position.Y;
            var chaosPerDiv = PriceService?.ChaosPerDivine ?? 0;
            var divPerHour = chaosPerDiv > 0 ? ChaosPerHour / chaosPerDiv : 0;

            graphics.DrawText($"{divPerHour:F2} div/h", new Vector2(x, y), SharpDX.Color.LimeGreen);
            y += lineH;
            graphics.DrawText($"{ChaosPerHour:F0} c/h", new Vector2(x, y), SharpDX.Color.Gold);
        }
    }

    public class LootRecord
    {
        public string ItemName { get; init; } = "";
        public double ChaosValue { get; init; }
        public DateTime Time { get; init; }
    }

    public class SessionLootEntry
    {
        public string Name { get; init; } = "";
        public long Quantity { get; init; }
        public double ChaosValue { get; init; }
        public double DivineValue { get; init; }
        public string? IconUrl { get; init; }
    }
}
