namespace Mmod.Core.Services;

using Mmod.Core.Models;

/// <summary>
/// Centralized portable data directory rooted next to the running executable
/// (<c>&lt;AppBaseDir&gt;\data</c>), keeping settings, task database, work
/// directories, temporary helpers, and fallback outputs off the system C: drive.
/// </summary>
public static class AppDataPaths
{
    public static string DataRoot =>
        Path.Combine(AppContext.BaseDirectory, ProjectConstants.PortableDataFolderName);

    public static string SettingsFilePath =>
        Path.Combine(DataRoot, ProjectConstants.SettingsFileName);

    public static string TaskDatabasePath =>
        Path.Combine(DataRoot, ProjectConstants.TaskDatabaseFileName);

    public static string TaskWorkRoot =>
        Path.Combine(DataRoot, ProjectConstants.TaskWorkFolderName);

    public static string DefaultOutputDirectory =>
        Path.Combine(DataRoot, ProjectConstants.DefaultOutputFolderName);

    public static string TempRoot =>
        Path.Combine(DataRoot, ProjectConstants.TempFolderName);
}
