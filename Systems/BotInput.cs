using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ExileCore;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using Input = ExileCore.Input;

namespace AutoExile.Systems
{
    /// <summary>
    /// Record of a single action sent (or rejected) by BotInput.
    /// </summary>
    public record ActionRecord(
        DateTime Timestamp,
        string Type,        // CursorPressKey, PressKey, Click, RightClick, CtrlClick
        Vector2? Position,  // screen position (null for PressKey)
        Keys? Key,          // key pressed (null for Click/RightClick)
        bool Accepted       // true if gate was open and action fired
    );

    /// <summary>
    /// Global action gate. ALL game inputs go through here.
    ///
    /// Design:
    /// - Single NextActionAt timestamp. Checked via CanAct — if not ready, actions are rejected.
    /// - Bot logic (modes, combat, exploration) ALWAYS ticks to keep state fresh.
    /// - Only actual input calls (Click, PressKey, etc.) are gated by CanAct.
    /// - When an action fires: set NextActionAt to now + full duration, then run async sequence.
    /// - Sequence: interpolate cursor → settle → button/key down → hold → up.
    /// - All delays use Gaussian distribution for human-like timing variance.
    /// - Mouse movement uses linear interpolation with random intermediate points.
    /// - All actions are logged to a ring buffer for post-hoc analysis.
    /// - Window bounds are enforced: positions outside the game window are clamped inward.
    /// </summary>
    public static class BotInput
    {
        // ── Window bounds & foreground/background state (set by BotCore each tick) ──
        /// <summary>Game window rect in absolute screen coordinates. Set by BotCore each tick.</summary>
        public static SharpDX.RectangleF WindowRect;

        /// <summary>When true, all mouse and keyboard events are sent directly to GameWindowHandle
        /// via Win32 PostMessage without moving the physical OS cursor or requiring PoE to be focused.</summary>
        public static volatile bool BackgroundMode = false;

        /// <summary>PoE main window handle (HWND) for background PostMessage input. Set by BotCore each tick.</summary>
        public static IntPtr GameWindowHandle = IntPtr.Zero;

        /// <summary>True when Path of Exile is ready to receive input (either foreground or BackgroundMode with valid HWND).</summary>
        public static volatile bool GameIsForeground = true;

        // ── Win32 PostMessage Background Input Engine ──
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        private const uint WM_ACTIVATE    = 0x0006;
        private const uint WM_SETFOCUS    = 0x0007;
        private const uint WM_ACTIVATEAPP = 0x001C;
        private const uint WM_SETCURSOR   = 0x0020;
        private const uint WM_NCACTIVATE  = 0x0086;
        private const uint WM_KEYDOWN     = 0x0100;
        private const uint WM_KEYUP       = 0x0101;
        private const uint WM_MOUSEMOVE   = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP   = 0x0202;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP   = 0x0205;

        private const int WA_ACTIVE      = 1;
        private const int WA_CLICKACTIVE = 2;
        private const int HTCLIENT       = 1;
        private const int MK_LBUTTON     = 0x0001;
        private const int MK_RBUTTON     = 0x0002;
        private const int MK_SHIFT       = 0x0004;
        private const int MK_CONTROL     = 0x0008;
        private const uint MAPVK_VK_TO_VSC = 0;

        // Virtual cursor & button/modifier state for background mode (completely decoupled from user's physical mouse)
        private static Vector2 _virtualCursorAbs;
        private static bool _virtualCursorInitialized;
        private static int _virtualClientX;
        private static int _virtualClientY;
        private static volatile bool _virtualLeftDown;
        private static volatile bool _virtualRightDown;
        private static volatile bool _virtualCtrlDown;
        private static volatile bool _virtualShiftDown;
        private static DateTime _lastActivatePost = DateTime.MinValue;
        private static bool _wasRealForeground;
        private static DateTime _lastMoveKeyRefresh = DateTime.MinValue;
        private static DateTime _lastHeldKeyRefresh = DateTime.MinValue;

        public static int VirtualClientX => _virtualClientX;
        public static int VirtualClientY => _virtualClientY;
        public static long ResolvedHwnd => ResolveHwnd().ToInt64();
        public static long CurrentForegroundHwnd => GetForegroundWindow().ToInt64();
        public static bool IsRealForeground
        {
            get
            {
                var h = ResolveHwnd();
                return h != IntPtr.Zero && GetForegroundWindow() == h;
            }
        }
        public static List<string> GetHeldKeysSnapshot() => _heldKeys.Keys.Select(k => k.ToString()).ToList();

        private static IntPtr ResolveHwnd()
        {
            if (GameWindowHandle != IntPtr.Zero)
                return GameWindowHandle;
            var found = FindWindow("POEWindowClass", null);
            if (found != IntPtr.Zero)
                GameWindowHandle = found;
            return found;
        }

        private static IntPtr MakeLParam(int low, int high)
        {
            return (IntPtr)(((high & 0xFFFF) << 16) | (low & 0xFFFF));
        }

        private static IntPtr GetMouseWParam(bool includeButtons = true)
        {
            int flags = 0;
            if (includeButtons)
            {
                if (_virtualLeftDown) flags |= MK_LBUTTON;
                if (_virtualRightDown) flags |= MK_RBUTTON;
            }
            if (_virtualCtrlDown) flags |= MK_CONTROL;
            if (_virtualShiftDown) flags |= MK_SHIFT;
            return (IntPtr)flags;
        }

        private static bool IsExtendedKey(Keys key) => key is
            Keys.RControlKey or Keys.RMenu or Keys.Insert or Keys.Delete or
            Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or
            Keys.Left or Keys.Right or Keys.Up or Keys.Down or
            Keys.Divide or Keys.NumLock or Keys.PrintScreen;

        private static IntPtr MakeKeyLParam(Keys key, bool isUp, bool isRepeat = false)
        {
            uint vk = (uint)(key & Keys.KeyCode);
            uint scan = MapVirtualKey(vk, MAPVK_VK_TO_VSC) & 0xFF;
            uint lp = 1u | (scan << 16);
            if (IsExtendedKey(key)) lp |= (1u << 24);
            if (isUp) lp |= (1u << 30) | (1u << 31);
            else if (isRepeat) lp |= (1u << 30);
            return (IntPtr)(long)lp;
        }

        /// <summary>
        /// Notify PoE's WndProc that it may process queued UI input messages while unfocused.
        /// PostMessage(WM_ACTIVATEAPP / WM_NCACTIVATE / WM_ACTIVATE / WM_SETFOCUS) does NOT
        /// raise the window, change Z-order, steal OS foreground focus, or touch the physical mouse.
        /// </summary>
        private static void EnsureBackgroundWindowActive(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            if (GetForegroundWindow() == hwnd) return;
            var now = DateTime.Now;
            if ((now - _lastActivatePost).TotalMilliseconds < 400) return;
            _lastActivatePost = now;
            PostMessage(hwnd, WM_ACTIVATEAPP, (IntPtr)1, IntPtr.Zero);
            PostMessage(hwnd, WM_NCACTIVATE, (IntPtr)1, IntPtr.Zero);
            PostMessage(hwnd, WM_ACTIVATE, (IntPtr)WA_CLICKACTIVE, IntPtr.Zero);
            PostMessage(hwnd, WM_SETFOCUS, IntPtr.Zero, IntPtr.Zero);
        }

        private static (int cx, int cy) AbsToClient(IntPtr hwnd, Vector2 absPos)
        {
            int cx = (int)MathF.Round(absPos.X - WindowRect.X);
            int cy = (int)MathF.Round(absPos.Y - WindowRect.Y);

            if (hwnd != IntPtr.Zero)
            {
                var pt = new POINT { X = (int)MathF.Round(absPos.X), Y = (int)MathF.Round(absPos.Y) };
                if (ScreenToClient(hwnd, ref pt))
                {
                    cx = pt.X;
                    cy = pt.Y;
                }
                if (GetClientRect(hwnd, out var cr) && cr.Right > 10 && cr.Bottom > 10)
                {
                    cx = Math.Clamp(cx, 1, cr.Right - 2);
                    cy = Math.Clamp(cy, 1, cr.Bottom - 2);
                    return (cx, cy);
                }
            }

            if (WindowRect.Width > 10 && WindowRect.Height > 10)
            {
                cx = Math.Clamp(cx, 1, (int)WindowRect.Width - 2);
                cy = Math.Clamp(cy, 1, (int)WindowRect.Height - 2);
            }
            return (cx, cy);
        }

        // ── Polite Mouse ("Yield Mouse To User") + Live Emergency Stop Hotkeys ──
        public static volatile bool YieldMouseToUser = true;
        public static volatile float UserMouseYieldSeconds = 2.5f;
        private const float UserMouseMoveThresholdPx = 55f;
        private const float UserMouseExtendThresholdPx = 12f;
        private static Vector2 _lastBotSetCursorPos;
        private static bool _hasBotSetCursorPos;
        private static DateTime _lastBotSetCursorAt = DateTime.MinValue;
        private static DateTime _userMouseYieldUntil = DateTime.MinValue;
        private static Vector2 _lastUserSamplePos;
        private static readonly object _userMouseLock = new();
        private static readonly HashSet<Keys> _prevEmergencyKeysDown = new();

        public static bool IsUserMouseYielding =>
            !BackgroundMode && YieldMouseToUser && DateTime.Now < _userMouseYieldUntil;

        public static double UserMouseYieldRemainingSec =>
            IsUserMouseYielding ? Math.Max(0.0, (_userMouseYieldUntil - DateTime.Now).TotalSeconds) : 0.0;

