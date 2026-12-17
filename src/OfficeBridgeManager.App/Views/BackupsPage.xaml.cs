using System.Windows.Controls;
using OfficeBridgeManager.App.ViewModels;

namespace OfficeBridgeManager.App.Views;

public partial class BackupsPage : Page
{
    public BackupsViewModel ViewModel { get; }

    public BackupsPage(BackupsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }
}
