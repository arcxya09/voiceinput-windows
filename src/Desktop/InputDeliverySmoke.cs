using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using RealtimeTranscription.Desktop.Input;
using Forms = System.Windows.Forms;

namespace RealtimeTranscription.Desktop;

/// <summary>Exercises the real delivery path against disposable, separately owned controls.</summary>
internal static class InputDeliverySmoke
{
    private const string TargetArgument = "--voiceinput-delivery-target";
    private const string ClipboardSeed = "VoiceInput isolated paste fixture seed";
    private sealed record Request(string Operation, string Mode = "plain", string Text = "", int Start = 0, int Length = 0, bool DelayPaste = false);
    private sealed record Reply(string Code, long Window = 0, long Focus = 0, uint Thread = 0, uint Process = 0,
        string Text = "", string ClipboardText = "", int PasteDown = 0, int PasteUp = 0, int PacketKeys = 0,
        int PasteMessages = 0, int DelayedPastes = 0, bool ReadOnly = false);

    // Observe the native control messages, independently of the production
    // dispatch result. A successful text readback alone would also pass for the
    // old per-character input path that this regression is meant to replace.
    private sealed class InputProbe : IDisposable
    {
        private Forms.Timer? delayedPaste;
        internal bool DelayPaste;
        internal int PasteDown, PasteUp, PacketKeys, PasteMessages, DelayedPastes;
        internal void Reset(bool delayPaste)
        {
            delayedPaste?.Dispose(); delayedPaste = null;
            DelayPaste = delayPaste;
            PasteDown = PasteUp = PacketKeys = PasteMessages = DelayedPastes = 0;
        }
        internal bool Observe(Forms.Message message, Forms.TextBoxBase? editor)
        {
            if (message.Msg == 0x0302) PasteMessages++; // WM_PASTE, if emitted by this control.
            if (DelayPaste && message.Msg == 0x0102 && message.WParam.ToInt64() == 0x16) return true; // WM_CHAR Ctrl+V.
            if (message.Msg is not (0x0100 or 0x0101)) return false;
            int key = unchecked((int)message.WParam.ToInt64());
            if (key == 0xE7 && message.Msg == 0x0100) PacketKeys++; // VK_PACKET.
            if (key != 0x56 || (GetKeyState(0x11) & 0x8000) == 0) return false;
            if (message.Msg == 0x0100) PasteDown++; else PasteUp++;
            if (!DelayPaste || message.Msg != 0x0100) return false;
            delayedPaste?.Dispose();
            delayedPaste = new Forms.Timer { Interval = 250 };
            delayedPaste.Tick += (_, _) =>
            {
                delayedPaste?.Stop();
                DelayedPastes++;
                editor?.Paste();
            };
            delayedPaste.Start();
            return true;
        }
        public void Dispose() => delayedPaste?.Dispose();
    }

    private sealed class PlainEditor(InputProbe probe) : Forms.TextBox
    {
        protected override void WndProc(ref Forms.Message message)
        { if (!probe.Observe(message, this)) base.WndProc(ref message); }
    }

    private sealed class RichEditor(InputProbe probe) : Forms.RichTextBox
    {
        protected override void WndProc(ref Forms.Message message)
        { if (!probe.Observe(message, this)) base.WndProc(ref message); }
    }

    // A self-drawn editor that only understands WM_CHAR, like many custom and
    // browser-hosted editors: it is not a standard edit control, so direct input
    // reaches it as Unicode key events rather than EM_REPLACESEL.
    private sealed class CustomEditor : Forms.Control
    {
        private readonly InputProbe probe;
        internal readonly System.Text.StringBuilder Typed = new();
        internal CustomEditor(InputProbe probe) { this.probe = probe; SetStyle(Forms.ControlStyles.Selectable, true); TabStop = true; }
        protected override void WndProc(ref Forms.Message message)
        {
            if (probe.Observe(message, null)) return;
            if (message.Msg == 0x0102) { Typed.Append((char)message.WParam.ToInt64()); return; } // WM_CHAR
            base.WndProc(ref message);
        }
    }

    // Real Win32 child HWNDs with an exact Qt window class name or an ANSI window
    // procedure so production GetClassName / IsWindowUnicode checks execute against
    // kernel window metadata rather than mocks.
    private sealed class RawSurface : IDisposable
    {
        internal delegate IntPtr RawWndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct WndClassW { public uint Style; public RawWndProc Proc; public int ClsExtra, WndExtra; public IntPtr Instance, Icon, Cursor, Background; public string? Menu; public string ClassName; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        internal struct WndClassA { public uint Style; public RawWndProc Proc; public int ClsExtra, WndExtra; public IntPtr Instance, Icon, Cursor, Background; public string? Menu; public string ClassName; }

        private readonly InputProbe probe;
        private readonly bool unicode;
        private readonly RawWndProc proc;
        internal readonly IntPtr Handle;
        internal readonly System.Text.StringBuilder Typed = new();

        internal RawSurface(IntPtr parent, InputProbe probe, string className, bool unicode)
        {
            this.probe = probe;
            this.unicode = unicode;
            proc = WndProc;
            IntPtr instance = Win32.GetModuleHandle(null);
            if (unicode)
            {
                var wc = new WndClassW { Proc = proc, Instance = instance, ClassName = className };
                _ = RegisterClassW(ref wc);
                Handle = CreateWindowExW(0, className, "", 0x40010000, 0, 0, 200, 80, parent, IntPtr.Zero, instance, IntPtr.Zero);
            }
            else
            {
                var wc = new WndClassA { Proc = proc, Instance = instance, ClassName = className };
                _ = RegisterClassA(ref wc);
                Handle = CreateWindowExA(0, className, "", 0x40010000, 0, 0, 200, 80, parent, IntPtr.Zero, instance, IntPtr.Zero);
            }
            if (Handle == IntPtr.Zero) throw new InvalidOperationException("Cannot create isolated raw surface " + className);
        }

        internal void Show(bool visible)
        {
            _ = ShowWindow(Handle, visible ? 8 : 0); // SW_SHOWNA / SW_HIDE
            if (visible) _ = BringWindowToTop(Handle);
        }

        private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
        {
            var wrapped = Forms.Message.Create(hwnd, unchecked((int)msg), w, l);
            _ = probe.Observe(wrapped, null);
            if (msg == 0x0100 && unchecked((int)w.ToInt64()) == 0x56 && (GetKeyState(0x11) & 0x8000) != 0)
            {
                Typed.Append(Forms.Clipboard.GetText(Forms.TextDataFormat.UnicodeText));
                return IntPtr.Zero;
            }
            if (msg == 0x0102 && w.ToInt64() >= 0x20) { Typed.Append((char)w.ToInt64()); return IntPtr.Zero; }
            return unicode ? DefWindowProcW(hwnd, msg, w, l) : DefWindowProcA(hwnd, msg, w, l);
        }

        public void Dispose() { if (Handle != IntPtr.Zero) _ = DestroyWindow(Handle); }
    }