        /// <summary>Reset bot cursor tracking on pause, resume, or window focus change to avoid false yield triggers.</summary>
        public static void ResetUserMouseTracking()
        {
            lock (_userMouseLock)
            {
                _hasBotSetCursorPos = false;
                _lastBotSetCursorAt = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Pure helper for unit testing user-mouse override distance logic.
        /// </summary>
        internal static bool ShouldTriggerUserMouseYield(Vector2 livePos, Vector2 lastBotPos, float thresholdPx = UserMouseMoveThresholdPx)
        {
            return Vector2.Distance(livePos, lastBotPos) > thresholdPx;
        }

        /// <summary>
        /// Detect if the user physically moved their OS mouse away from where the bot last placed it.
        /// When detected, immediately releases movement/held keys and yields control for UserMouseYieldSeconds.
        /// Extends the yield timer while the user's hand keeps moving.
        /// </summary>
        public static bool CheckUserMouseActivity()
        {
            if (BackgroundMode || !YieldMouseToUser || ReplayMode)
                return false;

            if (!IsRealForeground)
            {
                lock (_userMouseLock) { _hasBotSetCursorPos = false; }
                return false;
            }

            if (!GetCursorPos(out var pt))
                return false;

            var livePos = new Vector2(pt.X, pt.Y);
            var now = DateTime.Now;
            bool newlyTriggered = false;

            lock (_userMouseLock)
            {
                if (now < _userMouseYieldUntil)
                {
                    if (Vector2.Distance(livePos, _lastUserSamplePos) > UserMouseExtendThresholdPx)
                    {
                        _lastUserSamplePos = livePos;
                        _userMouseYieldUntil = now.AddSeconds(Math.Max(1.2f, UserMouseYieldSeconds));
                    }
                    return true;
                }

                if (_hasBotSetCursorPos && (now - _lastBotSetCursorAt).TotalMilliseconds < 1500)
                {
                    if (ShouldTriggerUserMouseYield(livePos, _lastBotSetCursorPos))
                    {
                        _userMouseYieldUntil = now.AddSeconds(Math.Max(0.5f, UserMouseYieldSeconds));
                        _lastUserSamplePos = livePos;
                        _hasBotSetCursorPos = false;
                        newlyTriggered = true;
                    }
                }
            }

            if (newlyTriggered)
            {
                StopMovement();
                ReleaseAllKeys();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Live rising-edge check via Win32 GetAsyncKeyState for the configured ToggleRunning key
        /// PLUS universal emergency stop keys (Pause, F10). Works immediately even while keys/clicks are active.
        /// </summary>
        public static bool ConsumeToggleRunningHotkey(Keys configuredKey)
        {
            const int pressedMask = unchecked((short)0x8000);
            bool triggered = false;
            Keys[] keysToCheck = configuredKey != Keys.None
                ? new[] { configuredKey, Keys.Pause, Keys.F10 }
                : new[] { Keys.Pause, Keys.F10 };

            foreach (var rawKey in keysToCheck)
            {
                var k = rawKey & Keys.KeyCode;
                if (k == Keys.None) continue;
                bool isDown = (GetAsyncKeyState((int)k) & pressedMask) != 0;
                if (isDown)
                {
                    if (_prevEmergencyKeysDown.Add(k))
                        triggered = true;
                }
                else
                {
                    _prevEmergencyKeysDown.Remove(k);
                }
            }
            return triggered;
        }

        /// <summary>
        /// Position the bot's cursor without stealing the user's physical OS mouse in BackgroundMode.
        /// In BackgroundMode, sends WM_MOUSEMOVE directly to PoE's HWND client coordinates.
        /// In Foreground mode with YieldMouseToUser enabled, yields immediately if user moved the mouse.
        /// </summary>
        public static void SetVirtualCursor(Vector2 absPos)
        {
            if (!ClampToWindow(ref absPos)) return;
            _virtualCursorAbs = absPos;
            _virtualCursorInitialized = true;

            if (!BackgroundMode)
            {
                if (CheckUserMouseActivity())
                    return;
                if (GameIsForeground && IsRealForeground)
                {
                    Input.SetCursorPos(absPos);
                    // Emit a zero-delta OS mouse-move event (borrowed from EssenceCorrupt / SquirrelStash)
                    // so PoE 3.30 immediately refreshes UIHoverTooltip and Targetable.isTargeted.
                    Input.MouseMove();
                    if (GetCursorPos(out var actualPt))
                    {
                        lock (_userMouseLock)
                        {
                            _lastBotSetCursorPos = new Vector2(actualPt.X, actualPt.Y);
                            _hasBotSetCursorPos = true;
                            _lastBotSetCursorAt = DateTime.Now;
                        }
                    }
                }
                return;
            }

            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;

            var (cx, cy) = AbsToClient(hwnd, absPos);
            _virtualClientX = cx;
            _virtualClientY = cy;

            EnsureBackgroundWindowActive(hwnd);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: true), MakeLParam(cx, cy));
        }

        private static Vector2 GetCurrentCursorAbsPos()
        {
            if (BackgroundMode)
            {
                if (_virtualCursorInitialized)
                    return _virtualCursorAbs;
                if (WindowRect.Width > 10 && WindowRect.Height > 10)
                    return new Vector2(WindowRect.X + WindowRect.Width / 2f, WindowRect.Y + WindowRect.Height / 2f);
                return Vector2.Zero;
            }
            if (GetCursorPos(out var pt))
                return new Vector2(pt.X, pt.Y);
            var mp = Input.MousePosition;
            return new Vector2(WindowRect.X + mp.X, WindowRect.Y + mp.Y);
        }

        private static void UpdateVirtualModifier(Keys key, bool down)
        {
            if (key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey)
                _virtualCtrlDown = down;
            else if (key is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey)
                _virtualShiftDown = down;
        }

        private static void DispatchKeyDown(Keys key)
        {
            UpdateVirtualModifier(key, true);
            if (!BackgroundMode)
            {
                if (IsRealForeground)
                    Input.KeyDown(key);
                return;
            }
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            EnsureBackgroundWindowActive(hwnd);
            PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(key & Keys.KeyCode), MakeKeyLParam(key, isUp: false));
        }

        private static void DispatchKeyUp(Keys key)
        {
            UpdateVirtualModifier(key, false);
            if (!BackgroundMode)
            {
                Input.KeyUp(key);
                return;
            }
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)(key & Keys.KeyCode), MakeKeyLParam(key, isUp: true));
        }

