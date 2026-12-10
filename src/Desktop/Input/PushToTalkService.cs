using System.Threading.Channels;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Desktop.Input;

public sealed class PushToTalkService : IAsyncDisposable, IVoicePreviewEvents
{
    private sealed class Turn(long at,NativeTarget? native,long activityVersion,long cancellationVersion,bool dictationOnly)
    {
        public readonly string Id=JsonCodec.Id();
        public long PressedAt=at,ReleasedAt;
        public volatile NativeTarget? Native=native;
        public readonly bool DictationOnly=dictationOnly;
        public readonly long ActivityVersion=activityVersion,CancellationVersion=cancellationVersion;
        public int OrdinaryInputs,OrdinaryInputLogged,CancelHandled;
        public long CopyMs=-1,PasteMs=-1;
        public readonly RecordingFocusContinuity Focus=new();
        public volatile bool TargetCaptured,ManualDelivery;
        public string ManualReason="",EndState="Cancelled";
        public string? PendingRetryFromText;
        public void UseManualDelivery(string reason){ManualReason=reason;ManualDelivery=true;}
        public readonly CancellationTokenSource Cancel=new();
        public readonly CancellationTokenSource Expedite=new();
        public volatile bool PhysicalReleased,DeliveryDispatched;
        public void ExpediteInput(){try{Expedite.Cancel();}catch(ObjectDisposedException){}}
        public readonly TaskCompletionSource Released=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Stop;
        public volatile bool Invalid;
        public string Reason="",CancellationCategory="ExternalCancellation";
        public void CancelInput(){try{Cancel.Cancel();}catch(ObjectDisposedException){}}
    }
    private sealed class PostDeliveryAnchor
    {
        public required string SessionId { get; init; }
        public required NativeTarget Target { get; init; }
        public required string DeliveredText { get; init; }
        public required long DeliveredAtTick { get; init; }
        public long LastEditAtTick;
        public int BackspaceCount;
        public volatile bool UndoTriggered;
        public volatile bool Edited;
        public int ReadDispatched;
    }
    public const int AnchorObservationWindowMs = 10_000;
    public const int RetryObservationWindowMs = 8_000;
    public const int AnchorEditSettleMs = 1_200;
    private readonly AppController controller;
    private readonly InputActivityVersion activity=new(),cancellations=new();
    private readonly PhysicalHook hook;
    private readonly Channel<PhysicalSignal> signals=Channel.CreateBounded<PhysicalSignal>(128);
    private readonly CancellationTokenSource lifetime=new();
    private readonly Task loop,watchdog;
    private Turn? active;
    private volatile PostDeliveryAnchor? postAnchor;
    private Task? running;
    private bool disposed;
    public bool Enabled {get;private set;}=true;
    public Func<bool>? CanStart { get; set; }
    public bool Busy=>Volatile.Read(ref active)!=null;
    public bool DictationOnly=>controller.Settings.DictationOnly;
    public event Action<VoiceInputNotice>? Notice;
    public event Action<string>? TurnStarted;
    public event Action<VoiceTurnCompletion>? TurnCompleted;
    public event Action<bool>? Listening;
    private void LogTurn(string eventName,Turn? turn=null,Exception? error=null,params (string Key,object? Value)[] fields)
        =>controller.Log.Write("PushToTalk",eventName,AppController.LogCorrelation(turn?.Id),fields.ToDictionary(x=>x.Key,x=>x.Value),error);
    private void UseManualDelivery(Turn turn,string reason,string category)
    {
        turn.UseManualDelivery(reason);
        LogTurn("ManualDelivery",turn,fields:[("Reason",category)]);
    }
    private bool CanContinue(Turn turn)=>!turn.Invalid&&!turn.Cancel.IsCancellationRequested&&
        cancellations.Matches(turn.CancellationVersion)&&ReferenceEquals(Volatile.Read(ref active),turn);
    private async Task ManualHint(Turn turn)
    {
        if(CanContinue(turn)&&!turn.DeliveryDispatched)
            await controller.SetDeliveryAsync("Pending",turn.ManualReason,turnId:turn.Id,onlyIfPending:true);
    }
    private static string TurnPhase(Turn turn)=>turn.DeliveryDispatched?"Delivered":turn.PhysicalReleased?"Finishing":"Recording";
    public PushToTalkService(AppController controller)
    {
        this.controller=controller;controller.InputInterrupted+=CaptureInterrupted;hook=new PhysicalHook(s=>
        {
            var current=Volatile.Read(ref active);
            if(s.Kind=="up"&&current!=null&&s.At-current.PressedAt>=controller.Settings.HoldMs)current.PhysicalReleased=true;
            if(s.Kind=="expedite"){current?.ExpediteInput();return;}
            // Clicks and scrolling do not type. Text follows the caret inside the
            // original window at delivery, and a click that activates another
            // window is caught there and by the window continuity check.
            if(s.Kind=="activity"&&s.InputCategory is "MouseButton" or "MouseWheel")return;
            // Paste eligibility changes synchronously, before the channel consumer.
            // Ordinary input never cancels recognition or the clipboard write.
            if(s.Kind=="activity")
            {
                activity.Advance();
                if(current is {Invalid:false,DeliveryDispatched:false})
                {
                    current.UseManualDelivery("检测到其他操作，继续听写；完成后自动复制。");
                    Interlocked.Increment(ref current.OrdinaryInputs);
                }
                else if(current==null&&s.InputCategory=="Keyboard"&&postAnchor is {} anchor)
                {
                    TrackPostDeliveryKey(anchor,s);
                }
            }
            if(s.Kind is "escape" or "cancel")
            {
                activity.Advance();cancellations.Advance();
                if(current!=null)MarkCancellation(current,"本轮输入已取消。",s.Kind=="escape"?"Escape":"PhysicalCancellation");
            }
            s=s with{ActivityVersion=activity.Current,CancellationVersion=cancellations.Current};
            if(!signals.Writer.TryWrite(s))
            {
                // The sticky manual flag already protects a paste if ordinary
                // input fills the queue. A lost control signal cancels safely.
                if(s.Kind!="activity"){LogTurn("SignalQueueFull",current);activity.Advance();cancellations.Advance();controller.RequestStopCapture();}
            }
        },()=>Volatile.Read(ref active) is {PhysicalReleased:true,DeliveryDispatched:false,Invalid:false,DictationOnly:false,ManualDelivery:false});
        loop=Task.Run(Loop);watchdog=Task.Run(Watchdog);
    }
    public async Task InitializeAsync()
    {
        LogTurn("InitializeStarted");
        try{await hook.Ready;Configure();await TextDelivery.InitializeAsync();LogTurn("InitializeCompleted");}
        catch(Exception e){LogTurn("InitializeFailed",error:e);throw;}
    }
    public void Configure()=>hook.Configure(controller.Settings.Hotkey);
    public void SetEnabled(bool value){Enabled=value;hook.Enable(value);PublishNotice(value?"按住说话已启用。":"按住说话已暂停。");}
    public void Cancel(string reason="本轮输入已取消，确认文字已保留。")
    {
        hook.ResetHeld();
        QueueCancel(reason,"ExternalCancellation");
    }
    private void TrackPostDeliveryKey(PostDeliveryAnchor anchor, PhysicalSignal s)
    {
        long elapsed = s.At - anchor.DeliveredAtTick;
        if (elapsed > AnchorObservationWindowMs)
        {
            Interlocked.CompareExchange(ref postAnchor, null, anchor);
            return;
        }
        if (s.Key is 0x08 /* VK_BACK */ or 0x2E /* VK_DELETE */)
        {
            Interlocked.Increment(ref anchor.BackspaceCount);
            anchor.Edited = true;
            Interlocked.Exchange(ref anchor.LastEditAtTick, s.At);
        }
        else if (s.CtrlHeld && s.Key == 0x5A /* Z */)
        {
            anchor.UndoTriggered = true;
            anchor.Edited = true;
            Interlocked.Exchange(ref anchor.LastEditAtTick, s.At);
        }
        else if (anchor.Edited && s.Key is not (0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5))
        {
            Interlocked.Exchange(ref anchor.LastEditAtTick, s.At);
        }
    }
    private async Task DispatchAnchorReadbackAsync(PostDeliveryAnchor anchor)
    {
        if (Interlocked.CompareExchange(ref anchor.ReadDispatched, 1, 0) != 0) return;
        Interlocked.CompareExchange(ref postAnchor, null, anchor);
        if (disposed || lifetime.IsCancellationRequested || !controller.CanObserveAdaptivePostDelivery()) return;
        try
        {
            string? observed = await TextDelivery.ReadAnchorAsync(anchor.Target, lifetime.Token);
            if (!string.IsNullOrWhiteSpace(observed))
                await controller.ObservePostDeliveryAnchorAsync(anchor.SessionId, anchor.DeliveredText, observed);
        }
        catch { /* Post-delivery learning is strictly best-effort and silent. */ }
    }
    private void CaptureInterrupted(string reason)
    {
        var turn=Volatile.Read(ref active);
        if(turn==null||turn.Invalid||turn.DeliveryDispatched)return;
        // Publish the root cause before canceling startup/target discovery.
        // Queuing the reason used to race their cancellation continuations.
        turn.Reason=reason;turn.EndState="Failed";turn.Invalid=true;Interlocked.Exchange(ref turn.CancelHandled,1);
        LogTurn("CaptureInterrupted",turn,fields:[("Reason","CaptureOrRecognitionFailure")]);
        activity.Advance();cancellations.Advance();turn.CancelInput();turn.Released.TrySetResult();
        controller.RequestStopCapture();Listening?.Invoke(false);
    }
    private static void MarkCancellation(Turn turn,string reason,string category)
    {
        if(turn.Invalid||turn.DeliveryDispatched)return;
        turn.Reason=reason;turn.CancellationCategory=category;turn.Invalid=true;
    }
    private void QueueCancel(string reason,string category)
    {
        if(Volatile.Read(ref active) is {} turn)MarkCancellation(turn,reason,category);
        activity.Advance();cancellations.Advance();
        signals.Writer.TryWrite(new("cancel:"+reason,At:Environment.TickCount64));
    }
    private async Task Loop()
    {
        try
        {
            await foreach(var s in signals.Reader.ReadAllAsync(lifetime.Token))
            {
                if(s.Kind=="down")
                {
                    if(!Enabled||CanStart?.Invoke()==false)continue;
                    if(active!=null){PublishNotice("上一段仍在整理，请稍后再按。");continue;}
                    var native=s.Target;bool dictationOnly=DictationOnly;
                    if(InputSafety.HasOtherModifier(hook.Trigger,Win32.Down)){PublishNotice("检测到组合键，本次不启动语音。");continue;}
                    if(!cancellations.Matches(s.CancellationVersion))continue;
                    var t=new Turn(s.At,native,s.ActivityVersion,s.CancellationVersion,dictationOnly);
                    if(postAnchor is {} priorAnchor)
                    {
                        Interlocked.CompareExchange(ref postAnchor,null,priorAnchor);
                        if(native!=null&&native.Window!=IntPtr.Zero&&native.Window==priorAnchor.Target.Window
                            &&s.At-priorAnchor.DeliveredAtTick<=RetryObservationWindowMs
                            &&(priorAnchor.UndoTriggered||Volatile.Read(ref priorAnchor.BackspaceCount)>=3))
                        {
                            t.PendingRetryFromText=priorAnchor.DeliveredText;
                        }
                        else if(priorAnchor.Edited&&Volatile.Read(ref priorAnchor.ReadDispatched)==0)
                        {
                            _=DispatchAnchorReadbackAsync(priorAnchor);
                        }
                    }
                    controller.SetActiveTurnWindow(native?.Window.ToInt64()??0);
                    active=t;
                    if(!activity.Matches(s.ActivityVersion))UseManualDelivery(t,"检测到其他操作，继续听写；完成后自动复制。","InputBeforeStartup");LogTurn("Started",t,fields:[("DictationOnly",dictationOnly)]);TurnStarted?.Invoke(t.Id);Listening?.Invoke(true);running=Run(t);
                }
                else if(active is {} t)
                {
                    if(s.Kind=="up")
                    {
                        if(t.ReleasedAt!=0)continue;
                        t.ReleasedAt=s.At;controller.RequestStopCapture();Listening?.Invoke(false);
                        LogTurn("Released",t,fields:[("HeldMs",Math.Max(0,s.At-t.PressedAt))]);
                        if(!t.Invalid&&s.At-t.PressedAt<controller.Settings.HoldMs){LogTurn("Cancelled",t,fields:[("Reason","ShortPress")]);t.Invalid=true;t.Reason="短按已取消。";Interlocked.Exchange(ref t.CancelHandled,1);t.CancelInput();}
                        t.Stop=controller.StopAsync(false);t.Released.TrySetResult();
                    }
                    else if(s.Kind=="activity")
                    {
                        if(!CanContinue(t)||t.DeliveryDispatched)continue;
                        if(Interlocked.Exchange(ref t.OrdinaryInputLogged,1)==0)
                            LogTurn("PasteDisabledByInput",t,fields:[("InputCategory",s.InputCategory is "Keyboard" or "MouseButton" or "MouseWheel"?s.InputCategory:"Other"),("Phase",TurnPhase(t))]);
                        await ManualHint(t);
                    }
                    else if(s.Kind is "escape" or "cancel"||s.Kind.StartsWith("cancel:"))
                    {
                        if(t.DeliveryDispatched||Interlocked.Exchange(ref t.CancelHandled,1)!=0)continue;
                        MarkCancellation(t,s.Kind.StartsWith("cancel:")?s.Kind[7..]:"本轮输入已取消。",t.CancellationCategory);
                        LogTurn("Cancelled",t,fields:[("Reason",t.CancellationCategory)]);
                        t.CancelInput();controller.RequestStopCapture();t.Stop??=controller.StopAsync(false);t.Released.TrySetResult();Listening?.Invoke(false);
                    }
                }
            }
        }
        catch(OperationCanceledException){}
        catch(Exception e){LogTurn("LoopFailed",Volatile.Read(ref active),e);throw;}
    }
    private async Task<TargetCapture> CaptureTarget(Turn t)
    {
        if(t.DictationOnly)return new(null,"Dictation","");
        TargetCapture Manual(string reason,string category)
        {
            UseManualDelivery(t,reason,category);
            return new(null,"DictationFallback",reason);
        }
        if(t.Native is not {} anchor)return Manual("未检测到可靠的输入焦点，已继续听写；完成后自动复制。","MissingInitialFocus");
        var native=await InputSafety.RecoverInitialFocusAsync(() =>
        {
            if(Win32.ObserveWindow(anchor)==FocusObservation.Changed)return (FocusObservation.Changed,(NativeTarget?)null);
            var current=Win32.Current();
            if(current==null||current.Focus==IntPtr.Zero)return (FocusObservation.Unavailable,(NativeTarget?)null);
            if(current.Window!=anchor.Window||current.Thread!=anchor.Thread||current.Process!=anchor.Process)
                return (FocusObservation.Changed,(NativeTarget?)null);
            // The editor can recreate its child control during activation.
            // The foreground window, thread and process still match the anchor.
            return (FocusObservation.Stable,(NativeTarget?)current);
        },()=>CanContinue(t),t.Cancel.Token,1000);
        if(native==null)return Manual(anchor.Focus==IntPtr.Zero?"未检测到可靠的输入焦点，已继续听写；完成后自动复制。":"输入位置暂不可用，已继续听写；完成后自动复制。",
            anchor.Focus==IntPtr.Zero?"MissingInitialFocus":"InitialFocusUnavailable");
        t.Native=native;
        var result=await TextDelivery.CaptureAsync(native,()=>CanContinue(t),t.Cancel.Token);
        if(result.Target!=null){t.TargetCaptured=true;return result;}
        t.Cancel.Token.ThrowIfCancellationRequested();
        return Manual(result.Message+"已继续听写，完成后自动复制。",result.Code);
    }
    private async Task Run(Turn t)
    {
        InputTarget? capturedTarget=null;
        try
        {
            var targetTask=CaptureTarget(t);
            var readyTask=targetTask.ContinueWith(x=>x.Status==TaskStatus.RanToCompletion&&(t.DictationOnly||x.Result.Target!=null||x.Result.Code=="DictationFallback")&&CanContinue(t),TaskScheduler.Default);
            bool started=await controller.StartAsync(t.PressedAt,t.Cancel.Token,readyTask,t.Id);
            var capture=await targetTask;var target=capture.Target;capturedTarget=target;
            if(target==null&&!t.DictationOnly&&!t.ManualDelivery){LogTurn("StartRejected",t,fields:[("Reason","TargetUnavailable")]);if(!t.Invalid)t.EndState="StartFailed";t.Invalid=true;if(t.Reason.Length==0)t.Reason=capture.Message;t.CancelInput();t.Released.TrySetResult();}
            if(!started){LogTurn("StartRejected",t,fields:[("Reason","ControllerStartFailed")]);if(!t.Invalid)t.EndState="StartFailed";t.Invalid=true;if(t.Reason.Length==0)t.Reason=(await controller.SnapshotAsync()).Status;t.Released.TrySetResult();}
            if(started&&t.ManualDelivery)await ManualHint(t);
            await t.Released.Task.WaitAsync(TimeSpan.FromSeconds(controller.Settings.MaxHoldSeconds+2));
            t.Stop??=controller.StopAsync(false);await t.Stop;
            await controller.FinishCurrentAsync(t.Id,!t.Invalid,t.Cancel.Token,forDelivery:true,expedite:t.Expedite.Token);
            var snapshot=await controller.SnapshotAsync();if(snapshot.Session?.Id!=t.Id){await CompletePreviewAsync(t,t.Reason.Length>0?t.Reason:snapshot.Status);return;}string text=TranscriptText.Render(snapshot);
            string? captureWarning=await controller.CaptureWarningAsync(t.Id);
            if(captureWarning!=null)UseManualDelivery(t,captureWarning,"AudioPositionGap");
            DeliveryResult result;
            if(!CanContinue(t))result=new(t.EndState,t.Reason.Length>0?t.Reason:"本轮输入已取消，结果已保留。");
            else if(snapshot.State==CaptureState.Faulted||snapshot.Session?.Gaps.Count>0||snapshot.Segments.Any(s=>s.AsrState==AsrState.Unresolved))result=new("Blocked","识别未完整结束，确认文字可手动复制。");
            else if(text.Length==0)result=new("Empty","没有需要输入的文字。");
            else
            {
                bool Valid()=>CanContinue(t);
                bool Eligible()=>Valid()&&activity.Matches(t.ActivityVersion)&&!t.ManualDelivery;
                DeliveryResult? typed=null;
                uint? clipboardBeforeTyping = null;
                // Direct input first: it inserts at the caret without touching the
                // clipboard. Only a result that guarantees nothing was sent may fall
                // back to paste; anything else must never be delivered twice.
                if(controller.Settings.DirectInput&&Eligible()&&!t.DictationOnly&&target!=null)
                {
                    await controller.SetDeliveryAsync("Sending","正在输入…",turnId:t.Id);
                    long typingAt=Environment.TickCount64;
                    clipboardBeforeTyping = Win32.GetClipboardSequenceNumber();
                    typed=await TextDelivery.TypeAsync(target,text,Eligible,t.Cancel.Token,()=>t.DeliveryDispatched=true);
                    t.PasteMs=Math.Max(0,Environment.TickCount64-typingAt);
                    LogTurn("DirectInputCompleted",t,fields:[("State",AppController.LogDeliveryState(typed.State)),
                        ("Diagnostic",typed.Diagnostic),("AcceptedInputEvents",typed.Accepted),("ElapsedMs",t.PasteMs)]);
                    if(typed.State=="Unsupported"&&!t.DeliveryDispatched&&typed.Accepted==0)typed=null;
                }
                if(typed is {State:"Sent"})result=typed;
                else if(typed!=null)
                {
                    // Some text may already be in the target. Keep the full result on
                    // the clipboard for a manual fix, but never paste it as well.
                    t.DeliveryDispatched=true;
                    long copyingAt=Environment.TickCount64;
                    // A slow editor can acknowledge direct input after the user has
                    // already made a new copy elsewhere. Keep that newer clipboard.
                    var recovery=await TextDelivery.CopyAsync(text,()=>true,CancellationToken.None,clipboardBeforeTyping);
                    t.CopyMs=Math.Max(0,Environment.TickCount64-copyingAt);
                    LogTurn("CopyCompleted",t,fields:[("State",AppController.LogDeliveryState(recovery.State)),
                        ("Diagnostic",recovery.Diagnostic),("ElapsedMs",t.CopyMs)]);
                    result=new(typed.State=="Partial"?"Partial":"Unknown",typed.Message+(recovery.State=="Copied"
                        ?"完整正文已复制，可用于手动修正。":recovery.Message),typed.Accepted) {Diagnostic=typed.Diagnostic};
                }
                else
                {
                    // A complete result is copied independently of target discovery.
                    // Pasting is optional; missing focus cannot discard the copy step.
                    await controller.SetDeliveryAsync("Copying","正在复制…",turnId:t.Id);
                    long copyingAt=Environment.TickCount64;
                    result=await TextDelivery.CopyAsync(text,Valid,t.Cancel.Token);
                    t.CopyMs=Math.Max(0,Environment.TickCount64-copyingAt);
                    LogTurn("CopyCompleted",t,fields:[("State",AppController.LogDeliveryState(result.State)),
                        ("Diagnostic",result.Diagnostic),("ElapsedMs",t.CopyMs)]);
                    if(result.State=="Copied"&&captureWarning!=null)result=result with{Message=captureWarning};
                    if(result.State=="Copied"&&Valid()&&activity.Matches(t.ActivityVersion)&&!t.ManualDelivery&&!t.DictationOnly&&target!=null)
                    {
                        await controller.SetDeliveryAsync("Sending","正在粘贴…",turnId:t.Id);
                        long pastingAt=Environment.TickCount64;
                        var pasted=await TextDelivery.SendAsync(target,text,()=>Valid()&&activity.Matches(t.ActivityVersion)&&!t.ManualDelivery,t.Cancel.Token,
                            ()=>t.DeliveryDispatched=true,preparedSequence:result.ClipboardSequence);
                        t.PasteMs=Math.Max(0,Environment.TickCount64-pastingAt);
                        LogTurn("PasteCompleted",t,fields:[("State",AppController.LogDeliveryState(pasted.State)),
                            ("Diagnostic",pasted.Diagnostic),("AcceptedInputEvents",pasted.Accepted),("ElapsedMs",t.PasteMs)]);
                        // A blocked paste does not undo the successful copy. A changed
                        // clipboard must not be described as still containing our text.
                        if (pasted.State == "Blocked")
                        {
                            if (result.ClipboardSequence == Win32.GetClipboardSequenceNumber())
                            {
                                string message = pasted.Diagnostic is "TargetRestricted" or "TargetAccessUnknown"
                                    ? "本轮文字已复制，请在目标窗口按 Ctrl+V。Windows 权限限制了自动输入。"
                                    : "本轮文字已复制，可在目标输入框按 Ctrl+V。";
                                result = result with {Message=message, Diagnostic=pasted.Diagnostic};
                            }
                            else result = pasted with {Message="剪贴板已变化，本轮未粘贴。可从托盘选择“复制最近结果”。"};
                        }
                        else result = pasted;
                    }
                }
            }
            // Copy may finish concurrently with a cancellation. Preserve the
            // first cancellation reason unless a paste might already be dispatched.
            if(!t.DeliveryDispatched&&result.State!="Unknown"&&
                (!CanContinue(t)))
                result=new(t.EndState,t.Reason.Length>0?t.Reason:"本轮输入已取消，结果已保留。");
            t.DeliveryDispatched=true;
            await controller.SetDeliveryAsync(result.State,result.Message,result.Accepted,t.Id);
            if(capturedTarget!=null)
            {
                var toRelease=capturedTarget;
                capturedTarget=null;
                await TextDelivery.ReleaseAsync(toRelease);
            }
            if(result.State is "Sent" or "PasteSent"&&target!=null&&text.Length>0)
            {
                controller.RecordWindowDelivery(target.Native.Window.ToInt64(),text);
                if(t.PendingRetryFromText is {Length:>0} retracted)
                {
                    string retryText=text;string turnId=t.Id;
                    _=Task.Run(async()=>{try{await controller.ObserveRetryUtteranceAsync(turnId,retracted,retryText);}catch{}});
                }
                if(controller.CanObserveAdaptivePostDelivery())
                {
                    postAnchor=new PostDeliveryAnchor
                    {
                        SessionId=t.Id,
                        Target=target.Native,
                        DeliveredText=text,
                        DeliveredAtTick=Environment.TickCount64
                    };
                }
            }
            else if(!t.Invalid&&text.Length>0&&t.PendingRetryFromText is {Length:>0} dictRetracted)
            {
                string retryText=text;string turnId=t.Id;
                _=Task.Run(async()=>{try{await controller.ObserveRetryUtteranceAsync(turnId,dictRetracted,retryText);}catch{}});
            }
            Listening?.Invoke(false);
            Interlocked.CompareExchange(ref active,null,t);
            _=controller.RefreshMemoryAfterDeliveryAsync();
            await CompletePreviewAsync(t,result.Message);
        }
        catch(Exception e)
        {
            LogTurn(e is OperationCanceledException?"RunCancelled":"RunFailed",t,e is OperationCanceledException?null:e,fields:[("Cancelled",e is OperationCanceledException)]);
            string reason=t.Reason.Length>0?t.Reason:AppController.SafeError(e);
            try { await controller.StopAsync(false);await controller.SetDeliveryAsync(t.Invalid?t.EndState:"Blocked",reason,turnId:t.Id); }
            finally { await CompletePreviewAsync(t,reason); }
        }
        finally
        {
            try{if(capturedTarget!=null)await TextDelivery.ReleaseAsync(capturedTarget);}
            catch(Exception e){LogTurn("TargetReleaseFailed",t,e);throw;}
            finally{Listening?.Invoke(false);Interlocked.CompareExchange(ref active,null,t);t.Cancel.Dispose();t.Expedite.Dispose();}
        }
    }
    private void PublishNotice(string message)
        => Notice?.Invoke(new(message, Volatile.Read(ref active)?.Id));

