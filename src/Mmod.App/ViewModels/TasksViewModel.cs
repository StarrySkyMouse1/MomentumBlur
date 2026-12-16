using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mmod.Core.Models;
using Mmod.Core.Services;
using System.Windows.Threading;

namespace Mmod.App.ViewModels;

public partial class TasksViewModel : ObservableObject
{
    private readonly SettingsViewModel _settings;
    private readonly ReplayCatalogService _catalog = new();
    private readonly RenderTaskRepository _repository = new();
    private readonly RenderTaskRunner _runner;
    private readonly DispatcherTimer _runnerUiTimer;
    private readonly DispatcherTimer _catalogFilterTimer;
    private CancellationTokenSource? _catalogFilterCancellation;
    private int _runnerUiTicks;
    private double _lastEtaConsumptionRate;

    public ObservableCollection<ReplayTreeNode> Catalog { get; private set; } = [];
    public ObservableCollection<ReplayTreeNode> CatalogView { get; private set; } = [];
    public ObservableCollection<TaskListItem> Queue { get; } = [];
    public ObservableCollection<TaskListItem> History { get; } = [];
    /// <summary>回放记录页左侧「已选列表」：与右侧树的勾选双向同步。</summary>
    public ObservableCollection<ReplayTreeNode> SelectedReplays { get; } = [];
    private readonly HashSet<string> _expandedHistory = [];
    [ObservableProperty] private string statusText = "请刷新回放记录并勾选需要执行的记录。";
    /// <summary>
    /// 任务页常驻状态条（ui:InfoBar）的语义等级。
    /// 与合成页一致：只把已有状态文案分类，不伪造状态。
    /// </summary>
    [ObservableProperty] private Wpf.Ui.Controls.InfoBarSeverity statusSeverity = Wpf.Ui.Controls.InfoBarSeverity.Informational;
    [ObservableProperty] private TaskListItem? selectedTask;
    [ObservableProperty] private string runtimeText = "当前没有正在录制的节点。";

    // ---- 设计稿呈现层 ----
    [ObservableProperty] private string catalogFilter = string.Empty;
    [ObservableProperty] private string catalogCountText = "可执行 0 · 旧版 0";
    [ObservableProperty] private string selectionCountText = "尚未勾选";
    [ObservableProperty] private int selectedTaskForegroundCaptureFpsLimit = ProjectConstants.DefaultForegroundCaptureFpsLimit;
    [ObservableProperty] private bool canEditSelectedTaskForegroundCaptureFpsLimit;

    // ---- 空态可见性（画板 04 · ③）----
    /// <summary>回放树为空（刷新后无可执行记录）。</summary>
    [ObservableProperty] private bool isCatalogEmpty = true;
    /// <summary>执行队列为空。</summary>
    [ObservableProperty] private bool isQueueEmpty = true;
    /// <summary>历史为空。</summary>
    [ObservableProperty] private bool isHistoryEmpty = true;

    // ---- 页签计数（画板 03「执行队列 ③」）----
    /// <summary>执行队列中的任务数，驱动页签徽标。</summary>
    [ObservableProperty] private int queueCount;

    // ---- 遥测指标块 ----
    [ObservableProperty] private string backlogValueText = "—";
    [ObservableProperty] private string backlogSubText = "等待采样";
    [ObservableProperty] private string consumptionRatioText = "—";
    [ObservableProperty] private string consumptionSubText = "等待采样";
    [ObservableProperty] private TaskPresentationState consumptionRatioSeverity = TaskPresentationState.Idle;
    [ObservableProperty] private string diskFreeText = "—";
    [ObservableProperty] private string diskSubText = "等待采样";
    // 编码速率：真实来源是原生 frames_output 计数（OutputFramesPerSecond）。
    [ObservableProperty] private string encoderRateText = "—";
    [ObservableProperty] private string encoderRateSubText = "等待采样";
    [ObservableProperty] private string remainingTimeText = "—";
    [ObservableProperty] private string remainingTimeSubText = "开始队列后估算";
    [ObservableProperty] private string currentVideoSpecText = "暂无待执行任务";
    [ObservableProperty] private string currentVideoSpecSubText = "创建任务后显示冻结的视频规格";

    [RelayCommand]
    private void RemoveSelectedReplay(ReplayTreeNode? node)
    {
        if (node is not null)
            node.IsSelected = false;
    }

    [RelayCommand]
    private void ClearSelectedReplays()
    {
        foreach (var node in SelectedReplays.ToArray())
            node.IsSelected = false;
    }

    partial void OnCatalogFilterChanged(string value)
    {
        // AutoSuggestBox updates on every keystroke. Rebuilding a large WPF tree
        // for every intermediate value causes repeated container creation and layout.
        // A short debounce keeps typing responsive while preserving live search.
        _catalogFilterCancellation?.Cancel();
        _catalogFilterTimer.Stop();
        _catalogFilterTimer.Start();
    }

