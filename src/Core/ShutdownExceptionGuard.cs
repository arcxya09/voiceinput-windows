namespace RealtimeTranscription.Core;

/// <summary>
/// Prevents WinUI dispatcher unhandled-exception handlers from throwing or recursing when a window
/// is closing, already displaying an error dialog, or encountering repeated UI callback faults.
/// </summary>
public sealed class ShutdownExceptionGuard
{
    public const int MaxUnhandledLogs = 32;
    public const int MaxShutdownIgnoredLogs = 3;
    public const int MaxSuppressedReentrantLogs = 3;

    private int shuttingDown;
    private int showingError;
    private int totalUnhandledLogs;
    private int shutdownIgnoredLogs;
    private int suppressedReentrantLogs;

    public bool IsShuttingDown => Volatile.Read(ref shuttingDown) != 0;
    public bool IsShowingError => Volatile.Read(ref showingError) != 0;
    public int TotalUnhandledLogCount => Volatile.Read(ref totalUnhandledLogs);
    public int ShutdownIgnoredLogCount => Volatile.Read(ref shutdownIgnoredLogs);
    public int SuppressedReentrantLogCount => Volatile.Read(ref suppressedReentrantLogs);

    public void BeginShutdown() => Interlocked.Exchange(ref shuttingDown, 1);

    public async Task TryShowErrorAsync(Func<Task>? showErrorAsync)
    {
        if (IsShuttingDown || showErrorAsync == null) return;
        if (Interlocked.CompareExchange(ref showingError, 1, 0) != 0) return;
        try
        {
            if (!IsShuttingDown)
                await showErrorAsync().ConfigureAwait(false);
        }
        catch
        {
            // Never allow an error dialog failure on a closing window to escape.
        }
        finally
        {
            Interlocked.Exchange(ref showingError, 0);
        }
    }

    public async Task HandleUnhandledAsync(
        Exception? exception,
        Action<string, Exception?>? log,
        Func<Task>? showErrorAsync)
    {
        try
        {
            if (IsShuttingDown)
            {
                if (Interlocked.Increment(ref shutdownIgnoredLogs) <= MaxShutdownIgnoredLogs)
                    SafeLog(log, "ShutdownUiExceptionIgnored", exception);
                return;
            }

            if (Interlocked.CompareExchange(ref showingError, 1, 0) != 0)
            {
                if (Interlocked.Increment(ref suppressedReentrantLogs) <= MaxSuppressedReentrantLogs)
                    SafeLog(log, "UnhandledUiExceptionSuppressed", exception);
                return;
            }

            try
            {
                Interlocked.Exchange(ref suppressedReentrantLogs, 0);
                int count = Interlocked.Increment(ref totalUnhandledLogs);
                if (count <= MaxUnhandledLogs)
                    SafeLog(log, "UnhandledUiException", exception);
                else if (count == MaxUnhandledLogs + 1)
                    SafeLog(log, "UnhandledUiExceptionLogLimitReached", exception);

                if (!IsShuttingDown && showErrorAsync != null)
                    await showErrorAsync().ConfigureAwait(false);
            }
            catch
            {
                // Swallowing dialog/window COM failures (e.g. 0x800710DD on a closing WinUI Window)
                // prevents AsyncVoidMethodBuilder / DispatcherQueue from re-posting the exception
                // and starving WM_QUIT in an infinite unhandled-exception loop.
            }
            finally
            {
                Interlocked.Exchange(ref showingError, 0);
            }
        }
        catch
        {
            // Never fault the returned task.
        }
    }

    private static void SafeLog(Action<string, Exception?>? log, string eventName, Exception? exception)
    {
        try { log?.Invoke(eventName, exception); }
        catch { }
    }
}
