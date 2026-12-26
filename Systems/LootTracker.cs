using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Tracks looted items and their estimated chaos value over time.
    /// Records each pickup for total/per-hour statistics.
    /// Uses NinjaPriceService for valuations.
    /// </summary>
    public class LootTracker
    {
        private DateTime _sessionStart;
        private bool _sessionActive;
        private DateTime _pausedAt;
        private TimeSpan _pausedDuration;
        private double _totalChaosValue;
        private int _totalItemsLooted;
        private int _mapsCompleted;

        /// <summary>Price service for valuing looted items. Set by BotCore.</summary>
        public NinjaPriceService? PriceService { get; set; }

        /// <summary>Optional callback fired after each successful loot recording. (itemName, chaosValue, slots)</summary>
        public Action<string, double, int>? OnItemRecorded { get; set; }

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
        public int TotalItemsLooted => _totalItemsLooted;
        public int MapsCompleted => _mapsCompleted;
        public IReadOnlyList<LootRecord> RecentLoot => _recentLoot;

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
                    _sessionStart = DateTime.Now;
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
            _sessionActive = false;
            _pausedDuration = TimeSpan.Zero;
            _pausedAt = DateTime.Now;
            _totalChaosValue = 0;
            _totalItemsLooted = 0;
            _mapsCompleted = 0;
            _recentLoot.Clear();
            _recordedEntityIds.Clear();
            _recordedByAreaHash.Clear();
            _recentAreaOrder.Clear();
            _currentAreaHash = 0;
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
            OnMapCompleted?.Invoke(deaths);
        }

        /// <summary>
        /// Record that a map run was abandoned before completion.
        /// </summary>
        public void RecordMapAbandoned(int deaths)
        {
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
}