    private async Task ApplyCatalogFilterAsync()
    {
        _catalogFilterCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _catalogFilterCancellation = cancellation;

        var query = CatalogFilter?.Trim() ?? string.Empty;
        var catalogSnapshot = Catalog.ToArray();
        try
        {
            // Recursive matching and filtered-tree construction can be expensive for
            // large replay catalogs. Keep that CPU work off the WPF dispatcher.
            var filtered = await Task.Run(
                () => BuildCatalogFilter(catalogSnapshot, query, cancellation.Token),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_catalogFilterCancellation, cancellation))
                return;

            // Await resumes on the UI dispatcher. Publish once so TreeView performs
            // one binding/layout pass rather than one pass per matching branch.
            CatalogView = new ObservableCollection<ReplayTreeNode>(filtered);
            OnPropertyChanged(nameof(CatalogView));
            IsCatalogEmpty = filtered.Count == 0;
            CatalogEmptyHint = query.Length == 0
                ? "启动合成后，完成的片段会出现在这里"
                : $"没有与「{query}」匹配的回放记录";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // New input or a catalog refresh superseded this result.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_catalogFilterCancellation, cancellation))
                SetStatus($"搜索回放记录失败：{ex.Message}", Wpf.Ui.Controls.InfoBarSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(_catalogFilterCancellation, cancellation))
                _catalogFilterCancellation = null;
            cancellation.Dispose();
        }
    }

    private static List<ReplayTreeNode> BuildCatalogFilter(
        IReadOnlyList<ReplayTreeNode> catalog,
        string query,
        CancellationToken cancellationToken)
    {
        var filtered = new List<ReplayTreeNode>(catalog.Count);
        foreach (var map in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.Length == 0 || map.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            {
                filtered.Add(map);
                continue;
            }

            var mapClone = map.CloneFiltered(query, cancellationToken);
            if (mapClone is not null)
                filtered.Add(mapClone);
        }
        return filtered;
    }

    /// <summary>空态说明文字：区分「还没有记录」与「筛选无结果」。</summary>
    [ObservableProperty] private string catalogEmptyHint = "启动合成后，完成的片段会出现在这里";

    public TasksViewModel(SettingsViewModel settings)
    {
        _settings = settings; _runner = new RenderTaskRunner(_repository);
        ReplayTreeNode.SelectionChanged += UpdateSelectionCount;
        _catalogFilterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _catalogFilterTimer.Tick += (_, _) =>
        {
            _catalogFilterTimer.Stop();
            _ = ApplyCatalogFilterAsync();
        };
        _runnerUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _runnerUiTimer.Tick += (_, _) => UpdateRunnerProjection();
        _runner.Changed += () => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!_runnerUiTimer.IsEnabled)
                _runnerUiTimer.Start();
        });
        _runner.CriticalAlert += (title, message) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            _ = _settings.RefreshReadinessAsync();
            SetStatus($"{title}：{message}", Wpf.Ui.Controls.InfoBarSeverity.Error);
            await Services.DialogServiceLocator.Current.ShowInfoAsync(title, message);
        });
        ReloadTasks();
        UpdateRemainingEstimate();
    }

    [RelayCommand]
    private async Task RefreshCatalog()
    {
        _catalogFilterTimer.Stop();
        _catalogFilterCancellation?.Cancel();
        var gameRoot = _settings.GameRootPath?.Trim() ?? string.Empty;
        SetStatus("正在后台扫描并解析回放记录…", Wpf.Ui.Controls.InfoBarSeverity.Informational);

        try
        {
            // File enumeration, MTV parsing, grouping and tree construction are all
            // CPU/disk-heavy for large catalogs; none of them belongs on the UI thread.
            var refresh = await Task.Run(() =>
            {
                var result = _catalog.Scan(gameRoot);
                var usable = result.Records.Where(x => x.IsCompatible).ToList();
                var tree = BuildCatalogTree(usable);
                return (Result: result, Usable: usable, Tree: tree);
            });

            _catalogFilterCancellation?.Cancel();
            Catalog = new ObservableCollection<ReplayTreeNode>(refresh.Tree);
            OnPropertyChanged(nameof(Catalog));

            var incompatible = refresh.Result.Records.Count - refresh.Usable.Count;
            CatalogCountText = $"可执行 {refresh.Usable.Count} · 不支持 {incompatible}";
            _ = ApplyCatalogFilterAsync();
            UpdateSelectionCount();
            SetStatus($"已解析 {refresh.Result.Records.Count} 条回放；可执行 {refresh.Usable.Count} 条；格式不支持 {incompatible} 条（已隐藏）；无法解析 {refresh.Result.Issues.Count} 条。",
                Wpf.Ui.Controls.InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            SetStatus($"刷新回放记录失败：{ex.Message}", Wpf.Ui.Controls.InfoBarSeverity.Error);
        }
    }

    private static List<ReplayTreeNode> BuildCatalogTree(IReadOnlyList<ReplayRecord> usable)
    {
        var tree = new List<ReplayTreeNode>();
        foreach (var mapGroup in usable.GroupBy(x => x.MapName, StringComparer.OrdinalIgnoreCase))
        {
            // 地图与玩家默认展开，让「有下级」和记录行勾选框一刷新就可见；
            // 赛道 · 阶段层保持折叠，避免一次铺开全部记录行。
            var map = new ReplayTreeNode(mapGroup.Key, level: ReplayNodeLevel.Map) { IsExpanded = true };
            foreach (var playerGroup in mapGroup.GroupBy(x => x.PlayerName, StringComparer.CurrentCultureIgnoreCase))
            {
                var player = new ReplayTreeNode(playerGroup.Key, level: ReplayNodeLevel.Player) { IsExpanded = true };
                foreach (var trackGroup in playerGroup.GroupBy(x => x.TrackNumber).OrderBy(x => x.Key))
                {
                    var staged = trackGroup.Any(x => x.StageNumber > 1);
                    foreach (var stageGroup in trackGroup.GroupBy(x => staged ? x.StageNumber : 0).OrderBy(x => x.Key))
                    {
                        var label = staged ? $"{(trackGroup.Key == 1 ? "主赛道" : $"Bonus {trackGroup.Key - 1}")} · 阶段 {stageGroup.Key}" : (trackGroup.Key == 1 ? "完整地图" : $"Bonus {trackGroup.Key - 1}");
                        var stage = new ReplayTreeNode(label, level: ReplayNodeLevel.Track);
                        foreach (var record in stageGroup.OrderBy(x => x.RunTimeSeconds).ThenByDescending(x => x.RecordedAt))
                            stage.Children.Add(new ReplayTreeNode($"{FormatDuration(record.RunTimeSeconds)} · {record.RecordedAt.LocalDateTime:MM-dd HH:mm}", record, stage, ReplayNodeLevel.Record));
                        player.Children.Add(stage);
                    }
                }
                map.Children.Add(player);
            }
            tree.Add(map);
        }
        return tree;
    }

    private void UpdateSelectionCount()
    {
        var selected = Catalog.SelectMany(Flatten)
            .Where(x => x.Record is not null && x.IsSelected)
            .ToList();
        SelectedReplays.Clear();
        foreach (var node in selected)
            SelectedReplays.Add(node);
        SelectionCountText = selected.Count == 0 ? "尚未勾选" : $"已选 {selected.Count} 条";
    }

    /// <summary>
    /// 写入状态文案并同步语义等级。
    /// 任务页此前只有 StatusText、没有任何可视出口，失败信息会静默丢失
    /// （「点创建任务没有反应」的成因）。所有状态写入统一走这里。
    /// severity 为 null 时按文案分级；异常等不可预测文本由调用方显式指定。
    /// </summary>
    private void SetStatus(string text, Wpf.Ui.Controls.InfoBarSeverity? severity = null)
    {
        StatusSeverity = severity ?? ClassifyStatus(text);
        StatusText = text;
    }

    /// <summary>由真实状态文案投影 InfoBar 的 Severity，不伪造状态。</summary>
    private static Wpf.Ui.Controls.InfoBarSeverity ClassifyStatus(string status)
    {
        if (status.Contains("失败", StringComparison.Ordinal)
            || status.Contains("错误", StringComparison.Ordinal)
            || status.Contains("无法", StringComparison.Ordinal)
            || status.Contains("不存在", StringComparison.Ordinal)
            || status.Contains("未配置", StringComparison.Ordinal))
            return Wpf.Ui.Controls.InfoBarSeverity.Error;

        if (status.Contains("请先", StringComparison.Ordinal)
            || status.Contains("请至少", StringComparison.Ordinal)
            || status.Contains("已取消", StringComparison.Ordinal)
            || status.Contains("只有", StringComparison.Ordinal)
            || status.Contains("需要先", StringComparison.Ordinal))
            return Wpf.Ui.Controls.InfoBarSeverity.Warning;

        if (status.Contains("已创建", StringComparison.Ordinal)
            || status.Contains("已删除", StringComparison.Ordinal)
            || status.Contains("已刷新", StringComparison.Ordinal)
            || status.Contains("已完成", StringComparison.Ordinal))
            return Wpf.Ui.Controls.InfoBarSeverity.Success;

        return Wpf.Ui.Controls.InfoBarSeverity.Informational;
    }

    [RelayCommand]
    private async Task CreateTasks()
    {
        try
        {
            var readiness = await _settings.RefreshReadinessAsync();
            if (!readiness.IsReady)
            {
                SetStatus(readiness.SummaryText, Wpf.Ui.Controls.InfoBarSeverity.Error);
                await Services.DialogServiceLocator.Current.ShowInfoAsync("创建任务失败：配置验证未通过", readiness.DialogMessage);
                return;
            }
            var settings = _settings.Snapshot();
            ValidateTaskSettings(settings);
            var selected = Catalog.SelectMany(Flatten).Where(x => x.Record is not null && x.IsSelected).Select(x => x.Record!).ToList();
            if (selected.Count == 0) throw new InvalidOperationException("请至少勾选一条回放记录。");
            var incompatible = selected.FirstOrDefault(x => !x.IsCompatible);
            if (incompatible is not null)
                throw new InvalidOperationException($"回放与当前游戏不兼容：{Path.GetFileName(incompatible.FilePath)}（{incompatible.CompatibilityIssue}）。");
            var count = 0;
            var usedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in selected.GroupBy(x => new { x.MapName, x.PlayerName, x.TrackNumber }))
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var trackSuffix = group.Key.TrackNumber <= 1 ? string.Empty : $"_b{group.Key.TrackNumber - 1}";
                var baseName = Safe($"{group.Key.MapName}_{group.Key.PlayerName}{trackSuffix}_{stamp}");
                var output = ResolveUniqueOutputPath(settings.VideoOutputDirectory, baseName, usedOutputs);
                var nodes = group.OrderBy(x => x.StageNumber).Select((x, i) => new NewRenderNode(x.FilePath, x.StageNumber, i, x.RunTimeSeconds, x.TickCount)).ToList();
                // 冻结配置：这里是全局设置写入任务的唯一时机。此后执行 / 暂停 / 恢复 /
                // 中断重启都只从 render_tasks.settings_json 反序列化，绝不重新读取全局设置
                // （RenderTaskRunner 甚至不持有 SettingsViewModel/UserSettings 依赖）。
                // 任务的画面与编码配置创建后保持冻结，不允许用全局设置整体覆盖。
                // 唯一例外是前台 TGA 生成速率上限：它只影响现实生成速度，可在安全状态下
                // 通过专用事务窄更新，不改变已完成片段或其余快照字段。
                var snapshot = new RenderSettingsSnapshot(
                    settings.SupersamplingMultiplier,
                    settings.Exposure,
                    settings.RamDiskWatchDirectory,
                    settings.VideoOutputDirectory,
                    settings.GameRootPath!,
                    settings.HideHudInCfg,
                    ProjectConstants.FinalOutputFramerate,
                    settings.IntermediateTargetBitrate,
                    MotionBlurWeightMode.SvrExposure,
                    DiskSafetyFreePercent: settings.DiskSafetyFreePercent,
                    ForegroundCaptureFpsLimit: settings.ForegroundCaptureFpsLimit);
                _repository.CreateTask(new NewRenderTask(group.Key.MapName, group.Key.PlayerName, group.Key.TrackNumber, output, snapshot, nodes));
                count++;
            }
            ReloadTasks();
            SetStatus($"已创建 {count} 个任务并追加到队列。", Wpf.Ui.Controls.InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            // 失败原因必须可见：过去只写 StatusText，而任务页没有它的出口，
            // 表现就是「点创建任务没有任何反应」。
            SetStatus(ex.Message, Wpf.Ui.Controls.InfoBarSeverity.Error);
            await Services.DialogServiceLocator.Current.ShowInfoAsync("创建任务失败", ex.Message);
        }
    }

    [RelayCommand] private void ReloadTasks()
    {
        var selectedId = SelectedTask?.Record.Id;
        Queue.Clear();
        var tasks = _repository.GetTasks();
        // One batched query for all node rows: the per-second projection reload
        // used to open one connection + query per task (N+1) on the UI thread.
        var nodesByTask = _repository.GetNodesForTasks(tasks.Select(x => x.Id));
        var newHistory = new List<TaskListItem>();
        foreach (var task in tasks)
        {
            var item = new TaskListItem(task, nodesByTask[task.Id].ToList());
            if (task.Status is RenderTaskStatus.Completed or RenderTaskStatus.Canceled or RenderTaskStatus.ClipsReadyNeedsManualMerge) newHistory.Add(item); else Queue.Add(item);
        }
        newHistory = newHistory
            .OrderByDescending(x => x.Record.FinishedAt ?? x.Record.StartedAt ?? x.Record.CreatedAt)
            .ThenByDescending(x => x.Record.CreatedAt)
            .ToList();

        // 执行结果列表只在内容真正变化时重建，避免队列运行期间每秒刷新
        // 导致已展开的抽屉被收起、日志滚动位置丢失。
        var historyChanged = newHistory.Count != History.Count
            || newHistory.Zip(History).Any(p => p.First.Record.Id != p.Second.Record.Id
                || p.First.Record.Status != p.Second.Record.Status
                || p.First.Record.ElapsedSeconds != p.Second.Record.ElapsedSeconds);
        if (historyChanged)
        {
            History.Clear();
            foreach (var item in newHistory)
            {
                if (TryBuildVideoSpec(item.Record, out var primary, out var secondary))
                {
                    item.FrozenPrimary = primary;
                    item.FrozenSecondary = secondary;
                }
                else
                {
                    item.FrozenPrimary = "（快照不可解析）";
                }
                var expanded = _expandedHistory.Contains(item.Record.Id);
                item.RestoreExpanded(expanded);
                if (expanded)
                    LoadHistoryLogs(item);
                item.ExpandedChanged = OnHistoryExpandedChanged;
                History.Add(item);
            }
        }
        QueueCount = Queue.Count;
        IsQueueEmpty = Queue.Count == 0;
        IsHistoryEmpty = History.Count == 0;
        if (selectedId is not null)
            SelectedTask = Queue.FirstOrDefault(x => x.Record.Id == selectedId);
        UpdateCurrentVideoSpec();
    }

    private void UpdateCurrentVideoSpec()
    {
        var task = Queue.FirstOrDefault(x => x.Record.Status is RenderTaskStatus.Starting
            or RenderTaskStatus.Running
            or RenderTaskStatus.Merging)
            ?? Queue.FirstOrDefault(x => x.Record.Status == RenderTaskStatus.Paused)
            ?? Queue.FirstOrDefault(x => x.Record.Status == RenderTaskStatus.FailedNeedsAttention)
            ?? Queue.FirstOrDefault(x => x.Record.Status == RenderTaskStatus.Pending);

        if (task is null)
        {
            CurrentVideoSpecText = "暂无待执行任务";
            CurrentVideoSpecSubText = "创建任务后显示冻结的视频规格";
            return;
        }

        if (!TryBuildVideoSpec(task.Record, out var primary, out var secondary))
        {
            CurrentVideoSpecText = "视频规格快照无法解析";
            CurrentVideoSpecSubText = task.Record.OutputPath;
            return;
        }

        CurrentVideoSpecText = primary;
        CurrentVideoSpecSubText = secondary;
    }

    [RelayCommand]
    private async Task StartQueue()
    {
        if (_runner.IsRunning)
            return;

        // 开始前强制验证：1) 当前全局设置与内存盘/链接状态；2) 待执行队列中各任务冻结快照的内存盘与链接边界。
        var globalReport = await _settings.RefreshReadinessAsync();
        if (!globalReport.IsReady)
        {
            SetStatus($"无法开始：{globalReport.SummaryText}", Wpf.Ui.Controls.InfoBarSeverity.Error);
            await Services.DialogServiceLocator.Current.ShowInfoAsync(
                "无法开始：配置验证未通过",
                globalReport.DialogMessage);
            return;
        }

        var taskValidationFailure = await Task.Run(ValidateRunnableTasksBeforeStart);
        if (taskValidationFailure is not null)
        {
            SetStatus($"无法开始：{taskValidationFailure.SummaryText}", Wpf.Ui.Controls.InfoBarSeverity.Error);
            await Services.DialogServiceLocator.Current.ShowInfoAsync(
                "无法开始：任务安全验证未通过",
                taskValidationFailure.DialogMessage);
            return;
        }

        _lastEtaConsumptionRate = 0;
        CanEditSelectedTaskForegroundCaptureFpsLimit = false;
        await _runner.StartAsync();
        SetStatus(_runner.Status);
    }

    private RecordingReadinessValidator.ReadinessReport? ValidateRunnableTasksBeforeStart()
    {
        var runnable = _repository.GetTasks(false)
            .Where(x => x.Status is RenderTaskStatus.Pending or RenderTaskStatus.Paused or RenderTaskStatus.FailedNeedsAttention)
            .OrderBy(x => x.QueuePosition)
            .ToList();

        foreach (var task in runnable)
        {
            var label = $"{task.MapName} · {task.PlayerName}";
            RenderSettingsSnapshot snapshot;
            try
            {
                snapshot = SettingsMigration.NormalizeSnapshot(
                    System.Text.Json.JsonSerializer.Deserialize<RenderSettingsSnapshot>(task.SettingsJson)
                    ?? throw new InvalidDataException("任务设置快照无效。"));
            }
            catch (Exception ex)
            {
                var issue = new RecordingReadinessValidator.ReadinessIssue(
                    RecordingReadinessValidator.IssueCategory.WatchDirectory,
                    $"任务「{label}」快照",
                    "任务配置快照无法解析",
                    ex.Message,
                    IsUnset: false);
                return new RecordingReadinessValidator.ReadinessReport(
                    IsReady: false,
                    BadgeText: "配置未通过",
                    SummaryText: issue.Summary,
                    ToolTipText: issue.Detail,
                    DialogMessage: $"任务「{label}」的配置快照无法解析：{ex.Message}",
                    Issues: [issue],
                    VerifiedRamDiskDescription: null);
            }

            var report = RecordingReadinessValidator.ValidateTaskSnapshot(snapshot, label);
            if (!report.IsReady)
                return report;
        }

        return null;
    }

    [RelayCommand] private void PauseAfterNode() => _runner.PauseAfterCurrentNode();
    [RelayCommand] private void StopNow() => _runner.StopImmediately();

    partial void OnSelectedTaskForegroundCaptureFpsLimitChanged(int value)
    {
        var normalized = SettingsMigration.NormalizeForegroundCaptureFpsLimit(value);
        if (normalized != value)
            SelectedTaskForegroundCaptureFpsLimit = normalized;
    }

    [RelayCommand]
    private void ApplySelectedTaskForegroundCaptureFpsLimit()
    {
        if (SelectedTask is null)
        {
            SetStatus("请先选择要修改的任务。", Wpf.Ui.Controls.InfoBarSeverity.Warning);
            return;
        }
        if (_runner.IsRunning || !CanEditSelectedTaskForegroundCaptureFpsLimit)
        {
            SetStatus("任务正在执行、收尾或已经结束，无法修改前台生成速率上限。",
                Wpf.Ui.Controls.InfoBarSeverity.Warning);
            return;
        }

        try
        {
            var taskId = SelectedTask.Record.Id;
            var normalized = SettingsMigration.NormalizeForegroundCaptureFpsLimit(SelectedTaskForegroundCaptureFpsLimit);
            _repository.UpdateTaskForegroundCaptureFpsLimit(taskId, normalized);
            ReloadTasks();
            SetStatus(normalized == 0
                    ? "任务前台生成上限已改为不覆盖。点击“开始 / 继续”后，将保留已完成节点并从失败或待执行节点继续。"
                    : $"任务前台生成上限已改为 {normalized} fps。点击“开始 / 继续”后，将保留已完成节点并从失败或待执行节点继续。",
                Wpf.Ui.Controls.InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            SetStatus($"修改任务运行参数失败：{ex.Message}", Wpf.Ui.Controls.InfoBarSeverity.Error);
        }
    }

    [RelayCommand] private void MoveUp() => Move(-1);
    [RelayCommand] private void MoveDown() => Move(1);
    private void Move(int delta)
    {
        if (SelectedTask?.Record.Status != RenderTaskStatus.Pending) return;
        var pending = Queue.Where(x => x.Record.Status == RenderTaskStatus.Pending).ToList();
        var pendingIndex = pending.IndexOf(SelectedTask);
        if (pendingIndex < 0) return;
        _repository.MovePendingTask(SelectedTask.Record.Id, pendingIndex + delta);
        ReloadTasks();
    }

    private void OnHistoryExpandedChanged(TaskListItem item, bool expanded)
    {
        if (expanded)
        {
            _expandedHistory.Add(item.Record.Id);
            LoadHistoryLogs(item);
        }
        else
        {
            _expandedHistory.Remove(item.Record.Id);
        }
    }

    private void LoadHistoryLogs(TaskListItem item)
    {
        item.Logs.Clear();
        foreach (var log in _repository.GetLogs(item.Record.Id, 40).TakeLast(40))
            item.Logs.Add(new TaskLogItem($"{log.Timestamp.LocalDateTime:HH:mm:ss}  [{log.Level}] {log.Message}"));
    }

    [RelayCommand]
    private void ToggleHistoryExpanded(TaskListItem? item)
    {
        if (item is not null)
            item.IsExpanded = !item.IsExpanded;
    }

    [RelayCommand]
    private void DeleteHistoryTask(TaskListItem? item)
    {
        if (item is null) return;
        _repository.DeleteTaskRecord(item.Record.Id);
        _expandedHistory.Remove(item.Record.Id);
        ReloadTasks();
        SetStatus($"已删除执行结果：{item.Title}");
    }

    [RelayCommand]
    private void OpenHistoryOutput(TaskListItem? item)
    {
        if (item is null) return;
        var output = item.Record.OutputPath;
        if (File.Exists(output))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
                ArgumentList = { "/select,", Path.GetFullPath(output) },
            });
        else
            SetStatus($"输出文件不存在：{output}", Wpf.Ui.Controls.InfoBarSeverity.Warning);
    }

    [RelayCommand] private void DeleteTask()
    {
        if (SelectedTask is null) { SetStatus("请先在左侧列表选中要删除的任务。"); return; }
        var title = SelectedTask.Title;
        var status = SelectedTask.Record.Status;
        if (status is RenderTaskStatus.Running or RenderTaskStatus.Starting or RenderTaskStatus.Merging)
        {
            SetStatus("任务正在执行中，无法删除。请先「当前节点后暂停」或「立即停止」。",
                Wpf.Ui.Controls.InfoBarSeverity.Warning);
            return;
        }
        _repository.DeleteTaskRecord(SelectedTask.Record.Id);
        ReloadTasks();
        SetStatus($"已删除任务：{title}");
    }


    partial void OnSelectedTaskChanged(TaskListItem? value)
    {
        // 执行队列只负责待执行任务；这里仅同步所选任务的前台 TGA 生成速率上限编辑状态。
        if (value is null)
        {
            CanEditSelectedTaskForegroundCaptureFpsLimit = false;
            return;
        }

        try
        {
            var snapshot = SettingsMigration.NormalizeSnapshot(
                System.Text.Json.JsonSerializer.Deserialize<RenderSettingsSnapshot>(value.Record.SettingsJson)
                ?? throw new InvalidDataException("任务设置快照无法解析。"));
            SelectedTaskForegroundCaptureFpsLimit = snapshot.ForegroundCaptureFpsLimit;
        }
        catch
        {
            SelectedTaskForegroundCaptureFpsLimit = ProjectConstants.DefaultForegroundCaptureFpsLimit;
        }
        CanEditSelectedTaskForegroundCaptureFpsLimit = !_runner.IsRunning &&
            value.Record.Status is RenderTaskStatus.Pending or RenderTaskStatus.Paused or RenderTaskStatus.FailedNeedsAttention;
    }

    private static bool TryBuildVideoSpec(
        RenderTaskRecord task,
        out string primary,
        out string secondary)
    {
        primary = string.Empty;
        secondary = string.Empty;
        try
        {
            var raw = System.Text.Json.JsonSerializer.Deserialize<RenderSettingsSnapshot>(task.SettingsJson);
            if (raw is null)
                return false;

            var snapshot = SettingsMigration.NormalizeSnapshot(raw);
            var blur = snapshot.MotionBlurMode switch
            {
                MotionBlurWeightMode.SvrExposure => $"SVR 曝光 {snapshot.Exposure:0.##}",
                MotionBlurWeightMode.ShutterAngle => $"Shutter {snapshot.ShutterAngle:0}°",
                _ => $"Legacy Exposure {snapshot.Exposure:0.##}",
            };
            var legacyShortBitrate = raw.TargetBitrate is > 0 and <= 120;
            var bitrate = legacyShortBitrate && task.Status is RenderTaskStatus.Completed or RenderTaskStatus.ClipsReadyNeedsManualMerge
                ? $"旧值 {raw.TargetBitrate} bps（本文件按编码器最低码率生成）"
                : snapshot.TargetBitrate > 0
                    ? $"{snapshot.TargetBitrate / 1_000_000.0:0.#} Mbps{(legacyShortBitrate ? "（旧值已迁移）" : string.Empty)}"
                    : "自动";

            primary = $"MP4 / H.264 · 分辨率跟随源 TGA · {snapshot.OutputFramerate} fps · 目标码率 {bitrate}";
            var hud = snapshot.HideHud ? "HUD/回放栏隐藏" : "HUD/回放栏显示";
            var foregroundLimit = snapshot.ForegroundCaptureFpsLimit > 0
                ? $"前台生成上限 {snapshot.ForegroundCaptureFpsLimit} fps"
                : "前台生成上限不覆盖";
            secondary = $"超采样 {snapshot.SupersamplingMultiplier}x · {blur} · {hud} · {foregroundLimit} · {VideoProcessingSummary.Build(snapshot.VideoProcessing)} · 输出：{task.OutputPath}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    [RelayCommand]
    private void OpenOutput()
    {
        if (SelectedTask is null) return;
        var output = SelectedTask.Record.OutputPath;
        try
        {
            if (File.Exists(output))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true,
                    ArgumentList = { "/select,", Path.GetFullPath(output) },
                });
                return;
            }

            var folder = Path.GetDirectoryName(output);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true,
                    ArgumentList = { Path.GetFullPath(folder) },
                });
            }
            else
            {
                SetStatus($"输出文件或目录不存在：{output}", Wpf.Ui.Controls.InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"打开输出位置失败：{ex.Message}", Wpf.Ui.Controls.InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task OpenNodeClipAsync(TaskNodeItem? item)
    {
        if (item?.CompletedClipPath is not { } path)
            return;

        if (!File.Exists(path))
        {
            await Services.DialogServiceLocator.Current.ShowInfoAsync("片段文件不可用", $"找不到已完成的片段：\n{path}");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
                ArgumentList = { "/select,", Path.GetFullPath(path) },
            });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            await Services.DialogServiceLocator.Current.ShowInfoAsync("无法打开资源管理器", ex.Message);
        }
    }

    [RelayCommand]
    private async Task DeleteOutput()
    {
        if (SelectedTask is null || !File.Exists(SelectedTask.Record.OutputPath)) return;
        var confirmed = await Services.DialogServiceLocator.Current.ConfirmAsync(
            "删除输出",
            "确定删除该任务的最终输出文件？回放源文件和阶段片段不会删除。",
            primaryButtonText: "删除",
            closeButtonText: "取消",
            danger: true);
        if (!confirmed) return;
        try
        {
            File.Delete(SelectedTask.Record.OutputPath);
            SetStatus("最终输出文件已删除。");
        }
        catch (Exception ex)
        {
            SetStatus($"删除最终输出文件失败：{ex.Message}", Wpf.Ui.Controls.InfoBarSeverity.Error);
            await Services.DialogServiceLocator.Current.ShowInfoAsync("删除输出失败", ex.Message);
        }
    }

    public bool IsRunnerRunning => _runner.IsRunning;

    public async Task ShutdownAsync()
    {
        _runnerUiTimer.Stop();
        _catalogFilterTimer.Stop();
        _catalogFilterCancellation?.Cancel();
        if (_runner.IsRunning)
        {
            SetStatus("正在安全停止录制并恢复游戏环境…", Wpf.Ui.Controls.InfoBarSeverity.Warning);
            await _runner.DisposeAsync();
        }
    }

    private static string ResolveUniqueOutputPath(string directory, string baseName, HashSet<string> usedOutputs)
    {
        for (var suffix = 1; ; suffix++)
        {
            var fileName = suffix == 1 ? $"{baseName}.mp4" : $"{baseName}_{suffix}.mp4";
            var candidate = Path.Combine(directory, fileName);
            if (!usedOutputs.Contains(candidate) && !File.Exists(candidate))
            {
                usedOutputs.Add(candidate);
                return candidate;
            }
        }
    }

    private static IEnumerable<ReplayTreeNode> Flatten(ReplayTreeNode root) { yield return root; foreach (var child in root.Children.SelectMany(Flatten)) yield return child; }
    private static string FormatDuration(double seconds) => TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss\.fff" : @"m\:ss\.fff");
    private static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    private static void ValidateTaskSettings(UserSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.GameRootPath) || !Directory.Exists(s.GameRootPath)) throw new InvalidOperationException("游戏根目录不存在。");
        if (string.IsNullOrWhiteSpace(s.RamDiskWatchDirectory) || !Directory.Exists(s.RamDiskWatchDirectory)) throw new InvalidOperationException("TGA 监视目录未配置或不存在。");
        if (string.IsNullOrWhiteSpace(s.VideoOutputDirectory)) throw new InvalidOperationException("请配置成片输出目录。");
        Directory.CreateDirectory(s.VideoOutputDirectory);
    }

    private void UpdateRunnerProjection()
    {
        SetStatus(_runner.Status);
        RuntimeText = FormatRuntime(_runner.RuntimeSnapshot);
        UpdateTelemetry(_runner.RuntimeSnapshot);
        // 运行中也要刷新节点投影；录制管线的高频遥测仍只更新指标，
        // 数据库列表固定每秒读取一次，避免 UI 4 Hz 查询影响捕获线程。
        // 停止的那一拍与 %4 命中可能重叠，合并成一次刷新。
        var dueRefresh = ++_runnerUiTicks % 4 == 0;
        if (dueRefresh || !_runner.IsRunning)
        {
            ReloadTasks();
            UpdateRemainingEstimate();
        }
        if (!_runner.IsRunning)
        {
            _runnerUiTimer.Stop();
        }
    }

    private void UpdateRemainingEstimate()
    {
        if (!_runner.IsRunning)
        {
            RemainingTimeText = "—";
            RemainingTimeSubText = Queue.Any(task => task.Record.Status == RenderTaskStatus.Paused)
                ? "队列已暂停"
                : Queue.Count == 0 ? "暂无待执行任务" : "开始队列后估算";
            return;
        }

        var snapshot = _runner.RuntimeSnapshot;
        var sampledRate = snapshot.Performance.ConsumedFramesPerSecond;
        if (double.IsFinite(sampledRate) && sampledRate >= 1)
            _lastEtaConsumptionRate = sampledRate;

        if (_lastEtaConsumptionRate < 1)
        {
            RemainingTimeText = "采样中";
            RemainingTimeSubText = "等待稳定的实时消费速度";
            return;
        }

        long remainingInputFrames = 0;
        var remainingNodeCount = 0;
        foreach (var task in Queue)
        {
            if (!task.IsSupersamplingKnown)
                continue;
            var supersampling = task.Supersampling;
            foreach (var node in task.NodeRecords)
            {
                if (node.Status is RenderNodeStatus.Completed or RenderNodeStatus.Skipped)
                    continue;

                long nodeFrames = CaptureEnvelopeRecorder.ComputeEnvelopeFrameCount(
                    node.ExpectedDurationSeconds,
                    supersampling);
                if (string.Equals(task.Record.Id, snapshot.TaskId, StringComparison.Ordinal)
                    && string.Equals(node.Id, snapshot.NodeId, StringComparison.Ordinal))
                {
                    nodeFrames = Math.Max(0, nodeFrames - snapshot.Performance.ConsumedFrames);
                }

                remainingInputFrames += nodeFrames;
                remainingNodeCount++;
            }
        }

        if (remainingNodeCount == 0)
        {
            RemainingTimeText = "收尾中";
            RemainingTimeSubText = "正在完成编码、校验或合并";
            return;
        }

        var remainingSeconds = remainingInputFrames / _lastEtaConsumptionRate;
        RemainingTimeText = $"约 {FormatRemainingTime(remainingSeconds)}";
        RemainingTimeSubText =
            $"剩余 {remainingNodeCount} 节点 / {remainingInputFrames:N0} 帧 · 实时消费 {_lastEtaConsumptionRate:0.0} fps";
    }

    private static string FormatRemainingTime(double seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling(seconds)));
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours} 小时 {duration.Minutes:D2} 分";
        if (duration.TotalMinutes >= 1)
            return $"{(int)duration.TotalMinutes} 分 {duration.Seconds:D2} 秒";
        return "少于 1 分钟";
    }

    private void UpdateTelemetry(CaptureRuntimeSnapshot snapshot)
    {
        if (snapshot.SampledAt == DateTimeOffset.MinValue)
        {
            BacklogValueText = "—";
            BacklogSubText = "等待采样";
            ConsumptionRatioText = "—";
            ConsumptionSubText = "等待采样";
            ConsumptionRatioSeverity = TaskPresentationState.Idle;
            DiskFreeText = "—";
            DiskSubText = "等待采样";
            EncoderRateText = "—";
            EncoderRateSubText = "等待采样";
            return;
        }

        var p = snapshot.Performance;
        BacklogValueText = $"{p.Backlog.PendingFrames} 帧";
        BacklogSubText = $"{p.Backlog.PendingBytes / 1024d / 1024d:0.0} MiB · 趋势 {p.BacklogTrend}";
        ConsumptionRatioText = $"{p.ConsumptionRatio:0.00}";
        ConsumptionSubText = $"生产 {p.ProducedFramesPerSecond:0.0} / 消费 {p.ConsumedFramesPerSecond:0.0} fps";
        ConsumptionRatioSeverity = p.ConsumptionRatio switch
        {
            >= 0.95 => TaskPresentationState.Consuming,
            >= 0.9 => TaskPresentationState.Paused,
            _ => TaskPresentationState.Danger,
        };

        // 编码速率来自原生 frames_output 计数，不是推导值。
        EncoderRateText = $"{p.OutputFramesPerSecond:0.0} fps";
        EncoderRateSubText = $"{p.QualityBackend} 画质 · {p.EncoderBackend} 编码";

        if (snapshot.DiskHealth is { } disk)
        {
            DiskFreeText = $"{disk.FreePercent:0}%";
            DiskSubText = $"安全线 {disk.SafetyPercent}% · 预警线 {disk.WarningPercent}% · {disk.State}";
        }
        else
        {
            DiskFreeText = "—";
            DiskSubText = "等待采样";
        }

        // Pure in-memory arithmetic over the once-per-second queue snapshot.
        // Updating at the existing UI ceiling (4 Hz) makes ETA responsive
        // without adding database, disk, native or capture-thread work.
        UpdateRemainingEstimate();
    }

    private static string FormatRuntime(CaptureRuntimeSnapshot snapshot)
    {
        if (snapshot.SampledAt == DateTimeOffset.MinValue)
            return "当前没有正在录制的节点。";
        var p = snapshot.Performance;
        var disk = snapshot.DiskHealth;
        var diskText = disk is null
            ? "监视盘：等待采样"
            : $"监视盘 {disk.DriveRoot}：{disk.FreePercent:0.0}% / {disk.FreeBytes / 1024d / 1024d / 1024d:0.0} GiB（安全线 {disk.SafetyPercent}% · 预警线 {disk.WarningPercent}% · {disk.State}）";
        return $"{diskText}\n积压 {p.Backlog.PendingFrames} 帧 / {p.Backlog.PendingBytes / 1024d / 1024d:0.0} MiB · 趋势 {p.BacklogTrend}\n画质后端 {p.QualityBackend} · 编码后端 {p.EncoderBackend}";
    }
}

