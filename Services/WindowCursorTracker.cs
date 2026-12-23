using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BusbarCursorTrackingSample.Services;

public readonly record struct ScreenClick(int X, int Y, bool Right = false);

public enum RouteKey
{
    Undo,
    Pause,
    Finish,
    Continue,
    Clear,
    PickPlane,
    UseSelectedPlane,
    ReleasePlane,
    FlipThickness,
    FlipWidth,
    Escape,
    PickReferences,
    ClearReferences,
    TogglePlacing,
    AddReferences,
    ToggleSlots
}

public sealed record CursorFrame(
    bool SolidWorksWindowDetected,
    bool SolidWorksForeground,
    bool CursorInsideSolidWorksWindow,
    int ScreenX,
    int ScreenY,
    int RelativeX,
    int RelativeY,
    int ClientOriginX,
    int ClientOriginY,
    int ClientWidth,
    int ClientHeight,
    ScreenClick[] LeftClicks,
    RouteKey[] Keys,
    string Message,
    int DragIndex = -1,
    ScreenDrag[]? DragReleases = null);

/// <summary>A route point dragged in the SOLIDWORKS view (edit mode) and released at a screen position.</summary>
public readonly record struct ScreenDrag(int Index, int X, int Y);

/// <summary>
/// Reads the cursor relative to the SOLIDWORKS main window and collects left clicks and
/// route keys (Esc, Backspace) through low-level hooks that run on their own thread, so a
/// busy UI thread (for example a blocked COM call into SOLIDWORKS) never stalls the mouse.
/// </summary>
public sealed class WindowCursorTracker : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public NativePoint Point;
        public uint Private;
    }

    private readonly record struct PendingClick(NativePoint Point, uint Time, bool Right);

    private const int WmLeftButtonUp = 0x0202;
    private const int WmRightButtonDown = 0x0204;
    private const int DragHandleRadius = 10; // pixels

    // Edit mode: screen positions of the route points that can be dragged in the SOLIDWORKS view.
    private volatile NativePoint[]? _dragHandles;
    private volatile int _dragIndex = -1;   // point being dragged, -1 = none
    private int _dragUpMessage;             // hook thread only: the button-up that ends the drag
    private readonly ConcurrentQueue<ScreenDrag> _dragReleases = new();

    /// <summary>
    /// Route points (screen pixels) that can be dragged with the left or right button in the graphics
    /// view; null turns dragging off. A press on one is hidden from SOLIDWORKS (no selection, no
    /// component drag) until the button is released.
    /// </summary>
    public void SetDragHandles(IReadOnlyList<System.Drawing.Point>? screenPoints)
    {
        _dragHandles = screenPoints is null || screenPoints.Count == 0
            ? null
            : screenPoints.Select(p => new NativePoint { X = p.X, Y = p.Y }).ToArray();
    }
    private const int WmRightButtonUp = 0x0205;
    private volatile bool _captureRightClick;
    private bool _rightButtonSwallowed; // hook thread only

    /// <summary>When true, right clicks over the graphics view are reported (and hidden from SOLIDWORKS).</summary>
    public bool CaptureRightClick
    {
        get => _captureRightClick;
        set => _captureRightClick = value;
    }

    private delegate nint LowLevelHookProc(int code, nint message, nint data);

    private const int WhKeyboardLowLevel = 13;
    private const int WhMouseLowLevel = 14;
    private const int WmKeyDown = 0x0100;
    private const int WmLeftButtonDown = 0x0201;
    private const uint WmQuit = 0x0012;
    private const uint PmNoRemove = 0x0000;
    private const uint VkBack = 0x08;
    private const uint VkEscape = 0x1B;
    private const int WmKeyUp = 0x0101;
    private const uint VkReturn = 0x0D;
    private const uint LlkhfExtended = 0x01; // set for the separate navigation keys, not for the numpad

    // Numpad hotkeys (NumLock on).
    private static readonly Dictionary<uint, RouteKey> NumpadKeys = new()
    {
        [0x60] = RouteKey.Finish,           // Num 0
        [0x61] = RouteKey.Undo,             // Num 1
        [0x62] = RouteKey.Pause,            // Num 2
        [0x63] = RouteKey.Continue,         // Num 3
        [0x64] = RouteKey.Clear,            // Num 4
        [0x65] = RouteKey.FlipThickness,    // Num 5
        [0x66] = RouteKey.FlipWidth,        // Num 6
        [0x67] = RouteKey.PickPlane,        // Num 7
        [0x68] = RouteKey.UseSelectedPlane, // Num 8
        [0x69] = RouteKey.ReleasePlane,     // Num 9
        [0x6B] = RouteKey.PickReferences,   // Num +
        [0x6D] = RouteKey.ClearReferences,  // Num −
        [0x6A] = RouteKey.TogglePlacing,    // Num *
        [0x6F] = RouteKey.ToggleSlots,      // Num / (same code with NumLock off; the main / key is VK_OEM_2)
    };

    // The same physical keys with NumLock off send navigation codes without the extended flag.
    private static readonly Dictionary<uint, RouteKey> NumpadNavigationKeys = new()
    {
        [0x2D] = RouteKey.Finish,           // Ins
        [0x23] = RouteKey.Undo,             // End
        [0x28] = RouteKey.Pause,            // Down
        [0x22] = RouteKey.Continue,         // PgDn
        [0x25] = RouteKey.Clear,            // Left
        [0x0C] = RouteKey.FlipThickness,    // Clear (Num 5)
        [0x27] = RouteKey.FlipWidth,        // Right
        [0x24] = RouteKey.PickPlane,        // Home
        [0x26] = RouteKey.UseSelectedPlane, // Up
        [0x21] = RouteKey.ReleasePlane,     // PgUp
    };

    private sealed record ViewRect(int Left, int Top, int Right, int Bottom);

    private readonly HashSet<uint> _swallowedKeys = []; // hook thread only
    private volatile ViewRect? _viewBounds;

    /// <summary>Screen bounds of the SOLIDWORKS graphics view; hotkeys work only while the cursor is inside.</summary>
    public void SetGraphicsViewBounds(System.Drawing.Rectangle bounds)
    {
        _viewBounds = bounds.Width > 0 && bounds.Height > 0
            ? new ViewRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)
            : null;
    }
    private const uint GaRootOwner = 3;

    // Clicks are held back briefly so SOLIDWORKS has processed them (selection updated)
    // before the route tracker reads the selection.
    private const int ClickSettleMilliseconds = 80;

    private readonly ConcurrentQueue<PendingClick> _clicks = new();
    private readonly ConcurrentQueue<RouteKey> _keys = new();
    private readonly LowLevelHookProc _mouseProc;
    private readonly LowLevelHookProc _keyboardProc;
    private readonly ManualResetEventSlim _hooksReady = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private Exception? _hookError;
    private nint _mouseHook;
    private nint _keyboardHook;
    private nint _solidWorksWindow;
    private long _nextProcessScan;

    public WindowCursorTracker()
    {
        _mouseProc = HandleMouseHook;
        _keyboardProc = HandleKeyboardHook;
    }

    public void StartInputTracking()
    {
        if (_hookThread is not null)
        {
            return;
        }

        _hookThread = new Thread(RunHookThread) { IsBackground = true, Name = "Busbar input hooks" };
        _hookThread.Start();
        _hooksReady.Wait();
        if (_hookError is not null)
        {
            throw _hookError;
        }
    }

    public CursorFrame Read()
    {
        var window = GetSolidWorksWindow();
        if (window == 0 || !GetClientRect(window, out var clientRect))
        {
            DrainInputQueues();
            return new CursorFrame(false, false, false, 0, 0, 0, 0, 0, 0, 0, 0,
                Array.Empty<ScreenClick>(), Array.Empty<RouteKey>(),
                "Start SOLIDWORKS and keep its main window open.");
        }

        var width = Math.Max(1, clientRect.Right - clientRect.Left);
        var height = Math.Max(1, clientRect.Bottom - clientRect.Top);
        var clientOrigin = new NativePoint { X = clientRect.Left, Y = clientRect.Top };
        if (!ClientToScreen(window, ref clientOrigin) || !GetCursorPos(out var cursor))
        {
            DrainInputQueues();
            return new CursorFrame(true, false, false, 0, 0, 0, 0, 0, 0, width, height,
                Array.Empty<ScreenClick>(), Array.Empty<RouteKey>(),
                "Could not read SOLIDWORKS window coordinates.");
        }

        var relativeX = cursor.X - clientOrigin.X;
        var relativeY = cursor.Y - clientOrigin.Y;
        var inside = relativeX >= 0 && relativeX < width && relativeY >= 0 && relativeY < height
            && IsSolidWorksWindowUnderPoint(window, cursor);
        var foreground = IsSolidWorksForeground(window);

        var clicks = new List<ScreenClick>();
        while (_clicks.TryPeek(out var pending))
        {
            var age = unchecked(Environment.TickCount - (int)pending.Time);
            if (age >= 0 && age < ClickSettleMilliseconds)
            {
                break;
            }

            _clicks.TryDequeue(out _);
            var clickX = pending.Point.X - clientOrigin.X;
            var clickY = pending.Point.Y - clientOrigin.Y;
            if (clickX >= 0 && clickX < width && clickY >= 0 && clickY < height
                && IsSolidWorksWindowUnderPoint(window, pending.Point))
            {
                clicks.Add(new ScreenClick(pending.Point.X, pending.Point.Y, pending.Right));
            }
        }

        var keys = new List<RouteKey>();
        while (_keys.TryDequeue(out var key))
        {
            keys.Add(key);
        }

        var releases = new List<ScreenDrag>();
        while (_dragReleases.TryDequeue(out var release))
        {
            releases.Add(release);
        }

        return new CursorFrame(
            true,
            foreground,
            inside,
            cursor.X,
            cursor.Y,
            relativeX,
            relativeY,
            clientOrigin.X,
            clientOrigin.Y,
            width,
            height,
            clicks.ToArray(),
            keys.ToArray(),
            inside ? "Cursor is over SOLIDWORKS." : "Move cursor over SOLIDWORKS.",
            _dragIndex,
            releases.ToArray());
    }

    private nint GetSolidWorksWindow()
    {
        var cached = Volatile.Read(ref _solidWorksWindow);
        if (cached != 0 && IsWindow(cached) && IsWindowVisible(cached))
        {
            return cached;
        }

        Volatile.Write(ref _solidWorksWindow, 0);
        var now = Environment.TickCount64;
        if (now < _nextProcessScan)
        {
            return 0;
        }

        _nextProcessScan = now + 1000;
        var processes = Process.GetProcessesByName("SLDWORKS");
        try
        {
            foreach (var process in processes)
            {
                var handle = process.MainWindowHandle;
                if (handle != 0)
                {
                    Volatile.Write(ref _solidWorksWindow, handle);
                    return handle;
                }
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }

        return 0;
    }

    private void RunHookThread()
    {
        _hookThreadId = GetCurrentThreadId();
        PeekMessage(out _, 0, 0, 0, PmNoRemove); // make sure the thread has a message queue

        var module = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(WhMouseLowLevel, _mouseProc, module, 0);
        if (_mouseHook == 0)
        {
            _hookError = new Win32Exception(Marshal.GetLastWin32Error());
            _hooksReady.Set();
            return;
        }

        // Keyboard shortcuts are optional; clicking still works without them.
        _keyboardHook = SetWindowsHookEx(WhKeyboardLowLevel, _keyboardProc, module, 0);
        _hooksReady.Set();

        while (GetMessage(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }

        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = 0;
    }

    private nint HandleMouseHook(int code, nint message, nint data)
    {
        if (code >= 0 && _dragIndex >= 0 && message == _dragUpMessage)
        {
            // End of a route-point drag: report where it was released and hide the button-up too.
            var hookData = Marshal.PtrToStructure<MouseHookData>(data);
            _dragReleases.Enqueue(new ScreenDrag(_dragIndex, hookData.Point.X, hookData.Point.Y));
            _dragIndex = -1;
            return 1;
        }

        if (code >= 0 && (message == WmLeftButtonDown || message == WmRightButtonDown) && _dragHandles is { } handles)
        {
            var hookData = Marshal.PtrToStructure<MouseHookData>(data);
            var nearest = -1;
            var nearestDistance = (double)DragHandleRadius;
            for (var i = 0; i < handles.Length; i++)
            {
                double dx = handles[i].X - hookData.Point.X, dy = handles[i].Y - hookData.Point.Y;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance <= nearestDistance)
                {
                    nearest = i;
                    nearestDistance = distance;
                }
            }

            if (nearest >= 0 && IsInGraphicsView(hookData.Point))
            {
                _dragUpMessage = message == WmLeftButtonDown ? WmLeftButtonUp : WmRightButtonUp;
                _dragIndex = nearest;
                return 1;
            }
        }

        if (code >= 0 && message == WmLeftButtonDown)
        {
            var hookData = Marshal.PtrToStructure<MouseHookData>(data);
            _clicks.Enqueue(new PendingClick(hookData.Point, hookData.Time, false));
        }
        else if (code >= 0 && message == WmRightButtonDown && _captureRightClick)
        {
            // While drawing, a right click over the graphics view places an angled point; it is
            // consumed so the SOLIDWORKS context menu does not open.
            var hookData = Marshal.PtrToStructure<MouseHookData>(data);
            if (IsInGraphicsView(hookData.Point))
            {
                _clicks.Enqueue(new PendingClick(hookData.Point, hookData.Time, true));
                _rightButtonSwallowed = true;
                return 1;
            }
        }
        else if (code >= 0 && message == WmRightButtonUp && _rightButtonSwallowed)
        {
            _rightButtonSwallowed = false;
            return 1;
        }

        return CallNextHookEx(0, code, message, data);
    }

    private nint HandleKeyboardHook(int code, nint message, nint data)
    {
        if (code < 0 || (message != WmKeyDown && message != WmKeyUp))
        {
            return CallNextHookEx(0, code, message, data);
        }

        var hookData = Marshal.PtrToStructure<KeyboardHookData>(data);
        var virtualKey = hookData.VirtualKey;

        if (message == WmKeyUp)
        {
            // Swallow the key-up only if its key-down was swallowed, so no key gets stuck.
            return _swallowedKeys.Remove(virtualKey) ? 1 : CallNextHookEx(0, code, message, data);
        }

        RouteKey? numpadKey = NumpadKeys.TryGetValue(virtualKey, out var numpad) ? numpad
            : (hookData.Flags & LlkhfExtended) == 0 && NumpadNavigationKeys.TryGetValue(virtualKey, out var navigation) ? navigation
            // Numpad Enter is VK_RETURN with the extended flag; the main Enter key is left alone.
            : virtualKey == VkReturn && (hookData.Flags & LlkhfExtended) != 0 ? RouteKey.AddReferences
            : null;
        RouteKey? key = numpadKey
            ?? (virtualKey == VkBack ? RouteKey.Undo : virtualKey == VkEscape ? RouteKey.Escape : null);

        if (key is null || !IsCursorInGraphicsView())
        {
            return CallNextHookEx(0, code, message, data);
        }

        if (numpadKey is null)
        {
            // Backspace / Esc: act on the route and let SOLIDWORKS see them too.
            _keys.Enqueue(key.Value);
            return CallNextHookEx(0, code, message, data);
        }

        // Numpad hotkeys are consumed. Holding a key does not repeat the action.
        if (_swallowedKeys.Add(virtualKey))
        {
            _keys.Enqueue(key.Value);
        }
        return 1;
    }

    private bool IsCursorInGraphicsView() => GetCursorPos(out var cursor) && IsInGraphicsView(cursor);

    private bool IsInGraphicsView(NativePoint cursor)
    {
        var window = Volatile.Read(ref _solidWorksWindow);
        var bounds = _viewBounds;
        if (window == 0 || bounds is null || !IsSolidWorksForeground(window))
        {
            return false;
        }

        return cursor.X >= bounds.Left && cursor.X < bounds.Right
            && cursor.Y >= bounds.Top && cursor.Y < bounds.Bottom
            && IsSolidWorksWindowUnderPoint(window, cursor);
    }

    private static bool IsSolidWorksForeground(nint mainWindow)
    {
        var foregroundWindow = GetForegroundWindow();
        return foregroundWindow != 0 && GetAncestor(foregroundWindow, GaRootOwner) == mainWindow;
    }

    private static bool IsSolidWorksWindowUnderPoint(nint mainWindow, NativePoint point)
    {
        var windowUnderPoint = WindowFromPoint(point);
        return windowUnderPoint != 0 && GetAncestor(windowUnderPoint, GaRootOwner) == mainWindow;
    }

    private void DrainInputQueues()
    {
        _clicks.Clear();
        _keys.Clear();
        _dragReleases.Clear();
    }

    public void Dispose()
    {
        if (_hookThread is null)
        {
            return;
        }

        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WmQuit, 0, 0);
        }

        _hookThread.Join(1000);
        _hookThread = null;
        _hooksReady.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int hookId, LowLevelHookProc callback, nint moduleHandle, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, nint window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage message, nint window, uint filterMin, uint filterMax, uint removeMessage);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(nint windowHandle, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(nint windowHandle, ref NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint windowHandle, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint windowHandle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint windowHandle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandle(string? moduleName);
}
