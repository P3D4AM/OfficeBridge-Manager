using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>Main shell state (title, theme label, version).</summary>
public partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private string _pageTitle = "داشبورد";

    [ObservableProperty]
    private bool _isDarkTheme = true;

    public string ProductTitle => WellKnown.ProductName;

    public string VersionText => "نسخه ۰.۱.۰";

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        global::OfficeBridgeManager.App.App.ApplyTheme(value ? ThemePreference.Dark : ThemePreference.Light, applyLibraryTheme: true);
    }
}
