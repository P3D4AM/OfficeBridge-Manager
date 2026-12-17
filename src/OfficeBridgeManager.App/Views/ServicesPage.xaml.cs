using System.Windows.Controls;
using OfficeBridgeManager.App.ViewModels;

namespace OfficeBridgeManager.App.Views;

public partial class ServicesPage : Page
{
    public ServicesViewModel ViewModel { get; }

    public ServicesPage(ServicesViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }
}
