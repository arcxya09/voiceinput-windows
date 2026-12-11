using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using RealtimeTranscription.Core;
using RealtimeTranscription.Infrastructure;
using RealtimeTranscription.Desktop.Input;
using Forms=System.Windows.Forms;
namespace RealtimeTranscription.Desktop;
public partial class MainWindow : Window
{
    private readonly AppController controller;
    private readonly VoiceOverlay overlay=new();
    private static readonly TimeSpan RecordingRenderInterval = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan VisibleRenderInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TrayRenderInterval = TimeSpan.FromSeconds(1);
    private readonly DispatcherTimer render = new() { Interval = VisibleRenderInterval };
    internal TimeSpan RenderInterval => render.Interval;
    private PushToTalkService? ptt;
    private Forms.NotifyIcon? tray;
    private TrayMenuWindow? trayMenu;
    private System.Drawing.Icon? trayIcon;
    private DeviceWatcher? devices;
    private TranscriptSnapshot? pending, deferredMainSnapshot;
    private bool? displayedManagementBusy;
    private CancellationTokenSource? search;
    private bool ready,updating,closed,shuttingDown,microphoneTesting,settingsFormLoaded;
    internal bool IsShuttingDown => Volatile.Read(ref shuttingDown) || Volatile.Read(ref closed);
    private bool savingSettings,changingProject,changingLearning,updatingLearning,testingConnection,extractingCurrent;
    private int managementOperations;
    private bool ManagementOperationBusy=>Volatile.Read(ref managementOperations)>0||Dialogs.IsOpen||pickerOpen||correctionBusy||extractingHistory||extractingCurrent||generatingTerms||importingGenerated||testingPrompt||testingConnection||microphoneTesting||savingSettings||changingProject||changingLearning;
    private bool ManagementBusy=>ManagementOperationBusy||ptt?.Busy==true;
    private float level;
    public string CurrentProject=>controller.Settings.ProjectId;
    public MainWindow(AppController controller)
    {
        this.controller=controller;InitializeComponent();
        VersionInfo.Text = $"版本 {DisplayVersion} · Windows x64 · Key 和本地文本通过当前 Windows 用户加密保存。";
        controller.Updated+=snapshot=>Volatile.Write(ref pending,snapshot);
        controller.TermsUpdated += () => UI(() => { if (VocabularyVisible) RefreshTerms(); });
        controller.Level += v => Volatile.Write(ref level, v);
        controller.Message+=m=>UI(()=>StatusText.Text=m);
        controller.CorrectionsUpdated += () => UI(() => { if (VocabularyVisible) _ = Safe(RefreshCorrections); });
        controller.Extracting+=v=>UI(()=>{extractingCurrent=v;ExtractButton.IsEnabled=!v;AllHistoryButton.IsEnabled=HistoryExtractAllButton.IsEnabled=!v;ExtractButton.Content=v?"正在整理…":"整理当前会话词条";});
        AppWindow.Changed += (_, change) =>
        {
            if (!change.DidVisibilityChange || closed) return;
            if (AppWindow.IsVisible)
            {
                MarkWindowFocused();
                RefreshLogStatus();
                if (Interlocked.Exchange(ref deferredMainSnapshot, null) is { } deferred)
                    ApplySnapshotToMainWindow(deferred);
            }
            UpdateRenderInterval();
            RefreshVisibleVocabulary();
        };
        render.Tick+=(_,_)=>Render();render.Start();AppWindow.Closing+=ClosingWindow;
        ConfigureWindow();InitializeStartupSettings();
        SystemEvents.PowerModeChanged+=PowerChanged;SystemEvents.SessionSwitch+=SessionChanged;
    }
    private void UI(Action fn){if(!IsShuttingDown)DispatcherQueue.TryEnqueue(()=>{if(!IsShuttingDown)fn();});}
    public async void Ready()
    {
        try
        {
            controller.Log.Write("Application","ReadyStarted");
            CreateTray();
            try{await FillSettings();}catch(Exception e){controller.Log.Write("UI","LoadSettingsFailed",exception:e);StatusText.Text=AppController.SafeError(e);}
            ProjectsRefresh();
            RefreshVisibleVocabulary();
            ptt=new(controller){CanStart=CanStartVoiceTurn};
            ConnectPreviewEvents(ptt);
            await ptt.InitializeAsync();
            devices=new DeviceWatcher((id,role)=>
            {
                if (!ptt.Busy || !controller.RecordingDeviceChanged(id,role)) return;
                ptt.Cancel("麦克风设备已变化，本轮停止，确认文字可复制。");
                controller.RequestStopCapture();
            },controller.Log);
            ready=true;
            controller.Log.Write("Application","ReadyCompleted");
            CompleteStartupPresentation();
            pending=await controller.SnapshotAsync();
            InitializeUpdates();
        }
        catch(Exception e){controller.Log.Write("Application","ReadyFailed",exception:e);ready=true;StatusText.Text=AppController.SafeError(e);if(Program.IsStartupLaunch)NotifyStartupError(AppController.SafeError(e));else await Dialogs.MessageAsync(this,"启动",AppController.SafeError(e));}
    }
    private void UpdateRenderInterval()
    {
        bool turnActive = ptt?.Busy == true || (voicePreview.TurnId != null && !voicePreview.IsCompleted);
        var interval = turnActive || microphoneTesting ? RecordingRenderInterval
            : AppWindow.IsVisible ? VisibleRenderInterval : TrayRenderInterval;
        if (render.Interval == interval) return;
        bool running = render.IsEnabled;
        if (running) render.Stop();
        render.Interval = interval;
        if (running) render.Start();
    }

