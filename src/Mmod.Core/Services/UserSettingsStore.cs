using System.Text.Json;
using Mmod.Core.Models;

namespace Mmod.Core.Services;

public sealed class UserSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _settingsPath;

    public UserSettingsStore()
    {
        var dir = AppDataPaths.DataRoot;
        Directory.CreateDirectory(dir);
        _settingsPath = AppDataPaths.SettingsFilePath;
    }

    public UserSettings Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return CreateDefaults();
        }

        try
        {
            var json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions) ?? CreateDefaults();
            SettingsMigration.Normalize(settings);
            return settings;
        }
        catch
        {
            return CreateDefaults();
        }
    }

    private static UserSettings CreateDefaults() => new()
    {
        SupersamplingMultiplier = ProjectConstants.DefaultSvrSupersamplingMultiplier,
        Exposure = ProjectConstants.DefaultSvrExposure,
        MotionBlurWeightMode = MotionBlurWeightMode.SvrExposure,
    };

    public void Save(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_settingsPath, json);
    }
}
