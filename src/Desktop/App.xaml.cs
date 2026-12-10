using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Desktop;

public partial class App : Microsoft.UI.Xaml.Application
{
    internal static ShutdownExceptionGuard ShutdownGuard { get; } = new();
    public MainWindow? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledUiException;
    }

    private void OnUnhandledUiException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        try { args.Handled = true; } catch { }
        _ = ShutdownGuard.HandleUnhandledAsync(
            args.Exception,
            static (eventName, exception) => Program.Log?.Write("Application", eventName, exception: exception),
            () => ShowErrorCoreAsync("操作遇到错误。已显示的正文可以继续复制或导出。", "语音输入法"));
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (DesktopSmoke.IsSmoke(commandLine))
        {
            Environment.ExitCode = await DesktopSmoke.RunAsync(commandLine);
            ShutdownGuard.BeginShutdown();
            Exit();
            return;
        }
        if (StartupServiceSmoke.IsStartupSmoke(commandLine))
        {
            Environment.ExitCode = await StartupServiceSmoke.RunStartupAsync(commandLine);
            ShutdownGuard.BeginShutdown();
            Exit();
            return;
        }

        string folder = Program.DataDirectory;
        var controller = new AppController(folder,log:Program.Log);
        controller.Log.Write("Application","CreatingMainWindow");
        MainWindow = CreateWindowForLaunch(controller, Program.IsStartupLaunch);
        controller.Log.Write("Application","MainWindowCreated");
        string? startupError = null;
        try
        {
            await controller.InitializeAsync();
            startupError = controller.StartupWarning;
        }
        catch(Exception error)
        {
            controller.Log.Write("Application","ControllerInitializationFailed",exception:error);
            startupError = "配置载入未完成，请检查设置。本地数据已保留。";
        }
        if (!Program.IsStartupLaunch && startupError != null)
            await ShutdownGuard.TryShowErrorAsync(() => ShowErrorCoreAsync(startupError, "启动"));
        MainWindow.Ready();
        if (Program.IsStartupLaunch && startupError != null) MainWindow.NotifyStartupError(startupError);
    }

    internal static MainWindow CreateWindowForLaunch(AppController controller, bool startupLaunch)
    {
        var window = new MainWindow(controller);
        if (!startupLaunch) window.Activate();
        return window;
    }

    private async Task ShowErrorCoreAsync(string message, string title)
    {
        if (ShutdownGuard.IsShuttingDown) return;
        try
        {
            if (MainWindow is not { IsShuttingDown: false } window) return;
            if (window.Content is not FrameworkElement { XamlRoot: not null }) return;
            await Dialogs.MessageAsync(window, title, message);
        }
        catch { /* A closing window cannot host another dialog. */ }
    }
}
