using System.Windows.Controls;
using OfficeBridgeManager.App.ViewModels;

namespace OfficeBridgeManager.App.Views;

public partial class DiagnosticsPage : Page
{
    public DiagnosticsViewModel ViewModel { get; }

    public DiagnosticsPage(DiagnosticsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }
}
