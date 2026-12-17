using System.Windows;
using System.Windows.Controls;
using OfficeBridgeManager.App.ViewModels;

namespace OfficeBridgeManager.App.Views;

public partial class WizardPage : Page
{
    public WizardViewModel ViewModel { get; }

    public WizardPage(WizardViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnLogBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        // Keep the live log scrolled to the newest line.
        if (sender is TextBox box && !box.IsReadOnly)
        {
            return;
        }

        var textBox = sender as TextBox;
        if (textBox is not null)
        {
            textBox.ScrollToEnd();
        }
    }
}