/// <summary>任务在 UI 上的语义呈现态：驱动卡片底色、描边、进度条与状态文字颜色。</summary>
public enum TaskPresentationState
{
    Idle,
    Running,
    Paused,
    Success,
    Danger,
    Consuming,
}

/// <summary>回放树层级。</summary>
public enum ReplayNodeLevel
{
    Map,
    Player,
    Track,
    Record,
}

/// <summary>队列和任务详情中的节点行。</summary>
public sealed record TaskNodeItem(RenderNodeRecord Node, TaskPresentationState State, string Value)
{
    public string Label => $"节点 {Node.Sequence + 1} · 阶段 {Node.StageNumber}";
    public string? CompletedClipPath => Node.Status == RenderNodeStatus.Completed ? Node.ClipPath : null;
    public bool HasCompletedClip => !string.IsNullOrWhiteSpace(CompletedClipPath);

    /// <summary>节点徽标语义等级，直接绑定 ui:InfoBadge 的 Severity。</summary>
    public Wpf.Ui.Controls.InfoBadgeSeverity Severity => State switch
    {
        TaskPresentationState.Running => Wpf.Ui.Controls.InfoBadgeSeverity.Attention,
        TaskPresentationState.Paused => Wpf.Ui.Controls.InfoBadgeSeverity.Caution,
        TaskPresentationState.Success => Wpf.Ui.Controls.InfoBadgeSeverity.Success,
        TaskPresentationState.Danger => Wpf.Ui.Controls.InfoBadgeSeverity.Critical,
        _ => Wpf.Ui.Controls.InfoBadgeSeverity.Informational,
    };

