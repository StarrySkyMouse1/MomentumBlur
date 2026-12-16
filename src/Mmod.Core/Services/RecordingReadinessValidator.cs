using System.IO;
using System.Text;
using Mmod.Core.Models;

namespace Mmod.Core.Services;

/// <summary>
/// Unified pre-start readiness validator for both live Settings and frozen
/// RenderTask snapshots. Drives the top title-bar status indicator, the
/// "开始 / 继续" gate dialog, and "创建任务" validation.
/// </summary>
public static class RecordingReadinessValidator
{
    public const double MaxTargetBitrateMbps = 120.0;

    public enum IssueCategory
    {
        GameRoot = 0,
        WatchDirectory = 1,
        RamDiskVolume = 2,
        DirectoryLink = 3,
        OutputDirectory = 4,
        TgaCaptureSetting = 5,
        MotionBlurOutputSetting = 6,
    }

    public sealed record ReadinessIssue(
        IssueCategory Category,
        string FieldName,
        string Summary,
        string Detail,
        bool IsUnset);

    public sealed record SettingsValidationInput(
        string? GameRootPath,
        string? RamDiskWatchDirectory,
        string? VideoOutputDirectory,
        int ForegroundCaptureFpsLimit,
        int DiskSafetyFreePercent,
        int SupersamplingMultiplier,
        double Exposure,
        double IntermediateTargetBitrateMbps);

    public sealed record ReadinessReport(
        bool IsReady,
        string BadgeText,
        string SummaryText,
        string ToolTipText,
        string DialogMessage,
        IReadOnlyList<ReadinessIssue> Issues,
        string? VerifiedRamDiskDescription)
    {
        public bool HasUnsetItems => Issues.Any(x => x.IsUnset);
    }

