using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Desktop.Input;

internal record UiaRequest(string Operation, long Window = 0, long Focus = 0, uint Thread = 0,
    uint Process = 0, string? Text = null, uint ClipboardSequence = 0);
internal record UiaResponse(string Code, uint? ClipboardSequence = null, string Framework = "", string? Text = null);

// The same executable hosts one hidden worker. Only target metadata and the final
// text to copy are sent here; no audio or credentials. Requests are never logged.
// Its stdin/stdout handles are private inherited pipes, and parent exit terminates the worker.
public static class UiaWorker
{
    public const string Argument = "--voiceinput-uia-worker";
    private static int parentId;
    public static bool IsWorker(string[] args)
    {
        if (args.Length != 2 || args[0] != Argument || !int.TryParse(args[1], out int id) || id <= 0) return false;
        parentId = id; return true;
    }
    public static void Run()
    {
        var monitor = new Thread(() =>
        {
            try { using var parent = Process.GetProcessById(parentId); parent.WaitForExit(); }
            catch { }
            Environment.Exit(0);
        }) { IsBackground = true, Name = "UIA parent lifetime" };
        monitor.Start();
        // The worker inspects UIA metadata on one MTA thread.
        try
        {
            while (Console.In.ReadLine() is { } line)
            {
                UiaResponse reply;
                try
                {
                    var request = line.Length <= ClipboardPaste.MaxCharacters * 6 + 4096 ? JsonSerializer.Deserialize<UiaRequest>(line) : null;
                    reply = request == null ? new("Unavailable") : Handle(request);
                }
                catch { reply = new("Unavailable"); }
                Console.Out.WriteLine(JsonSerializer.Serialize(reply)); Console.Out.Flush();
            }
        }
        catch (IOException) { }
    }
    private static UiaResponse Handle(UiaRequest request)
    {
        if (request.Operation == "Ping") return new("Ready");
        // Only automatic paste preparation needs a native focus guard.
        if (request.Operation is "Copy" or "CopyManual" or "PrepareNativePaste")
        {
            if (request.Text is null || !ClipboardPaste.IsSupportedText(request.Text)) return new("ClipboardTextUnsupported");
            string diagnostic;
            uint? sequence = request.Operation != "PrepareNativePaste"
                ? NativeClipboard.Copy(request.Text, request.ClipboardSequence, out diagnostic, manual: request.Operation == "CopyManual")
                : NativeClipboard.Prepare(request.Text,
                    new(new IntPtr(request.Window), new IntPtr(request.Focus), request.Thread, request.Process),
                    request.ClipboardSequence, out diagnostic);
            return sequence is null ? new(diagnostic) : new("Ready", ClipboardSequence: sequence);
        }
        if (request.Operation == "Inspect")
            return Inspect(new(new IntPtr(request.Window), new IntPtr(request.Focus), request.Thread, request.Process));
        if (request.Operation == "ReadAnchor")
            return ReadAnchor(new(new IntPtr(request.Window), new IntPtr(request.Focus), request.Thread, request.Process));
        return new("Unavailable");
    }

