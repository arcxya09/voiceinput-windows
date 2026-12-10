namespace RealtimeTranscription.Core;

public readonly record struct AutoUpdateSnapshot(
    bool AutoInstallEnabled,
    bool UpdateSupported,
    bool HasDownloadedUpdate,
    bool UpdateBusy,
    bool UpdateInstalling,
    bool AutoInstallPaused,
    bool AutoInstallFailedBefore,
    bool ShuttingDown,
    bool ManagementBusy,
    bool VoiceTurnActive,
    bool TrayMenuOpen,
    bool HasUnsavedSettings,
    bool WindowVisible,
    bool WindowMinimized,
    bool WindowForeground,
    TimeSpan? SinceLastVoiceActivity,
    TimeSpan SinceWindowUnfocused,
    TimeSpan SystemInputIdle);

/// <summary>
/// Zero-click background update decision policy.
/// Allows silent installation and automatic restart whenever VoiceInput is idle in the tray,
/// minimized, or unfocused in the background—without waiting for global keyboard/mouse silence—
/// while protecting active voice turns, post-delivery edit/retry learning, and unsaved settings.
/// </summary>
public static class AutoUpdatePolicy
{
    public static readonly TimeSpan PeriodicCheckInterval = TimeSpan.FromHours(2);
    public static readonly TimeSpan VoiceIdleGrace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan UnfocusedWindowGrace = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ForegroundInputIdle = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1)
    ];

    public static TimeSpan NextCheckDelay(int consecutiveFailures) =>
        consecutiveFailures <= 0
            ? PeriodicCheckInterval
            : RetryDelays[Math.Min(consecutiveFailures - 1, RetryDelays.Length - 1)];

    public static bool CanAutoInstall(in AutoUpdateSnapshot state)
    {
        if (!state.AutoInstallEnabled || !state.UpdateSupported || !state.HasDownloadedUpdate) return false;
        if (state.UpdateBusy || state.UpdateInstalling || state.AutoInstallPaused || state.AutoInstallFailedBefore || state.ShuttingDown) return false;
        if (state.ManagementBusy || state.VoiceTurnActive || state.TrayMenuOpen || state.HasUnsavedSettings) return false;
        if (state.SinceLastVoiceActivity is { } sinceVoice && sinceVoice < VoiceIdleGrace) return false;
        if (!state.WindowVisible || state.WindowMinimized) return true;
        if (state.WindowForeground) return state.SystemInputIdle >= ForegroundInputIdle;
        return state.SinceWindowUnfocused >= UnfocusedWindowGrace;
    }
}
