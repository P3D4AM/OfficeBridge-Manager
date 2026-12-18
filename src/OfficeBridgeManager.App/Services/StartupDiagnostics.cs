using System.Windows;
using System.Windows.Threading;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Infrastructure.Storage;
using Serilog;

namespace OfficeBridgeManager.App.Services;

/// <summary>
/// Installs the process-wide safety net BEFORE any other startup step can fail:
/// <list type="bullet">
/// <item><see cref="AppDomain.UnhandledException"/> — fatal errors (also written as a standalone crash report),</item>
/// <item><see cref="Application.DispatcherUnhandledException"/> — UI-thread errors (logged, then shown with the log path),</item>
/// <item><see cref="TaskScheduler.UnobservedTaskException"/> — fire-and-forget task failures (logged, marked observed).</item>
/// </list>
/// Every handler writes to <see cref="StartupLog"/> (%LOCALAPPDATA%\OfficeBridgeManager\Logs)
/// and to Serilog. No settings values or secrets are ever written.
/// </summary>
public static class StartupDiagnostics
{
    private static bool _installed;

    public static void Install()
    {
        if (_installed)
        {
            return;
        }

        _installed = true;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        Application.Current.DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            StartupLog.Exception(ex, "AppDomain.UnhandledException (process terminating)", fatal: true);
            StartupLog.WriteCrashReport(ex, source: nameof(AppDomain.UnhandledException));
            Log.Fatal(ex, "Fatal unhandled exception (AppDomain)");
        }
        else
        {
            StartupLog.Info("AppDomain.UnhandledException with a non-exception object: " + e.ExceptionObject);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        StartupLog.Exception(e.Exception, "TaskScheduler.UnobservedTaskException");
        Log.Warning(e.Exception, "Unobserved task exception (marked observed)");
        e.SetObserved();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        StartupLog.Exception(e.Exception, "Dispatcher (UI thread)");
        Log.Error(e.Exception, "Unhandled UI exception");

        MessageBox.Show(
            "خطای غیرمنتظره در رابط کاربری رخ داد:" + Environment.NewLine
            + e.Exception.GetType().Name + " — " + e.Exception.Message + Environment.NewLine + Environment.NewLine
            + "جزئیات کامل (نوع، پیام، Stack Trace و مرحله وقوع) در مسیر زیر ثبت شد:" + Environment.NewLine
            + StartupLog.LogsDirectory,
            WellKnown.ProductName,
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        // Keep the app alive for recoverable UI failures; the full evidence is on disk.
        e.Handled = true;
    }
}
