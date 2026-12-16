using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Mmod.Core.Services;

/// <summary>
/// 在游戏 <c>momentum\mmod_tga</c> 下创建指向 RAM 盘 <c>mmod_tga</c> 的轻量目录链接（junction），
/// 仅将 <c>startmovie</c> 生成的 TGA 写入内存盘，不复制整份游戏目录。
/// 同时兼容识别并自动迁移/清理旧版整目录链接（<c>momentum</c> → <c>RAM\momentum</c> + <c>_momentum</c>）。
/// </summary>
public static class MomentumDirectoryLinkService
{
    public const string MomentumFolderName = "momentum";
    public const string BackupFolderName = "_momentum";
    public const string CaptureSubfolderName = "mmod_tga";

    private static readonly EnumerationOptions CopyEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public sealed class LinkPaths
    {
        public required string GameRoot { get; init; }
        /// <summary>游戏本体 momentum 目录（<c>&lt;GameRoot&gt;\momentum</c>）。</summary>
        public required string MomentumPath { get; init; }
        /// <summary>轻量 TGA 专用目录链接（<c>&lt;GameRoot&gt;\momentum\mmod_tga</c>）。</summary>
        public required string LinkPath { get; init; }
        /// <summary>RAM 盘上的 TGA 专用目标目录（<c>&lt;RamWatchDir&gt;\mmod_tga</c>）。</summary>
        public required string RamCapturePath { get; init; }
        /// <summary>旧版整目录链接备份路径（<c>&lt;GameRoot&gt;\_momentum</c>），仅用于迁移与清理。</summary>
        public required string BackupPath { get; init; }
        /// <summary>旧版整目录 RAM 副本路径（<c>&lt;RamWatchDir&gt;\momentum</c>），仅用于兼容与清理。</summary>
        public required string RamMomentumPath { get; init; }
    }

    public static LinkPaths ResolvePaths(string gameRoot, string ramWatchDirectory)
    {
        var root = PathSanitizer.GetFullPath(gameRoot);
        var ramRoot = PathSanitizer.GetFullPath(ramWatchDirectory);
        var momentumPath = Path.Combine(root, MomentumFolderName);
        return new LinkPaths
        {
            GameRoot = root,
            MomentumPath = momentumPath,
            LinkPath = Path.Combine(momentumPath, CaptureSubfolderName),
            RamCapturePath = Path.Combine(ramRoot, CaptureSubfolderName),
            BackupPath = Path.Combine(root, BackupFolderName),
            RamMomentumPath = Path.Combine(ramRoot, MomentumFolderName),
        };
    }

