using System.Text.Json;

namespace AutoExile.WebServer
{
    /// <summary>
    /// Farming strategy preset persistence (separate from full character Profiles).
    ///
    /// Layout:
    ///   &lt;plugin&gt;/Strategies/meta.json   — { "activeStrategy": "Harvest" }
    ///   &lt;plugin&gt;/Strategies/*.json      — individual named farming strategy presets
    ///
    /// Only strategy-scoped keys are saved/applied so switching strategies NEVER
    /// overwrites character build, skills, flasks, threats, stash tabs, Faustus,
    /// dangerous map mods, or input/UI settings.
    /// </summary>
    public class StrategyManager
    {
        public const int CurrentSchemaVersion = 1;

        private string _strategiesDir = "";
        private string _metaPath = "";
        private readonly Action<string> _log;
        private readonly object _fileLock = new();

        public string ActiveStrategyName { get; private set; } = "";

        public event Action<string>? OnStrategySwitched;

        private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

        // Strategy-only flat prefixes & explicit keys
        private static readonly string[] StrategyPrefixes =
        {
            "farming.",
            "atlasProgression.",
            "mapDevice.",
            "mechanics.",
        };

        private static readonly HashSet<string> StrategyExactKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "activeMode",
            "mapRolling.minMapTier",
            "mapRolling.minMapQuantity",
            "mapRolling.useChisels",
            "mapRolling.useExaltedOrbs",
            "mapRolling.useVaalOrbs",
            "mapRolling.allowUnidentifiedCorrupted",
            "mapRolling.requireDeliriumMirror",
            "mapRolling.preserveExistingMapMods",
            "mapRolling.minPackSize",
            "mapRolling.maxExaltPriceChaos",
            "mapRolling.autoBuyBatchCount",
            "mapRolling.autoBuyMaxChaosPerMap",
        };

        public StrategyManager(Action<string> log)
        {
            _log = log;
        }

        public void Initialize(string pluginDir)
        {
            _strategiesDir = Path.Combine(pluginDir, "Strategies");
            _metaPath = Path.Combine(_strategiesDir, "meta.json");
            Directory.CreateDirectory(_strategiesDir);

            var meta = ReadMeta();
            if (!string.IsNullOrWhiteSpace(meta.ActiveStrategy) && StrategyExists(meta.ActiveStrategy))
            {
                ActiveStrategyName = meta.ActiveStrategy;
            }
            else
            {
                var first = ListStrategies().FirstOrDefault();
                ActiveStrategyName = first ?? "";
            }
        }

        /// <summary>Ensure an initial strategy preset exists (used to preserve Harvest on first boot).</summary>
        public void EnsureInitialPreset(BotSettings settings, string defaultName = "Harvest")
        {
            lock (_fileLock)
            {
                var clean = Sanitize(defaultName);
                if (string.IsNullOrWhiteSpace(clean)) return;
                if (ListStrategies().Count == 0 && !StrategyExists(clean))
                {
                    WriteStrategyFile(settings, clean, description: "Saved baseline Harvest farming strategy");
                    ActiveStrategyName = clean;
                    WriteMeta(new Meta { ActiveStrategy = ActiveStrategyName });
                    _log($"Strategy preset initialized: {clean}");
                }
            }
        }

