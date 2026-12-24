using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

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
        // WPF UI wraps the page in a scrolling navigation presenter. Its
        // viewport, unlike the page's desired height, stays within the window.
        for (var parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer viewport) continue;
            SettingsScroll.SetBinding(MaxHeightProperty, new Binding(nameof(ScrollViewer.ViewportHeight))
            {
                Source = viewport,
                Mode = BindingMode.OneWay
            });
            break;
        }

        if (Window.GetWindow(this) is MainWindow main)
        {
            DataContext = main.ViewModel.Settings;
            _ = main.ViewModel.Settings.RefreshReadinessAsync();
            _ = main.ViewModel.Settings.RefreshCacheSummaryCommand.ExecuteAsync(null);
        }
    }
}