    // Bounded (<= 256 chars), zero-admin local anchor readback for post-delivery user edit learning.
    // Never reads password controls and never pulls DocumentRange.GetText(-1).
    private static UiaResponse ReadAnchor(NativeTarget native)
    {
        if (Win32.ObserveWindow(native) != FocusObservation.Stable) return new("Unavailable");
        if (native.Focus != IntPtr.Zero && Win32.EditIsPassword(native.Focus)) return new("PasswordBlocked");
        var element = AutomationElement.FocusedElement;
        if (element == null || !BelongsToTarget(element, native)) return new("Unavailable");
        try
        {
            if (element.Current.IsPassword) return new("PasswordBlocked");
        }
        catch { return new("Unavailable"); }

        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) && tpObj is TextPattern textPattern)
            {
                var selection = textPattern.GetSelection();
                if (selection is { Length: > 0 } && selection[0] != null)
                {
                    var range = selection[0].Clone();
                    try { range.ExpandToEnclosingUnit(System.Windows.Automation.Text.TextUnit.Paragraph); }
                    catch
                    {
                        try { range.ExpandToEnclosingUnit(System.Windows.Automation.Text.TextUnit.Line); }
                        catch { return new("Unavailable"); }
                    }
                    string snippet = range.GetText(PostDeliveryLearning.MaxAnchorReadChars) ?? "";
                    if (snippet.Length > 0 && Win32.ObserveWindow(native) == FocusObservation.Stable)
                        return new("Ready", Text: JsonCodec.Take(snippet, PostDeliveryLearning.MaxAnchorReadChars));
                }
            }
        }
        catch { }

        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern valuePattern
                && !valuePattern.Current.IsReadOnly)
            {
                string val = valuePattern.Current.Value ?? "";
                if (val.Length is > 0 and <= 512 && Win32.ObserveWindow(native) == FocusObservation.Stable)
                    return new("Ready", Text: JsonCodec.Take(val, PostDeliveryLearning.MaxAnchorReadChars));
            }
        }
        catch { }

        return new("Unavailable");
    }
    // Delivery-time check of the element focused now, which may differ from the
    // one captured at key-down. Password fields are ordinary text input: anything
    // the keyboard can type into is a valid target.
    private static UiaResponse Inspect(NativeTarget native)
    {
        if (Win32.Observe(native) != FocusObservation.Stable) return new("Unavailable");
        var element = AutomationElement.FocusedElement;
        if (element == null) return new("Unavailable");
        if (!BelongsToTarget(element, native)) return new("Unavailable");
        string code;
        if (!element.Current.IsEnabled) code = "Disabled";
        else if (Editability(element) is bool writable) code = writable ? "Ready" : "ReadOnly";
        else
        {
            var kind = element.Current.ControlType;
            code = kind == ControlType.Button || kind == ControlType.CheckBox || kind == ControlType.RadioButton ||
                   kind == ControlType.MenuItem || kind == ControlType.Slider || kind == ControlType.Hyperlink
                ? "CommandControl" : "Ready";
        }
        string framework = "";
        try { framework = element.Current.FrameworkId ?? ""; } catch { }
        return Win32.Observe(native) == FocusObservation.Stable ? new(code, Framework: framework) : new("Unavailable");
    }
    // Unknown capability is not proof that ordinary Ctrl+V is unsupported.
    // A writable ValuePattern also wins over a read-only TextPattern: some
    // providers expose both patterns for different views of the same editor.
    private static bool? Editability(AutomationElement element)
    {
        bool? valueWritable = null, textWritable = null;
        // Some providers implement only one pattern correctly. A broken
        // secondary pattern must not erase a known read-only result from the first.
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
                valueWritable = !((ValuePattern)value).Current.IsReadOnly;
        }
        catch { }
        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var text))
            {
                var textPattern = (TextPattern)text;
                if (textPattern.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is bool readOnly)
                    textWritable = !readOnly;
            }
        }
        catch { }
        if (valueWritable == true || textWritable == true) return true;
        if ((valueWritable == false || textWritable == false) && TrustsReadOnly(element)) return false;
        return null;
    }
    // A read-only verdict is reliable only for a real text box in a native UI
    // framework. Browser engines (Chromium/Electron apps such as Obsidian, VS Code,
    // Notion; Firefox) report the focused document or a contenteditable editor's
    // container as read-only while the caret is in an editable region, so that
    // verdict is treated as unknown and native input decides.
    private static bool TrustsReadOnly(AutomationElement element)
    {
        try
        {
            if (element.Current.ControlType != ControlType.Edit) return false;
            return element.Current.FrameworkId is not ("Chrome" or "Gecko");
        }
        catch { return false; }
    }
    private static bool BelongsToTarget(AutomationElement element, NativeTarget native)
    {
        for (int depth = 0; depth < 24 && element != null; depth++)
        {
            var hwnd = new IntPtr(element.Current.NativeWindowHandle);
            // A focused virtual element may be hosted above or below the
            // native focus. A concrete sibling HWND is a different control.
            if (hwnd != IntPtr.Zero)
                return hwnd == native.Focus || Win32.IsChild(native.Focus, hwnd) ||
                    ((hwnd == native.Window || Win32.IsChild(native.Window, hwnd)) && Win32.IsChild(hwnd, native.Focus));
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        return false;
    }

}

internal sealed class UiaProcess : IIsolatedInputWorker
{
    private readonly Process process;
    public UiaProcess()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位辅助功能工作进程。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, System.Reflection.Assembly.GetEntryAssembly()!.GetName().Name + ".dll"));
        start.ArgumentList.Add(UiaWorker.Argument); start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        process = Process.Start(start) ?? throw new InvalidOperationException("辅助功能工作进程未启动。");
    }
    public async Task<string?> QueryAsync(string request, CancellationToken token)
    {
        if (process.HasExited) return null;
        await process.StandardInput.WriteLineAsync(request.AsMemory(), token);
        await process.StandardInput.FlushAsync(token);
        string? reply = await process.StandardOutput.ReadLineAsync(token);
        return reply?.Length <= 4096 ? reply : null;
    }
    public async Task<bool> StopAsync()
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
            return process.HasExited;
        }
        catch { try { return process.HasExited; } catch { return false; } }
    }
    public ValueTask DisposeAsync() { process.Dispose(); return ValueTask.CompletedTask; }
}
