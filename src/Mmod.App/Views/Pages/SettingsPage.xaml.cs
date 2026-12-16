using System.Windows;
using System.Windows.Controls;

namespace Mmod.App.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnNumberBoxValueChanged(object sender, Wpf.Ui.Controls.NumberBoxValueChangedEventArgs e)
    {
        if (e.NewValue is null && sender is Wpf.Ui.Controls.NumberBox box)
            box.GetBindingExpression(Wpf.Ui.Controls.NumberBox.ValueProperty)?.UpdateTarget();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main)
        {
            DataContext = main.ViewModel.Settings;
            _ = main.ViewModel.Settings.RefreshReadinessAsync();
            _ = main.ViewModel.Settings.RefreshCacheSummaryCommand.ExecuteAsync(null);
        }
    }
}
