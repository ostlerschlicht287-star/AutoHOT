using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using ExileCore.Shared.Nodes;

namespace AutoExile.WebServer
{
    /// <summary>
    /// Embedded HTTP server using HttpListener. Zero external dependencies.
    /// Serves a web dashboard, REST API, and WebSocket for live updates.
    /// </summary>
    public class BotWebServer : IDisposable
    {
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;
        private Task? _broadcastTask;
        private int _port;
        private readonly bool _networkAccess;
        private readonly Action<string> _log;

        // Thread-safe state bridge: bot thread writes, web thread reads
        private volatile BotStatusSnapshot _currentStatus = new();
        private readonly ConcurrentQueue<WebCommand> _commandQueue = new();

        // WebSocket clients
        private readonly List<WebSocket> _wsClients = new();
        private readonly object _wsLock = new();

        // Settings + data store — set by BotCore after construction
        public BotSettings? Settings { get; set; }
        public DataStore? DataStore { get; set; }
        public Systems.MapDatabase? MapDatabase { get; set; }
        public ProfileManager? ProfileManager { get; set; }
        public StrategyManager? StrategyManager { get; set; }
        public Systems.RuntimeTracker? Runtime { get; set; }
        public Systems.NinjaPriceService? NinjaPrice { get; set; }
        public Systems.LootTracker? LootTracker { get; set; }

        /// <summary>Delegate to scan nearby hostile monsters. Returns (RenderName, Rarity, GridDistance) tuples. Set by BotCore.</summary>
        public Func<List<(string Name, string Rarity, float Distance)>>? ScanNearbyMonsters { get; set; }

        /// <summary>Delegate to read current player buff names. Set by BotCore.</summary>
        public Func<List<string>>? GetPlayerBuffs { get; set; }

        /// <summary>Delegate to read live debug diagnostics (inventory, flasks, shortcuts, UI). Set by BotCore.</summary>
        public Func<object>? GetDebugState { get; set; }

        /// <summary>Delegate to execute settings/profile mutations safely on the main bot tick thread. Set by BotCore.</summary>
        public Func<Func<object>, Task<object>>? RunOnTick { get; set; }

        private async Task<(bool Ok, T Result)> ExecuteOnTickAsync<T>(HttpListenerResponse resp, Func<T> action)
        {
            var runner = RunOnTick;
            if (runner == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Bot tick loop unavailable" });
                return (false, default!);
            }

            try
            {
                var res = await runner(() => action()!);
                return (true, (T)res);
            }
            catch (TimeoutException)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Bot tick timeout" });
                return (false, default!);
            }
        }

        private static bool IsAllowedOrigin(string? origin, string? requestHost)
        {
            if (string.IsNullOrWhiteSpace(origin))
                return true; // Non-browser local client (e.g. curl) — Content-Type check still applies for POST

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                return false;

            var host = uri.Host;
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(requestHost) && host.Equals(requestHost, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsJsonContentType(string? contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType))
                return false;
            var trimmed = contentType.Trim();
            return trimmed.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("application/json;", StringComparison.OrdinalIgnoreCase);
        }

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private static readonly JsonSerializerOptions JsonOptsPretty = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        public BotWebServer(int port, bool networkAccess, Action<string> log)
        {
            _port = port;
            _networkAccess = networkAccess;
            _log = log;
        }

        public string Url => $"http://localhost:{_port}/";
        public bool IsRunning => _listener?.IsListening == true;

