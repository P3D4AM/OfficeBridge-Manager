using System.Windows.Controls;
using OfficeBridgeManager.App.ViewModels;

namespace OfficeBridgeManager.App.Views;

public partial class ReportsPage : Page
{
    public ReportsViewModel ViewModel { get; }

    public ReportsPage(ReportsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }
}