        private static void DispatchLeftDown()
        {
            _virtualLeftDown = true;
            if (!BackgroundMode)
            {
                if (IsRealForeground)
                    Input.LeftDown();
                return;
            }
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            EnsureBackgroundWindowActive(hwnd);
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
            PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchLeftUp()
        {
            _virtualLeftDown = false;
            if (!BackgroundMode)
            {
                Input.LeftUp();
                return;
            }
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchRightDown()
        {
            _virtualRightDown = true;
            if (!BackgroundMode)
            {
                if (IsRealForeground)
                    Input.RightDown();
                return;
            }
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            EnsureBackgroundWindowActive(hwnd);
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
            PostMessage(hwnd, WM_RBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchRightUp()
        {
            _virtualRightDown = false;
            if (!BackgroundMode)
            {
                Input.RightUp();
                return;
            }
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_RBUTTONUP, GetMouseWParam(includeButtons: true), lp);
        }

        /// <summary>Public raw key/mouse dispatchers for scripted async sequences (StashSystem, CombatSystem)
        /// so ALL input respects BackgroundMode and never steals the physical mouse.</summary>
        public static void RawKeyDown(Keys key, string context = "")
        {
            if (!GameIsForeground) return;
            MarkInputEvent("KeyDown", $"{key} {context}".Trim());
            DispatchKeyDown(key);
        }

        public static void RawKeyUp(Keys key, string context = "")
        {
            MarkInputEvent("KeyUp", $"{key} {context}".Trim());
            DispatchKeyUp(key);
        }

        public static void RawLeftDown(string context = "")
        {
            if (!GameIsForeground) return;
            MarkInputEvent("LeftDown", context);
            DispatchLeftDown();
        }

        public static void RawLeftUp(string context = "")
        {
            MarkInputEvent("LeftUp", context);
            DispatchLeftUp();
        }

        public static void RawRightDown(string context = "")
        {
            if (!GameIsForeground) return;
            MarkInputEvent("RightDown", context);
            DispatchRightDown();
        }

        public static void RawRightUp(string context = "")
        {
            MarkInputEvent("RightUp", context);
            DispatchRightUp();
        }

        /// <summary>
        /// Clamp a position to stay within the game window (with padding to avoid edge pixels).
        /// Returns false if WindowRect is unset (zero-size).
        /// </summary>
        private static bool ClampToWindow(ref Vector2 pos)
        {
            if (WindowRect.Width < 10 || WindowRect.Height < 10)
                return false; // window rect not set or too small

            const float pad = 5f;
            var minX = WindowRect.X + pad;
            var maxX = WindowRect.X + WindowRect.Width - pad;
            var minY = WindowRect.Y + pad;
            var maxY = WindowRect.Y + WindowRect.Height - pad;

            pos.X = Math.Clamp(pos.X, minX, maxX);
            pos.Y = Math.Clamp(pos.Y, minY, maxY);
            return true;
        }

        // ── Action Log ──
        private static readonly ActionRecord[] _actionLog = new ActionRecord[500];
        private static int _actionLogIndex;
        private static int _actionLogCount;

        /// <summary>Get the last N action records (newest first).</summary>
        public static List<ActionRecord> GetRecentActions(int count = 50)
        {
            var result = new List<ActionRecord>(Math.Min(count, _actionLogCount));
            for (int i = 0; i < count && i < _actionLogCount; i++)
            {
                var idx = (_actionLogIndex - 1 - i + _actionLog.Length) % _actionLog.Length;
                result.Add(_actionLog[idx]);
            }
            return result;
        }

        /// <summary>Total actions logged this session.</summary>
        public static int TotalActionsLogged => _actionLogCount;

        // ── Input Rate Monitoring ──

        /// <summary>Rolling count of raw input events in the last 1 second.</summary>
        public static int RawInputEventsPerSecond { get; private set; }
        private static int _rawInputSecondCount;
        private static DateTime _rawInputSecondStart = DateTime.MinValue;

        private static void LogRawInput(string eventType, string detail)
        {
            var now = DateTime.Now;
            if ((now - _rawInputSecondStart).TotalSeconds >= 1.0)
            {
                RawInputEventsPerSecond = _rawInputSecondCount;
                _rawInputSecondCount = 0;
                _rawInputSecondStart = now;
            }
            _rawInputSecondCount++;
        }

        private static void LogAction(string type, Vector2? position, Keys? key, bool accepted)
        {
            _actionLog[_actionLogIndex] = new ActionRecord(DateTime.Now, type, position, key, accepted);
            _actionLogIndex = (_actionLogIndex + 1) % _actionLog.Length;
            if (_actionLogCount < _actionLog.Length) _actionLogCount++;
        }

        // ── Click position randomization ──

        /// <summary>
        /// Return a center-biased random point within a rectangle.
        /// Uses triangular distribution (average of two uniforms) so clicks cluster
        /// near the center but occasionally land toward edges — more human-like and
        /// helps bypass overlapping entities.
        /// </summary>
        /// <param name="centerX">Center X of the clickable area (window-relative).</param>
        /// <param name="centerY">Center Y of the clickable area (window-relative).</param>
        /// <param name="halfWidth">Half the width of the clickable area.</param>
        /// <param name="halfHeight">Half the height of the clickable area.</param>
        public static Vector2 RandomizeWithinRect(float centerX, float centerY, float halfWidth, float halfHeight)
        {
            // Triangular distribution: average of two uniforms → peaks at center, tapers to edges
            float rx = (float)(_rng.NextDouble() + _rng.NextDouble() - 1.0); // range [-1, 1], centered
            float ry = (float)(_rng.NextDouble() + _rng.NextDouble() - 1.0);
            return new Vector2(centerX + rx * halfWidth, centerY + ry * halfHeight);
        }

        /// <summary>
        /// Return a tightly centered random point within a label/client rect.
        /// Clamped to inner 36% and max ±4px so small UI icons, tabs, slots, and Atlas nodes
        /// on 800x600 windows are always clicked accurately dead-center.
        /// </summary>
        public static Vector2 RandomizeWithinRect(SharpDX.RectangleF rect)
        {
            float hw = Math.Min(rect.Width * 0.18f, 4f);
            float hh = Math.Min(rect.Height * 0.18f, 4f);
            return RandomizeWithinRect(
                rect.X + rect.Width / 2f,
                rect.Y + rect.Height / 2f,
                hw,
                hh);
        }

        // ── High-level click helpers (entity / label → randomized screen click) ──

        /// <summary>
        /// Click a world entity with hover verification via Targetable.isTargeted.
        /// Moves cursor to a random position within the entity's screen bounds, waits for settle,
        /// checks if the game reports the entity as targeted (highlighted). If not, retries at
        /// a different position. Once confirmed targeted, clicks.
        /// This handles overlapping entities (players on top of stash/monolith) — the bot
        /// keeps sampling positions until it finds one that targets the correct entity.
        /// </summary>
        /// <returns>True if the click sequence was initiated, false if gate blocked or entity off-screen.</returns>
        public static bool ClickEntity(GameController gc, Entity entity)
        {
            if (!CanAct) return false;
            if (!GetEntityScreenBounds(gc, entity, out var screenCenter, out var halfW, out var halfH))
                return false;

            SuspendMovement();
            var windowRect = gc.Window.GetWindowRectangle();
            var settle = RandSettle();
            var hold = RandHold();

            // Reserve gate for worst case: MaxHoverAttempts * (move + settle) + click hold + cooldown
            var moveMs = EstimateMoveMs(new Vector2(windowRect.X + screenCenter.X, windowRect.Y + screenCenter.Y));
            NextActionAt = DateTime.Now.AddMilliseconds(
                MaxHoverAttempts * (moveMs + settle) + hold + ActionCooldownMs);

            _ = DoClickEntityWithVerify(gc, entity, screenCenter, halfW, halfH, windowRect, settle, hold);
            LogAction("ClickEntity", screenCenter, null, true);
            return true;
        }

        private const int MaxHoverAttempts = 3;
        private const int HoverVerifyDelayMs = 35; // time after cursor settle to let game update isTargeted

        // Reference-counted lock held while an async click / dodge / cursor-skill owns the cursor.
        // Prevents CombatSystem's per-tick Cyclone steering from overwriting the cursor mid-dodge or mid-click.
        private static int _cursorLockDepth;
        public static bool IsCursorLocked => Volatile.Read(ref _cursorLockDepth) > 0;

        private static Vector2 GetEntityAttemptPoint(Vector2 center, float halfW, float halfH, int attempt)
        {
            return attempt switch
            {
                // Attempt 0: dead-center exact hit (zero random scatter)
                0 => center,
                // Attempt 1: slightly above center (portals, doors, shrines have taller hitboxes)
                1 => new Vector2(center.X, center.Y - Math.Clamp(halfH * 0.45f, 4f, 14f)),
                // Attempt 2: slightly below center with minimal horizontal jitter
                _ => RandomizeWithinRect(center.X, center.Y + Math.Clamp(halfH * 0.25f, 3f, 8f),
                    Math.Min(halfW * 0.35f, 6f), Math.Min(halfH * 0.2f, 4f))
            };
        }

        private static async Task DoClickEntityWithVerify(
            GameController gc, Entity entity, Vector2 screenCenter, float halfW, float halfH,
            SharpDX.RectangleF windowRect, int settleMs, int holdMs)
        {
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
            for (int attempt = 0; attempt < MaxHoverAttempts; attempt++)
            {
                if (!GameIsForeground) return;
                // Re-read entity screen position each attempt — compensates for camera
                // movement during interpolation + settle (player sliding from momentum)
                try
                {
                    if (GetEntityScreenBounds(gc, entity, out var freshCenter, out var freshHW, out var freshHH))
                    {
                        screenCenter = freshCenter;
                        halfW = freshHW;
                        halfH = freshHH;
                        windowRect = gc.Window.GetWindowRectangle();
                    }
                }
                catch { }

                var clickPos = GetEntityAttemptPoint(screenCenter, halfW, halfH, attempt);
                var absPos = new Vector2(windowRect.X + clickPos.X, windowRect.Y + clickPos.Y);

                // Move cursor and settle
                await MoveCursorTo(absPos);
                if (!GameIsForeground) return;
                await Task.Delay(settleMs);
                if (!GameIsForeground) return;

                // Final snap — re-read entity bounds right before verification/click
                try
                {
                    if (GetEntityScreenBounds(gc, entity, out var snapCenter, out var snapHW, out var snapHH))
                    {
                        var snapPos = GetEntityAttemptPoint(snapCenter, snapHW, snapHH, attempt);
                        var wr = gc.Window.GetWindowRectangle();
                        SetVirtualCursor(new Vector2(wr.X + snapPos.X, wr.Y + snapPos.Y));
                        await Task.Delay(HoverVerifyDelayMs);
                        if (!GameIsForeground) return;
                    }
                }
                catch { }

                // Verify the game reports this entity as targeted (hover highlight)
                try
                {
                    var targetable = entity.GetComponent<Targetable>();
                    if (targetable?.isTargeted == true)
                    {
                        // Confirmed — click now
                        await SendDelay();
                        if (!GameIsForeground) return;
                        SendLeftDown("entity-verified");
                        await Task.Delay(holdMs);
                        await SendDelay();
                        SendLeftUp("entity-verified");
                        return;
                    }
                }
                catch { }

                // Not targeted — wait briefly then try next position
                await Task.Delay(HoverVerifyDelayMs);
            }

            if (!GameIsForeground) return;
            // Exhausted attempts — final dead-center snap then click anyway as fallback
            try
            {
                if (GetEntityScreenBounds(gc, entity, out var lastCenter, out _, out _))
                {
                    var wr = gc.Window.GetWindowRectangle();
                    SetVirtualCursor(new Vector2(wr.X + lastCenter.X, wr.Y + lastCenter.Y));
                }
            }
            catch { }
            await SendDelay();
            SendLeftDown("entity-fallback");
            await Task.Delay(holdMs);
            await SendDelay();
            SendLeftUp("entity-fallback");
            }
            finally
            {
                // Shorten oversized worst-case gate when click succeeded early (e.g. on attempt 0)
                var earlyRelease = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                if (NextActionAt > earlyRelease)
                    NextActionAt = earlyRelease;
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>
        /// Check if a window-relative rect is within the game window (not off-screen).
        /// Returns false if the rect center is outside the window bounds.
        /// </summary>
        public static bool IsRectOnScreen(SharpDX.RectangleF rect)
        {
            if (WindowRect.Width < 10 || WindowRect.Height < 10)
                return false;

            var centerX = rect.X + rect.Width / 2;
            var centerY = rect.Y + rect.Height / 2;
            const float pad = 5f;
            return centerX >= pad && centerX <= WindowRect.Width - pad &&
                   centerY >= pad && centerY <= WindowRect.Height - pad;
        }

        /// <summary>
        /// Click within a label/UI element rect with center-biased randomization.
        /// The rect should be in window-relative coordinates (from GetClientRect/ClientRect).
        /// </summary>
        /// <returns>True if the click was sent, false if gate blocked or label off-screen.</returns>
        public static bool ClickLabel(GameController gc, SharpDX.RectangleF rect)
        {
            if (!IsRectOnScreen(rect)) return false;
            var clickPos = RandomizeWithinRect(rect);
            var windowRect = gc.Window.GetWindowRectangle();
            var absPos = new Vector2(windowRect.X + clickPos.X, windowRect.Y + clickPos.Y);
            return Click(absPos);
        }

        /// <summary>
        /// Click a label with a fresh-position correction callback.
        /// The callback is invoked right before mousedown to get the label's
        /// current screen position, compensating for character slide during
        /// cursor interpolation + settle delay. The cursor is already very
        /// close from interpolation — this is a small final snap.
        /// </summary>
        /// <param name="rectProvider">Called at click time to get the label's current rect.
        /// Return null to skip correction (label disappeared).</param>
        public static bool ClickLabelCorrected(GameController gc, SharpDX.RectangleF rect,
            Func<SharpDX.RectangleF?> rectProvider)
        {
            if (!IsRectOnScreen(rect)) return false;
            var clickPos = RandomizeWithinRect(rect);
            var windowRect = gc.Window.GetWindowRectangle();
            var absPos = new Vector2(windowRect.X + clickPos.X, windowRect.Y + clickPos.Y);

            // Correction: re-read label rect at click time, snap to fresh center
            Func<Vector2?> correction = () =>
            {
                var freshRect = rectProvider();
                if (!freshRect.HasValue) return null;
                var wr = gc.Window.GetWindowRectangle();
                var fresh = RandomizeWithinRect(freshRect.Value);
                return new Vector2(wr.X + fresh.X, wr.Y + fresh.Y);
            };

            return Click(absPos, correction);
        }

        /// <summary>
        /// Click within a label rect with hover verification via Targetable.isTargeted.
        /// Moves cursor to a random position within the rect, waits for settle, then checks
        /// that the expected entity is targeted. If a different entity is under the cursor
        /// (overlapping labels), retries at different positions. Aborts without clicking if
        /// verification fails on all attempts.
        /// </summary>
        /// <returns>True if initiated, false if gate blocked. Check WasVerified after completion.</returns>
        public static bool ClickLabelVerified(GameController gc, SharpDX.RectangleF rect, Entity entity,
            Func<SharpDX.RectangleF?>? rectProvider = null, bool fallbackClickIfUnverified = false)
        {
            if (!CanAct) return false;
            if (!IsRectOnScreen(rect)) return false;
            SuspendMovement();
            var windowRect = gc.Window.GetWindowRectangle();
            var settle = RandSettle();
            var hold = RandHold();
            var center = new Vector2(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            var moveMs = EstimateMoveMs(new Vector2(windowRect.X + center.X, windowRect.Y + center.Y));
            NextActionAt = DateTime.Now.AddMilliseconds(
                MaxHoverAttempts * (moveMs + settle) + hold + ActionCooldownMs);
            _ = DoClickLabelVerified(entity, rect, windowRect, settle, hold, rectProvider, fallbackClickIfUnverified);
            LogAction("ClickLabelVerified", center, null, true);
            return true;
        }

        /// <summary>True if the last ClickLabelVerified confirmed the correct entity before clicking.</summary>
        public static bool LastClickWasVerified { get; private set; }

        private static async Task DoClickLabelVerified(
            Entity entity, SharpDX.RectangleF rect, SharpDX.RectangleF windowRect,
            int settleMs, int holdMs, Func<SharpDX.RectangleF?>? rectProvider = null,
            bool fallbackClickIfUnverified = false)
        {
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
            LastClickWasVerified = false;

            for (int attempt = 0; attempt < MaxHoverAttempts; attempt++)
            {
                if (!GameIsForeground) return;
                // Use fresh rect if available (compensates for character slide)
                var useRect = rectProvider?.Invoke() ?? rect;
                var useWindowRect = rectProvider != null
                    ? new SharpDX.RectangleF(windowRect.X, windowRect.Y, windowRect.Width, windowRect.Height)
                    : windowRect;

                var clickPos = attempt == 0
                    ? new Vector2(useRect.X + useRect.Width / 2f, useRect.Y + useRect.Height / 2f)
                    : RandomizeWithinRect(useRect);
                var absPos = new Vector2(useWindowRect.X + clickPos.X, useWindowRect.Y + clickPos.Y);

                await MoveCursorTo(absPos);
                if (!GameIsForeground) return;
                await Task.Delay(settleMs);
                if (!GameIsForeground) return;

                // Final snap correction — re-read label position right before verification
                if (rectProvider != null)
                {
                    var correctedRect = rectProvider.Invoke();
                    if (correctedRect.HasValue)
                    {
                        var cr = correctedRect.Value;
                        var correctedPos = attempt == 0
                            ? new Vector2(cr.X + cr.Width / 2f, cr.Y + cr.Height / 2f)
                            : RandomizeWithinRect(cr);
                        var correctedAbs = new Vector2(useWindowRect.X + correctedPos.X, useWindowRect.Y + correctedPos.Y);
                        SetVirtualCursor(correctedAbs);
                        await Task.Delay(HoverVerifyDelayMs);
                        if (!GameIsForeground) return;
                    }
                }

                try
                {
                    var targetable = entity.GetComponent<Targetable>();
                    if (targetable?.isTargeted == true)
                    {
                        LastClickWasVerified = true;
                        await SendDelay();
                        if (!GameIsForeground) return;
                        SendLeftDown("label-verified");
                        await Task.Delay(holdMs);
                        await SendDelay();
                        SendLeftUp("label-verified");
                        return;
                    }
                }
                catch { }

                await Task.Delay(HoverVerifyDelayMs);
            }

            // Fallback dead-center click when either BackgroundMode is active OR the caller explicitly
            // opted in (e.g. Portals / Boss Arena AreaTransition nameplates where PoE doesn't always
            // flip Targetable.isTargeted on the floating label hover).
            if ((BackgroundMode || fallbackClickIfUnverified) && GameIsForeground)
            {
                var finalRect = rectProvider?.Invoke() ?? rect;
                var finalPos = new Vector2(finalRect.X + finalRect.Width / 2f, finalRect.Y + finalRect.Height / 2f);
                var finalAbs = new Vector2(windowRect.X + finalPos.X, windowRect.Y + finalPos.Y);
                SetVirtualCursor(finalAbs);
                await Task.Delay(Math.Min(settleMs, 25));
                await SendDelay();
                SendLeftDown("label-fallback");
                await Task.Delay(holdMs);
                await SendDelay();
                SendLeftUp("label-fallback");
                LastClickWasVerified = true;
                return;
            }

            // Verification failed on all attempts — DON'T click.
            // Clicking an unverified target risks hitting overlapping entities
            // (e.g. ritual altar opens shop, NPC opens dialog).
            // The interaction system will detect the failed attempt and either
            // reposition the player or mark the item as blocked.
            LastClickWasVerified = false;
            }
            finally
            {
                var earlyRelease = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                if (NextActionAt > earlyRelease)
                    NextActionAt = earlyRelease;
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>
        /// Get screen-space center and half-extents for an entity, derived from Render.BoundsNum.
        /// Useful when callers need the position for overlap checks before clicking.
        /// </summary>
        /// <returns>True if entity is on-screen; outputs screen center and half-extents.</returns>
        public static bool GetEntityScreenBounds(GameController gc, Entity entity,
            out Vector2 screenCenter, out float halfW, out float halfH)
        {
            var center = entity.BoundsCenterPosNum;
            var camera = gc.IngameState.Camera;
            screenCenter = camera.WorldToScreen(center);
            halfW = 12f;
            halfH = 8f;

            var windowRect = gc.Window.GetWindowRectangle();
            if (screenCenter.X < 5 || screenCenter.X > windowRect.Width - 5 ||
                screenCenter.Y < 5 || screenCenter.Y > windowRect.Height - 5)
                return false;

            var render = entity.GetComponent<Render>();
            if (render != null)
            {
                var bounds = render.BoundsNum;
                var offsetWorld = new Vector3(center.X + bounds.X * 0.4f, center.Y, center.Z);
                var screenOffset = camera.WorldToScreen(offsetWorld);
                var dx = Math.Abs(screenOffset.X - screenCenter.X);
                var offsetWorldY = new Vector3(center.X, center.Y + bounds.Y * 0.4f, center.Z);
                var screenOffsetY = camera.WorldToScreen(offsetWorldY);
                var dy = Math.Abs(screenOffsetY.Y - screenCenter.Y);
                if (dx > 3f) halfW = dx;
                if (dy > 3f) halfH = dy;
            }

            return true;
        }

        /// <summary>Minimum ms between actions (end of one action to start of next). Configurable.</summary>
        public static int ActionCooldownMs = 100;




        /// <summary>
        /// Hard floor: minimum ms since last raw input before the tick loop should
        /// run any mode/nav/combat logic. Catches async race conditions and
        /// movement layer interleaving that the per-action gate can't prevent.
        /// If ANY raw input was sent within this window, BotCore skips the tick.
        /// </summary>
        public const int HardFloorMs = 50;

        /// <summary>
        /// True if at least HardFloorMs have elapsed since the last raw input event.
        /// BotCore checks this before running mode/nav logic to prevent input floods
        /// from async race conditions and movement layer interleaving.
        /// </summary>
        public static bool CanTick =>
            (DateTime.Now - _lastInputEvent).TotalMilliseconds >= HardFloorMs;

        /// <summary>Global gate — no actions before this time.</summary>
        public static DateTime NextActionAt = DateTime.MinValue;

        /// <summary>
        /// Last time any input event (KeyDown/KeyUp/MouseDown/MouseUp) was sent.
        /// Enforces a minimum gap between ALL input events across ALL paths
        /// (movement, overlay, discrete, clicks). Prevents total input rate
        /// from exceeding human-plausible levels.
        /// </summary>
        private static DateTime _lastInputEvent = DateTime.MinValue;

        /// <summary>
        /// Minimum ms between any two raw input events (key/mouse down/up).
        /// Derived from ActionCooldownMs — uses the same user-configurable setting.
        /// This is the single rate limiter for ALL input to the game.
        /// </summary>
        private static int MinInputEventGapMs => ActionCooldownMs;

        /// <summary>Check if enough time has passed since the last input event.</summary>
        private static bool CanSendInputEvent =>
            !IsUserMouseYielding &&
            (DateTime.Now - _lastInputEvent).TotalMilliseconds >= MinInputEventGapMs;

        /// <summary>Record that an input event was just sent.</summary>
        private static void MarkInputEvent(string eventType = "?", string detail = "")
        {
            _lastInputEvent = DateTime.Now;
            LogRawInput(eventType, detail);
        }

        // ── Raw Input Wrappers ──
        // ALL game input MUST go through these. They log every event, enforce
        // the global rate limit, and are the ONLY methods that call ExileCore's
        // Input class directly. Everything else in BotInput uses these.
        //
        // These are intentionally private — external code uses the public
        // action methods (Click, PressKey, PressKeyOverlay, StartMovement, etc.)
        // which compose these primitives with proper gating and timing.
        //
        // "Down" events (key press, mouse press) are the ones the server counts
        // as actions. They enforce the minimum input gap and will be DROPPED if
        // called too soon — async callers must use SendDelay() before them.
        //
        // "Up" events (key release, mouse release) are cleanup — the server
        // doesn't penalise releases. They always send immediately but still
        // mark _lastInputEvent so the NEXT down event respects the gap.

        private static void SendKeyDown(Keys key, string context = "")
        {
            if (!GameIsForeground) return;
            if (!CanSendInputEvent)
            {
                LogRawInput("KeyDown-DROPPED", $"{key} {context} (too soon: {(DateTime.Now - _lastInputEvent).TotalMilliseconds:F0}ms)".Trim());
                return;
            }
            MarkInputEvent("KeyDown", $"{key} {context}".Trim());
            DispatchKeyDown(key);
        }

        private static void SendKeyUp(Keys key, string context = "")
        {
            MarkInputEvent("KeyUp", $"{key} {context}".Trim());
            DispatchKeyUp(key);
        }

        private static void SendLeftDown(string context = "")
        {
            if (!GameIsForeground) return;
            if (!CanSendInputEvent)
            {
                LogRawInput("LeftDown-DROPPED", $"{context} (too soon: {(DateTime.Now - _lastInputEvent).TotalMilliseconds:F0}ms)".Trim());
                return;
            }
            MarkInputEvent("LeftDown", context);
            DispatchLeftDown();
        }

        private static void SendLeftUp(string context = "")
        {
            MarkInputEvent("LeftUp", context);
            DispatchLeftUp();
        }

        private static void SendRightDown(string context = "")
        {
            if (!GameIsForeground) return;
            if (!CanSendInputEvent)
            {
                LogRawInput("RightDown-DROPPED", $"{context} (too soon: {(DateTime.Now - _lastInputEvent).TotalMilliseconds:F0}ms)".Trim());
                return;
            }
            MarkInputEvent("RightDown", context);
            DispatchRightDown();
        }

        private static void SendRightUp(string context = "")
        {
            MarkInputEvent("RightUp", context);
            DispatchRightUp();
        }

        /// <summary>
        /// Async delay that enforces the minimum gap between input events.
        /// Call before sending a new input event in async methods.
        /// </summary>
        private static async Task SendDelay()
        {
            var elapsed = (DateTime.Now - _lastInputEvent).TotalMilliseconds;
            if (elapsed < MinInputEventGapMs)
                await Task.Delay((int)(MinInputEventGapMs - elapsed));
        }

        private static readonly Random _rng = new();

        /// <summary>True if we can start a new action right now.</summary>
        public static bool CanAct => ReplayMode || (!IsUserMouseYielding && DateTime.Now >= NextActionAt);

        // ══════════════════════════════════════════════════════════════
        // Continuous movement layer
        // Holds a movement key down continuously while updating cursor
        // position each tick. Discrete actions (clicks, targeted skills)
        // briefly suspend movement, execute, then resume automatically.
        //
        // Human play pattern: hold move key → tap skills → click loot
        // Bot pattern before: [move-click] [100ms wait] [move-click] ...
        // Bot pattern now:    [hold-move ──── tap-skill ── click-loot ──]
        // ══════════════════════════════════════════════════════════════

        // ── Move-only key safety ──
        // PoE's move-only skill walks to the cursor position. Two failure modes:
        //   1. Cursor sitting on the player character → nothing to walk toward.
        //   2. A modifier key (Ctrl/Shift/Alt) is held at the moment the move key
        //      goes down → the game sees Ctrl+MoveKey, not MoveKey. Ctrl+move-only
        //      is "attack in place" in PoE, which looks exactly like our stall.
        // Guards live in StartMovement / ResumeMovement, not in the high-level
        // walk helpers — so every caller of StartMovement gets them.

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        /// <summary>True if the OS reports a modifier key as physically held
        /// (outside our own tracking — e.g. a user-pressed key or a leaked
        /// KeyDown from an earlier action we failed to release).</summary>
        private static bool OsHasModifierHeld()
        {
            const int mask = unchecked((short)0x8000);
            return (GetAsyncKeyState((int)Keys.LControlKey) & mask) != 0
                || (GetAsyncKeyState((int)Keys.RControlKey) & mask) != 0
                || (GetAsyncKeyState((int)Keys.LShiftKey)   & mask) != 0
                || (GetAsyncKeyState((int)Keys.RShiftKey)   & mask) != 0
                || (GetAsyncKeyState((int)Keys.LMenu)       & mask) != 0
                || (GetAsyncKeyState((int)Keys.RMenu)       & mask) != 0;
        }

        /// <summary>Force-release any tracked modifier keys AND flush any OS-level
        /// modifier state before the move key fires. Called from StartMovement /
        /// ResumeMovement so Ctrl+move-only can never reach the game.</summary>
        private static void ReleaseAllModifiersBeforeMove()
        {
            // Never touch modifiers while CtrlClickBatch is executing — it holds
            // Ctrl intentionally across many clicks and manages its own lifecycle.
            if (IsBatchRunning) return;

            // 1. Release anything we're tracking as held.
            ReleaseTrackedModifiers();

            // 2. Belt-and-braces: in Foreground mode, if the OS still reports a modifier held
            //    (leaked from a prior CtrlClickBatch / crashed flow), send explicit KeyUps.
            //    In BackgroundMode, ignore the user's physical OS keyboard modifiers in other apps.
            if (BackgroundMode)
            {
                if (_virtualCtrlDown) { DispatchKeyUp(Keys.ControlKey); DispatchKeyUp(Keys.LControlKey); }
                if (_virtualShiftDown) { DispatchKeyUp(Keys.ShiftKey); DispatchKeyUp(Keys.LShiftKey); }
                return;
            }
            if (!OsHasModifierHeld()) return;
            SendKeyUp(Keys.LControlKey, "movement-guard");
            SendKeyUp(Keys.RControlKey, "movement-guard");
            SendKeyUp(Keys.LShiftKey,   "movement-guard");
            SendKeyUp(Keys.RShiftKey,   "movement-guard");
            SendKeyUp(Keys.LMenu,       "movement-guard");
            SendKeyUp(Keys.RMenu,       "movement-guard");
        }

        private static void ReleaseTrackedModifiers()
        {
            if (_heldKeys.Count == 0) return;
            var toRelease = new List<Keys>();
            foreach (var k in _heldKeys.Keys)
            {
                if (k == Keys.LControlKey || k == Keys.RControlKey || k == Keys.ControlKey ||
                    k == Keys.LShiftKey   || k == Keys.RShiftKey   || k == Keys.ShiftKey   ||
                    k == Keys.LMenu       || k == Keys.RMenu       || k == Keys.Menu)
                    toRelease.Add(k);
            }
            foreach (var k in toRelease)
            {
                SendKeyUp(k, "movement-guard");
                _heldKeys.Remove(k);
            }
        }

        /// <summary>Minimum pixel distance from window center for a move-only target.
        /// PoE's move-only walks TO the cursor — if the cursor is on the player
        /// (≈ window center) the character stands still. Push it out.</summary>
        private const float MoveCursorMinOffset = 60f;

        /// <summary>If the target is too close to the player on screen, shift it
        /// outward along the same direction. Returns the (possibly-nudged) target.
        /// If the target is exactly on center, nudges straight down.</summary>
        private static Vector2 NudgeOffPlayer(Vector2 absScreenPos)
        {
            if (WindowRect.Width < 10 || WindowRect.Height < 10) return absScreenPos;
            var center = new Vector2(
                WindowRect.X + WindowRect.Width  / 2f,
                WindowRect.Y + WindowRect.Height / 2f);
            var dir = absScreenPos - center;
            var len = dir.Length();
            if (len >= MoveCursorMinOffset) return absScreenPos;
            var unit = len < 0.5f ? new Vector2(0, 1) : dir / len;
            return center + unit * MoveCursorMinOffset;
        }

        /// <summary>True if the movement layer is actively holding a movement key.</summary>
        public static bool IsMovementActive { get; private set; }

        /// <summary>The key currently held for movement (e.g. move-only key T).</summary>
        private static Keys _movementKey;

        /// <summary>Last screen position the movement cursor was set to.</summary>
        private static Vector2 _movementCursorPos;

        /// <summary>True if movement is temporarily suspended for a discrete action.</summary>
        public static bool IsMovementSuspended { get; private set; }




        /// <summary>
        /// Start continuous movement: hold the movement key and set cursor toward target.
        /// Call UpdateMovementCursor() each tick to steer. Movement stays active until
        /// StopMovement() is called or it's suspended by a discrete action.
        /// Does NOT go through the action gate — movement is a background layer.
        /// </summary>
        public static bool StartMovement(Vector2 absScreenPos, Keys moveKey)
        {
            if (TryCaptureReplay("StartMovement", absScreenPos, moveKey)) return true;
            if (!GameIsForeground || HasHeldKeys) return false;
            if (!ClampToWindow(ref absScreenPos)) return false;

            // Move-only walks TO the cursor. If the target is on the player the
            // character stands still. Safety-nudge every call, including the
            // steer-only fast path below.
            absScreenPos = NudgeOffPlayer(absScreenPos);

            // If already moving with the same key and not suspended, just steer cursor.
            // No key release/press needed — the key is already held.
            if (IsMovementActive && _movementKey == moveKey && !IsMovementSuspended)
            {
                SetVirtualCursor(absScreenPos);
                _movementCursorPos = absScreenPos;
                return true;
            }

            // If suspended with the same key, just update the stored cursor position.
            // TickMovementLayer will resume when the minimum delay has elapsed.
            // Don't press KeyDown here — let ResumeMovement handle it with proper timing.
            if (IsMovementActive && _movementKey == moveKey && IsMovementSuspended)
            {
                _movementCursorPos = absScreenPos;
                return true;
            }

            // Switching to a different key — release old, press new
            if (IsMovementActive && _movementKey != moveKey)
            {
                SendKeyUp(_movementKey, "movement");
            }

            // Flush any held modifiers so the move key doesn't register as
            // Ctrl+move (attack-in-place) / Shift+move / Alt+move.
            ReleaseAllModifiersBeforeMove();

            SetVirtualCursor(absScreenPos);
            _movementCursorPos = absScreenPos;
            _movementKey = moveKey;

            IsMovementActive = true;

            // Press the movement key if the input rate allows.
            // If too soon after the last input event, start in suspended state —
            // TickMovementLayer will retry on the next frame via ResumeMovement.
            if (!IsMovementSuspended && CanSendInputEvent)
            {
                SendKeyDown(moveKey, "movement");
                IsMovementSuspended = false;
            }
            else
            {
                IsMovementSuspended = true;
            }

            LogAction("StartMovement", absScreenPos, moveKey, true);
            return true;
        }

        /// <summary>
        /// Update the cursor position while movement is active.
        /// Throttled — only sends cursor update when the target moved significantly
        /// or enough time has passed. Prevents flooding the game with mouse events.
        /// Called every tick by NavigationSystem to steer the character.
        /// </summary>
        private static DateTime _lastCursorUpdate = DateTime.MinValue;
        private const int CursorUpdateMinIntervalMs = 50; // ~20 updates/sec max
        private const float CursorUpdateMinDistSq = 25f;  // 5px minimum change

        public static bool UpdateMovementCursor(Vector2 absScreenPos)
        {
            if (!IsMovementActive || IsMovementSuspended) return false;
            if (TryCaptureReplay("UpdateMovementCursor", absScreenPos)) return true;
            if (!GameIsForeground || HasHeldKeys) return false;
            if (!ClampToWindow(ref absScreenPos)) return false;
            absScreenPos = NudgeOffPlayer(absScreenPos);

            // Throttle: only update if position changed significantly or enough time passed
            var distSq = Vector2.DistanceSquared(absScreenPos, _movementCursorPos);
            var elapsed = (DateTime.Now - _lastCursorUpdate).TotalMilliseconds;
            if (distSq < CursorUpdateMinDistSq && elapsed < CursorUpdateMinIntervalMs)
            {
                return true; // Skip this update — position hasn't changed meaningfully
            }

            SetVirtualCursor(absScreenPos);
            _movementCursorPos = absScreenPos;
            _lastCursorUpdate = DateTime.Now;
            return true;
        }

        /// <summary>
        /// Stop continuous movement and release the held key.
        /// Called when navigation stops, on area change, mode exit, etc.
        /// </summary>
        public static void StopMovement()
        {
            if (!IsMovementActive) return;

            SendKeyUp(_movementKey, "stop");
            IsMovementActive = false;
            IsMovementSuspended = false;
        }

        /// <summary>
        /// Suspend movement temporarily for a discrete action (click, targeted skill).
        /// Before releasing the move key, snaps the cursor to the player's screen position
        /// (≈ window center). Since the move-only skill walks toward the cursor position,
        /// this tells the game "walk to where you already are" — effectively a stop command.
        /// Without this, releasing the key leaves the character walking toward the last
        /// cursor target (potentially far away), causing sustained drift during the click.
        /// </summary>
        public static void SuspendMovement()
        {
            if (!IsMovementActive || IsMovementSuspended) return;

            // Snap cursor to player position (screen center) while key is still held.
            // The game processes this on the next tick: "walk to here" = stop in place.
            // Then we release the key, and the character has minimal residual movement.
            if (WindowRect.Width > 10 && WindowRect.Height > 10)
            {
                var playerScreenPos = new Vector2(
                    WindowRect.X + WindowRect.Width / 2f,
                    WindowRect.Y + WindowRect.Height / 2f);
                SetVirtualCursor(playerScreenPos);
            }

            SendKeyUp(_movementKey, "suspend");
            IsMovementSuspended = true;
        }

        /// <summary>
        /// Resume movement after a discrete action completes.
        /// Re-presses the movement key and restores cursor to last movement position.
        /// Enforces a minimum delay since the key was released (SuspendMovement)
        /// to avoid rapid KeyUp→KeyDown patterns that trigger anti-cheat.
        /// Called automatically by TickMovementLayer().
        /// </summary>
        public static void ResumeMovement()
        {
            if (!IsMovementActive || !IsMovementSuspended) return;

            // Enforce global input rate limit before re-pressing the movement key
            if (!CanSendInputEvent) return;

            // Same guards as StartMovement — cursor off player, no stuck modifiers.
            var target = NudgeOffPlayer(_movementCursorPos);
            _movementCursorPos = target;
            ReleaseAllModifiersBeforeMove();
            SetVirtualCursor(target);
            SendKeyDown(_movementKey, "resume");
            IsMovementSuspended = false;
        }

        /// <summary>
        /// Force-refresh the held movement key in BackgroundMode (KeyUp + fresh KeyDown at
        /// current target). Recovers immediately if PoE stopped walking after grazing an obstacle.
        /// </summary>
        public static void RefreshMovementKey()
        {
            if (!BackgroundMode || !IsMovementActive || IsMovementSuspended) return;
            if (HasHeldModifiers || HasHeldKeys || IsBatchRunning) return;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero || GetForegroundWindow() != hwnd) return;
            var target = NudgeOffPlayer(_movementCursorPos);
            _movementCursorPos = target;
            PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)(_movementKey & Keys.KeyCode),
                MakeKeyLParam(_movementKey, isUp: true, isRepeat: false));
            SetVirtualCursor(target);
            PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(_movementKey & Keys.KeyCode),
                MakeKeyLParam(_movementKey, isUp: false, isRepeat: false));
            _lastMoveKeyRefresh = DateTime.Now;
        }

        /// <summary>
        /// Tick the movement layer. Call once per frame from BotCore.
        /// Auto-resumes movement after discrete actions complete, and in BackgroundMode
        /// re-asserts held WM_KEYDOWN when PoE regains focus or periodically while moving.
        /// </summary>
        public static void TickMovementLayer()
        {
            if (!GameIsForeground) return;

            if (BackgroundMode)
            {
                var hwnd = ResolveHwnd();
                bool isRealFg = hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;
                var now = DateTime.Now;

                // Focus regained (unfocused -> focused): immediately re-send fresh WM_KEYDOWN
                // for active movement and held channel skills (keys posted while unfocused were
                // dropped by PoE's 3D world focus gate).
                if (isRealFg && !_wasRealForeground)
                {
                    if (IsMovementActive && !IsMovementSuspended && !HasHeldModifiers && !HasHeldKeys)
                    {
                        SetVirtualCursor(NudgeOffPlayer(_movementCursorPos));
                        PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(_movementKey & Keys.KeyCode),
                            MakeKeyLParam(_movementKey, isUp: false, isRepeat: false));
                        _lastMoveKeyRefresh = now;
                    }
                    foreach (var k in _heldKeys.Keys)
                    {
                        PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(k & Keys.KeyCode),
                            MakeKeyLParam(k, isUp: false, isRepeat: false));
                    }
                    _lastHeldKeyRefresh = now;
                }
                _wasRealForeground = isRealFg;

                // Periodic fresh-keydown keepalive while holding movement key in BackgroundMode.
                // Using isRepeat: false ensures PoE re-evaluates movement toward the current
                // virtual cursor even if the character briefly bumped an obstacle/corner.
                if (isRealFg && IsMovementActive && !IsMovementSuspended &&
                    !HasHeldModifiers && !HasHeldKeys && !IsBatchRunning &&
                    (now - _lastMoveKeyRefresh).TotalMilliseconds >= 350)
                {
                    _lastMoveKeyRefresh = now;
                    SetVirtualCursor(NudgeOffPlayer(_movementCursorPos));
                    PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(_movementKey & Keys.KeyCode),
                        MakeKeyLParam(_movementKey, isUp: false, isRepeat: false));
                }
            }
            else if (IsMovementActive && !IsMovementSuspended && IsRealForeground &&
                     !HasHeldModifiers && !HasHeldKeys && !IsBatchRunning)
            {
                // Foreground safety resync: if Windows reports the movement key was dropped
                // (e.g., focus switch swallowed KeyDown or external release), re-press it cleanly.
                const int mask = unchecked((short)0x8000);
                if ((GetAsyncKeyState((int)(_movementKey & Keys.KeyCode)) & mask) == 0 &&
                    CanSendInputEvent &&
                    (DateTime.Now - _lastMoveKeyRefresh).TotalMilliseconds >= 350)
                {
                    _lastMoveKeyRefresh = DateTime.Now;
                    ReleaseAllModifiersBeforeMove();
                    SetVirtualCursor(NudgeOffPlayer(_movementCursorPos));
                    SendKeyDown(_movementKey, "resync");
                }
            }

