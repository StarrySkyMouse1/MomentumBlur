using System.IO;
using Mmod.Core.Models;

namespace Mmod.Core.Services;

/// <summary>
/// Runtime safety monitor running during active TGA capture. Detects RAM disk
/// unmount/removal, junction link deletion or retargeting, and TGA writes
/// landing on physical disk I/O, aborting capture immediately.
/// </summary>
public interface IRamDiskRuntimeGuard : IDisposable
{
    Task ViolationTask { get; }
    CancellationToken EmergencyToken { get; }
    RamDiskSafetyViolationException? Violation { get; }
    bool IsViolated { get; }

    void ThrowIfViolated();
    void VerifyNow();
}

/// <summary>
/// Dedicated background-thread + FileSystemWatcher guard that continuously
/// verifies the RAM disk mount, junction kernel NT path, and absence of TGA
/// writes to physical game directories throughout an active recording attempt.
/// </summary>
public sealed class RamDiskRuntimeGuard : IRamDiskRuntimeGuard
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);
    private const int FallbackDirectoryScanIntervalTicks = 8; // ~2s fallback behind real-time FileSystemWatcher

    private readonly MomentumDirectoryLinkService.CaptureRamTargetProof _proof;
    private readonly string _sessionPrefix;
    private readonly Action<RamDiskSafetyViolationException>? _onViolation;
    private readonly TimeSpan _pollInterval;

    private readonly CancellationTokenSource _emergencyCts = new();
    private readonly TaskCompletionSource _violationTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _stopEvent = new(false);

    private readonly Dictionary<string, long> _baselineMomentumTgas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _baselineGameRootTgas = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<FileSystemWatcher> _watchers = [];
    private Thread? _monitorThread;
    private RamDiskSafetyViolationException? _violation;
    private int _checking;
    private int _forceDirectoryScan;
    private int _disposed;

    public RamDiskRuntimeGuard(
        MomentumDirectoryLinkService.CaptureRamTargetProof proof,
        string sessionPrefix,
        Action<RamDiskSafetyViolationException>? onViolation = null,
        TimeSpan? pollInterval = null)
    {
        _proof = proof;
        _sessionPrefix = sessionPrefix ?? string.Empty;
        _onViolation = onViolation;
        _pollInterval = pollInterval is { TotalMilliseconds: >= 50 } ? pollInterval.Value : DefaultPollInterval;
    }

    public Task ViolationTask => _violationTcs.Task;
    public CancellationToken EmergencyToken => _emergencyCts.Token;
    public RamDiskSafetyViolationException? Violation => Volatile.Read(ref _violation);
    public bool IsViolated => Volatile.Read(ref _violation) is not null;

    /// <summary>
    /// Captures pre-recording physical directory baselines, performs an immediate
    /// synchronous verification, installs FileSystemWatchers, and launches the
    /// dedicated monitoring thread.
    /// </summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(RamDiskRuntimeGuard));

        if (_proof.UsesCaptureSubfolder)
            SnapshotExistingTgas(_proof.GameMomentumDirectory, _baselineMomentumTgas);
        SnapshotExistingTgas(_proof.GameRootDirectory, _baselineGameRootTgas);

        // Synchronous proof before starting watchers / thread.
        VerifyNow();

        StartWatchers();

        _monitorThread = new Thread(MonitorLoop)
        {
            IsBackground = true,
            Name = "Mmod.RamDiskRuntimeGuard",
            Priority = ThreadPriority.Normal,
        };
        _monitorThread.Start();
    }

    public void ThrowIfViolated()
    {
        if (Volatile.Read(ref _violation) is { } ex)
            throw ex;
    }

    /// <summary>
    /// Synchronous on-demand check of RAM disk mount, junction NT path identity,
    /// and physical disk TGA leaks. Throws <see cref="RamDiskSafetyViolationException"/>
    /// immediately on any violation.
    /// </summary>
    public void VerifyNow()
    {
        ThrowIfViolated();
        CheckOnce(includeDirectoryScan: true);
        ThrowIfViolated();
    }

    private void MonitorLoop()
    {
        var tick = 0;
        while (!_stopEvent.IsSet && !IsViolated)
        {
            try
            {
                tick++;
                var includeScan = (tick % FallbackDirectoryScanIntervalTicks == 0)
                    || Interlocked.Exchange(ref _forceDirectoryScan, 0) != 0
                    || _watchers.Count == 0;
                CheckOnce(includeDirectoryScan: includeScan);
            }
            catch (Exception ex)
            {
                Trip(
                    RamDiskViolationKind.RamDiskUnavailable,
                    $"运行时内存盘监控发生异常，为防止写入真实磁盘 IO 已强制中断：{ex.Message}",
                    ex);
                return;
            }

            if (IsViolated)
                return;

            _stopEvent.Wait(_pollInterval);
        }
    }

    private void CheckOnce(bool includeDirectoryScan)
    {
        if (IsViolated || _stopEvent.IsSet)
            return;

        if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0)
            return;

        try
        {
            CheckOnceCore(includeDirectoryScan);
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private void CheckOnceCore(bool includeDirectoryScan)
    {
        if (IsViolated || _stopEvent.IsSet)
            return;

        // 1. Fast kernel-level RAM disk volume & NT final path verification.
        //    Opening EffectiveWatchDirectory via GetFinalPathNameByHandle directly
        //    proves volume readiness, directory existence, and device identity in one syscall.
        if (!RamDiskVolumeValidator.TryResolveFinalNtPath(_proof.EffectiveWatchDirectory, out var watchNtPath, out var watchErr) ||
            string.IsNullOrWhiteSpace(watchNtPath))
        {
            Trip(
                RamDiskViolationKind.RamDiskUnavailable,
                $"内存盘监视目录在录制过程中不可访问或已卸载（Win32={watchErr}）：{_proof.EffectiveWatchDirectory}，已立即中断录制。");
            return;
        }

        var watchNtDevice = RamDiskVolumeValidator.ExtractNtDevicePrefix(watchNtPath);
        if (!string.Equals(watchNtPath, _proof.ExpectedNtFinalPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(watchNtDevice, _proof.ExpectedNtDevice, StringComparison.OrdinalIgnoreCase))
        {
            var kind = RamDiskVolumeValidator.IsVerifiedRamDiskNtDevice(watchNtDevice, _proof.WatchDriveRoot)
                ? RamDiskViolationKind.RamDiskUnavailable
                : RamDiskViolationKind.WatchDirectoryNotRamDisk;
            Trip(
                kind,
                $"TGA 监视目录的底层设备在录制过程中发生变化：原 {_proof.ExpectedNtFinalPath}，现 {watchNtPath}，已立即中断录制。");
            return;
        }

        // 2. Check junction integrity: must STILL be a directory reparse point
        //    resolving in kernel to ExpectedNtFinalPath.
        FileAttributes linkAttrs;
        try
        {
            linkAttrs = File.GetAttributes(_proof.ActiveLinkPath);
        }
        catch (FileNotFoundException)
        {
            Trip(
                RamDiskViolationKind.JunctionBrokenOrChanged,
                $"内存盘链接目录在录制过程中被删除或丢失：{_proof.ActiveLinkPath}，已立即中断录制以防止游戏往实体磁盘写入 TGA。");
            return;
        }
        catch (DirectoryNotFoundException)
        {
            Trip(
                RamDiskViolationKind.JunctionBrokenOrChanged,
                $"内存盘链接目录在录制过程中被删除或丢失：{_proof.ActiveLinkPath}，已立即中断录制以防止游戏往实体磁盘写入 TGA。");
            return;
        }
        catch (Exception ex)
        {
            Trip(
                RamDiskViolationKind.JunctionBrokenOrChanged,
                $"无法读取内存盘链接目录属性（{_proof.ActiveLinkPath}）：{ex.Message}，已立即中断录制。",
                ex);
            return;
        }

        if ((linkAttrs & FileAttributes.Directory) == 0 || (linkAttrs & FileAttributes.ReparsePoint) == 0)
        {
            // Link was replaced by a real physical directory! Check if TGAs already landed inside it.
            var leakedInReplacedDir = FindAnyTgaInDirectory(_proof.ActiveLinkPath);
            if (leakedInReplacedDir is not null)
            {
                Trip(
                    RamDiskViolationKind.PhysicalDiskTgaWriteDetected,
                    $"检测到严重风险：链接目录 {_proof.ActiveLinkPath} 已变为真实硬盘目录，且检测到 TGA 正在写入物理磁盘（{leakedInReplacedDir}）！已紧急中断程序。");
            }
            else
            {
                Trip(
                    RamDiskViolationKind.JunctionBrokenOrChanged,
                    $"检测到严重风险：内存盘链接目录 {_proof.ActiveLinkPath} 已变为普通实体磁盘目录（不再是目录链接）！已紧急中断录制以防写入真实磁盘 IO。");
            }
            return;
        }

        if (!RamDiskVolumeValidator.TryResolveFinalNtPath(_proof.ActiveLinkPath, out var linkNtPath, out var linkErr) ||
            string.IsNullOrWhiteSpace(linkNtPath))
        {
            Trip(
                RamDiskViolationKind.JunctionBrokenOrChanged,
                $"内存盘链接目录 {_proof.ActiveLinkPath} 的目标已不可达（Win32={linkErr}，内存盘可能已卸载），已立即中断录制。");
            return;
        }

        if (!string.Equals(linkNtPath, _proof.ExpectedNtFinalPath, StringComparison.OrdinalIgnoreCase))
        {
            var isPhysical = linkNtPath.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase);
            Trip(
                isPhysical ? RamDiskViolationKind.PhysicalDiskTgaWriteDetected : RamDiskViolationKind.JunctionBrokenOrChanged,
                $"内存盘链接目录 {_proof.ActiveLinkPath} 指向发生改变：当前解析为 {linkNtPath}（应为 {_proof.ExpectedNtFinalPath}），已立即中断录制。");
            return;
        }

        // 3. Periodic fallback scan of physical game directories behind FileSystemWatcher
        //    (runs every ~2s or immediately on FileSystemWatcher buffer error).
        if (includeDirectoryScan)
        {
            if (_proof.UsesCaptureSubfolder)
                ScanDirectoryForPhysicalTgaWrites(_proof.GameMomentumDirectory, _baselineMomentumTgas);

            ScanDirectoryForPhysicalTgaWrites(_proof.GameRootDirectory, _baselineGameRootTgas);
        }
    }

    private void StartWatchers()
    {
        try
        {
            if (_proof.UsesCaptureSubfolder && Directory.Exists(_proof.GameMomentumDirectory))
            {
                var momentumWatcher = new FileSystemWatcher(_proof.GameMomentumDirectory)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                    InternalBufferSize = 32 * 1024,
                };
                momentumWatcher.Created += (_, e) => OnMomentumEntryChanged(e.FullPath, e.Name, isDeleteOrRename: false);
                momentumWatcher.Changed += (_, e) => OnMomentumEntryChanged(e.FullPath, e.Name, isDeleteOrRename: false);
                momentumWatcher.Deleted += (_, e) => OnMomentumEntryChanged(e.FullPath, e.Name, isDeleteOrRename: true);
                momentumWatcher.Renamed += (_, e) =>
                {
                    OnMomentumEntryChanged(e.OldFullPath, e.OldName, isDeleteOrRename: true);
                    OnMomentumEntryChanged(e.FullPath, e.Name, isDeleteOrRename: false);
                };
                momentumWatcher.Error += (_, _) => Volatile.Write(ref _forceDirectoryScan, 1);
                momentumWatcher.EnableRaisingEvents = true;
                _watchers.Add(momentumWatcher);
            }

            if (Directory.Exists(_proof.GameRootDirectory))
            {
                var rootWatcher = new FileSystemWatcher(_proof.GameRootDirectory)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 16 * 1024,
                };
                rootWatcher.Created += (_, e) => OnGameRootEntryChanged(e.FullPath, e.Name, isDeleteOrRename: false);
                rootWatcher.Changed += (_, e) => OnGameRootEntryChanged(e.FullPath, e.Name, isDeleteOrRename: false);
                rootWatcher.Deleted += (_, e) => OnGameRootEntryChanged(e.FullPath, e.Name, isDeleteOrRename: true);
                rootWatcher.Renamed += (_, e) =>
                {
                    OnGameRootEntryChanged(e.OldFullPath, e.OldName, isDeleteOrRename: true);
                    OnGameRootEntryChanged(e.FullPath, e.Name, isDeleteOrRename: false);
                };
                rootWatcher.Error += (_, _) => Volatile.Write(ref _forceDirectoryScan, 1);
                rootWatcher.EnableRaisingEvents = true;
                _watchers.Add(rootWatcher);
            }
        }
        catch
        {
            // Dedicated polling thread remains active even if a FileSystemWatcher fails to attach.
        }
    }

    private void OnMomentumEntryChanged(string fullPath, string? name, bool isDeleteOrRename)
    {
        if (IsViolated || _stopEvent.IsSet || string.IsNullOrEmpty(name))
            return;

        if (string.Equals(name, MomentumDirectoryLinkService.CaptureSubfolderName, StringComparison.OrdinalIgnoreCase))
        {
            if (isDeleteOrRename)
            {
                Trip(
                    RamDiskViolationKind.JunctionBrokenOrChanged,
                    $"监控到内存盘链接目录 {_proof.ActiveLinkPath} 被删除或重命名，已立即中断录制。");
            }
            else
            {
                CheckOnce(includeDirectoryScan: false);
            }
            return;
        }

        if (!isDeleteOrRename && name.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
        {
            if (IsNewOrModifiedPhysicalTga(fullPath, name, _baselineMomentumTgas))
            {
                Trip(
                    RamDiskViolationKind.PhysicalDiskTgaWriteDetected,
                    $"检测到游戏正在向物理磁盘目录写入 TGA 文件（{fullPath}），未经过内存盘链接！已立即中断录制保护磁盘。");
            }
        }
    }

    private void OnGameRootEntryChanged(string fullPath, string? name, bool isDeleteOrRename)
    {
        if (IsViolated || _stopEvent.IsSet || string.IsNullOrEmpty(name))
            return;

        if (!_proof.UsesCaptureSubfolder &&
            string.Equals(name, MomentumDirectoryLinkService.MomentumFolderName, StringComparison.OrdinalIgnoreCase))
        {
            if (isDeleteOrRename)
            {
                Trip(
                    RamDiskViolationKind.JunctionBrokenOrChanged,
                    $"监控到旧版内存盘链接目录 {_proof.ActiveLinkPath} 被删除或重命名，已立即中断录制。");
            }
            else
            {
                CheckOnce(includeDirectoryScan: false);
            }
            return;
        }

        if (!isDeleteOrRename && name.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
        {
            if (IsNewOrModifiedPhysicalTga(fullPath, name, _baselineGameRootTgas))
            {
                Trip(
                    RamDiskViolationKind.PhysicalDiskTgaWriteDetected,
                    $"检测到游戏根目录物理磁盘出现 TGA 写入（{fullPath}）！已立即中断录制保护磁盘。");
            }
        }
    }

    private void ScanDirectoryForPhysicalTgaWrites(string directory, Dictionary<string, long> baseline)
    {
        if (!Directory.Exists(directory))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.tga", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (IsNewOrModifiedPhysicalTga(file, name, baseline))
                {
                    Trip(
                        RamDiskViolationKind.PhysicalDiskTgaWriteDetected,
                        $"检测到 TGA 正在写入真实磁盘目录（{file}），已立即中断录制以保护物理硬盘 IO。");
                    return;
                }
            }
        }
        catch
        {
            // Directory enumeration error on game drive does not mask RAM checks.
        }
    }

    private bool IsNewOrModifiedPhysicalTga(string fullPath, string fileName, Dictionary<string, long> baseline)
    {
        // Any file matching the active session prefix on physical disk is an immediate proof of leakage.
        if (!string.IsNullOrEmpty(_sessionPrefix) &&
            fileName.StartsWith(_sessionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!baseline.TryGetValue(fileName, out var baselineTicks))
            return true;

        try
        {
            var writeTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            return writeTicks > baselineTicks;
        }
        catch
        {
            return false;
        }
    }

    private static void SnapshotExistingTgas(string directory, Dictionary<string, long> target)
    {
        target.Clear();
        if (!Directory.Exists(directory))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.tga", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var name = Path.GetFileName(file);
                    target[name] = File.GetLastWriteTimeUtc(file).Ticks;
                }
                catch
                {
                    // ignore
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private static string? FindAnyTgaInDirectory(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*.tga", SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private void Trip(RamDiskViolationKind kind, string message, Exception? inner = null)
    {
        var ex = new RamDiskSafetyViolationException(message, kind, inner);
        if (Interlocked.CompareExchange(ref _violation, ex, null) is not null)
            return;

        try { _emergencyCts.Cancel(); } catch { }
        _violationTcs.TrySetResult();

        if (_onViolation is { } callback)
        {
            // Dispatch emergency stop callback immediately without blocking the monitor thread.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { callback(ex); } catch { }
            });
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _stopEvent.Set();

        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // ignore
            }
        }
        _watchers.Clear();

        if (_monitorThread is { IsAlive: true })
        {
            try { _monitorThread.Join(TimeSpan.FromSeconds(2)); } catch { }
        }
        _monitorThread = null;

        _emergencyCts.Dispose();
        _stopEvent.Dispose();
    }
}