    public double ProgressRatio => State == TaskPresentationState.Success ? 1 : 0;
    public bool IsRunning => State == TaskPresentationState.Running;
}

/// <summary>任务详情「最近日志」一行。</summary>
public sealed record TaskLogItem(string Text);

public partial class ReplayTreeNode : ObservableObject
{
    public string Label { get; }
    public ReplayRecord? Record { get; }
    public ReplayTreeNode? SelectionGroup { get; }
    public ObservableCollection<ReplayTreeNode> Children { get; } = [];
    [ObservableProperty] private bool isSelected;
    /// <summary>展开态。TreeViewItem 经 Header 双向绑定到这里。</summary>
    [ObservableProperty] private bool isExpanded;
    public bool IsRecord => Record is not null;
    /// <summary>左侧「已选列表」主标题：地图 · 玩家。</summary>
    public string SelectedTitle => Record is null ? Label : $"{Record.MapName} · {Record.PlayerName}";
    /// <summary>左侧「已选列表」副标题：赛道/阶段 · 用时 · 录制时间。</summary>
    public string SelectedSubtitle => SelectionGroup is null ? Label : $"{SelectionGroup.Label} · {Label}";
    public bool IsSelectable => Record?.IsCompatible == true;
    public string? DisabledReason => Record?.CompatibilityIssue;
    public ReplayNodeLevel Level => _level ?? (Record is not null
        ? ReplayNodeLevel.Record
        : Children.Count > 0 ? ReplayNodeLevel.Map : ReplayNodeLevel.Track);

