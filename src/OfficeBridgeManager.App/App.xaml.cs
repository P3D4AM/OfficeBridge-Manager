using System.Globalization;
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
        base.OnStartup(e);

        var faCulture = CultureInfo.GetCultureInfo("fa-IR");
        CultureInfo.DefaultThreadCurrentCulture = faCulture;
        CultureInfo.DefaultThreadCurrentUICulture = faCulture;

        _services = BuildContainer();

        var settings = _services.GetRequiredService<ISettingsService>().Current;
        ApplyTheme(settings.Theme, applyLibraryTheme: true);

        // Host-key confirmations raised inside the SSH stack during a
        // deployment are surfaced by the wizard through this interaction.
        var ssh = _services.GetRequiredService<ISshService>();
        var interaction = _services.GetRequiredService<UiDeploymentInteraction>();
        ssh.HostKeyConfirmationRequired += (info, ct) => interaction.ConfirmHostKeyAsync(info, ct);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var mainWindow = new MainWindow(_services);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    internal static void ApplyTheme(ThemePreference preference, bool applyLibraryTheme)
    {
        var dictionaries = Current.Resources.MergedDictionaries;
        for (var i = dictionaries.Count - 1; i >= 0; i--)
        {
            if (dictionaries[i].Source?.OriginalString.Contains("Theme", StringComparison.OrdinalIgnoreCase) ?? false)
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

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception");
        MessageBox.Show(
            "خطای غیرمنتظره‌ای رخ داد:" + Environment.NewLine + e.Exception.Message
            + Environment.NewLine + "جزئیات در فایل لاگ ثبت شد.",
            WellKnown.ProductName,
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
