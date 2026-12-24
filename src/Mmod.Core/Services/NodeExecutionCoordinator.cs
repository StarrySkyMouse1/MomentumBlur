namespace Mmod.Core.Services;

using System.IO;
using Mmod.Core.Models;

/// <summary>Inputs for executing one node with the attempt state machine.</summary>
public sealed record NodeExecutionContext(
    RenderTaskRecord Task,
    RenderNodeRecord Node,
    RenderSettingsSnapshot Settings,
    ReplayRecord Replay,
    string WorkDirectory,
    string StableClipPath,
    IGameProcessController Game,
    RenderTaskRepository Repository,
    IMediaProbe MediaProbe,
    CaptureCleanupCoordinator CleanupCoordinator,
    RecordingTimeoutPolicy Timeouts,
    Action<string, string?> Log,
    Action<string>? Phase,
    Action<RenderNodeRecord>? OnNodeStatusChanged,
    Action<DiskHealthSnapshot?, PerformanceSnapshot>? Telemetry = null);

/// <summary>Node execution failed; another attempt requires explicit user action.</summary>
public sealed class NodeExecutionFailedException : Exception
{
    public NodeExecutionFailedException(RecordingFailureKind kind, Exception inner)
        : base($"节点执行失败（{kind}）：{inner.Message}", inner)
    {
        FailureKind = kind;
    }

    public RecordingFailureKind FailureKind { get; }
}

/// <summary>
/// Per-node attempt state machine: creates a unique CaptureSessionId + TGA
/// prefix per attempt, drives ChangeMap → pipeline → envelope → media probe →
/// atomic commit, classifies failures, runs the unified cleanup barrier, and
/// stops on failure without automatic retry. No irreversible boundary is crossed
/// without positive proof.
/// </summary>
public sealed class NodeExecutionCoordinator
{
    private ICapturePipeline? _activePipeline;
    private CaptureCleanupResult? _attemptCleanup;
    private string? _readyGameSessionId;
    private string? _readyMap;
    private string? _readyNodeId;
    private bool _forceMapReload;

