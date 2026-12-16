using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Mmod.App.Services;
using Mmod.App.ViewModels;
using Mmod.App.Views.Pages;
using Wpf.Ui.Controls;

namespace Mmod.App;

public partial class MainWindow : FluentWindow
{
    private readonly DispatcherTimer _readinessTimer;
    private bool _shuttingDown;
    private bool _shutdownCompleted;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
        _readinessTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _readinessTimer.Tick += (_, _) =>
        {
            // 录制运行期间由 RamDiskRuntimeGuard 独占监控，避免 UI 定时器重复发起额外系统调用。
            if (!ViewModel.Tasks.IsRunnerRunning)
                _ = ViewModel.Settings.RefreshReadinessAsync();
        };
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    public MainViewModel ViewModel => (MainViewModel)DataContext;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DialogServiceLocator.Current is DialogService dialogService)
            dialogService.Attach(RootContentDialog, SnackbarPresenter);

        RootNavigation.Navigate(typeof(TasksPage));
        _ = ViewModel.Settings.RefreshReadinessAsync();
        _readinessTimer.Start();
    }

    private async void OnReadinessBadgeClick(object sender, RoutedEventArgs e)
    {
        var report = await ViewModel.Settings.RefreshReadinessAsync();
        if (report.IsReady)
        {
            await DialogServiceLocator.Current.ShowInfoAsync("配置与内存盘验证通过", report.ToolTipText);
            return;
        }

        var goSettings = await DialogServiceLocator.Current.ConfirmAsync(
            "配置验证未通过",
            report.DialogMessage,
            primaryButtonText: "前往设置",
            closeButtonText: "关闭",
            danger: false);
        if (goSettings)
            RootNavigation.Navigate(typeof(SettingsPage));
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_shutdownCompleted)
            return;

        _readinessTimer.Stop();

        if (!ViewModel.Tasks.IsRunnerRunning)
        {
            _shutdownCompleted = true;
            await ViewModel.Tasks.ShutdownAsync();
            return;
        }

        e.Cancel = true;
        if (_shuttingDown)
            return;

        _shuttingDown = true;
        IsEnabled = false;
        try
        {
            await ViewModel.Tasks.ShutdownAsync();
        }
        finally
        {
            _shutdownCompleted = true;
            _shuttingDown = false;
            Close();
        }
    }
}