    public static bool IsDirectoryJunction(string path) =>
        Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    public static string? TryGetJunctionTarget(string junctionPath)
    {
        if (!IsDirectoryJunction(junctionPath))
            return null;

        var fromReparse = WindowsJunctionHelper.TryGetMountPointTarget(junctionPath);
        if (!string.IsNullOrWhiteSpace(fromReparse))
            return fromReparse;

        try
        {
            var linkTarget = new DirectoryInfo(junctionPath).LinkTarget;
            if (!string.IsNullOrWhiteSpace(linkTarget))
                return PathSanitizer.GetFullPath(linkTarget);
        }
        catch (IOException)
        {
            // ignore
        }

        try
        {
            var target = Directory.ResolveLinkTarget(junctionPath, returnFinalTarget: true);
            return target?.FullName;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public sealed record CaptureRamTargetProof(
        string GameRootDirectory,
        string GameMomentumDirectory,
        string ActiveLinkPath,
        string ExpectedRamTarget,
        string EffectiveWatchDirectory,
        string WatchDriveRoot,
        string ExpectedNtDevice,
        string ExpectedNtFinalPath,
        string? RamDriverKind,
        bool UsesCaptureSubfolder);

    public static string DescribeLinkState(LinkPaths paths)
    {
        var ramRoot = Path.GetDirectoryName(paths.RamCapturePath) ?? string.Empty;
        var ramCheck = RamDiskVolumeValidator.ValidateWatchDirectory(ramRoot);

        if (IsDirectoryJunction(paths.LinkPath))
        {
            var target = TryGetJunctionTarget(paths.LinkPath);
            if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
                return $"链接已失效：{paths.LinkPath} → 目标不可达（内存盘可能未挂载）。";

            if (!PathsEqual(target, paths.RamCapturePath))
                return $"链接目标不匹配：{paths.LinkPath} → {target}（应为 {paths.RamCapturePath}）。";

            if (!ramCheck.IsRamDisk)
                return $"风险警告：链接目标不在内存盘上（{ramCheck.Message}）。";

            return $"已链接（仅 TGA 目录 · {ramCheck.DriverKind}）：{paths.LinkPath} → {target}";
        }

        if (IsBrokenDirectoryJunction(paths.LinkPath))
            return $"链接已失效（内存盘未挂载）：{paths.LinkPath}。请先挂载 ImDisk 内存盘。";

        if (IsDirectoryJunction(paths.MomentumPath))
        {
            var target = TryGetJunctionTarget(paths.MomentumPath);
            if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
                return $"旧版整目录链接已失效：{paths.MomentumPath} → 目标不可达（内存盘可能未挂载）。";

            if (!ramCheck.IsRamDisk)
                return $"风险警告：旧版链接目标不在内存盘上（{ramCheck.Message}）。";

            return $"已链接（旧版整目录 · {ramCheck.DriverKind}）：{paths.MomentumPath} → {target}（建议重新「生成链接目录」切换为仅 TGA 轻量链接，释放内存盘空间）";
        }

        if (IsBrokenDirectoryJunction(paths.MomentumPath))
            return $"旧版链接已失效（内存盘未挂载）：{paths.MomentumPath}。请先挂载 ImDisk 内存盘。";

        if (!ramCheck.IsRamDisk)
            return $"未通过内存盘校验：{ramCheck.Message}";

        if (Directory.Exists(paths.BackupPath) && !Directory.Exists(paths.MomentumPath))
            return "检测到旧版 _momentum 备份，点击「生成链接目录」可自动还原并建立轻量 TGA 链接。";

        return "未建立 TGA 内存盘链接（不会复制整份游戏目录，仅链接 momentum\\mmod_tga）。";
    }

    /// <summary>
    /// 严格校验链接目录：必须已创建指向 RAM 盘的目录链接（优先新版 <c>momentum\mmod_tga</c> →
    /// <c>RAM\mmod_tga</c>，兼容旧版 <c>momentum</c> → <c>RAM\momentum</c>），且底层设备经内核验证确为内存盘。
    /// 任一项不满足即抛出 <see cref="InvalidOperationException"/>，严禁直接向磁盘录制。
    /// </summary>
    public static void EnsureLinkedToRam(LinkPaths paths)
    {
        var ramRoot = Path.GetDirectoryName(paths.RamCapturePath) ?? string.Empty;
        var ramRootCheck = RamDiskVolumeValidator.ValidateWatchDirectory(ramRoot);
        if (!ramRootCheck.IsRamDisk)
            throw new InvalidOperationException(ramRootCheck.Message);

        if (IsDirectoryJunction(paths.LinkPath))
        {
            ValidateJunctionTarget(paths.LinkPath, paths.RamCapturePath, paths.GameRoot);
            return;
        }

        if (IsBrokenDirectoryJunction(paths.LinkPath))
            throw new InvalidOperationException(
                $"链接目录 {paths.LinkPath} 的目标不可达（内存盘可能未挂载）。请先挂载 ImDisk RAM 盘，再重新「生成链接目录」。");

        if (Directory.Exists(paths.LinkPath))
            throw new InvalidOperationException(
                $"路径 {paths.LinkPath} 是普通实体磁盘目录，不是内存盘链接！直接录制会写入真实硬盘 IO。请点击「生成链接目录」将其重建为内存盘链接。");

        // 兼容旧版整目录链接，直到用户重新点击「生成链接目录」切换为轻量模式。
        if (IsDirectoryJunction(paths.MomentumPath))
        {
            ValidateJunctionTarget(paths.MomentumPath, paths.RamMomentumPath, paths.GameRoot);
            return;
        }

        if (IsBrokenDirectoryJunction(paths.MomentumPath))
            throw new InvalidOperationException(
                $"旧版链接目录 {paths.MomentumPath} 的目标不可达（内存盘可能未挂载）。请先挂载 ImDisk RAM 盘，再重新「生成链接目录」。");

        throw new InvalidOperationException(
            $"未创建 TGA 内存盘链接（{paths.LinkPath}）。禁止直接向磁盘录制，请先挂载 ImDisk RAM 盘并在「设置」中执行「生成链接目录」。");
    }

    private static RamDiskVolumeValidator.ValidationResult ValidateJunctionTarget(
        string linkPath,
        string expectedRamTarget,
        string gameRoot)
    {
        var target = TryGetJunctionTarget(linkPath);
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException(
                $"链接目录 {linkPath} 的目标无法解析（内存盘可能已卸载）。请先挂载 ImDisk RAM 盘，再重新「生成链接目录」。");

        if (!Directory.Exists(target))
            throw new InvalidOperationException(
                $"链接目录 {linkPath} 指向的目标不存在（内存盘可能未挂载）：{target}。禁止直接向磁盘录制，请先挂载 ImDisk RAM 盘。");

        if (!PathsEqual(target, expectedRamTarget))
            throw new InvalidOperationException(
                $"链接目录 {linkPath} 未指向内存盘目录：当前目标 {target}，应为 {expectedRamTarget}。请先「取消链接」，确认内存盘已挂载后重新「生成链接目录」。");

        var targetCheck = RamDiskVolumeValidator.ValidateWatchDirectory(target);
        if (!targetCheck.IsRamDisk)
            throw new InvalidOperationException(
                $"链接目标未通过内存盘校验（{target}）：{targetCheck.Message}");

        // Kernel-level final NT path check through the junction itself:
        // confirms opening linkPath really lands on the exact same RAM disk NT path.
        if (!RamDiskVolumeValidator.TryResolveFinalNtPath(linkPath, out var linkFinalNt, out _) ||
            string.IsNullOrWhiteSpace(linkFinalNt))
        {
            throw new InvalidOperationException(
                $"无法通过内核解析链接目录 {linkPath} 的最终设备路径（内存盘可能已失效）。");
        }

        if (!string.Equals(linkFinalNt, targetCheck.FinalNtPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"链接目录 {linkPath} 的内核最终路径（{linkFinalNt}）与内存盘目标（{targetCheck.FinalNtPath}）不一致，已拒绝录制。");
        }

        if (RamDiskVolumeValidator.TryResolveFinalNtPath(gameRoot, out var gameFinalNt, out _))
        {
            var gameNtDevice = RamDiskVolumeValidator.ExtractNtDevicePrefix(gameFinalNt);
            if (!string.IsNullOrWhiteSpace(gameNtDevice) &&
                string.Equals(gameNtDevice, targetCheck.NtDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"TGA 监视目录与游戏根目录位于同一存储卷（{gameNtDevice}），存在直接写入真实磁盘 IO 风险，已拒绝录制。");
            }
        }

        return targetCheck;
    }

    /// <summary>
    /// 捕获前的严格闸门（任务执行 / 回放验证 / 性能预检 / 手动录制共用）：
    /// 设置了游戏根目录时，必须满足——监视目录本身经内核确认为内存盘、链接目录已创建且指向内存盘目标、
    /// 并且实际监视目录与链接解析到同一内存盘内核路径；否则抛出异常拒绝执行，绝不回退到磁盘路径上监视或录制。
    /// </summary>
    public static void EnsureCaptureTargetOnRam(
        string? gameRoot,
        string ramWatchDirectory,
        string effectiveWatchDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameRoot))
        {
            // 无游戏根目录（纯手动/测试模式）：不存在游戏链接概念，仅检查用户配置目录。
            return;
        }

        VerifyCaptureLinkAndRamDisk(gameRoot, ramWatchDirectory, effectiveWatchDirectory);
    }