        public void Start()
        {
            if (IsRunning) return;

            // Try primary port, then fallback ports if in use
            var portsToTry = new[] { _port, _port + 1, _port + 2 };

            foreach (var port in portsToTry)
            {
                try
                {
                    _cts = new CancellationTokenSource();
                    _listener = new HttpListener();

                    // Always start with localhost only — works without admin/netsh
                    _listener.Prefixes.Add($"http://localhost:{port}/");
                    _listener.Prefixes.Add($"http://127.0.0.1:{port}/");

                    // Add network prefix BEFORE Start() if requested — adding after Start()
                    // can crash the listener on some Windows configurations
                    if (_networkAccess)
                    {
                        try
                        {
                            _listener.Prefixes.Add($"http://+:{port}/");
                        }
                        catch (Exception ex)
                        {
                            _log($"Network access prefix failed (need admin or netsh urlacl): {ex.Message}");
                        }
                    }

                    _listener.Start();
                    _port = port; // update in case we fell back to an alternate port
                    _log($"Web server started at http://localhost:{port}/");

                    _listenTask = Task.Run(() => ListenLoop(_cts.Token));
                    _broadcastTask = Task.Run(() => BroadcastLoop(_cts.Token));
                    LastError = null;
                    return;
                }
                catch (HttpListenerException hlex)
                {
                    _log($"Web server failed on port {port}: {hlex.Message} (ErrorCode={hlex.ErrorCode})");
                    _listener?.Close();
                    _listener = null;
                    _cts?.Dispose();
                    _cts = null;

                    // If network access caused the failure, retry localhost-only
                    if (_networkAccess && hlex.ErrorCode == 5) // Access denied
                    {
                        _log("Retrying without network access...");
                        try
                        {
                            _cts = new CancellationTokenSource();
                            _listener = new HttpListener();
                            _listener.Prefixes.Add($"http://localhost:{port}/");
                            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                            _listener.Start();
                            _port = port;
                            _log($"Web server started at http://localhost:{port}/ (localhost only)");
                            _listenTask = Task.Run(() => ListenLoop(_cts.Token));
                            _broadcastTask = Task.Run(() => BroadcastLoop(_cts.Token));
                            LastError = null;
                            return;
                        }
                        catch
                        {
                            _listener?.Close();
                            _listener = null;
                            _cts?.Dispose();
                            _cts = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log($"Web server failed on port {port}: {ex.GetType().Name}: {ex.Message}");
                    _listener?.Close();
                    _listener = null;
                    _cts?.Dispose();
                    _cts = null;
                }
            }

            LastError = $"All ports failed ({string.Join(", ", portsToTry)})";
            _log($"Web server: {LastError}. Check if another process uses these ports.");
        }

        /// <summary>Last startup error message, if any. Displayed in ImGui when server isn't running.</summary>
        public string? LastError { get; private set; }

        public void Stop()
        {
            _cts?.Cancel();

            // Close all WebSocket connections
            lock (_wsLock)
            {
                foreach (var ws in _wsClients)
                {
                    try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server stopping", CancellationToken.None).Wait(1000); }
                    catch { }
                    try { ws.Dispose(); } catch { }
                }
                _wsClients.Clear();
            }

            _listener?.Stop();
            _listener?.Close();
            _listener = null;
            _log("Web server stopped");
        }

        public void Dispose() => Stop();

        public void UpdateStatus(BotStatusSnapshot status) => _currentStatus = status;

        public bool TryDequeueCommand(out WebCommand command) =>
            _commandQueue.TryDequeue(out command!);

        // ====================================================================
        // Listener loop
        // ====================================================================

        private async Task ListenLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener?.IsListening == true)
            {
                try
                {
                    var getCtxTask = _listener.GetContextAsync();
                    _ = getCtxTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    var ctx = await getCtxTask.WaitAsync(ct);
                    _ = Task.Run(() => HandleRequest(ctx, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch (HttpListenerException hlex)
                {
                    _log($"Web server listener stopped: {hlex.Message} (ErrorCode={hlex.ErrorCode})");
                    LastError = $"Listener crashed: {hlex.Message}";
                    break;
                }
                catch (Exception ex)
                {
                    _log($"Web server error: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private async Task HandleRequest(HttpListenerContext ctx, CancellationToken ct)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            var path = req.Url?.AbsolutePath ?? "/";
            var method = req.HttpMethod;

            try
            {
                // WebSocket upgrade — reject cross-site origins
                if (req.IsWebSocketRequest && path == "/api/ws")
                {
                    if (!IsAllowedOrigin(req.Headers["Origin"], req.Url?.Host))
                    {
                        resp.StatusCode = 403;
                        await WriteString(resp, "Forbidden origin");
                        return;
                    }
                    await HandleWebSocket(ctx, ct);
                    return;
                }

                // Security: no wildcard CORS. Reject cross-origin non-GET requests and non-JSON POSTs.
                if (method != "GET" && method != "HEAD")
                {
                    if (!IsAllowedOrigin(req.Headers["Origin"], req.Url?.Host))
                    {
                        resp.StatusCode = 403;
                        await ServeJson(resp, new { error = "Доступ запрещён: чужой источник запроса (Origin)" });
                        return;
                    }

                    if (method == "OPTIONS")
                    {
                        resp.StatusCode = 204;
                        resp.Close();
                        return;
                    }

                    if (method == "POST" && !IsJsonContentType(req.ContentType))
                    {
                        resp.StatusCode = 415;
                        await ServeJson(resp, new { error = "Требуется заголовок Content-Type: application/json" });
                        return;
                    }
                }

                // Route dispatch
                switch (path)
                {
                    case "/" or "/index.html":
                        await ServeEmbeddedFile(resp, "index.html", "text/html");
                        break;

                    // Status
                    case "/api/status" when method == "GET":
                        await ServeJson(resp, _currentStatus);
                        break;

                    // Dashboard summary (session + 24h / 7d / 30d + session loot breakdown)
                    case "/api/stats/summary" when method == "GET":
                        await HandleStatsSummary(resp);
                        break;

                    // Control
                    case "/api/control" when method == "POST":
                        await HandleControl(req, resp);
                        break;

                    // Settings
                    case "/api/settings" when method == "GET":
                        await HandleGetSettings(resp);
                        break;
                    case "/api/settings/groups" when method == "GET":
                        await HandleGetSettingsGroups(resp);
                        break;
                    case "/api/settings" when method == "POST":
                        await HandleSetSettings(req, resp);
                        break;

                    // History
                    case "/api/history/loot" when method == "GET":
                        await HandleHistoryLoot(req, resp);
                        break;
                    case "/api/history/runs" when method == "GET":
                        await HandleHistoryRuns(req, resp);
                        break;
                    case "/api/history/events" when method == "GET":
                        await HandleHistoryEvents(req, resp);
                        break;
                    case "/api/maps" when method == "GET":
                        await HandleGetMaps(resp);
                        break;
                    case "/api/ultimatum-mods" when method == "GET":
                        await HandleGetUltimatumMods(resp);
                        break;
                    case "/api/ultimatum-mods" when method == "POST":
                        await HandleSetUltimatumMod(req, resp);
                        break;
                    case "/api/ninja/uniques" when method == "GET":
                        await HandleSearchUniques(req, resp);
                        break;
                    case "/api/altar-mods" when method == "GET":
                        await HandleGetAltarMods(resp);
                        break;
                    case "/api/altar-mods" when method == "POST":
                        await HandleSetAltarMod(req, resp);
                        break;
                    case "/api/loot/reset" when method == "POST":
                    {
                        var (ok, _) = await ExecuteOnTickAsync(resp, () =>
                        {
                            LootTracker?.ResetSession();
                            return true;
                        });
                        if (ok) await ServeJson(resp, new { ok = true });
                        break;
                    }
                    case "/api/nearby-monsters" when method == "GET":
                        await HandleNearbyMonsters(resp);
                        break;
                    case "/api/player-buffs" when method == "GET":
                        await HandlePlayerBuffs(resp);
                        break;
                    case "/api/debug/state" when method == "GET":
                        try
                        {
                            var dbg = GetDebugState?.Invoke();
                            await ServeJson(resp, dbg ?? new { error = "Debug state unavailable" }, pretty: true);
                        }
                        catch (Exception ex)
                        {
                            resp.StatusCode = 500;
                            await ServeJson(resp, new { error = ex.Message });
                        }
                        break;

                    // Profiles — source of truth for bot behavior
                    case "/api/profiles" when method == "GET":
                        await ServeJson(resp, new
                        {
                            active = ProfileManager?.ActiveProfileName ?? "",
                            profiles = ProfileManager?.ListProfiles() ?? new List<string>(),
                            schemaVersion = ProfileManager.CurrentSchemaVersion,
                        });
                        break;
                    case "/api/profiles/switch" when method == "POST":
                        await HandleProfileSwitch(req, resp);
                        break;
                    case "/api/profiles/create" when method == "POST":
                        await HandleProfileCreate(req, resp);
                        break;
                    case "/api/profiles/rename" when method == "POST":
                        await HandleProfileRename(req, resp);
                        break;
                    case "/api/profiles/delete" when method == "POST":
                        await HandleProfileDelete(req, resp);
                        break;
                    case "/api/profiles/export" when method == "GET":
                        await HandleProfileExport(req, resp);
                        break;
                    case "/api/profiles/import" when method == "POST":
                        await HandleProfileImport(req, resp);
                        break;

                    // Strategy Presets — farming/mechanics presets separate from character profiles
                    case "/api/strategies" when method == "GET":
                        var stratNames = StrategyManager?.ListStrategies() ?? new List<string>();
                        await ServeJson(resp, new
                        {
                            active = StrategyManager?.ActiveStrategyName ?? "",
                            strategies = stratNames,
                            summaries = stratNames.Select(n => StrategyManager!.GetSummary(n)).ToList(),
                        });
                        break;
                    case "/api/strategies/switch" when method == "POST":
                        await HandleStrategySwitch(req, resp);
                        break;
                    case "/api/strategies/save" when method == "POST":
                        await HandleStrategySave(req, resp);
                        break;
                    case "/api/strategies/rename" when method == "POST":
                        await HandleStrategyRename(req, resp);
                        break;
                    case "/api/strategies/delete" when method == "POST":
                        await HandleStrategyDelete(req, resp);
                        break;

                    case "/api/capture-position" when method == "POST":
                        await HandleCapturePosition(req, resp);
                        break;

                    case "/api/action/discord-test" when method == "POST":
                        await HandleDiscordTest(resp);
                        break;

                    case "/api/runtime/reset" when method == "POST":
                        await HandleRuntimeReset(resp);
                        break;

                    default:
                        resp.StatusCode = 404;
                        await WriteString(resp, "Not found");
                        break;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    resp.StatusCode = 500;
                    await WriteString(resp, $"Error: {ex.Message}");
                }
                catch { }
            }
            finally
            {
                try { resp.Close(); } catch { }
            }
        }

        // ====================================================================
        // Strategy Presets — farming/mechanics presets separate from Profiles
        // ====================================================================

        private async Task HandleStrategySwitch(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(name) || Settings == null || StrategyManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid strategy name" });
                return;
            }
            var (dispatched, result) = await ExecuteOnTickAsync(resp, () =>
            {
                var (ok, applied, skipped) = StrategyManager.SwitchStrategy(Settings, name);
                if (ok) ProfileManager?.SaveActive(Settings);
                return (ok, applied, skipped, active: StrategyManager.ActiveStrategyName);
            });
            if (!dispatched) return;
            if (!result.ok) { resp.StatusCode = 404; await ServeJson(resp, new { error = "Strategy not found" }); return; }
            await ServeJson(resp, new { ok = true, active = result.active, applied = result.applied, skipped = result.skipped });
        }

        private async Task HandleStrategySave(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            var description = data.TryGetProperty("description", out var dEl) ? dEl.GetString() : null;
            var setActive = !data.TryGetProperty("setActive", out var saEl) || saEl.GetBoolean();
            if (string.IsNullOrWhiteSpace(name) || Settings == null || StrategyManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid strategy name" });
                return;
            }
            var (dispatched, ok) = await ExecuteOnTickAsync(resp, () =>
                StrategyManager.SaveStrategy(Settings, name, setActive, description));
            if (!dispatched) return;
            if (!ok) { resp.StatusCode = 400; await ServeJson(resp, new { error = "Failed to save strategy" }); return; }
            await ServeJson(resp, new { ok = true, active = StrategyManager.ActiveStrategyName });
        }

        private async Task HandleStrategyRename(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var oldName = data.TryGetProperty("oldName", out var oEl) ? (oEl.GetString() ?? "") : "";
            var newName = data.TryGetProperty("newName", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) || StrategyManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid names" });
                return;
            }
            var (dispatched, ok) = await ExecuteOnTickAsync(resp, () =>
                StrategyManager.RenameStrategy(oldName, newName));
            if (!dispatched) return;
            if (!ok) { resp.StatusCode = 400; await ServeJson(resp, new { error = "Rename failed" }); return; }
            await ServeJson(resp, new { ok = true, active = StrategyManager.ActiveStrategyName });
        }

        private async Task HandleStrategyDelete(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(name) || StrategyManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid name" });
                return;
            }
            var (dispatched, ok) = await ExecuteOnTickAsync(resp, () =>
                StrategyManager.DeleteStrategy(name));
            if (!dispatched) return;
            if (!ok) { resp.StatusCode = 400; await ServeJson(resp, new { error = "Cannot delete active or missing strategy" }); return; }
            await ServeJson(resp, new { ok = true, active = StrategyManager.ActiveStrategyName });
        }

        // ====================================================================
        // Profiles — the active profile is the sole source of truth for bot
        // behavior. Every /api/settings edit auto-saves to the active profile.
        // ====================================================================

        private async Task HandleProfileSwitch(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.GetProperty("name").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(name) || Settings == null || ProfileManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid name" });
                return;
            }
            var (dispatched, result) = await ExecuteOnTickAsync(resp, () =>
            {
                var switched = ProfileManager.SwitchProfile(Settings, name);
                return (switched, ProfileManager.ActiveProfileName);
            });
            if (!dispatched) return;
            if (!result.switched) { resp.StatusCode = 404; await ServeJson(resp, new { error = "Profile not found" }); return; }
            await ServeJson(resp, new { ok = true, active = result.ActiveProfileName });
        }

        private async Task HandleProfileCreate(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.GetProperty("name").GetString() ?? "";
            var switchTo = data.TryGetProperty("switchTo", out var s) && s.GetBoolean();
            if (string.IsNullOrWhiteSpace(name) || Settings == null || ProfileManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid name" });
                return;
            }
            var (dispatched, result) = await ExecuteOnTickAsync(resp, () =>
            {
                var created = ProfileManager.CreateProfile(Settings, name, switchTo);
                return (created, ProfileManager.ActiveProfileName);
            });
            if (!dispatched) return;
            if (!result.created) { resp.StatusCode = 409; await ServeJson(resp, new { error = "Profile already exists or invalid name" }); return; }
            await ServeJson(resp, new { ok = true, active = result.ActiveProfileName });
        }

        private async Task HandleProfileRename(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var oldName = data.GetProperty("from").GetString() ?? "";
            var newName = data.GetProperty("to").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) || ProfileManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid names" });
                return;
            }
            var ok = ProfileManager.RenameProfile(oldName, newName);
            if (!ok) { resp.StatusCode = 409; await ServeJson(resp, new { error = "Rename failed" }); return; }
            await ServeJson(resp, new { ok = true, active = ProfileManager.ActiveProfileName });
        }

