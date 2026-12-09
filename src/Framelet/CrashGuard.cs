using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Framelet;

/// <summary>
/// Keeps Framelet running when a mistake in the app throws an exception nobody expected, and writes what happened to
/// an error log, so the problem can be reported and fixed. The log stays on this computer.
/// </summary>
internal static class CrashGuard
{
    // More errors than this within the window means the app is stuck failing; it then closes instead of looping.
    private const int ErrorLimit = 5;
    private static readonly TimeSpan ErrorWindow = TimeSpan.FromSeconds(10);
    private const long MaximumLogSize = 512 * 1024;
    private static readonly object Gate = new();
    private static readonly Queue<DateTime> RecentErrors = new();

    internal static string LogFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Framelet", "Logs");

    internal static string LogPath => Path.Combine(LogFolder, "errors.log");

    /// <summary>Raised on the UI thread after an error was logged and Framelet kept running.</summary>
    internal static event Action? Recovered;

    internal static void Install(Application app)
    {
        app.DispatcherUnhandledException += OnUiError;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error)
                Log(error, e.IsTerminating ? "Background thread, Framelet closed" : "Background thread");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log(e.Exception, "Background task");
            e.SetObserved();
        };
    }

    /// <summary>Logs an error and decides whether Framelet can keep running.</summary>
    internal static bool TryRecover(Exception error, DateTime nowUtc)
    {
        bool recoverable;
        lock (Gate)
        {
            RecentErrors.Enqueue(nowUtc);
            while (RecentErrors.Count > 0 && nowUtc - RecentErrors.Peek() > ErrorWindow)
                RecentErrors.Dequeue();
            recoverable = RecentErrors.Count <= ErrorLimit;
        }
        Log(error, recoverable ? "Interface, Framelet kept running" : "Interface, repeated errors, Framelet closed");
        return recoverable;
    }

    /// <summary>Appends the error to the log. Logging never throws.</summary>
    internal static void Log(Exception error, string context)
    {
        Trace.WriteLine(error);
        try
        {
            var entry = new StringBuilder()
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" · Framelet ").Append(typeof(CrashGuard).Assembly.GetName().Version?.ToString(3))
                .Append(" · Windows ").Append(Environment.OSVersion.Version)
                .Append(" · ").AppendLine(context)
                .AppendLine(error.ToString())
                .AppendLine()
                .ToString();
            lock (Gate)
            {
                Directory.CreateDirectory(LogFolder);
                var log = new FileInfo(LogPath);
                if (log.Exists && log.Length > MaximumLogSize)
                    File.Move(log.FullName, Path.Combine(LogFolder, "errors.old.log"), overwrite: true);
                File.AppendAllText(LogPath, entry, Encoding.UTF8);
            }
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Trace.WriteLine(logError);
        }
    }

    /// <summary>Forgets earlier errors; for tests.</summary>
    internal static void Reset()
    {
        lock (Gate)
            RecentErrors.Clear();
    }

    private static void OnUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = TryRecover(e.Exception, DateTime.UtcNow);
        if (!e.Handled)
            return;
        try
        {
            Recovered?.Invoke();
        }
        catch (Exception error)
        {
            // Telling the user must not start another round of errors.
            Log(error, "Error message");
        }
    }
}
