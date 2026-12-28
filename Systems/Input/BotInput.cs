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

        /// <summary>When true, visibly glide the cursor along curved human-like paths for tabs, stash, loot, map crafting, mechanics, and steering.</summary>
        public static volatile bool SmoothMouseMovement = true;

        /// <summary>Cursor glide speed multiplier (1.0 = natural smooth 65-240ms).</summary>
        public static volatile float MouseMoveSpeed = 1.0f;

        /// <summary>When true, SetVirtualCursor sends WM_MOUSEMOVE via PostMessage without moving the physical OS mouse cursor.</summary>
        public static volatile bool NoPhysicalMouseNavigation = true;

        /// <summary>Fast ground loot click strategy: Auto (No Mouse Steal), PostMessage Only, Instant Restore, or Smooth Cursor.</summary>
        public static volatile string LootClickMode = "Auto (No Mouse Steal)";
        private static volatile bool _fastLootPostMsgFailed;
        private static int _fastLootPostMsgConsecutiveMisses;
        private static int _fastLootPostMsgClicks;
        private static int _fastLootRestoreClicks;

        public static int FastLootPostMsgClicks => Volatile.Read(ref _fastLootPostMsgClicks);
        public static int FastLootRestoreClicks => Volatile.Read(ref _fastLootRestoreClicks);
        public static bool FastLootPostMsgAutoFallback => _fastLootPostMsgFailed;
        public static bool IsFastLootEnabled => !string.Equals(LootClickMode, "Smooth Cursor", StringComparison.OrdinalIgnoreCase);
        public static bool IsFastLootUsingPostMessage =>
            string.Equals(LootClickMode, "PostMessage Only", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(LootClickMode, "Auto (No Mouse Steal)", StringComparison.OrdinalIgnoreCase) && !_fastLootPostMsgFailed);
        public static string ActiveFastLootEngine =>
            !IsFastLootEnabled ? "Smooth" : (IsFastLootUsingPostMessage ? "PostMessage" : "InstantRestore");

        public static void ReportPostMessageLootOutcome(bool succeeded, Action<string>? log = null)
        {
            if (succeeded)
            {
                Interlocked.Exchange(ref _fastLootPostMsgConsecutiveMisses, 0);
                return;
            }
            if (!string.Equals(LootClickMode, "Auto (No Mouse Steal)", StringComparison.OrdinalIgnoreCase))
                return;
            int misses = Interlocked.Increment(ref _fastLootPostMsgConsecutiveMisses);
            if (misses >= 6 && !_fastLootPostMsgFailed)
            {
                _fastLootPostMsgFailed = true;
                log?.Invoke("[BotInput] PostMessage-only ground click ignored by PoE client (6x) — auto-switched FastLoot to InstantRestore (no mouse steal)");
            }
        }

        public static void ResetFastLootAutoProbe()
        {
            _fastLootPostMsgFailed = false;
            Interlocked.Exchange(ref _fastLootPostMsgConsecutiveMisses, 0);
        }

        public static void ResetFastLootTelemetry()
        {
            Interlocked.Exchange(ref _fastLootPostMsgClicks, 0);
            Interlocked.Exchange(ref _fastLootRestoreClicks, 0);
        }

        // ── Win32 PostMessage Background Input Engine ──
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP   = 0x0040;
        private const uint MOUSEEVENTF_WHEEL      = 0x0800;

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

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const int SW_RESTORE = 9;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private static DateTime _lastFocusAttempt = DateTime.MinValue;

        /// <summary>
        /// Bring the Path of Exile window to the OS foreground once (e.g., after Loader auto-restart
        /// or clicking Start in Web UI). Uses the standard Alt-tap unlock if Windows restricts SetForegroundWindow.
        /// </summary>
        public static bool TryFocusGameWindow()
        {
            var hwnd = GameWindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            if (GetForegroundWindow() == hwnd) return true;
            if ((DateTime.Now - _lastFocusAttempt).TotalMilliseconds < 1500) return false;
            _lastFocusAttempt = DateTime.Now;
            try
            {
                ShowWindow(hwnd, SW_RESTORE);
                // Tap Alt so Windows allows SetForegroundWindow from a background process on the same desktop
                keybd_event(0x12, 0, 0, UIntPtr.Zero);
                keybd_event(0x12, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                SetForegroundWindow(hwnd);
                return GetForegroundWindow() == hwnd;
            }
            catch
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Input
        {
            public uint Type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mi;
            [FieldOffset(0)] public KeybdInput Ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeybdInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, Win32Input[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        private const uint WM_ACTIVATE    = 0x0006;
        private const uint WM_SETFOCUS    = 0x0007;
        private const uint WM_ACTIVATEAPP = 0x001C;
        private const uint WM_SETCURSOR   = 0x0020;
        private const uint WM_NCACTIVATE  = 0x0086;
        private const uint WM_KEYDOWN     = 0x0100;
        private const uint WM_KEYUP       = 0x0101;
        private const uint WM_CHAR        = 0x0102;
        private const uint WM_MOUSEMOVE   = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP   = 0x0202;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP   = 0x0205;
        private const uint WM_MBUTTONDOWN = 0x0207;
        private const uint WM_MBUTTONUP   = 0x0208;
        private const uint WM_MOUSEWHEEL  = 0x020A;

        private const int WA_ACTIVE      = 1;
        private const int WA_CLICKACTIVE = 2;
        private const int HTCLIENT       = 1;
        private const int MK_LBUTTON     = 0x0001;
        private const int MK_RBUTTON     = 0x0002;
        private const int MK_SHIFT       = 0x0004;
        private const int MK_CONTROL     = 0x0008;
        private const int MK_MBUTTON     = 0x0010;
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
        public static List<string> GetHeldKeysSnapshot()
        {
            lock (_heldKeysLock)
                return _heldKeys.Keys.Select(k => k.ToString()).ToList();
        }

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
        private static Vector2 _prevBotSetCursorPos;
        private static bool _hasBotSetCursorPos;
        private static bool _hasPrevBotSetCursorPos;
        private static DateTime _lastBotSetCursorAt = DateTime.MinValue;
        private static DateTime _prevBotSetCursorAt = DateTime.MinValue;
        private static DateTime _userMouseYieldUntil = DateTime.MinValue;
        private static DateTime _userMouseYieldActiveStart = DateTime.MinValue;
        private static int _userMouseYieldCount;
        private static double _userMouseYieldTotalSec;
        private static Vector2 _lastUserSamplePos;
        private static readonly object _userMouseLock = new();
        private static readonly HashSet<Keys> _prevEmergencyKeysDown = new();

        public static bool IsUserMouseYielding =>
            !BackgroundMode && YieldMouseToUser && DateTime.Now < _userMouseYieldUntil;

        public static double UserMouseYieldRemainingSec =>
            IsUserMouseYielding ? Math.Max(0.0, (_userMouseYieldUntil - DateTime.Now).TotalSeconds) : 0.0;

        public static int UserMouseYieldCount
        {
            get { lock (_userMouseLock) return _userMouseYieldCount; }
        }

        public static double UserMouseYieldTotalSec
        {
            get
            {
                lock (_userMouseLock)
                {
                    double total = _userMouseYieldTotalSec;
                    if (_userMouseYieldActiveStart != DateTime.MinValue)
                    {
                        var end = DateTime.Now < _userMouseYieldUntil ? DateTime.Now : _userMouseYieldUntil;
                        if (end > _userMouseYieldActiveStart)
                            total += (end - _userMouseYieldActiveStart).TotalSeconds;
                    }
                    return total;
                }
            }
        }

        public static void ResetUserMouseTelemetry()
        {
            lock (_userMouseLock)
            {
                _userMouseYieldCount = 0;
                _userMouseYieldTotalSec = 0.0;
                if (_userMouseYieldActiveStart != DateTime.MinValue)
                    _userMouseYieldActiveStart = DateTime.Now < _userMouseYieldUntil ? DateTime.Now : DateTime.MinValue;
            }
        }

        /// <summary>Reset bot cursor tracking on pause, resume, or window focus change to avoid false yield triggers.</summary>
        public static void ResetUserMouseTracking()
        {
            lock (_userMouseLock)
            {
                _hasBotSetCursorPos = false;
                _hasPrevBotSetCursorPos = false;
                _lastBotSetCursorAt = DateTime.MinValue;
                _prevBotSetCursorAt = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Pure helper for unit testing user-mouse override distance logic.
        /// </summary>
        internal static bool ShouldTriggerUserMouseYield(Vector2 livePos, Vector2 lastBotPos, float thresholdPx = UserMouseMoveThresholdPx)
        {
            return Vector2.Distance(livePos, lastBotPos) > thresholdPx;
        }

        private static bool IsNearRecentBotCursorLocked(Vector2 livePos, DateTime now)
        {
            if (_hasBotSetCursorPos && !ShouldTriggerUserMouseYield(livePos, _lastBotSetCursorPos))
                return true;
            if (_hasPrevBotSetCursorPos &&
                (now - _prevBotSetCursorAt).TotalMilliseconds < 220 &&
                !ShouldTriggerUserMouseYield(livePos, _prevBotSetCursorPos))
                return true;
            return false;
        }

        private static void FinalizeExpiredYieldLocked(DateTime now)
        {
            if (_userMouseYieldActiveStart != DateTime.MinValue && now >= _userMouseYieldUntil)
            {
                if (_userMouseYieldUntil > _userMouseYieldActiveStart)
                    _userMouseYieldTotalSec += (_userMouseYieldUntil - _userMouseYieldActiveStart).TotalSeconds;
                _userMouseYieldActiveStart = DateTime.MinValue;
            }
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
                FinalizeExpiredYieldLocked(now);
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
                    if (!IsNearRecentBotCursorLocked(livePos, now))
                    {
                        _userMouseYieldUntil = now.AddSeconds(Math.Max(0.5f, UserMouseYieldSeconds));
                        _userMouseYieldActiveStart = now;
                        _userMouseYieldCount++;
                        _lastUserSamplePos = livePos;
                        _hasBotSetCursorPos = false;
                        _hasPrevBotSetCursorPos = false;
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

            if (!BackgroundMode && !NoPhysicalMouseNavigation)
            {
                if (!GameIsForeground || !IsRealForeground)
                {
                    lock (_userMouseLock)
                    {
                        _hasBotSetCursorPos = false;
                        _hasPrevBotSetCursorPos = false;
                    }
                    return;
                }

                bool newlyYielded = false;
                bool blockedByYield = false;
                lock (_userMouseLock)
                {
                    var now = DateTime.Now;
                    FinalizeExpiredYieldLocked(now);
                    if (YieldMouseToUser && !ReplayMode)
                    {
                        if (GetCursorPos(out var livePt))
                        {
                            var livePos = new Vector2(livePt.X, livePt.Y);
                            if (now < _userMouseYieldUntil)
                            {
                                if (Vector2.Distance(livePos, _lastUserSamplePos) > UserMouseExtendThresholdPx)
                                {
                                    _lastUserSamplePos = livePos;
                                    _userMouseYieldUntil = now.AddSeconds(Math.Max(1.2f, UserMouseYieldSeconds));
                                }
                                blockedByYield = true;
                            }
                            else if (_hasBotSetCursorPos && (now - _lastBotSetCursorAt).TotalMilliseconds < 1500 &&
                                     !IsNearRecentBotCursorLocked(livePos, now))
                            {
                                _userMouseYieldUntil = now.AddSeconds(Math.Max(0.5f, UserMouseYieldSeconds));
                                _userMouseYieldActiveStart = now;
                                _userMouseYieldCount++;
                                _lastUserSamplePos = livePos;
                                _hasBotSetCursorPos = false;
                                _hasPrevBotSetCursorPos = false;
                                newlyYielded = true;
                                blockedByYield = true;
                            }
                        }
                    }

                    if (!blockedByYield)
                    {
                        // Record previous + intended bot cursor BEFORE OS SetCursorPos so concurrent
                        // main-thread CheckUserMouseActivity() calls can NEVER race and self-trigger yield!
                        if (_hasBotSetCursorPos)
                        {
                            _prevBotSetCursorPos = _lastBotSetCursorPos;
                            _hasPrevBotSetCursorPos = true;
                            _prevBotSetCursorAt = now;
                        }
                        _lastBotSetCursorPos = absPos;
                        _hasBotSetCursorPos = true;
                        _lastBotSetCursorAt = now;

                        Input.SetCursorPos(absPos);
                        if (GetCursorPos(out var actualPt))
                        {
                            _lastBotSetCursorPos = new Vector2(actualPt.X, actualPt.Y);
                            _lastBotSetCursorAt = DateTime.Now;
                        }
                    }
                }

                if (newlyYielded)
                {
                    StopMovement();
                    ReleaseAllKeys();
                }
                if (blockedByYield)
                    return;

                // Also deliver WM_MOUSEMOVE directly to PoE's HWND so cursor hover, targeting,
                // and world movement/skills work reliably even when a secondary monitor is asleep/off.
                var fgHwnd = ResolveHwnd();
                if (fgHwnd != IntPtr.Zero)
                {
                    var (fcx, fcy) = AbsToClient(fgHwnd, absPos);
                    _virtualClientX = fcx;
                    _virtualClientY = fcy;
                    PostMessage(fgHwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: true), MakeLParam(fcx, fcy));
                }
                return;
            }

            if (!BackgroundMode && (!GameIsForeground || !IsRealForeground))
                return;

            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;

            var (cx, cy) = AbsToClient(hwnd, absPos);
            _virtualClientX = cx;
            _virtualClientY = cy;

            if (BackgroundMode)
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
            var mp = Input.MousePositionNum;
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
            if (key == Keys.LButton) { DispatchLeftDown(); return; }
            if (key == Keys.RButton) { DispatchRightDown(); return; }
            if (key == Keys.MButton) { DispatchMiddleDown(); return; }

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
            if (key == Keys.LButton) { DispatchLeftUp(); return; }
            if (key == Keys.RButton) { DispatchRightUp(); return; }
            if (key == Keys.MButton) { DispatchMiddleUp(); return; }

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

        private static void DispatchMiddleDown()
        {
            if (!BackgroundMode && !IsRealForeground) return;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
            PostMessage(hwnd, WM_MBUTTONDOWN, (IntPtr)((int)GetMouseWParam(includeButtons: true) | MK_MBUTTON), lp);
        }

        private static void DispatchMiddleUp()
        {
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_MBUTTONUP, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchLeftDown()
        {
            _virtualLeftDown = true;
            if (!BackgroundMode && !IsRealForeground) return;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
            PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchLeftUp()
        {
            _virtualLeftDown = false;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchRightDown()
        {
            _virtualRightDown = true;
            if (!BackgroundMode && !IsRealForeground) return;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);
            var lp = MakeLParam(_virtualClientX, _virtualClientY);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
            PostMessage(hwnd, WM_RBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
        }

        private static void DispatchRightUp()
        {
            _virtualRightDown = false;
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

            var windowRect = gc.Window.GetWindowRectangle();
            var absCenter = new Vector2(windowRect.X + screenCenter.X, windowRect.Y + screenCenter.Y);
            if (BlockIfProtectedEquipment(absCenter, "ClickEntity"))
                return false;

            SuspendMovement();
            var settle = RandSettle();
            var hold = RandHold();

            // Reserve gate for worst case: MaxHoverAttempts * (move + settle) + click hold + cooldown
            var moveMs = EstimateMoveMs(absCenter);
            NextActionAt = DateTime.Now.AddMilliseconds(
                MaxHoverAttempts * (moveMs + settle) + hold + ActionCooldownMs);

            _ = DoClickEntityWithVerify(gc, entity, screenCenter, halfW, halfH, windowRect, settle, hold);
            LogAction("ClickEntity", screenCenter, null, true);
            return true;
        }

        private const int MaxHoverAttempts = 2;
        private const int HoverVerifyDelayMs = 16; // snappy hover confirm without extra frame stall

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
            var ct = InputToken;
            bool leftDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
            // Foreground no-mouse-steal path: PoE 3.30 ignores bare PostMessage WM_LBUTTONDOWN on
            // world entities (Portals, Stash, Shrines, Doors). Snap OS cursor for ~32ms, send real
            // OS LeftDown/LeftUp, and immediately restore cursor without triggering YieldMouseToUser.
            if (NoPhysicalMouseNavigation && !BackgroundMode && IsRealForeground)
            {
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
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                if (!InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc))
                    return;
                var clickPt = GetEntityAttemptPoint(screenCenter, halfW, halfH, 0);
                var absTarget = new Vector2(windowRect.X + clickPt.X, windowRect.Y + clickPt.Y);
                await ExecuteInstantRestoreOsClickAsync(absTarget, rightClick: false, holdMs, ct, "entity-instant",
                    preClickGuard: () => !InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc));
                return;
            }

            for (int attempt = 0; attempt < MaxHoverAttempts; attempt++)
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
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
                await MoveCursorTo(absPos, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                await Task.Delay(settleMs, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                // Final snap — re-read entity bounds right before verification/click
                try
                {
                    if (GetEntityScreenBounds(gc, entity, out var snapCenter, out var snapHW, out var snapHH))
                    {
                        var snapPos = GetEntityAttemptPoint(snapCenter, snapHW, snapHH, attempt);
                        var wr = gc.Window.GetWindowRectangle();
                        SetVirtualCursor(new Vector2(wr.X + snapPos.X, wr.Y + snapPos.Y));
                        await Task.Delay(HoverVerifyDelayMs, ct);
                        if (!GameIsForeground || ct.IsCancellationRequested) return;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                // Verify the game reports this entity as targeted (hover highlight)
                try
                {
                    var targetable = entity.GetComponent<Targetable>();
                    if (targetable?.isTargeted == true)
                    {
                        // Confirmed — click now
                        await SendDelay(ct);
                        if (!GameIsForeground || ct.IsCancellationRequested) return;
                        SendLeftDown("entity-verified");
                        leftDown = true;
                        await Task.Delay(holdMs, ct);
                        SendLeftUp("entity-verified");
                        leftDown = false;
                        return;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                // Not targeted — wait briefly then try next position
                await Task.Delay(HoverVerifyDelayMs, ct);
            }

            if (!GameIsForeground || ct.IsCancellationRequested) return;
            // Safety guard: NEVER send an unverified fallback click if PoE is actually hovering a
            // blacklisted Labyrinth Trial Portal or Ascendancy Plaque (unless we are explicitly clicking it to escape).
            if (!InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc))
                return;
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
            await SendDelay(ct);
            if (!GameIsForeground || ct.IsCancellationRequested) return;
            if (!InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc))
                return;
            SendLeftDown("entity-fallback");
            leftDown = true;
            await Task.Delay(holdMs, ct);
            SendLeftUp("entity-fallback");
            leftDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                    try { SendLeftUp("entity-cancel"); } catch { }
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
            Func<SharpDX.RectangleF?>? rectProvider = null, bool fallbackClickIfUnverified = false,
            int maxHoverAttempts = 0)
        {
            if (!CanAct) return false;
            if (!IsRectOnScreen(rect)) return false;
            SuspendMovement();
            var windowRect = gc.Window.GetWindowRectangle();
            var settle = RandSettle();
            var hold = RandHold();
            int attempts = maxHoverAttempts > 0 ? maxHoverAttempts : MaxHoverAttempts;
            var center = new Vector2(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            var moveMs = EstimateMoveMs(new Vector2(windowRect.X + center.X, windowRect.Y + center.Y));
            NextActionAt = DateTime.Now.AddMilliseconds(
                attempts * (moveMs + settle) + hold + ActionCooldownMs);
            _ = DoClickLabelVerified(gc, entity, rect, windowRect, settle, hold, rectProvider, fallbackClickIfUnverified, attempts);
            LogAction("ClickLabelVerified", center, null, true);
            return true;
        }

        /// <summary>True if the last ClickLabelVerified confirmed the correct entity before clicking.</summary>
        public static bool LastClickWasVerified { get; private set; }

        private static async Task DoClickLabelVerified(
            GameController gc, Entity entity, SharpDX.RectangleF rect, SharpDX.RectangleF windowRect,
            int settleMs, int holdMs, Func<SharpDX.RectangleF?>? rectProvider = null,
            bool fallbackClickIfUnverified = false, int maxHoverAttempts = MaxHoverAttempts)
        {
            var ct = InputToken;
            bool leftDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
            LastClickWasVerified = false;

            // Foreground no-mouse-steal path: PoE 3.30 ignores bare PostMessage clicks on world labels
            // (Shrines, Strongboxes, Portals, AreaTransitions). Use InstantRestore OS click so the
            // click registers on the very first attempt without stealing the user's physical mouse.
            if (NoPhysicalMouseNavigation && !BackgroundMode && IsRealForeground)
            {
                var useRect = rectProvider?.Invoke() ?? rect;
                var clickPos = FindUnblockedLabelPoint(gc, useRect, entity.Id);
                var wr = gc.Window.GetWindowRectangle();
                var absTarget = new Vector2(wr.X + clickPos.X, wr.Y + clickPos.Y);
                bool ok = await ExecuteInstantRestoreOsClickAsync(absTarget, rightClick: false, holdMs, ct, "label-instant",
                    preClickGuard: () => !InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc));
                LastClickWasVerified = ok;
                if (ok)
                    NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                return;
            }

            for (int attempt = 0; attempt < maxHoverAttempts; attempt++)
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                // Use fresh rect if available (compensates for character slide)
                var useRect = rectProvider?.Invoke() ?? rect;
                var useWindowRect = rectProvider != null
                    ? new SharpDX.RectangleF(windowRect.X, windowRect.Y, windowRect.Width, windowRect.Height)
                    : windowRect;

                var clickPos = attempt == 0
                    ? FindUnblockedLabelPoint(gc, useRect, entity.Id)
                    : RandomizeWithinRect(useRect);
                var absPos = new Vector2(useWindowRect.X + clickPos.X, useWindowRect.Y + clickPos.Y);

                await MoveCursorTo(absPos, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                await Task.Delay(settleMs, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                // Final snap correction — re-read label position right before verification
                if (rectProvider != null)
                {
                    var correctedRect = rectProvider.Invoke();
                    if (correctedRect.HasValue)
                    {
                        var cr = correctedRect.Value;
                        var correctedPos = attempt == 0
                            ? FindUnblockedLabelPoint(gc, cr, entity.Id)
                            : RandomizeWithinRect(cr);
                        var correctedAbs = new Vector2(useWindowRect.X + correctedPos.X, useWindowRect.Y + correctedPos.Y);
                        SetVirtualCursor(correctedAbs);
                        await Task.Delay(HoverVerifyDelayMs, ct);
                        if (!GameIsForeground || ct.IsCancellationRequested) return;
                    }
                }

                try
                {
                    var targetable = entity.GetComponent<Targetable>();
                    // 1-frame UIHoverElement check (ClickIt pattern) catches Shrines/Strongboxes/Labels
                    // immediately even when Targetable.isTargeted lags behind hover!
                    bool hoverConfirmed = targetable?.isTargeted == true || IsHoveringEntityLabel(gc, entity.Id);
                    if (hoverConfirmed)
                    {
                        LastClickWasVerified = true;
                        await SendDelay(ct);
                        if (!GameIsForeground || ct.IsCancellationRequested) return;
                        // Re-snap to exact unblocked live label point right before MouseDown
                        if (rectProvider != null)
                        {
                            var liveRect = rectProvider.Invoke();
                            if (liveRect.HasValue)
                            {
                                var livePt = FindUnblockedLabelPoint(gc, liveRect.Value, entity.Id);
                                var liveCenter = new Vector2(
                                    useWindowRect.X + livePt.X,
                                    useWindowRect.Y + livePt.Y);
                                SetVirtualCursor(liveCenter);
                            }
                        }
                        SendLeftDown("label-verified");
                        leftDown = true;
                        await Task.Delay(holdMs, ct);
                        SendLeftUp("label-verified");
                        leftDown = false;
                        NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                        return;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                await Task.Delay(HoverVerifyDelayMs, ct);
            }

            // Fallback dead-center click when either BackgroundMode is active OR the caller explicitly
            // opted in (e.g. Shrines, Strongboxes, Portals, or non-overlapped ground loot labels where PoE
            // didn't flip Targetable.isTargeted within hover delay).
            if ((BackgroundMode || fallbackClickIfUnverified) && GameIsForeground && !ct.IsCancellationRequested)
            {
                await SendDelay(ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                var finalRect = rectProvider?.Invoke() ?? rect;
                var finalPos = FindUnblockedLabelPoint(gc, finalRect, entity.Id);
                var finalAbs = new Vector2(windowRect.X + finalPos.X, windowRect.Y + finalPos.Y);
                SetVirtualCursor(finalAbs);
                await Task.Delay(18, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                // Safety guard: NEVER send an unverified fallback label click if the cursor actually landed on
                // a blacklisted Labyrinth Trial Portal or Ascendancy Plaque!
                if (!InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc))
                    return;
                SendLeftDown("label-fallback");
                leftDown = true;
                await Task.Delay(holdMs, ct);
                SendLeftUp("label-fallback");
                leftDown = false;
                LastClickWasVerified = true;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                return;
            }

            // Verification failed on all attempts — DON'T click.
            // Clicking an unverified target risks hitting overlapping entities
            // (e.g. ritual altar opens shop, NPC opens dialog).
            // The interaction system will detect the failed attempt and either
            // reposition the player or mark the item as blocked.
            LastClickWasVerified = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                    try { SendLeftUp("label-cancel"); } catch { }
                var earlyRelease = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                if (NextActionAt > earlyRelease)
                    NextActionAt = earlyRelease;
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>
        /// Ultra-fast ground item pickup without stealing the user's mouse.
        /// In PostMessage mode, dispatches WM_MOUSEMOVE + LBUTTONDOWN + LBUTTONUP directly to PoE's HWND
        /// with zero OS cursor movement. In InstantRestore mode, saves cursor pos, snaps for ~32ms,
        /// clicks, and immediately restores cursor pos without triggering YieldMouseToUser.
        /// </summary>
        public static bool ClickGroundLootFast(
            GameController gc,
            SharpDX.RectangleF rect,
            Entity entity,
            Func<SharpDX.RectangleF?> rectProvider,
            Func<Vector2, bool>? isPointBlockedByUi = null)
        {
            if (!CanAct || !GameIsForeground) return false;
            if (!IsRectOnScreen(rect)) return false;
            if (!IsFastLootEnabled)
                return ClickLabelVerified(gc, rect, entity, rectProvider, fallbackClickIfUnverified: true);

            var windowRect = gc.Window.GetWindowRectangle();
            var clickPt = FindUnblockedLabelPoint(gc, rect, entity.Id, isPointBlockedByUi);
            if (isPointBlockedByUi != null && isPointBlockedByUi(clickPt))
                return false;

            var absPos = new Vector2(windowRect.X + clickPt.X, windowRect.Y + clickPt.Y);
            if (!ClampToWindow(ref absPos)) return false;
            if (BlockIfProtectedEquipment(absPos, "ClickGroundLootFast")) return false;

            // Release move-only key WITHOUT snapping the physical cursor to window center
            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "loot-suspend");
                IsMovementSuspended = true;
            }

            bool postMsgOnly = IsFastLootUsingPostMessage || BackgroundMode;
            int fastCooldown = Math.Clamp(ActionCooldownMs, 6, 12);
            NextActionAt = DateTime.Now.AddMilliseconds((postMsgOnly ? 6 : 12) + fastCooldown);
            _ = DoClickGroundLootFast(gc, entity, rect, rectProvider, isPointBlockedByUi, postMsgOnly, fastCooldown);
            LogAction(postMsgOnly ? "FastLootPostMsg" : "FastLootRestore", clickPt, null, true);
            return true;
        }

        private static async Task DoClickGroundLootFast(
            GameController gc,
            Entity entity,
            SharpDX.RectangleF initialRect,
            Func<SharpDX.RectangleF?> rectProvider,
            Func<Vector2, bool>? isPointBlockedByUi,
            bool postMsgOnly,
            int fastCooldown)
        {
            var ct = InputToken;
            bool leftDown = false;
            bool usedPostMsg = false;
            bool movedPhysicalCursor = false;
            bool hasSaved = false;
            POINT savedPt = default;
            Vector2 movedToAbs = default;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                var liveRect = rectProvider?.Invoke() ?? initialRect;
                if (!IsRectOnScreen(liveRect)) return;
                var wr = gc.Window.GetWindowRectangle();
                var clickPt = FindUnblockedLabelPoint(gc, liveRect, entity.Id, isPointBlockedByUi);
                if (isPointBlockedByUi != null && isPointBlockedByUi(clickPt)) return;

                var absPos = new Vector2(wr.X + clickPt.X, wr.Y + clickPt.Y);
                if (!ClampToWindow(ref absPos)) return;
                if (BlockIfProtectedEquipment(absPos, "DoClickGroundLootFast")) return;

                await SendDelayFastLoot(ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                var hwnd = ResolveHwnd();
                if (hwnd == IntPtr.Zero) return;

                if (postMsgOnly)
                {
                    var (cx, cy) = AbsToClient(hwnd, absPos);
                    _virtualClientX = cx;
                    _virtualClientY = cy;
                    var lp = MakeLParam(cx, cy);
                    if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);
                    PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
                    await Task.Delay(2, ct);
                    if (!GameIsForeground || ct.IsCancellationRequested) return;

                    var snapRect = rectProvider?.Invoke();
                    if (snapRect.HasValue && IsRectOnScreen(snapRect.Value))
                    {
                        var snapPt = FindUnblockedLabelPoint(gc, snapRect.Value, entity.Id, isPointBlockedByUi);
                        if (isPointBlockedByUi != null && isPointBlockedByUi(snapPt)) return;
                        var snapWr = gc.Window.GetWindowRectangle();
                        var snapAbs = new Vector2(snapWr.X + snapPt.X, snapWr.Y + snapPt.Y);
                        if (ClampToWindow(ref snapAbs) && Vector2.Distance(snapAbs, absPos) > 3f)
                        {
                            if (BlockIfProtectedEquipment(snapAbs, "DoClickGroundLootFast-snap")) return;
                            (cx, cy) = AbsToClient(hwnd, snapAbs);
                            _virtualClientX = cx;
                            _virtualClientY = cy;
                            lp = MakeLParam(cx, cy);
                            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
                        }
                    }

                    if (!InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc))
                        return;

                    usedPostMsg = true;
                    MarkInputEvent("LeftDown", "loot-postmsg");
                    _virtualLeftDown = true;
                    PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                    leftDown = true;
                    await Task.Delay(4, ct);
                    _virtualLeftDown = false;
                    PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                    leftDown = false;
                    LogRawInput("LeftUp", "loot-postmsg");
                    Interlocked.Increment(ref _fastLootPostMsgClicks);
                    return;
                }

                // InstantRestore branch: save OS cursor, snap for ~32ms, click, and restore immediately
                if (!IsRealForeground) return;
                hasSaved = GetCursorPos(out savedPt);

                bool blockedByYield = false;
                bool newlyYielded = false;
                lock (_userMouseLock)
                {
                    var now = DateTime.Now;
                    FinalizeExpiredYieldLocked(now);
                    if (YieldMouseToUser && !ReplayMode && hasSaved)
                    {
                        var livePos = new Vector2(savedPt.X, savedPt.Y);
                        if (now < _userMouseYieldUntil)
                        {
                            if (Vector2.Distance(livePos, _lastUserSamplePos) > UserMouseExtendThresholdPx)
                            {
                                _lastUserSamplePos = livePos;
                                _userMouseYieldUntil = now.AddSeconds(Math.Max(1.2f, UserMouseYieldSeconds));
                            }
                            blockedByYield = true;
                        }
                        else if (_hasBotSetCursorPos && (now - _lastBotSetCursorAt).TotalMilliseconds < 1500 &&
                                 !IsNearRecentBotCursorLocked(livePos, now))
                        {
                            _userMouseYieldUntil = now.AddSeconds(Math.Max(0.5f, UserMouseYieldSeconds));
                            _userMouseYieldActiveStart = now;
                            _userMouseYieldCount++;
                            _lastUserSamplePos = livePos;
                            _hasBotSetCursorPos = false;
                            _hasPrevBotSetCursorPos = false;
                            newlyYielded = true;
                            blockedByYield = true;
                        }
                    }

                    if (!blockedByYield)
                    {
                        if (_hasBotSetCursorPos)
                        {
                            _prevBotSetCursorPos = _lastBotSetCursorPos;
                            _hasPrevBotSetCursorPos = true;
                            _prevBotSetCursorAt = now;
                        }
                        _lastBotSetCursorPos = absPos;
                        _hasBotSetCursorPos = true;
                        _lastBotSetCursorAt = now;
                        Input.SetCursorPos(absPos);
                        if (GetCursorPos(out var actualPt1))
                        {
                            _lastBotSetCursorPos = new Vector2(actualPt1.X, actualPt1.Y);
                            _lastBotSetCursorAt = DateTime.Now;
                        }
                        movedPhysicalCursor = true;
                        movedToAbs = absPos;
                    }
                }
                if (newlyYielded)
                {
                    StopMovement();
                    ReleaseAllKeys();
                }
                if (blockedByYield) return;

                var (icx, icy) = AbsToClient(hwnd, absPos);
                _virtualClientX = icx;
                _virtualClientY = icy;
                PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: true), MakeLParam(icx, icy));

                await Task.Delay(5, ct);
                if (!GameIsForeground || !IsRealForeground || ct.IsCancellationRequested) return;

                var snapRect2 = rectProvider?.Invoke();
                if (snapRect2.HasValue && IsRectOnScreen(snapRect2.Value))
                {
                    var snapPt2 = FindUnblockedLabelPoint(gc, snapRect2.Value, entity.Id, isPointBlockedByUi);
                    if (isPointBlockedByUi != null && isPointBlockedByUi(snapPt2)) return;
                    var snapWr2 = gc.Window.GetWindowRectangle();
                    var snapAbs2 = new Vector2(snapWr2.X + snapPt2.X, snapWr2.Y + snapPt2.Y);
                    if (ClampToWindow(ref snapAbs2) && Vector2.Distance(snapAbs2, absPos) > 2.5f)
                    {
                        if (BlockIfProtectedEquipment(snapAbs2, "DoClickGroundLootFast-isnap")) return;
                        lock (_userMouseLock)
                        {
                            _lastBotSetCursorPos = snapAbs2;
                            _hasBotSetCursorPos = true;
                            _lastBotSetCursorAt = DateTime.Now;
                            Input.SetCursorPos(snapAbs2);
                            if (GetCursorPos(out var actualPt2))
                            {
                                _lastBotSetCursorPos = new Vector2(actualPt2.X, actualPt2.Y);
                                _lastBotSetCursorAt = DateTime.Now;
                            }
                            movedToAbs = snapAbs2;
                        }
                        (icx, icy) = AbsToClient(hwnd, snapAbs2);
                        _virtualClientX = icx;
                        _virtualClientY = icy;
                        PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: true), MakeLParam(icx, icy));
                    }
                }

                if (!InteractionSystem.IsBlacklistedTrialEntity(entity) && IsHoveringBlacklistedTrial(gc))
                    return;

                await SendDelayFastLoot(ct);
                if (!GameIsForeground || !IsRealForeground || IsUserMouseYielding || ct.IsCancellationRequested) return;

                // Use real OS Input.LeftDown/Up (~16ms = 1 full 60fps PoE frame) before restoring cursor
                // so ground loot clicks register on the very first click instead of being dropped by PoE!
                MarkInputEvent("LeftDown", "loot-instant");
                Input.LeftDown();
                leftDown = true;
                await Task.Delay(16, ct);
                Input.LeftUp();
                leftDown = false;
                LogRawInput("LeftUp", "loot-instant");
                Interlocked.Increment(ref _fastLootRestoreClicks);
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                {
                    if (usedPostMsg)
                    {
                        _virtualLeftDown = false;
                        var h = ResolveHwnd();
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_LBUTTONUP, GetMouseWParam(includeButtons: true),
                                MakeLParam(_virtualClientX, _virtualClientY));
                    }
                    else
                    {
                        try { Input.LeftUp(); } catch { }
                    }
                }
                if (movedPhysicalCursor && hasSaved && GameIsForeground && IsRealForeground)
                {
                    lock (_userMouseLock)
                    {
                        if (DateTime.Now >= _userMouseYieldUntil && GetCursorPos(out var curPt))
                        {
                            var curPos = new Vector2(curPt.X, curPt.Y);
                            if (Vector2.Distance(curPos, movedToAbs) <= UserMouseMoveThresholdPx)
                            {
                                var restorePos = new Vector2(savedPt.X, savedPt.Y);
                                _prevBotSetCursorPos = movedToAbs;
                                _hasPrevBotSetCursorPos = true;
                                _prevBotSetCursorAt = DateTime.Now;
                                _lastBotSetCursorPos = restorePos;
                                _hasBotSetCursorPos = true;
                                _lastBotSetCursorAt = DateTime.Now;
                                Input.SetCursorPos(restorePos);
                                if (GetCursorPos(out var actualRestored))
                                {
                                    _lastBotSetCursorPos = new Vector2(actualRestored.X, actualRestored.Y);
                                    _lastBotSetCursorAt = DateTime.Now;
                                }
                            }
                        }
                    }
                }
                var earlyRelease = DateTime.Now.AddMilliseconds(fastCooldown);
                if (NextActionAt > earlyRelease)
                    NextActionAt = earlyRelease;
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        private static bool IsHoveringBlacklistedTrial(GameController gc)
        {
            try
            {
                var entities = gc?.EntityListWrapper?.OnlyValidEntities;
                if (entities == null) return false;
                foreach (var e in entities)
                {
                    if (e == null || !e.IsValid) continue;
                    if (!InteractionSystem.IsBlacklistedTrialEntity(e)) continue;
                    var t = e.GetComponent<Targetable>();
                    if (t?.isTargeted == true)
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Checks 1-frame UIHoverElement against the target entity's visible ground label (ClickIt pattern),
        /// confirming hover accurately even when Targetable.isTargeted lags on Shrines/Strongboxes.
        /// </summary>
        private static bool IsHoveringEntityLabel(GameController gc, uint entityId)
        {
            try
            {
                var hover = gc?.IngameState?.UIHoverElement;
                if (hover == null || hover.Address == 0) return false;
                var labels = gc?.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels == null) return false;
                for (int i = 0; i < labels.Count; i++)
                {
                    var lbl = labels[i];
                    if (lbl?.ItemOnGround == null || lbl.ItemOnGround.Id != entityId) continue;
                    var root = lbl.Label;
                    if (root == null || !root.IsVisible) return false;
                    if (hover.Address == root.Address) return true;
                    var parent = hover.Parent;
                    for (int depth = 0; depth < 3 && parent != null && parent.Address != 0; depth++)
                    {
                        if (parent.Address == root.Address) return true;
                        parent = parent.Parent;
                    }
                    return false;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Finds an unblocked click point inside targetRect not covered by overlapping ground labels
        /// (adapted from ClickIt's LabelClickPointResolver). Prefers center; probes horizontal/vertical
        /// offsets when overlapped so Shrines, Strongboxes, and loot hit on attempt #1.
        /// </summary>
        public static Vector2 FindUnblockedLabelPoint(
            GameController gc,
            SharpDX.RectangleF rect,
            uint targetEntityId,
            Func<Vector2, bool>? isPointBlockedByUi = null)
        {
            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            if (rect.Width < 12f || rect.Height < 8f)
                return new Vector2(cx, cy);

            try
            {
                List<SharpDX.RectangleF>? blockers = null;
                var labels = gc?.IngameState?.IngameUi?.ItemsOnGroundLabelsVisible;
                if (labels != null && labels.Count > 1)
                {
                    for (int i = 0; i < labels.Count; i++)
                    {
                        var lbl = labels[i];
                        if (lbl?.ItemOnGround == null || lbl.ItemOnGround.Id == targetEntityId) continue;
                        if (lbl.Label?.IsVisible != true) continue;
                        var r = lbl.Label.GetClientRectCache;
                        if (r.Width <= 4f || r.Height <= 4f) continue;
                        if (r.Right < rect.Left || r.Left > rect.Right || r.Bottom < rect.Top || r.Top > rect.Bottom)
                            continue;
                        blockers ??= new List<SharpDX.RectangleF>(4);
                        blockers.Add(r);
                    }
                }

                bool IsBlocked(float px, float py)
                {
                    if (isPointBlockedByUi != null && isPointBlockedByUi(new Vector2(px, py)))
                        return true;
                    if (blockers != null)
                    {
                        for (int b = 0; b < blockers.Count; b++)
                        {
                            var br = blockers[b];
                            if (px >= br.Left && px <= br.Right && py >= br.Top && py <= br.Bottom)
                                return true;
                        }
                    }
                    return false;
                }

                if (!IsBlocked(cx, cy))
                    return new Vector2(cx, cy);

                // Probe clean interior offsets (left/right edges & thirds, upper/lower bands)
                float padX = Math.Min(8f, rect.Width * 0.2f);
                float padY = Math.Min(4f, rect.Height * 0.25f);
                float[] xs = { rect.X + padX, rect.Right - padX, rect.X + rect.Width * 0.25f, rect.X + rect.Width * 0.75f, cx };
                float[] ys = { cy, rect.Y + padY, rect.Bottom - padY };
                for (int yi = 0; yi < ys.Length; yi++)
                {
                    for (int xi = 0; xi < xs.Length; xi++)
                    {
                        if (!IsBlocked(xs[xi], ys[yi]))
                            return new Vector2(xs[xi], ys[yi]);
                    }
                }
            }
            catch { }
            return new Vector2(cx, cy);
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
        public const int HardFloorMs = 28;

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
        /// Minimum ms between slow service/UI input events (clicks, stash, altars, loot).
        /// Derived from ActionCooldownMs — uses the same user-configurable setting.
        /// </summary>
        private static int MinInputEventGapMs => ActionCooldownMs;

        /// <summary>
        /// Fast gap for continuous movement / combat kite transitions (shoot <-> walk).
        /// Decouples responsive ranged orb-walking from slow 100ms stash/UI click pacing.
        /// </summary>
        public const int CombatInputGapMs = 16;

        /// <summary>Check if enough time has passed since the last input event (service/UI gate).</summary>
        private static bool CanSendInputEvent =>
            !IsUserMouseYielding &&
            (DateTime.Now - _lastInputEvent).TotalMilliseconds >= MinInputEventGapMs;

        /// <summary>Check if enough time has passed for fast movement/combat key transitions.</summary>
        private static bool CanSendFastCombatEvent =>
            !IsUserMouseYielding &&
            (DateTime.Now - _lastInputEvent).TotalMilliseconds >= CombatInputGapMs;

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
        // "Down" events (key press, mouse press) are the ones the server counts
        // as actions. They enforce the minimum input gap and will be DROPPED if
        // called too soon — async callers must use SendDelay() before them.
        //
        // "Up" events (key release, mouse release) are cleanup — the server
        // doesn't penalise releases. They log telemetry WITHOUT stamping
        // _lastInputEvent so releasing a bow attack or move key NEVER freezes
        // immediate kiting or blacks out ThreatSystem for 50-100ms!

        private static bool SendKeyDown(Keys key, string context = "")
        {
            if (!GameIsForeground) return false;
            bool fastPath = context == "movement" || context == "resume";
            if (!(fastPath ? CanSendFastCombatEvent : CanSendInputEvent))
            {
                LogRawInput("KeyDown-DROPPED", $"{key} {context} (too soon: {(DateTime.Now - _lastInputEvent).TotalMilliseconds:F0}ms)".Trim());
                return false;
            }
            MarkInputEvent("KeyDown", $"{key} {context}".Trim());
            DispatchKeyDown(key);
            return true;
        }

        private static void SendKeyUp(Keys key, string context = "")
        {
            LogRawInput("KeyUp", $"{key} {context}".Trim());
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
            LogRawInput("LeftUp", context);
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
            LogRawInput("RightUp", context);
            DispatchRightUp();
        }

        /// <summary>
        /// Async delay that enforces the minimum gap between input events.
        /// Call before sending a new input event in async methods.
        /// </summary>
        private static async Task SendDelay(CancellationToken ct = default)
        {
            for (int i = 0; i < 3; i++)
            {
                var elapsed = (DateTime.Now - _lastInputEvent).TotalMilliseconds;
                if (elapsed >= MinInputEventGapMs)
                    break;
                int waitMs = (int)Math.Ceiling(MinInputEventGapMs - elapsed) + 4;
                await Task.Delay(waitMs, ct);
            }
        }

        private static async Task SendDelayFastLoot(CancellationToken ct = default)
        {
            int fastGap = Math.Clamp(ActionCooldownMs, 6, 11);
            for (int i = 0; i < 2; i++)
            {
                var elapsed = (DateTime.Now - _lastInputEvent).TotalMilliseconds;
                if (elapsed >= fastGap)
                    break;
                int waitMs = (int)Math.Ceiling(fastGap - elapsed) + 1;
                await Task.Delay(waitMs, ct);
            }
        }

        // ══════════════════════════════════════════════════════════════
        // Fast Zero-Mouse-Movement UI Input (Win32 PostMessage)
        // Used by Faustus Currency Exchange, Harvest quick-use craft,
        // and Map Device selection so the user's physical OS mouse is
        // never stolen or dragged across the screen.
        // ══════════════════════════════════════════════════════════════

        /// <summary>
        /// Instant left or right UI click via Win32 PostMessage without moving the physical OS mouse.
        /// Supports an optional live positionCorrection callback (used by Harvest quick-use icons).
        /// </summary>
        public static bool ClickUiFast(
            Vector2 absPos,
            bool rightClick = false,
            Func<Vector2?>? positionCorrection = null,
            bool strictCorrection = false,
            bool instantRestoreCursor = false)
        {
            if (TryCaptureReplay(rightClick ? "RightClickUiFast" : "ClickUiFast", absPos)) return true;
            if (!CanAct || !GameIsForeground || IsBatchRunning) return false;
            if (!ClampToWindow(ref absPos)) return false;
            if (BlockIfProtectedEquipment(absPos, rightClick ? "RightClickUiFast" : "ClickUiFast")) return false;

            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "ui-fast-suspend");
                IsMovementSuspended = true;
            }

            int gap = Math.Clamp(ActionCooldownMs, 22, 36);
            NextActionAt = DateTime.Now.AddMilliseconds((instantRestoreCursor ? 45 : 22) + gap);
            _ = DoClickUiFast(absPos, rightClick, positionCorrection, strictCorrection, instantRestoreCursor);
            LogAction(rightClick ? "RightClickUiFast" : "ClickUiFast", absPos, null, true);
            return true;
        }

        private static async Task DoClickUiFast(
            Vector2 absPos,
            bool rightClick,
            Func<Vector2?>? positionCorrection,
            bool strictCorrection,
            bool instantRestoreCursor)
        {
            var ct = InputToken;
            bool btnDown = false;
            bool hasSavedCursor = false;
            bool movedPhysicalCursor = false;
            POINT savedPt = default;
            Vector2 movedToAbs = Vector2.Zero;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                await SendDelayFastLoot(ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                var hwnd = ResolveHwnd();
                if (hwnd == IntPtr.Zero) return;

                var finalPos = absPos;
                if (positionCorrection != null)
                {
                    var corrected = positionCorrection();
                    if (strictCorrection && (!corrected.HasValue || Vector2.Distance(corrected.Value, absPos) > 16f))
                        return;
                    if (corrected.HasValue)
                        finalPos = corrected.Value;
                }
                if (!ClampToWindow(ref finalPos)) return;
                if (BlockIfProtectedEquipment(finalPos, rightClick ? "DoRightClickUiFast" : "DoClickUiFast")) return;

                if (instantRestoreCursor && !BackgroundMode && IsRealForeground)
                {
                    hasSavedCursor = GetCursorPos(out savedPt);
                    lock (_userMouseLock)
                    {
                        _lastBotSetCursorPos = finalPos;
                        _hasBotSetCursorPos = true;
                        _lastBotSetCursorAt = DateTime.Now;
                        Input.SetCursorPos(finalPos);
                        if (GetCursorPos(out var actualPt))
                        {
                            _lastBotSetCursorPos = new Vector2(actualPt.X, actualPt.Y);
                            _lastBotSetCursorAt = DateTime.Now;
                        }
                        movedPhysicalCursor = true;
                        movedToAbs = finalPos;
                    }
                }

                var (cx, cy) = AbsToClient(hwnd, finalPos);
                _virtualClientX = cx;
                _virtualClientY = cy;
                var lp = MakeLParam(cx, cy);
                if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);

                PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
                await Task.Delay(instantRestoreCursor ? 16 : 8, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                if (positionCorrection != null)
                {
                    var snap = positionCorrection();
                    if (strictCorrection && (!snap.HasValue || Vector2.Distance(snap.Value, finalPos) > 12f))
                        return;
                    if (snap.HasValue)
                    {
                        var snapPos = snap.Value;
                        if (ClampToWindow(ref snapPos) && Vector2.Distance(snapPos, finalPos) > 2f)
                        {
                            if (BlockIfProtectedEquipment(snapPos, "DoClickUiFast-snap")) return;
                            (cx, cy) = AbsToClient(hwnd, snapPos);
                            _virtualClientX = cx;
                            _virtualClientY = cy;
                            lp = MakeLParam(cx, cy);
                            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
                        }
                    }
                }

                if (instantRestoreCursor && !BackgroundMode && IsRealForeground)
                {
                    if (rightClick)
                    {
                        MarkInputEvent("RightDown", "ui-instant");
                        Input.RightDown();
                        btnDown = true;
                        await Task.Delay(18, ct);
                        Input.RightUp();
                        btnDown = false;
                        LogRawInput("RightUp", "ui-instant");
                    }
                    else
                    {
                        MarkInputEvent("LeftDown", "ui-instant");
                        Input.LeftDown();
                        btnDown = true;
                        await Task.Delay(18, ct);
                        Input.LeftUp();
                        btnDown = false;
                        LogRawInput("LeftUp", "ui-instant");
                    }
                }
                else if (rightClick)
                {
                    MarkInputEvent("RightDown", "ui-postmsg");
                    _virtualRightDown = true;
                    PostMessage(hwnd, WM_RBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                    btnDown = true;
                    await Task.Delay(12, ct);
                    _virtualRightDown = false;
                    PostMessage(hwnd, WM_RBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                    btnDown = false;
                    LogRawInput("RightUp", "ui-postmsg");
                }
                else
                {
                    MarkInputEvent("LeftDown", "ui-postmsg");
                    _virtualLeftDown = true;
                    PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                    btnDown = true;
                    await Task.Delay(12, ct);
                    _virtualLeftDown = false;
                    PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                    btnDown = false;
                    LogRawInput("LeftUp", "ui-postmsg");
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (btnDown)
                {
                    if (instantRestoreCursor && !BackgroundMode && IsRealForeground)
                    {
                        try { if (rightClick) Input.RightUp(); else Input.LeftUp(); } catch { }
                    }
                    else
                    {
                        var h = ResolveHwnd();
                        if (rightClick)
                        {
                            _virtualRightDown = false;
                            if (h != IntPtr.Zero)
                                PostMessage(h, WM_RBUTTONUP, GetMouseWParam(includeButtons: true), MakeLParam(_virtualClientX, _virtualClientY));
                        }
                        else
                        {
                            _virtualLeftDown = false;
                            if (h != IntPtr.Zero)
                                PostMessage(h, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), MakeLParam(_virtualClientX, _virtualClientY));
                        }
                    }
                }
                if (movedPhysicalCursor && hasSavedCursor)
                {
                    try
                    {
                        var restorePos = new Vector2(savedPt.X, savedPt.Y);
                        lock (_userMouseLock)
                        {
                            _prevBotSetCursorPos = movedToAbs;
                            _hasPrevBotSetCursorPos = true;
                            _lastBotSetCursorPos = restorePos;
                            _hasBotSetCursorPos = true;
                            _lastBotSetCursorAt = DateTime.Now;
                            Input.SetCursorPos(restorePos);
                            if (GetCursorPos(out var actualRestored))
                            {
                                _lastBotSetCursorPos = new Vector2(actualRestored.X, actualRestored.Y);
                                _lastBotSetCursorAt = DateTime.Now;
                            }
                        }
                    }
                    catch { }
                }
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>
        /// Instant Ctrl+LeftClick or Ctrl+RightClick via Win32 PostMessage without moving the physical OS mouse.
        /// Ctrl+RightClick on Faustus completed orders claims ALL stacks that fit in inventory at once;
        /// Ctrl+LeftClick inserts maps/scarabs into Map Device slots instantaneously.
        /// </summary>
        public static bool CtrlClickUiFast(Vector2 absPos, bool rightClick = false)
        {
            if (TryCaptureReplay(rightClick ? "CtrlRightClickUiFast" : "CtrlClickUiFast", absPos)) return true;
            if (!CanAct || !GameIsForeground || IsBatchRunning) return false;
            if (!ClampToWindow(ref absPos)) return false;
            if (BlockIfProtectedEquipment(absPos, rightClick ? "CtrlRightClickUiFast" : "CtrlClickUiFast")) return false;

            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "ui-ctrl-suspend");
                IsMovementSuspended = true;
            }

            int gap = Math.Clamp(ActionCooldownMs, 25, 40);
            NextActionAt = DateTime.Now.AddMilliseconds(52 + gap);
            _ = DoCtrlClickUiFast(absPos, rightClick);
            LogAction(rightClick ? "CtrlRightClickUiFast" : "CtrlClickUiFast", absPos, Keys.ControlKey, true);
            return true;
        }

        private static async Task DoCtrlClickUiFast(Vector2 absPos, bool rightClick)
        {
            var ct = InputToken;
            bool ctrlDown = false;
            bool btnDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                await SendDelayFastLoot(ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                var hwnd = ResolveHwnd();
                if (hwnd == IntPtr.Zero) return;

                var (cx, cy) = AbsToClient(hwnd, absPos);
                _virtualClientX = cx;
                _virtualClientY = cy;
                var lp = MakeLParam(cx, cy);
                if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);

                // Assert Ctrl both via OS key state (when foreground) and virtual/PostMessage flags
                // so PoE recognizes Ctrl+Click / Ctrl+RightClick 100% reliably without moving the mouse.
                _virtualCtrlDown = true;
                if (IsRealForeground)
                    Input.KeyDown(Keys.ControlKey);
                PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: false));
                ctrlDown = true;
                await Task.Delay(14, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
                await Task.Delay(10, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                if (rightClick)
                {
                    MarkInputEvent("CtrlRightDown", "ui-postmsg");
                    _virtualRightDown = true;
                    PostMessage(hwnd, WM_RBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                    btnDown = true;
                    await Task.Delay(14, ct);
                    _virtualRightDown = false;
                    PostMessage(hwnd, WM_RBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                    btnDown = false;
                }
                else
                {
                    MarkInputEvent("CtrlLeftDown", "ui-postmsg");
                    _virtualLeftDown = true;
                    PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                    btnDown = true;
                    await Task.Delay(14, ct);
                    _virtualLeftDown = false;
                    PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                    btnDown = false;
                }

                await Task.Delay(12, ct);
                PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: true));
                if (IsRealForeground)
                    Input.KeyUp(Keys.ControlKey);
                _virtualCtrlDown = false;
                ctrlDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                var h = ResolveHwnd();
                if (btnDown)
                {
                    if (rightClick)
                    {
                        _virtualRightDown = false;
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_RBUTTONUP, GetMouseWParam(includeButtons: true), MakeLParam(_virtualClientX, _virtualClientY));
                    }
                    else
                    {
                        _virtualLeftDown = false;
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), MakeLParam(_virtualClientX, _virtualClientY));
                    }
                }
                if (ctrlDown)
                {
                    _virtualCtrlDown = false;
                    try
                    {
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_KEYUP, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: true));
                        if (IsRealForeground)
                            Input.KeyUp(Keys.ControlKey);
                    }
                    catch { }
                }
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>
        /// Hover a UI element via PostMessage WM_MOUSEMOVE without moving the physical OS mouse.
        /// </summary>
        public static void HoverUiFast(Vector2 absPos)
        {
            if (!GameIsForeground || !ClampToWindow(ref absPos)) return;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return;
            var (cx, cy) = AbsToClient(hwnd, absPos);
            _virtualClientX = cx;
            _virtualClientY = cy;
            if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);
            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), MakeLParam(cx, cy));
        }

        /// <summary>
        /// Focus a text box via PostMessage (zero physical OS mouse movement), select all &amp; clear,
        /// and type text via WM_CHAR directly into PoE's window message queue.
        /// </summary>
        public static bool ClickAndTypeTextFast(Vector2 absPos, string text)
        {
            if (text == null) return false;
            if (TryCaptureReplay("ClickAndTypeTextFast", absPos)) return true;
            if (!GameIsForeground || IsBatchRunning || !CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;

            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "ui-type-suspend");
                IsMovementSuspended = true;
            }

            IsBatchRunning = true;
            NextActionAt = DateTime.Now.AddMilliseconds(160 + text.Length * 14 + Math.Clamp(ActionCooldownMs, 20, 40));
            _ = DoClickAndTypeTextFast(absPos, text);
            LogAction("ClickAndTypeTextFast", absPos, null, true);
            return true;
        }

        private static async Task DoClickAndTypeTextFast(Vector2 absPos, string text)
        {
            var ct = InputToken;
            bool leftDown = false;
            bool ctrlDown = false;
            Keys? activeKey = null;
            try
            {
                await SendDelayFastLoot(ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                var hwnd = ResolveHwnd();
                if (hwnd == IntPtr.Zero) return;

                var (cx, cy) = AbsToClient(hwnd, absPos);
                _virtualClientX = cx;
                _virtualClientY = cy;
                var lp = MakeLParam(cx, cy);
                if (BackgroundMode) EnsureBackgroundWindowActive(hwnd);

                // Click box via PostMessage to focus it without moving physical mouse
                PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), lp);
                await Task.Delay(8, ct);
                _virtualLeftDown = true;
                PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                leftDown = true;
                await Task.Delay(14, ct);
                _virtualLeftDown = false;
                PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                leftDown = false;
                await Task.Delay(35, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                // Select all (Ctrl+A) and clear
                _virtualCtrlDown = true;
                if (IsRealForeground) Input.KeyDown(Keys.ControlKey);
                else PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: false));
                ctrlDown = true;
                await Task.Delay(14, ct);

                if (IsRealForeground) Input.KeyDown(Keys.A);
                else PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)Keys.A, MakeKeyLParam(Keys.A, isUp: false));
                activeKey = Keys.A;
                await Task.Delay(14, ct);

                if (IsRealForeground) Input.KeyUp(Keys.A);
                else PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)Keys.A, MakeKeyLParam(Keys.A, isUp: true));
                activeKey = null;
                await Task.Delay(12, ct);

                if (IsRealForeground) Input.KeyUp(Keys.ControlKey);
                else PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: true));
                _virtualCtrlDown = false;
                ctrlDown = false;
                await Task.Delay(18, ct);

                for (int b = 0; b < 2; b++)
                {
                    if (IsRealForeground) Input.KeyDown(Keys.Back);
                    else PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)Keys.Back, MakeKeyLParam(Keys.Back, isUp: false));
                    activeKey = Keys.Back;
                    await Task.Delay(12, ct);
                    if (IsRealForeground) Input.KeyUp(Keys.Back);
                    else PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)Keys.Back, MakeKeyLParam(Keys.Back, isUp: true));
                    activeKey = null;
                    await Task.Delay(14, ct);
                }

                // Type characters directly via WM_CHAR (zero physical mouse or clipboard interference)
                foreach (char ch in text)
                {
                    if (!GameIsForeground || ct.IsCancellationRequested) return;
                    PostMessage(hwnd, WM_CHAR, (IntPtr)ch, IntPtr.Zero);
                    await Task.Delay(10, ct);
                }
                MarkInputEvent("TypeTextFast", text);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                var h = ResolveHwnd();
                if (leftDown)
                {
                    _virtualLeftDown = false;
                    if (h != IntPtr.Zero)
                        PostMessage(h, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), MakeLParam(_virtualClientX, _virtualClientY));
                }
                if (activeKey.HasValue)
                {
                    try
                    {
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_KEYUP, (IntPtr)(int)activeKey.Value, MakeKeyLParam(activeKey.Value, isUp: true));
                        if (IsRealForeground) Input.KeyUp(activeKey.Value);
                    }
                    catch { }
                }
                if (ctrlDown)
                {
                    _virtualCtrlDown = false;
                    try
                    {
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_KEYUP, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: true));
                        if (IsRealForeground) Input.KeyUp(Keys.ControlKey);
                    }
                    catch { }
                }
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(Math.Clamp(ActionCooldownMs, 20, 40) + 25);
            }
        }

        private static Random _rng => Random.Shared;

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
            lock (_heldKeysLock)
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
                MoveCursorForSteering(absScreenPos);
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

            MoveCursorForSteering(absScreenPos);
            _movementCursorPos = absScreenPos;
            _movementKey = moveKey;

            IsMovementActive = true;

            // Press the movement key using the fast combat/movement gap (28ms instead of 100ms UI gate)
            // so shoot -> kite transitions never freeze the archer in place!
            if (!IsMovementSuspended && CanSendFastCombatEvent)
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
        private const int CursorUpdateMinIntervalMs = 28; // ~35 updates/sec max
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

            MoveCursorForSteering(absScreenPos);
            _movementCursorPos = absScreenPos;
            _lastCursorUpdate = DateTime.Now;
            return true;
        }

        /// <summary>
        /// Non-blocking smooth cursor steering for movement: glides visibly toward target each tick
        /// without stalling the main thread or slowing down sharp dodge/kite reversals.
        /// </summary>
        private static void MoveCursorForSteering(Vector2 targetAbsPos)
        {
            if (!SmoothMouseMovement || BackgroundMode)
            {
                SetVirtualCursor(targetAbsPos);
                return;
            }
            var cur = GetCurrentCursorAbsPos();
            var delta = targetAbsPos - cur;
            float dist = delta.Length();
            if (dist < 10f)
            {
                SetVirtualCursor(targetAbsPos);
                return;
            }
            float speed = Math.Clamp(MouseMoveSpeed, 0.4f, 2.5f);
            float maxStepPx = 180f * speed;
            // Allow slightly faster snap on very large reversals so kiting/turns stay crisp
            if (dist > 600f) maxStepPx *= 1.35f;
            if (dist <= maxStepPx)
            {
                SetVirtualCursor(targetAbsPos);
                return;
            }
            var step = cur + (delta / dist) * maxStepPx;
            SetVirtualCursor(step);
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

            // Enforce fast combat/movement rate limit before re-pressing the movement key
            if (!CanSendFastCombatEvent) return;

            // Same guards as StartMovement — cursor off player, no stuck modifiers.
            var target = NudgeOffPlayer(_movementCursorPos);
            _movementCursorPos = target;
            ReleaseAllModifiersBeforeMove();
            SetVirtualCursor(target);
            SendKeyDown(_movementKey, "resume");
            IsMovementSuspended = false;
        }

        /// <summary>
        /// Force-refresh the held movement key (KeyUp + fresh KeyDown at current target) in both
        /// BackgroundMode and Foreground mode. Recovers immediately if PoE stopped walking after
        /// grazing an obstacle, closing a UI panel, or casting a movement skill while the OS still
        /// considers the key logically held down.
        /// </summary>
        public static void RefreshMovementKey()
        {
            if (!IsMovementActive || IsMovementSuspended) return;
            if (HasHeldModifiers || HasHeldKeys || IsBatchRunning) return;
            var now = DateTime.Now;
            if ((now - _lastMoveKeyRefresh).TotalMilliseconds < 650) return;

            var target = NudgeOffPlayer(_movementCursorPos);
            _movementCursorPos = target;

            if (BackgroundMode)
            {
                var hwnd = ResolveHwnd();
                if (hwnd == IntPtr.Zero || GetForegroundWindow() != hwnd) return;
                PostMessage(hwnd, WM_KEYUP, (IntPtr)(int)(_movementKey & Keys.KeyCode),
                    MakeKeyLParam(_movementKey, isUp: true, isRepeat: false));
                SetVirtualCursor(target);
                PostMessage(hwnd, WM_KEYDOWN, (IntPtr)(int)(_movementKey & Keys.KeyCode),
                    MakeKeyLParam(_movementKey, isUp: false, isRepeat: false));
                _lastMoveKeyRefresh = now;
                return;
            }

            if (!IsRealForeground || !CanSendInputEvent) return;
            ReleaseAllModifiersBeforeMove();
            SendKeyUp(_movementKey, "refresh");
            SetVirtualCursor(target);
            SendKeyDown(_movementKey, "refresh");
            _lastMoveKeyRefresh = now;
            LogAction("RefreshMovement", target, _movementKey, true);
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
                    List<Keys> heldSnapshot;
                    lock (_heldKeysLock)
                        heldSnapshot = _heldKeys.Keys.ToList();
                    foreach (var k in heldSnapshot)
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

        // ══════════════════════════════════════════════════════════════
        // Async input cancellation (TASK-01)
        // ══════════════════════════════════════════════════════════════

        private static CancellationTokenSource _inputCts = new();

        /// <summary>Cancellation token for in-flight async input sequences. Capture once at method entry.</summary>
        public static CancellationToken InputToken => Volatile.Read(ref _inputCts).Token;

        /// <summary>
        /// Cancel all pending async input chains (clicks, holds, stash crafting, incubators, harvest orbs).
        /// Call explicitly on pause, stop, focus loss, tick error, shutdown, and stash/harvest cancel.
        /// </summary>
        public static void CancelPendingInputs()
        {
            var old = Interlocked.Exchange(ref _inputCts, new CancellationTokenSource());
            try { old.Cancel(); } catch { }
            ReleaseStuckOsModifiers();
            // Do NOT Dispose old: other threads may still read Token from it concurrently.
        }

        /// <summary>
        /// Explicitly release OS Ctrl/Shift keys if Windows still reports them stuck down
        /// (e.g. after a canceled CtrlClickBatch or timeout), preventing Ctrl+Arrow tab jumps.
        /// </summary>
        public static void ReleaseStuckOsModifiers()
        {
            _virtualCtrlDown = false;
            _virtualShiftDown = false;
            try
            {
                if ((GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0)
                    Input.KeyUp(Keys.ControlKey);
                if ((GetAsyncKeyState((int)Keys.LControlKey) & 0x8000) != 0)
                    Input.KeyUp(Keys.LControlKey);
                if ((GetAsyncKeyState((int)Keys.RControlKey) & 0x8000) != 0)
                    Input.KeyUp(Keys.RControlKey);
                if ((GetAsyncKeyState((int)Keys.ShiftKey) & 0x8000) != 0)
                    Input.KeyUp(Keys.ShiftKey);
            }
            catch { }
        }

        /// <summary>Currently held keys and when they were pressed.</summary>
        private static readonly Dictionary<Keys, DateTime> _heldKeys = new();
        private static readonly object _heldKeysLock = new();
        private static int _holdGeneration;

        /// <summary>Auto-release held keys after this many seconds (safety watchdog).</summary>
        public static float HeldKeyTimeoutSeconds = 5f;

        /// <summary>True if any keys are currently held down.</summary>
        public static bool HasHeldKeys
        {
            get { lock (_heldKeysLock) return _heldKeys.Count > 0; }
        }

        /// <summary>True if a modifier key (Ctrl, Shift, Alt) is currently held.
        /// Used to block overlay key presses that would combine with the modifier.</summary>
        public static bool HasHeldModifiers
        {
            get
            {
                lock (_heldKeysLock)
                {
                    return _heldKeys.Keys.Any(k =>
                        k == Keys.LControlKey || k == Keys.RControlKey || k == Keys.ControlKey ||
                        k == Keys.LShiftKey || k == Keys.RShiftKey || k == Keys.ShiftKey ||
                        k == Keys.LMenu || k == Keys.RMenu || k == Keys.Menu);
                }
            }
        }

        /// <summary>Check if a specific key is currently held.</summary>
        public static bool IsHeld(Keys key)
        {
            lock (_heldKeysLock) return _heldKeys.ContainsKey(key);
        }

        /// <summary>
        /// Register a key as held in the tracking map (for watchdog/release).
        /// Use when KeyDown is sent directly (bypassing HoldKey) to ensure
        /// ReleaseAllKeys and the watchdog know about it.
        /// </summary>
        public static void TrackHeldKey(Keys key)
        {
            lock (_heldKeysLock) _heldKeys[key] = DateTime.Now;
        }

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

            lock (_heldKeysLock)
            {
                // Release if already held (prevents double-down)
                if (_heldKeys.ContainsKey(key))
                    SendKeyUp(key);

                if (SendKeyDown(key))
                    _heldKeys[key] = DateTime.Now;
            }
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
            lock (_heldKeysLock)
            {
                if (_heldKeys.Remove(key))
                    SendKeyUp(key);
            }

            var moveMs = EstimateMoveMs(absPos);
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + ActionCooldownMs);
            _ = DoHoldKeyAt(absPos, key);
            return true;
        }

        private static async Task DoHoldKeyAt(Vector2 absPos, Keys key)
        {
            var ct = InputToken;
            var gen = Volatile.Read(ref _holdGeneration);
            try
            {
                await MoveCursorTo(absPos, ct);
                await Task.Delay(RandSettle(), ct);
                await SendDelay(ct);
                if (ct.IsCancellationRequested || Volatile.Read(ref _holdGeneration) != gen || !GameIsForeground)
                    return;

                lock (_heldKeysLock)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _holdGeneration) != gen || !GameIsForeground)
                        return;
                    SendKeyDown(key);
                    _heldKeys[key] = DateTime.Now;
                }
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>Release a specific held key.</summary>
        public static void ReleaseKey(Keys key)
        {
            lock (_heldKeysLock)
            {
                if (_heldKeys.Remove(key))
                    SendKeyUp(key);
            }
        }

        /// <summary>
        /// Release ALL held keys. Called automatically before new actions,
        /// on mode exit, area change, and phase transitions.
        /// </summary>
        public static void ReleaseAllKeys()
        {
            Interlocked.Increment(ref _holdGeneration);
            lock (_heldKeysLock)
            {
                if (_heldKeys.Count > 0)
                {
                    foreach (var key in _heldKeys.Keys.ToList())
                        SendKeyUp(key);
                    _heldKeys.Clear();
                }
            }
            ReleaseStuckOsModifiers();
        }

        /// <summary>
        /// Tick the held key watchdog. Call once per frame from BotCore.
        /// Auto-releases keys held longer than HeldKeyTimeoutSeconds.
        /// </summary>
        public static void TickHeldKeys()
        {
            var now = DateTime.Now;
            List<Keys>? keepaliveKeys = null;

            lock (_heldKeysLock)
            {
                if (_heldKeys.Count == 0) return;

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

                if (BackgroundMode && _heldKeys.Count > 0 && !IsBatchRunning &&
                    (now - _lastHeldKeyRefresh).TotalMilliseconds >= 350)
                {
                    keepaliveKeys = _heldKeys.Keys.ToList();
                }
            }

            // Periodic repeat keepalive for held channel keys (e.g. Cyclone) in BackgroundMode
            if (keepaliveKeys != null)
            {
                var hwnd = ResolveHwnd();
                if (hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd)
                {
                    _lastHeldKeyRefresh = now;
                    foreach (var k in keepaliveKeys)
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
        private const int DelayFloorMs = 10;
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

        /// <summary>Min ms for smooth cursor travel (very short moves, e.g. adjacent stash slots).</summary>
        private const int MoveMinMs = 65;
        /// <summary>Max ms for smooth cursor travel (full screen moves).</summary>
        private const int MoveMaxMs = 240;
        /// <summary>Fast fallback min/max ms when SmoothMouseMovement is turned OFF.</summary>
        private const int FastMoveMinMs = 10;
        private const int FastMoveMaxMs = 45;
        /// <summary>Distance in pixels that maps to MoveMaxMs.</summary>
        private const float MoveMaxDistance = 1600f;
        /// <summary>Max perpendicular Bezier arc offset in pixels.</summary>
        private const float MaxBezierArcPx = 26f;
        /// <summary>Max random pixel offset applied to final cursor landing position.</summary>
        private const float LandingJitterPx = 1.2f;

        private static int GetEffectiveMoveMaxMs()
        {
            if (!SmoothMouseMovement) return FastMoveMaxMs;
            float speed = Math.Clamp(MouseMoveSpeed, 0.4f, 2.5f);
            return Math.Max(30, (int)(MoveMaxMs / speed));
        }

        private static int ComputeMoveDurationMs(float dist)
        {
            if (dist < 5f) return 0;
            float t = Math.Clamp(dist / MoveMaxDistance, 0f, 1f);
            if (!SmoothMouseMovement)
                return FastMoveMinMs + (int)((FastMoveMaxMs - FastMoveMinMs) * t);

            float speed = Math.Clamp(MouseMoveSpeed, 0.4f, 2.5f);
            int baseMs = MoveMinMs + (int)((MoveMaxMs - MoveMinMs) * MathF.Pow(t, 0.85f));
            return Math.Max(25, (int)(baseMs / speed));
        }

        /// <summary>
        /// Smoothly glide the cursor from current position to target along a gently curved
        /// quadratic Bezier arc with ease-in-out timing (visible, human-like motion).
        /// </summary>
        private static async Task MoveCursorTo(Vector2 target, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!GameIsForeground || CheckUserMouseActivity()) return;
            var start = GetCurrentCursorAbsPos();
            var delta = target - start;
            var dist = delta.Length();

            if (dist < 5f)
            {
                if (GameIsForeground && !IsUserMouseYielding && !ct.IsCancellationRequested)
                    SetVirtualCursor(target);
                return;
            }

            int totalMs = ComputeMoveDurationMs(dist);
            int steps = SmoothMouseMovement
                ? Math.Clamp((int)Math.Ceiling(dist / 24f), 6, 20)
                : 5;
            int stepDelayMs = Math.Max(4, totalMs / steps);

            // Quadratic Bezier control point with subtle perpendicular arc
            var perp = new Vector2(-delta.Y / dist, delta.X / dist);
            float maxArc = SmoothMouseMovement ? Math.Min(MaxBezierArcPx, dist * 0.14f) : 1.2f;
            float arcOffset = (float)(_rng.NextDouble() * 2.0 - 1.0) * maxArc;
            var control = start + delta * 0.5f + perp * arcOffset;

            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!GameIsForeground || CheckUserMouseActivity()) return;

                float p = (float)i / steps;
                // Smoothstep ease-in-out for natural wrist acceleration & deceleration
                float u = SmoothMouseMovement ? (p * p * (3f - 2f * p)) : p;
                float inv = 1f - u;
                var pos = (inv * inv) * start + (2f * inv * u) * control + (u * u) * target;

                SetVirtualCursor(pos);
                await Task.Delay(stepDelayMs, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (!GameIsForeground || CheckUserMouseActivity()) return;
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

            var settle = instantSkill ? 22 : 20;
            var hold = 34;
            NextActionAt = DateTime.Now.AddMilliseconds(settle + hold + Math.Min(ActionCooldownMs, 55));
            _ = DoFastDodgeCursorPressKey(absPos, key, settle, hold, holdShift: instantSkill);
            LogAction("DashPressKey", absPos, key, true);
            return true;
        }

        /// <summary>Fast melee targeted-attack press (e.g. Viper Strike of the Mamba).
        /// Respects CanAct gate, releases Move-Only cleanly WITHOUT center-snapping SuspendMovement,
        /// and snaps cursor directly onto the target with minimal settle.</summary>
        public static bool FastTargetPressKey(Vector2 absPos, Keys key)
        {
            if (TryCaptureReplay("FastTargetPressKey", absPos, key)) return true;
            if (!CanAct || !GameIsForeground) { LogAction("FastTargetPressKey", absPos, key, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("FastTargetPressKey", absPos, key, false); return false; }

            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "attack-suspend");
                IsMovementSuspended = true;
            }
            ReleaseAllKeys();

            const int settle = 18;
            const int hold = 28;
            NextActionAt = DateTime.Now.AddMilliseconds(settle + hold + Math.Min(ActionCooldownMs, 45));
            _ = DoFastDodgeCursorPressKey(absPos, key, settle, hold, holdShift: false);
            LogAction("FastTargetPressKey", absPos, key, true);
            return true;
        }

        /// <summary>Force cursor+key press, bypassing the input gate. For dodge — survival trumps input cadence.
        /// Snaps cursor immediately with minimal settle (without center-snapping SuspendMovement) so instant
        /// blinks (Frostblink) beat lethal slams and explosions.</summary>
        public static bool ForceCursorPressKey(Vector2 absPos, Keys key, bool instantSkill = false, int minHoldMs = 0)
        {
            if (!GameIsForeground) { LogAction("ForceCursorPressKey", absPos, key, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("ForceCursorPressKey", absPos, key, false); return false; }
            // Release movement key cleanly WITHOUT snapping cursor back to screen center
            if (IsMovementActive && !IsMovementSuspended)
            {
                SendKeyUp(_movementKey, "dodge-suspend");
                IsMovementSuspended = true;
            }
            if (!instantSkill)
                ReleaseAllKeys();
            // At 50 FPS (20ms/frame), cursor settle >= 22ms and key hold 32-46ms (or minHoldMs for
            // Strongbox spawn-stutter resilience) guarantee PoE reads both aim coordinates AND keydown.
            var settle = instantSkill ? 22 : 28;
            var hold = Math.Max(minHoldMs, Math.Clamp(RandHold(), 32, 46));
            NextActionAt = DateTime.Now.AddMilliseconds(settle + hold + Math.Min(ActionCooldownMs, 50));
            // Instant travel skills (Frostblink) MUST hold Shift ("Attack In Place") so PoE ALWAYS teleports
            // immediately toward the cursor even when "Always Attack Without Moving" is not toggled in-game
            // or the cursor points across obstacles/strongboxes.
            _ = DoFastDodgeCursorPressKey(absPos, key, settle, hold, holdShift: instantSkill);
            LogAction("ForceCursorPressKey", absPos, key, true);
            return true;
        }

        private static async Task DoFastDodgeCursorPressKey(Vector2 absPos, Keys key, int settleMs, int holdMs, bool holdShift = false)
        {
            var ct = InputToken;
            bool keyDown = false;
            bool shiftDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                SetVirtualCursor(absPos);
                if (holdShift)
                {
                    DispatchKeyDown(Keys.ShiftKey);
                    shiftDown = true;
                }
                await Task.Delay(settleMs, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                // Re-assert exact dodge cursor right before key down so Frostblink always lands on target
                SetVirtualCursor(absPos);
                MarkInputEvent("KeyDown", holdShift ? $"Shift+{key} dodge" : $"{key} dodge");
                DispatchKeyDown(key);
                keyDown = true;
                await Task.Delay(holdMs, ct);
                LogRawInput("KeyUp", holdShift ? $"Shift+{key} dodge" : $"{key} dodge");
                DispatchKeyUp(key);
                keyDown = false;
                if (shiftDown)
                {
                    DispatchKeyUp(Keys.ShiftKey);
                    shiftDown = false;
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (keyDown)
                    try { DispatchKeyUp(key); } catch { }
                if (shiftDown)
                    try { DispatchKeyUp(Keys.ShiftKey); } catch { }
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        private static async Task DoCursorPressKey(Vector2 absPos, Keys key, int settleMs, int holdMs,
            Func<Vector2?>? positionCorrection = null)
        {
            var ct = InputToken;
            bool keyDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                await MoveCursorTo(absPos, ct);
                await Task.Delay(settleMs, ct);
                if (ct.IsCancellationRequested) return;

                // Final position correction — snap to where the target is NOW
                var corrected = positionCorrection?.Invoke();
                if (corrected.HasValue)
                    SetVirtualCursor(corrected.Value);

                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                SendKeyDown(key);
                keyDown = true;
                await Task.Delay(holdMs, ct);
                await SendDelay(ct);
                SendKeyUp(key);
                keyDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (keyDown)
                    try { SendKeyUp(key); } catch { }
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
            var ct = InputToken;
            bool keyDown = false;
            try
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                // Log rate without tripping _lastInputEvent / HardFloorMs so emergency Life/Mana flasks
                // NEVER black out ThreatSystem dodges, CombatSystem, or Cyclone steering for 85ms!
                LogRawInput("KeyDown", $"{key} emergency-overlay");
                DispatchKeyDown(key);
                keyDown = true;
                await Task.Delay(holdMs, ct);
                LogRawInput("KeyUp", $"{key} emergency-overlay");
                DispatchKeyUp(key);
                keyDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (keyDown)
                    try { DispatchKeyUp(key); } catch { }
            }
        }

        private static async Task DoPressKey(Keys key, int holdMs)
        {
            var ct = InputToken;
            bool keyDown = false;
            try
            {
                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                SendKeyDown(key);
                keyDown = true;
                await Task.Delay(holdMs, ct);
                await SendDelay(ct);
                SendKeyUp(key);
                keyDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (keyDown)
                    try { SendKeyUp(key); } catch { }
            }
        }

        /// <summary>
        /// Open PoE chat (Enter), erase any pre-filled channel prefix like '#' or '@' (Ctrl+A + Backspace),
        /// type a slash command (e.g. "/hideout") using layout-independent Unicode input (safe on RU/EN layouts),
        /// and submit with Enter.
        /// </summary>
        public static bool SendChatCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return false;
            if (TryCaptureReplay("SendChatCommand", key: Keys.Enter)) return true;
            if (!GameIsForeground || IsBatchRunning || !CanAct) return false;

            SuspendMovement();
            ReleaseAllKeys();
            IsBatchRunning = true;
            var totalMs = 700 + command.Length * 35 + ActionCooldownMs;
            NextActionAt = DateTime.Now.AddMilliseconds(totalMs);
            _ = DoSendChatCommand(command);
            LogAction("SendChatCommand", null, Keys.Enter, true);
            return true;
        }

        private static void DispatchUnicodeChar(char ch)
        {
            if (BackgroundMode)
            {
                var hwnd = ResolveHwnd();
                if (hwnd == IntPtr.Zero) return;
                PostMessage(hwnd, WM_CHAR, (IntPtr)ch, IntPtr.Zero);
                return;
            }

            var inputs = new Win32Input[2];
            inputs[0].Type = INPUT_KEYBOARD;
            inputs[0].U.Ki = new KeybdInput { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE };
            inputs[1].Type = INPUT_KEYBOARD;
            inputs[1].U.Ki = new KeybdInput { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP };
            SendInput(2, inputs, Marshal.SizeOf<Win32Input>());
        }

        private static async Task DoSendChatCommand(string command)
        {
            var ct = InputToken;
            bool ctrlDown = false;
            Keys? activeKey = null;
            try
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                ReleaseAllModifiersBeforeMove();

                // 1. Open chat box
                DispatchKeyDown(Keys.Enter);
                activeKey = Keys.Enter;
                await Task.Delay(35, ct);
                DispatchKeyUp(Keys.Enter);
                activeKey = null;
                await Task.Delay(140, ct);

                // 2. Select all & erase any pre-filled channel prefix ('#', '$', '%', '&', '@user')
                DispatchKeyDown(Keys.ControlKey);
                ctrlDown = true;
                await Task.Delay(35, ct);
                DispatchKeyDown(Keys.A);
                activeKey = Keys.A;
                await Task.Delay(30, ct);
                DispatchKeyUp(Keys.A);
                activeKey = null;
                await Task.Delay(30, ct);
                DispatchKeyUp(Keys.ControlKey);
                ctrlDown = false;
                await Task.Delay(55, ct);

                DispatchKeyDown(Keys.Back);
                activeKey = Keys.Back;
                await Task.Delay(30, ct);
                DispatchKeyUp(Keys.Back);
                activeKey = null;
                await Task.Delay(45, ct);
                // Second Backspace safety in case chat only had a single '#' and ignored Ctrl+A
                DispatchKeyDown(Keys.Back);
                activeKey = Keys.Back;
                await Task.Delay(30, ct);
                DispatchKeyUp(Keys.Back);
                activeKey = null;
                await Task.Delay(65, ct);

                // 3. Type command via layout-independent Unicode characters (immune to RU layout / CapsLock)
                foreach (char ch in command)
                {
                    if (!GameIsForeground || ct.IsCancellationRequested) return;
                    DispatchUnicodeChar(ch);
                    await Task.Delay(25, ct);
                }

                await Task.Delay(90, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                // 4. Submit command
                DispatchKeyDown(Keys.Enter);
                activeKey = Keys.Enter;
                await Task.Delay(35, ct);
                DispatchKeyUp(Keys.Enter);
                activeKey = null;
                MarkInputEvent("ChatCmd", command);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (activeKey.HasValue)
                    try { DispatchKeyUp(activeKey.Value); } catch { }
                if (ctrlDown)
                    try { DispatchKeyUp(Keys.ControlKey); } catch { }
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs + 250);
            }
        }

        /// <summary>
        /// Click a UI text box at absPos, clear its contents (Ctrl+A + Backspace x2),
        /// and type text via layout-independent Unicode input (safe on RU/EN layouts).
        /// </summary>
        public static bool ClickAndTypeText(Vector2 absPos, string text)
        {
            if (text == null) return false;
            if (TryCaptureReplay("ClickAndTypeText", absPos)) return true;
            if (!GameIsForeground || IsBatchRunning || !CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;

            SuspendMovement();
            ReleaseAllKeys();
            IsBatchRunning = true;
            var moveMs = EstimateMoveMs(absPos);
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + 500 + text.Length * 35 + ActionCooldownMs);
            _ = DoClickAndTypeText(absPos, text);
            LogAction("ClickAndTypeText", absPos, null, true);
            return true;
        }

        private static async Task DoClickAndTypeText(Vector2 absPos, string text)
        {
            var ct = InputToken;
            bool ctrlDown = false;
            bool leftDown = false;
            Keys? activeKey = null;
            try
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                ReleaseAllModifiersBeforeMove();
                await MoveCursorTo(absPos, ct);
                await Task.Delay(50, ct);
                SendLeftDown("type-focus");
                leftDown = true;
                await Task.Delay(35, ct);
                SendLeftUp("type-focus");
                leftDown = false;
                await Task.Delay(90, ct);

                DispatchKeyDown(Keys.ControlKey);
                ctrlDown = true;
                await Task.Delay(30, ct);
                DispatchKeyDown(Keys.A);
                activeKey = Keys.A;
                await Task.Delay(25, ct);
                DispatchKeyUp(Keys.A);
                activeKey = null;
                await Task.Delay(25, ct);
                DispatchKeyUp(Keys.ControlKey);
                ctrlDown = false;
                await Task.Delay(40, ct);

                for (int b = 0; b < 2; b++)
                {
                    DispatchKeyDown(Keys.Back);
                    activeKey = Keys.Back;
                    await Task.Delay(25, ct);
                    DispatchKeyUp(Keys.Back);
                    activeKey = null;
                    await Task.Delay(35, ct);
                }

                foreach (char ch in text)
                {
                    if (!GameIsForeground || ct.IsCancellationRequested) return;
                    DispatchUnicodeChar(ch);
                    await Task.Delay(25, ct);
                }
                MarkInputEvent("TypeText", text);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (leftDown) try { SendLeftUp("type-cancel"); } catch { }
                if (activeKey.HasValue) try { DispatchKeyUp(activeKey.Value); } catch { }
                if (ctrlDown) try { DispatchKeyUp(Keys.ControlKey); } catch { }
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs + 120);
            }
        }

        /// <summary>
        /// Move cursor onto a UI item at absPos, settle so PoE populates its hover state,
        /// and press Ctrl+C so PoE copies the full item description + price Note to clipboard.
        /// </summary>
        public static bool HoverAndCopy(Vector2 absPos)
        {
            if (TryCaptureReplay("HoverAndCopy", absPos)) return true;
            if (!GameIsForeground || IsBatchRunning || !CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;

            SuspendMovement();
            ReleaseAllKeys();
            IsBatchRunning = true;
            var moveMs = EstimateMoveMs(absPos);
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + 280 + ActionCooldownMs);
            _ = DoHoverAndCopy(absPos);
            LogAction("HoverAndCopy", absPos, Keys.C, true);
            return true;
        }

        private static async Task DoHoverAndCopy(Vector2 absPos)
        {
            var ct = InputToken;
            bool ctrlDown = false;
            bool cDown = false;
            try
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                ReleaseAllModifiersBeforeMove();
                await MoveCursorTo(absPos, ct);
                await Task.Delay(130, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                DispatchKeyDown(Keys.ControlKey);
                ctrlDown = true;
                await Task.Delay(30, ct);
                DispatchKeyDown(Keys.C);
                cDown = true;
                await Task.Delay(35, ct);
                DispatchKeyUp(Keys.C);
                cDown = false;
                await Task.Delay(25, ct);
                DispatchKeyUp(Keys.ControlKey);
                ctrlDown = false;
                MarkInputEvent("HoverCopy", $"{absPos.X:F0},{absPos.Y:F0}");
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (cDown) try { DispatchKeyUp(Keys.C); } catch { }
                if (ctrlDown) try { DispatchKeyUp(Keys.ControlKey); } catch { }
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs + 60);
            }
        }

        /// <summary>
        /// Move cursor to absPos and send a mouse wheel delta (negative = scroll down).
        /// </summary>
        public static bool ScrollWheel(Vector2 absPos, int wheelDelta)
        {
            if (TryCaptureReplay("ScrollWheel", absPos)) return true;
            if (!GameIsForeground || IsBatchRunning || !CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;

            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + 150 + ActionCooldownMs);
            _ = DoScrollWheel(absPos, wheelDelta);
            LogAction("ScrollWheel", absPos, null, true);
            return true;
        }

        private static async Task DoScrollWheel(Vector2 absPos, int wheelDelta)
        {
            var ct = InputToken;
            try
            {
                await MoveCursorTo(absPos, ct);
                await Task.Delay(60, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                var hwnd = ResolveHwnd();
                if (hwnd != IntPtr.Zero)
                {
                    var wParam = (IntPtr)((wheelDelta & 0xFFFF) << 16);
                    var lParam = MakeLParam((int)absPos.X, (int)absPos.Y);
                    PostMessage(hwnd, WM_MOUSEWHEEL, wParam, lParam);
                }
                MarkInputEvent("Scroll", wheelDelta.ToString());
            }
            catch (OperationCanceledException) { }
            catch { }
        }

        /// <summary>
        /// Try to resolve the Path of Exile client window screen rectangle via Win32 even when
        /// GameController.Window.GetWindowRectangle() is unavailable (e.g. on Login / Character Select).
        /// </summary>
        public static bool TryGetClientScreenRect(out SharpDX.RectangleF rect)
        {
            rect = default;
            var hwnd = ResolveHwnd();
            if (hwnd == IntPtr.Zero) return false;
            if (!GetClientRect(hwnd, out var cr)) return false;
            int w = cr.Right - cr.Left;
            int h = cr.Bottom - cr.Top;
            if (w < 100 || h < 100) return false;
            var pt = new POINT { X = cr.Left, Y = cr.Top };
            if (!ClientToScreen(hwnd, ref pt)) return false;
            rect = new SharpDX.RectangleF(pt.X, pt.Y, w, h);
            WindowRect = rect;
            return true;
        }

        // ── Equipment Paperdoll Click Protection ──

        /// <summary>
        /// Absolute screen-space bounds of the Character Equipment Paperdoll (Weapon1, Offhand1,
        /// BodyArmour1, Helm1, Amulet1, Ring1, Ring2, Gloves1, Boots1, Belt1) while InventoryPanel
        /// is visible. Any accidental click inside this rectangle is hard-blocked.
        /// </summary>
        public static SharpDX.RectangleF ProtectedEquipmentAbsRect { get; set; } = SharpDX.RectangleF.Empty;

        /// <summary>Optional log callback for blocked safety clicks.</summary>
        public static Action<string>? SafetyLog { get; set; }

        public static bool IsInsideProtectedEquipment(Vector2 absPos)
        {
            var r = ProtectedEquipmentAbsRect;
            return r.Width > 10f && r.Height > 10f &&
                   absPos.X >= r.Left && absPos.X <= r.Right &&
                   absPos.Y >= r.Top && absPos.Y <= r.Bottom;
        }

        private static DateTime _lastSafetyBlockLogAt = DateTime.MinValue;
        private static bool BlockIfProtectedEquipment(Vector2 absPos, string action)
        {
            if (!IsInsideProtectedEquipment(absPos))
                return false;
            if ((DateTime.Now - _lastSafetyBlockLogAt).TotalMilliseconds >= 1000)
            {
                _lastSafetyBlockLogAt = DateTime.Now;
                SafetyLog?.Invoke($"[SAFETY] BLOCKED {action} inside Equipment Paperdoll at ({absPos.X:F0},{absPos.Y:F0})");
            }
            LogAction(action + "(BLOCKED_EQUIP)", absPos, null, false);
            return true;
        }

        // ── Mouse clicks ──

        /// <summary>Move cursor, settle, left-click (hold+release). Suspends continuous movement.</summary>
        public static bool Click(Vector2 absPos, Func<Vector2?>? positionCorrection = null, bool strictCorrection = false)
        {
            if (TryCaptureReplay("Click", absPos)) return true;
            if (!CanAct) { LogAction("Click", absPos, null, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("Click", absPos, null, false); return false; }
            if (BlockIfProtectedEquipment(absPos, "Click")) return false;
            SuspendMovement();
            ReleaseAllKeys();
            var moveMs = EstimateMoveMs(absPos);
            var settle = RandSettle();
            var hold = RandHold();
            NextActionAt = DateTime.Now.AddMilliseconds(moveMs + settle + hold + ActionCooldownMs);
            _ = DoClick(absPos, rightClick: false, settle, hold, positionCorrection, strictCorrection);
            LogAction("Click", absPos, null, true);
            return true;
        }

        /// <summary>
        /// Real OS click with extended hover and hold (no instant cursor restore) for UI controls
        /// like PoE 3.30's circular Thread slots that ignore rapid PostMessage/instant-restore clicks
        /// at low FPS.
        /// </summary>
        public static bool ClickRealHold(Vector2 absPos, int hoverMs = 130, int holdMs = 75)
        {
            if (!CanAct) return false;
            if (!ClampToWindow(ref absPos)) return false;
            if (BlockIfProtectedEquipment(absPos, "ClickRealHold")) return false;
            SuspendMovement();
            ReleaseAllKeys();
            NextActionAt = DateTime.Now.AddMilliseconds(hoverMs + holdMs + 90);
            _ = DoClickRealHoldAsync(absPos, hoverMs, holdMs);
            LogAction("ClickRealHold", absPos, null, true);
            return true;
        }

        private static async Task DoClickRealHoldAsync(Vector2 absPos, int hoverMs, int holdMs)
        {
            var ct = InputToken;
            bool leftDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                lock (_userMouseLock)
                {
                    var now = DateTime.Now;
                    FinalizeExpiredYieldLocked(now);
                    if (YieldMouseToUser && !ReplayMode && now < _userMouseYieldUntil) return;
                    _lastBotSetCursorPos = absPos;
                    _hasBotSetCursorPos = true;
                    _lastBotSetCursorAt = now;
                    Input.SetCursorPos(absPos);
                }
                var hwnd = ResolveHwnd();
                if (hwnd != IntPtr.Zero)
                {
                    var (cx, cy) = AbsToClient(hwnd, absPos);
                    _virtualClientX = cx;
                    _virtualClientY = cy;
                    PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), MakeLParam(cx, cy));
                }
                await Task.Delay(hoverMs, ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;
                MarkInputEvent("LeftDown", "ClickRealHold");
                if (IsRealForeground)
                {
                    Input.LeftDown();
                    leftDown = true;
                    await Task.Delay(holdMs, ct);
                    Input.LeftUp();
                    leftDown = false;
                }
                else if (hwnd != IntPtr.Zero)
                {
                    var (cx, cy) = AbsToClient(hwnd, absPos);
                    var lp = MakeLParam(cx, cy);
                    _virtualLeftDown = true;
                    PostMessage(hwnd, WM_LBUTTONDOWN, GetMouseWParam(includeButtons: true), lp);
                    leftDown = true;
                    await Task.Delay(holdMs, ct);
                    _virtualLeftDown = false;
                    PostMessage(hwnd, WM_LBUTTONUP, GetMouseWParam(includeButtons: true), lp);
                    leftDown = false;
                }
                LogRawInput("LeftUp", "ClickRealHold");
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                {
                    try { if (IsRealForeground) Input.LeftUp(); else _virtualLeftDown = false; } catch { }
                }
                Interlocked.Decrement(ref _cursorLockDepth);
            }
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
            if (BlockIfProtectedEquipment(absPos, "RightClick")) return false;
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

        /// <summary>
        /// Save OS cursor, snap to absPos, send real OS Left/Right Down+Up (~18ms), and restore OS cursor
        /// under _userMouseLock so PoE 3.30 foreground clicks register 100% on the first attempt without
        /// stealing the user's mouse or triggering false YieldMouseToUser.
        /// </summary>
        private static async Task<bool> ExecuteInstantRestoreOsClickAsync(
            Vector2 absPos, bool rightClick, int holdMs, CancellationToken ct, string context,
            Func<bool>? preClickGuard = null)
        {
            if (!ClampToWindow(ref absPos)) return false;
            if (BlockIfProtectedEquipment(absPos, context)) return false;
            if (!GameIsForeground || !IsRealForeground || ct.IsCancellationRequested) return false;

            await SendDelay(ct);
            if (!GameIsForeground || !IsRealForeground || ct.IsCancellationRequested) return false;

            bool hasSaved = GetCursorPos(out var savedPt);
            bool movedPhysical = false;
            bool btnDown = false;
            Vector2 movedToAbs = absPos;
            try
            {
                bool blockedByYield = false;
                lock (_userMouseLock)
                {
                    var now = DateTime.Now;
                    FinalizeExpiredYieldLocked(now);
                    if (YieldMouseToUser && !ReplayMode && now < _userMouseYieldUntil)
                    {
                        blockedByYield = true;
                    }
                    else
                    {
                        if (_hasBotSetCursorPos)
                        {
                            _prevBotSetCursorPos = _lastBotSetCursorPos;
                            _hasPrevBotSetCursorPos = true;
                            _prevBotSetCursorAt = now;
                        }
                        _lastBotSetCursorPos = absPos;
                        _hasBotSetCursorPos = true;
                        _lastBotSetCursorAt = now;
                        Input.SetCursorPos(absPos);
                        if (GetCursorPos(out var actualPt))
                        {
                            _lastBotSetCursorPos = new Vector2(actualPt.X, actualPt.Y);
                            _lastBotSetCursorAt = DateTime.Now;
                        }
                        movedPhysical = true;
                        movedToAbs = absPos;
                    }
                }
                if (blockedByYield) return false;

                var hwnd = ResolveHwnd();
                if (hwnd != IntPtr.Zero)
                {
                    var (cx, cy) = AbsToClient(hwnd, absPos);
                    _virtualClientX = cx;
                    _virtualClientY = cy;
                    PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: false), MakeLParam(cx, cy));
                }

                await Task.Delay(14, ct);
                if (!GameIsForeground || !IsRealForeground || ct.IsCancellationRequested) return false;
                if (preClickGuard != null && preClickGuard()) return false;

                int clampedHold = Math.Clamp(holdMs, 16, 26);
                if (rightClick)
                {
                    MarkInputEvent("RightDown", context);
                    Input.RightDown();
                    btnDown = true;
                    await Task.Delay(clampedHold, ct);
                    Input.RightUp();
                    btnDown = false;
                    LogRawInput("RightUp", context);
                }
                else
                {
                    MarkInputEvent("LeftDown", context);
                    Input.LeftDown();
                    btnDown = true;
                    await Task.Delay(clampedHold, ct);
                    Input.LeftUp();
                    btnDown = false;
                    LogRawInput("LeftUp", context);
                }
                return true;
            }
            catch (OperationCanceledException) { return false; }
            finally
            {
                if (btnDown)
                {
                    try
                    {
                        if (rightClick) Input.RightUp();
                        else Input.LeftUp();
                    }
                    catch { }
                }
                if (movedPhysical && hasSaved && GameIsForeground && IsRealForeground)
                {
                    lock (_userMouseLock)
                    {
                        if (DateTime.Now >= _userMouseYieldUntil && GetCursorPos(out var curPt))
                        {
                            var curPos = new Vector2(curPt.X, curPt.Y);
                            if (Vector2.Distance(curPos, movedToAbs) <= 28f)
                            {
                                var restorePos = new Vector2(savedPt.X, savedPt.Y);
                                _prevBotSetCursorPos = _lastBotSetCursorPos;
                                _hasPrevBotSetCursorPos = true;
                                _prevBotSetCursorAt = DateTime.Now;
                                _lastBotSetCursorPos = restorePos;
                                _hasBotSetCursorPos = true;
                                _lastBotSetCursorAt = DateTime.Now;
                                Input.SetCursorPos(restorePos);
                                if (GetCursorPos(out var restoredPt))
                                {
                                    _lastBotSetCursorPos = new Vector2(restoredPt.X, restoredPt.Y);
                                    _lastBotSetCursorAt = DateTime.Now;
                                }
                            }
                        }
                    }
                }
            }
        }

        private static async Task DoClick(Vector2 absPos, bool rightClick, int settleMs, int holdMs,
            Func<Vector2?>? positionCorrection = null, bool strictCorrection = false)
        {
            var ct = InputToken;
            bool leftDown = false;
            bool rightDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                if (NoPhysicalMouseNavigation && !BackgroundMode && IsRealForeground)
                {
                    var correctedFast = positionCorrection?.Invoke();
                    if (strictCorrection && positionCorrection != null)
                    {
                        if (!correctedFast.HasValue || Vector2.Distance(correctedFast.Value, absPos) > 16f)
                            return;
                    }
                    var finalFastPos = correctedFast ?? absPos;
                    await ExecuteInstantRestoreOsClickAsync(finalFastPos, rightClick, holdMs, ct,
                        rightClick ? "DoRightClick-instant" : "DoClick-instant");
                    return;
                }

                await MoveCursorTo(absPos, ct);
                await Task.Delay(settleMs, ct);
                if (ct.IsCancellationRequested) return;

                // Final position correction — snap cursor to where the target is NOW,
                // not where it was when the click was initiated. During the interpolation +
                // settle (~100-150ms), the player character continues sliding from momentum,
                // shifting all screen-space label/entity positions. The correction callback
                // provides fresh coordinates (e.g., re-reading a ground label's ClientRect).
                // The cursor is already very close — this is just a small snap correction.
                var corrected = positionCorrection?.Invoke();
                if (strictCorrection && positionCorrection != null)
                {
                    // Strict mode (used ONLY for tiny Harvest quick-use currency icons):
                    // abort instead of clicking stale coords and accidentally activating the tree!
                    if (!corrected.HasValue || Vector2.Distance(corrected.Value, absPos) > 16f)
                        return;
                }
                var finalPos = corrected ?? absPos;
                if (corrected.HasValue)
                    SetVirtualCursor(corrected.Value);

                // Re-verify right before pressing mouse button in case InventoryPanel opened during settle!
                if (BlockIfProtectedEquipment(finalPos, rightClick ? "DoRightClick" : "DoClick"))
                    return;

                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                if (rightClick)
                {
                    SendRightDown();
                    rightDown = true;
                    await Task.Delay(holdMs, ct);
                    SendRightUp();
                    rightDown = false;
                }
                else
                {
                    SendLeftDown();
                    leftDown = true;
                    await Task.Delay(holdMs, ct);
                    SendLeftUp();
                    leftDown = false;
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (rightDown)
                    try { SendRightUp(); } catch { }
                if (leftDown)
                    try { SendLeftUp(); } catch { }
                Interlocked.Decrement(ref _cursorLockDepth);
            }
        }

        /// <summary>Ctrl+left-click (stash transfers). Suspends continuous movement.</summary>
        public static bool CtrlClick(Vector2 absPos)
        {
            if (TryCaptureReplay("CtrlClick", absPos)) return true;
            if (!CanAct) { LogAction("CtrlClick", absPos, null, false); return false; }
            if (!ClampToWindow(ref absPos)) { LogAction("CtrlClick", absPos, null, false); return false; }
            if (BlockIfProtectedEquipment(absPos, "CtrlClick")) return false;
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
            var ct = InputToken;
            bool ctrlDown = false;
            bool leftDown = false;
            Interlocked.Increment(ref _cursorLockDepth);
            try
            {
                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                SendKeyDown(Keys.ControlKey, "ctrl");
                ctrlDown = true;
                await Task.Delay(NoPhysicalMouseNavigation && !BackgroundMode && IsRealForeground ? 22 : holdMs, ct);
                if (NoPhysicalMouseNavigation && !BackgroundMode && IsRealForeground)
                {
                    if (((GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) == 0) &&
                        ((GetAsyncKeyState((int)Keys.LControlKey) & 0x8000) == 0))
                    {
                        SendKeyDown(Keys.ControlKey, "ctrl-reassert");
                        await Task.Delay(18, ct);
                        if (ct.IsCancellationRequested) return;
                    }
                    await ExecuteInstantRestoreOsClickAsync(absPos, rightClick: false, holdMs, ct, "ctrl-click-instant");
                    await Task.Delay(16, ct);
                    SendKeyUp(Keys.ControlKey, "ctrl");
                    ctrlDown = false;
                    return;
                }
                await MoveCursorTo(absPos, ct);
                await Task.Delay(settleMs, ct);
                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                // ExileInput2 Gesture.StraightIn guard: verify Ctrl is actually held by OS before clicking
                // so PoE never receives a bare click inside Stash or Faustus Currency Exchange!
                if (((GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) == 0) &&
                    ((GetAsyncKeyState((int)Keys.LControlKey) & 0x8000) == 0))
                {
                    SendKeyDown(Keys.ControlKey, "ctrl-reassert");
                    await Task.Delay(22, ct);
                    if (ct.IsCancellationRequested) return;
                }
                SendLeftDown("ctrl-click");
                leftDown = true;
                await Task.Delay(holdMs, ct);
                SendLeftUp("ctrl-click");
                leftDown = false;
                await Task.Delay(holdMs, ct);
                await SendDelay(ct);
                SendKeyUp(Keys.ControlKey, "ctrl");
                ctrlDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                    try { SendLeftUp("ctrl-click-cancel"); } catch { }
                if (ctrlDown)
                    try { SendKeyUp(Keys.ControlKey, "ctrl-cancel"); } catch { }
                Interlocked.Decrement(ref _cursorLockDepth);
            }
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
            var ct = InputToken;
            bool leftDown = false;
            try
            {
                await MoveCursorTo(absPos, ct);
                await Task.Delay(settleMs, ct);
                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                SendLeftDown("modifier-click");
                leftDown = true;
                await Task.Delay(holdMs, ct);
                SendLeftUp("modifier-click");
                leftDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                    try { SendLeftUp("modifier-click-cancel"); } catch { }
            }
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
        public static bool CtrlClickBatch(IReadOnlyList<Vector2> positions, Action<int>? onComplete = null, bool instantRestoreCursor = false)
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
            var totalMs = instantRestoreCursor
                ? positions.Count * 75 + 250
                : positions.Count * (GetEffectiveMoveMaxMs() + (int)SettleMeanMs + (int)HoldMeanMs + ActionCooldownMs) + 200;
            NextActionAt = DateTime.Now.AddMilliseconds(totalMs);

            _ = DoCtrlClickBatch(positions, onComplete, instantRestoreCursor);
            LogAction("CtrlClickBatch", null, null, true);
            return true;
        }

        private static async Task DoCtrlClickBatch(IReadOnlyList<Vector2> positions, Action<int>? onComplete, bool instantRestoreCursor)
        {
            var ct = InputToken;
            int clicked = 0;
            bool ctrlDown = false;
            bool leftDown = false;
            bool hasSavedCursor = false;
            bool movedPhysicalCursor = false;
            POINT savedPt = default;
            Vector2 lastMovedAbs = Vector2.Zero;
            try
            {
                // Press Ctrl (OS + PostMessage so PoE Stash UI always sees Ctrl held)
                await SendDelay(ct);
                if (!GameIsForeground || ct.IsCancellationRequested) return;

                if (instantRestoreCursor && !BackgroundMode && IsRealForeground)
                    hasSavedCursor = GetCursorPos(out savedPt);

                DispatchKeyDown(Keys.ControlKey);
                var ctrlHwnd = ResolveHwnd();
                if (ctrlHwnd != IntPtr.Zero)
                    PostMessage(ctrlHwnd, WM_KEYDOWN, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: false));
                ctrlDown = true;
                MarkInputEvent("KeyDown", "Ctrl batch-start");
                await Task.Delay(instantRestoreCursor ? 25 : RandHold(), ct);

                for (int i = 0; i < positions.Count; i++)
                {
                    if (!GameIsForeground || ct.IsCancellationRequested) break;
                    var pos = positions[i];
                    if (!ClampToWindow(ref pos)) continue;
                    if (BlockIfProtectedEquipment(pos, "CtrlClickBatch")) continue;

                    // Re-assert OS Ctrl if Windows dropped it mid-batch
                    if (!BackgroundMode && IsRealForeground &&
                        (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) == 0 &&
                        (GetAsyncKeyState((int)Keys.LControlKey) & 0x8000) == 0)
                    {
                        DispatchKeyDown(Keys.ControlKey);
                        await Task.Delay(15, ct);
                    }

                    if (instantRestoreCursor && !BackgroundMode && IsRealForeground)
                    {
                        lock (_userMouseLock)
                        {
                            _lastBotSetCursorPos = pos;
                            _hasBotSetCursorPos = true;
                            _lastBotSetCursorAt = DateTime.Now;
                            Input.SetCursorPos(pos);
                            if (GetCursorPos(out var actualPt))
                            {
                                _lastBotSetCursorPos = new Vector2(actualPt.X, actualPt.Y);
                                _lastBotSetCursorAt = DateTime.Now;
                            }
                            movedPhysicalCursor = true;
                            lastMovedAbs = pos;
                        }
                        var hwnd = ResolveHwnd();
                        if (hwnd != IntPtr.Zero)
                        {
                            var (cx, cy) = AbsToClient(hwnd, pos);
                            _virtualClientX = cx;
                            _virtualClientY = cy;
                            PostMessage(hwnd, WM_MOUSEMOVE, GetMouseWParam(includeButtons: true), MakeLParam(cx, cy));
                        }
                        await Task.Delay(14, ct);
                        if (!GameIsForeground || !IsRealForeground || ct.IsCancellationRequested) break;

                        DispatchLeftDown();
                        leftDown = true;
                        MarkInputEvent("LeftDown", $"fast-batch {i + 1}/{positions.Count}");
                        await Task.Delay(16, ct);
                        DispatchLeftUp();
                        leftDown = false;
                        MarkInputEvent("LeftUp", $"fast-batch {i + 1}/{positions.Count}");
                        clicked++;

                        if (i < positions.Count - 1)
                            await Task.Delay(32 + _rng.Next(8, 22), ct);
                        continue;
                    }

                    // Move cursor
                    await MoveCursorTo(pos, ct);
                    if (!GameIsForeground || ct.IsCancellationRequested) break;
                    await Task.Delay(RandSettle(), ct);
                    if (!GameIsForeground || ct.IsCancellationRequested) break;

                    // Click
                    await SendDelay(ct);
                    if (!GameIsForeground || ct.IsCancellationRequested) break;
                    DispatchLeftDown();
                    leftDown = true;
                    MarkInputEvent("LeftDown", $"batch-click {i + 1}/{positions.Count}");
                    await Task.Delay(RandHold(), ct);
                    DispatchLeftUp();
                    leftDown = false;
                    MarkInputEvent("LeftUp", $"batch-click {i + 1}/{positions.Count}");

                    clicked++;

                    // Inter-item delay: random + action cooldown
                    if (i < positions.Count - 1)
                        await Task.Delay(ActionCooldownMs + _rng.Next(20, 80), ct);
                }

                // Release Ctrl
                await Task.Delay(instantRestoreCursor ? 15 : RandHold(), ct);
                DispatchKeyUp(Keys.ControlKey);
                if (ctrlHwnd != IntPtr.Zero)
                    PostMessage(ctrlHwnd, WM_KEYUP, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: true));
                ctrlDown = false;
                MarkInputEvent("KeyUp", "Ctrl batch-end");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogRawInput("BatchError", ex.Message);
            }
            finally
            {
                if (leftDown)
                    try { DispatchLeftUp(); } catch { }
                if (ctrlDown)
                {
                    try { DispatchKeyUp(Keys.ControlKey); } catch { }
                    try
                    {
                        var h = ResolveHwnd();
                        if (h != IntPtr.Zero)
                            PostMessage(h, WM_KEYUP, (IntPtr)(int)Keys.ControlKey, MakeKeyLParam(Keys.ControlKey, isUp: true));
                    }
                    catch { }
                }
                if (movedPhysicalCursor && hasSavedCursor)
                {
                    try
                    {
                        var restorePos = new Vector2(savedPt.X, savedPt.Y);
                        lock (_userMouseLock)
                        {
                            _prevBotSetCursorPos = lastMovedAbs;
                            _hasPrevBotSetCursorPos = true;
                            _lastBotSetCursorPos = restorePos;
                            _hasBotSetCursorPos = true;
                            _lastBotSetCursorAt = DateTime.Now;
                            Input.SetCursorPos(restorePos);
                            if (GetCursorPos(out var actualRestored))
                            {
                                _lastBotSetCursorPos = new Vector2(actualRestored.X, actualRestored.Y);
                                _lastBotSetCursorAt = DateTime.Now;
                            }
                        }
                    }
                    catch { }
                }
                ReleaseStuckOsModifiers();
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
            var ct = InputToken;
            bool leftDown = false;
            try
            {
                await MoveCursorTo(fromAbsPos, ct);
                await Task.Delay(settleMs, ct);
                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                SendLeftDown("pick-from");
                leftDown = true;
                await Task.Delay(holdMs, ct);
                SendLeftUp("pick-from");
                leftDown = false;

                await Task.Delay(120, ct);

                await MoveCursorTo(toAbsPos, ct);
                await Task.Delay(settleMs, ct);
                await SendDelay(ct);
                if (ct.IsCancellationRequested) return;
                SendLeftDown("place-to");
                leftDown = true;
                await Task.Delay(holdMs, ct);
                SendLeftUp("place-to");
                leftDown = false;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (leftDown)
                    try { SendLeftUp("pick-place-cancel"); } catch { }
            }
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
            var ct = InputToken;
            bool pressed = false;
            try
            {
                await MoveCursorTo(fromAbsPos, ct);
                await Task.Delay(settleMs, ct);
                await SendDelay(ct);
                if (!GameIsForeground || CheckUserMouseActivity() || ct.IsCancellationRequested) return;

                SendLeftDown("drag-start");
                pressed = true;
                await Task.Delay(55, ct);
                await MoveCursorTo(toAbsPos, ct);
                await Task.Delay(55, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogRawInput("DragError", ex.Message);
            }
            finally
            {
                if (pressed)
                    try { SendLeftUp("drag-end"); } catch { }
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

            var totalMs = moves.Count * (2 * (GetEffectiveMoveMaxMs() + (int)SettleMeanMs + (int)HoldMeanMs) + 250 + ActionCooldownMs) + 300;
            NextActionAt = DateTime.Now.AddMilliseconds(totalMs);

            _ = DoPickAndPlaceBatch(moves, onComplete);
            LogAction("PickAndPlaceBatch", null, null, true);
            return true;
        }

        private static async Task DoPickAndPlaceBatch(IReadOnlyList<(Vector2 From, Vector2 To)> moves, Action<int>? onComplete)
        {
            var ct = InputToken;
            int moved = 0;
            bool leftDown = false;
            try
            {
                for (int i = 0; i < moves.Count; i++)
                {
                    if (!GameIsForeground || ct.IsCancellationRequested) break;
                    var from = moves[i].From;
                    var to = moves[i].To;
                    if (!ClampToWindow(ref from) || !ClampToWindow(ref to))
                        continue;
                    if (BlockIfProtectedEquipment(from, "PickAndPlaceFrom") ||
                        BlockIfProtectedEquipment(to, "PickAndPlaceTo"))
                        continue;

                    await MoveCursorTo(from, ct);
                    await Task.Delay(RandSettle(), ct);
                    await SendDelay(ct);
                    if (!GameIsForeground || ct.IsCancellationRequested) break;
                    DispatchLeftDown();
                    leftDown = true;
                    MarkInputEvent("LeftDown", $"pick {i + 1}/{moves.Count}");
                    await Task.Delay(RandHold(), ct);
                    DispatchLeftUp();
                    leftDown = false;
                    MarkInputEvent("LeftUp", $"pick {i + 1}/{moves.Count}");

                    await Task.Delay(110, ct);

                    await MoveCursorTo(to, ct);
                    await Task.Delay(RandSettle(), ct);
                    await SendDelay(ct);
                    if (!GameIsForeground || ct.IsCancellationRequested) break;
                    DispatchLeftDown();
                    leftDown = true;
                    MarkInputEvent("LeftDown", $"place {i + 1}/{moves.Count}");
                    await Task.Delay(RandHold(), ct);
                    DispatchLeftUp();
                    leftDown = false;
                    MarkInputEvent("LeftUp", $"place {i + 1}/{moves.Count}");

                    moved++;

                    if (i < moves.Count - 1)
                        await Task.Delay(ActionCooldownMs + _rng.Next(20, 70), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogRawInput("PickPlaceBatchError", ex.Message);
            }
            finally
            {
                if (leftDown)
                    try { DispatchLeftUp(); } catch { }
                IsBatchRunning = false;
                NextActionAt = DateTime.Now.AddMilliseconds(ActionCooldownMs);
                onComplete?.Invoke(moved);
            }
        }

        // ── Public helpers for scripted batch operations ──
        // Used by StashSystem and similar systems that run their own async sequences
        // and need direct access to cursor movement and input event marking.

        /// <summary>Move cursor with interpolation (public wrapper for batch operations).</summary>
        public static Task MoveCursorToPublic(Vector2 target, CancellationToken ct = default) => MoveCursorTo(target, ct);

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
            return ComputeMoveDurationMs(dist);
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
