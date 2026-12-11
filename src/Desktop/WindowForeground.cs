using System.Runtime.InteropServices;
using System.Text;

namespace RealtimeTranscription.Desktop;

/// <summary>
/// Raises and activates a top-level Win32/WinUI window above normal covering windows
/// without un-maximizing maximized windows or leaving WS_EX_TOPMOST permanently enabled.
/// </summary>
internal static class WindowForeground
{
    internal const string OpenManagerMessageName = "VoiceInput.OpenManager";
    internal static readonly uint OpenManagerMessage = OperatingSystem.IsWindows()
        ? RegisterWindowMessage(OpenManagerMessageName)
        : 0;

    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008L;
    private const uint GwHwndPrev = 3;
    private const uint GwOwner = 4;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint DwmwaCloaked = 14;

    internal static void BringToFront(
        IntPtr hwnd,
        Action? showAppWindow = null,
        Action? restoreMinimizedPresenter = null,
        Action? activateWinUi = null,
        bool activate = true)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;

        bool wasMinimized = IsIconic(hwnd);
        showAppWindow?.Invoke();
        if (wasMinimized || IsIconic(hwnd))
        {
            _ = ShowWindow(hwnd, SwRestore);
            restoreMinimizedPresenter?.Invoke();
        }
        else if (!IsWindowVisible(hwnd))
        {
            _ = ShowWindow(hwnd, SwShow);
        }

        if (activate)
        {
            activateWinUi?.Invoke();
            _ = BringWindowToTop(hwnd);
            _ = SetForegroundWindow(hwnd);

            IntPtr fg = GetForegroundWindow();
            if (fg != hwnd)
            {
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                uint curThread = GetCurrentThreadId();
                if (fgThread != 0 && curThread != 0 && fgThread != curThread)
                {
                    bool attached = AttachThreadInput(curThread, fgThread, true);
                    try
                    {
                        _ = BringWindowToTop(hwnd);
                        _ = SetForegroundWindow(hwnd);
                        _ = SetActiveWindow(hwnd);
                    }
                    finally
                    {
                        if (attached) _ = AttachThreadInput(curThread, fgThread, false);
                    }
                }
            }
        }

        if ((!activate || GetForegroundWindow() != hwnd) || IsCoveredByNonTopmostWindow(hwnd))
        {
            RaiseZOrderAboveNormalWindows(hwnd);
            if (activate)
            {
                _ = BringWindowToTop(hwnd);
                _ = SetForegroundWindow(hwnd);
                activateWinUi?.Invoke();
            }
        }
    }

    internal static void RaiseZOrderAboveNormalWindows(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        const uint flags = SwpNoMove | SwpNoSize | SwpNoActivate;
        _ = SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, flags); // HWND_TOPMOST
        _ = SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, flags); // HWND_NOTOPMOST
    }

    internal static bool RaiseIfCoveredOnDirectClick(IntPtr hwnd, out bool needsDeferredForeground)
    {
        needsDeferredForeground = false;
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;

        IntPtr fg = GetForegroundWindow();
        bool foreignForeground = false;
        if (fg != hwnd && fg != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(fg, out uint fgPid);
            foreignForeground = fgPid != 0 && fgPid != (uint)Environment.ProcessId;
        }

        bool covered = IsCoveredByNonTopmostWindow(hwnd);
        if (!covered && !foreignForeground) return false;

        if (covered)
        {
            // SWP_NOACTIVATE lifts the window immediately on pointer-down without interrupting
            // in-flight XAML control pointer capture (buttons, scrollbars, text selection).
            RaiseZOrderAboveNormalWindows(hwnd);
        }
        needsDeferredForeground = foreignForeground || GetForegroundWindow() != hwnd;
        return true;
    }

    internal static void EnsureForegroundIfForeign(IntPtr hwnd, Action? activateWinUi = null)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return;

        IntPtr fg = GetForegroundWindow();
        if (fg == hwnd)
        {
            if (IsCoveredByNonTopmostWindow(hwnd)) RaiseZOrderAboveNormalWindows(hwnd);
            return;
        }
        if (fg != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(fg, out uint fgPid);
            // Do not steal focus from an in-process XAML popup, flyout, or owned file picker.
            if (fgPid == (uint)Environment.ProcessId) return;
        }
        BringToFront(hwnd, activateWinUi: activateWinUi);
    }

    internal static bool IsCoveredByNonTopmostWindow(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;
        if (!GetWindowRect(hwnd, out var bounds)) return false;

        uint selfPid = (uint)Environment.ProcessId;
        IntPtr above = GetWindow(hwnd, GwHwndPrev);
        for (int visited = 0; above != IntPtr.Zero && above != hwnd && visited < 256; visited++)
        {
            if (IsWindowVisible(above) && !IsIconic(above)
                && (GetWindowLongPtr(above, GwlExStyle).ToInt64() & WsExTopmost) == 0
                && GetWindowRect(above, out var other)
                && other.Left < bounds.Right && other.Right > bounds.Left
                && other.Top < bounds.Bottom && other.Bottom > bounds.Top
                && (DwmGetWindowAttribute(above, DwmwaCloaked, out int cloaked, sizeof(int)) != 0 || cloaked == 0))
            {
                _ = GetWindowThreadProcessId(above, out uint abovePid);
                if (abovePid == selfPid && IsOwnTransientOrOwnedPopup(above, hwnd))
                {
                    above = GetWindow(above, GwHwndPrev);
                    continue;
                }
                return true;
            }
            above = GetWindow(above, GwHwndPrev);
        }
        return false;
    }

    internal static bool TryActivateExistingInstance(string windowTitle)
    {
        if (!OperatingSystem.IsWindows()) return false;
        IntPtr window = FindWindow("WinUIDesktopWin32WindowClass", windowTitle);
        if (window == IntPtr.Zero) window = FindWindow(null, windowTitle);
        if (window == IntPtr.Zero) return false;

        _ = GetWindowThreadProcessId(window, out uint ownerPid);
        if (ownerPid != 0) _ = AllowSetForegroundWindow(ownerPid);

        if (OpenManagerMessage != 0 && PostMessage(window, OpenManagerMessage, IntPtr.Zero, IntPtr.Zero))
            return true;

        if (IsIconic(window)) _ = ShowWindow(window, SwRestore);
        else if (!IsWindowVisible(window)) _ = ShowWindow(window, SwShow);
        _ = SetForegroundWindow(window);
        return true;
    }

    private static bool IsOwnTransientOrOwnedPopup(IntPtr candidate, IntPtr ownerHwnd)
    {
        if (GetWindow(candidate, GwOwner) == ownerHwnd) return true;
        var classBuffer = new StringBuilder(128);
        int length = GetClassName(candidate, classBuffer, classBuffer.Capacity);
        if (length <= 0) return false;
        string className = classBuffer.ToString(0, length);
        return className.Contains("Popup", StringComparison.OrdinalIgnoreCase)
            || className.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string title);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder buffer, int maxCount);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int size);
}
