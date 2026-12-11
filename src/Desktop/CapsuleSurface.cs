using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace RealtimeTranscription.Desktop;

/// <summary>Compact translucent black capsule on an alpha-composed, non-activating HWND.</summary>
internal sealed class CapsuleSurface : IDisposable
{
    internal const byte TranslucentBlackAlpha = 204;
    private static readonly SolidColorBrush TranslucentBlackFill = new(Color.FromArgb(TranslucentBlackAlpha, 14, 16, 20));
    private static readonly SolidColorBrush TranslucentBorder = new(Color.FromArgb(44, 255, 255, 255));
    private readonly Window window;
    private readonly Border capsule;
    private readonly CapsuleTransparentBackdrop transparent = new();
    private readonly CapsuleWindowChrome chrome;
    private readonly UISettings settings = new();
    private bool disposed, highContrast;
    private Color foreground;

    internal bool HasAntialiasedAcrylic => false;
    internal bool IsUsingAcrylic => false;
    internal string MaterialDiagnostics => highContrast
        ? "Mode=HighContrastSolid; Alpha=255; Antialiased=XamlBorder"
        : $"Mode=TranslucentBlack; Alpha={TranslucentBlackAlpha}; Antialiased=XamlBorder";

    public CapsuleSurface(Window window, Grid transparentHost, Border capsule)
    {
        this.window = window;
        this.capsule = capsule;
        transparentHost.DispatcherQueue.EnsureSystemDispatcherQueue();
        transparentHost.Background = new SolidColorBrush(Colors.Transparent);
        window.SystemBackdrop = transparent;
        chrome = new CapsuleWindowChrome(WinRT.Interop.WindowNative.GetWindowHandle(window));
        capsule.SizeChanged += CapsuleSizeChanged;
        capsule.Loaded += CapsuleLoaded;
        UpdateAppearance(true, false, Colors.White);
    }

    public void UpdateAppearance(bool dark, bool highContrast, Color foreground)
    {
        if (disposed) return;
        _ = dark;
        this.highContrast = highContrast;
        this.foreground = foreground;
        ApplyColors();
        UpdateGeometry();
    }

    private void ApplyColors()
    {
        if (highContrast)
        {
            capsule.Background = new SolidColorBrush(settings.GetColorValue(UIColorType.Background));
            capsule.BorderThickness = new Thickness(1.5);
            capsule.BorderBrush = new SolidColorBrush(foreground);
            return;
        }
        if (!ReferenceEquals(capsule.Background, TranslucentBlackFill)) capsule.Background = TranslucentBlackFill;
        capsule.BorderThickness = new Thickness(1);
        if (!ReferenceEquals(capsule.BorderBrush, TranslucentBorder)) capsule.BorderBrush = TranslucentBorder;
    }

    private void CapsuleLoaded(object sender, RoutedEventArgs args) => UpdateGeometry();
    private void CapsuleSizeChanged(object sender, SizeChangedEventArgs args) => UpdateGeometry();

    private void UpdateGeometry()
    {
        if (disposed || !capsule.IsLoaded || capsule.ActualWidth <= 0 || capsule.ActualHeight <= 0) return;
        double radius = Math.Min(capsule.ActualWidth, capsule.ActualHeight) / 2;
        if (Math.Abs(capsule.CornerRadius.TopLeft - radius) > .05)
            capsule.CornerRadius = new CornerRadius(radius);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        capsule.Loaded -= CapsuleLoaded;
        capsule.SizeChanged -= CapsuleSizeChanged;
        window.SystemBackdrop = null;
        transparent.Dispose();
        chrome.Dispose();
    }
}

/// <summary>Transparent desktop base; the capsule alone supplies the visible material.</summary>
internal sealed partial class CapsuleTransparentBackdrop : SystemBackdrop, IDisposable
{
    private Windows.UI.Composition.Compositor? compositor;
    private Windows.UI.Composition.CompositionColorBrush? brush;
    private ICompositionSupportsSystemBackdrop? target;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        compositor = new Windows.UI.Composition.Compositor();
        brush = compositor.CreateColorBrush(Colors.Transparent);
        target = connectedTarget;
        connectedTarget.SystemBackdrop = brush;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        ReleaseTarget();
        base.OnTargetDisconnected(disconnectedTarget);
    }

    private void ReleaseTarget()
    {
        if (target != null) target.SystemBackdrop = null;
        target = null;
        brush?.Dispose(); brush = null;
        compositor?.Dispose(); compositor = null;
    }

    public void Dispose() => ReleaseTarget();
}

