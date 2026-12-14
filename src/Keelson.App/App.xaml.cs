using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Keelson.Windows;

namespace Keelson;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private readonly ManualResetEventSlim _rendered = new(false);

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        PrepareBundleExtractDirectory();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            CrashReport.Show("Keelson hit an unexpected error and has to close.", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashReport.Show("Keelson hit an unexpected background error.", args.Exception);
            args.SetObserved();
        };
        DispatcherUnhandledException += OnDispatcherUnhandled;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupSession? session = null;
        try
        {
            base.OnStartup(e);
            session = OpenSession();
            var trace = session.Trace;
            trace.Mark($"build version={BuildStamp.Version} commit={BuildStamp.Commit} timestamp={BuildStamp.BuiltAtUtc}");
            trace.Mark("command line: " + Environment.CommandLine);
            trace.Mark($"process start pid={Environment.ProcessId} parent={ProcessFacts.ParentProcessId()}");
            trace.Mark("elevation " + ProcessFacts.Elevation());
            trace.Mark("elevation relaunch: not used. app.manifest requestedExecutionLevel is requireAdministrator, so this process does not start another copy.");

            if (!ProcessFacts.IsElevated())
            {
                trace.Mark("stopping: this process is not elevated. No second process will be started.");
                MessageBox.Show(
                    "Keelson is not running as administrator, so it will close. It did not start another copy." + Environment.NewLine + Environment.NewLine +
                    "Right-click Keelson.exe and choose Run as administrator." + Environment.NewLine + Environment.NewLine +
                    session.Log.FilePath,
                    "Keelson",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }

            try
            {
                _singleInstance = new Mutex(true, @"Local\Keelson.SingleInstance", out var created);
                if (!created)
                {
                    trace.Mark("stopping: another Keelson process already holds the single-instance lock. This process will exit without waiting.");
                    MessageBox.Show(
                        "Keelson is already running. This copy will close without waiting." + Environment.NewLine + Environment.NewLine +
                        "If no window is visible, end the existing Keelson process in Task Manager and start it once." + Environment.NewLine + Environment.NewLine +
                        session.Log.FilePath,
                        "Keelson",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    Shutdown(0);
                    return;
                }

                trace.Mark("single instance: this process owns the lock");
            }
            catch (Exception ex)
            {
                trace.Mark("single instance lock failed: " + ex.Message + ". Continuing with this process.");
            }
            var diagnose = e.Args.Any(argument => string.Equals(argument, "--diagnose", StringComparison.OrdinalIgnoreCase));
            trace.Mark(diagnose ? "argument --diagnose is present" : "argument --diagnose is absent");
            if (diagnose)
            {
                var summary = StartupReport.Summary(session.Log.FilePath);
                trace.Mark("diagnose summary written below");
                session.Log.Info(summary);
                StartupReport.WriteToParentConsole(summary);
                MessageBox.Show(summary, "Keelson diagnose", MessageBoxButton.OK, MessageBoxImage.Information);
                trace.Mark("diagnose message box closed");
            }

            trace.Mark("watchdog armed for 15 seconds");
            ArmWatchdog(session);
            trace.Mark("entering MainViewModel constructor");
            var model = new MainViewModel(new WindowsMigrationService(session.Log), session.Log, trace);
            trace.Mark("left MainViewModel constructor");
            trace.Mark("entering MainWindow constructor");
            var window = new MainWindow(model, trace, _rendered);
            trace.Mark("left MainWindow constructor");
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Topmost = true;
            trace.Mark("entering Window.Show");
            window.Show();
            window.Activate();
            trace.Mark($"left Window.Show IsVisible={window.IsVisible} WindowState={window.WindowState} Left={window.Left:F0} Top={window.Top:F0}");
        }
        catch (Exception ex)
        {
            try
            {
                session?.Log.Error("startup exception", ex);
            }
            catch (Exception)
            {
                // CrashReport writes the same exception again if this log is already unavailable.
            }

            CrashReport.Show("Keelson failed while starting.", ex);
            Shutdown(1);
        }
    }

    private static StartupSession OpenSession()
    {
        var log = new FileOperationLog();
        CrashReport.Attach(log);
        return new StartupSession(log, new StartupTrace(log));
    }

    private void ArmWatchdog(StartupSession session)
    {
        _ = Task.Run(() =>
        {
            if (_rendered.Wait(TimeSpan.FromSeconds(15)))
            {
                session.Trace.Mark("watchdog: window rendered within 15 seconds");
                return;
            }

            session.Trace.Mark("watchdog: window has not rendered within 15 seconds. The last numbered line above is where startup stopped.");
            try
            {
                MessageBox.Show(
                    "Keelson is still running, but its window has not appeared within 15 seconds." + Environment.NewLine + Environment.NewLine +
                    "The last numbered line in the log is the step it reached:" + Environment.NewLine +
                    session.Log.FilePath,
                    "Keelson",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                session.Trace.Mark("watchdog message box failed: " + ex.Message);
            }
        });
    }

    private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        args.Handled = true;
        CrashReport.Show("Keelson hit an unexpected error.", args.Exception);
        Shutdown(1);
    }

    private static void PrepareBundleExtractDirectory()
    {
        // The single-file host extracts native libraries before managed code runs.
        // Setting the variable here only affects a process this one starts, and this one starts none.
        try
        {
            var current = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
            if (!string.IsNullOrWhiteSpace(current))
                return;
            var temp = Path.GetTempPath();
            if (string.IsNullOrWhiteSpace(temp))
                return;
            var folder = Path.Combine(temp, "KeelsonBundle");
            Directory.CreateDirectory(folder);
            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", folder);
        }
        catch (Exception)
        {
            // Temp may be unwritable. Extraction for this process already finished.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}

internal sealed class StartupSession
{
    public StartupSession(FileOperationLog log, StartupTrace trace)
    {
        Log = log;
        Trace = trace;
    }

    public FileOperationLog Log { get; }
    public StartupTrace Trace { get; }
}