    public string Icon => Level switch
    {
        ReplayNodeLevel.Map => "Folder24",
        ReplayNodeLevel.Player => "Person24",
        ReplayNodeLevel.Track => "Map24",
        _ => "Document24",
    };

    public Visibility IconVisibility => Record is not null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CheckVisibility => Record is not null ? Visibility.Visible : Visibility.Collapsed;

    public System.Windows.Media.Brush LabelForeground => Record is not null
        ? (IsSelected
            ? (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("AccentTextFillColorPrimaryBrush")
            : (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("TextFillColorSecondaryBrush"))
        : (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("TextFillColorPrimaryBrush");

    public ReplayTreeNode(string label, ReplayRecord? record = null, ReplayTreeNode? selectionGroup = null, ReplayNodeLevel? level = null)
    {
        Label = label;
        Record = record;
        SelectionGroup = selectionGroup;
        _level = level;
    }

    private readonly ReplayNodeLevel? _level;

    /// <summary>
    /// 按查询串过滤出仅含匹配记录的子树；无匹配时返回 null。
    /// 命中的节点直接复用原实例（而不是拷贝），否则过滤状态下勾选/取消会写进
    /// 与 Catalog 脱钩的副本，「已选 N 条」和创建任务都取不到。
    /// </summary>
    public ReplayTreeNode? CloneFiltered(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Matches(query))
            return this;
        var kept = new List<ReplayTreeNode>();
        foreach (var child in Children)
        {
            var match = child.CloneFiltered(query, cancellationToken);
            if (match is not null)
                kept.Add(match);
        }
        if (kept.Count == 0)
            return null;
        // 过滤路径上的分组节点强制展开，命中的记录行不会藏在折叠里。
        var clone = new ReplayTreeNode(Label, Record, SelectionGroup, _level) { IsExpanded = true };
        foreach (var child in kept)
            clone.Children.Add(child);
        return clone;
    }

    private bool Matches(string query) => Label.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && !IsSelectable) { IsSelected = false; return; }
        OnPropertyChanged(nameof(LabelForeground));
        SelectionChanged?.Invoke();
        if (!value || SelectionGroup is null) return;
        foreach (var sibling in SelectionGroup.Children.Where(x => x != this && x.IsSelected)) sibling.IsSelected = false;
    }

