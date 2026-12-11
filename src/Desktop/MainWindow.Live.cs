using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Desktop;

public partial class MainWindow
{
    private TranscriptSnapshot? lastSnapshot;
    private bool updatingDictation;

    private AppSettings? helpSettings;
    private (string Phase, CaptureState? Stage, bool Enabled, bool Dictation, bool Busy, TrayMenuWindow? Tray)? displayedControls;
    private (bool Available, string Status, int Failed)? displayedMemory;

    private void RefreshLiveState()
    {
        var settings = controller.Settings;
        if (!ReferenceEquals(helpSettings, settings))
        {
            helpSettings = settings;
            RefreshInputHelp(settings);
        }
        bool recordingBusy = ptt?.Busy == true;
        bool enabled = ptt?.Enabled == true;
        bool busy = ManagementBusy;
        string phase = ptt == null ? "快捷键未启动" : UiPresentation.Phase(lastSnapshot, recordingBusy, enabled, settings.DictationOnly);
        var controls = (phase, lastSnapshot?.State, enabled, settings.DictationOnly, busy, trayMenu);
        var memory = (controller.MemoryAvailable, controller.MemoryStatus, controller.FailedSaveCount);
        if (tray != null && (displayedControls != controls || displayedMemory != memory))
        {
            tray.Text = memory.FailedSaveCount > 0 ? "语音输入法 · 有内容未保存" : "语音输入法 · " + phase;
        }
        if (displayedControls != controls)
        {
            displayedControls = controls;
            StateLabel.Text = phase;
            RecordStageText.Text = lastSnapshot?.State switch { CaptureState.Connecting => "麦克风 / 连接", CaptureState.Recording => "实时识别", CaptureState.Draining => "正在收齐尾句", _ => "本轮识别预览" };
            updatingDictation = true;
            DictationOnlyBox.IsChecked = settings.DictationOnly;
            DictationOnlyBox.IsEnabled = !busy;
            trayMenu?.SetState(enabled, settings.DictationOnly, !busy);
            updatingDictation = false;
            RetrySaveButton.IsEnabled = !busy;
        }
        if (displayedMemory != memory)
        {
            displayedMemory = memory;
            string warning = UiPresentation.SaveWarning(memory.MemoryAvailable, memory.MemoryStatus, memory.FailedSaveCount);
            SaveWarningText.Text = warning;
            SaveWarningPanel.Visibility = warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryTab.IsEnabled = VocabularyTab.IsEnabled = memory.MemoryAvailable;
            ToolTipService.SetToolTip(HistoryTab, memory.MemoryAvailable ? null : memory.MemoryStatus);
            ToolTipService.SetToolTip(VocabularyTab, memory.MemoryAvailable ? null : memory.MemoryStatus);
            overlay.SetPersistentWarning(memory.FailedSaveCount > 0 ? $"{memory.FailedSaveCount} 项保存失败。请打开管理窗口重试保存，或先复制正文。" : "");
        }
        bool captureActive = recordingBusy && lastSnapshot?.State is CaptureState.Recording or CaptureState.Connecting;
        float meter = captureActive || microphoneTesting ? Volatile.Read(ref level) : 0;
        if (AppWindow.IsVisible && MicLevel.Value != meter) MicLevel.Value = meter;
        if (overlay.AppWindow.IsVisible && !voicePreview.IsCompleted) overlay.SetMeter(meter, captureActive);
    }

    private void RefreshInputHelp(AppSettings settings)
    {
        string key = UiPresentation.HotkeyName(settings.Hotkey);
        string delivery = settings.DictationOnly ? "完成后自动复制正文，可在目标输入框按 Ctrl+V。"
            : settings.DirectInput ? "松开后优先在原窗口的光标处直接输入；需要时使用整段粘贴。"
            : "松开后把正文复制到剪贴板，再粘贴到原窗口的光标处。";
        HotkeyHint.Text = settings.DictationOnly ? $"按住 {key} 听写 · 完成后复制正文" : $"按住 {key} 说话 · 松开后输入";
        UsageHelp.Text = "1. 在设置中填写百炼 Key。全文润色和智能领域词库使用 DeepSeek Key。\n"
            + $"2. 按住 {key} 说话，松开结束。{delivery}\n"
            + "3. 找不到可靠输入位置时，会尝试复制本轮正文。浮窗提示已复制后，可自行粘贴；也可从托盘复制当前正文。\n"
            + "4. 在设置中启用“智能领域词库”，可让 DeepSeek 根据允许学习的听写历史推测易错词，供后续识别参考。\n"
            + "5. 松手等待时，回车跳过语音复核及润色，Esc 取消本轮输入。在同一窗口内点击或滚动，可继续听写。";
    }

    private async Task SetDictationMode(bool enabled)
    {
        try
        {
            EnsureIdle();savingSettings = true;
            await controller.SaveSettingsAsync(controller.Settings with { DictationOnly = enabled }, controller.Keys);
            StatusText.Text = enabled ? "仅听写模式已开启：按住说话键，完成后自动复制正文。" : controller.Settings.DirectInput ? "已开启自动输入，识别完成后优先直接输入到光标处。" : "已开启整段粘贴，识别完成后通过剪贴板上屏。";
        }
        finally { savingSettings = false; displayedControls = null; RefreshLiveState(); }
    }

    private async void DictationMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || updatingDictation) return;
        bool enabled = DictationOnlyBox.IsChecked == true;
        await Safe(() => SetDictationMode(enabled));
    }
}
