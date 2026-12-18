using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using OfficeBridgeManager.App.Services;
using OfficeBridgeManager.App.ViewModels;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure;
using OfficeBridgeManager.Infrastructure.Storage;
using Serilog;

namespace OfficeBridgeManager.App;

/// <summary>Composition root, culture and global exception handling.</summary>
public partial class App : Application
{
    private ServiceProvider? _services;

    public IServiceProvider Services => _services ?? throw new InvalidOperationException("DI container is not ready yet.");

    protected override void OnStartup(StartupEventArgs e)
    {
        // The safety net must be installed before ANYTHING can fail — this is
        // deliberately the first statement. Every later step (DI build, settings
        // load, theme, window creation) is observable in the startup log even
        // when the process dies, including the exact stage, exception type,
        // message and stack trace.
        StartupDiagnostics.Install();
        StartupLog.StartRun(typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown");

        base.OnStartup(e);

        try
        {
            StartupLog.RunStage("Culture initialization", () =>
            {
                var faCulture = CultureInfo.GetCultureInfo("fa-IR");
                CultureInfo.DefaultThreadCurrentCulture = faCulture;
                CultureInfo.DefaultThreadCurrentUICulture = faCulture;
            });

            // Serilog is configured eagerly (it used to live behind a lazy DI
            // factory that nothing resolved, which made every Log.* call a
            // silent no-op and produced no log files at all).
            StartupLog.RunStage("Serilog bootstrap", () =>
            {
                Log.Logger = new LoggerConfiguration()
                    .MinimumLevel.Information()
                    .WriteTo.File(
                        Path.Combine(StartupLog.LogsDirectory, "app-.log"),
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 14)
                    .CreateLogger();
            });

            var services = StartupLog.RunStage("DI container build", BuildContainer);
            _services = services;

            var settings = StartupLog.RunStage("Settings load", () =>
            {
                var current = services.GetRequiredService<ISettingsService>().Current;
                services.GetRequiredService<IPathProvider>().EnsureDirectories();
                return current;
            });

            StartupLog.RunStage("Theme apply", () => ApplyTheme(settings.Theme, applyLibraryTheme: true));

            // Host-key confirmations raised inside the SSH stack during a
            // deployment are surfaced by the wizard through this interaction.
            StartupLog.RunStage("SSH interaction wiring", () =>
            {
                var ssh = services.GetRequiredService<ISshService>();
                var interaction = services.GetRequiredService<UiDeploymentInteraction>();
                ssh.HostKeyConfirmationRequired += (info, ct) => interaction.ConfirmHostKeyAsync(info, ct);
            });

            var window = StartupLog.RunStage("MainWindow creation", () => new MainWindow(services));
            MainWindow = window;

            StartupLog.RunStage("Show MainWindow", () => window.Show());

            StartupLog.Info("STARTUP COMPLETE — MainWindow shown; initial page: "
                + (settings.InitialSetupCompleted ? "Dashboard" : "Wizard"));
        }
        catch (Exception exception)
        {
            HandleFatalStartupFailure(exception);
        }
    }

    private void HandleFatalStartupFailure(Exception exception)
    {
        // RunStage already logged the failing stage; record the crash again as
        // a standalone report and give the user the concrete log location.
        StartupLog.WriteCrashReport(exception, source: "App.OnStartup");
        Log.Fatal(exception, "Startup failed");

        MessageBox.Show(
            "برنامه در راه‌اندازی با خطا متوقف شد:" + Environment.NewLine
            + exception.GetType().Name + " — " + exception.Message + Environment.NewLine + Environment.NewLine
            + "شرح کامل خطا (مرحله وقوع، Stack Trace و خطاهای داخلی) در مسیر زیر ثبت شده است:" + Environment.NewLine
            + StartupLog.LogsDirectory,
            WellKnown.ProductName,
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        Environment.Exit(101);
    }

    internal static void ApplyTheme(ThemePreference preference, bool applyLibraryTheme)
    {
        var dictionaries = Current.Resources.MergedDictionaries;

        // Remove ONLY our own theme dictionaries. The WPF-UI library dictionary
        // (pack://application:,,,/Wpf.Ui;component/Resources/Theme/Dark.xaml)
        // also contains "Theme" in its source — removing it breaks every
        // WPF-UI color token and makes the library's own theme switch a no-op.
        for (var i = dictionaries.Count - 1; i >= 0; i--)
        {
            var source = dictionaries[i].Source?.OriginalString;
            if (source is not null
                && (source.EndsWith("ThemeDark.xaml", StringComparison.OrdinalIgnoreCase)
                    || source.EndsWith("ThemeLight.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                dictionaries.RemoveAt(i);
            }
        }

        var themePath = preference == ThemePreference.Light ? "Resources/ThemeLight.xaml" : "Resources/ThemeDark.xaml";
        dictionaries.Insert(0, new ResourceDictionary { Source = new Uri(themePath, UriKind.Relative) });

        if (applyLibraryTheme)
        {
            var libraryTheme = preference switch
            {
                ThemePreference.Light => Wpf.Ui.Appearance.ApplicationTheme.Light,
                _ => Wpf.Ui.Appearance.ApplicationTheme.Dark,
            };
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(libraryTheme);
        }
    }

    private ServiceProvider BuildContainer()
    {
        var services = new ServiceCollection();

        services.AddInfrastructure();

        // The deployment interaction (host-key + summary dialogs) and view models.
        services.AddSingleton<UiDeploymentInteraction>();
        services.AddSingleton<IDeploymentInteraction>(sp => sp.GetRequiredService<UiDeploymentInteraction>());

        services.AddSingleton<MainViewModel>();
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<WizardViewModel>();
        services.AddSingleton<ServicesViewModel>();
        services.AddSingleton<DiagnosticsViewModel>();
        services.AddSingleton<ReportsViewModel>();
        services.AddSingleton<BackupsViewModel>();
        services.AddSingleton<SettingsViewModel>();

        services.AddSingleton(sp => new Views.DashboardPage(sp.GetRequiredService<DashboardViewModel>()));
        services.AddSingleton(sp => new Views.WizardPage(sp.GetRequiredService<WizardViewModel>()));
        services.AddSingleton(sp => new Views.ServicesPage(sp.GetRequiredService<ServicesViewModel>()));
        services.AddSingleton(sp => new Views.DiagnosticsPage(sp.GetRequiredService<DiagnosticsViewModel>()));
        services.AddSingleton(sp => new Views.ReportsPage(sp.GetRequiredService<ReportsViewModel>()));
        services.AddSingleton(sp => new Views.BackupsPage(sp.GetRequiredService<BackupsViewModel>()));
        services.AddSingleton(sp => new Views.SettingsPage(sp.GetRequiredService<SettingsViewModel>()));

        return services.BuildServiceProvider();
    }
}
