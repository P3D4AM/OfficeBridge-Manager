using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>Base view model with busy tracking helpers.</summary>
public abstract class ViewModelBase : ObservableObject
{
    private bool _isBusy;
    private string? _busyText;

    public bool IsBusy
    {
        get => _isBusy;
        protected set => SetProperty(ref _isBusy, value);
    }

    public string? BusyText
    {
        get => _busyText;
        protected set => SetProperty(ref _busyText, value);
    }

    protected async Task RunBusyAsync(string text, Func<CancellationToken, Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        BusyText = text;
        try
        {
            await work(CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }
}

/// <summary>Simple thread-safe observable collection updater.</summary>
public static class ObservableCollectionExtensions
{
    public static void ReplaceAll<T>(this ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items)
        {
            collection.Add(item);
        }
    }
}