    private async Task CompletePreviewAsync(Turn turn, string status)
    {
        string text = "";
        string? deliveryState = turn.Invalid?turn.EndState:null;
        try
        {
            var snapshot = await controller.SnapshotAsync();
            if (snapshot.Session?.Id == turn.Id)
            {
                text = TranscriptText.Render(snapshot);
                deliveryState = turn.Invalid&&snapshot.Session.DeliveryState=="Pending"?turn.EndState:snapshot.Session.DeliveryState;
            }
        }
        catch { /* A controller being disposed cannot supply another snapshot. */ }
        LogTurn("Completed",turn,fields:[("State",AppController.LogDeliveryState(deliveryState)),("Cancelled",turn.Invalid),
            ("ManualDelivery",turn.ManualDelivery),("CharacterCount",text.Length),("ElapsedMs",Math.Max(0,Environment.TickCount64-turn.PressedAt))]);
        await controller.LogTurnSummaryAsync(turn.Id,deliveryState,text.Length,turn.ManualDelivery,
            turn.Invalid,turn.CopyMs,turn.PasteMs,turn.ReleasedAt,Volatile.Read(ref turn.OrdinaryInputs));
        TurnCompleted?.Invoke(new(turn.Id, status, text) { DeliveryState = deliveryState });
    }

