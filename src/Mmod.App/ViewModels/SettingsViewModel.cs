using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mmod.Core.Models;
using Mmod.Core.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;

namespace Mmod.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private const double MaxTargetBitrateMbps = 120.0;
    public const string ImDiskOfficialDownloadUrl = "https://sourceforge.net/projects/imdisk-toolkit/files/";

    private readonly UserSettingsStore _store;
    private UserSettings _settings;
    private bool _loading;
    private int _refreshingReadiness;

    public SettingsViewModel(UserSettingsStore store)
    {
        _store = store;
        _settings = _store.Load();
        ApplyFrom(_settings);
        if (!string.IsNullOrWhiteSpace(GameRootPath))
            RestoreSettings(manual: false);
    }

    [ObservableProperty] private int supersamplingMultiplier;
    [ObservableProperty] private double exposure;
    [ObservableProperty] private string videoOutputDirectory = string.Empty;
    [ObservableProperty] private string ramDiskWatchDirectory = string.Empty;
    [ObservableProperty] private string gameRootPath = string.Empty;
    [ObservableProperty] private bool hideHudInCfg;
    [ObservableProperty] private string statusText = string.Empty;
    [ObservableProperty] private string junctionState = string.Empty;
    [ObservableProperty] private int diskSafetyFreePercent = 10;
    [ObservableProperty] private int foregroundCaptureFpsLimit = ProjectConstants.DefaultForegroundCaptureFpsLimit;
    [ObservableProperty] private string diskSafetySummary = string.Empty;

    [ObservableProperty] private double intermediateTargetBitrateMbps;

    // ---- 顶栏与设置页验证状态 ----
    [ObservableProperty] private bool isReadinessValid;
    [ObservableProperty] private string readinessBadgeText = "未设置";
    [ObservableProperty] private string readinessSummaryText = "正在验证录制路径与内存盘…";
    [ObservableProperty] private string readinessToolTip = "正在验证录制路径与内存盘…";
    [ObservableProperty] private Wpf.Ui.Controls.InfoBarSeverity readinessSeverity = Wpf.Ui.Controls.InfoBarSeverity.Error;

    public RecordingReadinessValidator.ReadinessReport CurrentReadinessReport { get; private set; } =
        new(false, "未设置", "正在验证…", "正在验证…", "正在验证…", [], null);

    // ---- 软件数据与缓存汇总 ----
    public ObservableCollection<CacheEntryItem> CacheEntries { get; } = [];
    [ObservableProperty] private string dataRootPath = AppDataPaths.DataRoot;
    [ObservableProperty] private string cacheTotalSizeText = "统计中…";
    [ObservableProperty] private string cacheTotalCountText = string.Empty;
    [ObservableProperty] private bool isRefreshingCache;

    partial void OnSupersamplingMultiplierChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 64);
        if (clamped != value)
        {
            SupersamplingMultiplier = clamped;
            return;
        }
        Persist();
    }
    partial void OnVideoOutputDirectoryChanged(string value) => Persist();
    partial void OnRamDiskWatchDirectoryChanged(string value) => Persist();
    partial void OnGameRootPathChanged(string value) => Persist();
    partial void OnHideHudInCfgChanged(bool value) => Persist();
    partial void OnForegroundCaptureFpsLimitChanged(int value)
    {
        var normalized = SettingsMigration.NormalizeForegroundCaptureFpsLimit(value);
        if (normalized != value)
        {
            ForegroundCaptureFpsLimit = normalized;
            return;
        }
        Persist();
    }

    partial void OnDiskSafetyFreePercentChanged(int value)
    {
        var normalized = DiskSafetyPolicy.NormalizeSafetyPercent(value);
        if (normalized != value)
        {
            DiskSafetyFreePercent = normalized;
            return;
        }
        RefreshDiskSafetySummary();
        Persist();
    }

    partial void OnExposureChanged(double value)
    {
        var clamped = SettingsMigration.NormalizeSvrExposure(value);
        if (Math.Abs(clamped - value) > 0.0001)
        {
            Exposure = clamped;
            return;
        }

        Persist();
    }

    partial void OnIntermediateTargetBitrateMbpsChanged(double value)
    {
        var clamped = Math.Clamp(value, 0, MaxTargetBitrateMbps);
        var normalized = clamped > 0 && clamped < 1
            ? 1
            : Math.Round(clamped, 1);
        if (Math.Abs(normalized - value) > 0.0001)
        {
            IntermediateTargetBitrateMbps = normalized;
            return;
        }
        Persist();
    }

    private void ApplyFrom(UserSettings s)
    {
        _loading = true;
        try
        {
            SupersamplingMultiplier = s.SupersamplingMultiplier;
            Exposure = SettingsMigration.NormalizeSvrExposure(s.MotionBlurWeightMode switch
            {
                MotionBlurWeightMode.SvrExposure => s.Exposure,
                MotionBlurWeightMode.ShutterAngle => s.ShutterAngle / 360.0,
                _ => ProjectConstants.DefaultSvrExposure,
            });
            VideoOutputDirectory = s.VideoOutputDirectory ?? string.Empty;
            RamDiskWatchDirectory = s.RamDiskWatchDirectory ?? string.Empty;
            GameRootPath = s.GameRootPath ?? string.Empty;
            HideHudInCfg = s.HideHudInCfg;
            DiskSafetyFreePercent = DiskSafetyPolicy.NormalizeSafetyPercent(s.DiskSafetyFreePercent);
            ForegroundCaptureFpsLimit = SettingsMigration.NormalizeForegroundCaptureFpsLimit(s.ForegroundCaptureFpsLimit);

            IntermediateTargetBitrateMbps = Math.Clamp(
                s.IntermediateTargetBitrate / 1_000_000.0,
                0,
                MaxTargetBitrateMbps);
        }
        finally
        {
            _loading = false;
        }

        RefreshDiskSafetySummary();
        RefreshJunctionState();
        RefreshReadiness();
    }

    public RecordingReadinessValidator.SettingsValidationInput BuildValidationInput() => new(
        GameRootPath: GameRootPath,
        RamDiskWatchDirectory: RamDiskWatchDirectory,
        VideoOutputDirectory: VideoOutputDirectory,
        ForegroundCaptureFpsLimit: ForegroundCaptureFpsLimit,
        DiskSafetyFreePercent: DiskSafetyFreePercent,
        SupersamplingMultiplier: SupersamplingMultiplier,
        Exposure: Exposure,
        IntermediateTargetBitrateMbps: IntermediateTargetBitrateMbps);

    public RecordingReadinessValidator.ReadinessReport RefreshReadiness()
    {
        var report = RecordingReadinessValidator.ValidateSettings(BuildValidationInput());
        ApplyReadinessReport(report);
        return report;
    }

    public async Task<RecordingReadinessValidator.ReadinessReport> RefreshReadinessAsync()
    {
        if (Interlocked.CompareExchange(ref _refreshingReadiness, 1, 0) != 0)
            return CurrentReadinessReport;

        try
        {
            var input = BuildValidationInput();
            var (report, junctionStateText) = await Task.Run(() =>
            {
                var r = RecordingReadinessValidator.ValidateSettings(input);
                var j = ComputeJunctionState(input.GameRootPath, input.RamDiskWatchDirectory);
                return (r, j);
            });
            ApplyReadinessReport(report);
            if (!string.Equals(JunctionState, junctionStateText, StringComparison.Ordinal))
                JunctionState = junctionStateText;
            return report;
        }
        finally
        {
            Interlocked.Exchange(ref _refreshingReadiness, 0);
        }
    }

    private void ApplyReadinessReport(RecordingReadinessValidator.ReadinessReport report)
    {
        CurrentReadinessReport = report;
        IsReadinessValid = report.IsReady;
        ReadinessBadgeText = report.BadgeText;
        ReadinessSummaryText = report.SummaryText;
        ReadinessToolTip = report.ToolTipText;
        ReadinessSeverity = report.IsReady
            ? Wpf.Ui.Controls.InfoBarSeverity.Success
            : Wpf.Ui.Controls.InfoBarSeverity.Error;
    }

    public UserSettings Snapshot()
    {
        var watch = RamDiskWatchDirectory?.Trim() ?? string.Empty;
        var s = new UserSettings
        {
            SupersamplingMultiplier = Math.Clamp(SupersamplingMultiplier, 1, 64),
            Exposure = SettingsMigration.NormalizeSvrExposure(Exposure),
            VideoOutputDirectory = VideoOutputDirectory?.Trim() ?? string.Empty,
            RamDiskWatchDirectory = watch,
            GameRootPath = GameRootPath?.Trim(),
            HideHudInCfg = HideHudInCfg,
            RamDiskDriveLetter = _settings.RamDiskDriveLetter,
            StartmoviePathPrefix = _settings.StartmoviePathPrefix,
            PendingTgaWarningCount = _settings.PendingTgaWarningCount,
            DiskSafetyFreePercent = DiskSafetyPolicy.NormalizeSafetyPercent(DiskSafetyFreePercent),
            ForegroundCaptureFpsLimit = SettingsMigration.NormalizeForegroundCaptureFpsLimit(ForegroundCaptureFpsLimit),
            MotionBlurWeightMode = MotionBlurWeightMode.SvrExposure,
            IntermediateTargetBitrate = (int)Math.Round(
                Math.Clamp(IntermediateTargetBitrateMbps, 0, MaxTargetBitrateMbps) * 1_000_000.0,
                MidpointRounding.AwayFromZero),
        };
        if (!string.IsNullOrWhiteSpace(watch))
            WatchDirectoryHelper.EnsureDerivedPaths(s, s.GameRootPath);
        return s;
    }

    private void Persist()
    {
        if (_loading)
            return;

        _settings = Snapshot();
        _store.Save(_settings);
        if (CommandsExpanded) RefreshGameCommands();
        RefreshJunctionState();
        RefreshReadiness();
    }

    private void RefreshDiskSafetySummary()
    {
        var safety = DiskSafetyPolicy.NormalizeSafetyPercent(DiskSafetyFreePercent);
        DiskSafetySummary = safety == 0
            ? "磁盘空间保护已关闭（不推荐用于无人值守任务）。"
            : $"低于 {DiskSafetyPolicy.CalculateWarningPercent(safety)}% 时预警，达到 {safety}% 时安全停止并保留通过校验的片段。";
    }

    private void RefreshJunctionState()
    {
        JunctionState = ComputeJunctionState(GameRootPath, RamDiskWatchDirectory);
    }

    private static string ComputeJunctionState(string? gameRootPath, string? ramDiskWatchDirectory)
    {
        var gameRoot = gameRootPath?.Trim() ?? string.Empty;
        var watch = ramDiskWatchDirectory?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(watch))
            return string.Empty;

        try
        {
            var paths = MomentumDirectoryLinkService.ResolvePaths(gameRoot, watch);
            return MomentumDirectoryLinkService.DescribeLinkState(paths);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    [RelayCommand]
    private void BrowseVideoOutput() => PickFolder("选择成片输出目录", VideoOutputDirectory, v => VideoOutputDirectory = v);

    [RelayCommand]
    private void BrowseWatchDirectory() => PickFolder("选择 TGA 监视目录（内存盘）", RamDiskWatchDirectory, v =>
    {
        RamDiskWatchDirectory = v;
        var ramCheck = RamDiskVolumeValidator.ValidateWatchDirectory(v);
        StatusText = ramCheck.IsRamDisk
            ? $"已选择内存盘监视目录：{ramCheck.Message}"
            : $"警告：{ramCheck.Message}";
    });

    [RelayCommand]
    private void RestoreGameSettings() => RestoreSettings(manual: true);

    private void RestoreSettings(bool manual)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(GameRootPath))
                throw new InvalidOperationException("请先选择游戏根目录。");
            var recovery = new GameSettingsRecovery(GameRootPath);
            if (!manual && !recovery.Pending) return;
            if (GameSettingsRecovery.GameRunning())
                throw new InvalidOperationException("请先退出 Momentum Mod，再点击「恢复游戏设置」。");
            var lobbyOnly = !recovery.Pending;
            if (manual && System.Windows.MessageBox.Show(
                lobbyOnly ? "没有待恢复的录制记录。是否仅重新开启自动加入同地图大厅？" :
                    "恢复仍为录制值的游戏设置？其他设置将保持不变。",
                "恢复游戏设置", System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes) return;
            StatusText = recovery.Restore(lobbyOnly);
            if (CommandsExpanded) RefreshGameCommands();
        }
        catch (Exception ex)
        {
            StatusText = $"游戏设置未恢复：{ex.Message}";
        }
    }

    [RelayCommand]
    private void BrowseGameRoot() => PickFolder("选择游戏根目录", GameRootPath, v => GameRootPath = v);

    private static void PickFolder(string title, string current, Action<string> apply)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
            dialog.InitialDirectory = current;

        if (dialog.ShowDialog() == true)
            apply(dialog.FolderName);
    }

    [RelayCommand]
    private void CreateJunction()
    {
        try
        {
            var s = Snapshot();
            if (string.IsNullOrWhiteSpace(s.GameRootPath) || string.IsNullOrWhiteSpace(s.RamDiskWatchDirectory))
                throw new InvalidOperationException("需要游戏根目录与监视目录。");
            if (!Directory.Exists(s.GameRootPath) || !Directory.Exists(s.RamDiskWatchDirectory))
                throw new InvalidOperationException("游戏根目录或 TGA 监视目录不存在（请确认 ImDisk 已挂载）。");
            var paths = MomentumDirectoryLinkService.ResolvePaths(s.GameRootPath!, s.RamDiskWatchDirectory);
            MomentumDirectoryLinkService.CreateLink(paths, overwriteRamCopy: true);
            StatusText = "已生成仅 TGA 内存盘链接（不复制游戏文件）。";
            RefreshJunctionState();
            RefreshReadiness();
        }
        catch (Exception ex)
        {
            StatusText = $"生成链接目录失败：{ex.Message}";
            RefreshReadiness();
        }
    }

    [RelayCommand]
    private void RemoveJunction()
    {
        try
        {
            var s = Snapshot();
            if (string.IsNullOrWhiteSpace(s.GameRootPath))
                throw new InvalidOperationException("请先设置游戏根目录。");
            if (!Directory.Exists(s.GameRootPath))
                throw new InvalidOperationException($"游戏根目录不存在：{s.GameRootPath}");

            // 取消只需游戏根目录；RAM 盘未挂载时仍可删 junction 并还原 _momentum
            var watch = string.IsNullOrWhiteSpace(s.RamDiskWatchDirectory)
                ? (s.RamDiskDriveLetter ?? "R:\\")
                : s.RamDiskWatchDirectory;
            var paths = MomentumDirectoryLinkService.ResolvePaths(s.GameRootPath!, watch);
            var removed = MomentumDirectoryLinkService.RemoveLink(paths);
            StatusText = removed
                ? "已取消链接并还原游戏目录。"
                : "当前没有需要取消的链接。";
            RefreshJunctionState();
            RefreshReadiness();
        }
        catch (Exception ex)
        {
            StatusText = $"取消链接失败：{ex.Message}";
            RefreshReadiness();
        }
    }

    [RelayCommand]
    private async Task OpenImDiskAsync()
    {
        try
        {
            var driverInstalled = IsImDiskDriverInstalled();
            var exe = ResolveImDiskUiExecutable();
            if (!driverInstalled || exe is null)
            {
                var reason = !driverInstalled
                    ? "当前系统尚未安装 ImDisk 内存盘驱动（未检测到 imdisk.cpl / imdisk.sys）。"
                    : "未找到 ImDisk 图形管理工具（RamDiskUI.exe）。";
                StatusText = $"{reason} 请前往 ImDisk 官方仓库下载安装。";
                var openDownload = await Services.DialogServiceLocator.Current.ConfirmAsync(
                    "未检测到已安装的 ImDisk",
                    $"{reason}\n\n请前往 ImDisk Toolkit 官方仓库（SourceForge）下载并安装后再打开：\n{ImDiskOfficialDownloadUrl}",
                    primaryButtonText: "前往官方下载",
                    closeButtonText: "取消",
                    danger: false);
                if (openDownload)
                    OpenImDiskDownloadPage();
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            StatusText = "已打开 ImDisk";
        }
        catch (Exception ex)
        {
            StatusText = $"打开 ImDisk 失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenImDiskDownloadPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = ImDiskOfficialDownloadUrl,
                UseShellExecute = true,
            });
            StatusText = $"已打开 ImDisk 官方仓库下载地址：{ImDiskOfficialDownloadUrl}";
        }
        catch (Exception ex)
        {
            StatusText = $"无法打开 ImDisk 官方下载地址：{ex.Message}";
        }
    }

    private static bool IsImDiskDriverInstalled()
    {
        try
        {
            var systemDir = Environment.SystemDirectory;
            if (string.IsNullOrWhiteSpace(systemDir))
                return false;

            var cpl = Path.Combine(systemDir, "imdisk.cpl");
            var driver = Path.Combine(systemDir, "drivers", "imdisk.sys");
            return File.Exists(cpl) && File.Exists(driver);
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveImDiskUiExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ImDisk", "RamDiskUI.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ImDisk", "RamDiskUI.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ImDisk", "RamDiskUI.exe"),
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    [RelayCommand]
    private async Task RefreshCacheSummaryAsync()
    {
        if (IsRefreshingCache)
            return;

        IsRefreshingCache = true;
        DataRootPath = AppDataPaths.DataRoot;
        CacheTotalSizeText = "统计中…";
        CacheTotalCountText = string.Empty;
        try
        {
            var result = await Task.Run(() => ScanCacheSummary(AppDataPaths.DataRoot));
            CacheEntries.Clear();
            foreach (var entry in result.Entries)
                CacheEntries.Add(entry);
            CacheTotalSizeText = FormatBytes(result.TotalBytes);
            CacheTotalCountText = $"共 {result.TotalFiles} 个文件";
        }
        catch (Exception ex)
        {
            CacheTotalSizeText = "统计失败";
            CacheTotalCountText = ex.Message;
        }
        finally
        {
            IsRefreshingCache = false;
        }
    }

    [RelayCommand]
    private void OpenDataRoot() => OpenPathInExplorer(AppDataPaths.DataRoot, isFile: false);

    [RelayCommand]
    private void OpenCacheEntry(CacheEntryItem? item)
    {
        if (item is null)
            return;
        OpenPathInExplorer(item.TargetPath, item.IsFile);
    }

    private void OpenPathInExplorer(string path, bool isFile)
    {
        try
        {
            if (isFile && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true,
                    ArgumentList = { "/select,", Path.GetFullPath(path) },
                });
                return;
            }

            var folder = isFile ? Path.GetDirectoryName(path) : path;
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true,
                    ArgumentList = { Path.GetFullPath(folder) },
                });
            }
        }
        catch (Exception ex)
        {
            StatusText = $"无法打开目录：{ex.Message}";
        }
    }

    private static (long TotalBytes, int TotalFiles, List<CacheEntryItem> Entries) ScanCacheSummary(string dataRoot)
    {
        var entries = new List<CacheEntryItem>();
        if (!Directory.Exists(dataRoot))
            return (0, 0, entries);

        var (totalBytes, totalFiles) = MeasureDirectory(dataRoot);

        // 1. 任务工作与阶段片段（task-work）
        var taskWorkDir = AppDataPaths.TaskWorkRoot;
        var (workBytes, workFiles) = MeasureDirectory(taskWorkDir);
        entries.Add(new CacheEntryItem(
            Name: "任务工作与阶段片段",
            Description: "各任务的阶段 MP4 片段、部分成片与录制日志（可按需清理已完成任务）",
            TargetPath: taskWorkDir,
            IsFile: false,
            SizeText: FormatBytes(workBytes),
            CountText: $"{workFiles} 个文件"));

        // 2. 任务数据库（render-tasks.db + wal/shm）
        var dbPath = AppDataPaths.TaskDatabasePath;
        long dbBytes = 0;
        var dbFiles = 0;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var candidate = dbPath + suffix;
            if (File.Exists(candidate))
            {
                dbBytes += new FileInfo(candidate).Length;
                dbFiles++;
            }
        }
        entries.Add(new CacheEntryItem(
            Name: "任务数据库",
            Description: "任务队列、执行结果历史与运行日志索引（render-tasks.db）",
            TargetPath: dbPath,
            IsFile: true,
            SizeText: FormatBytes(dbBytes),
            CountText: $"{dbFiles} 个文件"));

        // 3. 应用设置（settings.json）
        var settingsPath = AppDataPaths.SettingsFilePath;
        var settingsBytes = File.Exists(settingsPath) ? new FileInfo(settingsPath).Length : 0;
        entries.Add(new CacheEntryItem(
            Name: "应用设置",
            Description: "当前录制路径、运动模糊与编码配置（settings.json）",
            TargetPath: settingsPath,
            IsFile: true,
            SizeText: FormatBytes(settingsBytes),
            CountText: File.Exists(settingsPath) ? "1 个文件" : "0 个文件"));

        // 4. 其他子目录（临时目录 temp、兜底输出 output 等）
        foreach (var subDir in Directory.EnumerateDirectories(dataRoot).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var folderName = Path.GetFileName(subDir);
            if (string.Equals(folderName, ProjectConstants.TaskWorkFolderName, StringComparison.OrdinalIgnoreCase))
                continue;

            var (subBytes, subFiles) = MeasureDirectory(subDir);
            var (label, desc) = folderName.ToLowerInvariant() switch
            {
                "temp" => ("临时辅助目录", "目录清理时使用的临时空目录，可安全清理"),
                "output" => ("默认成片输出目录", "未单独设置输出目录时的成片存放位置"),
                _ => ($"其他数据（{folderName}）", subDir),
            };
            entries.Add(new CacheEntryItem(
                Name: label,
                Description: desc,
                TargetPath: subDir,
                IsFile: false,
                SizeText: FormatBytes(subBytes),
                CountText: $"{subFiles} 个文件"));
        }

        return (totalBytes, totalFiles, entries);
    }

    private static (long Bytes, int Files) MeasureDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return (0, 0);

        long bytes = 0;
        var files = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    files++;
                }
                catch
                {
                    // ignore inaccessible file
                }
            }
        }
        catch
        {
            // ignore inaccessible directory
        }
        return (bytes, files);
    }

    private static string FormatBytes(long bytes)
    {
        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        const double GB = MB * 1024.0;
        if (bytes >= GB) return $"{bytes / GB:0.00} GB";
        if (bytes >= MB) return $"{bytes / MB:0.0} MB";
        if (bytes >= KB) return $"{bytes / KB:0.0} KB";
        return $"{bytes} B";
    }
}

public sealed record CacheEntryItem(
    string Name,
    string Description,
    string TargetPath,
    bool IsFile,
    string SizeText,
    string CountText);