    internal static bool IsTarget(string[] args) => args.Length == 2 && args[0] == TargetArgument
        && int.TryParse(args[1], out int parent) && parent > 0;

    internal static int RunTarget(string[] args)
    {
        using var form = new Forms.Form { Text = "VoiceInput isolated input fixture", Width = 640, Height = 220,
            StartPosition = Forms.FormStartPosition.CenterScreen, ShowInTaskbar = false };
        using var probe = new InputProbe();
        using var plain = new PlainEditor(probe) { Multiline = true, Dock = Forms.DockStyle.Fill };
        using var rich = new RichEditor(probe) { Dock = Forms.DockStyle.Fill, Visible = false, DetectUrls = false };
        using var custom = new CustomEditor(probe) { Dock = Forms.DockStyle.Fill, Visible = false };
        using var button = new Forms.Button { FlatStyle = Forms.FlatStyle.System, Text = "Command", Visible = false };
        form.Controls.Add(plain); form.Controls.Add(rich); form.Controls.Add(custom); form.Controls.Add(button);
        RawSurface? qtSurface = null, ansiSurface = null;
        Forms.TextBoxBase editor = plain;
        bool customActive = false;
        RawSurface? rawActive = null;
        ITfThreadMgr? tsfMgr = null;
        uint tsfTid = 0;
        // Smoke tests run on an isolated Windows desktop. Preserve an initial
        // empty/text clipboard, and refuse richer formats instead of discarding
        // them if somebody launches this fixture on their own desktop.
        string? originalText = null;
        uint ownedClipboardSequence = 0;
        bool clipboardPrepared = false;
        void PreserveClipboard()
        {
            var original = Forms.Clipboard.GetDataObject();
            var formats = original?.GetFormats(autoConvert: false) ?? [];
            string[] textFormats = [Forms.DataFormats.Text, Forms.DataFormats.UnicodeText,
                Forms.DataFormats.OemText, Forms.DataFormats.Locale, Forms.DataFormats.StringFormat];
            if (formats.Any(format => !textFormats.Contains(format, StringComparer.Ordinal)))
                throw new InvalidOperationException("The isolated paste fixture requires an empty or text-only clipboard.");
            originalText = formats.Length == 0 ? null : Forms.Clipboard.GetText(Forms.TextDataFormat.UnicodeText);
            clipboardPrepared = true;
        }
        void RestoreClipboard()
        {
            if (!clipboardPrepared || ownedClipboardSequence == 0 || GetClipboardSequenceNumber() != ownedClipboardSequence) return;
            try
            {
                if (originalText == null || originalText.Length == 0) Forms.Clipboard.Clear();
                else Forms.Clipboard.SetText(originalText, Forms.TextDataFormat.UnicodeText);
            }
            catch { } // Do not mask an earlier assertion or overwrite a newer clipboard on retry.
        }
        void Respond(Reply reply) { Console.Out.WriteLine(JsonSerializer.Serialize(reply)); Console.Out.Flush(); }
        Reply Current(string code = "Ready", string clipboardText = "")
        {
            uint thread = Win32.GetWindowThreadProcessId(form.Handle, out uint process);
            string currentText = rawActive != null ? rawActive.Typed.ToString() : customActive ? custom.Typed.ToString() : editor.Text;
            return new(code, form.Handle.ToInt64(), GetFocus().ToInt64(), thread, process, currentText,
                clipboardText, probe.PasteDown, probe.PasteUp, probe.PacketKeys, probe.PasteMessages, probe.DelayedPastes, rawActive == null && !customActive && editor.ReadOnly);
        }
        void Dispatch(Request request)
        {
            try
            {
                if (request.Operation == "Prepare")
                {
                    if (!clipboardPrepared) PreserveClipboard();
                    Forms.Clipboard.SetText(ClipboardSeed, Forms.TextDataFormat.UnicodeText);
                    ownedClipboardSequence = GetClipboardSequenceNumber();
                    probe.Reset(request.DelayPaste);
                    editor = request.Mode == "rich" ? rich : plain;
                    customActive = request.Mode == "custom";
                    rawActive = request.Mode == "qt"
                        ? (qtSurface ??= new RawSurface(form.Handle, probe, "Qt51514QWindowIcon", unicode: true))
                        : request.Mode == "ansi"
                            ? (ansiSurface ??= new RawSurface(form.Handle, probe, "VoiceInputAnsiSurface", unicode: false))
                            : null;
                    qtSurface?.Show(ReferenceEquals(rawActive, qtSurface));
                    ansiSurface?.Show(ReferenceEquals(rawActive, ansiSurface));
                    plain.Visible = rawActive == null && !customActive && ReferenceEquals(editor, plain);
                    rich.Visible = rawActive == null && !customActive && ReferenceEquals(editor, rich);
                    custom.Visible = customActive;
                    button.Visible = request.Mode == "button";
                    editor.ReadOnly = request.Mode == "readonly";
                    editor.Text = request.Text; editor.Select(request.Start, request.Length);
                    custom.Typed.Clear(); custom.Typed.Append(request.Text);
                    if (rawActive != null) { rawActive.Typed.Clear(); rawActive.Typed.Append(request.Text); }
                    if (rawActive != null) { form.Activate(); form.ActiveControl = null; _ = SetFocus(rawActive.Handle); }
                    else if (button.Visible) { button.BringToFront(); form.Activate(); button.Focus(); }
                    else if (customActive) { custom.BringToFront(); form.Activate(); custom.Focus(); }
                    else { editor.BringToFront(); form.Activate(); editor.Focus(); }
                    if (request.Mode is "no-focus" or "caret-only")
                    {
                        // Drain queued WinForms activation/focus messages before clearing focus
                        // and creating the unowned HWND caret so post-dispatch message pumping
                        // cannot tear down GUI_CARETBLINKING on headless CI runners.
                        Forms.Application.DoEvents();
                        // Remove focus only from this disposable child process.
                        // Optionally leave only a visible, HWND-owned insertion caret.
                        form.ActiveControl = null;
                        _ = SetFocus(IntPtr.Zero);
                        Forms.Application.DoEvents();
                        if (request.Mode == "caret-only" && (!CreateCaret(editor.Handle, IntPtr.Zero, 2, 14) || !ShowCaret(editor.Handle)))
                            throw new InvalidOperationException("Cannot expose the fixture's edit caret.");
                    }
                    Respond(Current());
                }
                else if (request.Operation == "Read")
                {
                    uint beforeRead = GetClipboardSequenceNumber();
                    string clipboardText = Forms.Clipboard.GetText(Forms.TextDataFormat.UnicodeText);
                    uint afterRead = GetClipboardSequenceNumber();
                    if (beforeRead == afterRead && clipboardText == request.Text) ownedClipboardSequence = afterRead;
                    Respond(Current(clipboardText: clipboardText));
                }
                else if (request.Operation == "ReplaceClipboard")
                {
                    // Simulate a later copy without moving the input focus or
                    // resetting the probe; a stale prepared paste must stop.
                    Forms.Clipboard.SetText(request.Text, Forms.TextDataFormat.UnicodeText);
                    ownedClipboardSequence = GetClipboardSequenceNumber();
                    Respond(Current(clipboardText: request.Text));
                }
                else if (request.Operation == "HoldClipboard")
                {
                    // A real competing process holds the native lock without
                    // replacing the previous result. A pipe reply confirms the
                    // lock is acquired before production CopyAsync starts.
                    if (request.Start is < 1 or > 2000 || !OpenClipboard(form.Handle))
                        throw new InvalidOperationException("Cannot acquire the fixture clipboard lock.");
                    try
                    {
                        Respond(Current("Held"));
                        Thread.Sleep(request.Start);
                    }
                    finally { CloseClipboard(); }
                }
                else if (request.Operation == "SetImeMode")
                {
                    try
                    {
                        if (tsfMgr == null && TF_CreateThreadMgr(out var created) == 0 && created != null)
                        {
                            if (created.Activate(out uint tid) == 0) { tsfMgr = created; tsfTid = tid; }
                        }
                        if (tsfMgr is ITfCompartmentMgr cm)
                        {
                            Guid gOpen = GuidCompartmentKeyboardOpenClose;
                            Guid gConv = GuidCompartmentKeyboardInputModeConversion;
                            if (cm.GetCompartment(ref gOpen, out var cOpen) == 0 && cOpen != null)
                            {
                                object vOpen = 1;
                                _ = cOpen.SetValue(tsfTid, ref vOpen);
                            }
                            if (cm.GetCompartment(ref gConv, out var cConv) == 0 && cConv != null)
                            {
                                object vConv = request.Mode == "chinese" ? 1025 : 0;
                                _ = cConv.SetValue(tsfTid, ref vConv);
                            }
                            Forms.Application.DoEvents();
                        }
                    }
                    catch { }
                    Respond(Current());
                }
                else if (request.Operation == "Exit") form.Close();
                else Respond(new("Invalid"));
            }
            catch (Exception ex) { Respond(new("Error", Text: ex.Message)); }
        }
        form.Shown += (_, _) =>
        {
            plain.Focus(); Respond(Current());
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await Console.In.ReadLineAsync() is { } line)
                    {
                        var request = line.Length <= 8192 ? JsonSerializer.Deserialize<Request>(line) : null;
                        if (request == null) break;
                        form.BeginInvoke(new Action(() => Dispatch(request)));
                    }
                }
                catch { }
                finally { try { form.BeginInvoke(new Action(form.Close)); } catch { } }
            });
        };
        new Thread(() =>
        {
            try { using var parent = Process.GetProcessById(int.Parse(args[1], CultureInfo.InvariantCulture)); parent.WaitForExit(); }
            catch { }
            Environment.Exit(0);
        }) { IsBackground = true, Name = "Input fixture parent lifetime" }.Start();
        try { Forms.Application.Run(form); }
        finally
        {
            if (tsfMgr != null) { try { _ = tsfMgr.Deactivate(); } catch { } }
            qtSurface?.Dispose(); ansiSurface?.Dispose(); RestoreClipboard();
        }
        return 0;
    }

    internal static async Task<IReadOnlyList<string>> CheckAsync()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "RealtimeTranscription.dll"));
        start.ArgumentList.Add(TargetArgument);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The isolated input target did not start.");
        _ = AllowSetForegroundWindow((uint)process.Id);
        var stderr = process.StandardError.ReadToEndAsync();
        async Task<Reply> Read()
        {
            string? line = await process.StandardOutput.ReadLineAsync(token);
            return line == null ? throw new InvalidOperationException("The isolated input target exited early.")
                : JsonSerializer.Deserialize<Reply>(line) ?? throw new InvalidOperationException("Invalid input target reply.");
        }
        async Task<Reply> Query(Request request)
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            return await Read();
        }
        static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException("Native delivery: " + message); }
        static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        static string ClipboardLines(string text) => Lines(text).Replace("\n", "\r\n", StringComparison.Ordinal);
        static bool NoInput(Reply reply) => reply.PasteDown == 0 && reply.PasteUp == 0 && reply.PacketKeys == 0
            && reply.PasteMessages == 0 && reply.DelayedPastes == 0;
        try
        {
            var initial = await Read();
            Require(initial.Code == "Ready" && initial.Process == (uint)process.Id, "The fixture identity is not the child process.");
            await TextDelivery.InitializeAsync();
            foreach (var (lockMs, manual) in new[] { (600, false), (1800, false), (1600, true) })
            {
                const string previous = "上一条识别结果";
                const string current = "本轮新的完整识别结果🧪\n第二行";
                var prepared = await Query(new("Prepare", "no-focus", "保持不变"));
                Require(prepared.Code == "Ready", "Cannot prepare contention fixture.");
                Require((await Query(new("ReplaceClipboard", Text: previous))).Code == "Ready", "Cannot seed the previous result.");
                uint before = GetClipboardSequenceNumber();
                Require((await Query(new("HoldClipboard", Start: lockMs))).Code == "Held", "The other process must hold the clipboard.");
                var clock = Stopwatch.StartNew();
                var copied = await TextDelivery.CopyAsync(current, () => !process.HasExited, token, manual:manual);
                clock.Stop();
                bool releasedInTime = lockMs == 600 || manual;
                Require(copied.State == (releasedInTime ? "Copied" : "CopyFailed"),
                    "Clipboard contention returned " + copied.State + " / " + copied.Diagnostic);
                Require(releasedInTime || (copied.Diagnostic == "ClipboardWriteBusy" && clock.ElapsedMilliseconds < 1700),
                    "Persistent contention must fail within a bounded time with the native reason.");
                string expected = releasedInTime ? ClipboardLines(current) : previous;
                var readback = await Query(new("Read", Text: expected));
                Require(readback.ClipboardText == expected && readback.Text == "保持不变" && NoInput(readback),
                    "Transient contention must replace the old result completely; failed copying must send no input.");
                Require(releasedInTime ? copied.ClipboardSequence == GetClipboardSequenceNumber()
                    : before == GetClipboardSequenceNumber(), "Clipboard sequence does not match the copy result.");
                if (!releasedInTime)
                {
                    var recovered = await TextDelivery.CopyAsync(current, () => !process.HasExited, token);
                    Require(recovered.State == "Copied" && (await Query(new("Read", Text: ClipboardLines(current)))).ClipboardText == ClipboardLines(current),
                        "The next explicit copy must recover after persistent contention clears.");
                }
            }
            const string sentence = "感觉好像就不太准确。";
            const string twoSentences = "测试一下这次的输入是否准确。看起来没有什么问题。";
            // Run before any CaptureAsync call: neither a native input target nor
            // an editable UIA control may be a prerequisite for copying text.
            foreach (string mode in new[] { "no-focus", "readonly" })
            foreach (string body in new[] { twoSentences, "🧪" + sentence + "\n" + twoSentences + "\r\n👩🏽‍🔬e\u0301" })
            {
                const string original = "Copy-only control remains unchanged.";
                var prepared = await Query(new("Prepare", mode, original));
                Require(prepared.Code == "Ready" && prepared.Process == (uint)process.Id && prepared.Window == initial.Window,
                    "The copy-only fixture could not prepare " + mode + ": " + prepared.Text);
                bool CopySafe() => !process.HasExited;
                if (mode == "no-focus")
                    Require(prepared.Focus == 0 && Win32.GetForegroundWindow() == new IntPtr(prepared.Window) && Win32.Current() == null,
                        "The copy-only fixture must have no native focus before copying.");
                else
                    Require(prepared.ReadOnly && prepared.Focus != 0, "The copy-only fixture must expose a focused read-only control.");
                var copied = await TextDelivery.CopyAsync(body, CopySafe, token);
                Require(copied.State == "Copied" && copied.Accepted == 0 && copied.ClipboardSequence.HasValue,
                    "Copy without capture failed for " + mode + ": " + copied.State + " / " + copied.Diagnostic);
                var readback = await Query(new("Read", Text: ClipboardLines(body)));
                Require(readback.Code == "Ready" && readback.Text == original && readback.ClipboardText == ClipboardLines(body)
                    && NoInput(readback) && GetClipboardSequenceNumber() == copied.ClipboardSequence,
                    mode + " must copy the complete text without sending paste, Unicode packets or editing its control.");
                if (mode == "no-focus")
                    Require(readback.Focus == 0 && Win32.GetForegroundWindow() == new IntPtr(prepared.Window) && Win32.Current() == null,
                        "Copy must not activate or focus an input control.");
            }
            {
                var prepared = await Query(new("Prepare", "button", "保持原文"));
                var current = Win32.Current();
                Require(prepared.Code == "Ready" && current != null && current.Focus == new IntPtr(prepared.Focus)
                    && Win32.IsNativeCommand(Win32.ClassName(current.Focus)), "The fixture could not focus its native button.");
                var target = await TextDelivery.CaptureAsync(current!, () => !process.HasExited, token);
                Require(target.Target == null && target.Code == "CommandControl",
                    "A native command button was accepted as a text target.");
            }
            {
                Reply prepared = new("Pending");
                NativeTarget? caret = null;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    _ = SetForegroundWindow(new IntPtr(initial.Window));
                    if (attempt > 0) await Task.Delay(40, token);
                    prepared = await Query(new("Prepare", "caret-only", "原文", Start: 2));
                    for (int poll = 0; poll < 10; poll++)
                    {
                        caret = Win32.Current();
                        if (caret is { CaretOnly: true }) break;
                        await Task.Delay(15, token);
                    }
                    if (prepared.Code == "Ready" && prepared.Focus == 0 && caret is { CaretOnly: true }) break;
                }
                Require(prepared.Code == "Ready" && prepared.Focus == 0 && caret is { CaretOnly: true }
                    && caret.Window == new IntPtr(prepared.Window) && caret.Process == prepared.Process,
                    "A visible edit caret in the active window could not be recovered without keyboard focus.");
                var target = new InputTarget(caret!, "", "");
                var blocked = await TextDelivery.SendAsync(target, sentence, () => !process.HasExited, token);
                Require(blocked.State == "Blocked" && blocked.Diagnostic == "NoKeyboardFocus", "An edit caret alone permitted Ctrl+V.");
                var typed = await TextDelivery.TypeAsync(target, sentence, () => !process.HasExited, token);
                var read = await Query(new("Read", Text: ClipboardSeed));
                Require(typed.State == "Sent" && typed.Diagnostic == "EditReplaceSelection" && read.Text == "原文" + sentence
                    && read.Focus == 0 && NoInput(read) && read.ClipboardText == ClipboardSeed,
                    "Caret-only insertion must use the same edit HWND without activating it or sending keyboard input.");
            }
            foreach (string mode in new[] { "plain", "rich" })
            foreach (var sample in new[]
            {
                (Initial: "", Start: 0, Length: 0, Text: sentence, Delayed: false),
                (Initial: "", Start: 0, Length: 0, Text: twoSentences, Delayed: false),
                (Initial: "前文旧词后文", Start: 2, Length: 2, Text: sentence, Delayed: false),
                (Initial: "前文旧词后文", Start: 2, Length: 2, Text: twoSentences, Delayed: false),
                (Initial: "", Start: 0, Length: 0, Text: "🧪" + sentence + "e\u0301👩🏽‍🔬", Delayed: false),
                (Initial: "", Start: 0, Length: 0, Text: new string('中', 127) + "🧪" + sentence, Delayed: false),
                (Initial: "", Start: 0, Length: 0, Text: sentence + "\r\n" + twoSentences + "\r\n🧪e\u0301", Delayed: false),
                (Initial: "", Start: 0, Length: 0, Text: sentence + "\n" + twoSentences + "\r🧪e\u0301", Delayed: false),
                (Initial: "", Start: 0, Length: 0, Text: twoSentences, Delayed: true)
            })
            {
                var prepared = await Query(new("Prepare", mode, sample.Initial, sample.Start, sample.Length, sample.Delayed));
                Require(prepared.Code == "Ready", "The fixture could not prepare " + mode + ": " + prepared.Text);
                Require(prepared.Process == (uint)process.Id && prepared.Window == initial.Window, "The fixture moved to a foreign window.");
                var native = new NativeTarget(new IntPtr(prepared.Window), new IntPtr(prepared.Focus), prepared.Thread, prepared.Process);
                _ = SetForegroundWindow(native.Window);
                for (int i = 0; Win32.Observe(native) != RealtimeTranscription.Core.FocusObservation.Stable && i < 50; i++)
                    await Task.Delay(20, token);
                bool Safe() => !process.HasExited && native.Process == (uint)process.Id && Win32.Current() == native;
                Require(Safe(), "The isolated control could not obtain foreground focus.");
                var capture = await TextDelivery.CaptureAsync(native, Safe, token);
                Require(capture.Target != null, "The production target capture rejected " + mode + ": " + capture.Code);
                try
                {
                    var result = await TextDelivery.SendAsync(capture.Target!, sample.Text, Safe, token);
                    Require(result.State == "PasteSent" && result.Accepted == 4,
                        "The production input path stopped unexpectedly: " + result.State + " / " + result.Diagnostic + " / " + result.Message);
                    string expected = sample.Initial[..sample.Start] + sample.Text + sample.Initial[(sample.Start + sample.Length)..];
                    Reply readback = new("Pending");
                    // WinForms plain edit exposes CRLF; rich edit exposes LF.
                    // CF_UNICODETEXT uses Windows CRLF. Every non-newline
                    // character must remain exact in clipboard and control.
                    string expectedClipboard = ClipboardLines(sample.Text);
                    for (int i = 0; i < 50; i++)
                    {
                        readback = await Query(new("Read", Text: expectedClipboard));
                        Require(readback.Code == "Ready", "The fixture read failed: " + readback.Text);
                        if (Lines(readback.Text) == Lines(expected) && readback.PasteUp == 1) break;
                        await Task.Delay(20, token);
                    }
                    Require(Lines(readback.Text) == Lines(expected), mode + " text mismatch. Expected fixture=" + JsonSerializer.Serialize(expected)
                        + "; actual fixture=" + JsonSerializer.Serialize(readback.Text));
                    Require(readback.PasteDown == 1 && readback.PasteUp == 1 && readback.PacketKeys == 0 && readback.PasteMessages <= 1,
                        mode + " must receive one Ctrl+V gesture and no per-character Unicode input: "
                        + $"down={readback.PasteDown}, up={readback.PasteUp}, packets={readback.PacketKeys}, WM_PASTE={readback.PasteMessages}");
                    Require(readback.ClipboardText == expectedClipboard, mode + " clipboard did not retain the full recognition result with Windows line endings.");
                    Require(readback.DelayedPastes == (sample.Delayed ? 1 : 0), mode + " delayed clipboard consumption did not run as requested.");
                }
                finally { await TextDelivery.ReleaseAsync(capture.Target!); }
            }
            foreach (var scenario in new[]
            {
                (Mode: "plain", ReplaceClipboard: false, NativeOnly: false),
                (Mode: "plain", ReplaceClipboard: true, NativeOnly: false),
                (Mode: "rich", ReplaceClipboard: false, NativeOnly: false),
                (Mode: "rich", ReplaceClipboard: true, NativeOnly: false),
                (Mode: "plain", ReplaceClipboard: false, NativeOnly: true)
            })
            {
                string mode = scenario.Mode;
                bool replaceClipboard = scenario.ReplaceClipboard;
                const string original = "原有正文";
                string body = twoSentences + "\n🧪e\u0301👩🏽‍🔬";
                const string newerClipboard = "A later independent copy must survive.";
                var prepared = await Query(new("Prepare", mode, original, Start: original.Length));
                Require(prepared.Code == "Ready" && prepared.Process == (uint)process.Id && prepared.Window == initial.Window,
                    "The prepared-copy fixture could not prepare " + mode + ": " + prepared.Text);
                var native = new NativeTarget(new IntPtr(prepared.Window), new IntPtr(prepared.Focus), prepared.Thread, prepared.Process);
                _ = SetForegroundWindow(native.Window);
                for (int i = 0; Win32.Observe(native) != RealtimeTranscription.Core.FocusObservation.Stable && i < 50; i++)
                    await Task.Delay(20, token);
                bool Safe() => !process.HasExited && native.Process == (uint)process.Id && Win32.Current() == native;
                Require(Safe(), "The prepared-copy control could not obtain foreground focus.");
                // Exercise the Win10 fallback with a real native control and
                // empty UIA identities: this path must not depend on Capture.
                var capture = scenario.NativeOnly
                    ? new TargetCapture(new InputTarget(native, "", ""), "Ready", "Native-only smoke target")
                    : await TextDelivery.CaptureAsync(native, Safe, token);
                Require(capture.Target != null, "The prepared-copy control could not be captured: " + capture.Code);
                try
                {
                    var copied = await TextDelivery.CopyAsync(body, Safe, token);
                    Require(copied.State == "Copied" && copied.Accepted == 0 && copied.ClipboardSequence.HasValue,
                        "The production copy did not prepare a sequence for later paste.");
                    var copiedOnly = await Query(new("Read", Text: ClipboardLines(body)));
                    Require(copiedOnly.Code == "Ready" && copiedOnly.Text == original && copiedOnly.ClipboardText == ClipboardLines(body)
                        && NoInput(copiedOnly) && GetClipboardSequenceNumber() == copied.ClipboardSequence,
                        "Preparing a copy must leave the target unchanged and inject no input.");
                    uint expectedSequence = copied.ClipboardSequence!.Value;
                    if (replaceClipboard)
                    {
                        var replaced = await Query(new("ReplaceClipboard", Text: newerClipboard));
                        expectedSequence = GetClipboardSequenceNumber();
                        Require(replaced.Code == "Ready" && replaced.ClipboardText == newerClipboard
                            && expectedSequence != copied.ClipboardSequence && Safe(),
                            "The fixture must replace the clipboard without changing the captured input target.");
                    }
                    var delivered = await TextDelivery.SendAsync(capture.Target!, body, Safe, token,
                        preparedSequence: copied.ClipboardSequence);
                    Require(delivered.State == (replaceClipboard ? "Blocked" : "PasteSent") && delivered.Accepted == (replaceClipboard ? 0 : 4),
                        "Prepared clipboard delivery returned an unexpected result: " + delivered.State + " / " + delivered.Diagnostic);
                    string expectedClipboard = replaceClipboard ? newerClipboard : ClipboardLines(body);
                    string expectedText = replaceClipboard ? original : original + body;
                    Reply readback = new("Pending");
                    for (int i = 0; i < 50; i++)
                    {
                        readback = await Query(new("Read", Text: expectedClipboard));
                        Require(readback.Code == "Ready", "The prepared-copy fixture read failed: " + readback.Text);
                        if (Lines(readback.Text) == Lines(expectedText) && (replaceClipboard || readback.PasteUp == 1)) break;
                        await Task.Delay(20, token);
                    }
                    Require(Lines(readback.Text) == Lines(expectedText) && readback.ClipboardText == expectedClipboard
                        && GetClipboardSequenceNumber() == expectedSequence,
                        "Prepared paste must reuse its copy without an additional clipboard write or replacing a newer copy.");
                    Require(replaceClipboard ? NoInput(readback) : readback.PasteDown == 1 && readback.PasteUp == 1
                        && readback.PacketKeys == 0 && readback.PasteMessages <= 1 && readback.DelayedPastes == 0,
                        replaceClipboard ? "A replaced clipboard must block paste and leave the editor untouched."
                            : "Prepared clipboard paste must send exactly one Ctrl+V and no Unicode packet input.");
                }
                finally { await TextDelivery.ReleaseAsync(capture.Target!); }
            }
            foreach (var (mode, body) in new[]
            {
                ("plain", sentence + "\n" + twoSentences + "🧪e\u0301"),
                ("rich", twoSentences + "e\u0301👩🏽‍🔬"),
                ("custom", "🧪" + sentence + twoSentences + "e\u0301👩🏽‍🔬")
            })
            {
                const string original = "原有正文";
                var prepared = await Query(new("Prepare", mode, original, Start: original.Length));
                Require(prepared.Code == "Ready" && prepared.Process == (uint)process.Id && prepared.Window == initial.Window && prepared.Focus != 0,
                    "The direct-input fixture could not prepare " + mode + ": " + prepared.Text);
                uint seedSequence = GetClipboardSequenceNumber();
                var native = new NativeTarget(new IntPtr(prepared.Window), new IntPtr(prepared.Focus), prepared.Thread, prepared.Process);
                _ = SetForegroundWindow(native.Window);
                for (int i = 0; Win32.Observe(native) != RealtimeTranscription.Core.FocusObservation.Stable && i < 50; i++)
                    await Task.Delay(20, token);
                Require(Win32.Current() == native, "The direct-input control could not obtain foreground focus.");
                var typed = await TextDelivery.TypeAsync(new InputTarget(native, "", ""), body, () => !process.HasExited, token);
                Require(typed.State == "Sent" && (mode == "custom"
                    ? typed.Diagnostic is "UnicodeInput" or "UnicodeInputImeClosed"
                    : typed.Diagnostic == "EditReplaceSelection"),
                    mode + " direct input returned " + typed.State + " / " + typed.Diagnostic);
                string expected = original + body;
                Reply readback = new("Pending");
                for (int i = 0; i < 50; i++)
                {
                    readback = await Query(new("Read", Text: ClipboardSeed));
                    Require(readback.Code == "Ready", "The direct-input fixture read failed: " + readback.Text);
                    if (Lines(readback.Text) == Lines(expected)) break;
                    await Task.Delay(20, token);
                }
                Require(Lines(readback.Text) == Lines(expected), mode + " direct input mismatch. Expected=" + JsonSerializer.Serialize(expected)
                    + "; actual=" + JsonSerializer.Serialize(readback.Text));
                Require(readback.ClipboardText == ClipboardSeed && GetClipboardSequenceNumber() == seedSequence,
                    mode + " direct input must leave the clipboard untouched.");
                Require(readback.PasteDown == 0 && readback.PasteUp == 0 && readback.PasteMessages == 0
                    && readback.PacketKeys == (mode == "custom" ? body.Length : 0),
                    mode + " direct input used the wrong channel: " + $"down={readback.PasteDown}, packets={readback.PacketKeys}, WM_PASTE={readback.PasteMessages}");
            }
            // When a CJK TSF IME (e.g. Microsoft Pinyin) is active on this host,
            // verify Unicode direct input temporarily suppresses ConversionMode and
            // restores Chinese mode (1025) instead of leaving the user in English (0),
            // and leaves English mode (0) untouched without issuing IME toggles.
            {
                var prepared = await Query(new("Prepare", "custom", ""));
                Require(prepared.Code == "Ready" && prepared.Focus != 0, "The TSF IME fixture could not prepare.");
                uint seedSequence = GetClipboardSequenceNumber();
                var native = new NativeTarget(new IntPtr(prepared.Window), new IntPtr(prepared.Focus), prepared.Thread, prepared.Process);
                _ = SetForegroundWindow(native.Window);
                for (int i = 0; Win32.Observe(native) != RealtimeTranscription.Core.FocusObservation.Stable && i < 50; i++)
                    await Task.Delay(20, token);
                Require((await Query(new("SetImeMode", "chinese"))).Code == "Ready", "The TSF IME fixture failed to set Chinese mode.");
                IntPtr ime = Win32.ImmGetDefaultIMEWnd(native.Focus);
                if (ime != IntPtr.Zero
                    && Win32.ImeControl(ime, RealtimeTranscription.Core.InputSafety.ImcGetOpenStatus, 0) is not (null or 0)
                    && Win32.ImeControl(ime, RealtimeTranscription.Core.InputSafety.ImcGetConversionMode, 0) == 1025)
                {
                    const string tsfChineseSample = "测试 VoiceInput 3.0.6：输入后仍保持中文模式！";
                    var typed = await TextDelivery.TypeAsync(new InputTarget(native, "", ""), tsfChineseSample, () => !process.HasExited, token);
                    Require(typed.State == "Sent" && typed.Diagnostic == "UnicodeInputImeClosed",
                        "TSF Chinese IME direct input returned " + typed.State + " / " + typed.Diagnostic);
                    Reply readback = new("Pending");
                    for (int i = 0; i < 50; i++)
                    {
                        readback = await Query(new("Read", Text: ClipboardSeed));
                        if (readback.Text == tsfChineseSample) break;
                        await Task.Delay(20, token);
                    }
                    Require(readback.Text == tsfChineseSample && readback.ClipboardText == ClipboardSeed
                        && GetClipboardSequenceNumber() == seedSequence && readback.PasteDown == 0 && readback.PasteUp == 0
                        && readback.PacketKeys == tsfChineseSample.Length,
                        "TSF Chinese IME direct input corrupted text or fell back to clipboard paste.");
                    int? openAfter = Win32.ImeControl(ime, RealtimeTranscription.Core.InputSafety.ImcGetOpenStatus, 0);
                    int? convAfter = Win32.ImeControl(ime, RealtimeTranscription.Core.InputSafety.ImcGetConversionMode, 0);
                    Require(openAfter != 0 && convAfter == 1025,
                        $"TSF Chinese IME mode was not restored after direct input (open={openAfter}, conv={convAfter}).");

                    var preparedEng = await Query(new("Prepare", "custom", ""));
                    Require(preparedEng.Code == "Ready", "The TSF English IME fixture could not prepare.");
                    uint engSeed = GetClipboardSequenceNumber();
                    Require((await Query(new("SetImeMode", "english"))).Code == "Ready", "The TSF IME fixture failed to set English mode.");
                    if (Win32.ImeControl(ime, RealtimeTranscription.Core.InputSafety.ImcGetConversionMode, 0) == 0)
                    {
                        const string tsfEnglishSample = "English mode stays untouched.";
                        var typedEng = await TextDelivery.TypeAsync(new InputTarget(native, "", ""), tsfEnglishSample, () => !process.HasExited, token);
                        Require(typedEng.State == "Sent" && typedEng.Diagnostic == "UnicodeInput",
                            "TSF English IME direct input returned " + typedEng.State + " / " + typedEng.Diagnostic);
                        Reply readEng = new("Pending");
                        for (int i = 0; i < 50; i++)
                        {
                            readEng = await Query(new("Read", Text: ClipboardSeed));
                            if (readEng.Text == tsfEnglishSample) break;
                            await Task.Delay(20, token);
                        }
                        Require(readEng.Text == tsfEnglishSample && GetClipboardSequenceNumber() == engSeed
                            && Win32.ImeControl(ime, RealtimeTranscription.Core.InputSafety.ImcGetConversionMode, 0) == 0,
                            "TSF English IME direct input failed or mutated English mode.");
                    }
                }
            }
            // Multi-line text is never typed as keys into a non-edit control: it must
            // report that nothing was sent so the caller can use whole-text paste.
            {
                var prepared = await Query(new("Prepare", "custom", ""));
                var native = new NativeTarget(new IntPtr(prepared.Window), new IntPtr(prepared.Focus), prepared.Thread, prepared.Process);
                _ = SetForegroundWindow(native.Window);
                for (int i = 0; Win32.Observe(native) != RealtimeTranscription.Core.FocusObservation.Stable && i < 50; i++)
                    await Task.Delay(20, token);
                var skipped = await TextDelivery.TypeAsync(new InputTarget(native, "", ""), sentence + "\n" + twoSentences, () => !process.HasExited, token);
                var untouched = await Query(new("Read", Text: ClipboardSeed));
                Require(skipped.State == "Unsupported" && skipped.Accepted == 0 && skipped.Diagnostic == "ControlCharacters"
                    && untouched.Text == "" && NoInput(untouched), "Multi-line direct input must send nothing and defer to paste.");
            }
            var beforeFocusChange = await Query(new("Prepare", Text: "original control"));
            Require(beforeFocusChange.Code == "Ready", "The focus-change fixture could not prepare.");
            var originalNative = new NativeTarget(new IntPtr(beforeFocusChange.Window), new IntPtr(beforeFocusChange.Focus),
                beforeFocusChange.Thread, beforeFocusChange.Process);
            const string movedOriginal = "new control ";
            var changed = await Query(new("Prepare", "rich", movedOriginal, Start: movedOriginal.Length));
            Require(changed.Code == "Ready" && changed.Process == (uint)process.Id && changed.Window == initial.Window
                && changed.Focus != beforeFocusChange.Focus && Win32.Current() != originalNative, "The fixture did not move focus to its other control.");
            var recaptured = await TextDelivery.CaptureAsync(originalNative, () => !process.HasExited, token);
            Require(recaptured.Target?.Native.Focus == new IntPtr(changed.Focus),
                "Key-down captured a stale child handle after the editor moved focus within the anchored window.");
            var foreign = await TextDelivery.CaptureAsync(originalNative with { Window = new IntPtr(beforeFocusChange.Focus) },
                () => !process.HasExited, token);
            Require(foreign.Target == null, "Capture followed focus outside its original top-level window.");
            await TextDelivery.ReleaseAsync(recaptured.Target!);
            // Within the original window, delivery follows the control that has focus
            // now, as an IME commits at the current caret.
            var followed = await TextDelivery.SendAsync(new InputTarget(originalNative, "", ""), twoSentences, () => !process.HasExited, token);
            Require(followed.State == "PasteSent" && followed.Accepted == 4, "Paste did not follow focus inside the original window: " + followed.State + " / " + followed.Diagnostic);
            Reply moved = new("Pending");
            for (int i = 0; i < 50; i++)
            {
                moved = await Query(new("Read", Text: twoSentences));
                if (Lines(moved.Text) == Lines(movedOriginal + twoSentences) && moved.PasteUp == 1) break;
                await Task.Delay(20, token);
            }
            Require(Lines(moved.Text) == Lines(movedOriginal + twoSentences) && moved.PasteDown == 1 && moved.PasteUp == 1 && moved.PacketKeys == 0,
                "The newly focused control did not receive exactly one paste.");
            // Qt (VK_PACKET key_recorder punctuation bug) and ANSI custom windows must
            // send zero packet keys and defer cleanly to atomic whole-text paste.
            const string fullwidthClauses = "而且说实话，这次就算真被锤死了，估计也就是让颜宁比较丢人。";
            foreach (var (mode, expectedClass, expectedDiagnostic) in new[]
            {
                ("qt", "Qt51514QWindowIcon", "QtUnicodePacket"),
                ("ansi", "VoiceInputAnsiSurface", "AnsiWindow")
            })
            {
                const string prefix = "上一句。";
                var prepared = await Query(new("Prepare", mode, prefix));
                Require(prepared.Code == "Ready" && prepared.Focus != 0
                    && Win32.ClassName(new IntPtr(prepared.Focus)) == expectedClass
                    && Win32.IsWindowUnicode(new IntPtr(prepared.Focus)) == (mode == "qt"),
                    "The " + mode + " direct-input refusal fixture could not prepare: " + prepared.Code + " / " + prepared.Text);
                uint seedSequence = GetClipboardSequenceNumber();
                var native = new NativeTarget(new IntPtr(prepared.Window), new IntPtr(prepared.Focus), prepared.Thread, prepared.Process);
                _ = SetForegroundWindow(native.Window);
                for (int i = 0; Win32.Observe(native) != RealtimeTranscription.Core.FocusObservation.Stable && i < 50; i++)
                    await Task.Delay(20, token);
                var target = new InputTarget(native, "", "");
                var refused = await TextDelivery.TypeAsync(target, fullwidthClauses, () => !process.HasExited, token);
                var untouched = await Query(new("Read", Text: ClipboardSeed));
                Require(refused.State == "Unsupported" && refused.Accepted == 0 && refused.Diagnostic == expectedDiagnostic
                    && untouched.Text == prefix && untouched.ClipboardText == ClipboardSeed
                    && GetClipboardSequenceNumber() == seedSequence && NoInput(untouched),
                    mode + " direct input refusal failed: " + refused.State + " / " + refused.Diagnostic);
                var pasted = await TextDelivery.SendAsync(target, fullwidthClauses, () => !process.HasExited, token);
                Require(pasted.State == "PasteSent" && pasted.Accepted == 4,
                    mode + " fallback paste failed: " + pasted.State + " / " + pasted.Diagnostic);
                Reply delivered = new("Pending");
                for (int i = 0; i < 50; i++)
                {
                    delivered = await Query(new("Read", Text: fullwidthClauses));
                    if (delivered.Text == prefix + fullwidthClauses && delivered.PasteUp == 1) break;
                    await Task.Delay(20, token);
                }
                Require(delivered.Text == prefix + fullwidthClauses && delivered.PacketKeys == 0
                    && delivered.PasteDown == 1 && delivered.PasteUp == 1,
                    mode + " fallback paste corrupted fullwidth clauses: " + JsonSerializer.Serialize(delivered.Text));
            }
            return ["Native clipboard contention: a 600 ms competing lock recovers with the current full text; a 1800 ms lock fails within budget, preserves the previous result, sends no input, and permits the next explicit copy",
                "Copy without UIA capture succeeds with no native focus and with a read-only control, preserving complete Chinese text, emoji and multiple lines while leaving controls, focus and input-message counters unchanged",
                "A prepared copy is pasted once into independent plain and rich controls without another clipboard write, including a native-only target without UIA capture; a newer clipboard prevents all paste input and remains untouched",
                "Production full-text clipboard delivery reads back both reported Chinese examples in independent plain and rich edit controls, including selection replacement, emoji, long text, multiple lines and delayed paste; each receives exactly one Ctrl+V, zero Unicode packet keys, and retains the complete result on the clipboard",
                "Direct input inserts into plain and rich edit controls with EM_REPLACESEL and into a self-drawn WM_CHAR editor with Unicode key events, preserving Chinese text, emoji and combining marks, without touching the clipboard or sending a paste gesture; multi-line text sends nothing to a non-edit control and defers to paste",
                "Qt (Qt51514QWindowIcon) and ANSI native windows refuse Unicode packet typing with zero leaked events and deliver complete fullwidth Chinese clauses through atomic paste",
                "When focus moves to another control in the same window, paste follows the current focus and delivers exactly once"];
        }
        finally
        {
            try { process.StandardInput.Close(); } catch { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } catch { } }
            _ = await stderr;
            await TextDelivery.ShutdownAsync();
        }
    }

    private static readonly Guid GuidCompartmentKeyboardOpenClose = new("58273AAD-01BB-4164-95C6-755BA0B5162D");
    private static readonly Guid GuidCompartmentKeyboardInputModeConversion = new("CCF05DD8-4A87-11D7-A6E2-00065B84435C");

    [ComImport, Guid("AA80E801-2021-11D2-93E0-0060B067B86E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfThreadMgr
    {
        int Activate(out uint ptid);
        int Deactivate();
        int CreateDocumentMgr(out IntPtr ppdim);
        int EnumDocumentMgrs(out IntPtr ppenum);
        int GetFocus(out IntPtr ppdimFocus);
        int SetFocus(IntPtr pdimFocus);
        int AssociateFocus(IntPtr hwnd, IntPtr pdimNew, out IntPtr ppdimPrev);
        int IsThreadFocus([MarshalAs(UnmanagedType.Bool)] out bool pfThreadFocus);
        int GetFunctionProvider(ref Guid clsid, out IntPtr ppFuncProv);
        int EnumFunctionProviders(out IntPtr ppenum);
        int GetGlobalCompartment(out ITfCompartmentMgr ppCompMgr);
    }

    [ComImport, Guid("7DCF57AC-18AD-438B-824D-979BFFB74B7C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfCompartmentMgr
    {
        int GetCompartment(ref Guid rguid, out ITfCompartment ppcomp);
        int ClearCompartment(uint tid, ref Guid rguid);
        int EnumCompartments(out IntPtr ppenum);
    }

    [ComImport, Guid("BB08F7A9-607A-4384-8623-056892B64371"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfCompartment
    {
        int SetValue(uint tid, [In] ref object pvarValue);
        int GetValue(out object pvarValue);
    }

    [DllImport("msctf.dll")] private static extern int TF_CreateThreadMgr(out ITfThreadMgr pptim);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
    [DllImport("user32.dll")] private static extern bool CreateCaret(IntPtr window, IntPtr bitmap, int width, int height);
    [DllImport("user32.dll")] private static extern bool ShowCaret(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref RawSurface.WndClassW wc);
    [DllImport("user32.dll", CharSet = CharSet.Ansi)] private static extern ushort RegisterClassA(ref RawSurface.WndClassA wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr CreateWindowExA(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr DefWindowProcA(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
}