        private async Task HandleProfileDelete(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.GetProperty("name").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(name) || ProfileManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid name" });
                return;
            }
            var ok = ProfileManager.DeleteProfile(name);
            if (!ok) { resp.StatusCode = 409; await ServeJson(resp, new { error = "Cannot delete (active profile or not found)" }); return; }
            await ServeJson(resp, new { ok = true });
        }

        private async Task HandleProfileExport(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var name = req.QueryString["name"] ?? "";
            if (string.IsNullOrWhiteSpace(name) || ProfileManager == null)
            {
                resp.StatusCode = 400;
                await WriteString(resp, "Invalid name");
                return;
            }
            var json = ProfileManager.ExportProfile(name);
            if (json == null) { resp.StatusCode = 404; await WriteString(resp, "Not found"); return; }
            resp.ContentType = "application/json";
            resp.AddHeader("Content-Disposition", $"attachment; filename=\"{name}.json\"");
            await WriteString(resp, json);
        }

        private async Task HandleProfileImport(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            var name = data.GetProperty("name").GetString() ?? "";
            var json = data.GetProperty("json").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(json) || ProfileManager == null)
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Invalid data" });
                return;
            }
            var ok = ProfileManager.ImportProfile(name, json);
            if (!ok) { resp.StatusCode = 400; await ServeJson(resp, new { error = "Invalid JSON" }); return; }
            await ServeJson(resp, new { ok = true });
        }

        // ====================================================================
        // WebSocket
        // ====================================================================

        private async Task HandleWebSocket(HttpListenerContext ctx, CancellationToken ct)
        {
            WebSocket? ws = null;
            try
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                ws = wsCtx.WebSocket;

                lock (_wsLock) { _wsClients.Add(ws); }

                // Keep connection alive — read loop (we don't expect client messages)
                var buffer = new byte[256];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    try
                    {
                        await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    }
                    catch { break; }
                }
            }
            catch { }
            finally
            {
                if (ws != null)
                {
                    lock (_wsLock) { _wsClients.Remove(ws); }
                    try { ws.Dispose(); } catch { }
                }
            }
        }

        private async Task BroadcastLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, ct);

                    List<WebSocket> clients;
                    lock (_wsLock) { clients = _wsClients.ToList(); }

                    if (clients.Count == 0) continue;

                    var json = JsonSerializer.SerializeToUtf8Bytes(_currentStatus, JsonOpts);
                    var segment = new ArraySegment<byte>(json);

                    foreach (var ws in clients)
                    {
                        try
                        {
                            if (ws.State == WebSocketState.Open)
                                await ws.SendAsync(segment, WebSocketMessageType.Text, true, ct);
                            else
                                lock (_wsLock) { _wsClients.Remove(ws); }
                        }
                        catch
                        {
                            lock (_wsLock) { _wsClients.Remove(ws); }
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _log($"WebSocket broadcast error: {ex.Message}");
                }
            }
        }

        // ====================================================================
        // API handlers
        // ====================================================================

        private async Task HandleControl(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            var cmd = JsonSerializer.Deserialize<WebCommand>(body, JsonOpts);
            if (cmd == null || string.IsNullOrEmpty(cmd.Action))
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Missing 'action' field" });
                return;
            }

            _commandQueue.Enqueue(cmd);
            await ServeJson(resp, new { ok = true, action = cmd.Action });
        }

        private async Task HandleGetSettings(HttpListenerResponse resp)
        {
            if (Settings == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Settings not available" });
                return;
            }

            var (dispatched, flat) = await ExecuteOnTickAsync(resp, () => SettingsApi.SerializeFlat(Settings));
            if (!dispatched) return;
            await ServeJson(resp, flat, pretty: true);
        }

        private async Task HandleGetSettingsGroups(HttpListenerResponse resp)
        {
            if (Settings == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Настройки временно недоступны" });
                return;
            }

            var (dispatched, groups) = await ExecuteOnTickAsync(resp, () => SettingsApi.Serialize(Settings));
            if (!dispatched) return;
            await ServeJson(resp, groups!, pretty: true);
        }

        private async Task HandleSetSettings(HttpListenerRequest req, HttpListenerResponse resp)
        {
            if (Settings == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Настройки временно недоступны" });
                return;
            }

            var body = await ReadBody(req);
            string key;
            JsonElement clonedValue;
            using (var doc = JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("key", out var keyEl) || !root.TryGetProperty("value", out var valueEl))
                {
                    resp.StatusCode = 400;
                    await ServeJson(resp, new { error = "Отсутствуют поля 'key' и/или 'value'" });
                    return;
                }
                key = keyEl.GetString()!;
                clonedValue = valueEl.Clone();
            }

            var (dispatched, result) = await ExecuteOnTickAsync(resp, () =>
            {
                var applyResult = SettingsApi.Apply(Settings, key, clonedValue);
                if (applyResult.Success)
                    ProfileManager?.SaveActive(Settings);
                return applyResult;
            });
            if (!dispatched) return;

            if (result.Success)
            {
                await ServeJson(resp, new { ok = true });
            }
            else
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = result.Error });
            }
        }

        private async Task HandleStatsSummary(HttpListenerResponse resp)
        {
            var cpd = _currentStatus?.ChaosPerDivine ?? 0f;
            if (cpd <= 0) cpd = (float)(LootTracker?.PriceService?.ChaosPerDivine ?? 200.0);
            if (cpd <= 0) cpd = 200f;

            var periods = DataStore?.GetPeriodStats(cpd) ?? new PeriodStatsBundle();
            var tracker = LootTracker;
            var sessionChaos = tracker?.TotalChaosValue ?? 0;
            var sessionExpenseChaos = tracker?.TotalExpenseChaos ?? 0;
            var sessionNetChaos = sessionChaos - sessionExpenseChaos;
            var sessionMapBuyChaos = tracker?.TotalMapBuyChaos ?? 0;
            var sessionDiv = sessionChaos / cpd;
            var sessionExpenseDiv = sessionExpenseChaos / cpd;
            var sessionNetDiv = sessionNetChaos / cpd;
            var sessionDurSec = (int)(tracker?.SessionDuration.TotalSeconds ?? 0);
            var hours = sessionDurSec > 5 ? (sessionDurSec / 3600.0) : 0;
            var divPerHour = hours > 0 ? (sessionDiv / hours) : 0;
            var netDivPerHour = hours > 0 ? (sessionNetDiv / hours) : 0;
            var divLast30m = (tracker?.ChaosLast30Minutes ?? 0) / cpd;
            var netDivLast30m = (tracker?.NetChaosLast30Minutes ?? 0) / cpd;

            await ServeJson(resp, new
            {
                chaosPerDivine = Math.Round(cpd, 1),
                session = new
                {
                    number = tracker?.SessionNumber ?? 1,
                    running = _currentStatus?.Running ?? false,
                    inGame = _currentStatus?.InGame ?? false,
                    mode = _currentStatus?.Mode ?? "Idle",
                    area = _currentStatus?.Area ?? "",
                    phase = _currentStatus?.Phase ?? "",
                    status = _currentStatus?.Status ?? "",
                    durationSeconds = sessionDurSec,
                    mapsCompleted = tracker?.MapsCompleted ?? 0,
                    mapsFailed = tracker?.MapsFailed ?? 0,
                    mapsPerHour = Math.Round(tracker?.MapsPerHour ?? 0, 1),
                    avgMapSeconds = Math.Round(tracker?.AverageMapSeconds ?? 0, 0),
                    deaths = tracker?.SessionDeaths ?? 0,
                    totalChaos = Math.Round(sessionChaos, 1),
                    totalDivines = Math.Round(sessionDiv, 2),
                    grossDivines = Math.Round(sessionDiv, 2),
                    expenseChaos = Math.Round(sessionExpenseChaos, 1),
                    expenseDivines = Math.Round(sessionExpenseDiv, 2),
                    netChaos = Math.Round(sessionNetChaos, 1),
                    netDivines = Math.Round(sessionNetDiv, 2),
                    mapBuyChaos = Math.Round(sessionMapBuyChaos, 1),
                    mapBuyDivines = Math.Round(sessionMapBuyChaos / cpd, 2),
                    chaosPerHour = Math.Round(tracker?.ChaosPerHour ?? 0, 0),
                    netChaosPerHour = Math.Round(tracker?.NetChaosPerHour ?? 0, 0),
                    divinesPerHour = Math.Round(divPerHour, 2),
                    grossDivinesPerHour = Math.Round(divPerHour, 2),
                    netDivinesPerHour = Math.Round(netDivPerHour, 2),
                    divinesLast30m = Math.Round(divLast30m, 2),
                    netDivinesLast30m = Math.Round(netDivLast30m, 2),
                    itemsLooted = tracker?.TotalItemsLooted ?? 0,
                    loot = tracker?.GetSessionLootSummary(cpd) ?? new List<Systems.SessionLootEntry>(),
                    expenses = tracker?.GetSessionExpenseSummary(cpd) ?? new List<Systems.SessionLootEntry>(),
                },
                periods = new
                {
                    day = periods.Last24h,
                    week = periods.Last7d,
                    month = periods.Last30d,
                },
            });
        }

        private async Task HandleHistoryLoot(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var limit = GetQueryInt(req, "limit", 100);
            var data = DataStore?.GetRecentLoot(limit) ?? new();
            await ServeJson(resp, data, pretty: true);
        }

        private async Task HandleHistoryRuns(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var limit = GetQueryInt(req, "limit", 50);
            var data = DataStore?.GetRecentRuns(limit) ?? new();
            await ServeJson(resp, data, pretty: true);
        }

        private async Task HandleHistoryEvents(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var limit = GetQueryInt(req, "limit", 100);
            var data = DataStore?.GetRecentEvents(limit) ?? new();
            await ServeJson(resp, data, pretty: true);
        }

        private async Task HandleGetUltimatumMods(HttpListenerResponse resp)
        {
            if (Settings == null) { resp.StatusCode = 503; await ServeJson(resp, new { error = "not ready" }); return; }

            var (dispatched, result) = await ExecuteOnTickAsync(resp, () =>
            {
                var overrides = Settings.Mechanics.Ultimatum.ModRanking.DangerOverrides;

                // Build mod list from game files (authoritative), falling back to defaults + overrides
                var modEntries = new Dictionary<string, string>(); // id → display name
                try
                {
                    var fileMods = ExileCore.PoEMemory.RemoteMemoryObject.pTheGame?.Files?.UltimatumModifiers?.EntriesList;
                    if (fileMods != null)
                    {
                        foreach (var m in fileMods)
                        {
                            if (string.IsNullOrEmpty(m.Id)) continue;
                            // Skip internal mods: wave scaling, spawners, empty names with no defaults
                            if (m.Id.StartsWith("UltimatumWave")) continue;
                            if (m.Id == "EnableFaridunModifiers") continue;
                            if (string.IsNullOrWhiteSpace(m.Name) && m.Id.EndsWith("Spawner")) continue;
                            var display = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name;
                            modEntries[m.Id] = display;
                        }
                    }
                }
                catch { }

                // Fallback if game files unavailable: use defaults + overrides
                if (modEntries.Count == 0)
                {
                    foreach (var k in Mechanics.UltimatumModDanger.Defaults.Keys)
                        modEntries[k] = k;
                    foreach (var k in overrides.Keys)
                        if (!modEntries.ContainsKey(k)) modEntries[k] = k;
                }

                return modEntries.OrderBy(kv => kv.Value).Select(kv =>
                {
                    var id = kv.Key;
                    var defaultDanger = Mechanics.UltimatumModDanger.Defaults.TryGetValue(id, out var d) ? d : Mechanics.UltimatumModDanger.DefaultDanger;
                    var currentDanger = Mechanics.UltimatumModDanger.GetDanger(id, overrides);
                    var isOverridden = overrides.ContainsKey(id);

                    return new
                    {
                        id,
                        name = kv.Value,
                        defaultDanger,
                        currentDanger,
                        isOverridden,
                    };
                }).ToList();
            });
            if (!dispatched) return;

            await ServeJson(resp, result, pretty: true);
        }

        private async Task HandleSetUltimatumMod(HttpListenerRequest req, HttpListenerResponse resp)
        {
            if (Settings == null) { resp.StatusCode = 503; await ServeJson(resp, new { error = "not ready" }); return; }

            var body = await ReadBody(req);
            string modId;
            int danger;
            using (var doc = System.Text.Json.JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var idEl) || !root.TryGetProperty("danger", out var dangerEl))
                {
                    resp.StatusCode = 400;
                    await ServeJson(resp, new { error = "requires 'id' and 'danger'" });
                    return;
                }
                modId = idEl.GetString() ?? "";
                danger = dangerEl.GetInt32();
            }

            var (dispatched, _) = await ExecuteOnTickAsync(resp, () =>
            {
                var overrides = Settings.Mechanics.Ultimatum.ModRanking.DangerOverrides;

                // If setting back to default, remove the override
                if (Mechanics.UltimatumModDanger.Defaults.TryGetValue(modId, out var def) && danger == def)
                    overrides.Remove(modId);
                else
                    overrides[modId] = danger;

                // Persist
                ProfileManager?.SaveActive(Settings);
                return true;
            });
            if (!dispatched) return;

            await ServeJson(resp, new { ok = true, id = modId, danger });
        }

        private async Task HandleGetAltarMods(HttpListenerResponse resp)
        {
            if (Settings == null) { resp.StatusCode = 503; await ServeJson(resp, new { error = "not ready" }); return; }

            var (dispatched, result) = await ExecuteOnTickAsync(resp, () =>
            {
                var userWeights = Settings.Mechanics.EldritchAltar.ModWeights;
                var allMods = Mechanics.EldritchAltarHandler.AllKnownMods;

                return allMods
                    .OrderByDescending(kv => kv.Value.Weight) // positive first, then negative
                    .Select(kv =>
                    {
                        var key = kv.Key;
                        var defaultWeight = kv.Value.Weight;
                        var currentWeight = userWeights.TryGetValue(key, out var uw) ? uw : defaultWeight;
                        return new
                        {
                            id = key,
                            name = kv.Value.Display,
                            defaultWeight,
                            currentWeight,
                            isOverridden = userWeights.ContainsKey(key),
                        };
                    }).ToList();
            });
            if (!dispatched) return;

            await ServeJson(resp, result, pretty: true);
        }

        private async Task HandleSetAltarMod(HttpListenerRequest req, HttpListenerResponse resp)
        {
            if (Settings == null) { resp.StatusCode = 503; await ServeJson(resp, new { error = "not ready" }); return; }

            var body = await ReadBody(req);
            string modId;
            int weight;
            using (var doc = System.Text.Json.JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var idEl) || !root.TryGetProperty("weight", out var weightEl))
                {
                    resp.StatusCode = 400;
                    await ServeJson(resp, new { error = "requires 'id' and 'weight'" });
                    return;
                }
                modId = idEl.GetString() ?? "";
                weight = weightEl.GetInt32();
            }

            var (dispatched, _) = await ExecuteOnTickAsync(resp, () =>
            {
                var userWeights = Settings.Mechanics.EldritchAltar.ModWeights;

                // If setting back to default, remove the override
                if (Mechanics.EldritchAltarHandler.AllKnownMods.TryGetValue(modId, out var known) && weight == known.Weight)
                    userWeights.Remove(modId);
                else
                    userWeights[modId] = weight;

                ProfileManager?.SaveActive(Settings);
                return true;
            });
            if (!dispatched) return;

            await ServeJson(resp, new { ok = true, id = modId, weight });
        }

        private async Task HandleSearchUniques(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var ninja = NinjaPrice;
            if (ninja == null || !ninja.IsLoaded)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Price data not loaded" });
                return;
            }

            var query = req.QueryString["q"] ?? "";
            if (query.Length < 2)
            {
                await ServeJson(resp, Array.Empty<object>());
                return;
            }

            var results = ninja.SearchUniques(query, 30);
            var response = results.Select(r => new { name = r.Name, chaos = r.ChaosValue, category = r.Category }).ToList();
            await ServeJson(resp, response);
        }

        private async Task HandleGetMaps(HttpListenerResponse resp)
        {
            var db = MapDatabase;
            var supported = db?.SupportedMaps.ToList() ?? new();
            var result = supported.Select(name => new
            {
                name,
                bossTiles = db?.GetBossTiles(name),
                lastScanned = db?.GetEntry(name)?.LastScanned,
            }).ToList();
            await ServeJson(resp, result, pretty: true);
        }

        private async Task HandleNearbyMonsters(HttpListenerResponse resp)
        {
            var scanner = ScanNearbyMonsters;
            if (scanner == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Not available (bot not running)" });
                return;
            }

            try
            {
                var monsters = scanner();
                // Deduplicate by name, keeping the closest distance and highest rarity
                var grouped = monsters
                    .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new
                    {
                        name = g.Key,
                        rarity = g.OrderByDescending(m => m.Rarity switch
                        {
                            "Unique" => 3, "Rare" => 2, "Magic" => 1, _ => 0
                        }).First().Rarity,
                        distance = g.Min(m => m.Distance),
                        count = g.Count()
                    })
                    .OrderBy(m => m.distance)
                    .Take(50)
                    .ToList();

                await ServeJson(resp, grouped);
            }
            catch (Exception ex)
            {
                resp.StatusCode = 500;
                await ServeJson(resp, new { error = ex.Message });
            }
        }

        private async Task HandlePlayerBuffs(HttpListenerResponse resp)
        {
            var getter = GetPlayerBuffs;
            if (getter == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Not available (bot not running)" });
                return;
            }

            try
            {
                var buffs = getter();
                await ServeJson(resp, buffs.OrderBy(b => b).ToList());
            }
            catch (Exception ex)
            {
                resp.StatusCode = 500;
                await ServeJson(resp, new { error = ex.Message });
            }
        }

        private async Task HandleCapturePosition(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var body = await ReadBody(req);
            string settingKey;
            using (var doc = JsonDocument.Parse(body))
            {
                settingKey = doc.RootElement.GetProperty("setting").GetString() ?? "";
            }

            if (Settings == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Settings not available" });
                return;
            }

            var status = _currentStatus;
            if (!status.InGame || (status.PlayerGridX == 0 && status.PlayerGridY == 0))
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Not in game or position unavailable" });
                return;
            }

            var posStr = $"{status.PlayerGridX:F0},{status.PlayerGridY:F0}";

            var (dispatched, found) = await ExecuteOnTickAsync(resp, () =>
            {
                // Find the TextNode by setting key path and set its value
                var node = SettingsApi.FindNode(Settings, settingKey);
                if (node is TextNode textNode)
                {
                    textNode.Value = posStr;
                    ProfileManager?.SaveActive(Settings);
                    return true;
                }
                return false;
            });
            if (!dispatched) return;

            if (found)
            {
                await ServeJson(resp, new { ok = true, position = posStr });
            }
            else
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = $"Setting '{settingKey}' not found or not a TextNode" });
            }
        }

        private async Task HandleRuntimeReset(HttpListenerResponse resp)
        {
            if (Runtime == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Runtime tracker not available" });
                return;
            }
            var (dispatched, _) = await ExecuteOnTickAsync(resp, () =>
            {
                Runtime.Reset();
                return true;
            });
            if (!dispatched) return;
            await ServeJson(resp, new { ok = true });
        }

        private async Task HandleDiscordTest(HttpListenerResponse resp)
        {
            if (Settings == null)
            {
                resp.StatusCode = 503;
                await ServeJson(resp, new { error = "Settings not available" });
                return;
            }

            var url = Settings.Notifications.DiscordWebhookUrl.Value;
            if (string.IsNullOrWhiteSpace(url))
            {
                resp.StatusCode = 400;
                await ServeJson(resp, new { error = "Webhook URL is empty" });
                return;
            }

            try
            {
                await AutoExile.Systems.DiscordNotifier.SendTestAsync(url);
                await ServeJson(resp, new { ok = true });
            }
            catch (Exception ex)
            {
                resp.StatusCode = 502;
                await ServeJson(resp, new { error = ex.Message });
            }
        }

        // ====================================================================
        // Helpers
        // ====================================================================

        private static async Task<string> ReadBody(HttpListenerRequest req)
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            return await reader.ReadToEndAsync();
        }

        private static int GetQueryInt(HttpListenerRequest req, string key, int defaultValue)
        {
            var val = req.QueryString[key];
            return int.TryParse(val, out var result) ? result : defaultValue;
        }

        private static async Task ServeJson(HttpListenerResponse resp, object data, bool pretty = false)
        {
            resp.ContentType = "application/json; charset=utf-8";
            var json = JsonSerializer.Serialize(data, pretty ? JsonOptsPretty : JsonOpts);
            await WriteString(resp, json);
        }

        private static async Task ServeEmbeddedFile(HttpListenerResponse resp, string fileName, string contentType)
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream($"webui.{fileName}");
            if (stream == null)
            {
                resp.StatusCode = 404;
                await WriteString(resp, $"Embedded resource '{fileName}' not found");
                return;
            }

            resp.ContentType = $"{contentType}; charset=utf-8";
            await stream.CopyToAsync(resp.OutputStream);
        }

        private static async Task WriteString(HttpListenerResponse resp, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes);
        }
    }

    // ====================================================================
    // DTOs
    // ====================================================================

    public class BotStatusSnapshot
    {
        public bool Running { get; init; }
        public bool InGame { get; init; }
        public string Mode { get; init; } = "Idle";
        public string Phase { get; init; } = "";
        public string Decision { get; init; } = "";
        public string Status { get; init; } = "";
        public string Area { get; init; } = "";

        public float HpPercent { get; init; }
        public float EsPercent { get; init; }
        public float ManaPercent { get; init; }

        public bool InCombat { get; init; }
        public int NearbyMonsters { get; init; }
        public string? CombatTarget { get; init; }
        public bool IsChanneling { get; init; }
        public string LastCombatAction { get; init; } = "";
        public string LastSkillAction { get; init; } = "";

        public bool IsNavigating { get; init; }
        public int WaypointIndex { get; init; }
        public int WaypointTotal { get; init; }

        public float ExplorationCoverage { get; init; }
        public int ExplorationRegions { get; init; }

        public int LootCandidates { get; init; }
        public float SessionChaos { get; init; }
        public float ChaosPerHour { get; init; }
        public float ChaosPerDivine { get; init; }
        public int ItemsLooted { get; init; }
        public int MapsCompleted { get; init; }
        public string SessionDuration { get; init; } = "";

        // Active runtime tracking (excludes paused time). Drives the in-game
        // countdown and the dashboard widget. RuntimeMaxMinutes == 0 means no limit.
        public int RuntimeActiveSeconds { get; init; }
        public int RuntimeRemainingSeconds { get; init; } // 0 when expired or no limit
        public int RuntimeMaxMinutes { get; init; }

        // Boss stats (populated only when mode is Boss)
        public int BossRuns { get; init; }
        public int BossDeaths { get; init; }
        public int BossDrops { get; init; }
        public float BossAvgRunTime { get; init; }
        public float BossRunsPerDrop { get; init; }
        public float BossChaosPerHour { get; init; }
        public string BossRunTime { get; init; } = "";

        // Farming stats (populated only when mode is Farming)
        public string FarmStrategy { get; init; } = "";
        public int FarmRuns { get; init; }
        public string FarmPhase { get; init; } = "";

        public long Timestamp { get; init; }
        public float PlayerGridX { get; init; }
        public float PlayerGridY { get; init; }
        public long AreaHash { get; init; }

        // Detected skill bar (from game, for settings UI)
        public List<DetectedSkillSlot>? SkillBar { get; init; }
    }

    /// <summary>A skill slot detected from the game's skill bar.</summary>
    public class DetectedSkillSlot
    {
        public int SlotIndex { get; set; }
        public string Key { get; set; } = "";
        public string SkillName { get; set; } = "";
        public string InternalName { get; set; } = "";
        // Skill type flags for auto-classification
        public bool IsSpell { get; set; }
        public bool IsAttack { get; set; }
        public bool IsVaalSkill { get; set; }
        public bool IsInstant { get; set; }
        public bool IsCry { get; set; }
        public bool IsChanneling { get; set; }
        public bool IsTotem { get; set; }
        public bool IsTrap { get; set; }
        public bool IsMine { get; set; }
        public int SoulsPerUse { get; set; }
        public int DeployedCount { get; set; }
    }

    public class WebCommand
    {
        public string Action { get; set; } = "";
        public string? Value { get; set; }
    }
}
