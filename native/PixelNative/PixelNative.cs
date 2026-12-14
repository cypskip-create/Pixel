// PixelNative - bounded Windows UI Automation helper for Pixel.
//
// Build with scripts/build-native.ps1. The helper has been compiled and its
// protocol smoke-tested on Windows; validate target applications before relying
// on their individual accessibility implementations.
//
// Protocol: one JSON request per line on stdin, one JSON response per line on
// stdout.   {"id":1,"cmd":"ping","args":{}}  ->  {"id":1,"ok":true,"result":{...}}
//
// Safety: actions are limited to exact, unique controls in a revalidated selected
// window. Supported operations use Invoke, Value, SelectionItem, Toggle, Scroll,
// or ExpandCollapse UIA patterns with read-back verification. Password controls,
// raw input events, coordinates, arbitrary scripts, and generic pattern dispatch
// are not supported.
// Rectangles are physical screen pixels; Pixel converts them to Electron DIP.
//
// Targets .NET Framework 4.x so it can be compiled by the csc.exe that ships with
// Windows, with no SDK install.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;

internal static class Program
{
    private const string Version = "1.1.0";

    // Bounds on a search so a huge browser tree cannot hang the helper.
    private const int MaxNodes = 4000;
    private const int BudgetMs = 1500;
    private const int DefaultResults = 8;
    private const int MaxResults = 80;
    private const uint PrintWindowFullContent = 2;
    private const int MaxCaptureDimension = 8192;
    private const long MaxCapturePixels = 24000000;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetMessage(out NativeMessage message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMessage message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref NativeMessage message);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsDelegate callback, IntPtr state);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const int SwRestore = 9;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventHWheel = 0x1000;
    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const int VkEscape = 0x1B;
    private const int HumanOverrideThresholdPx = 28;
    private static readonly object SkydiveInputLock = new object();
    private static bool LastEscapeDown = false;
    private static long LastEscapePressMs = 0;
    private static bool DoubleEscapeTriggered = false;
    private static readonly Stopwatch InputClock = Stopwatch.StartNew();

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint EventObjectNameChange = 0x800C;
    private const int ObjectIdWindow = 0;
    private const int ChildIdSelf = 0;
    private const uint WineventOutOfContext = 0;
    private const int TargetLimit = 512;
    private const int MaxExternalWindows = 50;
    private const int FallbackPollMs = 250;
    private const int PushToTalkSafetyTimeoutMs = 20000;
    private const int PushToTalkPollMs = 20;
    private static readonly object WindowLock = new object();
    private static readonly HashSet<int> PixelProcessIds = new HashSet<int>();
    private static readonly Dictionary<IntPtr, WindowRecord> TargetsByHandle = new Dictionary<IntPtr, WindowRecord>();
    private static readonly Dictionary<string, WindowRecord> TargetsById = new Dictionary<string, WindowRecord>(StringComparer.Ordinal);
    private static readonly Queue<string> TargetOrder = new Queue<string>();
    private static readonly ManualResetEvent ObserverReady = new ManualResetEvent(false);
    private static readonly WinEventDelegate WinEventCallback = OnWinEvent;
    private static readonly EnumWindowsDelegate EnumWindowsCallback = OnEnumWindow;
    private static WindowRecord LastExternalWindow;
    private static string TrackingMode = "starting";

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Window;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public NativePoint Point;
    }

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint eventThread, uint eventTime);
    private delegate bool EnumWindowsDelegate(IntPtr window, IntPtr state);

    private sealed class WindowRecord
    {
        public string Id;
        public IntPtr Handle;
        public int ProcessId;
        public long ProcessStartTicks;
        public string ProcessName;
        public string Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public bool IsMinimized;
        public long ObservedAt;
    }

    private static int Main(string[] commandLineArgs)
    {
        // This short-lived mode observes only the configured chord while Pixel's
        // registered PTT shortcut is active. It never records or forwards key events.
        if (commandLineArgs != null && commandLineArgs.Length == 1 && String.Equals(commandLineArgs[0], "--watch-ptt-release", StringComparison.Ordinal))
            return 3;
        if (commandLineArgs != null && commandLineArgs.Length == 2 && String.Equals(commandLineArgs[0], "--watch-ptt-release", StringComparison.Ordinal))
            return WatchPushToTalkRelease(commandLineArgs[1]);

        // PER_MONITOR_AWARE_V2 = -4. Must run before any UI Automation call so
        // that bounding rectangles come back in physical pixels.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (Exception) { }
        string hostPids = Environment.GetEnvironmentVariable("PIXEL_HOST_PIDS") ?? Environment.GetEnvironmentVariable("PIXEL_HOST_PID") ?? "";
        foreach (string hostPidText in hostPids.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int hostPid;
            if (int.TryParse(hostPidText.Trim(), out hostPid) && hostPid > 0) PixelProcessIds.Add(hostPid);
        }
        StartForegroundObserver();

        var utf8 = new UTF8Encoding(false);
        var input = new StreamReader(Console.OpenStandardInput(), utf8);
        var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        string line;
        while ((line = input.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            int id = 0;
            try
            {
                var request = json.Deserialize<Dictionary<string, object>>(line);
                id = Convert.ToInt32(request["id"]);
                object commandValue;
                if (!request.TryGetValue("cmd", out commandValue)) request.TryGetValue("command", out commandValue);
                var command = Convert.ToString(commandValue);
                var args = request.ContainsKey("args") ? request["args"] as Dictionary<string, object> : null;
                object result = Handle(command, args);
                output.WriteLine(json.Serialize(new Dictionary<string, object> { { "id", id }, { "ok", true }, { "result", result } }));
            }
            catch (Exception ex)
            {
                output.WriteLine(json.Serialize(new Dictionary<string, object> { { "id", id }, { "ok", false }, { "error", ex.Message } }));
            }
        }
        return 0;
    }

    private static int WatchPushToTalkRelease(string accelerator)
    {
        List<int> keys;
        if (!TryParsePushToTalkKeys(accelerator, out keys))
        {
            Console.Out.WriteLine("unavailable");
            return 3;
        }
        var timer = Stopwatch.StartNew();
        if (!PushToTalkChordDown(keys))
        {
            Console.Out.WriteLine("released");
            return 0;
        }

        while (timer.ElapsedMilliseconds < PushToTalkSafetyTimeoutMs)
        {
            if (!PushToTalkChordDown(keys))
            {
                Console.Out.WriteLine("released");
                return 0;
            }
            Thread.Sleep(PushToTalkPollMs);
        }

        Console.Out.WriteLine("timeout");
        return 2;
    }

    private static bool PushToTalkChordDown(List<int> keys)
    {
        // Only the configured chord's key states are sampled. No unrelated key
        // state or sequence is read or retained.
        for (int index = 0; index < keys.Count; index++)
            if (!IsKeyDown(keys[index])) return false;
        return keys.Count > 1;
    }

    private static bool TryParsePushToTalkKeys(string accelerator, out List<int> keys)
    {
        keys = new List<int>();
        bool hasModifier = false;
        bool hasPrimary = false;
        if (String.IsNullOrWhiteSpace(accelerator)) return false;
        string[] parts = accelerator.Split('+');
        if (parts.Length < 2 || parts.Length > 4) return false;
        for (int index = 0; index < parts.Length; index++)
        {
            string part = parts[index].Trim();
            if (part.Length == 0) return false;
            int key;
            bool modifier;
            if (!TryVirtualKey(part, out key, out modifier)) return false;
            if (modifier && index == parts.Length - 1) return false;
            if (!modifier && hasPrimary) return false;
            hasModifier = hasModifier || modifier;
            hasPrimary = hasPrimary || !modifier;
            if (keys.Contains(key)) return false;
            keys.Add(key);
        }
        return hasModifier && hasPrimary;
    }

    private static bool TryVirtualKey(string keyName, out int virtualKey, out bool modifier)
    {
        string key = keyName.ToLowerInvariant();
        modifier = true;
        if (key == "control" || key == "ctrl" || key == "commandorcontrol") { virtualKey = 0x11; return true; }
        else if (key == "shift") { virtualKey = 0x10; return true; }
        else if (key == "alt") { virtualKey = 0x12; return true; }
        else if (key == "super" || key == "meta" || key == "command" || key == "win" || key == "windows") { virtualKey = 0x5B; return true; }
        else
        {
            modifier = false;
            if (key.Length == 1 && ((key[0] >= 'a' && key[0] <= 'z') || (key[0] >= '0' && key[0] <= '9')))
            {
                virtualKey = Char.ToUpperInvariant(key[0]);
                return true;
            }
            if (key.Length >= 2 && key[0] == 'f')
            {
                int functionNumber;
                if (Int32.TryParse(key.Substring(1), out functionNumber) && functionNumber >= 1 && functionNumber <= 24)
                {
                    virtualKey = 0x70 + functionNumber - 1;
                    return true;
                }
            }
            switch (key)
            {
                case "space": virtualKey = 0x20; return true;
                case "enter":
                case "return": virtualKey = 0x0D; return true;
                case "escape":
                case "esc": virtualKey = 0x1B; return true;
                case "tab": virtualKey = 0x09; return true;
                case "backspace": virtualKey = 0x08; return true;
                case "delete": virtualKey = 0x2E; return true;
                case "insert": virtualKey = 0x2D; return true;
                case "home": virtualKey = 0x24; return true;
                case "end": virtualKey = 0x23; return true;
                case "pageup": virtualKey = 0x21; return true;
                case "pagedown": virtualKey = 0x22; return true;
                case "up": virtualKey = 0x26; return true;
                case "down": virtualKey = 0x28; return true;
                case "left": virtualKey = 0x25; return true;
                case "right": virtualKey = 0x27; return true;
            }
        }
        virtualKey = 0;
        return false;
    }

    private static bool IsKeyDown(int virtualKey)
    {
        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    private static object Handle(string command, Dictionary<string, object> args)
    {
        switch (command)
        {
            case "ping":
                return new Dictionary<string, object> { { "version", Version }, { "trackingMode", TrackingMode } };
            case "system_power_status":
                return SystemPowerStatusSnapshot();
            case "foreground_window":
                return ForegroundWindow();
            case "last_external_foreground_window":
                return LastExternalForegroundWindow();
            case "list_external_windows":
                return ListExternalWindows();
            case "resolve_window_target":
                return ResolveWindowTarget(args);
            case "capture_window":
                return CaptureWindow(args);
            case "find_elements":
                return FindElements(args);
            case "verify_element_state":
                return VerifyElementState(args);
            case "invoke_element":
                return InvokeElement(args);
            case "set_element_value":
                return SetElementValue(args);
            case "control_element":
                return ControlElement(args);
            case "focus_window":
                return FocusWindow(args);
            case "mouse_action":
                return MouseAction(args);
            case "send_keys":
                return SendKeysAction(args);
            case "capture_screen_fast":
                return CaptureScreenFast(args);
            case "get_cursor_pos":
                return GetCursorPosSnapshot(args);
            case "desktop_mouse":
                return DesktopMouseAction(args);
            case "desktop_type":
                return DesktopTypeAction(args);
            case "desktop_key":
                return DesktopKeyAction(args);
            case "desktop_batch":
                return DesktopBatchAction(args);
            default:
                throw new InvalidOperationException("Unknown command: " + command);
        }
    }

    private static object SystemPowerStatusSnapshot()
    {
        SystemPowerStatus status;
        if (!GetSystemPowerStatus(out status)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        object present = status.BatteryFlag == 255
            ? null
            : (object)((status.BatteryFlag & 128) == 0);
        object percent = status.BatteryLifePercent == 255 ? null : (object)status.BatteryLifePercent;
        object charging = status.BatteryFlag == 255 ? null : (object)((status.BatteryFlag & 8) != 0);
        return new Dictionary<string, object> {
            { "present", present },
            { "percent", Object.Equals(present, false) ? null : percent },
            { "charging", Object.Equals(present, false) ? null : charging }
        };
    }

    private static void StartForegroundObserver()
    {
        var thread = new Thread(ForegroundObserverThread) { IsBackground = true, Name = "Pixel foreground observer" };
        thread.Start();
        // Do not expose a started helper until either the WinEvent hook or its
        // bounded polling fallback is ready and has sampled the current window.
        if (!ObserverReady.WaitOne(3000))
        {
            TrackingMode = "polling-fallback";
            ObserveForeground(GetForegroundWindow());
        }
    }

    private static void ForegroundObserverThread()
    {
        var hooks = new List<IntPtr>();
        try
        {
            uint[] events = new uint[] {
                EventSystemForeground, EventSystemMinimizeStart, EventSystemMinimizeEnd,
                EventObjectDestroy, EventObjectLocationChange, EventObjectNameChange
            };
            foreach (uint eventId in events)
            {
                IntPtr hook = SetWinEventHook(eventId, eventId, IntPtr.Zero, WinEventCallback, 0, 0, WineventOutOfContext);
                if (hook == IntPtr.Zero && eventId == EventSystemForeground)
                    throw new InvalidOperationException("Windows rejected the foreground event hook.");
                if (hook != IntPtr.Zero) hooks.Add(hook);
            }

            TrackingMode = "win-event";
            ObserveForeground(GetForegroundWindow());
            ObserverReady.Set();
            NativeMessage message;
            while (true)
            {
                int messageResult = GetMessage(out message, IntPtr.Zero, 0, 0);
                if (messageResult == 0) throw new InvalidOperationException("The foreground event message loop stopped.");
                if (messageResult < 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception)
        {
            foreach (IntPtr hook in hooks) { try { UnhookWinEvent(hook); } catch (Exception) { } }
            hooks.Clear();
            TrackingMode = "polling-fallback";
            ObserveForeground(GetForegroundWindow());
            ObserverReady.Set();
        }

        // Carefully bounded fallback for desktops where WinEvent hooks cannot
        // be installed. This polls only window metadata, never the screen.
        while (true)
        {
            try { ObserveForeground(GetForegroundWindow()); } catch (Exception) { }
            Thread.Sleep(FallbackPollMs);
        }
    }

    private static void OnWinEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint eventThread, uint eventTime)
    {
        if (window == IntPtr.Zero) return;
        if (eventType == EventSystemForeground)
        {
            ObserveForeground(window);
            return;
        }
        if ((eventType == EventObjectDestroy || eventType == EventObjectLocationChange || eventType == EventObjectNameChange) &&
            (objectId != ObjectIdWindow || childId != ChildIdSelf)) return;
        lock (WindowLock)
        {
            if (LastExternalWindow != null && LastExternalWindow.Handle == window && eventType != EventObjectDestroy)
            {
                // Title and bounds are refreshed from Win32 when requested; the
                // event timestamp still records that the known target changed.
                LastExternalWindow.ObservedAt = NowUnixMilliseconds();
            }
        }
    }

    private static void ObserveForeground(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        WindowRecord record = GetOrUpdateWindow(window);
        if (record == null || IsPixelProcess(record.ProcessId)) return;
        lock (WindowLock) LastExternalWindow = record;
    }

    private static object LastExternalForegroundWindow()
    {
        WindowRecord previous;
        lock (WindowLock) previous = CloneRecord(LastExternalWindow);
        if (previous == null)
            return new Dictionary<string, object> {
                { "status", "unavailable" },
                { "reason", "No trustworthy external foreground window has been observed since tracking started." }
            };

        WindowRecord refreshed = RefreshTarget(previous);
        if (refreshed == null)
            return new Dictionary<string, object> {
                { "status", "stale" },
                { "window", PublicWindow(previous) },
                { "reason", "The last observed external window has closed, its process identity changed, or Windows no longer provides a trustworthy process identity. Re-observe before targeting it." }
            };
        return new Dictionary<string, object> { { "status", "available" }, { "window", PublicWindow(refreshed) } };
    }

    private static object ListExternalWindows()
    {
        var found = new List<WindowRecord>();
        EnumerationBuffer = found;
        try { EnumWindows(EnumWindowsCallback, IntPtr.Zero); }
        finally { EnumerationBuffer = null; }
        var result = new List<object>();
        foreach (WindowRecord record in found)
        {
            if (record == null || IsPixelProcess(record.ProcessId)) continue;
            result.Add(PublicWindow(record));
            if (result.Count >= MaxExternalWindows) break;
        }
        return new Dictionary<string, object> { { "windows", result }, { "truncated", found.Count > result.Count } };
    }

    private static List<WindowRecord> EnumerationBuffer;

    private static bool OnEnumWindow(IntPtr window, IntPtr state)
    {
        if (EnumerationBuffer == null || !IsWindowVisible(window)) return true;
        WindowRecord record = GetOrUpdateWindow(window);
        if (record != null && record.ProcessStartTicks > 0 && !IsPixelProcess(record.ProcessId)) EnumerationBuffer.Add(record);
        return true;
    }

    private static object ResolveWindowTarget(Dictionary<string, object> args)
    {
        WindowRecord target = ResolveRecord(args);
        if (GetForegroundWindow() != target.Handle)
            throw new InvalidOperationException("The selected target window is not foreground. Pixel will not switch applications; focus it and re-observe before acting.");
        return new Dictionary<string, object> {
            { "handle", target.Handle.ToInt64().ToString("X") },
            { "processStartTicks", target.ProcessStartTicks.ToString() },
            { "window", PublicWindow(target) }
        };
    }

    // Captures only the exact, freshly revalidated HWND selected through the
    // in-memory foreground observer. There is deliberately no fallback to a
    // desktopCapturer source or another window if PrintWindow is unsupported.
    private static object CaptureWindow(Dictionary<string, object> args)
    {
        WindowRecord selected = ResolveRecord(args);
        bool requireForeground = args != null && args.ContainsKey("requireForeground") && Convert.ToBoolean(args["requireForeground"]);
        if (requireForeground && GetForegroundWindow() != selected.Handle)
            throw new InvalidOperationException("The foreground window changed after observation. Nothing was captured; re-observe the active application.");
        if (selected.IsMinimized || !IsWindowVisible(selected.Handle))
            throw new InvalidOperationException("The selected target window is minimized or hidden. Restore it and re-observe before capture.");
        if (selected.Width < 2 || selected.Height < 2 || selected.Width > MaxCaptureDimension ||
            selected.Height > MaxCaptureDimension || (long)selected.Width * selected.Height > MaxCapturePixels)
            throw new InvalidOperationException("The selected target window has unavailable or unsupported capture dimensions.");

        int width = selected.Width;
        int height = selected.Height;
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            IntPtr hdc = graphics.GetHdc();
            bool captured;
            try { captured = PrintWindow(selected.Handle, hdc, PrintWindowFullContent); }
            finally { graphics.ReleaseHdc(hdc); }
            if (!captured)
                throw new InvalidOperationException("Windows did not provide pixels for the selected application. The window was not substituted.");

            // A successful API return is not enough if the HWND was recycled,
            // renamed or moved during capture.
            WindowRecord current = RefreshTarget(selected);
            if (current == null || current.ProcessId != selected.ProcessId ||
                current.ProcessStartTicks != selected.ProcessStartTicks ||
                !String.Equals(current.Title, selected.Title, StringComparison.Ordinal) ||
                current.X != selected.X || current.Y != selected.Y ||
                current.Width != selected.Width || current.Height != selected.Height)
                throw new InvalidOperationException("The selected application changed during capture. Re-observe before trying again.");
            if (requireForeground && GetForegroundWindow() != selected.Handle)
                throw new InvalidOperationException("The foreground window changed during capture. The image was discarded.");

            using (var output = new MemoryStream())
            {
                bitmap.Save(output, ImageFormat.Png);
                byte[] bytes = output.ToArray();
                if (bytes.Length > 16 * 1024 * 1024)
                    throw new InvalidOperationException("The selected window image exceeded Pixel's safe in-memory capture limit.");
                return new Dictionary<string, object> {
                    { "window", PublicWindow(current) },
                    { "width", width }, { "height", height },
                    { "format", "image/png" }, { "base64", Convert.ToBase64String(bytes) }
                };
            }
        }
    }

    private static WindowRecord ResolveRecord(Dictionary<string, object> args)
    {
        string id = args != null && args.ContainsKey("targetWindowId") ? Convert.ToString(args["targetWindowId"]) : "";
        string title = args != null && args.ContainsKey("expectedWindowTitle") ? Convert.ToString(args["expectedWindowTitle"]) : "";
        string processName = args != null && args.ContainsKey("expectedProcessName") ? Convert.ToString(args["expectedProcessName"]) : "";
        int pid = args != null && args.ContainsKey("expectedProcessId") ? Convert.ToInt32(args["expectedProcessId"]) : 0;
        if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(title) || String.IsNullOrWhiteSpace(processName) || pid <= 0)
            throw new ArgumentException("A selected window ID, exact title, process name and process ID are required.");
        WindowRecord stored;
        lock (WindowLock)
        {
            if (!TargetsById.TryGetValue(id, out stored))
                throw new InvalidOperationException("The selected window observation has expired. Re-observe and select a current window.");
            stored = CloneRecord(stored);
        }
        if (stored.ProcessStartTicks <= 0)
            throw new InvalidOperationException("Windows did not provide a trustworthy process start identity for this target. No action was taken.");
        WindowRecord refreshed = RefreshTarget(stored);
        if (refreshed == null || refreshed.ProcessId != pid ||
            !String.Equals(refreshed.ProcessName, processName, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(refreshed.Title, title, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected window or process changed after observation. No action was taken; re-observe the target.");
        return refreshed;
    }

    private static int ProcessIdOf(IntPtr window)
    {
        uint pid;
        GetWindowThreadProcessId(window, out pid);
        return (int)pid;
    }

    private static WindowRecord RefreshTarget(WindowRecord expected)
    {
        if (expected == null || expected.ProcessStartTicks <= 0 || !IsWindow(expected.Handle)) return null;
        WindowRecord current = CaptureWindow(expected.Handle);
        if (current == null || current.ProcessId != expected.ProcessId || current.ProcessStartTicks != expected.ProcessStartTicks)
            return null;
        lock (WindowLock)
        {
            WindowRecord registered;
            if (!TargetsById.TryGetValue(expected.Id, out registered) || registered.Handle != expected.Handle)
                return null;
            current.Id = expected.Id;
            StoreRecord(current);
            if (LastExternalWindow != null && LastExternalWindow.Id == current.Id)
                LastExternalWindow = current;
            return CloneRecord(current);
        }
    }

    private static WindowRecord GetOrUpdateWindow(IntPtr window)
    {
        WindowRecord current = CaptureWindow(window);
        if (current == null) return null;
        lock (WindowLock)
        {
            WindowRecord prior;
            if (TargetsByHandle.TryGetValue(window, out prior) && prior.ProcessId == current.ProcessId && prior.ProcessStartTicks == current.ProcessStartTicks)
                current.Id = prior.Id;
            else
                current.Id = Guid.NewGuid().ToString("N");
            StoreRecord(current);
            return CloneRecord(current);
        }
    }

    private static void StoreRecord(WindowRecord record)
    {
        WindowRecord previous;
        if (TargetsByHandle.TryGetValue(record.Handle, out previous) && previous.Id != record.Id)
            TargetsById.Remove(previous.Id);
        if (!TargetsById.ContainsKey(record.Id)) TargetOrder.Enqueue(record.Id);
        TargetsByHandle[record.Handle] = record;
        TargetsById[record.Id] = record;
        while (TargetOrder.Count > TargetLimit)
        {
            string expired = TargetOrder.Dequeue();
            WindowRecord removed;
            if (TargetsById.TryGetValue(expired, out removed))
            {
                TargetsById.Remove(expired);
                WindowRecord byHandle;
                if (TargetsByHandle.TryGetValue(removed.Handle, out byHandle) && byHandle.Id == expired)
                    TargetsByHandle.Remove(removed.Handle);
            }
        }
    }

    private static WindowRecord CaptureWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindow(window)) return null;
        uint nativePid;
        GetWindowThreadProcessId(window, out nativePid);
        if (nativePid == 0) return null;
        string processName;
        long startTicks;
        try
        {
            using (Process process = Process.GetProcessById((int)nativePid))
            {
                processName = process.ProcessName;
                try { startTicks = process.StartTime.ToUniversalTime().Ticks; }
                catch (Exception) { startTicks = 0; }
            }
        }
        catch (Exception) { return null; }
        var title = new StringBuilder(2048);
        GetWindowText(window, title, title.Capacity);
        NativeRect rect;
        int x = 0, y = 0, width = 0, height = 0;
        if (GetWindowRect(window, out rect))
        {
            x = rect.Left; y = rect.Top;
            width = Math.Max(0, rect.Right - rect.Left);
            height = Math.Max(0, rect.Bottom - rect.Top);
        }
        return new WindowRecord {
            Handle = window,
            ProcessId = (int)nativePid,
            ProcessStartTicks = startTicks,
            ProcessName = processName,
            Title = title.ToString(),
            X = x, Y = y, Width = width, Height = height,
            IsMinimized = IsIconic(window),
            ObservedAt = NowUnixMilliseconds()
        };
    }

    private static bool IsPixelProcess(int pid)
    {
        lock (WindowLock) return PixelProcessIds.Contains(pid);
    }

    private static long NowUnixMilliseconds()
    {
        return (DateTime.UtcNow.Ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
    }

    private static WindowRecord CloneRecord(WindowRecord source)
    {
        if (source == null) return null;
        return new WindowRecord {
            Id = source.Id, Handle = source.Handle, ProcessId = source.ProcessId,
            ProcessStartTicks = source.ProcessStartTicks, ProcessName = source.ProcessName,
            Title = source.Title, X = source.X, Y = source.Y, Width = source.Width,
            Height = source.Height, IsMinimized = source.IsMinimized, ObservedAt = source.ObservedAt
        };
    }

    private static object PublicWindow(WindowRecord record)
    {
        return new Dictionary<string, object> {
            { "windowId", record.Id }, { "title", record.Title }, { "processName", record.ProcessName },
            { "pid", record.ProcessId }, { "observedAt", record.ObservedAt },
            { "rect", new Dictionary<string, object> {
                { "x", record.X }, { "y", record.Y }, { "width", record.Width }, { "height", record.Height }
            } }, { "isMinimized", record.IsMinimized }
        };
    }

    private static object ForegroundWindow()
    {
        IntPtr handle = GetForegroundWindow();
        if (handle == IntPtr.Zero) return null;
        return DescribeWindow(AutomationElement.FromHandle(handle), handle);
    }

    private static Dictionary<string, object> DescribeWindow(AutomationElement window, IntPtr handle)
    {
        WindowRecord record = GetOrUpdateWindow(handle);
        if (record == null) throw new InvalidOperationException("The observed window or process is no longer available.");
        return (Dictionary<string, object>)PublicWindow(record);
    }

    private static Dictionary<string, object> RectOf(System.Windows.Rect r)
    {
        if (r.IsEmpty || double.IsInfinity(r.X) || double.IsInfinity(r.Width))
            return new Dictionary<string, object> { { "x", 0 }, { "y", 0 }, { "width", 0 }, { "height", 0 } };
        return new Dictionary<string, object>
        {
            { "x", (int)Math.Round(r.X) }, { "y", (int)Math.Round(r.Y) },
            { "width", (int)Math.Round(r.Width) }, { "height", (int)Math.Round(r.Height) }
        };
    }

    private static object FindElements(Dictionary<string, object> args)
    {
        string text = args != null && args.ContainsKey("text") ? (Convert.ToString(args["text"]) ?? "").Trim() : "";
        bool enumerateAll = text.Length == 0;
        string needle = text.ToLowerInvariant();

        int max = enumerateAll ? 60 : DefaultResults;
        if (args != null && args.ContainsKey("maxResults")) max = Math.Max(1, Math.Min(MaxResults, Convert.ToInt32(args["maxResults"])));

        HashSet<string> roles = null;
        var roleList = args.ContainsKey("roles") ? args["roles"] as ArrayList : null;
        if (roleList != null && roleList.Count > 0)
        {
            roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object r in roleList) roles.Add(Convert.ToString(r));
        }

        WindowRecord selected = args != null && args.ContainsKey("targetWindowId")
            ? ResolveRecord(args)
            : GetOrUpdateWindow(GetForegroundWindow());
        IntPtr handle = selected == null ? IntPtr.Zero : selected.Handle;
        if (handle == IntPtr.Zero) throw new InvalidOperationException("The selected window is no longer available.");
        if (selected.IsMinimized)
            throw new InvalidOperationException("The selected target window is minimized. Restore it and re-observe before searching controls.");
        AutomationElement root = AutomationElement.FromHandle(handle);

        var hits = new List<KeyValuePair<int, Dictionary<string, object>>>();
        var stack = new Stack<AutomationElement>();
        stack.Push(root);
        var clock = Stopwatch.StartNew();
        int visited = 0;
        bool truncated = false;
        TreeWalker walker = TreeWalker.ControlViewWalker;

        while (stack.Count > 0)
        {
            if (visited >= MaxNodes || clock.ElapsedMilliseconds > BudgetMs) { truncated = true; break; }
            AutomationElement element = stack.Pop();
            visited++;

            string name;
            string automationId;
            string role;
            int score;
            bool offscreen;
            bool enabled;
            System.Windows.Rect bounds;
            try
            {
                var info = element.Current;
                name = info.Name ?? "";
                automationId = info.AutomationId ?? "";
                role = RoleName(info.ControlType);
                offscreen = info.IsOffscreen;
                enabled = info.IsEnabled;
                bounds = info.BoundingRectangle;
                score = enumerateAll
                    ? InteractiveRoleScore(role, name, enabled)
                    : Score(name.ToLowerInvariant(), automationId.ToLowerInvariant(), needle);
            }
            catch (Exception) { continue; } // the element vanished or rejected a property read
            if (score >= 0 && !offscreen)
            {
                if ((roles == null || roles.Contains(role)) && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
                {
                    hits.Add(new KeyValuePair<int, Dictionary<string, object>>(score, new Dictionary<string, object>
                    {
                        { "name", name }, { "role", role }, { "automationId", automationId },
                        { "rect", RectOf(bounds) }, { "enabled", enabled }
                    }));
                }
            }

            try
            {
                for (AutomationElement child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
                    stack.Push(child);
            }
            catch (Exception) { /* subtree went away; keep what we have */ }
        }

        WindowRecord rechecked = RefreshTarget(selected);
        if (rechecked == null)
            throw new InvalidOperationException("The selected window closed or changed process during UI Automation search; re-observe before continuing.");
        if (rechecked.IsMinimized)
            throw new InvalidOperationException("The selected window was minimized during UI Automation search; restore it and re-observe.");

        hits.Sort((a, b) => a.Key.CompareTo(b.Key));
        var elements = new List<object>();
        for (int i = 0; i < hits.Count && i < max; i++) elements.Add(hits[i].Value);

        return new Dictionary<string, object>
        {
            { "window", DescribeWindow(root, handle) },
            { "elements", elements },
            { "truncated", truncated }
        };
    }

    private static object InvokeElement(Dictionary<string, object> args)
    {
        string selector = args != null && args.ContainsKey("selector") ? (Convert.ToString(args["selector"]) ?? "").Trim() : "";
        if (selector.Length == 0 || selector.Length > 300) throw new ArgumentException("A selector of 1 to 300 characters is required.");
        string expectedWindowTitle = args != null && args.ContainsKey("expectedWindowTitle") ? (Convert.ToString(args["expectedWindowTitle"]) ?? "") : "";
        if (expectedWindowTitle.Length == 0 || expectedWindowTitle.Length > 500)
            throw new ArgumentException("The exact title of the approved target window is required.");
        WindowRecord selected = ResolveRecord(args);
        if (selected.IsMinimized)
            throw new InvalidOperationException("The selected target window is minimized. Restore it and re-observe before acting.");
        string role = args != null && args.ContainsKey("role") ? (Convert.ToString(args["role"]) ?? "").Trim() : "";

        IntPtr handle = selected.Handle;
        if (handle == IntPtr.Zero) throw new InvalidOperationException("The selected window is no longer available.");
        AutomationElement root = AutomationElement.FromHandle(handle);
        string actualWindowTitle;
        try { actualWindowTitle = root.Current.Name ?? ""; }
        catch (Exception) { throw new InvalidOperationException("Could not read the selected window title; no action was taken."); }
        if (!string.Equals(expectedWindowTitle, actualWindowTitle, StringComparison.Ordinal) || selected.ProcessId != ProcessIdOf(handle))
            throw new InvalidOperationException("The selected window or process changed after approval; no action was taken.");
        var expectedResult = args != null && args.ContainsKey("expectedResult") ? args["expectedResult"] as Dictionary<string, object> : null;
        string expectedSelector = expectedResult != null && expectedResult.ContainsKey("selector") ? (Convert.ToString(expectedResult["selector"]) ?? "").Trim() : "";
        string expectedState = expectedResult != null && expectedResult.ContainsKey("state") ? (Convert.ToString(expectedResult["state"]) ?? "") : "";
        string expectedRole = expectedResult != null && expectedResult.ContainsKey("role") ? (Convert.ToString(expectedResult["role"]) ?? "").Trim() : "";
        if (expectedSelector.Length == 0 || expectedSelector.Length > 300 || (expectedState != "present" && expectedState != "absent"))
            throw new ArgumentException("An exact, observable expected UI state is required.");
        int baselineCount = FindExactElements(root, expectedSelector, expectedRole).Count;
        if ((expectedState == "present" && baselineCount != 0) || (expectedState == "absent" && baselineCount == 0))
            throw new InvalidOperationException("The expected postcondition was already true before the action; no action was taken.");
        AutomationElement match = null;
        AutomationElement.AutomationElementInformation matchInfo = default(AutomationElement.AutomationElementInformation);
        var stack = new Stack<AutomationElement>();
        stack.Push(root);
        var clock = Stopwatch.StartNew();
        int visited = 0;
        TreeWalker walker = TreeWalker.ControlViewWalker;

        while (stack.Count > 0)
        {
            if (visited >= MaxNodes || clock.ElapsedMilliseconds > BudgetMs)
                throw new InvalidOperationException("Could not prove the selector is unique within the UI Automation safety limits; no action was taken.");
            AutomationElement element = stack.Pop();
            visited++;
            AutomationElement.AutomationElementInformation info;
            string name;
            string automationId;
            string elementRole;
            try
            {
                info = element.Current;
                name = info.Name ?? "";
                automationId = info.AutomationId ?? "";
                elementRole = RoleName(info.ControlType);
            }
            catch (Exception) { throw new InvalidOperationException("A UI Automation element could not be inspected safely; no action was taken."); }
            bool exact = string.Equals(name, selector, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(automationId, selector, StringComparison.OrdinalIgnoreCase);
            if (exact && (role.Length == 0 || string.Equals(elementRole, role, StringComparison.OrdinalIgnoreCase)))
            {
                if (match != null)
                    throw new InvalidOperationException("The selector matches more than one control. Search by a more specific accessible name or AutomationId; no action was taken.");
                match = element;
                matchInfo = info;
            }

            try
            {
                for (AutomationElement child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
                    stack.Push(child);
            }
            catch (Exception) { throw new InvalidOperationException("A UI Automation subtree could not be inspected safely; no action was taken."); }
        }

        if (match == null) throw new InvalidOperationException("No control in the selected window exactly matches the selector.");
        try { matchInfo = match.Current; }
        catch (Exception) { throw new InvalidOperationException("The matching control changed before it could be invoked; no action was taken."); }
        if (!matchInfo.IsEnabled || matchInfo.IsOffscreen) throw new InvalidOperationException("The matching control is disabled or offscreen; no action was taken.");

        object pattern;
        if (!match.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
            throw new InvalidOperationException("The matching control does not expose the safe InvokePattern; no action was taken.");

        WindowRecord revalidated = ResolveRecord(args);
        if (revalidated.Handle != handle)
            throw new InvalidOperationException("The approved target window changed before invocation; no action was taken.");
        if (revalidated.IsMinimized || !IsWindowVisible(revalidated.Handle))
            throw new InvalidOperationException("The approved target window is minimized or hidden; restore it and re-observe. No action was taken.");
        try
        {
            actualWindowTitle = AutomationElement.FromHandle(handle).Current.Name ?? "";
        }
        catch (Exception)
        {
            throw new InvalidOperationException("Could not recheck the approved target window before invocation; no action was taken.");
        }
        if (!string.Equals(expectedWindowTitle, actualWindowTitle, StringComparison.Ordinal) || revalidated.ProcessId != ProcessIdOf(handle))
            throw new InvalidOperationException("The approved target window or process changed before invocation; no action was taken.");

        // Re-resolve the exact control after the window identity check. Some
        // providers invalidate pattern proxies while their accessibility tree
        // is refreshed, so invoking a proxy captured during the initial search
        // can fail even when the same control is still present.
        root = AutomationElement.FromHandle(handle);
        match = FindUniqueActionElement(root, selector, role);
        matchInfo = ReadActionElement(match, "invocation target revalidation");
        if (!matchInfo.IsEnabled || matchInfo.IsOffscreen)
            throw new InvalidOperationException("The matching control became disabled or offscreen; no action was taken.");
        if (!match.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
            throw new InvalidOperationException("The control no longer exposes the safe InvokePattern; no action was taken.");

        try { ((InvokePattern)pattern).Invoke(); }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "InvokePattern was rejected by the target UI Automation provider. The action may have partly completed; re-observe before retrying. Provider error: " + ex.Message);
        }
        return new Dictionary<string, object>
        {
            { "window", DescribeWindow(root, handle) },
            { "element", new Dictionary<string, object>
                {
                    { "name", matchInfo.Name ?? "" },
                    { "role", RoleName(matchInfo.ControlType) },
                    { "automationId", matchInfo.AutomationId ?? "" },
                    { "rect", RectOf(matchInfo.BoundingRectangle) },
                    { "enabled", matchInfo.IsEnabled }
                }
            },
            { "invoked", true }
        };
    }

    private static object VerifyElementState(Dictionary<string, object> args)
    {
        string selector = args != null && args.ContainsKey("selector") ? (Convert.ToString(args["selector"]) ?? "").Trim() : "";
        if (selector.Length == 0 || selector.Length > 300) throw new ArgumentException("A selector of 1 to 300 characters is required.");
        string expectedWindowTitle = args != null && args.ContainsKey("expectedWindowTitle") ? (Convert.ToString(args["expectedWindowTitle"]) ?? "") : "";
        if (expectedWindowTitle.Length == 0 || expectedWindowTitle.Length > 500)
            throw new ArgumentException("The exact selected window title is required.");
        WindowRecord selected = ResolveRecord(args);
        if (selected.IsMinimized)
            throw new InvalidOperationException("The selected target window is minimized. Restore it and re-observe before verifying its state.");
        string state = args != null && args.ContainsKey("state") ? (Convert.ToString(args["state"]) ?? "") : "";
        if (state != "present" && state != "absent") throw new ArgumentException("State must be 'present' or 'absent'.");
        string role = args != null && args.ContainsKey("role") ? (Convert.ToString(args["role"]) ?? "").Trim() : "";

        IntPtr handle = selected.Handle;
        if (handle == IntPtr.Zero) throw new InvalidOperationException("The selected window is no longer available.");
        AutomationElement root = AutomationElement.FromHandle(handle);
        string actualWindowTitle;
        try { actualWindowTitle = root.Current.Name ?? ""; }
        catch (Exception) { throw new InvalidOperationException("Could not read the selected window title; state was not verified."); }
        if (!string.Equals(expectedWindowTitle, actualWindowTitle, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected window changed; state was not verified.");

        List<AutomationElement.AutomationElementInformation> matches = FindExactElements(root, selector, role);

        WindowRecord revalidated = ResolveRecord(args);
        if (revalidated.Handle != handle)
            throw new InvalidOperationException("The selected window changed during verification.");
        if (revalidated.IsMinimized || !IsWindowVisible(revalidated.Handle))
            throw new InvalidOperationException("The selected window became minimized or hidden; state was not verified.");
        try { actualWindowTitle = AutomationElement.FromHandle(handle).Current.Name ?? ""; }
        catch (Exception) { throw new InvalidOperationException("Could not recheck the selected window; state was not verified."); }
        if (!string.Equals(expectedWindowTitle, actualWindowTitle, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected window changed during verification.");

        bool stateMatches = state == "present" ? matches.Count == 1 : matches.Count == 0;
        var result = new Dictionary<string, object>
        {
            { "window", DescribeWindow(root, handle) },
            { "matches", stateMatches },
            { "matchedCount", matches.Count }
        };
        if (matches.Count == 1)
        {
            var info = matches[0];
            result["element"] = new Dictionary<string, object>
            {
                { "name", info.Name ?? "" },
                { "role", RoleName(info.ControlType) },
                { "automationId", info.AutomationId ?? "" },
                { "rect", RectOf(info.BoundingRectangle) },
                { "enabled", info.IsEnabled }
            };
        }
        return result;
    }

    private static object SetElementValue(Dictionary<string, object> args)
    {
        string selector = ReadRequiredString(args, "selector", 300);
        string expectedTitle = ReadRequiredString(args, "expectedWindowTitle", 500);
        string value = args != null && args.ContainsKey("value") ? Convert.ToString(args["value"]) ?? "" : "";
        if (value.Length == 0 || value.Length > 2000)
            throw new ArgumentException("A value of 1 to 2000 characters is required.");
        string role = args != null && args.ContainsKey("role") ? (Convert.ToString(args["role"]) ?? "").Trim() : "";
        WindowRecord selected = ResolveRecord(args);
        EnsureActionWindow(selected, expectedTitle);
        IntPtr handle = selected.Handle;
        AutomationElement root = AutomationElement.FromHandle(handle);
        AutomationElement match = FindUniqueActionElement(root, selector, role);
        AutomationElement.AutomationElementInformation info = ReadActionElement(match, "value entry");
        if (!info.IsEnabled || info.IsOffscreen)
            throw new InvalidOperationException("The matching control is disabled or offscreen; no value was set.");
        if (info.IsPassword)
            throw new InvalidOperationException("Pixel will not enter or read back a password control.");

        object rawPattern;
        if (!match.TryGetCurrentPattern(ValuePattern.Pattern, out rawPattern))
            throw new InvalidOperationException("The control does not expose ValuePattern; no value was set.");
        ValuePattern pattern = (ValuePattern)rawPattern;
        if (pattern.Current.IsReadOnly)
            throw new InvalidOperationException("The control is read-only; no value was set.");

        // Re-resolve the opaque window and process identity immediately before
        // the state-changing UI Automation call. Do not activate the target.
        EnsureActionWindow(ResolveRecord(args), expectedTitle, handle);
        string existing = pattern.Current.Value ?? "";
        if (!String.Equals(existing, value, StringComparison.Ordinal)) pattern.SetValue(value);
        string observed = pattern.Current.Value ?? "";
        if (!String.Equals(observed, value, StringComparison.Ordinal))
            throw new InvalidOperationException("ValuePattern did not return the requested value; the result is not verified.");

        return new Dictionary<string, object>
        {
            { "window", DescribeWindow(root, handle) },
            { "element", DescribeActionElement(match) },
            { "valueLength", observed.Length },
            { "verified", true }
        };
    }

    private static object ControlElement(Dictionary<string, object> args)
    {
        string selector = ReadRequiredString(args, "selector", 300);
        string expectedTitle = ReadRequiredString(args, "expectedWindowTitle", 500);
        string action = args != null && args.ContainsKey("action") ? Convert.ToString(args["action"]) ?? "" : "";
        string role = args != null && args.ContainsKey("role") ? (Convert.ToString(args["role"]) ?? "").Trim() : "";
        WindowRecord selected = ResolveRecord(args);
        EnsureActionWindow(selected, expectedTitle);
        IntPtr handle = selected.Handle;
        AutomationElement root = AutomationElement.FromHandle(handle);
        AutomationElement match = FindUniqueActionElement(root, selector, role);
        AutomationElement.AutomationElementInformation info = ReadActionElement(match, action);
        if (!info.IsEnabled || info.IsOffscreen)
            throw new InvalidOperationException("The matching control is disabled or offscreen; no action was taken.");

        string observedState;
        bool resultProviderErrorRecovered = false;
        switch (action)
        {
            case "select":
            {
                object raw;
                if (!match.TryGetCurrentPattern(SelectionItemPattern.Pattern, out raw))
                    throw new InvalidOperationException("The control does not expose SelectionItemPattern; no action was taken.");
                SelectionItemPattern pattern = (SelectionItemPattern)raw;
                EnsureActionWindow(ResolveRecord(args), expectedTitle, handle);
                if (!pattern.Current.IsSelected) pattern.Select();
                if (!pattern.Current.IsSelected)
                    throw new InvalidOperationException("The selection was not confirmed by UI Automation.");
                observedState = "selected";
                break;
            }
            case "toggle":
            {
                string desired = args != null && args.ContainsKey("desiredToggleState") ? Convert.ToString(args["desiredToggleState"]) ?? "" : "";
                if (desired != "on" && desired != "off") throw new ArgumentException("Toggle requires desiredToggleState 'on' or 'off'.");
                object raw;
                if (!match.TryGetCurrentPattern(TogglePattern.Pattern, out raw))
                    throw new InvalidOperationException("The control does not expose TogglePattern; no action was taken.");
                TogglePattern pattern = (TogglePattern)raw;
                ToggleState desiredState = desired == "on" ? ToggleState.On : ToggleState.Off;
                EnsureActionWindow(ResolveRecord(args), expectedTitle, handle);
                // Some UIA providers hand out short-lived pattern proxies while
                // their tree is being refreshed. Resolve the exact control again
                // immediately before the mutation, then verify through a fresh
                // proxy after it. A stale proxy must never be treated as success.
                match = FindUniqueActionElement(AutomationElement.FromHandle(handle), selector, role);
                info = ReadActionElement(match, "toggle target revalidation");
                if (!info.IsEnabled || info.IsOffscreen)
                    throw new InvalidOperationException("The matching toggle became disabled or offscreen; no action was taken.");
                if (!match.TryGetCurrentPattern(TogglePattern.Pattern, out raw))
                    throw new InvalidOperationException("The control no longer exposes TogglePattern; no action was taken.");
                pattern = (TogglePattern)raw;
                ToggleState before;
                try { before = pattern.Current.ToggleState; }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("TogglePattern state could not be read before action; no change was attempted. Provider error: " + ex.Message);
                }
                bool providerErrorRecovered = false;
                if (before != desiredState)
                {
                    try { pattern.Toggle(); }
                    catch (Exception)
                    {
                        // A provider can throw after delivering the action. Do
                        // not retry or report failure until a fresh proxy has
                        // read the exact postcondition from the same target.
                        providerErrorRecovered = true;
                    }
                }
                ToggleState observed;
                try
                {
                    AutomationElement verificationTarget = FindUniqueActionElement(
                        AutomationElement.FromHandle(handle), selector, role);
                    object verificationPattern;
                    if (!verificationTarget.TryGetCurrentPattern(TogglePattern.Pattern, out verificationPattern))
                        throw new InvalidOperationException("The control no longer exposes TogglePattern.");
                    observed = ((TogglePattern)verificationPattern).Current.ToggleState;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("TogglePattern returned without a readable postcondition; the action outcome is unknown. Re-observe before retrying. Provider error: " + ex.Message);
                }
                if (observed != desiredState)
                {
                    if (providerErrorRecovered)
                        throw new InvalidOperationException("TogglePattern raised an error and a fresh read-back did not confirm the requested state; the action outcome is not verified.");
                    throw new InvalidOperationException("TogglePattern did not reach the requested state; the result is not verified.");
                }
                if (providerErrorRecovered) resultProviderErrorRecovered = true;
                observedState = observed == ToggleState.On ? "on" : "off";
                break;
            }
            case "scroll":
            {
                string axis = args != null && args.ContainsKey("scrollAxis") ? Convert.ToString(args["scrollAxis"]) ?? "" : "";
                string direction = args != null && args.ContainsKey("scrollDirection") ? Convert.ToString(args["scrollDirection"]) ?? "" : "";
                if ((axis != "vertical" && axis != "horizontal") || (direction != "increment" && direction != "decrement"))
                    throw new ArgumentException("Scroll requires a supported axis and direction.");
                object raw;
                if (!match.TryGetCurrentPattern(ScrollPattern.Pattern, out raw))
                    throw new InvalidOperationException("The control does not expose ScrollPattern; no action was taken.");
                ScrollPattern pattern = (ScrollPattern)raw;
                ScrollPattern.ScrollPatternInformation before = pattern.Current;
                bool canScroll = axis == "vertical" ? before.VerticallyScrollable : before.HorizontallyScrollable;
                if (!canScroll) throw new InvalidOperationException("The requested scroll axis is not scrollable.");
                double beforePercent = axis == "vertical" ? before.VerticalScrollPercent : before.HorizontalScrollPercent;
                if (beforePercent < 0) throw new InvalidOperationException("The UI Automation provider does not expose a verifiable scroll position.");
                ScrollAmount amount = direction == "increment" ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement;
                EnsureActionWindow(ResolveRecord(args), expectedTitle, handle);
                pattern.Scroll(axis == "horizontal" ? amount : ScrollAmount.NoAmount,
                    axis == "vertical" ? amount : ScrollAmount.NoAmount);
                double afterPercent = axis == "vertical" ? pattern.Current.VerticalScrollPercent : pattern.Current.HorizontalScrollPercent;
                bool moved = direction == "increment" ? afterPercent > beforePercent : afterPercent < beforePercent;
                if (!moved)
                    throw new InvalidOperationException("The requested small scroll did not change the UI Automation position; the result is not verified.");
                observedState = axis + " scroll percent " + beforePercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                    + " to " + afterPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            case "expand":
            case "collapse":
            {
                object raw;
                if (!match.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out raw))
                    throw new InvalidOperationException("The control does not expose ExpandCollapsePattern; no action was taken.");
                ExpandCollapsePattern pattern = (ExpandCollapsePattern)raw;
                ExpandCollapseState desiredState = action == "expand" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
                EnsureActionWindow(ResolveRecord(args), expectedTitle, handle);
                ExpandCollapseState before = pattern.Current.ExpandCollapseState;
                if (before == ExpandCollapseState.LeafNode)
                    throw new InvalidOperationException("The control cannot expand or collapse.");
                if (before != desiredState)
                {
                    if (action == "expand") pattern.Expand(); else pattern.Collapse();
                }
                ExpandCollapseState observed = pattern.Current.ExpandCollapseState;
                if (observed != desiredState)
                    throw new InvalidOperationException("ExpandCollapsePattern did not reach the requested state; the result is not verified.");
                observedState = observed == ExpandCollapseState.Expanded ? "expanded" : "collapsed";
                break;
            }
            default:
                throw new ArgumentException("Unsupported semantic UI Automation action.");
        }

        EnsureActionWindow(ResolveRecord(args), expectedTitle, handle);
        return new Dictionary<string, object>
        {
            { "window", DescribeWindow(AutomationElement.FromHandle(handle), handle) },
            { "element", DescribeActionElement(match) },
            { "action", action },
            { "observedState", observedState },
            { "verified", true },
            { "providerErrorRecovered", resultProviderErrorRecovered }
        };
    }

    private static string ReadRequiredString(Dictionary<string, object> args, string key, int maxLength)
    {
        string value = args != null && args.ContainsKey(key) ? Convert.ToString(args[key]) ?? "" : "";
        if (String.IsNullOrWhiteSpace(value) || value.Length > maxLength)
            throw new ArgumentException("A " + key + " of 1 to " + maxLength + " characters is required.");
        return value.Trim();
    }

    private static void EnsureActionWindow(WindowRecord target, string expectedTitle, IntPtr expectedHandle = default(IntPtr))
    {
        if (target == null || target.Handle == IntPtr.Zero || (expectedHandle != IntPtr.Zero && target.Handle != expectedHandle))
            throw new InvalidOperationException("The approved window identity changed; no UI Automation action was taken.");
        if (target.IsMinimized || !IsWindowVisible(target.Handle))
            throw new InvalidOperationException("The selected target window is minimized or hidden; no action was taken.");
        try
        {
            string actualTitle = AutomationElement.FromHandle(target.Handle).Current.Name ?? "";
            if (!String.Equals(expectedTitle, actualTitle, StringComparison.Ordinal) || target.ProcessId != ProcessIdOf(target.Handle))
                throw new InvalidOperationException("The selected window title or process changed; no action was taken.");
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception) { throw new InvalidOperationException("Could not revalidate the selected window before action; no action was taken."); }
    }

    private static AutomationElement FindUniqueActionElement(AutomationElement root, string selector, string role)
    {
        AutomationElement match = null;
        var stack = new Stack<AutomationElement>();
        stack.Push(root);
        var clock = Stopwatch.StartNew();
        int visited = 0;
        TreeWalker walker = TreeWalker.ControlViewWalker;
        while (stack.Count > 0)
        {
            if (visited >= MaxNodes || clock.ElapsedMilliseconds > BudgetMs)
                throw new InvalidOperationException("The UI Automation tree exceeded the action safety limit; no action was taken.");
            AutomationElement element = stack.Pop();
            visited++;
            AutomationElement.AutomationElementInformation info = ReadActionElement(element, "target selection");
            bool exact = String.Equals(info.Name ?? "", selector, StringComparison.OrdinalIgnoreCase)
                || String.Equals(info.AutomationId ?? "", selector, StringComparison.OrdinalIgnoreCase);
            if (exact && (role.Length == 0 || String.Equals(RoleName(info.ControlType), role, StringComparison.OrdinalIgnoreCase)))
            {
                if (match != null)
                    throw new InvalidOperationException("The selector matches more than one control; no action was taken.");
                match = element;
            }
            try
            {
                for (AutomationElement child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
                    stack.Push(child);
            }
            catch (Exception) { throw new InvalidOperationException("The selected UI Automation subtree could not be read safely; no action was taken."); }
        }
        if (match == null) throw new InvalidOperationException("No control in the selected window exactly matches the selector.");
        return match;
    }

    private static AutomationElement.AutomationElementInformation ReadActionElement(AutomationElement element, string operation)
    {
        try { return element.Current; }
        catch (Exception) { throw new InvalidOperationException("The control changed during " + operation + "; no action was taken."); }
    }

    private static Dictionary<string, object> DescribeActionElement(AutomationElement element)
    {
        AutomationElement.AutomationElementInformation info = ReadActionElement(element, "result verification");
        return new Dictionary<string, object>
        {
            { "name", info.Name ?? "" },
            { "role", RoleName(info.ControlType) },
            { "automationId", info.AutomationId ?? "" },
            { "rect", RectOf(info.BoundingRectangle) },
            { "enabled", info.IsEnabled }
        };
    }

    private static List<AutomationElement.AutomationElementInformation> FindExactElements(AutomationElement root, string selector, string role)
    {
        var matches = new List<AutomationElement.AutomationElementInformation>();
        var stack = new Stack<AutomationElement>();
        stack.Push(root);
        var clock = Stopwatch.StartNew();
        int visited = 0;
        TreeWalker walker = TreeWalker.ControlViewWalker;
        while (stack.Count > 0)
        {
            if (visited >= MaxNodes || clock.ElapsedMilliseconds > BudgetMs)
                throw new InvalidOperationException("The UI Automation tree exceeded the verification safety limit; state was not verified.");
            AutomationElement element = stack.Pop();
            visited++;
            AutomationElement.AutomationElementInformation info;
            try { info = element.Current; }
            catch (Exception) { throw new InvalidOperationException("A UI Automation element could not be read; state was not verified."); }

            bool exact = string.Equals(info.Name ?? "", selector, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(info.AutomationId ?? "", selector, StringComparison.OrdinalIgnoreCase);
            string elementRole = RoleName(info.ControlType);
            if (exact && !info.IsOffscreen && (role.Length == 0 || string.Equals(elementRole, role, StringComparison.OrdinalIgnoreCase)))
                matches.Add(info);

            try
            {
                for (AutomationElement child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
                    stack.Push(child);
            }
            catch (Exception) { throw new InvalidOperationException("A UI Automation subtree could not be read; state was not verified."); }
        }
        return matches;
    }

    // Lower is better; -1 means no match.
    private static int Score(string name, string automationId, string needle)
    {
        if (name == needle || automationId == needle) return 0;
        if (name.StartsWith(needle, StringComparison.Ordinal)) return 1;
        if (name.Contains(needle)) return 2;
        return -1;
    }

    private static int InteractiveRoleScore(string role, string name, bool enabled)
    {
        if (!enabled) return -1;
        switch (role)
        {
            case "Button":
            case "Edit":
            case "Hyperlink":
            case "MenuItem":
            case "TabItem":
                return string.IsNullOrWhiteSpace(name) ? 2 : 0;
            case "CheckBox":
            case "RadioButton":
            case "ComboBox":
            case "ListItem":
            case "TreeItem":
            case "Slider":
            case "Document":
                return string.IsNullOrWhiteSpace(name) ? 3 : 1;
            default:
                return string.IsNullOrWhiteSpace(name) ? -1 : 4;
        }
    }

    private static bool ForceFocusHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        if (IsIconic(handle)) ShowWindow(handle, SwRestore);
        if (SetForegroundWindow(handle) && GetForegroundWindow() == handle) return true;
        IntPtr fg = GetForegroundWindow();
        uint dummy;
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out dummy) : 0;
        uint myThread = GetCurrentThreadId();
        uint targetThread = GetWindowThreadProcessId(handle, out dummy);
        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != myThread) attachedFg = AttachThreadInput(myThread, fgThread, true);
            if (targetThread != 0 && targetThread != myThread) attachedTarget = AttachThreadInput(myThread, targetThread, true);
            BringWindowToTop(handle);
            SetForegroundWindow(handle);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(myThread, targetThread, false);
            if (attachedFg) AttachThreadInput(myThread, fgThread, false);
        }
        return GetForegroundWindow() == handle;
    }

    private static object FocusWindow(Dictionary<string, object> args)
    {
        WindowRecord target = ResolveRecord(args);
        bool focused = ForceFocusHandle(target.Handle);
        return new Dictionary<string, object> {
            { "window", PublicWindow(target) },
            { "focused", focused || GetForegroundWindow() == target.Handle }
        };
    }

    private static bool PollDoubleEscape(bool resetIfTriggered)
    {
        bool escDown = IsKeyDown(VkEscape);
        long nowMs = InputClock.ElapsedMilliseconds;
        lock (SkydiveInputLock)
        {
            if (escDown && !LastEscapeDown)
            {
                if (LastEscapePressMs > 0 && (nowMs - LastEscapePressMs) <= 480)
                {
                    DoubleEscapeTriggered = true;
                }
                LastEscapePressMs = nowMs;
            }
            LastEscapeDown = escDown;
            bool triggered = DoubleEscapeTriggered;
            if (resetIfTriggered && triggered)
            {
                DoubleEscapeTriggered = false;
                LastEscapePressMs = 0;
            }
            return triggered;
        }
    }

    private static object GetCursorPosSnapshot(Dictionary<string, object> args)
    {
        bool resetEsc = args != null && args.ContainsKey("resetEscape") && Convert.ToBoolean(args["resetEscape"]);
        NativePoint pt;
        GetCursorPos(out pt);
        bool dblEsc = PollDoubleEscape(resetEsc);
        return new Dictionary<string, object>
        {
            { "x", pt.X },
            { "y", pt.Y },
            { "doubleEscapeTriggered", dblEsc },
            { "escapeDown", IsKeyDown(VkEscape) },
            { "timestampMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
        };
    }

    private static ImageCodecInfo FindJpegEncoder()
    {
        foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
        {
            if (string.Equals(codec.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                return codec;
        }
        return null;
    }

    private static string ComputeFastBitmapHash(Bitmap bmp)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            int stepX = Math.Max(1, bmp.Width / 32);
            int stepY = Math.Max(1, bmp.Height / 18);
            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    Color c = bmp.GetPixel(x, y);
                    byte qR = (byte)(c.R >> 4);
                    byte qG = (byte)(c.G >> 4);
                    byte qB = (byte)(c.B >> 4);
                    hash ^= (ulong)((qR << 8) | (qG << 4) | qB);
                    hash *= 1099511628211UL;
                }
            }
            return hash.ToString("x16");
        }
    }

    private static object CaptureScreenFast(Dictionary<string, object> args)
    {
        int screenX = args != null && args.ContainsKey("x") ? Convert.ToInt32(args["x"]) : 0;
        int screenY = args != null && args.ContainsKey("y") ? Convert.ToInt32(args["y"]) : 0;
        int screenW = args != null && args.ContainsKey("width") ? Convert.ToInt32(args["width"]) : GetSystemMetrics(SmCxScreen);
        int screenH = args != null && args.ContainsKey("height") ? Convert.ToInt32(args["height"]) : GetSystemMetrics(SmCyScreen);
        if (screenW <= 0) screenW = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        if (screenH <= 0) screenH = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        int maxW = args != null && args.ContainsKey("maxWidth") ? Math.Max(320, Math.Min(2560, Convert.ToInt32(args["maxWidth"]))) : 1366;
        int maxH = args != null && args.ContainsKey("maxHeight") ? Math.Max(200, Math.Min(1440, Convert.ToInt32(args["maxHeight"]))) : 768;
        int quality = args != null && args.ContainsKey("quality") ? Math.Max(35, Math.Min(95, Convert.ToInt32(args["quality"]))) : 78;
        string format = args != null && args.ContainsKey("format") ? (Convert.ToString(args["format"]) ?? "jpeg").ToLowerInvariant() : "jpeg";

        double scale = Math.Min(1.0, Math.Min((double)maxW / screenW, (double)maxH / screenH));
        int outW = Math.Max(1, (int)Math.Round(screenW * scale));
        int outH = Math.Max(1, (int)Math.Round(screenH * scale));

        NativePoint cursor;
        GetCursorPos(out cursor);
        bool dblEsc = PollDoubleEscape(false);

        using (var raw = new Bitmap(screenW, screenH, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(raw))
            {
                g.CopyFromScreen(screenX, screenY, 0, 0, new Size(screenW, screenH), CopyPixelOperation.SourceCopy);
            }

            Bitmap targetBmp = raw;
            Bitmap scaled = null;
            try
            {
                if (outW != screenW || outH != screenH)
                {
                    scaled = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
                    using (var sg = Graphics.FromImage(scaled))
                    {
                        sg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                        sg.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
                        sg.DrawImage(raw, 0, 0, outW, outH);
                    }
                    targetBmp = scaled;
                }

                string frameHash = ComputeFastBitmapHash(targetBmp);
                using (var ms = new MemoryStream())
                {
                    string mime = "image/jpeg";
                    ImageCodecInfo jpegCodec = format == "png" ? null : FindJpegEncoder();
                    if (jpegCodec != null)
                    {
                        using (var ep = new EncoderParameters(1))
                        {
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                            targetBmp.Save(ms, jpegCodec, ep);
                        }
                    }
                    else
                    {
                        mime = "image/png";
                        targetBmp.Save(ms, ImageFormat.Png);
                    }

                    return new Dictionary<string, object>
                    {
                        { "base64", Convert.ToBase64String(ms.ToArray()) },
                        { "format", mime },
                        { "width", outW },
                        { "height", outH },
                        { "screenX", screenX },
                        { "screenY", screenY },
                        { "screenWidth", screenW },
                        { "screenHeight", screenH },
                        { "cursorX", cursor.X },
                        { "cursorY", cursor.Y },
                        { "frameHash", frameHash },
                        { "doubleEscapeTriggered", dblEsc },
                        { "capturedAtMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
                    };
                }
            }
            finally
            {
                if (scaled != null) scaled.Dispose();
            }
        }
    }

    private static void SendMouseFlags(uint flags, uint mouseData = 0)
    {
        INPUT[] inputs = new INPUT[1];
        inputs[0].type = InputMouse;
        inputs[0].U.mi.dwFlags = flags;
        inputs[0].U.mi.mouseData = mouseData;
        SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void SendKeyInput(ushort vk, ushort scan, uint flags)
    {
        INPUT[] inputs = new INPUT[1];
        inputs[0].type = InputKeyboard;
        inputs[0].U.ki.wVk = vk;
        inputs[0].U.ki.wScan = scan;
        inputs[0].U.ki.dwFlags = flags;
        SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
    }

    private static bool MoveCursorSmooth(int targetX, int targetY, string speedTier, bool detectHumanOverride, out NativePoint finalCursor)
    {
        GetCursorPos(out finalCursor);
        string tier = (speedTier ?? "normal").ToLowerInvariant();
        int steps = tier == "fastest" ? 1 : (tier == "careful" ? 16 : 7);
        int stepDelayMs = tier == "fastest" ? 0 : (tier == "careful" ? 11 : 7);

        if (steps <= 1)
        {
            SetCursorPos(targetX, targetY);
            GetCursorPos(out finalCursor);
            return false;
        }

        int startX = finalCursor.X;
        int startY = finalCursor.Y;
        int expectedX = startX;
        int expectedY = startY;

        for (int i = 1; i <= steps; i++)
        {
            if (PollDoubleEscape(false))
            {
                GetCursorPos(out finalCursor);
                return true;
            }
            if (detectHumanOverride && i > 1)
            {
                NativePoint actual;
                GetCursorPos(out actual);
                int dx = actual.X - expectedX;
                int dy = actual.Y - expectedY;
                if ((dx * dx + dy * dy) > (HumanOverrideThresholdPx * HumanOverrideThresholdPx))
                {
                    finalCursor = actual;
                    return true;
                }
            }
            double t = (double)i / steps;
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            expectedX = (int)Math.Round(startX + (targetX - startX) * eased);
            expectedY = (int)Math.Round(startY + (targetY - startY) * eased);
            SetCursorPos(expectedX, expectedY);
            if (stepDelayMs > 0) Thread.Sleep(stepDelayMs);
        }
        GetCursorPos(out finalCursor);
        return false;
    }

    private static object DesktopMouseAction(Dictionary<string, object> args)
    {
        string action = args != null && args.ContainsKey("action") ? (Convert.ToString(args["action"]) ?? "click").ToLowerInvariant() : "click";
        string speedTier = args != null && args.ContainsKey("speedTier") ? (Convert.ToString(args["speedTier"]) ?? "normal") : "normal";
        bool detectOverride = args == null || !args.ContainsKey("detectHumanOverride") || Convert.ToBoolean(args["detectHumanOverride"]);
        NativePoint cur;
        GetCursorPos(out cur);
        int x = args != null && args.ContainsKey("x") ? Convert.ToInt32(args["x"]) : cur.X;
        int y = args != null && args.ContainsKey("y") ? Convert.ToInt32(args["y"]) : cur.Y;
        int toX = args != null && args.ContainsKey("toX") ? Convert.ToInt32(args["toX"]) : x;
        int toY = args != null && args.ContainsKey("toY") ? Convert.ToInt32(args["toY"]) : y;
        int delta = args != null && args.ContainsKey("delta") ? Convert.ToInt32(args["delta"]) : -3;
        bool horizontal = args != null && args.ContainsKey("horizontal") && Convert.ToBoolean(args["horizontal"]);

        if (PollDoubleEscape(false))
        {
            return new Dictionary<string, object>
            {
                { "action", action }, { "x", cur.X }, { "y", cur.Y },
                { "executed", false }, { "doubleEscapeTriggered", true }, { "humanOverride", false }
            };
        }

        NativePoint afterMove;
        bool interrupted = MoveCursorSmooth(x, y, speedTier, detectOverride, out afterMove);
        if (interrupted)
        {
            bool dbl = PollDoubleEscape(false);
            return new Dictionary<string, object>
            {
                { "action", action }, { "x", afterMove.X }, { "y", afterMove.Y },
                { "executed", false }, { "humanOverride", !dbl }, { "doubleEscapeTriggered", dbl }
            };
        }

        switch (action)
        {
            case "move":
            case "hover":
                break;
            case "double_click":
                SendMouseFlags(MouseEventLeftDown);
                SendMouseFlags(MouseEventLeftUp);
                Thread.Sleep(speedTier == "fastest" ? 15 : 35);
                SendMouseFlags(MouseEventLeftDown);
                SendMouseFlags(MouseEventLeftUp);
                break;
            case "right_click":
                SendMouseFlags(MouseEventRightDown);
                SendMouseFlags(MouseEventRightUp);
                break;
            case "middle_click":
                SendMouseFlags(MouseEventMiddleDown);
                SendMouseFlags(MouseEventMiddleUp);
                break;
            case "drag":
                SendMouseFlags(MouseEventLeftDown);
                Thread.Sleep(speedTier == "fastest" ? 15 : 30);
                NativePoint dragEnd;
                MoveCursorSmooth(toX, toY, speedTier, detectOverride, out dragEnd);
                Thread.Sleep(speedTier == "fastest" ? 15 : 30);
                SendMouseFlags(MouseEventLeftUp);
                afterMove = dragEnd;
                break;
            case "scroll":
                unchecked
                {
                    uint wheelData = (uint)(delta * 120);
                    SendMouseFlags(horizontal ? MouseEventHWheel : MouseEventWheel, wheelData);
                }
                break;
            default:
                SendMouseFlags(MouseEventLeftDown);
                SendMouseFlags(MouseEventLeftUp);
                break;
        }

        return new Dictionary<string, object>
        {
            { "action", action },
            { "x", afterMove.X },
            { "y", afterMove.Y },
            { "executed", true },
            { "humanOverride", false },
            { "doubleEscapeTriggered", PollDoubleEscape(false) }
        };
    }

    private static object DesktopTypeAction(Dictionary<string, object> args)
    {
        string text = args != null && args.ContainsKey("text") ? (Convert.ToString(args["text"]) ?? "") : "";
        if (text.Length == 0)
            throw new ArgumentException("Non-empty 'text' is required for desktop_type.");
        if (text.Length > 4000)
            text = text.Substring(0, 4000);
        string speedTier = args != null && args.ContainsKey("speedTier") ? (Convert.ToString(args["speedTier"]) ?? "normal").ToLowerInvariant() : "normal";
        int charDelayMs = speedTier == "fastest" ? 0 : (speedTier == "careful" ? 14 : 4);
        bool pressEnter = args != null && args.ContainsKey("pressEnter") && Convert.ToBoolean(args["pressEnter"]);

        int typed = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (PollDoubleEscape(false))
            {
                return new Dictionary<string, object>
                {
                    { "typedChars", typed }, { "executed", false }, { "doubleEscapeTriggered", true }
                };
            }
            char ch = text[i];
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                SendKeyInput(0x0D, 0, 0);
                SendKeyInput(0x0D, 0, KeyEventKeyUp);
            }
            else if (ch == '\t')
            {
                SendKeyInput(0x09, 0, 0);
                SendKeyInput(0x09, 0, KeyEventKeyUp);
            }
            else
            {
                SendKeyInput(0, (ushort)ch, KeyEventUnicode);
                SendKeyInput(0, (ushort)ch, KeyEventUnicode | KeyEventKeyUp);
            }
            typed++;
            if (charDelayMs > 0) Thread.Sleep(charDelayMs);
        }

        if (pressEnter)
        {
            SendKeyInput(0x0D, 0, 0);
            SendKeyInput(0x0D, 0, KeyEventKeyUp);
        }

        return new Dictionary<string, object>
        {
            { "typedChars", typed },
            { "pressEnter", pressEnter },
            { "executed", true },
            { "doubleEscapeTriggered", PollDoubleEscape(false) }
        };
    }

    private static object DesktopKeyAction(Dictionary<string, object> args)
    {
        string combo = args != null && args.ContainsKey("key") ? (Convert.ToString(args["key"]) ?? "").Trim() : "";
        if (string.IsNullOrWhiteSpace(combo))
            throw new InvalidOperationException("A key or key combination (e.g. Enter, Ctrl+S, Alt+Tab) is required.");

        string[] parts = combo.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
        var modifiers = new List<ushort>();
        ushort primary = 0;
        foreach (string rawPart in parts)
        {
            string p = rawPart.Trim();
            int vk;
            bool isModifier;
            if (!TryVirtualKey(p, out vk, out isModifier))
                throw new InvalidOperationException("Unsupported key name: " + rawPart);
            if (isModifier) modifiers.Add((ushort)vk);
            else primary = (ushort)vk;
        }
        if (primary == 0 && modifiers.Count == 0)
            throw new InvalidOperationException("No valid keys resolved from: " + combo);

        foreach (ushort mod in modifiers) SendKeyInput(mod, 0, 0);
        if (primary != 0)
        {
            uint ext = IsExtendedVirtualKey(primary) ? KeyEventExtendedKey : 0;
            SendKeyInput(primary, 0, ext);
            SendKeyInput(primary, 0, ext | KeyEventKeyUp);
        }
        for (int i = modifiers.Count - 1; i >= 0; i--)
            SendKeyInput(modifiers[i], 0, KeyEventKeyUp);

        return new Dictionary<string, object>
        {
            { "key", combo },
            { "executed", true },
            { "doubleEscapeTriggered", PollDoubleEscape(false) }
        };
    }

    private static bool IsExtendedVirtualKey(ushort vk)
    {
        return vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 ||
               vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 ||
               vk == 0x2D || vk == 0x2E || vk == 0x5B || vk == 0x5C;
    }

    private static object DesktopBatchAction(Dictionary<string, object> args)
    {
        var rawSteps = args != null && args.ContainsKey("steps") ? args["steps"] as ArrayList : null;
        string defaultTier = args != null && args.ContainsKey("speedTier") ? (Convert.ToString(args["speedTier"]) ?? "normal") : "normal";
        bool detectOverride = args == null || !args.ContainsKey("detectHumanOverride") || Convert.ToBoolean(args["detectHumanOverride"]);
        if (rawSteps == null || rawSteps.Count == 0)
            return new Dictionary<string, object> { { "executedCount", 0 }, { "results", new List<object>() }, { "interrupted", false } };

        var results = new List<object>();
        int executedCount = 0;
        bool humanOverride = false;
        bool doubleEsc = false;

        int maxSteps = Math.Min(rawSteps.Count, 12);
        for (int i = 0; i < maxSteps; i++)
        {
            if (PollDoubleEscape(false))
            {
                doubleEsc = true;
                break;
            }
            var step = rawSteps[i] as Dictionary<string, object>;
            if (step == null) continue;
            string kind = step.ContainsKey("kind") ? (Convert.ToString(step["kind"]) ?? "").ToLowerInvariant() : "";
            if (!step.ContainsKey("speedTier")) step["speedTier"] = defaultTier;
            if (!step.ContainsKey("detectHumanOverride")) step["detectHumanOverride"] = detectOverride;

            if (kind == "wait")
            {
                int ms = step.ContainsKey("durationMs") ? Math.Max(10, Math.Min(3000, Convert.ToInt32(step["durationMs"]))) : 150;
                int waited = 0;
                while (waited < ms)
                {
                    if (PollDoubleEscape(false)) { doubleEsc = true; break; }
                    int chunk = Math.Min(30, ms - waited);
                    Thread.Sleep(chunk);
                    waited += chunk;
                }
                if (doubleEsc) break;
                results.Add(new Dictionary<string, object> { { "kind", "wait" }, { "durationMs", ms }, { "executed", true } });
                executedCount++;
            }
            else if (kind == "type")
            {
                var r = (Dictionary<string, object>)DesktopTypeAction(step);
                results.Add(r);
                if (Convert.ToBoolean(r["doubleEscapeTriggered"])) { doubleEsc = true; break; }
                executedCount++;
            }
            else if (kind == "key")
            {
                var r = (Dictionary<string, object>)DesktopKeyAction(step);
                results.Add(r);
                if (Convert.ToBoolean(r["doubleEscapeTriggered"])) { doubleEsc = true; break; }
                executedCount++;
            }
            else
            {
                if (!step.ContainsKey("action") && kind.Length > 0) step["action"] = kind;
                var r = (Dictionary<string, object>)DesktopMouseAction(step);
                results.Add(r);
                if (Convert.ToBoolean(r["humanOverride"])) { humanOverride = true; break; }
                if (Convert.ToBoolean(r["doubleEscapeTriggered"])) { doubleEsc = true; break; }
                executedCount++;
            }
        }

        NativePoint endPt;
        GetCursorPos(out endPt);
        return new Dictionary<string, object>
        {
            { "executedCount", executedCount },
            { "results", results },
            { "interrupted", humanOverride || doubleEsc },
            { "humanOverride", humanOverride },
            { "doubleEscapeTriggered", doubleEsc },
            { "cursorX", endPt.X },
            { "cursorY", endPt.Y }
        };
    }

    private static object MouseAction(Dictionary<string, object> args)
    {
        WindowRecord target = ResolveRecord(args);
        string action = args != null && args.ContainsKey("action") ? Convert.ToString(args["action"]) : "click";
        int x = args != null && args.ContainsKey("x") ? Convert.ToInt32(args["x"]) : target.X + (target.Width / 2);
        int y = args != null && args.ContainsKey("y") ? Convert.ToInt32(args["y"]) : target.Y + (target.Height / 2);
        int toX = args != null && args.ContainsKey("toX") ? Convert.ToInt32(args["toX"]) : x;
        int toY = args != null && args.ContainsKey("toY") ? Convert.ToInt32(args["toY"]) : y;

        // Clamp coordinates inside the verified target window bounds so input cannot escape the target window.
        x = Math.Max(target.X, Math.Min(target.X + Math.Max(1, target.Width - 1), x));
        y = Math.Max(target.Y, Math.Min(target.Y + Math.Max(1, target.Height - 1), y));
        toX = Math.Max(target.X, Math.Min(target.X + Math.Max(1, target.Width - 1), toX));
        toY = Math.Max(target.Y, Math.Min(target.Y + Math.Max(1, target.Height - 1), toY));

        if (IsIconic(target.Handle)) ShowWindow(target.Handle, SwRestore);
        SetForegroundWindow(target.Handle);
        Thread.Sleep(40);
        SetCursorPos(x, y);
        Thread.Sleep(20);

        switch ((action ?? "click").ToLowerInvariant())
        {
            case "double_click":
                mouse_event(MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(40);
                mouse_event(MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
                break;
            case "right_click":
                mouse_event(MouseEventRightDown, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MouseEventRightUp, 0, 0, 0, UIntPtr.Zero);
                break;
            case "middle_click":
                mouse_event(MouseEventMiddleDown, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MouseEventMiddleUp, 0, 0, 0, UIntPtr.Zero);
                break;
            case "drag":
                mouse_event(MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(35);
                SetCursorPos(toX, toY);
                Thread.Sleep(35);
                mouse_event(MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
                break;
            default:
                mouse_event(MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
                break;
        }

        return new Dictionary<string, object> {
            { "window", PublicWindow(target) },
            { "action", action },
            { "x", x },
            { "y", y },
            { "executed", true }
        };
    }

    private static object SendKeysAction(Dictionary<string, object> args)
    {
        WindowRecord target = ResolveRecord(args);
        string combo = args != null && args.ContainsKey("key") ? Convert.ToString(args["key"]) : "";
        if (string.IsNullOrWhiteSpace(combo))
            throw new InvalidOperationException("A key or key combination (e.g. Enter, Ctrl+S) is required.");

        if (IsIconic(target.Handle)) ShowWindow(target.Handle, SwRestore);
        SetForegroundWindow(target.Handle);
        Thread.Sleep(40);

        string[] parts = combo.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
        var modifiers = new List<byte>();
        byte primary = 0;

        foreach (string rawPart in parts)
        {
            string p = rawPart.Trim();
            int vk;
            bool isModifier;
            if (!TryVirtualKey(p, out vk, out isModifier))
                throw new InvalidOperationException("Unsupported key name: " + rawPart);
            if (isModifier) modifiers.Add((byte)vk);
            else primary = (byte)vk;
        }

        if (primary == 0 && modifiers.Count == 0)
            throw new InvalidOperationException("No valid keys resolved from: " + combo);

        foreach (byte mod in modifiers) keybd_event(mod, 0, 0, UIntPtr.Zero);
        if (primary != 0)
        {
            keybd_event(primary, 0, 0, UIntPtr.Zero);
            keybd_event(primary, 0, KeyEventKeyUp, UIntPtr.Zero);
        }
        for (int i = modifiers.Count - 1; i >= 0; i--)
            keybd_event(modifiers[i], 0, KeyEventKeyUp, UIntPtr.Zero);

        return new Dictionary<string, object> {
            { "window", PublicWindow(target) },
            { "key", combo },
            { "executed", true }
        };
    }

    private static string RoleName(ControlType type)
    {
        string programmatic = type.ProgrammaticName ?? "";
        const string prefix = "ControlType.";
        return programmatic.StartsWith(prefix, StringComparison.Ordinal) ? programmatic.Substring(prefix.Length) : programmatic;
    }
}