/// <summary>Borderless alpha-composed chrome used only by the recognition capsule.</summary>
internal sealed class CapsuleWindowChrome : IDisposable
{
    private const int GwlStyle = -16, GwlExStyle = -20;
    private const nuint SubclassId = 0x56494350;
    private readonly IntPtr hwnd;
    private readonly SubclassProc callback;
    private bool disposed;

    public CapsuleWindowChrome(IntPtr hwnd)
    {
        this.hwnd = hwnd;
        callback = WindowProc;
        if (!SetWindowSubclass(hwnd, callback, SubclassId, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置识别胶囊窗口。");
        SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(NormalizeStyle(GetWindowLongPtr(hwnd, GwlStyle).ToInt64())));
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(NormalizeExtendedStyle(GetWindowLongPtr(hwnd, GwlExStyle).ToInt64())));
        if (!SetLayeredWindowAttributes(hwnd, 0, 255, 2))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置识别胶囊鼠标穿透。");
        ConfigureDwm();
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0037);
    }

    private static long NormalizeStyle(long value) => (value & ~0x00CF0000L) | 0x80000000L;
    private static long NormalizeExtendedStyle(long value)
        => (value & ~(0x00000100L | 0x00000200L | 0x00000001L | 0x00020000L | 0x00040000L))
            | 0x08000000L | 0x00080000L | 0x00000080L | 0x00000020L;

    private void ConfigureDwm()
    {
        if (disposed) return;
        Attribute(2, 1); // DWMNCRP_DISABLED: XAML owns the capsule outline.
        Attribute(3, 1); // The host performs one coordinated fade.
        Attribute(33, 1); // DWMWCP_DONOTROUND; do not clip the transparent shadow gutter.
        Attribute(34, -2); // DWMWA_COLOR_NONE.
        var margins = new Margins();
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        var region = CreateRectRgn(-2, -2, -1, -1);
        if (region != IntPtr.Zero)
        {
            try
            {
                var blur = new BlurBehind { Flags = 3, Enable = true, Region = region };
                _ = DwmEnableBlurBehindWindow(hwnd, ref blur);
            }
            finally { DeleteObject(region); }
        }
    }

    private void Attribute(uint attribute, int value)
        => _ = DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));

    private IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data)
    {
        if (message == 0x0083) return IntPtr.Zero; // WM_NCCALCSIZE: no frame inset.
        if (message == 0x0084) return new IntPtr(-1); // HTTRANSPARENT.
        if (message == 0x0021) return new IntPtr(3); // MA_NOACTIVATE.
        if (message == 0x0014 && GetClientRect(window, out var client))
        {
            FillRect(wParam, ref client, GetStockObject(4)); // BLACK_BRUSH: zero-alpha base.
            return new IntPtr(1);
        }
        if (message == 0x007C && lParam != IntPtr.Zero)
        {
            int index = unchecked((int)wParam.ToInt64());
            if (index is GwlStyle or GwlExStyle)
            {
                var styles = Marshal.PtrToStructure<StyleStruct>(lParam);
                styles.NewStyle = unchecked((uint)(index == GwlStyle
                    ? NormalizeStyle(styles.NewStyle) : NormalizeExtendedStyle(styles.NewStyle)));
                Marshal.StructureToPtr(styles, lParam, false);
                return IntPtr.Zero;
            }
        }
        var result = DefSubclassProc(window, message, wParam, lParam);
        if (message == 0x0082) Dispose();
        else if (message is 0x031A or 0x031E) ConfigureDwm();
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        RemoveWindowSubclass(hwnd, callback, SubclassId);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct StyleStruct { public uint OldStyle, NewStyle; }
    [StructLayout(LayoutKind.Sequential)] private struct BlurBehind
    {
        public uint Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Enable;
        public IntPtr Region;
        [MarshalAs(UnmanagedType.Bool)] public bool TransitionOnMaximized;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref Rect rect, IntPtr brush);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref BlurBehind blur);
    [DllImport("comctl32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
