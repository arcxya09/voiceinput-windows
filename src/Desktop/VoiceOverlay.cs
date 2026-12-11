using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RealtimeTranscription.Core;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace RealtimeTranscription.Desktop;

/// <summary>An animated, dynamic-width translucent black capsule that starts as a centered sound-bar pill,
/// expands smoothly with recognized speech up to a bounded tail-truncated ceiling, and never steals input focus.</summary>
public sealed class VoiceOverlay : Window
{
    internal const double MiniWidthDip = 64, MaxWidthDip = 300, HeightDip = 34, ShadowPaddingDip = 8, BottomMarginDip = 24;
    // Compatibility alias for callers inspecting the maximum capsule width ceiling.
    internal const double WidthDip = MaxWidthDip;
    private const double EntranceDurationSec = 0.14, ExitDurationSec = 0.16, WidthDurationSec = 0.16;
    private const double MeterAttackRate = 36.0, MeterReleaseRate = 13.0;
    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);
    private static readonly double[] BarSilhouette = [.55, .82, 1.0, .82, .55];
    private static readonly double[] RestingHeights = [3.5, 5.2, 7.0, 5.2, 3.5];
    private static readonly SolidColorBrush DefaultForegroundBrush = Brush(244, 246, 250);
    private static readonly SolidColorBrush DefaultMutedBrush = Brush(174, 185, 198);
    private static readonly SolidColorBrush DefaultAccentBrush = Brush(104, 219, 186);
    private static readonly SolidColorBrush DefaultWarningBrush = Brush(255, 202, 119);

    private readonly TextBlock title, preview, warning, completion;
    private readonly TailPreviewPanel previewLine;
    private readonly StackPanel wave;
    private readonly Grid surface, row, left;
    private readonly Border root;
    private readonly CompositeTransform capsuleTransform = new();
    private readonly CapsuleSurface capsule;
    private readonly OverlayTopmostGuard topmost;
    private readonly UISettings uiSettings = new();
    private readonly AccessibilitySettings accessibility = new();
    private readonly Border[] levels = new Border[5];
    private readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly SubclassProc windowProc;
    private readonly IntPtr hwnd;

    private IntPtr targetMonitor, positionedMonitor;
    private Rect positionedWork;
    private string previewSource = "", persistentWarning = "", currentStatus = "准备麦克风…";
    private (string Status, string Preview, string Warning) lastAccessibleKey;
    private string? completionState;
    private bool positioning, dismissPending, closed, repositionQueued;
    private double accessibleMiniWidthDip = MiniWidthDip, accessibleMaxWidthDip = MaxWidthDip, accessibleHeightDip = HeightDip;
    private double positionedWidthDip, positionedHeightDip;

    private bool frameLoopAttached, entering, exiting, animatingWidth, meterRecording, barsVisible = true;
    private long lastFrameTimestamp;
    private double entranceElapsedSec = 1, exitElapsedSec, widthElapsedSec = 1, wavePhaseSec;
    private double widthStartDip = MiniWidthDip, currentWidthDip = MiniWidthDip, targetWidthDip = MiniWidthDip;
    private double targetMeter, smoothedMeter;

    internal bool HasAntialiasedAcrylic => capsule.HasAntialiasedAcrylic;
    internal bool IsUsingAcrylic => capsule.IsUsingAcrylic;
    internal string MaterialDiagnostics => capsule.MaterialDiagnostics;
    internal bool IsTopmostMaintenanceRunning => topmost.IsRunning;
    internal bool IsMiniWaveMode => previewLine.Visibility == Visibility.Collapsed;
    internal double TargetCapsuleWidthDip => targetWidthDip;
    internal double CurrentCapsuleWidthDip => currentWidthDip;
    private bool AnimationsAllowed => uiSettings.AnimationsEnabled && !accessibility.HighContrast;

    public VoiceOverlay()
    {
        Title = "VoiceInput";
        // Keep full status available to automation and the production event bridge.
        title = Label("OverlayStatus", 11, DefaultForegroundBrush);
        title.Text = currentStatus;
        title.Visibility = Visibility.Collapsed;

        preview = Label("OverlayPreview", 12.5, DefaultForegroundBrush);
        preview.TextAlignment = TextAlignment.Left;
        previewLine = new TailPreviewPanel(preview)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        warning = Label("OverlayWarning", 10, DefaultWarningBrush);
        warning.Visibility = Visibility.Collapsed;
        completion = Label("OverlayCompletion", 13, DefaultAccentBrush);
        completion.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        completion.Visibility = Visibility.Collapsed;

        wave = new StackPanel
        {
            Name = "OverlayWave", Orientation = Orientation.Horizontal, Spacing = 2.5,
            Height = 16, VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < levels.Length; i++)
        {
            levels[i] = new Border
            {
                Width = 2.5, Height = RestingHeights[i], CornerRadius = new CornerRadius(1.25),
                Background = DefaultAccentBrush, VerticalAlignment = VerticalAlignment.Center, Opacity = .55
            };
            wave.Children.Add(levels[i]);
        }

        left = new Grid
        {
            Name = "OverlayIndicators",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        left.Children.Add(wave);
        left.Children.Add(completion);
        left.Children.Add(warning);

        row = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(previewLine, 1);
        row.Children.Add(left);
        row.Children.Add(previewLine);
        row.Children.Add(title);

        root = new Border
        {
            Name = "OverlayRoot", RequestedTheme = ElementTheme.Dark,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Width = MiniWidthDip, Height = HeightDip,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(HeightDip / 2),
            Margin = new Thickness(ShadowPaddingDip), Padding = new Thickness(0, 4, 0, 4),
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = capsuleTransform,
            Child = row, IsHitTestVisible = false
        };
        surface = new Grid { Name = "OverlayHost", Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        surface.Children.Add(root);
        Content = surface;

        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = false;
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        capsule = new CapsuleSurface(this, surface, root);
        topmost = new OverlayTopmostGuard(hwnd);
        ApplyAccessibility();
        root.ActualThemeChanged += (_, _) => { if (!closed) ApplyAccessibility(); };
        windowProc = WindowProc;
        SetWindowSubclass(hwnd, windowProc, 1, 0);
        root.Loaded += (_, _) => { Position(force: true); RefreshCapsulePresentation(snapWidth: true); };
        uiSettings.TextScaleFactorChanged += SystemAppearanceChanged;
        uiSettings.ColorValuesChanged += SystemAppearanceChanged;
        hide.Tick += (_, _) => { hide.Stop(); FadeAndHide(); };
        Closed += (_, _) =>
        {
            closed = true;
            hide.Stop();
            DetachFrameLoop();
            topmost.Dispose();
            RemoveWindowSubclass(hwnd, windowProc, 1);
            capsule.Dispose();
            uiSettings.TextScaleFactorChanged -= SystemAppearanceChanged;
            uiSettings.ColorValuesChanged -= SystemAppearanceChanged;
        };
    }

    public void BeginTurn()
    {
        if (closed) return;
        targetMonitor = MonitorFromWindow(GetForegroundWindow(), 2);
        dismissPending = false;
        completionState = null;
        previewSource = "";
        bool snapToMini = !AppWindow.IsVisible || exiting;
        SetMeter(0, true);
        Update("准备麦克风…", text: "", dismiss: false, deliveryState: null, snapInitialWidth: snapToMini);
    }

    public void SetMeter(float value, bool recording)
    {
        if (closed) return;
        bool active = recording && !dismissPending && persistentWarning.Length == 0;
        double clamped = active && float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        meterRecording = active;
        targetMeter = clamped;
        if (!AnimationsAllowed)
        {
            smoothedMeter = clamped;
            ApplyWaveHeights(clamped, active, 0);
            return;
        }
        if (AppWindow.IsVisible && (active || smoothedMeter > 0.005 || Math.Abs(targetMeter - smoothedMeter) > 0.005))
            EnsureFrameLoop();
        else if (!active)
        {
            smoothedMeter = 0;
            ApplyWaveHeights(0, false, 0);
        }
    }

    public void Update(string status, string? text = null, bool dismiss = false, string? deliveryState = null)
        => Update(status, text, dismiss, deliveryState, snapInitialWidth: false);

    private void Update(string status, string? text, bool dismiss, string? deliveryState, bool snapInitialWidth)
    {
        if (closed) return;
        bool wasExiting = exiting;
        CancelExit();
        dismissPending = dismiss;
        completionState = dismiss ? deliveryState : null;
        currentStatus = status ?? "";
        string statusText = UiPresentation.LatestText(currentStatus, 80);
        if (title.Text != statusText) title.Text = statusText;
        // A status-only notification preserves the recognized text.
        if (text != null) previewSource = UiPresentation.LatestText(text, 80);
        hide.Stop();
        if (dismiss) SetMeter(0, false);

        if (targetMonitor == IntPtr.Zero) targetMonitor = MonitorFromWindow(GetForegroundWindow(), 2);
        bool wasVisible = AppWindow.IsVisible;
        RefreshCapsulePresentation(snapWidth: snapInitialWidth || !wasVisible || !AnimationsAllowed);
        Position(force: !wasVisible);
        if (!wasVisible)
        {
            StartEntrance();
            AppWindow.Show(false);
            Position(force: true);
            if (previewSource.Length > 0 || dismissPending || persistentWarning.Length > 0)
                RefreshCapsulePresentation(snapWidth: true);
        }
        else if (wasExiting && AnimationsAllowed)
        {
            StartEntrance(resumeFromCurrent: true);
        }
        topmost.Start(immediate: !wasVisible);
        if (dismiss)
        {
            hide.Interval = CapsulePresentation.CompletionDuration(deliveryState);
            if (persistentWarning.Length == 0) hide.Start();
        }
    }

    public void SetPersistentWarning(string text)
    {
        if (closed || persistentWarning == text) return;
        persistentWarning = text ?? "";
        warning.Text = persistentWarning.Length == 0 ? "" : "未保存";
        AutomationProperties.SetName(warning, persistentWarning);
        RefreshCapsulePresentation(snapWidth: !AppWindow.IsVisible || !AnimationsAllowed);
        if (persistentWarning.Length > 0)
        {
            hide.Stop();
            CancelExit();
            if (!AppWindow.IsVisible) Update("有内容尚未保存", "请在主窗口重试保存", dismiss: true);
        }
        else if (dismissPending) hide.Start();
    }

    public void Clear()
    {
        if (closed) return;
        hide.Stop();
        CancelExit();
        dismissPending = true;
        completionState = null;
        previewSource = "";
        SetMeter(0, false);
        if (persistentWarning.Length > 0) Update("有内容尚未保存", "请在主窗口重试保存", dismiss: true);
        else HideOverlay();
    }

    private void RefreshCapsulePresentation(bool snapWidth)
    {
        if (closed) return;
        bool hasWarning = persistentWarning.Length > 0;
        bool directSuccess = dismissPending && !hasWarning && CapsulePresentation.IsDirectDelivery(completionState);

        // Option A indicator selection:
        // - Save warning always shows the amber "未保存" badge.
        // - Active recording or normal Sent/PasteSent completion keeps the sound-bar group without flashing extra icons.
        // - Clipboard copy / cancel / empty / failure / warning shows its dedicated status icon.
        bool showWarning = hasWarning;
        bool showCompletion = dismissPending && !hasWarning && !directSuccess;
        bool showWave = !showWarning && !showCompletion;

        SetVisibility(warning, showWarning);
        SetVisibility(completion, showCompletion);
        SetVisibility(wave, showWave);
        barsVisible = showWave;

        if (showCompletion)
        {
            string glyph = completionState switch
            {
                "Copied" or "Dictated" => "\uE73E",
                "Cancelled" => "\uE711",
                "StartFailed" or "Failed" or "CopyFailed" or "Blocked" or "Partial" or "Unknown" => "\uE7BA",
                _ => "\uE946"
            };
            if (completion.Text != glyph) completion.Text = glyph;
            if (!accessibility.HighContrast)
            {
                completion.Foreground = completionState switch
                {
                    "Copied" or "Dictated" => DefaultAccentBrush,
                    "StartFailed" or "Failed" or "CopyFailed" or "Blocked" or "Partial" or "Unknown" => DefaultWarningBrush,
                    _ => DefaultMutedBrush
                };
            }
            AutomationProperties.SetName(completion, currentStatus);
        }
        if (!showWave) ApplyWaveHeights(0, false, 0);
        else if (!meterRecording) ApplyWaveHeights(0, false, 0);

        // Determine visible text:
        // - Active turn before any recognized words: empty -> centered mini sound-bar capsule!
        // - Active turn with recognized words: recognized speech text.
        // - Option A Sent/PasteSent completion: preserves recognized words (or stays mini wave pill if empty) with zero extra label.
        // - Non-direct completion / notice / warning: compact outcome message or retained text.
        string displayText;
        if (hasWarning)
        {
            displayText = previewSource.Length > 0 ? previewSource
                : dismissPending ? CapsulePresentation.TerminalText(currentStatus, previewSource, completionState)
                : "请在主窗口重试保存";
        }
        else if (!dismissPending)
        {
            displayText = previewSource;
        }
        else
        {
            displayText = CapsulePresentation.TerminalText(currentStatus, previewSource, completionState);
        }

        UpdateAccessibleName();
        if (root.Opacity != 1 && !entering && !exiting) root.Opacity = 1;
        if (preview.Opacity != 1) preview.Opacity = 1;

        if (displayText.Length == 0)
        {
            previewLine.Text = "";
            previewLine.FitToMaxWidth(0);
            SetVisibility(previewLine, false);
            row.HorizontalAlignment = HorizontalAlignment.Center;
            left.HorizontalAlignment = HorizontalAlignment.Center;
            previewLine.Margin = new Thickness(0);
            root.Padding = new Thickness(0, 4, 0, 4);
            SetTargetWidth(accessibleMiniWidthDip, snapWidth);
            return;
        }

        SetVisibility(previewLine, true);
        row.HorizontalAlignment = HorizontalAlignment.Stretch;
        left.HorizontalAlignment = HorizontalAlignment.Left;
        root.Padding = new Thickness(12, 4, 13, 4);

        left.Measure(Unbounded);
        double leftWidth = Math.Ceiling(left.DesiredSize.Width);
        double gap = leftWidth > 0 ? 7 : 0;
        previewLine.Margin = new Thickness(gap, 0, 0, 0);

        double borderWidth = (accessibility.HighContrast ? 1.5 : 1) * 2;
        double chromeWidth = borderWidth + 12 + 13 + leftWidth + gap;
        double maxTextViewport = Math.Max(32, accessibleMaxWidthDip - chromeWidth);

        previewLine.Text = displayText;
        var (fittedWidth, truncated) = previewLine.FitToMaxWidth(maxTextViewport);
        double desiredCapsuleWidth = truncated
            ? accessibleMaxWidthDip
            : Math.Clamp(chromeWidth + Math.Ceiling(fittedWidth) + 2, accessibleMiniWidthDip, accessibleMaxWidthDip);
        SetTargetWidth(desiredCapsuleWidth, snapWidth);
    }

    private void SetTargetWidth(double nextTargetDip, bool snap)
    {
        double clamped = Math.Clamp(nextTargetDip, accessibleMiniWidthDip, accessibleMaxWidthDip);
        if (snap || !AnimationsAllowed || Math.Abs(clamped - currentWidthDip) <= 0.35)
        {
            animatingWidth = false;
            targetWidthDip = currentWidthDip = widthStartDip = clamped;
            widthElapsedSec = WidthDurationSec;
            if (Math.Abs(root.Width - currentWidthDip) > 0.05) root.Width = currentWidthDip;
            return;
        }
        if (Math.Abs(clamped - targetWidthDip) <= 0.25 && animatingWidth) return;
        widthStartDip = currentWidthDip;
        targetWidthDip = clamped;
        widthElapsedSec = 0;
        animatingWidth = true;
        EnsureFrameLoop();
    }

    private void StartEntrance(bool resumeFromCurrent = false)
    {
        exiting = false;
        if (!AnimationsAllowed)
        {
            entering = false;
            entranceElapsedSec = 1;
            root.Opacity = 1;
            capsuleTransform.ScaleX = capsuleTransform.ScaleY = 1;
            capsuleTransform.TranslateY = 0;
            return;
        }
        entering = true;
        entranceElapsedSec = resumeFromCurrent ? EntranceDurationSec * 0.35 : 0;
        if (!resumeFromCurrent)
        {
            root.Opacity = 0;
            capsuleTransform.ScaleX = capsuleTransform.ScaleY = 0.88;
            capsuleTransform.TranslateY = 5;
        }
        EnsureFrameLoop();
    }

    private void FadeAndHide()
    {
        if (closed || persistentWarning.Length > 0 || !dismissPending) return;
        if (!AnimationsAllowed)
        {
            HideOverlay();
            return;
        }
        entering = false;
        exiting = true;
        exitElapsedSec = 0;
        EnsureFrameLoop();
    }

    private void CancelExit()
    {
        if (!exiting && !entering)
        {
            root.Opacity = 1;
            capsuleTransform.ScaleX = capsuleTransform.ScaleY = 1;
            capsuleTransform.TranslateY = 0;
            return;
        }
        if (exiting)
        {
            exiting = false;
            exitElapsedSec = 0;
            root.Opacity = 1;
            capsuleTransform.ScaleX = capsuleTransform.ScaleY = 1;
            capsuleTransform.TranslateY = 0;
        }
    }

    private void EnsureFrameLoop()
    {
        if (closed || frameLoopAttached) return;
        frameLoopAttached = true;
        lastFrameTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRenderingFrame;
    }

    private void DetachFrameLoop()
    {
        if (!frameLoopAttached) return;
        frameLoopAttached = false;
        CompositionTarget.Rendering -= OnRenderingFrame;
    }

    private void OnRenderingFrame(object? sender, object args)
    {
        if (closed || !AppWindow.IsVisible)
        {
            DetachFrameLoop();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - lastFrameTimestamp) / (double)Stopwatch.Frequency, 0.001, 0.05);
        lastFrameTimestamp = now;
        bool keepAlive = false;

        // 1. Entrance pop-in animation (140 ms CubicOut).
        if (entering)
        {
            entranceElapsedSec += dt;
            double t = Math.Clamp(entranceElapsedSec / EntranceDurationSec, 0, 1);
            double ease = 1 - Math.Pow(1 - t, 3);
            root.Opacity = ease;
            double scale = 0.88 + 0.12 * ease;
            capsuleTransform.ScaleX = capsuleTransform.ScaleY = scale;
            capsuleTransform.TranslateY = 5 * (1 - ease);
            if (t >= 1)
            {
                entering = false;
                root.Opacity = 1;
                capsuleTransform.ScaleX = capsuleTransform.ScaleY = 1;
                capsuleTransform.TranslateY = 0;
            }
            else keepAlive = true;
        }

        // 2. Exit micro-shrink & fade-out animation (160 ms CubicIn).
        if (exiting)
        {
            exitElapsedSec += dt;
            double t = Math.Clamp(exitElapsedSec / ExitDurationSec, 0, 1);
            double ease = t * t * (3 - 2 * t);
            root.Opacity = 1 - ease;
            double scale = 1 - 0.10 * ease;
            capsuleTransform.ScaleX = capsuleTransform.ScaleY = scale;
            capsuleTransform.TranslateY = 4 * ease;
            if (t >= 1)
            {
                exiting = false;
                HideOverlay();
                root.Opacity = 1;
                capsuleTransform.ScaleX = capsuleTransform.ScaleY = 1;
                capsuleTransform.TranslateY = 0;
                DetachFrameLoop();
                return;
            }
            keepAlive = true;
        }

        // 3. Smooth retargetable CubicOut width transition (160 ms, centered on screen).
        if (animatingWidth)
        {
            widthElapsedSec += dt;
            double t = Math.Clamp(widthElapsedSec / WidthDurationSec, 0, 1);
            double ease = 1 - Math.Pow(1 - t, 3);
            currentWidthDip = widthStartDip + (targetWidthDip - widthStartDip) * ease;
            if (t >= 1 || Math.Abs(targetWidthDip - currentWidthDip) <= 0.15)
            {
                animatingWidth = false;
                currentWidthDip = targetWidthDip;
            }
            else keepAlive = true;
            root.Width = currentWidthDip;
        }
        else if (Math.Abs(root.Width - targetWidthDip) > 0.05)
        {
            currentWidthDip = targetWidthDip;
            root.Width = targetWidthDip;
        }

        // 4. Smooth attack/release voice waveform bars + gentle live breathing while listening.
        if (barsVisible && (meterRecording || smoothedMeter > 0.004))
        {
            double rate = targetMeter > smoothedMeter ? MeterAttackRate : MeterReleaseRate;
            smoothedMeter += (targetMeter - smoothedMeter) * (1 - Math.Exp(-rate * dt));
            if (!meterRecording && smoothedMeter <= 0.004) smoothedMeter = 0;
            wavePhaseSec += dt;
            ApplyWaveHeights(smoothedMeter, meterRecording, wavePhaseSec);
            if (meterRecording || smoothedMeter > 0.004) keepAlive = true;
        }

        if (!keepAlive) DetachFrameLoop();
    }

    private void ApplyWaveHeights(double level, bool recording, double phaseSec)
    {
        for (int i = 0; i < levels.Length; i++)
        {
            double height;
            double opacity;
            if (!recording && level <= 0.004)
            {
                height = RestingHeights[i];
                opacity = .42;
            }
            else
            {
                // Subtle traveling wave while listening at low volume; vigorous voice modulation when speaking.
                double breathe = recording && AnimationsAllowed
                    ? 0.5 + 0.5 * Math.Sin(phaseSec * 5.2 - i * 0.85)
                    : 0;
                double ripple = AnimationsAllowed && level > 0.02
                    ? 0.82 + 0.18 * Math.Sin(phaseSec * 14.0 + i * 1.35)
                    : 1.0;
                double idleHeight = RestingHeights[i] + 2.0 * breathe * BarSilhouette[i];
                double voiceHeight = 3.5 + 13.0 * level * BarSilhouette[i] * ripple;
                height = Math.Clamp(Math.Max(idleHeight, voiceHeight), 3.0, 16.5);
                opacity = recording ? Math.Clamp(.60 + .12 * breathe + .36 * level, .55, 1.0) : .42;
            }
            if (Math.Abs(levels[i].Height - height) > 0.08) levels[i].Height = height;
            if (Math.Abs(levels[i].Opacity - opacity) > 0.02) levels[i].Opacity = opacity;
        }
    }

    private static void SetVisibility(UIElement element, bool visible)
    {
        var desired = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != desired) element.Visibility = desired;
    }

    private void UpdateAccessibleName()
    {
        var key = (currentStatus, previewSource, persistentWarning);
        if (key == lastAccessibleKey) return;
        lastAccessibleKey = key;
        var builder = new System.Text.StringBuilder("语音识别");
        if (currentStatus.Length > 0) builder.Append('，').Append(currentStatus);
        if (previewSource.Length > 0) builder.Append('，').Append(previewSource);
        if (persistentWarning.Length > 0) builder.Append('，').Append(persistentWarning);
        AutomationProperties.SetName(root, builder.ToString());
    }

    private void HideOverlay()
    {
        DetachFrameLoop();
        entering = exiting = false;
        topmost.Stop();
        AppWindow.Hide();
    }

    private void SystemAppearanceChanged(UISettings sender, object args) => QueueAppearanceUpdate();

    private void QueueAppearanceUpdate()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            ApplyAccessibility();
            Position(force: true);
            RefreshCapsulePresentation(snapWidth: true);
        });
    }

    private void ApplyAccessibility()
    {
        // Respect the Windows text-size setting while retaining a single compact row.
        double textScale = Math.Clamp(uiSettings.TextScaleFactor, 1, 2.25);
        double widthScale = Math.Min(textScale, 1.5);
        accessibleMiniWidthDip = Math.Round(MiniWidthDip * widthScale);
        accessibleMaxWidthDip = Math.Round(MaxWidthDip * widthScale);
        accessibleHeightDip = HeightDip + Math.Ceiling(17 * textScale) - 17;
        root.Height = accessibleHeightDip;
        root.CornerRadius = new CornerRadius(accessibleHeightDip / 2);

        bool highContrast = accessibility.HighContrast;
        var foreground = highContrast ? new SolidColorBrush(uiSettings.GetColorValue(UIColorType.Foreground))
            : DefaultForegroundBrush;
        capsule.UpdateAppearance(true, highContrast, foreground.Color);
        title.Foreground = preview.Foreground = foreground;
        previewLine.InvalidateTextMetrics();
        warning.Foreground = highContrast ? foreground : DefaultWarningBrush;
        if (highContrast) completion.Foreground = foreground;
        var barBrush = highContrast ? foreground : DefaultAccentBrush;
        foreach (var bar in levels) bar.Background = barBrush;
        currentWidthDip = Math.Clamp(currentWidthDip, accessibleMiniWidthDip, accessibleMaxWidthDip);
    }

    private void Position(bool force = false)
    {
        if (closed || positioning || targetMonitor == IntPtr.Zero) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(targetMonitor, ref info))
        {
            targetMonitor = MonitorFromWindow(GetForegroundWindow(), 2);
            if (!GetMonitorInfo(targetMonitor, ref info)) return;
        }
        if (!force && targetMonitor == positionedMonitor &&
            accessibleMaxWidthDip == positionedWidthDip && accessibleHeightDip == positionedHeightDip &&
            info.Work.Left == positionedWork.Left && info.Work.Top == positionedWork.Top &&
            info.Work.Right == positionedWork.Right && info.Work.Bottom == positionedWork.Bottom)
            return;

        positioning = true;
        try
        {
            // Move first so GetDpiForWindow reflects the target display. Native
            // work-area coordinates correctly preserve negative monitor origins.
            if (MonitorFromWindow(hwnd, 2) != targetMonitor)
                SetWindowPos(hwnd, IntPtr.Zero, info.Work.Left + 8, info.Work.Top + 8, 0, 0, 0x0015);
            uint dpi = GetDpiForWindow(hwnd);
            double scale = (dpi == 0 ? 96 : dpi) / 96.0;
            int workWidth = Math.Max(1, info.Work.Right - info.Work.Left);
            int workHeight = Math.Max(1, info.Work.Bottom - info.Work.Top);
            // Fixed max-width transparent canvas so inner capsule width animations
            // never invoke SetWindowPos or reallocate the DWM window surface.
            int width = Math.Min((int)Math.Round((accessibleMaxWidthDip + 2 * ShadowPaddingDip) * scale), Math.Max(1, workWidth - (int)Math.Round(32 * scale)));
            int height = Math.Min((int)Math.Round((accessibleHeightDip + 2 * ShadowPaddingDip) * scale), workHeight);
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, width, height, 0x0012);
            if (GetWindowRect(hwnd, out var actual))
            {
                width = actual.Right - actual.Left;
                height = actual.Bottom - actual.Top;
            }
            int leftPos = info.Work.Left + (workWidth - width) / 2;
            int topPos = Math.Max(info.Work.Top, info.Work.Bottom - height - (int)Math.Round((BottomMarginDip - ShadowPaddingDip) * scale));
            SetWindowPos(hwnd, new IntPtr(-1), leftPos, topPos, 0, 0, 0x0011);
            positionedMonitor = targetMonitor;
            positionedWork = info.Work;
            positionedWidthDip = accessibleMaxWidthDip;
            positionedHeightDip = accessibleHeightDip;
        }
        finally { positioning = false; }
    }

    private IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data)
    {
        if (message == 0x0021) return new IntPtr(3); // WM_MOUSEACTIVATE: MA_NOACTIVATE
        if (message == 0x0084) return new IntPtr(-1); // WM_NCHITTEST: HTTRANSPARENT
        var result = DefSubclassProc(window, message, wParam, lParam);
        if (!closed && message is 0x02E0 or 0x007E or 0x001A or 0x0015 or 0x031A && !repositionQueued)
        {
            // Let WinUI process DPI/theme messages before restoring the bottom
            // centre. WM_SYSCOLORCHANGE also signals native high-contrast changes.
            repositionQueued = true;
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                repositionQueued = false;
                if (closed) return;
                ApplyAccessibility();
                Position(force: true);
                RefreshCapsulePresentation(snapWidth: true);
            })) repositionQueued = false;
        }
        return result;
    }

    private static SolidColorBrush Brush(byte r, byte g, byte b) => new(Windows.UI.Color.FromArgb(255, r, g, b));
    private static TextBlock Label(string name, double size, SolidColorBrush foreground)
    {
        var label = new TextBlock
        {
            Name = name, FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI"),
            FontSize = size, Foreground = foreground, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap, MaxLines = 1, IsTextSelectionEnabled = false
        };
        if (name.Length > 0) AutomationProperties.SetAutomationId(label, name);
        return label;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