    private void Render()
    {
        if (IsShuttingDown) return;
        UpdateRenderInterval();
        bool windowVisible = AppWindow.IsVisible;
        bool busy = ManagementBusy;
        if(ptt?.Busy==true||(voicePreview.TurnId!=null&&!voicePreview.IsCompleted))MarkVoiceActivity();
        if (displayedManagementBusy != busy)
        {
            displayedManagementBusy = busy;
            ProjectBox.IsEnabled = !busy;
            SaveSettingsButton.IsEnabled = TestBailianButton.IsEnabled = TestDeepSeekButton.IsEnabled = !busy;
            RefreshSelectionActions();
            SessionLearningBox.IsEnabled = !busy && SessionLearningBox.Tag is string;
        }
        if (windowVisible) RefreshLogStatus();
        var s=Interlocked.Exchange(ref pending,null);if(s!=null)lastSnapshot=s;RefreshLiveState();if(s==null)return;
        if (StatusText.Text != s.Status) StatusText.Text = s.Status;
        if (windowVisible)
        {
            deferredMainSnapshot = null;
            ApplySnapshotToMainWindow(s);
        }
        else deferredMainSnapshot = s;
        RefreshPreview(s);
    }

    private void ApplySnapshotToMainWindow(TranscriptSnapshot s)
    {
        string body=TranscriptText.Render(s);if(!SameDisplayedText(OutputBox.Text,body)){bool follow=IsAtTranscriptEnd(OutputBox);OutputBox.Text=body;if(follow)ScrollTranscriptToEnd(OutputBox);}
        string preview=BuildPartialPreview(s.Segments);
        if(!SameDisplayedText(PreviewBox.Text,preview)){bool follow=IsAtTranscriptEnd(PreviewBox);PreviewBox.Text=preview;if(follow)ScrollTranscriptToEnd(PreviewBox);}
        string bodyCount=$"本轮正文 · {JsonCodec.Count(body)} 字";if(BodyCount.Text!=bodyCount)BodyCount.Text=bodyCount;
        if(StatusText.Text!=s.Status)StatusText.Text=s.Status;
        string lexiconStatus=s.Session is {} session?$"本轮热词 {session.Hotwords.Count}/{session.EligibleHotwordCount} · {HotwordStateText(session.HotwordState)} · 保护词 {session.ProtectedTermCount} · 纠正 {session.AppliedCorrectionCount} 处":"尚无本轮词库记录";
        if(LexiconLiveStatus.Text!=lexiconStatus)LexiconLiveStatus.Text=lexiconStatus;
        int unresolved=0;for(int i=0;i<s.Segments.Count;i++)if(s.Segments[i].AsrState==AsrState.Unresolved)unresolved++;
        string saveText=$"待润色 {s.Pending} · 未确认 {unresolved} · 未保存 {s.Unsaved} · {s.Session?.DeliveryReason}";
        if(SaveLabel.Text!=saveText)SaveLabel.Text=saveText;
        updatingLearning=true;
        SessionLearningBox.Tag=s.Session?.Id;SessionLearningBox.IsChecked=s.Session?.AllowLearning==true;SessionLearningBox.IsEnabled=s.Session!=null&&!ManagementBusy;
        updatingLearning=false;
    }

