using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace Framelet;

public partial class App : Application
{
    private Mutex? _instance;
    private EventWaitHandle? _showRequest;
    private RegisteredWaitHandle? _requestListener;

    internal IntPtr InitialForeground { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var startInTray = e.Args.Any(arg => string.Equals(arg, LoginStartup.TrayArgument, StringComparison.OrdinalIgnoreCase));
        // After an update the previous copy is still closing; it must let go of the single-instance lock first.
        UpdateInstaller.WaitForPrevious(e.Args);
        _instance = new Mutex(false, @"Local\Framelet.Desktop.Instance", out var firstInstance);
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Framelet.Desktop.Show");
        if (!firstInstance)
        {
            if (!startInTray)
                _showRequest.Set();
            Shutdown();
            return;
        }

        CrashGuard.Install(this);
        InitialForeground = Native.GetForegroundWindow();
        base.OnStartup(e);
        var workspace = new MainWindow();
        MainWindow = workspace;
        _requestListener = ThreadPool.RegisterWaitForSingleObject(_showRequest,
            (_, _) => Dispatcher.InvokeAsync(workspace.OpenFromSecondLaunch), null, Timeout.Infinite, false);
        if (startInTray)
            new WindowInteropHelper(workspace).EnsureHandle();
        else
            workspace.Show();
        if (UpdateInstaller.WasUpdated(e.Args))
        {
            UpdateInstaller.RemoveLeftovers(UpdateInstaller.ReplaceableExecutable);
            workspace.ReportUpdated();
        }
        _ = RemoveOldCopiesAsync();
    }

    private static async Task RemoveOldCopiesAsync()
    {
        // Wait until startup has finished, so cleanup does not slow it down.
        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        try
        {
            BundleCleanup.RemoveOldCopies(AppContext.BaseDirectory, DateTime.UtcNow);
            UpdateInstaller.RemoveLeftovers(UpdateInstaller.ReplaceableExecutable);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        OcrService.Shutdown();
        _requestListener?.Unregister(null);
        _showRequest?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
