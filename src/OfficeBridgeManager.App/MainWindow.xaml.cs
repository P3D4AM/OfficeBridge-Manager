using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using OfficeBridgeManager.App.ViewModels;
using OfficeBridgeManager.App.Views;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Storage;

namespace OfficeBridgeManager.App;

/// <summary>Shell window: RTL sidebar navigation + content frame.</summary>
public partial class MainWindow
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, Func<Page>> _pageFactories;

    public MainWindow(IServiceProvider services)
    {
        _services = services;

        // Page factories MUST be created before InitializeComponent: the
        // sidebar can raise SelectionChanged while the XAML is being parsed
        // (any selected item), and the handler navigates through this
        // dictionary. With IsSelected removed from the XAML this no longer
        // happens, but the initialization order stays defensive.
        _pageFactories = new Dictionary<string, Func<Page>>
        {
            ["Dashboard"] = () => services.GetRequiredService<DashboardPage>(),
            ["Wizard"] = () => services.GetRequiredService<WizardPage>(),
            ["Services"] = () => services.GetRequiredService<ServicesPage>(),
            ["Diagnostics"] = () => services.GetRequiredService<DiagnosticsPage>(),
            ["Reports"] = () => services.GetRequiredService<ReportsPage>(),
            ["Backups"] = () => services.GetRequiredService<BackupsPage>(),
            ["Settings"] = () => services.GetRequiredService<SettingsPage>(),
        };

        StartupLog.RunStage("MainWindow XAML parse", InitializeComponent);

        Services.UiNavigator.NavigateRequested += key => Dispatcher.BeginInvoke(() => NavigateTo(key));

        // First-run users land on the wizard; everyone else on the dashboard.
        var settings = services.GetRequiredService<Core.Abstractions.ISettingsService>().Current;
        var initialPage = settings.InitialSetupCompleted ? "Dashboard" : "Wizard";
        StartupLog.RunStage("Navigate first page (" + initialPage + ")", () => NavigateTo(initialPage));
    }

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0 || NavList.SelectedItem is not ListBoxItem item)
        {
            return;
        }

        var key = item.Tag?.ToString();
        if (key is not null)
        {
            NavigateTo(key);
        }
    }

    private void NavigateTo(string key)
    {
        if (_pageFactories.TryGetValue(key, out var factory))
        {
            var page = factory();
            if (!ReferenceEquals(ContentFrame.Content, page))
            {
                // Keep the sidebar selection in sync when navigation was requested elsewhere.
                foreach (var item in NavList.Items.OfType<ListBoxItem>()
                             .Where(i => i.Tag?.ToString() == key))
                {
                    NavList.SelectedItem = item;
                }

                ContentFrame.Navigate(page);

                // Pages with reloadable data refresh themselves on arrival.
                if (page is ServicesPage servicesPage)
                {
                    _ = servicesPage.ViewModel.RefreshAsync();
                }
                else if (page is ReportsPage reportsPage)
                {
                    _ = reportsPage.ViewModel.ReloadAsync();
                }
                else if (page is BackupsPage backupsPage)
                {
                    _ = backupsPage.ViewModel.ReloadAsync();
                }
            }
        }
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        // Current dictionary decides; default is dark.
        var isDark = Resources.MergedDictionaries
            .Any(d => d.Source?.OriginalString.Contains("ThemeDark", StringComparison.OrdinalIgnoreCase) ?? false);
        App.ApplyTheme(isDark ? ThemePreference.Light : ThemePreference.Dark, applyLibraryTheme: true);

        var settings = _services.GetRequiredService<Core.Abstractions.ISettingsService>().Current;
        settings.Theme = isDark ? ThemePreference.Light : ThemePreference.Dark;
        _ = _services.GetRequiredService<Core.Abstractions.ISettingsService>().SaveAsync(settings, CancellationToken.None);
    }
}