            if (!IsMovementActive || !IsMovementSuspended) return;

            // Don't resume movement while modifier keys OR channel skill keys (e.g. Cyclone)
            // are held. Pressing Move-Only while channeling cancels Cyclone and resets its stages.
            if (HasHeldModifiers || HasHeldKeys) return;

            // Auto-resume when the discrete action's gate has cleared.
            // ResumeMovement internally checks CanSendInputEvent for rate limiting.
            if (CanAct)
                ResumeMovement();

            // Safety: force-resume if suspended too long (action got stuck)
            if (IsMovementSuspended && (DateTime.Now - _lastInputEvent).TotalMilliseconds > 2000)
                ResumeMovement();
        }

        // ══════════════════════════════════════════════════════════════
        // Replay mode — captures actions without sending real input
        // ══════════════════════════════════════════════════════════════

        /// <summary>
        /// When true, all action methods log to CapturedActions but don't call Input.*.
        /// CanAct always returns true. Used by offline replay harness.
        /// </summary>
        public static bool ReplayMode { get; set; }

        /// <summary>Actions captured during replay mode. Harvest and clear after each tick.</summary>
        public static readonly List<ReplayCapturedAction> CapturedActions = new();

        /// <summary>Harvest all captured actions and clear the list.</summary>
        public static List<ReplayCapturedAction> HarvestCapturedActions()
        {
            var actions = new List<ReplayCapturedAction>(CapturedActions);
            CapturedActions.Clear();
            return actions;
        }

        public class ReplayCapturedAction
        {
            public string Type { get; set; } = ""; // Click, PressKey, CursorPressKey, HoldKey, etc.
            public float? X { get; set; }
            public float? Y { get; set; }
            public int? Key { get; set; } // Keys enum cast to int
            public DateTime Timestamp { get; set; } = DateTime.Now;
        }

        private static bool TryCaptureReplay(string type, Vector2? pos = null, Keys? key = null)
        {
            if (!ReplayMode) return false;
            CapturedActions.Add(new ReplayCapturedAction
            {
                Type = type,
                X = pos?.X,
                Y = pos?.Y,
                Key = key.HasValue ? (int)key.Value : null,
            });
            return true; // Action "succeeded" in replay mode
        }

        // ══════════════════════════════════════════════════════════════
        // Held key tracking (channeling skills)
        // Keys held down without immediate release. Tracked so they can be
        // safely released on interruption (mode exit, phase change, new action).
        // ══════════════════════════════════════════════════════════════

        /// <summary>Currently held keys and when they were pressed.</summary>
        private static readonly Dictionary<Keys, DateTime> _heldKeys = new();

        /// <summary>Auto-release held keys after this many seconds (safety watchdog).</summary>
        public static float HeldKeyTimeoutSeconds = 5f;

        /// <summary>True if any keys are currently held down.</summary>
        public static bool HasHeldKeys => _heldKeys.Count > 0;

        /// <summary>True if a modifier key (Ctrl, Shift, Alt) is currently held.
        /// Used to block overlay key presses that would combine with the modifier.</summary>
        public static bool HasHeldModifiers => _heldKeys.Keys.Any(k =>
            k == Keys.LControlKey || k == Keys.RControlKey || k == Keys.ControlKey ||
            k == Keys.LShiftKey || k == Keys.RShiftKey || k == Keys.ShiftKey ||
            k == Keys.LMenu || k == Keys.RMenu || k == Keys.Menu);

        /// <summary>Check if a specific key is currently held.</summary>
        public static bool IsHeld(Keys key) => _heldKeys.ContainsKey(key);

        /// <summary>
        /// Register a key as held in the tracking map (for watchdog/release).
        /// Use when KeyDown is sent directly (bypassing HoldKey) to ensure
        /// ReleaseAllKeys and the watchdog know about it.
        /// </summary>
        public static void TrackHeldKey(Keys key) => _heldKeys[key] = DateTime.Now;

        /// <summary>
        /// Hold a key down (KeyDown without KeyUp). The key stays held until
        /// ReleaseKey, ReleaseAllKeys, or the timeout watchdog releases it.
        /// Automatically releases any previously held instance of this key.
        /// </summary>
        public static bool HoldKey(Keys key)
        {
            if (TryCaptureReplay("HoldKey", key: key)) return true;
            if (!CanAct) return false;

            SuspendMovement();

            // Release if already held (prevents double-down)
            if (_heldKeys.ContainsKey(key))
            {
                SendKeyUp(key);
            }

            SendKeyDown(key);
            _heldKeys[key] = DateTime.Now;
            NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
            return true;
        }

        /// <summary>
        /// Hold a key at a screen position (for targeted channeling skills).
        /// Moves cursor to position, then holds the key down.
        /// </summary>
        public static bool HoldKeyAt(Vector2 absPos, Keys key)
        {
            if (TryCaptureReplay("HoldKeyAt", absPos, key)) return true;
            if (!CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;

            SuspendMovement();

            // Release if already held
            if (_heldKeys.ContainsKey(key))
                SendKeyUp(key);

            var moveMs = EstimateMoveMs(absPos);
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + ActionCooldownMs);
            _ = DoHoldKeyAt(absPos, key);
            return true;
        }

        private static async Task DoHoldKeyAt(Vector2 absPos, Keys key)
        {
            await MoveCursorTo(absPos);
            await Task.Delay(RandSettle());
            await SendDelay();
            SendKeyDown(key);
            _heldKeys[key] = DateTime.Now;
        }

        /// <summary>Release a specific held key.</summary>
        public static void ReleaseKey(Keys key)
        {
            if (_heldKeys.Remove(key))
                SendKeyUp(key);
        }

        /// <summary>
        /// Release ALL held keys. Called automatically before new actions,
        /// on mode exit, area change, and phase transitions.
        /// </summary>
        public static void ReleaseAllKeys()
        {
            if (_heldKeys.Count > 0)
            {
                foreach (var key in _heldKeys.Keys)
                    SendKeyUp(key);
                _heldKeys.Clear();
            }
        }

        /// <summary>
        /// Tick the held key watchdog. Call once per frame from BotCore.
        /// Auto-releases keys held longer than HeldKeyTimeoutSeconds.
        /// </summary>
        public static void TickHeldKeys()
        {
            if (_heldKeys.Count == 0) return;

            var now = DateTime.Now;
            var expired = new List<Keys>();
            foreach (var (key, pressedAt) in _heldKeys)
            {
                if ((now - pressedAt).TotalSeconds >= HeldKeyTimeoutSeconds)
                    expired.Add(key);
            }

            foreach (var key in expired)
            {
                SendKeyUp(key);
                _heldKeys.Remove(key);
            }

            // Periodic repeat keepalive for held channel keys (e.g. Cyclone) in BackgroundMode
            if (BackgroundMode && _heldKeys.Count > 0 && !IsBatchRunning &&
                (now - _lastHeldKeyRefresh).TotalMilliseconds >= 350)
            {
                var hwnd = ResolveHwnd();
                if (hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd)
                {
                    _lastHeldKeyRefresh = now;
                    foreach (var k in _heldKeys.Keys)
                    {
                        if (k is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey or
                                 Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey or
                                 Keys.Menu or Keys.LMenu or Keys.RMenu)
                            continue;
                        PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(k & Keys.KeyCode),
                            MakeKeyLParam(k, isUp: false, isRepeat: true));
                    }
                }
            }
        }

        // ══════════════════════════════════════════════════════════════
        // Gaussian delay generation (Box-Muller transform)
        // Human reaction times follow normal distribution, not uniform.
        // ══════════════════════════════════════════════════════════════

        /// <summary>Mean settle delay in ms (cursor → click).</summary>
        public const float SettleMeanMs = 40f;
        /// <summary>Settle delay standard deviation.</summary>
        public const float SettleStdDevMs = 7f;

        /// <summary>Mean key/button hold duration in ms.</summary>
        public const float HoldMeanMs = 28f;
        /// <summary>Hold duration standard deviation.</summary>
        public const float HoldStdDevMs = 6f;

        /// <summary>Minimum delay for any Gaussian sample (floor).</summary>
        private const int DelayFloorMs = 15;
        /// <summary>Maximum delay for any Gaussian sample (ceiling).</summary>
        private const int DelayCeilingMs = 85;

        /// <summary>
        /// Generate a Gaussian-distributed random delay using Box-Muller transform.
        /// More human-like than uniform Random.Next — clusters around the mean
        /// with occasional faster/slower outliers.
        /// </summary>
        private static int GaussianDelay(float mean, float stdDev)
        {
            // Box-Muller: two uniform randoms → one normal random
            double u1 = 1.0 - _rng.NextDouble(); // (0, 1]
            double u2 = _rng.NextDouble();        // [0, 1)
            double normal = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
            int result = (int)(mean + stdDev * normal);
            return Math.Clamp(result, DelayFloorMs, DelayCeilingMs);
        }

        public static int RandSettle() => GaussianDelay(SettleMeanMs, SettleStdDevMs);
        public static int RandHold() => GaussianDelay(HoldMeanMs, HoldStdDevMs);

        // ══════════════════════════════════════════════════════════════
        // Mouse movement interpolation
        // Instead of teleporting the cursor, move it in steps along
        // a slightly randomized path. Duration scales with distance.
        // ══════════════════════════════════════════════════════════════

        /// <summary>Min ms for cursor travel (very short moves).</summary>
        private const int MoveMinMs = 10;
        /// <summary>Max ms for cursor travel (full screen moves).</summary>
        private const int MoveMaxMs = 45;
        /// <summary>Distance in pixels that maps to MoveMaxMs.</summary>
        private const float MoveMaxDistance = 2000f;
        /// <summary>Number of intermediate points for interpolation.</summary>
        private const int MoveSteps = 5;
        /// <summary>Max perpendicular pixel offset for path randomization.</summary>
        private const float MoveJitterPx = 1.2f;
        /// <summary>Max random pixel offset applied to final cursor landing position.</summary>
        private const float LandingJitterPx = 0.8f;

        /// <summary>
        /// Interpolate cursor from current position to target over a distance-proportional duration.
        /// Path has slight random perpendicular jitter for organic movement.
        /// </summary>
        private static async Task MoveCursorTo(Vector2 target)
        {
            if (!GameIsForeground || CheckUserMouseActivity()) return;
            var start = GetCurrentCursorAbsPos();
            var delta = target - start;
            var dist = delta.Length();

            if (dist < 5f)
            {
                // Too close to bother interpolating
                if (GameIsForeground && !IsUserMouseYielding)
                    SetVirtualCursor(target);
                return;
            }

            // Duration scales linearly with distance, clamped
            float t = Math.Clamp(dist / MoveMaxDistance, 0f, 1f);
            int totalMs = MoveMinMs + (int)((MoveMaxMs - MoveMinMs) * t);
            int stepDelayMs = Math.Max(1, totalMs / MoveSteps);

            // Perpendicular direction for jitter
            var perp = Vector2.Normalize(new Vector2(-delta.Y, delta.X));

            for (int i = 1; i <= MoveSteps; i++)
            {
                if (!GameIsForeground || CheckUserMouseActivity()) return;
                float progress = (float)i / MoveSteps;
                var pos = start + delta * progress;

                // Add slight perpendicular jitter (not on final step)
                if (i < MoveSteps)
                {
                    float jitter = (float)(_rng.NextDouble() * 2 - 1) * MoveJitterPx;
                    // Taper jitter: strongest in the middle, zero at endpoints
                    float taper = 1f - Math.Abs(progress - 0.5f) * 2f;
                    pos += perp * jitter * taper;
                }

                SetVirtualCursor(pos);
                await Task.Delay(stepDelayMs);
            }

            // Land with slight random offset — avoids pixel-perfect cursor patterns
            var jitterX = (float)(_rng.NextDouble() * 2 - 1) * LandingJitterPx;
            var jitterY = (float)(_rng.NextDouble() * 2 - 1) * LandingJitterPx;
            SetVirtualCursor(target + new Vector2(jitterX, jitterY));
        }

        // ── Cursor + key press (walk commands, targeted skills) ──

        /// <summary>Move cursor, settle, press+hold+release key. Suspends continuous movement if active.</summary>
        public static bool CursorPressKey(Vector2 absPos, Keys key)
        {
            if (TryCaptureReplay("CursorPressKey", absPos, key)) return true;
            if (!CanAct) { LogAction("CursorPressKey", absPos, key, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("CursorPressKey", absPos, key, false); return false; }
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            var settle = RandSettle();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + settle + hold + ActionCooldownMs);
            _ = DoCursorPressKey(absPos, key, settle, hold);
            LogAction("CursorPressKey", absPos, key, true);
            return true;
        }

        /// <summary>Check whether the OS currently sees a key as physically/logically pressed (foreground safety check).</summary>
        public static bool IsOsKeyDown(Keys key)
        {
            if (BackgroundMode) return true;
            const int mask = unchecked((short)0x8000);
            return (GetAsyncKeyState((int)(key & Keys.KeyCode)) & mask) != 0;
        }

        /// <summary>Fast movement-skill press (Leap Slam / Frostblink) along the travel vector.
        /// Respects CanAct gate, skips slow center-snapping SuspendMovement & multi-step walk,
        /// and keeps cursor aimed forward so traversal chains fluidly.</summary>
        public static bool DashPressKey(Vector2 absPos, Keys key, bool instantSkill = false)
        {
            if (TryCaptureReplay("DashPressKey", absPos, key)) return true;
            if (!CanAct || !GameIsForeground) { LogAction("DashPressKey", absPos, key, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("DashPressKey", absPos, key, false); return false; }

            // Release move-only key without snapping cursor back to screen center
            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "dash-suspend");
                IsMovementSuspended = true;
            }
            if (!instantSkill)
                ReleaseAllKeys();

            var settle = instantSkill ? 14 : 18;
            var hold = 24;
            NextActionAt = DateTime.Now.AddMilliseconds(settle + hold + Math.Min(ActionCooldownMs, 55));
            _ = DoFastDodgeCursorPressKey(absPos, key, settle, hold);
            LogAction("DashPressKey", absPos, key, true);
            return true;
        }

        /// <summary>Force cursor+key press, bypassing the input gate. For dodge — survival trumps input cadence.
        /// Snaps cursor immediately with minimal settle so instant blinks (Frostblink) beat lethal slams.</summary>
        public static bool ForceCursorPressKey(Vector2 absPos, Keys key, bool instantSkill = false)
        {
            if (!GameIsForeground) { LogAction("ForceCursorPressKey", absPos, key, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("ForceCursorPressKey", absPos, key, false); return false; }
            SuspendMovement();
            if (!instantSkill)
                ReleaseAllKeys();
            var settle = instantSkill ? 18 : 28;
            var hold = Math.Min(RandHold(), 32);
            NextActionAt = DateTime.Now.AddMilliseconds(settle + hold + Math.Min(ActionCooldownMs, 80));
            _ = DoFastDodgeCursorPressKey(absPos, key, settle, hold);
            LogAction("ForceCursorPressKey", absPos, key, true);
            return true;
        }

        private static async Task DoFastDodgeCursorPressKey(Vector2 absPos, Keys key, int settleMs, int holdMs)
        {
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                if (!GameIsForeground) return;
                SetVirtualCursor(absPos);
                await Task.Delay(settleMs);
                if (!GameIsForeground) return;
                // Re-assert exact dodge cursor right before key down so Frostblink always lands on target
                SetVirtualCursor(absPos);
                MarkInputEvent("KeyDown", $"{key} dodge");
                DispatchKeyDown(key);
                await Task.Delay(holdMs);
                MarkInputEvent("KeyUp", $"{key} dodge");
                DispatchKeyUp(key);
            }
            finally
            {
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        private static async Task DoCursorPressKey(Vector2 absPos, Keys key, int settleMs, int holdMs,
            Func<Vector2?>? positionCorrection = null)
        {
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                await MoveCursorTo(absPos);
                await Task.Delay(settleMs);

                // Final position correction — snap to where the target is NOW
                var corrected = positionCorrection?.Invoke();
                if (corrected.HasValue)
                    SetVirtualCursor(corrected.Value);

                await SendDelay();
                SendKeyDown(key);
                await Task.Delay(holdMs);
                await SendDelay();
                SendKeyUp(key);
            }
            finally
            {
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        // ── Key press only (self-cast, flasks — no cursor move) ──

        /// <summary>Press and release a key. Returns false if gate is closed. Suspends movement.</summary>
        public static bool PressKey(Keys key)
        {
            if (TryCaptureReplay("PressKey", key: key)) return true;
            if (!CanAct) { LogAction("PressKey", null, key, false); return false; }
            SuspendMovement();
            ReleaseAllKeys();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(hold + ActionCooldownMs);
            _ = DoPressKey(key, hold);
            LogAction("PressKey", null, key, true);
            return true;
        }

        /// <summary>
        /// Press and release a key WITHOUT interrupting continuous movement.
        /// For self-cast skills (buffs, guards, flasks) that don't need cursor positioning.
        /// Uses a shorter gate since no cursor movement is involved.
        /// </summary>
        public static bool PressKeyOverlay(Keys key)
        {
            if (TryCaptureReplay("PressKeyOverlay", key: key)) return true;
            if (!CanAct) { LogAction("PressKeyOverlay", null, key, false); return false; }
            // Block overlay keys while a modifier is held (e.g. Ctrl held for batch stash transfers).
            // Firing a flask key while Ctrl is down would send Ctrl+flask_key instead of just flask_key.
            // Held skill keys (channel attacks) are fine — only actual modifiers cause combo issues.
            if (HasHeldModifiers) { LogAction("PressKeyOverlay", null, key, false); return false; }
            // Do NOT suspend movement or release held keys — this fires alongside movement
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(hold + ActionCooldownMs);
            _ = DoPressKey(key, hold);
            LogAction("PressKeyOverlay", null, key, true);
            return true;
        }

        /// <summary>
        /// Emergency overlay key press (e.g. Life/Mana Flask) that bypasses CanAct so an in-flight
        /// click, dash, or skill never blocks life-saving flasks. Never touches cursor, never suspends
        /// movement, and never releases held channel keys (e.g. Cyclone).
        /// </summary>
        public static bool ForcePressKeyOverlay(Keys key)
        {
            if (TryCaptureReplay("ForcePressKeyOverlay", key: key)) return true;
            if (!GameIsForeground || HasHeldModifiers || IsBatchRunning)
            {
                LogAction("ForcePressKeyOverlay", null, key, false);
                return false;
            }
            var hold = Math.Min(RandHold(), 35);
            _ = DoForcePressKey(key, hold);
            LogAction("ForcePressKeyOverlay", null, key, true);
            return true;
        }

        private static async Task DoForcePressKey(Keys key, int holdMs)
        {
            if (!GameIsForeground) return;
            // Log rate without tripping _lastInputEvent / HardFloorMs so emergency Life/Mana flasks
            // NEVER black out ThreatSystem dodges, CombatSystem, or Cyclone steering for 85ms!
            LogRawInput("KeyDown", $"{key} emergency-overlay");
            DispatchKeyDown(key);
            await Task.Delay(holdMs);
            LogRawInput("KeyUp", $"{key} emergency-overlay");
            DispatchKeyUp(key);
        }

        private static async Task DoPressKey(Keys key, int holdMs)
        {
            await SendDelay();
            SendKeyDown(key);
            await Task.Delay(holdMs);
            await SendDelay();
            SendKeyUp(key);
        }

        // ── Mouse clicks ──

        /// <summary>Move cursor, settle, left-click (hold+release). Suspends continuous movement.</summary>
        public static bool Click(Vector2 absPos, Func<Vector2?>? positionCorrection = null)
        {
            if (TryCaptureReplay("Click", absPos)) return true;
            if (!CanAct) { LogAction("Click", absPos, null, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("Click", absPos, null, false); return false; }
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            var settle = RandSettle();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + settle + hold + ActionCooldownMs);
            _ = DoClick(absPos, rightClick: false, settle, hold, positionCorrection);
            LogAction("Click", absPos, null, true);
            return true;
        }

        /// <summary>Move cursor to position without clicking. Suspends continuous movement.</summary>
        public static bool MoveMouse(Vector2 absPos)
        {
            if (TryCaptureReplay("MoveMouse", absPos)) return true;
            if (!CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + ActionCooldownMs);
            _ = MoveCursorTo(absPos);
            return true;
        }

        /// <summary>Move cursor, settle, right-click. Suspends continuous movement.</summary>
        public static bool RightClick(Vector2 absPos)
        {
            if (TryCaptureReplay("RightClick", absPos)) return true;
            if (!CanAct) { LogAction("RightClick", absPos, null, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("RightClick", absPos, null, false); return false; }
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            var settle = RandSettle();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + settle + hold + ActionCooldownMs);
            _ = DoClick(absPos, rightClick: true, settle, hold);
            LogAction("RightClick", absPos, null, true);
            return true;
        }

        private static async Task DoClick(Vector2 absPos, bool rightClick, int settleMs, int holdMs,
            Func<Vector2?>? positionCorrection = null)
        {
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                await MoveCursorTo(absPos);
                await Task.Delay(settleMs);

                // Final position correction — snap cursor to where the target is NOW,
                // not where it was when the click was initiated. During the interpolation +
                // settle (~100-150ms), the player character continues sliding from momentum,
                // shifting all screen-space label/entity positions. The correction callback
                // provides fresh coordinates (e.g., re-reading a ground label's ClientRect).
                // The cursor is already very close — this is just a small snap correction.
                var corrected = positionCorrection?.Invoke();
                if (corrected.HasValue)
                    SetVirtualCursor(corrected.Value);

                await SendDelay();
                if (rightClick)
                {
                    SendRightDown();
                    await Task.Delay(holdMs);
                    await SendDelay();
                    SendRightUp();
                }
                else
                {
                    SendLeftDown();
                    await Task.Delay(holdMs);
                    await SendDelay();
                    SendLeftUp();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>Ctrl+left-click (stash transfers). Suspends continuous movement.</summary>
        public static bool CtrlClick(Vector2 absPos)
        {
            if (TryCaptureReplay("CtrlClick", absPos)) return true;
            if (!CanAct) { LogAction("CtrlClick", absPos, null, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("CtrlClick", absPos, null, false); return false; }
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            var settle = RandSettle();
            var hold = RandHold();
            // Ctrl down + settle + cursor move + settle + click hold + release + ctrl up
            NextActionAt = DateTime.Now.AddMilliseconds(hold + moveMs + settle + hold + ActionCooldownMs);
            _ = DoCtrlClick(absPos, settle, hold);
            LogAction("CtrlClick", absPos, null, true);
            return true;
        }

        private static async Task DoCtrlClick(Vector2 absPos, int settleMs, int holdMs)
        {
            await SendDelay();
            SendKeyDown(Keys.ControlKey, "ctrl");
            await Task.Delay(holdMs);
            await MoveCursorTo(absPos);
            await Task.Delay(settleMs);
            await SendDelay();
            SendLeftDown("ctrl-click");
            await Task.Delay(holdMs);
            await SendDelay();
            SendLeftUp("ctrl-click");
            await Task.Delay(holdMs);
            await SendDelay();
            SendKeyUp(Keys.ControlKey, "ctrl");
        }

        /// <summary>
        /// Left-click while a modifier key is already held (e.g. Ctrl held for batch stash transfers).
        /// Does NOT call ReleaseAllKeys — the caller is responsible for holding/releasing the modifier.
        /// Lighter than CtrlClick: skips Ctrl down/up per item, just moves cursor and clicks.
        /// </summary>
        public static bool ClickWithModifierHeld(Vector2 absPos)
        {
            if (TryCaptureReplay("ClickWithModifierHeld", absPos)) return true;
            if (!CanAct) { LogAction("ClickWithModifierHeld", absPos, null, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("ClickWithModifierHeld", absPos, null, false); return false; }
            SuspendMovement();
            // Do NOT call ReleaseAllKeys — modifier must stay held
            var moveMs = EstimateMoveMs(absPos);
            var settle = RandSettle();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + settle + hold + ActionCooldownMs);
            _ = DoClickWithModifierHeld(absPos, settle, hold);
            LogAction("ClickWithModifierHeld", absPos, null, true);
            return true;
        }

        private static async Task DoClickWithModifierHeld(Vector2 absPos, int settleMs, int holdMs)
        {
            await MoveCursorTo(absPos);
            await Task.Delay(settleMs);
            await SendDelay();
            SendLeftDown("modifier-click");
            await Task.Delay(holdMs);
            await SendDelay();
            SendLeftUp("modifier-click");
        }

        // ── Batch operations ──

        /// <summary>
        /// Whether a batch operation (CtrlClickBatch) is currently executing.
        /// While true, the tick loop should not try to start new actions.
        /// </summary>
        public static bool IsBatchRunning { get; private set; }

        /// <summary>
        /// Execute a batch of Ctrl+click operations as a single async sequence.
        /// Holds Ctrl down, clicks each position with randomized timing, then releases Ctrl.
        /// Bypasses the tick-level input gating — the sequence manages its own timing.
        /// Does not break out early; executes the full list.
        /// </summary>
        /// <param name="positions">Absolute screen positions to Ctrl+click.</param>
        /// <param name="onComplete">Called when the batch finishes (success or empty).</param>
        public static bool CtrlClickBatch(IReadOnlyList<Vector2> positions, Action<int>? onComplete = null)
        {
            if (IsBatchRunning) return false;
            if (positions.Count == 0)
            {
                onComplete?.Invoke(0);
                return true;
            }

            SuspendMovement();
            ReleaseAllKeys();
            IsBatchRunning = true;

            // Estimate total duration for gate: (move + settle + hold + cooldown) per item + ctrl hold/release
            var totalMs = positions.Count * (MoveMaxMs + (int)SettleMeanMs + (int)HoldMeanMs + ActionCooldownMs) + 200;
            NextActionAt = DateTime.Now.AddMilliseconds(totalMs);

            _ = DoCtrlClickBatch(positions, onComplete);
            LogAction("CtrlClickBatch", null, null, true);
            return true;
        }

        private static async Task DoCtrlClickBatch(IReadOnlyList<Vector2> positions, Action<int>? onComplete)
        {
            int clicked = 0;
            try
            {
                // Press Ctrl
                await SendDelay();
                DispatchKeyDown(Keys.ControlKey);
                MarkInputEvent("KeyDown", "Ctrl batch-start");
                await Task.Delay(RandHold());

                for (int i = 0; i < positions.Count; i++)
                {
                    if (!GameIsForeground) break;
                    var pos = positions[i];

                    // Move cursor
                    await MoveCursorTo(pos);
                    if (!GameIsForeground) break;
                    await Task.Delay(RandSettle());
                    if (!GameIsForeground) break;

                    // Click
                    await SendDelay();
                    if (!GameIsForeground) break;
                    DispatchLeftDown();
                    MarkInputEvent("LeftDown", $"batch-click {i + 1}/{positions.Count}");
                    await Task.Delay(RandHold());
                    DispatchLeftUp();
                    MarkInputEvent("LeftUp", $"batch-click {i + 1}/{positions.Count}");

                    clicked++;

                    // Inter-item delay: random + action cooldown
                    if (i < positions.Count - 1)
                        await Task.Delay(ActionCooldownMs + _rng.Next(20, 80));
                }

                // Release Ctrl
                await Task.Delay(RandHold());
                DispatchKeyUp(Keys.ControlKey);
                MarkInputEvent("KeyUp", "Ctrl batch-end");
            }
            catch (Exception ex)
            {
                // Safety: always release Ctrl
                try { DispatchKeyUp(Keys.ControlKey); } catch { }
                LogRawInput("BatchError", ex.Message);
            }
            finally
            {
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                onComplete?.Invoke(clicked);
            }
        }

        /// <summary>
        /// Pure PostMessage item transfer: Left-Click pickup at <paramref name="fromAbsPos"/>,
        /// then Left-Click drop at <paramref name="toAbsPos"/>. Does NOT require OS Ctrl key
        /// state (GetKeyState/SendInput) and NEVER moves the user's physical mouse.
        /// </summary>
        public static bool PickAndPlace(Vector2 fromAbsPos, Vector2 toAbsPos)
        {
            if (TryCaptureReplay("PickAndPlace", fromAbsPos)) return true;
            if (!CanAct) { LogAction("PickAndPlace", fromAbsPos, null, false); return false; }
            if (!ClampToWindow(ref fromAbsPos) || !ClampToWindow(ref toAbsPos))
            {
                LogAction("PickAndPlace", fromAbsPos, null, false);
                return false;
            }
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(fromAbsPos) + EstimateMoveMs(toAbsPos);
            var settle = RandSettle();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + 2 * (settle + hold) + 250 + ActionCooldownMs);
            _ = DoPickAndPlace(fromAbsPos, toAbsPos, settle, hold);
            LogAction("PickAndPlace", fromAbsPos, null, true);
            return true;
        }

        private static async Task DoPickAndPlace(Vector2 fromAbsPos, Vector2 toAbsPos, int settleMs, int holdMs)
        {
            await MoveCursorTo(fromAbsPos);
            await Task.Delay(settleMs);
            await SendDelay();
            SendLeftDown("pick-from");
            await Task.Delay(holdMs);
            await SendDelay();
            SendLeftUp("pick-from");

            await Task.Delay(120);

            await MoveCursorTo(toAbsPos);
            await Task.Delay(settleMs);
            await SendDelay();
            SendLeftDown("place-to");
            await Task.Delay(holdMs);
            await SendDelay();
            SendLeftUp("place-to");
        }

        /// <summary>
        /// Smooth left-mouse-button drag from <paramref name="fromAbsPos"/> to <paramref name="toAbsPos"/>
        /// (used to pan the Atlas canvas when a target node is off-screen or behind a sidebar).
        /// Works in both foreground and BackgroundMode and always releases LMB in a finally block.
        /// </summary>
        public static bool Drag(Vector2 fromAbsPos, Vector2 toAbsPos)
        {
            if (TryCaptureReplay("Drag", fromAbsPos)) return true;
            if (!CanAct) { LogAction("Drag", fromAbsPos, null, false); return false; }
            if (!ClampToWindow(ref fromAbsPos) || !ClampToWindow(ref toAbsPos))
            {
                LogAction("Drag", fromAbsPos, null, false);
                return false;
            }
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(fromAbsPos) + EstimateMoveMs(toAbsPos) + 120;
            var settle = RandSettle();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + settle + 180 + ActionCooldownMs);
            _ = DoDrag(fromAbsPos, toAbsPos, settle);
            LogAction("Drag", fromAbsPos, null, true);
            return true;
        }

        private static async Task DoDrag(Vector2 fromAbsPos, Vector2 toAbsPos, int settleMs)
        {
            bool pressed = false;
            try
            {
                await MoveCursorTo(fromAbsPos);
                await Task.Delay(settleMs);
                await SendDelay();
                if (!GameIsForeground || CheckUserMouseActivity()) return;

                SendLeftDown("drag-start");
                pressed = true;
                await Task.Delay(55);
                await MoveCursorTo(toAbsPos);
                await Task.Delay(55);
            }
            catch (Exception ex)
            {
                LogRawInput("DragError", ex.Message);
            }
            finally
            {
                if (pressed)
                    SendLeftUp("drag-end");
            }
        }

        /// <summary>
        /// Batch version of PickAndPlace for Stash &lt;-&gt; Inventory transfers in BackgroundMode.
        /// Pure Win32 PostMessage Left-Click pickup + Left-Click drop — zero Ctrl / SendInput / mouse stealing.
        /// </summary>
        public static bool PickAndPlaceBatch(IReadOnlyList<(Vector2 From, Vector2 To)> moves, Action<int>? onComplete = null)
        {
            if (IsBatchRunning) return false;
            if (moves.Count == 0)
            {
                onComplete?.Invoke(0);
                return true;
            }

            SuspendMovement();
            ReleaseAllKeys();
            IsBatchRunning = true;

            var totalMs = moves.Count * (2 * (MoveMaxMs + (int)SettleMeanMs + (int)HoldMeanMs) + 250 + ActionCooldownMs) + 300;
            NextActionAt = DateTime.Now.AddMilliseconds(totalMs);

            _ = DoPickAndPlaceBatch(moves, onComplete);
            LogAction("PickAndPlaceBatch", null, null, true);
            return true;
        }

        private static async Task DoPickAndPlaceBatch(IReadOnlyList<(Vector2 From, Vector2 To)> moves, Action<int>? onComplete)
        {
            int moved = 0;
            try
            {
                for (int i = 0; i < moves.Count; i++)
                {
                    var from = moves[i].From;
                    var to = moves[i].To;
                    if (!ClampToWindow(ref from) || !ClampToWindow(ref to))
                        continue;

                    await MoveCursorTo(from);
                    await Task.Delay(RandSettle());
                    await SendDelay();
                    DispatchLeftDown();
                    MarkInputEvent("LeftDown", $"pick {i + 1}/{moves.Count}");
                    await Task.Delay(RandHold());
                    DispatchLeftUp();
                    MarkInputEvent("LeftUp", $"pick {i + 1}/{moves.Count}");

                    await Task.Delay(110);

                    await MoveCursorTo(to);
                    await Task.Delay(RandSettle());
                    await SendDelay();
                    DispatchLeftDown();
                    MarkInputEvent("LeftDown", $"place {i + 1}/{moves.Count}");
                    await Task.Delay(RandHold());
                    DispatchLeftUp();
                    MarkInputEvent("LeftUp", $"place {i + 1}/{moves.Count}");

                    moved++;

                    if (i < moves.Count - 1)
                        await Task.Delay(ActionCooldownMs + _rng.Next(20, 70));
                }
            }
            catch (Exception ex)
            {
                LogRawInput("PickPlaceBatchError", ex.Message);
            }
            finally
            {
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                onComplete?.Invoke(moved);
            }
        }

        // ── Public helpers for scripted batch operations ──
        // Used by StashSystem and similar systems that run their own async sequences
        // and need direct access to cursor movement and input event marking.

        /// <summary>Move cursor with interpolation (public wrapper for batch operations).</summary>
        public static Task MoveCursorToPublic(Vector2 target) => MoveCursorTo(target);

        /// <summary>Mark an input event (public wrapper for batch operations).</summary>
        public static void MarkInputEventPublic(string eventType, string detail = "") => MarkInputEvent(eventType, detail);

        // ── Helpers ──

        /// <summary>
        /// Estimate how long cursor interpolation will take for gate timing.
        /// Must match the logic in MoveCursorTo.
        /// </summary>
        private static int EstimateMoveMs(Vector2 target)
        {
            var cur = GetCurrentCursorAbsPos();
            var dist = (target - cur).Length();
            if (dist < 5f) return 0;
            float t = Math.Clamp(dist / MoveMaxDistance, 0f, 1f);
            return MoveMinMs + (int)((MoveMaxMs - MoveMinMs) * t);
        }

        /// <summary>Cancel any pending action, release held keys, stop movement, and reset gate.</summary>
        public static void Cancel()
        {
            StopMovement();
            ReleaseAllKeys();
            NextActionAt = DateTime.MinValue;
        }
    }
}
