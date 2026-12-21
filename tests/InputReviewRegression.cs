using RealtimeTranscription.Core;

internal static class InputReviewRegression
{
    public static async Task Run(Func<string,Func<Task>,Task> test)
    {
        static void Check(bool value) { if(!value)throw new Exception("Input review regression assertion failed"); }
        await test("启动焦点短暂不可用后在原窗口恢复",async()=>
        {
            int samples=0;
            string? result=await InputSafety.RecoverInitialFocusAsync(()=>++samples<3?(FocusObservation.Unavailable,(string?)null):(FocusObservation.Stable,"original"),()=>true,CancellationToken.None,250);
            Check(result=="original"&&samples==3);
        });
        await test("启动焦点明确改变立即拒绝，不接受后来恢复的窗口",async()=>
        {
            int samples=0;
            string? result=await InputSafety.RecoverInitialFocusAsync(()=>++samples==1?(FocusObservation.Changed,(string?)null):(FocusObservation.Stable,"other"),()=>true,CancellationToken.None,250);
            Check(result==null&&samples==1);
        });
        await test("启动焦点恢复遵守活动取消和有界期限",async()=>
        {
            int calls=0;
            Check(await InputSafety.RecoverInitialFocusAsync(()=>{calls++;return (FocusObservation.Stable,"unsafe");},()=>false,CancellationToken.None)==null&&calls==0);
            Check(await InputSafety.RecoverInitialFocusAsync<string>(()=>(FocusObservation.Unavailable,null),()=>true,CancellationToken.None,30)==null);
            using var cancel=new CancellationTokenSource();cancel.Cancel();
            Check(await InputSafety.RecoverInitialFocusAsync(()=>{calls++;return (FocusObservation.Stable,"unsafe");},()=>true,cancel.Token)==null&&calls==0);
        });
        await test("F8和F9拒绝右Ctrl组合，右Ctrl触发键只豁免自身",()=>
        {
            Check(InputSafety.HasOtherModifier(0x77,key=>key==0xA3));
            Check(InputSafety.HasOtherModifier(0x78,key=>key==0xA3));
            Check(!InputSafety.HasOtherModifier(0xA3,key=>key==0xA3));
            Check(InputSafety.HasOtherModifier(0xA3,key=>key is 0xA2 or 0xA3));
            Check(InputSafety.HasOtherModifier(0x77,key=>key==0xA5));
            return Task.CompletedTask;
        });
        await test("长文本预算包含慢辅助功能校验并保持总量有界",()=>
        {
            long batches=(5000L+InputSafety.BatchCharacters-1)/InputSafety.BatchCharacters;
            Check(InputSafety.DeliveryBudgetMilliseconds(5000)>batches*400);
            Check(InputSafety.DeliveryBudgetMilliseconds(5000)>batches*3760);
            Check(InputSafety.DeliveryBudgetMilliseconds(20000)>InputSafety.DeliveryBudgetMilliseconds(5000));
            Check(InputSafety.DeliveryBudgetMilliseconds(int.MaxValue)==600000);
            Check(InputSafety.DeliveryBudgetMilliseconds(0)==2000);
            return Task.CompletedTask;
        });
        await test("挂起辅助功能工作进程先终止再重启，旧选区令牌不能复用",async()=>
        {
            var hung=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first=new FakeWorker((request,_)=>request=="capture"?Task.FromResult<string?>("range"):hung.Task);
            var second=new FakeWorker((_,_)=>Task.FromResult<string?>("new range"));
            int created=0;
            await using var query=new IsolatedInputQuery(()=>++created==1?first:second);
            var original=await query.RunAsync("capture",TimeSpan.FromSeconds(1));Check(original!=null);
            Check(await query.RunAsync("validate",TimeSpan.FromMilliseconds(30),expectedGeneration:original!.Generation)==null);
            Check(first.Stops==1&&first.Disposed);
            // Validation must not create a new process or accept a freshly captured caret.
            Check(await query.RunAsync("validate",TimeSpan.FromSeconds(1),expectedGeneration:original.Generation)==null&&created==1);
            var next=await query.RunAsync("capture",TimeSpan.FromSeconds(1));
            Check(next!=null&&created==2&&next.Generation!=original.Generation);
            Check(await query.RunAsync("validate",TimeSpan.FromSeconds(1),expectedGeneration:original.Generation)==null&&second.Calls==1);
            hung.TrySetResult(null);
        });
        await test("辅助功能进程无法确认退出时不创建更多进程",async()=>
        {
            var hung=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first=new FakeWorker((_,_)=>hung.Task){CanStop=false};
            int created=0;
            await using var query=new IsolatedInputQuery(()=>{created++;return created==1?first:new FakeWorker((_,_)=>Task.FromResult<string?>("recovered"));});
            Check(await query.RunAsync("capture",TimeSpan.FromMilliseconds(30))==null);
            Check(await query.RunAsync("capture",TimeSpan.FromMilliseconds(30))==null&&created==1&&first.Calls==1);
            first.CanStop=true;
            Check((await query.RunAsync("capture",TimeSpan.FromSeconds(1)))?.Value=="recovered"&&created==2&&first.Disposed);
            hung.TrySetResult(null);
        });
        await test("取消挂起的辅助功能查询后下一轮能够重新捕获",async()=>
        {
            var hung=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first=new FakeWorker((_,_)=>{entered.TrySetResult();return hung.Task;});int created=0;
            await using var query=new IsolatedInputQuery(()=>++created==1?first:new FakeWorker((_,_)=>Task.FromResult<string?>("ready")));
            using var cancel=new CancellationTokenSource();
            var waiting=query.RunAsync("capture",TimeSpan.FromSeconds(2),cancel.Token);
            await entered.Task;cancel.Cancel();Check(await waiting==null&&first.Disposed);
            Check((await query.RunAsync("capture",TimeSpan.FromSeconds(1)))?.Value=="ready"&&created==2);
            hung.TrySetResult(null);
        });
        await test("辅助功能并发请求串行运行且共用一个健康进程",async()=>
        {
            int created=0,active=0,max=0;
            await using var query=new IsolatedInputQuery(()=>{created++;return new FakeWorker(async(request,_)=>
            {int count=Interlocked.Increment(ref active);max=Math.Max(max,count);await Task.Delay(20);Interlocked.Decrement(ref active);return request;});});
            var replies=await Task.WhenAll(Enumerable.Range(0,4).Select(n=>query.RunAsync(n.ToString(),TimeSpan.FromSeconds(2))));
            Check(created==1&&max==1&&replies.All(x=>x!=null)&&replies.Select(x=>x!.Generation).Distinct().Count()==1);
        });
        await test("Qt窗口类、Qt辅助功能框架与ANSI窗口拒绝VK_PACKET直接键入并回退整段粘贴",()=>
        {
            foreach(string qtClass in new[]
            {
                "Qt51514QWindowIcon",
                "Qt51513QWindowIcon",
                "Qt5153QWindowToolSaveBits",
                "Qt51514WxTrayIconMessageWindowClass",
                "Qt5QWindowIcon",
                "Qt5QWindowPopupDropShadowSaveBits",
                "Qt6QWindowIcon",
                "Qt680dCustomNsQWindowOwnDCIcon{12345678-1234-1234-1234-123456789abc}",
                "QtQWindowIcon",
                "QWindow",
                "QWindowIcon",
                "QWindowPopup",
                "QWidget",
                "QPopup"
            })
            {
                Check(InputSafety.IsQtWindowClass(qtClass));
                Check(InputSafety.UnicodePacketRefusal([qtClass],"",isWindowUnicode:true)=="QtUnicodePacket");
                Check(InputSafety.UnicodePacketRefusal(["CustomChildControl",qtClass],"",isWindowUnicode:true)=="QtUnicodePacket");
            }
            Check(InputSafety.UnicodePacketRefusal(["CustomClassName"],"Qt",isWindowUnicode:true)=="QtUnicodePacket");
            Check(InputSafety.UnicodePacketRefusal(["CustomClassName"],"qt",isWindowUnicode:true)=="QtUnicodePacket");
            Check(InputSafety.UnicodePacketRefusal(["AnsiCustomEditor"],"",isWindowUnicode:false)=="AnsiWindow");
            foreach(string unicodeEditorClass in new[]
            {
                "",
                "Chrome_WidgetWin_1",
                "Chrome_RenderWidgetHostHWND",
                "MozillaWindowClass",
                "CASCADIA_HOSTING_WINDOW_CLASS",
                "Windows.UI.Input.InputSite.WindowClass",
                "Microsoft.UI.Content.DesktopChildSiteBridge",
                "WinUIDesktopWin32WindowClass",
                "HwndWrapper[App;;1234]",
                "WindowsForms10.Window.8.app.0.141b42a_r6_ad1",
                "_WwG",
                "EXCEL7",
                "QuickTime",
                "QTableHost"
            })
            {
                Check(!InputSafety.IsQtWindowClass(unicodeEditorClass));
                Check(InputSafety.UnicodePacketRefusal([unicodeEditorClass],"Chrome",isWindowUnicode:true)==null);
            }
            return Task.CompletedTask;
        });
        await test("TSF微软拼音与传统IMM32直接键入临时抑制输入法后精确恢复原中文ConversionMode与OpenStatus", () =>
        {
            // 1. Windows 10/11 TSF Microsoft Pinyin in Chinese mode (open=1, conv=1025):
            // IMC_SETOPENSTATUS(0) keeps open=1 and clears conv to 0; IMC_SETOPENSTATUS(1) leaves conv=0.
            {
                int open = 1, conv = 1025;
                var calls = new List<(int Cmd, int Val)>();
                int? TsfPinyin(int cmd, int val)
                {
                    calls.Add((cmd, val));
                    return cmd switch
                    {
                        InputSafety.ImcGetOpenStatus => open,
                        InputSafety.ImcSetOpenStatus => val == 0 ? (conv = 0) : 0,
                        InputSafety.ImcGetConversionMode => conv,
                        InputSafety.ImcSetConversionMode => (conv = val) & 0,
                        _ => 0
                    };
                }
                var state = InputSafety.SuppressImeForUnicodeTyping(true, true, TsfPinyin);
                Check(state.Allowed && state.Suppressed && state.OriginalOpen == 1 && state.OriginalConversion == 1025);
                Check(open == 1 && conv == 0);
                InputSafety.RestoreImeAfterUnicodeTyping(state, TsfPinyin);
                Check(open == 1 && conv == 1025);
                Check(calls.Any(c => c == (InputSafety.ImcSetConversionMode, 1025)));
            }

            // 2. TSF IME where IMC_SETOPENSTATUS(0) leaves both open=1 and conv active (e.g. Japanese 0x19):
            // falls back to IMC_SETCONVERSIONMODE preserving non-conversion bits (0x10) and restores 0x19.
            {
                int open = 1, conv = 0x19; // NATIVE | FULLSHAPE | ROMAN
                int? TsfConvOnly(int cmd, int val) => cmd switch
                {
                    InputSafety.ImcGetOpenStatus => open,
                    InputSafety.ImcSetOpenStatus => 0,
                    InputSafety.ImcGetConversionMode => conv,
                    InputSafety.ImcSetConversionMode => (conv = val) & 0,
                    _ => 0
                };
                var state = InputSafety.SuppressImeForUnicodeTyping(true, true, TsfConvOnly);
                Check(state.Allowed && state.Suppressed && open == 1 && conv == 0x10);
                InputSafety.RestoreImeAfterUnicodeTyping(state, TsfConvOnly);
                Check(open == 1 && conv == 0x19);
            }

            // 3. TSF Microsoft Pinyin already in English mode (open=1, conv=0):
            // zero set calls issued, allowed without suppression, stays English.
            {
                int setCalls = 0;
                int? TsfEnglish(int cmd, int val)
                {
                    if (cmd is InputSafety.ImcSetOpenStatus or InputSafety.ImcSetConversionMode) setCalls++;
                    return cmd switch
                    {
                        InputSafety.ImcGetOpenStatus => 1,
                        InputSafety.ImcGetConversionMode => 0,
                        _ => 0
                    };
                }
                var state = InputSafety.SuppressImeForUnicodeTyping(true, true, TsfEnglish);
                Check(state.Allowed && !state.Suppressed && setCalls == 0);
                InputSafety.RestoreImeAfterUnicodeTyping(state, TsfEnglish);
                Check(setCalls == 0);
            }

            // 4. Legacy pure-IMM32 IME in Chinese mode (open=1, conv=1025):
            // IMC_SETOPENSTATUS(0) sets open=0; reopening defaults conv to 0 or 1, and restore brings back 1025.
            foreach (int reopenDefaultConv in new[] { 0, 1 })
            {
                int open = 1, conv = 1025;
                int? LegacyImm(int cmd, int val) => cmd switch
                {
                    InputSafety.ImcGetOpenStatus => open,
                    InputSafety.ImcSetOpenStatus => (open = val) == 1 ? ((conv = reopenDefaultConv) & 0) : 0,
                    InputSafety.ImcGetConversionMode => conv,
                    InputSafety.ImcSetConversionMode => (conv = val) & 0,
                    _ => 0
                };
                var state = InputSafety.SuppressImeForUnicodeTyping(true, true, LegacyImm);
                Check(state.Allowed && state.Suppressed && open == 0);
                InputSafety.RestoreImeAfterUnicodeTyping(state, LegacyImm);
                Check(open == 1 && conv == 1025);
            }

            // 5. Already closed pure-IMM32 / Japanese Direct Input (open=0, conv=1025):
            // zero set calls, remains closed.
            {
                int setCalls = 0;
                int? ClosedImm(int cmd, int val)
                {
                    if (cmd is InputSafety.ImcSetOpenStatus or InputSafety.ImcSetConversionMode) setCalls++;
                    return cmd == InputSafety.ImcGetOpenStatus ? 0 : 1025;
                }
                var state = InputSafety.SuppressImeForUnicodeTyping(true, true, ClosedImm);
                Check(state.Allowed && !state.Suppressed && setCalls == 0);
                InputSafety.RestoreImeAfterUnicodeTyping(state, ClosedImm);
                Check(setCalls == 0);
            }

            // 6. Stubborn IME refusing both IMC_SETOPENSTATUS(0) and IMC_SETCONVERSIONMODE:
            // rolls back cleanly and refuses with ImeNotClosed.
            {
                int open = 1, conv = 1025;
                var writes = new List<(int Cmd, int Val)>();
                int? Stubborn(int cmd, int val)
                {
                    if (cmd is InputSafety.ImcSetOpenStatus or InputSafety.ImcSetConversionMode) writes.Add((cmd, val));
                    return cmd == InputSafety.ImcGetOpenStatus ? open : cmd == InputSafety.ImcGetConversionMode ? conv : 0;
                }
                var state = InputSafety.SuppressImeForUnicodeTyping(true, true, Stubborn);
                Check(!state.Allowed && !state.Suppressed && state.RefusalDiagnostic == "ImeNotClosed");
                Check(writes.Contains((InputSafety.ImcSetOpenStatus, 0)) && writes.Contains((InputSafety.ImcSetConversionMode, 0)));
            }

            // 7. Manual user switch back to Chinese during DrainAsync is respected; busy target timeout still restores.
            {
                int conv = 1; // User switched to Chinese + English punctuation while open remained 1.
                int setConvCalls = 0;
                int? UserSwitched(int cmd, int val)
                {
                    if (cmd == InputSafety.ImcSetConversionMode) { setConvCalls++; conv = val; }
                    return cmd == InputSafety.ImcGetOpenStatus ? 1 : cmd == InputSafety.ImcGetConversionMode ? conv : 0;
                }
                InputSafety.RestoreImeAfterUnicodeTyping(new(true, true, "", 1, 1025), UserSwitched);
                Check(setConvCalls == 0 && conv == 1);

                var busyWrites = new List<(int Cmd, int Val)>();
                int? BusyTarget(int cmd, int val)
                {
                    if (cmd is InputSafety.ImcSetOpenStatus or InputSafety.ImcSetConversionMode) busyWrites.Add((cmd, val));
                    return null;
                }
                InputSafety.RestoreImeAfterUnicodeTyping(new(true, true, "", 1, 1025), BusyTarget);
                Check(busyWrites.Contains((InputSafety.ImcSetOpenStatus, 1)) && busyWrites.Contains((InputSafety.ImcSetConversionMode, 1025)));
            }

            // 8. Missing/unresponsive IME: CJK layout refuses with ImeStateUnknown; non-CJK proceeds.
            {
                var cjkNoWnd = InputSafety.SuppressImeForUnicodeTyping(false, true, (_, _) => 0);
                Check(!cjkNoWnd.Allowed && cjkNoWnd.RefusalDiagnostic == "ImeStateUnknown");
                var cjkHungOpen = InputSafety.SuppressImeForUnicodeTyping(true, true, (_, _) => null);
                Check(!cjkHungOpen.Allowed && cjkHungOpen.RefusalDiagnostic == "ImeStateUnknown");
                var cjkHungConv = InputSafety.SuppressImeForUnicodeTyping(true, true, (cmd, _) => cmd == InputSafety.ImcGetOpenStatus ? 1 : null);
                Check(!cjkHungConv.Allowed && cjkHungConv.RefusalDiagnostic == "ImeStateUnknown");

                var enNoWnd = InputSafety.SuppressImeForUnicodeTyping(false, false, (_, _) => 0);
                Check(enNoWnd.Allowed && !enNoWnd.Suppressed);
                var enNullOpen = InputSafety.SuppressImeForUnicodeTyping(true, false, (_, _) => null);
                Check(enNullOpen.Allowed && !enNullOpen.Suppressed);
            }
            return Task.CompletedTask;
        });
    }
    private sealed class FakeWorker(Func<string,CancellationToken,Task<string?>> reply):IIsolatedInputWorker
    {
        public bool CanStop=true,Disposed;
        public int Calls,Stops;
        public Task<string?> QueryAsync(string request,CancellationToken token){Calls++;return reply(request,token);}
        public Task<bool> StopAsync(){Stops++;return Task.FromResult(CanStop);}
        public ValueTask DisposeAsync(){Disposed=true;return ValueTask.CompletedTask;}
    }
}