    private static string BuildPartialPreview(IReadOnlyList<SegmentData> segments)
    {
        StringBuilder? builder = null;
        string? single = null;
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.AsrState != AsrState.Partial) continue;
            if (single == null && builder == null) single = seg.PartialText;
            else
            {
                builder ??= new StringBuilder(single!).Append(' ');
                if (single != null) single = null;
                else builder.Append(' ');
                builder.Append(seg.PartialText);
            }
        }
        return builder?.ToString() ?? single ?? "";
    }
    private void CreateTray()
    {
        using(var embedded=new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory,"Assets","AppIcon.ico"),32,32))trayIcon=(System.Drawing.Icon)embedded.Clone();
        trayMenu=new TrayMenuWindow(command=>Safe(async()=>
        {
            switch(command)
            {
                case TrayMenuCommand.OpenManager: OpenManager(); break;
                case TrayMenuCommand.ToggleEnabled: ptt?.SetEnabled(ptt?.Enabled!=true); break;
                case TrayMenuCommand.ToggleDictation: await SetDictationMode(!controller.Settings.DictationOnly); break;
                case TrayMenuCommand.Copy: await CopyCurrent(); break;
                case TrayMenuCommand.Settings: OpenManager(); ShowPage(3); break;
                // Not awaited: a download can take minutes and the tray menu stays locked while a command runs.
                case TrayMenuCommand.CheckUpdate: OpenManager(); ShowSettings(UpdateSettingsTab); _ = CheckUpdatesAsync(false); break;
                case TrayMenuCommand.InstallUpdate: await InstallUpdateAsync(false); break;
                case TrayMenuCommand.Exit: if(!await InstallUpdateOnExitAsync())await RequestExitAsync(true); break;
            }
        }));
        tray=new Forms.NotifyIcon{Icon=trayIcon,Text="语音输入法 · 按住说话",Visible=true};
        tray.MouseUp+=(_,args)=>
        {
            if(args.Button==Forms.MouseButtons.Left)
            {
                UI(()=>{if(shuttingDown)return;trayMenu.HideMenu();OpenManager();});
                return;
            }
            if(args.Button!=Forms.MouseButtons.Right)return;
            UI(()=>
            {
                if(shuttingDown)return;
                if(Dialogs.IsOpen||pickerOpen){trayMenu.HideMenu();OpenManager();return;}
                trayMenu.SetState(ptt?.Enabled==true,controller.Settings.DictationOnly,!ManagementBusy);
                trayMenu.ShowAtCursor();
            });
        };
        tray.DoubleClick+=(_,_)=>UI(()=>{if(!shuttingDown){trayMenu.HideMenu();OpenManager();}});
        tray.BalloonTipClicked+=(_,_)=>UI(()=>UpdateBalloon_Clicked(null,EventArgs.Empty));
    }
    public void OpenManager(){if(IsShuttingDown)return;MarkWindowFocused();BringMainWindowToFront();}
    private void EnsureIdle(){if(Volatile.Read(ref managementOperations)>0)throw new InvalidOperationException("管理操作尚未完成，请稍候。");if(correctionBusy)throw new InvalidOperationException("纠错学习操作尚未完成，请稍候。");if(savingSettings||changingProject||changingLearning)throw new InvalidOperationException("设置或项目切换正在保存，请稍候。");if(extractingHistory)throw new InvalidOperationException("全部历史词条提取尚未结束，请先取消或等待完成。");if(generatingTerms||importingGenerated)throw new InvalidOperationException("词库生成或导入尚未结束，请稍候或先取消生成。");if(testingPrompt)throw new InvalidOperationException("提示词试用尚未结束，请稍候。");if(testingConnection)throw new InvalidOperationException("连接测试尚未结束，请稍候。");if(microphoneTesting)throw new InvalidOperationException("麦克风测试尚未结束，请稍候。");if(ptt?.Busy==true)throw new InvalidOperationException("当前输入尚未完成，请松开快捷键并等待结果后再操作。");}
    private async Task Safe(Func<Task> fn)
    {
        try { await fn(); }
        catch (OperationCanceledException)
        {
            controller.Log.Write("UI", "OperationCancelled");
            if (!IsShuttingDown) StatusText.Text = "操作已取消。";
        }
        catch (Exception e)
        {
            if (IsShuttingDown)
            {
                controller.Log.Write("UI", "ShutdownOperationIgnored", exception: e);
                return;
            }
            controller.Log.Write("UI", "OperationFailed", exception: e);
            if (!IsShuttingDown) await Dialogs.MessageAsync(this, "语音输入法", AppController.SafeError(e));
        }
    }
    internal bool CanStartVoiceTurn() => !ManagementOperationBusy && !updateInstalling && !Volatile.Read(ref shuttingDown)
        && Volatile.Read(ref trayMenu)?.IsOpen != true;
    private Task Manage(Func<Task> action) => Safe(() => RunManagementOperationAsync(action));
    internal async Task RunManagementOperationAsync(Func<Task> action)
    {
        EnsureIdle();
        Interlocked.Increment(ref managementOperations);
        try { Render(); await action(); }
        finally { Interlocked.Decrement(ref managementOperations); if (!closed && !shuttingDown) Render(); }
    }
    private void ProjectsRefresh(){updating=true;ProjectBox.ItemsSource=controller.Projects.ToArray();ProjectBox.SelectedValue=CurrentProject;updating=false;RefreshGeneratedMatches();}
    private async void Project_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||updating||ProjectBox.SelectedValue is not string id||id==CurrentProject)return;
        await Safe(async()=>
        {
            try{EnsureIdle();changingProject=true;await controller.ChangeProjectAsync(id);}
            finally{changingProject=false;if(!IsShuttingDown)ProjectsRefresh();}
        });
    }
    private async void SessionLearning_Changed(object sender,RoutedEventArgs e)
    {
        if(!ready||updatingLearning||SessionLearningBox.Tag is not string)return;
        bool allow=SessionLearningBox.IsChecked==true;
        await Safe(async()=>
        {
            try{EnsureIdle();changingLearning=true;await controller.SetSessionLearningAsync(allow);}
            finally{changingLearning=false;if(!IsShuttingDown)pending=await controller.SnapshotAsync();}
        });
    }
    private async void NewProject_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{string? name=await Dialogs.AskAsync(this,"新建项目","项目名称");if(name!=null){await controller.CreateProjectAsync(name);ProjectsRefresh();}});
    private void Start_Click(object sender,RoutedEventArgs e){if(ptt==null){StatusText.Text="快捷键未启动，请检查启动提示后重新打开程序。";return;}ptt.SetEnabled(true);StatusText.Text=controller.Settings.DictationOnly?"请按住说话键听写，完成后自动复制正文。":"请在其他应用的文本框中按住说话键。";}
    private void Pause_Click(object sender,RoutedEventArgs e)=>ptt?.SetEnabled(false);
    private void Stop_Click(object sender,RoutedEventArgs e)=>ptt?.Cancel();
    private async void Paragraph_Click(object sender,RoutedEventArgs e)=>await Safe(()=>controller.ParagraphAsync());
    private async void Review_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{await Dialogs.ReviewAsync(this,controller);});
    private async Task ClipboardAsync(string text)
    {
        if(text.Length==0){StatusText.Text="当前没有可复制的正文。";return;}
        var copy = await TextDelivery.CopyAsync(text, () => !Volatile.Read(ref shuttingDown), CancellationToken.None, manual:true);
        controller.Log.Write("UI", "ManualCopyCompleted", fields:new Dictionary<string, object?>
        {
            ["State"] = copy.State, ["Diagnostic"] = copy.Diagnostic
        });
        StatusText.Text = copy.Message;
        if (copy.State != "Copied" && !AppWindow.IsVisible && !shuttingDown)
        {
            updateBalloon = false;
            tray?.ShowBalloonTip(4000, "VoiceInput 复制失败", copy.Message, Forms.ToolTipIcon.Warning);
        }
    }
    private async Task CopyCurrent()=>await ClipboardAsync(TranscriptText.Render(await controller.SnapshotAsync()));
    private async void Copy_Click(object sender,RoutedEventArgs e)=>await Safe(CopyCurrent);
    private async void StopCopy_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>{ptt?.Cancel("已取消自动输入，将复制确认文字。");await ClipboardAsync(await controller.StopAndTextAsync());});
    private async Task ExportBody(string extension)
    {
        string text=TranscriptText.Render(await controller.SnapshotAsync());if(text.Length==0)throw new InvalidOperationException("当前没有可导出的正文。");
        var file=await PickSaveAsync("语音输入_"+DateTime.Now.ToString("yyyyMMdd_HHmmss")+extension,extension);
        if(file!=null){await File.WriteAllTextAsync(file,text,new UTF8Encoding(false));StatusText.Text="纯正文已导出。";}
    }
    private async void ExportTxt_Click(object sender,RoutedEventArgs e)=>await Safe(()=>ExportBody(".txt"));
    private async void ExportMd_Click(object sender,RoutedEventArgs e)=>await Safe(()=>ExportBody(".md"));
    private async void HistorySearch_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>
    {
        search?.Cancel();search=new();var current=search;string? project=AllProjects.IsChecked==true?null:CurrentProject;
        DateTimeOffset? since=HistoryDays.SelectedIndex switch{1=>DateTimeOffset.UtcNow.AddDays(-7),2=>DateTimeOffset.UtcNow.AddDays(-30),_=>null};HistoryStatus.Text="正在检索…";
        try
        {
            var hits=await controller.Repository.SearchAsync(project,HistoryQuery.Text.Trim(),since,current.Token);if(search!=current)return;
            string? selected=(HistoryGrid.SelectedItem as MemoryHit)?.Session.Id;
            HistoryGrid.ItemsSource=hits;HistoryGrid.SelectedItem=hits.FirstOrDefault(hit=>hit.Session.Id==selected);
            HistoryStatus.Text=$"找到 {hits.Count} 条记录"+(hits.Count==500?"（最多显示最近 500 条，请缩小筛选范围）":"");
        }
        catch(OperationCanceledException)when(current.IsCancellationRequested){if(search==current)HistoryStatus.Text="搜索已取消。";}
        catch{if(search==current)HistoryStatus.Text="搜索未完成，请检查错误提示后重试。";throw;}
        finally{if(search==current)search=null;current.Dispose();}
    });
    private void HistoryCancel_Click(object sender,RoutedEventArgs e)=>search?.Cancel();
    private async void HistoryOpen_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{var hit=ResolveListAction<MemoryHit>(HistoryGrid,e);if(hit==null)return;await controller.LoadSessionAsync(hit.Session);ProjectsRefresh();ShowPage(0);});
    private async void HistoryExport_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>
    {
        if(HistoryGrid.SelectedItem is not MemoryHit hit)return;var file=await PickSaveAsync("语音输入记录.json",".json");if(file==null)return;
        await controller.Repository.BarrierAsync();
        var latest=await controller.Repository.LoadSessionAsync(hit.Session.Id)??throw new InvalidOperationException("该历史记录已删除，请刷新列表。");
        await File.WriteAllTextAsync(file,JsonSerializer.Serialize(new{schemaVersion=3,session=latest.Session,segments=latest.Segments},new JsonSerializerOptions(JsonCodec.Options){WriteIndented=true}),new UTF8Encoding(false));
    });
    private async void HistoryDelete_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{if(HistoryGrid.SelectedItem is not MemoryHit hit)return;if(!await Dialogs.ConfirmAsync(this,"清除记忆","清除此记录及其派生词条来源？此操作不能撤销，外部文档不受影响。","清除"))return;await controller.DeleteSessionAsync(hit.Session);HistorySearch_Click(sender,e);});
    private void RefreshTerms()
    {
        if (TermsGrid == null || TermFilter == null) return;
        var settings = controller.Settings;
        bool learningReady = settings.SaveMemory && settings.AllowLearning && settings.DomainLexiconEnabled && controller.Keys.DeepSeekKey.Length > 0;
        DomainRefreshButton.Content = learningReady ? "更新领域词库" : "设置听写学习";
        string query = TermQuery.Text.Trim();
        var allTerms = controller.Terms;
        var items = allTerms.Where(t => (t.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                || t.PredictionHeardForm.Contains(query, StringComparison.OrdinalIgnoreCase)
                || t.Alias.Contains(query, StringComparison.OrdinalIgnoreCase)) && (TermFilter.SelectedIndex switch
                {
                    1 => t.State == TermState.Enabled,
                    2 => t.State == TermState.Candidate,
                    3 => t.State == TermState.Disabled,
                    4 => (t.Origin == "Predicted" && t.PredictionHeardForm.Length > 0) || t.Origin == "AutoTrial",
                    5 => !CompiledLexicon.IsTrialSandbox(t) && t.State != TermState.Disabled,
                    6 => CompiledLexicon.IsTrialSandbox(t),
                    _ => true
                }))
            .OrderByDescending(t => t.Pinned).ThenBy(t => CompiledLexicon.IsTrialSandbox(t)).ThenBy(t => t.State).ThenBy(t => t.Text).ToArray();
        var selected=TermsGrid.SelectedItems.Cast<TermData>().Select(t=>t.Id).ToHashSet();
        RefreshGeneratedMatches();TermsGrid.ItemsSource=items;
        foreach(var item in items)if(selected.Contains(item.Id))TermsGrid.SelectedItems.Add(item);
        RefreshSelectionActions();
        var projectTerms = allTerms.Where(t => t.Scope == CurrentProject).ToArray();
        int l1Count = projectTerms.Count(t => !CompiledLexicon.IsTrialSandbox(t));
        int l2Count = projectTerms.Count(CompiledLexicon.IsTrialSandbox);
        TermsCount.Text=$"显示 {items.Length} 个 · 本项目 L1 核心 {l1Count}/{CompiledLexicon.MaxL1CoreTerms} · L2 试用 {l2Count}/{CompiledLexicon.MaxL2TrialTerms} · 下轮热词 {controller.NextHotwords().Count}/{CompiledLexicon.MaxL0Hotwords} · "+(controller.Settings.DynamicLexicon?"衰减排序开启":"手动权重");
        if (HabitSummaryText != null)
        {
            HabitSummaryText.Text = controller.Settings.AdaptiveLearningEnabled
                ? "个人习惯画像：" + controller.HabitProfile.SummaryText
                : "个人习惯画像：无感自适应学习已关闭";
        }
    }
    private void TermFilter_Changed(object sender,RoutedEventArgs e){if(ready)RefreshTerms();}
    private async void TermAdd_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{var term=await Dialogs.EditTermAsync(this,new(){Scope=CurrentProject});if(term!=null)await controller.SaveTermAsync(term);});
    private async void TermEdit_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>
    {
        TermData? old=null;
        if(e is Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs doubleTap)
        {
            // In multiple-selection mode SelectedItem can refer to another row.
            // Resolve the actual item container without changing the batch selection.
            for(DependencyObject? source=doubleTap.OriginalSource as DependencyObject;
                source!=null&&source!=TermsGrid;
                source=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source))
            {
                if(source is ListViewItem item&&TermsGrid.IndexFromContainer(item)>=0&&item.Content is TermData hit)
                {old=hit;break;}
            }
            if(old==null)return; // Double-tapping empty list space must not edit a selected row.
            doubleTap.Handled=true;
        }
        else
        {
            if(TermsGrid.SelectedItems.Count!=1)
                throw new InvalidOperationException("请仅选择一个词条进行编辑。");
            old=TermsGrid.SelectedItems[0] as TermData;
        }
        if(old==null)return;
        var term=await Dialogs.EditTermAsync(this,old);
        if(term!=null)await controller.SaveTermAsync(term);
    });
    private async void TermConfirm_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{foreach(var term in TermsGrid.SelectedItems.Cast<TermData>().ToArray())await controller.SaveTermAsync(term with{State=TermState.Enabled});});
    private async void TermDisable_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{foreach(var term in TermsGrid.SelectedItems.Cast<TermData>().ToArray())await controller.SaveTermAsync(term with{State=TermState.Disabled});});
    private async void TermDelete_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{var selected=TermsGrid.SelectedItems.Cast<TermData>().ToArray();if(selected.Length==0)return;if(!await Dialogs.ConfirmAsync(this,"词库",$"删除并永久屏蔽选中的 {selected.Length} 个词条？（后续自动学习不会再次添加）","删除并屏蔽"))return;foreach(var term in selected)await controller.DeleteTermAsync(term);});
    private async void TermImport_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>
    {
        var file=await PickOpenAsync(".txt",".csv",".json");if(file==null)return;if(new FileInfo(file).Length>5*1024*1024)throw new ArgumentException("导入文件最多 5 MiB。");
        var terms=TermExchange.Parse(await File.ReadAllTextAsync(file),Path.GetExtension(file),CurrentProject);
        if(!await Dialogs.ConfirmAsync(this,"导入词库",$"已校验 {terms.Count} 个词条，将按文件状态导入；相同范围的重名项会跳过。","导入"))return;
        int count=await controller.ImportTermsAsync(terms);StatusText.Text=$"已导入 {count} 个词条，重复项未覆盖。";
    });
    private async void TermExport_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>{var file=await PickSaveAsync("个人词库.json",".json");if(file!=null)await File.WriteAllTextAsync(file,TermExchange.Export(controller.Terms),new UTF8Encoding(false));});
    private async void Extract_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{await controller.ExtractAsync();});
    private void ExtractCancel_Click(object sender,RoutedEventArgs e)=>controller.CancelExtraction();
    private async Task FillSettings()
    {
        var s=controller.Settings;BailianKeyBox.Password=controller.Keys.BailianKey;DeepSeekKeyBox.Password=controller.Keys.DeepSeekKey;WorkspaceBox.Text=s.WorkspaceId;RegionBox.SelectedIndex=s.Region=="cn-beijing"?0:1;LegacyBox.IsChecked=s.LegacyEndpoint;
        AutoCheckUpdateBox.IsChecked=s.AutoCheckUpdates;AutoDownloadUpdateBox.IsChecked=s.AutoDownloadUpdates;AutoInstallUpdateBox.IsChecked=s.AutoInstallUpdates;
        SmartPunctuationBox.IsChecked=s.SmartPunctuationEnabled;
        HighAccuracyBox.IsChecked=s.HighAccuracyEnabled;
        AdaptiveAsrBox.IsChecked=s.AdaptiveAsrEnabled;
        PolishPromptBox.Text=s.EffectivePolishPrompt;GenerationRequirementBox.Text=s.GenerationRequirement;GenerationCountBox.Text=s.GenerationCount.ToString();GenerationScopeBox.SelectedIndex=s.GenerationGlobal?1:0;
        PolishBox.IsChecked=s.PolishEnabled;FastDeliveryBox.IsChecked=s.PreferFastDelivery;DirectInputBox.IsChecked=s.DirectInput;PreviousBox.IsChecked=s.PreviousContext;MemoryBox.IsChecked=s.SaveMemory;LearningBox.IsChecked=s.AllowLearning;AdaptiveLearningBox.IsChecked=s.AdaptiveLearningEnabled;CorrectionLearningBox.IsChecked=s.LearnCorrections;UseTermsBox.IsChecked=s.UseLexicon;DynamicTermsBox.IsChecked=s.DynamicLexicon;AutoExtractBox.IsChecked=s.AutoExtract;DomainLexiconBox.IsChecked=s.DomainLexiconEnabled;AsrContextBox.IsChecked=s.AsrContext;
        GenerationMaxThinkingBox.IsChecked=s.GenerationMaxThinking;ParagraphBox.IsChecked=s.AutoParagraph;TrayBox.IsChecked=s.CloseToTray;RetentionBox.Text=s.RetentionDays?.ToString()??"";BudgetBox.Text=s.DailyExtractionTokens.ToString();SilenceBox.Text=s.SilenceMs.ToString();HoldBox.Text=s.HoldMs.ToString();MaxHoldBox.Text=s.MaxHoldSeconds.ToString();HotkeyBox.SelectedIndex=s.Hotkey switch{"F8"=>1,"F9"=>2,_=>0};await DevicesRefresh();settingsFormLoaded=true;
    }
    private async Task DevicesRefresh()
    {
        var list=await Task.Run(()=>AudioCapture.Devices(controller.Log));
        string selected=controller.Settings.DeviceId;
        // Keep the saved selection visible. Both the local test and real capture
        // now resolve this same ID, including the explicit default fallback.
        if(selected.Length>0&&!list.Any(x=>x.Id==selected))
            list.Add(new(selected,"已保存的麦克风不可用（保留此选择）"));
        DeviceBox.ItemsSource=list;DeviceBox.SelectedValue=selected;
    }
    private async void Devices_Click(object sender,RoutedEventArgs e)=>await Safe(DevicesRefresh);
    private async void TestMicrophone_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>
    {
        EnsureIdle();microphoneTesting=true;bool enabled=ptt?.Enabled==true;ptt?.SetEnabled(false);TestMicrophoneButton.IsEnabled=false;
        try
        {
            string id=DeviceBox.SelectedValue as string??"";
            StatusText.Text="本地麦克风测试：请说话，3 秒后结束。音频不会上传。";
            string result=await controller.TestMicrophoneAsync(id);
            StatusText.Text=result;await Dialogs.TextAsync(this,"麦克风测试",result+"\n\n"+controller.Diagnostic);
        }
        finally{microphoneTesting=false;if(!IsShuttingDown){TestMicrophoneButton.IsEnabled=true;if(enabled)ptt?.SetEnabled(true);}}
    });
    private async void Diagnostics_Click(object sender,RoutedEventArgs e)=>await Dialogs.TextAsync(this,"录音诊断（可复制）",controller.Diagnostic);

    private AppSettings ReadSettings()
    {
        int Parse(TextBox box,string name){if(!int.TryParse(box.Text.Trim(),out int value))throw new ArgumentException(name+"应为整数。");return value;}
        return controller.Settings with{SchemaVersion=AppSettings.CurrentSchemaVersion,AutoCheckUpdates=AutoCheckUpdateBox.IsChecked==true,AutoDownloadUpdates=AutoDownloadUpdateBox.IsChecked==true,AutoInstallUpdates=AutoInstallUpdateBox.IsChecked==true,Region=RegionBox.SelectedIndex==0?"cn-beijing":"ap-southeast-1",WorkspaceId=WorkspaceBox.Text.Trim(),LegacyEndpoint=LegacyBox.IsChecked==true,DeviceId=DeviceBox.SelectedValue as string??"",SmartPunctuationEnabled=SmartPunctuationBox.IsChecked==true,HighAccuracyEnabled=HighAccuracyBox.IsChecked==true,AdaptiveAsrEnabled=AdaptiveAsrBox.IsChecked==true,PolishEnabled=PolishBox.IsChecked==true,PreferFastDelivery=FastDeliveryBox.IsChecked==true,DirectInput=DirectInputBox.IsChecked==true,PolishPrompt=PolishRules.ResolvePrompt(PolishPromptBox.Text),GenerationRequirement=GenerationRequirementBox.Text.Trim(),GenerationCount=Parse(GenerationCountBox,"目标词数"),GenerationGlobal=GenerationScopeBox.SelectedIndex==1,GenerationMaxThinking=GenerationMaxThinkingBox.IsChecked==true,PreviousContext=PreviousBox.IsChecked==true,SaveMemory=MemoryBox.IsChecked==true,AllowLearning=LearningBox.IsChecked==true,AdaptiveLearningEnabled=AdaptiveLearningBox.IsChecked==true,LearnCorrections=CorrectionLearningBox.IsChecked==true,UseLexicon=UseTermsBox.IsChecked==true,DynamicLexicon=DynamicTermsBox.IsChecked==true,AutoExtract=AutoExtractBox.IsChecked==true,DomainLexiconEnabled=DomainLexiconBox.IsChecked==true,AsrContext=AsrContextBox.IsChecked==true,AutoParagraph=ParagraphBox.IsChecked==true,CloseToTray=TrayBox.IsChecked==true,RetentionDays=string.IsNullOrWhiteSpace(RetentionBox.Text)?null:Parse(RetentionBox,"保留天数"),DailyExtractionTokens=Parse(BudgetBox,"整理预算"),SilenceMs=Parse(SilenceBox,"断句停顿"),HoldMs=Parse(HoldBox,"长按阈值"),MaxHoldSeconds=Parse(MaxHoldBox,"最长按住时间"),Hotkey=HotkeyBox.SelectedIndex switch{1=>"F8",2=>"F9",_=>"RightCtrl"}};
    }
    internal bool SettingsHaveUnsavedChanges()
    {
        if (!settingsFormLoaded && !AppWindow.IsVisible) return false;
        AppSettings Canonical(AppSettings value)=>value with{SchemaVersion=AppSettings.CurrentSchemaVersion,PolishPrompt=value.EffectivePolishPrompt.ReplaceLineEndings("\n"),GenerationRequirement=value.GenerationRequirement.Trim().ReplaceLineEndings("\n"),WorkspaceId=value.WorkspaceId.Trim()};
        try { return Canonical(ReadSettings())!=Canonical(controller.Settings) || BailianKeyBox.Password.Trim()!=controller.Keys.BailianKey || DeepSeekKeyBox.Password.Trim()!=controller.Keys.DeepSeekKey; }
        catch (ArgumentException) { return true; }
    }

    private async Task SaveSettings()
    {
        EnsureIdle();savingSettings=true;
        try
        {
        var s=ReadSettings();
        await controller.SaveSettingsAsync(s,new(BailianKeyBox.Password.Trim(),DeepSeekKeyBox.Password.Trim()));ptt?.Configure();StatusText.Text="设置已保存。";
        }
        finally{savingSettings=false;}
    }
    private async void SettingsSave_Click(object sender,RoutedEventArgs e)=>await Safe(SaveSettings);
    private async void RetrySave_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{await controller.RetrySaveAsync();});
    private async Task TestConnectionAsync(bool bailian)
    {
        await SaveSettings();testingConnection=true;
        try
        {
            StatusText.Text=bailian?"正在测试百炼…":"正在测试 DeepSeek…";
            if(bailian)await controller.TestBailianAsync();else await controller.TestDeepSeekAsync();
            StatusText.Text=bailian?"百炼短任务测试完成。":"DeepSeek 请求测试完成。";
        }
        finally{testingConnection=false;}
    }
    private async void TestBailian_Click(object sender,RoutedEventArgs e)=>await Safe(()=>TestConnectionAsync(true));
    private async void TestDeepSeek_Click(object sender,RoutedEventArgs e)=>await Safe(()=>TestConnectionAsync(false));
    private async void DeleteProject_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>{if(!await Dialogs.ConfirmAsync(this,"删除项目","删除当前项目及其全部记忆和项目词条？全局手动词条保留。","删除项目"))return;await controller.DeleteCurrentProjectAsync();ProjectsRefresh();});
    private async void Usage_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>{var usage=await controller.Repository.UsageAsync();UsageBox.Text=usage.Count==0?"尚无用量记录。":string.Join("\n",usage.Select(u=>$"{u.At:yyyy-MM-dd} · {u.Purpose} · 输入 {u.InputTokens:N0} / 输出 {u.OutputTokens:N0} Token · ASR {u.AudioSeconds:F1} 秒"+(u.Unknown?" · 包含未知用量":"")))+"\n\nterm_budget 是预算占用，已知用量会结算，未知请求保留预留；不与 term_extraction / term_generation 相加作为账单。以服务商账单为准。";});
    private void PowerChanged(object sender,PowerModeChangedEventArgs e){controller.Log.Write("Application","PowerChanged",fields:new Dictionary<string,object?>{["mode"]=e.Mode});if(e.Mode==PowerModes.Suspend){ptt?.Cancel("系统睡眠，自动输入已取消。");controller.Suspend();}}
    private void SessionChanged(object sender,SessionSwitchEventArgs e){controller.Log.Write("Application","SessionChanged",fields:new Dictionary<string,object?>{["reason"]=e.Reason});if(e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect){ptt?.Cancel("Windows 会话已锁定或断开，自动输入已取消。");controller.Suspend();}}
    private async void ClosingWindow(AppWindow sender,AppWindowClosingEventArgs e)
    {
        if(closed)return;
        e.Cancel=true;
        if(shuttingDown)return;
        // With close-to-tray off, closing the window exits: install a downloaded update then,
        // as tray Exit does and as the update notification promises.
        if(!controller.Settings.CloseToTray&&await InstallUpdateOnExitAsync())return;
        await RequestExitAsync(false);
    }
    private async Task RequestExitAsync(bool explicitExit)
    {
        if(closed||shuttingDown||closingPrompt)return;
        if(Dialogs.IsOpen||pickerOpen){StatusText.Text="请先关闭当前对话框。";return;}
        if(!explicitExit&&controller.Settings.CloseToTray&&tray!=null){Hide();_=TryAutoInstallUpdateAsync();return;}
        if(controller.FailedSaveCount>0)OpenManager();
        closingPrompt=true;
        try
        {
            if(controller.FailedSaveCount>0&&!await Dialogs.ConfirmAsync(this,"仍有正文未保存",$"仍有 {controller.FailedSaveCount} 项保存失败。退出后未保存的部分可能无法恢复。\n取消可返回重试保存、复制或导出正文。","继续退出"))return;
        }
        finally{closingPrompt=false;}
        Volatile.Write(ref shuttingDown,true);
        App.ShutdownGuard.BeginShutdown();
        ready=false;updateTimer.Stop();render.Stop();
        updateCancellation?.Cancel();exportCancellation?.Cancel();generationCancel?.Cancel();promptPreviewCancel?.Cancel();search?.Cancel();
        controller.CancelGeneration();controller.CancelExtraction();
        ptt?.SetEnabled(false);
        try{StatusText.Text="正在退出并保存…";}catch{}
        controller.Log.Write("Application","ShutdownRequested");
        try{async Task Clean(){if(ptt!=null)await ptt.DisposeAsync();await controller.DisposeAsync();}await Clean().WaitAsync(TimeSpan.FromSeconds(12));}catch(Exception error){controller.Log.Write("Application","ShutdownCleanupFailed",exception:error);}
        SystemEvents.PowerModeChanged-=PowerChanged;SystemEvents.SessionSwitch-=SessionChanged;
        try{tray?.Dispose();}catch{}
        try{trayMenu?.Dispose();}catch{}
        try{trayIcon?.Dispose();}catch{}
        try{devices?.Dispose();}catch{}
        try{overlay.Close();}catch{}
        Volatile.Write(ref closed,true);
        Program.StartExitWatchdog(TimeSpan.FromSeconds(3));
        Microsoft.UI.Xaml.Application.Current.Exit();
    }
}