    private async Task Watchdog()
    {
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while(await timer.WaitForNextTickAsync(lifetime.Token))
            {
                var t=Volatile.Read(ref active);
                if(t==null&&postAnchor is {} anchor)
                {
                    long now=Environment.TickCount64;
                    if(now-anchor.DeliveredAtTick>AnchorObservationWindowMs)
                    {
                        if(anchor.Edited&&!anchor.UndoTriggered&&Volatile.Read(ref anchor.ReadDispatched)==0)
                            _=DispatchAnchorReadbackAsync(anchor);
                        else
                            Interlocked.CompareExchange(ref postAnchor,null,anchor);
                    }
                    else if(anchor.Edited&&!anchor.UndoTriggered&&Volatile.Read(ref anchor.ReadDispatched)==0)
                    {
                        long lastEdit=Interlocked.Read(ref anchor.LastEditAtTick);
                        bool windowLeft=Win32.ObserveWindow(anchor.Target)==FocusObservation.Changed;
                        bool settled=lastEdit>0&&now-lastEdit>=AnchorEditSettleMs&&(anchor.Target.Focus==IntPtr.Zero||!Win32.Composing(anchor.Target.Focus));
                        if(settled||windowLeft)
                            _=DispatchAnchorReadbackAsync(anchor);
                    }
                }
                if(t==null||t.DeliveryDispatched)continue;
                if(t.Invalid)
                {
                    if(Volatile.Read(ref t.CancelHandled)==0)QueueCancel(t.Reason,t.CancellationCategory);
                    continue;
                }
                if(!cancellations.Matches(t.CancellationVersion)){QueueCancel("本轮输入已取消。","ExplicitCancellation");continue;}
                if(!activity.Matches(t.ActivityVersion)&&!t.ManualDelivery)
                {
                    UseManualDelivery(t,"检测到其他操作，继续听写；完成后自动复制。","InputActivity");
                    await ManualHint(t);
                }
                if(t.TargetCaptured&&!t.ManualDelivery&&!t.DictationOnly&&t.Native is {} native&&
                    !t.Focus.Observe(Win32.ObserveWindow(native),Environment.TickCount64))
                {
                    UseManualDelivery(t,"已切换到其他窗口，已继续听写；完成后自动复制。","FocusChanged");
                    await ManualHint(t);
                }
                if(t.ReleasedAt==0&&Environment.TickCount64-t.PressedAt>controller.Settings.MaxHoldSeconds*1000L)QueueCancel("已达到最长录音时间，确认文字可手动复制。","MaximumHoldDuration");
                // GetAsyncKeyState can be false while another application's hook
                // consumes Ctrl. Only the observed physical key-up ends a normal hold.
                // The maximum-duration and explicit-cancel guards remain in force.
            }
        }
        catch(OperationCanceledException){}
        catch(Exception e){LogTurn("WatchdogFailed",Volatile.Read(ref active),e);throw;}
    }
    public async ValueTask DisposeAsync()
    {
        if(disposed)return;disposed=true;hook.Enable(false);QueueCancel("程序退出，自动输入已取消。","Shutdown");
        try{if(running!=null)await running.WaitAsync(TimeSpan.FromSeconds(10));}catch{}
        controller.InputInterrupted-=CaptureInterrupted;hook.Dispose();lifetime.Cancel();signals.Writer.TryComplete();try{await Task.WhenAll(loop,watchdog);}catch{}await TextDelivery.ShutdownAsync();lifetime.Dispose();
    }
}
