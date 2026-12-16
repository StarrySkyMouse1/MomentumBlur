using Mmod.Core.Services;

namespace Mmod.App.ViewModels;

public sealed class MainViewModel
{
    public MainViewModel()
    {
        Settings = new SettingsViewModel(new UserSettingsStore());
        Tasks = new TasksViewModel(Settings);
    }

    public SettingsViewModel Settings { get; }
    public TasksViewModel Tasks { get; }
}
