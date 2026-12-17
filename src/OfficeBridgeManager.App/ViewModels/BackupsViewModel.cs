using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>One backup version row.</summary>
public partial class BackupRowViewModel : ObservableObject
{
    public required string Id { get; init; }

    public required DateTime CreatedAtUtc { get; init; }

    public required string Summary { get; init; }

    public required string Source { get; init; }

    public string Display =>
        $"{CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} — {Summary}";

    public string ToolTip =>
        "شناسه: " + Id + Environment.NewLine + "منبع: " + Source;
}

/// <summary>Backup management page.</summary>
public partial class BackupsViewModel : ViewModelBase
{
    private readonly IBackupService _backups;

    public ObservableCollection<BackupRowViewModel> Backups { get; } = new();

    [ObservableProperty]
    private BackupRowViewModel? _selectedBackup;

    [ObservableProperty]
    private string? _bannerText;

    [ObservableProperty]
    private bool _bannerIsError;

    public BackupsViewModel(IBackupService backups)
    {
        _backups = backups;
    }

    [RelayCommand]
    public async Task ReloadAsync()
    {
        await RunBusyAsync("بارگذاری نسخه‌ها…", async ct =>
        {
            Backups.ReplaceAll((await _backups.ListBackupsAsync(ct)).Select(b => new BackupRowViewModel
            {
                Id = b.Id,
                CreatedAtUtc = b.CreatedAtUtc,
                Summary = b.CapturedSummary ?? "—",
                Source = b.Source,
            }));
            SelectedBackup = Backups.FirstOrDefault();
        });
    }

    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        await RunBusyAsync("تهیه نسخه پشتیبان…", async ct =>
        {
            var entry = await _backups.CreateBackupAsync("دستی — از رابط کاربری", ct);
            BannerIsError = false;
            BannerText = entry is null
                ? "چیزی برای پشتیبان‌گیری وجود ندارد (نصب اولیه)."
                : "نسخه پشتیبان تهیه شد: " + entry.Id + " (" + entry.CapturedSummary + ")";
            await ReloadAsync();
        });
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (SelectedBackup is null)
        {
            BannerIsError = true;
            BannerText = "ابتدا یک نسخه را انتخاب کنید.";
            return;
        }

        var choice = System.Windows.MessageBox.Show(
            "بازگردانی نسخه «" + SelectedBackup.Id + "» انجام شود؟ وضعیت فعلی ابتدا پشتیبان‌گیری می‌شود.",
            "بازگردانی نسخه",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);
        if (choice != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        await RunBusyAsync("بازگردانی نسخه…", async ct =>
        {
            var outcome = await _backups.RestoreBackupAsync(SelectedBackup.Id, ct);
            BannerIsError = !outcome.Success;
            BannerText = outcome.Report;
            await ReloadAsync();
        });
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedBackup is null)
        {
            BannerIsError = true;
            BannerText = "ابتدا یک نسخه را انتخاب کنید.";
            return;
        }

        var choice = System.Windows.MessageBox.Show(
            "نسخه «" + SelectedBackup.Id + "» حذف شود؟",
            "حذف نسخه",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning);
        if (choice != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        await RunBusyAsync("حذف نسخه…", async ct =>
        {
            await _backups.DeleteBackupAsync(SelectedBackup.Id, ct);
            BannerIsError = false;
            BannerText = "نسخه حذف شد.";
            await ReloadAsync();
        });
    }
}
