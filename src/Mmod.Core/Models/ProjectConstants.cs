namespace Mmod.Core.Models;

public static class ProjectConstants
{
    public const string ApplicationDisplayName = "Momentum 运动模糊合成";
    public const string SettingsFileName = "settings.json";
    public const string TaskDatabaseFileName = "render-tasks.db";
    public const string TaskLogsFolderName = "task-logs";
    public const string TaskWorkFolderName = "task-work";
    public const string PortableDataFolderName = "data";
    public const string DefaultOutputFolderName = "output";
    public const string TempFolderName = "temp";
    public const string AppDataFolderName = "mmod_record_next";

    public const int FinalOutputFramerate = 60;
    public const int DefaultSvrSupersamplingMultiplier = 60;
    public const double DefaultSvrExposure = 0.5;
    public const int DefaultForegroundCaptureFpsLimit = 90;
    public const int MaxForegroundCaptureFpsLimit = 1000;
    public const int ObsFramerateStep = 60;
    public const int MaxObsCaptureFramerate = 480;

    public static int NormalizeObsCaptureFramerate(int fps)
    {
        if (fps < ObsFramerateStep)
            return ObsFramerateStep;

        var steps = (int)Math.Round(fps / (double)ObsFramerateStep, MidpointRounding.AwayFromZero);
        steps = Math.Clamp(steps, 1, MaxObsCaptureFramerate / ObsFramerateStep);
        return steps * ObsFramerateStep;
    }
}