        public List<string> ListStrategies()
        {
            lock (_fileLock)
            {
                if (!Directory.Exists(_strategiesDir)) return new List<string>();
                return Directory.GetFiles(_strategiesDir, "*.json")
                    .Select(p => Path.GetFileNameWithoutExtension(p))
                    .Where(n => !string.Equals(n, "meta", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public bool StrategyExists(string name)
        {
            var path = PathFor(name);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        public static bool IsStrategyKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (StrategyExactKeys.Contains(key)) return true;
            foreach (var prefix in StrategyPrefixes)
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public bool SaveStrategy(BotSettings settings, string name, bool setActive = true, string? description = null)
        {
            lock (_fileLock)
            {
                var clean = Sanitize(name);
                if (string.IsNullOrWhiteSpace(clean) || string.Equals(clean, "meta", StringComparison.OrdinalIgnoreCase))
                    return false;
                try
                {
                    WriteStrategyFile(settings, clean, description);
                    if (setActive)
                    {
                        ActiveStrategyName = clean;
                        WriteMeta(new Meta { ActiveStrategy = ActiveStrategyName });
                    }
                    _log($"Strategy saved: {clean}{(setActive ? " (active)" : "")}");
                    return true;
                }
                catch (Exception ex)
                {
                    _log($"Save strategy failed ({clean}): {ex.Message}");
                    return false;
                }
            }
        }

        public (bool ok, int applied, int skipped) SwitchStrategy(BotSettings settings, string name)
        {
            lock (_fileLock)
            {
                var clean = Sanitize(name);
                if (string.IsNullOrWhiteSpace(clean)) return (false, 0, 0);
                var path = PathFor(clean);
                if (!File.Exists(path))
                {
                    _log($"Cannot switch — strategy not found: {clean}");
                    return (false, 0, 0);
                }

                var (ok, applied, skipped) = ApplyStrategyFile(settings, path, clean);
                if (!ok) return (false, 0, 0);

                ActiveStrategyName = clean;
                WriteMeta(new Meta { ActiveStrategy = ActiveStrategyName });
                OnStrategySwitched?.Invoke(clean);
                return (true, applied, skipped);
            }
        }

        public bool RenameStrategy(string oldName, string newName)
        {
            lock (_fileLock)
            {
                var oldClean = Sanitize(oldName);
                var newClean = Sanitize(newName);
                if (string.IsNullOrWhiteSpace(oldClean) || string.IsNullOrWhiteSpace(newClean)) return false;
                if (string.Equals(newClean, "meta", StringComparison.OrdinalIgnoreCase)) return false;
                if (!StrategyExists(oldClean) || StrategyExists(newClean)) return false;
                try
                {
                    File.Move(PathFor(oldClean), PathFor(newClean));
                    if (oldClean.Equals(ActiveStrategyName, StringComparison.OrdinalIgnoreCase))
                    {
                        ActiveStrategyName = newClean;
                        WriteMeta(new Meta { ActiveStrategy = ActiveStrategyName });
                    }
                    _log($"Strategy renamed: {oldClean} → {newClean}");
                    return true;
                }
                catch (Exception ex)
                {
                    _log($"Rename strategy failed: {ex.Message}");
                    return false;
                }
            }
        }

        public bool DeleteStrategy(string name)
        {
            lock (_fileLock)
            {
                var clean = Sanitize(name);
                if (string.IsNullOrWhiteSpace(clean)) return false;
                if (clean.Equals(ActiveStrategyName, StringComparison.OrdinalIgnoreCase))
                {
                    _log($"Refusing to delete active strategy: {clean}");
                    return false;
                }
                var path = PathFor(clean);
                if (!File.Exists(path)) return false;
                try
                {
                    File.Delete(path);
                    _log($"Strategy deleted: {clean}");
                    return true;
                }
                catch (Exception ex)
                {
                    _log($"Delete strategy failed: {ex.Message}");
                    return false;
                }
            }
        }

        public object GetSummary(string name)
        {
            lock (_fileLock)
            {
                var clean = Sanitize(name);
                var path = PathFor(clean);
                if (!File.Exists(path))
                    return new { name = clean, exists = false };
                try
                {
                    var json = File.ReadAllText(path);
                    var cfg = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new();
                    string GetStr(string k) => cfg.TryGetValue(k, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "";
                    int GetInt(string k) => cfg.TryGetValue(k, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) ? n : 0;
                    var enabledMechs = new List<string>();
                    foreach (var (k, v) in cfg)
                    {
                        if (k.StartsWith("mechanics.", StringComparison.OrdinalIgnoreCase) && k.EndsWith(".mode", StringComparison.OrdinalIgnoreCase))
                        {
                            var mv = v.ValueKind == JsonValueKind.String ? v.GetString() : "";
                            if (!string.IsNullOrEmpty(mv) && !mv.Equals("Skip", StringComparison.OrdinalIgnoreCase))
                            {
                                var mech = k.Substring("mechanics.".Length);
                                mech = mech.Substring(0, mech.Length - ".mode".Length);
                                enabledMechs.Add($"{mech}:{mv}");
                            }
                        }
                        else if (k.Equals("mechanics.eldritchAltar.enabled", StringComparison.OrdinalIgnoreCase) && v.ValueKind == JsonValueKind.True)
                        {
                            enabledMechs.Add("eldritchAltar:On");
                        }
                    }

                    return new
                    {
                        name = clean,
                        exists = true,
                        description = GetStr("_description"),
                        savedAt = GetStr("_savedAt"),
                        mode = GetStr("activeMode"),
                        mapName = GetStr("farming.mapName"),
                        farmStrategy = GetStr("farming.farmStrategy"),
                        atlasTreePreset = GetInt("farming.atlasTreePreset"),
                        mechanics = enabledMechs,
                    };
                }
                catch
                {
                    return new { name = clean, exists = true };
                }
            }
        }

        // ================================================================
        // Internals
        // ================================================================

        private (bool ok, int applied, int skipped) ApplyStrategyFile(BotSettings settings, string path, string name)
        {
            try
            {
                var json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (cfg == null) return (false, 0, 0);

                int applied = 0, skipped = 0;
                bool hasAltarWeights = false;
                foreach (var (key, value) in cfg)
                {
                    if (key.StartsWith("_")) continue;

                    if (key == "ultimatumModOverrides")
                    {
                        try
                        {
                            var overrides = JsonSerializer.Deserialize<Dictionary<string, int>>(value.GetRawText());
                            if (overrides != null)
                            {
                                settings.Mechanics.Ultimatum.ModRanking.DangerOverrides = overrides;
                                applied++;
                            }
                        }
                        catch { skipped++; }
                        continue;
                    }

                    if (key == "eldritchAltarModWeights")
                    {
                        hasAltarWeights = true;
                        try
                        {
                            var weights = JsonSerializer.Deserialize<Dictionary<string, int>>(value.GetRawText());
                            if (weights != null)
                            {
                                settings.Mechanics.EldritchAltar.ModWeights = weights;
                                applied++;
                            }
                        }
                        catch { skipped++; }
                        continue;
                    }

                    if (!IsStrategyKey(key))
                    {
                        skipped++;
                        continue;
                    }

                    var (success, _) = SettingsApi.Apply(settings, key, value);
                    if (success) applied++; else skipped++;
                }

                if (!hasAltarWeights && settings.Mechanics?.EldritchAltar != null)
                {
                    settings.Mechanics.EldritchAltar.ModWeights = new Dictionary<string, int>();
                }

                _log($"Strategy applied: {name} ({applied} applied, {skipped} skipped)");
                return (true, applied, skipped);
            }
            catch (Exception ex)
            {
                _log($"Strategy load failed ({name}): {ex.Message}");
                return (false, 0, 0);
            }
        }

        private void WriteStrategyFile(BotSettings settings, string name, string? description)
        {
            var flat = SettingsApi.SerializeFlat(settings);
            var cfg = new Dictionary<string, object?>
            {
                ["_schemaVersion"] = CurrentSchemaVersion,
                ["_strategyName"] = name,
                ["_description"] = description ?? "",
                ["_savedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };

            foreach (var (key, entry) in flat)
            {
                if (entry.ReadOnly) continue;
                if (!IsStrategyKey(key)) continue;
                cfg[key] = entry.Value;
            }

            var overrides = settings.Mechanics?.Ultimatum?.ModRanking?.DangerOverrides;
            if (overrides != null && overrides.Count > 0)
                cfg["ultimatumModOverrides"] = overrides;

            var altarWeights = settings.Mechanics?.EldritchAltar?.ModWeights;
            if (altarWeights != null && altarWeights.Count > 0)
                cfg["eldritchAltarModWeights"] = altarWeights;

            WriteAllTextAtomic(PathFor(name), JsonSerializer.Serialize(cfg, WriteOpts));
        }

        private string PathFor(string name)
        {
            var clean = Sanitize(name);
            if (string.IsNullOrWhiteSpace(clean)) return "";
            return Path.Combine(_strategiesDir, clean + ".json");
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var invalid = Path.GetInvalidFileNameChars();
            return new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        }

        private Meta ReadMeta()
        {
            try
            {
                if (File.Exists(_metaPath))
                {
                    var parsed = JsonSerializer.Deserialize<Meta>(File.ReadAllText(_metaPath));
                    if (parsed != null) return parsed;
                }
            }
            catch { }
            return new Meta();
        }

        private void WriteMeta(Meta meta)
        {
            var json = JsonSerializer.Serialize(meta, WriteOpts);
            WriteAllTextAtomic(_metaPath, json);
        }

        private static void WriteAllTextAtomic(string path, string content)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, content);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        private class Meta
        {
            public string ActiveStrategy { get; set; } = "";
        }
    }
}