    /// <summary>
    /// Performs full pre-capture RAM disk + junction + kernel NT path verification
    /// and returns an immutable proof snapshot for the runtime monitoring guard.
    /// </summary>
    public static CaptureRamTargetProof VerifyCaptureLinkAndRamDisk(
        string gameRoot,
        string ramWatchDirectory,
        string effectiveWatchDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameRoot))
            throw new InvalidOperationException("未配置游戏根目录。");
        if (!Directory.Exists(gameRoot))
            throw new InvalidOperationException($"游戏根目录不存在：{gameRoot}");
        if (string.IsNullOrWhiteSpace(ramWatchDirectory))
            throw new InvalidOperationException("未配置 TGA 监视目录（内存盘）。无法确认链接目标。");

        var ramRootCheck = RamDiskVolumeValidator.ValidateWatchDirectory(ramWatchDirectory);
        if (!ramRootCheck.IsRamDisk)
            throw new InvalidOperationException(ramRootCheck.Message);

        var paths = ResolvePaths(gameRoot, ramWatchDirectory);
        EnsureLinkedToRam(paths);

        var usesCaptureSubfolder = IsDirectoryJunction(paths.LinkPath);
        var activeLinkPath = usesCaptureSubfolder ? paths.LinkPath : paths.MomentumPath;
        var expectedTarget = usesCaptureSubfolder ? paths.RamCapturePath : paths.RamMomentumPath;

        if (!PathsEqual(effectiveWatchDirectory, expectedTarget))
            throw new InvalidOperationException(
                $"TGA 监视目录未落在内存盘链接目录上：{effectiveWatchDirectory}（应为 {expectedTarget}）。请确认已「生成链接目录」且内存盘已挂载。");

        var effectiveCheck = RamDiskVolumeValidator.ValidateWatchDirectory(effectiveWatchDirectory);
        if (!effectiveCheck.IsRamDisk ||
            string.IsNullOrWhiteSpace(effectiveCheck.NtDevicePath) ||
            string.IsNullOrWhiteSpace(effectiveCheck.FinalNtPath))
        {
            throw new InvalidOperationException(
                $"实际 TGA 监视目录未通过内存盘校验：{effectiveCheck.Message}");
        }

        if (!RamDiskVolumeValidator.TryResolveFinalNtPath(activeLinkPath, out var linkFinalNt, out _) ||
            !string.Equals(linkFinalNt, effectiveCheck.FinalNtPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"链接目录 {activeLinkPath} 的实际目标（{linkFinalNt ?? "不可达"}）与内存盘监视目录（{effectiveCheck.FinalNtPath}）不一致。");
        }

        return new CaptureRamTargetProof(
            GameRootDirectory: paths.GameRoot,
            GameMomentumDirectory: paths.MomentumPath,
            ActiveLinkPath: activeLinkPath,
            ExpectedRamTarget: expectedTarget,
            EffectiveWatchDirectory: PathSanitizer.GetFullPath(effectiveWatchDirectory),
            WatchDriveRoot: effectiveCheck.DriveRoot,
            ExpectedNtDevice: effectiveCheck.NtDevicePath,
            ExpectedNtFinalPath: effectiveCheck.FinalNtPath,
            RamDriverKind: effectiveCheck.DriverKind,
            UsesCaptureSubfolder: usesCaptureSubfolder);
    }

    /// <summary>
    /// 在 <c>momentum\mmod_tga</c> 创建指向 RAM 盘 <c>mmod_tga</c> 的轻量目录链接（不复制游戏目录）。
    /// 若检测到旧版整目录链接或 <c>_momentum</c> 备份，会先自动安全还原实体 <c>momentum</c> 并清理旧 RAM 副本。
    /// </summary>
    public static void CreateLink(LinkPaths paths, bool overwriteRamCopy)
    {
        if (!Directory.Exists(paths.GameRoot))
            throw new InvalidOperationException($"游戏根目录不存在：{paths.GameRoot}");

        var ramRoot = Path.GetDirectoryName(paths.RamCapturePath)!;
        if (!Directory.Exists(ramRoot))
            throw new InvalidOperationException($"RAM 监视目录不存在：{ramRoot}（请确认 ImDisk 已挂载）");

        var ramCheck = RamDiskVolumeValidator.ValidateWatchDirectory(ramRoot);
        if (!ramCheck.IsRamDisk)
            throw new InvalidOperationException($"拒绝创建链接：{ramCheck.Message}");

        if (RamDiskVolumeValidator.TryResolveFinalNtPath(paths.GameRoot, out var gameNtPath, out _))
        {
            var gameNtDevice = RamDiskVolumeValidator.ExtractNtDevicePrefix(gameNtPath);
            if (!string.IsNullOrWhiteSpace(gameNtDevice) &&
                string.Equals(gameNtDevice, ramCheck.NtDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"拒绝创建链接：TGA 监视目录与游戏根目录位于同一存储卷（{gameNtDevice}）。");
            }
        }

        // 自动迁移旧版整目录链接：先把 _momentum 还原回实体 momentum，释放 RAM 盘上的整份旧副本。
        if (IsDirectoryJunction(paths.MomentumPath) ||
            IsBrokenDirectoryJunction(paths.MomentumPath) ||
            Directory.Exists(paths.BackupPath))
        {
            RemoveLegacyWholeFolderLink(paths);
        }

        if (!Directory.Exists(paths.MomentumPath))
            throw new InvalidOperationException($"未找到游戏目录：{paths.MomentumPath}");

        Directory.CreateDirectory(paths.RamCapturePath);
        if (overwriteRamCopy)
        {
            foreach (var staleTga in Directory.EnumerateFiles(paths.RamCapturePath, "*.tga", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(staleTga); } catch { }
            }
        }

        if (IsDirectoryJunction(paths.LinkPath) || IsBrokenDirectoryJunction(paths.LinkPath))
        {
            RemoveLinkPathIfExists(paths.LinkPath);
        }
        else if (Directory.Exists(paths.LinkPath))
        {
            var hasNonTga = Directory.EnumerateFileSystemEntries(paths.LinkPath)
                .Any(entry => !entry.EndsWith(".tga", StringComparison.OrdinalIgnoreCase));
            if (hasNonTga)
                throw new InvalidOperationException(
                    $"目录 {paths.LinkPath} 已存在且包含非 TGA 文件，已拒绝覆盖。请手动清理后重试。");

            DeleteDirectoryTree(paths.LinkPath);
        }

        CreateJunction(paths.LinkPath, paths.RamCapturePath);
    }

    /// <summary>
    /// 是否存在可通过「取消链接」清理的状态（新版轻量链接或旧版整目录链接产物）。
    /// </summary>
    public static bool HasRemovableLinkArtifacts(LinkPaths paths) =>
        IsDirectoryJunction(paths.LinkPath) ||
        IsBrokenDirectoryJunction(paths.LinkPath) ||
        SafeDirectoryExists(paths.RamCapturePath) ||
        IsDirectoryJunction(paths.MomentumPath) ||
        IsBrokenDirectoryJunction(paths.MomentumPath) ||
        Directory.Exists(paths.BackupPath) ||
        SafeDirectoryExists(paths.RamMomentumPath);

    /// <summary>
    /// 删除 <c>momentum\mmod_tga</c> 轻量链接与 RAM 盘 <c>mmod_tga</c>；若存在旧版整目录链接则一并还原清理。
    /// </summary>
    /// <returns>若已执行清理为 <c>true</c>；若本就已无链接相关目录则为 <c>false</c>（幂等）。</returns>
    public static bool RemoveLink(LinkPaths paths)
    {
        if (!Directory.Exists(paths.GameRoot))
            throw new InvalidOperationException($"游戏根目录不存在：{paths.GameRoot}");

        var changed = false;

        if (IsDirectoryJunction(paths.LinkPath) || IsBrokenDirectoryJunction(paths.LinkPath))
        {
            RemoveLinkPathIfExists(paths.LinkPath);
            changed = true;
        }

        if (SafeDirectoryExists(paths.RamCapturePath))
        {
            TryDeleteRamCopy(paths.RamCapturePath);
            changed = true;
        }

        if (RemoveLegacyWholeFolderLink(paths))
            changed = true;

        return changed;
    }

    private static bool RemoveLegacyWholeFolderLink(LinkPaths paths)
    {
        var hadJunction = IsDirectoryJunction(paths.MomentumPath) || IsBrokenDirectoryJunction(paths.MomentumPath);
        var hadBackup = Directory.Exists(paths.BackupPath);
        var hadRamCopy = SafeDirectoryExists(paths.RamMomentumPath);

        if (!hadJunction && !hadBackup && !hadRamCopy)
            return false;

        if (!hadJunction && !hadBackup && Directory.Exists(paths.MomentumPath))
        {
            if (hadRamCopy)
                TryDeleteRamCopy(paths.RamMomentumPath);
            return hadRamCopy;
        }

        if (hadJunction)
            RemoveLinkPathIfExists(paths.MomentumPath);

        if (Directory.Exists(paths.MomentumPath) && !IsDirectoryJunction(paths.MomentumPath))
        {
            if (hadBackup)
            {
                try { DeleteDirectoryTree(paths.BackupPath); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"已存在实体 {MomentumFolderName}，无法自动清理 {BackupFolderName}：{ex.Message}");
                }
            }

            TryDeleteRamCopy(paths.RamMomentumPath);
            return true;
        }

        if (hadBackup)
            RestoreBackupFolder(paths.BackupPath, paths.MomentumPath);

        TryDeleteRamCopy(paths.RamMomentumPath);
        return true;
    }

    private static bool SafeDirectoryExists(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 目标盘未挂载时，Directory.Exists 可能为 false，但仍可能是损坏的 junction。
    /// </summary>
    private static bool IsBrokenDirectoryJunction(string path)
    {
        try
        {
            if (!Path.Exists(path))
                return false;
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.Directory) != 0 &&
                   (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteRamCopy(string ramMomentumPath)
    {
        try
        {
            if (SafeDirectoryExists(ramMomentumPath))
                DeleteDirectoryTree(ramMomentumPath);
        }
        catch
        {
            // RAM 未挂载或清理失败不影响本地还原
        }
    }

    /// <summary>
    /// 将 <c>_momentum</c> 还原为 <c>momentum</c>；Move 失败时复制后删除备份（与创建链接时的策略一致）。
    /// </summary>
    private static void RestoreBackupFolder(string backupPath, string linkPath)
    {
        if (!Directory.Exists(backupPath))
            return;

        RemoveLinkPathIfExists(linkPath);

        if (Directory.Exists(linkPath))
        {
            throw new InvalidOperationException(
                $"无法还原：{linkPath} 仍存在。请手动删除该路径后重试。");
        }

        IOException? lastMoveError = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0)
                Thread.Sleep(150 * attempt);

            try
            {
                Directory.Move(backupPath, linkPath);
                return;
            }
            catch (IOException ex)
            {
                lastMoveError = ex;
            }
        }

        try
        {
            CopyDirectory(backupPath, linkPath);
            DeleteDirectoryTree(backupPath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"无法将 {BackupFolderName} 还原为 {MomentumFolderName}。请关闭游戏、资源管理器或杀毒软件对该目录的占用后重试。",
                lastMoveError is null ? ex : new AggregateException(lastMoveError, ex));
        }
    }

    private static void EnsureBackupFolder(LinkPaths paths)
    {
        if (Directory.Exists(paths.BackupPath))
        {
            RemoveLinkPathIfExists(paths.LinkPath);
            return;
        }

        if (Directory.Exists(paths.LinkPath))
        {
            if (IsDirectoryJunction(paths.LinkPath))
                Directory.Delete(paths.LinkPath, recursive: false);
            else
            {
                try
                {
                    Directory.Move(paths.LinkPath, paths.BackupPath);
                }
                catch (IOException)
                {
                    CopyDirectory(paths.LinkPath, paths.BackupPath);
                    DeleteDirectoryTree(paths.LinkPath);
                }

                return;
            }
        }

        if (Directory.Exists(paths.RamMomentumPath))
        {
            CopyDirectory(paths.RamMomentumPath, paths.BackupPath);
            return;
        }

        throw new InvalidOperationException(
            $"未找到 {MomentumFolderName}、{BackupFolderName} 或 RAM 盘副本，请确认游戏根路径与 TGA 监视目录正确。");
    }

    private static void RemoveLinkPathIfExists(string linkPath)
    {
        if (IsDirectoryJunction(linkPath) || IsBrokenDirectoryJunction(linkPath))
        {
            Directory.Delete(linkPath, recursive: false);
            return;
        }

        if (!Directory.Exists(linkPath))
            return;

        DeleteDirectoryTree(linkPath);
    }

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        var target = PathSanitizer.GetFullPath(targetPath);
        if (!Directory.Exists(target))
            throw new InvalidOperationException($"链接目标不存在：{target}");

        var junction = PathSanitizer.GetFullPath(junctionPath);
        RemoveLinkPathIfExists(junction);

        if (Directory.Exists(junction))
            throw new InvalidOperationException($"无法创建链接，路径仍存在：{junction}");

        try
        {
            CreateJunctionViaMklink(junction, target);
        }
        catch (Exception mklinkEx)
        {
            try
            {
                WindowsJunctionHelper.Create(junction, target);
            }
            catch (IOException ioctlEx)
            {
                var win32 = ioctlEx.InnerException as Win32Exception;
                var detail = win32?.Message ?? ioctlEx.Message;
                throw new InvalidOperationException(
                    $"创建目录链接失败：{detail}（mklink：{mklinkEx.Message}）",
                    ioctlEx);
            }
        }
    }

    private static void CreateJunctionViaMklink(string junctionPath, string targetPath)
    {
        var arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"";
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException("无法启动 cmd 执行 mklink。");

        var stderr = process.StandardError.ReadToEnd();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var msg = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(msg) ? $"mklink 失败，退出码 {process.ExitCode}。" : msg);
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        var source = PathSanitizer.GetFullPath(sourceDir);
        var dest = PathSanitizer.GetFullPath(destDir);
        Directory.CreateDirectory(dest);

        foreach (var directory in Directory.EnumerateDirectories(source, "*", CopyEnumerationOptions))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(dest, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", CopyEnumerationOptions))
        {
            var relative = Path.GetRelativePath(source, file);
            var targetFile = Path.Combine(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(file, targetFile, overwrite: true);
        }
    }

    private static void DeleteDirectoryTree(string path)
    {
        if (IsDirectoryJunction(path))
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            RunRobocopyPurge(path);
        }
    }

    private static void RunRobocopyPurge(string directory)
    {
        var empty = Path.Combine(AppDataPaths.TempRoot, "mmod_record_empty_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var arguments =
                $"\"{empty}\" \"{directory}\" /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS /nc /ns /np";
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "robocopy",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new InvalidOperationException("无法启动 robocopy 清理目录。");

            process.WaitForExit();
            if (process.ExitCode is > 7)
                throw new InvalidOperationException($"清理目录失败（robocopy {process.ExitCode}）：{directory}");

            Directory.Delete(directory, recursive: true);
        }
        finally
        {
            try
            {
                Directory.Delete(empty, recursive: true);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        var na = PathSanitizer.GetFullPath(a).TrimEnd('\\', '/');
        var nb = PathSanitizer.GetFullPath(b).TrimEnd('\\', '/');
        return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }
}
