using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoExile.WebServer
{
    /// <summary>
    /// JSONL-based persistent data store for loot history, run sessions, and events.
    /// Zero external dependencies — uses System.Text.Json + append-line files.
    /// Can be upgraded to SQLite later if needed.
    /// </summary>
    public class DataStore
    {
        private string _dataDir = "";
        private string _lootFile = "";
        private string _expensesFile = "";
        private string _runsFile = "";
        private string _eventsFile = "";
        private readonly object _writeLock = new();
        private int _nextRunId;
        private readonly Action<string> _log;
        private DateTime _summaryCacheAt = DateTime.MinValue;
        private double _summaryCacheCpd;
        private PeriodStatsBundle? _summaryCache;
        private readonly object _summaryLock = new();

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public DataStore(Action<string> log)
        {
            _log = log;
        }

        public void Initialize(string pluginDir)
        {
            _dataDir = Path.Combine(pluginDir, "Data");
            Directory.CreateDirectory(_dataDir);

            _lootFile = Path.Combine(_dataDir, "loot.jsonl");
            _expensesFile = Path.Combine(_dataDir, "expenses.jsonl");
            _runsFile = Path.Combine(_dataDir, "runs.jsonl");
            _eventsFile = Path.Combine(_dataDir, "events.jsonl");

            // Determine next run ID from existing data
            var runs = ReadFile<RunRecord>(_runsFile);
            _nextRunId = runs.Count > 0 ? runs.Max(r => r.Id) + 1 : 1;

            _log($"DataStore initialized at {_dataDir} (next run ID: {_nextRunId})");
        }

        // ================================================================
        // Loot recording
        // ================================================================

        public void RecordLoot(string itemName, double chaosValue, int slots, string area, string mode, int? runId = null)
        {
            var record = new LootDataRecord
            {
                Time = DateTime.UtcNow,
                ItemName = itemName,
                ChaosValue = chaosValue,
                Slots = slots,
                Area = area,
                Mode = mode,
                RunId = runId,
            };
            AppendLine(_lootFile, record);
            InvalidateSummaryCache();
        }

        public List<LootDataRecord> GetRecentLoot(int limit = 100)
        {
            var all = ReadFile<LootDataRecord>(_lootFile);
            return all.TakeLast(limit).Reverse().ToList();
        }

        // ================================================================
        // Run sessions
        // ================================================================

        public int StartRun(string mode, string area)
        {
            var id = Interlocked.Increment(ref _nextRunId);
            var record = new RunRecord
            {
                Id = id,
                StartTime = DateTime.UtcNow,
                Mode = mode,
                Area = area,
            };
            AppendLine(_runsFile, record);
            RecordEvent("run_start", $"Started {mode} in {area}", id.ToString());
            return id;
        }

        public void RecordExpense(string itemName, long quantity, double chaosValue, string area, string mode, int? runId = null)
        {
            var record = new ExpenseDataRecord
            {
                Time = DateTime.UtcNow,
                ItemName = itemName,
                Quantity = quantity,
                ChaosValue = chaosValue,
                Area = area,
                Mode = mode,
                RunId = runId,
            };
            AppendLine(_expensesFile, record);
            InvalidateSummaryCache();
        }

        public void EndRun(int runId, int highestWave = 0, int deaths = 0, double totalChaos = 0,
            int itemsLooted = 0, bool completed = false, double expenseChaos = 0)
        {
            // Append an update record — when reading, we merge by ID
            var record = new RunRecord
            {
                Id = runId,
                EndTime = DateTime.UtcNow,
                HighestWave = highestWave,
                Deaths = deaths,
                TotalChaos = totalChaos,
                ExpenseChaos = expenseChaos,
                ItemsLooted = itemsLooted,
                Completed = completed,
                IsUpdate = true,
            };
            AppendLine(_runsFile, record);
            InvalidateSummaryCache();
            RecordEvent("run_end", $"Run {runId} ended (wave {highestWave}, {deaths} deaths, {totalChaos:F0}c gross, {expenseChaos:F0}c cost)");
        }

        private void InvalidateSummaryCache()
        {
            lock (_summaryLock) { _summaryCacheAt = DateTime.MinValue; }
        }

        /// <summary>
        /// Compute aggregated dashboard metrics across 24h, 7d (week), and 30d (month)
        /// from runs.jsonl and loot.jsonl. Cached for 5 seconds to keep API calls cheap.
        /// </summary>
        public PeriodStatsBundle GetPeriodStats(double chaosPerDivine)
        {
            var cpd = chaosPerDivine > 0 ? chaosPerDivine : 200.0;
            lock (_summaryLock)
            {
                if (_summaryCache != null &&
                    Math.Abs(_summaryCacheCpd - cpd) < 0.5 &&
                    (DateTime.UtcNow - _summaryCacheAt).TotalSeconds < 5)
                {
                    return _summaryCache;
                }
            }

            var now = DateTime.UtcNow;
            var allRuns = GetMergedRunsAll();
            var allLoot = ReadFile<LootDataRecord>(_lootFile);
            var allExpenses = ReadFile<ExpenseDataRecord>(_expensesFile);

            var bundle = new PeriodStatsBundle
            {
                Last24h = ComputePeriodWindow(allRuns, allLoot, allExpenses, now.AddHours(-24), cpd),
                Last7d = ComputePeriodWindow(allRuns, allLoot, allExpenses, now.AddDays(-7), cpd),
                Last30d = ComputePeriodWindow(allRuns, allLoot, allExpenses, now.AddDays(-30), cpd),
            };

            lock (_summaryLock)
            {
                _summaryCache = bundle;
                _summaryCacheCpd = cpd;
                _summaryCacheAt = now;
            }
            return bundle;
        }

        private List<RunRecord> GetMergedRunsAll()
        {
            var all = ReadFile<RunRecord>(_runsFile);
            var merged = new Dictionary<int, RunRecord>();
            foreach (var r in all)
            {
                if (merged.TryGetValue(r.Id, out var existing))
                {
                    if (r.EndTime.HasValue) existing.EndTime = r.EndTime;
                    if (r.HighestWave > 0) existing.HighestWave = r.HighestWave;
                    if (r.Deaths > 0) existing.Deaths = r.Deaths;
                    if (r.TotalChaos > 0) existing.TotalChaos = r.TotalChaos;
                    if (r.ExpenseChaos > 0) existing.ExpenseChaos = r.ExpenseChaos;
                    if (r.ItemsLooted > 0) existing.ItemsLooted = r.ItemsLooted;
                    if (r.Completed) existing.Completed = true;
                }
                else if (r.StartTime.Year > 2000)
                {
                    merged[r.Id] = r;
                }
            }
            return merged.Values.OrderBy(r => r.StartTime).ToList();
        }

        private static PeriodWindowStats ComputePeriodWindow(
            List<RunRecord> allRuns,
            List<LootDataRecord> allLoot,
            List<ExpenseDataRecord> allExpenses,
            DateTime cutoffUtc,
            double chaosPerDivine)
        {
            var windowRuns = allRuns.Where(r => r.StartTime >= cutoffUtc).ToList();
            double lootChaos = 0;
            foreach (var item in allLoot)
            {
                if (item.Time >= cutoffUtc) lootChaos += item.ChaosValue;
            }
            double fileExpenseChaos = 0;
            foreach (var exp in allExpenses)
            {
                if (exp.Time >= cutoffUtc) fileExpenseChaos += exp.ChaosValue;
            }

            double runsChaos = 0;
            double runsExpenseChaos = 0;
            int completed = 0;
            int failed = 0;
            int deaths = 0;
            double activeSeconds = 0;
            DateTime? prevEnd = null;

            foreach (var r in windowRuns)
            {
                runsChaos += r.TotalChaos;
                runsExpenseChaos += r.ExpenseChaos;
                deaths += r.Deaths;
                if (r.Completed) completed++;
                else if (r.EndTime.HasValue) failed++;

                if (r.EndTime.HasValue && r.EndTime.Value > r.StartTime)
                {
                    var dur = (r.EndTime.Value - r.StartTime).TotalSeconds;
                    if (dur is >= 5 and <= 3600)
                    {
                        activeSeconds += dur;
                        if (prevEnd.HasValue)
                        {
                            var gap = (r.StartTime - prevEnd.Value).TotalSeconds;
                            if (gap is >= 1 and <= 600) activeSeconds += gap;
                        }
                        prevEnd = r.EndTime.Value;
                    }
                }
            }

            // Use the higher of loot.jsonl and runs.jsonl so mid-run drops are never undercounted
            double totalChaos = Math.Max(lootChaos, runsChaos);
            double expenseChaos = Math.Max(fileExpenseChaos, runsExpenseChaos);
            double netChaos = totalChaos - expenseChaos;
            double totalDiv = totalChaos / chaosPerDivine;
            double expenseDiv = expenseChaos / chaosPerDivine;
            double netDiv = netChaos / chaosPerDivine;
            int totalMaps = completed + failed;
            double divPerMap = totalMaps > 0 ? totalDiv / totalMaps : 0;
            double netDivPerMap = totalMaps > 0 ? netDiv / totalMaps : 0;
            double activeHours = activeSeconds / 3600.0;
            double mapsPerHour = activeHours > 0.01 ? totalMaps / activeHours : 0;
            double netDivPerHour = activeHours > 0.01 ? netDiv / activeHours : 0;

            return new PeriodWindowStats
            {
                TotalChaos = Math.Round(totalChaos, 1),
                TotalDivines = Math.Round(totalDiv, 2),
                ExpenseChaos = Math.Round(expenseChaos, 1),
                ExpenseDivines = Math.Round(expenseDiv, 2),
                NetChaos = Math.Round(netChaos, 1),
                NetDivines = Math.Round(netDiv, 2),
                MapsCount = totalMaps,
                CompletedMaps = completed,
                FailedMaps = failed,
                Deaths = deaths,
                DivinesPerMap = Math.Round(divPerMap, 2),
                NetDivinesPerMap = Math.Round(netDivPerMap, 2),
                NetDivinesPerHour = Math.Round(netDivPerHour, 2),
                MapsPerHour = Math.Round(mapsPerHour, 1),
                ActiveHours = Math.Round(activeHours, 2),
            };
        }

        public List<RunRecord> GetRecentRuns(int limit = 50)
        {
            var all = ReadFile<RunRecord>(_runsFile);

            // Merge updates: later entries with same ID override earlier ones
            var merged = new Dictionary<int, RunRecord>();
            foreach (var r in all)
            {
                if (merged.TryGetValue(r.Id, out var existing))
                {
                    // Merge: update fields that are set
                    if (r.EndTime.HasValue) existing.EndTime = r.EndTime;
                    if (r.HighestWave > 0) existing.HighestWave = r.HighestWave;
                    if (r.Deaths > 0) existing.Deaths = r.Deaths;
                    if (r.TotalChaos > 0) existing.TotalChaos = r.TotalChaos;
                    if (r.ExpenseChaos > 0) existing.ExpenseChaos = r.ExpenseChaos;
                    if (r.ItemsLooted > 0) existing.ItemsLooted = r.ItemsLooted;
                    if (r.Completed) existing.Completed = true;
                }
                else
                {
                    merged[r.Id] = r;
                }
            }

            return merged.Values
                .OrderByDescending(r => r.StartTime)
                .Take(limit)
                .ToList();
        }

        // ================================================================
        // Events
        // ================================================================

        public void RecordEvent(string type, string message, string? details = null)
        {
            var record = new EventRecord
            {
                Time = DateTime.UtcNow,
                Type = type,
                Message = message,
                Details = details,
            };
            AppendLine(_eventsFile, record);
        }

        public List<EventRecord> GetRecentEvents(int limit = 100)
        {
            var all = ReadFile<EventRecord>(_eventsFile);
            return all.TakeLast(limit).Reverse().ToList();
        }

        // ================================================================
        // File I/O
        // ================================================================

        private void AppendLine<T>(string filePath, T record)
        {
            try
            {
                var json = JsonSerializer.Serialize(record, JsonOpts);
                lock (_writeLock)
                {
                    File.AppendAllText(filePath, json + "\n");
                }
            }
            catch (Exception ex)
            {
                _log($"DataStore write error: {ex.Message}");
            }
        }

        private static List<T> ReadFile<T>(string filePath)
        {
            var results = new List<T>();
            if (!File.Exists(filePath)) return results;

            try
            {
                var lines = File.ReadAllLines(filePath);
                foreach (var rawLine in lines)
                {
                    var line = rawLine.Trim('\0', ' ', '\t', '\r', '\n');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var record = JsonSerializer.Deserialize<T>(line, JsonOpts);
                        if (record != null) results.Add(record);
                    }
                    catch { } // Skip malformed lines
                }
            }
            catch { }

            return results;
        }
    }

    // ================================================================
    // Data records
    // ================================================================

    public class LootDataRecord
    {
        public DateTime Time { get; set; }
        public string ItemName { get; set; } = "";
        public double ChaosValue { get; set; }
        public int Slots { get; set; } = 1;
        public string? Area { get; set; }
        public string? Mode { get; set; }
        public int? RunId { get; set; }
    }

    public class ExpenseDataRecord
    {
        public DateTime Time { get; set; }
        public string ItemName { get; set; } = "";
        public long Quantity { get; set; } = 1;
        public double ChaosValue { get; set; }
        public string? Area { get; set; }
        public string? Mode { get; set; }
        public int? RunId { get; set; }
    }

    public class RunRecord
    {
        public int Id { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public string Mode { get; set; } = "";
        public string? Area { get; set; }
        public int HighestWave { get; set; }
        public int Deaths { get; set; }
        public double TotalChaos { get; set; }
        public double ExpenseChaos { get; set; }
        public int ItemsLooted { get; set; }
        public bool Completed { get; set; }
        public bool IsUpdate { get; set; }
    }

    public class EventRecord
    {
        public DateTime Time { get; set; }
        public string Type { get; set; } = "";
        public string Message { get; set; } = "";
        public string? Details { get; set; }
    }

    public class PeriodWindowStats
    {
        public double TotalChaos { get; set; }
        public double TotalDivines { get; set; }
        public double ExpenseChaos { get; set; }
        public double ExpenseDivines { get; set; }
        public double NetChaos { get; set; }
        public double NetDivines { get; set; }
        public int MapsCount { get; set; }
        public int CompletedMaps { get; set; }
        public int FailedMaps { get; set; }
        public int Deaths { get; set; }
        public double DivinesPerMap { get; set; }
        public double NetDivinesPerMap { get; set; }
        public double NetDivinesPerHour { get; set; }
        public double MapsPerHour { get; set; }
        public double ActiveHours { get; set; }
    }

    public class PeriodStatsBundle
    {
        public PeriodWindowStats Last24h { get; set; } = new();
        public PeriodWindowStats Last7d { get; set; } = new();
        public PeriodWindowStats Last30d { get; set; } = new();
    }
}