    /// <summary>任何节点勾选状态变化时回调宿主 VM 刷新「已选 N 条」。</summary>
    public static event Action? SelectionChanged;
}

public sealed class TaskListItem : ObservableObject
{
    public TaskListItem(RenderTaskRecord record, IReadOnlyList<RenderNodeRecord> nodes)
    {
        Record = record;
        NodeRecords = nodes.OrderBy(x => x.Sequence).ToArray();
        Nodes = NodeRecords.Select(CreateNodeItem).ToArray();
        // The ETA loop reads supersampling for every queue task on every 4 Hz
        // tick; parse the frozen snapshot once per list rebuild instead.
        (IsSupersamplingKnown, Supersampling) = ReadSupersampling(record.SettingsJson);
    }

    // ---- 执行结果抽屉（默认收拢）----
    public ObservableCollection<TaskLogItem> Logs { get; } = [];
    public string FrozenPrimary { get; set; } = string.Empty;
    public string FrozenSecondary { get; set; } = string.Empty;
    public string OutputPath => Record.OutputPath;
    public Action<TaskListItem, bool>? ExpandedChanged { get; set; }
    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExpandIconName));
            OnPropertyChanged(nameof(ExpandToolTip));
            ExpandedChanged?.Invoke(this, value);
        }
    }
    public string ExpandIconName => _isExpanded ? "ChevronUp24" : "ChevronDown24";
    public string ExpandToolTip => _isExpanded ? "收起详情" : "展开详情";
    /// <summary>重建列表时恢复展开态，不触发回调。</summary>
    public void RestoreExpanded(bool value)
    {
        _isExpanded = value;
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(ExpandIconName));
        OnPropertyChanged(nameof(ExpandToolTip));
    }

    public RenderTaskRecord Record { get; }
    public IReadOnlyList<RenderNodeRecord> NodeRecords { get; }
    public IReadOnlyList<TaskNodeItem> Nodes { get; }
    public bool IsSupersamplingKnown { get; }
    public int Supersampling { get; }
    public int NodeCount => Nodes.Count;
    public string Title => $"{Record.MapName} · {Record.PlayerName}";
    public string Detail => $"{NodeCount} 个节点 · {Record.Status} · 耗时 {TimeSpan.FromSeconds(Record.ElapsedSeconds):hh\\:mm\\:ss}";
    public string ResultDetail
    {
        get
        {
            var completedAt = (Record.FinishedAt ?? Record.StartedAt ?? Record.CreatedAt).LocalDateTime;
            return $"{NodeCount} 个节点 · 耗时 {TimeSpan.FromSeconds(Record.ElapsedSeconds):hh\\:mm\\:ss} · {completedAt:yyyy-MM-dd HH:mm}";
        }
    }

    private static (bool Known, int Supersampling) ReadSupersampling(string settingsJson)
    {
        try
        {
            var settings = System.Text.Json.JsonSerializer.Deserialize<RenderSettingsSnapshot>(settingsJson);
            return settings is not null
                ? (true, Math.Clamp(settings.SupersamplingMultiplier, 1, 64))
                : (false, 1);
        }
        catch
        {
            return (false, 1);
        }
    }

    public TaskPresentationState State => Record.Status switch
    {
        RenderTaskStatus.Running or RenderTaskStatus.Starting or RenderTaskStatus.Merging => TaskPresentationState.Running,
        RenderTaskStatus.Paused => TaskPresentationState.Paused,
        RenderTaskStatus.Completed or RenderTaskStatus.ClipsReadyNeedsManualMerge => TaskPresentationState.Success,
        RenderTaskStatus.FailedNeedsAttention => TaskPresentationState.Danger,
        _ => TaskPresentationState.Idle,
    };

    public string StateLabel => Record.Status switch
    {
        RenderTaskStatus.Running => "录制中",
        RenderTaskStatus.Starting => "启动中",
        RenderTaskStatus.Merging => "合并中",
        RenderTaskStatus.Paused => "已暂停",
        RenderTaskStatus.Completed => "已完成",
        RenderTaskStatus.ClipsReadyNeedsManualMerge => "待手动合并",
        RenderTaskStatus.FailedNeedsAttention => "需要处理",
        RenderTaskStatus.Canceled => "已取消",
        _ => "执行队列",
    };

    public string StatusText => $"{StateLabel} · {Nodes.Count(x => x.State == TaskPresentationState.Success)}/{NodeCount}";

    /// <summary>队列/历史卡片的进度比（0–1）。运行态由耗时推进，其余按状态取值。</summary>
    public double ProgressRatio => NodeCount == 0 ? 0 : Nodes.Sum(x => x.ProgressRatio) / NodeCount;

    private static TaskNodeItem CreateNodeItem(RenderNodeRecord node)
    {
        var state = node.Status switch
        {
            RenderNodeStatus.Completed => TaskPresentationState.Success,
            RenderNodeStatus.Recording or RenderNodeStatus.Synthesizing => TaskPresentationState.Running,
            RenderNodeStatus.Failed => TaskPresentationState.Danger,
            _ => TaskPresentationState.Idle,
        };
        var value = node.Status switch
        {
            RenderNodeStatus.Completed => "已完成",
            RenderNodeStatus.Recording => "录制中",
            RenderNodeStatus.Synthesizing => "合成中",
            RenderNodeStatus.Failed => "失败",
            RenderNodeStatus.Skipped => "已跳过",
            _ => "等待中",
        };
        return new TaskNodeItem(node, state, value);
    }
}
