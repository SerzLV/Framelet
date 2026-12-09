using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Framelet;

internal static partial class Program
{
    private static void CrashGuardKeepsFrameletRunning(Application app, string root)
    {
        var previousFolder = CrashGuard.LogFolder;
        CrashGuard.LogFolder = Path.Combine(root, "Logs");
        CrashGuard.Reset();
        try
        {
            var start = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
            var kept = Enumerable.Range(0, 5).All(second => CrashGuard.TryRecover(new InvalidOperationException("test"), start.AddSeconds(second)));
            Require(kept && !CrashGuard.TryRecover(new InvalidOperationException("test"), start.AddSeconds(5)),
                "Framelet keeps running after a few errors but closes when it keeps failing");
            Require(CrashGuard.TryRecover(new InvalidOperationException("test"), start.AddSeconds(30)),
                "Errors long ago do not count against the app");
            CrashGuard.Reset();

            var log = File.ReadAllText(CrashGuard.LogPath);
            Require(log.Contains("System.InvalidOperationException: test", StringComparison.Ordinal)
                && log.Contains("Framelet kept running", StringComparison.Ordinal) && log.Contains("· Framelet ", StringComparison.Ordinal),
                "The error log says what failed, in which version, and whether Framelet kept running");

            File.WriteAllText(CrashGuard.LogPath, new string('x', 600 * 1024));
            CrashGuard.Log(new FormatException("after rotation"), "Test");
            Require(File.Exists(Path.Combine(CrashGuard.LogFolder, "errors.old.log")) && new FileInfo(CrashGuard.LogPath).Length < 10_000,
                "A large error log is moved aside, so it never grows without end");

            var store = new HistoryStore(Path.Combine(root, "crash-guard"));
            store.SavePreferences(new Preferences(Hotkeys: false, Language: "en"));
            var window = new MainWindow(store, IntPtr.Zero);
            CrashGuard.Install(app);
            try
            {
                var frame = new DispatcherFrame();
                app.Dispatcher.BeginInvoke(() => throw new InvalidOperationException("from a click"));
                app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
                Dispatcher.PushFrame(frame);
                var status = ((TextBlock)window.FindName("StatusText")).Text;
                Require(status == UiText.Get("UnexpectedError"), $"An unexpected error is reported and Framelet stays open ({status})");
                Require(File.ReadAllText(CrashGuard.LogPath).Contains("from a click", StringComparison.Ordinal),
                    "The error from the interface is in the log");
            }
            finally
            {
                window.Close();
                CrashGuard.Reset();
            }
        }
        finally
        {
            CrashGuard.LogFolder = previousFolder;
        }
    }
}