    public async Task<string> ExecuteNodeAsync(NodeExecutionContext ctx, CancellationToken token)
    {
        _attemptCleanup = null;
        var taskId = ctx.Task.Id;
        var nodeId = ctx.Node.Id;
        var nodeDir = Path.Combine(ctx.WorkDirectory, $"node_{ctx.Node.Sequence + 1:D3}");
        Directory.CreateDirectory(nodeDir);

        // Validated partials prove media integrity, not replay completeness.
        // Keep them for recovery/manual inspection, but record the failed node
        // again instead of promoting a clip based on its total duration.

        // Each explicit Start/Continue executes exactly one attempt. Historical
        // attempt numbers remain an audit sequence, not an automatic retry budget.
        var attemptNumber = ctx.Repository.GetAttemptsForNode(taskId, nodeId).Count + 1;
        string? lastError = null;
        RecordingFailureKind? lastKind = null;

        var captureSession = CaptureSessionInfo.Create(taskId, ctx.Node.Sequence, attemptNumber);
        var attemptId = Guid.NewGuid().ToString("N");
        var tempClip = Path.Combine(nodeDir, $"attempt_{attemptNumber}_{captureSession.CaptureSessionId[..6]}.encoding.mp4");
        // M4: deterministic partial path inside the node work directory;
        // independent from the formal ClipPath and never overwrites it.
        var partialClip = Path.Combine(nodeDir, $"attempt_{attemptNumber}_{captureSession.CaptureSessionId[..6]}.partial.mp4");

        var processController = ctx.Game as MomentumProcessController;
        var attempt = new RenderAttemptRecord(
            Id: attemptId,
            SessionId: captureSession.CaptureSessionId,
            TaskId: taskId,
            NodeId: nodeId,
            AttemptNumber: attemptNumber,
            Stage: NodeExecutionStage.Created,
            SequencePrefix: captureSession.SequencePrefix,
            TempClipPath: tempClip,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            FinishedAt: null,
            LastError: null,
            FailureKind: null,
            CleanupState: CaptureCleanupState.NotRequired,
            GameProcessId: ctx.Game.ProcessId,
            GameProcessStartedUtc: ctx.Game.ProcessStartTimeUtc,
            NetConPort: processController?.ActiveNetConPort,
            ExpectedMap: ctx.Task.MapName,
            FedCount: 0,
            SubmittedFrameCount: 0,
            LastTgaIndex: null);
        var transcriptPath = Path.Combine(nodeDir, $"attempt_{attemptNumber}_{captureSession.CaptureSessionId[..6]}.capture.log");
        var originalLog = ctx.Log;
        var originalPhase = ctx.Phase;
        using var transcript = new CaptureAttemptLog(transcriptPath, ctx.Game.NetCon, message => originalLog("Warning", message));
        ctx = ctx with
        {
            Log = (level, message) => { transcript.Write(level, message); originalLog(level, message); },
            Phase = message =>
            {
                if (!message.StartsWith("Recording：", StringComparison.Ordinal))
                    transcript.Write("Phase", message);
                originalPhase?.Invoke(message);
            },
        };
        ctx.Log("Info", $"AttemptDiagnosticsBegin Task={taskId} Node={nodeId} Attempt={attemptId} " +
            $"Session={captureSession.CaptureSessionId} Prefix={captureSession.SequencePrefix} " +
            $"Log={transcriptPath} Temp={tempClip} Stable={ctx.StableClipPath} " +
            $"CoreBuild={typeof(NodeExecutionCoordinator).Assembly.ManifestModule.ModuleVersionId} " +
            $"CorePath={typeof(NodeExecutionCoordinator).Assembly.Location}");
        var sourceInfo = new FileInfo(ctx.Replay.FilePath);
        using (var replayStream = File.Open(ctx.Replay.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            ctx.Log("Info", $"ReplaySource Path={ctx.Replay.FilePath} Bytes={sourceInfo.Length} " +
                $"LastWriteUtc={sourceInfo.LastWriteTimeUtc:O} SHA256={Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(replayStream))} " +
                $"Version={ctx.Replay.FormatVersion} RunTime={ctx.Replay.RunTimeSeconds:R} Ticks={ctx.Replay.TickCount} " +
                $"Stage={ctx.Replay.StageNumber} Map={ctx.Replay.MapName}");
        ctx.Log("Info", $"CaptureFrozenSettings {System.Text.Json.JsonSerializer.Serialize(ctx.Settings)}");
        ctx.Repository.CreateAttempt(attempt);

        var ownsProcess = ctx.Game.OwnsProcess;
        ctx.Repository.SaveRunnerSession(new RunnerSessionRecord(
            ProcessId: ownsProcess ? ctx.Game.ProcessId : null,
            NetConPort: ownsProcess ? processController?.ActiveNetConPort : null,
            NetConPassword: ownsProcess ? processController?.ActiveNetConPassword : null,
            TaskId: taskId,
            NodeId: nodeId,
            ExePath: ownsProcess ? ctx.Game.ExePath : null,
            ProcessStartedAt: ownsProcess ? ctx.Game.ProcessStartTimeUtc : null,
            GameSessionId: ctx.Game.GameSessionId,
            CaptureSessionId: captureSession.CaptureSessionId,
            SequencePrefix: captureSession.SequencePrefix,
            OwnershipToken: attemptId,
            WatchDirectory: ctx.Settings.WatchDirectory));

        void SetStage(NodeExecutionStage stage)
        {
            if (stage != attempt.Stage)
            {
                RecordingStateMachine.AssertTransition(attempt.Stage, stage);
                if (!ctx.Repository.TryTransitionAttemptStage(attemptId, attempt.Stage, stage, attempt.FedCount, attempt.SubmittedFrameCount, attempt.LastTgaIndex))
                    throw new InvalidOperationException($"数据库 stage 转换被拒：{attempt.Stage} → {stage}");
                attempt = attempt with { Stage = stage, UpdatedAt = DateTimeOffset.UtcNow };
            }
        }

        var primaryErrorLogged = false;

        try
        {
            SetStage(NodeExecutionStage.Preflight);
            var output = await ExecuteAttemptAsync(
                ctx, captureSession, tempClip, SetStage, () => primaryErrorLogged = true, token);
            attempt = attempt with
            {
                FedCount = output.SubmittedFrames,
                SubmittedFrameCount = output.SubmittedFrames,
                LastTgaIndex = output.LastFrameIndex,
            };
            SetStage(NodeExecutionStage.Completed);
            ctx.Repository.CompleteAttempt(attemptId, attempt.FedCount, attempt.SubmittedFrameCount, attempt.LastTgaIndex);
            return output.ClipPath;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lastKind = RecordingFailureKind.UserCanceled;
            lastError = "用户取消。";
            await CleanupAndRecordFailureAsync(ctx, attempt, CleanupReason.UserCanceled, lastKind.Value, lastError, token);
            throw;
        }
        catch (Exception ex)
        {
            lastKind = RecordingFailureClassifier.Classify(ex);
            lastError = ex.Message;
            if (!primaryErrorLogged)
                ctx.Log("Error", $"录制失败（{lastKind}）：{lastError}；自动重试已关闭，正在收尾。");
            ctx.Log(
                "Error",
                BuildAttemptFailureDiagnostics(
                    attempt,
                    lastKind.Value,
                    tempClip,
                    partialClip,
                    ex));

            // M4: DiskPressure with a proven controlled stop → validate the
            // partial, commit it atomically to the independent partial path,
            // and persist it as Validated. Any failure in this chain leaves
            // the attempt with no validated partial (conservative cleanup).
            if (ex is DiskPressureException { ControlledStop: { } controlled } && !string.IsNullOrWhiteSpace(partialClip))
            {
                try
                {
                    PersistValidatedPartial(ctx, attempt, tempClip, partialClip, controlled);
                }
                catch (Exception partialEx)
                {
                    ctx.Log("Warning", $"DiskPressure partial 保存失败（不产生 Validated）：{partialEx.Message}");
                    TryDelete(partialClip);
                }
            }

            var cleanup = await CleanupAttemptAsync(ctx, CleanupReason.Failed);

            ctx.Repository.UpdateAttemptFailure(attemptId, lastKind, lastError, cleanup.CleanupState);
            foreach (var secondary in cleanup.SecondaryErrors)
                ctx.Log("Warning", $"清理次级错误：{secondary}");

            ctx.Log("Warning", $"Attempt {attemptNumber} 失败：kind={lastKind} cleanup={cleanup.CleanupState}；自动重试已关闭。{lastError}");
            MarkNodeFailed(ctx, lastKind.Value, lastError);
            TryDelete(tempClip);
            throw new NodeExecutionFailedException(lastKind.Value, ex);
        }
    }

    private sealed record AttemptExecutionOutput(string ClipPath, long SubmittedFrames, int? LastFrameIndex);

    private async Task<AttemptExecutionOutput> ExecuteAttemptAsync(
        NodeExecutionContext ctx,
        CaptureSessionInfo captureSession,
        string tempClip,
        Action<NodeExecutionStage> setStage,
        Action markPrimaryErrorLogged,
        CancellationToken token)
    {
        var timeouts = ctx.Timeouts;

        // Preflight.
        if (!ctx.Replay.IsCompatible)
            throw new RecordingStageException(RecordingFailureKind.UnsupportedReplay,
                $"回放格式不兼容：{ctx.Replay.CompatibilityIssue}");
        if (string.IsNullOrWhiteSpace(ctx.Settings.GameRootPath) || !Directory.Exists(ctx.Settings.GameRootPath))
            throw new RecordingStageException(RecordingFailureKind.InvalidInput, "游戏根目录不存在。");
        if (string.IsNullOrWhiteSpace(ctx.Settings.WatchDirectory) || !Directory.Exists(ctx.Settings.WatchDirectory))
            throw new RecordingStageException(RecordingFailureKind.InvalidInput, "TGA 监视目录不存在。");

        // 严格闸门（每次 attempt 复检）：监视目录必须经内核确认为内存盘，链接目录必须
        // 已创建且解析到同一内存盘内核路径；未通过时立即失败，严禁直接在磁盘上进行录制。
        MomentumDirectoryLinkService.CaptureRamTargetProof ramProof;
        try
        {
            var attemptUser = RenderTaskRunner.ToUserSettingsForAttempt(ctx.Settings);
            var effectiveWatch = WatchDirectoryHelper.ResolveEffectiveWatchDirectory(attemptUser, attemptUser.GameRootPath);
            ramProof = MomentumDirectoryLinkService.VerifyCaptureLinkAndRamDisk(
                ctx.Settings.GameRootPath, ctx.Settings.WatchDirectory, effectiveWatch);
            ctx.Log("Info", $"RamDiskPreflightVerified Device={ramProof.ExpectedNtDevice} " +
                $"NtPath={ramProof.ExpectedNtFinalPath} Link={ramProof.ActiveLinkPath} Driver={ramProof.RamDriverKind ?? "-"}");
        }
        catch (InvalidOperationException linkEx)
        {
            throw new RecordingStageException(RecordingFailureKind.InvalidInput, linkEx.Message, linkEx);
        }

        // Ensure owned game session.
        setStage(NodeExecutionStage.EnsuringGameSession);
        if (!ctx.Game.IsGameRunning)
        {
            ctx.Log("Info", "启动 Momentum 游戏会话…");
            await ctx.Game.StartAsync(ctx.Settings.GameRootPath, token);
        }
        else if (!ctx.Game.NetCon.IsConnected)
        {
            throw new RecordingStageException(RecordingFailureKind.NetConLost, "NetCon 已断开且游戏会话仍在。");
        }

        setStage(NodeExecutionStage.ConnectingNetCon);
        if (!ctx.Game.NetCon.IsConnected)
            throw new RecordingStageException(RecordingFailureKind.NetConLost, "NetCon 未连接。");

        var captureEnvironment = new CaptureConVarScope(ctx.Game.NetCon, ctx.Log,
            ctx.Game is MomentumProcessController ? new GameSettingsRecovery(ctx.Settings.GameRootPath) : null);
        try
        {
            var gameSessionChanged = !string.Equals(
                _readyGameSessionId,
                ctx.Game.GameSessionId,
                StringComparison.Ordinal);

            // A new node must reload the map even when it belongs to the same
            // staged task. Momentum can leave the previous TV replay at its end
            // state; a subsequent mom_tv_replay_watch may be acknowledged without
            // actually restarting playback. Reuse is therefore limited to the
            // same node/attempt context only.
            var mapChanged = !string.Equals(_readyMap, ctx.Task.MapName, StringComparison.OrdinalIgnoreCase);
            var nodeChanged = !string.Equals(_readyNodeId, ctx.Node.Id, StringComparison.Ordinal);
            // Keep the persisted state-machine path explicit even when the gate
            // reuses an already-proven map; these stages mean "resolve/confirm map
            // readiness", not necessarily "always issue a map command".
            setStage(NodeExecutionStage.ChangingMap);
            setStage(NodeExecutionStage.WaitingMapReady);
            if (gameSessionChanged || mapChanged || nodeChanged || _forceMapReload)
            {
                await captureEnvironment.CaptureOriginalAsync("mom_map_lobbies", token);
                try
                {
                    await MomentumReplaySession.ChangeLocalMapAsync(
                        ctx.Game.NetCon,
                        ctx.Settings.GameRootPath,
                        ctx.Task.MapName,
                        l => ctx.Log("Info", l),
                        token,
                        timeouts: timeouts);
                }
                catch (TimeoutException ex)
                {
                    throw new RecordingStageException(
                        RecordingFailureKind.MapReadinessTimeout,
                        ex.Message,
                        ex);
                }

                _readyGameSessionId = ctx.Game.GameSessionId;
                _readyMap = ctx.Task.MapName;
                _readyNodeId = ctx.Node.Id;
                _forceMapReload = false;
                ctx.Log("Info", $"MapReady：{ctx.Task.MapName}");
            }
            else
            {
                ctx.Log("Info", $"MapReadyReuse：复用当前游戏会话中的地图 {ctx.Task.MapName}，不重复执行 map。");
            }

            // Build per-attempt user settings (prefix applied by the pipeline).
            var user = RenderTaskRunner.ToUserSettingsForAttempt(ctx.Settings);
            var relative = MomentumReplaySession.BuildGameRelativeReplayPath(ctx.Settings.GameRootPath, ctx.Node.ReplayPath);

            var hostFps = Math.Max(1, user.SupersamplingMultiplier) * ProjectConstants.FinalOutputFramerate;
            var pipeline = new TgaPipelineOrchestrator(timeouts);
            var health = new GameSessionHealthMonitor(ctx.Game as MomentumProcessController ?? throw new InvalidOperationException("需要 MomentumProcessController 健康监控"), ctx.Settings.WatchDirectory);
            Exception? primaryFailure = null;

            try
            {
                var foregroundFpsLimit = SettingsMigration.NormalizeForegroundCaptureFpsLimit(user.ForegroundCaptureFpsLimit);
                await captureEnvironment.ApplyAsync(
                    hostFps,
                    foregroundFpsLimit == 0 ? null : foregroundFpsLimit,
                    token);
                ctx.Log("Info", $"录制环境已应用：超采样 {user.SupersamplingMultiplier}x → host_framerate {hostFps} → 成片 {ProjectConstants.FinalOutputFramerate}fps");

                ctx.Log("Info", ctx.Settings.HideHud
                    ? "录制 HUD：隐藏（cl_drawhud 0，包含顶部回放控制条）"
                    : "录制 HUD：显示（cl_drawhud 1）");
                await ctx.Game.NetCon.ExecuteAsync(
                    ctx.Settings.HideHud ? "cl_drawhud 0" : "cl_drawhud 1",
                    TimeSpan.FromSeconds(10),
                    token);

                setStage(NodeExecutionStage.PreparingCaptureBaseline);
                using var ramGuard = new RamDiskRuntimeGuard(
                    ramProof,
                    captureSession.SequencePrefix,
                    onViolation: violation => TriggerEmergencyRamDiskAbort(ctx, violation));
                ramGuard.Start();

                _activePipeline = pipeline;
                await pipeline.StartAsync(user, tempClip, captureSession, acceptPreSessionFiles: false);

                var result = await CaptureEnvelopeRecorder.RecordAsync(
                    ctx.Game.NetCon,
                    pipeline,
                    user,
                    relative,
                    ctx.Replay.RunTimeSeconds,
                    health,
                    ctx.Phase,
                    entry => WriteStructuredLog(ctx, entry),
                    token,
                    timeouts,
                    setStage,
                    ctx.Telemetry,
                    ramGuard);
                _activePipeline = null;

                // Media validation: real counters vs output file.
                setStage(NodeExecutionStage.ValidatingClip);
                var probe = ctx.MediaProbe.Probe(tempClip, expectedFps: ProjectConstants.FinalOutputFramerate);
                if (!probe.IsValid)
                    throw new RecordingStageException(RecordingFailureKind.MediaValidationFault, $"媒体校验失败：{probe.Error}");

                if (result.FirstFrameWidth > 0 && probe.Width > 0 &&
                    (probe.Width != result.FirstFrameWidth || probe.Height != result.FirstFrameHeight))
                {
                    throw new RecordingStageException(RecordingFailureKind.MediaValidationFault,
                        $"分辨率不一致：clip={probe.Width}x{probe.Height} 源TGA={result.FirstFrameWidth}x{result.FirstFrameHeight}");
                }

                var expectedDuration = result.ProducedFrames / (double)ProjectConstants.FinalOutputFramerate;
                var tolerance = Math.Max(1.5, expectedDuration * 0.05);
                if (Math.Abs(probe.DurationSeconds - expectedDuration) > tolerance)
                {
                    throw new RecordingStageException(RecordingFailureKind.MediaValidationFault,
                        $"时长不符：clip={probe.DurationSeconds:0.###}s 期望≈{expectedDuration:0.###}s（输出帧 {result.ProducedFrames}）");
                }

                // The replay metadata is an independent lower-bound proof. A
                // visually static/stale replay state can otherwise satisfy the
                // internal frame-count check with a tiny but self-consistent clip.
                var minimumReplayDuration = Math.Max(0.5, ctx.Replay.RunTimeSeconds * 0.8);
                if (probe.DurationSeconds < minimumReplayDuration)
                {
                    _forceMapReload = true;
                    throw new RecordingStageException(
                        RecordingFailureKind.MediaValidationFault,
                        $"阶段成片明显不完整：clip={probe.DurationSeconds:0.###}s，" +
                        $"回放元数据={ctx.Replay.RunTimeSeconds:0.###}s，最低要求={minimumReplayDuration:0.###}s。");
                }

                // Atomic commit: temp → stable clip.
                setStage(NodeExecutionStage.CommittingClip);
                AtomicFileCommitter.Commit(tempClip, ctx.StableClipPath);
                ctx.Log("Info", $"AtomicCommit：{ctx.StableClipPath}");

                return new AttemptExecutionOutput(ctx.StableClipPath, result.SubmittedFrames, result.LastFrameIndex);
            }
            catch (Exception ex)
            {
                primaryFailure = ex;
                if (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    markPrimaryErrorLogged();
                    ctx.Log("Error", $"录制失败（{RecordingFailureClassifier.Classify(ex)}）：{ex.Message}；自动重试已关闭，正在收尾。");
                }
                throw;
            }
            finally
            {
                // Keep the consumer and watcher alive until endmovie and physical
                // quiescence are confirmed. For RAM-disk / physical-IO violations,
                // run the fast emergency abort path instead of waiting on a vanished
                // or unsafe watch directory.
                if (primaryFailure is RamDiskSafetyViolationException)
                    await EmergencyCleanupAttemptAsync(ctx);
                else if (primaryFailure is not null)
                    await CleanupAttemptAsync(ctx, token.IsCancellationRequested
                        ? CleanupReason.UserCanceled : CleanupReason.Failed);
                _activePipeline = null;
                ctx.Log("Info", pipeline.DiagnosticSummary);
                ctx.Log("Info", pipeline.MotionDiagnosticsSummary);
                try
                {
                    await pipeline.DisposeAsync();
                }
                catch (Exception cleanupError) when (primaryFailure is not null)
                {
                    ctx.Log("Warning", $"管线清理次级错误：{cleanupError.Message}");
                }
                finally
                {
                    // Environment restoration must run even if pipeline disposal
                    // surfaces a late encoder/cleanup failure.
                    await captureEnvironment.RestoreAsync();
                }
                if (ctx.Settings.HideHud && ctx.Game.NetCon.IsConnected)
                {
                    try
                    {
                        using var restoreCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await ctx.Game.NetCon.ExecuteAsync("cl_drawhud 1", TimeSpan.FromSeconds(10), restoreCts.Token);
                        ctx.Log("Info", "录制 HUD：已恢复显示（cl_drawhud 1）");
                    }
                    catch (Exception ex)
                    {
                        // Restoring an attached user's display is best effort and
                        // must not replace the primary recording result/failure.
                        ctx.Log("Warning", $"录制结束后恢复 HUD 失败：{ex.Message}");
                    }
                }
            }
        }
        finally
        {
            await captureEnvironment.RestoreAsync();
        }
    }

    private void WriteStructuredLog(NodeExecutionContext ctx, RecordingLogEntry entry)
    {
        ctx.Log("Info",
            $"[{entry.Stage}] {entry.Event} Fed={entry.FedCount} Candidate={entry.CandidateCount} Pending={entry.PendingCount} " +
            $"LastWrite={entry.LastPhysicalWriteUtc?.ToString("HH:mm:ss.fff") ?? "-"} {entry.Message}");
    }

    /// <summary>
    /// M4: four-step partial persistence protocol (M4-B-001):
    ///   1. media-validate the temp output (real facts, never file-exists-only);
    ///   2. persist PartialState.Pending with the target path + reason;
    ///   3. atomically move temp → deterministic partial path (never ClipPath);
    ///   4. transition Pending → Validated with the real media facts.
    /// Any failure before step 4 leaves the attempt recoverable: the in-process
    /// caller clears the Pending metadata and deletes the partial candidate, so
    /// no terminal Failed + Pending dirty record survives a normal error path.
    /// </summary>
    private void PersistValidatedPartial(
        NodeExecutionContext ctx,
        RenderAttemptRecord attempt,
        string tempClip,
        string partialClip,
        ControlledStopResult controlled)
    {
        var reason = $"DiskPressure Critical（{controlled.Snapshot.DriveRoot} 剩余 {controlled.Snapshot.FreePercent:0.0}%）";
        if (!File.Exists(tempClip))
            throw new FileNotFoundException("DiskPressure 受控收尾输出不存在，无法验证 partial。", tempClip);

        // 1. Media validation with real facts.
        var probe = ctx.MediaProbe.Probe(tempClip, expectedFps: ProjectConstants.FinalOutputFramerate);
        if (!probe.IsValid)
            throw new RecordingStageException(RecordingFailureKind.MediaValidationFault, $"partial 媒体校验失败：{probe.Error}");
        if (controlled.Finalize.FirstFrameWidth > 0 && probe.Width > 0 &&
            (probe.Width != controlled.Finalize.FirstFrameWidth || probe.Height != controlled.Finalize.FirstFrameHeight))
        {
            throw new RecordingStageException(RecordingFailureKind.MediaValidationFault,
                $"partial 分辨率不一致：clip={probe.Width}x{probe.Height} 源TGA={controlled.Finalize.FirstFrameWidth}x{controlled.Finalize.FirstFrameHeight}");
        }
        var expectedDuration = controlled.OutputFrames / (double)ProjectConstants.FinalOutputFramerate;
        var tolerance = Math.Max(1.5, expectedDuration * 0.05);
        if (Math.Abs(probe.DurationSeconds - expectedDuration) > tolerance)
        {
            throw new RecordingStageException(RecordingFailureKind.MediaValidationFault,
                $"partial 时长不符：clip={probe.DurationSeconds:0.###}s 期望≈{expectedDuration:0.###}s（输出帧 {controlled.OutputFrames}）");
        }

        try
        {
            // 2. Pending intent BEFORE the move (crash between here and the
            //    move leaves a recoverable Pending row).
            ctx.Repository.MarkAttemptPartialPending(attempt.Id, partialClip, reason);

            // 3. Atomic commit: temp → deterministic partial path.
            AtomicFileCommitter.Commit(tempClip, partialClip);

            // 4. Pending → Validated (optimistic guard; throws on 0/2+ rows).
            ctx.Repository.UpdateAttemptPartial(
                attempt.Id,
                partialClip,
                DateTimeOffset.UtcNow,
                probe.FrameCount,
                reason);
            ctx.Log("Warning", $"DiskPressure partial 已校验并持久化：{partialClip}（帧 {probe.FrameCount}）");
        }
        catch
        {
            // Preserve the DB pointer until deletion is positively confirmed.
            // If deletion fails, recovery can still locate and retry this
            // Pending candidate; never create an untracked orphan partial.
            var candidateRemoved = TryDeleteConfirmed(partialClip);
            if (candidateRemoved)
            {
                try
                {
                    ctx.Repository.ClearAttemptPartial(attempt.Id);
                }
                catch (Exception clearEx)
                {
                    ctx.Log("Warning", $"DiskPressure partial Pending 清理失败：{clearEx.Message}");
                }
            }
            else
            {
                ctx.Log("Warning", $"DiskPressure partial 删除未确认，保留 Pending 元数据供崩溃恢复重试：{partialClip}");
            }
            throw;
        }
    }

    private static string BuildAttemptFailureDiagnostics(
        RenderAttemptRecord attempt,
        RecordingFailureKind failureKind,
        string tempClip,
        string partialClip,
        Exception exception)
    {
        var chain = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
            chain.Add($"{current.GetType().FullName}: {current.Message}");

        return
            $"AttemptFailureDiagnostics：Attempt={attempt.AttemptNumber} AttemptId={attempt.Id} " +
            $"Session={attempt.SessionId} Stage={attempt.Stage} Kind={failureKind} " +
            $"Prefix={attempt.SequencePrefix} Temp={tempClip} Partial={partialClip}\n" +
            $"ExceptionChain={string.Join(" -> ", chain)}\n" +
            $"StackTrace={exception.StackTrace ?? "-"}";
    }

    private async Task<CaptureCleanupResult> EmergencyCleanupAttemptAsync(NodeExecutionContext ctx)
    {
        if (_attemptCleanup is not null)
            return _attemptCleanup;

        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _attemptCleanup = await ctx.CleanupCoordinator.EmergencyAbortCleanupAsync(
            _activePipeline,
            ctx.Game as MomentumProcessController,
            cleanupCts.Token);
        ctx.Log("Error", $"EmergencyCleanupBoundary MovieStopped={_attemptCleanup.MovieStopConfirmed} " +
            $"State={_attemptCleanup.CleanupState}");
        _activePipeline = null;
        return _attemptCleanup;
    }

    private static void TriggerEmergencyRamDiskAbort(NodeExecutionContext ctx, RamDiskSafetyViolationException violation)
    {
        try
        {
            ctx.Log("Error", $"[紧急中断·内存盘/IO保护] Kind={violation.ViolationKind} {violation.Message}");
        }
        catch
        {
            // ignore logging error during emergency abort
        }

        var endMovieSent = false;
        if (ctx.Game.NetCon.IsConnected)
        {
            try
            {
                using var fastCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                ctx.Game.NetCon.SendAsync("endmovie", fastCts.Token).GetAwaiter().GetResult();
                endMovieSent = true;
            }
            catch
            {
                endMovieSent = false;
            }
        }

        // If we own the game process and either physical disk TGA writes were detected
        // or endmovie could not be sent immediately, kill the game process immediately
        // to stop any further disk I/O writes.
        if (ctx.Game is MomentumProcessController mpc && mpc.Process is { HasExited: false } proc)
        {
            if (mpc.OwnsProcess &&
                (violation.ViolationKind == RamDiskViolationKind.PhysicalDiskTgaWriteDetected || !endMovieSent))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            else if (!mpc.OwnsProcess && !endMovieSent &&
                     violation.ViolationKind == RamDiskViolationKind.PhysicalDiskTgaWriteDetected)
            {
                // Attached user process is actively hammering physical disk and NetCon is unreachable.
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    private async Task<CaptureCleanupResult> CleanupAttemptAsync(NodeExecutionContext ctx, CleanupReason reason)
    {
        if (_attemptCleanup is not null)
            return _attemptCleanup;

        using var cleanupCts = new CancellationTokenSource(ctx.Timeouts.CleanupHardLimit);
        _attemptCleanup = await ctx.CleanupCoordinator.CleanupAsync(
            _activePipeline,
            ctx.Game as MomentumProcessController,
            reason,
            cleanupCts.Token);
        ctx.Log("Info", $"CleanupBoundary Reason={reason} MovieStopped={_attemptCleanup.MovieStopConfirmed} " +
            $"Quiescent={_attemptCleanup.TgaQuiescent} Drained={_attemptCleanup.WatcherDrained} " +
            $"Finalized={_attemptCleanup.PipelineFinalized} State={_attemptCleanup.CleanupState}");
        _activePipeline = null;
        return _attemptCleanup;
    }

    private async Task CleanupAndRecordFailureAsync(
        NodeExecutionContext ctx,
        RenderAttemptRecord attempt,
        CleanupReason reason,
        RecordingFailureKind kind,
        string error,
        CancellationToken token)
    {
        var cleanup = await CleanupAttemptAsync(ctx, reason);
        ctx.Repository.UpdateAttemptFailure(attempt.Id, kind, error, cleanup.CleanupState);
        foreach (var secondary in cleanup.SecondaryErrors)
            ctx.Log("Warning", $"清理次级错误：{secondary}");
    }

    private void MarkNodeFailed(NodeExecutionContext ctx, RecordingFailureKind kind, string error)
    {
        ctx.OnNodeStatusChanged?.Invoke(ctx.Node with
        {
            Status = RenderNodeStatus.Failed,
            LastError = $"{kind}：{error}",
            ClipPath = null,
        });
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool TryDeleteConfirmed(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Atomic file commit (temp → destination) with fsync-like durability.</summary>
public static class AtomicFileCommitter
{
    public static void Commit(string tempPath, string destinationPath)
    {
        var fullTemp = Path.GetFullPath(tempPath);
        var fullDest = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullDest) ?? throw new InvalidOperationException("目标目录无效。");
        Directory.CreateDirectory(dir);

        if (!File.Exists(fullTemp))
            throw new FileNotFoundException("临时输出不存在，无法提交。", fullTemp);

        var sameVolume = string.Equals(
            Path.GetPathRoot(fullTemp),
            Path.GetPathRoot(fullDest),
            StringComparison.OrdinalIgnoreCase);

        if (sameVolume)
        {
            // FlushFileBuffers requires write access on Windows.
            using (var fs = new FileStream(fullTemp, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                fs.Flush(flushToDisk: true);
            }

            File.Move(fullTemp, fullDest, overwrite: true);
            return;
        }

        // Cross-volume commit: stage on destination volume, flush, atomic rename, then remove source temp.
        var stagingPath = Path.Combine(dir, $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.staging.tmp");
        try
        {
            using (var src = new FileStream(fullTemp, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            using (var dst = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024))
            {
                src.CopyTo(dst, 1024 * 1024);
                dst.Flush(flushToDisk: true);
            }

            File.Move(stagingPath, fullDest, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(stagingPath)) File.Delete(stagingPath); } catch { }
            throw;
        }

        try { File.Delete(fullTemp); } catch { }
    }
}