    public static ReadinessReport ValidateSettings(SettingsValidationInput input)
    {
        var issues = new List<ReadinessIssue>();
        string? verifiedRamDesc = null;

        // 1. 游戏根目录
        var gameRoot = input.GameRootPath?.Trim() ?? string.Empty;
        var gameRootValid = false;
        if (string.IsNullOrWhiteSpace(gameRoot))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.GameRoot,
                "游戏根目录",
                "未设置游戏根目录",
                "请在「设置 → 录制路径」中选择 Momentum Mod 游戏根目录。",
                IsUnset: true));
        }
        else if (!Directory.Exists(gameRoot))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.GameRoot,
                "游戏根目录",
                "游戏根目录不存在",
                $"当前路径不存在：{gameRoot}",
                IsUnset: false));
        }
        else
        {
            var momentumDir = Path.Combine(gameRoot, MomentumDirectoryLinkService.MomentumFolderName);
            var exePath = Path.Combine(gameRoot, "bin", "win64", "momentum.exe");
            if (!Directory.Exists(momentumDir) && !MomentumDirectoryLinkService.IsDirectoryJunction(momentumDir))
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.GameRoot,
                    "游戏根目录",
                    "游戏根目录缺少 momentum 子目录",
                    $"路径 {gameRoot} 下未找到 momentum 目录，请确认选择了正确的游戏根目录。",
                    IsUnset: false));
            }
            else if (!File.Exists(exePath))
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.GameRoot,
                    "游戏根目录",
                    "未找到 momentum.exe",
                    $"路径 {exePath} 不存在，请确认选择了完整的 Momentum Mod 游戏根目录。",
                    IsUnset: false));
            }
            else
            {
                gameRootValid = true;
            }
        }

        // 2. TGA 监视目录（必须显式设置，且必须为已挂载的内存磁盘）
        var watchDir = input.RamDiskWatchDirectory?.Trim() ?? string.Empty;
        var watchRamValid = false;
        if (string.IsNullOrWhiteSpace(watchDir))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.WatchDirectory,
                "TGA 监视目录",
                "未设置 TGA 监视目录（内存盘）",
                "请在「设置 → 录制路径」中挂载 ImDisk 内存盘并设为 TGA 监视目录，严禁直接写入真实硬盘 IO。",
                IsUnset: true));
        }
        else
        {
            var ramCheck = RamDiskVolumeValidator.ValidateWatchDirectory(watchDir);
            if (!ramCheck.IsRamDisk)
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.RamDiskVolume,
                    "TGA 监视目录",
                    "TGA 监视目录不是可用内存盘",
                    ramCheck.Message,
                    IsUnset: false));
            }
            else
            {
                watchRamValid = true;
                verifiedRamDesc = $"{ramCheck.DriveRoot} ({ramCheck.DriverKind ?? "RAM Disk"})";
            }
        }

        // 3. 内存盘目录链接（游戏根目录与内存盘都有效时严格检查链接与内核目标）
        if (gameRootValid && watchRamValid)
        {
            try
            {
                var probeSettings = new UserSettings
                {
                    GameRootPath = gameRoot,
                    RamDiskWatchDirectory = watchDir,
                };
                var effectiveWatch = WatchDirectoryHelper.ResolveEffectiveWatchDirectory(probeSettings, gameRoot);
                var proof = MomentumDirectoryLinkService.VerifyCaptureLinkAndRamDisk(gameRoot, watchDir, effectiveWatch);
                verifiedRamDesc = $"{proof.WatchDriveRoot} ({proof.RamDriverKind ?? "RAM Disk"} → {proof.ActiveLinkPath})";
            }
            catch (Exception ex)
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.DirectoryLink,
                    "内存盘链接目录",
                    "未建立有效内存盘链接",
                    ex.Message,
                    IsUnset: false));
            }
        }

        // 4. 成片输出目录
        var outputDir = input.VideoOutputDirectory?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.OutputDirectory,
                "成片输出目录",
                "未设置成片输出目录",
                "请在「设置 → 录制路径」中选择成片输出目录。",
                IsUnset: true));
        }
        else
        {
            ValidateOutputDirectory(outputDir, issues);
        }

        // 5. TGA 录制参数
        ValidateCaptureAndOutputParameters(
            input.ForegroundCaptureFpsLimit,
            input.DiskSafetyFreePercent,
            input.SupersamplingMultiplier,
            input.Exposure,
            input.IntermediateTargetBitrateMbps,
            issues);

        return BuildReport(issues, verifiedRamDesc, headerContext: null);
    }

    public static ReadinessReport ValidateTaskSnapshot(RenderSettingsSnapshot snapshot, string taskLabel)
    {
        var issues = new List<ReadinessIssue>();
        string? verifiedRamDesc = null;

        var gameRoot = snapshot.GameRootPath?.Trim() ?? string.Empty;
        var watchDir = snapshot.WatchDirectory?.Trim() ?? string.Empty;
        var outputDir = snapshot.OutputDirectory?.Trim() ?? string.Empty;

        var gameRootValid = false;
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.GameRoot,
                $"任务「{taskLabel}」游戏根目录",
                "任务冻结的游戏根目录无效或不存在",
                $"路径：{gameRoot}",
                IsUnset: string.IsNullOrWhiteSpace(gameRoot)));
        }
        else
        {
            gameRootValid = true;
        }

        var watchRamValid = false;
        if (string.IsNullOrWhiteSpace(watchDir))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.WatchDirectory,
                $"任务「{taskLabel}」TGA 监视目录",
                "任务未配置 TGA 监视目录（内存盘）",
                "请删除该任务并在「设置」中配置内存盘后重新创建。",
                IsUnset: true));
        }
        else
        {
            var ramCheck = RamDiskVolumeValidator.ValidateWatchDirectory(watchDir);
            if (!ramCheck.IsRamDisk)
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.RamDiskVolume,
                    $"任务「{taskLabel}」TGA 监视目录",
                    "任务监视目录不是可用内存盘",
                    ramCheck.Message,
                    IsUnset: false));
            }
            else
            {
                watchRamValid = true;
                verifiedRamDesc = $"{ramCheck.DriveRoot} ({ramCheck.DriverKind ?? "RAM Disk"})";
            }
        }

        if (gameRootValid && watchRamValid)
        {
            try
            {
                var attemptUser = RenderTaskRunner.ToUserSettingsForAttempt(snapshot);
                var effectiveWatch = WatchDirectoryHelper.ResolveEffectiveWatchDirectory(attemptUser, attemptUser.GameRootPath);
                MomentumDirectoryLinkService.VerifyCaptureLinkAndRamDisk(gameRoot, watchDir, effectiveWatch);
            }
            catch (Exception ex)
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.DirectoryLink,
                    $"任务「{taskLabel}」内存盘链接",
                    "任务所需内存盘链接未就绪",
                    ex.Message,
                    IsUnset: false));
            }
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.OutputDirectory,
                $"任务「{taskLabel}」成片输出目录",
                "任务未配置成片输出目录",
                "任务快照缺少输出目录。",
                IsUnset: true));
        }
        else
        {
            ValidateOutputDirectory(outputDir, issues);
        }

        var bitrateMbps = snapshot.TargetBitrate / 1_000_000.0;
        ValidateCaptureAndOutputParameters(
            snapshot.ForegroundCaptureFpsLimit,
            snapshot.DiskSafetyFreePercent,
            snapshot.SupersamplingMultiplier,
            snapshot.Exposure,
            bitrateMbps,
            issues);

        return BuildReport(issues, verifiedRamDesc, headerContext: $"任务「{taskLabel}」");
    }

    private static void ValidateOutputDirectory(string outputDir, List<ReadinessIssue> issues)
    {
        try
        {
            var normalized = outputDir.Trim();
            if (normalized.Length == 2 && char.IsLetter(normalized[0]) && normalized[1] == ':')
                normalized += "\\";

            if (!Path.IsPathFullyQualified(normalized))
            {
                issues.Add(new ReadinessIssue(
                    IssueCategory.OutputDirectory,
                    "成片输出目录",
                    "成片输出目录必须为绝对路径",
                    $"当前值：{outputDir}",
                    IsUnset: false));
                return;
            }

            var full = PathSanitizer.GetFullPath(normalized);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrWhiteSpace(root) && root.Length >= 2 && root[1] == ':')
            {
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    issues.Add(new ReadinessIssue(
                        IssueCategory.OutputDirectory,
                        "成片输出目录",
                        "成片输出目录所在磁盘不可用",
                        $"磁盘 {root} 未就绪：{full}",
                        IsUnset: false));
                }
            }
        }
        catch (Exception ex)
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.OutputDirectory,
                "成片输出目录",
                "成片输出目录路径无效",
                $"路径 {outputDir} 无效：{ex.Message}",
                IsUnset: false));
        }
    }

    private static void ValidateCaptureAndOutputParameters(
        int foregroundCaptureFpsLimit,
        int diskSafetyFreePercent,
        int supersamplingMultiplier,
        double exposure,
        double bitrateMbps,
        List<ReadinessIssue> issues)
    {
        if (foregroundCaptureFpsLimit < 0 || foregroundCaptureFpsLimit > ProjectConstants.MaxForegroundCaptureFpsLimit)
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.TgaCaptureSetting,
                "TGA 生成速率上限",
                "TGA 生成速率上限超出有效范围",
                $"有效范围为 0–{ProjectConstants.MaxForegroundCaptureFpsLimit} fps（当前 {foregroundCaptureFpsLimit}）。",
                IsUnset: false));
        }

        if (diskSafetyFreePercent < 0 || diskSafetyFreePercent > DiskSafetyPolicy.MaxSafetyPercent)
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.TgaCaptureSetting,
                "监视盘剩余空间下限",
                "监视盘剩余空间下限超出有效范围",
                $"有效范围为 0–{DiskSafetyPolicy.MaxSafetyPercent}%（当前 {diskSafetyFreePercent}%）。",
                IsUnset: false));
        }

        if (supersamplingMultiplier < 1 || supersamplingMultiplier > 64)
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.MotionBlurOutputSetting,
                "超采样倍率",
                "超采样倍率未设置或超出有效范围",
                $"有效范围为 1–64（当前 {supersamplingMultiplier}）。",
                IsUnset: supersamplingMultiplier <= 0));
        }

        if (!double.IsFinite(exposure) || exposure < 0.0 || exposure > 1.0)
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.MotionBlurOutputSetting,
                "SVR 曝光比例",
                "SVR 曝光比例无效",
                $"有效范围为 0–1（当前 {exposure}）。",
                IsUnset: !double.IsFinite(exposure)));
        }

        if (!double.IsFinite(bitrateMbps) || bitrateMbps < 0 || bitrateMbps > MaxTargetBitrateMbps || (bitrateMbps > 0 && bitrateMbps < 1))
        {
            issues.Add(new ReadinessIssue(
                IssueCategory.MotionBlurOutputSetting,
                "码率",
                "码率设置无效",
                $"有效范围为 0（自动）或 1–{MaxTargetBitrateMbps:0} Mbps（当前 {bitrateMbps:0.#} Mbps）。",
                IsUnset: !double.IsFinite(bitrateMbps)));
        }
    }

    private static ReadinessReport BuildReport(
        List<ReadinessIssue> issues,
        string? verifiedRamDesc,
        string? headerContext)
    {
        if (issues.Count == 0)
        {
            var tip = string.IsNullOrWhiteSpace(verifiedRamDesc)
                ? "所有录制路径、内存盘链接与输出参数已通过验证。"
                : $"所有录制路径、内存盘链接与输出参数已通过验证。\n内存盘：{verifiedRamDesc}";
            return new ReadinessReport(
                IsReady: true,
                BadgeText: "配置就绪",
                SummaryText: "配置与内存盘验证通过",
                ToolTipText: tip,
                DialogMessage: tip,
                Issues: issues,
                VerifiedRamDiskDescription: verifiedRamDesc);
        }

        string badgeText;
        if (issues.Any(x => x.IsUnset))
            badgeText = "未设置";
        else if (issues.Any(x => x.Category is IssueCategory.RamDiskVolume or IssueCategory.WatchDirectory))
            badgeText = "未设置内存盘";
        else if (issues.Any(x => x.Category == IssueCategory.DirectoryLink))
            badgeText = "未设置链接";
        else
            badgeText = "配置未通过";

        var summaryText = issues.Count == 1
            ? issues[0].Summary
            : $"{issues[0].Summary}（共 {issues.Count} 项未通过）";

        var tipBuilder = new StringBuilder();
        tipBuilder.AppendLine($"当前有 {issues.Count} 项验证未通过（点击查看详情）：");
        foreach (var issue in issues)
            tipBuilder.Append("• ").Append(issue.FieldName).Append("：").AppendLine(issue.Summary);

        var dialogBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(headerContext))
            dialogBuilder.AppendLine($"{headerContext} 未通过开始前安全与配置验证，已阻止启动：");
        else
            dialogBuilder.AppendLine("开始前验证未通过，请先完成以下设置后再开始录制：");
        dialogBuilder.AppendLine();
        for (var i = 0; i < issues.Count; i++)
        {
            var issue = issues[i];
            dialogBuilder.Append(i + 1).Append(". 【").Append(issue.FieldName).Append("】")
                .AppendLine(issue.Summary);
            if (!string.IsNullOrWhiteSpace(issue.Detail))
                dialogBuilder.Append("   ").AppendLine(issue.Detail);
        }
        dialogBuilder.AppendLine();
        dialogBuilder.Append("请前往「设置」页检查路径、挂载 ImDisk 内存盘并点击「生成链接目录」。");

        return new ReadinessReport(
            IsReady: false,
            BadgeText: badgeText,
            SummaryText: summaryText,
            ToolTipText: tipBuilder.ToString().TrimEnd(),
            DialogMessage: dialogBuilder.ToString().TrimEnd(),
            Issues: issues,
            VerifiedRamDiskDescription: verifiedRamDesc);
    }
}
